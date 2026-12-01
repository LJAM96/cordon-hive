# UI component registry

Proposed mapping; exact control APIs and package versions must be validated in a Windows compatibility spike. All runtime dependencies are confined to desktop UI or a shared UI project; no server/agent UI dependencies.

| Library | Intended use | Adoption |
|---|---|---|
| [DevWinUI](https://github.com/ghost1372/DevWinUI) | Selected cards, styles, reusable information controls and animations | Choose compatible reviewed version or selectively port source; avoid blanket styles |
| [Windows Community Toolkit](https://github.com/CommunityToolkit/Windows) | SettingsCard, SettingsExpander, behaviours, layouts | Target individual WinUI packages; retain existing CommunityToolkit.Mvvm |
| [WinUI Gallery](https://github.com/microsoft/WinUI-Gallery) | NavigationView, title bar, dialogs, search, flyout, accessibility patterns | Reference samples; no runtime Gallery dependency |
| [WinUI.TableView](https://github.com/w-ahmad/WinUI.TableView) | Workstation, asset, audit, software, process and ticket tables | Evaluate native virtualization and sort/filter APIs; server-side paging/scoping where needed |
| [LiveCharts2](https://github.com/Live-Charts/LiveCharts2) | Time series, capacity, availability and benchmark graphs | Evaluate WinUI package, rendering dependencies, memory and CPU cost |

| Component | Proposed implementation/contract |
|---|---|
| PageHeader / SearchToolbar | Native XAML header, AutoSuggestBox, CommandBar; search within capability scope |
| MetricCard | DevWinUI candidate or owned XAML template; label, nullable value, freshness, accessible text, optional navigation |
| StatusIndicator | Owned template, semantic theme resources, label + icon; separate connectivity/protection/compliance enums |
| ResourceChart | LiveCharts2 adapter; nullable time series, gaps for absent samples, units, text/table alternative, bounded point count |
| DataTable | TableView wrapper or view-specific styles; stable IDs, selection, column preferences, filters, explicit data scope |
| CompactResourceCell | Nullable percentage, progress bar, unit/adapter/volume, freshness and accessible text; no offline zero-fill |
| WorkstationActionCell | RDP/Wake/recheck according to connectivity and capability; disabled reason; no row selection side effect |
| WorkstationDetailTabs | Native TabView candidate or equivalent non-closeable in-page tabs; stable header, back restores table, subscriptions disposed; [spec](ADMIN_WORKSTATION_UI.md) |
| DetailPane | Native SplitView or adaptive navigation; no duplicate action state |
| SettingsSection | Toolkit SettingsCard/SettingsExpander; command availability and error state |
| EmptyState / ConnectivityBanner | Native InfoBar and owned skeleton/empty/error templates |
| Confirmation / Progress | Native ContentDialog, ProgressBar, InfoBar; target preview, reason, outcome |
| Notification widget | Existing Cordon Alert-derived WinUI implementation; native tray fallback, accessible unresolved count |
| FloorPlanCanvas | Preserve native existing floor-plan control; keyboard list equivalent and separate edit mode |

Shared UI must not own privileged commands, security decisions, telemetry acquisition, credential data, database connections or background subscriptions with uncontrolled lifetime. Gallery contains synthetic scenarios only, including stale/offline/unknown, blocked permissions, loading, empty and high contrast.

