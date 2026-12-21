# Beamforge brief pack

START HERE: 00-START-HERE-marine-pdf-study-build.md plus nsmv-general-arrangement-rev1.pdf, marine study Auto-Run prompt first.

Compiled 20 Dec 2026 from Ikio's messages in this chat.

Contents:
- 00-original-plugin-brief.md — the uploaded brief, extracted as-is
- 01-combined-brief.md — all briefs, workflow, rules and fixes from this chat, compiled in order
- links.md — Drive, Scribd and reference links sent with the briefs

Note: "Rivet" in the original means Autodesk Revit.

## Added 21 Dec 2026
- `05-room-slab-coloring.md` — room slabs coloured and divided, filters mark slabs
- `06-learning-guide-filters-revision-basepoint.md` — Ikio's guide update in his language: filters, revision clouds, base point
- `07-n8n-after-model.md` — n8n only after model creation succeeds, dada's suggestion
- `08-claude-share-read.md` — what the Claude share contains
- `research-filters-revision-basepoint.md` — Revit API research with sources
- `research-n8n.md` — n8n and Revit bridge research with sources
- `beamforge_closed_loop_workflow.json` — 39-node n8n workflow, import later
- `images/` — 7 screenshots: base point, frame, coloured divided slabs, VG filters, base point values

- `09-agent-instructions-21dec.md` — paste-ready agent instructions
- `10-product-n8n-linkage.md` — whole product linkage with n8n, best way
- `research-product-n8n-linkage.md`, `research-revit-product-architecture.md`, `research-bim-orchestration-patterns.md` — linkage research
- `images/README.md` — image context index, each pic checked
- `02-multi-agent-parallel-mode.md`, `03-aluminium-schedule-sheet.md`, `04-sheet-creation-workflow.md` — 6-agent planning and Phase 2 sheet workflows
- `11-reel-claude-fable5-prompt.md` — reel note, instructions/patterns only, no leaked prompt text
- `12-arxiv-text-to-layout.md` — arXiv 2509.00543 Text-to-Layout checked against Beamforge repo: take schema table, deterministic furniture placer, connectivity and validator metrics; never LLM-generated code
- `13-text2bim-research-more.md` — Text2BIM follow-up research: dimension labels as metric constraints, versioned engineering-semantic JSON core, furniture placement order, validator metrics
- `VERIFICATION-5-RUNS.md` — 5 correction/verification runs, 21 Dec 2026
- `14-reel-public-apis.md` — public-apis reel, discovery source only, curated weather/geocoding/elevation/solar candidates, gate each API, never runtime dependency
- `15-public-apis-research-proper.md` — proper docs pass: 5 providers NASA POWER (design climate), PVGIS 6 (solar), Open-Meteo (prototype only, non-commercial), Nominatim (1 req/sec per app, off by default), Open Topo Data (1000/day, testing); endpoints, cache, consent, phase gate, sources
- `16-training-not-cache.md` — learning generalises to similar projects, no memorised coordinates/layouts/client data, test on different project before promotion
