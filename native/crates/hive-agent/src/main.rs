mod config;
mod health;
mod scheduler;
mod service;

use std::sync::Arc;
use std::time::Duration;

use chrono::Utc;
use hive_store::{AgentDeviceState, AgentStore, InMemoryAgentStore};
use hive_transport::FakeTransport;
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
async fn run_console_synthetic() -> i32 {
    let config = AgentConfig::default();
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
        "Running hive-agent in R1 synthetic console mode (zero production traffic). Press Ctrl+C to stop."
    );
    let c2 = cancel.clone();
    tokio::spawn(async move {
        if tokio::signal::ctrl_c().await.is_ok() {
            c2.cancel();
        }
    });

    // Cap synthetic run automatically after 5s if stdin/ctrl+c isn't wired in non-interactive shells.
    let c3 = cancel.clone();
    tokio::spawn(async move {
        tokio::time::sleep(Duration::from_secs(5)).await;
        c3.cancel();
    });

    run_agent_runtime(config, store, transport, Arc::clone(&health), cancel).await;
    let snap = health.snapshot();
    info!(?snap, "Synthetic console run completed.");
    0
}

fn main() {
    init_tracing();

    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.iter().any(|a| a.eq_ignore_ascii_case("--console"))
        && args.iter().any(|a| a.eq_ignore_ascii_case("--synthetic"))
    {
        let code = run_console_synthetic();
        std::process::exit(code);
    }

    if let Err(err) = service::dispatch_scm() {
        warn!(
            "Failed to start Windows SCM service dispatcher ({err}); run with --console --synthetic for local verification."
        );
        std::process::exit(1);
    }
}
