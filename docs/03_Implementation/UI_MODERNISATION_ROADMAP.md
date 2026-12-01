# Native UI modernisation workstream

Proposed U0–U7 parallel workstream, not a replacement or renumbering of P/E/R phases. No production rollout until P7 live acceptance and relevant feature gates. Preserve LAN-only initial deployment, P8 Tailscale deferred, central PostgreSQL/LocalJwt/mTLS and Rust agent migration limited to endpoint service.

| Stage | Deliverable | Exit |
|---|---|---|
| U0 | Review package versions, licenses, actual XAML and viewmodels; native Windows spike of five resources | Reviewed dependency matrix; restore/build; sample TableView, charts, theme and accessibility |
| U1 | Theme dictionaries, Cordon.UI components and synthetic gallery; migration-safe shell | Light/dark/high contrast, keyboard, scaling, no changes to authority |
| U2 | Overview, compact all-enrolled workstation table, contextual RDP/Wake, tabbed machine detail shell, Performance and existing credential/process/power/hardware sections; local resources | Nullable freshness and chart performance; stable table state, role gates, preserve existing actions; [admin spec](../01_Product/ADMIN_WORKSTATION_UI.md) |
| U3 | Assets, Support (including machine-scoped ticket tab), Laboratory viewing/editing, users/assignment | Existing forms and workflows preserved; conflict/offline handling |
| U4 | Machine Software tab with controlled Force update, device-scoped notification composer/history, software inventory, deployments, notifications, updates; E7 Software Centre as contracts become available | Existing validation and workload guards, widget regressions tested |
| U5 | Quality, Operations, benchmarks and Network USB | E8/E9/E10/E14 individually gated; no fake enabled actions |
| U6 | Governance/settings/audit, usability, accessibility and performance | [UI acceptance criteria](../04_Operations/UI_ACCEPTANCE_CRITERIA.md); scoped exports, local CI |
| U7 | Pilot and deployment validation | P7 and applicable gates, IT/security/quality/operations approval, rollback |

Do vertical slices: preserve viewmodels/services and existing routes, replace visual layout first, then bounded new API features under separate contracts. Existing current pages must remain usable during migration. No live dependencies on prototype, no web runtime, no new UI for Rust parity beyond compatibility tests. Feature flags and server capability checks control availability.

Proposed project layout: src/Cordon.UI (Themes, Components, Behaviours, Icons, Converters); optional src/Cordon.UI.Gallery (synthetic fixtures); Hive.App Views/ViewModels/Services retain domain orchestration. Prefer local source ownership where justified; do not make CLI/registry tooling an MVP requirement. Validate shared library packaging before cross-suite adoption.

Use existing local Windows CI scripts and review process; no hosted CI requirement. Each slice includes tests, accessibility checks, package/SBOM updates and rollback notes. No exact date or performance improvement promised.

