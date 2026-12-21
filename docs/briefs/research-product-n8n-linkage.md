# Research: linking the whole Beamforge product with n8n, efficiently

Date: 21 Dec 2026. Scope: how to link Beamforge as a product to n8n, not just one workflow.
Beamforge today: Revit 2024, pyRevit panel, local backend on localhost, SQLite, free AI providers voting, 6-agent planning as typed JSON with serial Revit build, Dynamo .dyn per floor, one .exe installer, MIT.
Hard rule from Ikio: n8n implementation only after Beamforge successfully creates the model from the input study. This file is the linkage design for that later phase. It does not authorise starting n8n now, and it does not change the hold-local / no-push gates.

## Verdict in one paragraph

Best way: n8n is an optional sidecar orchestrator next to Beamforge, never inside it and never in the Revit write path. Beamforge backend exposes one small, versioned, token-guarded localhost job API. n8n talks only to that API over HTTP, using host.docker.internal when n8n runs in Docker on the same Windows machine. Beamforge backend owns the job queue in SQLite, owns all state, owns the serial Revit writer. n8n owns triggers, notifications, human gates, retries around external services, report generation and office integrations. If n8n is off, Beamforge still works fully. That one decision gives efficiency, safety and licence cleanliness at the same time.

## 1. Recommended topology

```text
                         OFFICE / OUTSIDE WORLD
        email, Drive, WhatsApp/Slack, sheets, calendar, web research
                                  |
                                  v
  +------------------------- n8n (optional sidecar) -------------------------+
  | Docker container, pinned version, port 5678 bound to 127.0.0.1 only     |
  | Workflows: intake, human gate, post-model report, error, research       |
  | Sub-workflows: bf-call (retry+idempotency), bf-notify, bf-report       |
  | Credentials: Header Auth token for Beamforge, provider keys if needed   |
  | State: execution history only, pruned. No product truth here.            |
  +-------------------------------+------------------------------------------+
                                  | HTTP JSON, Header Auth token
                                  | from container: host.docker.internal:<bf-port>
                                  | from host tools: 127.0.0.1:<bf-port>
                                  v
  +---------------------- Beamforge backend (localhost) ---------------------+
  | Job API: POST /jobs, GET /jobs/{id}, POST /jobs/{id}/decision,          |
  |          GET /runs/{id}/export, GET /health, GET /version               |
  | SQLite: runs, jobs, idempotency keys, approvals, tally, guide, BF_IDs   |
  | 6-agent planner: typed JSON only, free-provider voting, validator gate   |
  | Job queue: one Revit-writing job at a time, lease + heartbeat           |
  +-------------------------------+------------------------------------------+
                                  | ExternalEvent dispatch, serial
                                  v
  +---------------------- Revit 2024 + pyRevit panel ------------------------+
  | Deterministic builder, one transaction per phase, BF_ID read-back       |
  | Dynamo .dyn per floor generated from approved plan                       |
  | Optional pyRevit Routes 48884: read-only queries only, token-guarded     |
  +--------------------------------------------------------------------------+
```

Why this shape is the efficient one:

- One integration surface. n8n learns one API, not Revit, not pyRevit Routes, not SQLite schema, not Dynamo. Every future workflow reuses the same bf-call sub-workflow.
- Parallelism where it helps, serial where it must. n8n can run research, classification, notifications and reports in parallel. The backend queue serialises anything that touches Revit, because the Revit API is single-threaded.
- No held connections. n8n submits a job and gets a job id back immediately. Long Revit builds never hold an n8n execution or an HTTP request open.
- Product stays installable as one .exe. n8n is a separate Docker install the office opts into. No Docker, no n8n, no problem: Beamforge core is complete without it.
- Licence stays clean. Beamforge MIT code never bundles fair-code n8n.

## 2. The Beamforge job API, the only contract n8n needs

Version it from day one: `/api/v1/...`. n8n workflows pin to v1. Breaking changes get v2, old workflows keep working.

| Endpoint | Caller | Purpose |
|---|---|---|
| `GET /api/v1/health` | n8n, panel | backend up, Revit connected or not, queue depth |
| `GET /api/v1/version` | n8n Setup node | product version, API version, capability flags |
| `POST /api/v1/jobs` | n8n | submit typed job, returns job id immediately |
| `GET /api/v1/jobs/{jobId}` | n8n poll / callback check | status, stage, counters, error, result links |
| `POST /api/v1/jobs/{jobId}/decision` | n8n gate, panel | approve / reject / changes, with who and when |
| `POST /api/v1/jobs/{jobId}/cancel` | n8n, panel | cancel queued job, never force-kill a Revit transaction |
| `GET /api/v1/runs/{runId}/export` | n8n report workflows | element export JSON: BF_ID, mark, category, filter group, quantities |
| `GET /api/v1/runs/{runId}/guide` | n8n | guide lines for guide.md and notifications |

Job types, typed JSON only, never code:

- `intake.study` — study input document and sample project, produce plan draft.
- `plan.validate` — validator over a plan, returns errors, revision-cloud list.
- `model.build` — approved plan to serial Revit build. Requires approval record.
- `model.verify` — BF_ID read-back, disconnected count, second-run-new count.
- `report.qto` / `report.schedules` / `report.aluminium` — from element export.
- `docs.sheets` — deferred phase 2, same job shape when it lands.

Every job payload carries: `jobId` (client-generated UUID), `idempotencyKey`, `runId`, `stage`, `payloadHash`, `requestedBy`, `callbackUrl` optional. Every response carries: `status` (queued, running, waiting_gate, succeeded, failed, cancelled), `plannedCount`, `verifiedPlacedCount`, `disconnected`, `newElements`, `errors[]`, `artifacts[]` (file paths or download ids). Planned and verified counters stay separate everywhere, including n8n reports.

## 3. Job queue: SQLite in the backend, not n8n, not Redis

Beamforge already has SQLite. Use it as the queue. No new infrastructure for one office machine.

- Table `jobs`: id, idempotency_key unique, type, run_id, stage, status, payload_json, payload_hash, attempts, lease_owner, lease_expires_at, heartbeat_at, result_json, error, created_at, updated_at.
- One Revit-writing job runs at a time. Claim with a lease: update row to running with expiry, heartbeat while running, expired lease means crashed worker and the job can be reclaimed or failed safely.
- Read-only jobs (export, report from export, validate plan) may run beside a build, but keep it simple first: one queue, priority for gate decisions and health.
- BF_ID dedup makes build retries safe: second run new 0 is the proof. Queue retry plus BF_ID dedup together give at-least-once delivery with effectively-once model effect.
- n8n queue mode with Redis and workers is for scaling n8n itself across many executions. One office, one Revit, one writer: queue mode adds Postgres, Redis and worker operations for zero benefit. Revisit only if many offices or many concurrent report workflows appear. If that day comes: main instance enqueues, workers execute, Postgres mandatory, same N8N_ENCRYPTION_KEY everywhere, worker concurrency pinned low for heavy workflows.

## 4. Callback versus polling: use both, callback first, poll as safety net

- Submit: n8n HTTP Request POST /jobs, backend returns 202 with job id in milliseconds.
- Completion: backend POSTs to the job `callbackUrl` when status changes to waiting_gate, succeeded or failed. In n8n that callback lands on a Webhook trigger workflow, or resumes a Wait node if the gate pattern below is used.
- Safety net: n8n also polls GET /jobs/{id} with backoff, for example every 30 seconds up to a stage timeout, in case a callback is lost, n8n was restarting, or the machine slept. Polling a localhost job endpoint is cheap; polling Revit would not be.
- Never: synchronous build call, n8n execution held open for a whole Revit build, or n8n polling pyRevit Routes directly.

Callback payload is small: job id, run id, status, counters, error summary. n8n then fetches full export or guide only if the workflow needs it. Small callbacks, fat data on demand.

## 5. Human gate pattern, fail closed

Stage approval is the highest-value n8n pattern and the easiest to get dangerously wrong.

1. Backend finishes a stage, job status becomes `waiting_gate`, callback fires.
2. n8n sends notification with summary: planned count, validator errors, revision-cloud list, screenshot or report link. Notification contains a button or link that POSTs the decision, never a bare GET link. Mail scanners and chat previews open GET links; a preview must never count as approval.
3. n8n Wait node, resume on webhook call, POST method, Ignore Bots on, authentication on, limit wait time on. The resume URL is signed and single-use; treat it as a secret, never log it in guide or chat.
4. Decision also goes to backend POST /jobs/{id}/decision with approver identity. Backend records approval in SQLite. n8n resuming alone is not approval; the backend record is.
5. Timeout means not approved. Job stays waiting_gate or moves to expired, notification repeats once, nothing builds. The earlier workflow JSON auto-continued after 6 hours; change that before any use. Defaults plus revision cloud are for missing parameters inside an approved stage, never for skipping approval.
6. Same-execution rule: the node that sends the resume link must run in the same execution as the Wait node, or the URL changes. Test the exact link end to end, including any webhook suffix.

Panel approval and n8n approval write to the same backend decision endpoint. One truth, two doors.

## 6. Workflow set: small, named, reusable

Do not build one giant 39-node workflow as the product surface. Split by job, share sub-workflows.

Parent workflows:

- `bf-01-intake` — folder/email/Drive trigger, file assignment reminder, submit intake.study job, notify.
- `bf-02-gate` — callback on waiting_gate, notify, Wait, decision to backend, continue or hold.
- `bf-03-post-model-report` — callback on build succeeded, fetch export, validation rules, QTO and aluminium schedule report, deliver, log guide.
- `bf-04-research` — per-stage web standards, Revit API docs, family library research in parallel, merged findings with sources to backend as typed JSON. Research only, never model writes.
- `bf-05-error` — Error Trigger workflow, classify, dedupe, alert once, dead-letter record to backend.
- `bf-06-prompt-box` — optional later: parse hide/isolate/pin/shaded/swap prompts to typed backend jobs. Unknown prompt asks clarification, never guesses into Revit.

Sub-workflows, built once, called everywhere:

- `bf-call` — the only place that calls the Beamforge API. Input: method, path, body, idempotency key. Handles Header Auth credential, timeout, full response with Never Error so status codes are data, retry only on retryable failures with backoff, dead-letter after max tries.
- `bf-notify` — one notification shape for gate, success, failure, with dedupe key.
- `bf-report-render` — export JSON to HTML/XLSX report, same renderer for QTO, schedules, aluminium.

Sub-workflow rules: child starts with Execute Sub-workflow Trigger, defined input fields, returns structured result, parent fails if child result is required. Error workflow is set per workflow in settings; parent and child do not inherit each other's error workflow, so set it on both. Error Trigger runs for failed production executions, not manual editor tests, so test error handling with real webhook runs.

## 7. Idempotency and retries, end to end

Webhooks do not deduplicate. Senders retry, n8n retries, users double-click. Design for duplicates at every hop.

- Deterministic idempotency key: hash of run id + stage + payload hash. Never execution id, never timestamp, or a retry becomes a new job.
- Backend: unique index on idempotency_key. Same key and same payload hash returns the existing job. Same key, different payload returns 409.
- n8n bf-call: same key on every retry. Retry only transient failures: timeout, connection refused while backend restarts, 429, 502/503/504. Never retry 400 validation, 401/403 auth, 409 conflict, validator errors. Those go to gate or dead-letter with a human-readable message.
- Backoff with cap: for example 3 tries, 2s then 10s then 30s, honour Retry-After if sent. AI provider voting already handles provider rate limits inside Beamforge; n8n retries must not multiply provider calls, so research workflows cache findings per stage hash in backend.
- Timeout does not mean failure. If POST /jobs times out, the job may exist. Retry with same idempotency key and read the existing job instead of creating a second build.
- Dead-letter: after max retries, write stage, payload hash, error, attempt count to backend and notify once. No silent drops, no alert storms: dedupe alerts by workflow + node + normalised message with a cooldown.

## 8. n8n talking to backend versus pyRevit Routes 48884

Default: n8n to Beamforge backend only.

pyRevit Routes facts: HTTP micro-framework inside Revit, Flask-like, defined once in startup.py, server disabled by default, first Revit instance on port 48884, next instances 48885 and up. It is draft, subject to change, and has no authentication mechanism. Host config decides binding; empty host listens on every interface, which must never happen with an unauthenticated Revit API.

Therefore:

- n8n never calls 48884 for writes. Writes go backend queue, ExternalEvent, serial builder, BF_ID read-back. That path has approval, dedup, counters and undo discipline. Routes has none of that.
- Routes, if used at all, is read-only status or element query, bound to 127.0.0.1, with Beamforge's own token check inside the handler, and only from the backend, not from n8n. Backend proxies and caches; n8n still sees one API.
- Port drift is real: second Revit instance moves the port. Backend discovers and records the actual port; n8n never hardcodes 48884.
- Dynamo .dyn per floor stays a Beamforge artifact generated from approved plan. n8n may deliver or archive .dyn files as artifacts, never edit graph logic.

## 9. Docker on the Revit Windows machine: the localhost trap

This is where most local n8n plus local app setups break.

- Inside the n8n container, localhost is the container, not Windows. `http://localhost:<bf-port>` from n8n reaches nothing.
- Docker Desktop on Windows provides `host.docker.internal` automatically. n8n HTTP Request nodes call `http://host.docker.internal:<bf-port>/api/v1/...`.
- On Linux Docker Engine, add `extra_hosts: ["host.docker.internal:host-gateway"]` in Compose. Same workflow JSON then works on both.
- Backend must listen on an interface the container can reach, with token auth on every request. Binding only 127.0.0.1 may block container traffic depending on Docker Desktop proxy behaviour; test on the actual office machine. Safe pattern: bind backend to 127.0.0.1 plus the Docker host interface if needed, firewall rule scoped to local machine, token required, no LAN exposure. Never bind 0.0.0.0 without token and firewall.
- n8n port 5678 bound as `127.0.0.1:5678:5678`. Editor and webhooks are local. No public URL, no tunnel, no reverse proxy needed while everything is one machine. Set N8N_WEBHOOK_URL only if a public HTTPS address is deliberately added later; older versions use WEBHOOK_URL, check version.
- Pin n8n image version, named volume for /home/node/.n8n, restart unless-stopped, timezone Asia/Kolkata. Upgrades are deliberate, with workflow export before upgrade. Approval and webhook security fixes ship in updates; never run an old exposed version.
- Windows reality check: Docker Desktop needs WSL2 and RAM. n8n container alone can use roughly half a gigabyte idle, more under load, image near 1.8 GB. On the 16 GB Beamforge laptop with Revit open, that is acceptable for gate and report workflows, heavy research workflows should run after build or on office server. If Docker Desktop is not allowed in office, alternatives in order: n8n on a small office Linux box or VPS with VPN back to the Revit machine, or no n8n and Beamforge panel gates only. Never install n8n via deprecated npm path as product advice.

## 10. Credentials and security

- One Header Auth credential in n8n: `X-Beamforge-Token`, long random value generated by Beamforge installer or first run, stored in backend config and n8n credential store. Never in workflow JSON, never in Setup node plain text, never in git.
- Webhook triggers in n8n: Header Auth or JWT on, IP allowlist localhost where possible. A webhook that can start a build with authentication None is a remote control for Revit. Not acceptable.
- Wait resume URL: POST, Ignore Bots, auth on, single-use, secret handling.
- n8n credentials are encrypted with N8N_ENCRYPTION_KEY. Generate it before first start, store in password manager separate from backups, same key on main and any workers. Lose the key and restored credentials cannot be decrypted. Backup means database plus .n8n folder plus compose and env, with key stored apart.
- Free AI provider keys stay in Beamforge backend voting layer, not scattered across n8n workflows. If a research workflow needs a provider key, one n8n credential, least privilege, rotatable.
- Secrets scan before any workflow JSON is committed or shared. Exported workflows must contain credential references, not values.
- Audit: backend logs who submitted, who approved, payload hash, counters before and after. n8n execution id stored on the job row for cross-reference.

## 11. Execution data pruning and storage hygiene

n8n saves execution data and will grow its database if left alone, especially with research and report payloads.

- Pruning on by default: finished executions older than 336 hours (14 days) or beyond 10,000 kept are pruned, oldest first. Waiting executions are never pruned, which is another reason gate timeout must exist.
- Recommended local settings: EXECUTIONS_DATA_PRUNE=true, EXECUTIONS_DATA_MAX_AGE=168 (7 days), EXECUTIONS_DATA_PRUNE_MAX_COUNT=5000, save on error all, save on success none or minimal for high-volume workflows, manual executions not saved in production use. Tune per workflow settings where a report run must be kept longer; the report file itself lives as Beamforge artifact, not n8n execution data.
- Never pass whole PDFs, models or large exports through n8n items. Pass ids, hashes and artifact paths. n8n fetches export JSON only for report rendering, then discards. Binary data in queue mode needs external storage; another reason to stay single-instance local.
- SQLite file does not shrink by itself after pruning; vacuum on startup option exists. With the settings above this stays a non-issue for one office.

## 12. Licence: fair-code limits shape the product

n8n Community is free to self-host with no workflow or execution licence limit, but it is fair-code under the Sustainable Use License, not OSI open source.

Allowed shape for Beamforge:

- Office self-hosts n8n for its own internal business use.
- Ikio builds workflows, charges for workflow creation, setup, consultancy and support.
- Beamforge backend used behind workflows, users trigger automations Ikio built, users do not open the n8n builder or configure workflow logic as a Beamforge feature.
- Creating an integration or node for Beamforge is allowed territory.

Not allowed without commercial agreement:

- Bundling n8n inside the Beamforge .exe installer as part of a sold or distributed product whose value derives substantially from n8n.
- White-labelling n8n editor as Beamforge automation builder.
- Hosting n8n and charging customers to access it and build their own workflows.
- Collecting end users' own third-party credentials into n8n to power Beamforge features for them.

Product rule: Beamforge installer may include workflow JSON files, a compose file template and setup guide. It must not include n8n itself. Setup guide tells office to install n8n themselves. If a future paid Beamforge tier wants embedded automation builder, get n8n commercial agreement first or build native panel automation. This is a licence reading, not legal advice; confirm with n8n at license@n8n.io before any commercial bundling.

## 13. What stays out of n8n, permanently

- Every Revit model write: grids, levels, foundations, columns, beams, walls, openings, rooms, slabs, filters, views, revision clouds, annotations, sheets.
- 6-agent planning logic and provider voting. Agents plan in Beamforge as typed JSON; n8n research may feed sources, never plans directly into Revit.
- Validator gate, approval lock, BF_ID dedup, verified counters, transaction handling.
- Dynamo graph generation logic.
- Source of truth for runs, approvals, tally, guide, idempotency. That is SQLite via backend API. n8n static data is production-only, race-prone and not a lock; use it at most for small caches like alert cooldown.
- Executable code generation. No n8n Code node producing Revit Python or C# from LLM output and running it. Typed JSON in, deterministic builder interprets.
- Invented data. Missing parameter, MEP with no input, unknown price or mark becomes revision cloud plus RFI plus gate, in n8n notifications too.

## 14. Efficiency checklist, the practical wins

1. One bf-call sub-workflow. Every workflow gets auth, retry, idempotency and error shape for free.
2. Job id plus callback plus poll safety net. No held executions, no lost completions.
3. Small payloads: ids and hashes through n8n, fat exports fetched on demand, artifacts by path.
4. Cache research by stage hash in backend. Free provider quotas are the real budget; n8n parallelism must not burn them twice.
5. Report rendering from element export only. No Revit file parsing in n8n, no converter executables needed because Beamforge already has BF_ID truth.
6. Gate notifications with counters and cloud list, decision POST, timeout not approved. Fewer office follow-up messages, no accidental builds.
7. Pruning and save-on-success settings from day one. Database stays small, editor stays fast.
8. Pinned versions everywhere: n8n image, workflow JSON in git, API v1 contract tests. Upgrade deliberately, export before upgrade.
9. Health workflow: schedule trigger every few minutes in office hours, GET /health, alert only on state change. Catches backend down, Revit closed, queue stuck, before a user does.
10. Version handshake: Setup node reads /version and capability flags, workflow stops with clear message if backend is too old. No cryptic node errors.

## 15. Rollout order after model proof

Gate to start: sample-study rebuild proof passes, disconnected 0, second run new 0, verifiedPlacedCount equals BF_ID read-back, Ikio screenshot check. Then, in order:

1. Backend job API v1 plus token plus SQLite queue, with contract tests. No n8n yet, panel uses same API.
2. Docker n8n local, bf-call sub-workflow, health workflow. Prove host.docker.internal path on office machine.
3. bf-03 post-model report. Read-only, immediate office value, zero model risk.
4. bf-02 human gate with fail-closed timeout. Approval recorded in SQLite.
5. bf-05 error workflow with dedupe and dead-letter.
6. bf-01 intake and bf-04 research, with provider quota caps and caching.
7. Prompt box and classification only after above are boring and reliable.

Each step ships alone and can be switched off without touching Beamforge core. That is the efficient linkage: loose coupling, one contract, optional sidecar.

## Sources

- n8n human approval, Wait resume URL, POST, Ignore Bots, auth: https://skillhammer.com/guides/n8n-human-approval-before-send/
- n8n approval gate hands-on test, signed resume URL, replay and bot behaviour: https://tonariailab.substack.com/p/i-built-an-approval-gate-in-n8n-and
- n8n Wait node resume modes: https://autopilotever.com/n8n-wait-node/
- n8n queue mode architecture, Redis, Postgres, workers: https://github.com/ronachia/n8n-mcp/blob/HEAD/data/skills/n8n-self-hosting/QUEUE_MODE.md
- n8n queue mode setup and when to enable: https://dev.to/nuvits/how-to-configure-n8n-queue-mode-with-redis-on-a-vps-219l
- n8n Sustainable Use License text and examples: https://github.com/isabelle-elisa-eliane-freitas/n8n-docs/blob/HEAD/docs/n8n-community-license/README.md
- n8n licence, community versus enterprise limits: https://www.ssdnodes.com/learn/is-n8n-free-community-vs-enterprise
- n8n licence fair-code reading: https://www.activepieces.com/blog/n8n-license-fair-code-community-enterprise-2026
- pyRevit Routes, draft, no auth, port 48884: https://docs.pyrevitlabs.io/teams/routes/
- pyRevit configuration, routes host binding: https://docs.pyrevitlabs.io/dev/teams/configuration-file/
- n8n sub-workflows and error workflow scoping: https://lokeshkapoor.com/blog/n8n-sub-workflows-guide
- n8n reliable automation, idempotency, error handling: https://testailab.netlify.app/en/blog/reliable-n8n-qa-automation
- n8n production failure modes, retry sub-workflow, alert dedupe: https://feedsmonitor.com/article/3-production-failure-modes-in-self-hosted-n8n-and-how-to-fix-them-8b5fdcd4ac
- n8n execution data pruning defaults and variables: https://then8nblog.com/guides/n8n-prune-execution-data
- n8n pruning tested settings: https://scientyficworld.org/prune-n8n-execution-data/
- n8n HTTP Request idempotency key and retry pattern: https://clipember.com/docs/integrations/n8n
- n8n webhook authentication and retry on fail: https://nitrosend.com/email-for-vibe-coders/n8n
- n8n Docker self-host, webhook URL, localhost binding: https://ironwire.sh/guides/n8n-self-hosted
- n8n Docker Compose self-host: https://www.codewithanjum.com/self-host-n8n-docker
- Docker container to host, host.docker.internal: https://bicov.pro/blog/access-to-host-from-docker-container
- Docker host access on Windows and Linux: https://devops.brynko.in/blog/fix-docker-container-cannot-reach-host-service-on-localhost
- n8n backup, encryption key: https://vpssnaps.com/learn/applications/n8n-backup
- n8n backup and restore with Postgres: https://testedflows.com/n8n/n8n-backup-restore-docker-postgres/
