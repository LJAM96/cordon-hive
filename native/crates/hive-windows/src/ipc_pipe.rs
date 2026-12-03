use std::sync::Arc;

use hive_protocol::constants::{IPC_PROTOCOL_VERSION, MAX_IPC_MESSAGE_BYTES};
use hive_protocol::dto::IpcEnvelope;
use hive_protocol::ipc::{read_envelope, serialize_payload, write_envelope};
use thiserror::Error;

/// Local-only SDDL matching `NamedPipeSecurityFactory.CreateUserPipeSecurity()`:
/// Deny NetworkSid (NU) GA; Allow AuthenticatedUsers (AU) GRGW; Allow LocalSystem (SY) GA; Allow BuiltinAdmins (BA) GA.
pub const USER_PIPE_LOCAL_SDDL: &str = "D:(D;;GA;;;NU)(A;;GRGW;;;AU)(A;;GA;;;SY)(A;;GA;;;BA)";

#[derive(Debug, Error)]
pub enum IpcPipeError {
    #[error("named pipe Win32 error: {0}")]
    Win32(#[from] std::io::Error),
    #[error("IPC framing error: {0}")]
    Framing(#[from] hive_protocol::ipc::IpcFramingError),
    #[error("failed to verify caller Windows SID")]
    UnauthorizedCaller,
}

/// Upper bound on group SIDs captured from a caller token (matches the server's default cap).
pub const MAX_CALLER_GROUP_SIDS: usize = 1024;

/// OS-verified identity of the process connected to the local user pipe, derived exclusively from
/// `ImpersonateNamedPipeClient` (never from client-supplied payloads).
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct CallerIdentity {
    pub sid: String,
    /// Enabled group SIDs from the caller token (deny-only and logon-session SIDs excluded).
    pub group_sids: Vec<String>,
    /// `DOMAIN\user` when the SID can be resolved locally.
    pub account_name: Option<String>,
    /// AD display name ("Luke Mulvaney"), read while impersonating the caller.
    pub display_name: Option<String>,
}

impl CallerIdentity {
    pub fn from_sid(sid: impl Into<String>) -> Self {
        Self {
            sid: sid.into(),
            ..Self::default()
        }
    }
}

pub trait IpcRequestHandler: Send + Sync {
    fn handle(&self, request: IpcEnvelope, caller_sid: &str) -> IpcEnvelope;

    /// Called by the pipe server with the full OS-derived caller identity. Handlers that only need the
    /// SID keep this default, which forwards to [`IpcRequestHandler::handle`].
    fn handle_with_identity(&self, request: IpcEnvelope, caller: &CallerIdentity) -> IpcEnvelope {
        self.handle(request, &caller.sid)
    }
}

pub fn make_error_envelope(correlation_id: &str, code: &str, message: &str) -> IpcEnvelope {
    let payload_json = serialize_payload(&serde_json::json!({
        "code": code,
        "message": message,
    }))
    .unwrap_or_else(|_| {
        r#"{"code":"INTERNAL_ERROR","message":"serialization failed"}"#.to_string()
    });

    IpcEnvelope {
        version: IPC_PROTOCOL_VERSION,
        message_type: "error".to_string(),
        correlation_id: correlation_id.to_string(),
        payload_json,
    }
}

#[cfg(windows)]
mod win32_pipe {
    use std::fs::File;
    use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
    use std::ptr;
    use std::sync::atomic::{AtomicBool, Ordering};

    use windows_sys::Win32::Foundation::{ERROR_PIPE_CONNECTED, INVALID_HANDLE_VALUE, LocalFree};
    use windows_sys::Win32::Security::Authorization::{
        ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW,
        SDDL_REVISION_1,
    };
    use windows_sys::Win32::Security::{
        GetTokenInformation, LookupAccountSidW, PSECURITY_DESCRIPTOR, RevertToSelf,
        SECURITY_ATTRIBUTES, SID_AND_ATTRIBUTES, TOKEN_GROUPS, TOKEN_INFORMATION_CLASS,
        TOKEN_QUERY, TOKEN_USER, TokenGroups, TokenUser,
    };
    use windows_sys::Win32::Storage::FileSystem::{
        CreateFileW, FILE_ATTRIBUTE_NORMAL, FILE_GENERIC_READ, FILE_GENERIC_WRITE,
        FlushFileBuffers, OPEN_EXISTING, PIPE_ACCESS_DUPLEX,
    };
    use windows_sys::Win32::System::Pipes::{
        ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, ImpersonateNamedPipeClient,
        PIPE_READMODE_BYTE, PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE, PIPE_WAIT,
    };
    use windows_sys::Win32::System::Threading::{GetCurrentThread, OpenThreadToken};

    use super::*;

    struct LocalAllocGuard(*mut core::ffi::c_void);
    impl Drop for LocalAllocGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                // SAFETY: Pointer was allocated by ConvertStringSecurityDescriptor* / ConvertSidToStringSidW.
                unsafe { LocalFree(self.0) };
            }
        }
    }

    struct ImpersonationGuard(bool);
    impl Drop for ImpersonationGuard {
        fn drop(&mut self) {
            if self.0 {
                // SAFETY: Reverts thread impersonation started by ImpersonateNamedPipeClient.
                unsafe { RevertToSelf() };
            }
        }
    }

    fn to_pipe_path_wide(pipe_name: &str) -> Vec<u16> {
        let full = if pipe_name.starts_with(r"\\.\pipe\") {
            pipe_name.to_string()
        } else {
            format!(r"\\.\pipe\{}", pipe_name.trim())
        };
        full.encode_utf16().chain(std::iter::once(0)).collect()
    }

    pub struct NamedPipeServer;

    impl NamedPipeServer {
        pub fn run(
            pipe_name: &str,
            handler: Arc<dyn IpcRequestHandler>,
            stop_flag: Arc<AtomicBool>,
        ) -> Result<(), IpcPipeError> {
            let sddl_w: Vec<u16> = USER_PIPE_LOCAL_SDDL
                .encode_utf16()
                .chain(std::iter::once(0))
                .collect();
            let mut psd: PSECURITY_DESCRIPTOR = ptr::null_mut();
            // SAFETY: Valid NUL-terminated SDDL string, frees `psd` via LocalAllocGuard.
            let sddl_ok = unsafe {
                ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    sddl_w.as_ptr(),
                    SDDL_REVISION_1,
                    &mut psd,
                    ptr::null_mut(),
                )
            };
            if sddl_ok == 0 || psd.is_null() {
                return Err(IpcPipeError::Win32(std::io::Error::last_os_error()));
            }
            let _sd_guard = LocalAllocGuard(psd);

            let pipe_w = to_pipe_path_wide(pipe_name);
            let sa = SECURITY_ATTRIBUTES {
                nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
                lpSecurityDescriptor: psd,
                bInheritHandle: 0,
            };

            const MAX_PIPE_INSTANCES: u32 = 8;
            const ERROR_NO_SYSTEM_RESOURCES_CODE: i32 = 1450;
            const ERROR_PIPE_BUSY_CODE: i32 = 231;

            struct PipeSlotGuard(Arc<(std::sync::Mutex<u32>, std::sync::Condvar)>);
            impl Drop for PipeSlotGuard {
                fn drop(&mut self) {
                    let (lock, cvar) = &*self.0;
                    if let Ok(mut active) = lock.lock() {
                        *active = active.saturating_sub(1);
                    }
                    cvar.notify_all();
                }
            }

            let active_slots = Arc::new((std::sync::Mutex::new(0u32), std::sync::Condvar::new()));

            while !stop_flag.load(Ordering::Acquire) {
                {
                    let (lock, cvar) = &*active_slots;
                    let mut guard = lock.lock().unwrap_or_else(|e| e.into_inner());
                    while *guard >= MAX_PIPE_INSTANCES && !stop_flag.load(Ordering::Acquire) {
                        let (next_guard, _) = cvar
                            .wait_timeout(guard, std::time::Duration::from_millis(200))
                            .unwrap_or_else(|e| e.into_inner());
                        guard = next_guard;
                    }
                }
                if stop_flag.load(Ordering::Acquire) {
                    break;
                }

                // SAFETY: Creates local-only named pipe instance with explicit DACL and PIPE_REJECT_REMOTE_CLIENTS.
                let raw_handle = unsafe {
                    CreateNamedPipeW(
                        pipe_w.as_ptr(),
                        PIPE_ACCESS_DUPLEX,
                        PIPE_TYPE_BYTE
                            | PIPE_READMODE_BYTE
                            | PIPE_WAIT
                            | PIPE_REJECT_REMOTE_CLIENTS,
                        MAX_PIPE_INSTANCES,
                        MAX_IPC_MESSAGE_BYTES as u32,
                        MAX_IPC_MESSAGE_BYTES as u32,
                        5_000,
                        &sa,
                    )
                };
                if raw_handle == INVALID_HANDLE_VALUE || raw_handle.is_null() {
                    let err = std::io::Error::last_os_error();
                    if matches!(
                        err.raw_os_error(),
                        Some(ERROR_PIPE_BUSY_CODE | ERROR_NO_SYSTEM_RESOURCES_CODE)
                    ) {
                        std::thread::sleep(std::time::Duration::from_millis(50));
                        continue;
                    }
                    return Err(IpcPipeError::Win32(err));
                }

                // SAFETY: Valid pipe handle created above; OwnedHandle closes it deterministically.
                let owned = unsafe { OwnedHandle::from_raw_handle(raw_handle) };

                // SAFETY: Waits for client connection on synchronous server instance.
                let conn_ok = unsafe { ConnectNamedPipe(owned.as_raw_handle(), ptr::null_mut()) };
                if conn_ok == 0 {
                    let err = std::io::Error::last_os_error();
                    if err.raw_os_error() != Some(ERROR_PIPE_CONNECTED as i32) {
                        continue;
                    }
                }

                if stop_flag.load(Ordering::Acquire) {
                    // SAFETY: Disconnect dummy wake client cleanly before shutdown.
                    unsafe { DisconnectNamedPipe(owned.as_raw_handle()) };
                    break;
                }

                {
                    let (lock, _) = &*active_slots;
                    let mut guard = lock.lock().unwrap_or_else(|e| e.into_inner());
                    *guard += 1;
                }
                let slot_guard = PipeSlotGuard(Arc::clone(&active_slots));
                let handler_ref = Arc::clone(&handler);
                std::thread::spawn(move || {
                    let _slot_guard = slot_guard;
                    handle_pipe_client(owned, &*handler_ref);
                });
            }

            let _ = pipe_name;
            Ok(())
        }

        pub fn wake_accept_loop(pipe_name: &str) {
            let pipe_w = to_pipe_path_wide(pipe_name);
            // SAFETY: Best-effort client touch to unblock ConnectNamedPipe when shutting down.
            let h = unsafe {
                CreateFileW(
                    pipe_w.as_ptr(),
                    FILE_GENERIC_READ | FILE_GENERIC_WRITE,
                    0,
                    ptr::null(),
                    OPEN_EXISTING,
                    FILE_ATTRIBUTE_NORMAL,
                    ptr::null_mut(),
                )
            };
            if h != INVALID_HANDLE_VALUE && !h.is_null() {
                // SAFETY: Valid file handle opened above.
                let _owned = unsafe { OwnedHandle::from_raw_handle(h) };
            }
        }
    }

    fn handle_pipe_client(owned: OwnedHandle, handler: &dyn IpcRequestHandler) {
        let mut file = File::from(owned);
        let mut cached_identity: Option<CallerIdentity> = None;

        loop {
            match read_envelope(&mut file) {
                Ok(None) => break,
                Ok(Some(req)) => {
                    // Win32 ImpersonateNamedPipeClient requires at least one read on the pipe handle first.
                    let caller = match &cached_identity {
                        Some(identity) => identity.clone(),
                        None => match query_impersonated_caller_identity(file.as_raw_handle()) {
                            Ok(identity) => {
                                cached_identity = Some(identity.clone());
                                identity
                            }
                            Err(_) => {
                                let _ = write_envelope(
                                    &mut file,
                                    &make_error_envelope(
                                        &req.correlation_id,
                                        "UNAUTHORIZED",
                                        "Caller identity could not be verified.",
                                    ),
                                );
                                // SAFETY: Wait for client to drain response before DisconnectNamedPipe.
                                unsafe { FlushFileBuffers(file.as_raw_handle()) };
                                break;
                            }
                        },
                    };

                    let resp = handler.handle_with_identity(req, &caller);
                    if write_envelope(&mut file, &resp).is_err() {
                        break;
                    }
                    // SAFETY: Flush server pipe buffer so client reads the full frame cleanly.
                    unsafe { FlushFileBuffers(file.as_raw_handle()) };
                }
                Err(err) => {
                    let _ = write_envelope(
                        &mut file,
                        &make_error_envelope("", "INVALID_FRAME", &err.to_string()),
                    );
                    // SAFETY: Ensure client receives INVALID_FRAME error prior to disconnect.
                    unsafe { FlushFileBuffers(file.as_raw_handle()) };
                    break;
                }
            }
        }

        // SAFETY: Disconnect pipe session cleanly prior to handle close.
        unsafe { DisconnectNamedPipe(file.as_raw_handle()) };
    }

    type RawSid = *mut core::ffi::c_void;

    const SE_GROUP_ENABLED_FLAG: u32 = 0x0000_0004;
    const SE_GROUP_USE_FOR_DENY_ONLY_FLAG: u32 = 0x0000_0010;
    const SE_GROUP_LOGON_ID_FLAG: u32 = 0xC000_0000;

    /// Reads a token information class into an 8-byte aligned buffer (TOKEN_* structs hold pointers).
    fn read_token_information(
        token: windows_sys::Win32::Foundation::HANDLE,
        class: TOKEN_INFORMATION_CLASS,
    ) -> Option<Vec<u64>> {
        let mut needed: u32 = 0;
        // SAFETY: Size probe; a zero-length buffer is valid and only `needed` is written.
        unsafe { GetTokenInformation(token, class, ptr::null_mut(), 0, &mut needed) };
        if needed == 0 {
            return None;
        }
        let mut buf = vec![0u64; (needed as usize).div_ceil(8)];
        let capacity = (buf.len() * 8) as u32;
        // SAFETY: `buf` provides `capacity >= needed` writable, 8-byte aligned bytes.
        if unsafe {
            GetTokenInformation(token, class, buf.as_mut_ptr().cast(), capacity, &mut needed)
        } == 0
        {
            return None;
        }
        Some(buf)
    }

    /// Converts a binary SID into its `S-1-…` string form.
    ///
    /// # Safety
    /// `sid` must point to a valid SID that stays alive for the duration of the call.
    unsafe fn sid_to_string(sid: RawSid) -> Option<String> {
        let mut sid_w: *mut u16 = ptr::null_mut();
        // SAFETY: Caller guarantees `sid` is valid; output is LocalAlloc'd and freed by the guard.
        if unsafe { ConvertSidToStringSidW(sid, &mut sid_w) } == 0 || sid_w.is_null() {
            return None;
        }
        let _sid_guard = LocalAllocGuard(sid_w.cast());
        let mut len = 0usize;
        // SAFETY: `sid_w` is NUL-terminated and live until `_sid_guard` drops.
        unsafe {
            while len < 256 && *sid_w.add(len) != 0 {
                len += 1;
            }
            Some(String::from_utf16_lossy(std::slice::from_raw_parts(
                sid_w, len,
            )))
        }
    }

    /// Resolves `DOMAIN\user` for display; best effort (uses the local LSA cache for logged-on users).
    ///
    /// # Safety
    /// `sid` must point to a valid SID that stays alive for the duration of the call.
    unsafe fn lookup_account_name(sid: RawSid) -> Option<String> {
        let mut name = [0u16; 256];
        let mut domain = [0u16; 256];
        let mut name_len = name.len() as u32;
        let mut domain_len = domain.len() as u32;
        let mut sid_use = 0;
        // SAFETY: Buffers and lengths are valid; `sid` is valid per the caller contract.
        let ok = unsafe {
            LookupAccountSidW(
                ptr::null(),
                sid,
                name.as_mut_ptr(),
                &mut name_len,
                domain.as_mut_ptr(),
                &mut domain_len,
                &mut sid_use,
            )
        };
        if ok == 0 || name_len == 0 {
            return None;
        }
        let user = String::from_utf16_lossy(&name[..name_len as usize]);
        let domain = String::from_utf16_lossy(&domain[..domain_len as usize]);
        Some(if domain.is_empty() {
            user
        } else {
            format!("{domain}\\{user}")
        })
    }

    fn query_impersonated_caller_identity(
        pipe_handle: windows_sys::Win32::Foundation::HANDLE,
    ) -> Result<CallerIdentity, IpcPipeError> {
        // SAFETY: Impersonates connected named pipe client to obtain OS-verified caller identity.
        if unsafe { ImpersonateNamedPipeClient(pipe_handle) } == 0 {
            return Err(IpcPipeError::UnauthorizedCaller);
        }
        let imp_guard = ImpersonationGuard(true);

        let mut token = ptr::null_mut();
        // SAFETY: Opens impersonation token on current thread (OpenAsSelf = TRUE).
        if unsafe { OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, 1, &mut token) } == 0
            || token.is_null()
        {
            return Err(IpcPipeError::UnauthorizedCaller);
        }
        // SAFETY: Valid token handle opened above.
        let _token_guard = unsafe { OwnedHandle::from_raw_handle(token) };

        // The caller's directory display name is read with the caller's own credentials.
        let display_name = crate::signed_in_users::current_thread_display_name();

        // Token queries are done; revert so SID lookups run as the service account, not the caller.
        drop(imp_guard);

        let user_buf =
            read_token_information(token, TokenUser).ok_or(IpcPipeError::UnauthorizedCaller)?;
        // SAFETY: Buffer is 8-byte aligned and starts with a TOKEN_USER initialized by Win32.
        let user_sid_ptr = unsafe { (*(user_buf.as_ptr().cast::<TOKEN_USER>())).User.Sid };
        // SAFETY: SID points inside `user_buf`, which outlives this call.
        let sid = unsafe { sid_to_string(user_sid_ptr) }.ok_or(IpcPipeError::UnauthorizedCaller)?;
        // SAFETY: As above.
        let account_name = unsafe { lookup_account_name(user_sid_ptr) };

        let mut group_sids = Vec::new();
        if let Some(groups_buf) = read_token_information(token, TokenGroups) {
            let buf_bytes = groups_buf.len() * 8;
            let groups_ptr = groups_buf.as_ptr().cast::<TOKEN_GROUPS>();
            // SAFETY: Buffer is aligned and starts with TOKEN_GROUPS initialized by Win32.
            let count = unsafe { (*groups_ptr).GroupCount } as usize;
            // SAFETY: Address of the flexible `Groups` array within the same allocation.
            let first =
                unsafe { std::ptr::addr_of!((*groups_ptr).Groups) }.cast::<SID_AND_ATTRIBUTES>();
            let header = (first as usize) - (groups_ptr as usize);
            let max_fit =
                buf_bytes.saturating_sub(header) / std::mem::size_of::<SID_AND_ATTRIBUTES>();

            for i in 0..count.min(max_fit) {
                if group_sids.len() >= MAX_CALLER_GROUP_SIDS {
                    break;
                }
                // SAFETY: `i < max_fit` keeps the read inside `groups_buf`.
                let entry = unsafe { &*first.add(i) };
                let attrs = entry.Attributes;
                if attrs & SE_GROUP_ENABLED_FLAG == 0
                    || attrs & SE_GROUP_USE_FOR_DENY_ONLY_FLAG != 0
                    || attrs & SE_GROUP_LOGON_ID_FLAG == SE_GROUP_LOGON_ID_FLAG
                {
                    continue;
                }
                // SAFETY: Entry SID points inside `groups_buf`.
                if let Some(group_sid) = unsafe { sid_to_string(entry.Sid) } {
                    group_sids.push(group_sid);
                }
            }
        }

        Ok(CallerIdentity {
            sid,
            group_sids,
            account_name,
            display_name,
        })
    }

    pub struct NamedPipeClient;

    impl NamedPipeClient {
        pub fn send_request(
            pipe_name: &str,
            request: &IpcEnvelope,
        ) -> Result<IpcEnvelope, IpcPipeError> {
            let pipe_w = to_pipe_path_wide(pipe_name);
            // SAFETY: Opens existing local named pipe instance for client request/response roundtrip.
            let handle = unsafe {
                CreateFileW(
                    pipe_w.as_ptr(),
                    FILE_GENERIC_READ | FILE_GENERIC_WRITE,
                    0,
                    ptr::null(),
                    OPEN_EXISTING,
                    FILE_ATTRIBUTE_NORMAL,
                    ptr::null_mut(),
                )
            };
            if handle == INVALID_HANDLE_VALUE || handle.is_null() {
                return Err(IpcPipeError::Win32(std::io::Error::last_os_error()));
            }
            // SAFETY: Valid handle opened above.
            let mut file = File::from(unsafe { OwnedHandle::from_raw_handle(handle) });
            write_envelope(&mut file, request)?;
            read_envelope(&mut file)?.ok_or_else(|| {
                IpcPipeError::Win32(std::io::Error::new(
                    std::io::ErrorKind::UnexpectedEof,
                    "pipe closed before response",
                ))
            })
        }

        pub fn send_raw_frame(
            pipe_name: &str,
            raw_bytes: &[u8],
        ) -> Result<IpcEnvelope, IpcPipeError> {
            use std::io::Write;
            let pipe_w = to_pipe_path_wide(pipe_name);
            // SAFETY: Opens existing local named pipe instance to test invalid/oversized framing rejection.
            let handle = unsafe {
                CreateFileW(
                    pipe_w.as_ptr(),
                    FILE_GENERIC_READ | FILE_GENERIC_WRITE,
                    0,
                    ptr::null(),
                    OPEN_EXISTING,
                    FILE_ATTRIBUTE_NORMAL,
                    ptr::null_mut(),
                )
            };
            if handle == INVALID_HANDLE_VALUE || handle.is_null() {
                return Err(IpcPipeError::Win32(std::io::Error::last_os_error()));
            }
            // SAFETY: Valid handle opened above.
            let mut file = File::from(unsafe { OwnedHandle::from_raw_handle(handle) });
            file.write_all(raw_bytes)?;
            file.flush()?;
            read_envelope(&mut file)?.ok_or_else(|| {
                IpcPipeError::Win32(std::io::Error::new(
                    std::io::ErrorKind::UnexpectedEof,
                    "pipe closed after invalid frame",
                ))
            })
        }
    }
}

#[cfg(windows)]
pub use win32_pipe::{NamedPipeClient, NamedPipeServer};
