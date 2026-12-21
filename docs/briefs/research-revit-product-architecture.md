# Research: Revit automation product architecture for Beamforge whole product

Date: 21 Dec 2026. Question: how to link the whole product we made with n8n and other stuff more efficiently, best way. Context: Beamforge Revit 2024 pyRevit panel, legacy light UI, typed JSON plans never code, 6-agent planning, serial Revit build, BF_ID tagged elements, local SQLite, one .exe installer, MIT, free providers only. n8n only after model creation succeeds.

## Verdict in one line

Keep three layers with one narrow door each: n8n and AI agents talk only to Beamforge backend API, backend owns SQLite jobs/approvals/state and queues serial work, Revit side is a thin executor raised through ExternalEvent that applies typed JSON in transactions and reads back BF_ID. No layer skips a door. That is the efficient linkage.

```
User / office
   |
   +-- Beamforge panel in Revit (pyRevit now, C# add-in later if needed)
   +-- n8n (optional, self-hosted, after model proof)
   +-- AI providers free voting (Gemini/Groq/Cloudflare)
            |
            v  HTTPS/localhost HTTP, job id + callback, idempotency key
   Beamforge backend (ASP.NET Core, localhost, token)
   - intake, file/page assignment, extraction, planning, validator
   - SQLite: jobs, runs, approvals, BF_ID map, guide, DLQ
   - queue: one Revit job at a time
            |
            v  named pipe or localhost HTTP + per-start token
   Revit executor (in-process)
   - ExternalEvent handler, transaction per phase
   - deterministic builder, BF_ID write + read-back
   - DocumentChanged sync out, never writes in handler
            |
            v
   Revit model
```

## 1. Revit API single thread, ExternalEvent is the door

- Revit API only works in valid API context on Revit main thread: external command Execute, event handler, ExternalEvent handler. Background threads, timers, modeless UI, HTTP handlers must not touch Document.
- ExternalEvent.Create(handler), Raise() from any thread, Revit calls IExternalEventHandler.Execute(UIApplication) at idle cycle. Create handler/event once at startup on main thread.
- Idling event is older polling, no frequency control, abuse slows Revit. Use ExternalEvent, not Idling, except one-off.
- Design: one queued dispatcher. Backend/n8n/UI enqueue typed job, dispatcher raises ExternalEvent, handler dequeues one job, opens transaction per phase, applies, reads back, posts result. Never spin-wait, never single handler slot overwritten by concurrent request.
- Failure handling: SetFailureHandlingOptions with preprocessor, modal warning in loop hangs Revit and headless jobs. Suppress known warnings, log, revision cloud unknowns.
- Transaction names meaningful, they appear in undo list and DocumentChanged args. Use Beamforge phase names.

## 2. pyRevit Routes vs own bridge vs named pipe

| Option | Pros | Cons | Beamforge use |
|---|---|---|---|
| pyRevit Routes HTTP 48884 | Flask-like, callbackUrl for long work, already in pyRevit, quick | Draft/subject to change, no authentication, binds network interfaces unless host set, port increments per Revit instance 48884, 48885 | Dev/read-only only, localhost + own token in every handler, never code execution endpoint |
| Own add-in HttpListener + ExternalEvent queue | Auth from day one, control queue, per-start token, connection file | More code, port/firewall handling | Good if HTTP needed for n8n/backend |
| Windows named pipe, current-user ACL | No TCP port, no firewall prompt, Windows ACL is auth, reject remote clients, first-instance guarantee | Windows only, n8n cannot call pipe directly, needs backend mediator | Best backend-to-Revit door on same machine |
| SQLite/file queue polled by executor | Simple, durable, survives crash | Poll latency, locking care | Fallback/audit, not primary |

Recommendation: backend HTTP API is public door for n8n/UI/agents. Backend to Revit executor via named pipe with current-user ACL + per-start random token in user-only file, pipe name includes user SID/process nonce. If pyRevit Python makes named pipe hard, localhost HTTP with token header, bind 127.0.0.1 only, is acceptable v1. Never expose Routes to LAN/internet, never arbitrary code endpoint. Typed JSON operations only, allowlist.

Multi-instance: discover Revit instances via connection file per process: pid, Revit version, document path hash, pipe/port, token file path, heartbeat. Backend picks instance matching user-selected document, refuses ambiguous.

## 3. pyRevit now vs C# add-in later vs Dynamo Player

|  | Dynamo Player | pyRevit | C# add-in |
|---|---|---|---|
| First version | Fastest | Fast | Slowest |
| UI | Player inputs only | Forms, legacy panel possible | Full WPF/WebView, dockable panel |
| Reacts to changes | No | Hooks some | Events, updaters, DocumentChanged clean |
| Distribution | Graph + packages every machine | pyRevit install every machine, scripts visible/editable | Installer, versioned, compiled |
| Revit upgrade | Packages/Python engine break | Wait pyRevit release, .NET 8 lag example Feb 2025 | Own build per version |
| Tests | No | Rare | Yes |
| Large model | Overhead grows | Good most tasks | Best control collectors/transactions |

Beamforge decision: stay pyRevit for Revit 2024 proof, panel already legacy light, IronPython compile proof exists. Dynamo .dyn per floor is output artefact for user, not core engine. Move executor core to C# add-in when: daily office use, multiple Revit versions, auto-update/licensing, DocumentChanged sync reliability, performance on large models. Keep planning/backend language-independent so executor swap does not rewrite product.

Version matrix if C#: Revit 2021-2024 net48, 2025-2026 net8.0-windows, 2027 net10.0-windows. One codebase, configuration per Revit year, conditional symbols, separate DLL + .addin manifest per version. Installer places correct build per detected Revit.

## 4. Local backend: ASP.NET Core vs FastAPI

Beamforge already ASP.NET Core in-memory/SQLite proof. Keep it.

- ASP.NET Core minimal API, self-contained win-x64 publish, single-file optional, no runtime install needed, ~70-100 MB. Runs as per-user background process started by panel/installer, not Windows Service needing admin. Health endpoint, version endpoint, graceful shutdown.
- FastAPI/Python: faster AI/PDF ecosystem, but packaging Python runtime, antivirus false positives, two languages in product, IronPython in Revit is not CPython. Use Python only as optional extraction worker if library needs it, behind backend job API.
- Backend binds 127.0.0.1, random/free port written to connection file, bearer token per install/start. n8n on same machine calls localhost. n8n on office server calls through authenticated reverse proxy/VPN only, never raw localhost port forwarded.
- Long jobs: POST returns 202 + job id immediately. Poll GET job, or callback webhook to n8n resume URL. Never hold HTTP request during Revit build.
- API contract versioned: /v1/jobs, /v1/runs/{id}, /v1/approvals, /v1/elements/export, /v1/health. Typed JSON schema, schema version in every plan, validator rejects unknown fields/operations.

## 5. SQLite job store, state truth

SQLite is correct for single-machine product. No Redis/Postgres.

- WAL mode, busy_timeout 5000, synchronous NORMAL (FULL if approval record must survive power loss), foreign_keys ON, local disk only, never network share/OneDrive folder for live DB.
- One writer at a time is feature: serial Revit queue matches. Short write transactions, BEGIN IMMEDIATE for claim.
- Jobs table: id, idempotency_key unique, type, payload_json, status queued/running/waiting_approval/done/failed/dead, attempts, lease_owner, lease_expires_at, run_id, created/updated. Claim with single UPDATE ... RETURNING, lease expiry requeues crashed worker, attempts counted at claim.
- Runs/approvals/elements/guide tables same DB, enqueue job in same transaction as state change, no dual-write/outbox problem.
- BF_ID map: bf_id primary, run_id, category, type_name, mark, revit_unique_id, revit_element_id cache, level, grid_ref, planned_json hash, verified_at, status. ElementId cache only, UniqueId for external storage, BF_ID is product identity across rebuilds/documents.
- Backups: SQLite backup API/VACUUM INTO on run complete, keep last N, export JSON/CSV for n8n/QTO. Migrations versioned, tested upgrade from previous release.

## 6. BF_ID tracking, identity rules

- BF_ID: stable GUID or deterministic hash of project + category + grid/room + type + occurrence, stored as shared/project parameter on element, plus BF_FilterGroup, Mark. Deterministic helps second-run-new-0, GUID helps rename/move. Use deterministic plan key + GUID instance id both.
- ElementId: unique only in document, may change worksharing sync. UniqueId: stable across sync/upgrade, retrieve via doc.GetElement(uniqueId), still not across unrelated documents. Neither replaces BF_ID.
- Read-back verification: after transaction commit, collector query by BF_ID parameter, count verifiedPlacedCount, disconnected check, duplicate BF_ID check. Planned count never mixed with verified.
- ExtensibleStorage: possible for hidden schema data, but parameter is visible, schedulable, filterable, survives export better. Use parameters for BF_ID/filter/mark, ExtensibleStorage only for bulky private metadata if needed, schema GUID versioned.
- Copy/mirror warning: user copy creates duplicate BF_ID. Validator/DocumentChanged sync flags duplicates, repair assigns new BF_ID only with user approval.

## 7. DocumentChanged sync, Revit to Beamforge/n8n

- Application.DocumentChanged raised after transaction commit/undo/redo, read-only handler, GetAddedElementIds/GetModifiedElementIds/GetDeletedElementIds with ElementFilter overloads.
- Handler must be fast: capture ids + transaction names, enqueue sync job, return. No model writes in handler, no HTTP call blocking Revit, debounce bursts.
- Deleted elements: only ids available, properties gone. Backend resolves id to BF_ID from map, marks deleted/orphan, revision cloud/RFI if planned element deleted.
- Undo/redo also fire DocumentChanged, sync must handle operation type, not assume forward edit.
- IUpdater/DMU only if reaction must modify model in same transaction. Beamforge default no updater, avoids slowing every user edit and surprise changes. User edit syncs out, planner proposes fix, approval gate, executor applies.
- Sync out to n8n: backend webhook event run.updated/element.deleted/approval.needed with idempotency key, n8n dedupes. Never Revit handler directly to n8n.

## 8. Headless Revit: local unattended vs APS Design Automation

Local desktop Revit has no headless/server mode, full UI app, licence for interactive use, running as service for others is licensing risk and unreliable modal dialogs. Local unattended on user's own licensed machine, user present/approval, is Beamforge model.

APS Automation API: headless Revit in Autodesk cloud, DB API only, no UI/ActiveView/ActiveDocument, IExternalDBApplication + DesignAutomationReadyEvent, AppBundle + Activity + WorkItem, inputs/outputs via signed URLs, heartbeat output at least every minute, Revit workitem default max 10800 sec, payload 64 KB, app bundle limits.
Pricing Dec 2025 model: free tier monthly caps, Revit Automation 300 processing minutes free/month in current Autodesk page, paid 1 token/$3 per 12 processing minutes, Flex minimum purchase, tokens expire 1 year. Verify at purchase, pricing changed recently.

Use APS later for: batch validation, QTO/schedule extraction, sheet PDF export, family generation, many-model processing, no local Revit needed. Do not use APS for main interactive build: user approval overlay, sample study, screenshots, revision cloud review, office families/templates, upload of client model privacy/cost, DB-only limits. Architecture split core builder logic UI-free so same typed plan executor can run desktop and APS AppBundle later. Porting is re-architecture if UI coupled, keep executor headless-clean now.

## 9. n8n linkage, efficient shape

From research-n8n.md, applied to whole product:

- n8n optional external layer, self-hosted Docker, pinned version, Beamforge works without it. MIT product, n8n fair-code Sustainable Use, do not bundle editor/installer, commercial agreement if sold inside.
- n8n calls backend API only: create job, wait approval, fetch export, post report. Setup node holds backend URL + token credential, never Revit port 48884 directly.
- Human gate Wait + POST resume, signed URL secret, auth, Ignore Bots, timeout = not approved fail closed. Approval recorded in SQLite with who/when.
- Idempotency key every webhook/job: run id + stage + payload hash. Static data cache only, SQLite truth.
- Error Trigger workflow + DLQ + throttled alert + guide log.
- Parallel in n8n: research, classification, reports. Serial at backend queue: one Revit writer.
- First slice after proof: post-model validation/QTO/aluminium report, approval gate, error workflow. Then research/classification RAG with confidence gate.

## 10. Installer, auto-update, licensing

- One .exe installer goal: Inno Setup per-user install, no admin, installs panel extension/addin manifests for detected Revit versions, backend self-contained exe, SQLite template, families/templates, shortcuts, uninstaller. Bundle/App Store later.
- Velopack: MIT installer+updater, per-user, delta updates, GitHub Releases/static HTTPS feed, good for backend/app shell. Revit add-in files locked while Revit running, update applies on restart, never swap DLL mid-session. Inno + own version check simpler v1, Velopack when monthly releases.
- Code signing: sign installer, backend exe, DLLs, uninstaller, RFC3161 timestamp SHA-256. Unsigned = SmartScreen warning, office IT blocks. Certificate key hardware/cloud HSM since 2023, budget for it before public release.
- Auto-update v1: check version endpoint/GitHub release, notify, download signed installer, verify hash/signature, user confirms, close Revit prompt. Minimum supported version + kill-switch feature flag in backend config.
- Licensing: Beamforge MIT code, no licence server needed for open core. Paid value later: support, office templates/families, hosted n8n setup, APS credits, training. Do not add DRM to MIT build. Third-party licences file: pyRevit, n8n not bundled, AI provider terms, Autodesk API/Revit licence is user's.
- Repo hygiene: Git LFS large samples, no client models/secrets in repo/installer, sample families licence checked, secret scan release gate.

## 11. Recommended linkage, phases

Phase now, model proof:
Panel -> backend localhost -> SQLite queue -> ExternalEvent executor -> BF_ID read-back. Agents plan typed JSON parallel, validator gate, serial build. No n8n, no APS, no Routes exposure.

Phase after proof, office automation:
Add n8n Docker optional, backend API token credential in n8n, three workflows report/gate/error. DocumentChanged sync to backend, backend webhook to n8n.

Phase product hardening:
C# executor/add-in multi-version if needed, signed Inno/Velopack installer, auto-update check, crash log bundle export, APS batch jobs for validation/QTO/export only.

## 12. Anti-patterns, never

- LLM/n8n generating Python/C# code executed in Revit. Typed JSON allowlist only.
- n8n/agent direct to pyRevit Routes, unauthenticated localhost assumed safe, LAN exposure.
- Parallel Revit writes, multiple writers, transaction per element slow or one giant transaction unrecoverable. Transaction per phase with checkpoint.
- ElementId as permanent identity, planned count as verified, static data as truth, auto-approve timeout.
- Bundling n8n/Revit/sample client data in MIT installer.
- Headless local Revit as service for other users without Autodesk licence advice.

## Sources

- pyRevit Routes docs: https://docs.pyrevitlabs.io/dev/teams/routes/
- pyRevit agent runtime named pipe design: https://docs.pyrevitlabs.io/dev/agent-runtime/
- Autodesk External Events guide: https://help.autodesk.com/cloudhelp/2014/CHT/Revit/files/GUID-0A0D656E-5C44-49E8-A891-6C29F88E35C0.htm
- Revit API primer ExternalEvent: https://revitbootcamp.com/reference/revit-api-primer/
- APS Automation overview: https://aps.autodesk.com/en/docs/design-automation/v3
- APS restrictions: https://aps.autodesk.com/en/docs/design-automation/v3/developers_guide/restrictions
- APS rate limits: https://aps.autodesk.com/en/docs/design-automation/v3/developers_guide/rate-limits/da-rate-limits
- APS pricing/business model: https://aps.autodesk.com/blog/aps-business-model-evolution
- Autodesk APS product details pricing: https://www.autodesk.com/products/autodesk-platform-services/product-details
- Dynamo vs pyRevit vs C# add-in: https://www.consedge.com/blog/dynamo-vs-pyrevit-vs-csharp-revit-add-in
- Plugin vs Dynamo/pyRevit: https://chudovo.com/dynamo-pyrevit-or-a-custom-revit-plugin-when-to-switch/
- DocumentChanged Autodesk help: https://help.autodesk.com/view/RVT/2025/ENU?guid=Revit_API_Revit_API_Developers_Guide_Advanced_Topics_Events_Database_Events_DocumentChanged_event_html
- Element UniqueId Autodesk: https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/f9a9cb77-6913-6d41-ecf5-4398a24e8ff8.htm
- SQLite WAL production: https://blog.codercops.com/blog/sqlite-wal-mode-explained-production-settings-2026
- SQLite job queue: https://pickles.news/posts/sqlite-queue-no-redis/
- Named pipes Microsoft Learn: https://learn.microsoft.com/en-us/aspnet/core/grpc/interprocess-namedpipes?view=aspnetcore-8.0
- Velopack vs Inno/auto-update: https://licenseseat.com/python-auto-update
- Windows signing/installer/update: https://www.nabeelbaghoor.com/blog/shipping-windows-desktop-app-code-signing-updates/
- Revit multi-version .NET: https://tbc.aecwithcode.com/blog/2052_multiversion/
- Revit as service licensing: https://jeremytammik.github.io/tbc/a/1145_raas_sheet_bimel.htm
