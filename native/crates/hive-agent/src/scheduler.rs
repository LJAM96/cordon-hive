use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::time::Duration;

use chrono::{DateTime, Utc};
use hive_protocol::dto::{
    HardwareObservationRequest, HeartbeatRequest, InventorySnapshotRequest, MetricSampleDto,
    MetricsBatchRequest, OsObservationRequest, ReportWakeAttemptRequest,
    ReportWakeCapabilityRequest, SanitizedHealthEventDto,
};
use hive_store::AgentStore;
use hive_transport::{AgentTransport, TransportError};
use hive_windows::fleet::{WindowsOsObservationCollector, sanitize_health_events};
use hive_windows::inventory::{SoftwareInventoryOptions, WindowsSoftwareInventoryCollector};
use hive_windows::ipc_pipe::NamedPipeServer;
use hive_windows::sanitizer::DEFAULT_MAX_PROCESSES;
use hive_windows::wake::{StdUdpBroadcastTransport, UdpBroadcastTransport, WakeOnLanRelayExecutor};
use hive_windows::{WindowsMachineInfoProvider, WindowsTelemetryCollector};
use rand::Rng;
use serde::Serialize;
use serde::de::DeserializeOwned;
use tokio::sync::{Mutex, Semaphore};
use tokio::time::{Instant, MissedTickBehavior};
use tokio_util::sync::CancellationToken;

use crate::config::AgentConfig;

const AUTO_ENROLL_RETRY_SECONDS: i64 = 60;
use crate::health::AgentHealthCounters;
use crate::ipc_server::{
    AgentIpcHandler, MAINTENANCE_LOCK_CURSOR_KEY, MaintenanceLockRecord, load_maintenance_lock,
};
use crate::runtime_state::AgentRuntimeState;

/// Asks the inventory task to collect and upload now (e.g. right after an install changed what's installed).
static INVENTORY_NOW: tokio::sync::Notify = tokio::sync::Notify::const_new();

pub const TELEMETRY_BATCH_ITEM_TYPE: &str = "telemetry_batch";
pub const SOFTWARE_INVENTORY_ITEM_TYPE: &str = "software_inventory";
pub const OS_OBSERVATION_ITEM_TYPE: &str = "os_observation";
pub const HARDWARE_OBSERVATION_ITEM_TYPE: &str = "hardware_observation";
pub const HEALTH_EVENTS_ITEM_TYPE: &str = "health_events";
pub const FLEET_HEALTH_BOOKMARKS_CURSOR_KEY: &str = "fleet_health_bookmarks";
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

/// Runs only local telemetry sampling and the named-pipe IPC server without remote sync.
pub async fn run_agent_local_ipc_only<S>(
    config: AgentConfig,
    store: Arc<S>,
    health: Arc<AgentHealthCounters>,
    cancel: CancellationToken,
) where
    S: AgentStore + ?Sized + 'static,
{
    let transport = Arc::new(hive_transport::FakeTransport::new());
    run_agent_runtime_internal(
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
        false,
    )
    .await;
}

/// Runs the bounded telemetry & heartbeat runtime loop until `cancel` is signalled or enrollment is revoked.
pub async fn run_agent_runtime<S, T>(
    config: AgentConfig,
    store: Arc<S>,
    transport: Arc<T>,
    health: Arc<AgentHealthCounters>,
    cancel: CancellationToken,
) where
    S: AgentStore + ?Sized + 'static,
    T: AgentTransport + ?Sized + 'static,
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
    S: AgentStore + ?Sized + 'static,
    T: AgentTransport + ?Sized + 'static,
{
    run_agent_runtime_internal(
        config,
        store,
        transport,
        health,
        cancel,
        heartbeat_interval,
        sample_interval,
        upload_interval,
        volume_interval,
        process_interval,
        true,
    )
    .await;
}

#[allow(clippy::too_many_arguments)]
async fn run_agent_runtime_internal<S, T>(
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
    enable_network_sync: bool,
) where
    S: AgentStore + ?Sized + 'static,
    T: AgentTransport + ?Sized + 'static,
{
    let collector = Arc::new(WindowsTelemetryCollector::new());
    let machine_info = Arc::new(WindowsMachineInfoProvider::new());
    let runtime_state = Arc::new(AgentRuntimeState::default());
    clear_legacy_protection_lock(&*store);
    let collector_permits = Arc::new(Semaphore::new(2));
    // Sequences are de-duplicated per (device, boot) on the server and the boot id is stable for the whole
    // Windows boot, so a service restart (e.g. an agent update) must not restart them at 1: seed from the
    // wall clock so every sequence after a restart is higher than any sent before it.
    let sequence_seed = Utc::now().timestamp_millis().max(0);
    let sample_seq = Arc::new(AtomicI64::new(sequence_seed));
    let inventory_seq = Arc::new(AtomicI64::new(sequence_seed));
    let fleet_seq = Arc::new(AtomicI64::new(sequence_seed));
    let pending_samples = Arc::new(Mutex::new(Vec::<MetricSampleDto>::new()));
    let pending_volumes = Arc::new(Mutex::new(None));
    let pending_processes = Arc::new(Mutex::new(None));
    let wake_executor = Arc::new(WakeOnLanRelayExecutor::new(StdUdpBroadcastTransport));

    let agent_version = env!("CARGO_PKG_VERSION").to_string();

    // Named-pipe IPC server task (CordonHive.Agent.User by default).
    let ipc_stop = Arc::new(AtomicBool::new(false));
    let ipc_task = if !config.user_pipe_name.trim().is_empty() {
        let pipe_name = config.user_pipe_name.clone();
        let mut handler = AgentIpcHandler::new(
            Arc::clone(&store),
            Arc::clone(&runtime_state),
            config.heartbeat_interval_seconds,
        );
        if enable_network_sync && !config.api_base_url.trim().is_empty() {
            // Agent-vouched sign-in: the pipe handler calls the server with this device's certificate.
            let session_transport = Arc::clone(&transport);
            let session_url = config.api_base_url.trim().to_string();
            let requester_url = session_url.clone();
            handler = handler.with_user_session_requester(
                session_url,
                Arc::new(move |thumbprint, request| {
                    session_transport.request_user_session(&requester_url, thumbprint, request)
                }),
            );
        }
        let handler = Arc::new(handler);
        let stop_flag = Arc::clone(&ipc_stop);
        Some(tokio::task::spawn_blocking(move || {
            let _ = NamedPipeServer::run(&pipe_name, handler, stop_flag);
        }))
    } else {
        None
    };

    // Heartbeat task (monotonic intervals + revocation halt + sync timestamp persistence).
    let hb_task = {
        let store = Arc::clone(&store);
        let transport = Arc::clone(&transport);
        let health = Arc::clone(&health);
        let machine_info = Arc::clone(&machine_info);
        let runtime_state = Arc::clone(&runtime_state);
        let cancel = cancel.clone();
        let api_base_url = config.api_base_url.clone();
        let auto_enroll_config = Arc::new(config.clone());
        let last_auto_enroll = Arc::new(AtomicI64::new(0));
        let enable_wake_relay = config.enable_wake_relay;
        let enable_fleet = config.enable_fleet_intelligence_collection;
        let permits = Arc::clone(&collector_permits);
        tokio::spawn(async move {
            if !enable_network_sync {
                return;
            }
            let mut next_delay = heartbeat_interval;
            let mut consecutive_failures = 0u32;

            loop {
                let mi = Arc::clone(&machine_info);
                let st = Arc::clone(&store);
                let tr = Arc::clone(&transport);
                let hl = Arc::clone(&health);
                let rs = Arc::clone(&runtime_state);
                let ver = agent_version.clone();
                let url = api_base_url.clone();
                let enroll_cfg = Arc::clone(&auto_enroll_config);
                let enroll_last = Arc::clone(&last_auto_enroll);

                if let Ok(_permit) = permits.try_acquire() {
                    let cycle = tokio::task::spawn_blocking(move || {
                        let state = match st.get_device_state() {
                            Ok(Some(s)) => s,
                            Ok(None) => {
                                // Not enrolled yet: enroll unattended with the installer-provided token,
                                // at most once a minute so an unreachable server is not hammered.
                                let now = Utc::now().timestamp();
                                if now - enroll_last.load(Ordering::Relaxed) >= AUTO_ENROLL_RETRY_SECONDS {
                                    enroll_last.store(now, Ordering::Relaxed);
                                    if let Some(Err(e)) =
                                        crate::enroll::try_auto_enroll(&enroll_cfg, &*st, &*tr)
                                    {
                                        tracing::warn!(error = %e, "unattended enrollment attempt failed");
                                    }
                                }
                                return HeartbeatStep::Idle;
                            }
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

                        let mut caps = vec![
                            "p1-heartbeat".to_string(),
                            "p1-ipc".to_string(),
                            "p2-telemetry".to_string(),
                            "p3-inventory".to_string(),
                        ];
                        if enable_wake_relay {
                            caps.push("p3-wake-relay".to_string());
                        }
                        if enable_fleet {
                            caps.push("p3-fleet-intel".to_string());
                        }

                        let info = mi.get_machine_info();
                        let req = HeartbeatRequest {
                            boot_id: info.boot_id,
                            agent_version: ver,
                            capabilities: caps,
                            sessions: info.observed_sessions,
                            hostname: Some(info.hostname),
                            // Protected Forensic Work Mode was removed; the field stays for protocol compatibility.
                            protected_mode_active: false,
                            protected_mode_reason: None,
                        };

                        match tr.send_heartbeat(&url, state.certificate_thumbprint.as_deref(), &req)
                        {
                            Ok(resp) => {
                                let now = Utc::now();
                                hl.heartbeats_sent.fetch_add(1, Ordering::Relaxed);
                                rs.record_heartbeat(now, resp.server_time_utc);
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
                                compute_jittered_backoff(consecutive_failures, heartbeat_interval);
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
        let runtime_state = Arc::clone(&runtime_state);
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
                                runtime_state.update_sample(sample.clone());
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
                                    runtime_state.update_volumes(v.clone());
                                    *pending_volumes.lock().await = Some(v);
                                }
                                if let Some(p) = procs {
                                    health.processes_collected.fetch_add(1, Ordering::Relaxed);
                                    runtime_state.update_process_snapshot(p.clone());
                                    *pending_processes.lock().await = Some(p);
                                }
                            }
                            Err(_) => {
                                health.collector_errors.fetch_add(1, Ordering::Relaxed);
                            }
                        }

                        if need_upload && !enable_network_sync {
                            next_upload_at = now_mono + upload_interval;
                        } else if need_upload {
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
                                let batch_for_restore = batch.clone();
                                let st = Arc::clone(&store);
                                let tr = Arc::clone(&transport);
                                let hl2 = Arc::clone(&health);
                                let url = api_base_url.clone();

                                let (step, need_restore) = tokio::task::spawn_blocking(move || {
                                    upload_and_drain_telemetry_with_restore(
                                        &*st, &*tr, &hl2, &url, &batch,
                                    )
                                })
                                .await
                                .unwrap_or((TelemetrySyncStep::TransientFail, true));

                                if need_restore {
                                    let mut g = pending_samples.lock().await;
                                    let mut combined = batch_for_restore.samples;
                                    combined.append(&mut *g);
                                    if combined.len() > MAX_BUFFERED_SAMPLES {
                                        let excess = combined.len() - MAX_BUFFERED_SAMPLES;
                                        combined.drain(0..excess);
                                    }
                                    *g = combined;
                                    let mut pv = pending_volumes.lock().await;
                                    if pv.is_none() {
                                        *pv = batch_for_restore.volumes;
                                    }
                                    let mut pp = pending_processes.lock().await;
                                    if pp.is_none() {
                                        *pp = batch_for_restore.process_snapshot;
                                    }
                                }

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
                                        );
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

    // Periodic software inventory collector (HKLM/WOW6432/MSIX/portable + offline coalesce).
    let inventory_interval = config.inventory_interval();
    let inv_task = {
        let store = Arc::clone(&store);
        let transport = Arc::clone(&transport);
        let health = Arc::clone(&health);
        let permits = Arc::clone(&collector_permits);
        let seq = Arc::clone(&inventory_seq);
        let cancel = cancel.clone();
        let inv_opts = SoftwareInventoryOptions {
            include_current_user_registry: config.include_current_user_registry,
            portable_apps: config.portable_apps.clone(),
        };
        let api_base_url = config.api_base_url.clone();
        tokio::spawn(async move {
            if !enable_network_sync {
                return;
            }
            let first_at = Instant::now() + inventory_interval.min(Duration::from_secs(2));
            let mut ticker = tokio::time::interval_at(first_at, inventory_interval);
            ticker.set_missed_tick_behavior(MissedTickBehavior::Delay);

            loop {
                tokio::select! {
                    _ = cancel.cancelled() => break,
                    // A finished install re-reports straight away, so the new version shows without waiting.
                    _ = INVENTORY_NOW.notified() => {
                        ticker.reset_immediately();
                        continue;
                    }
                    _ = ticker.tick() => {
                        let Ok(_permit) = permits.try_acquire() else {
                            health.throttled_ticks.fetch_add(1, Ordering::Relaxed);
                            continue;
                        };
                        let st = Arc::clone(&store);
                        let tr = Arc::clone(&transport);
                        let hl = Arc::clone(&health);
                        let rev = seq.fetch_add(1, Ordering::Relaxed) + 1;
                        let include_user = inv_opts.include_current_user_registry;
                        let configured = inv_opts.portable_apps.clone();
                        let url = api_base_url.clone();
                        let step = tokio::task::spawn_blocking(move || {
                            // Portable tools the server asked about (e.g. X-Ways) are looked for on each pass.
                            let opts = SoftwareInventoryOptions {
                                include_current_user_registry: include_user,
                                portable_apps: crate::portable::inventory_rules(&configured),
                            };
                            let snapshot = WindowsSoftwareInventoryCollector::new().collect(rev, &opts);
                            run_inventory_cycle(&*st, &*tr, &hl, &url, &snapshot)
                        })
                        .await
                        .unwrap_or(TelemetrySyncStep::TransientFail);

                        if matches!(step, TelemetrySyncStep::RevokedOrHalted) {
                            cancel.cancel();
                            break;
                        }
                    }
                }
            }
        })
    };

    // Opt-in Wake-on-LAN relay worker (zero network traffic when enable_wake_relay == false).
    let wake_task = {
        let cfg = config.clone();
        let store = Arc::clone(&store);
        let transport = Arc::clone(&transport);
        let executor = Arc::clone(&wake_executor);
        let health = Arc::clone(&health);
        let cancel = cancel.clone();
        tokio::spawn(async move {
            if !enable_network_sync || !cfg.enable_wake_relay {
                return;
            }
            let poll_interval = cfg.wake_relay_poll_interval();
            let first_at = Instant::now() + Duration::from_secs(1);
            let mut ticker = tokio::time::interval_at(first_at, poll_interval);
            ticker.set_missed_tick_behavior(MissedTickBehavior::Delay);

            loop {
                tokio::select! {
                    _ = cancel.cancelled() => break,
                    _ = ticker.tick() => {
                        let st = Arc::clone(&store);
                        let tr = Arc::clone(&transport);
                        let ex = Arc::clone(&executor);
                        let hl = Arc::clone(&health);
                        let cfg_clone = cfg.clone();
                        let step = tokio::task::spawn_blocking(move || {
                            run_wake_relay_cycle(&*st, &*tr, &ex, &hl, &cfg_clone)
                        })
                        .await
                        .unwrap_or(TelemetrySyncStep::TransientFail);

                        if matches!(step, TelemetrySyncStep::RevokedOrHalted) {
                            cancel.cancel();
                            break;
                        }
                    }
                }
            }
        })
    };

    // Opt-in Fleet Intelligence worker (zero traffic when enable_fleet_intelligence_collection == false).
    let fleet_task = {
        let cfg = config.clone();
        let store = Arc::clone(&store);
        let transport = Arc::clone(&transport);
        let health = Arc::clone(&health);
        let machine_info = Arc::clone(&machine_info);
        let permits = Arc::clone(&collector_permits);
        let seq = Arc::clone(&fleet_seq);
        let cancel = cancel.clone();
        tokio::spawn(async move {
            if !enable_network_sync || !cfg.enable_fleet_intelligence_collection {
                return;
            }
            let poll_interval = cfg.fleet_poll_interval();
            let first_at = Instant::now() + poll_interval.min(Duration::from_secs(3));
            let mut ticker = tokio::time::interval_at(first_at, poll_interval);
            ticker.set_missed_tick_behavior(MissedTickBehavior::Delay);

            loop {
                tokio::select! {
                    _ = cancel.cancelled() => break,
                    _ = ticker.tick() => {
                        let Ok(_permit) = permits.try_acquire() else {
                            health.throttled_ticks.fetch_add(1, Ordering::Relaxed);
                            continue;
                        };
                        let st = Arc::clone(&store);
                        let tr = Arc::clone(&transport);
                        let hl = Arc::clone(&health);
                        let mi = Arc::clone(&machine_info);
                        let cfg_clone = cfg.clone();
                        let next_seq = seq.fetch_add(1, Ordering::Relaxed) + 1;
                        let step = tokio::task::spawn_blocking(move || {
                            let info = mi.get_machine_info();
                            let os_obs = WindowsOsObservationCollector::new().collect(info.boot_id, next_seq);
                            let step = run_fleet_cycle(&*st, &*tr, &hl, &cfg_clone, &os_obs, &[], None);
                            if matches!(step, TelemetrySyncStep::RevokedOrHalted) {
                                return step;
                            }
                            let hw = hive_windows::hardware::WindowsHardwareCollector::new()
                                .collect(info.boot_id, next_seq);
                            match run_hardware_cycle(&*st, &*tr, &hl, &cfg_clone, &hw) {
                                TelemetrySyncStep::Success => step,
                                other => other,
                            }
                        })
                        .await
                        .unwrap_or(TelemetrySyncStep::TransientFail);

                        if matches!(step, TelemetrySyncStep::RevokedOrHalted) {
                            cancel.cancel();
                            break;
                        }
                    }
                }
            }
        })
    };

    // App/agent self-update (installed via the machine-wide package only): first check shortly after start,
    // when no one is logged on yet at boot, then on the configured interval.
    let update_task = {
        let transport = Arc::clone(&transport);
        let cancel = cancel.clone();
        let update_config = Arc::new(config.clone());
        let interval = Duration::from_secs(
            u64::try_from(config.update_check_interval_minutes.clamp(5, 24 * 60)).unwrap_or(30)
                * 60,
        );
        tokio::spawn(async move {
            if !enable_network_sync || update_config.app_install_root.is_none() {
                return;
            }
            let mut delay = Duration::from_secs(45);
            loop {
                tokio::select! {
                    _ = cancel.cancelled() => return,
                    _ = tokio::time::sleep(delay) => {}
                }
                delay = interval;
                let cfg = Arc::clone(&update_config);
                let tr = Arc::clone(&transport);
                match tokio::task::spawn_blocking(move || {
                    crate::updater::check_and_apply(&cfg, &*tr)
                })
                .await
                {
                    Ok(Ok(crate::updater::UpdateOutcome::Staged(v))) => {
                        tracing::info!(version = %v, "app update staged; applying once Hive is closed");
                        // Retry soon: the app restarts itself to let the update apply.
                        delay = Duration::from_secs(2 * 60).min(interval);
                    }
                    Ok(Ok(crate::updater::UpdateOutcome::Applying(v))) => {
                        tracing::info!(version = %v, "applying app update");
                    }
                    Ok(Ok(_)) => {}
                    Ok(Err(e)) => tracing::warn!(error = %e, "app update check failed"),
                    Err(e) => tracing::warn!(error = %e, "app update task panicked"),
                }
                if crate::updater::relaunch_pending() {
                    delay = delay.min(Duration::from_secs(60));
                }
            }
        })
    };

    // Software installs queued by the server (Software Centre requests, tools set to Force Update).
    let install_task = {
        let transport = Arc::clone(&transport);
        let cancel = cancel.clone();
        let interval = config.software_install_poll_interval();
        let settings = crate::installs::InstallSettings {
            api_base_url: config.api_base_url.trim().to_string(),
            cert_thumbprint: config.certificate_thumbprint.clone(),
            package_dir: std::path::PathBuf::from(&config.software_package_directory),
            pinned_key_id: config.trusted_release_signing_key_id.clone(),
        };
        let enabled = config.enable_software_installs;
        tokio::spawn(async move {
            if !enable_network_sync || !enabled {
                return;
            }
            let memory = Arc::new(std::sync::Mutex::new(
                crate::installs::InstallMemory::default(),
            ));
            let mut delay = Duration::from_secs(60);
            loop {
                tokio::select! {
                    _ = cancel.cancelled() => return,
                    _ = tokio::time::sleep(delay) => {}
                }
                delay = interval;
                let tr = Arc::clone(&transport);
                let st = settings.clone();
                let mem = Arc::clone(&memory);
                let result = tokio::task::spawn_blocking(move || {
                    let mut memory = mem.lock().unwrap_or_else(|p| p.into_inner());
                    crate::installs::run_install_cycle(
                        &st,
                        &*tr,
                        &crate::installs::WindowsInstallHost,
                        &mut memory,
                        Utc::now(),
                    )
                })
                .await;
                match result {
                    Ok(Ok(outcomes)) => {
                        let mut changed = false;
                        if outcomes
                            .iter()
                            .any(|(_, o)| matches!(o, crate::installs::TargetOutcome::Deferred(_)))
                        {
                            // Re-check a held install as soon as its wait is over, not on the next regular poll.
                            delay = crate::installs::BUSY_RETRY
                                .to_std()
                                .map_or(interval, |d| d + Duration::from_secs(5));
                        }
                        for (target_id, outcome) in outcomes {
                            changed |= matches!(
                                outcome,
                                crate::installs::TargetOutcome::Verified
                                    | crate::installs::TargetOutcome::PendingReboot
                            );
                            tracing::info!(%target_id, ?outcome, "software install step");
                        }
                        if changed {
                            INVENTORY_NOW.notify_one();
                        }
                    }
                    Ok(Err(e)) => tracing::warn!(error = %e, "software install sync failed"),
                    Err(e) => tracing::warn!(error = %e, "software install task panicked"),
                }
            }
        })
    };

    // Lab workstation setup (Remote Desktop, Wake-on-LAN) and wake-capability reporting. Settings are
    // re-applied every few hours so they self-heal; the capability is re-sent when it changes.
    let setup_task = {
        let cfg = config.clone();
        let store = Arc::clone(&store);
        let transport = Arc::clone(&transport);
        let cancel = cancel.clone();
        tokio::spawn(async move {
            let reports_wake = cfg.configure_wake_on_lan || cfg.enable_wake_relay;
            let applies_setup = cfg.configure_remote_desktop || cfg.configure_wake_on_lan;
            let mut last_setup: Option<Instant> = None;
            let mut last_report: Option<(ReportWakeCapabilityRequest, Instant)> = None;
            let mut delay = Duration::from_secs(20);
            loop {
                tokio::select! {
                    _ = cancel.cancelled() => return,
                    _ = tokio::time::sleep(delay) => {}
                }
                delay = WAKE_CAPABILITY_CHECK_INTERVAL;

                if enable_network_sync {
                    let st = Arc::clone(&store);
                    let tr = Arc::clone(&transport);
                    let report_cfg = cfg.clone();
                    let _ = tokio::task::spawn_blocking(move || {
                        run_sign_in_report_cycle(
                            &*st,
                            &*tr,
                            &report_cfg,
                            hive_windows::signed_in_users::collect_signed_in_users,
                        )
                    })
                    .await;
                }

                if applies_setup
                    && last_setup.is_none_or(|t| t.elapsed() >= WORKSTATION_SETUP_INTERVAL)
                {
                    last_setup = Some(Instant::now());
                    let setup_cfg = cfg.clone();
                    let _ =
                        tokio::task::spawn_blocking(move || apply_workstation_setup(&setup_cfg))
                            .await;
                }

                if reports_wake && enable_network_sync {
                    let st = Arc::clone(&store);
                    let tr = Arc::clone(&transport);
                    let report_cfg = cfg.clone();
                    let previous = last_report.clone();
                    if let Ok(Some(sent)) = tokio::task::spawn_blocking(move || {
                        run_wake_capability_cycle(
                            &*st,
                            &*tr,
                            &report_cfg,
                            hive_windows::workstation_setup::collect_wake_capability,
                            previous.as_ref().map(|(c, at)| (c, at.elapsed())),
                        )
                    })
                    .await
                    {
                        last_report = Some((sent, Instant::now()));
                    }
                }
            }
        })
    };

    cancel.cancelled().await;
    ipc_stop.store(true, Ordering::Release);
    if !config.user_pipe_name.trim().is_empty() {
        NamedPipeServer::wake_accept_loop(&config.user_pipe_name);
    }

    let hb_abort = hb_task.abort_handle();
    let tel_abort = tel_task.abort_handle();
    let inv_abort = inv_task.abort_handle();
    let wake_abort = wake_task.abort_handle();
    let fleet_abort = fleet_task.abort_handle();
    update_task.abort();
    install_task.abort();
    setup_task.abort();

    let drain_res = tokio::time::timeout(STOP_DRAIN_DEADLINE, async {
        let _ = hb_task.await;
        let _ = tel_task.await;
        let _ = inv_task.await;
        let _ = wake_task.await;
        let _ = fleet_task.await;
        if let Some(handle) = ipc_task {
            let _ = handle.await;
        }
    })
    .await;

    if drain_res.is_err() {
        hb_abort.abort();
        tel_abort.abort();
        inv_abort.abort();
        wake_abort.abort();
        fleet_abort.abort();
    }
}

enum HeartbeatStep {
    Success(i32),
    Idle,
    TransientFail,
    RevokedOrHalted,
}

pub(crate) enum TelemetrySyncStep {
    Success,
    TransientFail,
    RevokedOrHalted,
}

fn upload_and_drain_telemetry_with_restore<S: AgentStore + ?Sized, T: AgentTransport + ?Sized>(
    store: &S,
    transport: &T,
    health: &AgentHealthCounters,
    api_base_url: &str,
    batch: &MetricsBatchRequest,
) -> (TelemetrySyncStep, bool) {
    let state = match store.get_device_state() {
        Ok(Some(s)) => s,
        Ok(None) => return (TelemetrySyncStep::Success, false),
        Err(_) => return (TelemetrySyncStep::TransientFail, true),
    };

    if is_terminal_enrollment_state(&state.enrollment_state) {
        return (TelemetrySyncStep::RevokedOrHalted, false);
    }
    if !state.enrollment_state.eq_ignore_ascii_case("Active") {
        return (TelemetrySyncStep::Success, false);
    }

    let now = Utc::now();
    if api_base_url.trim().is_empty() {
        let storage_err = enqueue_batch(store, batch, now).is_err();
        return (TelemetrySyncStep::TransientFail, storage_err);
    }

    // Drain queued backlog BEFORE current batch so older volume snapshots never overwrite newer state.
    let pending = match store.get_pending_outbound(MAX_DRAIN_PER_CYCLE) {
        Ok(items) => items,
        Err(_) => {
            let storage_err = enqueue_batch(store, batch, now).is_err();
            return (TelemetrySyncStep::TransientFail, storage_err);
        }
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
            Ok(resp) => {
                health
                    .telemetry_batches_sent
                    .fetch_add(1, Ordering::Relaxed);
                let _ = store.record_sync_success(Utc::now(), resp.server_time_utc);
                acked_ids.push(item.id);
            }
            Err(TransportError::UnauthorizedOrForbidden { .. }) => {
                if !acked_ids.is_empty() {
                    let _ = store.remove_outbound_batch(&acked_ids);
                }
                let _ = store.update_enrollment_state("Revoked", Utc::now());
                return (TelemetrySyncStep::RevokedOrHalted, false);
            }
            Err(_) => {
                if !acked_ids.is_empty() {
                    let _ = store.remove_outbound_batch(&acked_ids);
                }
                let _ = store.increment_retry(item.id);
                let storage_err = enqueue_batch(store, batch, now).is_err();
                return (TelemetrySyncStep::TransientFail, storage_err);
            }
        }
    }

    if !acked_ids.is_empty() {
        let _ = store.remove_outbound_batch(&acked_ids);
    }

    match transport.upload_metrics(api_base_url, state.certificate_thumbprint.as_deref(), batch) {
        Ok(resp) => {
            health
                .telemetry_batches_sent
                .fetch_add(1, Ordering::Relaxed);
            let _ = store.record_sync_success(Utc::now(), resp.server_time_utc);
            (TelemetrySyncStep::Success, false)
        }
        Err(TransportError::UnauthorizedOrForbidden { .. }) => {
            let _ = store.update_enrollment_state("Revoked", Utc::now());
            (TelemetrySyncStep::RevokedOrHalted, false)
        }
        Err(_) => {
            let storage_err = enqueue_batch(store, batch, now).is_err();
            (TelemetrySyncStep::TransientFail, storage_err)
        }
    }
}

/// Protected Forensic Work Mode was removed. A PC that had it switched on before upgrading would otherwise
/// keep it in its local store, so clear the saved lock and device flag once at start-up.
fn clear_legacy_protection_lock<S>(store: &S)
where
    S: AgentStore + ?Sized,
{
    let now = Utc::now();
    if load_maintenance_lock(store).is_some_and(|lock| lock.manual_protected_mode) {
        let cleared = MaintenanceLockRecord {
            manual_protected_mode: false,
            reason_code: String::new(),
            locked_by_sid: None,
            updated_utc: Some(now),
        };
        if let Ok(json) = serde_json::to_string(&cleared) {
            let _ = store.save_sync_cursor(MAINTENANCE_LOCK_CURSOR_KEY, &json, now);
        }
    }
    if let Ok(Some(mut state)) = store.get_device_state()
        && state.protected_mode_active
    {
        state.protected_mode_active = false;
        state.updated_at_utc = now;
        let _ = store.save_device_state(&state);
    }
}

#[cfg(test)]
fn upload_and_drain_telemetry<S: AgentStore + ?Sized, T: AgentTransport + ?Sized>(
    store: &S,
    transport: &T,
    health: &AgentHealthCounters,
    api_base_url: &str,
    batch: &MetricsBatchRequest,
) -> TelemetrySyncStep {
    upload_and_drain_telemetry_with_restore(store, transport, health, api_base_url, batch).0
}

fn upload_and_drain_typed<S, Payload, F>(
    store: &S,
    item_type: &str,
    coalesce_key: Option<&str>,
    payload: &Payload,
    now: DateTime<Utc>,
    api_base_url: &str,
    mut send_fn: F,
) -> (TelemetrySyncStep, bool)
where
    S: AgentStore + ?Sized,
    Payload: Serialize + DeserializeOwned,
    F: FnMut(Option<&str>, &Payload) -> Result<Option<DateTime<Utc>>, TransportError>,
{
    let state = match store.get_device_state() {
        Ok(Some(s)) => s,
        Ok(None) => return (TelemetrySyncStep::Success, false),
        Err(_) => return (TelemetrySyncStep::TransientFail, false),
    };

    if is_terminal_enrollment_state(&state.enrollment_state) {
        return (TelemetrySyncStep::RevokedOrHalted, false);
    }
    if !state.enrollment_state.eq_ignore_ascii_case("Active") {
        return (TelemetrySyncStep::Success, false);
    }

    let enqueue = |store_ref: &S, p: &Payload, ts: DateTime<Utc>| -> bool {
        serde_json::to_string(p)
            .ok()
            .and_then(|json| {
                store_ref
                    .enqueue_outbound(item_type, &json, false, coalesce_key, ts)
                    .ok()
            })
            .flatten()
            .is_some()
    };

    if api_base_url.trim().is_empty() {
        let persisted = enqueue(store, payload, now);
        return (TelemetrySyncStep::TransientFail, persisted);
    }

    // Coalesced snapshots (inventory, OS observation): upload latest first, then clear stale queued copies.
    if coalesce_key.is_some() {
        match send_fn(state.certificate_thumbprint.as_deref(), payload) {
            Ok(server_ts_opt) => {
                let _ = store.record_sync_success(now, server_ts_opt.unwrap_or(now));
                if let Ok(pending) = store.get_pending_outbound(MAX_DRAIN_PER_CYCLE * 4) {
                    let stale_ids: Vec<i64> = pending
                        .into_iter()
                        .filter(|item| item.item_type == item_type)
                        .map(|item| item.id)
                        .collect();
                    if !stale_ids.is_empty() {
                        let _ = store.remove_outbound_batch(&stale_ids);
                    }
                }
                return (TelemetrySyncStep::Success, true);
            }
            Err(TransportError::UnauthorizedOrForbidden { .. }) => {
                let _ = store.update_enrollment_state("Revoked", now);
                return (TelemetrySyncStep::RevokedOrHalted, false);
            }
            Err(_) => {
                let persisted = enqueue(store, payload, now);
                return (TelemetrySyncStep::TransientFail, persisted);
            }
        }
    }

    // Non-coalesced ordered items (health events): drain backlog BEFORE uploading current batch.
    let pending = match store.get_pending_outbound(MAX_DRAIN_PER_CYCLE * 4) {
        Ok(items) => items,
        Err(_) => {
            let persisted = enqueue(store, payload, now);
            return (TelemetrySyncStep::TransientFail, persisted);
        }
    };

    let mut acked_ids = Vec::new();
    for item in pending {
        if item.item_type != item_type {
            continue;
        }
        let queued: Payload = match serde_json::from_str(&item.payload_json) {
            Ok(v) => v,
            Err(_) => {
                acked_ids.push(item.id);
                continue;
            }
        };
        match send_fn(state.certificate_thumbprint.as_deref(), &queued) {
            Ok(server_ts_opt) => {
                if let Some(ts) = server_ts_opt {
                    let _ = store.record_sync_success(Utc::now(), ts);
                }
                acked_ids.push(item.id);
            }
            Err(TransportError::UnauthorizedOrForbidden { .. }) => {
                if !acked_ids.is_empty() {
                    let _ = store.remove_outbound_batch(&acked_ids);
                }
                let _ = store.update_enrollment_state("Revoked", Utc::now());
                return (TelemetrySyncStep::RevokedOrHalted, false);
            }
            Err(_) => {
                if !acked_ids.is_empty() {
                    let _ = store.remove_outbound_batch(&acked_ids);
                }
                let _ = store.increment_retry(item.id);
                let persisted = enqueue(store, payload, now);
                return (TelemetrySyncStep::TransientFail, persisted);
            }
        }
    }

    if !acked_ids.is_empty() {
        let _ = store.remove_outbound_batch(&acked_ids);
    }

    match send_fn(state.certificate_thumbprint.as_deref(), payload) {
        Ok(server_ts_opt) => {
            let _ = store.record_sync_success(now, server_ts_opt.unwrap_or(now));
            (TelemetrySyncStep::Success, true)
        }
        Err(TransportError::UnauthorizedOrForbidden { .. }) => {
            let _ = store.update_enrollment_state("Revoked", now);
            (TelemetrySyncStep::RevokedOrHalted, false)
        }
        Err(_) => {
            let persisted = enqueue(store, payload, now);
            (TelemetrySyncStep::TransientFail, persisted)
        }
    }
}

pub(crate) fn run_inventory_cycle<S: AgentStore + ?Sized, T: AgentTransport + ?Sized>(
    store: &S,
    transport: &T,
    health: &AgentHealthCounters,
    api_base_url: &str,
    snapshot: &InventorySnapshotRequest,
) -> TelemetrySyncStep {
    let (step, _) = upload_and_drain_typed(
        store,
        SOFTWARE_INVENTORY_ITEM_TYPE,
        Some(SOFTWARE_INVENTORY_ITEM_TYPE),
        snapshot,
        Utc::now(),
        api_base_url,
        |tp, item| {
            let resp = transport.upload_inventory(api_base_url, tp, item)?;
            health
                .inventory_snapshots_sent
                .fetch_add(1, Ordering::Relaxed);
            Ok(Some(resp.server_time_utc))
        },
    );
    step
}

const WORKSTATION_SETUP_INTERVAL: Duration = Duration::from_secs(6 * 60 * 60);
const WAKE_CAPABILITY_CHECK_INTERVAL: Duration = Duration::from_secs(15 * 60);
/// Unchanged capabilities are re-sent this often so the server recovers if it lost the record.
const WAKE_CAPABILITY_REFRESH: Duration = Duration::from_secs(12 * 60 * 60);

fn apply_workstation_setup(cfg: &AgentConfig) {
    use hive_windows::workstation_setup::{apply_remote_desktop, apply_wake_on_lan};
    if cfg.configure_remote_desktop {
        match apply_remote_desktop(
            &cfg.remote_desktop_user_sids,
            &cfg.remote_desktop_revoke_sids,
            &cfg.remote_desktop_allowed_addresses,
        ) {
            Ok(result) => tracing::info!(%result, "remote desktop configuration applied"),
            Err(error) => tracing::warn!(%error, "remote desktop configuration failed"),
        }
    }
    if cfg.configure_wake_on_lan {
        match apply_wake_on_lan() {
            Ok(result) => tracing::info!(%result, "wake-on-lan configuration applied"),
            Err(error) => tracing::warn!(%error, "wake-on-lan configuration failed"),
        }
    }
}

/// Reports the users signed in right now; the server counts distinct logons to assign the workstation to its
/// most frequent user. Returns whether a report was sent.
pub(crate) fn run_sign_in_report_cycle<S, T, C>(
    store: &S,
    transport: &T,
    config: &AgentConfig,
    collect: C,
) -> bool
where
    S: AgentStore + ?Sized,
    T: AgentTransport + ?Sized,
    C: FnOnce() -> Vec<hive_protocol::dto::AgentSignedInUserDto>,
{
    let Some(state) = store.get_device_state().ok().flatten() else {
        return false;
    };
    if !state.enrollment_state.eq_ignore_ascii_case("Active")
        || config.api_base_url.trim().is_empty()
    {
        return false;
    }
    let users = collect();
    if users.is_empty() {
        return false;
    }
    let report = hive_protocol::dto::AgentSignInReportRequest { users };
    match transport.report_sign_ins(
        &config.api_base_url,
        state.certificate_thumbprint.as_deref(),
        &report,
    ) {
        Ok(()) => true,
        Err(error) => {
            tracing::warn!(%error, "sign-in report failed");
            false
        }
    }
}

/// Sends this machine's wake capability when it changed since `previous` (or that report is old).
/// Returns the capability the server accepted, if one was sent.
pub(crate) fn run_wake_capability_cycle<S, T, C>(
    store: &S,
    transport: &T,
    config: &AgentConfig,
    collect: C,
    previous: Option<(&ReportWakeCapabilityRequest, Duration)>,
) -> Option<ReportWakeCapabilityRequest>
where
    S: AgentStore + ?Sized,
    T: AgentTransport + ?Sized,
    C: FnOnce() -> Option<ReportWakeCapabilityRequest>,
{
    let state = store.get_device_state().ok().flatten()?;
    if !state.enrollment_state.eq_ignore_ascii_case("Active")
        || config.api_base_url.trim().is_empty()
    {
        return None;
    }
    let capability = collect()?;
    if previous.is_some_and(|(sent, age)| *sent == capability && age < WAKE_CAPABILITY_REFRESH) {
        return None;
    }
    match transport.report_wake_capability(
        &config.api_base_url,
        state.certificate_thumbprint.as_deref(),
        &capability,
    ) {
        Ok(()) => {
            tracing::info!(
                subnet = %capability.subnet_cidr,
                interface = %capability.interface_name,
                "wake capability reported"
            );
            Some(capability)
        }
        Err(error) => {
            tracing::warn!(%error, "wake capability report failed");
            None
        }
    }
}

/// The relay allowlist: the configured subnets, or (when none are configured) the relay's own wired subnet,
/// which is the only one a directed broadcast from this machine reliably reaches.
fn effective_relay_subnets(
    config: &AgentConfig,
    local_subnet: impl FnOnce() -> Option<String>,
) -> Vec<String> {
    if config.allowed_wake_relay_subnets.is_empty() {
        local_subnet().into_iter().collect()
    } else {
        config.allowed_wake_relay_subnets.clone()
    }
}

pub(crate) fn run_wake_relay_cycle<
    S: AgentStore + ?Sized,
    T: AgentTransport + ?Sized,
    U: UdpBroadcastTransport,
>(
    store: &S,
    transport: &T,
    executor: &WakeOnLanRelayExecutor<U>,
    health: &AgentHealthCounters,
    config: &AgentConfig,
) -> TelemetrySyncStep {
    run_wake_relay_cycle_at(store, transport, executor, health, config, Utc::now())
}

pub(crate) fn run_wake_relay_cycle_at<
    S: AgentStore + ?Sized,
    T: AgentTransport + ?Sized,
    U: UdpBroadcastTransport,
>(
    store: &S,
    transport: &T,
    executor: &WakeOnLanRelayExecutor<U>,
    health: &AgentHealthCounters,
    config: &AgentConfig,
    utc_now: DateTime<Utc>,
) -> TelemetrySyncStep {
    if !config.enable_wake_relay {
        return TelemetrySyncStep::Success;
    }

    let state = match store.get_device_state() {
        Ok(Some(s)) => s,
        Ok(None) => return TelemetrySyncStep::Success,
        Err(_) => return TelemetrySyncStep::TransientFail,
    };

    if is_terminal_enrollment_state(&state.enrollment_state) {
        return TelemetrySyncStep::RevokedOrHalted;
    }
    if !state.enrollment_state.eq_ignore_ascii_case("Active")
        || config.api_base_url.trim().is_empty()
    {
        return TelemetrySyncStep::Success;
    }
    let Some(relay_device_id) = state.device_id else {
        return TelemetrySyncStep::Success;
    };

    let permits_resp = match transport.fetch_wake_permits(
        &config.api_base_url,
        state.certificate_thumbprint.as_deref(),
    ) {
        Ok(resp) => resp,
        Err(TransportError::UnauthorizedOrForbidden { .. }) => {
            let _ = store.update_enrollment_state("Revoked", Utc::now());
            return TelemetrySyncStep::RevokedOrHalted;
        }
        Err(_) => return TelemetrySyncStep::TransientFail,
    };

    let allowed_subnets = if permits_resp.permits.is_empty() {
        Vec::new()
    } else {
        effective_relay_subnets(config, hive_windows::workstation_setup::local_wake_subnet)
    };
    for permit in &permits_resp.permits {
        let exec_res = executor.execute(
            config.enable_wake_relay,
            &allowed_subnets,
            relay_device_id,
            permit,
            &permits_resp.permit_signing_public_key_pem,
            utc_now,
        );
        let report = ReportWakeAttemptRequest {
            permit_id: permit.permit_id,
            outcome: if exec_res.sent {
                "Sent".to_string()
            } else {
                "Failed".to_string()
            },
            message: Some(exec_res.message),
        };
        match transport.report_wake_attempt(
            &config.api_base_url,
            state.certificate_thumbprint.as_deref(),
            permit.wake_request_id,
            &report,
        ) {
            Ok(_) => {
                if exec_res.sent {
                    health.wake_relays_sent.fetch_add(1, Ordering::Relaxed);
                }
            }
            Err(TransportError::UnauthorizedOrForbidden { .. }) => {
                let _ = store.update_enrollment_state("Revoked", Utc::now());
                return TelemetrySyncStep::RevokedOrHalted;
            }
            Err(_) => return TelemetrySyncStep::TransientFail,
        }
    }

    TelemetrySyncStep::Success
}

pub(crate) fn run_fleet_cycle<S: AgentStore + ?Sized, T: AgentTransport + ?Sized>(
    store: &S,
    transport: &T,
    health: &AgentHealthCounters,
    config: &AgentConfig,
    os_obs: &OsObservationRequest,
    raw_health_events: &[SanitizedHealthEventDto],
    next_bookmark: Option<&str>,
) -> TelemetrySyncStep {
    if !config.enable_fleet_intelligence_collection {
        return TelemetrySyncStep::Success;
    }

    let now = Utc::now();
    let (os_step, _) = upload_and_drain_typed(
        store,
        OS_OBSERVATION_ITEM_TYPE,
        Some(OS_OBSERVATION_ITEM_TYPE),
        os_obs,
        now,
        &config.api_base_url,
        |tp, obs| {
            transport.upload_os_observation(&config.api_base_url, tp, obs)?;
            health
                .fleet_observations_sent
                .fetch_add(1, Ordering::Relaxed);
            Ok(None)
        },
    );
    if matches!(os_step, TelemetrySyncStep::RevokedOrHalted) {
        return TelemetrySyncStep::RevokedOrHalted;
    }

    let mut final_step = os_step;
    if !raw_health_events.is_empty()
        && let Ok(batch) =
            sanitize_health_events(os_obs.boot_id, os_obs.sequence, raw_health_events.to_vec())
    {
        let (ev_step, persisted_or_uploaded) = upload_and_drain_typed(
            store,
            HEALTH_EVENTS_ITEM_TYPE,
            None,
            &batch,
            Utc::now(),
            &config.api_base_url,
            |tp, b| {
                transport.upload_health_events(&config.api_base_url, tp, b)?;
                health
                    .fleet_observations_sent
                    .fetch_add(1, Ordering::Relaxed);
                Ok(None)
            },
        );
        if matches!(ev_step, TelemetrySyncStep::RevokedOrHalted) {
            return TelemetrySyncStep::RevokedOrHalted;
        }
        // Only advance fleet health bookmarks after durable queue persistence or 2xx upload.
        if persisted_or_uploaded && let Some(bm) = next_bookmark {
            let _ = store.save_sync_cursor(FLEET_HEALTH_BOOKMARKS_CURSOR_KEY, bm, Utc::now());
        }
        if matches!(ev_step, TelemetrySyncStep::TransientFail) {
            final_step = TelemetrySyncStep::TransientFail;
        }
    }

    final_step
}

/// Uploads the hardware inventory (latest snapshot coalesced in the durable queue while offline).
pub(crate) fn run_hardware_cycle<S: AgentStore + ?Sized, T: AgentTransport + ?Sized>(
    store: &S,
    transport: &T,
    health: &AgentHealthCounters,
    config: &AgentConfig,
    hardware: &HardwareObservationRequest,
) -> TelemetrySyncStep {
    if !config.enable_fleet_intelligence_collection {
        return TelemetrySyncStep::Success;
    }
    let (step, _) = upload_and_drain_typed(
        store,
        HARDWARE_OBSERVATION_ITEM_TYPE,
        Some(HARDWARE_OBSERVATION_ITEM_TYPE),
        hardware,
        Utc::now(),
        &config.api_base_url,
        |tp, obs| {
            transport.upload_hardware_observation(&config.api_base_url, tp, obs)?;
            health
                .fleet_observations_sent
                .fetch_add(1, Ordering::Relaxed);
            Ok(None)
        },
    );
    step
}

fn enqueue_batch<S: AgentStore + ?Sized>(
    store: &S,
    batch: &MetricsBatchRequest,
    now: chrono::DateTime<Utc>,
) -> Result<Option<i64>, hive_store::StoreError> {
    let json = serde_json::to_string(batch)
        .map_err(|e| hive_store::StoreError::Backend(format!("Batch serialize failed: {e}")))?;
    store.enqueue_outbound(TELEMETRY_BATCH_ITEM_TYPE, &json, false, None, now)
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
            user_pipe_name: String::new(),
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
            user_pipe_name: String::new(),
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
            user_pipe_name: String::new(),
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

    #[test]
    fn inventory_offline_coalesces_into_single_row_and_drains_online() {
        let dir = TempDir::new().unwrap();
        let db_path = dir.path().join("inv-coalesce.db");
        let store =
            SqliteAgentStore::from_file_path(&db_path, 1000, 16 * 1024 * 1024, 4 * 1024 * 1024)
                .unwrap();
        store.initialize().unwrap();
        store.save_device_state(&active_state()).unwrap();

        let transport = FakeTransport::new();
        let health = AgentHealthCounters::default();
        transport.set_failure(Some(FakeFailure::Transient("offline".into())));

        let snap1 = InventorySnapshotRequest {
            detection_revision: 1,
            is_complete: true,
            items: vec![],
            captured_at_utc: Utc::now(),
        };
        let snap2 = InventorySnapshotRequest {
            detection_revision: 2,
            is_complete: true,
            items: vec![],
            captured_at_utc: Utc::now(),
        };
        let snap3 = InventorySnapshotRequest {
            detection_revision: 3,
            is_complete: true,
            items: vec![],
            captured_at_utc: Utc::now(),
        };

        assert!(matches!(
            run_inventory_cycle(
                &store,
                &transport,
                &health,
                "https://hive.synth.local",
                &snap1
            ),
            TelemetrySyncStep::TransientFail
        ));
        assert!(matches!(
            run_inventory_cycle(
                &store,
                &transport,
                &health,
                "https://hive.synth.local",
                &snap2
            ),
            TelemetrySyncStep::TransientFail
        ));
        assert_eq!(store.get_outbound_count().unwrap(), 1);

        transport.set_failure(None);
        assert!(matches!(
            run_inventory_cycle(
                &store,
                &transport,
                &health,
                "https://hive.synth.local",
                &snap3
            ),
            TelemetrySyncStep::Success
        ));
        assert_eq!(store.get_outbound_count().unwrap(), 0);
        let uploaded = transport.recorded_inventories();
        assert_eq!(uploaded.len(), 1);
        assert_eq!(uploaded[0].detection_revision, 3);
    }

    #[test]
    fn telemetry_drains_backlog_before_current_and_exponential_backoff_exceeds_cadence() {
        use hive_protocol::dto::VolumeSnapshotDto;

        let store = InMemoryAgentStore::default();
        store.save_device_state(&active_state()).unwrap();
        let transport = FakeTransport::new();
        let health = AgentHealthCounters::default();
        let now = Utc::now();

        let older = MetricsBatchRequest {
            samples: vec![],
            volumes: Some(vec![VolumeSnapshotDto {
                volume_id: "C:\\".into(),
                drive_type: "Fixed".into(),
                total_bytes: 1000,
                free_bytes: 100,
                observed_at_utc: now - chrono::TimeDelta::seconds(60),
            }]),
            process_snapshot: None,
        };
        let newer = MetricsBatchRequest {
            samples: vec![],
            volumes: Some(vec![VolumeSnapshotDto {
                volume_id: "C:\\".into(),
                drive_type: "Fixed".into(),
                total_bytes: 1000,
                free_bytes: 200,
                observed_at_utc: now,
            }]),
            process_snapshot: None,
        };

        transport.set_failure(Some(FakeFailure::Transient("offline".into())));
        assert!(matches!(
            upload_and_drain_telemetry(
                &store,
                &transport,
                &health,
                "https://hive.synth.local",
                &older
            ),
            TelemetrySyncStep::TransientFail
        ));
        assert_eq!(store.get_outbound_count().unwrap(), 1);

        transport.set_failure(None);
        assert!(matches!(
            upload_and_drain_telemetry(
                &store,
                &transport,
                &health,
                "https://hive.synth.local",
                &newer
            ),
            TelemetrySyncStep::Success
        ));
        assert_eq!(store.get_outbound_count().unwrap(), 0);
        let sent = transport.recorded_metric_batches();
        assert_eq!(sent.len(), 2);
        // Older queued batch MUST arrive before the newer volume snapshot.
        assert_eq!(sent[0].volumes.as_ref().unwrap()[0].free_bytes, 100);
        assert_eq!(sent[1].volumes.as_ref().unwrap()[0].free_bytes, 200);

        // Verify exponential backoff grows well past the 15s cadence on repeated failures.
        let base = Duration::from_secs(15);
        let b4 = compute_jittered_backoff(4, base);
        assert!(b4 > base);
    }

    #[test]
    fn wake_relay_disabled_has_zero_traffic_and_enabled_executes_signed_permit() {
        use hive_protocol::dto::{AgentWakePermitsResponse, WakeRelayPermitDto};
        use hive_windows::wake::MAGIC_PACKET_LEN;
        use serde::Deserialize;
        use std::net::Ipv4Addr;
        use std::path::PathBuf;

        #[derive(Default)]
        struct FakeUdp(std::sync::Mutex<Vec<(Ipv4Addr, u16, [u8; MAGIC_PACKET_LEN])>>);
        impl UdpBroadcastTransport for FakeUdp {
            fn send_packet(
                &self,
                packet: &[u8; MAGIC_PACKET_LEN],
                broadcast_ip: Ipv4Addr,
                port: u16,
            ) -> Result<(), String> {
                self.0.lock().unwrap().push((broadcast_ip, port, *packet));
                Ok(())
            }
        }

        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct WakeVector {
            public_key_pem: String,
            signed_permit: WakeRelayPermitDto,
        }

        let vec_path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("..")
            .join("..")
            .join("..")
            .join("protocol")
            .join("agent-v1")
            .join("signing")
            .join("wake-permit-vector.json");
        let wake: WakeVector =
            serde_json::from_str(&std::fs::read_to_string(vec_path).unwrap()).unwrap();

        let store = InMemoryAgentStore::default();
        let mut state = active_state();
        state.device_id = Some(wake.signed_permit.relay_device_id);
        store.save_device_state(&state).unwrap();

        let transport = FakeTransport::new();
        transport.set_wake_permits(AgentWakePermitsResponse {
            server_utc: wake.signed_permit.issued_at_utc,
            permit_signing_public_key_pem: wake.public_key_pem,
            permits: vec![wake.signed_permit.clone()],
        });

        let health = AgentHealthCounters::default();
        let executor = WakeOnLanRelayExecutor::new(FakeUdp::default());
        let disabled_cfg = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            enable_wake_relay: false,
            ..Default::default()
        };
        let valid_now = wake.signed_permit.issued_at_utc + chrono::TimeDelta::seconds(5);
        assert!(matches!(
            run_wake_relay_cycle_at(
                &store,
                &transport,
                &executor,
                &health,
                &disabled_cfg,
                valid_now
            ),
            TelemetrySyncStep::Success
        ));
        assert_eq!(transport.recorded_wake_fetch_count(), 0);
        assert!(transport.recorded_wake_attempts().is_empty());

        let enabled_cfg = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            enable_wake_relay: true,
            allowed_wake_relay_subnets: vec![wake.signed_permit.approved_subnet_cidr.clone()],
            ..Default::default()
        };
        assert!(matches!(
            run_wake_relay_cycle_at(
                &store,
                &transport,
                &executor,
                &health,
                &enabled_cfg,
                valid_now
            ),
            TelemetrySyncStep::Success
        ));
        assert_eq!(transport.recorded_wake_fetch_count(), 1);
        let attempts = transport.recorded_wake_attempts();
        assert_eq!(attempts.len(), 1);
        assert_eq!(attempts[0].1.outcome, "Sent");
    }

    #[test]
    fn fleet_disabled_has_zero_traffic_and_enabled_uploads_os_and_saves_bookmark() {
        let store = InMemoryAgentStore::default();
        store.save_device_state(&active_state()).unwrap();
        let transport = FakeTransport::new();
        let health = AgentHealthCounters::default();
        let info = WindowsMachineInfoProvider::new().get_machine_info();
        let os_obs = WindowsOsObservationCollector::new().collect(info.boot_id, 1);

        let raw_events = vec![SanitizedHealthEventDto {
            channel: "System".to_string(),
            provider: "Disk".to_string(),
            event_id: 7,
            level: "Error".to_string(),
            category: "Storage".to_string(),
            sanitised_reason: "Disk IO error on Device".to_string(),
            record_id: 101,
            channel_generation: 1,
            occurred_at_utc: Utc::now(),
            occurrence_count: 1,
        }];

        let disabled_cfg = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            enable_fleet_intelligence_collection: false,
            ..Default::default()
        };
        assert!(matches!(
            run_fleet_cycle(
                &store,
                &transport,
                &health,
                &disabled_cfg,
                &os_obs,
                &raw_events,
                Some("bm-1"),
            ),
            TelemetrySyncStep::Success
        ));
        assert!(transport.recorded_os_observations().is_empty());
        assert!(transport.recorded_health_batches().is_empty());
        assert_eq!(
            store
                .get_sync_cursor(FLEET_HEALTH_BOOKMARKS_CURSOR_KEY)
                .unwrap(),
            None
        );

        let enabled_cfg = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            enable_fleet_intelligence_collection: true,
            ..Default::default()
        };
        assert!(matches!(
            run_fleet_cycle(
                &store,
                &transport,
                &health,
                &enabled_cfg,
                &os_obs,
                &raw_events,
                Some("bm-2"),
            ),
            TelemetrySyncStep::Success
        ));
        assert_eq!(transport.recorded_os_observations().len(), 1);
        assert_eq!(transport.recorded_health_batches().len(), 1);
        assert_eq!(
            store
                .get_sync_cursor(FLEET_HEALTH_BOOKMARKS_CURSOR_KEY)
                .unwrap()
                .as_deref(),
            Some("bm-2")
        );
    }

    #[test]
    fn hardware_cycle_uploads_only_when_fleet_collection_enabled() {
        let store = InMemoryAgentStore::default();
        store.save_device_state(&active_state()).unwrap();
        let transport = FakeTransport::new();
        let health = AgentHealthCounters::default();
        let info = WindowsMachineInfoProvider::new().get_machine_info();
        let hw = hive_windows::hardware::WindowsHardwareCollector::new().collect(info.boot_id, 1);

        let mut cfg = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            enable_fleet_intelligence_collection: false,
            ..Default::default()
        };
        run_hardware_cycle(&store, &transport, &health, &cfg, &hw);
        assert!(transport.recorded_hardware_observations().is_empty());

        cfg.enable_fleet_intelligence_collection = true;
        assert!(matches!(
            run_hardware_cycle(&store, &transport, &health, &cfg, &hw),
            TelemetrySyncStep::Success
        ));
        let sent = transport.recorded_hardware_observations();
        assert_eq!(sent.len(), 1);
        assert!(sent[0].cpu.is_some());
    }

    fn capability(subnet: &str) -> ReportWakeCapabilityRequest {
        ReportWakeCapabilityRequest {
            interface_name: "Ethernet".into(),
            mac_address: "00:1B:21:AA:BB:CC".into(),
            subnet_cidr: subnet.into(),
            broadcast_address: "10.1.2.255".into(),
            sleep_capability: "Supported".into(),
            hibernate_capability: "Supported".into(),
            shutdown_capability: "Supported".into(),
            is_wired_ethernet: true,
        }
    }

    #[test]
    fn sign_ins_are_reported_only_when_enrolled_and_someone_is_signed_in() {
        let store = InMemoryAgentStore::default();
        let transport = FakeTransport::new();
        let cfg = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            ..Default::default()
        };
        let user = || {
            vec![hive_protocol::dto::AgentSignedInUserDto {
                user_sid: "S-1-5-21-1-2-3-1347".into(),
                account_name: Some("CCU\\48348".into()),
                display_name: Some("Luke Mulvaney".into()),
                logon_at_utc: Some(Utc::now()),
                session_state: "Active".into(),
            }]
        };

        assert!(!run_sign_in_report_cycle(&store, &transport, &cfg, user));
        store.save_device_state(&active_state()).unwrap();
        assert!(!run_sign_in_report_cycle(
            &store,
            &transport,
            &cfg,
            Vec::new
        ));
        assert!(run_sign_in_report_cycle(&store, &transport, &cfg, user));

        let reports = transport.recorded_sign_in_reports();
        assert_eq!(reports.len(), 1);
        assert_eq!(
            reports[0].users[0].display_name.as_deref(),
            Some("Luke Mulvaney")
        );
    }

    #[test]
    fn wake_capability_is_reported_on_change_or_refresh_only() {
        let store = InMemoryAgentStore::default();
        let transport = FakeTransport::new();
        let cfg = AgentConfig {
            api_base_url: "https://hive.synth.local".into(),
            configure_wake_on_lan: true,
            ..Default::default()
        };
        let cap = capability("10.1.2.0/24");

        // Not enrolled yet: nothing is sent.
        assert!(
            run_wake_capability_cycle(&store, &transport, &cfg, || Some(cap.clone()), None)
                .is_none()
        );
        store.save_device_state(&active_state()).unwrap();

        let sent = run_wake_capability_cycle(&store, &transport, &cfg, || Some(cap.clone()), None)
            .unwrap();
        assert_eq!(sent, cap);
        let recent = Some((&sent, Duration::from_secs(60)));
        assert!(
            run_wake_capability_cycle(&store, &transport, &cfg, || Some(cap.clone()), recent)
                .is_none()
        );
        assert!(run_wake_capability_cycle(&store, &transport, &cfg, || None, recent).is_none());

        let moved = capability("10.9.9.0/24");
        assert!(
            run_wake_capability_cycle(&store, &transport, &cfg, || Some(moved.clone()), recent)
                .is_some()
        );
        let stale = Some((&sent, WAKE_CAPABILITY_REFRESH));
        assert!(
            run_wake_capability_cycle(&store, &transport, &cfg, || Some(cap.clone()), stale)
                .is_some()
        );
        assert_eq!(transport.recorded_wake_capabilities().len(), 3);
    }

    #[test]
    fn relay_allowlist_defaults_to_the_local_subnet() {
        let mut cfg = AgentConfig::default();
        assert_eq!(
            effective_relay_subnets(&cfg, || Some("10.1.2.0/24".into())),
            vec!["10.1.2.0/24".to_string()]
        );
        assert!(effective_relay_subnets(&cfg, || None).is_empty());
        cfg.allowed_wake_relay_subnets = vec!["192.168.5.0/24".into()];
        assert_eq!(
            effective_relay_subnets(&cfg, || Some("10.1.2.0/24".into())),
            vec!["192.168.5.0/24".to_string()]
        );
    }
}
