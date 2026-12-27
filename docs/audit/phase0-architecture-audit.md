# Phase 0 — Beamforge Architecture & Reference Audit

## 1. Current Beamforge Architecture & What to Keep

Beamforge already has a clean layered core:

- **Desktop / Backend (`net8.0` / `net8.0-windows`)**: `src/Beamforge.Core`, `src/Beamforge.Backend`, `src/Beamforge.Desktop`, `src/Beamforge.Installer` — zero third-party NuGet dependencies in `Beamforge.Core.csproj`.
- **Revit Shell (pyRevit / IronPython 2.7 on Revit 2024 / `.NET Framework 4.8`)**: `revit/Beamforge.extension/lib/beamforge/` with thread-safe `ExternalEvent` bridge (`external_event.py`), 4-step panel (`panel_ui.py`, `wizard_ui.py`), datum CSV bus (`datum_csv_bus.py`), elements CSV bus (`elements_csv_bus.py`), and single-transform module (`transform.py`).
- **Keep as-is:**
  - `transform.py` (`worldFt = (imagePx - originPx) / pixelsPerFoot`)
  - `external_event.py` (`ExternalEvent` + `IExternalEventHandler` queue keeping UI thread off Revit API)
  - `family_loader.py` (official `.rfa` loading + IronPython 2.7 `Element.Name.__get__` safety)
  - `shared_params.py` (`BF_ID`, `BF_Code` parameters)
  - `engineering_knowledge.py` (live guide/glossary/RFI context loader; cold load `19.73 ms`, warm `0.00 ms`)
  - `pdf_input_study.py` / `pdf_sheet_splitter.py` / `pdf_datum_extractor.py` (AI classifies & reads only — never calls Revit API)
  - `structural_bridge.py` (multi-provider Vision fallback + pre-build sanity checks)

## 2. Reference Repo License & DLL Hygiene

| Repo | License | Allowed Usage | Excluded |
|---|---|---|---|
| `josephteh97/mcc-amplify-v5` | **No `LICENSE` file in root** | Architectural/behavioral spec reference **only** — independent clean-room reimplementation | Do **NOT** copy source code verbatim |
| `ian-quinn/manicotti` | **The Clear BSD License** (`Copyright (c) 2020 Yikun`) | Adapt C# concepts/helpers keeping copyright & license notice | Do **NOT** use/copy `Manicotti/Resources/lib/TD_*.dll` (Teigha DLLs) |

## 3. Feature Mapping (`Source → Target | Strategy`)

| Capability | Reference Concept | Beamforge Target Module | Strategy |
|---|---|---|---|
| Canonical versioned JSON model | `mcc-amplify-v5` recipe + provenance | `contracts/building-model.v2.schema.json` + `building_model_schema.py` | **New (clean-room)** |
| Grid/scale from vector labels & dims (no silent defaults) | `mcc-amplify-v5` `grid_detector.py` (`dominant_label_run`, modal bay dim) | `rule_engine.py` | **Rewrite (clean-room, zero Revit dep)** |
| Enlarged-plan → overall-plan matcher | `mcc-amplify-v5` `enlarged_plan_extractor.py` (affine residual <= 1 px) + `cross_page_mapper.py` | `rule_engine.py` | **Rewrite (clean-room)** |
| Column pair / off-grid / duplicate flagger | `mcc-amplify-v5` `columns/pair_policy.py` + `intelligence/cross_element_validator.py` (**flag only, never silent delete**) | `rule_engine.py` | **Rewrite (clean-room)** |
| Teigha-free DWG/DXF ingestion & layer mapping | `manicotti` `SelectLayer.cs` / `RegionDetect.cs` / `CmdSketchDWG.cs` (behavior spec only) + `AutoCadPlanParser.cs` | `docs/specs/dwg-adapter-behavior-spec.md` + `dwg_adapter.py` + `AutoCadPlanParser.cs` | **Adapt spec (Teigha-free)** |
| Closed-loop floor boundary extraction | `manicotti` `RegionDetect.cs` curve shatter/loop detection | `rule_engine.py` + `dwg_adapter.py` | **Adapt (pure geometry, IronPython-safe)** |
| Revit warning collector (**never suppress**) | `manicotti` `Util/FailureCollector.cs` (BSD) + `mcc-amplify-v5` `revit_warning_handler.py` (spec) | `revit_builder_v2.py` | **Adapt `FailureCollector` (reject `FailureSwallower`)** |
| `TransactionGroup` + 1 `Transaction` per category | Clean-room Revit 2024 best practice | `revit_builder_v2.py` | **New (replaces ad-hoc `tx` blocks)** |
| Review UI (flagged/blocked/assumptions/warnings) | User Review Gate | `review_ui.py` (wired into pyRevit panel) | **New** |
| PDF Vector vs Scan Adapters | `mcc-amplify-v5` vector/raster split (spec) + `LocalPdfRenderer.cs` | `pdf_adapters.py` | **Rewrite wrapper around existing PDF tools** |

## 4. Target Revit & .NET Version Gaps

| Component | Target Runtime | Gap / Implication |
|---|---|---|
| Revit 2024 API | `.NET Framework 4.8` (`net48`) | Incompatible directly with `net8.0` assemblies |
| pyRevit extension | `IronPython 2.7` on `net48` | No f-strings, no `nonlocal`, no `dataclass`, no `typing` syntax; use `Element.Name.__get__`, `clr.Reference`, `t.daemon = True` |
| `Beamforge.Core` / `Backend` | `net8.0` | Communicates over localhost JSON; share contracts via JSON Schema (`contracts/*.schema.json`) |
| `Beamforge.Desktop` / `Installer` | `net8.0-windows` | Cannot host RevitAPI in-process |
| `manicotti` (ref) | `net48` / Revit 2022 + `TD_Mgd_3.03_9.dll` | Teigha DLLs strictly banned; Revit 2022→2024 API minor diffs (`ElementId.Value` vs `.IntegerValue`, `Floor.Create`) |
| `mcc-amplify-v5` `RevitAddin` (ref) | `net48` / Revit 2023 | Uses `Newtonsoft.Json` (`Private=false`); Beamforge stays pyRevit/IronPython 2.7 with zero extra C# add-in |

**Mitigation:** Implement the **Rule Engine**, **Schema Validator**, and **DXF Adapter** in portable Python compatible with both **IronPython 2.7** (inside Revit 2024) and **CPython 3** (automated tests), using `contracts/building-model.v2.schema.json` as the single versioned contract shared with `Beamforge.Core`.

## 5. Measured Latency & Slowness Root Causes

Direct measurements taken against this repo and live Revit 2024 (`pid: 14380`, `Project2`):

| Bottleneck | Measured Evidence | Root Cause | Fix Phase |
|---|---|---|---|
| Uncached `FilteredElementCollector` scans | **`30.45 ms` per `WhereElementIsElementType()` call** (636 types); `0.54–1.75 ms` per category collector; **28 collector sites** (`builder.py`: 12, `grid_anchored_builder.py`: 8, `pdf_stack_setup.py`: 8) | Repeated full-model scans per element/group instead of building a single per-run cache | Phase 4 (`revit_builder_v2.py`) |
| Fragmented transactions & `Regenerate()` | **`10` `Transaction(` blocks**, **`0` `TransactionGroup`**, **`5` explicit `doc.Regenerate()` calls** in `builder.py` alone; `6` in `wizard_ui.py`; `4` in `pdf_stack_setup.py` | Every commit triggers dependency regen + undo journal flush; no atomic group rollback | Phase 4 (`TransactionGroup` + 1 tx/category) |
| Silent warning suppression | **`17` suppression hits** in `builder.py` (`_SuppressWarningsPreprocessor`, `DeleteWarning` at lines 104, 4661, 4905) | Warnings deleted silently, hiding modeling defects until visual failure | Phase 4 (`WarningCollector`) |
| DWG read via `doc.Import` rolled-back tx | `builder.py:4912` opens a full Revit `Transaction` to import DWG just to inspect geometry | Heavy graphics/ACIS import overhead inside Revit API context | Phase 3 (pure DXF parser + native Revit link read) |
| PDF rasterization subprocess | `LocalPdfRenderer.cs` spawns a fresh `powershell.exe` + WinRT reflection per upload | Process cold-start overhead on every multi-page PDF | Phase 6 (separate vector path; cache renders) |
| Knowledge loader (NOT a bottleneck) | Cold `19.73 ms` (`14` files, `111,782` chars), digest `0.99 ms`, warm `0.00 ms` | Already cached in memory | Keep as-is |
