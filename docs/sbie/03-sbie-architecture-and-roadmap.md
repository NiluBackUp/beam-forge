# Structural BIM Intelligence Engine (SBIE) — Architecture & Phased Roadmap

## 1. Guiding Principle
**Maximize accuracy, reliability, traceability, and engineering usefulness — NOT agent count.**
All 12 conceptual agent responsibilities map cleanly onto Beamforge's existing **7-agent Horizun orchestra** + deterministic pure-Python engines (`structural_graph.py`, `sbie_ir_and_ids.py`, `sbie_source_validator.py`) without duplicating LLM calls or creating conflicting element definitions.

## 2. Six-Layer Modular Architecture

| Layer | Purpose | Key Beamforge Modules |
|---|---|---|
| **Layer 1: Input Ingestion** | Separate DWG/DXF (`ACadSharp`) and PDF (vector-preserving + raster/OCR) pipelines producing normalized drawing sheets & coordinates | `ACadSharpDwgReader.cs`, `DrawingIntakeClassifier.cs`, `pdf_sheet_splitter.py`, `dwg_adapter.py`, `pdf_adapters.py` |
| **Layer 2: Drawing Interpretation** | Deterministic bay-array grid extraction (`0.0 mm` error), Vision schema extraction, legends, symbols, multi-view cropping | `pdf_datum_extractor.py`, `structural_bridge.py`, `pdf_input_study.py` |
| **Layer 3: Structural Knowledge Engine** | Foundations, columns, beams, slabs, shear walls, datums, BIMForum LOD 300 / ACI 318 rules (geometry separate from design calcs!) | `engineering_knowledge.py`, `structure_type_catalog.py`, `config/civil-engineering-glossary.json`, `docs/guides/guide.md` |
| **Layer 4: Structural Relationship Graph** | Directed graph (`SUPPORTS`, `FRAMES_INTO`, `SUPPORTED_BY`, `ASSOCIATED_FOUNDATION`, `BELONGS_TO_LEVEL`, `ON_GRID`, `CONTAINS_OPENING`), global coordinates, orphan/floating/duplicate detection, topological order | **`structural_graph.py` (Phase 1 — Implemented)** |
| **Layer 5: BIM Intermediate Representation + IDS** | Versioned strict JSON IR, buildingSMART IDS checks, configurable scale-relative tolerances, **5-state status model** (`modeled`, `modeled_unverified`, `awaiting_confirmation`, `failed`, `not_in_source`), zero silent defaults | **`sbie_ir_and_ids.py` (Phase 1 — Implemented)**, `building_model_schema.py`, `contracts/building-model.v2.schema.json` |
| **Layer 6: Revit Execution & Validation** | Bounded FIFO `ExternalEvent` dispatcher, single-use rehearsal tokens, native Revit builders, library tags, multi-pass clash resolve, automated source-to-model scoring | `horizun_*.py`, `structural_agents.py`, `grid_anchored_builder.py`, `clash_checker.py`, **`sbie_source_validator.py` (Phase 1 — Implemented)** |

## 3. Mapping the 12 SBIE Agent Roles (Zero Redundant Bloat)

| SBIE Role | Mapped Module / Agent | Execution Type |
|---|---|---|
| 01 Drawing Intelligence | `DrawingReaderAgent` + `ACadSharpDwgReader.cs` + `pdf_sheet_splitter.py` | Vision + deterministic parser |
| 02 Architectural Floor Plan | `DrawingReaderAgent` (plan walls/openings mode) | Vision + `rule_engine.py` |
| 03 Foundation | `FoundationModelingAgent` | Deterministic + Revit API |
| 04 Column | `ColumnModelingAgent` | Deterministic + Revit API |
| 05 Beam | `BeamModelingAgent` | Deterministic + Revit API |
| 06 Slab | `SlabModelingAgent` (`compute_slab_polygon_ft`) | Deterministic + Revit API |
| 07 Grid & Level | `pdf_datum_extractor.py` (`accumulate_grids_from_bays`) | Vision bays + deterministic sum |
| 08 Structural Reasoning | `StructuralPlanningAgent` + `structural_graph.py` | Pure deterministic graph DAG |
| 09 Revit Execution | `horizun_dispatcher.py` + `horizun_revit_tools.py` | Single FIFO `ExternalEvent` queue |
| 10 BIM QA | `BeamQAAgent` + `clash_checker.py` + `sbie_source_validator.py` | Solid check + read-back scoring |
| 11 Research & Knowledge | `docs/sbie/` + `engineering_knowledge.py` | Versioned knowledge store |
| 12 Plugin Engineering | `tests/` + `Beamforge.Tests` + `guide.md` | Automated CI/playtest loop |

## 4. 14-Step Dependency Order (Enforced by `structural_graph.py`)
`1 Ingestion → 2 Scale & Units → 3 Grids → 4 Levels → 5 Foundations → 6 Columns → 7 Beams → 8 Slab Boundaries → 9 Structural Walls → 10 Relationship Resolution → 11 IR/IDS Validation → 12 Revit Execution → 13 Model Inspection → 14 Source-to-Model Comparison`

## 5. Phased Implementation Roadmap (Prioritized by Accuracy & Reliability)

- **Phase 1 (Implemented on `sbie/phase1-foundation`):**
  - `structural_graph.py` (Layer 4 graph, integrity checks, topological order, IPy2.7-safe)
  - `sbie_ir_and_ids.py` (Layer 5+7 strict IR + IDS rules + 5-state model + IDS XML exporter)
  - `sbie_source_validator.py` (Layer 8 precision/recall/F1/MAE metrics + corrective action generator)
  - `tests/test_sbie_core.py` (8 comprehensive test groups)
- **Phase 2 (Next — High Impact):**
  - Native **vector PDF geometry extractor** (PdfPig/iText-free managed C# or CPython `pypdf`/content-stream parser in Backend so vector PDFs never lose linework/text coordinates).
  - Fix `DrawingIntakeClassifier.cs` academic cover-page (`"scan to open on studocu"`) and course-code (`"SECTION: CE III-3B"`) false positives.
  - Optional CPython 3 sidecar for **PaddleOCR** (Apache-2.0) on rotated dimension chains + **Docling** (MIT) on general notes/schedules PDFs.
- **Phase 3 (Quality & Interoperability):**
  - Compact SBIE Validation Dashboard panel tab showing Precision/Recall/MAE, 5-state counts, IDS pass/fail, and human review approval queue.
  - Optional **IfcOpenShell / IfcTester** (LGPL-3.0+ sidecar) auditing exported `.ifc` against SBIE-generated `.ids` XML.
  - Structured benchmark corpus split strictly by `projectId` (rectangular, chamfered/L-shape, multi-story, slab openings, offset grids, vector PDF, scanned PDF, DWG).
