# UI Third-Party Dependency & Notices Register

This document records all approved third-party dependencies used by the Cordon Hive WinUI 3 client and shared UI layers, aligned with `UI_DEPENDENCY_REVIEW.md` and `UI_MODERNISATION_ROADMAP.md` (Phase U0).

## 1. Approved UI & Client Dependencies

All package versions are centrally pinned in `Directory.Packages.props`.

| Package / Asset | Pinned Version | License | Projects Using It | Purpose |
| --- | --- | --- | --- | --- |
| `Microsoft.WindowsAppSDK` | `1.8.260921001` | MIT | `Cordon.UI`, `Hive.App` | Native WinUI 3 controls, `NavigationView`, `AppWindow`, Fluent XAML resources, high-contrast theming |
| `Microsoft.Windows.SDK.BuildTools` | `10.0.26100.4654` | MIT | `Cordon.UI`, `Hive.App` | Windows 11 SDK WinRT metadata & XAML compiler build tooling |
| `CommunityToolkit.Mvvm` | `8.4.2` | MIT | `Hive.App` | Source-generated `[ObservableProperty]` and `[RelayCommand]` MVVM infrastructure |
| `Microsoft.AspNetCore.SignalR.Client` | `10.0.15` | MIT | `Hive.App` | Real-time SignalR `/hubs/state` push subscription with HTTP polling fallback |
| `System.Security.Cryptography.ProtectedData` | `9.0.0` | MIT | `Hive.App`, `Cordon.Shared.Windows` | DPAPI per-user encryption for cached offline notifications and settings |

## 2. Architectural Decision: Owned WinUI 3 Component Library (`src/Cordon.UI`)

Per `UI_DEPENDENCY_REVIEW.md`, candidate third-party UI packages (`WinUI.TableView`, `LiveCharts2` + `SkiaSharp`, `DevWinUI`) carried WinAppSDK 1.8 native ABI compatibility or offline package provisioning risks. Instead, Cordon Hive implements all design-system primitives and controls natively inside `src/Cordon.UI` and pure geometry helpers inside `src/Cordon.Shared.Windows`:

- `src/Cordon.UI/Themes/HiveTheme.xaml`: Dark, Light, and High Contrast theme dictionaries (`ThemeDictionaries`), status brush tokens, corner radii, spacing, row density, and card styles.
- `src/Cordon.UI/Controls/`: `PageHeader`, `MetricCard`, `StatusIndicator`, `ResourceSparkChart`, `EmptyStatePanel`, `SkeletonPlaceholder`, `SettingsCardControl`, `CompactResourceBar`, and `UiTone`.
- `src/Cordon.Shared.Windows/TelemetryChartGeometry.cs`: Zero-allocation, gap-preserving SVG/polyline chart geometry and accessible screen-reader summary builder (never bridges offline telemetry nulls).

This yields:
1. **Zero external native binary bloat** (no `SkiaSharp` native DLLs or third-party XAML control assemblies).
2. **Full offline build & air-gapped lab parity** using standard NuGet packages already cached for .NET 10 / WinAppSDK 1.8.
3. **Strict Segoe Fluent Icons / Segoe UI Variable typography** shipped natively by Windows 11 with zero external web font or CDN calls.

## 3. Server & Agent Isolation Boundary

- **Zero UI leakage**: `Hive.Server` (`src/Hive.Server/Hive.Server.csproj`), `Hive.Domain`, `Hive.Contracts`, `Hive.Notifications`, and the Rust Windows agent (`agent-rust/cordon-agent/Cargo.toml`) reference zero WinUI or client UI packages.
- **Unelevated client execution**: `Hive.App` manifests as `asInvoker`, connects exclusively over authenticated HTTPS + SignalR to `Hive.Server` and local named-pipe IPC to `cordon-agent`, and never embeds database credentials.
