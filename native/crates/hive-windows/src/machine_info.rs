use chrono::{DateTime, Utc};
use hive_protocol::dto::ObservedSessionDto;
use sha2::{Digest, Sha256};
use uuid::Uuid;

#[derive(Debug, Clone)]
pub struct MachineInfoSnapshot {
    pub hostname: String,
    pub boot_id: Uuid,
    pub os_version: String,
    pub current_session_id: i32,
    pub captured_at_utc: DateTime<Utc>,
    pub observed_sessions: Vec<ObservedSessionDto>,
}

/// Computes the deterministic BootId matching `WindowsMachineInfoProvider.ComputeDeterministicBootId`
/// in C# (`cordon-hive-boot:{HOST_UPPER}:{rounded_ticks}` hashed via SHA-256 -> .NET mixed-endian GUID).
pub fn compute_deterministic_boot_id(
    hostname: &str,
    now_utc: DateTime<Utc>,
    uptime_ms: u64,
) -> Uuid {
    const DOTNET_UNIX_EPOCH_TICKS: i128 = 621_355_968_000_000_000;
    const TICKS_PER_MS: i128 = 10_000;
    const BUCKET_TICKS: i128 = 100_000_000; // 10 seconds

    let utc_ticks = DOTNET_UNIX_EPOCH_TICKS
        + (i128::from(now_utc.timestamp()) * 10_000_000)
        + i128::from(now_utc.timestamp_subsec_nanos() / 100);
    let raw_boot_ticks = utc_ticks - (i128::from(uptime_ms) * TICKS_PER_MS);
    let rounded_boot_ticks =
        ((raw_boot_ticks as f64 / BUCKET_TICKS as f64).round() as i64) * (BUCKET_TICKS as i64);

    let seed = format!(
        "cordon-hive-boot:{}:{}",
        hostname.to_ascii_uppercase(),
        rounded_boot_ticks
    );
    let digest = Sha256::digest(seed.as_bytes());
    let mut guid_bytes = [0u8; 16];
    guid_bytes.copy_from_slice(&digest[..16]);
    Uuid::from_bytes_le(guid_bytes)
}

#[derive(Debug, Default, Clone)]
pub struct WindowsMachineInfoProvider;

impl WindowsMachineInfoProvider {
    pub fn new() -> Self {
        Self
    }

    pub fn get_machine_info(&self) -> MachineInfoSnapshot {
        let now_utc = Utc::now();
        let uptime_ms = get_tick_count_64();
        let hostname = get_hostname();
        let boot_id = compute_deterministic_boot_id(&hostname, now_utc, uptime_ms);
        let session_id = get_current_session_id();
        let observed_sessions = enumerate_observed_sessions(session_id, now_utc);
        let os_version = format!("{} {}", std::env::consts::OS, std::env::consts::ARCH);

        MachineInfoSnapshot {
            hostname,
            boot_id,
            os_version,
            current_session_id: session_id,
            captured_at_utc: now_utc,
            observed_sessions,
        }
    }
}

#[cfg(windows)]
fn get_tick_count_64() -> u64 {
    // SAFETY: GetTickCount64 takes no pointers and cannot fail.
    unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() }
}

#[cfg(not(windows))]
fn get_tick_count_64() -> u64 {
    0
}

#[cfg(windows)]
fn get_hostname() -> String {
    use windows_sys::Win32::System::SystemInformation::{
        ComputerNameDnsHostname, GetComputerNameExW,
    };
    let mut buf = [0u16; 260];
    let mut len = buf.len() as u32;
    // SAFETY: buf is a valid mutable UTF-16 buffer of size `len` chars.
    let ok = unsafe { GetComputerNameExW(ComputerNameDnsHostname, buf.as_mut_ptr(), &mut len) };
    if ok != 0 && len > 0 {
        return String::from_utf16_lossy(&buf[..len as usize]);
    }
    std::env::var("COMPUTERNAME").unwrap_or_else(|_| "UNKNOWN".to_string())
}

#[cfg(not(windows))]
fn get_hostname() -> String {
    "UNKNOWN".to_string()
}

#[cfg(windows)]
fn get_current_session_id() -> i32 {
    use windows_sys::Win32::System::RemoteDesktop::ProcessIdToSessionId;
    use windows_sys::Win32::System::Threading::GetCurrentProcessId;
    let mut session_id = 0u32;
    // SAFETY: GetCurrentProcessId and ProcessIdToSessionId use valid stack pointer.
    let ok = unsafe { ProcessIdToSessionId(GetCurrentProcessId(), &mut session_id) };
    if ok != 0 { session_id as i32 } else { 0 }
}

#[cfg(not(windows))]
fn get_current_session_id() -> i32 {
    0
}

#[cfg(windows)]
fn enumerate_observed_sessions(
    fallback_session_id: i32,
    now_utc: DateTime<Utc>,
) -> Vec<ObservedSessionDto> {
    use std::ptr;
    use windows_sys::Win32::System::RemoteDesktop::{
        WTS_CURRENT_SERVER_HANDLE, WTS_SESSION_INFOW, WTSEnumerateSessionsW, WTSFreeMemory,
    };

    struct WtsGuard(*mut WTS_SESSION_INFOW);
    impl Drop for WtsGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                // SAFETY: Pointer was allocated by WTSEnumerateSessionsW and is non-null.
                unsafe { WTSFreeMemory(self.0.cast()) };
            }
        }
    }

    let mut sessions = Vec::new();
    let mut raw_ptr: *mut WTS_SESSION_INFOW = ptr::null_mut();
    let mut count: u32 = 0;

    // SAFETY: WTSEnumerateSessionsW initializes `raw_ptr` and `count` on success; WtsGuard frees it.
    let ok =
        unsafe { WTSEnumerateSessionsW(WTS_CURRENT_SERVER_HANDLE, 0, 1, &mut raw_ptr, &mut count) };
    let _guard = WtsGuard(raw_ptr);

    if ok != 0 && !raw_ptr.is_null() && count > 0 {
        // SAFETY: Win32 guarantees `count` contiguous WTS_SESSION_INFOW structs.
        let slice = unsafe { std::slice::from_raw_parts(raw_ptr, count as usize) };
        for info in slice {
            let station = read_wide_ptr(info.pWinStationName);
            if info.SessionId == 0 && station.eq_ignore_ascii_case("Services") {
                continue;
            }
            // Skip Listen(6), Reset(7), Down(8), Init(9) matching WindowsMachineInfoProvider.ShouldSkipSession.
            if matches!(info.State, 6..=9) {
                continue;
            }

            sessions.push(ObservedSessionDto {
                session_id: info.SessionId as i32,
                user_sid: None,
                session_state: map_wts_state(info.State).to_string(),
                observed_at_utc: now_utc,
            });
        }
    }

    if sessions.is_empty() {
        sessions.push(ObservedSessionDto {
            session_id: fallback_session_id,
            user_sid: None,
            session_state: "Active".to_string(),
            observed_at_utc: now_utc,
        });
    }

    sessions
}

#[cfg(windows)]
fn read_wide_ptr(ptr: *const u16) -> String {
    if ptr.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    // SAFETY: pWinStationName from WTS is NUL-terminated UTF-16 while WtsGuard is alive.
    unsafe {
        while len < 512 && *ptr.add(len) != 0 {
            len += 1;
        }
        String::from_utf16_lossy(std::slice::from_raw_parts(ptr, len))
    }
}

#[cfg(windows)]
fn map_wts_state(state: i32) -> &'static str {
    match state {
        0 => "Active",
        1 => "Connected",
        2 => "ConnectQuery",
        3 => "Shadow",
        4 => "Disconnected",
        5 => "Idle",
        _ => "Unknown",
    }
}

#[cfg(not(windows))]
fn enumerate_observed_sessions(
    fallback_session_id: i32,
    now_utc: DateTime<Utc>,
) -> Vec<ObservedSessionDto> {
    vec![ObservedSessionDto {
        session_id: fallback_session_id,
        user_sid: None,
        session_state: "Active".to_string(),
        observed_at_utc: now_utc,
    }]
}

#[cfg(test)]
mod tests {
    use chrono::TimeZone;

    use super::*;

    #[test]
    fn deterministic_boot_id_is_stable_within_10s_bucket_and_ignores_case() {
        let t1 = Utc.with_ymd_and_hms(2026, 1, 1, 0, 0, 12).unwrap();
        let t2 = Utc.with_ymd_and_hms(2026, 1, 1, 0, 0, 13).unwrap();
        let a = compute_deterministic_boot_id("synth-lab-01", t1, 50_000);
        let b = compute_deterministic_boot_id("SYNTH-LAB-01", t2, 51_000);
        assert_eq!(a, b);
    }
}
