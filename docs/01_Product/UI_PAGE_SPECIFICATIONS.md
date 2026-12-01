# Page specifications

Proposed layout and behaviours; [existing UX](UX_SPECIFICATION.md), [expansion requirements](LABORATORY_EXPANSION.md), [roadmap](../03_Implementation/ROADMAP.md) and server contracts prevail. Progress report at reviewed baseline reports P1–P7/P9/E1–E6/E11–E13 code and CI complete; P7 live acceptance outstanding. E7–E10/E14 and Rust work are not assumed implemented. E8–E10/E14 UI remains prototype-only until capability/API gates pass.

| Route | Layout and key interactions | Scope / component |
|---|---|---|
| Overview | Fleet total, online/stale/offline, protected workloads, compliance, support and storage warnings; site/group filter; click metric to filtered table; action queue; resource trend if history available | FR01–07/15–26; cards/charts; examiner sees local asset only |
| Workstations | All scoped enrolled agents including offline; compact sortable CPU/RAM/GPU/storage capacity bars, identity and last seen; contextual RDP/Wake; row opens dedicated detail, refresh preserves state | FR02/03/08/18; TableView, paging; [admin specification](ADMIN_WORKSTATION_UI.md) |
| Workstation detail | Persistent asset/user/connectivity/protection header; Performance, Break glass credentials, Software, Running programs, Support tickets, Notifications; preserve hardware, Windows, health, power, operations, benchmarks, assignment and audit as permitted subsections/additional tabs | FR02/03/15–20/26; LiveCharts2, TableView; [admin specification](ADMIN_WORKSTATION_UI.md); capability-gated |
| Users | Search authorised local Hive identities; assignment/current-session distinction; no raw SID input as normal workflow; show SID only when permitted/needed | FR01/02/07; lookup adapter subject to existing API support |
| Resources | Local CPU/RAM/GPU/disk cards, volume capacity, permitted processes and freshness; own protection state | FR03/06; charts and table |
| Software | Inventory/compliance register: detected vs approved version, exceptions, validation reference, scope and last checked; no unknown-as-compliant | FR04/05/14; TableView |
| Software Centre | Search cards/categories; app detail, eligible current/historical versions, release notes, evidence reference, install/request/defer, history | E7/FR24; cards; separate approval/execution |
| Deployments | Stages draft/approved/staged/deferred/installing/verified/failed/unknown; preview targets, approval, progress, audit; cancellation only where allowed | FR05/06; TableView/dialog |
| Updates | Own applicable updates, deferral, download, verification, reboot pending; component lifecycle/rings for eligible admins | FR19; progress/SettingsCard |
| Operations | Confirmed vs inferred workload list, progress/ETA only where credible, protection reason and completion/failure/stall | E9/FR26; cards/table; no evidence content |
| Assets | Search inventory, assignment, equipment condition, warranty, lifecycle and QR; reconciliation queue, details/history | E4/FR21; TableView |
| Laboratory | Site/building/floor/room selector, pan/zoom, markers with connectivity/resources/protection/health; detail pane and accessible list; edit mode, snapping, placements/revisions | E6/FR22; existing native canvas |
| Support | Scoped queue with status/severity, ticket inspector/timeline, guided fault/equipment/software request, diagnostics preview/redaction, offline drafts | E5/FR23; TableView and native forms |
| Quality | Validation register, version/module/configuration approval, expiry/review, as-of report, exceptions | E8/FR25; TableView |
| Network USB | Permitted dongles, host health/location, current holder, lease status/expiry, claim/release; admin policy and audited emergency actions | E14/FR30; TableView/cards; no evidence storage |
| Notifications | Inbox/action-required filter; delivery/read/ack/completion distinct, compose/target preview and delivery counts | FR07/13; native flyouts/list |
| Audit | Scoped timestamp/actor/target/outcome filters, correlation and before/after inspector, authorised export | FR11; TableView |
| Settings | System/light/dark, density, reduced motion, connection status; role-gated policy, signing, retention, thresholds | Toolkit settings components |

## Telemetry detail
Charts display sampled-at time, interval, units and range; no invented interpolation through gaps. CPU/GPU percent, RAM used/total, disk throughput/activity and capacity are distinct. Historical queries only where retained data supports them. For process list never show command lines, windows, case names or paths. Show last-known values with age explicitly or unknown; never zero-fill offline. Use separate chart panels and keyboard-readable summaries.

## Floor plan
Keep existing normalised positions, approved PNG/JPEG backgrounds, layout revision conflict handling and accessible list. View-only by default; edit requires permission, explicit Save/Cancel, conflict refresh and audited revert as a new revision. USB/operations overlays only once E14/E9 available. No external map provider, no real lab plan in fixtures.

