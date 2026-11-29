use std::ffi::OsString;
use std::sync::Arc;
use std::time::Duration;

use hive_store::{AgentStore, SqliteAgentStore};
use hive_transport::{WinHttpConfig, WinHttpTransport};
use tokio_util::sync::CancellationToken;
use tracing::{error, info};
use windows_service::service::{
    ServiceControl, ServiceControlAccept, ServiceExitCode, ServiceState, ServiceStatus, ServiceType,
};
use windows_service::service_control_handler::{self, ServiceControlHandlerResult};
use windows_service::{define_windows_service, service_dispatcher};

use crate::config::AgentConfig;
use crate::health::AgentHealthCounters;
use crate::scheduler::run_agent_runtime;

pub const SERVICE_NAME: &str = "CordonHiveAgent";

define_windows_service!(ffi_service_main, service_main);

pub fn dispatch_scm() -> windows_service::Result<()> {
    service_dispatcher::start(SERVICE_NAME, ffi_service_main)
}

fn service_main(_arguments: Vec<OsString>) {
    if let Err(err) = run_scm_inner() {
        error!("CordonHiveAgent service exited with error: {err}");
    }
}

fn run_scm_inner() -> windows_service::Result<()> {
    let cancel = CancellationToken::new();
    let cancel_for_handler = cancel.clone();

    let status_handle =
        service_control_handler::register(
            SERVICE_NAME,
            move |control_event| match control_event {
                ServiceControl::Stop | ServiceControl::Shutdown => {
                    cancel_for_handler.cancel();
                    ServiceControlHandlerResult::NoError
                }
                ServiceControl::Interrogate => ServiceControlHandlerResult::NoError,
                _ => ServiceControlHandlerResult::NotImplemented,
            },
        )?;

    status_handle.set_service_status(ServiceStatus {
        service_type: ServiceType::OWN_PROCESS,
        current_state: ServiceState::StartPending,
        controls_accepted: ServiceControlAccept::empty(),
        exit_code: ServiceExitCode::Win32(0),
        checkpoint: 1,
        wait_hint: Duration::from_secs(5),
        process_id: None,
    })?;

    let mut config = match AgentConfig::load(None) {
        Ok(c) => c,
        Err(err) => {
            error!("Configuration load/validation failed: {err}");
            status_handle.set_service_status(ServiceStatus {
                service_type: ServiceType::OWN_PROCESS,
                current_state: ServiceState::Stopped,
                controls_accepted: ServiceControlAccept::empty(),
                exit_code: ServiceExitCode::Win32(1),
                checkpoint: 0,
                wait_hint: Duration::default(),
                process_id: None,
            })?;
            return Ok(());
        }
    };

    let store = match SqliteAgentStore::from_file_path(
        &config.database_path,
        config.max_queue_items as usize,
        config.max_queue_bytes,
        config.critical_reserved_bytes,
    ) {
        Ok(s) => match s.initialize() {
            Ok(()) => Arc::new(s),
            Err(err) => {
                error!("SQLite store initialization failed: {err}");
                status_handle.set_service_status(ServiceStatus {
                    service_type: ServiceType::OWN_PROCESS,
                    current_state: ServiceState::Stopped,
                    controls_accepted: ServiceControlAccept::empty(),
                    exit_code: ServiceExitCode::Win32(1),
                    checkpoint: 0,
                    wait_hint: Duration::default(),
                    process_id: None,
                })?;
                return Ok(());
            }
        },
        Err(err) => {
            error!("SQLite store creation failed: {err}");
            status_handle.set_service_status(ServiceStatus {
                service_type: ServiceType::OWN_PROCESS,
                current_state: ServiceState::Stopped,
                controls_accepted: ServiceControlAccept::empty(),
                exit_code: ServiceExitCode::Win32(1),
                checkpoint: 0,
                wait_hint: Duration::default(),
                process_id: None,
            })?;
            return Ok(());
        }
    };

    if config.api_base_url.trim().is_empty()
        && let Ok(Some(enrolled_url)) =
            store.get_sync_cursor(crate::enroll::ENROLLED_API_BASE_URL_CURSOR_KEY)
        && !enrolled_url.trim().is_empty()
    {
        config.api_base_url = enrolled_url.trim().to_string();
    }

    let rt = tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .worker_threads(4)
        .build()
        .expect("tokio runtime");

    status_handle.set_service_status(ServiceStatus {
        service_type: ServiceType::OWN_PROCESS,
        current_state: ServiceState::Running,
        controls_accepted: ServiceControlAccept::STOP | ServiceControlAccept::SHUTDOWN,
        exit_code: ServiceExitCode::Win32(0),
        checkpoint: 0,
        wait_hint: Duration::default(),
        process_id: None,
    })?;

    info!("CordonHiveAgent native service started (R2 SQLite + WinHTTP mTLS)");
    let transport = Arc::new(WinHttpTransport::new(WinHttpConfig::default()));
    let health = Arc::new(AgentHealthCounters::default());

    rt.block_on(run_agent_runtime(config, store, transport, health, cancel));
    rt.shutdown_timeout(Duration::from_secs(5));

    status_handle.set_service_status(ServiceStatus {
        service_type: ServiceType::OWN_PROCESS,
        current_state: ServiceState::Stopped,
        controls_accepted: ServiceControlAccept::empty(),
        exit_code: ServiceExitCode::Win32(0),
        checkpoint: 0,
        wait_hint: Duration::default(),
        process_id: None,
    })?;

    Ok(())
}
