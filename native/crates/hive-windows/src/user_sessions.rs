//! Starting a program on signed-in users' desktops from the SYSTEM service (e.g. reopening the Hive app after the
//! agent has updated it). Each copy runs as that user, with their own environment, never as SYSTEM.

use std::path::Path;

/// Session ids that currently have a process with this image name (case-insensitive), e.g. `Hive.App.exe`.
#[cfg(windows)]
pub fn sessions_running(image_name: &str) -> Vec<u32> {
    use std::mem::size_of;
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW,
        TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::RemoteDesktop::ProcessIdToSessionId;

    let mut sessions = Vec::new();
    // SAFETY: Read-only snapshot; the handle is closed below.
    let snap = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    if snap == INVALID_HANDLE_VALUE || snap.is_null() {
        return sessions;
    }
    // SAFETY: Plain C struct with dwSize set before use.
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = size_of::<PROCESSENTRY32W>() as u32;
    // SAFETY: Valid snapshot handle and sized entry.
    let mut more = unsafe { Process32FirstW(snap, &mut entry) } != 0;
    while more {
        let len = entry
            .szExeFile
            .iter()
            .position(|&c| c == 0)
            .unwrap_or(entry.szExeFile.len());
        if String::from_utf16_lossy(&entry.szExeFile[..len]).eq_ignore_ascii_case(image_name) {
            let mut session = 0u32;
            // SAFETY: Out-parameter is a valid u32.
            if unsafe { ProcessIdToSessionId(entry.th32ProcessID, &mut session) } != 0
                && !sessions.contains(&session)
            {
                sessions.push(session);
            }
        }
        // SAFETY: Same snapshot and entry.
        more = unsafe { Process32NextW(snap, &mut entry) } != 0;
    }
    // SAFETY: Snapshot handle owned here.
    unsafe { CloseHandle(snap) };
    sessions
}

#[cfg(not(windows))]
pub fn sessions_running(_image_name: &str) -> Vec<u32> {
    Vec::new()
}

/// Starts `exe args` in every active (signed-in, connected) user session that doesn't already run it, as that
/// session's user. Returns the sessions it was started in. Requires SYSTEM (SeTcbPrivilege).
#[cfg(windows)]
pub fn launch_in_active_sessions(exe: &Path, args: &str) -> Vec<u32> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
    use windows_sys::Win32::Security::{
        DuplicateTokenEx, SecurityIdentification, TOKEN_ALL_ACCESS, TokenPrimary,
    };
    use windows_sys::Win32::System::Environment::{
        CreateEnvironmentBlock, DestroyEnvironmentBlock,
    };
    use windows_sys::Win32::System::RemoteDesktop::{
        WTS_CURRENT_SERVER_HANDLE, WTS_SESSION_INFOW, WTSActive, WTSEnumerateSessionsW,
        WTSFreeMemory, WTSQueryUserToken,
    };
    use windows_sys::Win32::System::Threading::{
        CREATE_NEW_CONSOLE, CREATE_UNICODE_ENVIRONMENT, CreateProcessAsUserW, PROCESS_INFORMATION,
        STARTUPINFOW,
    };

    let image = exe
        .file_name()
        .map(|n| n.to_string_lossy().into_owned())
        .unwrap_or_default();
    let already = sessions_running(&image);
    let mut started = Vec::new();

    let mut raw: *mut WTS_SESSION_INFOW = std::ptr::null_mut();
    let mut count = 0u32;
    // SAFETY: Out-parameters are valid; the buffer is freed with WTSFreeMemory.
    if unsafe { WTSEnumerateSessionsW(WTS_CURRENT_SERVER_HANDLE, 0, 1, &mut raw, &mut count) } == 0
    {
        return started;
    }
    // SAFETY: WTSEnumerateSessionsW returned `count` entries at `raw`.
    let sessions: Vec<u32> = unsafe { std::slice::from_raw_parts(raw, count as usize) }
        .iter()
        .filter(|s| s.State == WTSActive && s.SessionId != 0)
        .map(|s| s.SessionId)
        .collect();
    // SAFETY: Buffer allocated by WTSEnumerateSessionsW.
    unsafe { WTSFreeMemory(raw.cast()) };

    let application: Vec<u16> = exe.as_os_str().encode_wide().chain([0]).collect();
    let mut desktop: Vec<u16> = "winsta0\\default".encode_utf16().chain([0]).collect();
    for session in sessions.into_iter().filter(|s| !already.contains(s)) {
        let mut user_token: HANDLE = std::ptr::null_mut();
        // SAFETY: Valid out-parameter; requires SeTcbPrivilege (the agent runs as SYSTEM).
        if unsafe { WTSQueryUserToken(session, &mut user_token) } == 0 {
            continue;
        }
        let mut primary: HANDLE = std::ptr::null_mut();
        // SAFETY: `user_token` is a valid token handle.
        let duplicated = unsafe {
            DuplicateTokenEx(
                user_token,
                TOKEN_ALL_ACCESS,
                std::ptr::null(),
                SecurityIdentification,
                TokenPrimary,
                &mut primary,
            )
        } != 0;
        // SAFETY: Owned handle.
        unsafe { CloseHandle(user_token) };
        if !duplicated {
            continue;
        }

        let mut environment: *mut core::ffi::c_void = std::ptr::null_mut();
        // SAFETY: Valid primary token; the block is destroyed below.
        let has_env = unsafe { CreateEnvironmentBlock(&mut environment, primary, 0) } != 0;
        let mut command: Vec<u16> = format!("\"{}\" {}", exe.display(), args)
            .encode_utf16()
            .chain([0])
            .collect();
        // SAFETY: Zeroed C structs with cb set.
        let mut startup: STARTUPINFOW = unsafe { std::mem::zeroed() };
        startup.cb = std::mem::size_of::<STARTUPINFOW>() as u32;
        startup.lpDesktop = desktop.as_mut_ptr();
        // SAFETY: Zeroed out-struct.
        let mut info: PROCESS_INFORMATION = unsafe { std::mem::zeroed() };
        // SAFETY: All pointers are valid NUL-terminated buffers or null; handles are closed below.
        let ok = unsafe {
            CreateProcessAsUserW(
                primary,
                application.as_ptr(),
                command.as_mut_ptr(),
                std::ptr::null(),
                std::ptr::null(),
                0,
                CREATE_UNICODE_ENVIRONMENT | CREATE_NEW_CONSOLE,
                if has_env {
                    environment
                } else {
                    std::ptr::null()
                },
                exe.parent()
                    .map(|p| p.as_os_str().encode_wide().chain([0]).collect::<Vec<u16>>())
                    .as_ref()
                    .map_or(std::ptr::null(), |w| w.as_ptr()),
                &startup,
                &mut info,
            )
        } != 0;
        if has_env {
            // SAFETY: Block from CreateEnvironmentBlock.
            unsafe { DestroyEnvironmentBlock(environment) };
        }
        if ok {
            // SAFETY: Handles returned by CreateProcessAsUserW.
            unsafe {
                CloseHandle(info.hProcess);
                CloseHandle(info.hThread);
            }
            started.push(session);
        }
        // SAFETY: Owned handle.
        unsafe { CloseHandle(primary) };
    }
    started
}

#[cfg(not(windows))]
pub fn launch_in_active_sessions(_exe: &Path, _args: &str) -> Vec<u32> {
    Vec::new()
}
