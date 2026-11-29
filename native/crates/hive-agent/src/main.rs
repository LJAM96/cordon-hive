mod config;
mod enroll;
mod health;
mod ipc_server;
mod runtime_state;
mod scheduler;
mod service;

use std::sync::Arc;
use std::time::Duration;

use chrono::Utc;
use hive_store::{AgentDeviceState, AgentStore, InMemoryAgentStore, SqliteAgentStore};
use hive_transport::{FakeTransport, WinHttpConfig, WinHttpTransport};
use tokio_util::sync::CancellationToken;
use tracing::{info, warn};
use tracing_subscriber::EnvFilter;
use uuid::Uuid;

use crate::config::AgentConfig;
use crate::health::AgentHealthCounters;
use crate::scheduler::run_agent_runtime;

fn init_tracing() {
    let filter = EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new("info"));
    let _ = tracing_subscriber::fmt()
        .with_env_filter(filter)
        .with_target(false)
        .compact()
        .try_init();
}

#[tokio::main]
async fn run_console_synthetic(duration_secs: u64) -> i32 {
    let config = AgentConfig {
        api_base_url: "https://synth.local".to_string(),
        user_pipe_name: format!("CordonHive.Agent.User.Synth.{}", std::process::id()),
        ..Default::default()
    };
    if let Err(err) = config.validate() {
        eprintln!("Invalid config: {err}");
        return 1;
    }

    let store = Arc::new(InMemoryAgentStore::default());
    let _ = store.save_device_state(&AgentDeviceState {
        device_id: Some(Uuid::new_v4()),
        site_id: Some(config.site_id.clone()),
        certificate_thumbprint: None,
        enrollment_state: "Active".to_string(),
        policy_revision: 1,
        last_heartbeat_utc: None,
        protected_mode_active: false,
        updated_at_utc: Utc::now(),
    });
    let transport = Arc::new(FakeTransport::new());
    let health = Arc::new(AgentHealthCounters::default());
    let cancel = CancellationToken::new();

    info!(
        duration_secs,
        "Running hive-agent in synthetic console mode (zero production traffic). Press Ctrl+C to stop."
    );
    let c2 = cancel.clone();
    tokio::spawn(async move {
        if tokio::signal::ctrl_c().await.is_ok() {
            c2.cancel();
        }
    });

    // Cap synthetic run automatically after duration_secs if stdin/ctrl+c isn't wired in non-interactive shells.
    let c3 = cancel.clone();
    tokio::spawn(async move {
        tokio::time::sleep(Duration::from_secs(duration_secs.max(1))).await;
        c3.cancel();
    });

    run_agent_runtime(config, store, transport, Arc::clone(&health), cancel).await;
    let snap = health.snapshot();
    info!(?snap, "Synthetic console run completed.");
    0
}

fn run_enroll_cli(args: &[String]) -> i32 {
    let config = AgentConfig::default();
    let store = match SqliteAgentStore::from_file_path(
        &config.database_path,
        config.max_queue_items as usize,
        config.max_queue_bytes,
        config.critical_reserved_bytes,
    ) {
        Ok(s) => s,
        Err(err) => {
            eprintln!("Failed to open local store: {err}");
            return 1;
        }
    };
    let transport = WinHttpTransport::new(WinHttpConfig::default());

    match enroll::run_enroll(args, &config, &store, &transport) {
        Ok(()) => 0,
        Err(err) => {
            eprintln!("{err}");
            1
        }
    }
}

fn main() {
    init_tracing();

    let args: Vec<String> = std::env::args().skip(1).collect();
    if args
        .first()
        .is_some_and(|a| a.eq_ignore_ascii_case("enroll"))
    {
        std::process::exit(run_enroll_cli(&args));
    }

    if args.iter().any(|a| a.eq_ignore_ascii_case("--console"))
        && args.iter().any(|a| a.eq_ignore_ascii_case("--synthetic"))
    {
        let duration_secs = args
            .windows(2)
            .find(|w| w[0].eq_ignore_ascii_case("--duration-seconds"))
            .and_then(|w| w[1].parse::<u64>().ok())
            .unwrap_or(5);
        let code = run_console_synthetic(duration_secs);
        std::process::exit(code);
    }

    if let Err(err) = service::dispatch_scm() {
        warn!(
            "Failed to start Windows SCM service dispatcher ({err}); run with 'enroll --token ...' or '--console --synthetic'."
        );
        std::process::exit(1);
    }
}
