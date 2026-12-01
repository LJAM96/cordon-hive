# UI modernisation acceptance criteria

Proposed checklist supplementing [verification plan](VERIFICATION_PLAN.md). Tests below are not executed by this design PR.

| ID | Verification |
|---|---|
| UI01 | Windows App SDK compatibility; clean x64 Release restore/build/package on supported Windows; offline restore/install from approved sources |
| UI02 | Light, dark, system and high contrast; text/status contrast, focus, keyboard, Narrator/UI Automation; no colour-only meaning |
| UI03 | 1366×768 and larger; 100/125/150/200% DPI, mixed monitors, text scaling, navigation collapse and no clipped actions |
| UI04 | Scope/capability negative tests including direct route/API access, role change, expired auth, stale identity; no sensitive cache exposure |
| UI05 | All loading/empty/filtered/error/partial/offline/stale/unknown states; no zero-filled offline telemetry; local vs UTC timestamps |
| UI06 | Table selection stable during updates; scoped sort/filter/page/export; measure 100/1,000/10,000 synthetic records and memory; avoid whole-fleet materialisation |
| UI07 | Chart gaps, units, bounded sample buffers, range changes and unsubscribing on navigation; measure UI responsiveness, idle/active CPU/GPU/RAM and agent overhead against existing baseline; agree budgets before rollout |
| UI08 | Bulk/privileged action target preview, reason, conflicts, protected/unknown lock, permission revocation and backend denial; no optimistic success |
| UI09 | Floor plan keyboard equivalent, zoom, drag/snap, save/cancel, concurrent revision, invalid background and read-only scope |
| UI10 | Support diagnostics preview/redaction, encrypted drafts, reconnect dedup, permission-scoped ticket history |
| UI11 | Notifications across Explorer restart, multi-session, taskbar auto-hide, fullscreen, secure desktop, offline/reconnect; no focus theft; read/ack/complete separate |
| UI12 | E7–E10/E14 flags off without backend approval; no case/evidence content; USB storage excluded, protected detach denied; RDP/WoL/deployment guards unchanged |
| UI13 | Dependency license/notice/SBOM review, signed installer, update/rollback, existing local CI tests, real Windows visual review and lab pilot sign-off |

| UI14 | All scoped enrolled agents remain visible including offline; nullable CPU/RAM/GPU/storage bars, fullest-volume semantics and freshness, distinct stale/unknown, sorting/resizing/filtering, stable Back/refresh/scroll, row action keyboard and no click bubbling |
| UI15 | Online RDP versus offline Wake versus stale recheck; capability/protection checks, reason and confirmation, wake pending until heartbeat; no auto-RDP; custodian-only credential reveal/rotation with 60-second clear and no cache/log leakage |
| UI16 | Dedicated detail tabs preserve header and prior features; per-device software inventory and controlled Force update only for eligible approved release; offline queue/protected defer, signed deployment and verification; no kill/reboot bypass |
| UI17 | Device-scoped process/ticket visibility, sanitised fields and history; assigned user notification audience preview, unassigned handling, offline durable delivery, distinct acknowledgement/completion and scope denial |

Capture screenshots using synthetic lab data only, automated test output and measured baselines in existing validation records. A mockup or screenshot alone does not satisfy an acceptance criterion. Do not mark P7/E/R gates passed on the basis of these documents.

