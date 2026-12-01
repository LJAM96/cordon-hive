# UI interaction flows

All flows are proposed presentations of existing or future authorised contracts; client visibility is not security. The server evaluates capability, site, identity, policy and freshness at action time.

| Flow | Interaction and safety |
|---|---|
| Fleet triage | Default all scoped enrolled agents including offline → compact CPU/RAM/GPU/storage table → click/Enter row opens dedicated tabbed detail; Back and refresh preserve selection/filter/scroll; show stale timestamps and unknown values |
| Assignment | Select permitted asset and identity → preview old/new → save → handle conflict by refreshing; assigned examiner and actual session separate |
| RDP | Online row action or detail header → show approved route and session/protection state → request access/confirmation → native RDP; no credential display unless separately authorised, reasoned and audited break-glass; no public ingress |
| Wake | Offline row action or detail header (or eligible bulk selection) → show subnet/relay and target count → reason/confirm → pending until fresh heartbeat; never equate sent packet with awake; wake-then-RDP only after safety checks |
| Break glass | Authorised custodian opens machine Credentials tab → confirm escrow availability → reason → audited reveal/assisted RDP/rotation as permitted; reveal clears after 60 seconds; no plaintext caches |
| Force update | Machine Software tab → outdated controlled approved release → target/version/validation preview and reason → existing mandatory deployment workflow; offline queues, protected or unknown defers, verify actual installed version; no kill/reboot bypass |
| Machine notification | Notifications tab → resolve assigned user SID → title/message/type → preview recipient and confirm → durable send; track delivery/read/ack/completion separately; unassigned blocks user send |
| Machine support | Support tickets tab → scoped device-linked open/history → ticket timeline and sanitised diagnostics; no cross-device or cross-scope leakage |
| Software request | Catalogue → eligible release → validation/limitations → request/install/defer → status and verification; protected/unknown state blocks execution; no silent reboot |
| Deployment | Draft → scoped target preview → independent approvals where required → staged execution → per-target outcome; no cancel after unsafe point; no forced process termination |
| Support | Select type/device/asset → describe issue → opt-in sanitised diagnostic preview and fields → submit or encrypted offline draft → timeline; exclude case content, secrets and raw logs |
| Floor plan | View → select asset → detail; edit separately with permission, explicit save/revision conflict handling and revert reason |
| USB | Select permitted dongle → confirm target/lease → authorised claim → attach result; release or audited emergency override only per policy; block storage, stale/unknown/protected standard detach |
| Quality | Submit validation → independent approval where required → effective scope and date; historical report retains as-of decision |
| Notification | Single widget click opens compact flyout; double click main centre; read/ack/complete remain separate; no focus theft; unresolved count persists; standard tray equivalent |
| Protection | Local state, reason and explicit release; deadline never silently clears; disable disruptive commands with visible reason; server/broker independently enforce |
| Offline | Preserve permitted local/cached read views, pending notifications/drafts; mark source/freshness; no new privileged operation; reconnect idempotently and show rejected/queued outcomes |

Global search is scoped and must not leak excluded users/assets in suggestions. Table exports are explicit, scoped, audited where required, and never hidden-field dumps. Bulk actions require a server-resolved target preview, explicit confirmation and individual outcomes. UI never directly accesses PostgreSQL. SignalR hints trigger bounded coalesced authoritative API refresh; no client-side peer authority. Authentication expiry, permission change and reconnect clear or revalidate sensitive cached views. Never put credential reveal into generic history or toast.

