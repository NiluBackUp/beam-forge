# SBIE Phase 0 — Existing Beamforge Architecture & Environment Audit

**Date:** 2026-12-28
**Baseline Branch:** `main` (`c81ac7f` + verified uncommitted Session 15–17 upgrades)
**Development Branch:** `sbie/phase1-foundation`
**Scope:** Full 20-point inspection of Beamforge prior to Structural BIM Intelligence Engine (SBIE) upgrades.

---

## 1. Existing Environment Inventory (20-Point Audit)

| # | Area | Current State | Status |
|---|---|---|---|
| 1 | Plugin folder structure | `revit/Beamforge.extension/lib/beamforge/` — 41 Python modules (`~18,000` lines), synced to `%LOCALAPPDATA%\Programs\Beamforge\revit\...` | Working |
| 2 | pyRevit extension config | Single pyRevit panel inside Revit 2024; IronPython 2.7 runtime (no `f-strings`, no `nonlocal`, `Element.Name.__get__`, `ElementId(Int64)`) | Working |
| 3 | Python scripts & dependencies | Pure stdlib + .NET CLR (`System.Drawing`, `System.Net.HttpWebRequest`, WPF); CPython `CPY3123` used for headless tests | Working |
| 4 | C# projects & assemblies | 6 `.csproj` projects: `Beamforge.Core` (`ACadSharp 3.8.67`, MIT), `Beamforge.Backend` (ASP.NET Core on `127.0.0.1:8765`), `Beamforge.Desktop`, `Beamforge.Installer`, `Beamforge.Tests`, `AssetGen` | Working |
| 5 | Gemini API implementation | `pdf_datum_extractor.py` + `structural_bridge.py`: `temperature: 0`, strict `responseSchema`, `responseMimeType: application/json`, TLS 1.2, hard-quota `429` failover (`gemini-3.5-flash-lite` / `gemini-3.1-flash-lite`), `1.5s` pacing, SHA-256 disk cache (`%LOCALAPPDATA%\Beamforge\vision-cache\`) | Working |
| 6 | Current AI prompts | Grounded via `engineering_knowledge.py` (14 guides/glossary/RFI manifest). Recently upgraded with `_BAY_ARRAY_PROMPT` (zero LLM mental addition, setback exclusion) and polygonal slab/void + mid-bay `W2` instructions | Working |
| 7 | Symbol library | `config/civil-engineering-glossary.json`, `docs/guides/pdf-input-study-guide.md`, `config/phase-rules.json` | Working |
| 8 | DWG & PDF ingestion | **DWG/DXF:** `ACadSharpDwgReader.cs` (pure managed C#, zero Teigha, Model Space sheet-frame slicing `CadSheetSlice`, outlier rejection `0.5%..99.5%`, clean MText decoding, `.cad.json` + `.cadtext.txt` sidecars). **PDF:** `LocalPdfRenderer` (Windows raster) + offline Windows Media OCR batch script + `pdf_sheet_splitter.py` (multi-view auto-cropper) | Working (PDF vector extraction incomplete) |
| 9 | Geometry extraction | Vision-driven grid/element extraction + `dwg_adapter.py` (Teigha-free DXF) + `rule_engine.py` (zero-Revit rules). **Gap:** vector PDFs are still rasterized before Vision instead of preserving vector primitives! | Partial |
| 10 | Revit API integrations | `grid_anchored_builder.py`, `builder.py` (5,117 lines legacy), `revit_builder_v2.py` (TransactionGroup + 1 Tx/category + `_DocCache` + non-suppressing `WarningCollector`), `horizun_revit_tools.py` | Working (legacy/v2 overlap) |
| 11 | Family & type selection | `structure_type_catalog.py`: unit-matched `English\US` (metric) vs `English-Imperial\US` (imperial) discovery, per-type-mark `ComboBox` (`C1/C2`, `B1/B2`, `S1/S2`, `F1/F2`), sized type duplication (`C1-300x450`), library tag auto-loading (`load_library_tag_symbols`) | Working |
| 12 | Grid & level generation | `pdf_datum_extractor.py` deterministic bay-array accumulation (`0.0 mm` error verified on `E..A × 1..5`), `datum_csv_bus.py`, `pdf_stack_setup.py`. **Gap:** academic/Studocu cover pages can still fool `DrawingIntakeClassifier.cs` (`"SECTION: CE III-3B"` classified as section sheet) | Working (classifier edge case) |
| 13 | Structural element placement | `grid_anchored_builder.py`: `-15%` extended `C1` + flush `F1` footing top-center, column-face-to-column-face wall slicing (`slice_wall_segment_around_columns`), `DisallowWallJoinAtEnd` at column ends, smart beam-soffit wall stop (`-500 mm` normal / `0.0` short plinth), polygonal `S1` slab + stair void cutouts, mid-bay `W2` partitions | Working |
| 14 | JSON schemas & data structures | 5 schemas in `contracts/` (`building-model.v2.schema.json`, `extraction.schema.json`, `bridge-job.schema.json`, `element.schema.json`, `parameter.schema.json`) + `building_model_schema.py` + CSV buses (`datum_csv_bus.py`, `elements_csv_bus.py`). **Gap:** no global element relationship graph, no buildingSMART IDS checks, no 5-state validation summary | Partial |
| 15 | Error handling | `horizun_guard.py` (`SilentRollbackException`, single-use rehearsal tokens), `revit_builder_v2.py` non-suppressing `WarningCollector`, `compute_safe_wall_level_span` clamp guard | Working |
| 16 | Logging & debugging | `%LOCALAPPDATA%\Beamforge\horizun-exec-log.jsonl`, `bridge.log`, in-panel log box, SQLite `beamforge.db` | Working |
| 17 | Existing test cases | 6 Python suites (`test_building_model_v2`, `test_dwg_adapter`, `test_horizun_orchestrator`, `test_rule_engine`, `test_structure_type_catalog`, `test_v2_pipeline_e2e`) + `Beamforge.Tests` (`65 passed, 0 failed, 1 blocked` when Revit open) | Working (no graph/IDS/source-vs-model metrics tests yet) |
| 18 | Revit document interaction | Bounded 16-slot FIFO `ExternalEvent` dispatcher (`horizun_dispatcher.py`, `external_event.py`), `TransactionGroup` rehearsal rollback, `Inspect` (`ElementId(Int64)` → `ShowElements` → `ZoomAndCenterRectangle` → `SetElementIds`) | Working |
| 19 | Plugin UI & workflow | Sleek 5-step sidebar (`1 Intake`, `2 Assign`, `3 Grids`, `4 Structure`, `5 QC`, `Settings`, collapsed `More`, `Exit`). **Note:** `panel_ui.py` (3,391 lines) and `wizard_ui.py` (3,309 lines) are monolithic | Refactor candidate |
| 20 | Model validation capabilities | `clash_checker.py` (multi-pass Set A/B Boolean solid clashes, tolerance slider, colored 3D view, `DirectShape` markers, `Auto-Resolve`), `horizun_reconcile.py` (quantity read-back). **Gap:** lacks automated precision/recall/MAE source-to-model comparison and graph-level structural dependency checks | Partial |

---

## 2. Key Technical Limitations & Risks

1. **PDF Vector Geometry Loss (High):** `LocalPdfRenderer` rasterizes all PDFs to PNGs before Vision; native PDF vector linework/text coordinates are discarded instead of fused with OCR/Vision.
2. **Monolithic UI & Legacy Builder Coexistence (Medium):** `builder.py` (5,117 lines), `panel_ui.py` (3,391 lines), and `wizard_ui.py` (3,309 lines) carry duplicated logic alongside the cleaner v2 (`revit_builder_v2.py`) and `grid_anchored_builder.py` modules.
3. **Cover-Page / Course-Code Classifier Confusion (Medium):** `DrawingIntakeClassifier.cs` can mistake academic cover pages (`"2ND Floor"`) for floor plans and class metadata (`"SECTION: CE III-3B"`) for structural sections.
4. **Vision Rate Limits & Scale Sensitivity (High):** Free-tier Gemini daily quotas require persistent disk caching and multi-model failover; Vision models still benefit from dedicated deterministic post-processing (e.g., `accumulate_grids_from_bays`, `slice_wall_segment_around_columns`).
5. **Lack of Formal Graph, IDS & Source-vs-Model Metrics (High):** Existing CSV buses store flat element tables without explicit dependency edges (`SUPPORTS`, `FRAMES_INTO`, `ASSOCIATED_FOUNDATION`), machine-readable IDS checks, or quantified precision/recall/coordinate-MAE scoring.
6. **IronPython 2.7 Package Constraint (Architectural Constraint):** Third-party C-extension Python packages (`pydantic`, `networkx`, `ultralytics`, `paddleocr`, `docling`, `ifcopenshell`) **cannot** run directly inside Revit 2024's IronPython 2.7 host — they must either run in a **CPython 3 sidecar / Backend service** or have **pure-Python zero-dependency equivalents** inside `lib/beamforge/`.

---

## 3. Dependency Map & Keep / Refactor / Replace Matrix

```text
[1 Intake / Backend C#]          [2 Assign / Split]              [3 Grids & Levels]
ACadSharpDwgReader.cs  ───┐      pdf_sheet_splitter.py  ───►     pdf_datum_extractor.py
DrawingIntakeClassifier ──┴─►    pdf_input_study.py              datum_csv_bus.py
                                                                        │
[4 Structure / SBIE Core]                                               ▼
structure_type_catalog.py ──► elements_csv_bus.py ──► structural_graph.py (NEW)
structural_bridge.py      ──► sbie_ir_and_ids.py (NEW) ──► sbie_source_validator.py (NEW)
                                       │
[5 Execution / Horizun]                ▼
horizun_tool_contract.py ──► horizun_guard.py ──► horizun_dispatcher.py ──► horizun_revit_tools.py
structural_agents.py (7 agents)                                            grid_anchored_builder.py
                                                                           clash_checker.py
```

| Module Group | Decision | Rationale |
|---|---|---|
| `ACadSharpDwgReader.cs`, `DrawingIntakeClassifier.cs` | **KEEP & ENHANCE** | Verified zero-Teigha binary `.dwg` reader (`5/5` A1 sheets); add cover/class-section filter + vector PDF parser sibling |
| `pdf_datum_extractor.py`, `datum_csv_bus.py`, `pdf_sheet_splitter.py` | **KEEP** | Verified `0.0 mm` grid accuracy via deterministic bay-array accumulation |
| `structure_type_catalog.py`, `grid_anchored_builder.py`, `clash_checker.py` | **KEEP** | Verified unit-matched libraries, tags, polygonal slabs, column-face slicing, smart beam-soffit stops, multi-pass clash resolve |
| `horizun_*.py`, `structural_agents.py`, `external_event.py` | **KEEP & EXTEND** | Solid Apache-2.0 contract/guard/rehearsal/FIFO dispatcher foundation — extend rather than duplicate into 12 separate LLM agents |
| `building_model_schema.py`, `rule_engine.py`, `revit_builder_v2.py` | **KEEP** | Clean v2 schema & Clear-BSD warning-safe builder |
| `builder.py` (5,117 lines) | **REFACTOR (Incremental)** | Retain working legacy paths while migrating callers cleanly to `grid_anchored_builder` + `revit_builder_v2` |
| `panel_ui.py` / `wizard_ui.py` | **REFACTOR (Incremental)** | Extract reusable SBIE dashboards cleanly without breaking Steps `1–5` |
| Flat CSV-only validation | **REPLACE / AUGMENT** | Add `structural_graph.py`, `sbie_ir_and_ids.py`, and `sbie_source_validator.py` |
