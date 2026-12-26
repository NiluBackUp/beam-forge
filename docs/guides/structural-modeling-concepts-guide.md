# Building Structures — Modeling, Load-Path & Analysis Concepts Guide

*Synthesized from **Dr. G. Kumaran (Professor, Structural Engg. Dept., Annamalai University) — "Building Structures: Modeling and Analysis Concepts"** (98-slide structural engineering reference) and locked directly into Beamforge's Revit 2024 modeling rules.*

---

## 1. Integrated 7-Stage Design Process (Slide 2)
`Conception → Modeling → Analysis → Design → Detailing → Drafting → Costing`
- Bidirectional feedback loop: modeling mistakes propagate directly into analysis, design, detailing, drafting, and costing.
- In Beamforge, **Structural Integrity** begins at **Conception + Modeling** (`1 Intake → 2 Assign → 3 Grids → 4 Structure → 5 QC`).

## 2. Conceptual Decomposition of Every Building (Slides 3–6)
1. **Gravity Load Resisting System (GLRS):** slabs (`S1`), beams/girders (`B1`), columns (`C1`), foundations (`F1`). Carries dead load, live load, cladding loads, creep, shrinkage, and thermal effects vertically down to soil.
2. **Lateral Load Resisting System (LLRS):** moment-resisting frames (`SMRF/IMRF/OMRF`), braced frames, shear walls, dual systems (**~75% shear wall / 25% frame** traditional split), and tubular systems (`H/W > 5`). Resists wind, seismic, soil/liquid pressure, and un-symmetry forces.
3. **Floor Diaphragm (FD):** rigid horizontal plane in the X-Y plane coupling all vertical frames & shear walls through **3 master DOFs** (`rx, ry, rθ`).
   - **BIM Mandate:** All vertical frames at a given story **must share identical floor elevations and baseline datums** — never shift levels or leave floating gaps between stories.

## 3. Gravity Load Transfer Paths (Slides 26–33)
Beamforge enforces a **continuous, unbroken vertical load path** from roof to soil:

| Path Type | Load Transfer Sequence | Typical Beamforge Mapping |
|---|---|---|
| **Single Path (Wall)** | `Slab → Load-Bearing Walls → Footing` | `S1 → W1/W2 → Wall Foundation` |
| **Single Path (Column)** | `Slab → Columns → Footing` (flat slab/plate) | `S1 → C1 → F1` |
| **Dual Path** *(default RC frame)* | `Slab → Beams → Columns → Footing` | **`S1 → B1 → C1 (-15% Z) → F1`** |
| **Mixed Path** | `Slab → Walls` + `Slab → Beams → Walls` | `S1 → W1 + B1 → W1/W2` |
| **Complex Path** | `Slab → Beams/Walls`, `Beams → Beams → Columns` | Multi-tier girder + secondary beam frame |
| **Three-Step Path** | `Slab → Ribs/Joists → Beams → Columns` | Ribbed / joist / waffle floors |

- **Area Load Transfer Modes:**
  - **To Lines:** uniform, triangular, or trapezoidal load on walls/beams.
  - **To Points:** strip/tributary load directly to columns (flat slab).
  - **To Lines & Points:** combined frame + wall/column edges.

## 4. Slab System Behaviors & Framed Openings (Slides 36–38, 65–88)
- **Beam Depth Effect on Slab Moments (Slides 36–38):**
  - Shallow beams (`D ≈ 300 mm` with `T = 200 mm`) push high bending moments toward columns (flat-slab behavior).
  - Deep beams (`D = 500–1000 mm`) stiffen slab edges, producing clean two-way panel action.
- **Area Object Behavior:**
  - **RC Solid Slab (`S1`):** two-way load transfer by default (can be set one-way for plank/strip spans).
  - **Steel Metal Deck:** one-way load transfer (filled, unfilled, or solid deck with shear studs).
  - **Plank (Pre-cast):** one-way load transfer.
  - **Membrane Slab:** tributary load distribution only — **requires real edge beams on every loaded edge**; loads tributary to imaginary edges are ignored.
- **Framed Openings Rule (Slide 85):** Every major slab opening (staircase, lift shaft, duct cutout) **must be framed on all 4 sides with real beams (`B1`)** so gravity loads transfer cleanly around the opening.

## 5. Linked Frames, Finite Element Meshing & Element Compatibility (Slides 15–19, 54–59, 70–76)
- **Element Dimensions:**
  - `1D` **Beam / Column / Truss** (`H, B << L`): 2–3 nodes (`B1`, `C1`).
  - `2D` **Plate / Shell / Membrane** (`T << L`): 3–9 nodes (`S1`, shear walls).
  - `3D` **Solid / Brick**: 6–20 nodes (foundations, thick mats, soil-structure models).
- **Orphan DOF Prevention (Slide 19):** Every frame member must connect cleanly to supporting columns, beams, walls, or footings — **zero floating endpoints, zero unconnected stub beams, zero orphaned nodes**.
- **Linked 2D Frames (Slide 56):** Link elements connect parallel frames (`F1 / F2 / F3`) and shear walls, transmitting **axial + shear force only** (moment released at both ends) to model rigid floor diaphragm coupling.
- **Automatic Floor Meshing (Slides 73–76):** Always place **real beams (`B1`) connecting column-to-column** along every structural grid line so floor panels subdivide into predictable quadrilateral zones.

## 6. Soil–Structure Interface & Substructure (Slides 18, 90–98)
- **Simple Supports:** fixed, pinned, roller (with settlement check).
- **Elastic Supports:** springs using modulus of sub-grade reaction.
- **Full Soil–Structure Model:** 2D plane stress or 3D solid soil block.
- **Beamforge Substructure Rule:**
  - Ground/lowest-level `C1` columns extend **`-15%` of story height** downward (`GROUND LVL → underground`).
  - Rectangular `F1` footings (`Footing-Rectangular.rfa` / `M_Footing-Rectangular.rfa`) snap **top-center flush at each column's extended bottom Z** (*column end IS footing start*).
  - **Transfer Girders (Slides 94–97):** If an upper-story column terminates above an open lobby/ground floor, **a deep transfer beam/girder must sit directly underneath it** — never leave a column floating in air.

## 7. Mark / Size Discipline (Slides 90–92 — 5-Story Walkup Benchmark)
Always keep distinct element sizes under unique marks/types (never mix two thicknesses under one name):
- Columns: `C1` (`0.3×0.8 m`), `C2` (`0.3×0.4 m`)
- Beams: `B1` (`0.25×0.4 m`), `B2` (`0.25×0.5 m`)
- Slabs: `S1` (`0.15 m`)
- Foundations: `F1`, `F2`, … (editable `Mark` in **`4 Structure`** with automatic bulk `Type / Family` sync across identical Marks!)

## 8. Beamforge Workflow Checklist (Before Every Build)
1. **Datum Alignment (FD):** Verify every floor plan maps **by name/role → exact Revit `Level`** (never blind index; skip zoomed detail crops).
2. **Continuous Vertical Load Path (GLRS):** Verify zero empty levels between `GROUND LVL → F.F.L → 1ST → 2ND → TERRACE` (no flying upper floors).
3. **Substructure Anchor:** `C1` built first (`-15%` Z underground extension) → `F1` rectangular footings snapped flush top-center.
4. **Column-to-Column Framing:** Real `B1` beams connect supporting columns at `0/0` offsets; drop parallel slivers `< 2.0 ft`.
5. **Wall & Opening Integrity:** `W1` (`CoreExterior`) before `W2` (`CoreInterior`), collinear overlap dedup with insert re-hosting, `>= 0.90 ft` jamb clearance, `>= 0.50 ft` insert gap, **no exterior doors above ground floor unless balcony overhang exists**.
6. **Solid Clash Verification (`5 QC`):** Run **`Audit Doors & Windows`**, **`Run Solid Clash Check`** (`StructClashCheck` Boolean intersect engine), and **`Isolate Selected 2`** to verify `0` clashes.
