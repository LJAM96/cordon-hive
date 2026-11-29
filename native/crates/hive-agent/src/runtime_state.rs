use std::sync::Mutex;

use chrono::{DateTime, Duration, Utc};
use hive_protocol::constants::{IPC_PROTOCOL_VERSION, MAX_IPC_MESSAGE_BYTES};
use hive_protocol::dto::{
    IpcEnvelope, IpcLocalTelemetryResponse, MetricSampleDto, ProcessEntryDto, ProcessSnapshotDto,
    VolumeSnapshotDto,
};

pub const MAX_IPC_PROCESSES: usize = 80;
pub const IPC_ENVELOPE_SAFETY_MARGIN_BYTES: usize = 1024;
pub const MAX_IPC_RESPONSE_BYTES: usize = MAX_IPC_MESSAGE_BYTES - IPC_ENVELOPE_SAFETY_MARGIN_BYTES;

#[derive(Debug, Default)]
struct RuntimeInner {
    latest_sample: Option<MetricSampleDto>,
    latest_volumes: Vec<VolumeSnapshotDto>,
    latest_process_snapshot: Option<ProcessSnapshotDto>,
    last_heartbeat_utc: Option<DateTime<Utc>>,
    last_central_timestamp_utc: Option<DateTime<Utc>>,
    protected_mode_active: bool,
    protected_mode_reason: Option<String>,
}

/// Thread-safe shared agent runtime state exposed to IPC callers and workers.
#[derive(Debug, Default)]
pub struct AgentRuntimeState {
    inner: Mutex<RuntimeInner>,
}

impl AgentRuntimeState {
    pub fn update_sample(&self, sample: MetricSampleDto) {
        self.inner.lock().unwrap().latest_sample = Some(sample);
    }

    pub fn update_volumes(&self, volumes: Vec<VolumeSnapshotDto>) {
        self.inner.lock().unwrap().latest_volumes = volumes;
    }

    pub fn update_process_snapshot(&self, snapshot: ProcessSnapshotDto) {
        self.inner.lock().unwrap().latest_process_snapshot = Some(snapshot);
    }

    pub fn record_heartbeat(&self, heartbeat_utc: DateTime<Utc>, central_utc: DateTime<Utc>) {
        let mut inner = self.inner.lock().unwrap();
        inner.last_heartbeat_utc = Some(heartbeat_utc);
        inner.last_central_timestamp_utc = Some(central_utc);
    }

    pub fn set_protection_lock(&self, active: bool, reason: Option<String>) {
        let mut inner = self.inner.lock().unwrap();
        inner.protected_mode_active = active;
        inner.protected_mode_reason = reason.and_then(|r| {
            let trimmed = r.trim().to_string();
            if trimmed.is_empty() {
                None
            } else {
                Some(trimmed)
            }
        });
    }

    pub fn protection_status(&self) -> (bool, Option<String>) {
        let inner = self.inner.lock().unwrap();
        (
            inner.protected_mode_active,
            inner.protected_mode_reason.clone(),
        )
    }

    pub fn last_heartbeat_utc(&self) -> Option<DateTime<Utc>> {
        self.inner.lock().unwrap().last_heartbeat_utc
    }

    pub fn last_central_timestamp_utc(&self) -> Option<DateTime<Utc>> {
        self.inner.lock().unwrap().last_central_timestamp_utc
    }

    pub fn derive_connectivity_state(
        &self,
        now_utc: DateTime<Utc>,
        heartbeat_interval_seconds: i32,
    ) -> String {
        let last = self.inner.lock().unwrap().last_heartbeat_utc;
        let max_stale = Duration::seconds((heartbeat_interval_seconds.max(15) as i64) * 3);
        match last {
            Some(ts) if now_utc.signed_duration_since(ts) <= max_stale => "Online".to_string(),
            _ => "Offline".to_string(),
        }
    }

    pub fn build_bounded_local_telemetry(
        &self,
        connectivity_state: String,
    ) -> IpcLocalTelemetryResponse {
        let (latest_sample, volumes, mut latest_process_snapshot, last_heartbeat_utc) = {
            let inner = self.inner.lock().unwrap();
            (
                inner.latest_sample.clone(),
                inner.latest_volumes.clone(),
                inner.latest_process_snapshot.clone(),
                inner.last_heartbeat_utc,
            )
        };

        if let Some(ref mut snap) = latest_process_snapshot
            && snap.processes.len() > MAX_IPC_PROCESSES
        {
            snap.processes.truncate(MAX_IPC_PROCESSES);
        }

        let mut resp = IpcLocalTelemetryResponse {
            latest_sample,
            volumes,
            latest_process_snapshot,
            connectivity_state,
            last_heartbeat_utc,
        };

        if estimated_ipc_envelope_bytes(&resp) <= MAX_IPC_RESPONSE_BYTES {
            return resp;
        }

        // First trim long process names to 64 chars if needed.
        if let Some(ref mut snap) = resp.latest_process_snapshot {
            for proc_entry in &mut snap.processes {
                truncate_image_name(proc_entry, 64);
            }
        }

        // Iteratively halve process count until within safe frame budget.
        while estimated_ipc_envelope_bytes(&resp) > MAX_IPC_RESPONSE_BYTES {
            let Some(ref mut snap) = resp.latest_process_snapshot else {
                break;
            };
            if snap.processes.is_empty() {
                resp.latest_process_snapshot = None;
                break;
            }
            let next_len = snap.processes.len() / 2;
            if next_len == 0 {
                snap.processes.clear();
            } else {
                snap.processes.truncate(next_len);
            }
        }

        // Iteratively halve volumes if still oversized.
        while estimated_ipc_envelope_bytes(&resp) > MAX_IPC_RESPONSE_BYTES
            && !resp.volumes.is_empty()
        {
            let next_len = resp.volumes.len() / 2;
            resp.volumes.truncate(next_len);
        }

        resp
    }
}

fn truncate_image_name(entry: &mut ProcessEntryDto, max_chars: usize) {
    if entry.image_name.chars().count() > max_chars {
        entry.image_name = entry.image_name.chars().take(max_chars).collect();
    }
}

fn estimated_ipc_envelope_bytes(resp: &IpcLocalTelemetryResponse) -> usize {
    let payload_json = serde_json::to_string(resp).unwrap_or_default();
    let probe = IpcEnvelope {
        version: IPC_PROTOCOL_VERSION,
        message_type: "get_local_telemetry".to_string(),
        correlation_id: "00000000000000000000000000000000".to_string(),
        payload_json,
    };
    serde_json::to_vec(&probe)
        .map(|b| b.len())
        .unwrap_or(usize::MAX)
}

#[cfg(test)]
mod tests {
    use hive_protocol::dto::{MetricSampleDto, ProcessEntryDto, ProcessSnapshotDto};
    use uuid::Uuid;

    use super::*;

    #[test]
    fn bounded_telemetry_caps_150_processes_and_respects_envelope_budget() {
        let state = AgentRuntimeState::default();
        let now = Utc::now();
        state.update_sample(MetricSampleDto {
            boot_id: Uuid::new_v4(),
            sample_sequence: 1,
            sampled_at_utc: now,
            cpu_percent: Some(12.5),
            memory_used_percent: Some(50.0),
            memory_used_bytes: Some(8_000_000_000),
            memory_total_bytes: Some(16_000_000_000),
            gpu_percent: None,
            disk_active_percent: None,
        });

        let processes: Vec<ProcessEntryDto> = (0..150)
            .map(|i| ProcessEntryDto {
                image_name: format!("process-{i}-{}", "x".repeat(900)),
                pid: 1000 + i,
                start_time_utc: Some(now),
                cpu_percent: Some(1.0),
                working_set_bytes: 1_000_000,
            })
            .collect();

        state.update_process_snapshot(ProcessSnapshotDto {
            snapshot_id: Uuid::new_v4(),
            sampled_at_utc: now,
            processes,
        });

        let resp = state.build_bounded_local_telemetry("Online".to_string());
        let env_bytes = estimated_ipc_envelope_bytes(&resp);
        assert!(env_bytes <= MAX_IPC_RESPONSE_BYTES);
        if let Some(snap) = resp.latest_process_snapshot {
            assert!(snap.processes.len() <= MAX_IPC_PROCESSES);
        }
    }
}
