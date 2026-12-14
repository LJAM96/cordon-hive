use base64::Engine;
use base64::engine::general_purpose::STANDARD as BASE64;
use chrono::{DateTime, Utc};
use p256::ecdsa::signature::Verifier;
use p256::ecdsa::{Signature, VerifyingKey};
use p256::pkcs8::DecodePublicKey;
use serde::Serialize;
use sha2::{Digest, Sha256};
use uuid::Uuid;

use crate::datetime::dotnet_utc;
use crate::dto::{
    PackageTransferGrantDto, SignedManifestEnvelopeDto, SignedReleaseManifest, WakeRelayPermitDto,
};

pub fn build_enrollment_pop_challenge(
    token_hash: &str,
    hostname: &str,
    thumbprint: &str,
) -> String {
    format!(
        "cordon-hive-enroll-v1|{}|{}|{}",
        token_hash.trim().to_ascii_lowercase(),
        hostname.trim(),
        thumbprint.trim().to_ascii_uppercase()
    )
}

pub fn compute_key_id(public_key_pem: &str) -> String {
    let mut hasher = Sha256::new();
    hasher.update(public_key_pem.trim().as_bytes());
    let digest = hasher.finalize();
    let full_hex = hex::encode(digest);
    full_hex[..16].to_string()
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CanonicalPermitPayload<'a> {
    permit_id: Uuid,
    wake_request_id: Uuid,
    relay_device_id: Uuid,
    target_device_id: Uuid,
    target_mac_address: &'a str,
    approved_subnet_cidr: &'a str,
    approved_broadcast_address: &'a str,
    udp_port: i32,
    #[serde(with = "dotnet_utc")]
    issued_at_utc: DateTime<Utc>,
    #[serde(with = "dotnet_utc")]
    expires_at_utc: DateTime<Utc>,
    key_id: &'a str,
}

pub fn wake_permit_canonical_json(
    permit: &WakeRelayPermitDto,
) -> Result<String, serde_json::Error> {
    let payload = CanonicalPermitPayload {
        permit_id: permit.permit_id,
        wake_request_id: permit.wake_request_id,
        relay_device_id: permit.relay_device_id,
        target_device_id: permit.target_device_id,
        target_mac_address: &permit.target_mac_address,
        approved_subnet_cidr: &permit.approved_subnet_cidr,
        approved_broadcast_address: &permit.approved_broadcast_address,
        udp_port: permit.udp_port,
        issued_at_utc: permit.issued_at_utc,
        expires_at_utc: permit.expires_at_utc,
        key_id: &permit.key_id,
    };
    serde_json::to_string(&payload)
}

pub fn verify_wake_permit(
    permit: &WakeRelayPermitDto,
    trusted_public_key_pem: &str,
    expected_relay_device_id: Uuid,
    utc_now: DateTime<Utc>,
) -> Result<(), &'static str> {
    if trusted_public_key_pem.trim().is_empty() {
        return Err("permit_or_key_missing");
    }
    if permit.relay_device_id != expected_relay_device_id {
        return Err("permit_wrong_relay");
    }
    if permit.expires_at_utc <= utc_now {
        return Err("permit_expired");
    }
    if !(1..=65535).contains(&permit.udp_port) {
        return Err("permit_port_invalid");
    }

    let expected_key_id = compute_key_id(trusted_public_key_pem);
    if !permit.key_id.eq_ignore_ascii_case(&expected_key_id) {
        return Err("permit_key_id_mismatch");
    }

    let canonical = wake_permit_canonical_json(permit).map_err(|_| "permit_invalid_signature")?;
    verify_p256_p1363(
        trusted_public_key_pem,
        canonical.as_bytes(),
        &permit.signature_base64,
    )
    .map_err(|_| "permit_invalid_signature")
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CanonicalGrantPayload<'a> {
    grant_id: Uuid,
    source_device_id: Uuid,
    source_endpoint_uri: &'a str,
    source_certificate_thumbprint: &'a str,
    receiver_device_id: Uuid,
    site_id: &'a str,
    security_zone: &'a str,
    package_id: Uuid,
    package_sha256: &'a str,
    max_bytes: i64,
    nonce: &'a str,
    policy_revision: i64,
    #[serde(with = "dotnet_utc")]
    issued_at_utc: DateTime<Utc>,
    #[serde(with = "dotnet_utc")]
    expires_at_utc: DateTime<Utc>,
    key_id: &'a str,
}

pub fn transfer_grant_canonical_json(
    grant: &PackageTransferGrantDto,
) -> Result<String, serde_json::Error> {
    let payload = CanonicalGrantPayload {
        grant_id: grant.grant_id,
        source_device_id: grant.source_device_id,
        source_endpoint_uri: &grant.source_endpoint_uri,
        source_certificate_thumbprint: &grant.source_certificate_thumbprint,
        receiver_device_id: grant.receiver_device_id,
        site_id: &grant.site_id,
        security_zone: &grant.security_zone,
        package_id: grant.package_id,
        package_sha256: &grant.package_sha256,
        max_bytes: grant.max_bytes,
        nonce: &grant.nonce,
        policy_revision: grant.policy_revision,
        issued_at_utc: grant.issued_at_utc,
        expires_at_utc: grant.expires_at_utc,
        key_id: &grant.key_id,
    };
    serde_json::to_string(&payload)
}

pub fn verify_transfer_grant(
    grant: &PackageTransferGrantDto,
    trusted_public_key_pem: &str,
) -> Result<(), &'static str> {
    if trusted_public_key_pem.trim().is_empty() {
        return Err("grant_or_key_missing");
    }
    if grant.package_sha256.len() != 64
        || !grant.package_sha256.bytes().all(|b| b.is_ascii_hexdigit())
    {
        return Err("grant_digest_invalid");
    }

    let expected_key_id = compute_key_id(trusted_public_key_pem);
    if !grant.key_id.eq_ignore_ascii_case(&expected_key_id) {
        return Err("grant_key_id_mismatch");
    }

    let canonical = transfer_grant_canonical_json(grant).map_err(|_| "grant_signature_invalid")?;
    verify_p256_p1363(
        trusted_public_key_pem,
        canonical.as_bytes(),
        &grant.signature_base64,
    )
    .map_err(|_| "grant_signature_invalid")
}

pub const RELEASE_MANIFEST_ALGORITHM: &str = "ECDSA-P256-SHA256";

/// A release manifest whose signature, expiry and package details have been checked.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VerifiedReleaseManifest {
    pub manifest: SignedReleaseManifest,
    /// The package to download, taken from the signed download URL.
    pub package_id: Uuid,
    /// Every file to stage: the main installer first, then its side files, each with its signed size and hash.
    pub files: Vec<VerifiedPackageFile>,
}

/// A file the agent downloads and checks before installing.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VerifiedPackageFile {
    pub package_id: Uuid,
    /// A plain file name (no folders); `None` for a main installer signed without its original name.
    pub file_name: Option<String>,
    pub sha256: String,
    pub size_bytes: u64,
}

/// True for a plain Windows file name: no folders, reserved characters, `..`, or trailing dots/spaces.
pub fn is_plain_file_name(name: &str) -> bool {
    let stem = name
        .split('.')
        .next()
        .unwrap_or_default()
        .trim_end()
        .to_ascii_uppercase();
    let reserved = matches!(
        stem.as_str(),
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$"
    ) || ["COM", "LPT"].iter().any(|prefix| {
        stem.strip_prefix(prefix).is_some_and(|suffix| {
            matches!(
                suffix,
                "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³"
            )
        })
    });
    !name.is_empty()
        && !reserved
        && name.len() <= 200
        && name != "."
        && name != ".."
        && !name.ends_with(['.', ' '])
        && !name.starts_with(' ')
        && !name.chars().any(|c| {
            c.is_control() || matches!(c, '\\' | '/' | ':' | '*' | '?' | '"' | '<' | '>' | '|')
        })
}

/// Folders a portable tool may be installed under (matches the server's `PortableInstallSpec`).
const PORTABLE_ROOTS: [&str; 5] = [
    r"C:\Program Files\",
    r"C:\Program Files (x86)\",
    r"C:\Tools\",
    r"C:\Forensic Tools\",
    r"C:\ProgramData\",
];

/// A portable install folder: a sub-folder of an allowed root, with plain folder names (no `..`, no reserved names).
pub fn is_allowed_portable_dir(dir: &str) -> bool {
    let lower = dir.to_ascii_lowercase();
    let Some(rest) = PORTABLE_ROOTS
        .iter()
        .find(|root| lower.starts_with(&root.to_ascii_lowercase()))
        .map(|root| &dir[root.len()..])
    else {
        return false;
    };
    dir.len() <= 200
        && !rest.is_empty()
        && !rest.ends_with('\\')
        && rest.split('\\').all(is_plain_file_name)
}

fn is_real_package(sha256: &str, size: i64) -> bool {
    sha256.len() == 64
        && sha256.bytes().all(|b| b.is_ascii_hexdigit())
        && !sha256.bytes().all(|b| b == b'0')
        && size > 0
}

/// Verifies a signed release manifest the same way the server's `ReleaseManifestCrypto.Verify` does, and then
/// reads the manifest from the signed canonical JSON (never from the unsigned readable copy).
///
/// `pinned_key_id`, when configured, must match the signing key; otherwise the key delivered with the envelope is
/// accepted (the envelope itself only ever arrives over the mutually-authenticated agent channel).
pub fn verify_release_manifest(
    envelope: &SignedManifestEnvelopeDto,
    pinned_key_id: Option<&str>,
    utc_now: DateTime<Utc>,
) -> Result<VerifiedReleaseManifest, &'static str> {
    if envelope.algorithm != RELEASE_MANIFEST_ALGORITHM {
        return Err("manifest_unsupported_algorithm");
    }
    if envelope.public_key_pem.trim().is_empty() || envelope.manifest_canonical_json.is_empty() {
        return Err("manifest_missing");
    }

    let key_id = compute_key_id(&envelope.public_key_pem);
    if let Some(pinned) = pinned_key_id.map(str::trim).filter(|p| !p.is_empty())
        && !pinned.eq_ignore_ascii_case(&key_id)
    {
        return Err("manifest_untrusted_key");
    }

    verify_p256_p1363(
        &envelope.public_key_pem,
        envelope.manifest_canonical_json.as_bytes(),
        &envelope.signature_base64,
    )
    .map_err(|_| "manifest_invalid_signature")?;

    let manifest: SignedReleaseManifest = serde_json::from_str(&envelope.manifest_canonical_json)
        .map_err(|_| "manifest_unreadable")?;

    if !manifest.key_id.eq_ignore_ascii_case(&key_id) {
        return Err("manifest_key_id_mismatch");
    }
    if manifest.expires_utc <= utc_now {
        return Err("manifest_expired");
    }
    if !is_real_package(&manifest.package_sha256, manifest.package_size_bytes) {
        return Err("manifest_package_missing");
    }
    let package_id = parse_package_content_url(&manifest.download_relative_url)
        .filter(|id| !id.is_nil())
        .ok_or("manifest_package_url_invalid")?;

    let main_name = match manifest.package_file_name.as_deref() {
        Some(name) => {
            if !is_plain_file_name(name) {
                return Err("manifest_file_name_invalid");
            }
            Some(name.to_string())
        }
        _ => None,
    };
    let mut files = vec![VerifiedPackageFile {
        package_id,
        file_name: main_name.clone(),
        sha256: manifest.package_sha256.to_ascii_lowercase(),
        size_bytes: manifest.package_size_bytes as u64,
    }];
    let mut names: Vec<String> = main_name.iter().map(|n| n.to_lowercase()).collect();
    for side in manifest.additional_files.iter().flatten() {
        let name = side.file_name.as_str();
        if !is_plain_file_name(name) || names.contains(&name.to_lowercase()) {
            return Err("manifest_file_name_invalid");
        }
        if !is_real_package(&side.package_sha256, side.package_size_bytes) {
            return Err("manifest_package_missing");
        }
        let side_id = parse_package_content_url(&side.download_relative_url)
            .filter(|id| !id.is_nil())
            .ok_or("manifest_package_url_invalid")?;
        names.push(name.to_lowercase());
        files.push(VerifiedPackageFile {
            package_id: side_id,
            file_name: Some(name.to_string()),
            sha256: side.package_sha256.to_ascii_lowercase(),
            size_bytes: side.package_size_bytes as u64,
        });
    }
    let is_zip = manifest.installer_type.trim().eq_ignore_ascii_case("ZIP");
    match (&manifest.portable, is_zip) {
        (Some(portable), true) => {
            if !is_allowed_portable_dir(&portable.install_dir)
                || !is_plain_file_name(&portable.launch_exe)
                || !portable.launch_exe.to_ascii_lowercase().ends_with(".exe")
                || !is_plain_file_name(&portable.shortcut_name)
                || files.len() > 1
            {
                return Err("manifest_portable_invalid");
            }
        }
        (None, false) => {}
        _ => return Err("manifest_portable_invalid"),
    }
    if files.len() > 1 && main_name.is_none() {
        // Side files only make sense next to an installer with a known name.
        return Err("manifest_file_name_invalid");
    }

    Ok(VerifiedReleaseManifest {
        manifest,
        package_id,
        files,
    })
}

/// Accepts only `/api/v1/packages/{guid}/content` (the server's package route), returning the package id.
pub fn parse_package_content_url(url: &str) -> Option<Uuid> {
    let rest = url.trim().strip_prefix("/api/v1/packages/")?;
    let id = rest.strip_suffix("/content")?;
    if id.len() != 36 {
        return None;
    }
    Uuid::parse_str(id).ok()
}

/// Verifies an ECDSA P-256 + SHA-256 signature encoded as .NET IEEE P1363 `r || s` (64 raw bytes).
fn verify_p256_p1363(
    public_key_pem: &str,
    message: &[u8],
    signature_base64: &str,
) -> Result<(), ()> {
    let sig_bytes = BASE64.decode(signature_base64.trim()).map_err(|_| ())?;
    // p256::ecdsa::Signature::from_slice parses fixed-width 64-byte IEEE P1363 r||s directly.
    let signature = Signature::from_slice(&sig_bytes).map_err(|_| ())?;
    let verifying_key = VerifyingKey::from_public_key_pem(public_key_pem.trim()).map_err(|_| ())?;
    verifying_key.verify(message, &signature).map_err(|_| ())
}
