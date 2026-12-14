mod config;
mod enroll;
mod health;
mod installs;
mod ipc_server;
mod portable;
mod runtime_state;
mod scheduler;
mod service;
mod updater;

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
use crate::scheduler::{run_agent_local_ipc_only, run_agent_runtime};

fn init_tracing() {
    let filter = EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new("info"));
    let _ = tracing_subscriber::fmt()
        .with_env_filter(filter)
        .with_target(false)
        .compact()
        .try_init();
}

#[tokio::main]
async fn run_console_synthetic(
    duration_secs: u64,
    pipe_name: Option<String>,
    db_path: Option<String>,
) -> i32 {
    let config = AgentConfig {
        api_base_url: "https://synth.local".to_string(),
        user_pipe_name: pipe_name
            .unwrap_or_else(|| format!("CordonHive.Agent.User.Synth.{}", std::process::id())),
        database_path: db_path
            .clone()
            .unwrap_or_else(|| AgentConfig::default().database_path),
        ..Default::default()
    };
    if let Err(err) = config.validate() {
        eprintln!("Invalid config: {err}");
        return 1;
    }

    let has_db_override = db_path.is_some();
    let store: Arc<dyn AgentStore> = if let Some(path) = db_path {
        let sqlite = match SqliteAgentStore::from_file_path(
            &path,
            config.max_queue_items as usize,
            config.max_queue_bytes,
            config.critical_reserved_bytes,
        ) {
            Ok(s) => s,
            Err(err) => {
                eprintln!("Failed to open SQLite store '{path}': {err}");
                return 1;
            }
        };
        if let Err(err) = sqlite.initialize() {
            eprintln!("Failed to initialize SQLite store '{path}': {err}");
            return 1;
        }
        // Preserve existing device_state if inspecting/continuing a pre-seeded C# or Rust agent.db.
        if matches!(sqlite.get_device_state(), Ok(None)) {
            let _ = sqlite.save_device_state(&AgentDeviceState {
                device_id: Some(Uuid::new_v4()),
                site_id: Some(config.site_id.clone()),
                certificate_thumbprint: None,
                enrollment_state: "Active".to_string(),
                policy_revision: 1,
                last_heartbeat_utc: None,
                protected_mode_active: false,
                updated_at_utc: Utc::now(),
            });
        }
        Arc::new(sqlite)
    } else {
        let mem = Arc::new(InMemoryAgentStore::default());
        let _ = mem.save_device_state(&AgentDeviceState {
            device_id: Some(Uuid::new_v4()),
            site_id: Some(config.site_id.clone()),
            certificate_thumbprint: None,
            enrollment_state: "Active".to_string(),
            policy_revision: 1,
            last_heartbeat_utc: None,
            protected_mode_active: false,
            updated_at_utc: Utc::now(),
        });
        mem
    };
    let transport = Arc::new(FakeTransport::new());
    let health = Arc::new(AgentHealthCounters::default());
    let cancel = CancellationToken::new();

    info!(
        duration_secs,
        pipe_name = %config.user_pipe_name,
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

    if has_db_override {
        // Isolate pre-existing SQLite DB from fake network acknowledgments / revision overwrites.
        run_agent_local_ipc_only(config, store, Arc::clone(&health), cancel).await;
    } else {
        run_agent_runtime(config, store, transport, Arc::clone(&health), cancel).await;
    }
    let snap = health.snapshot();
    info!(?snap, "Synthetic console run completed.");
    0
}

fn find_flag_value(args: &[String], flag: &str) -> Option<String> {
    args.windows(2)
        .find(|w| w[0].eq_ignore_ascii_case(flag))
        .map(|w| w[1].clone())
}

fn run_enroll_cli(args: &[String]) -> i32 {
    let mut config_path: Option<std::path::PathBuf> = None;
    let mut filtered_args = Vec::with_capacity(args.len());
    let mut i = 0usize;
    while i < args.len() {
        if args[i].eq_ignore_ascii_case("--config") {
            i += 1;
            if i >= args.len() {
                eprintln!("--config requires a file path.");
                return 1;
            }
            config_path = Some(std::path::PathBuf::from(&args[i]));
        } else {
            filtered_args.push(args[i].clone());
        }
        i += 1;
    }

    let config = match AgentConfig::load(config_path.as_deref()) {
        Ok(c) => c,
        Err(err) => {
            eprintln!("Configuration error: {err}");
            return 1;
        }
    };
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

    match enroll::run_enroll(&filtered_args, &config, &store, &transport) {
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
        let duration_secs = find_flag_value(&args, "--duration-seconds")
            .and_then(|v| v.parse::<u64>().ok())
            .unwrap_or(5);
        let pipe_name = find_flag_value(&args, "--pipe-name");
        let db_path = find_flag_value(&args, "--db-path");
        let code = run_console_synthetic(duration_secs, pipe_name, db_path);
        std::process::exit(code);
    }

    if let Err(err) = service::dispatch_scm() {
        warn!(
            "Failed to start Windows SCM service dispatcher ({err}); run with 'enroll --token ...' or '--console --synthetic'."
        );
        std::process::exit(1);
    }
}
