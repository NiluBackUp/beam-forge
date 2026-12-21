# Research: n8n + Revit/BIM automation for Beamforge

Date: 21 Dec 2026. Context: n8n implementation starts only AFTER Beamforge successfully creates the model from the input study (study sample project, revoke sample access, rebuild from input document alone). Dada/office suggested n8n. This file is research for that later phase, not a build order now.

## Verdict in one line

n8n orchestrates around Revit (intake, research, validation reports, schedules/QTO, notifications, human gates, retries, guide logging). It never builds the model. The serial Revit builder with BF_ID dedup, validator gate and user approval stays the only writer to Revit.

## 1. n8n self-hosted basics

- Community edition free to self-host, no workflow/execution licence limit; capacity is your machine. Docker is the recommended install; npm package deprecated in newer lines.
- Licence: fair-code, Sustainable Use License, not OSI open source. Allowed: internal business use, personal/non-commercial, building automations for clients on your instance if clients cannot create/edit workflows, charging for workflow creation/setup/consultancy, backend use behind your product if users cannot open the builder or configure logic. Not allowed without commercial agreement: hosting n8n as a service for clients to build workflows, white-labelling, selling a product whose value derives entirely/substantially from n8n.
- Beamforge implication: Beamforge code is MIT, n8n is not. Do not bundle n8n into the Beamforge installer as if it were MIT, and do not ship the n8n editor to end users. Safe shape: optional external orchestration layer the office/self-hosts, Beamforge works fully without it. If Beamforge is ever sold with n8n inside, get a commercial agreement first.
- Self-hosting costs are operational: server, database, backups, encryption key, updates. Pin a version, upgrade deliberately; approval-feature security fixes have shipped before, so never run an old version with approval gates exposed.

## 2. Webhook, Wait, human gate, error trigger, static data

- Webhook trigger: production URL only works on active workflows; test URL is editor-only. Webhooks do not deduplicate: senders retry, so every Beamforge webhook needs an idempotency key (run id + stage + BF_ID batch hash) checked against SQLite, not memory.
- Wait node, resume on webhook call: execution persists to DB, resume URL unique per execution (`$execution.resumeUrl`, signed). Use POST, Ignore Bots on, authentication on, IP whitelist where possible. Anyone with the URL can resume if auth is none, so treat resume URL as a secret.
- Fail closed: timeout branch must mean "not approved", never auto-approve. For Beamforge model gates, an unanswered gate holds or aborts the stage; it must not auto-continue with defaults into the model. Defaults + revision cloud are for missing parameters inside an approved stage, not for skipping approval.
- Same-execution rule: node sending the approval link must run in same execution as Wait, partial executions change resume URL. Suffix quirk: if a webhook suffix is set, forwarded resumeUrl may need suffix inserted; test the exact link.
- Send-and-wait nodes (Slack/Gmail/Telegram) and AI tool human review exist in recent versions; Slack can verify who clicked with signing secret + approver list. For office use, WhatsApp/email link + POST resume is simpler; record who approved in Beamforge SQLite.
- Error Trigger workflow: separate workflow catching production failures, alert + log to guide. Add throttling/dedup so one failure does not alert 200 times, and a dead-letter record (stage, payload hash, error, retry count).
- Static data (`$getWorkflowStaticData`): persists only for production executions of active workflows, saved at execution end, not a safe shared lock, race-prone under concurrent/queue workers, grows unbounded without TTL/cap. Use it only for small caches. Beamforge truth stays in SQLite: runs, approvals, tally, guide lines, idempotency keys. n8n reads/writes via Beamforge backend API, never owns state.
- HTTP Request retries: build a retry sub-workflow (backoff, full response, never-error so status codes are data, DLQ after max retries). Revit bridge calls are long-running: use callback pattern, not a held HTTP request.

## 3. DataDrivenConstruction cad2data n8n workflows: pattern to copy

Nine templates in `DDC_n8n_Workflows&Pipelines/`, three groups: conversion, validation/extraction, AI analysis. Import JSON, set converter + project paths in a Setup node, execute.

Shared ETL shape:
1. Setup node: all paths/settings in one place.
2. Extract: executeCommand calls converter executable (RVT/IFC/DWG/DGN to XLSX/CSV element database + geometry), locally, no Autodesk licence needed for conversion.
3. Transform: parse XLSX, find category/quantity fields by header regex, filter/group in Code nodes.
4. Load/report: HTML/XLSX report, schedules, QTO.

Workflows worth mirroring after model creation:
- Validation (n8n_4): rules-based BIM validation against XLSX rules file (EIR/BEP/IDS style), completion percentages, missing/wrong parameters. Beamforge version: validate BF_ID elements against input-study rules, output revision-cloud list + report.
- Classification LLM+RAG (n8n_5): map elements to OmniClass/Uniclass/custom via LLM + vector store, confidence scoring, results written as extra columns. Beamforge version: classify elements to office standards/marks, low confidence goes to user gate, never silently applied.
- QTO HTML report (n8n_9): filter walls/elements, aggregate volume/area, self-contained HTML. Beamforge version: room slab areas, wall volume, foundation/door/window/aluminium schedules from BF_ID read-back only.
- Cost/carbon (n8n_6/7): LLM classification + vector search over cost database (CWICR), quantities matched to work items. Later phase only, prices never invented.
- Batch converter + reports: folder in, metrics out (files, success rate, time). Beamforge version: batch input-study intake with per-file assignment status.

Key lesson: every downstream application reads the structured element database, never the CAD file directly. Beamforge equivalent: n8n reads Beamforge SQLite/JSON element export, never parses Revit files itself.

## 4. Revit bridge patterns

- Revit API is single-threaded. All model access on Revit main thread in valid API context. Background threads, timers, modeless UI, HTTP handlers must raise ExternalEvent; handler Execute() opens transactions.
- pyRevit Routes: HTTP micro-framework over running Revit, Flask-like, defined in startup.py once per instance, server disabled by default, default port 48884 (next instance 48885...), callbackUrl supported for long work. Warnings: Routes is draft/subject to change and has no authentication mechanism. Bind localhost only, add own token check in handler, never expose to LAN/internet.
- Alternative bridge: own add-in HttpListener + ExternalEvent queue, per-start token, connection info file. More code, more control, auth from day one.
- Beamforge already has backend + ExternalEvent dispatch path. n8n should call Beamforge backend API (localhost), backend queues serial Revit work. Direct n8n-to-pyRevit-Routes calls only for read-only queries if ever needed, still token-guarded.
- Long stages: n8n sends job, backend returns job id immediately, n8n polls or waits for callback webhook with result (verifiedPlacedCount, disconnected, new elements). Never hold n8n execution on a synchronous Revit build.
- One Revit instance, one writer. n8n parallelism stops at the bridge door: research/classification/report nodes parallel, Revit apply serial, one transaction per phase, locked order.

## 5. Division of labour

n8n orchestrates:
- Intake: watch folder/email/Drive, file assignment reminders, OCR/PDF reader calls.
- Research swarm per stage: web standards, Revit API docs, family libraries, merged findings with sources.
- Classification and validation reports, QTO/schedules/aluminium sheet generation from element export.
- Human gates: notify, wait, record approval/rejection/changes, tally user edits.
- Retries, error alerts, DLQ, guide.md logging, sheet/schedule export delivery, office notifications.
- Post-model: revision cloud list generation, section/sheet checklist, annotation clash report, output packaging.

Must stay in Beamforge/Revit serial builder:
- Every model write: grids, levels, foundations, columns, beams, walls, openings, rooms, slabs, filters, views, revision clouds, annotations.
- BF_ID dedup, second-run-new-0, disconnected-0, verifiedPlacedCount from Revit read-back.
- Validator gate blocking build, approval lock, transaction per phase, undo.
- Anything needing Revit API context, family/type resolution, geometry/clash truth.

Never:
- n8n Code node generating executable Revit Python/C# from LLM output and running it. Typed JSON plans only, deterministic builder interprets.
- LLM inventing MEP, parameters, prices, marks. Missing info becomes revision cloud + RFI + user gate.
- Static data as source of truth, auto-approve on timeout, unauthenticated resume/bridge URLs.

## 6. Suggested first n8n slice (after model success proof)

1. Self-host n8n Docker on office/work machine, localhost/LAN only, pinned version, backups.
2. Workflow A, post-model report: webhook from Beamforge backend on run complete, fetch element export, validation rules check, QTO + aluminium schedule HTML/XLSX, notify user, log to guide.
3. Workflow B, human gate: stage approval notify + Wait POST resume + timeout = not approved, approval recorded in SQLite.
4. Workflow C, error trigger: alert + DLQ + guide log, throttled.
5. Only then: research swarm and classification RAG, with confidence + user gate.

Gate to start: sample-study rebuild proof passes (disconnected 0, second run new 0, verifiedPlacedCount matches BF_ID read-back, user screenshot check). n8n does not fix a model that does not build yet.

## Sources

- n8n approval gate hands-on test: https://tonariailab.substack.com/p/i-built-an-approval-gate-in-n8n-and
- Human approval step guide: https://skillhammer.com/guides/n8n-human-approval-before-send/
- Production failure modes, idempotency/static data: https://feedsmonitor.com/article/3-production-failure-modes-in-self-hosted-n8n-and-how-to-fix-them-8b5fdcd4ac
- Human approval build, version/security notes: https://writekite.com/how-to-build-a-human-approval-step-in-n8n-ai-workflow
- DDC n8n workflows catalog: https://deepwiki.com/datadrivenconstruction/cad2data-Revit-IFC-DWG-DGN/4-n8n-workflows
- DDC workflows and automation: https://datadrivenconstruction.io/workflows-and-automation/
- DDC construction applications: https://deepwiki.com/datadrivenconstruction/cad2data-Revit-IFC-DWG-DGN/6-construction-applications
- pyRevit Routes docs: https://docs.pyrevitlabs.io/dev/teams/routes/
- pyRevit routes reference: https://docs.pyrevitlabs.io/7.0/reference/pyrevit/routes/
- Revit API primer, ExternalEvent: https://revitbootcamp.com/reference/revit-api-primer/
- n8n licence, fair-code: https://www.softivum.com/answers/is-n8n-open-source
- n8n licensing wiki: https://wiki.licenseware.io/wiki/n8n-licensing/
- n8n free/community limits: https://www.ssdnodes.com/learn/is-n8n-free-community-vs-enterprise
