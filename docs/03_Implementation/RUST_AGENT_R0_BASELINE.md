# Rust Workstation Agent R0 Baseline & Parity Specification (V43)

## 1. Baseline Commit & Scope

- **Workstream:** Native Rust workstation agent (`R0` of `R0`–`R5`, verification gate `V43`)
- **Base `main` commit:** `c053b52` (C# codebase baseline `e21c0ab`, design docs `65366a1` / `c053b52`)
- **Scope of R0:** Freeze the current C# `Hive.Agent` HTTP wire contracts, local named-pipe IPC contracts and framing, cryptographic signing vectors, SQLite `agent.db` schema/timestamp format, `AgentOptions` defaults, enum representations, and JSON Schemas into checked-in synthetic fixtures under [`protocol/agent-v1/`](../../protocol/agent-v1/README.md), verified by automated tests in `tests/Hive.Windows.Tests/AgentProtocol/`, alongside [`scripts/agent-baseline.ps1`](../../scripts/agent-baseline.ps1).
- **Non-goals / Exclusions:** Zero runtime behaviour was altered in `src/`, zero Rust code exists yet (`R1`), and **no runtime baseline measurements have been collected yet**.

---

## 2. Reference `Hive.Agent` Component Inventory

Registered in `src/Hive.Agent/Program.cs` (Windows Service name: `CordonHiveAgent`):

| Component | Kind | Cadence / Config Key & Clamping | Endpoints / IPC Used | Feature Flag Default | Windows Collectors & Policies (`Hive.Windows`) | Store Tables Touched | Implemented vs Roadmap-Only |
|---|---|---|---|---|---|---|---|
| `AgentEnrollmentBootstrapper` | CLI command (`enroll`) | One-shot CLI (`--token`, `[--asset]`, `[--api]`, `[--thumbprint \| --dev-self-signed]`) | `POST /api/v1/devices/enroll` | Always available via CLI | `WindowsMachineInfoProvider`, `EnrollmentProofOfPossession`, `AgentHttpClientFactory` | `device_state` | Implemented |
| `HeartbeatWorker` | `BackgroundService` | `Agent:HeartbeatIntervalSeconds` (default `15`, clamped `5..300`s; dynamic `NextHeartbeatSeconds` clamped `5..300`s; backoff up to `120`s) | `POST /api/v1/agent/heartbeat` | Always enabled when `Active` | `WindowsMachineInfoProvider`, `AgentRuntimeState`, `AgentHttpClientFactory` | `device_state`, `sync_cursor` (`maintenance_lock`), `queue_metrics` (`RecordSyncSuccessAsync`) | Implemented |
| `TelemetryWorker` | `BackgroundService` | Sample `Agent:LocalSampleIntervalSeconds` (`2`s, `1..60`); upload `Agent:TelemetryUploadIntervalSeconds` (`10`s, `2..300`); volume `Agent:VolumeSampleIntervalSeconds` (`60`s, `5..3600`); process `Agent:ProcessSampleIntervalSeconds` (`30`s, `5..3600`) | `POST /api/v1/agent/metrics` | Always enabled when `Active` (samples even offline into `AgentRuntimeState`) | `ITelemetryCollector` → `WindowsTelemetryCollector`, `WindowsMachineInfoProvider`, `AgentRuntimeState` | `device_state`, `outbound_queue` (`telemetry_batch`, routine, non-coalesced) | Implemented (GPU/disk sensors remain `null` unless separately validated) |
| `InventoryWorker` | `BackgroundService` | `Agent:InventoryIntervalMinutes` (`15`m, `1..1440`); retry base `HeartbeatIntervalSeconds` (`5..60`s) | `PUT /api/v1/agent/inventory` | `IncludeCurrentUserRegistry = false`; `PortableApps = []` | `ISoftwareInventoryCollector` → `WindowsSoftwareInventoryCollector` | `device_state`, `outbound_queue` (`software_inventory`, routine, `coalesce_key = software_inventory`) | Implemented |
| `FleetIntelligenceWorker` | `BackgroundService` | `Agent:FleetPollIntervalMinutes` (`15`m, `1..1440`); retry base `HeartbeatIntervalSeconds` (`5..60`s) | `/api/v1/agent/hardware`, `/api/v1/agent/os`, `/api/v1/agent/health-events` | `EnableFleetIntelligenceCollection = false` (idles with zero traffic) | `IHardwareInventoryCollector`, `IOsObservationCollector`, `IEventLogHealthCollector`, `WindowsMachineInfoProvider` | `device_state`, `sync_cursor` (`fleet_health_bookmarks`), `outbound_queue` (`fleet_hardware`, `fleet_os`, `fleet_health_events`) | Implemented, but `/agent/hardware` & `/agent/os` send `POST` vs server `PUT` (see §9) |
| `WakeRelayWorker` | `BackgroundService` | `Agent:WakeRelayPollIntervalSeconds` (`15`s, `5..300`) | `GET /api/v1/agent/wake-permits`, `POST /api/v1/agent/wake/{wakeRequestId:D}/attempt` | `EnableWakeRelay = false`; `AllowedWakeRelaySubnets = []` | `WakeOnLanRelayExecutor`, `IUdpBroadcastTransport` → `WindowsUdpBroadcastTransport` | `device_state` | Implemented; `/agent/wake-capability` server endpoint not wired into `Hive.Agent` yet |
| `AgentUserIpcWorker` | `BackgroundService` | Event-driven named pipe accept loop | Pipe `\\.\pipe\CordonHive.Agent.User` | Always enabled | `NamedPipeServerHost`, `NamedPipeSecurityFactory`, `NamedPipeFraming`, `AgentRuntimeState`, `QueueHealthEvaluator` | `device_state`, `outbound_queue` (count/health), `sync_cursor` (`maintenance_lock`), `queue_metrics` | Implemented for `hello`, `get_status`, `get_local_telemetry`, `get_protection_lock`, `set_protection_lock`, `get_resilience_status`; `request_eligible_update` & `broker_install` return `UNSUPPORTED_MESSAGE_TYPE` |
| DI / Infra Support | Singletons | — | Uses `AgentHttpClientFactory` (15s HTTP timeout, mTLS from `StoreName.My` LocalMachine→CurrentUser) | Peer cache flags (`EnablePeerPackageCache`, `EnablePeerPackageServing`) all `false` | `VerifiedPackageCacheStore`, `PeerCacheServeValidator`, `PeerAssistedPackageDownloader` live in `Hive.Windows`; `SignedComponentUpdater` lives in `Hive.Installer` | `AgentLocalStore` (`device_state`, `outbound_queue`, `sync_cursor`, `queue_metrics`) | Resilience HTTP routes (`/agent/reconnect-negotiate`, `/agent/resilient-events`) and Peer Cache HTTP routes (`/agent/cache-advertisements`, `/agent/package-transfer-grants*`, `/agent/package-transfer-events`) exist on `Hive.Server` only; not wired into `Hive.Agent/Program.cs` yet |

---

## 3. HTTP Route Catalogue

Machine-readable catalogue: [`protocol/agent-v1/http/routes.json`](../../protocol/agent-v1/http/routes.json) (all HTTP requests carry `X-Correlation-Id` formatted as 32-char lowercase hex `Guid.ToString("N")`, and serialize/deserialize JSON with `NamedPipeFraming.SerializerOptions` = `JsonSerializerDefaults.Web`).

| Name | Agent Method | Server Method | Path | Auth Policy | Request DTO | Response DTO | Error Behaviour in Agent |
|---|---|---|---|---|---|---|---|
| `devices-enroll` | `POST` | `POST` | `/api/v1/devices/enroll` | `AllowAnonymous` + PoP | `EnrollDeviceRequest` | `EnrollDeviceResponse` (`201`) | Non-2xx returns CLI exit code `1` |
| `agent-heartbeat` | `POST` | `POST` | `/api/v1/agent/heartbeat` | `DeviceOnly` mTLS | `HeartbeatRequest` | `HeartbeatResponse` (`200`) | `401`/`403` sets local state `Revoked` and halts; other errors back off |
| `agent-metrics` | `POST` | `POST` | `/api/v1/agent/metrics` | `DeviceOnly` mTLS | `MetricsBatchRequest` | `MetricsBatchResponse` (`200`) | `401`/`403` halts `Revoked`; other non-2xx enqueues `telemetry_batch` |
| `agent-inventory` | `PUT` | `PUT` | `/api/v1/agent/inventory` | `DeviceOnly` mTLS | `InventorySnapshotRequest` | `InventorySnapshotResponse` (`200`) | `401`/`403` halts `Revoked`; other non-2xx coalesces `software_inventory` |
| `agent-hardware` | `POST` | `PUT` | `/api/v1/agent/hardware` | `DeviceOnly` mTLS | `HardwareObservationRequest` | `{ recordedChanges }` (`200`) | `401`/`403` halts `Revoked`; other non-2xx coalesces `fleet_hardware` (**see §9**) |
| `agent-os` | `POST` | `PUT` | `/api/v1/agent/os` | `DeviceOnly` mTLS | `OsObservationRequest` | `{ deviceId, receivedAtUtc }` (`200`) | `401`/`403` halts `Revoked`; other non-2xx coalesces `fleet_os` (**see §9**) |
| `agent-health-events` | `POST` | `POST` | `/api/v1/agent/health-events` | `DeviceOnly` mTLS | `HealthEventBatchRequest` | `HealthEventBatchResponse` (`200`) | `401`/`403` halts `Revoked`; other non-2xx enqueues `fleet_health_events` |
| `agent-wake-permits` | `GET` | `GET` | `/api/v1/agent/wake-permits` | `DeviceOnly` mTLS | *(none)* | `AgentWakePermitsResponse` (`200`) | `401`/`403` halts `Revoked`; non-2xx backs off |
| `agent-wake-attempt` | `POST` | `POST` | `/api/v1/agent/wake/{wakeRequestId:D}/attempt` | `DeviceOnly` mTLS | `ReportWakeAttemptRequest` | `WakeRequestDto` (`200`) | `401`/`403` halts `Revoked`; non-2xx backs off |

Fixture files: minimal & populated `.json` request/response pairs under `protocol/agent-v1/http/`, exact wire-byte fixture [`agent-heartbeat.request.wire.json`](../../protocol/agent-v1/http/agent-heartbeat.request.wire.json), and ProblemDetails fixtures [`error.problem-details.400-validation.json`](../../protocol/agent-v1/http/error.problem-details.400-validation.json) / [`error.problem-details.403-forbidden.json`](../../protocol/agent-v1/http/error.problem-details.403-forbidden.json).

---

## 4. Local Named-Pipe IPC Contracts

- **Pipe Name:** `CordonHive.Agent.User` (local-only `PipeSecurity` denying `NetworkSid`, server-derived caller SID via `NamedPipeServerStream.RunAsClient`)
- **Framing:** 4-byte little-endian signed `int32` length prefix + UTF-8 JSON `IpcEnvelope`, `1 <= length <= 65536` (`ProtocolConstants.MaxIpcMessageBytes`). Length `<= 0` or `> 65536` is rejected before payload allocation (`InvalidDataException` → `error` code `INVALID_FRAME` + connection close); EOF `< 4` bytes throws `EndOfStreamException`.
- **Framing Byte Vectors:** [`protocol/agent-v1/ipc/framing-vectors.json`](../../protocol/agent-v1/ipc/framing-vectors.json)

| `MessageType` | Request Payload | Response Payload | Implemented in `AgentUserIpcWorker` |
|---|---|---|---|
| `hello` | `IpcHelloRequest` | `IpcHelloResponse` (echoes OS-verified `callerSid`) | Yes |
| `get_status` | `{}` | `IpcAgentStatusResponse` | Yes |
| `get_local_telemetry` | `{}` | `IpcLocalTelemetryResponse` (progressively trimmed within 64 KiB minus 1 KiB margin) | Yes |
| `get_protection_lock` | `{}` | `IpcProtectionLockResponse` | Yes |
| `set_protection_lock` | `IpcProtectionLockRequest` | `IpcProtectionLockResponse` (persists `maintenance_lock` + `device_state`) | Yes |
| `request_eligible_update` | *(defined in `IpcContracts`)* | `error` (`UNSUPPORTED_MESSAGE_TYPE`) | Defined in contract only |
| `broker_install` | `BrokerInstallRequest` | `BrokerInstallResult` (broker path; `UNSUPPORTED_MESSAGE_TYPE` on agent pipe) | Handled by `Hive.Installer` broker |
| `get_resilience_status` | `{}` | `IpcResilienceStatusResponse` | Yes |
| `error` | *(response only)* | `{ code, message }` (`INVALID_FRAME`, `INVALID_PAYLOAD`, `UNSUPPORTED_MESSAGE_TYPE`, `UNAUTHORIZED`, `INTERNAL_ERROR`) | Yes |

---

## 5. Frozen SQLite Store Schema (`agent.db`)

- **Schema dump:** [`protocol/agent-v1/store/agent-db.schema.sql`](../../protocol/agent-v1/store/agent-db.schema.sql)
- **Timestamp format:** [`protocol/agent-v1/store/timestamp-format.json`](../../protocol/agent-v1/store/timestamp-format.json) (`DateTimeOffset.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)`, e.g. `2026-01-01T00:03:04.5000000+00:00`)
- **Journal mode:** `PRAGMA journal_mode=WAL;`
- **Tables & Index:** `device_state` (singleton row `id = 1`), `outbound_queue` (+ partial index `ix_outbound_queue_coalesce_key` where `coalesce_key IS NOT NULL`), `sync_cursor`, `queue_metrics` (singleton row `id = 1`).
- **Additive `ALTER` migration note:** `AgentLocalStore.EnsureOutboundQueueColumnsAsync` inspects `PRAGMA table_info(outbound_queue)` and runs `ALTER TABLE outbound_queue ADD COLUMN ...` for any missing v2 resilience columns (`event_id`, `boot_id`, `sequence_number`, `source`, `schema_version`, `payload_bytes`, `occurred_at_utc`) on pre-E11 databases.

---

## 6. Default Options & Enum Encoding

- **Default `AgentOptions`:** [`protocol/agent-v1/defaults/agent-options.json`](../../protocol/agent-v1/defaults/agent-options.json) (paths normalized to `%ProgramData%/CordonHive/agent.db` and `%ProgramData%/CordonHive/peer-cache`; all optional collection/relay/peer-cache feature flags are `false`).
- **Enum serialization tokens:** [`protocol/agent-v1/enums/enums.json`](../../protocol/agent-v1/enums/enums.json). Because `NamedPipeFraming.SerializerOptions` uses `JsonSerializerDefaults.Web` without `JsonStringEnumConverter`, directly serialized enum values emit integers (`0, 1, ...`), whereas DTO string properties emit enum `.ToString()` names.
- **DTO JSON Schemas:** 40 checked-in schemas under [`protocol/agent-v1/schemas/`](../../protocol/agent-v1/schemas/) generated by `System.Text.Json.Schema.JsonSchemaExporter`.

---

## 7. Signing Algorithms & Vectors

All vectors contain public keys/certificates and synthetic payloads only (no private keys checked in):

| Algorithm / Helper | Canonical Payload | Cryptographic Primitive & Signature Format | `KeyId` Derivation | Vector Fixture |
|---|---|---|---|---|
| `EnrollmentProofOfPossession` | UTF-8 string `cordon-hive-enroll-v1\|{tokenHash.Trim().ToLowerInvariant()}\|{hostname.Trim()}\|{thumbprint.Trim().ToUpperInvariant()}` | RSA PKCS#1 v1.5 + SHA-256 or ECDSA P-256 + SHA-256 (`SignData`), Base64 | N/A (cert `Thumbprint` checked against `expectedThumbprint`) | [`enrollment-pop-canonical.json`](../../protocol/agent-v1/signing/enrollment-pop-canonical.json), [`enrollment-pop-rsa.json`](../../protocol/agent-v1/signing/enrollment-pop-rsa.json), [`enrollment-pop-ecdsa.json`](../../protocol/agent-v1/signing/enrollment-pop-ecdsa.json) |
| `WakePermitCrypto` | Compact camelCase JSON (`permitId`, `wakeRequestId`, `relayDeviceId`, `targetDeviceId`, `targetMacAddress`, `approvedSubnetCidr`, `approvedBroadcastAddress`, `udpPort`, `issuedAtUtc`, `expiresAtUtc`, `keyId`) | ECDSA P-256 + SHA-256; **.NET emits IEEE P1363 `r \|\| s` (64 raw bytes, Base64), NOT ASN.1 DER** | First 16 lowercase hex chars of `SHA-256(UTF8(publicKeyPem.Trim()))` | [`wake-permit-vector.json`](../../protocol/agent-v1/signing/wake-permit-vector.json) |
| `TransferGrantCrypto` | Compact camelCase JSON (`grantId`, `sourceDeviceId`, `sourceEndpointUri`, `sourceCertificateThumbprint`, `receiverDeviceId`, `siteId`, `securityZone`, `packageId`, `packageSha256`, `maxBytes`, `nonce`, `policyRevision`, `issuedAtUtc`, `expiresAtUtc`, `keyId`) | ECDSA P-256 + SHA-256; **IEEE P1363 `r \|\| s` (64 raw bytes, Base64), NOT ASN.1 DER** | First 16 lowercase hex chars of `SHA-256(UTF8(publicKeyPem.Trim()))` | [`transfer-grant-vector.json`](../../protocol/agent-v1/signing/transfer-grant-vector.json) |

---

## 8. Rust Migration Parity Checklist (`R0` → `R3`)

*(All parity rows start `pending`; R0 fixtures cover contract freeze only.)*

| Behaviour Area | Existing C# Verification (`Hive.Windows.Tests`) | Target Rust Verification / Retained Test | Status |
|---|---|---|---|
| Wire routes, HTTP DTOs, schemas & enums | `AgentProtocol.AgentHttpContractFixtureTests.*`, `AgentProtocol.AgentEnumAndSchemaFixtureTests.*` | `R1`/`R2` `hive-protocol` serde fixture & schema tests | `R1 verified` (`fixture_parity::http_fixtures_roundtrip_all_minimal_and_populated`, `defaults_fixture_roundtrips_with_flags_disabled`) |
| IPC framing limits (<=64 KiB, <=0/truncated rejection) | `NamedPipeIpcTests.Framing_RejectsOversizedFrames_OnWriteAndRead`, `NamedPipeIpcTests.Framing_AndPipeServer_RejectMalformedJson`, `AgentProtocol.AgentIpcContractFixtureTests.Framing_*` | `R3` `hive-protocol` framing unit tests | `R1 framing verified` (named-pipe server pending `R3`) |
| Local pipe `hello`, `get_status`, SID derivation | `NamedPipeIpcTests.LocalNamedPipe_HelloAndGetStatus_ReturnsServerDerivedCallerSid` | `R3` Windows named pipe DACL + `ImpersonateNamedPipeClient` SID parity test | `R3 verified` (`hive_agent::ipc_server::tests::windows_named_pipe_roundtrip_enforces_framing_sid_bounds_and_resilience`; live WinUI C#↔Rust lab UI check pending R5) |
| Local pipe `get_local_telemetry` iterative trimming | `NamedPipeIpcTests.LocalNamedPipe_GetLocalTelemetry_CapsLargeProcessSnapshotWithinMaxIpcMessageBytes`, `LocalNamedPipe_GetLocalTelemetry_ProgressivelyTrimsOversizedEntriesWithinSafetyMargin`, `LocalNamedPipe_GetLocalTelemetry_RoundTripsSnapshot` | `R3` `hive-agent` IPC bounded telemetry test + C# UI↔Rust interop | `R3 verified` (`hive_agent::runtime_state::tests::*`, `hive_agent::ipc_server::tests::*`; C# UI↔Rust E2E pending R5) |
| Protection lock persistence & heartbeat flow | `SafeDeploymentWindowsTests.AgentUserIpcWorker_SetAndGetProtectionLock_PersistsAndIgnoresSpoofedSid_AndFlowsToHeartbeat` | `R3` `hive-agent` lock parity & fail-closed tests | `R3 verified` (`ipc_server::tests::*` + `scheduler::hb_task` reads `maintenance_lock` / `runtime_state`) |
| Resilience status IPC (`get_resilience_status`) | `ResilienceAndPeerCacheWindowsTests.AgentUserIpcWorker_GetResilienceStatus_ReportsDegradedStateBlockingPrivilegedWork` | `R3` `hive-agent` resilience IPC parity test | `R3 verified` (`ipc_server::tests::*` offline/protected/degraded fail-closed check) |
| System telemetry collectors (CPU, RAM, volumes, process cap/PID reuse) | `WindowsTelemetryCollectorTests.SampleSystemMetrics_ReturnsValidMemoryAndSecondSampleComputesCpuPercent`, `CaptureVolumes_ReturnsReadyVolumesWithValidCapacityBounds`, `CaptureProcessSnapshot_ReturnsSanitizedNamesAndCompletesRapidly`, `HardeningBenchmarkAndCompatibilityTests.V22_WindowsTelemetryCollector_BenchmarkCompletesWithinBoundAndProducesSanitizedCounters` | `R1` `hive-windows` Win32 collector tests | `R1 verified` (`hive_windows::telemetry::tests::*`, `sanitizer::tests::*`, `machine_info::tests::*`) |
| Software inventory collector (HKLM/MSIX/portable, no `Win32_Product`) | `SoftwareInventoryCollectorTests.CollectAsync_LiveRegistryDiscovery_CompletesCleanlyAndReturnsMachineItems`, `CollectAsync_PortableAppRules_DetectsCopiedBinaryAndIgnoresMissingPath`, `ParseMsixFullName_*` | `R3` `hive-windows` registry/MSIX/portable tests (no `Win32_Product`) | `R3 verified` (`hive_windows::inventory::tests::*`) |
| Inventory offline coalesce & 401/403 revocation | `InventoryWorkerTests.ExecuteSingleCycleAsync_OfflineQueuesCoalescedSnapshot_AndDrainsOnReconnect`, `ExecuteSingleCycleAsync_OnUnauthorized_RevokesEnrollmentAndHalts` | `R2`/`R3` `hive-agent` inventory sync + revocation tests | `R3 verified` (`hive_agent::scheduler::tests::inventory_offline_coalesces_into_single_row_and_drains_online`) |
| Fleet collectors & worker (hardware/OS/Event Log, opt-in default false) | `FleetFoundationsWindowsTests.V25_*`, `V26_*`, `V27_FleetIntelligenceWorker_*`, `V27_WindowsEventLogHealthCollector_*`, `V27_WindowsEventXmlParser_*` | `R3` `hive-windows`/`hive-agent` fleet tests (`PUT /api/v1/agent/os` + gated `fleet_health_bookmarks`) | `R3 partial` (`hive_windows::fleet::tests::*` & `hive_agent::scheduler::tests::fleet_disabled_*`; hardware inventory/live Windows Event Log WEvt API query pending R5) |
| Enrollment PoP & client cert mTLS | `HardeningBenchmarkAndCompatibilityTests.V20_AgentEnrollmentBootstrapper_*`, `V20_EnrollmentProofOfPossession_*`, `AgentProtocol.AgentSigningVectorTests.EnrollmentProofOfPossession_*` | `R2` `hive-transport` Windows Cert Store / CNG PoP + Kestrel mTLS integration test | `R2 partial` (`pki::tests::windows_cng_ephemeral_ecdsa_p256_pop_signs_and_verifies`, `winhttp::tests::*`, `enroll::tests::*` pass; live Kestrel mTLS lab test pending) |
| Wake-on-LAN permit crypto & relay execution | `PowerWakeOnLanWindowsTests.FR18_*`, `V29_*`, `AgentProtocol.AgentSigningVectorTests.WakePermitCrypto_*` | `R3` `hive-protocol` P1363 verifier + UDP directed-broadcast guard tests | `R3 verified` (`hive_windows::wake::tests::*` & `hive_agent::scheduler::tests::wake_relay_*`) |
| SQLite `agent.db` schema, WAL, coalesce, quotas & age pruning | `SqliteAgentLocalStoreTests.*`, `ResilienceAndPeerCacheWindowsTests.AgentLocalStore_EnforcesByteQuota_*`, `AgentProtocol.AgentLocalStoreSchemaFixtureTests.*` | `R2` `hive-store` schema migration & quota/crash-recovery tests | `R2 verified` (`hive_store::sqlite::tests::*`, `hive_agent::scheduler::tests::offline_outage_*` pass; power-loss injection pending) |
| Peer cache crypto, store, serving & fallback downloader | `ResilienceAndPeerCacheWindowsTests.VerifiedPackageCacheStore_*`, `PeerCacheServeValidator_*`, `PeerAssistedPackageDownloader_*`, `AgentProtocol.AgentSigningVectorTests.TransferGrantCrypto_*` | Retained C# `Hive.Windows`/`Hive.Installer` or future separate E12 workstream | `pending` |
| Privileged MSI installer broker | `BrokerValidatorTests.*`, `SafeDeploymentWindowsTests.SafeMsiBrokerExecutor_*`, `SignedLifecycleWindowsTests.V28_*` | Retained C# `Hive.Installer` (`RUST_AGENT_MIGRATION.md` keeps broker C#) | `pending` (retained C#) |

---

## 9. Gaps & Risks Observed in the Reference C# Implementation

The following discrepancies and risks were identified during R0 inspection. Per R0 rules, **they are frozen and documented here without altering reference runtime code in this PR**:

1. **HTTP method mismatch on `/agent/hardware` and `/agent/os`:** `FleetIntelligenceWorker.PostJsonPayloadAsync` (`src/Hive.Agent/FleetIntelligenceWorker.cs`) sends `HttpMethod.Post` to all three fleet endpoints, whereas `FleetIntelligenceEndpoints` (`src/Hive.Server/Endpoints/FleetIntelligenceEndpoints.cs`) maps `api.MapPut("/agent/hardware", ...)` and `api.MapPut("/agent/os", ...)` (`MapPost` only for `/agent/health-events`). `FleetFoundationsIntegrationTests` tests the server using `PutAsJsonAsync` while `FleetFoundationsWindowsTests` tests the worker with a mocked `HttpMessageHandler`, so neither automated suite caught the mismatch. Against a live server with `EnableFleetIntelligenceCollection=true`, hardware/OS uploads are expected to fail with `405 Method Not Allowed` and coalesce offline.
2. **Non-atomic health event bookmark persistence (`FleetIntelligenceWorker`):** `FleetIntelligenceWorker.CollectAndSendOnceAsync` writes `updatedBookmarkXml` to `sync_cursor` (`fleet_health_bookmarks`) immediately after `_healthCollector.Collect(...)` returns — **before** uploading to the server or enqueueing `fleet_health_events` into `outbound_queue`. A crash between bookmark save and enqueue, or eviction of routine items under queue quota pressure, creates an event loss window (`V46` requires auditing/fixing this before production cutover).
3. **`request_eligible_update` defined in `IpcContracts` but unimplemented in `AgentUserIpcWorker`:** `IpcMessageTypes.RequestEligibleUpdate` (and `BrokerInstall`) have constants in `IpcContracts.cs`, but `AgentUserIpcWorker.HandleRequestAsync` has no branch for them and returns `error` (`UNSUPPORTED_MESSAGE_TYPE`).
4. **Raw enum integer serialization (`NamedPipeFraming.SerializerOptions`):** `NamedPipeFraming.SerializerOptions` uses `JsonSerializerDefaults.Web` without `JsonStringEnumConverter`, so directly serialized C# enums emit 0-based JSON integers while string-typed contract properties pass `.ToString()` names. Rust `hive-protocol` models must match per-field contract types rather than assuming global string-enum rules.
5. **Shape-only ProblemDetails fixtures (R2 live capture needed):** `protocol/agent-v1/http/error.problem-details.400-validation.json` and `.403-forbidden.json` are modelled by hand from `HiveApiEndpoints.ValidationProblem`/`ForbiddenProblem` (`Results.Problem` with `AddProblemDetails()`), not captured from a live Kestrel response. Live server responses may add extra extension members (e.g. `traceId`), so Rust HTTP clients must ignore unknown ProblemDetails fields; capturing live server ProblemDetails fixtures from integration tests is tracked as an R2 follow-up.
6. **Server-side agent routes not yet wired into `Hive.Agent`:** `PowerEndpoints` (`PUT /api/v1/agent/wake-capability`), `ResilienceEndpoints` (`/agent/reconnect-negotiate`, `/agent/resilient-events`, `/agent/cache-advertisements`, `/agent/package-transfer-grants*`, `/agent/package-transfer-events`), and `ComponentLifecycleEndpoints` agent sync endpoints exist on `Hive.Server` and `Hive.Windows` helpers, but are not yet registered/called by `Hive.Agent/Program.cs`.
7. **Null vs zero semantics check:** `WindowsTelemetryCollector` leaves `GpuPercent`, `DiskActivePercent`, and inaccessible `CpuPercent`/`StartTimeUtc` as `null` (`Unknown`), and `WindowsHardwareInventoryCollector` keeps unavailable temperatures/VRAM/serials `null` (avoiding invented zeros). However, `AgentLocalStore` seeds `queue_metrics` counters at `0`, and offline/unknown capacity metrics must be checked carefully during `R1`–`R3` port so `0` is never emitted for `Unknown`.

---

## 10. Baseline Measurement Procedure (`V43` / `V49`)

> **Important:** **Full `>= 24h` and 7-day pilot benchmarks (`V49`) remain pending on clean lab hardware.** Short 6s synthetic side-by-side smoke runs of `scripts/agent-benchmark-compare.ps1` (`Settle=1s, Duration=6s, Interval=5s`) verified the harness against `NoAgent` (`Machine CPU mean=9.255%`), Release Rust `hive-agent.exe` (`5.08 MiB` binary, `1.72 MiB` PrivateWS mean, `2.81 MiB` PrivateBytes mean, `0%` CPU mean, `146` handles mean), and Framework-Dependent C# `Hive.Agent.exe` (`0.15 MiB` apphost, `11.99 MiB` PrivateWS mean, `16.51 MiB` PrivateBytes mean, `0.0389%` CPU mean, `403` handles mean); these short-window figures are synthetic smoke observations only, not soak or active workload conclusions.

To capture repeatable C# reference vs no-agent baseline measurements:

1. **Publish Release C# agent (`win-x64`):**
   ```powershell
   dotnet publish src\Hive.Agent\Hive.Agent.csproj -c Release -r win-x64
   ```
2. **Prepare synthetic offline configuration:** Point `Agent:DatabasePath` to a dedicated temporary directory, configure synthetic non-production settings with optional E1/E3/E12 flags at defaults (`false`), and ensure zero evidence drives or external network dependencies are touched.
3. **Run no-agent control baseline (`scripts/agent-baseline.ps1`):**
   ```powershell
   pwsh -File scripts\agent-baseline.ps1 -Mode NoAgent -DurationSeconds 3600 -IntervalSeconds 5 -SettleSeconds 60 -Label "no-agent-control"
   ```
4. **Start `Hive.Agent.exe` (Release) and capture active/idle baseline:**
   ```powershell
   pwsh -File scripts\agent-baseline.ps1 -Mode Process -ProcessName Hive.Agent -DurationSeconds 3600 -IntervalSeconds 5 -SettleSeconds 60 -Label "csharp-release-idle"
   ```
   Follow up with `>= 24h` soak runs and repeatable non-evidential imaging/hashing/media workload runs (`V49`) before making Rust vs C# comparison claims.
5. **Provisional targets (`docs/03_Implementation/RUST_AGENT_MIGRATION.md`, hypotheses until measured):**
   - Idle private working set `<= 30 MiB`
   - Mean idle CPU `<= 0.1%` of total logical machine CPU
   - Non-evidential workload throughput regression `<= 1%` vs no-agent control
