use std::collections::HashSet;
use std::path::Path;

use chrono::{DateTime, Utc};
use hive_protocol::dto::{InstalledSoftwareItemDto, InventorySnapshotRequest, PortableAppRuleDto};

#[derive(Debug, Clone, Default)]
pub struct SoftwareInventoryOptions {
    pub include_current_user_registry: bool,
    pub portable_apps: Vec<PortableAppRuleDto>,
}

/// Parses an MSIX/Appx package full name `<Name>_<Version>_<Arch>_<ResourceId>_<PublisherId>`.
pub fn parse_msix_full_name(full_name: &str) -> Option<(String, String, String)> {
    let trimmed = full_name.trim();
    if trimmed.is_empty() {
        return None;
    }

    let parts: Vec<&str> = trimmed.split('_').collect();
    if parts.len() != 5 {
        return None;
    }

    let name = parts[0].trim();
    let version = parts[1].trim();
    let arch = parts[2].trim();
    let pub_id = parts[4].trim();

    if name.is_empty() || pub_id.is_empty() {
        return None;
    }

    if !matches!(
        arch.to_ascii_lowercase().as_str(),
        "x86" | "x64" | "arm" | "arm64" | "neutral"
    ) {
        return None;
    }

    let ver_segments: Vec<&str> = version.split('.').collect();
    if ver_segments.len() != 4 || ver_segments.iter().any(|s| s.parse::<u32>().is_err()) {
        return None;
    }

    Some((
        name.to_string(),
        version.to_string(),
        "Verified".to_string(),
    ))
}

#[derive(Debug, Default)]
pub struct WindowsSoftwareInventoryCollector;

impl WindowsSoftwareInventoryCollector {
    pub fn new() -> Self {
        Self
    }

    pub fn collect(
        &self,
        detection_revision: i64,
        options: &SoftwareInventoryOptions,
    ) -> InventorySnapshotRequest {
        let now_utc = Utc::now();
        let mut items = Vec::new();
        let mut seen = HashSet::<(String, String, String, String)>::new();

        collect_registry_uninstall(
            HiveRoot::LocalMachine,
            r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            "RegistryMachine64",
            "Machine",
            now_utc,
            &mut items,
            &mut seen,
        );

        collect_registry_uninstall(
            HiveRoot::LocalMachine,
            r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            "RegistryMachine32",
            "Machine",
            now_utc,
            &mut items,
            &mut seen,
        );

        if options.include_current_user_registry {
            collect_registry_uninstall(
                HiveRoot::CurrentUser,
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                "RegistryUser",
                "User",
                now_utc,
                &mut items,
                &mut seen,
            );
        }

        collect_msix_all_user_store(now_utc, &mut items, &mut seen);
        collect_portable_rules(&options.portable_apps, now_utc, &mut items, &mut seen);

        items.sort_by(|a, b| {
            a.display_name
                .to_ascii_lowercase()
                .cmp(&b.display_name.to_ascii_lowercase())
                .then_with(|| {
                    a.detection_source
                        .to_ascii_lowercase()
                        .cmp(&b.detection_source.to_ascii_lowercase())
                })
        });

        InventorySnapshotRequest {
            detection_revision,
            is_complete: true,
            items,
            captured_at_utc: now_utc,
        }
    }
}

pub fn collect_portable_rules(
    rules: &[PortableAppRuleDto],
    observed_at_utc: DateTime<Utc>,
    items: &mut Vec<InstalledSoftwareItemDto>,
    seen: &mut HashSet<(String, String, String, String)>,
) {
    for rule in rules {
        let path_str = rule.path.trim();
        let name = rule.name.trim();
        if path_str.is_empty() || name.is_empty() {
            continue;
        }
        let path = Path::new(path_str);
        if path.is_file() {
            let version = crate::portable::file_version(path);
            let key = (
                name.to_ascii_lowercase(),
                version.clone().unwrap_or_default(),
                "PortableFileRule".to_string(),
                "Machine".to_string(),
            );
            if seen.insert(key) {
                items.push(InstalledSoftwareItemDto {
                    display_name: name.to_string(),
                    publisher: None,
                    confidence_state: if version.is_some() {
                        "Verified".to_string()
                    } else {
                        "Partial".to_string()
                    },
                    observed_version_raw: version,
                    detection_source: "PortableFileRule".to_string(),
                    install_scope: "Machine".to_string(),
                    observed_at_utc,
                });
            }
        }
    }
}

#[derive(Clone, Copy)]
enum HiveRoot {
    LocalMachine,
    CurrentUser,
}

#[cfg(windows)]
mod reg_win32 {
    use std::ptr;

    use windows_sys::Win32::Foundation::ERROR_SUCCESS;
    use windows_sys::Win32::System::Registry::{
        HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY, REG_DWORD,
        REG_EXPAND_SZ, REG_SZ, RegCloseKey, RegEnumKeyExW, RegOpenKeyExW, RegQueryInfoKeyW,
        RegQueryValueExW,
    };

    use super::*;

    pub(crate) struct RegKeyGuard(pub(crate) HKEY);
    impl Drop for RegKeyGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                // SAFETY: HKEY was opened via RegOpenKeyExW.
                unsafe { RegCloseKey(self.0) };
            }
        }
    }

    pub(crate) fn open_key_readonly(root: HKEY, subkey: &str) -> Option<RegKeyGuard> {
        let sub_w: Vec<u16> = subkey.encode_utf16().chain(std::iter::once(0)).collect();
        let mut hkey = ptr::null_mut();
        // SAFETY: Read-only registry key open wrapped in RegKeyGuard.
        let rc = unsafe {
            RegOpenKeyExW(
                root,
                sub_w.as_ptr(),
                0,
                KEY_READ | KEY_WOW64_64KEY,
                &mut hkey,
            )
        };
        if rc == ERROR_SUCCESS && !hkey.is_null() {
            Some(RegKeyGuard(hkey))
        } else {
            None
        }
    }

    pub(crate) fn enum_subkeys(hkey: HKEY) -> Vec<String> {
        let mut count: u32 = 0;
        let mut max_len: u32 = 0;
        // SAFETY: Queries subkey count and max name length for fixed allocation.
        let rc = unsafe {
            RegQueryInfoKeyW(
                hkey,
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null_mut(),
                &mut count,
                &mut max_len,
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null_mut(),
                ptr::null_mut(),
            )
        };
        if rc != ERROR_SUCCESS || count == 0 {
            return Vec::new();
        }

        let buf_len = (max_len as usize) + 2;
        let mut buf = vec![0u16; buf_len];
        let mut names = Vec::with_capacity(count as usize);
        for idx in 0..count {
            let mut len = buf.len() as u32;
            // SAFETY: Reuses properly sized UTF-16 buffer for each subkey name.
            let er = unsafe {
                RegEnumKeyExW(
                    hkey,
                    idx,
                    buf.as_mut_ptr(),
                    &mut len,
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                    ptr::null_mut(),
                )
            };
            if er == ERROR_SUCCESS && len > 0 {
                names.push(String::from_utf16_lossy(&buf[..len as usize]));
            }
        }
        names
    }

    pub(crate) fn read_reg_string(hkey: HKEY, value_name: &str) -> Option<String> {
        let name_w: Vec<u16> = value_name
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        let mut val_type: u32 = 0;
        let mut cb_data: u32 = 0;
        // SAFETY: Probes string value byte size.
        let rc1 = unsafe {
            RegQueryValueExW(
                hkey,
                name_w.as_ptr(),
                ptr::null_mut(),
                &mut val_type,
                ptr::null_mut(),
                &mut cb_data,
            )
        };
        if rc1 != ERROR_SUCCESS || cb_data == 0 || (val_type != REG_SZ && val_type != REG_EXPAND_SZ)
        {
            return None;
        }
        let mut bytes = vec![0u8; cb_data as usize + 2];
        let mut actual = cb_data;
        // SAFETY: `bytes` holds at least `cb_data` bytes.
        let rc2 = unsafe {
            RegQueryValueExW(
                hkey,
                name_w.as_ptr(),
                ptr::null_mut(),
                &mut val_type,
                bytes.as_mut_ptr(),
                &mut actual,
            )
        };
        if rc2 != ERROR_SUCCESS {
            return None;
        }
        let (chunks, _) = bytes[..actual as usize].as_chunks::<2>();
        let words: Vec<u16> = chunks.iter().map(|c| u16::from_le_bytes(*c)).collect();
        let s = String::from_utf16_lossy(&words)
            .trim_end_matches('\0')
            .trim()
            .to_string();
        if s.is_empty() { None } else { Some(s) }
    }

    /// Raw value bytes of any type (e.g. REG_QWORD / REG_BINARY sizes), at most 4 KiB.
    pub(crate) fn read_reg_bytes(hkey: HKEY, value_name: &str) -> Option<Vec<u8>> {
        let name_w: Vec<u16> = value_name
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        let mut val_type: u32 = 0;
        let mut cb_data: u32 = 0;
        // SAFETY: Probes value byte size.
        let rc1 = unsafe {
            RegQueryValueExW(
                hkey,
                name_w.as_ptr(),
                ptr::null_mut(),
                &mut val_type,
                ptr::null_mut(),
                &mut cb_data,
            )
        };
        if rc1 != ERROR_SUCCESS || cb_data == 0 || cb_data > 4096 {
            return None;
        }
        let mut bytes = vec![0u8; cb_data as usize];
        let mut actual = cb_data;
        // SAFETY: `bytes` holds `cb_data` bytes.
        let rc2 = unsafe {
            RegQueryValueExW(
                hkey,
                name_w.as_ptr(),
                ptr::null_mut(),
                &mut val_type,
                bytes.as_mut_ptr(),
                &mut actual,
            )
        };
        if rc2 != ERROR_SUCCESS {
            return None;
        }
        bytes.truncate(actual as usize);
        Some(bytes)
    }

    pub(crate) fn read_reg_dword(hkey: HKEY, value_name: &str) -> Option<u32> {
        let name_w: Vec<u16> = value_name
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();
        let mut val_type: u32 = 0;
        let mut data: u32 = 0;
        let mut cb_data: u32 = std::mem::size_of::<u32>() as u32;
        // SAFETY: Fixed 4-byte u32 stack target matching REG_DWORD.
        let rc = unsafe {
            RegQueryValueExW(
                hkey,
                name_w.as_ptr(),
                ptr::null_mut(),
                &mut val_type,
                (&mut data as *mut u32).cast(),
                &mut cb_data,
            )
        };
        if rc == ERROR_SUCCESS && val_type == REG_DWORD {
            Some(data)
        } else {
            None
        }
    }

    pub fn collect_registry_uninstall(
        root: HiveRoot,
        subkey: &str,
        detection_source: &str,
        install_scope: &str,
        observed_at_utc: DateTime<Utc>,
        items: &mut Vec<InstalledSoftwareItemDto>,
        seen: &mut HashSet<(String, String, String, String)>,
    ) {
        let root_h = match root {
            HiveRoot::LocalMachine => HKEY_LOCAL_MACHINE,
            HiveRoot::CurrentUser => HKEY_CURRENT_USER,
        };
        let Some(base) = open_key_readonly(root_h, subkey) else {
            return;
        };

        for child in enum_subkeys(base.0) {
            let Some(app_key) = open_key_readonly(base.0, &child) else {
                continue;
            };
            if read_reg_dword(app_key.0, "SystemComponent") == Some(1) {
                continue;
            }
            if let Some(rel) = read_reg_string(app_key.0, "ReleaseType")
                && (rel.eq_ignore_ascii_case("Update")
                    || rel.eq_ignore_ascii_case("Security Update")
                    || rel.eq_ignore_ascii_case("Hotfix"))
            {
                continue;
            }
            let Some(display_name) = read_reg_string(app_key.0, "DisplayName") else {
                continue;
            };
            let publisher = read_reg_string(app_key.0, "Publisher");
            let version = read_reg_string(app_key.0, "DisplayVersion");
            let confidence = if version.is_some() {
                "Verified"
            } else {
                "Partial"
            };
            let key = (
                display_name.to_ascii_lowercase(),
                version.clone().unwrap_or_default().to_ascii_lowercase(),
                detection_source.to_string(),
                install_scope.to_string(),
            );
            if seen.insert(key) {
                items.push(InstalledSoftwareItemDto {
                    display_name,
                    publisher,
                    observed_version_raw: version,
                    detection_source: detection_source.to_string(),
                    install_scope: install_scope.to_string(),
                    confidence_state: confidence.to_string(),
                    observed_at_utc,
                });
            }
        }
    }

    pub fn collect_msix_all_user_store(
        observed_at_utc: DateTime<Utc>,
        items: &mut Vec<InstalledSoftwareItemDto>,
        seen: &mut HashSet<(String, String, String, String)>,
    ) {
        let Some(base) = open_key_readonly(
            HKEY_LOCAL_MACHINE,
            r"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications",
        ) else {
            return;
        };
        for full_name in enum_subkeys(base.0) {
            let Some((name, version, confidence)) = parse_msix_full_name(&full_name) else {
                continue;
            };
            let key = (
                name.to_ascii_lowercase(),
                version.to_ascii_lowercase(),
                "AppxAllUserStore".to_string(),
                "Machine".to_string(),
            );
            if seen.insert(key) {
                items.push(InstalledSoftwareItemDto {
                    display_name: name,
                    publisher: None,
                    observed_version_raw: Some(version),
                    detection_source: "AppxAllUserStore".to_string(),
                    install_scope: "Machine".to_string(),
                    confidence_state: confidence,
                    observed_at_utc,
                });
            }
        }
    }
}

#[cfg(windows)]
use reg_win32::{collect_msix_all_user_store, collect_registry_uninstall};

#[cfg(windows)]
pub(crate) use reg_win32::{
    enum_subkeys, open_key_readonly, read_reg_bytes, read_reg_dword, read_reg_string,
};

#[cfg(not(windows))]
fn collect_registry_uninstall(
    _root: HiveRoot,
    _subkey: &str,
    _detection_source: &str,
    _install_scope: &str,
    _observed_at_utc: DateTime<Utc>,
    _items: &mut Vec<InstalledSoftwareItemDto>,
    _seen: &mut HashSet<(String, String, String, String)>,
) {
}

#[cfg(not(windows))]
fn collect_msix_all_user_store(
    _observed_at_utc: DateTime<Utc>,
    _items: &mut Vec<InstalledSoftwareItemDto>,
    _seen: &mut HashSet<(String, String, String, String)>,
) {
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn msix_full_name_parser_matches_valid_and_rejects_malformed() {
        assert_eq!(
            parse_msix_full_name("Vendor.AppName_2.5.0.0_x64__8wekyb3d8bbwe"),
            Some(("Vendor.AppName".into(), "2.5.0.0".into(), "Verified".into()))
        );
        assert!(parse_msix_full_name("   ").is_none());
        assert!(parse_msix_full_name("NoSegmentsAtAll").is_none());
        assert!(parse_msix_full_name("Vendor.App_1.0.0.0_badarch__8wekyb3d8bbwe").is_none());
        assert!(parse_msix_full_name("Vendor.App_NotAVersion_x64__8wekyb3d8bbwe").is_none());
        assert!(parse_msix_full_name("_1.0.0.0_x64__8wekyb3d8bbwe").is_none());
    }

    #[test]
    fn live_registry_and_portable_rule_collection_completes_cleanly() {
        let temp_dir = std::env::temp_dir();
        let probe_file = temp_dir.join(format!("hive-r3-portable-{}.exe", uuid::Uuid::new_v4()));
        std::fs::write(&probe_file, b"synthetic").unwrap();

        let collector = WindowsSoftwareInventoryCollector::new();
        let snap = collector.collect(
            1,
            &SoftwareInventoryOptions {
                include_current_user_registry: false,
                portable_apps: vec![
                    PortableAppRuleDto {
                        name: "SynthPortableTool".into(),
                        path: probe_file.to_string_lossy().into_owned(),
                    },
                    PortableAppRuleDto {
                        name: "MissingTool".into(),
                        path: temp_dir
                            .join("does-not-exist-tool.exe")
                            .to_string_lossy()
                            .into_owned(),
                    },
                ],
            },
        );
        let _ = std::fs::remove_file(&probe_file);

        assert!(snap.is_complete);
        assert!(
            snap.items
                .iter()
                .any(|i| i.display_name == "SynthPortableTool")
        );
        assert!(!snap.items.iter().any(|i| i.display_name == "MissingTool"));
    }
}
