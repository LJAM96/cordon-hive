use chrono::Utc;
use hive_protocol::dto::EnrollDeviceRequest;
use hive_store::{AgentDeviceState, AgentStore};
use hive_transport::AgentTransport;
use hive_transport::pki::{find_client_certificate, normalize_thumbprint, sign_enrollment_pop};
use hive_windows::WindowsMachineInfoProvider;
use sha2::{Digest, Sha256};

use crate::config::AgentConfig;

pub const ENROLLED_API_BASE_URL_CURSOR_KEY: &str = "enrolled_api_base_url";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EnrollCliArgs {
    pub token: String,
    pub asset_number: Option<String>,
    pub api_base_url: Option<String>,
    pub thumbprint: Option<String>,
}

pub fn parse_enroll_args(args: &[String]) -> Result<EnrollCliArgs, String> {
    let mut token: Option<String> = None;
    let mut asset: Option<String> = None;
    let mut api: Option<String> = None;
    let mut thumbprint: Option<String> = None;

    let mut i = 1usize; // skip "enroll"
    while i < args.len() {
        let arg = args[i].as_str();
        if arg.eq_ignore_ascii_case("--token") {
            token = Some(read_next(args, &mut i, "--token")?);
        } else if arg.eq_ignore_ascii_case("--asset") {
            asset = Some(read_next(args, &mut i, "--asset")?);
        } else if arg.eq_ignore_ascii_case("--api") {
            api = Some(read_next(args, &mut i, "--api")?);
        } else if arg.eq_ignore_ascii_case("--thumbprint") {
            thumbprint = Some(read_next(args, &mut i, "--thumbprint")?);
        } else {
            return Err(format!("Unknown option '{arg}'"));
        }
        i += 1;
    }

    let token_val = token
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .ok_or_else(|| "--token <token> is required.".to_string())?;

    Ok(EnrollCliArgs {
        token: token_val,
        asset_number: asset
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty()),
        api_base_url: api.map(|s| s.trim().to_string()).filter(|s| !s.is_empty()),
        thumbprint: thumbprint
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty()),
    })
}

fn read_next(args: &[String], index: &mut usize, flag: &str) -> Result<String, String> {
    *index += 1;
    let val = args
        .get(*index)
        .ok_or_else(|| format!("Missing value after '{flag}'."))?;
    if val.trim().is_empty() {
        return Err(format!("Missing value after '{flag}'."));
    }
    Ok(val.clone())
}

pub fn run_enroll<S: AgentStore, T: AgentTransport>(
    args: &[String],
    config: &AgentConfig,
    store: &S,
    transport: &T,
) -> Result<(), String> {
    let parsed = parse_enroll_args(args)?;
    enroll_device(parsed, config, store, transport)
}

/// Unattended enrollment with the installer-provided token from config (no-op when none is configured).
pub fn try_auto_enroll<S: AgentStore + ?Sized, T: AgentTransport + ?Sized>(
    config: &AgentConfig,
    store: &S,
    transport: &T,
) -> Option<Result<(), String>> {
    let token = config
        .enrollment_token
        .as_deref()
        .map(str::trim)
        .filter(|t| !t.is_empty())?;
    Some(enroll_device(
        EnrollCliArgs {
            token: token.to_string(),
            asset_number: None,
            api_base_url: None,
            thumbprint: None,
        },
        config,
        store,
        transport,
    ))
}

fn enroll_device<S: AgentStore + ?Sized, T: AgentTransport + ?Sized>(
    parsed: EnrollCliArgs,
    config: &AgentConfig,
    store: &S,
    transport: &T,
) -> Result<(), String> {
    let api_base_url = parsed
        .api_base_url
        .as_deref()
        .unwrap_or(&config.api_base_url);
    if api_base_url.trim().is_empty() {
        return Err(
            "Enrollment failed: --api <url> or Agent:ApiBaseUrl must be configured.".into(),
        );
    }

    let raw_thumb = parsed
        .thumbprint
        .as_deref()
        .or(config.certificate_thumbprint.as_deref())
        .ok_or_else(|| {
            "Enrollment failed: --thumbprint <hex> or certificateThumbprint is required."
                .to_string()
        })?;
    let thumbprint = normalize_thumbprint(raw_thumb)
        .ok_or_else(|| "Enrollment failed: invalid certificate thumbprint.".to_string())?;

    let cert =
        find_client_certificate(&thumbprint).map_err(|e| format!("Enrollment failed: {e}"))?;
    let cert_pem = cert.export_certificate_pem();

    let machine = WindowsMachineInfoProvider::new().get_machine_info();
    // Never log raw enrollment token; only SHA-256 hex digest participates in PoP challenge.
    let token_hash = hex::encode(Sha256::digest(parsed.token.trim().as_bytes()));
    let pop_sig = sign_enrollment_pop(&cert, &token_hash, &machine.hostname)
        .map_err(|e| format!("Enrollment PoP signing failed: {e}"))?;

    let request = EnrollDeviceRequest {
        token: parsed.token,
        hostname: machine.hostname,
        certificate_thumbprint: thumbprint.clone(),
        asset_number: parsed.asset_number,
        agent_version: env!("CARGO_PKG_VERSION").to_string(),
        certificate_pem: Some(cert_pem),
        proof_of_possession_signature_base64: Some(pop_sig),
    };

    let response = transport
        .enroll(api_base_url, &request, Some(&thumbprint))
        .map_err(|e| format!("Enrollment rejected by server: {e}"))?;

    store
        .initialize()
        .map_err(|e| format!("Failed to initialize local store: {e}"))?;
    let existing = store.get_device_state().ok().flatten();

    let device_state = AgentDeviceState {
        device_id: Some(response.device_id),
        site_id: Some(response.site_id.clone()),
        certificate_thumbprint: Some(thumbprint.clone()),
        enrollment_state: "Active".to_string(),
        policy_revision: response.policy_revision,
        last_heartbeat_utc: existing.as_ref().and_then(|s| s.last_heartbeat_utc),
        protected_mode_active: existing.is_some_and(|s| s.protected_mode_active),
        updated_at_utc: Utc::now(),
    };
    store
        .save_device_state(&device_state)
        .map_err(|e| format!("Failed to persist device state: {e}"))?;
    store
        .save_sync_cursor(ENROLLED_API_BASE_URL_CURSOR_KEY, api_base_url, Utc::now())
        .map_err(|e| format!("Failed to persist enrolled API endpoint: {e}"))?;

    println!(
        "Device enrolled successfully. DeviceId={}, SiteId={}, PolicyRevision={}, Thumbprint={}",
        response.device_id, response.site_id, response.policy_revision, thumbprint
    );
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parse_enroll_args_extracts_fields_and_requires_token() {
        let args: Vec<String> = [
            "enroll",
            "--token",
            "tok-1",
            "--asset",
            "LAB-09",
            "--api",
            "https://hive.lab.local",
            "--thumbprint",
            "ab:cd",
        ]
        .iter()
        .map(|s| s.to_string())
        .collect();
        let parsed = parse_enroll_args(&args).unwrap();
        assert_eq!(parsed.token, "tok-1");
        assert_eq!(parsed.asset_number.as_deref(), Some("LAB-09"));
        assert_eq!(
            parsed.api_base_url.as_deref(),
            Some("https://hive.lab.local")
        );
        assert_eq!(parsed.thumbprint.as_deref(), Some("ab:cd"));

        let missing: Vec<String> = vec!["enroll".into(), "--asset".into(), "A1".into()];
        assert!(parse_enroll_args(&missing).is_err());
    }
}
