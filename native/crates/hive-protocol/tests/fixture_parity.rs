use std::fs;
use std::io::Cursor;
use std::path::PathBuf;

use base64::Engine;
use base64::engine::general_purpose::STANDARD as BASE64;
use chrono::TimeDelta;
use hive_protocol::constants::MAX_IPC_MESSAGE_BYTES;
use hive_protocol::dto::*;
use hive_protocol::ipc::{
    IpcFramingError, deserialize_payload, encode_envelope_frame, read_envelope, write_envelope,
};
use hive_protocol::signing::{
    build_enrollment_pop_challenge, compute_key_id, transfer_grant_canonical_json,
    verify_transfer_grant, verify_wake_permit, wake_permit_canonical_json,
};
use serde::Deserialize;
use serde::Serialize;
use serde::de::DeserializeOwned;
use uuid::Uuid;

fn protocol_root() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("..")
        .join("..")
        .join("..")
        .join("protocol")
        .join("agent-v1")
}

fn read_fixture(rel: &str) -> String {
    let path = protocol_root().join(rel);
    fs::read_to_string(&path).unwrap_or_else(|e| panic!("failed to read {}: {e}", path.display()))
}

fn assert_json_roundtrip<T>(rel: &str) -> T
where
    T: DeserializeOwned + Serialize + PartialEq + std::fmt::Debug,
{
    let raw = read_fixture(rel);
    let parsed: T =
        serde_json::from_str(&raw).unwrap_or_else(|e| panic!("failed to deserialize {rel}: {e}"));
    let re_compact = serde_json::to_string(&parsed).expect("serialize");
    let reparsed: T = serde_json::from_str(&re_compact).expect("re-parse");
    assert_eq!(parsed, reparsed, "roundtrip equality mismatch for {rel}");

    // Compare serialized JSON value tree against raw fixture value tree (key-for-key).
    let expected_val: serde_json::Value = serde_json::from_str(&raw).expect("value parse");
    let actual_val: serde_json::Value = serde_json::to_value(&parsed).expect("to_value");
    assert!(
        json_values_equivalent(&expected_val, &actual_val),
        "JSON AST mismatch for {rel}\nleft:  {expected_val}\nright: {actual_val}"
    );
    parsed
}

fn json_values_equivalent(a: &serde_json::Value, b: &serde_json::Value) -> bool {
    use serde_json::Value;
    match (a, b) {
        (Value::Null, Value::Null) => true,
        (Value::Bool(x), Value::Bool(y)) => x == y,
        (Value::String(x), Value::String(y)) => x == y,
        (Value::Number(x), Value::Number(y)) => {
            x == y
                || matches!((x.as_f64(), y.as_f64()), (Some(xf), Some(yf)) if (xf - yf).abs() <= f64::EPSILON)
        }
        (Value::Array(xa), Value::Array(xb)) => {
            xa.len() == xb.len()
                && xa
                    .iter()
                    .zip(xb.iter())
                    .all(|(l, r)| json_values_equivalent(l, r))
        }
        (Value::Object(oa), Value::Object(ob)) => {
            oa.len() == ob.len()
                && oa
                    .iter()
                    .all(|(k, va)| ob.get(k).is_some_and(|vb| json_values_equivalent(va, vb)))
        }
        _ => false,
    }
}

#[test]
fn http_fixtures_roundtrip_all_minimal_and_populated() {
    assert_json_roundtrip::<EnrollDeviceRequest>("http/devices-enroll.request.minimal.json");
    assert_json_roundtrip::<EnrollDeviceRequest>("http/devices-enroll.request.populated.json");
    assert_json_roundtrip::<EnrollDeviceResponse>("http/devices-enroll.response.minimal.json");
    assert_json_roundtrip::<EnrollDeviceResponse>("http/devices-enroll.response.populated.json");

    assert_json_roundtrip::<HeartbeatRequest>("http/agent-heartbeat.request.minimal.json");
    let hb_pop: HeartbeatRequest =
        assert_json_roundtrip("http/agent-heartbeat.request.populated.json");
    assert_json_roundtrip::<HeartbeatResponse>("http/agent-heartbeat.response.minimal.json");
    assert_json_roundtrip::<HeartbeatResponse>("http/agent-heartbeat.response.populated.json");

    // Exact compact wire bytes parity check for heartbeat.
    let expected_wire = read_fixture("http/agent-heartbeat.request.wire.json");
    let actual_wire = serde_json::to_string(&hb_pop).expect("serialize wire");
    assert_eq!(expected_wire.trim_end(), actual_wire);

    assert_json_roundtrip::<MetricsBatchRequest>("http/agent-metrics.request.minimal.json");
    assert_json_roundtrip::<MetricsBatchRequest>("http/agent-metrics.request.populated.json");
    assert_json_roundtrip::<MetricsBatchResponse>("http/agent-metrics.response.minimal.json");
    assert_json_roundtrip::<MetricsBatchResponse>("http/agent-metrics.response.populated.json");

    assert_json_roundtrip::<InventorySnapshotRequest>("http/agent-inventory.request.minimal.json");
    assert_json_roundtrip::<InventorySnapshotRequest>(
        "http/agent-inventory.request.populated.json",
    );
    assert_json_roundtrip::<InventorySnapshotResponse>(
        "http/agent-inventory.response.minimal.json",
    );
    assert_json_roundtrip::<InventorySnapshotResponse>(
        "http/agent-inventory.response.populated.json",
    );

    assert_json_roundtrip::<HardwareObservationRequest>("http/agent-hardware.request.minimal.json");
    assert_json_roundtrip::<HardwareObservationRequest>(
        "http/agent-hardware.request.populated.json",
    );
    assert_json_roundtrip::<OsObservationRequest>("http/agent-os.request.minimal.json");
    assert_json_roundtrip::<OsObservationRequest>("http/agent-os.request.populated.json");
    assert_json_roundtrip::<HealthEventBatchRequest>(
        "http/agent-health-events.request.minimal.json",
    );
    assert_json_roundtrip::<HealthEventBatchRequest>(
        "http/agent-health-events.request.populated.json",
    );
    assert_json_roundtrip::<HealthEventBatchResponse>(
        "http/agent-health-events.response.minimal.json",
    );
    assert_json_roundtrip::<HealthEventBatchResponse>(
        "http/agent-health-events.response.populated.json",
    );

    assert_json_roundtrip::<AgentWakePermitsResponse>(
        "http/agent-wake-permits.response.minimal.json",
    );
    assert_json_roundtrip::<AgentWakePermitsResponse>(
        "http/agent-wake-permits.response.populated.json",
    );
    assert_json_roundtrip::<ReportWakeAttemptRequest>(
        "http/agent-wake-attempt.request.minimal.json",
    );
    assert_json_roundtrip::<ReportWakeAttemptRequest>(
        "http/agent-wake-attempt.request.populated.json",
    );
    assert_json_roundtrip::<WakeRequestDto>("http/agent-wake-attempt.response.minimal.json");
    assert_json_roundtrip::<WakeRequestDto>("http/agent-wake-attempt.response.populated.json");

    assert_json_roundtrip::<ProblemDetailsDto>("http/error.problem-details.400-validation.json");
    assert_json_roundtrip::<ProblemDetailsDto>("http/error.problem-details.403-forbidden.json");
}

#[test]
fn defaults_fixture_roundtrips_with_flags_disabled() {
    let defaults: AgentOptionsDto = assert_json_roundtrip("defaults/agent-options.json");
    assert!(!defaults.enable_fleet_intelligence_collection);
    assert!(!defaults.enable_wake_relay);
    assert!(!defaults.include_current_user_registry);
    assert!(!defaults.enable_peer_package_cache);
    assert!(!defaults.enable_peer_package_serving);
    assert_eq!(defaults.user_pipe_name, "CordonHive.Agent.User");
    assert_eq!(defaults.heartbeat_interval_seconds, 15);
}

#[test]
fn ipc_envelopes_and_framing_vectors_roundtrip() {
    let hello_req: IpcEnvelope = assert_json_roundtrip("ipc/hello.request.json");
    let inner_hello_req: IpcHelloRequest =
        deserialize_payload(&hello_req.payload_json).expect("hello req payload");
    assert_eq!(inner_hello_req.client_version, 1);

    let hello_resp: IpcEnvelope = assert_json_roundtrip("ipc/hello.response.json");
    let _: IpcHelloResponse =
        deserialize_payload(&hello_resp.payload_json).expect("hello resp payload");

    assert_json_roundtrip::<IpcEnvelope>("ipc/get_status.request.json");
    let st_min: IpcEnvelope = assert_json_roundtrip("ipc/get_status.response.minimal.json");
    let _: IpcAgentStatusResponse = deserialize_payload(&st_min.payload_json).unwrap();
    let st_pop: IpcEnvelope = assert_json_roundtrip("ipc/get_status.response.populated.json");
    let _: IpcAgentStatusResponse = deserialize_payload(&st_pop.payload_json).unwrap();

    assert_json_roundtrip::<IpcEnvelope>("ipc/get_local_telemetry.request.json");
    let tel: IpcEnvelope = assert_json_roundtrip("ipc/get_local_telemetry.response.populated.json");
    let _: IpcLocalTelemetryResponse = deserialize_payload(&tel.payload_json).unwrap();

    assert_json_roundtrip::<IpcEnvelope>("ipc/get_protection_lock.request.json");
    let pl: IpcEnvelope = assert_json_roundtrip("ipc/get_protection_lock.response.populated.json");
    let _: IpcProtectionLockResponse = deserialize_payload(&pl.payload_json).unwrap();

    let spl_req: IpcEnvelope = assert_json_roundtrip("ipc/set_protection_lock.request.json");
    let _: IpcProtectionLockRequest = deserialize_payload(&spl_req.payload_json).unwrap();
    let spl_resp: IpcEnvelope = assert_json_roundtrip("ipc/set_protection_lock.response.json");
    let _: IpcProtectionLockResponse = deserialize_payload(&spl_resp.payload_json).unwrap();

    let bi_req: IpcEnvelope = assert_json_roundtrip("ipc/broker_install.request.json");
    let _: BrokerInstallRequest = deserialize_payload(&bi_req.payload_json).unwrap();
    let bi_res: IpcEnvelope = assert_json_roundtrip("ipc/broker_install.result.json");
    let _: BrokerInstallResult = deserialize_payload(&bi_res.payload_json).unwrap();

    assert_json_roundtrip::<IpcEnvelope>("ipc/get_resilience_status.request.json");
    let res: IpcEnvelope =
        assert_json_roundtrip("ipc/get_resilience_status.response.populated.json");
    let _: IpcResilienceStatusResponse = deserialize_payload(&res.payload_json).unwrap();

    assert_json_roundtrip::<IpcEnvelope>(
        "ipc/request_eligible_update.unsupported-error.response.json",
    );
    assert_json_roundtrip::<IpcEnvelope>("ipc/error.invalid-frame.response.json");

    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct FramingVector {
        protocol_version: i32,
        max_message_bytes: usize,
        full_frame_hex: String,
    }

    let vector: FramingVector =
        serde_json::from_str(&read_fixture("ipc/framing-vectors.json")).unwrap();
    assert_eq!(vector.max_message_bytes, MAX_IPC_MESSAGE_BYTES);

    // Decode exact C#-generated frame bytes.
    let raw_bytes = hex::decode(&vector.full_frame_hex).expect("hex decode");
    let mut cursor = Cursor::new(raw_bytes);
    let decoded = read_envelope(&mut cursor)
        .expect("read C# frame")
        .expect("non-eof");
    assert_eq!(decoded.version, vector.protocol_version);
    assert_eq!(decoded, hello_req);

    // Encode & read back in Rust.
    let mut buf = Vec::new();
    write_envelope(&mut buf, &hello_req).expect("write envelope");
    let expected_frame = encode_envelope_frame(&hello_req).expect("encode");
    assert_eq!(buf, expected_frame);
    let mut rt_cursor = Cursor::new(buf);
    assert_eq!(read_envelope(&mut rt_cursor).unwrap().unwrap(), hello_req);
}

#[test]
fn ipc_framing_rejects_invalid_lengths_and_truncated_header() {
    for invalid_len in [0i32, -1i32, (MAX_IPC_MESSAGE_BYTES as i32) + 1] {
        let mut cursor = Cursor::new(invalid_len.to_le_bytes().to_vec());
        let err = read_envelope(&mut cursor).unwrap_err();
        assert!(
            matches!(err, IpcFramingError::InvalidFrameLength(len) if len == invalid_len),
            "unexpected error for {invalid_len}: {err:?}"
        );
    }

    let mut truncated = Cursor::new(vec![0x05u8, 0x00u8]);
    assert!(matches!(
        read_envelope(&mut truncated).unwrap_err(),
        IpcFramingError::TruncatedHeader
    ));

    let mut empty = Cursor::new(Vec::<u8>::new());
    assert!(read_envelope(&mut empty).unwrap().is_none());
}

#[test]
fn signing_vectors_canonical_and_verify_match() {
    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct PopCase {
        token_hash: String,
        hostname: String,
        thumbprint: String,
        expected_canonical_challenge: String,
    }

    let pop_cases: Vec<PopCase> =
        serde_json::from_str(&read_fixture("signing/enrollment-pop-canonical.json")).unwrap();
    for c in pop_cases {
        assert_eq!(
            build_enrollment_pop_challenge(&c.token_hash, &c.hostname, &c.thumbprint),
            c.expected_canonical_challenge
        );
    }

    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct WakeVector {
        public_key_pem: String,
        key_id: String,
        canonical_json: String,
        canonical_utf8_hex: String,
        signed_permit: WakeRelayPermitDto,
    }

    let wake: WakeVector =
        serde_json::from_str(&read_fixture("signing/wake-permit-vector.json")).unwrap();
    assert_eq!(compute_key_id(&wake.public_key_pem), wake.key_id);
    let canonical_wake = wake_permit_canonical_json(&wake.signed_permit).unwrap();
    assert_eq!(canonical_wake, wake.canonical_json);
    assert_eq!(
        hex::encode(canonical_wake.as_bytes()),
        wake.canonical_utf8_hex
    );

    let now = wake.signed_permit.issued_at_utc + TimeDelta::seconds(30);
    verify_wake_permit(
        &wake.signed_permit,
        &wake.public_key_pem,
        wake.signed_permit.relay_device_id,
        now,
    )
    .expect("valid wake permit signature");

    // Expired check
    assert_eq!(
        verify_wake_permit(
            &wake.signed_permit,
            &wake.public_key_pem,
            wake.signed_permit.relay_device_id,
            wake.signed_permit.expires_at_utc,
        )
        .unwrap_err(),
        "permit_expired"
    );

    // Tampered UDP port & flipped signature byte
    let mut bad_port = wake.signed_permit.clone();
    bad_port.udp_port = 7;
    assert_eq!(
        verify_wake_permit(
            &bad_port,
            &wake.public_key_pem,
            bad_port.relay_device_id,
            now
        )
        .unwrap_err(),
        "permit_invalid_signature"
    );

    let mut bad_sig = wake.signed_permit.clone();
    let mut sig_bytes = BASE64.decode(&bad_sig.signature_base64).unwrap();
    sig_bytes[0] ^= 0xFF;
    bad_sig.signature_base64 = BASE64.encode(sig_bytes);
    assert_eq!(
        verify_wake_permit(&bad_sig, &wake.public_key_pem, bad_sig.relay_device_id, now)
            .unwrap_err(),
        "permit_invalid_signature"
    );

    #[derive(Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct GrantVector {
        public_key_pem: String,
        key_id: String,
        canonical_json: String,
        canonical_utf8_hex: String,
        signed_grant: PackageTransferGrantDto,
    }

    let grant: GrantVector =
        serde_json::from_str(&read_fixture("signing/transfer-grant-vector.json")).unwrap();
    assert_eq!(compute_key_id(&grant.public_key_pem), grant.key_id);
    let canonical_grant = transfer_grant_canonical_json(&grant.signed_grant).unwrap();
    assert_eq!(canonical_grant, grant.canonical_json);
    assert_eq!(
        hex::encode(canonical_grant.as_bytes()),
        grant.canonical_utf8_hex
    );
    verify_transfer_grant(&grant.signed_grant, &grant.public_key_pem)
        .expect("valid transfer grant signature");

    let mut tampered_grant = grant.signed_grant.clone();
    tampered_grant.max_bytes += 1;
    assert_eq!(
        verify_transfer_grant(&tampered_grant, &grant.public_key_pem).unwrap_err(),
        "grant_signature_invalid"
    );

    let mut wrong_relay = wake.signed_permit.clone();
    wrong_relay.relay_device_id = Uuid::nil();
    assert_eq!(
        verify_wake_permit(
            &wrong_relay,
            &wake.public_key_pem,
            wake.signed_permit.relay_device_id,
            now
        )
        .unwrap_err(),
        "permit_wrong_relay"
    );
}
