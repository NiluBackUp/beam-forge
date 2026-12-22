# Beamforge Reference Guide: Models, Drawings, Datasets, Similar Projects

Built 2026-12-20 for Ikio / Beamforge. Updated 2026-12-23 after the source licence audit
(`licence-audit-2026-12-23.md`, `licence-audit.csv`). Free-only rule: no paid APIs, no paid datasets.
Licence rule: MIT/Apache-2.0/BSD/CC BY 4.0 sources may be used with attribution;
GPL/AGPL/LGPL, non-commercial, research-only and unlicensed sources are reference only.
Never copy code or data from reference-only sources. Never train on CC BY-NC data.
Beamforge keeps 100% synthetic Beamforge-owned projects and read-only repo fixtures
for decision-model training; no external dataset rows are downloaded, held, or cached.

## How Beamforge should use references (locked architecture)

1. Deterministic CV geometry from calibrated pixels (OpenCV-style poché detection).
2. Free AI semantic classification only (Gemini Flash default, Groq, OpenRouter,
   Z.ai, local Ollama Qwen2.5-VL). AI never invents coordinates.
3. Laya offline decision gate for ambiguity, user selector below threshold.
4. Human approval on aligned overlay, BF_ID idempotent build, live read-back.
5. Every approved plan exports training pairs. Own data compounds; public data
   is only for benchmarking and pretraining experiments.

## Tier 1: Labelled floor-plan datasets (benchmark + research training)

| Dataset | Size | Labels | Licence | Beamforge use |
|---|---|---|---|---|
| CubiCasa5K | 5,000 plans | SVG polygons, 80+ categories: walls, doors, windows, rooms, furniture | CC BY-NC-SA 4.0 | Wall/opening segmentation benchmark. Marketing style, not CAD symbols. |
| FloorPlanCAD | 15,663 CAD crops | Every vector line tagged, 30-35 classes, instance ids | CC BY-NC 4.0 annotations | Symbol spotting, door/window classes. Crops, not whole sheets. |
| ArchCAD-400K | 413,062 chunks / 5,538 drawings | 27 categories incl columns, beams, doors, windows, axis lines | CC BY-NC 4.0, gated HF | Largest CAD set. Structural categories match Beamforge codes. |
| CVC-FP | 123 scanned plans | SVG polygons walls/rooms/windows/doors + relations | CC BY-NC 4.0 | Small, 4 drawing styles. Good style-robustness test. |
| RPLAN | ~80,000 plans | Room layouts, raster+vector | On request, no redistribution | Layout reasoning only. Do not ship derived data. |
| ResPlan | 17,000 plans | Vector-graph walls/doors/windows/balconies, room connectivity | Data CC BY 4.0, code MIT (audited 2026-12-23) | Commercial-safe with attribution, but not used; Beamforge keeps synthetic-only training data. No rows copied. |
| Swiss Dwellings | 45,000 apartments | Geometry + sun/view/noise per room | CC BY 4.0 | Commercial-safe. Layout/geometry pretraining. |
| MSD (Modified Swiss Dwellings) | subset | Load-bearing walls + columns annotated | CC BY-SA 4.0 | Column/wall structural labels. Directly relevant. |
| AECV-Bench | 131 drawings | Counts + OCR/QA answers, no positions | None stated | VLM counting benchmark only. |
| Synthetic furnished floorplans (HF) | 200k rows | Node captions, walls/windows/doors | Check dataset card | Caption/classification pretraining. Synthetic. |

Full catalogue of 109 construction drawing sources with licences and traps:
sources/construction-drawing-sources.csv (from AimadLakSD/construction-drawing-datasets).

## Tier 2: Similar open-source projects (study, do not copy blindly)

| Project | What | Licence | Learn |
|---|---|---|---|
| Chunling1/OpenBIM-FloorPlan-AI | Floor plan segmentation walls/windows/doors, mask to IFC, local PyTorch/ONNX, annotation tool, synthetic benchmarks | MIT | Closest cousin. Segmentation + IFC export + annotation loop. README in sources/. |
| JouleDown/BimDown | Plain-text BIM: CSV tables + GeoJSON per level, CLI validate/render/SQL, IFC import, Revit add-in, agent skill | MIT | Agent-editable BIM format. Normalized JSON design. README in sources/. |
| ReverseZoom2151/harnessbim | Text-to-IFC agentic harness, IfcOpenShell/Bonsai, checker suite as reward | Apache-2.0 | Verification-as-reward, backend-agnostic IFC. |
| joeylukoji/archlux | Repairs generative floor plans, corpus table Swiss/MSD/CubiCasa/RPLAN | Apache-2.0 | Plan repair rules, dataset handling. |
| pyrevitlabs/pyRevit | Revit RAD environment, IronPython/CPython, CLI, Routes | GPL-3.0 | Shell Beamforge already uses. Extension patterns. |
| DynamoDS/DynamoRevit | Dynamo for Revit nodes | Apache | .dyn generation reference. |
| jeremytammik/RevitSdkSamples | Autodesk Revit SDK samples | Check repo | Wall.Create, Level.Create, Grid.Create, StairsEditScope patterns. |
| oakplank/RevitMCP | pyRevit MCP server, 46 tools over live Revit | Check repo | MCP tool design vs Beamforge MCP server. |
| EverseDevelopment/ZoidbergAI.Addin | In-Revit AI prompt shell (tutorial) | MIT | Shell pattern only. Never arbitrary AI Python. |
| awesome-aeco/Awesome-AECO | Curated AECO open-source list | Check repo | Discovery index for BIM/IFC/CAD/Revit/AI tools. |
| OpenAEC-Foundation/open-bim-suite | IFC/Revit/DWG viewer, floor plan export, MCP server | LGPL-3.0 | Viewing/export, MCP driving. |

## Tier 3: Free models (semantic layer + local)

| Model / provider | Access | Use |
|---|---|---|
| Gemini Flash (full, not Lite) | Free tier, existing key | Default semantic classifier. Verified live 19/22 walls, 15/15 openings. |
| Groq Qwen vision | Free tier, no card, 30 req/min, 1000/day | Second opinion / fallback. |
| OpenRouter :free vision (Gemma, Nemotron VL) | Free, 50/day no credits | Third opinion. Rotating lineup, check before use. |
| Z.ai GLM-4.6V-Flash | Listed free | Vision fallback. |
| Ollama Qwen2.5-VL 7B | Local, ~5GB, 16GB RAM | Fully offline extraction/classification. |
| Ollama Qwen2.5-VL 3B / MiniCPM-V | Local, lighter | Low-spec offline fallback. |
| Laya (local) | Offline, already on laptop | Typed decision gate: choice/score, calibrated probability. Not vision. |
| Windows.Media.Ocr | Built into Windows, offline | Dimension/room/tag OCR. Already in Beamforge. |

## Tier 4: Drawing/model references for Phase 2 (architecture)

- United-BIM architectural drawing set reference (already shared by Dada).
- Multi-storey section + furnished 3D plan references (already in pack).
- Tagging style Drive reference: still unverified, contents unknown, do not invent.
- house_3.dwg: DWG structural plan source of truth example, parse layers/blocks.
- Revit US Imperial family library already in repo: curated subset only, SHA-256,
  never download whole library, MIT does not cover Autodesk content.

## Training data strategy (what actually makes Beamforge perfect)

1. Own approved pairs first: every approval exports JSONL (already built).
   Target hundreds of own plans across styles: Indian RCC, US wood frame,
   masonry, apartment, villa. Own data has no licence trap.
2. Public NC datasets only for: benchmark suites, segmentation pretraining
   experiments, failure-mode discovery. Keep them out of shipped artifacts.
3. Commercial-safe sets (Swiss Dwellings CC BY, MSD CC BY-SA) for any
   training that might ship. Respect share-alike.
4. Synthetic generation: render plans from Beamforge's own normalized JSON
   with varied styles/thicknesses/noise, exact ground truth free. This is
   the scalable path: generator + CV detector + classifier loop.
5. Active learning: Laya low-confidence and provider-disagreement cases go
   to user selector; answers become training pairs automatically.
6. Benchmark every change on: ground-floor fixture, CubiCasa sample,
   CVC-FP styles, own approved set. Report matched/missed/extra/max/mean
   per category. No regression ships.

## Licence traps summary

- CubiCasa5K, FloorPlanCAD, ArchCAD-400K, CVC-FP: non-commercial.
- RPLAN: request-only, no redistribution, no derived dataset shipping.
- FloorPlanCAD drawings copyright not owned by authors.
- pyRevit GPL-3.0: Beamforge MIT covers own code only.
- Autodesk families/templates: not relicensed by Beamforge.
- Free API tiers: rate limits change, models deprecate (2.5 Flash lesson),
  verify model before extraction, fallback chain always on.
- Gemini free tier content may be used to improve Google products:
  warn users before sending client plans.

## Files in this pack

- REFERENCE-GUIDE.md: this guide.
- catalog.csv: curated sources with URL, type, licence, use, priority.
- sources/construction-drawing-sources.csv: 109-source catalogue.
- sources/*-readme.md: README snapshots of closest projects.
- download-references.ps1: Windows script to clone Tier 2 repos shallow
  and print dataset download pages. Downloads nothing paid, nothing NC
  automatically; dataset zips are manual after licence read.
