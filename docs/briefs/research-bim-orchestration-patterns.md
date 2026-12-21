# Research: BIM orchestration patterns for Beamforge

Date: 21 Dec 2026. Question: how do similar BIM automation products connect orchestration, AI and Revit efficiently, and what should Beamforge copy or avoid under a free-only constraint?

Companion file: `research-n8n.md` covers n8n licence, Wait gates, DDC workflow catalog and bridge basics. This file compares the wider field and turns it into one linkage design for the whole Beamforge product.

## Verdict in one line

Every serious product separates three planes: a data plane (structured element database / versioned model objects), a control plane (queue, state store, human gates, notifications), and a Revit plane (one serial writer inside Revit API context). Beamforge should copy that separation exactly: SQLite state + typed JSON plans + single serial builder + n8n only as replaceable control-plane glue. AI never writes Revit directly, and no cloud service is on the critical path.

## 1. How each product actually connects

### 1.1 DataDrivenConstruction cad2data: converter + element database + n8n ETL

- Converters are standalone executables (RvtExporter, IfcExporter, DwgExporter, DgnExporter) invoked by CLI, Python/JS subprocess, GUI, or n8n Execute Command node. Same engine, four front doors.
- Output is an XLSX element database plus geometry (DAE). Every downstream workflow reads that database, never the CAD file: validation against an XLSX rules file, LLM+RAG classification to OmniClass/Uniclass, cost estimation, carbon, quantity takeoff HTML report, batch folder conversion with HTML summary.
- n8n templates share one ETL shape: Setup node (all paths/settings) -> Extract (executeCommand) -> Transform (Code nodes, header-regex field finding) -> Load/report (HTML/XLSX).
- Lesson: the element database is the API. Once elements are rows with category, parameters and quantities, validation, schedules, classification and AI all become cheap table operations that never touch Revit.

### 1.2 pyRevit + Routes: HTTP over a running Revit

- pyRevit Routes is a Flask-like HTTP micro-framework inside a running Revit instance, defined in `startup.py` once per instance, server off by default, default port 48884, next instance 48885.
- Handlers that need `doc`/`uidoc` are queued and executed in Revit API context via one ExternalEvent per server; Revit may coalesce Raise calls, so the queue, not the number of raises, decides how many handlers run. Context-free handlers run outside Revit.
- Long work uses `callbackUrl`: server accepts immediately (204), POSTs the result when done. Errors map to structured responses (missing route, timeout, handler error).
- Warnings in the docs themselves: Routes is DRAFT/subject to change and has no authentication. Default bind can be `0.0.0.0`, meaning anyone on the LAN can reach the open project; set host to 127.0.0.1 and add own token check.
- Lesson: this is the correct bridge shape (HTTP in, queue, ExternalEvent, callback out), but treat it as untrusted transport. Beamforge backend should own auth, queueing and state; Routes, if used at all, is a dumb localhost pipe.

### 1.3 Speckle: versioned object graph + webhooks + Automate CI

- Connectors send selected elements (view/selection/category/workset) to a server as immutable, hash-identified objects with all type+instance parameters; `applicationId` (Revit UniqueId) enables update-in-place on receive. Receive fidelity is asymmetric: round-tripped elements can return as DirectShapes, not editable native families.
- Webhooks fire on project/model/version/comment/issue events; payloads carry IDs and metadata only, consumers fetch full data via GraphQL/REST. Standard consumer pattern: verify signature, return 2xx immediately, process asynchronously in a background job.
- Speckle Automate is CI/CD for models: on every new version, Functions run validation (QA, compliance, clash), delivery (reports, drawings) and communication (Slack/Teams/email/AI APIs). Validation Checks encode a standard once as WHERE/CHECK rules, auto-run on each submission, score pass rate, keep run history.
- Cost catch: Automate on the hosted service is Enterprise-only. Self-hosting the Speckle server is possible but is a microservices stack (API, frontend, preview, webhook service, Postgres, Redis) to operate.
- Lesson: copy the concepts, not the dependency: versioned snapshots, ID-only events, rules-as-data validation with pass-rate history, issue objects tied to element IDs. Do not put a hosted Speckle workspace between Beamforge and Revit.

### 1.4 Autodesk Platform Services Design Automation: cloud Revit workitems

- Headless Revit in Autodesk cloud: package an add-in as an AppBundle, define an Activity (inputs/outputs), submit WorkItems via `POST /workitems`, poll or callback on completion. Quotas: Revit workitem default max 10800 s processing, 64 KB JSON payload, heartbeat required every minute, app bundle up to 5 GB.
- Pricing: free tier includes 300 Revit processing minutes/month; paid is 1 token or $3.00 per 12 processing minutes. High Memory (64 GB), GPU and Priority Pass entered public beta Nov 2026, priced above standard at full release planned early 2027.
- Lesson: this is the reference design for a job queue (submit, heartbeat, timeout, callback, per-app quotas, monthly caps), and Beamforge should copy those mechanics locally. It is not a free-only runtime: 300 min/month is a demo budget, and per-minute billing breaks the free-only rule for office production. Also no interactive user gate inside a workitem; approval must happen before submit or after result.

### 1.5 n8n community Revit/BIM workflows

- Beyond DDC templates, community patterns are: watch an export folder -> parse XLSX -> cost/report -> Slack/Teams/email; scheduled daily reports; IFC change detection (added/modified/deleted) with team notification; model-change webhooks into validation.
- WhatsApp: built-in WhatsApp Business Cloud node needs a Meta Business account, business number and app; free-form messages only inside the 24-hour customer window, templates outside it; Send-and-Wait pauses for approve/decline/form. QR-code linked personal-number nodes risk number bans. A verified community node (Pingwa) messages only yourself/team who joined, free 30 messages/month, Ask waits max 90 s per question, buttons only if you wrote in last 24 h, otherwise reply 1/2.
- Lesson: email and in-panel approval are the free, reliable gate channels. WhatsApp approval is a convenience layer with real constraints (Meta account, templates, 24 h window, or a third-party relay with quotas). Never make WhatsApp the only way to approve a build.

### 1.6 MCP Revit servers: typed tools vs send-code

- Current servers (bimwright/rvt-mcp Apache-2.0, Delures/revit-mcp MIT, KenLP/RevitMCPServer, mcp-servers-for-revit) share one shape: MCP stdio server outside Revit -> local transport (loopback TCP / named pipe / HTTP, token-authenticated in the better ones) -> in-process add-in -> ExternalEvent + named Transaction on the main thread.
- Two tool philosophies: curated typed tools (create_wall, query_elements, batch_execute; schema-validated, dry-run, structured diffs, rollback-on-warning, read-only mode stripping write tools) versus `send_code_to_revit` / `execute_csharp` escape hatches that run arbitrary AI-generated code at full trust inside Revit.
- Safety controls worth copying: read-only mode, PID/document pinning, atomic batch as one undo entry, rollback on first failure, auth token, response budgets, toolset gating so the AI sees 60 tools, not 265.
- Lesson: MCP is a good future read/query interface for Beamforge (scoped, read-only first, partner/user consented, audit log). The send-code tool is exactly what Beamforge already forbids: free-text maps to parameters, never code. An MCP server must call the same typed plan/builder path as the panel, not bypass it.

### 1.7 Validation/RFI standards: IDS + BCF

- buildingSMART IDS (v1.0, June 2024) states machine-checkable information requirements: applicability (which elements) + requirements (properties, values, classifications). It does not check geometry.
- BCF exchanges issues without the model: topic with viewpoint, snapshot, element GUIDs, status, owner, comments. Validation loop: IDS says what to ask, validator says what is missing, BCF sends it back flagged on the model.
- Good practice from current guidance: group repeated failures by rule/type/zone while preserving element-level evidence; record validator, rule version, model revision and result; retest the replacement instead of closing on a comment; AI may group/draft/retrieve but must not waive requirements or close technical issues.
- Lesson: Beamforge revision clouds are the in-Revit face of a BCF-style issue. Every cloud should have a matching issue record in SQLite (BF_IDs, rule, evidence, owner, status) exportable as BCF later. Rules live as versioned data (input-study JSON), not hard-coded checks.

## 2. Patterns to copy

### Event-driven, but ID-only and idempotent
- Events: file assigned, study complete, plan ready, stage approved/rejected, build complete, validation failed, RFI opened/answered, Revit DocumentChanged, schedule/sheet generated.
- Payloads carry IDs + hashes + counts, never whole models. Consumer fetches state from SQLite/backend. This is the Speckle webhook pattern and it keeps n8n executions small and replayable.
- Every event has an idempotency key (run id + stage + plan hash). Webhook senders retry; dedup against SQLite, not memory. Duplicate event = no-op, second run new = 0 extends to the control plane.
- DocumentChanged sync: debounce, batch, ignore Beamforge's own transactions (tag with BF_ID/run id), post changed BF_IDs to backend. Never react element-by-element.

### Queue with one Revit writer
- Job table in SQLite: id, type, payload JSON, status (queued/running/waiting_gate/done/failed/dead), attempts, heartbeat, created/updated, result summary. This copies APS workitem mechanics without APS.
- Parallelism stops at the bridge: research, classification, report and notification jobs run parallel in n8n/backend; Revit jobs are claimed one at a time by the serial builder, one transaction per phase, locked order.
- Long jobs never hold an HTTP request: accept -> job id -> callback webhook or poll. Copy pyRevit Routes callbackUrl and APS callback shape.
- Bounded queue, reject when full, timeout per job type, heartbeat for long builds, dead-letter after max retries with payload hash and error. Error workflow alerts once, throttled, not 200 times.

### State store is SQLite, n8n is stateless glue
- Truth: runs, stages, plans (typed JSON), approvals (who/when/what hash), element registry (BF_ID, mark, filter group), issues/RFIs, guide lines, idempotency keys, notification log.
- n8n static data is production-only, race-prone, unbounded: small caches only. If n8n is deleted, Beamforge still builds, approves in-panel, and reports. That replaceability is the efficiency test.
- Version everything that decides: input-study JSON, rules file, plan hash, approval bound to plan hash. Approving plan A must not unlock plan B.

### Human-in-loop gates that fail closed
- Gate = stage plan + validator result + diff summary (planned vs verified counters separate) + approve/reject/edit-by-grid-ref.
- Channels in order: Beamforge panel first, email link second, WhatsApp optional third. Resume URLs are secrets: POST, signed, auth, ignore bots, single-use, recorded approver.
- Timeout = not approved. Reminder once, then hold. Defaults + revision cloud are for missing parameters inside an approved stage, never a substitute for approval.
- Small auto-approvals by rule are fine only where the office pre-agrees (e.g. report generation), never for model writes.

### Validation and RFI loop
- Three layers: plan validation before build (clash/orphan/overlap/missing parameter on typed JSON), build verification after (BF_ID read-back, disconnected 0, second run new 0), information validation on element export (IDS-style rules: marks, filter groups, schedule fields present).
- Findings become issues, not log lines: grouped by rule/zone, BF_ID evidence, revision cloud + section line + problem text in Revit, RFI to user, retest on fix, close only on passing retest.
- AI role: group failures, draft RFI text, retrieve input-study evidence, suggest classification with confidence. Low confidence or missing info goes to gate. AI never waives, invents MEP/parameters/prices, or closes issues.

### Schedules and sheets generation
- Generate from element export/read-back only, Setup -> Run -> Update, idempotent rerun with 0 new on unchanged model. Aluminium schedule and sheet workflow already specced this way; keep them deferred-phase-2 until model proof.
- n8n part: trigger generation job, package XLSX/PDF/HTML outputs, deliver by email/folder, log versions. Revit part: views, filters, sheets, annotations, schedules inside serial builder.
- Report shape from DDC/Speckle: self-contained HTML summary + XLSX detail + pass-rate history per run, so office sees trend, not one-off files.

### Notifications
- Notify on state transitions only: gate waiting, build done/failed, RFI opened, validation score changed, outputs ready. Include run id, stage, counters, one action link.
- Email is the free default (SMTP/self-hosted or office mailbox). WhatsApp only with Meta Business setup or a self/team relay, respecting 24 h window and template rules; never QR-linked personal number automation, ban risk.
- Throttle and dedup by event id; one failure, one alert, one reminder.

## 3. What to avoid

- AI-generated executable code into Revit (MCP send-code, n8n Code node emitting Python/C#). Typed JSON plans, deterministic builder only.
- Cloud on critical path: APS Design Automation per-minute billing, hosted Speckle Automate Enterprise, n8n Cloud executions. All fine as optional mirrors, none required to build.
- Bundling n8n into the MIT installer or shipping its editor to users; fair-code Sustainable Use License. Optional external layer, office self-hosts.
- Unauthenticated bridges: pyRevit Routes default bind, resume URLs without auth, MCP without token/document pinning. Localhost + token + pinning, always.
- Round-trip fidelity assumptions: Speckle-style receive as DirectShapes, XLSX as model source. Element database is for reading/reporting; Revit model is built by builder from plan + families.
- State in workflow tools: n8n static data, spreadsheet as registry, chat thread as approval record. SQLite or it did not happen.
- Parallel Revit writes, multiple Revit instances writing one model, event-per-element reactions. Serial writer, batched events.
- Auto-approve on timeout, auto-delete blocking walls, silent defaults without cloud/RFI, closing issues on comments without retest.

## 4. Free-only cost map

| Piece | Free route | Paid trap |
|---|---|---|
| Orchestration | n8n Community self-hosted Docker, or backend jobs alone | n8n Cloud per-execution, bundled-editor licence breach |
| Revit execution | Local Revit 2024 + pyRevit panel + ExternalEvent builder | APS Automation $3/12 min after 300 free min/month |
| Element data | SQLite + JSON/XLSX export, DDC-style ETL in backend | Hosted BIM database per seat |
| Validation | Rules JSON + backend checks, IDS/BCF export later | Speckle Automate Enterprise hosted |
| AI | Free-provider voting already proven, typed outputs, confidence gates | Paid API dependence, per-token classification at scale |
| Notifications | Email, in-panel gates | WhatsApp templates/relay quotas, SMS |
| MCP | Optional local read-only server, token + audit | Cloud relay MCP, send-code full trust |

Operating cost that remains: one always-on office/work machine for n8n + backend, backups of SQLite, pinned versions and deliberate upgrades. That is acceptable; per-run metering is not.

## 5. Recommended linkage for the whole product

```text
Input docs / sample study
        |
Beamforge backend (SQLite state, job queue, element registry, issues)
   |            |                 |
   |            +-- n8n (optional): intake watch, research, classification,
   |            |    validation reports, QTO/schedules packaging,
   |            |    gates notify/wait, error alerts, guide logging
   |            +-- AI providers (free voting): extraction, prompts,
   |                 classification suggestions -> typed JSON only
   |
Serial Revit builder (pyRevit panel, ExternalEvent, one transaction/phase)
        |
Revit 2024 model (BF_ID elements, filters, views, clouds, sheets)
        |
Read-back verification -> element export -> validation/RFI loop -> outputs
```

Build order stays: model creation proof first, then n8n slice (post-model report, human gate, error workflow), then classification/research, then optional read-only MCP. Each layer must be removable without breaking the layer below it.

## Sources

- DDC n8n workflows catalog: https://deepwiki.com/datadrivenconstruction/cad2data-Revit-IFC-DWG-DGN/4-n8n-workflows
- DDC basic conversion workflows: https://deepwiki.com/datadrivenconstruction/cad2data-Revit-IFC-DWG-DGN/4.1-basic-conversion-workflows
- DDC batch converter pipeline: https://deepwiki.com/datadrivenconstruction/cad2data-Revit-IFC-DWG-DGN/4.2-batch-converter-pipeline
- DDC execution modes: https://deepwiki.com/datadrivenconstruction/cad2data-Revit-IFC-DWG-DGN/3-execution-modes
- pyRevit Routes docs: https://docs.pyrevitlabs.io/teams/routes/
- pyRevit routes reference: https://docs.pyrevitlabs.io/reference/pyrevit/routes/
- pyRevit routes handler, queue/ExternalEvent: https://docs.pyrevitlabs.io/reference/pyrevit/routes/server/handler/
- pyRevit MCP chain example: https://learn.bimcore.one/blog/pyrevit-mcp-revit-2019/
- Speckle webhook events and payloads: https://docs.speckle.systems/developers/api/webhooks/events
- Speckle server architecture: https://docs.speckle.systems/developers/server/architecture
- Speckle Automate introduction: https://docs.speckle.systems/developers/automate/introduction
- Speckle validate incoming models automatically: https://docs.speckle.systems/workflows/validate-incoming-models-automatically
- Speckle Automate overview: https://speckle.systems/blog/automate-with-speckle/
- APS pricing, Automation minutes: https://www.autodesk.com/products/autodesk-platform-services/product-details
- APS High Memory/GPU/Priority beta: https://aps.autodesk.com/blog/introducing-high-memory-gpu-and-priority-pass-automation-api
- APS Automation rate limits and quotas: https://aps.autodesk.com/en/docs/design-automation/v3/developers_guide/rate-limits/da-rate-limits
- n8n WhatsApp approvals community node: https://community.n8n.io/t/verified-community-node-whatsapp-notifications-and-approvals-to-yourself-no-meta-business-account/336782
- n8n WhatsApp integration constraints: https://wabee.chat/blog/whatsapp-n8n-integration
- MCP Revit, bimwright/rvt-mcp: https://github.com/bimwright/rvt-mcp
- MCP Revit, Delures/revit-mcp: https://github.com/Delures/revit-mcp
- MCP Revit, KenLP/RevitMCPServer: https://github.com/KenLP/RevitMCPServer
- MCP Revit, mcp-servers-for-revit: https://github.com/mcp-servers-for-revit/revit-mcp
- BIM validation with IFC, IDS and BCF: https://www.zwightx.in/blog/bim-model-validation-ifc-ids-bcf-quality-workflow
- IDS and BCF explained: https://energyflowx.com/elements/knowledge/ids-and-bcf
- IDS in BIM worked example: https://ingreen.earth/en/blog/ids-example-ifc-4-3/
