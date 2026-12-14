use base64::Engine;
use base64::engine::general_purpose::STANDARD as BASE64;
use chrono::{TimeDelta, TimeZone, Utc};
use hive_protocol::dto::{SignedManifestEnvelopeDto, SignedReleaseManifest};
use hive_protocol::signing::{
    RELEASE_MANIFEST_ALGORITHM, compute_key_id, parse_package_content_url, verify_release_manifest,
};
use p256::ecdsa::signature::Signer;
use p256::ecdsa::{Signature, SigningKey};
use p256::pkcs8::{EncodePublicKey, LineEnding};
use uuid::Uuid;

const PACKAGE_ID: &str = "6f1d3c2a-9b8e-4c7d-a1b2-c3d4e5f60718";

fn signing_key(seed: u8) -> SigningKey {
    let mut bytes = [0u8; 32];
    bytes[31] = seed;
    bytes[0] = 0x11;
    SigningKey::from_slice(&bytes).expect("valid scalar")
}

fn public_pem(key: &SigningKey) -> String {
    key.verifying_key()
        .to_public_key_pem(LineEnding::LF)
        .expect("pem")
}

fn manifest(key_id: &str) -> SignedReleaseManifest {
    let issued = Utc.with_ymd_and_hms(2026, 12, 3, 9, 0, 0).unwrap();
    SignedReleaseManifest {
        release_id: Uuid::new_v4(),
        product_id: Uuid::new_v4(),
        product_name: "FTK Imager".into(),
        version: "4.7.3".into(),
        installer_type: "MSI".into(),
        package_sha256: "ab".repeat(32),
        package_size_bytes: 1234,
        download_relative_url: format!("/api/v1/packages/{PACKAGE_ID}/content"),
        silent_args: "/qn /norestart".into(),
        verification_type: "SoftwareInventory".into(),
        verification_target: "FTK Imager".into(),
        expected_version: "4.7.3".into(),
        protected_processes: vec!["FTK Imager.exe".into()],
        reboot_allowed: false,
        install_profile: "validated-msi-no-restart".into(),
        issued_utc: issued,
        expires_utc: issued + TimeDelta::days(30),
        key_id: key_id.into(),
        package_file_name: None,
        additional_files: None,
        portable: None,
    }
}

/// Signs like the server: ECDSA P-256/SHA-256 over the canonical JSON, P1363 (r||s) signature.
fn sign(key: &SigningKey, manifest: &SignedReleaseManifest) -> SignedManifestEnvelopeDto {
    let canonical = serde_json::to_string(manifest).unwrap();
    let signature: Signature = key.sign(canonical.as_bytes());
    SignedManifestEnvelopeDto {
        manifest: serde_json::Value::Null,
        manifest_canonical_json: canonical,
        signature_base64: BASE64.encode(signature.to_bytes()),
        algorithm: RELEASE_MANIFEST_ALGORITHM.into(),
        public_key_pem: public_pem(key),
    }
}

fn now() -> chrono::DateTime<Utc> {
    Utc.with_ymd_and_hms(2026, 12, 3, 10, 0, 0).unwrap()
}

#[test]
fn accepts_a_correctly_signed_manifest_and_reads_the_signed_fields() {
    let key = signing_key(1);
    let key_id = compute_key_id(&public_pem(&key));
    let m = manifest(&key_id);
    let envelope = sign(&key, &m);

    let verified = verify_release_manifest(&envelope, None, now()).expect("valid");
    assert_eq!(verified.manifest, m);
    assert_eq!(verified.package_id, Uuid::parse_str(PACKAGE_ID).unwrap());

    // A pinned key id must match.
    assert!(verify_release_manifest(&envelope, Some(&key_id.to_uppercase()), now()).is_ok());
    assert_eq!(
        verify_release_manifest(&envelope, Some("0123456789abcdef"), now()).unwrap_err(),
        "manifest_untrusted_key"
    );
}

#[test]
fn rejects_tampering_wrong_keys_and_expiry() {
    let key = signing_key(2);
    let key_id = compute_key_id(&public_pem(&key));
    let envelope = sign(&key, &manifest(&key_id));

    let mut tampered = envelope.clone();
    tampered.manifest_canonical_json = tampered.manifest_canonical_json.replace("4.7.3", "9.9.9");
    assert_eq!(
        verify_release_manifest(&tampered, None, now()).unwrap_err(),
        "manifest_invalid_signature"
    );

    // Signature from a different key than the one presented.
    let mut swapped = envelope.clone();
    swapped.public_key_pem = public_pem(&signing_key(3));
    assert_eq!(
        verify_release_manifest(&swapped, None, now()).unwrap_err(),
        "manifest_invalid_signature"
    );

    let mut wrong_alg = envelope.clone();
    wrong_alg.algorithm = "RSA".into();
    assert_eq!(
        verify_release_manifest(&wrong_alg, None, now()).unwrap_err(),
        "manifest_unsupported_algorithm"
    );

    assert_eq!(
        verify_release_manifest(&envelope, None, now() + TimeDelta::days(31)).unwrap_err(),
        "manifest_expired"
    );
}

#[test]
fn rejects_manifests_without_a_real_package() {
    let key = signing_key(4);
    let key_id = compute_key_id(&public_pem(&key));

    let mut zero_hash = manifest(&key_id);
    zero_hash.package_sha256 = "0".repeat(64);
    assert_eq!(
        verify_release_manifest(&sign(&key, &zero_hash), None, now()).unwrap_err(),
        "manifest_package_missing"
    );

    let mut bad_url = manifest(&key_id);
    bad_url.download_relative_url = "https://elsewhere.example/evil.msi".into();
    assert_eq!(
        verify_release_manifest(&sign(&key, &bad_url), None, now()).unwrap_err(),
        "manifest_package_url_invalid"
    );

    let mut nil = manifest(&key_id);
    nil.download_relative_url = format!("/api/v1/packages/{}/content", Uuid::nil());
    assert_eq!(
        verify_release_manifest(&sign(&key, &nil), None, now()).unwrap_err(),
        "manifest_package_url_invalid"
    );

    let mut wrong_key_id = manifest("ffffffffffffffff");
    wrong_key_id.version = "1".into();
    assert_eq!(
        verify_release_manifest(&sign(&key, &wrong_key_id), None, now()).unwrap_err(),
        "manifest_key_id_mismatch"
    );
}

#[test]
fn package_url_parser_only_accepts_the_package_route() {
    assert!(parse_package_content_url(&format!("/api/v1/packages/{PACKAGE_ID}/content")).is_some());
    assert!(
        parse_package_content_url(&format!("/api/v1/packages/{PACKAGE_ID}/content/../x")).is_none()
    );
    assert!(
        parse_package_content_url(&format!("/api/v1/packages/../{PACKAGE_ID}/content")).is_none()
    );
    assert!(parse_package_content_url("/api/v1/updates/x/content").is_none());
}

#[test]
fn parses_dotnet_manifest_json() {
    // Shape produced by System.Text.Json (camelCase, DateTimeOffset with offset and 7-digit fractions).
    let json = r#"{"releaseId":"0b6f2f0e-1a7e-4f43-9f8d-6c1f3f1d9a10","productId":"9d5b8c1e-2a3f-4b6c-8d7e-1f2a3b4c5d6e","productName":"X","version":"1.0","installerType":"MSI","packageSha256":"abababababababababababababababababababababababababababababababab","packageSizeBytes":10,"downloadRelativeUrl":"/api/v1/packages/6f1d3c2a-9b8e-4c7d-a1b2-c3d4e5f60718/content","silentArgs":"/qn /norestart","verificationType":"SoftwareInventory","verificationTarget":"X","expectedVersion":"1.0","protectedProcesses":[],"rebootAllowed":false,"installProfile":"validated-msi-no-restart","issuedUtc":"2026-12-03T09:00:00.1234567+00:00","expiresUtc":"2027-01-02T09:00:00.1234567+00:00","keyId":"0123456789abcdef"}"#;
    let parsed: SignedReleaseManifest = serde_json::from_str(json).expect("parse");
    assert_eq!(parsed.installer_type, "MSI");
    assert_eq!(parsed.package_size_bytes, 10);
}

#[test]
fn side_files_need_plain_unique_names_and_a_named_installer() {
    use hive_protocol::dto::SignedManifestFile;
    let key = signing_key(5);
    let key_id = compute_key_id(&public_pem(&key));
    let side = |name: &str| SignedManifestFile {
        file_name: name.into(),
        package_sha256: "cd".repeat(32),
        package_size_bytes: 99,
        download_relative_url: format!("/api/v1/packages/{}/content", Uuid::new_v4()),
    };
    let with = |main: Option<&str>, sides: Vec<SignedManifestFile>| {
        let mut m = manifest(&key_id);
        m.package_file_name = main.map(Into::into);
        m.additional_files = Some(sides);
        verify_release_manifest(&sign(&key, &m), None, now())
    };

    let ok = with(
        Some("UFED Setup.exe"),
        vec![side("UFED Setup-1.bin"), side("UFED Setup-2.bin")],
    )
    .unwrap();
    assert_eq!(ok.files.len(), 3);
    assert_eq!(ok.files[0].file_name.as_deref(), Some("UFED Setup.exe"));
    assert_eq!(ok.files[2].size_bytes, 99);

    for bad in [
        r"..\evil.dll",
        "sub/x.bin",
        "C:x.bin",
        "UFED SETUP.EXE",
        "trailing.",
        "",
    ] {
        assert_eq!(
            with(Some("UFED Setup.exe"), vec![side(bad)]).unwrap_err(),
            "manifest_file_name_invalid",
            "{bad:?}"
        );
    }
    assert_eq!(
        with(None, vec![side("a.bin")]).unwrap_err(),
        "manifest_file_name_invalid"
    );
    assert_eq!(
        with(Some(r"..\setup.exe"), vec![]).unwrap_err(),
        "manifest_file_name_invalid"
    );
}

#[test]
fn portable_tools_must_go_into_an_allowed_folder_with_a_plain_program_name() {
    use hive_protocol::dto::SignedPortableInstall;
    let key = signing_key(6);
    let key_id = compute_key_id(&public_pem(&key));
    let with = |kind: &str, portable: Option<(&str, &str, &str)>| {
        let mut m = manifest(&key_id);
        m.installer_type = kind.into();
        m.portable = portable.map(|(dir, exe, name)| SignedPortableInstall {
            install_dir: dir.into(),
            launch_exe: exe.into(),
            shortcut_name: name.into(),
        });
        verify_release_manifest(&sign(&key, &m), None, now())
    };
    let good = (
        r"C:\Program Files\X-Ways Forensics",
        "xwb64.exe",
        "X-Ways Forensics",
    );
    assert!(with("ZIP", Some(good)).is_ok());
    assert!(with("zip", Some((r"C:\Tools\XW\21.3", "xwb.exe", "XW"))).is_ok());

    for bad in [
        (r"C:\Windows\System32", "xwb64.exe", "X"),
        (r"C:\Program Files\", "xwb64.exe", "X"),
        (r"C:\Program Files\..\Windows", "xwb64.exe", "X"),
        (r"D:\Tools\XW", "xwb64.exe", "X"),
        (r"C:\Program Files\XW\", "xwb64.exe", "X"),
        (r"C:\Program Files\XW", r"..\cmd.exe", "X"),
        (r"C:\Program Files\XW", "xwb64.bat", "X"),
        (r"C:\Program Files\XW", "xwb64.exe", r"..\Startup\X"),
    ] {
        assert_eq!(
            with("ZIP", Some(bad)).unwrap_err(),
            "manifest_portable_invalid",
            "{bad:?}"
        );
    }
    // ZIP needs the portable details, and only ZIP may carry them.
    assert_eq!(with("ZIP", None).unwrap_err(), "manifest_portable_invalid");
    assert_eq!(
        with("MSI", Some(good)).unwrap_err(),
        "manifest_portable_invalid"
    );
}
