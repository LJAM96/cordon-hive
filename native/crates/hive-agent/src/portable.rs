//! Portable tools (e.g. X-Ways Forensics): a signed folder archive unpacked into a fixed folder with all-users
//! shortcuts, and detection rules (from the server) so copies kept anywhere are reported in inventory.

use std::path::{Path, PathBuf};
use std::sync::Mutex;

use hive_protocol::dto::{PortableAppRuleDto, PortableDetectionRuleDto, SignedPortableInstall};

const MARKER: &str = ".hive-managed";
const RULES_FILE: &str = "portable-detections.json";

static DETECTIONS: Mutex<Option<Vec<PortableDetectionRuleDto>>> = Mutex::new(None);

fn state_dir() -> PathBuf {
    let program_data =
        std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    PathBuf::from(program_data).join("CordonHive")
}

/// Saves the server's latest rules (kept on disk so inventory after a restart still finds the tools).
pub fn set_detections(rules: Vec<PortableDetectionRuleDto>) {
    if let Ok(mut slot) = DETECTIONS.lock() {
        if slot.as_ref() == Some(&rules) {
            return;
        }
        // Unit tests must not write to the real machine.
        if let Some(json) = serde_json::to_vec(&rules).ok().filter(|_| !cfg!(test)) {
            let _ = std::fs::create_dir_all(state_dir());
            let _ = std::fs::write(state_dir().join(RULES_FILE), json);
        }
        *slot = Some(rules);
    }
}

fn detections() -> Vec<PortableDetectionRuleDto> {
    let Ok(mut slot) = DETECTIONS.lock() else {
        return Vec::new();
    };
    if slot.is_none() {
        *slot = std::fs::read(state_dir().join(RULES_FILE))
            .ok()
            .and_then(|b| serde_json::from_slice(&b).ok());
    }
    slot.clone().unwrap_or_default()
}

/// Inventory rules: the agent's configured ones plus a concrete path for every server rule found on this PC.
pub fn inventory_rules(configured: &[PortableAppRuleDto]) -> Vec<PortableAppRuleDto> {
    let mut rules = configured.to_vec();
    for rule in detections() {
        if let Some(path) =
            hive_windows::portable::discover(&rule.exe_names, rule.managed_path.as_deref())
        {
            rules.push(PortableAppRuleDto {
                name: rule.display_name,
                path: path.to_string_lossy().into_owned(),
            });
        }
    }
    rules
}

/// Unpacks `archive` over the tool's folder. Only the files the package contains are replaced: each replaced file
/// is moved to `<folder>.previous` first (so the last version can be restored), and everything else in the folder
/// (cases, hash databases, temp files, settings) is never touched. Then the shortcuts are (re)created.
pub fn install(archive: &Path, spec: &SignedPortableInstall) -> Result<(), String> {
    let target = PathBuf::from(&spec.install_dir);
    let name = target
        .file_name()
        .map(|n| n.to_string_lossy().into_owned())
        .ok_or("install folder has no name")?;
    let parent = target.parent().ok_or("install folder has no parent")?;
    if target.exists() && !target.join(&spec.launch_exe).is_file() && !target.join(MARKER).is_file()
    {
        return Err(format!(
            "{} already exists and doesn't contain {}; not replacing someone else's folder.",
            target.display(),
            spec.launch_exe
        ));
    }

    std::fs::create_dir_all(parent).map_err(|e| format!("create {}: {e}", parent.display()))?;
    let staging = parent.join(format!("{name}.hive-new"));
    if staging.exists() {
        std::fs::remove_dir_all(&staging).map_err(|e| format!("clear old staging: {e}"))?;
    }
    std::fs::create_dir_all(&staging).map_err(|e| format!("create staging: {e}"))?;
    let result = extract(archive, &staging).and_then(|()| {
        let source = content_root(&staging, &spec.launch_exe)
            .ok_or_else(|| format!("the archive doesn't contain {}", spec.launch_exe))?;
        overlay(&source, &target, spec)
    });
    let _ = std::fs::remove_dir_all(&staging);
    result?;
    create_shortcuts(&target, spec);
    Ok(())
}

/// Files under `root` (relative paths), skipping links.
fn package_files(root: &Path) -> Result<Vec<PathBuf>, String> {
    let mut files = Vec::new();
    let mut pending = vec![PathBuf::new()];
    while let Some(rel) = pending.pop() {
        let dir = root.join(&rel);
        for entry in std::fs::read_dir(&dir).map_err(|e| format!("read {}: {e}", dir.display()))? {
            let entry = entry.map_err(|e| format!("read {}: {e}", dir.display()))?;
            let kind = entry.file_type().map_err(|e| e.to_string())?;
            let child = rel.join(entry.file_name());
            if kind.is_symlink() {
                continue;
            } else if kind.is_dir() {
                pending.push(child);
            } else {
                files.push(child);
            }
        }
    }
    Ok(files)
}

/// Moves the package's files into `target`. Old copies of replaced files go to `<target>.previous`; if anything
/// fails (e.g. a file is in use) every step is undone and the folder is left as it was.
pub(crate) fn overlay(
    source: &Path,
    target: &Path,
    spec: &SignedPortableInstall,
) -> Result<(), String> {
    let previous = PathBuf::from(format!("{}.previous", target.display()));
    let files = package_files(source)?;
    if previous.exists() {
        std::fs::remove_dir_all(&previous)
            .map_err(|e| format!("remove {}: {e}", previous.display()))?;
    }

    // (relative path, whether an old copy was moved to .previous)
    let mut done: Vec<(PathBuf, bool)> = Vec::new();
    let undo = |done: &[(PathBuf, bool)]| {
        for (rel, had_old) in done.iter().rev() {
            let _ = std::fs::remove_file(target.join(rel));
            if *had_old {
                let _ = std::fs::rename(previous.join(rel), target.join(rel));
            }
        }
    };
    for rel in &files {
        let to = target.join(rel);
        let step = (|| -> Result<bool, String> {
            if let Some(dir) = to.parent() {
                std::fs::create_dir_all(dir)
                    .map_err(|e| format!("create {}: {e}", dir.display()))?;
            }
            let had_old = to.is_file();
            if had_old {
                let keep = previous.join(rel);
                if let Some(dir) = keep.parent() {
                    std::fs::create_dir_all(dir).map_err(|e| e.to_string())?;
                }
                std::fs::rename(&to, &keep).map_err(|e| {
                    format!(
                        "{} is in use and can't be replaced ({e}). Close the tool and try again.",
                        to.display()
                    )
                })?;
            }
            if let Err(e) = std::fs::rename(source.join(rel), &to) {
                if had_old {
                    let _ = std::fs::rename(previous.join(rel), &to);
                }
                return Err(format!("write {}: {e}", to.display()));
            }
            Ok(had_old)
        })();
        match step {
            Ok(had_old) => done.push((rel.clone(), had_old)),
            Err(e) => {
                undo(&done);
                return Err(e);
            }
        }
    }
    let _ = std::fs::write(target.join(MARKER), &spec.launch_exe);
    Ok(())
}

/// The folder holding the program: the archive root, or its single top-level folder.
fn content_root(staging: &Path, launch_exe: &str) -> Option<PathBuf> {
    if staging.join(launch_exe).is_file() {
        return Some(staging.to_path_buf());
    }
    let entries: Vec<_> = std::fs::read_dir(staging).ok()?.flatten().collect();
    match entries.as_slice() {
        [only] if only.path().is_dir() && only.path().join(launch_exe).is_file() => {
            Some(only.path())
        }
        _ => None,
    }
}

/// Unpacks with Windows' built-in bsdtar, which refuses absolute paths and `..` entries.
fn extract(archive: &Path, into: &Path) -> Result<(), String> {
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".into());
    let mut command =
        std::process::Command::new(PathBuf::from(system_root).join(r"System32\tar.exe"));
    command.arg("-xf").arg(archive).arg("-C").arg(into);
    hide_window(&mut command);
    let output = command
        .output()
        .map_err(|e| format!("start tar.exe: {e}"))?;
    if output.status.success() {
        Ok(())
    } else {
        Err(format!(
            "unpacking failed: {}",
            String::from_utf8_lossy(&output.stderr).trim()
        ))
    }
}

/// All-users Start menu and desktop shortcuts to the tool (best effort).
/// Uninstalls a portable tool: removes its shortcuts and renames its folder to `<folder>.removed-<UTC time>`. The
/// folder is never deleted (it can hold cases, hash sets or settings); an administrator can clear it later.
pub fn remove(spec: &SignedPortableInstall) -> Result<(), String> {
    let target = PathBuf::from(&spec.install_dir);
    for link in shortcut_paths(spec) {
        if link.exists() {
            std::fs::remove_file(&link).map_err(|e| format!("remove {}: {e}", link.display()))?;
        }
    }
    if !target.exists() {
        return Ok(());
    }
    if !target.join(&spec.launch_exe).is_file() && !target.join(MARKER).is_file() {
        return Err(format!(
            "{} doesn't contain {}; not touching someone else's folder.",
            target.display(),
            spec.launch_exe
        ));
    }
    let aside = PathBuf::from(format!(
        "{}.removed-{}",
        target.display(),
        chrono::Utc::now().format("%Y%m%d%H%M%S")
    ));
    std::fs::rename(&target, &aside).map_err(|e| {
        format!(
            "set {} aside (is a file in it still open?): {e}",
            target.display()
        )
    })
}

/// The Start menu and public desktop shortcuts Hive makes for a portable tool.
fn shortcut_paths(spec: &SignedPortableInstall) -> [PathBuf; 2] {
    let program_data =
        std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
    let public = std::env::var("PUBLIC").unwrap_or_else(|_| r"C:\Users\Public".to_string());
    let name = format!("{}.lnk", spec.shortcut_name);
    [
        PathBuf::from(program_data)
            .join(r"Microsoft\Windows\Start Menu\Programs")
            .join(&name),
        PathBuf::from(public).join("Desktop").join(&name),
    ]
}

fn create_shortcuts(target: &Path, spec: &SignedPortableInstall) {
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".into());
    let powershell =
        PathBuf::from(system_root).join(r"System32\WindowsPowerShell\v1.0\powershell.exe");
    for link in shortcut_paths(spec) {
        // Paths go in through the environment, never into the script text.
        let mut command = std::process::Command::new(&powershell);
        command
            .args([
                "-NoProfile",
                "-NonInteractive",
                "-ExecutionPolicy",
                "Bypass",
                "-Command",
                "$s=(New-Object -ComObject WScript.Shell).CreateShortcut($env:HIVE_LNK);\
                 $s.TargetPath=$env:HIVE_TARGET;$s.WorkingDirectory=$env:HIVE_WORKDIR;$s.Save()",
            ])
            .env("HIVE_LNK", &link)
            .env("HIVE_TARGET", target.join(&spec.launch_exe))
            .env("HIVE_WORKDIR", target);
        hide_window(&mut command);
        match command.output() {
            Ok(out) if out.status.success() => {}
            Ok(out) => tracing::warn!(
                link = %link.display(),
                error = %String::from_utf8_lossy(&out.stderr).trim(),
                "could not create shortcut"
            ),
            Err(e) => {
                tracing::warn!(link = %link.display(), error = %e, "could not create shortcut")
            }
        }
    }
}

fn hide_window(command: &mut std::process::Command) {
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        command.creation_flags(CREATE_NO_WINDOW);
    }
    #[cfg(not(windows))]
    let _ = command;
}

#[cfg(test)]
mod tests {
    use super::*;

    fn spec(dir: &Path) -> SignedPortableInstall {
        SignedPortableInstall {
            install_dir: dir.to_string_lossy().into_owned(),
            launch_exe: "xwb64.exe".into(),
            shortcut_name: "X-Ways Forensics".into(),
        }
    }

    #[test]
    fn update_replaces_only_packaged_files_and_never_touches_cases_or_settings() {
        let base = std::env::temp_dir().join(format!("hive-overlay-{}", uuid::Uuid::new_v4()));
        let target = base.join("X-Ways Forensics");
        std::fs::create_dir_all(target.join("Cases").join("2026-001")).unwrap();
        std::fs::create_dir_all(target.join("x64")).unwrap();
        std::fs::write(target.join("xwb64.exe"), b"old").unwrap();
        std::fs::write(target.join("x64").join("lib.dll"), b"old dll").unwrap();
        std::fs::write(target.join("WinHex.cfg"), b"my settings").unwrap();
        std::fs::write(
            target.join("Cases").join("2026-001").join("case.xfc"),
            b"evidence",
        )
        .unwrap();

        let source = base.join("new");
        std::fs::create_dir_all(source.join("x64")).unwrap();
        std::fs::write(source.join("xwb64.exe"), b"new").unwrap();
        std::fs::write(source.join("x64").join("lib.dll"), b"new dll").unwrap();
        std::fs::write(source.join("new.dll"), b"added").unwrap();

        overlay(&source, &target, &spec(&target)).unwrap();
        assert_eq!(std::fs::read(target.join("xwb64.exe")).unwrap(), b"new");
        assert_eq!(
            std::fs::read(target.join("x64").join("lib.dll")).unwrap(),
            b"new dll"
        );
        assert_eq!(std::fs::read(target.join("new.dll")).unwrap(), b"added");
        assert_eq!(
            std::fs::read(target.join("WinHex.cfg")).unwrap(),
            b"my settings"
        );
        assert_eq!(
            std::fs::read(target.join("Cases").join("2026-001").join("case.xfc")).unwrap(),
            b"evidence"
        );
        assert!(target.join(MARKER).is_file());
        // Only the replaced files are kept as the previous version.
        let previous = base.join("X-Ways Forensics.previous");
        assert_eq!(std::fs::read(previous.join("xwb64.exe")).unwrap(), b"old");
        assert_eq!(
            std::fs::read(previous.join("x64").join("lib.dll")).unwrap(),
            b"old dll"
        );
        assert!(!previous.join("Cases").exists());
        assert!(!previous.join("WinHex.cfg").exists());
        std::fs::remove_dir_all(&base).unwrap();
    }

    #[cfg(windows)]
    #[test]
    fn a_file_in_use_rolls_the_whole_update_back() {
        use std::os::windows::fs::OpenOptionsExt;
        let base = std::env::temp_dir().join(format!("hive-overlay-{}", uuid::Uuid::new_v4()));
        let target = base.join("XW");
        std::fs::create_dir_all(&target).unwrap();
        std::fs::write(target.join("a.dll"), b"old a").unwrap();
        std::fs::write(target.join("xwb64.exe"), b"old exe").unwrap();
        let source = base.join("new");
        std::fs::create_dir_all(&source).unwrap();
        std::fs::write(source.join("a.dll"), b"new a").unwrap();
        std::fs::write(source.join("xwb64.exe"), b"new exe").unwrap();

        // Like a running program: open without delete sharing, so it can't be moved.
        let lock = std::fs::OpenOptions::new()
            .read(true)
            .share_mode(1) // FILE_SHARE_READ only
            .open(target.join("xwb64.exe"))
            .unwrap();
        let err = overlay(&source, &target, &spec(&target)).unwrap_err();
        drop(lock);
        assert!(err.contains("in use"), "{err}");
        assert_eq!(std::fs::read(target.join("a.dll")).unwrap(), b"old a");
        assert_eq!(std::fs::read(target.join("xwb64.exe")).unwrap(), b"old exe");
        std::fs::remove_dir_all(&base).unwrap();
    }

    #[test]
    fn refuses_to_replace_a_folder_that_is_not_this_tool() {
        let base = std::env::temp_dir().join(format!("hive-swap-{}", uuid::Uuid::new_v4()));
        let target = base.join("Something Else");
        std::fs::create_dir_all(&target).unwrap();
        std::fs::write(target.join("other.exe"), b"x").unwrap();
        let err = install(&base.join("missing.zip"), &spec(&target)).unwrap_err();
        assert!(err.contains("not replacing"), "{err}");
        assert!(target.join("other.exe").is_file());
        std::fs::remove_dir_all(&base).unwrap();
    }

    #[cfg(windows)]
    #[test]
    fn unpacks_a_zip_with_a_top_level_folder() {
        let base = std::env::temp_dir().join(format!("hive-zip-{}", uuid::Uuid::new_v4()));
        let content = base.join("src").join("XW");
        std::fs::create_dir_all(&content).unwrap();
        std::fs::write(content.join("xwb64.exe"), b"exe").unwrap();
        let zip = base.join("tool.zip");
        let status = std::process::Command::new(r"C:\Windows\System32\tar.exe")
            .args(["-a", "-cf"])
            .arg(&zip)
            .arg("-C")
            .arg(base.join("src"))
            .arg("XW")
            .status()
            .unwrap();
        assert!(status.success());
        let staging = base.join("stage");
        std::fs::create_dir_all(&staging).unwrap();
        extract(&zip, &staging).unwrap();
        let root = content_root(&staging, "xwb64.exe").unwrap();
        assert!(root.ends_with("XW"));
        std::fs::remove_dir_all(&base).unwrap();
    }
}
