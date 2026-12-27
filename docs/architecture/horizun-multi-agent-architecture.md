# Beamforge Horizun-Inspired Multi-Agent Structural BIM Architecture

> **License Attribution:** The `Reconcile`, `Guard` ("cannot lie" contract), `Rehearsal`, bounded FIFO `Dispatcher`, and typed `Tool Contract` patterns are adapted under the **Apache License, Version 2.0** from [`HorizunGroup/horizun-revit-mcp`](https://github.com/HorizunGroup/horizun-revit-mcp) (**Copyright 2026 Horizun Group**). No external MCP client is required — everything runs natively inside Beamforge's pyRevit extension.

## Core Subsystems

| Subsystem | Module(s) | Responsibility |
|---|---|---|
| **Document Intelligence Engine** | `ACadSharpDwgReader.cs` (MIT), `dwg_adapter.py`, `pdf_adapters.py`, `pdf_datum_extractor.py`, `pdf_sheet_splitter.py` | Reads PDF, binary `.dwg` (`AC1009–AC1032`), and `.dxf` with `$INSUNITS`, Z-ordered PNG previews, `.cad.json` sidecars, distinguishing **measured** vector facts vs **AI-interpreted** raster Vision items. Never invents missing specs. |
| **Tool Contract** | `horizun_tool_contract.py` | Strict typed definitions for all 11 predefined Revit operations + Gemini `functionDeclarations` export. **Arbitrary AI-generated Python execution is disallowed.** |
| **Guard, Rehearsal & Reconcile** | `horizun_reconcile.py`, `horizun_guard.py` | Zero-Revit arithmetic (`NaN`/`Inf`/`-1`/empty-checklist refusal), `SilentRollbackException`, single-use expiring rehearsal tokens bound to `(tool, args SHA-256, docId)`, pre-write checks (level, family type, coordinates, duplicates, zero-length, upper-floor footings), and non-suppressing `WarningCollector`. |
| **Bounded FIFO Dispatcher** | `horizun_dispatcher.py`, `external_event.py` | 16-slot FIFO queue with explicit `QUEUE_FULL` backpressure routing onto Revit's UI thread via `ExternalEvent`. Enforces `Contract → Guard → Rehearsal → Token → Apply → Read-Back Verify → JSONL Execution Log`. |
| **Revit API Execution Engine** | `horizun_revit_tools.py`, `grid_anchored_builder.py`, `revit_builder_v2.py` | Concrete handlers for all 11 typed Revit operations (`ElementId(Int64)`, `OST_Floors` guard, `TransactionGroup`, zero warning suppression). |
| **Multi-Agent AI Orchestra** | `structural_agents.py` | 7 modular agents sharing one canonical model (`Building Model v2.0`) with strict DAG dependencies: **`DrawingReaderAgent → StructuralPlanningAgent → FoundationModelingAgent → ColumnModelingAgent → BeamModelingAgent → SlabModelingAgent → BeamQAAgent`**. |
| **Structural Clash QC** | `clash_checker.py` (`Step 5 QC`) | Full port of `StructClashCheck` (`Set A/B`, 8 colors, `0–250 mm` tolerance slider, colored isometric 3D view, `BF_CLASH_MARKER` cubes, `JoinGeometry`/soffit auto-resolve + automatic re-check, manual `View` & `Reviewed`). |

## All 11 Typed Tool Contract Operations

1. `read_drawing_data` — extract PDF/DWG/DXF provenance, measured vs AI-interpreted facts, ambiguous items
2. `get_revit_levels` — read live Revit levels (`ft` + `m`)
3. `get_revit_grids` — read live Revit X/Y grids (`ft` + `m`)
4. `find_family_types` — query loaded types by `BuiltInCategory`
5. `find_structural_family_types` — grouped Foundations, Columns, Beams, Walls, Floors (`OST_Floors`)
6. `create_foundations` — guarded/rehearsed F1 creation (lowest level only)
7. `create_structural_column` — guarded/rehearsed C1 creation (load-path continuity)
8. `create_structural_beams` — guarded/rehearsed B1 creation (column-face trimmed)
9. `create_structural_floor` — guarded/rehearsed S1 creation (closed loops, `OST_Floors`)
10. `create_element_alignment` — grid alignment, constraint & dependency checks
11. `verify_model_changes` — mandatory post-commit read-back + verbatim Revit warnings

## Streamlined 5-Step Workflow (No Clutter)

`1 Intake (PDF / DWG / DXF)` → `2 Assign` → `3 Grids & Levels` → `4 Structure (Define types mm + Grouped Extract & Build + Inspect)` → `5 QC (Colored 3D Clash View + Auto-Resolve + Manual Review)`
