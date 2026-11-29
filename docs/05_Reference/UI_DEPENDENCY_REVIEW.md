# UI dependency review and adoption gates

Status: candidate assessment, not approved dependency manifest. Baseline Hive.App targets net10.0-windows10.0.26100.0, x64, min OS 10.0.19041.0, self-contained unpackaged Windows App SDK; Directory.Packages.props pins Microsoft.WindowsAppSDK 1.8.260921001 and CommunityToolkit.Mvvm 8.4.2. Recheck latest main before implementation.

| Candidate | Source | Review |
|---|---|---|
| DevWinUI | https://github.com/ghost1372/DevWinUI | MIT repository claim; inspect exact version and copied files, dependency graph and WinUI SDK requirements. Prior review flagged latest package's WinUI 2.x requirement against current 1.8 baseline; reverify exact NuGet metadata rather than assume compatibility. |
| Community Toolkit | https://github.com/CommunityToolkit/Windows | Review selected WinUI packages and MIT notices, not umbrella installation; check MVVM coexistence. |
| WinUI Gallery | https://github.com/microsoft/WinUI-Gallery | Review sample source license and assets separately; copy only selected patterns and preserve notices. Not a runtime dependency. |
| WinUI.TableView | https://github.com/w-ahmad/WinUI.TableView | Verify license, supported Windows App SDK/TFMs, virtualization, keyboard/UIA and large collection behaviour. |
| LiveCharts2 | https://github.com/Live-Charts/LiveCharts2 | Verify exact WinUI package and core license, optional paid features, Skia/native dependencies and offline packaging. |

## Required U0 evidence
Select exact stable compatible versions using upstream NuGet dependency metadata and source tags. Pin centrally only after restore/build/test. Evaluate DevWinUI earlier compatible release or selectively own reviewed source before SDK upgrade. Any upgrade is separate decision with OS/runtime/installer regression and rollback. No Native AOT assumption for UI; Rust agent remains separate.

Record direct/transitive licenses, copyright/NOTICE and attribution, native runtime binaries, fonts/icons/sample assets, source provenance, redistribution/commercial constraints, vulnerability scan, SBOM and package hashes. Avoid unnecessary paid/proprietary add-ons and external CDN/telemetry/cloud dependencies. Keep packages and approved assets in offline provisioning; verify clean Windows build and installation without internet. Verify no UI dependency introduced into server, agent, broker or protocol projects.

Do not claim legal approval or exact compatibility until reviewed. No package references or lockfiles changed by this design PR.

