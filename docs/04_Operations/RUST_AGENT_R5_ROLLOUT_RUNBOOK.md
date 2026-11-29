# Cordon Hive Native Rust Agent (`CordonHiveAgent`) — Stage R5 Rollout, Rollback & Retirement Runbook

**Status:** R0–R5 Engineering Deliverables Complete & Legacy C# `src\Hive.Agent` Removed (`V43`–`V50` automation & cross-language interop verified; physical lab pilot, Authenticode release signing, and `>= 24h` / 7-day soak gates to be executed on clean lab hardware prior to production fleet deployment).  
**Target Service:** `CordonHiveAgent` (single registered Windows service invariant; `native\crates\hive-agent` / `hive-agent.exe` is the sole workstation background agent).  
**Rollback Fallback:** Previously signed `Hive.Agent` release archives (or git tag prior to retirement) may still be supplied to `agent-cutover-drill.ps1 -CSharpBinaryPath ...` if emergency endpoint rollback is required during lab pilot; `Hive.Server`, `Hive.App`, and `Hive.Installer` remain C#.

---

## 1. Prerequisites Before Any Lab or Pilot Cutover

1. **Clean Workstation & Non-Evidential Scope:** Run lab and pilot validation strictly on approved non-evidential test workstations (`P7` LAN PostgreSQL server + `Hive.Server`, self-contained `LocalJwt` + device mTLS certificates). No evidence drives connected.
2. **Signed Release Bundle (`V48`):**
   - Generate release bundle via `scripts\package-release.ps1 -Version <semver> -OutputDir <dir>` (produces `Hive.Agent.Native\hive-agent.exe`, `Cargo.lock`, `native-sbom.json` via `cargo metadata --filter-platform x86_64-pc-windows-msvc --locked`, and `SHA256SUMS.txt`).
   - Sign `hive-agent.exe` (and `Hive.Agent.exe` fallback, `Hive.Installer.exe`, `Hive.App`) using organization Authenticode signing before non-local deployment.
3. **Offline Dependency & Forensic Compliance (`V44`/`V48`):**
   - Confirm `cargo fmt --manifest-path native\Cargo.toml --all -- --check`
   - Confirm `cargo clippy --manifest-path native\Cargo.toml --workspace --all-targets -- -D warnings`
   - Confirm `cargo test --manifest-path native\Cargo.toml --workspace --locked --offline`
   - Confirm `cargo build --manifest-path native\Cargo.toml --release --locked --offline`
   - Zero `Win32_Product` WMI queries across `src/` and `native/crates/`.

---

## 2. Drop-In Configuration & Service Enrollment Parity

`hive-agent.exe` (`AgentConfig::load`) reads configuration in the same ASP.NET Core hierarchy used by C# `Hive.Agent`:

1. Built-in defaults (`protocol/agent-v1/defaults/agent-options.json` — all optional collection, WoL relay, fleet intelligence, and peer-cache feature flags `false` by default).
2. `%ProgramData%\CordonHive\appsettings.json` (optional; UTF-8 with or without BOM; `{ "Agent": { ... } }` section or flat root; PascalCase or camelCase property names).
3. `<exe_dir>\appsettings.json` (optional).
4. Optional explicit `--config <path>` (supported by `hive-agent.exe enroll --config <path> --token <token>`).
5. `Agent__*` environment variable overrides (e.g., `Agent__ApiBaseUrl`, `Agent__SiteId`, `Agent__DatabasePath`, `Agent__UserPipeName`, `Agent__CertificateThumbprint`, `Agent__HeartbeatIntervalSeconds`, `Agent__EnableWakeRelay`, `Agent__EnableFleetIntelligenceCollection`, `Agent__IncludeCurrentUserRegistry`).

Enrollment preserves Windows Certificate Store (`LocalMachine\My` / `CurrentUser\My`), CNG non-exportable PoP signing (`NCryptSignHash`), and WinHTTP Schannel mTLS (`WINHTTP_OPTION_CLIENT_CERT_CONTEXT`).

---

## 3. Cutover Procedure (Lab Pilot → Controlled Production Ring)

1. **Dry Run Verification (`scripts\agent-cutover-drill.ps1`):**
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\agent-cutover-drill.ps1 -Mode DryRun -DatabasePath C:\ProgramData\CordonHive\agent.db
   ```
   Verifies:
   - Single `CordonHiveAgent` service registration (aborts if dual agent services exist).
   - SHA-256 and Authenticode status of `hive-agent.exe`.
   - Consistent SQLite WAL backup via `sqlite3.backup` (`agent.db.bak`).
2. **Rollback Simulation Drill (`SimulateRollback`):**
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\agent-cutover-drill.ps1 -Mode SimulateRollback
   ```
3. **Live Cutover Execution (`-Mode Execute`, signed binary required unless `-AllowUnsignedLocal` is explicitly passed in isolated lab):**
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\agent-cutover-drill.ps1 -Mode Execute -DatabasePath C:\ProgramData\CordonHive\agent.db -CSharpBinaryPath <path-to-previous\Hive.Agent.exe> -RustBinaryPath <path-to-signed\hive-agent.exe>
   ```
   - Stops `CordonHiveAgent` cleanly (`WaitForStatus('Stopped', 30s)`).
   - Copies consistent SQLite backup into `<BackupDir>\agent.db.bak` (retains existing `device_state`, `outbound_queue`, and `sync_cursor` rows — bidirectional parity proven by `RustAgentInteropTests.V46_SqliteAgentDb_BidirectionalCutoverAndRollback_BetweenCSharpAndRust`).
   - Preserves fallback C# binary alongside `.rollback.<stamp>` and swaps `hive-agent.exe` into service `PathName`.
   - Starts `CordonHiveAgent` and automatically rolls back both executable and database if start fails.
4. **Post-Cutover Live Verification:**
   - Launch `Hive.App` (WinUI 3) under standard user session → verify live IPC connection to `CordonHive.Agent.User`, OS-verified caller SID, real-time telemetry, `set_protection_lock` persistence, and `get_resilience_status` (`RustAgentInteropTests.V47_CSharpNamedPipeClient_InteroperatesEndToEnd_WithLiveRustAgent` exercises the exact wire protocol).
   - Confirm `Hive.Server` receives heartbeat (`policyRevision`, capabilities `p1-heartbeat`, `p1-ipc`, `p2-telemetry`, `p3-inventory`) and queued telemetry/inventory drains with `0` duplicate privileged effects.

---

## 4. Instant Rollback Runbook (Zero Data Loss Target)

Execute immediately if a cutover endpoint shows service instability, IPC mismatch, certificate error, or workload regression:

1. Stop `CordonHiveAgent`: `Stop-Service -Name CordonHiveAgent -Force`.
2. Restore preserved C# `Hive.Agent` executable over service `PathName` (from `<target>.rollback.<stamp>` or signed C# release bundle).
3. Inspect `%ProgramData%\CordonHive\agent.db`:
   - Because C# `AgentLocalStore` and Rust `SqliteAgentStore` share byte-exact schema (`protocol/agent-v1/store/agent-db.schema.sql`) and `.0000000+00:00` timestamps, **any queued events, maintenance lock cursors, or sync timestamps written by Rust remain readable by C# on rollback**.
   - Restore `<BackupDir>\agent.db.bak` **only** if database corruption is suspected (note: restoring an older backup discards events queued since cutover; check server event logs if recovering from backup).
4. Start `CordonHiveAgent`: `Start-Service -Name CordonHiveAgent` and confirm heartbeat + WinUI tray status return to `Online`.

---

## 5. Verification & Release Evidence Matrix (`V43`–`V50`)

| Gate | Requirement | Automated / Local Evidence Completed | Remaining Hardware / Pilot Sign-Off |
|---|---|---|---|
| `V43` | Contract freeze & baseline harness | 107 checked-in fixtures + schemas + vectors (`protocol/agent-v1/`), 23 C# `AgentProtocol` fixture tests, `scripts/agent-baseline.ps1` | — |
| `V44` | Service lifecycle & telemetry parity | `hive-windows` Win32 CPU/RAM/volume/process/machine-info collectors, `CordonHiveAgent` SCM dispatcher, bounded Tokio scheduler, `Win32_Product` hygiene gate | Live SCM recovery fault-injection test on Windows Service Host |
| `V45` | PKI, CNG PoP, mTLS & revocation | `hive-transport` Windows Cert Store lookup, CNG `NCryptSignHash` PoP, fail-closed HTTPS, loopback `WinHTTP` tests, `401`/`403` revocation halt | Live Kestrel mTLS + cert renewal + untrusted/revoked CA lab test |
| `V46` | Durable SQLite sync & bidirectional schema | `SqliteAgentStore` byte-exact schema/timestamp parity, legacy `ALTER`, quotas/coalescing/pruning, `RustAgentInteropTests.V46_SqliteAgentDb_BidirectionalCutoverAndRollback_BetweenCSharpAndRust` | Sudden kill / power-loss fault injection during active WAL write |
| `V47` | IPC DACL, SID isolation, lock, resilience, inventory, WoL & fleet | `NamedPipeServer` (`PIPE_REJECT_REMOTE_CLIENTS`, DACL, impersonated SID, `FlushFileBuffers`), `RustAgentInteropTests.V47_CSharpNamedPipeClient_InteroperatesEndToEnd_WithLiveRustAgent`, inventory without `Win32_Product`, opt-in WoL ECDSA+RFC1918+replay, opt-in fleet `PUT` + gated bookmarks | Live WinUI `Hive.App` E2E walkthrough + live Windows Event Log (`WEvtApi`) lab test |
| `V48` | CI, packaging, SBOM, cutover & offline build | `scripts/ci-local.ps1` Rust + C# unified gate, `scripts/package-release.ps1` (`Hive.Agent.Native` + 136-crate `native-sbom.json`), `scripts/agent-cutover-drill.ps1` (`DryRun` & `SimulateRollback`), `cargo test/build --locked --offline` | Authenticode signing & mixed server/UI/agent lab upgrade matrix |
| `V49` | Comparative resource budget | `scripts/agent-benchmark-compare.ps1` short synthetic smoke (`NoAgent` vs Release Rust vs Release C#) | `>= 24h` idle + active non-evidential imaging/hashing/media workloads + 7-day pilot soak |
| `V50` | Pilot, kill switch, rollback & C# retirement | R5 rollout/rollback runbook; C# `src\Hive.Agent` removed from solution & release targets | Physical lab pilot, Authenticode release signing & Operational IT/Security/Quality production sign-off |

---

## 6. C# `Hive.Agent` Retirement Status

Legacy C# `src\Hive.Agent\` has been removed from `CordonHive.sln` and `scripts\package-release.ps1` (retained `Hive.Server`, `Hive.Installer`, and `Hive.App` stay C#). Before deploying `hive-agent.exe` beyond approved non-evidential test machines into production:

1. Install signed `V48` Rust release bundle via `agent-cutover-drill.ps1 -Mode Execute` on clean lab & pilot workstations with `0` dual-service incidents.
2. Record live Kestrel mTLS, renewal, revocation (`V45`), WinUI `Hive.App` E2E (`V47`), and power-loss SQLite durability (`V46`) lab test results in `VERIFICATION_PLAN.md`.
3. Complete `>= 24h` idle/workload benchmark (`V49`) and `>= 7-day` pilot soak against provisional resource targets (`<= 30 MiB` Private WS, `<= 0.1%` idle CPU, `<= 1%` workload regression).
4. Record formal IT / Security / Quality pilot sign-off in `PROGRESS.md`.
