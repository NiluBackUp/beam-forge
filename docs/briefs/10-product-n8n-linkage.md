# Whole product linkage: Beamforge plus n8n, best way

Ikio's ask: the whole product we made, how to link with n8n and other stuff more efficiently, best way, research on it.

## Verdict in one line

n8n is a sidecar. It sits beside Beamforge and orchestrates around it. It never goes inside Beamforge, never writes to Revit, and Beamforge works fully if n8n is off or deleted.

## The linkage, three layers, one narrow door each

Outside world (files, email, office, later WhatsApp)
  -> n8n, Docker, localhost 5678 only
  -> Beamforge backend API only, versioned, token guarded, localhost
  -> SQLite job queue, one Revit-writing job at a time
  -> ExternalEvent, serial, transaction per phase
  -> Revit 2024 pyRevit panel plus Dynamo .dyn per floor
  -> BF_ID read-back verification, counters back to backend, callback to n8n

No layer skips a door. n8n never calls pyRevit Routes 48884 directly for writes, that bridge is draft, no auth, port drifts. AI agents never write Revit, they plan typed JSON in parallel, builder applies serially. Parallelism stops at the Revit door.

## What each part owns

Beamforge backend owns truth: SQLite state, job queue with lease and heartbeat, BF_ID dedup, validator, approval lock, planned vs verified counters, guide and RFI log, free provider voting keys.
n8n owns glue: intake trigger, folder watch, human gate notification, post-model reports, aluminium and quantity reports, research fetch, error alerts, email. Small parent workflows plus shared sub-workflows: bf-call is the only API caller, bf-notify, bf-report-render.
Revit owns model: pyRevit panel legacy light UI, ExternalEvent dispatcher created at startup, filters, revision clouds, base point, schedules, sheets. Dynamo .dyn is output artefact, not engine.

## Job flow, efficient way

1. n8n submits job to backend API, gets job id immediately, 202. Never hold n8n execution open during Revit build.
2. Backend queues in SQLite, idempotency key is hash of run plus stage plus payload. Same key same payload returns existing job, different payload is conflict. Retries safe because BF_ID dedup, second run new 0.
3. Backend callbacks n8n on waiting_gate, succeeded, failed. n8n polls job status as safety net.
4. Human gate: Wait node, POST resume, auth on, ignore bots, single-use secret resume URL, decision recorded in SQLite. Timeout means not approved, fail closed. Change the 6-hour auto-continue in the current workflow JSON before use.
5. Retry only transient failures, timeout, 429, 502, 503, 504. Never retry validation, auth, conflict. Dead letter plus deduped alert.
6. Payloads stay small: ids and hashes only, artefacts by file path. Execution pruning on, save errors, minimal success data.

## What stays out of n8n permanently

All Revit writes. 6-agent planning and voting. Validator and approval lock. BF_ID counters. Dynamo logic. Source-of-truth state, no static data as database. Executable code generation. Invented data, MEP invents nothing.

## Deployment on office machine

Beamforge one .exe installer, per-user, signed. n8n separate Docker, pinned image, bound 127.0.0.1:5678, encryption key generated first and backed up separately. Installer may ship workflow JSON, compose template and guide only. Do not bundle n8n inside installer, fair-code licence, no white-label editor, no hosting for customers to build workflows.
Docker trap: inside container localhost is container. Use host.docker.internal to reach Beamforge backend on Windows. Test token, binding and firewall on office machine. 16 GB laptop, keep n8n light, no queue mode, no Redis, one machine does not need it.

## Other stuff linkage

- GitHub repo github.com/NiluBackUp/beam-forge: briefs in docs/briefs/, images in docs/briefs/images/, n8n JSON in docs/n8n/. Repo is truth after commit, zip is snapshot. Git LFS for large files, secret scan before push, hold push until proof.
- AI providers: free voting in backend, Gemini plus Groq, Cloudflare overflow, keys never in n8n, never in repo.
- Notifications: email and in-panel gate first. WhatsApp approval later only through proper Meta Business route, personal number QR nodes risk ban.
- DocumentChanged sync: Revit edit captured read-only, ids enqueued, backend updates state, webhook to n8n. Undo, redo and deleted ids handled.
- Later, not now: C# add-in executor for multi-version Revit, APS Design Automation for batch validation and export only, paid after free minutes, read-only MCP interface with typed tools, never send-code escape hatch.

## Build order, do not change

1. Now: model proof only. Input document understood, sample model read, sample access revoked, rebuild from scratch, GF+L2 one-approve, disconnected 0, second run new 0, verified equals BF_ID read-back.
2. Then backend job API, panel uses same API.
3. Then n8n slice: Docker, bf-call, health, post-model report, gate, error workflow.
4. Then intake and research workflows, prompt box last.
5. Then hardening: C# executor, signed installer, batch validation.

Research sources: research-product-n8n-linkage.md, research-revit-product-architecture.md, research-bim-orchestration-patterns.md, research-n8n.md, research-filters-revision-basepoint.md.
