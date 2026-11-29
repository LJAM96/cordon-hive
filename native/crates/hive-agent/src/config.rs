use std::path::PathBuf;
use std::time::Duration;

use hive_protocol::constants::USER_PIPE_NAME;
use hive_protocol::dto::{AgentOptionsDto, PortableAppRuleDto};
use serde::{Deserialize, Serialize};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum ConfigError {
    #[error("configuration validation failed: {0}")]
    Validation(String),
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AgentConfig {
    pub api_base_url: String,
    pub site_id: String,
    pub heartbeat_interval_seconds: i32,
    pub local_sample_interval_seconds: i32,
    pub telemetry_upload_interval_seconds: i32,
    pub volume_sample_interval_seconds: i32,
    pub process_sample_interval_seconds: i32,
    pub inventory_interval_minutes: i32,
    pub enable_fleet_intelligence_collection: bool,
    pub fleet_poll_interval_minutes: i32,
    pub enable_wake_relay: bool,
    pub wake_relay_poll_interval_seconds: i32,
    pub allowed_wake_relay_subnets: Vec<String>,
    pub include_current_user_registry: bool,
    pub portable_apps: Vec<PortableAppRuleDto>,
    pub database_path: String,
    pub certificate_thumbprint: Option<String>,
    pub user_pipe_name: String,
    pub max_queue_items: i32,
    pub max_queue_bytes: i64,
    pub critical_reserved_bytes: i64,
    pub max_routine_queue_age_hours: i32,
    pub enable_peer_package_cache: bool,
    pub enable_peer_package_serving: bool,
    pub peer_cache_directory: String,
    pub peer_cache_max_bytes: i64,
}

impl Default for AgentConfig {
    fn default() -> Self {
        let program_data =
            std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
        let base = PathBuf::from(program_data).join("CordonHive");
        Self {
            api_base_url: String::new(),
            site_id: "default".to_string(),
            heartbeat_interval_seconds: 15,
            local_sample_interval_seconds: 2,
            telemetry_upload_interval_seconds: 10,
            volume_sample_interval_seconds: 60,
            process_sample_interval_seconds: 30,
            inventory_interval_minutes: 15,
            enable_fleet_intelligence_collection: false,
            fleet_poll_interval_minutes: 15,
            enable_wake_relay: false,
            wake_relay_poll_interval_seconds: 15,
            allowed_wake_relay_subnets: Vec::new(),
            include_current_user_registry: false,
            portable_apps: Vec::new(),
            database_path: base.join("agent.db").to_string_lossy().into_owned(),
            certificate_thumbprint: None,
            user_pipe_name: USER_PIPE_NAME.to_string(),
            max_queue_items: 1000,
            max_queue_bytes: 16 * 1024 * 1024,
            critical_reserved_bytes: 4 * 1024 * 1024,
            max_routine_queue_age_hours: 24,
            enable_peer_package_cache: false,
            enable_peer_package_serving: false,
            peer_cache_directory: base.join("peer-cache").to_string_lossy().into_owned(),
            peer_cache_max_bytes: 20 * 1024 * 1024 * 1024,
        }
    }
}

impl From<AgentOptionsDto> for AgentConfig {
    fn from(dto: AgentOptionsDto) -> Self {
        Self {
            api_base_url: dto.api_base_url,
            site_id: dto.site_id,
            heartbeat_interval_seconds: dto.heartbeat_interval_seconds,
            local_sample_interval_seconds: dto.local_sample_interval_seconds,
            telemetry_upload_interval_seconds: dto.telemetry_upload_interval_seconds,
            volume_sample_interval_seconds: dto.volume_sample_interval_seconds,
            process_sample_interval_seconds: dto.process_sample_interval_seconds,
            inventory_interval_minutes: dto.inventory_interval_minutes,
            enable_fleet_intelligence_collection: dto.enable_fleet_intelligence_collection,
            fleet_poll_interval_minutes: dto.fleet_poll_interval_minutes,
            enable_wake_relay: dto.enable_wake_relay,
            wake_relay_poll_interval_seconds: dto.wake_relay_poll_interval_seconds,
            allowed_wake_relay_subnets: dto.allowed_wake_relay_subnets,
            include_current_user_registry: dto.include_current_user_registry,
            portable_apps: dto.portable_apps,
            database_path: dto.database_path,
            certificate_thumbprint: dto.certificate_thumbprint,
            user_pipe_name: dto.user_pipe_name,
            max_queue_items: dto.max_queue_items,
            max_queue_bytes: dto.max_queue_bytes,
            critical_reserved_bytes: dto.critical_reserved_bytes,
            max_routine_queue_age_hours: dto.max_routine_queue_age_hours,
            enable_peer_package_cache: dto.enable_peer_package_cache,
            enable_peer_package_serving: dto.enable_peer_package_serving,
            peer_cache_directory: dto.peer_cache_directory,
            peer_cache_max_bytes: dto.peer_cache_max_bytes,
        }
    }
}

impl AgentConfig {
    pub fn validate(&self) -> Result<(), ConfigError> {
        if self.site_id.trim().is_empty() {
            return Err(ConfigError::Validation("siteId must not be empty".into()));
        }
        if self.user_pipe_name.trim().is_empty() {
            return Err(ConfigError::Validation(
                "userPipeName must not be empty".into(),
            ));
        }
        if self.max_queue_items <= 0 {
            return Err(ConfigError::Validation(
                "maxQueueItems must be positive".into(),
            ));
        }
        if self.max_queue_bytes <= self.critical_reserved_bytes {
            return Err(ConfigError::Validation(
                "maxQueueBytes must exceed criticalReservedBytes".into(),
            ));
        }
        Ok(())
    }

    pub fn heartbeat_interval(&self) -> Duration {
        Duration::from_secs(self.heartbeat_interval_seconds.clamp(5, 300) as u64)
    }

    pub fn local_sample_interval(&self) -> Duration {
        Duration::from_secs(self.local_sample_interval_seconds.clamp(1, 60) as u64)
    }

    pub fn telemetry_upload_interval(&self) -> Duration {
        Duration::from_secs(self.telemetry_upload_interval_seconds.clamp(2, 300) as u64)
    }

    pub fn volume_sample_interval(&self) -> Duration {
        Duration::from_secs(self.volume_sample_interval_seconds.clamp(5, 3600) as u64)
    }

    pub fn process_sample_interval(&self) -> Duration {
        Duration::from_secs(self.process_sample_interval_seconds.clamp(5, 3600) as u64)
    }

    pub fn inventory_interval(&self) -> Duration {
        Duration::from_secs((self.inventory_interval_minutes.clamp(5, 1440) as u64) * 60)
    }

    pub fn fleet_poll_interval(&self) -> Duration {
        Duration::from_secs((self.fleet_poll_interval_minutes.clamp(1, 1440) as u64) * 60)
    }

    pub fn wake_relay_poll_interval(&self) -> Duration {
        Duration::from_secs(self.wake_relay_poll_interval_seconds.clamp(5, 300) as u64)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn default_config_is_valid_and_matches_clamping_bounds() {
        let mut cfg = AgentConfig::default();
        cfg.validate().unwrap();
        assert_eq!(cfg.heartbeat_interval(), Duration::from_secs(15));
        assert_eq!(cfg.local_sample_interval(), Duration::from_secs(2));
        assert_eq!(cfg.telemetry_upload_interval(), Duration::from_secs(10));
        assert_eq!(cfg.volume_sample_interval(), Duration::from_secs(60));
        assert_eq!(cfg.process_sample_interval(), Duration::from_secs(30));

        cfg.heartbeat_interval_seconds = 1;
        cfg.local_sample_interval_seconds = 999;
        assert_eq!(cfg.heartbeat_interval(), Duration::from_secs(5));
        assert_eq!(cfg.local_sample_interval(), Duration::from_secs(60));
    }

    #[test]
    fn invalid_quota_fails_validation() {
        let mut cfg = AgentConfig::default();
        cfg.critical_reserved_bytes = cfg.max_queue_bytes;
        assert!(cfg.validate().is_err());
    }
}
