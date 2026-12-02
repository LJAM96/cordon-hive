pub mod pki;
pub mod winhttp;

pub use winhttp::WinHttpConfig;
#[cfg(windows)]
pub use winhttp::WinHttpTransport;

use std::sync::Mutex;

use chrono::Utc;
use hive_protocol::dto::{
    AgentUserSessionRequest, AgentWakePermitsResponse, EnrollDeviceRequest, EnrollDeviceResponse,
    HealthEventBatchRequest, HealthEventBatchResponse, HeartbeatRequest, HeartbeatResponse,
    InventorySnapshotRequest, InventorySnapshotResponse, MetricsBatchRequest, MetricsBatchResponse,
    OsObservationRequest, ReportWakeAttemptRequest, WakeRelayPermitDto, WakeRequestDto,
};
use thiserror::Error;
use uuid::Uuid;

#[derive(Debug, Error)]
pub enum TransportError {
    #[error("HTTP {status}: unauthorized or forbidden ({detail})")]
    UnauthorizedOrForbidden { status: u16, detail: String },
    #[error("HTTP {status}: client error ({detail})")]
    ClientRejected { status: u16, detail: String },
    #[error("transient transport error: {0}")]
    Transient(String),
    #[error("invalid configuration or PKI state: {0}")]
    Configuration(String),
}

pub trait AgentTransport: Send + Sync {
    fn enroll(
        &self,
        api_base_url: &str,
        request: &EnrollDeviceRequest,
        thumbprint_hint: Option<&str>,
    ) -> Result<EnrollDeviceResponse, TransportError>;

    fn send_heartbeat(
        &self,
        api_base_url: &str,
        cert_thumbprint: Option<&str>,
        request: &HeartbeatRequest,
    ) -> Result<HeartbeatResponse, TransportError>;

    fn upload_metrics(
        &self,
        api_base_url: &str,
        cert_thumbprint: Option<&str>,
        batch: &MetricsBatchRequest,
    ) -> Result<MetricsBatchResponse, TransportError>;

    fn upload_inventory(
        &self,
        api_base_url: &str,
        cert_thumbprint: Option<&str>,
        snapshot: &InventorySnapshotRequest,
    ) -> Result<InventorySnapshotResponse, TransportError>;

    fn fetch_wake_permits(
        &self,
        api_base_url: &str,
        cert_thumbprint: Option<&str>,
    ) -> Result<AgentWakePermitsResponse, TransportError>;

    fn report_wake_attempt(
        &self,
        api_base_url: &str,
        cert_thumbprint: Option<&str>,
        wake_request_id: Uuid,
        request: &ReportWakeAttemptRequest,
    ) -> Result<WakeRequestDto, TransportError>;

    fn upload_os_observation(
        &self,
        api_base_url: &str,
        cert_thumbprint: Option<&str>,
        obs: &OsObservationRequest,
    ) -> Result<(), TransportError>;

    fn upload_health_events(
        &self,
        api_base_url: &str,
        cert_thumbprint: Option<&str>,
        batch: &HealthEventBatchRequest,
    ) -> Result<HealthEventBatchResponse, TransportError>;

    /// Agent-vouched sign-in: asks the server for a session on behalf of the OS-verified pipe caller.
    /// Returns the server's `LoginResponse` JSON verbatim.
    fn request_user_session(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        _request: &AgentUserSessionRequest,
    ) -> Result<serde_json::Value, TransportError> {
        Err(TransportError::Configuration(
            "This transport does not support agent-vouched sign-in.".into(),
        ))
    }
}

#[derive(Default)]
struct FakeInner {
    heartbeats: Vec<HeartbeatRequest>,
    metric_batches: Vec<MetricsBatchRequest>,
    inventories: Vec<InventorySnapshotRequest>,
    wake_permits: Option<AgentWakePermitsResponse>,
    wake_fetch_count: usize,
    wake_attempts: Vec<(Uuid, ReportWakeAttemptRequest)>,
    os_observations: Vec<OsObservationRequest>,
    health_batches: Vec<HealthEventBatchRequest>,
    user_session_requests: Vec<AgentUserSessionRequest>,
    fail_with: Option<FakeFailure>,
    policy_revision: i64,
}

#[derive(Clone)]
pub enum FakeFailure {
    Unauthorized,
    Transient(String),
}

/// Synthetic/test transport (never performs network I/O).
pub struct FakeTransport {
    inner: Mutex<FakeInner>,
}

impl Default for FakeTransport {
    fn default() -> Self {
        Self::new()
    }
}

impl FakeTransport {
    pub fn new() -> Self {
        Self {
            inner: Mutex::new(FakeInner {
                policy_revision: 1,
                ..Default::default()
            }),
        }
    }

    pub fn set_failure(&self, failure: Option<FakeFailure>) {
        self.inner.lock().unwrap().fail_with = failure;
    }

    pub fn recorded_user_session_requests(&self) -> Vec<AgentUserSessionRequest> {
        self.inner.lock().unwrap().user_session_requests.clone()
    }

    pub fn set_wake_permits(&self, response: AgentWakePermitsResponse) {
        self.inner.lock().unwrap().wake_permits = Some(response);
    }

    pub fn recorded_heartbeats(&self) -> Vec<HeartbeatRequest> {
        self.inner.lock().unwrap().heartbeats.clone()
    }

    pub fn recorded_metric_batches(&self) -> Vec<MetricsBatchRequest> {
        self.inner.lock().unwrap().metric_batches.clone()
    }

    pub fn recorded_inventories(&self) -> Vec<InventorySnapshotRequest> {
        self.inner.lock().unwrap().inventories.clone()
    }

    pub fn recorded_wake_attempts(&self) -> Vec<(Uuid, ReportWakeAttemptRequest)> {
        self.inner.lock().unwrap().wake_attempts.clone()
    }

    pub fn recorded_wake_fetch_count(&self) -> usize {
        self.inner.lock().unwrap().wake_fetch_count
    }

    pub fn recorded_os_observations(&self) -> Vec<OsObservationRequest> {
        self.inner.lock().unwrap().os_observations.clone()
    }

    pub fn recorded_health_batches(&self) -> Vec<HealthEventBatchRequest> {
        self.inner.lock().unwrap().health_batches.clone()
    }
}

fn map_fake_failure(fail: &FakeFailure) -> TransportError {
    match fail {
        FakeFailure::Unauthorized => TransportError::UnauthorizedOrForbidden {
            status: 401,
            detail: "fake revoked".to_string(),
        },
        FakeFailure::Transient(msg) => TransportError::Transient(msg.clone()),
    }
}

impl AgentTransport for FakeTransport {
    fn enroll(
        &self,
        _api_base_url: &str,
        _request: &EnrollDeviceRequest,
        _thumbprint_hint: Option<&str>,
    ) -> Result<EnrollDeviceResponse, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.policy_revision += 1;
        Ok(EnrollDeviceResponse {
            device_id: Uuid::new_v4(),
            site_id: "default".to_string(),
            policy_revision: inner.policy_revision,
            enrolled_at_utc: Utc::now(),
        })
    }

    fn send_heartbeat(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        request: &HeartbeatRequest,
    ) -> Result<HeartbeatResponse, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.heartbeats.push(request.clone());
        Ok(HeartbeatResponse {
            policy_revision: inner.policy_revision,
            server_time_utc: Utc::now(),
            next_heartbeat_seconds: 15,
        })
    }

    fn upload_metrics(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        batch: &MetricsBatchRequest,
    ) -> Result<MetricsBatchResponse, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        let count = batch.samples.len() as i32;
        inner.metric_batches.push(batch.clone());
        Ok(MetricsBatchResponse {
            accepted_samples: count,
            duplicate_samples: 0,
            server_time_utc: Utc::now(),
        })
    }

    fn upload_inventory(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        snapshot: &InventorySnapshotRequest,
    ) -> Result<InventorySnapshotResponse, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        let stored_count = snapshot.items.len() as i32;
        inner.inventories.push(snapshot.clone());
        Ok(InventorySnapshotResponse {
            stored_count,
            server_time_utc: Utc::now(),
        })
    }

    fn fetch_wake_permits(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
    ) -> Result<AgentWakePermitsResponse, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        inner.wake_fetch_count += 1;
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        Ok(inner
            .wake_permits
            .clone()
            .unwrap_or(AgentWakePermitsResponse {
                server_utc: Utc::now(),
                permit_signing_public_key_pem: String::new(),
                permits: Vec::<WakeRelayPermitDto>::new(),
            }))
    }

    fn report_wake_attempt(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        wake_request_id: Uuid,
        request: &ReportWakeAttemptRequest,
    ) -> Result<WakeRequestDto, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.wake_attempts.push((wake_request_id, request.clone()));
        Ok(WakeRequestDto {
            wake_request_id,
            target_device_id: Uuid::new_v4(),
            target_hostname: "SYNTH-TARGET".into(),
            site_id: "default".into(),
            state: request.outcome.clone(),
            reason: "wake".into(),
            requested_by_sid: "S-1-5-18".into(),
            assigned_relay_device_id: None,
            created_at_utc: Utc::now(),
            scheduled_for_utc: None,
            expires_at_utc: Utc::now(),
            sent_at_utc: None,
            confirmed_at_utc: None,
            follow_up_rdp_requested: false,
            last_message: request.message.clone(),
        })
    }

    fn upload_os_observation(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        obs: &OsObservationRequest,
    ) -> Result<(), TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.os_observations.push(obs.clone());
        Ok(())
    }

    fn upload_health_events(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        batch: &HealthEventBatchRequest,
    ) -> Result<HealthEventBatchResponse, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        let n = batch.events.len() as i32;
        inner.health_batches.push(batch.clone());
        Ok(HealthEventBatchResponse {
            accepted_events: n,
            duplicate_events: 0,
            alerts_raised: 0,
        })
    }

    fn request_user_session(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        request: &AgentUserSessionRequest,
    ) -> Result<serde_json::Value, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.user_session_requests.push(request.clone());
        Ok(serde_json::json!({
            "accessToken": "fake-access-token",
            "refreshToken": "fake-refresh-token",
            "mustChangePassword": false,
            "user": { "userSid": "hive-user:fake", "displayName": request.account_name, "roles": [] }
        }))
    }
}
