# Verification and operational acceptance

Status: proposed tests, no execution results. Use non-evidential test workloads, synthetic installers and controlled test accounts. Record environment, build/commit, steps, expected and actual results, logs, assessor and date. Failed or untested mandatory gate blocks production use.

| ID | Requirement | Test / expected outcome |
|---|---|---|
| V01 | FR01 | Standard/supervisor accounts use same binary; direct forbidden API calls denied, scope enforced |
| V02 | FR02 | Rename, DHCP change, asset reassignment; stable device ID and assignment history, duplicate rejected |
| V03 | FR03 | GUI closed/no login; telemetry continues; offline/stale not zero; unsupported counters unknown |
| V04 | FR04 | Synthetic MSI/MSIX/portable/multi-version products, 32/64bit/user scope; no repairs or unintended writes |
| V05 | FR05 | Publish draft, approval, tampered artifact, invalid signer, changed profile; only signed immutable approved release eligible |
| V06 | FR06 | Target app open, worker/service running, manual protection, stale guard, low CPU acquisition; all defer |
| V07 | FR06 | Process starts after initial check; final guard blocks; validate remaining third-party race or manual-only |
| V08 | FR06 | Installer attempts shutdown/reboot; validated profile must prevent, otherwise not approved for automation |
| V09 | FR06 | Crash midway, exit code success but wrong version, pending reboot; unknown/failed/pending, no blind retry |
| V10 | FR07 | Notification delivered, native toast suppressed, collapsed widget still pending; acknowledgement not update completion |
| V11 | FR07/10 | Server outage, offline acknowledgement, duplicate SignalR hints, expired cursor, restart; correct reconciliation |
| V12 | FR07/13 | User switch, RDP multiple sessions, no login, source spoof; no cross-user or cross-publisher data leak |
| V13 | FR08/09 | RDP active/protected/stale device, denied role/scope, NLA/certificate failure, saved credentials disallowed; no bypass |
| V14 | FR12 (P8 only) | LAN to remote tailnet, DERP/metered path, DNS failure, optional domain controller unavailable; LocalJwt remains independent, configured auth fails closed |
| V15 | FR12 (P8 only) | Tailnet grants and LAN firewall negative tests, public scan, DB unreachable, revoked node/agent; deny |
| V16 | FR10 | Interrupted installer download, wrong ETag, corrupted bytes, exhausted space; resume only valid or restart, no execution |
| V17 | FR11 | Audit actor, target, timestamp, scope and correlation; no secrets; unauthorised deletion denied |
| V18 | FR14 | Exemption expiry/withdrawal, conflict and multiple versions; accurate compliance and safe reassessment |
| V19 | NFR | Named pipe spoof/remote client, malformed/oversized messages, unauthorized installer request; denied and bounded |
| V20 | NFR | Certificate expiry/revoke, clock skew, stale lease, manifest replay; fail closed |
| V21 | NFR | Widget Explorer restart, taskbar auto-hide, mixed DPI, negative monitor coords, fullscreen, theme, accessibility; fallback works |
| V22 | NFR | Performance benchmark idle and representative imaging/hashing workload; agreed overhead thresholds met |
| V23 | NFR | Restore database/artifacts, expired leases, stale events; no duplicate privileged execution; RPO/RTO measured |
| V24 | NFR | App/agent version mismatch, upgrade/downgrade, interrupted service update; safe compatible behaviour and recovery |

## Pilot metrics

Measure CPU/RAM, throughput delta, network volume, API latency, event delivery/reconciliation time, resource queue limits, compliance detection accuracy and widget idle resource use. Initial targets: toast submission within 5 seconds of persisted event on healthy LAN (not guarantee Windows displays it), reconciliation within 60 seconds after normal reconnect, online dashboard age <30 seconds, zero observed unexpected application termination or reboots. These are test targets, not measured performance. Set approved workload-specific overhead and sample sizes with quality lead.

## Release gates

P1 identity and enrollment; P2 performance/privacy; P3 inventory integrity; P4 notification durability and UI accessibility; P5 privileged security and safe install; P6 LAN RDP and session controls; P7 LAN recovery and operational sign-off; P8 optional remote connectivity. V14/V15 do not block LAN release. Verify equivalent LAN firewall, API/database isolation and device revocation during P1/P6/P7 as applicable. P8 adds end-to-end API-to-database reachability without direct tailnet database exposure, off-site DNS/LocalJwt and reconnect tests (Kerberos only if configured). Retain risk exceptions explicitly, with owners and expiry; no waiver of protected-workload invariant by ordinary supervisor. Any unverified third-party installer remains manual/notify only.

## Expansion verification (all proposed / not run)

| ID | Requirement | Required tests |
|---|---|---|
| V25 | FR15 | Supported and denied sensors, missing GPU/SMART, hardware replace, evidence device excluded, no kernel dependency without approval, bounded performance |
| V26 | FR16 | Feature/build/UBR numeric comparison, ahead/unknown/exception, conflicting scopes, update policy read only, history |
| V27 | FR17 | Provider/ID fixture, log rotation/clear, bookmark restart, duplicate/offline replay, structured redaction, repeated alerts and recovery |
| V28 | FR19 | Tampered/wrong signer/hash/expired/replayed package, revoked key/offline trust, dual approval, power loss, mixed versions, protected state, signed recovery, emergency stop |
| V29 | FR18 | Wired S-state compatibility, wrong VLAN/relay/target, arbitrary destination denied, expiry/rate limit, sent vs heartbeat, wake-and-RDP separate permission |
| V30 | FR21 | Duplicate serial, replacement, manual write blocker, transfer collision, missing/damaged/retire, QR scope, no exhibit import |
| V31 | FR23 | Own vs other tickets, diagnostic preview/redaction, attachment quarantine, offline duplicate, approved/rejected/partial requests, concurrent asset allocation |
| V32 | FR22 | Floor plan upload malformed/oversized, scope bypass, revision conflict, drag/keyboard/zoom/DPI, stale overlays and no implied location |
| V33 | FR24 | Ineligible release, self service role, window expiry, dependency cycle, cache integrity/space, staged rings, rollback and no forced reboot |
| V34 | FR25 | Independent approval, module/config/hash mismatch, review expiry, withdrawn release, effective dates, observation gaps, export injection/scopes |
| V35 | FR26 | Process vs confirmed job, progress absent, stale/paused/stall, duplicate completion, adapter crash, no raw case fields, lock persists offline/restart |
| V36 | FR20 | Synthetic profile repeatability, wrong profile/signature, scratch/evidence path rejection, cancel on protection, thermal/space limits, interrupted cleanup |
| V37 | All | Real PostgreSQL expand/contract and restore, mixed clients, offline queues, API/IPC scope, notification source isolation, lab load and security/quality sign-off |

Use non-evidential equipment and synthetic fixtures. Record actual results separately in PROGRESS.md only after execution; no expansion gate is passed.

## Resilience verification (proposed / not run)
| ID | Gate | Required tests |
|---|---|---|
| V38 | E11 | API/DB outage and service restart, cached stale UI, revoked identity, user conflict, dedupe after lost ack, queue pressure/gap counters, protection persists, no new privileged operations, reconnect storm/backoff |
| V39 | E11 | Real PostgreSQL representative fleet rates and peak reconnect bursts, query latency, connection limits, WAL/index/disk growth, aggregation/retention, workload overhead, restore and measured capacity |
| V40 | E12 optional | Wrong source/receiver/digest/zone, expired/replayed/revoked grant, corrupt bytes, arbitrary path rejection, cache quota, interrupted download, central fallback, workload throttling, withdrawal, no peer install authority; measure egress/LAN/throughput |
| V41 | E13 optional | Primary/API failure, partition and fencing, lag, failback/rejoin, PITR independent of replica, artifact/key consistency, worker duplication, SignalR resync, revoked lease and emergency stop, measure RPO/RTO |
| V42 | FR30 (E14) | Evidential mass-storage blocking, `ProtectedModeActive` force-detach block and audited override, signed `usbip-win2` (HVCI/Windows 11 24H2+/25H2 compatible) out-of-process crash isolation & `usbipd` adapter tests, MySQL→PostgreSQL migration reconciliation, hardened `hive-server` zero USB passthrough |

All gates require non-evidential fixtures and explicit security/quality approval. Existing P7/P8 gates unchanged; V40/V41 do not block LAN release.

## Native Rust agent verification (proposed)

| ID | Requirement | Expected evidence |
|---|---|---|
| V43 | Contract and baseline | Partial (R0 fixtures, schemas, signing vectors, defaults, parity checklist & baseline harness landed; runtime baseline measurements pending) — commit-pinned C# fixtures, schemas, signing byte vectors, default settings, baseline test matrix; unknown/null/error/enum/timestamp parity |
| V44 | Native service/collectors | Partial (R1 workspace, `hive-windows` Win32 CPU/RAM/volume/process collectors & sanitizer, bounded Tokio scheduler, `CordonHiveAgent` SCM dispatcher, 14 Rust tests & synthetic console smoke pass; SCM install/soak & offline vendor bundle pending R4) — SCM start/stop/recovery, restricted identity, bounded concurrency, collector parity and sanitisation, cancellation, handle/thread leaks, offline reproducible build |
| V45 | PKI | Partial (R2 `hive-transport` Windows Cert Store LM/CU lookup, in-place CNG ECDSA P-256 PoP sign+verify test, fail-closed HTTPS URL check, and WinHTTP loopback status/correlation-ID tests pass; live Kestrel mTLS, renewal & revocation/untrusted CA lab checks pending) — Windows machine certificate and non-exportable key, RSA/ECDSA enrollment proof, mTLS, expiry/revocation/untrusted CA/name mismatch, renewal, no production HTTP or validation bypass |
| V46 | Durable sync | Partial (R2 `hive-store` `SqliteAgentStore` byte-exact `agent-db.schema.sql` & `timestamp-format.json` parity, legacy `ALTER` upgrade, quotas/coalescing/pruning/backup & `hive-agent` outage-reopen-drain / 401-403 revocation / lost-ack tests + R5 `RustAgentInteropTests.V46_SqliteAgentDb_BidirectionalCutoverAndRollback_BetweenCSharpAndRust` C#↔Rust live SQLite cutover/rollback roundtrip pass; live kill/power-loss fault injection pending) — SQLite migration/rollback with active state, queued critical events, cursors, lost acknowledgements, replay, queue caps and gap accounting; kill/power-loss fault injection, no duplicate privileged effects |
| V47 | IPC and safety | Partial (R3 `hive-windows` local-only DACL `CordonHive.Agent.User` named-pipe server + `ImpersonateNamedPipeClient` SID, `hive-agent` bounded `get_local_telemetry`, spoofed-SID lock resistance, resilience fail-closed block, `65537`/`0`/`-1` frame rejection, software inventory without `Win32_Product`, opt-in WoL UDP relay, opt-in fleet OS `PUT` + gated bookmarks, plus R5 `RustAgentInteropTests.V47_CSharpNamedPipeClient_InteroperatesEndToEnd_WithLiveRustAgent` live C# `NamedPipeClient` ↔ `hive-agent.exe` E2E test pass; live WinUI UI shell & Windows Event Log WEvt API lab checks pending) — C# UI↔Rust pipe interoperability, malformed/oversized frames, unauthorized/remote caller rejection, SID/session isolation, wake permit and expiry/replay, broker independent verification, fail-closed workload protection |
| V48 | Release | Partial (R4 `scripts/ci-local.ps1` Rust hygiene/fmt/clippy/test/release gates, `scripts/package-release.ps1` `Hive.Agent.Native` + `Cargo.lock` + 136-crate `native-sbom.json` + `SHA256SUMS.txt` preserving `targets`, `scripts/agent-cutover-drill.ps1` `DryRun` & `SimulateRollback` SQLite backup/restore & `CordonHiveAgent` single-service checks, plus R5 `cargo test/build --locked --offline` pass; Authenticode signing, mixed UI/server lab upgrades & revocation drills pending) — Signed service executable, trusted manifest, offline dependency provenance, upgrade/rollback, no dual agents, mixed UI/server versions, revoked/downgraded package rejection |
| V49 | Resource budget | Partial (R4/R5 `scripts/agent-benchmark-compare.ps1` side-by-side 6s synthetic smoke verified: Rust `5.08 MiB` binary / `1.72 MiB` PrivateWS / `0%` CPU / `146` handles vs C# `11.99 MiB` PrivateWS / `0.0389%` CPU / `403` handles; active imaging/hashing/media workload runs and `>= 24h`/7-day soaks pending lab hardware) — Repeatable baseline/no agent/C# and Rust comparisons; idle, active imaging/hash/media, network outage/reconnect, latency, private bytes, private working set, CPU, handles, disk/network, throughput and long-run trend |
| V50 | Rollout | Partial (R5 drop-in `appsettings.json`/`Agent__*` config loader, bidirectional C#↔Rust interop & cutover tests, C# `src/Hive.Agent` retirement from solution & `package-release.ps1` making Rust `Hive.Agent.Native` the sole workstation agent, and [RUST_AGENT_R5_ROLLOUT_RUNBOOK.md](RUST_AGENT_R5_ROLLOUT_RUNBOOK.md) landed; physical lab/pilot soak, Authenticode release signing & recovery drill execution pending) — Non-evidential pilot, recovery and kill switch exercised, operational IT/security/quality approvals, applicable P7/E tests rerun, documented rollback and reference retirement decision |

No verification above is recorded as passed by the documentation PR.
