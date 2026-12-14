use std::path::{Path, PathBuf};
use std::time::Duration;

use hive_protocol::constants::USER_PIPE_NAME;
use hive_protocol::dto::{AgentOptionsDto, PortableAppRuleDto};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use thiserror::Error;

/// RFC 1918 ranges: Remote Desktop is only reachable from private (lab/campus) addresses by default.
pub const DEFAULT_REMOTE_DESKTOP_ADDRESSES: &str = "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16";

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
    /// Enrollment token (or shared lab enrollment key) written by the installer. While the device is not
    /// enrolled the agent enrolls itself with it, retrying until the server is reachable.
    pub enrollment_token: Option<String>,
    /// Velopack install root of the Hive app (folder holding Update.exe and current\), written by the
    /// installer. When set, the agent keeps the app (and through its update hook, itself) up to date.
    pub app_install_root: Option<String>,
    pub update_check_interval_minutes: i32,
    /// Install software the server queues for this PC (Software Centre requests, tools set to Force Update).
    pub enable_software_installs: bool,
    pub software_install_poll_minutes: i32,
    /// Where verified install packages are kept until installed.
    pub software_package_directory: String,
    /// When set, release manifests must be signed by this key id (first 16 hex chars of SHA-256 of the
    /// server's DeploymentSigning public key PEM); otherwise the key delivered over the agent channel is used.
    pub trusted_release_signing_key_id: Option<String>,
    /// Keep Remote Desktop enabled (NLA required, firewall scoped to `remote_desktop_allowed_addresses`) and
    /// `remote_desktop_user_sids` in the local Remote Desktop Users group. Written by the lab installer.
    pub configure_remote_desktop: bool,
    pub remote_desktop_user_sids: Vec<String>,
    /// Accounts an earlier package put in Remote Desktop Users that are no longer listed; the agent removes them.
    /// Written by the lab installer when an update drops an account from `remote_desktop_user_sids`.
    pub remote_desktop_revoke_sids: Vec<String>,
    pub remote_desktop_allowed_addresses: String,
    /// Arm wired adapters for magic-packet wake (no adapter restart), disable Fast Startup, and report the
    /// wake capability to the server.
    pub configure_wake_on_lan: bool,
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
            enrollment_token: None,
            app_install_root: None,
            update_check_interval_minutes: 30,
            enable_software_installs: true,
            software_install_poll_minutes: 5,
            software_package_directory: base.join("packages").to_string_lossy().into_owned(),
            trusted_release_signing_key_id: None,
            configure_remote_desktop: false,
            remote_desktop_user_sids: Vec::new(),
            remote_desktop_revoke_sids: Vec::new(),
            remote_desktop_allowed_addresses: DEFAULT_REMOTE_DESKTOP_ADDRESSES.to_string(),
            configure_wake_on_lan: false,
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
            enrollment_token: None,
            app_install_root: None,
            update_check_interval_minutes: 30,
            enable_software_installs: true,
            software_install_poll_minutes: 5,
            software_package_directory: AgentConfig::default().software_package_directory,
            trusted_release_signing_key_id: None,
            configure_remote_desktop: false,
            remote_desktop_user_sids: Vec::new(),
            remote_desktop_revoke_sids: Vec::new(),
            remote_desktop_allowed_addresses: DEFAULT_REMOTE_DESKTOP_ADDRESSES.to_string(),
            configure_wake_on_lan: false,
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

    /// Loads `AgentConfig` using ASP.NET Core compatible drop-in layering:
    /// defaults -> `%ProgramData%\CordonHive\appsettings.json` -> `<exe_dir>\appsettings.json`
    /// -> optional explicit `--config` path -> `Agent__*` environment variables -> `validate()`.
    pub fn load(explicit_path: Option<&Path>) -> Result<Self, ConfigError> {
        let mut candidate_paths = Vec::new();
        let program_data =
            std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".to_string());
        candidate_paths.push(
            PathBuf::from(program_data)
                .join("CordonHive")
                .join("appsettings.json"),
        );
        if let Ok(exe_path) = std::env::current_exe()
            && let Some(dir) = exe_path.parent()
        {
            candidate_paths.push(dir.join("appsettings.json"));
        }
        if let Some(p) = explicit_path {
            candidate_paths.push(p.to_path_buf());
        }
        Self::load_with_paths(&candidate_paths, &|key| std::env::var(key).ok())
    }

    pub(crate) fn load_with_paths(
        candidate_paths: &[PathBuf],
        env_lookup: &dyn Fn(&str) -> Option<String>,
    ) -> Result<Self, ConfigError> {
        let mut merged = serde_json::to_value(Self::default())
            .map_err(|e| ConfigError::Validation(format!("Default config encode error: {e}")))?;

        for path in candidate_paths {
            if !path.is_file() {
                continue;
            }
            let raw = std::fs::read_to_string(path).map_err(|e| {
                ConfigError::Validation(format!("Failed to read config '{}': {e}", path.display()))
            })?;
            // Strip optional UTF-8 BOM emitted by Windows tools / PowerShell Set-Content.
            let cleaned = raw.trim_start_matches('\u{feff}');
            let parsed: Value = serde_json::from_str(cleaned).map_err(|e| {
                ConfigError::Validation(format!("Invalid JSON in config '{}': {e}", path.display()))
            })?;

            let section = extract_agent_section(&parsed).ok_or_else(|| {
                ConfigError::Validation(format!(
                    "Config '{}' must contain an object or 'Agent' section.",
                    path.display()
                ))
            })?;
            let normalized = normalize_keys_to_camel(&section);
            merge_json_objects(&mut merged, &normalized);
        }

        let mut cfg: Self = serde_json::from_value(merged)
            .map_err(|e| ConfigError::Validation(format!("Config deserialize error: {e}")))?;
        apply_env_overrides(&mut cfg, env_lookup)?;
        cfg.validate()?;
        Ok(cfg)
    }

    pub fn software_install_poll_interval(&self) -> Duration {
        Duration::from_secs(self.software_install_poll_minutes.clamp(1, 24 * 60) as u64 * 60)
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

fn extract_agent_section(root: &Value) -> Option<Value> {
    let obj = root.as_object()?;
    for (k, v) in obj {
        if k.eq_ignore_ascii_case("Agent") && v.is_object() {
            return Some(v.clone());
        }
    }
    Some(Value::Object(obj.clone()))
}

fn lower_first_ascii(key: &str) -> String {
    let mut chars = key.chars();
    match chars.next() {
        Some(first) => {
            let mut out = String::with_capacity(key.len());
            out.push(first.to_ascii_lowercase());
            out.extend(chars);
            out
        }
        None => String::new(),
    }
}

fn normalize_keys_to_camel(val: &Value) -> Value {
    match val {
        Value::Object(map) => {
            let mut out = Map::with_capacity(map.len());
            for (k, v) in map {
                out.insert(lower_first_ascii(k), normalize_keys_to_camel(v));
            }
            Value::Object(out)
        }
        Value::Array(arr) => Value::Array(arr.iter().map(normalize_keys_to_camel).collect()),
        other => other.clone(),
    }
}

fn merge_json_objects(base: &mut Value, overlay: &Value) {
    if let (Value::Object(base_map), Value::Object(over_map)) = (base, overlay) {
        for (k, v) in over_map {
            base_map.insert(k.clone(), v.clone());
        }
    }
}

fn apply_env_string(env: &dyn Fn(&str) -> Option<String>, name: &str, target: &mut String) {
    if let Some(v) = env(name) {
        *target = v;
    }
}

fn apply_env_i32(
    env: &dyn Fn(&str) -> Option<String>,
    name: &str,
    target: &mut i32,
) -> Result<(), ConfigError> {
    if let Some(v) = env(name) {
        let parsed = v.trim().parse::<i32>().map_err(|e| {
            ConfigError::Validation(format!("Invalid integer in env '{name}': {e}"))
        })?;
        *target = parsed;
    }
    Ok(())
}

fn apply_env_bool(
    env: &dyn Fn(&str) -> Option<String>,
    name: &str,
    target: &mut bool,
) -> Result<(), ConfigError> {
    if let Some(v) = env(name) {
        let parsed = match v.trim().to_ascii_lowercase().as_str() {
            "true" => true,
            "false" => false,
            _ => {
                return Err(ConfigError::Validation(format!(
                    "Invalid boolean in env '{name}': {v}"
                )));
            }
        };
        *target = parsed;
    }
    Ok(())
}

fn apply_env_overrides(
    cfg: &mut AgentConfig,
    env: &dyn Fn(&str) -> Option<String>,
) -> Result<(), ConfigError> {
    apply_env_string(env, "Agent__ApiBaseUrl", &mut cfg.api_base_url);
    apply_env_string(env, "Agent__SiteId", &mut cfg.site_id);
    apply_env_string(env, "Agent__DatabasePath", &mut cfg.database_path);
    apply_env_string(env, "Agent__UserPipeName", &mut cfg.user_pipe_name);
    if let Some(tp) = env("Agent__CertificateThumbprint") {
        let trimmed = tp.trim().to_string();
        cfg.certificate_thumbprint = if trimmed.is_empty() {
            None
        } else {
            Some(trimmed)
        };
    }
    apply_env_i32(
        env,
        "Agent__HeartbeatIntervalSeconds",
        &mut cfg.heartbeat_interval_seconds,
    )?;
    apply_env_i32(
        env,
        "Agent__LocalSampleIntervalSeconds",
        &mut cfg.local_sample_interval_seconds,
    )?;
    apply_env_i32(
        env,
        "Agent__TelemetryUploadIntervalSeconds",
        &mut cfg.telemetry_upload_interval_seconds,
    )?;
    apply_env_i32(
        env,
        "Agent__VolumeSampleIntervalSeconds",
        &mut cfg.volume_sample_interval_seconds,
    )?;
    apply_env_i32(
        env,
        "Agent__ProcessSampleIntervalSeconds",
        &mut cfg.process_sample_interval_seconds,
    )?;
    apply_env_i32(
        env,
        "Agent__InventoryIntervalMinutes",
        &mut cfg.inventory_interval_minutes,
    )?;
    apply_env_bool(
        env,
        "Agent__EnableFleetIntelligenceCollection",
        &mut cfg.enable_fleet_intelligence_collection,
    )?;
    apply_env_i32(
        env,
        "Agent__FleetPollIntervalMinutes",
        &mut cfg.fleet_poll_interval_minutes,
    )?;
    apply_env_bool(env, "Agent__EnableWakeRelay", &mut cfg.enable_wake_relay)?;
    apply_env_i32(
        env,
        "Agent__WakeRelayPollIntervalSeconds",
        &mut cfg.wake_relay_poll_interval_seconds,
    )?;
    apply_env_bool(
        env,
        "Agent__IncludeCurrentUserRegistry",
        &mut cfg.include_current_user_registry,
    )?;

    let mut subnets = Vec::new();
    for idx in 0usize..1024 {
        let key = format!("Agent__AllowedWakeRelaySubnets__{idx}");
        let Some(val) = env(&key) else {
            break;
        };
        let trimmed = val.trim();
        if !trimmed.is_empty() {
            subnets.push(trimmed.to_string());
        }
    }
    if !subnets.is_empty() {
        cfg.allowed_wake_relay_subnets = subnets;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use std::collections::HashMap;
    use tempfile::TempDir;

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
    fn load_reads_installer_enrollment_token() {
        let dir = TempDir::new().unwrap();
        let path = dir.path().join("appsettings.json");
        std::fs::write(
            &path,
            r#"{"Agent":{"ApiBaseUrl":"https://hive.lab.local","EnrollmentToken":"lab-key"}}"#,
        )
        .unwrap();

        let cfg = AgentConfig::load_with_paths(&[path], &|_| None).unwrap();

        assert_eq!(cfg.enrollment_token.as_deref(), Some("lab-key"));
        assert_eq!(AgentConfig::default().enrollment_token, None);
    }

    #[test]
    fn load_reads_installer_workstation_setup() {
        let dir = TempDir::new().unwrap();
        let path = dir.path().join("appsettings.json");
        std::fs::write(
            &path,
            r#"{"Agent":{"ConfigureRemoteDesktop":true,"RemoteDesktopUserSids":["S-1-5-21-1-2-3-1347"],"RemoteDesktopRevokeSids":["S-1-5-21-1-2-3-1143"],"ConfigureWakeOnLan":true,"EnableWakeRelay":true}}"#,
        )
        .unwrap();

        let cfg = AgentConfig::load_with_paths(&[path], &|_| None).unwrap();

        assert!(cfg.configure_remote_desktop && cfg.configure_wake_on_lan && cfg.enable_wake_relay);
        assert_eq!(cfg.remote_desktop_user_sids, vec!["S-1-5-21-1-2-3-1347"]);
        assert_eq!(cfg.remote_desktop_revoke_sids, vec!["S-1-5-21-1-2-3-1143"]);
        assert_eq!(
            cfg.remote_desktop_allowed_addresses,
            DEFAULT_REMOTE_DESKTOP_ADDRESSES
        );
        let defaults = AgentConfig::default();
        assert!(!defaults.configure_remote_desktop && !defaults.configure_wake_on_lan);
    }

    #[test]
    fn invalid_quota_fails_validation() {
        let mut cfg = AgentConfig::default();
        cfg.critical_reserved_bytes = cfg.max_queue_bytes;
        assert!(cfg.validate().is_err());
    }

    #[test]
    fn load_supports_aspnetcore_pascalcase_wrapper_flat_camel_and_env_overrides() {
        let dir = TempDir::new().unwrap();
        let base_json = dir.path().join("base.json");
        let override_json = dir.path().join("override.json");

        std::fs::write(
            &base_json,
            "\u{feff}{\"Agent\":{\"ApiBaseUrl\":\"https://hive.lab.local\",\"SiteId\":\"lab-a\",\"EnableWakeRelay\":true,\"PortableApps\":[{\"Name\":\"Tool\",\"Path\":\"C:\\\\Tools\\\\t.exe\"}]}}",
        )
        .unwrap();
        std::fs::write(
            &override_json,
            r#"{"siteId":"lab-b","heartbeatIntervalSeconds":25}"#,
        )
        .unwrap();

        let mut env_map = HashMap::new();
        env_map.insert("Agent__EnableFleetIntelligenceCollection", "True");
        env_map.insert("Agent__IncludeCurrentUserRegistry", "False");
        env_map.insert("Agent__SiteId", "lab-env");
        env_map.insert("Agent__AllowedWakeRelaySubnets__0", "10.10.0.0/24");
        env_map.insert("Agent__AllowedWakeRelaySubnets__1", "192.168.50.0/24");

        let cfg = AgentConfig::load_with_paths(&[base_json, override_json], &|k| {
            env_map.get(k).map(|s| (*s).to_string())
        })
        .unwrap();

        assert_eq!(cfg.api_base_url, "https://hive.lab.local");
        assert_eq!(cfg.site_id, "lab-env");
        assert_eq!(cfg.heartbeat_interval_seconds, 25);
        assert!(cfg.enable_wake_relay);
        assert!(cfg.enable_fleet_intelligence_collection);
        assert!(!cfg.include_current_user_registry);
        assert_eq!(
            cfg.allowed_wake_relay_subnets,
            vec!["10.10.0.0/24".to_string(), "192.168.50.0/24".to_string()]
        );
        assert_eq!(cfg.portable_apps.len(), 1);
        assert_eq!(cfg.portable_apps[0].name, "Tool");
    }
}
