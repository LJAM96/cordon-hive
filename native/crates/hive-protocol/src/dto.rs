use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::datetime::{dotnet_utc, dotnet_utc_opt};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EnrollDeviceRequest {
    pub token: String,
    pub hostname: String,
    pub certificate_thumbprint: String,
    pub asset_number: Option<String>,
    pub agent_version: String,
    pub certificate_pem: Option<String>,
    pub proof_of_possession_signature_base64: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EnrollDeviceResponse {
    pub device_id: Uuid,
    pub site_id: String,
    pub policy_revision: i64,
    #[serde(with = "dotnet_utc")]
    pub enrolled_at_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ObservedSessionDto {
    pub session_id: i32,
    pub user_sid: Option<String>,
    pub session_state: String,
    #[serde(with = "dotnet_utc")]
    pub observed_at_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HeartbeatRequest {
    pub boot_id: Uuid,
    pub agent_version: String,
    pub capabilities: Vec<String>,
    pub sessions: Vec<ObservedSessionDto>,
    pub hostname: Option<String>,
    pub protected_mode_active: bool,
    pub protected_mode_reason: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HeartbeatResponse {
    pub policy_revision: i64,
    #[serde(with = "dotnet_utc")]
    pub server_time_utc: DateTime<Utc>,
    pub next_heartbeat_seconds: i32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MetricSampleDto {
    pub boot_id: Uuid,
    pub sample_sequence: i64,
    #[serde(with = "dotnet_utc")]
    pub sampled_at_utc: DateTime<Utc>,
    pub cpu_percent: Option<f64>,
    pub memory_used_percent: Option<f64>,
    pub memory_used_bytes: Option<i64>,
    pub memory_total_bytes: Option<i64>,
    pub gpu_percent: Option<f64>,
    pub disk_active_percent: Option<f64>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VolumeSnapshotDto {
    pub volume_id: String,
    pub drive_type: String,
    pub total_bytes: i64,
    pub free_bytes: i64,
    #[serde(with = "dotnet_utc")]
    pub observed_at_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessEntryDto {
    pub image_name: String,
    pub pid: i32,
    #[serde(with = "dotnet_utc_opt")]
    pub start_time_utc: Option<DateTime<Utc>>,
    pub cpu_percent: Option<f64>,
    pub working_set_bytes: i64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessSnapshotDto {
    pub snapshot_id: Uuid,
    #[serde(with = "dotnet_utc")]
    pub sampled_at_utc: DateTime<Utc>,
    pub processes: Vec<ProcessEntryDto>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MetricsBatchRequest {
    pub samples: Vec<MetricSampleDto>,
    pub volumes: Option<Vec<VolumeSnapshotDto>>,
    pub process_snapshot: Option<ProcessSnapshotDto>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MetricsBatchResponse {
    pub accepted_samples: i32,
    pub duplicate_samples: i32,
    #[serde(with = "dotnet_utc")]
    pub server_time_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstalledSoftwareItemDto {
    pub display_name: String,
    pub publisher: Option<String>,
    pub observed_version_raw: Option<String>,
    pub detection_source: String,
    pub install_scope: String,
    pub confidence_state: String,
    #[serde(with = "dotnet_utc")]
    pub observed_at_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InventorySnapshotRequest {
    pub detection_revision: i64,
    pub is_complete: bool,
    pub items: Vec<InstalledSoftwareItemDto>,
    #[serde(with = "dotnet_utc")]
    pub captured_at_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InventorySnapshotResponse {
    pub stored_count: i32,
    #[serde(with = "dotnet_utc")]
    pub server_time_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CpuHardwareDto {
    pub name: String,
    pub logical_cores: i32,
    pub physical_cores: i32,
    pub max_clock_mhz: Option<f64>,
    pub temperature_celsius: Option<f64>,
    pub is_throttling: Option<bool>,
    pub reason_if_unavailable: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GpuHardwareDto {
    pub name: String,
    pub driver_version: Option<String>,
    pub dedicated_vram_bytes: Option<i64>,
    pub temperature_celsius: Option<f64>,
    pub reason_if_unavailable: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MemoryHardwareDto {
    pub total_bytes: i64,
    pub available_bytes: Option<i64>,
    pub configured_speed_mhz: Option<i32>,
    pub slot_count: Option<i32>,
    pub reason_if_unavailable: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ManagedDiskDto {
    pub disk_key: String,
    pub model: String,
    pub firmware_version: Option<String>,
    pub serial_number: Option<String>,
    pub capacity_bytes: Option<i64>,
    pub temperature_celsius: Option<f64>,
    pub wear_percent_remaining: Option<i32>,
    pub health_status: String,
    pub reason_if_unavailable: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NetworkAdapterDto {
    pub adapter_key: String,
    pub description: String,
    pub mac_address: Option<String>,
    pub link_speed_bits_per_sec: Option<i64>,
    pub is_up: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SystemBoardHardwareDto {
    pub manufacturer: Option<String>,
    pub model: Option<String>,
    pub serial_number: Option<String>,
    pub bios_version: Option<String>,
    pub tpm_present: Option<bool>,
    pub tpm_ready: Option<bool>,
    pub secure_boot_enabled: Option<bool>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DisplayDeviceDto {
    pub display_key: String,
    pub name: String,
    pub width_px: Option<i32>,
    pub height_px: Option<i32>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HardwareObservationRequest {
    pub boot_id: Uuid,
    pub sequence: i64,
    #[serde(with = "dotnet_utc")]
    pub observed_at_utc: DateTime<Utc>,
    pub cpu: Option<CpuHardwareDto>,
    pub gpus: Vec<GpuHardwareDto>,
    pub memory: Option<MemoryHardwareDto>,
    pub managed_disks: Vec<ManagedDiskDto>,
    pub network_adapters: Vec<NetworkAdapterDto>,
    pub system_board: Option<SystemBoardHardwareDto>,
    pub displays: Vec<DisplayDeviceDto>,
    pub source: String,
    pub confidence: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OsObservationRequest {
    pub boot_id: Uuid,
    pub sequence: i64,
    #[serde(with = "dotnet_utc")]
    pub observed_at_utc: DateTime<Utc>,
    pub edition: Option<String>,
    pub architecture: Option<String>,
    pub display_version: Option<String>,
    pub build_number: Option<i32>,
    pub ubr: Option<i32>,
    #[serde(with = "dotnet_utc_opt")]
    pub install_date_utc: Option<DateTime<Utc>>,
    pub observed_kbs: Vec<String>,
    pub pending_restart: Option<bool>,
    pub bit_locker_status: String,
    pub source: String,
    pub confidence: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SanitizedHealthEventDto {
    pub channel: String,
    pub provider: String,
    pub event_id: i32,
    pub level: String,
    pub category: String,
    pub sanitised_reason: String,
    pub record_id: i64,
    pub channel_generation: i64,
    #[serde(with = "dotnet_utc")]
    pub occurred_at_utc: DateTime<Utc>,
    pub occurrence_count: i32,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HealthEventBatchRequest {
    pub boot_id: Uuid,
    pub sequence: i64,
    pub log_gap_detected: bool,
    pub gap_reason: Option<String>,
    pub events: Vec<SanitizedHealthEventDto>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HealthEventBatchResponse {
    pub accepted_events: i32,
    pub duplicate_events: i32,
    pub alerts_raised: i32,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WakeRelayPermitDto {
    pub permit_id: Uuid,
    pub wake_request_id: Uuid,
    pub relay_device_id: Uuid,
    pub target_device_id: Uuid,
    pub target_mac_address: String,
    pub approved_subnet_cidr: String,
    pub approved_broadcast_address: String,
    pub udp_port: i32,
    #[serde(with = "dotnet_utc")]
    pub issued_at_utc: DateTime<Utc>,
    #[serde(with = "dotnet_utc")]
    pub expires_at_utc: DateTime<Utc>,
    pub signature_base64: String,
    pub key_id: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentWakePermitsResponse {
    #[serde(with = "dotnet_utc")]
    pub server_utc: DateTime<Utc>,
    pub permit_signing_public_key_pem: String,
    pub permits: Vec<WakeRelayPermitDto>,
}

/// `PUT /api/v1/agent/wake-capability` body (mirrors C# `ReportWakeCapabilityRequest`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReportWakeCapabilityRequest {
    pub interface_name: String,
    pub mac_address: String,
    pub subnet_cidr: String,
    pub broadcast_address: String,
    pub sleep_capability: String,
    pub hibernate_capability: String,
    pub shutdown_capability: String,
    pub is_wired_ethernet: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReportWakeAttemptRequest {
    pub permit_id: Uuid,
    pub outcome: String,
    pub message: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WakeRequestDto {
    pub wake_request_id: Uuid,
    pub target_device_id: Uuid,
    pub target_hostname: String,
    pub site_id: String,
    pub state: String,
    pub reason: String,
    pub requested_by_sid: String,
    pub assigned_relay_device_id: Option<Uuid>,
    #[serde(with = "dotnet_utc")]
    pub created_at_utc: DateTime<Utc>,
    #[serde(with = "dotnet_utc_opt")]
    pub scheduled_for_utc: Option<DateTime<Utc>>,
    #[serde(with = "dotnet_utc")]
    pub expires_at_utc: DateTime<Utc>,
    #[serde(with = "dotnet_utc_opt")]
    pub sent_at_utc: Option<DateTime<Utc>>,
    #[serde(with = "dotnet_utc_opt")]
    pub confirmed_at_utc: Option<DateTime<Utc>>,
    pub follow_up_rdp_requested: bool,
    pub last_message: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PackageTransferGrantDto {
    pub grant_id: Uuid,
    pub source_device_id: Uuid,
    pub source_endpoint_uri: String,
    pub source_certificate_thumbprint: String,
    pub receiver_device_id: Uuid,
    pub site_id: String,
    pub security_zone: String,
    pub package_id: Uuid,
    pub package_sha256: String,
    pub max_bytes: i64,
    pub nonce: String,
    pub policy_revision: i64,
    #[serde(with = "dotnet_utc")]
    pub issued_at_utc: DateTime<Utc>,
    #[serde(with = "dotnet_utc")]
    pub expires_at_utc: DateTime<Utc>,
    pub signature_base64: String,
    pub key_id: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcEnvelope {
    pub version: i32,
    pub message_type: String,
    pub correlation_id: String,
    pub payload_json: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcHelloRequest {
    pub client_version: i32,
    pub client_name: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcHelloResponse {
    pub server_version: i32,
    pub agent_version: String,
    pub authenticated_caller_sid: String,
}

/// `POST /api/v1/agent/user-sessions` body (mirrors C# `AgentUserSessionRequest`). Every field is
/// OS-derived by the agent from the pipe caller's impersonation token.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentUserSessionRequest {
    pub user_sid: String,
    pub account_name: Option<String>,
    pub group_sids: Vec<String>,
    /// AD display name ("Luke Mulvaney"), read with the caller's own credentials.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub display_name: Option<String>,
}

/// A Windows user signed in on this device (mirrors C# `AgentSignedInUserDto`), read from the session's own
/// token by the agent.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentSignedInUserDto {
    pub user_sid: String,
    pub account_name: Option<String>,
    pub display_name: Option<String>,
    #[serde(with = "dotnet_utc_opt")]
    pub logon_at_utc: Option<DateTime<Utc>>,
    pub session_state: String,
}

/// `PUT /api/v1/agent/sign-ins` body (mirrors C# `AgentSignInReportRequest`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentSignInReportRequest {
    pub users: Vec<AgentSignedInUserDto>,
}

/// `request_user_session` IPC reply (mirrors C# `IpcUserSessionResponse`). `session` is the server's
/// `LoginResponse`, relayed verbatim so the agent never interprets or persists user tokens.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcUserSessionResponse {
    pub api_base_url: String,
    pub session: serde_json::Value,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcAgentStatusResponse {
    pub device_id: Option<Uuid>,
    pub enrollment_state: String,
    pub connectivity_state: String,
    #[serde(with = "dotnet_utc_opt")]
    pub last_heartbeat_utc: Option<DateTime<Utc>>,
    pub policy_revision: i64,
    pub protected_mode_active: bool,
    pub pending_queue_count: i32,
    /// A downloaded Hive update waiting for the app to close (the app restarts itself when it's not busy).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pending_app_update_version: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcLocalTelemetryResponse {
    pub latest_sample: Option<MetricSampleDto>,
    pub volumes: Vec<VolumeSnapshotDto>,
    pub latest_process_snapshot: Option<ProcessSnapshotDto>,
    pub connectivity_state: String,
    #[serde(with = "dotnet_utc_opt")]
    pub last_heartbeat_utc: Option<DateTime<Utc>>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcProtectionLockRequest {
    pub enable: bool,
    pub reason_code: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcProtectionLockResponse {
    pub protected_mode_active: bool,
    pub reason_code: String,
    pub locked_by_sid: Option<String>,
    #[serde(with = "dotnet_utc_opt")]
    pub updated_utc: Option<DateTime<Utc>>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BrokerInstallRequest {
    pub target_id: Uuid,
    pub release_id: Uuid,
    pub manifest_digest: String,
    pub lease_id: Uuid,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BrokerInstallResult {
    pub accepted: bool,
    pub reason_code: String,
    pub message: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LocalQueueHealthDto {
    pub total_pending_count: i32,
    pub critical_pending_count: i32,
    pub routine_pending_count: i32,
    pub total_pending_bytes: i64,
    pub max_queue_bytes: i64,
    pub dropped_routine_count: i64,
    pub dropped_expired_count: i64,
    pub coalesced_count: i64,
    pub critical_persistence_degraded: bool,
    pub degraded_reason: Option<String>,
    #[serde(with = "dotnet_utc_opt")]
    pub last_successful_sync_utc: Option<DateTime<Utc>>,
    #[serde(with = "dotnet_utc_opt")]
    pub oldest_pending_occurred_utc: Option<DateTime<Utc>>,
    #[serde(with = "dotnet_utc")]
    pub captured_at_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct IpcResilienceStatusResponse {
    pub connectivity_state: String,
    #[serde(with = "dotnet_utc_opt")]
    pub last_successful_sync_utc: Option<DateTime<Utc>>,
    #[serde(with = "dotnet_utc")]
    pub local_clock_utc: DateTime<Utc>,
    #[serde(with = "dotnet_utc_opt")]
    pub last_central_timestamp_utc: Option<DateTime<Utc>>,
    pub queue_health: LocalQueueHealthDto,
    pub privileged_work_blocked: bool,
    pub privileged_work_block_reason: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PortableAppRuleDto {
    pub name: String,
    pub path: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentOptionsDto {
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

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProblemDetailsDto {
    #[serde(rename = "type")]
    pub kind: Option<String>,
    pub title: Option<String>,
    pub status: Option<i32>,
    pub detail: Option<String>,
}

// ---------------------------------------------------------------------------------------------------------------
// Software installs (Software Centre requests and Force Update policies): `GET agent/sync`,
// `POST agent/deployments/{targetId}/lease`, `POST agent/deployments/{targetId}/events`.
// ---------------------------------------------------------------------------------------------------------------

/// Signed release manifest as the server sends it. Only `manifest_canonical_json` is trusted (after the signature
/// over it is verified); the readable `manifest` copy is ignored.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SignedManifestEnvelopeDto {
    #[serde(default)]
    pub manifest: serde_json::Value,
    pub manifest_canonical_json: String,
    pub signature_base64: String,
    pub algorithm: String,
    pub public_key_pem: String,
}

/// The release manifest fields covered by the signature (parsed from the canonical JSON).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SignedReleaseManifest {
    pub release_id: Uuid,
    pub product_id: Uuid,
    pub product_name: String,
    pub version: String,
    pub installer_type: String,
    pub package_sha256: String,
    pub package_size_bytes: i64,
    pub download_relative_url: String,
    pub silent_args: String,
    pub verification_type: String,
    pub verification_target: String,
    pub expected_version: String,
    #[serde(default)]
    pub protected_processes: Vec<String>,
    pub reboot_allowed: bool,
    pub install_profile: String,
    #[serde(with = "dotnet_utc")]
    pub issued_utc: DateTime<Utc>,
    #[serde(with = "dotnet_utc")]
    pub expires_utc: DateTime<Utc>,
    pub key_id: String,
    /// The installer's original file name (some installers look for side files named after themselves).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub package_file_name: Option<String>,
    /// Side files the installer needs in its own folder, e.g. split `.7z`/`.bin` payloads.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub additional_files: Option<Vec<SignedManifestFile>>,
    /// For installer type `ZIP`: a portable tool folder copied to the PC with a shortcut (no installer).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub portable: Option<SignedPortableInstall>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SignedPortableInstall {
    pub install_dir: String,
    pub launch_exe: String,
    pub shortcut_name: String,
}

/// A side file listed in a signed release manifest.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SignedManifestFile {
    pub file_name: String,
    pub package_sha256: String,
    pub package_size_bytes: i64,
    pub download_relative_url: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentPendingDeploymentDto {
    pub target_id: Uuid,
    pub job_id: Uuid,
    pub release_id: Uuid,
    pub policy: String,
    pub state: String,
    pub envelope: SignedManifestEnvelopeDto,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentSyncResponse {
    #[serde(with = "dotnet_utc")]
    pub server_utc: DateTime<Utc>,
    #[serde(default)]
    pub pending_deployments: Vec<AgentPendingDeploymentDto>,
    /// Portable tools (no uninstall entry) the agent should look for and report in inventory.
    #[serde(default)]
    pub portable_detections: Option<Vec<PortableDetectionRuleDto>>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PortableDetectionRuleDto {
    pub display_name: String,
    #[serde(default)]
    pub exe_names: Vec<String>,
    #[serde(default)]
    pub managed_path: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DeploymentLeaseResponse {
    pub granted: bool,
    pub target_id: Uuid,
    pub lease_id: Option<Uuid>,
    #[serde(default, with = "dotnet_utc_opt")]
    pub lease_expires_utc: Option<DateTime<Utc>>,
    pub reason_code: String,
    pub message: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DeploymentEventRequest {
    pub state: String,
    pub reason_code: String,
    pub message: Option<String>,
    pub lease_id: Option<Uuid>,
    pub exit_code: Option<i32>,
    #[serde(with = "dotnet_utc_opt")]
    pub deferred_until_utc: Option<DateTime<Utc>>,
}
