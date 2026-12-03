//! Windows users signed in on this machine (reported for automatic workstation assignment) and AD display
//! names. Names are read with each user's own logon token, so they come from Active Directory rather than
//! from anything a client could supply.

use chrono::{DateTime, Utc};
use hive_protocol::dto::AgentSignedInUserDto;

/// Only domain/local account SIDs are users; service and well-known SIDs are skipped.
pub fn is_user_account_sid(sid: &str) -> bool {
    sid.len() <= 184 && sid.starts_with("S-1-5-21-")
}

/// FILETIME (100 ns ticks since 1601-01-01 UTC) to UTC; `None` for unset or out-of-range values.
pub fn filetime_to_utc(ticks: i64) -> Option<DateTime<Utc>> {
    const UNIX_EPOCH_TICKS: i64 = 116_444_736_000_000_000;
    if ticks <= UNIX_EPOCH_TICKS {
        return None;
    }
    let since_epoch = ticks - UNIX_EPOCH_TICKS;
    DateTime::from_timestamp(
        since_epoch / 10_000_000,
        ((since_epoch % 10_000_000) * 100) as u32,
    )
}

/// Keeps one entry per (user, logon) and drops non-user SIDs.
pub fn normalize_signed_in_users(users: Vec<AgentSignedInUserDto>) -> Vec<AgentSignedInUserDto> {
    let mut seen = std::collections::HashSet::new();
    users
        .into_iter()
        .filter(|u| is_user_account_sid(&u.user_sid))
        .filter(|u| seen.insert((u.user_sid.to_ascii_uppercase(), u.logon_at_utc)))
        .collect()
}

#[cfg(windows)]
pub use win32::{collect_signed_in_users, current_thread_display_name};

#[cfg(not(windows))]
pub fn collect_signed_in_users() -> Vec<AgentSignedInUserDto> {
    Vec::new()
}

#[cfg(not(windows))]
pub fn current_thread_display_name() -> Option<String> {
    None
}

#[cfg(windows)]
mod win32 {
    use std::ptr;

    use hive_protocol::dto::AgentSignedInUserDto;
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE, LocalFree};
    use windows_sys::Win32::Security::Authentication::Identity::{
        EXTENDED_NAME_FORMAT, GetUserNameExW, NameDisplay, NameSamCompatible,
    };
    use windows_sys::Win32::Security::Authorization::ConvertSidToStringSidW;
    use windows_sys::Win32::Security::{
        GetTokenInformation, ImpersonateLoggedOnUser, RevertToSelf, TOKEN_USER, TokenUser,
    };
    use windows_sys::Win32::System::RemoteDesktop::{
        WTS_CURRENT_SERVER_HANDLE, WTS_SESSION_INFOW, WTSEnumerateSessionsW, WTSFreeMemory,
        WTSINFOW, WTSQuerySessionInformationW, WTSQueryUserToken, WTSSessionInfo,
    };

    use super::{filetime_to_utc, is_user_account_sid, normalize_signed_in_users};

    const WTS_ACTIVE: i32 = 0;
    const WTS_DISCONNECTED: i32 = 4;

    /// AD display name of the user the current thread runs as (including while impersonating).
    pub fn current_thread_display_name() -> Option<String> {
        user_name_ex(NameDisplay)
    }

    fn user_name_ex(format: EXTENDED_NAME_FORMAT) -> Option<String> {
        let mut buf = vec![0u16; 256];
        let mut len = buf.len() as u32;
        // SAFETY: `buf` holds `len` writable UTF-16 units.
        let mut ok = unsafe { GetUserNameExW(format, buf.as_mut_ptr(), &mut len) };
        if ok == 0 && (len as usize) > buf.len() && len < 4096 {
            buf.resize(len as usize + 1, 0);
            len = buf.len() as u32;
            // SAFETY: As above with the larger buffer.
            ok = unsafe { GetUserNameExW(format, buf.as_mut_ptr(), &mut len) };
        }
        if ok == 0 {
            return None;
        }
        let end = (len as usize).min(buf.len());
        let value = String::from_utf16_lossy(&buf[..end]);
        let value = value.trim_end_matches('\0').trim();
        (!value.is_empty()).then(|| value.to_string())
    }

    struct HandleGuard(HANDLE);
    impl Drop for HandleGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                // SAFETY: Handle came from WTSQueryUserToken and is closed once.
                unsafe { CloseHandle(self.0) };
            }
        }
    }

    struct WtsMemory(*mut core::ffi::c_void);
    impl Drop for WtsMemory {
        fn drop(&mut self) {
            if !self.0.is_null() {
                // SAFETY: Allocated by a WTS* API.
                unsafe { WTSFreeMemory(self.0) };
            }
        }
    }

    /// Reverts thread impersonation even if a lookup panics.
    struct RevertGuard;
    impl Drop for RevertGuard {
        fn drop(&mut self) {
            // SAFETY: Ends impersonation on the current thread.
            unsafe { RevertToSelf() };
        }
    }

    fn token_user_sid(token: HANDLE) -> Option<String> {
        let mut needed = 0u32;
        // SAFETY: Size probe with a null buffer.
        unsafe { GetTokenInformation(token, TokenUser, ptr::null_mut(), 0, &mut needed) };
        if needed == 0 {
            return None;
        }
        let mut buf = vec![0u64; (needed as usize).div_ceil(8)];
        let capacity = (buf.len() * 8) as u32;
        // SAFETY: `buf` is 8-byte aligned with `capacity >= needed` bytes.
        if unsafe {
            GetTokenInformation(
                token,
                TokenUser,
                buf.as_mut_ptr().cast(),
                capacity,
                &mut needed,
            )
        } == 0
        {
            return None;
        }
        // SAFETY: Buffer starts with a TOKEN_USER written by Win32.
        let sid = unsafe { (*(buf.as_ptr().cast::<TOKEN_USER>())).User.Sid };
        let mut sid_w: *mut u16 = ptr::null_mut();
        // SAFETY: `sid` points into `buf`; output is LocalAlloc'd and freed below.
        if unsafe { ConvertSidToStringSidW(sid, &mut sid_w) } == 0 || sid_w.is_null() {
            return None;
        }
        let mut len = 0usize;
        // SAFETY: NUL-terminated string from ConvertSidToStringSidW.
        let text = unsafe {
            while len < 256 && *sid_w.add(len) != 0 {
                len += 1;
            }
            String::from_utf16_lossy(std::slice::from_raw_parts(sid_w, len))
        };
        // SAFETY: Frees the LocalAlloc'd SID string.
        unsafe { LocalFree(sid_w.cast()) };
        Some(text)
    }

    fn session_logon_time(session_id: u32) -> Option<i64> {
        let mut buffer: *mut u16 = ptr::null_mut();
        let mut bytes = 0u32;
        // SAFETY: WTS allocates `buffer`; WtsMemory frees it.
        let ok = unsafe {
            WTSQuerySessionInformationW(
                WTS_CURRENT_SERVER_HANDLE,
                session_id,
                WTSSessionInfo,
                &mut buffer,
                &mut bytes,
            )
        };
        let _mem = WtsMemory(buffer.cast());
        if ok == 0 || buffer.is_null() || (bytes as usize) < std::mem::size_of::<WTSINFOW>() {
            return None;
        }
        // SAFETY: The buffer holds a WTSINFOW for WTSSessionInfo.
        Some(unsafe { (*(buffer.cast::<WTSINFOW>())).LogonTime })
    }

    /// Users with an active or disconnected Windows session. Requires LocalSystem (WTSQueryUserToken).
    pub fn collect_signed_in_users() -> Vec<AgentSignedInUserDto> {
        let mut raw: *mut WTS_SESSION_INFOW = ptr::null_mut();
        let mut count = 0u32;
        // SAFETY: WTS allocates `raw` (freed by WtsMemory) holding `count` entries.
        let ok =
            unsafe { WTSEnumerateSessionsW(WTS_CURRENT_SERVER_HANDLE, 0, 1, &mut raw, &mut count) };
        let _mem = WtsMemory(raw.cast());
        if ok == 0 || raw.is_null() {
            return Vec::new();
        }
        // SAFETY: `count` contiguous WTS_SESSION_INFOW entries.
        let sessions = unsafe { std::slice::from_raw_parts(raw, count as usize) };

        let mut users = Vec::new();
        for session in sessions {
            let state = session.State;
            if state != WTS_ACTIVE && state != WTS_DISCONNECTED {
                continue;
            }
            let mut token: HANDLE = ptr::null_mut();
            // SAFETY: Valid out pointer; fails for sessions without a signed-in user.
            if unsafe { WTSQueryUserToken(session.SessionId, &mut token) } == 0 || token.is_null() {
                continue;
            }
            let _token = HandleGuard(token);
            let Some(sid) = token_user_sid(token) else {
                continue;
            };
            if !is_user_account_sid(&sid) {
                continue;
            }

            let (account_name, display_name) = {
                // SAFETY: Impersonates the session user on this thread; RevertGuard ends it.
                if unsafe { ImpersonateLoggedOnUser(token) } != 0 {
                    let _revert = RevertGuard;
                    (user_name_ex(NameSamCompatible), user_name_ex(NameDisplay))
                } else {
                    (None, None)
                }
            };

            users.push(AgentSignedInUserDto {
                user_sid: sid,
                account_name,
                display_name,
                logon_at_utc: session_logon_time(session.SessionId).and_then(filetime_to_utc),
                session_state: if state == WTS_ACTIVE {
                    "Active"
                } else {
                    "Disconnected"
                }
                .to_string(),
            });
        }
        normalize_signed_in_users(users)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn user(sid: &str, logon: Option<DateTime<Utc>>) -> AgentSignedInUserDto {
        AgentSignedInUserDto {
            user_sid: sid.to_string(),
            account_name: None,
            display_name: None,
            logon_at_utc: logon,
            session_state: "Active".to_string(),
        }
    }

    #[test]
    fn filetime_converts_to_utc() {
        // 2024-01-01T00:00:00Z
        let dt = filetime_to_utc(133_485_408_000_000_000).unwrap();
        assert_eq!(dt.to_rfc3339(), "2024-01-01T00:00:00+00:00");
        assert!(filetime_to_utc(0).is_none());
    }

    #[test]
    fn only_user_sids_are_kept_once_per_logon() {
        let t = filetime_to_utc(133_485_408_000_000_000);
        let users = normalize_signed_in_users(vec![
            user("S-1-5-21-1-2-3-1001", t),
            user("s-1-5-21-1-2-3-1001", t),
            user("S-1-5-21-1-2-3-1001", None),
            user("S-1-5-18", t),
            user("S-1-5-90-0-2", t),
        ]);
        assert_eq!(users.len(), 2);
    }
}
