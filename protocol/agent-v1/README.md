# Cordon Hive Agent v1 Protocol & Baseline Fixtures (R0 / V43)

Language-neutral contract, framing, signing, SQLite store, defaults, enum, and JSON Schema golden fixtures captured from the reference C# `Hive.Agent` implementation for the Rust migration (`docs/03_Implementation/RUST_AGENT_MIGRATION.md`).

## Rules
- **Synthetic data only.** Never commit real hostnames, user SIDs, enrollment tokens, TLS certificates, private keys, or customer/evidence metadata.
- **No private keys checked in.** Signing fixtures contain public keys/certificates and signatures over synthetic payloads only.
- **Preserve observed behaviour.** Surprising defaults, method mismatches, or numeric/string encodings are frozen here verbatim and documented in `docs/03_Implementation/RUST_AGENT_R0_BASELINE.md` rather than silently altered.

## Regeneration
From repository root (PowerShell):
```powershell
$env:HIVE_UPDATE_FIXTURES='1'
dotnet test tests\Hive.Windows.Tests\Hive.Windows.Tests.csproj --filter "FullyQualifiedName~AgentProtocol"
Remove-Item Env:HIVE_UPDATE_FIXTURES
dotnet test tests\Hive.Windows.Tests\Hive.Windows.Tests.csproj --filter "FullyQualifiedName~AgentProtocol"
```

## Wire & Serialization Notes
- **JSON serializer:** `System.Text.Json.JsonSerializerOptions(JsonSerializerDefaults.Web)` (`camelCase` property names, case-insensitive deserialization, `NumberHandling = AllowReadingFromString`). Pretty fixtures use `WriteIndented = true` for readability; actual HTTP and IPC wire payloads are compact UTF-8 JSON (also tested via exact wire-byte assertions for heartbeat and IPC `hello`).
- **Enum serialization:** `NamedPipeFraming.SerializerOptions` does *not* register `JsonStringEnumConverter`, so raw enum properties serialize as 0-based JSON integers, while contract DTO fields typed as `string` (such as `EnrollmentState`, `ConnectivityState`, `State`, `DetectionSource`, `ConfidenceState`) carry enum `.ToString()` names. Both are frozen in `enums/enums.json`.
- **UUID format:** Lowercase hyphenated (`"D"`, e.g. `11111111-1111-1111-1111-111111111111`). `X-Correlation-Id` HTTP headers use `"N"` (32 lowercase hex digits, no hyphens).
- **`DateTimeOffset` format:**
  - HTTP / JSON: `System.Text.Json` ISO 8601 round-trip string (`+00:00` or `Z` as emitted by `DateTimeOffset` offset `0`, e.g. `2026-01-01T00:00:00+00:00`).
  - SQLite `AgentLocalStore`: `value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)` (7 fractional second digits + `+00:00`, e.g. `2026-01-01T00:03:04.5000000+00:00`, parsed with `DateTimeStyles.RoundtripKind`).
- **Cryptography & signatures:**
  - `EnrollmentProofOfPossession`: canonical UTF-8 string `cordon-hive-enroll-v1|{tokenHash_lower}|{hostname_trimmed}|{thumbprint_upper}`; RSA PKCS#1 v1.5 + SHA-256 or ECDSA + SHA-256 (DER/IEEE-P1363 as produced by .NET `SignData` — see below), base64 encoded.
  - `WakePermitCrypto` & `TransferGrantCrypto`: canonical compact camelCase JSON over UTF-8, signed with ECDSA P-256 + SHA-256. **Important:** `.NET` `ECDsa.SignData(...)` defaults to **IEEE P1363 `r || s` (64 raw bytes for P-256)**, NOT ASN.1 DER. `KeyId` is the first 16 lowercase hex chars of `SHA-256(Encoding.UTF8.GetBytes(publicKeyPem.Trim()))`.
- **IPC pipe framing:** Pipe name `CordonHive.Agent.User`; 4-byte little-endian `int32` length prefix followed by UTF-8 JSON `IpcEnvelope` (`version`, `messageType`, `correlationId`, `payloadJson` where `payloadJson` is an embedded JSON string). Frame lengths `<= 0` or `> 65536` (`ProtocolConstants.MaxIpcMessageBytes`) are rejected before allocating payload buffers.

## Directory Layout
- **`http/`** — HTTP route catalogue (`routes.json`), minimal/populated request & response pairs, compact wire-byte vectors, and RFC 9110/7807 ProblemDetails error fixtures.
  - Note: `error.problem-details.*.json` fixtures are shape-only, modelled on `HiveApiEndpoints.ValidationProblem`/`ForbiddenProblem` via `Results.Problem` with `AddProblemDetails()`. The live server may also add extension fields such as `traceId`, so consumers must ignore unknown fields. Live integration-server ProblemDetails capture is tracked as an R2 follow-up.
- `ipc/` — `IpcEnvelope` fixtures for every message type and hex-encoded framing vectors (`framing-vectors.json`).
- `signing/` — Enrollment PoP, WoL permit, and Peer-Cache transfer grant canonical & signature verification vectors (public material only).
- `store/` — Live `AgentLocalStore` SQLite schema dump (`agent-db.schema.sql`) and raw timestamp format (`timestamp-format.json`).
- `defaults/` — Default `AgentOptions` (`agent-options.json`) with machine-specific `%ProgramData%` paths normalized.
- `enums/` — Observed serialized enum tokens (`enums.json`).
- `schemas/` — Checked-in JSON Schemas emitted by `System.Text.Json.Schema.JsonSchemaExporter`.
