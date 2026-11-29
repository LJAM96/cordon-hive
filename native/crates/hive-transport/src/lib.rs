pub mod pki;
pub mod winhttp;

pub use winhttp::WinHttpConfig;
#[cfg(windows)]
pub use winhttp::WinHttpTransport;

use std::sync::Mutex;

use chrono::Utc;
use hive_protocol::dto::{
    EnrollDeviceRequest, EnrollDeviceResponse, HeartbeatRequest, HeartbeatResponse,
    MetricsBatchRequest, MetricsBatchResponse,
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
}

#[derive(Default)]
struct FakeInner {
    heartbeats: Vec<HeartbeatRequest>,
    metric_batches: Vec<MetricsBatchRequest>,
    fail_with: Option<FakeFailure>,
    policy_revision: i64,
}

#[derive(Clone)]
pub enum FakeFailure {
    Unauthorized,
    Transient(String),
}

/// R1 synthetic transport (never performs real network I/O).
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

    pub fn recorded_heartbeats(&self) -> Vec<HeartbeatRequest> {
        self.inner.lock().unwrap().heartbeats.clone()
    }

    pub fn recorded_metric_batches(&self) -> Vec<MetricsBatchRequest> {
        self.inner.lock().unwrap().metric_batches.clone()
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
            return Err(match fail {
                FakeFailure::Unauthorized => TransportError::UnauthorizedOrForbidden {
                    status: 401,
                    detail: "fake unauthorized".to_string(),
                },
                FakeFailure::Transient(msg) => TransportError::Transient(msg.clone()),
            });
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
            return Err(match fail {
                FakeFailure::Unauthorized => TransportError::UnauthorizedOrForbidden {
                    status: 401,
                    detail: "fake revoked".to_string(),
                },
                FakeFailure::Transient(msg) => TransportError::Transient(msg.clone()),
            });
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
            return Err(match fail {
                FakeFailure::Unauthorized => TransportError::UnauthorizedOrForbidden {
                    status: 403,
                    detail: "fake forbidden".to_string(),
                },
                FakeFailure::Transient(msg) => TransportError::Transient(msg.clone()),
            });
        }
        let count = batch.samples.len() as i32;
        inner.metric_batches.push(batch.clone());
        Ok(MetricsBatchResponse {
            accepted_samples: count,
            duplicate_samples: 0,
            server_time_utc: Utc::now(),
        })
    }
}
