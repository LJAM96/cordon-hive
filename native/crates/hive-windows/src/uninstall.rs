//! Silent removal of an installed program, used when a tool is rolled back to an older version: most installers
//! (MSI, WiX Burn bundles) refuse to install an older version over a newer one, so the newer one is removed first.
//!
//! Only commands the program registered with Windows are run: its quiet uninstall command, `msiexec /x` for MSI
//! products, or its regular uninstall command with the silent switch of a recognised uninstaller (Inno Setup, WiX
//! Burn bundles, NSIS). Anything else is reported, never run: the agent runs in the service session where nobody
//! could answer its prompts, so it would just hang until the installer timeout.

use std::path::PathBuf;

/// A program's entry under the machine-wide Uninstall registry keys.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UninstallEntry {
    pub display_name: String,
    pub display_version: Option<String>,
    pub quiet_uninstall_string: Option<String>,
    pub uninstall_string: Option<String>,
    /// `{GUID}` key name of a Windows Installer product.
    pub msi_product_code: Option<String>,
    /// A WiX Burn bundle (installs and removes its MSI packages together).
    pub is_bundle: bool,
}

/// A program and its arguments, ready to run.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UninstallCommand {
    pub program: PathBuf,
    pub args: Vec<String>,
}

/// Exit codes that mean "removed" (or "was already gone").
pub fn uninstall_succeeded(exit_code: i32) -> bool {
    // 0 success, 1605 unknown product (already removed), 1614 product uninstalled, 1641/3010 restart needed.
    matches!(exit_code, 0 | 1605 | 1614 | 1641 | 3010)
}

/// The silent uninstall command for an entry, or `None` when the program registered no way to remove it silently.
pub fn silent_uninstall_command(entry: &UninstallEntry) -> Option<UninstallCommand> {
    if let Some(quiet) = entry
        .quiet_uninstall_string
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
    {
        let (program, mut args) = split_command_line(quiet)?;
        let file = program
            .file_name()
            .map(|f| f.to_string_lossy().to_ascii_lowercase())
            .unwrap_or_default();
        let has = |args: &[String], flag: &str| args.iter().any(|a| a.eq_ignore_ascii_case(flag));
        if is_inno_uninstaller(&file) {
            // Inno Setup: never show a message box (nobody can answer it in the service session).
            for flag in ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"] {
                if !has(&args, flag) {
                    args.push(flag.to_string());
                }
            }
        } else if entry.is_bundle && !has(&args, "/norestart") {
            args.push("/norestart".to_string());
        }
        return Some(UninstallCommand { program, args });
    }

    if let Some(code) = entry.msi_product_code.as_deref() {
        return Some(msiexec_uninstall(code));
    }

    let line = entry
        .uninstall_string
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())?;
    let (program, mut args) = split_registered_command(line)?;
    let file = program
        .file_name()
        .map(|f| f.to_string_lossy().to_ascii_lowercase())
        .unwrap_or_default();
    let has = |args: &[String], flag: &str| args.iter().any(|a| a.eq_ignore_ascii_case(flag));
    let add = |args: &mut Vec<String>, flags: &[&str]| {
        for flag in flags {
            if !has(args, flag) {
                args.push((*flag).to_string());
            }
        }
    };
    if file == "msiexec.exe" || file == "msiexec" {
        // "MsiExec.exe /I{GUID}" or "/X{GUID}" registered without the WindowsInstaller flag.
        let code = args.iter().find_map(|a| product_code_in(a))?;
        return Some(msiexec_uninstall(&code));
    }
    if is_inno_uninstaller(&file) {
        add(
            &mut args,
            &["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"],
        );
    } else if entry.is_bundle {
        add(&mut args, &["/uninstall", "/quiet", "/norestart"]);
    } else if file.contains("uninst") {
        // NSIS ("uninst.exe", "Uninstall.exe"): /S is its silent switch.
        add(&mut args, &["/S"]);
    } else {
        return None;
    }
    Some(UninstallCommand { program, args })
}

/// Inno Setup names its uninstallers `unins000.exe`, `unins001.exe`, ...
fn is_inno_uninstaller(file: &str) -> bool {
    file.strip_prefix("unins")
        .and_then(|rest| rest.strip_suffix(".exe"))
        .is_some_and(|digits| !digits.is_empty() && digits.chars().all(|c| c.is_ascii_digit()))
}

fn msiexec_uninstall(product_code: &str) -> UninstallCommand {
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    UninstallCommand {
        program: PathBuf::from(format!(r"{system_root}\System32\msiexec.exe")),
        args: vec![
            "/x".to_string(),
            product_code.to_string(),
            "/qn".to_string(),
            "/norestart".to_string(),
        ],
    }
}

/// The `{GUID}` in an msiexec argument such as `/I{627CC2F8-...}`.
fn product_code_in(arg: &str) -> Option<String> {
    let start = arg.find('{')?;
    let end = arg[start..].find('}')? + start;
    let code = &arg[start..=end];
    (code.len() == 38
        && code[1..37]
            .chars()
            .all(|c| c.is_ascii_hexdigit() || c == '-'))
    .then(|| code.to_ascii_uppercase())
}

/// Which entries to remove before installing an older version: those matching the product's detection pattern, plus
/// entries named after the product with the same version (the installer bundle that owns them). Bundles come first,
/// because removing a bundle removes its packages too. Prerequisites with other versions are left alone.
pub fn entries_to_remove<'a>(
    entries: &'a [UninstallEntry],
    match_pattern: &str,
    product_name: &str,
) -> Vec<&'a UninstallEntry> {
    let pattern = match_pattern.trim().to_lowercase();
    if pattern.is_empty() {
        return Vec::new();
    }
    let product = product_name.trim().to_lowercase();
    let matched: Vec<&UninstallEntry> = entries
        .iter()
        .filter(|e| e.display_name.to_lowercase().contains(&pattern))
        .collect();
    let versions: Vec<String> = matched
        .iter()
        .filter_map(|e| {
            e.display_version
                .as_deref()
                .map(str::trim)
                .map(str::to_lowercase)
        })
        .collect();

    let mut selected: Vec<&UninstallEntry> = entries
        .iter()
        .filter(|e| {
            matched.iter().any(|m| std::ptr::eq(*m, *e))
                || (!product.is_empty()
                    && e.display_name.to_lowercase().starts_with(&product)
                    && e.display_version
                        .as_deref()
                        .is_some_and(|v| versions.contains(&v.trim().to_lowercase())))
        })
        .collect();
    selected.sort_by_key(|e| !e.is_bundle);
    selected
}

/// Like [`split_command_line`], but also accepts the unquoted `C:\Program Files\Tool\uninst.exe /x` form many
/// installers register: everything up to the first `.exe` is the program.
fn split_registered_command(line: &str) -> Option<(PathBuf, Vec<String>)> {
    let trimmed = line.trim();
    if !trimmed.starts_with('"')
        && let Some(end) = trimmed.to_ascii_lowercase().find(".exe")
    {
        let program = &trimmed[..end + 4];
        let rest = &trimmed[end + 4..];
        if rest.is_empty() || rest.starts_with(char::is_whitespace) {
            let args = split_command_line(&format!("x {rest}"))
                .map(|(_, args)| args)
                .unwrap_or_default();
            return Some((PathBuf::from(program), args));
        }
    }
    split_command_line(trimmed)
}

/// Splits a registered command line into the program and its arguments (quotes respected).
pub fn split_command_line(line: &str) -> Option<(PathBuf, Vec<String>)> {
    let mut tokens = Vec::new();
    let mut current = String::new();
    let mut quoted = false;
    let mut in_token = false;
    for ch in line.chars() {
        match ch {
            '"' => {
                quoted = !quoted;
                in_token = true;
            }
            c if c.is_whitespace() && !quoted => {
                if in_token {
                    tokens.push(std::mem::take(&mut current));
                    in_token = false;
                }
            }
            c => {
                current.push(c);
                in_token = true;
            }
        }
    }
    if in_token {
        tokens.push(current);
    }
    let mut tokens = tokens.into_iter();
    let program = tokens.next().filter(|p| !p.is_empty())?;
    Some((PathBuf::from(program), tokens.collect()))
}

/// Programs installed for the whole machine (64- and 32-bit views), excluding hidden components.
#[cfg(windows)]
pub fn installed_entries() -> Vec<UninstallEntry> {
    use crate::inventory::{enum_subkeys, open_key_readonly, read_reg_dword, read_reg_string};
    use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;

    let mut entries = Vec::new();
    for base_path in [
        r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
    ] {
        let Some(base) = open_key_readonly(HKEY_LOCAL_MACHINE, base_path) else {
            continue;
        };
        for child in enum_subkeys(base.0) {
            let Some(key) = open_key_readonly(base.0, &child) else {
                continue;
            };
            if read_reg_dword(key.0, "SystemComponent") == Some(1) {
                continue;
            }
            let Some(display_name) = read_reg_string(key.0, "DisplayName") else {
                continue;
            };
            let is_msi = read_reg_dword(key.0, "WindowsInstaller") == Some(1)
                && child.starts_with('{')
                && child.ends_with('}');
            entries.push(UninstallEntry {
                display_name,
                display_version: read_reg_string(key.0, "DisplayVersion"),
                quiet_uninstall_string: read_reg_string(key.0, "QuietUninstallString"),
                uninstall_string: read_reg_string(key.0, "UninstallString"),
                msi_product_code: is_msi.then(|| child.clone()),
                is_bundle: read_reg_string(key.0, "BundleCachePath").is_some(),
            });
        }
    }
    entries
}

#[cfg(not(windows))]
pub fn installed_entries() -> Vec<UninstallEntry> {
    Vec::new()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn entry(name: &str, version: &str) -> UninstallEntry {
        UninstallEntry {
            display_name: name.to_string(),
            display_version: Some(version.to_string()),
            quiet_uninstall_string: None,
            uninstall_string: None,
            msi_product_code: None,
            is_bundle: false,
        }
    }

    #[test]
    fn removes_the_tool_and_its_bundle_but_not_prerequisites_with_other_versions() {
        let mut bundle = entry("Cellebrite Inseyets PA", "10.12.0.958");
        bundle.is_bundle = true;
        let entries = vec![
            entry("Cellebrite Inseyets PA 10.12.0", "10.12.0.958"),
            bundle,
            entry("Cellebrite Inseyets PA Prerequisites 10.11.0", "10.11.0.55"),
            entry(
                "Cellebrite Inseyets PA Prerequisites AnalyticsEngine",
                "7.9.0",
            ),
            entry("TeraCopy", "4.0.5"),
        ];
        let names: Vec<&str> = entries_to_remove(
            &entries,
            "Cellebrite Inseyets PA 1",
            "Cellebrite Inseyets PA",
        )
        .iter()
        .map(|e| e.display_name.as_str())
        .collect();
        assert_eq!(
            names,
            ["Cellebrite Inseyets PA", "Cellebrite Inseyets PA 10.12.0"]
        );
    }

    #[test]
    fn uses_the_registered_quiet_command_and_never_lets_inno_show_a_message_box() {
        let mut inno = entry("TeraCopy", "4.0.5");
        inno.quiet_uninstall_string =
            Some(r#""C:\Program Files\TeraCopy\unins000.exe" /SILENT"#.into());
        let command = silent_uninstall_command(&inno).unwrap();
        assert_eq!(
            command.program,
            PathBuf::from(r"C:\Program Files\TeraCopy\unins000.exe")
        );
        assert_eq!(
            command.args,
            ["/SILENT", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"]
        );

        let mut msi = entry("Lima Client", "2.9.4");
        msi.msi_product_code = Some("{627CC2F8-32D0-4780-B9AA-A91EC23D01B9}".into());
        let command = silent_uninstall_command(&msi).unwrap();
        assert!(command.program.ends_with("msiexec.exe"));
        assert_eq!(
            command.args,
            [
                "/x",
                "{627CC2F8-32D0-4780-B9AA-A91EC23D01B9}",
                "/qn",
                "/norestart"
            ]
        );

        // An unrecognised uninstaller: refuse rather than hang on a prompt nobody can see.
        let mut interactive = entry("Some Tool", "1.0");
        interactive.uninstall_string = Some(r"C:\Tool\remove-tool.exe".into());
        assert_eq!(silent_uninstall_command(&interactive), None);
    }

    #[test]
    fn falls_back_to_the_regular_uninstaller_with_its_silent_switch() {
        let mut msi = entry("Arsenal Image Mounter", "3.10");
        msi.uninstall_string = Some("MsiExec.exe /I{627cc2f8-32d0-4780-b9aa-a91ec23d01b9}".into());
        assert_eq!(
            silent_uninstall_command(&msi).unwrap().args,
            [
                "/x",
                "{627CC2F8-32D0-4780-B9AA-A91EC23D01B9}",
                "/qn",
                "/norestart"
            ]
        );

        let mut inno = entry("TeraCopy", "4.0.5");
        inno.uninstall_string = Some(r#""C:\Program Files\TeraCopy\unins000.exe""#.into());
        assert_eq!(
            silent_uninstall_command(&inno).unwrap().args,
            ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"]
        );

        let mut bundle = entry("Cellebrite Inseyets PA", "10.12.0.958");
        bundle.is_bundle = true;
        bundle.uninstall_string =
            Some(r#""C:\ProgramData\Package Cache\{abc}\setup.exe" /uninstall"#.into());
        assert_eq!(
            silent_uninstall_command(&bundle).unwrap().args,
            ["/uninstall", "/quiet", "/norestart"]
        );

        let mut nsis = entry("Autopsy", "4.21");
        nsis.uninstall_string = Some(r"C:\Program Files\Autopsy\Uninstall.exe".into());
        assert_eq!(silent_uninstall_command(&nsis).unwrap().args, ["/S"]);
    }

    #[test]
    fn treats_already_removed_and_restart_needed_as_success() {
        assert!(uninstall_succeeded(0) && uninstall_succeeded(1605) && uninstall_succeeded(3010));
        assert!(!uninstall_succeeded(1603));
    }
}
