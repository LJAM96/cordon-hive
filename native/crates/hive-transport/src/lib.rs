pub mod pki;
pub mod winhttp;

pub use winhttp::WinHttpConfig;
#[cfg(windows)]
pub use winhttp::WinHttpTransport;

use std::collections::{HashMap, VecDeque};
use std::path::Path;
use std::sync::Mutex;

use chrono::Utc;
use hive_protocol::dto::{
    AgentSignInReportRequest, AgentSyncResponse, AgentUserSessionRequest, AgentWakePermitsResponse,
    DeploymentEventRequest, DeploymentLeaseResponse, EnrollDeviceRequest, EnrollDeviceResponse,
    HardwareObservationRequest, HealthEventBatchRequest, HealthEventBatchResponse,
    HeartbeatRequest, HeartbeatResponse, InventorySnapshotRequest, InventorySnapshotResponse,
    MetricsBatchRequest, MetricsBatchResponse, OsObservationRequest, ReportWakeAttemptRequest,
    ReportWakeCapabilityRequest, WakeRelayPermitDto, WakeRequestDto,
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

    /// Hardware inventory (Processor, Graphics, Memory, Disks, Network, System Board): `PUT agent/hardware`.
    fn upload_hardware_observation(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        _obs: &HardwareObservationRequest,
    ) -> Result<(), TransportError> {
        Err(TransportError::Configuration(
            "This transport does not support hardware observations.".into(),
        ))
    }

    /// Reports this machine's Wake-on-LAN capability (`PUT /api/v1/agent/wake-capability`).
    fn report_wake_capability(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        _capability: &ReportWakeCapabilityRequest,
    ) -> Result<(), TransportError> {
        Err(TransportError::Configuration(
            "This transport does not support wake capability reports.".into(),
        ))
    }

    /// Reports the Windows users signed in on this device (`PUT agent/sign-ins`, device auth).
    fn report_sign_ins(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        _report: &AgentSignInReportRequest,
    ) -> Result<(), TransportError> {
        Err(TransportError::Configuration(
            "This transport does not support sign-in reports.".into(),
        ))
    }

    /// Downloads a file from the server's app update feed (`/api/v1/agent/updates/{file_name}`, device auth).
    fn download_update_file(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        _file_name: &str,
    ) -> Result<Vec<u8>, TransportError> {
        Err(TransportError::Configuration(
            "This transport does not support update downloads.".into(),
        ))
    }

    /// Software installs queued for this device (`GET agent/sync`).
    fn sync_deployments(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
    ) -> Result<AgentSyncResponse, TransportError> {
        Err(TransportError::Configuration(
            "This transport does not support software installs.".into(),
        ))
    }

    /// Asks for the exclusive install lease on a target (`POST agent/deployments/{id}/lease`).
    fn acquire_deployment_lease(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        _target_id: Uuid,
    ) -> Result<DeploymentLeaseResponse, TransportError> {
        Err(TransportError::Configuration(
            "This transport does not support software installs.".into(),
        ))
    }

    /// Reports an install state change (`POST agent/deployments/{id}/events`).
    fn report_deployment_event(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        _target_id: Uuid,
        _event: &DeploymentEventRequest,
    ) -> Result<(), TransportError> {
        Err(TransportError::Configuration(
            "This transport does not support software installs.".into(),
        ))
    }

    /// Streams a package (`GET packages/{id}/content`) to `destination`, refusing more than `max_bytes`.
    /// Returns the number of bytes written.
    fn download_package(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        _package_id: Uuid,
        _destination: &Path,
        _max_bytes: u64,
    ) -> Result<u64, TransportError> {
        Err(TransportError::Configuration(
            "This transport does not support package downloads.".into(),
        ))
    }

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
    hardware_observations: Vec<HardwareObservationRequest>,
    wake_capabilities: Vec<ReportWakeCapabilityRequest>,
    sign_in_reports: Vec<AgentSignInReportRequest>,
    health_batches: Vec<HealthEventBatchRequest>,
    user_session_requests: Vec<AgentUserSessionRequest>,
    deployment_sync: Option<AgentSyncResponse>,
    lease_responses: VecDeque<DeploymentLeaseResponse>,
    lease_requests: Vec<Uuid>,
    deployment_events: Vec<(Uuid, DeploymentEventRequest)>,
    packages: HashMap<Uuid, Vec<u8>>,
    package_downloads: usize,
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

    pub fn recorded_hardware_observations(&self) -> Vec<HardwareObservationRequest> {
        self.inner.lock().unwrap().hardware_observations.clone()
    }

    pub fn recorded_wake_capabilities(&self) -> Vec<ReportWakeCapabilityRequest> {
        self.inner.lock().unwrap().wake_capabilities.clone()
    }

    pub fn recorded_sign_in_reports(&self) -> Vec<AgentSignInReportRequest> {
        self.inner.lock().unwrap().sign_in_reports.clone()
    }

    pub fn recorded_os_observations(&self) -> Vec<OsObservationRequest> {
        self.inner.lock().unwrap().os_observations.clone()
    }

    pub fn recorded_health_batches(&self) -> Vec<HealthEventBatchRequest> {
        self.inner.lock().unwrap().health_batches.clone()
    }

    pub fn set_deployment_sync(&self, response: AgentSyncResponse) {
        self.inner.lock().unwrap().deployment_sync = Some(response);
    }

    /// Queues lease answers (used in order); when empty, leases are granted.
    pub fn push_lease_response(&self, response: DeploymentLeaseResponse) {
        self.inner
            .lock()
            .unwrap()
            .lease_responses
            .push_back(response);
    }

    pub fn set_package(&self, package_id: Uuid, bytes: Vec<u8>) {
        self.inner
            .lock()
            .unwrap()
            .packages
            .insert(package_id, bytes);
    }

    pub fn recorded_lease_requests(&self) -> Vec<Uuid> {
        self.inner.lock().unwrap().lease_requests.clone()
    }

    pub fn recorded_deployment_events(&self) -> Vec<(Uuid, DeploymentEventRequest)> {
        self.inner.lock().unwrap().deployment_events.clone()
    }

    pub fn recorded_package_downloads(&self) -> usize {
        self.inner.lock().unwrap().package_downloads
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

    fn upload_hardware_observation(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        obs: &HardwareObservationRequest,
    ) -> Result<(), TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.hardware_observations.push(obs.clone());
        Ok(())
    }

    fn report_wake_capability(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        capability: &ReportWakeCapabilityRequest,
    ) -> Result<(), TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.wake_capabilities.push(capability.clone());
        Ok(())
    }

    fn report_sign_ins(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        report: &AgentSignInReportRequest,
    ) -> Result<(), TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.sign_in_reports.push(report.clone());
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

    fn sync_deployments(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
    ) -> Result<AgentSyncResponse, TransportError> {
        let inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        Ok(inner.deployment_sync.clone().unwrap_or(AgentSyncResponse {
            server_utc: Utc::now(),
            pending_deployments: Vec::new(),
            portable_detections: None,
        }))
    }

    fn acquire_deployment_lease(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        target_id: Uuid,
    ) -> Result<DeploymentLeaseResponse, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.lease_requests.push(target_id);
        Ok(inner
            .lease_responses
            .pop_front()
            .unwrap_or_else(|| DeploymentLeaseResponse {
                granted: true,
                target_id,
                lease_id: Some(Uuid::new_v4()),
                lease_expires_utc: Some(Utc::now() + chrono::TimeDelta::minutes(15)),
                reason_code: "lease_granted".into(),
                message: None,
            }))
    }

    fn report_deployment_event(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        target_id: Uuid,
        event: &DeploymentEventRequest,
    ) -> Result<(), TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.deployment_events.push((target_id, event.clone()));
        Ok(())
    }

    fn download_package(
        &self,
        _api_base_url: &str,
        _cert_thumbprint: Option<&str>,
        package_id: Uuid,
        destination: &Path,
        max_bytes: u64,
    ) -> Result<u64, TransportError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(fail) = &inner.fail_with {
            return Err(map_fake_failure(fail));
        }
        inner.package_downloads += 1;
        let bytes = inner.packages.get(&package_id).cloned().ok_or_else(|| {
            TransportError::ClientRejected {
                status: 404,
                detail: "package not found".into(),
            }
        })?;
        if bytes.len() as u64 > max_bytes {
            return Err(TransportError::Transient(
                "package larger than expected".into(),
            ));
        }
        std::fs::write(destination, &bytes)
            .map_err(|e| TransportError::Transient(format!("write package: {e}")))?;
        Ok(bytes.len() as u64)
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
