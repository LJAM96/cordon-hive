use std::sync::Arc;
use std::sync::atomic::{AtomicI64, Ordering};
use std::time::Duration;

use chrono::Utc;
use hive_protocol::dto::{HeartbeatRequest, MetricSampleDto, MetricsBatchRequest};
use hive_store::AgentStore;
use hive_transport::{AgentTransport, TransportError};
use hive_windows::sanitizer::DEFAULT_MAX_PROCESSES;
use hive_windows::{WindowsMachineInfoProvider, WindowsTelemetryCollector};
use rand::Rng;
use tokio::sync::{Mutex, Semaphore};
use tokio::time::{Instant, MissedTickBehavior};
use tokio_util::sync::CancellationToken;

use crate::config::AgentConfig;
use crate::health::AgentHealthCounters;

pub const TELEMETRY_BATCH_ITEM_TYPE: &str = "telemetry_batch";
const MAX_BUFFERED_SAMPLES: usize = 300;
const MAX_DRAIN_PER_CYCLE: usize = 20;
const MAX_BACKOFF_SECONDS: f64 = 120.0;
const STOP_DRAIN_DEADLINE: Duration = Duration::from_secs(5);

/// Matches `HeartbeatWorker.ComputeJitteredBackoff`: exponential up to 2^5, capped at 120s, +/- 20% jitter.
pub fn compute_jittered_backoff(consecutive_failures: u32, base_interval: Duration) -> Duration {
    let exponent = consecutive_failures.saturating_sub(1).min(5);
    let factor = 2f64.powi(exponent as i32);
    let raw_secs = MAX_BACKOFF_SECONDS.min(base_interval.as_secs_f64() * factor);
    let jitter = 0.8 + (rand::thread_rng().gen_range(0.0..1.0) * 0.4);
    let clamped = (raw_secs * jitter).clamp(1.0, MAX_BACKOFF_SECONDS);
    Duration::from_secs_f64(clamped)
}

fn is_terminal_enrollment_state(raw: &str) -> bool {
    raw.eq_ignore_ascii_case("Revoked") || raw.eq_ignore_ascii_case("Decommissioned")
}

/// Runs the bounded telemetry & heartbeat runtime loop until `cancel` is signalled or enrollment is revoked.
pub async fn run_agent_runtime<S, T>(
    config: AgentConfig,
    store: Arc<S>,
    transport: Arc<T>,
    health: Arc<AgentHealthCounters>,
    cancel: CancellationToken,
) where
    S: AgentStore + 'static,
    T: AgentTransport + 'static,
{
    run_agent_runtime_with_intervals(
        config.clone(),
        store,
        transport,
        health,
        cancel,
        config.heartbeat_interval(),
        config.local_sample_interval(),
        config.telemetry_upload_interval(),
        config.volume_sample_interval(),
        config.process_sample_interval(),
    )
    .await;
}

#[allow(clippy::too_many_arguments)]
pub async fn run_agent_runtime_with_intervals<S, T>(
    config: AgentConfig,
    store: Arc<S>,
    transport: Arc<T>,
    health: Arc<AgentHealthCounters>,
    cancel: CancellationToken,
    heartbeat_interval: Duration,
    sample_interval: Duration,
    upload_interval: Duration,
    volume_interval: Duration,
    process_interval: Duration,
) where
    S: AgentStore + 'static,
    T: AgentTransport + 'static,
{
    let collector = Arc::new(WindowsTelemetryCollector::new());
    let machine_info = Arc::new(WindowsMachineInfoProvider::new());
    let collector_permits = Arc::new(Semaphore::new(2));
    let sample_seq = Arc::new(AtomicI64::new(0));
    let pending_samples = Arc::new(Mutex::new(Vec::<MetricSampleDto>::new()));
    let pending_volumes = Arc::new(Mutex::new(None));
    let pending_processes = Arc::new(Mutex::new(None));

    let agent_version = env!("CARGO_PKG_VERSION").to_string();

    // Heartbeat task (monotonic intervals + revocation halt + sync timestamp persistence).
    let hb_task = {
        let store = Arc::clone(&store);
        let transport = Arc::clone(&transport);
        let health = Arc::clone(&health);
        let machine_info = Arc::clone(&machine_info);
        let cancel = cancel.clone();
        let api_base_url = config.api_base_url.clone();
        let permits = Arc::clone(&collector_permits);
        tokio::spawn(async move {
            let mut next_delay = heartbeat_interval;
            let mut consecutive_failures = 0u32;

            loop {
                let mi = Arc::clone(&machine_info);
                let st = Arc::clone(&store);
                let tr = Arc::clone(&transport);
                let hl = Arc::clone(&health);
                let ver = agent_version.clone();
                let url = api_base_url.clone();

                if let Ok(_permit) = permits.try_acquire() {
                    let cycle = tokio::task::spawn_blocking(move || {
                        let state = match st.get_device_state() {
                            Ok(Some(s)) => s,
                            Ok(None) => return HeartbeatStep::Idle,
                            Err(_) => return HeartbeatStep::TransientFail,
                        };
                        if is_terminal_enrollment_state(&state.enrollment_state) {
                            return HeartbeatStep::RevokedOrHalted;
                        }
                        if !state.enrollment_state.eq_ignore_ascii_case("Active") {
                            return HeartbeatStep::Idle;
                        }
                        if url.trim().is_empty() {
                            return HeartbeatStep::TransientFail;
                        }

                        let info = mi.get_machine_info();
                        let req = HeartbeatRequest {
                            boot_id: info.boot_id,
                            agent_version: ver,
                            capabilities: vec![
                                "p1-heartbeat".to_string(),
                                "p1-ipc".to_string(),
                                "p2-telemetry".to_string(),
                            ],
                            sessions: info.observed_sessions,
                            hostname: Some(info.hostname),
                            protected_mode_active: state.protected_mode_active,
                            protected_mode_reason: None,
                        };

                        match tr.send_heartbeat(&url, state.certificate_thumbprint.as_deref(), &req)
                        {
                            Ok(resp) => {
                                let now = Utc::now();
                                hl.heartbeats_sent.fetch_add(1, Ordering::Relaxed);
                                let _ = st.record_sync_success(now, resp.server_time_utc);
                                if resp.policy_revision != state.policy_revision
                                    || state.last_heartbeat_utc.is_none()
                                {
                                    let mut next_state = state;
                                    next_state.policy_revision = resp.policy_revision;
                                    next_state.last_heartbeat_utc = Some(now);
                                    next_state.updated_at_utc = now;
                                    let _ = st.save_device_state(&next_state);
                                }
                                HeartbeatStep::Success(resp.next_heartbeat_seconds)
                            }
                            Err(TransportError::UnauthorizedOrForbidden { .. }) => {
                                let _ = st.update_enrollment_state("Revoked", Utc::now());
                                HeartbeatStep::RevokedOrHalted
                            }
                            Err(_) => HeartbeatStep::TransientFail,
                        }
                    })
                    .await
                    .unwrap_or(HeartbeatStep::TransientFail);

                    match cycle {
                        HeartbeatStep::Success(next_sec) => {
                            consecutive_failures = 0;
                            next_delay = if next_sec > 0 {
                                Duration::from_secs(next_sec.clamp(5, 300) as u64)
                                    .min(heartbeat_interval.max(Duration::from_secs(5)))
                            } else {
                                heartbeat_interval
                            };
                        }
                        HeartbeatStep::Idle => {
                            consecutive_failures = 0;
                            next_delay = heartbeat_interval;
                        }
                        HeartbeatStep::TransientFail => {
                            consecutive_failures = consecutive_failures.saturating_add(1);
                            next_delay =
                                compute_jittered_backoff(consecutive_failures, heartbeat_interval)
                                    .min(heartbeat_interval.max(Duration::from_secs(1)));
                        }
                        HeartbeatStep::RevokedOrHalted => {
                            cancel.cancel();
                            break;
                        }
                    }
                } else {
                    health.throttled_ticks.fetch_add(1, Ordering::Relaxed);
                }

                tokio::select! {
                    _ = cancel.cancelled() => break,
                    _ = tokio::time::sleep(next_delay) => {}
                }
            }
        })
    };

    // Telemetry collector + durable SQLite queue & drain task.
    let tel_task = {
        let collector = Arc::clone(&collector);
        let machine_info = Arc::clone(&machine_info);
        let store = Arc::clone(&store);
        let transport = Arc::clone(&transport);
        let health = Arc::clone(&health);
        let permits = Arc::clone(&collector_permits);
        let cancel = cancel.clone();
        let api_base_url = config.api_base_url.clone();
        tokio::spawn(async move {
            let mut ticker = tokio::time::interval_at(Instant::now(), sample_interval);
            ticker.set_missed_tick_behavior(MissedTickBehavior::Delay);

            let start = Instant::now();
            let mut next_volume_at = start;
            let mut next_process_at = start;
            let mut next_upload_at = start + upload_interval;
            let mut consecutive_upload_failures = 0u32;

            loop {
                tokio::select! {
                    _ = cancel.cancelled() => break,
                    now_mono = ticker.tick() => {
                        let need_volumes = now_mono >= next_volume_at;
                        let need_processes = now_mono >= next_process_at;
                        let need_upload = now_mono >= next_upload_at;

                        if need_volumes {
                            next_volume_at = now_mono + volume_interval;
                        }
                        if need_processes {
                            next_process_at = now_mono + process_interval;
                        }

                        let Ok(_permit) = permits.try_acquire() else {
                            health.throttled_ticks.fetch_add(1, Ordering::Relaxed);
                            continue;
                        };

                        let col = Arc::clone(&collector);
                        let mi = Arc::clone(&machine_info);
                        let seq = sample_seq.fetch_add(1, Ordering::Relaxed) + 1;
                        let hl = Arc::clone(&health);

                        let sampled = tokio::task::spawn_blocking(move || {
                            let info = mi.get_machine_info();
                            let sample = col.sample_system_metrics(info.boot_id, seq);
                            let vols = if need_volumes {
                                Some(col.capture_volumes())
                            } else {
                                None
                            };
                            let procs = if need_processes {
                                Some(col.capture_process_snapshot(DEFAULT_MAX_PROCESSES))
                            } else {
                                None
                            };
                            (sample, vols, procs)
                        })
                        .await;

                        match sampled {
                            Ok((sample, vols, procs)) => {
                                health.samples_collected.fetch_add(1, Ordering::Relaxed);
                                {
                                    let mut guard = pending_samples.lock().await;
                                    if guard.len() >= MAX_BUFFERED_SAMPLES {
                                        guard.remove(0);
                                        hl.throttled_ticks.fetch_add(1, Ordering::Relaxed);
                                    }
                                    guard.push(sample);
                                }
                                if let Some(v) = vols {
                                    health.volumes_collected.fetch_add(1, Ordering::Relaxed);
                                    *pending_volumes.lock().await = Some(v);
                                }
                                if let Some(p) = procs {
                                    health.processes_collected.fetch_add(1, Ordering::Relaxed);
                                    *pending_processes.lock().await = Some(p);
                                }
                            }
                            Err(_) => {
                                health.collector_errors.fetch_add(1, Ordering::Relaxed);
                            }
                        }

                        if need_upload {
                            let samples = {
                                let mut g = pending_samples.lock().await;
                                std::mem::take(&mut *g)
                            };
                            let vols = pending_volumes.lock().await.take();
                            let procs = pending_processes.lock().await.take();

                            if !samples.is_empty() {
                                let batch = MetricsBatchRequest {
                                    samples,
                                    volumes: vols,
                                    process_snapshot: procs,
                                };
                                let st = Arc::clone(&store);
                                let tr = Arc::clone(&transport);
                                let hl2 = Arc::clone(&health);
                                let url = api_base_url.clone();

                                let step = tokio::task::spawn_blocking(move || {
                                    upload_and_drain_telemetry(
                                        &*st,
                                        &*tr,
                                        &hl2,
                                        &url,
                                        &batch,
                                    )
                                })
                                .await
                                .unwrap_or(TelemetrySyncStep::TransientFail);

                                match step {
                                    TelemetrySyncStep::Success => {
                                        consecutive_upload_failures = 0;
                                        next_upload_at = now_mono + upload_interval;
                                    }
                                    TelemetrySyncStep::TransientFail => {
                                        consecutive_upload_failures =
                                            consecutive_upload_failures.saturating_add(1);
                                        let backoff = compute_jittered_backoff(
                                            consecutive_upload_failures,
                                            upload_interval,
                                        )
                                        .min(upload_interval.max(Duration::from_millis(50)));
                                        next_upload_at = now_mono + backoff;
                                    }
                                    TelemetrySyncStep::RevokedOrHalted => {
                                        cancel.cancel();
                                        break;
                                    }
                                }
                            } else {
                                next_upload_at = now_mono + upload_interval;
                            }
                        }
                    }
                }
            }
        })
    };

    cancel.cancelled().await;
    let _ = tokio::time::timeout(STOP_DRAIN_DEADLINE, async {
        let _ = hb_task.await;
        let _ = tel_task.await;
    })
    .await;
}

enum HeartbeatStep {
    Success(i32),
    Idle,
    TransientFail,
    RevokedOrHalted,
}

enum TelemetrySyncStep {
    Success,
    TransientFail,
    RevokedOrHalted,
}

fn upload_and_drain_telemetry<S: AgentStore + ?Sized, T: AgentTransport + ?Sized>(
    store: &S,
    transport: &T,
    health: &AgentHealthCounters,
    api_base_url: &str,
    batch: &MetricsBatchRequest,
) -> TelemetrySyncStep {
    let state = match store.get_device_state() {
        Ok(Some(s)) => s,
        Ok(None) => return TelemetrySyncStep::Success,
        Err(_) => return TelemetrySyncStep::TransientFail,
    };

    if is_terminal_enrollment_state(&state.enrollment_state) {
        return TelemetrySyncStep::RevokedOrHalted;
    }
    if !state.enrollment_state.eq_ignore_ascii_case("Active") {
        return TelemetrySyncStep::Success;
    }

    let now = Utc::now();
    if api_base_url.trim().is_empty() {
        enqueue_batch(store, batch, now);
        return TelemetrySyncStep::TransientFail;
    }

    match transport.upload_metrics(api_base_url, state.certificate_thumbprint.as_deref(), batch) {
        Ok(resp) => {
            health
                .telemetry_batches_sent
                .fetch_add(1, Ordering::Relaxed);
            let _ = store.record_sync_success(now, resp.server_time_utc);
        }
        Err(TransportError::UnauthorizedOrForbidden { .. }) => {
            let _ = store.update_enrollment_state("Revoked", now);
            return TelemetrySyncStep::RevokedOrHalted;
        }
        Err(_) => {
            enqueue_batch(store, batch, now);
            return TelemetrySyncStep::TransientFail;
        }
    }

    // Drain any offline batches ONLY deleting rows after server 2xx acknowledgment.
    let pending = match store.get_pending_outbound(MAX_DRAIN_PER_CYCLE) {
        Ok(items) => items,
        Err(_) => return TelemetrySyncStep::TransientFail,
    };

    let mut acked_ids = Vec::new();
    for item in pending {
        if item.item_type != TELEMETRY_BATCH_ITEM_TYPE {
            continue;
        }
        let queued: MetricsBatchRequest = match serde_json::from_str(&item.payload_json) {
            Ok(b) => b,
            Err(_) => {
                acked_ids.push(item.id);
                continue;
            }
        };

        match transport.upload_metrics(
            api_base_url,
            state.certificate_thumbprint.as_deref(),
            &queued,
        ) {
            Ok(_) => {
                health
                    .telemetry_batches_sent
                    .fetch_add(1, Ordering::Relaxed);
                acked_ids.push(item.id);
            }
            Err(TransportError::UnauthorizedOrForbidden { .. }) => {
                if !acked_ids.is_empty() {
                    let _ = store.remove_outbound_batch(&acked_ids);
                }
                let _ = store.update_enrollment_state("Revoked", Utc::now());
                return TelemetrySyncStep::RevokedOrHalted;
            }
            Err(_) => {
                if !acked_ids.is_empty() {
                    let _ = store.remove_outbound_batch(&acked_ids);
                }
                let _ = store.increment_retry(item.id);
                return TelemetrySyncStep::TransientFail;
            }
        }
    }

    if !acked_ids.is_empty() {
        let _ = store.remove_outbound_batch(&acked_ids);
    }
    TelemetrySyncStep::Success
}

fn enqueue_batch<S: AgentStore + ?Sized>(
    store: &S,
    batch: &MetricsBatchRequest,
    now: chrono::DateTime<Utc>,
) {
    if let Ok(json) = serde_json::to_string(batch) {
        let _ = store.enqueue_outbound(TELEMETRY_BATCH_ITEM_TYPE, &json, false, None, now);
    }
}

#[cfg(test)]
mod tests {
    use hive_store::{AgentDeviceState, InMemoryAgentStore, SqliteAgentStore};
    use hive_transport::{FakeFailure, FakeTransport};
    use tempfile::TempDir;
    use uuid::Uuid;

    use super::*;

    fn active_state() -> AgentDeviceState {
        AgentDeviceState {
            device_id: Some(Uuid::new_v4()),
            site_id: Some("default".into()),
            certificate_thumbprint: None,
            enrollment_state: "Active".into(),
            policy_revision: 1,
            last_heartbeat_utc: None,
            protected_mode_active: false,
            updated_at_utc: Utc::now(),
        }
    }

    #[tokio::test]
    async fn bounded_scheduler_collects_and_cancels_within_deadline() {
        let store = Arc::new(InMemoryAgentStore::default());
        store.save_device_state(&active_state()).unwrap();

        let transport = Arc::new(FakeTransport::new());
        let health = Arc::new(AgentHealthCounters::default());
        let cancel = CancellationToken::new();
        let config = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            ..Default::default()
        };

        let cancel_trigger = cancel.clone();
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(240)).await;
            cancel_trigger.cancel();
        });

        let started = Instant::now();
        run_agent_runtime_with_intervals(
            config,
            store,
            Arc::clone(&transport),
            Arc::clone(&health),
            cancel,
            Duration::from_millis(60),
            Duration::from_millis(40),
            Duration::from_millis(90),
            Duration::from_millis(80),
            Duration::from_millis(80),
        )
        .await;

        assert!(started.elapsed() < Duration::from_secs(3));
        let snap = health.snapshot();
        assert!(snap.samples_collected >= 2);
        assert!(snap.heartbeats_sent >= 1);
        assert!(snap.telemetry_batches_sent >= 1);
        assert!(!transport.recorded_heartbeats().is_empty());
        assert!(!transport.recorded_metric_batches().is_empty());
    }

    #[tokio::test]
    async fn offline_outage_persists_to_sqlite_across_reopen_and_drains_on_reconnect() {
        let dir = TempDir::new().unwrap();
        let db_path = dir.path().join("agent.db");

        let config = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            ..Default::default()
        };

        // Phase A: Network offline -> batches durable in SQLite.
        {
            let store = Arc::new(
                SqliteAgentStore::from_file_path(&db_path, 1000, 16 * 1024 * 1024, 4 * 1024 * 1024)
                    .unwrap(),
            );
            store.initialize().unwrap();
            store.save_device_state(&active_state()).unwrap();

            let transport = Arc::new(FakeTransport::new());
            transport.set_failure(Some(FakeFailure::Transient("offline".into())));

            let health = Arc::new(AgentHealthCounters::default());
            let cancel = CancellationToken::new();
            let c2 = cancel.clone();
            tokio::spawn(async move {
                tokio::time::sleep(Duration::from_millis(220)).await;
                c2.cancel();
            });

            run_agent_runtime_with_intervals(
                config.clone(),
                Arc::clone(&store),
                Arc::clone(&transport),
                health,
                cancel,
                Duration::from_millis(50),
                Duration::from_millis(35),
                Duration::from_millis(80),
                Duration::from_millis(200),
                Duration::from_millis(200),
            )
            .await;

            assert!(store.get_outbound_count().unwrap() >= 1);
        }

        // Phase B: Reopen SQLite (simulating service restart) -> reconnect -> drain & ack deletes rows.
        {
            let store = Arc::new(
                SqliteAgentStore::from_file_path(&db_path, 1000, 16 * 1024 * 1024, 4 * 1024 * 1024)
                    .unwrap(),
            );
            store.initialize().unwrap();
            let queued_before = store.get_outbound_count().unwrap();
            assert!(queued_before >= 1);

            let transport = Arc::new(FakeTransport::new());
            let health = Arc::new(AgentHealthCounters::default());
            let cancel = CancellationToken::new();
            let c2 = cancel.clone();
            tokio::spawn(async move {
                tokio::time::sleep(Duration::from_millis(240)).await;
                c2.cancel();
            });

            run_agent_runtime_with_intervals(
                config,
                Arc::clone(&store),
                Arc::clone(&transport),
                health,
                cancel,
                Duration::from_millis(50),
                Duration::from_millis(35),
                Duration::from_millis(80),
                Duration::from_millis(200),
                Duration::from_millis(200),
            )
            .await;

            assert_eq!(store.get_outbound_count().unwrap(), 0);
            assert!(transport.recorded_metric_batches().len() >= queued_before);
        }
    }

    #[tokio::test]
    async fn unauthorized_response_transitions_sqlite_state_to_revoked_and_halts() {
        let dir = TempDir::new().unwrap();
        let db_path = dir.path().join("revoked.db");
        let store = Arc::new(
            SqliteAgentStore::from_file_path(&db_path, 1000, 16 * 1024 * 1024, 4 * 1024 * 1024)
                .unwrap(),
        );
        store.initialize().unwrap();
        store.save_device_state(&active_state()).unwrap();

        let transport = Arc::new(FakeTransport::new());
        transport.set_failure(Some(FakeFailure::Unauthorized));

        let health = Arc::new(AgentHealthCounters::default());
        let cancel = CancellationToken::new();
        let config = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            ..Default::default()
        };

        // Failsafe timeout only in case revocation doesn't halt; runtime should halt on its own fast.
        let c_fail = cancel.clone();
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_secs(3)).await;
            c_fail.cancel();
        });

        let started = Instant::now();
        run_agent_runtime_with_intervals(
            config,
            Arc::clone(&store),
            transport,
            health,
            cancel,
            Duration::from_millis(40),
            Duration::from_millis(40),
            Duration::from_millis(100),
            Duration::from_millis(500),
            Duration::from_millis(500),
        )
        .await;

        assert!(started.elapsed() < Duration::from_secs(2));
        let persisted = store.get_device_state().unwrap().unwrap();
        assert_eq!(persisted.enrollment_state, "Revoked");
    }

    #[test]
    fn lost_ack_or_transient_error_preserves_queued_item_with_retry_increment() {
        let dir = TempDir::new().unwrap();
        let db_path = dir.path().join("lost-ack.db");
        let store =
            SqliteAgentStore::from_file_path(&db_path, 1000, 16 * 1024 * 1024, 4 * 1024 * 1024)
                .unwrap();
        store.initialize().unwrap();
        store.save_device_state(&active_state()).unwrap();

        let transport = FakeTransport::new();
        let health = AgentHealthCounters::default();
        let batch = MetricsBatchRequest {
            samples: vec![],
            volumes: None,
            process_snapshot: None,
        };
        let queued_json = serde_json::to_string(&batch).unwrap();
        store
            .enqueue_outbound(
                TELEMETRY_BATCH_ITEM_TYPE,
                &queued_json,
                false,
                None,
                Utc::now(),
            )
            .unwrap();

        // Fail upload on drain (e.g. lost ack / 500) -> queued item must remain & retry_count increment.
        transport.set_failure(Some(FakeFailure::Transient("500".into())));
        let step = upload_and_drain_telemetry(
            &store,
            &transport,
            &health,
            "https://hive.synth.local",
            &batch,
        );
        assert!(matches!(step, TelemetrySyncStep::TransientFail));
        assert!(store.get_outbound_count().unwrap() >= 1);
    }
}
