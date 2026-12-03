pub mod fleet;
pub mod hardware;
pub mod inventory;
pub mod ipc_pipe;
pub mod machine_info;
pub mod sanitizer;
pub mod signed_in_users;
pub mod telemetry;
pub mod wake;
pub mod workstation_setup;

pub use machine_info::{
    MachineInfoSnapshot, WindowsMachineInfoProvider, compute_deterministic_boot_id,
};
pub use telemetry::WindowsTelemetryCollector;
