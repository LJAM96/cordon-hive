# Cordon USB Integration (`FR30`, `E14`, `V42`, `ADR22`)

**Status:** Proposed v0.3+ work package (`E14` / `FR30` / `V42` / `ADR22`). No `E14` runtime code is implemented yet. Feature-flagged off by default; does not block P7 LAN operational acceptance or depend on P8 Tailscale.

## 1. Purpose and Architectural Split

Consolidate the standalone **Cordon USB** desktop interface, MySQL metadata store, user/permission model, and server control CLI into Cordon Hive's unified control plane while keeping the underlying USB transport and kernel/device drivers cleanly isolated behind a pluggable provider boundary.

* **Unified control plane (inside Cordon Hive):** WinUI 3 UI (`Hive.App`), REST/SignalR control (`Hive.Server`), PostgreSQL schema & migration (`Hive.Infrastructure`), `LocalJwt`/site-scoped RBAC, immutable audit trail, E4 hardware assets, and E6 lab floor plan mapping.
* **Isolated data plane (outside hardened `hive-server` container and `Hive.Agent` loop):** Physical USB host daemons, server-side USB CLIs, and Windows client attachment drivers (`VirtualHere` / `USBAnywhere` USB/IP).

## 2. Forensic Policy Boundary

* Network USB sharing is restricted strictly to **licensed forensic dongles and approved non-evidential laboratory peripherals** (hardware license keys, smart-card/HSM tokens, approved test fixtures).
* **Evidential storage prohibition:** Evidential media, suspect storage devices, and write-blocked acquisition drives MUST NOT be advertised, attached, or redirected through network USB (`usb_device_policies` allow/deny classification enforced before advertisement and attach).
* No evidence filenames, case IDs, exhibit identifiers, or raw USB payload traffic may be recorded in PostgreSQL lease/audit records.

## 3. Unified Control Plane (Merged into Cordon Hive)

### WinUI 3 Desktop Experience (`Hive.App`)
* Add a capability-gated `UsbDevicesPage` inside the single `Hive.App` shell (using existing navigation, DPAPI auth store, SignalR `usb.changed` hints, and accessibility patterns).
* Examiners view permitted USB hubs/devices for their authorized sites, claim/release leases for their active workstation, see whether a device is held by a protected workload, and inspect hub locations on the E6 laboratory floor plan (`LaboratoryPage`).
* Supervisors/Administrators manage `usb_hosts` registration, device allow/exclude policies, idle/lease limits, and audited force-release actions.

### MySQL to PostgreSQL Consolidation (`Hive.Infrastructure`)
Consolidate legacy Cordon USB MySQL state into additive PostgreSQL tables in `Hive.Infrastructure`:
* `usb_hosts`: `usb_host_id` (UUID), `site_id`, optional E4 `asset_id` / E6 `location_id`, hostname, `transport_provider` (`VirtualHere` | `UsbIp`), daemon connectivity/health status, `row_version`, `created_at_utc`, `updated_at_utc`.
* `usb_devices`: `usb_device_id` (UUID), `usb_host_id` FK, hardware ID (`vendor_id`, `product_id`, bus/port path, optional descriptor serial), policy classification (`PermittedDongle` | `PermittedPeripheral` | `BlockedStorage`), alias/display label, online/present flag, optional E4 `asset_id`.
* `usb_leases`: `lease_id` (UUID), `usb_device_id` FK, `device_id` (target Hive workstation), `holder_user_sid`, `state` (`Requested` | `Attached` | `Releasing` | `Released` | `Faulted`), `claimed_at_utc`, `expires_at_utc`, `released_at_utc`, `row_version`; partial unique index enforcing **one active lease per exclusive USB device**.
* `usb_lease_events`: append-only lease & policy audit history (`event_id`, `usb_device_id`, `actor_user_sid`, `target_device_id`, `event_type`, `reason`, `occurred_at_utc`).
* `usb_device_policies`: site-scoped device allow/deny rules (VID/PID/class blocks preventing mass-storage redirection by default).

### Server Authority & Protected Workload Guard (`Hive.Server`)
* All claim, release, force-release, and policy changes are authorized server-side via `LocalJwt` + site/role scope (`CanViewUsbDevices`, `CanClaimUsbDevice`, `CanManageUsbHosts`, `CanForceReleaseUsbLease`) and recorded in the central immutable audit log.
* **P5 / `FR26` `ProtectedModeActive` detach guard:** `Hive.Server` MUST check the holding workstation's protection lock before permitting a non-emergency force-release or reassignment. While `ProtectedModeActive` is true (or protection state is stale/unknown), standard force-detach is refused (`409 Conflict`); only an explicit supervisor/custodian override with mandatory audit reason and notification is permitted if local site policy enables emergency override.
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
|     |-- USB transport daemon + Cordon USB CLI bridge              |
+-------------------------------------------------------------------+
        ^ Authenticated mTLS / Host API over LAN
        |
+-----------------------------------+     +-------------------------+
| Standalone USB Host Node(s)       |     | Windows Workstations    |
| (e.g., locked cabinet Linux / Pi) |<--->| Hive.App (WinUI UI)     |
| - VirtualHere OR usbipd/USBAnywh. |USB/ | Hive.Agent -> out-of-   |
| - Host bridge agent/CLI           | IP  | process transport helper|
+-----------------------------------+     +-------------------------+
```

* **`hive-server` remains hardened:** Zero host USB bus passthrough, zero privileged capabilities, and `read_only: true` stay unchanged in `deploy/docker/docker-stack.yml`.
* **Physical USB host placement:** Deploy the USB host daemon + Cordon USB server CLI bridge as either an **optional dedicated sidecar service** in the Docker stack (when physical hubs plug into the Docker host) or on **standalone cabinet USB host nodes** over authenticated LAN API (no unauthenticated TCP control sockets).
* **Workstation crash & service isolation (`Hive.Windows` / `Hive.Agent`):** Do not link kernel-driver attachment logic directly into `Hive.Agent`'s monitoring loop. Trigger attach/detach out-of-process through a typed local transport helper/CLI with bounded timeouts so `VHCI` driver errors or USB bus resets cannot terminate telemetry, compliance, or `ProtectedMode` enforcement.

## 5. Pluggable Transport Adapter (`VirtualHere` → `USBAnywhere` USB/IP)

While the migration from proprietary **VirtualHere** to **USBAnywhere (USB/IP)** is in progress, decouple Hive's control plane from transport specifics behind `IUsbTransportAdapter` (configured per `usb_host`):

| Component | `VirtualHereAdapter` (Legacy / Continuity) | `UsbIpAdapter` (`USBAnywhere` Target) |
|---|---|---|
| **Server host** | Wraps VirtualHere server CLI/API per `usb_host` | Wraps Linux `usbipd` / USBAnywhere host CLI |
| **Windows client** | Invokes VirtualHere client attach/detach CLI out-of-process | Invokes signed Windows USB/IP `VHCI` / USBAnywhere client CLI out-of-process |
| **Hive control plane** | Identical PostgreSQL tables, REST routes, RBAC, audit, protection guard, and `Hive.App` UI | Identical PostgreSQL tables, REST routes, RBAC, audit, protection guard, and `Hive.App` UI |

Hubs can migrate individually from `VirtualHere` to `UsbIp` by updating the host adapter configuration once USB/IP stability and Windows driver signing/HVCI compliance are verified—without rewriting Hive schemas, APIs, or UI workflows.

## 6. MySQL → PostgreSQL Migration & Pre-Implementation Checklist

### Staged Data Migration
1. Export existing Cordon USB MySQL inventory (hosts, approved dongle definitions, historical lease summaries) via an explicit, repeatable migration CLI/script.
2. Map hosts and dongles into Hive `site_id` scopes (and optional E4 `assets` / E6 `locations`), preserving immutable historical timestamps and generating deterministic UUIDs.
3. Reconcile migrated row counts, active device identifiers, and digest checksums against source MySQL before switching Cordon Hive's `usb_hosts` live and retiring the MySQL instance.

### Prerequisites Before Implementing `E14` Code
* Inspect the existing **Cordon USB** repository to catalog exact MySQL tables, server CLI arguments/exit codes, and the current status of the **VirtualHere → USBAnywhere (USB/IP)** branch.
* Validate USBAnywhere / Windows USB/IP `VHCI` driver signing, HVCI / Memory Integrity compatibility on Windows 11 lab builds, and behavior under workstation sleep/reboot.
* Confirm organizational policy on lease auto-expiry vs. `ProtectedModeActive` extensions and emergency supervisor override auditing.
