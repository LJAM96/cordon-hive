use std::sync::atomic::{AtomicU64, Ordering};

#[derive(Debug, Default)]
pub struct AgentHealthCounters {
    pub samples_collected: AtomicU64,
    pub volumes_collected: AtomicU64,
    pub processes_collected: AtomicU64,
    pub heartbeats_sent: AtomicU64,
    pub telemetry_batches_sent: AtomicU64,
    pub inventory_snapshots_sent: AtomicU64,
    pub wake_relays_sent: AtomicU64,
    pub fleet_observations_sent: AtomicU64,
    pub collector_errors: AtomicU64,
    pub throttled_ticks: AtomicU64,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HealthSnapshot {
    pub samples_collected: u64,
    pub volumes_collected: u64,
    pub processes_collected: u64,
    pub heartbeats_sent: u64,
    pub telemetry_batches_sent: u64,
    pub inventory_snapshots_sent: u64,
    pub wake_relays_sent: u64,
    pub fleet_observations_sent: u64,
    pub collector_errors: u64,
    pub throttled_ticks: u64,
}

impl AgentHealthCounters {
    pub fn snapshot(&self) -> HealthSnapshot {
        HealthSnapshot {
            samples_collected: self.samples_collected.load(Ordering::Relaxed),
            volumes_collected: self.volumes_collected.load(Ordering::Relaxed),
            processes_collected: self.processes_collected.load(Ordering::Relaxed),
            heartbeats_sent: self.heartbeats_sent.load(Ordering::Relaxed),
            telemetry_batches_sent: self.telemetry_batches_sent.load(Ordering::Relaxed),
            inventory_snapshots_sent: self.inventory_snapshots_sent.load(Ordering::Relaxed),
            wake_relays_sent: self.wake_relays_sent.load(Ordering::Relaxed),
            fleet_observations_sent: self.fleet_observations_sent.load(Ordering::Relaxed),
            collector_errors: self.collector_errors.load(Ordering::Relaxed),
            throttled_ticks: self.throttled_ticks.load(Ordering::Relaxed),
        }
    }
}
