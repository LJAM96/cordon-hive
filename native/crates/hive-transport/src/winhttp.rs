use url::Url;

use crate::TransportError;

#[derive(Debug, Clone)]
pub struct WinHttpConfig {
    /// Production default is `false` (fail closed on non-HTTPS). Only loopback HTTP tests enable this.
    pub allow_insecure_http_for_loopback: bool,
    pub timeout_ms: i32,
}

impl Default for WinHttpConfig {
    fn default() -> Self {
        Self {
            allow_insecure_http_for_loopback: false,
            timeout_ms: 15_000,
        }
    }
}

pub fn validate_endpoint_url(
    api_base_url: &str,
    allow_insecure_http_for_loopback: bool,
) -> Result<Url, TransportError> {
    let url = Url::parse(api_base_url.trim())
        .map_err(|e| TransportError::Configuration(format!("Invalid ApiBaseUrl: {e}")))?;

    match url.scheme() {
        "https" => Ok(url),
        "http" if allow_insecure_http_for_loopback && is_loopback_host(&url) => Ok(url),
        "http" => Err(TransportError::Configuration(
            "HTTPS is required for agent server communication (insecure HTTP rejected).".into(),
        )),
        other => Err(TransportError::Configuration(format!(
            "Unsupported URL scheme '{other}'; HTTPS is required."
        ))),
    }
}

fn is_loopback_host(url: &Url) -> bool {
    matches!(
        url.host_str(),
        Some("localhost") | Some("127.0.0.1") | Some("::1") | Some("[::1]")
    )
}

#[cfg(windows)]
mod win32_http {
    use std::io::Write;
    use std::mem::size_of;
    use std::path::Path;
    use std::ptr;

    use hive_protocol::constants::{API_PREFIX, CORRELATION_ID_HEADER};
    use hive_protocol::dto::{
        AgentSignInReportRequest, AgentSyncResponse, AgentUserSessionRequest,
        AgentWakePermitsResponse, DeploymentEventRequest, DeploymentLeaseResponse,
        EnrollDeviceRequest, EnrollDeviceResponse, HardwareObservationRequest,
        HealthEventBatchRequest, HealthEventBatchResponse, HeartbeatRequest, HeartbeatResponse,
        InventorySnapshotRequest, InventorySnapshotResponse, MetricsBatchRequest,
        MetricsBatchResponse, OsObservationRequest, ProblemDetailsDto, ReportWakeAttemptRequest,
        ReportWakeCapabilityRequest, WakeRequestDto,
    };
    use serde::Serialize;
    use serde::de::DeserializeOwned;
    use url::Url;
    use uuid::Uuid;
    use windows_sys::Win32::Networking::WinHttp::{
        WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_FLAG_SECURE,
        WINHTTP_OPTION_CLIENT_CERT_CONTEXT, WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_QUERY_STATUS_CODE,
        WinHttpCloseHandle, WinHttpConnect, WinHttpOpen, WinHttpOpenRequest,
        WinHttpQueryDataAvailable, WinHttpQueryHeaders, WinHttpReadData, WinHttpReceiveResponse,
        WinHttpSendRequest, WinHttpSetOption, WinHttpSetTimeouts,
    };

    use super::{WinHttpConfig, validate_endpoint_url};
    use crate::pki::find_client_certificate;
    use crate::{AgentTransport, TransportError};

    /// Receives a response body chunk by chunk.
    type BodySink<'a> = dyn FnMut(&[u8]) -> Result<(), TransportError> + 'a;

    struct HInternetGuard(*mut core::ffi::c_void);
    impl Drop for HInternetGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                // SAFETY: HINTERNET was created by WinHttpOpen / Connect / OpenRequest.
                unsafe { WinHttpCloseHandle(self.0) };
            }
        }
    }

    pub struct WinHttpTransport {
        config: WinHttpConfig,
    }

    impl WinHttpTransport {
        pub fn new(config: WinHttpConfig) -> Self {
            Self { config }
        }

        fn send_json<Req: Serialize, Resp: DeserializeOwned>(
            &self,
            api_base_url: &str,
            method: &str,
            relative_path: &str,
            cert_thumbprint: Option<&str>,
            body: Option<&Req>,
        ) -> Result<Resp, TransportError> {
            let bytes =
                self.send_raw_json(api_base_url, method, relative_path, cert_thumbprint, body)?;
            serde_json::from_slice(&bytes).map_err(|e| {
                TransportError::Transient(format!("Failed to parse response JSON: {e}"))
            })
        }

        fn send_json_unit<Req: Serialize>(
            &self,
            api_base_url: &str,
            method: &str,
            relative_path: &str,
            cert_thumbprint: Option<&str>,
            body: Option<&Req>,
        ) -> Result<(), TransportError> {
            let _ =
                self.send_raw_json(api_base_url, method, relative_path, cert_thumbprint, body)?;
            Ok(())
        }

        fn send_raw_json<Req: Serialize>(
            &self,
            api_base_url: &str,
            method: &str,
            relative_path: &str,
            cert_thumbprint: Option<&str>,
            body: Option<&Req>,
        ) -> Result<Vec<u8>, TransportError> {
            self.send_raw(
                api_base_url,
                method,
                relative_path,
                cert_thumbprint,
                body,
                None,
            )
        }

        /// Sends a request. With `success_sink`, a 2xx body is streamed to it (and an empty Vec returned) instead
        /// of being buffered; error bodies are always buffered so their problem details can be reported.
        fn send_raw<Req: Serialize>(
            &self,
            api_base_url: &str,
            method: &str,
            relative_path: &str,
            cert_thumbprint: Option<&str>,
            body: Option<&Req>,
            success_sink: Option<&mut BodySink<'_>>,
        ) -> Result<Vec<u8>, TransportError> {
            let base =
                validate_endpoint_url(api_base_url, self.config.allow_insecure_http_for_loopback)?;
            let full = join_api_path(&base, relative_path)?;
            let is_https = full.scheme() == "https";

            let host = full.host_str().ok_or_else(|| {
                TransportError::Configuration("ApiBaseUrl is missing host name.".into())
            })?;
            let port = full.port_or_known_default().ok_or_else(|| {
                TransportError::Configuration("ApiBaseUrl is missing port.".into())
            })?;

            let mut path_and_query = full.path().to_string();
            if let Some(q) = full.query() {
                path_and_query.push('?');
                path_and_query.push_str(q);
            }

            let has_body = body.is_some();
            let payload = match body {
                Some(b) => serde_json::to_vec(b).map_err(|e| {
                    TransportError::Configuration(format!("JSON serialize failed: {e}"))
                })?,
                None => Vec::new(),
            };

            let ua: Vec<u16> = "CordonHiveAgent-Native/0.1\0".encode_utf16().collect();
            // SAFETY: Initializes WinHTTP session with automatic OS proxy discovery.
            let session = unsafe {
                WinHttpOpen(
                    ua.as_ptr(),
                    WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                    ptr::null(),
                    ptr::null(),
                    0,
                )
            };
            if session.is_null() {
                return Err(TransportError::Transient(format!(
                    "WinHttpOpen failed ({})",
                    std::io::Error::last_os_error()
                )));
            }
            let _session_guard = HInternetGuard(session);

            let t = self.config.timeout_ms.max(1000);
            // SAFETY: Valid WinHTTP session handle.
            let _ = unsafe { WinHttpSetTimeouts(session, t, t, t, t) };

            let host_w: Vec<u16> = host.encode_utf16().chain(std::iter::once(0)).collect();
            // SAFETY: Valid session handle + NUL-terminated hostname.
            let connect = unsafe { WinHttpConnect(session, host_w.as_ptr(), port, 0) };
            if connect.is_null() {
                return Err(TransportError::Transient(format!(
                    "WinHttpConnect failed ({})",
                    std::io::Error::last_os_error()
                )));
            }
            let _connect_guard = HInternetGuard(connect);

            let verb_w: Vec<u16> = method.encode_utf16().chain(std::iter::once(0)).collect();
            let path_w: Vec<u16> = path_and_query
                .encode_utf16()
                .chain(std::iter::once(0))
                .collect();
            let flags = if is_https { WINHTTP_FLAG_SECURE } else { 0 };

            // SAFETY: Valid connect handle + NUL-terminated verb & path. Uses OS Schannel validation (never disabled).
            let request = unsafe {
                WinHttpOpenRequest(
                    connect,
                    verb_w.as_ptr(),
                    path_w.as_ptr(),
                    ptr::null(),
                    ptr::null(),
                    ptr::null_mut(),
                    flags,
                )
            };
            if request.is_null() {
                return Err(TransportError::Transient(format!(
                    "WinHttpOpenRequest failed ({})",
                    std::io::Error::last_os_error()
                )));
            }
            let _req_guard = HInternetGuard(request);

            // Keep `cert_ctx` alive until after the response has been received.
            let cert_ctx = match cert_thumbprint.filter(|s| !s.trim().is_empty()) {
                Some(tp) => Some(find_client_certificate(tp)?),
                None => None,
            };
            let apply_client_cert =
                |ctx: &crate::pki::ClientCertContext| -> Result<(), TransportError> {
                    // SAFETY: Valid request handle; WinHTTP copies/references the CERT_CONTEXT, which outlives the request.
                    let ok = unsafe {
                        WinHttpSetOption(
                            request,
                            WINHTTP_OPTION_CLIENT_CERT_CONTEXT,
                            ctx.ctx.cast(),
                            size_of::<windows_sys::Win32::Security::Cryptography::CERT_CONTEXT>()
                                as u32,
                        )
                    };
                    if ok == 0 {
                        return Err(TransportError::Configuration(format!(
                            "WinHttpSetOption client certificate failed ({})",
                            std::io::Error::last_os_error()
                        )));
                    }
                    Ok(())
                };
            if let Some(ctx) = cert_ctx.as_ref() {
                apply_client_cert(ctx)?;
            }

            let corr_id = Uuid::new_v4().simple().to_string();
            let headers = if has_body {
                format!("Content-Type: application/json\r\n{CORRELATION_ID_HEADER}: {corr_id}\r\n")
            } else {
                format!("{CORRELATION_ID_HEADER}: {corr_id}\r\n")
            };
            let headers_w: Vec<u16> = headers.encode_utf16().collect();

            let (opt_ptr, opt_len) = if payload.is_empty() {
                (ptr::null_mut(), 0)
            } else {
                (payload.as_ptr().cast_mut().cast(), payload.len() as u32)
            };

            // ERROR_WINHTTP_CLIENT_AUTH_CERT_NEEDED: WinHTTP never silently proceeds when the server requests a
            // client certificate. With no certificate configured we explicitly continue without one
            // (WINHTTP_NO_CLIENT_CERT_CONTEXT) and resend on the same handle, per the documented flow.
            const ERROR_WINHTTP_CLIENT_AUTH_CERT_NEEDED: i32 = 12044;
            let mut cert_retry_used = false;
            loop {
                // SAFETY: Sends request with optional UTF-8 JSON buffer; payload length fits u32.
                let sent = unsafe {
                    WinHttpSendRequest(
                        request,
                        headers_w.as_ptr(),
                        headers_w.len() as u32,
                        opt_ptr,
                        opt_len,
                        opt_len,
                        0,
                    )
                };
                // SAFETY: Valid request handle after a successful WinHttpSendRequest.
                let failure = if sent == 0 {
                    Some(("WinHttpSendRequest", std::io::Error::last_os_error()))
                } else if unsafe { WinHttpReceiveResponse(request, ptr::null_mut()) } == 0 {
                    Some(("WinHttpReceiveResponse", std::io::Error::last_os_error()))
                } else {
                    None
                };

                match failure {
                    None => break,
                    Some((_, err))
                        if err.raw_os_error() == Some(ERROR_WINHTTP_CLIENT_AUTH_CERT_NEEDED)
                            && !cert_retry_used =>
                    {
                        cert_retry_used = true;
                        match cert_ctx.as_ref() {
                            Some(ctx) => apply_client_cert(ctx)?,
                            None => {
                                // SAFETY: Valid request handle; NULL/0 is WINHTTP_NO_CLIENT_CERT_CONTEXT.
                                let ok = unsafe {
                                    WinHttpSetOption(
                                        request,
                                        WINHTTP_OPTION_CLIENT_CERT_CONTEXT,
                                        ptr::null_mut(),
                                        0,
                                    )
                                };
                                if ok == 0 {
                                    return Err(TransportError::Configuration(format!(
                                        "WinHttpSetOption(no client certificate) failed ({})",
                                        std::io::Error::last_os_error()
                                    )));
                                }
                            }
                        }
                    }
                    Some((call, err))
                        if err.raw_os_error() == Some(ERROR_WINHTTP_CLIENT_AUTH_CERT_NEEDED) =>
                    {
                        // Server demanded a certificate we could not present: a configuration problem, not transient.
                        return Err(TransportError::Configuration(format!(
                            "{call} failed: server requires a client certificate that was not accepted ({err})"
                        )));
                    }
                    Some((call, err)) => {
                        return Err(TransportError::Transient(format!("{call} failed ({err})")));
                    }
                }
            }

            let mut status_code: u32 = 0;
            let mut status_size: u32 = size_of::<u32>() as u32;
            // SAFETY: Reads HTTP numeric status code header.
            if unsafe {
                WinHttpQueryHeaders(
                    request,
                    WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                    ptr::null(),
                    (&mut status_code as *mut u32).cast(),
                    &mut status_size,
                    ptr::null_mut(),
                )
            } == 0
            {
                return Err(TransportError::Transient(format!(
                    "WinHttpQueryHeaders failed ({})",
                    std::io::Error::last_os_error()
                )));
            }

            let status = status_code as u16;
            if (200..300).contains(&status)
                && let Some(sink) = success_sink
            {
                read_winhttp_body_into(request, sink)?;
                return Ok(Vec::new());
            }
            let response_bytes = read_winhttp_body(request)?;
            if status == 401 || status == 403 {
                return Err(TransportError::UnauthorizedOrForbidden {
                    status,
                    detail: extract_problem_detail(&response_bytes),
                });
            }
            if (400..500).contains(&status) {
                return Err(TransportError::ClientRejected {
                    status,
                    detail: extract_problem_detail(&response_bytes),
                });
            }
            if !(200..300).contains(&status) {
                return Err(TransportError::Transient(format!(
                    "HTTP {status}: {}",
                    extract_problem_detail(&response_bytes)
                )));
            }

            Ok(response_bytes)
        }
    }

    fn join_api_path(base: &Url, relative_path: &str) -> Result<Url, TransportError> {
        let trimmed_base = base.as_str().trim_end_matches('/');
        let rel = format!("{API_PREFIX}/{}", relative_path.trim_start_matches('/'));
        let full = format!("{trimmed_base}{rel}");
        Url::parse(&full)
            .map_err(|e| TransportError::Configuration(format!("Invalid endpoint URL: {e}")))
    }

    fn read_winhttp_body(request: *mut core::ffi::c_void) -> Result<Vec<u8>, TransportError> {
        let mut body = Vec::new();
        read_winhttp_body_into(request, &mut |chunk| {
            body.extend_from_slice(chunk);
            Ok(())
        })?;
        Ok(body)
    }

    fn read_winhttp_body_into(
        request: *mut core::ffi::c_void,
        sink: &mut dyn FnMut(&[u8]) -> Result<(), TransportError>,
    ) -> Result<(), TransportError> {
        loop {
            let mut avail: u32 = 0;
            // SAFETY: Valid request handle after WinHttpReceiveResponse.
            if unsafe { WinHttpQueryDataAvailable(request, &mut avail) } == 0 {
                return Err(TransportError::Transient(format!(
                    "WinHttpQueryDataAvailable failed ({})",
                    std::io::Error::last_os_error()
                )));
            }
            if avail == 0 {
                break;
            }
            let chunk_size = (avail as usize).min(64 * 1024);
            let mut buf = vec![0u8; chunk_size];
            let mut downloaded: u32 = 0;
            // SAFETY: `buf` is valid for `chunk_size` bytes.
            if unsafe {
                WinHttpReadData(
                    request,
                    buf.as_mut_ptr().cast(),
                    chunk_size as u32,
                    &mut downloaded,
                )
            } == 0
            {
                return Err(TransportError::Transient(format!(
                    "WinHttpReadData failed ({})",
                    std::io::Error::last_os_error()
                )));
            }
            if downloaded == 0 {
                break;
            }
            sink(&buf[..downloaded as usize])?;
        }
        Ok(())
    }

    fn extract_problem_detail(bytes: &[u8]) -> String {
        if let Ok(pd) = serde_json::from_slice::<ProblemDetailsDto>(bytes) {
            return pd
                .detail
                .or(pd.title)
                .unwrap_or_else(|| "Server error".to_string());
        }
        String::from_utf8_lossy(bytes).trim().to_string()
    }

    impl AgentTransport for WinHttpTransport {
        fn enroll(
            &self,
            api_base_url: &str,
            request: &EnrollDeviceRequest,
            thumbprint_hint: Option<&str>,
        ) -> Result<EnrollDeviceResponse, TransportError> {
            // Present the device certificate being enrolled: the server requests client certificates on every
            // TLS handshake, and this is the same certificate the PoP signature and pinned thumbprint refer to.
            self.send_json(
                api_base_url,
                "POST",
                "devices/enroll",
                thumbprint_hint,
                Some(request),
            )
        }

        fn send_heartbeat(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            request: &HeartbeatRequest,
        ) -> Result<HeartbeatResponse, TransportError> {
            self.send_json(
                api_base_url,
                "POST",
                "agent/heartbeat",
                cert_thumbprint,
                Some(request),
            )
        }

        fn upload_metrics(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            batch: &MetricsBatchRequest,
        ) -> Result<MetricsBatchResponse, TransportError> {
            self.send_json(
                api_base_url,
                "POST",
                "agent/metrics",
                cert_thumbprint,
                Some(batch),
            )
        }

        fn upload_inventory(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            snapshot: &InventorySnapshotRequest,
        ) -> Result<InventorySnapshotResponse, TransportError> {
            self.send_json(
                api_base_url,
                "PUT",
                "agent/inventory",
                cert_thumbprint,
                Some(snapshot),
            )
        }

        fn fetch_wake_permits(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
        ) -> Result<AgentWakePermitsResponse, TransportError> {
            self.send_json(
                api_base_url,
                "GET",
                "agent/wake-permits",
                cert_thumbprint,
                None::<&()>,
            )
        }

        fn report_wake_attempt(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            wake_request_id: Uuid,
            request: &ReportWakeAttemptRequest,
        ) -> Result<WakeRequestDto, TransportError> {
            self.send_json(
                api_base_url,
                "POST",
                &format!("agent/wake/{wake_request_id}/attempt"),
                cert_thumbprint,
                Some(request),
            )
        }

        fn upload_os_observation(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            obs: &OsObservationRequest,
        ) -> Result<(), TransportError> {
            self.send_json_unit(api_base_url, "PUT", "agent/os", cert_thumbprint, Some(obs))
        }

        fn upload_hardware_observation(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            obs: &HardwareObservationRequest,
        ) -> Result<(), TransportError> {
            self.send_json_unit(
                api_base_url,
                "PUT",
                "agent/hardware",
                cert_thumbprint,
                Some(obs),
            )
        }

        fn report_wake_capability(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            capability: &ReportWakeCapabilityRequest,
        ) -> Result<(), TransportError> {
            self.send_json_unit(
                api_base_url,
                "PUT",
                "agent/wake-capability",
                cert_thumbprint,
                Some(capability),
            )
        }

        fn report_sign_ins(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            report: &AgentSignInReportRequest,
        ) -> Result<(), TransportError> {
            self.send_json_unit(
                api_base_url,
                "PUT",
                "agent/sign-ins",
                cert_thumbprint,
                Some(report),
            )
        }

        fn upload_health_events(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            batch: &HealthEventBatchRequest,
        ) -> Result<HealthEventBatchResponse, TransportError> {
            self.send_json(
                api_base_url,
                "POST",
                "agent/health-events",
                cert_thumbprint,
                Some(batch),
            )
        }

        fn download_update_file(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            file_name: &str,
        ) -> Result<Vec<u8>, TransportError> {
            self.send_raw_json::<()>(
                api_base_url,
                "GET",
                &format!("agent/updates/{file_name}"),
                cert_thumbprint,
                None,
            )
        }

        fn request_user_session(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            request: &AgentUserSessionRequest,
        ) -> Result<serde_json::Value, TransportError> {
            self.send_json(
                api_base_url,
                "POST",
                "agent/user-sessions",
                cert_thumbprint,
                Some(request),
            )
        }

        fn sync_deployments(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
        ) -> Result<AgentSyncResponse, TransportError> {
            self.send_json::<(), _>(api_base_url, "GET", "agent/sync", cert_thumbprint, None)
        }

        fn acquire_deployment_lease(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            target_id: Uuid,
        ) -> Result<DeploymentLeaseResponse, TransportError> {
            self.send_json::<(), _>(
                api_base_url,
                "POST",
                &format!("agent/deployments/{target_id}/lease"),
                cert_thumbprint,
                None,
            )
        }

        fn report_deployment_event(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            target_id: Uuid,
            event: &DeploymentEventRequest,
        ) -> Result<(), TransportError> {
            self.send_json_unit(
                api_base_url,
                "POST",
                &format!("agent/deployments/{target_id}/events"),
                cert_thumbprint,
                Some(event),
            )
        }

        fn download_package(
            &self,
            api_base_url: &str,
            cert_thumbprint: Option<&str>,
            package_id: Uuid,
            destination: &Path,
            max_bytes: u64,
        ) -> Result<u64, TransportError> {
            let file = std::fs::File::create(destination).map_err(|e| {
                TransportError::Transient(format!("create {}: {e}", destination.display()))
            })?;
            let mut writer = std::io::BufWriter::new(file);
            let mut written: u64 = 0;
            let mut sink = |chunk: &[u8]| -> Result<(), TransportError> {
                written += chunk.len() as u64;
                if written > max_bytes {
                    return Err(TransportError::Transient(
                        "package is larger than its signed size".into(),
                    ));
                }
                writer
                    .write_all(chunk)
                    .map_err(|e| TransportError::Transient(format!("write package: {e}")))
            };
            self.send_raw::<()>(
                api_base_url,
                "GET",
                &format!("packages/{package_id}/content"),
                cert_thumbprint,
                None,
                Some(&mut sink),
            )?;
            writer
                .flush()
                .map_err(|e| TransportError::Transient(format!("write package: {e}")))?;
            Ok(written)
        }
    }
}

#[cfg(windows)]
pub use win32_http::WinHttpTransport;

#[cfg(test)]
mod tests {
    use std::io::{Read, Write};
    use std::net::TcpListener;

    use chrono::Utc;
    use hive_protocol::dto::{HeartbeatRequest, HeartbeatResponse};
    use uuid::Uuid;

    use super::*;
    use crate::AgentTransport;

    #[test]
    fn fail_closed_url_validation_rejects_production_http() {
        assert!(validate_endpoint_url("https://hive.lab.local", false).is_ok());
        assert!(validate_endpoint_url("http://hive.lab.local", false).is_err());
        assert!(validate_endpoint_url("http://127.0.0.1:5000", false).is_err());
        assert!(validate_endpoint_url("http://hive.lab.local", true).is_err());
        assert!(validate_endpoint_url("http://127.0.0.1:5000", true).is_ok());
        assert!(validate_endpoint_url("http://localhost:5000", true).is_ok());
    }

    #[cfg(windows)]
    #[test]
    fn winhttp_loopback_sends_correlation_header_and_maps_status_codes() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        let base_url = format!("http://{addr}");

        let ok_body = serde_json::to_string(&HeartbeatResponse {
            policy_revision: 4,
            server_time_utc: Utc::now(),
            next_heartbeat_seconds: 15,
        })
        .unwrap();

        let err_403 =
            r#"{"title":"Forbidden","status":403,"detail":"Device is not active."}"#.to_string();
        let err_400 =
            r#"{"title":"Validation failed","status":400,"detail":"Invalid payload."}"#.to_string();
        let err_500 =
            r#"{"title":"Error","status":500,"detail":"Transient DB outage"}"#.to_string();

        let server_handle = std::thread::spawn(move || {
            let responses = [
                ("200 OK", ok_body),
                ("403 Forbidden", err_403),
                ("400 Bad Request", err_400),
                ("500 Internal Server Error", err_500),
            ];
            let mut captured_headers = Vec::new();
            for (status, body) in responses {
                let (mut stream, _) = listener.accept().unwrap();
                let mut buf = [0u8; 4096];
                let n = stream.read(&mut buf).unwrap();
                let req_text = String::from_utf8_lossy(&buf[..n]).to_string();
                captured_headers.push(req_text);

                let reply = format!(
                    "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
                    body.len()
                );
                stream.write_all(reply.as_bytes()).unwrap();
                stream.flush().unwrap();
            }
            captured_headers
        });

        let transport = WinHttpTransport::new(WinHttpConfig {
            allow_insecure_http_for_loopback: true,
            timeout_ms: 5_000,
        });
        let req = HeartbeatRequest {
            boot_id: Uuid::new_v4(),
            agent_version: "0.1.0".into(),
            capabilities: vec!["p1-heartbeat".into()],
            sessions: Vec::new(),
            hostname: Some("SYNTH-LOOP".into()),
            protected_mode_active: false,
            protected_mode_reason: None,
        };

        let ok = transport.send_heartbeat(&base_url, None, &req).unwrap();
        assert_eq!(ok.policy_revision, 4);

        let e403 = transport.send_heartbeat(&base_url, None, &req).unwrap_err();
        assert!(matches!(
            e403,
            TransportError::UnauthorizedOrForbidden { status: 403, .. }
        ));

        let e400 = transport.send_heartbeat(&base_url, None, &req).unwrap_err();
        assert!(matches!(
            e400,
            TransportError::ClientRejected { status: 400, .. }
        ));

        let e500 = transport.send_heartbeat(&base_url, None, &req).unwrap_err();
        assert!(matches!(e500, TransportError::Transient(_)));

        let requests = server_handle.join().unwrap();
        for raw_req in requests {
            assert!(
                raw_req.to_ascii_lowercase().contains("x-correlation-id:"),
                "missing X-Correlation-Id header in:\n{raw_req}"
            );
        }
    }
}
