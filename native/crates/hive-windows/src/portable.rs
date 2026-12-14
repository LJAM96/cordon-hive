//! Portable tools: programs copied to the PC rather than installed (no uninstall entry), e.g. X-Ways Forensics.
//! Finds them by program name in the managed folder and the usual places people keep tools, and reads versions from
//! the program's version resource.

use std::path::{Path, PathBuf};

/// The program's file version (e.g. `21.3.0.0`), from its version resource.
#[cfg(windows)]
pub fn file_version(path: &Path) -> Option<String> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::{
        GetFileVersionInfoSizeW, GetFileVersionInfoW, VS_FIXEDFILEINFO, VerQueryValueW,
    };

    let wide: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
    let mut handle = 0u32;
    // SAFETY: NUL-terminated path; out-parameter is valid.
    let size = unsafe { GetFileVersionInfoSizeW(wide.as_ptr(), &mut handle) };
    if size == 0 {
        return None;
    }
    let mut data = vec![0u8; size as usize];
    // SAFETY: Buffer has `size` bytes.
    if unsafe { GetFileVersionInfoW(wide.as_ptr(), 0, size, data.as_mut_ptr().cast()) } == 0 {
        return None;
    }
    let root: Vec<u16> = "\\".encode_utf16().chain([0]).collect();
    let mut info: *mut core::ffi::c_void = std::ptr::null_mut();
    let mut len = 0u32;
    // SAFETY: `data` holds the version resource; VerQueryValueW returns a pointer into it.
    if unsafe { VerQueryValueW(data.as_ptr().cast(), root.as_ptr(), &mut info, &mut len) } == 0
        || info.is_null()
        || (len as usize) < std::mem::size_of::<VS_FIXEDFILEINFO>()
    {
        return None;
    }
    // SAFETY: Checked non-null and large enough; the struct lives inside `data`.
    let fixed = unsafe { &*(info as *const VS_FIXEDFILEINFO) };
    if fixed.dwSignature != 0xFEEF_04BD {
        return None;
    }
    Some(format!(
        "{}.{}.{}.{}",
        fixed.dwFileVersionMS >> 16,
        fixed.dwFileVersionMS & 0xFFFF,
        fixed.dwFileVersionLS >> 16,
        fixed.dwFileVersionLS & 0xFFFF
    ))
}

#[cfg(not(windows))]
pub fn file_version(_path: &Path) -> Option<String> {
    None
}

fn version_key(version: &str) -> Vec<u64> {
    version
        .split('.')
        .map(|p| p.trim().parse::<u64>().unwrap_or(0))
        .collect()
}

/// Folders searched (with their immediate sub-folders) for a portable tool's program.
fn search_roots() -> Vec<PathBuf> {
    let env = |key: &str, fallback: &str| {
        PathBuf::from(std::env::var(key).unwrap_or_else(|_| fallback.to_string()))
    };
    let mut roots = vec![
        env("ProgramFiles", r"C:\Program Files"),
        env("ProgramFiles(x86)", r"C:\Program Files (x86)"),
        PathBuf::from(r"C:\Tools"),
        PathBuf::from(r"C:\Forensic Tools"),
        PathBuf::from(r"C:\"),
    ];
    // Each user's Desktop, Documents and Downloads, where people often keep copied tools.
    let drive = std::env::var("SystemDrive").unwrap_or_else(|_| "C:".to_string());
    let users = PathBuf::from(format!(r"{drive}\Users"));
    if let Ok(profiles) = std::fs::read_dir(&users) {
        for profile in profiles.flatten().filter(|e| e.path().is_dir()) {
            for folder in ["Desktop", "Documents", "Downloads", r"OneDrive\Desktop"] {
                roots.push(profile.path().join(folder));
            }
        }
    }
    roots
}

/// The copy to report: the managed one if it's there, otherwise the newest copy found in the usual places.
pub fn discover(exe_names: &[String], managed_path: Option<&str>) -> Option<PathBuf> {
    if let Some(managed) = managed_path.map(Path::new).filter(|p| p.is_file()) {
        return Some(managed.to_path_buf());
    }
    discover_in(&search_roots(), exe_names)
}

/// Looks in each root and one level of sub-folders below it (`root\exe`, `root\*\exe`).
pub fn discover_in(roots: &[PathBuf], exe_names: &[String]) -> Option<PathBuf> {
    let names: Vec<String> = exe_names
        .iter()
        .map(|n| n.trim().to_ascii_lowercase())
        .filter(|n| n.ends_with(".exe"))
        .collect();
    if names.is_empty() {
        return None;
    }
    let mut found: Vec<PathBuf> = Vec::new();
    let mut check_dir = |dir: &Path| {
        let Ok(entries) = std::fs::read_dir(dir) else {
            return;
        };
        for entry in entries.flatten() {
            let name = entry.file_name().to_string_lossy().to_ascii_lowercase();
            if names.contains(&name) && entry.path().is_file() {
                found.push(entry.path());
            }
        }
    };
    for root in roots {
        check_dir(root);
        if let Ok(children) = std::fs::read_dir(root) {
            for child in children.flatten() {
                // Skip junctions/symlinks (e.g. "Application Data") and Windows itself.
                let Ok(kind) = child.file_type() else {
                    continue;
                };
                let lower = child.file_name().to_string_lossy().to_ascii_lowercase();
                if kind.is_dir()
                    && !kind.is_symlink()
                    && lower != "windows"
                    && !lower.starts_with('$')
                {
                    check_dir(&child.path());
                }
            }
        }
    }
    // Prefer the first-listed program (e.g. the 64-bit one), then the newest version.
    found.into_iter().max_by_key(|path| {
        let name = path
            .file_name()
            .map(|n| n.to_string_lossy().to_ascii_lowercase())
            .unwrap_or_default();
        let rank = names.len() - names.iter().position(|n| *n == name).unwrap_or(names.len());
        (version_key(&file_version(path).unwrap_or_default()), rank)
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn finds_a_program_in_a_root_or_one_folder_down_but_not_deeper() {
        let base = std::env::temp_dir().join(format!("hive-portable-{}", uuid::Uuid::new_v4()));
        let deep = base.join("a").join("b");
        std::fs::create_dir_all(&deep).unwrap();
        std::fs::write(deep.join("xwb64.exe"), b"x").unwrap();
        let names = vec!["xwb64.exe".to_string(), "xwb.exe".to_string()];
        assert_eq!(discover_in(std::slice::from_ref(&base), &names), None);

        std::fs::write(base.join("a").join("XWB.exe"), b"x").unwrap();
        let found = discover_in(std::slice::from_ref(&base), &names).unwrap();
        assert!(found.ends_with(r"a\XWB.exe") || found.ends_with("a/XWB.exe"));

        // Managed copy wins when present.
        let managed = deep.join("xwb64.exe");
        assert_eq!(
            discover(&names, Some(managed.to_str().unwrap())),
            Some(managed.clone())
        );
        std::fs::remove_dir_all(&base).unwrap();
    }
}
