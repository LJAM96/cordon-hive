# Cordon USB Integration (`FR30`, `E14`, `V42`, `ADR22`)

**Status:** Deferred / potential future roadmap feature (`E14` / `FR30` / `V42` / `ADR22`) — held alongside deferred `P8` (Tailscale) until after `P7` LAN operational acceptance and explicit prioritization. Standardized exclusively on open **USB/IP** (`vadimgrn/usbip-win2` on Windows workstations + Linux `usbipd` / Cordon host daemon on cabinet USB host nodes). Proprietary **VirtualHere** (`VirtualHereAdapter`, `vhui64-cli.exe`) is retired and intentionally excluded. Feature-flagged off by default (`NetworkUsb:Enabled = false`); does not block P7 LAN operational acceptance or depend on P8 Tailscale.

## 1. Purpose and Architectural Split

Consolidate the standalone **Cordon USB** desktop interface, MySQL metadata store, user/permission model, and server control CLI into Cordon Hive's unified control plane while keeping the underlying USB/IP transport and kernel/device drivers cleanly isolated behind `IUsbTransportAdapter` (`UsbIpTransportAdapter` in production, fake adapters in tests).

* **Unified control plane (inside Cordon Hive):** WinUI 3 UI (`Hive.App`), REST/SignalR control (`Hive.Server`), PostgreSQL schema & migration (`Hive.Infrastructure`), `LocalJwt`/site-scoped RBAC, immutable audit trail, E4 hardware assets, E6 lab floor plan mapping, and E9 protection lock enforcement.
* **Isolated USB/IP data plane (outside hardened `hive-server` container and `Hive.Agent` loop):** Physical Linux `usbipd` USB host daemons, server-side USB host bridge CLI, and Windows workstation `usbip-win2` UDE client drivers (`usbip2_ude.sys` / `usbip2_filter.sys`).

## 2. Forensic Policy Boundary

* Network USB sharing is restricted strictly to **licensed forensic dongles and approved non-evidential laboratory peripherals** (hardware license keys, smart-card/HSM tokens, approved test fixtures).
* **Evidential storage prohibition:** Evidential media, suspect storage devices, USB mass-storage class (`0x08`), and write-blocked acquisition drives MUST NOT be advertised, attached, or redirected through USB/IP (`usb_device_policies` allow/deny classification enforced before advertisement and attach).
* No evidence filenames, case IDs, exhibit identifiers, or raw USB payload traffic may be recorded in PostgreSQL lease/audit records.

## 3. Unified Control Plane (Merged into Cordon Hive)

### WinUI 3 Desktop Experience (`Hive.App`)
* Add a capability-gated `UsbDevicesPage` inside the single `Hive.App` shell (using existing navigation, DPAPI auth store, SignalR `usb.changed` hints, and accessibility patterns).
* Examiners view permitted USB hubs/devices for their authorized sites, claim/release leases for their active workstation, see whether a device is held by a protected workload, and inspect hub locations on the E6 laboratory floor plan (`LaboratoryPage`).
* Supervisors/Administrators manage `usb_hosts` registration, device allow/exclude policies, idle/lease limits, and audited force-release actions.

### MySQL to PostgreSQL Consolidation (`Hive.Infrastructure`)
Consolidate legacy Cordon USB MySQL state into additive PostgreSQL tables in `Hive.Infrastructure`:
* `usb_hosts`: `usb_host_id` (UUID), `site_id`, optional E4 `asset_id` / E6 `location_id`, hostname, `transport_provider` (`UsbIp`), daemon connectivity/health status, `row_version`, `created_at_utc`, `updated_at_utc`.
* `usb_devices`: `usb_device_id` (UUID), `usb_host_id` FK, hardware ID (`vendor_id`, `product_id`, bus/port path, USB class code, optional descriptor serial), policy classification (`PermittedDongle` | `PermittedPeripheral` | `BlockedStorage`), alias/display label, online/present flag, optional E4 `asset_id`.
* `usb_leases`: `lease_id` (UUID), `usb_device_id` FK, `device_id` (target Hive workstation), `holder_user_sid`, `state` (`Requested` | `Attached` | `Releasing` | `Released` | `Faulted`), `claimed_at_utc`, `expires_at_utc`, `released_at_utc`, `row_version`; partial unique index enforcing **one active lease per exclusive USB device**.
* `usb_lease_events`: append-only lease & policy audit history (`event_id`, `usb_device_id`, `actor_user_sid`, `target_device_id`, `event_type`, `reason`, `occurred_at_utc`).
* `usb_device_policies`: site-scoped device allow/deny rules (VID/PID and USB class `0x08` mass-storage blocks enforced by default).

### Server Authority & Protected Workload Guard (`Hive.Server`)
* All claim, release, force-release, and policy changes are authorized server-side via `LocalJwt` + site/role scope (`CanViewUsbDevices`, `CanClaimUsbDevice`, `CanManageUsbHosts`, `CanForceReleaseUsbLease`) and recorded in the central immutable audit log.
* **P5 / `FR26` `ProtectedModeActive` & E9 detach guard:** `Hive.Server` MUST check both the holding workstation's `ProtectedModeActive` lock and E9 active forensic operation locks before permitting a non-emergency force-release or reassignment. While a lock is active (or protection state is stale/unknown), standard force-detach is refused (`409 Conflict`); only an explicit supervisor/custodian override with mandatory audit reason and notification is permitted if local site policy enables emergency override.
* Existing `Hive.Server` SignalR hub (`StateHub`) broadcasts scoped `usb.changed` hints so clients re-fetch durable state cleanly.

## 4. Isolated Data Plane & Docker Stack Topology

```text
+-------------------------------------------------------------------+
| Linux Docker Host (deploy/docker/docker-stack.yml)                |
|                                                                   |
|  hive-server (.NET 10, non-root, read_only, cap_drop: [ALL])      |
|     |-- HTTPS/LAN REST + mTLS + SignalR                           |
|     |-- PostgreSQL (existing external LAN DB)                     |
|                                                                   |
|  [Optional Sidecar] hive-usb-host (ONLY if dongles live on host)  |
|     |-- Linux usbipd + Cordon USB host bridge CLI                 |
+-------------------------------------------------------------------+
        ^ Authenticated mTLS / Host API over LAN
        |
+-----------------------------------+     +-------------------------+
| Standalone USB Host Node(s)       |     | Windows Workstations    |
| (e.g., locked cabinet Linux / Pi) |<--->| Hive.App (WinUI UI)     |
| - Linux usbipd daemon             |USB/ | Hive.Agent -> out-of-   |
| - Host bridge agent/CLI           | IP  | process usbip-win2 CLI  |
+-----------------------------------+     +-------------------------+
```

* **`hive-server` remains hardened:** Zero host USB bus passthrough, zero privileged capabilities, and `read_only: true` stay unchanged in `deploy/docker/docker-stack.yml`.
* **Physical USB host placement:** Deploy Linux `usbipd` + the Cordon USB host bridge as either an **optional dedicated sidecar service** in the Docker stack (when physical hubs plug into the Docker host) or on **standalone cabinet USB host nodes** over authenticated LAN API (no unauthenticated TCP control sockets).
* **Workstation crash & service isolation (`Hive.Windows` / `Hive.Agent`):** Do not link kernel/UDE attachment logic directly into `Hive.Agent`'s monitoring loop. Trigger attach/detach out-of-process through a typed local transport wrapper invoking the signed `usbip-win2` CLI with bounded timeouts so USB bus resets or `usbip2_ude.sys` faults cannot terminate telemetry, compliance, or `ProtectedMode` enforcement.

## 5. Standard USB/IP Client Driver & Windows 11 Compatibility (`vadimgrn/usbip-win2`)

Dropping proprietary **VirtualHere** leaves `UsbIpTransportAdapter` as the sole production transport behind `IUsbTransportAdapter` (preserving the interface boundary purely for out-of-process execution isolation and deterministic test doubles).

### Target Lab Build & Driver Distribution Policy
* **Verified target OS baseline:** Windows 11 Pro for Workstations 24H2 / 25H2 (tested lab host verified on Build `26100` / `26200.8037`).
* **Approved client driver package:** Official **Microsoft WHLK / Attestation-signed `vadimgrn/usbip-win2` (`v0.9.8.1` or newer)** distributing the modern UDE kernel drivers (`usbip2_ude.sys` and `usbip2_filter.sys`) and CLI tool, verified by SHA-256 + Authenticode signature prior to distribution via P5/E7 signed packaging.
* **HVCI (Memory Integrity) & signing posture:**
  * Official `vadimgrn/usbip-win2` releases (`v0.9.8.1+`) carry production WHLK / Microsoft attestation signatures and target the User-Mode Driver Framework UDE stack, allowing native installation on Windows 11 24H2/25H2 (`26100`/`26200`) **with Secure Boot and Memory Integrity (HVCI) enabled** and **without** enabling `bcdedit /set testsigning on`.
  * Legacy `cezanne/usbip-win` (`usbip_vhci.sys` / `usbip_stub.sys`), unsigned builds, and self-signed/test-signed builds are **prohibited** on forensic workstations (they fail WHQL policy on Windows 11 24H2+ and are incompatible with HVCI).
* **Pre-cutover cleanup requirement:** Any existing workstation migrating from the legacy VirtualHere version of Cordon USB MUST uninstall legacy VirtualHere client services/filter drivers cleanly before enabling `UsbIpTransportAdapter` so old kernel filter drivers cannot conflict with Core Isolation / Memory Integrity or USB enumeration.

## 6. MySQL → PostgreSQL Migration & Pre-Implementation Checklist

### Staged Data Migration
1. Export existing Cordon USB MySQL inventory (hosts, approved dongle definitions, historical lease summaries) via an explicit, repeatable migration CLI/script.
2. Map hosts and dongles into Hive `site_id` scopes (and optional E4 `assets` / E6 `locations`), mapping all `usb_hosts` to `transport_provider = 'UsbIp'`, preserving immutable historical timestamps, and generating deterministic UUIDs.
3. Reconcile migrated row counts, active device identifiers, and digest checksums against source MySQL before switching Cordon Hive's `usb_hosts` live and retiring the MySQL instance.

### Pre-Rollout Bench Verification (`V42`)
* Inspect the existing **Cordon USB** repository (`c:\Users\48348\git\cordon\cordon-usb`) to confirm MySQL table names/columns match the PostgreSQL importer.
* Verify official signed `vadimgrn/usbip-win2` (`v0.9.8.1+`) installation on a physical Windows 11 25H2 (`26200.8037`+) lab workstation with **HVCI / Core Isolation Memory Integrity enabled**, confirming licensed hardware dongles survive workstation sleep/wake and reboot or safely trigger `Faulted` lease recovery.
* Confirm organizational policy on lease auto-expiry vs. `ProtectedModeActive` extensions and emergency supervisor override auditing.
