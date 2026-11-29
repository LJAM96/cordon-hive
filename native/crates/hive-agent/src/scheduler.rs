use std::sync::Arc;
use std::sync::atomic::{AtomicI64, Ordering};
use std::time::Duration;

use hive_protocol::dto::{HeartbeatRequest, MetricSampleDto, MetricsBatchRequest};
use hive_store::AgentStore;
use hive_transport::AgentTransport;
use hive_windows::sanitizer::DEFAULT_MAX_PROCESSES;
use hive_windows::{WindowsMachineInfoProvider, WindowsTelemetryCollector};
use tokio::sync::{Mutex, Semaphore};
use tokio::time::{Instant, MissedTickBehavior};
use tokio_util::sync::CancellationToken;

use crate::config::AgentConfig;
use crate::health::AgentHealthCounters;

const MAX_BUFFERED_SAMPLES: usize = 300;
const STOP_DRAIN_DEADLINE: Duration = Duration::from_secs(5);

/// Runs the bounded R1 telemetry & heartbeat runtime loop until `cancel` is signalled.
/// Blocking Win32 collectors execute inside `spawn_blocking` gated by a bounded semaphore
/// so slow I/O never stalls cancellation or shutdown.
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

    // Heartbeat task (monotonic intervals).
    let hb_task = {
        let store = Arc::clone(&store);
        let transport = Arc::clone(&transport);
        let health = Arc::clone(&health);
        let machine_info = Arc::clone(&machine_info);
        let cancel = cancel.clone();
        let api_base_url = config.api_base_url.clone();
        let permits = Arc::clone(&collector_permits);
        tokio::spawn(async move {
            let mut ticker = tokio::time::interval_at(Instant::now(), heartbeat_interval);
            ticker.set_missed_tick_behavior(MissedTickBehavior::Delay);

            loop {
                tokio::select! {
                    _ = cancel.cancelled() => break,
                    _ = ticker.tick() => {
                        let Ok(_permit) = permits.try_acquire() else {
                            health.throttled_ticks.fetch_add(1, Ordering::Relaxed);
                            continue;
                        };
                        let mi = Arc::clone(&machine_info);
                        let st = Arc::clone(&store);
                        let tr = Arc::clone(&transport);
                        let hl = Arc::clone(&health);
                        let ver = agent_version.clone();
                        let url = api_base_url.clone();

                        let _ = tokio::task::spawn_blocking(move || {
                            let state = match st.get_device_state() {
                                Ok(Some(s)) if s.enrollment_state.eq_ignore_ascii_case("Active") => s,
                                _ => return,
                            };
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
                            if tr.send_heartbeat(&url, state.certificate_thumbprint.as_deref(), &req).is_ok() {
                                hl.heartbeats_sent.fetch_add(1, Ordering::Relaxed);
                            }
                        }).await;
                    }
                }
            }
        })
    };

    // Telemetry collector + uploader task (monotonic schedule).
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
                        }).await;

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
                            next_upload_at = now_mono + upload_interval;
                            let samples = {
                                let mut g = pending_samples.lock().await;
                                std::mem::take(&mut *g)
                            };
                            if !samples.is_empty() {
                                let vols = pending_volumes.lock().await.take();
                                let procs = pending_processes.lock().await.take();
                                let batch = MetricsBatchRequest {
                                    samples,
                                    volumes: vols,
                                    process_snapshot: procs,
                                };
                                let st = Arc::clone(&store);
                                let tr = Arc::clone(&transport);
                                let hl2 = Arc::clone(&health);
                                let url = api_base_url.clone();
                                let _ = tokio::task::spawn_blocking(move || {
                                    let Ok(Some(state)) = st.get_device_state() else {
                                        return;
                                    };
                                    if !state.enrollment_state.eq_ignore_ascii_case("Active") {
                                        return;
                                    }
                                    if tr.upload_metrics(&url, state.certificate_thumbprint.as_deref(), &batch).is_ok() {
                                        hl2.telemetry_batches_sent.fetch_add(1, Ordering::Relaxed);
                                    }
                                }).await;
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

#[cfg(test)]
mod tests {
    use chrono::Utc;
    use hive_store::{AgentDeviceState, InMemoryAgentStore};
    use hive_transport::FakeTransport;
    use uuid::Uuid;

    use super::*;

    #[tokio::test]
    async fn bounded_scheduler_collects_and_cancels_within_deadline() {
        let store = Arc::new(InMemoryAgentStore::default());
        store
            .save_device_state(&AgentDeviceState {
                device_id: Some(Uuid::new_v4()),
                site_id: Some("default".into()),
                certificate_thumbprint: None,
                enrollment_state: "Active".into(),
                policy_revision: 1,
                last_heartbeat_utc: None,
                protected_mode_active: false,
                updated_at_utc: Utc::now(),
            })
            .unwrap();

        let transport = Arc::new(FakeTransport::new());
        let health = Arc::new(AgentHealthCounters::default());
        let cancel = CancellationToken::new();
        let config = AgentConfig::default();

        let cancel_trigger = cancel.clone();
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(220)).await;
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
}
