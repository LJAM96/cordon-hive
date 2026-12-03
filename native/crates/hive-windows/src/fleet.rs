use chrono::Utc;
use hive_protocol::dto::{HealthEventBatchRequest, OsObservationRequest, SanitizedHealthEventDto};
use uuid::Uuid;

/// Detects 48-digit BitLocker recovery password pattern (`123456-123456-...-123456`).
pub fn contains_bitlocker_recovery_key(text: &str) -> bool {
    let bytes = text.as_bytes();
    if bytes.len() < 55 {
        return false;
    }
    for i in 0..=bytes.len() - 55 {
        let slice = &bytes[i..i + 55];
        let mut matched = true;
        for group in 0..8 {
            let start = group * 7;
            if !slice[start..start + 6].iter().all(u8::is_ascii_digit) {
                matched = false;
                break;
            }
            if group < 7 && slice[start + 6] != b'-' {
                matched = false;
                break;
            }
        }
        if matched {
            return true;
        }
    }
    false
}

/// Sanitizes an allowlisted batch of health events, rejecting the prohibited `Security` channel fail-closed.
pub fn sanitize_health_events(
    boot_id: Uuid,
    sequence: i64,
    raw_events: Vec<SanitizedHealthEventDto>,
) -> Result<HealthEventBatchRequest, &'static str> {
    let mut sanitized = Vec::with_capacity(raw_events.len());
    for mut ev in raw_events {
        if ev.channel.trim().eq_ignore_ascii_case("Security") {
            return Err("Security event log channel is prohibited and rejected fail-closed.");
        }
        if ev.channel.trim().is_empty() || ev.provider.trim().is_empty() {
            return Err("Health event must specify non-empty channel and provider.");
        }
        if contains_bitlocker_recovery_key(&ev.sanitised_reason) {
            ev.sanitised_reason = "[REDACTED_RECOVERY_MATERIAL]".to_string();
        }
        sanitized.push(ev);
    }

    Ok(HealthEventBatchRequest {
        boot_id,
        sequence,
        log_gap_detected: false,
        gap_reason: None,
        events: sanitized,
    })
}

/// Read-only Windows OS observation collector (`Windows NT\CurrentVersion`, pending reboot flags, scrubbed BitLocker state).
#[derive(Debug, Default)]
pub struct WindowsOsObservationCollector;

impl WindowsOsObservationCollector {
    pub fn new() -> Self {
        Self
    }

    pub fn collect(&self, boot_id: Uuid, sequence: i64) -> OsObservationRequest {
        collect_os_win32(boot_id, sequence)
    }
}

#[cfg(windows)]
fn collect_os_win32(boot_id: Uuid, sequence: i64) -> OsObservationRequest {
    use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;

    use crate::inventory::{open_key_readonly, read_reg_dword, read_reg_string};

    let now_utc = Utc::now();
    let cv = open_key_readonly(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\Microsoft\Windows NT\CurrentVersion",
    );

    let edition = cv.as_ref().and_then(|k| {
        read_reg_string(k.0, "EditionID").or_else(|| read_reg_string(k.0, "ProductName"))
    });
    let display_version = cv
        .as_ref()
        .and_then(|k| read_reg_string(k.0, "DisplayVersion"));
    let build_number = cv
        .as_ref()
        .and_then(|k| read_reg_string(k.0, "CurrentBuildNumber"))
        .and_then(|s| s.parse::<i32>().ok());
    let ubr = cv
        .as_ref()
        .and_then(|k| read_reg_dword(k.0, "UBR"))
        .map(|u| u as i32);

    let cbs_pending = open_key_readonly(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending",
    )
    .is_some();
    let wu_pending = open_key_readonly(
        HKEY_LOCAL_MACHINE,
        r"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired",
    )
    .is_some();

    let architecture = Some(std::env::consts::ARCH.to_ascii_uppercase());
    let confidence = if build_number.is_some() {
        "Partial"
    } else {
        "Unknown"
    };

    OsObservationRequest {
        boot_id,
        sequence,
        observed_at_utc: now_utc,
        edition,
        architecture,
        display_version,
        build_number,
        ubr,
        install_date_utc: None,
        observed_kbs: Vec::new(),
        pending_restart: Some(cbs_pending || wu_pending || file_rename_pending()),
        bit_locker_status: query_system_drive_bitlocker(),
        source: "WindowsRegistry".to_string(),
        confidence: confidence.to_string(),
    }
}

/// `PendingFileRenameOperations` (installers that replace in-use files at next boot).
#[cfg(windows)]
fn file_rename_pending() -> bool {
    use windows_sys::Win32::System::Registry::HKEY_LOCAL_MACHINE;

    use crate::inventory::{open_key_readonly, read_reg_bytes};
    open_key_readonly(
        HKEY_LOCAL_MACHINE,
        r"SYSTEM\CurrentControlSet\Control\Session Manager",
    )
    .and_then(|k| read_reg_bytes(k.0, "PendingFileRenameOperations"))
    .is_some_and(|b| b.iter().any(|&x| x != 0))
}

/// Maps `Win32_EncryptableVolume` ProtectionStatus / ConversionStatus to the server's BitLocker values.
pub fn map_bitlocker_status(
    protection_status: Option<u32>,
    conversion_status: Option<u32>,
) -> &'static str {
    match (protection_status, conversion_status) {
        (Some(1), _) => "Protected",
        // Fully encrypted but protection suspended (e.g. during firmware updates).
        (Some(0), Some(1)) => "Encrypted",
        (Some(0), _) => "Unprotected",
        _ => "Unknown",
    }
}

/// BitLocker state of the system drive. Windows exposes this only through WMI, so this runs one read-only
/// CIM query (numbers only, language independent) with a hard timeout; any failure reports "Unknown".
#[cfg(windows)]
fn query_system_drive_bitlocker() -> String {
    use std::os::windows::process::CommandExt;
    use std::process::{Command, Stdio};
    use std::time::{Duration, Instant};

    const CREATE_NO_WINDOW: u32 = 0x0800_0000;
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".into());
    let powershell = format!(r"{system_root}\System32\WindowsPowerShell\v1.0\powershell.exe");
    let script = "$v = Get-CimInstance -Namespace root/cimv2/security/microsoftvolumeencryption \
                  -ClassName Win32_EncryptableVolume -Filter \"DriveLetter='$env:SystemDrive'\" -ErrorAction Stop; \
                  '{0}|{1}' -f $v.ProtectionStatus, $v.ConversionStatus";
    let Ok(mut child) = Command::new(powershell)
        .args([
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-Command",
            script,
        ])
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW)
        .spawn()
    else {
        return "Unknown".into();
    };

    let deadline = Instant::now() + Duration::from_secs(30);
    loop {
        match child.try_wait() {
            Ok(Some(_)) => break,
            Ok(None) if Instant::now() < deadline => std::thread::sleep(Duration::from_millis(100)),
            _ => {
                let _ = child.kill();
                let _ = child.wait();
                return "Unknown".into();
            }
        }
    }
    let Ok(output) = child.wait_with_output() else {
        return "Unknown".into();
    };
    let text = String::from_utf8_lossy(&output.stdout);
    let mut parts = text.trim().split('|').map(|p| p.trim().parse::<u32>().ok());
    let protection = parts.next().flatten();
    let conversion = parts.next().flatten();
    map_bitlocker_status(protection, conversion).into()
}

#[cfg(not(windows))]
fn collect_os_win32(boot_id: Uuid, sequence: i64) -> OsObservationRequest {
    OsObservationRequest {
        boot_id,
        sequence,
        observed_at_utc: Utc::now(),
        edition: None,
        architecture: None,
        display_version: None,
        build_number: None,
        ubr: None,
        install_date_utc: None,
        observed_kbs: Vec::new(),
        pending_restart: None,
        bit_locker_status: "Unknown".to_string(),
        source: "WindowsRegistry".to_string(),
        confidence: "Unknown".to_string(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bitlocker_status_mapping() {
        assert_eq!(map_bitlocker_status(Some(1), Some(1)), "Protected");
        assert_eq!(map_bitlocker_status(Some(0), Some(1)), "Encrypted");
        assert_eq!(map_bitlocker_status(Some(0), Some(0)), "Unprotected");
        assert_eq!(map_bitlocker_status(Some(2), Some(1)), "Unknown");
        assert_eq!(map_bitlocker_status(None, None), "Unknown");
    }

    #[test]
    fn bitlocker_recovery_key_detector_and_security_channel_fail_closed() {
        let recovery_text = "Key: 123456-123456-123456-123456-123456-123456-123456-123456";
        assert!(contains_bitlocker_recovery_key(recovery_text));
        assert!(!contains_bitlocker_recovery_key("Normal warning log text"));

        let sec_err = sanitize_health_events(
            Uuid::new_v4(),
            1,
            vec![SanitizedHealthEventDto {
                channel: "Security".into(),
                provider: "Microsoft-Windows-Security-Auditing".into(),
                event_id: 4624,
                level: "Information".into(),
                category: "Auth".into(),
                sanitised_reason: "disallowed".into(),
                record_id: 1,
                channel_generation: 1,
                occurred_at_utc: Utc::now(),
                occurrence_count: 1,
            }],
        );
        assert!(sec_err.is_err());

        let clean = sanitize_health_events(
            Uuid::new_v4(),
            2,
            vec![SanitizedHealthEventDto {
                channel: "System".into(),
                provider: "Ntfs".into(),
                event_id: 55,
                level: "Warning".into(),
                category: "Storage".into(),
                sanitised_reason: recovery_text.into(),
                record_id: 2,
                channel_generation: 1,
                occurred_at_utc: Utc::now(),
                occurrence_count: 1,
            }],
        )
        .unwrap();
        assert_eq!(
            clean.events[0].sanitised_reason,
            "[REDACTED_RECOVERY_MATERIAL]"
        );
    }

    #[cfg(windows)]
    #[test]
    fn windows_os_observation_reads_numeric_build_and_ubr() {
        let obs = WindowsOsObservationCollector::new().collect(Uuid::new_v4(), 1);
        assert!(obs.build_number.unwrap_or(0) > 10000);
        assert!(obs.ubr.is_some());
    }
}
