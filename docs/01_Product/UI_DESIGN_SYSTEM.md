# Cordon Hive native UI design system

Status: proposed UI modernisation; reviewed baseline main e21c0ab2f10cbaadd7edc37ece7221e843b77931. Not a runtime implementation or release approval. Read [existing UX specification](UX_SPECIFICATION.md) and [requirements](PRODUCT_REQUIREMENTS.md) as authoritative for safety and scope.

## Direction
One unelevated C# WinUI 3 application with capability-driven supervisor and examiner views. Retain NavigationView, native title bar, Mica with solid fallback, Segoe UI Variable, keyboard access, system theme and high contrast. No WebView dashboard. Take shadcn's reusable source/component approach, not its web runtime. Use restrained Fluent styling, information density similar to Task Manager, and a proposed Hive amber accent. Use system accent/high contrast resources where required; never override accessibility colours.

| Token | Proposed dark value |
|---|---|
| Canvas | #16181C |
| Navigation | #1B1E23 |
| Surface | #21242A |
| Border | #34383F |
| Accent | #E8B86C |
| Primary text | #F0F1F4 |
| Secondary text | #A6ADB8 |
| Healthy | #70CBA1 |
| Warning | #F1C477 |
| Critical | #F28D8D |

Light palette candidates: canvas #F5F5F7, surface #FFFFFF, border #D7D9DE, primary #202124, secondary #555B65, accent #80500C, healthy #176B43, warning #80500C, critical #A32626. Validate contrast on actual backgrounds, including selected and disabled states. No status conveyed solely by colour. Use icon, text and timestamp.

Spacing in effective pixels: 4, 8, 12, 16, 24, 32; 8 card radius, 6 control radius, 40 standard table row, 32 compact optional; 218 expanded navigation width; adapt at narrow sizes. Use 28 page title, 20 section heading, 14 body, 12 caption as initial targets; honour text scaling. Preserve visible focus and reduced motion. Use local bundled Fluent icon assets only where license reviewed; prefer native symbols.

## Layout
Title bar: Hive identity, authorised site selector, search, connection/freshness indicator, notification count and account. Navigation groups: Workspace (Overview, Workstations, Operations, Laboratory); Management (Assets, Software, Software Centre, Deployments, Network USB, Support); Governance (Quality, Audit, Settings). Users and Updates retain capability-gated destinations via management/settings and local examiner navigation. Hide unavailable capabilities; no disabled future features presented as real operations. At narrower widths collapse navigation and move detail panes to a separate route; no nested scrolling around virtualised tables.

Examiner: My overview, Resources, Software Centre (existing Software until E7), Updates, My requests, Notifications, permitted Laboratory and Settings. Show protection and actionable items prominently. No global fleet metrics outside scope.

## Administrator workstation workspace

Workstations is the primary operational fleet page for administrators. Use a compact sortable resource table with contextual RDP/Wake, then a dedicated machine detail route with persistent identity/protection header and Performance, Break glass credentials, Software, Running programs, Support tickets and Notifications tabs. See [administrator workstation management](ADMIN_WORKSTATION_UI.md) for column semantics, action guards and accessibility. Existing role/capability gates remain in force.

## Reusable ownership
Start a proposed Cordon.UI library and optional synthetic Cordon.UI.Gallery in this repository; no independent publishing commitment. Theme dictionaries for colours, typography, spacing and controls. Components stay independent of Hive API/domain: pass immutable UI models and commands. Hive-specific pages, capability decisions and protected-workload rules remain in Hive.App/server. Do not fork toolkit controls unnecessarily; copy only reviewed sources with license notices. [Component registry](UI_COMPONENT_REGISTRY.md) describes ownership. [Prototype](../06_Design/hive-ui-prototype.html) is a static browser design aid, never an application dependency.

