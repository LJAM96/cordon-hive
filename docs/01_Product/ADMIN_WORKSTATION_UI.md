# Administrator workstation management

Status: proposed native WinUI 3 redesign, not implementation or release approval. Applies to authorised administrators and scoped supervisors only to the extent of their individual capabilities. Existing [UX specification](UX_SPECIFICATION.md), [remote access](../03_Implementation/REMOTE_ACCESS.md), [software management](../03_Implementation/SOFTWARE_MANAGEMENT.md), [notifications](../03_Implementation/NOTIFICATIONS.md) and server contracts remain authoritative.

## Workstations: primary operational destination

Show every enrolled agent in the administrator's authorised scope, including disconnected agents; never filter offline machines out by default. Pending or revoked enrolments are distinctly labelled where visible under policy. Use stable device UUIDs, not hostnames or asset tags, as row identity. Assigned examiner and actual interactive session are distinct; display unassigned explicitly. Do not equate lack of heartbeat with power-off.

Use a dense native TableView with a search toolbar, sortable/resizable columns, site/group, connectivity and protection filters and scoped paging/virtualisation. Default row height 40 effective pixels (32 compact optional), with single-line asset/hostname where space permits. Preserve sort, selection, scroll, filters and column preferences across bounded background refresh. Do not reorder the selected row during active interaction; avoid focus theft. Global fleet counts must come from authoritative scoped data, not just the visible page.

| Default column | Presentation |
|---|---|
| Workstation | Asset number, hostname, stable selection; click or Enter opens detail |
| Status | Online, stale/unknown or offline; last heartbeat age and accessible label |
| Assigned user | Resolved display name; no unnecessary raw SID |
| CPU | Compact percentage and progress bar |
| RAM | Compact used/total percentage and progress bar |
| GPU | Compact utilisation and progress bar; identify adapter/engine definition in tooltip |
| Storage | Fullest monitored eligible volume capacity used, percentage and bar; identify volume and age in tooltip; never confuse capacity with disk activity |
| Remote access | RDP when online; Wake on LAN when offline; stale/unknown gets a recheck state rather than guessing |

Metrics are nullable and carry sampled-at timestamps. Show an em dash plus accessible unknown label when unavailable; distinguish any explicitly labelled last-known values from live ones. Never zero-fill disconnected machines. Multiple GPUs, unreported volumes or incomplete samples must not imply complete coverage. Storage thresholds are configurable policy, not hard-coded compliance rules. Keep workload protection and warnings visible in status cell or optional column; don't rely on colour alone. Row action clicks must not open details. Provide tooltips and keyboard alternatives. At narrow widths prioritise identity, status and actions; horizontal scrolling/column chooser rather than clipped controls.

## Machine detail

Opening a row navigates to a dedicated page with Back to Workstations and a persistent header: asset, hostname, assigned examiner, current session when authorised, agent version, connectivity/freshness, protection state and contextual RDP/Wake. Back restores the table state. Use native in-page tabs (TabView candidate, subject to compatibility/accessibility spike), not separate closeable documents; default Performance. Preserve tab selection during refresh and cancel subscriptions when leaving. Tabs and actions are capability-gated; direct navigation and API requests must still be authorised.

| Tab | Required content and behaviour |
|---|---|
| Performance | Task Manager style CPU, RAM, GPU and disk activity history with timestamps, gaps, units and range selection; per-adapter GPU/VRAM, hardware, temperatures and uptime where actually reported; individual storage volume used/free/total; existing Windows compliance, health, benchmark and history panels remain reachable through subsections or additional capability-gated tabs |
| Break glass credentials | Escrow availability, masked display, reason-audited reveal for physical sign-in, assisted RDP as user, manual update/rotation where authorised; 60-second auto-clear per P6; no secrets in history, notifications, exports or caches |
| Software | All detected inventory records, publisher/version where available, controlled flag, applicable approved version or allowed set, compliance, validation reference, freshness; search, filter controlled/outdated; Force update only for eligible controlled noncompliant releases |
| Running programs | Sanitised process image name, PID, CPU and memory, sample time, protected process indication where supported; sortable, no case paths, command lines or window titles; monitoring only, no terminate control |
| Support tickets | Device-linked open and historical tickets, status, priority, last activity, details/timeline and permitted sanitised diagnostic attachments; outstanding count on tab; no inference from assigned user alone |
| Notifications | Compose title, message, priority/type and acknowledgement requirement where supported; preview audience and notification; explicitly target assigned user SID (or separate device target only if selected and authorised); show delivery/read/ack/completion separately; offline recipient queued durably; unassigned user disables user-targeted send |

Retain existing asset assignment, collaborative remote assistance, power capability/requests, hardware, Windows, health and audit features. Place assignment in the header overflow or an authorised management section; do not remove existing functions to fit the tabs.

## Contextual remote access

Online RDP uses approved LAN route and native mstsc; show confirmation and session-disruption warning. Offline Wake on LAN uses approved MAC/subnet/relay and power capability; require reason and confirm target. Show requested/pending then heartbeat-confirmed online, never assume magic packet delivery means wake success. Recheck policy, scope, freshness and protected workloads at action time; unavailable or protected RDP shows explicit disabled reason. Ordinary admin/supervisor status alone does not confer break-glass custodian rights. Unknown protection fails closed. Do not automatically launch RDP after waking; require fresh eligibility and explicit user action. No public RDP or Tailscale rollout in this workstream.

## Force update

Button means request mandatory deployment of the applicable laboratory-approved, independently validated signed release, not latest vendor version and not permission to kill a process. Show detected/approved version, validation reference, target asset, required reason and safety/maintenance decision before confirmation. Only authorised deployment roles may submit; preserve independent approval and all existing signed manifest, lease, local broker and protection checks. Queue approved work for offline hosts and defer protected/unknown/busy workloads until safe, with explicit state and reason. No arbitrary commands, automatic reboot or forced closure of forensic tools. Show requested, staged, deferred, installing, verified, failed/unknown and reboot-required states; verify actual installed version before declaring success. Uncontrolled apps have no Force update; missing/withdrawn/exempt/unknown or ambiguous applicability must use appropriate separate workflow.

## Implementation boundaries

Use WinUI.TableView, LiveCharts2, native WinUI controls and reviewed DevWinUI/Community Toolkit components; keep existing C# WinUI desktop, central Hive API/PostgreSQL and Rust agent migration boundaries. Reuse existing routes and viewmodels where possible. Fleet resource projection, device-scoped inventory/ticket queries, resolved identity and user targeting may need new paged API projections; confirm contracts before enabling. No direct database access from the UI. Server and broker independently enforce all actions. Design fixtures are synthetic only. No production credentials, deployment, notifications, remote commands or real laboratory data in the prototype.
