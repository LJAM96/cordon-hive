use std::sync::Arc;

use chrono::{DateTime, Utc};
use hive_protocol::constants::IPC_PROTOCOL_VERSION;
use hive_protocol::dto::{
    AgentUserSessionRequest, IpcAgentStatusResponse, IpcEnvelope, IpcHelloRequest,
    IpcHelloResponse, IpcProtectionLockRequest, IpcProtectionLockResponse,
    IpcResilienceStatusResponse, IpcUserSessionResponse,
};
use hive_protocol::ipc::{deserialize_payload, serialize_payload};
use hive_store::AgentStore;
use hive_transport::TransportError;
use hive_windows::ipc_pipe::{CallerIdentity, IpcRequestHandler, make_error_envelope};
use serde::{Deserialize, Serialize};

pub const REQUEST_USER_SESSION_MESSAGE: &str = "request_user_session";

/// Performs the device-certificate call that vouches for a pipe caller:
/// `(certificate_thumbprint, request) -> server LoginResponse JSON`.
pub type UserSessionRequester = Arc<
    dyn Fn(Option<&str>, &AgentUserSessionRequest) -> Result<serde_json::Value, TransportError>
        + Send
        + Sync,
>;

struct UserSessionBroker {
    api_base_url: String,
    requester: UserSessionRequester,
}

use crate::runtime_state::AgentRuntimeState;

pub const MAINTENANCE_LOCK_CURSOR_KEY: &str = "maintenance_lock";

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MaintenanceLockRecord {
    #[serde(rename = "manualProtectedMode", alias = "active")]
    pub manual_protected_mode: bool,
    pub reason_code: String,
    pub locked_by_sid: Option<String>,
    pub updated_utc: Option<DateTime<Utc>>,
}

pub fn load_maintenance_lock<S: AgentStore + ?Sized>(store: &S) -> Option<MaintenanceLockRecord> {
    let raw = store.get_sync_cursor(MAINTENANCE_LOCK_CURSOR_KEY).ok()??;
    serde_json::from_str::<MaintenanceLockRecord>(&raw).ok()
}

/// Named-pipe IPC handler mirroring `AgentUserIpcWorker` contracts for R3.
pub struct AgentIpcHandler<S: AgentStore + ?Sized> {
    store: Arc<S>,
    runtime_state: Arc<AgentRuntimeState>,
    heartbeat_interval_seconds: i32,
    agent_version: String,
    user_session: Option<UserSessionBroker>,
}

impl<S: AgentStore + ?Sized> AgentIpcHandler<S> {
    pub fn new(
        store: Arc<S>,
        runtime_state: Arc<AgentRuntimeState>,
        heartbeat_interval_seconds: i32,
    ) -> Self {
        Self {
            store,
            runtime_state,
            heartbeat_interval_seconds,
            agent_version: env!("CARGO_PKG_VERSION").to_string(),
            user_session: None,
        }
    }

    /// Enables `request_user_session` (agent-vouched sign-in) against `api_base_url`.
    pub fn with_user_session_requester(
        mut self,
        api_base_url: impl Into<String>,
        requester: UserSessionRequester,
    ) -> Self {
        self.user_session = Some(UserSessionBroker {
            api_base_url: api_base_url.into(),
            requester,
        });
        self
    }

    /// Vouches for the OS-verified pipe caller using this device's certificate. Identity fields come only
    /// from `caller` (impersonation), never from the request payload. Failures here never alter the
    /// agent's own enrollment/revocation state: a 403 means the *user* has no mapped role.
    fn handle_request_user_session(
        &self,
        req: &IpcEnvelope,
        caller: &CallerIdentity,
    ) -> IpcEnvelope {
        let Some(broker) = &self.user_session else {
            return make_error_envelope(
                &req.correlation_id,
                "USER_SESSION_UNAVAILABLE",
                "Agent-vouched sign-in is not configured on this agent.",
            );
        };

        let thumbprint = match self.store.get_device_state() {
            Ok(Some(state)) if state.enrollment_state.eq_ignore_ascii_case("Active") => {
                match state.certificate_thumbprint {
                    Some(tp) if !tp.trim().is_empty() => tp,
                    _ => {
                        return make_error_envelope(
                            &req.correlation_id,
                            "NOT_ENROLLED",
                            "This device has no enrollment certificate.",
                        );
                    }
                }
            }
            Ok(_) => {
                return make_error_envelope(
                    &req.correlation_id,
                    "NOT_ENROLLED",
                    "This device is not actively enrolled with Cordon Hive.",
                );
            }
            Err(err) => {
                return make_error_envelope(
                    &req.correlation_id,
                    "INTERNAL_ERROR",
                    &format!("Failed to read device state: {err}"),
                );
            }
        };

        let request = AgentUserSessionRequest {
            user_sid: caller.sid.clone(),
            account_name: caller.account_name.clone(),
            group_sids: caller.group_sids.clone(),
        };

        match (broker.requester)(Some(&thumbprint), &request) {
            Ok(session) => self.reply_ok(
                req,
                &IpcUserSessionResponse {
                    api_base_url: broker.api_base_url.clone(),
                    session,
                },
            ),
            Err(TransportError::UnauthorizedOrForbidden {
                status: 403,
                detail,
            }) => make_error_envelope(&req.correlation_id, "ACCESS_DENIED", &detail),
            Err(TransportError::UnauthorizedOrForbidden { detail, .. }) => make_error_envelope(
                &req.correlation_id,
                "DEVICE_NOT_TRUSTED",
                &format!("The server rejected this device's certificate: {detail}"),
            ),
            Err(TransportError::ClientRejected { status: 404, .. }) => make_error_envelope(
                &req.correlation_id,
                "USER_SESSION_DISABLED",
                "Agent-vouched sign-in is not enabled on the Cordon Hive server.",
            ),
            Err(TransportError::ClientRejected { detail, .. }) => {
                make_error_envelope(&req.correlation_id, "INVALID_PAYLOAD", &detail)
            }
            Err(TransportError::Transient(detail)) => make_error_envelope(
                &req.correlation_id,
                "SERVER_UNAVAILABLE",
                &format!("Cordon Hive server is unreachable: {detail}"),
            ),
            Err(TransportError::Configuration(detail)) => {
                make_error_envelope(&req.correlation_id, "USER_SESSION_UNAVAILABLE", &detail)
            }
        }
    }

    fn reply_ok<T: Serialize>(&self, req: &IpcEnvelope, payload: &T) -> IpcEnvelope {
        match serialize_payload(payload) {
            Ok(payload_json) => IpcEnvelope {
                version: IPC_PROTOCOL_VERSION,
                message_type: req.message_type.clone(),
                correlation_id: req.correlation_id.clone(),
                payload_json,
            },
            Err(err) => make_error_envelope(
                &req.correlation_id,
                "INTERNAL_ERROR",
                &format!("Failed to serialize IPC payload: {err}"),
            ),
        }
    }

    fn handle_hello(&self, req: &IpcEnvelope, caller_sid: &str) -> IpcEnvelope {
        let parsed: IpcHelloRequest = match deserialize_payload(&req.payload_json) {
            Ok(v) => v,
            Err(err) => {
                return make_error_envelope(
                    &req.correlation_id,
                    "INVALID_PAYLOAD",
                    &format!("Invalid hello payload: {err}"),
                );
            }
        };
        if parsed.client_version <= 0 {
            return make_error_envelope(
                &req.correlation_id,
                "INVALID_PAYLOAD",
                "clientVersion must be positive.",
            );
        }
        let resp = IpcHelloResponse {
            server_version: IPC_PROTOCOL_VERSION,
            agent_version: self.agent_version.clone(),
            authenticated_caller_sid: caller_sid.to_string(),
        };
        self.reply_ok(req, &resp)
    }

    fn handle_get_status(&self, req: &IpcEnvelope) -> IpcEnvelope {
        let now = Utc::now();
        let state = match self.store.get_device_state() {
            Ok(s) => s,
            Err(err) => {
                return make_error_envelope(
                    &req.correlation_id,
                    "INTERNAL_ERROR",
                    &format!("Failed to read device state: {err}"),
                );
            }
        };
        let pending_count = self.store.get_outbound_count().unwrap_or(0) as i32;
        let connectivity_state = self
            .runtime_state
            .derive_connectivity_state(now, self.heartbeat_interval_seconds);
        let (runtime_protected, _) = self.runtime_state.protection_status();
        let last_hb = self
            .runtime_state
            .last_heartbeat_utc()
            .or_else(|| state.as_ref().and_then(|s| s.last_heartbeat_utc));

        let resp = match state {
            Some(s) => IpcAgentStatusResponse {
                device_id: s.device_id,
                enrollment_state: s.enrollment_state,
                connectivity_state,
                last_heartbeat_utc: last_hb,
                policy_revision: s.policy_revision,
                protected_mode_active: s.protected_mode_active || runtime_protected,
                pending_queue_count: pending_count,
            },
            None => IpcAgentStatusResponse {
                device_id: None,
                enrollment_state: "Unenrolled".to_string(),
                connectivity_state,
                last_heartbeat_utc: last_hb,
                policy_revision: 0,
                protected_mode_active: runtime_protected,
                pending_queue_count: pending_count,
            },
        };
        self.reply_ok(req, &resp)
    }

    fn handle_get_local_telemetry(&self, req: &IpcEnvelope) -> IpcEnvelope {
        let now = Utc::now();
        let connectivity_state = self
            .runtime_state
            .derive_connectivity_state(now, self.heartbeat_interval_seconds);
        let resp = self
            .runtime_state
            .build_bounded_local_telemetry(connectivity_state);
        self.reply_ok(req, &resp)
    }

    fn handle_get_protection_lock(&self, req: &IpcEnvelope) -> IpcEnvelope {
        if let Some(lock) = load_maintenance_lock(&*self.store) {
            let resp = IpcProtectionLockResponse {
                protected_mode_active: lock.manual_protected_mode,
                reason_code: lock.reason_code,
                locked_by_sid: lock.locked_by_sid,
                updated_utc: lock.updated_utc,
            };
            return self.reply_ok(req, &resp);
        }

        let (active, reason) = self.runtime_state.protection_status();
        let resp = IpcProtectionLockResponse {
            protected_mode_active: active,
            reason_code: reason.unwrap_or_default(),
            locked_by_sid: None,
            updated_utc: None,
        };
        self.reply_ok(req, &resp)
    }

    fn handle_set_protection_lock(&self, req: &IpcEnvelope, caller_sid: &str) -> IpcEnvelope {
        let parsed: IpcProtectionLockRequest = match deserialize_payload(&req.payload_json) {
            Ok(v) => v,
            Err(err) => {
                return make_error_envelope(
                    &req.correlation_id,
                    "INVALID_PAYLOAD",
                    &format!("Invalid protection lock payload: {err}"),
                );
            }
        };

        let reason_trimmed = parsed.reason_code.trim().to_string();
        if parsed.enable && reason_trimmed.is_empty() {
            return make_error_envelope(
                &req.correlation_id,
                "INVALID_PAYLOAD",
                "reasonCode is required when enabling protection lock.",
            );
        }

        let now = Utc::now();
        // Always derive caller SID from OS impersonation, ignoring any client-supplied claims.
        let lock_record = MaintenanceLockRecord {
            manual_protected_mode: parsed.enable,
            reason_code: reason_trimmed.clone(),
            locked_by_sid: Some(caller_sid.to_string()),
            updated_utc: Some(now),
        };

        if let Ok(json) = serde_json::to_string(&lock_record)
            && let Err(err) = self
                .store
                .save_sync_cursor(MAINTENANCE_LOCK_CURSOR_KEY, &json, now)
        {
            return make_error_envelope(
                &req.correlation_id,
                "INTERNAL_ERROR",
                &format!("Failed to persist protection lock: {err}"),
            );
        }

        if let Ok(Some(mut state)) = self.store.get_device_state() {
            state.protected_mode_active = parsed.enable;
            state.updated_at_utc = now;
            let _ = self.store.save_device_state(&state);
        }

        self.runtime_state.set_protection_lock(
            parsed.enable,
            if parsed.enable {
                Some(reason_trimmed.clone())
            } else {
                None
            },
        );

        let resp = IpcProtectionLockResponse {
            protected_mode_active: parsed.enable,
            reason_code: reason_trimmed,
            locked_by_sid: Some(caller_sid.to_string()),
            updated_utc: Some(now),
        };
        self.reply_ok(req, &resp)
    }

    fn handle_get_resilience_status(&self, req: &IpcEnvelope) -> IpcEnvelope {
        let now = Utc::now();
        let queue_health = match self.store.get_queue_health(now) {
            Ok(q) => q,
            Err(err) => {
                return make_error_envelope(
                    &req.correlation_id,
                    "INTERNAL_ERROR",
                    &format!("Failed to read queue health: {err}"),
                );
            }
        };

        let connectivity_state = self
            .runtime_state
            .derive_connectivity_state(now, self.heartbeat_interval_seconds);
        let (protected_mode, _) = self.runtime_state.protection_status();
        let last_central = self
            .runtime_state
            .last_central_timestamp_utc()
            .or(queue_health.last_successful_sync_utc);

        let (blocked, block_reason) = if connectivity_state != "Online" {
            (
                true,
                Some("Agent is offline; privileged work requires live connectivity.".to_string()),
            )
        } else if protected_mode {
            (
                true,
                Some("Protection lock / maintenance mode is active.".to_string()),
            )
        } else if queue_health.critical_persistence_degraded {
            (
                true,
                queue_health
                    .degraded_reason
                    .clone()
                    .or_else(|| Some("Critical queue persistence is degraded.".to_string())),
            )
        } else {
            (false, None)
        };

        let resp = IpcResilienceStatusResponse {
            connectivity_state,
            last_successful_sync_utc: queue_health.last_successful_sync_utc,
            local_clock_utc: now,
            last_central_timestamp_utc: last_central,
            queue_health,
            privileged_work_blocked: blocked,
            privileged_work_block_reason: block_reason,
        };
        self.reply_ok(req, &resp)
    }
}

impl<S: AgentStore + ?Sized> IpcRequestHandler for AgentIpcHandler<S> {
    fn handle(&self, request: IpcEnvelope, caller_sid: &str) -> IpcEnvelope {
        if request.version != IPC_PROTOCOL_VERSION {
            return make_error_envelope(
                &request.correlation_id,
                "INVALID_PAYLOAD",
                &format!("Unsupported IPC protocol version {}.", request.version),
            );
        }

        match request.message_type.as_str() {
            "hello" => self.handle_hello(&request, caller_sid),
            "get_status" => self.handle_get_status(&request),
            "get_local_telemetry" => self.handle_get_local_telemetry(&request),
            "get_protection_lock" => self.handle_get_protection_lock(&request),
            "set_protection_lock" => self.handle_set_protection_lock(&request, caller_sid),
            "get_resilience_status" => self.handle_get_resilience_status(&request),
            REQUEST_USER_SESSION_MESSAGE => make_error_envelope(
                &request.correlation_id,
                "UNAUTHORIZED",
                "Caller identity is required for request_user_session.",
            ),
            other => make_error_envelope(
                &request.correlation_id,
                "UNSUPPORTED_MESSAGE_TYPE",
                &format!("Message type '{other}' is not supported."),
            ),
        }
    }

    fn handle_with_identity(&self, request: IpcEnvelope, caller: &CallerIdentity) -> IpcEnvelope {
        if request.version == IPC_PROTOCOL_VERSION
            && request.message_type == REQUEST_USER_SESSION_MESSAGE
        {
            return self.handle_request_user_session(&request, caller);
        }
        self.handle(request, &caller.sid)
    }
}

#[cfg(test)]
mod tests {
    use std::sync::Mutex;
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::thread;
    use std::time::Duration;

    use hive_protocol::constants::MAX_IPC_MESSAGE_BYTES;
    use hive_protocol::dto::{
        IpcLocalTelemetryResponse, MetricSampleDto, ProcessEntryDto, ProcessSnapshotDto,
    };
    use hive_protocol::ipc::encode_envelope_frame;
    use hive_store::{AgentDeviceState, SqliteAgentStore};
    use hive_windows::ipc_pipe::{NamedPipeClient, NamedPipeServer};
    use serde_json::Value;
    use tempfile::TempDir;
    use uuid::Uuid;

    use super::*;

    fn req(message_type: &str, payload_json: String) -> IpcEnvelope {
        IpcEnvelope {
            version: IPC_PROTOCOL_VERSION,
            message_type: message_type.to_string(),
            correlation_id: Uuid::new_v4().simple().to_string(),
            payload_json,
        }
    }

    #[test]
    fn windows_named_pipe_roundtrip_enforces_framing_sid_bounds_and_resilience() {
        let dir = TempDir::new().unwrap();
        let db = dir.path().join("ipc-test.db");
        let store = Arc::new(
            SqliteAgentStore::from_file_path(&db, 1000, 16 * 1024 * 1024, 4 * 1024 * 1024).unwrap(),
        );
        store.initialize().unwrap();
        let now = Utc::now();
        store
            .save_device_state(&AgentDeviceState {
                device_id: Some(Uuid::new_v4()),
                site_id: Some("default".into()),
                certificate_thumbprint: None,
                enrollment_state: "Active".into(),
                policy_revision: 7,
                last_heartbeat_utc: Some(now),
                protected_mode_active: false,
                updated_at_utc: now,
            })
            .unwrap();
        store.record_sync_success(now, now).unwrap();

        let runtime_state = Arc::new(AgentRuntimeState::default());
        runtime_state.record_heartbeat(now, now);
        runtime_state.update_sample(MetricSampleDto {
            boot_id: Uuid::new_v4(),
            sample_sequence: 1,
            sampled_at_utc: now,
            cpu_percent: Some(15.0),
            memory_used_percent: Some(45.0),
            memory_used_bytes: Some(4_000_000_000),
            memory_total_bytes: Some(8_000_000_000),
            gpu_percent: None,
            disk_active_percent: None,
        });
        let processes: Vec<ProcessEntryDto> = (0..150)
            .map(|i| ProcessEntryDto {
                image_name: format!("proc-{i}.exe"),
                pid: 2000 + i,
                start_time_utc: Some(now),
                cpu_percent: Some(0.1),
                working_set_bytes: 16_384,
            })
            .collect();
        runtime_state.update_process_snapshot(ProcessSnapshotDto {
            snapshot_id: Uuid::new_v4(),
            sampled_at_utc: now,
            processes,
        });

        let handler = Arc::new(AgentIpcHandler::new(
            Arc::clone(&store),
            Arc::clone(&runtime_state),
            15,
        ));
        let pipe_name = format!("CordonHive.Agent.User.Test.{}", Uuid::new_v4().simple());
        let stop = Arc::new(AtomicBool::new(false));

        let srv_pipe = pipe_name.clone();
        let srv_stop = Arc::clone(&stop);
        let server_thread = thread::spawn(move || {
            NamedPipeServer::run(&srv_pipe, handler, srv_stop).unwrap();
        });

        // Give CreateNamedPipeW a moment to bind before first client connection.
        thread::sleep(Duration::from_millis(80));

        // 1. hello + OS caller SID verification
        let hello_env = req(
            "hello",
            serde_json::to_string(&IpcHelloRequest {
                client_version: 1,
                client_name: "Hive.App.Test".into(),
            })
            .unwrap(),
        );
        let hello_resp = NamedPipeClient::send_request(&pipe_name, &hello_env).unwrap();
        assert_eq!(hello_resp.message_type, "hello");
        let hello_body: IpcHelloResponse = serde_json::from_str(&hello_resp.payload_json).unwrap();
        assert!(hello_body.authenticated_caller_sid.starts_with("S-1-"));

        // 2. get_status
        let status_resp =
            NamedPipeClient::send_request(&pipe_name, &req("get_status", "{}".into())).unwrap();
        let status_body: IpcAgentStatusResponse =
            serde_json::from_str(&status_resp.payload_json).unwrap();
        assert_eq!(status_body.connectivity_state, "Online");
        assert_eq!(status_body.policy_revision, 7);

        // 3. get_local_telemetry bounded to <= 80 processes and <= MAX_IPC_MESSAGE_BYTES
        let tel_resp =
            NamedPipeClient::send_request(&pipe_name, &req("get_local_telemetry", "{}".into()))
                .unwrap();
        let tel_frame = encode_envelope_frame(&tel_resp).unwrap();
        assert!(tel_frame.len() <= 4 + MAX_IPC_MESSAGE_BYTES);
        let tel_body: IpcLocalTelemetryResponse =
            serde_json::from_str(&tel_resp.payload_json).unwrap();
        assert!(
            tel_body
                .latest_process_snapshot
                .as_ref()
                .unwrap()
                .processes
                .len()
                <= 80
        );

        // 4. get_resilience_status unblocked initially, then blocked after set_protection_lock
        let res1 =
            NamedPipeClient::send_request(&pipe_name, &req("get_resilience_status", "{}".into()))
                .unwrap();
        let res1_body: IpcResilienceStatusResponse =
            serde_json::from_str(&res1.payload_json).unwrap();
        assert!(!res1_body.privileged_work_blocked);

        // Include spoofed SID claim in JSON to prove server ignores it and uses OS caller SID.
        let lock_payload =
            r#"{"enable":true,"reasonCode":"maint-window","lockedBySid":"S-1-5-18-SPOOFED"}"#
                .to_string();
        let set_lock =
            NamedPipeClient::send_request(&pipe_name, &req("set_protection_lock", lock_payload))
                .unwrap();
        let set_lock_body: IpcProtectionLockResponse =
            serde_json::from_str(&set_lock.payload_json).unwrap();
        assert!(set_lock_body.protected_mode_active);
        assert_eq!(
            set_lock_body.locked_by_sid.as_deref(),
            Some(hello_body.authenticated_caller_sid.as_str())
        );

        let get_lock =
            NamedPipeClient::send_request(&pipe_name, &req("get_protection_lock", "{}".into()))
                .unwrap();
        let get_lock_body: IpcProtectionLockResponse =
            serde_json::from_str(&get_lock.payload_json).unwrap();
        assert!(get_lock_body.protected_mode_active);
        assert_eq!(get_lock_body.reason_code, "maint-window");

        // Verify C# MaintenanceLock JSON schema compatibility ("manualProtectedMode")
        let cursor_raw = store
            .get_sync_cursor(MAINTENANCE_LOCK_CURSOR_KEY)
            .unwrap()
            .unwrap();
        assert!(cursor_raw.contains("manualProtectedMode"));
        let csharp_lock_json = r#"{"manualProtectedMode":true,"reasonCode":"cs-lock","lockedBySid":"S-1-5-18","updatedUtc":"2026-11-29T00:00:00Z"}"#;
        let parsed_cs: MaintenanceLockRecord = serde_json::from_str(csharp_lock_json).unwrap();
        assert!(parsed_cs.manual_protected_mode);
        assert_eq!(parsed_cs.reason_code, "cs-lock");

        let res2 =
            NamedPipeClient::send_request(&pipe_name, &req("get_resilience_status", "{}".into()))
                .unwrap();
        let res2_body: IpcResilienceStatusResponse =
            serde_json::from_str(&res2.payload_json).unwrap();
        assert!(res2_body.privileged_work_blocked);

        // 5. Unsupported message types
        for unsupported in ["request_eligible_update", "broker_install"] {
            let err_env =
                NamedPipeClient::send_request(&pipe_name, &req(unsupported, "{}".into())).unwrap();
            assert_eq!(err_env.message_type, "error");
            let err_json: Value = serde_json::from_str(&err_env.payload_json).unwrap();
            assert_eq!(err_json["code"], "UNSUPPORTED_MESSAGE_TYPE");
        }

        // 6. Malformed frame lengths: 65537, 0, -1 -> INVALID_FRAME
        for bad_len in [65_537i32, 0i32, -1i32] {
            let err_env =
                NamedPipeClient::send_raw_frame(&pipe_name, &bad_len.to_le_bytes()).unwrap();
            assert_eq!(err_env.message_type, "error");
            let err_json: Value = serde_json::from_str(&err_env.payload_json).unwrap();
            assert_eq!(err_json["code"], "INVALID_FRAME");
        }

        stop.store(true, Ordering::Release);
        NamedPipeServer::wake_accept_loop(&pipe_name);
        server_thread.join().unwrap();
    }

    fn vouch_test_store(
        dir: &TempDir,
        state: Option<(&str, Option<&str>)>,
    ) -> Arc<SqliteAgentStore> {
        let store = Arc::new(
            SqliteAgentStore::from_file_path(
                dir.path().join("vouch.db"),
                1000,
                16 * 1024 * 1024,
                4 * 1024 * 1024,
            )
            .unwrap(),
        );
        store.initialize().unwrap();
        if let Some((enrollment_state, thumbprint)) = state {
            let now = Utc::now();
            store
                .save_device_state(&AgentDeviceState {
                    device_id: Some(Uuid::new_v4()),
                    site_id: Some("default".into()),
                    certificate_thumbprint: thumbprint.map(str::to_string),
                    enrollment_state: enrollment_state.into(),
                    policy_revision: 1,
                    last_heartbeat_utc: Some(now),
                    protected_mode_active: false,
                    updated_at_utc: now,
                })
                .unwrap();
        }
        store
    }

    /// Runs one request against a live pipe server and returns the reply.
    fn send_over_pipe<S: AgentStore + ?Sized + 'static>(
        handler: AgentIpcHandler<S>,
        envelope: IpcEnvelope,
    ) -> IpcEnvelope {
        let pipe_name = format!("CordonHive.Agent.User.Test.{}", Uuid::new_v4().simple());
        let stop = Arc::new(AtomicBool::new(false));
        let srv_pipe = pipe_name.clone();
        let srv_stop = Arc::clone(&stop);
        let handler: Arc<dyn IpcRequestHandler> = Arc::new(handler);
        let server_thread = thread::spawn(move || {
            NamedPipeServer::run(&srv_pipe, handler, srv_stop).unwrap();
        });
        thread::sleep(Duration::from_millis(80));
        let reply = NamedPipeClient::send_request(&pipe_name, &envelope).unwrap();
        stop.store(true, Ordering::Release);
        NamedPipeServer::wake_accept_loop(&pipe_name);
        server_thread.join().unwrap();
        reply
    }

    #[test]
    fn request_user_session_vouches_os_derived_identity_and_relays_session() {
        let dir = TempDir::new().unwrap();
        let store = vouch_test_store(&dir, Some(("Active", Some("THUMB-VOUCH"))));
        type CapturedCall = (Option<String>, AgentUserSessionRequest);
        let captured: Arc<Mutex<Vec<CapturedCall>>> = Arc::new(Mutex::new(Vec::new()));
        let sink = Arc::clone(&captured);

        let handler = AgentIpcHandler::new(store, Arc::new(AgentRuntimeState::default()), 15)
            .with_user_session_requester(
                "https://hive.example.test",
                Arc::new(move |thumb, request| {
                    sink.lock()
                        .unwrap()
                        .push((thumb.map(str::to_string), request.clone()));
                    Ok(serde_json::json!({ "accessToken": "tok", "user": { "roles": ["Examiner"] } }))
                }),
            );

        // Payload tries to claim another identity; it must be ignored in favour of impersonation.
        let spoof = r#"{"userSid":"S-1-5-21-1-2-3-500","groupSids":["S-1-5-32-544"]}"#;
        let reply = send_over_pipe(handler, req(REQUEST_USER_SESSION_MESSAGE, spoof.into()));

        assert_eq!(
            reply.message_type, REQUEST_USER_SESSION_MESSAGE,
            "{}",
            reply.payload_json
        );
        let body: IpcUserSessionResponse = serde_json::from_str(&reply.payload_json).unwrap();
        assert_eq!(body.api_base_url, "https://hive.example.test");
        assert_eq!(body.session["accessToken"], "tok");

        let calls = captured.lock().unwrap();
        assert_eq!(calls.len(), 1);
        let (thumb, request) = &calls[0];
        assert_eq!(thumb.as_deref(), Some("THUMB-VOUCH"));
        assert!(
            request.user_sid.starts_with("S-1-5-"),
            "{}",
            request.user_sid
        );
        assert_ne!(request.user_sid, "S-1-5-21-1-2-3-500");
        // Every interactive token carries at least Everyone / Authenticated Users.
        assert!(!request.group_sids.is_empty());
        assert!(request.group_sids.iter().all(|g| g.starts_with("S-1-")));
        assert!(request.group_sids.contains(&"S-1-1-0".to_string()));
    }

    #[test]
    fn request_user_session_requires_active_enrollment_with_certificate() {
        for state in [
            None,
            Some(("Revoked", Some("THUMB"))),
            Some(("Active", None)),
        ] {
            let dir = TempDir::new().unwrap();
            let store = vouch_test_store(&dir, state);
            let handler = AgentIpcHandler::new(store, Arc::new(AgentRuntimeState::default()), 15)
                .with_user_session_requester(
                    "https://hive.example.test",
                    Arc::new(|_, _| panic!("server must not be called when not enrolled")),
                );
            let reply = send_over_pipe(handler, req(REQUEST_USER_SESSION_MESSAGE, "{}".into()));
            let err: Value = serde_json::from_str(&reply.payload_json).unwrap();
            assert_eq!(err["code"], "NOT_ENROLLED", "state {state:?}");
        }
    }

    #[test]
    fn request_user_session_maps_user_forbidden_without_touching_enrollment() {
        let dir = TempDir::new().unwrap();
        let store = vouch_test_store(&dir, Some(("Active", Some("THUMB"))));
        let handler = AgentIpcHandler::new(
            Arc::clone(&store),
            Arc::new(AgentRuntimeState::default()),
            15,
        )
        .with_user_session_requester(
            "https://hive.example.test",
            Arc::new(|_, _| {
                Err(TransportError::UnauthorizedOrForbidden {
                    status: 403,
                    detail: "No Hive role is mapped".into(),
                })
            }),
        );

        let reply = send_over_pipe(handler, req(REQUEST_USER_SESSION_MESSAGE, "{}".into()));
        let err: Value = serde_json::from_str(&reply.payload_json).unwrap();
        assert_eq!(err["code"], "ACCESS_DENIED");
        assert_eq!(
            store.get_device_state().unwrap().unwrap().enrollment_state,
            "Active"
        );
    }

    #[test]
    fn request_user_session_without_broker_is_unavailable() {
        let dir = TempDir::new().unwrap();
        let store = vouch_test_store(&dir, Some(("Active", Some("THUMB"))));
        let handler = AgentIpcHandler::new(store, Arc::new(AgentRuntimeState::default()), 15);
        let reply = send_over_pipe(handler, req(REQUEST_USER_SESSION_MESSAGE, "{}".into()));
        let err: Value = serde_json::from_str(&reply.payload_json).unwrap();
        assert_eq!(err["code"], "USER_SESSION_UNAVAILABLE");
    }
}
