# Revit 2024 Grids, Levels & Automated PDF Datum Study Guide

> **Purpose:** Consolidated research reference combining **official Autodesk Revit 2024 API & BIM standards**, **academic PDF/CAD-to-BIM extraction papers & theses**, and **Beamforge's production invariants** for `Step 3 — Grids & Levels Study`.

---

## 1. Official Autodesk Revit 2024 API & BIM Standards

### Levels (`Level` : `DatumPlane`)
- **3D vs 2D Extents:** `DatumExtentType.Model` (global 3D) vs `DatumExtentType.ViewSpecific` (per-view 2D). Read/set via `GetDatumExtentTypeInView(DatumEnds.End0|End1, view)`, `SetDatumExtentType(end, view, mode)`, and `SetCurveInView(mode, view, curve)`. Always guard with `CanBeVisibleInView(view)`.
- **Black vs Blue Level Heads:**
  - **Blue** = attached to at least one `ViewPlan` (`FloorPlan`, `StructuralPlan`, or `CeilingPlan`), appears in Project Browser, acts as a double-click hyperlink.
  - **Black** = reference datum only (no attached plan view). Turn black → blue via `ViewPlan.Create(doc, viewFamilyTypeId, levelId)`.
- **Key `BuiltInParameter` flags (64-bit enum in Revit 2024):**
  - `LEVEL_HEAD_TAG` (Type, `ElementId`): Level head symbol family (e.g., `Level Head - Circle.rfa` / `Level Head - Target.rfa`).
  - `LEVEL_IS_BUILDING_STORY` (Instance, `1`/`0`): Marks a level as a Building Story (vs reference datum like ceiling or parapet screen).
  - `LEVEL_IS_STRUCTURAL` (Instance, `1`/`0`): Marks a level as Structural.
  - `LEVEL_RELATIVE_BASE_TYPE` (Type): `0` = Project Base Point (Relative), `1` = Survey Point (Shared).

### Grids (`Grid` : `DatumPlane`)
- **Bubbles & Tag Family:** Per-view visibility via `ShowBubbleInView(DatumEnds.End0|End1, view)` / `HideBubbleInView(...)`. Grid bubble symbol lives on `GridType` via `BuiltInParameter.GRID_HEAD_TAG` (e.g., `Grid Head - Circle.rfa`).
- **3D Vertical Extent & Level Intersection (Critical!):** Grids are 3D planes. A Grid only appears on a FloorPlan if its vertical 3D extent **physically intersects** that Level's elevation. Always call `Grid.SetVerticalExtents(min_level_z - margin, max_level_z + margin)` so every Grid spans past **below-grade levels** (e.g., `-17'-10"`) and roof screens (`+28'-10"`).
- **Close-Bay Bubble Elbows:** Use `AddLeader(DatumEnds, view)` → `GetLeader(...)` → adjust `Leader.Elbow` → `SetLeader(...)` when adjacent grid bays are tighter than bubble clearance (`< 3.0 ft`, e.g., `9→10 = 2'-0"`, `B→A = 2'-4"`, `C→B = 2'-8 1/2"`).
- **Scope Boxes & Propagation:** `DATUM_VOLUME_OF_INTEREST` clips Grids both horizontally and vertically. Use `GetPropagationViews(sourceView)` + `PropagateToViews(...)` to copy 2D extents/bubbles across parallel views.

### Best-Practice Revit Setup Sequence
1. **Units** (`SpecTypeId.Length` via `doc.SetUnits` inside `ExternalEvent`) & Project Info.
2. **Origin / Coordinates** (keep geometry near Internal Origin; align Project Base Point to Grid `A-1` or `F-1`).
3. **Levels** (create/name vertically from Elevation sheets, anchor `0'-0"` at Grade, set `LEVEL_IS_BUILDING_STORY`, attach `ViewPlan`s so floor heads are **blue**).
4. **Datum Vertical Extents** (`[min_level_z - 3 ft, max_level_z + 3 ft]`).
5. **Grids** (draw orthogonal axes with exact sheet bubble names `1..N`, `A..Z`, load `Grid Head - Circle.rfa`, call `SetVerticalExtents` + `ShowBubbleInView`, flag close-bay elbows `< 3.0 ft`).
6. **View Visibility** (check Annotation Categories, View Range, Scope Boxes).
7. **Underlay Overlay** (place scaled floor-plan PDFs aligned at corner origin *after* datums are locked).

---

## 2. Research Papers, Theses & CV/OCR Methods

- **Talebi-Kalaleh & Mei (Aug 2026),** *"Structural Plan-to-Model Conversion with Deterministic Geometry and Guarded Agentic Vision-Language Refinement"* (`arXiv:2608.17237`): Defines structural grids as dash-dot chains anchored by labeled bubbles; extracts deterministic geometry first and restricts VLMs to ambiguous symbols/annotations.
- **PlanSight (Dec 2026, `arXiv`):** Multi-sheet construction drawing grounding for columns and grid lines across architectural/structural sets.
- **Dori & Wenyin Liu (*MDUS* / *Sparse Pixel Vectorization*, IEEE PAMI 1999; GREC/IAPR):** Collinear grouping of fragmented dashed/dash-dot strokes (`(ρ, θ)` tolerance + gap bridging + periodicity analysis) to separate grid axes from walls and hidden lines.
- **Zhao et al. (*Automation in Construction*) & Gimenez et al.:** Hough Circle Transform / contour circularity (`4πA/P²`) and lightweight detectors for circular/hex/square bubbles, single-character OCR post-correction (`O↔0`, `I↔1`), and vector/symbol level-marker mapping.
- **Open-Source Reference Patterns (no GPL/copyleft code copied):** `NdevTools`, `IMM-Tools`, `Line-detection-in-Engineering-drawing`, `open-bim-suite` (`IfcGridAxis` / `IfcBuildingStorey`).

---

## 3. Mandatory Engineering Invariants Enforced in Beamforge

1. **Horizontal Grid Chain Checksum:** `Σ(bay_i) = max(posFt) − min(posFt)` (computed dynamically, never hardcoded).
2. **Vertical Level Datum Checksum:** `Σ(ΔZ_story) = Z_top − Z_bottom` (anchored at Grade = `0'-0"`, negative below grade).
3. **3D Grid-to-Level Intersection:** `grid_Z ⊇ [min_level_Z − 3.0 ft, max_level_Z + 3.0 ft]`.
4. **Close-Bay Elbow Flag:** Every adjacent grid bay `< 3.0 ft` is flagged as **`Elbow (<3ft)`** in **Step 3 — Grids & Levels**.
5. **Building Story vs Datum Flag:** `LEVEL_IS_BUILDING_STORY = 1` for Floor/Roof Plan levels (**blue** marker), `0` for Ceiling/Screen reference datums (**black** marker).
6. **Multi-Sheet Alignment:** Register multi-floor sheets using locked origin transforms (`worldFt = (imagePx - originPx) / pixelsPerFoot`) and named grid intersections.
