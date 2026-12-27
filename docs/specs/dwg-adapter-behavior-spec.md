# Teigha-Free DWG / DXF Adapter — Behavior Specification

> **License & Clean-Room Notice:** This specification describes *behavioral requirements only*, informed by the public README/behavior of `ian-quinn/manicotti` (Clear BSD License, `Copyright (c) 2020 Yikun`) and Beamforge's existing `AutoCadPlanParser.cs`. **No Teigha / ODA DLLs (`TD_*.dll`) are used, linked, copied, or redistributed.**

## 1. Supported Inputs & Zero-Teigha Strategy

| Input Format | Ingestion Path | External DLL Required? |
|---|---|---|
| ASCII / Binary `.dxf` | `ACadSharpDwgReader.cs` (MIT, pure managed C#) + pure Python parser (`dwg_adapter.py`, IronPython 2.7 + CPython 3) | **None** (no Teigha) |
| Binary `.dwg` (`AC1009–AC1032`) | **`ACadSharpDwgReader.cs`** (`ACadSharp 3.8.67`, MIT License, pure managed C# — reads layers, `$INSUNITS`, nested `INSERT` blocks, `TEXT`/`MTEXT`/`DIMENSION`, generates Z-ordered Vision-ready PNG preview + `.cad.json` vector sidecar). Falls back to Revit 2024 native `ImportInstance` + `GraphicsStyle` reader via `ExternalEvent` only if needed. | **None** (zero Teigha `TD_*.dll`!) |

## 2. Units & Scale Rules

1. Read `$INSUNITS` directly from the DXF `HEADER` section:
   - `1` = inches (`1/12` ft)
   - `2` = feet (`1.0` ft)
   - `4` = millimeters (`1/304.8` ft)
   - `5` = centimeters (`1/30.48` ft)
   - `6` = meters (`1/0.3048` ft)
2. If `$INSUNITS` is `0` (unitless) or missing: **DO NOT silently assume feet or millimeters.** Set `scale.status = "blocked_missing_scale"` and emit a `reviewIssue` requiring user confirmation or grid-dimension derivation.

## 3. Supported Entities & Geometry Normalization

- `LINE`: start `(10, 20)` → end `(11, 21)`, layer `(8)`.
- `LWPOLYLINE`: vertex list `(10, 20)` pairs, closed flag bit `1` in `(70)`. Split into segments; closed rectangular/polygonal loops on slab/floor layers become `slabs[].boundaryFt`.
- `CIRCLE` / `ARC`: center `(10, 20)`, radius `(40)`, angles `(50, 51)` — round columns or door swings.
- `INSERT`: block name `(2)`, insertion `(10, 20)`, rotation `(50)`, scale `(41, 42)` — columns/doors/windows.
- `TEXT` / `MTEXT`: string `(1)`, position `(10, 20)` — grid bubbles, column marks (`C1`, `H-C2`), dimensions (`400x400`), slab thickness notes.

## 4. Layer Mapping Contract (AIA / ISO / Common CAD)

Case-insensitive substring matching (user-overridable per project):

| Target Category | Default Layer Tokens |
|---|---|
| `grid` | `S-GRID`, `A-GRID`, `GRID`, `AXIS` |
| `column` | `S-COL`, `S-COLS`, `STR-COL`, `COL`, `COLUMN`, `PIER` |
| `beam` | `S-BEAM`, `S-FRAM`, `STR-BEAM`, `BEAM`, `GIRDER` |
| `wall_exterior` | `A-WALL-EXTR`, `A-WALL`, `S-WALL`, `WALL-EXT`, `WALL` |
| `wall_interior` | `A-WALL-INTR`, `A-WALL-PART`, `WALL-INT`, `PARTITION` |
| `slab` | `S-SLAB`, `A-FLOR`, `SLAB`, `FLOOR` |
| `footing` | `S-FNDN`, `S-FOOT`, `FNDN`, `FOOTING`, `FOUNDATION` |
| `door` | `A-DOOR`, `DOOR` |
| `window` | `A-GLAZ`, `A-WIND`, `WINDOW`, `GLAZ` |
| `text` | `TEXT`, `ANNO`, `TAG`, `DIM`, `LABEL` |

## 5. Closed-Loop Floor / Slab Detection (Clean-Room Behavior)

1. Collect closed `LWPOLYLINE` loops on `slab` layers (first vertex ≈ last vertex within `0.02 ft`, or flag `closed=True`).
2. Compute signed shoelace area; discard degenerate loops (`area < 1.0 sq ft`).
3. Classify outer boundary (largest containing loop) vs inner void loops (strictly contained inside outer boundary, e.g., stair/lift shafts) via ray-casting point-in-polygon.
4. Preserve raw loops in `slabs[].boundaryFt` and `slabs[].voidsFt` with `sourceSheet`, `confidence`, and `assumption`.

## 6. Provenance & Blocking Guarantees

- Every entity emitted into `Building Model v2.0` records:
  - `sourceSheet`: input sheet ID
  - `confidence`: numeric `[0, 1]`
  - `assumption`: exact text or `null`
  - `reviewStatus`: `confirmed | flagged | blocked`
- Missing column/beam/wall/slab/footing sizes are **never** silently invented — they are emitted as `null` with `reviewStatus: "blocked"` and an entry in `reviewIssues`.
- Footing entities emitted from non-`foundation_plan` / non-`schedule` sheets are blocked by the Rule Engine (`FOOTING_MISSING_FOUNDATION_SOURCE`).
- Revit native `ImportInstance` layer extraction (for binary `.dwg`) reads **only** `GraphicsStyle.GraphicsStyleCategory.Name` visibility/geometry without any third-party Teigha DLLs.
