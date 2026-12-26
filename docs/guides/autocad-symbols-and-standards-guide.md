# AutoCAD Symbols & CAD Standards Guide (Beamforge Reference)

> Concise, structured reference for AutoCAD / AIA / US National CAD Standard (NCS) layer naming, linetypes, lineweights, poché/hatch conventions, and architectural/structural plan symbols — mapped directly to Beamforge **Structure Phase 1** type codes and extraction rules.

## 1. Sources & Reference Status

| Source | Coverage | Status |
| :--- | :--- | :--- |
| **AIA CAD Layer Guidelines / US National CAD Standard (NCS) & UDS** | Discipline/group layer taxonomy, plotting lineweights, linetypes, and symbol hierarchy | Authoritative industry standard |
| **ISO 128 (Technical Drawings)** | Metric line-width progression ($1:\sqrt{2}$ ratio: `0.13`–`0.70 mm`) and thick-to-thin contrast | Authoritative international standard |
| **User-shared Google Drive PDF** (`ilide.info-architectural-symbols-pr_774e80294bd63a1530e39df4dce5fe28.pdf`, 34 pp., *Construction Plan Symbols*) | Architectural plan symbols (pp. 1–2), material hatches (pp. 14–19, 22–25), doors & windows (pp. 26–29), drawing conventions & linework (pp. 30–34); plumbing/HVAC/fire/fixtures (pp. 3–13, 20–21, out of scope for Structure Phase 1) | Publicly accessible; verified via direct download |

---

## 2. AIA / US NCS Layer Guidelines

Layer names follow the hyphen-separated hierarchy:

```text
[Discipline]-[Major Group]-[Minor Group 1]-[Minor Group 2]-[Status]
```

- **Discipline (1–2 chars):** `A` = Architectural, `S` = Structural.
- **Major Group (4 chars):** Primary building system (e.g., `WALL`, `COLS`, `BEAM`, `FNDN`).
- **Minor Group (4 chars, optional):** Sub-classification or function (e.g., `FULL`, `INTR`, `IDEN`, `NOTE`).
- **Status (optional):** e.g., `N` (new), `EXST` (existing), `DEMO` (demolition).

### Core Layers & Beamforge Mapping

| AIA / NCS Layer | Description | Beamforge Code / Role | Phase 1 Notes |
| :--- | :--- | :--- | :--- |
| `A-WALL` (`A-WALL-FULL`, `A-WALL-INTR`) | Full-height exterior walls and interior partitions | `W1` (exterior), `W2` (interior partition) | Separate thickness/size into distinct Revit types (`W1` ext faces outward) |
| `A-DOOR` (`A-DOOR-IDEN`) | Door leaves, frames, swing arcs, and door ID tags | `D1` / `D2` / `D3` | Keep $\ge 0.90\text{ ft}$ jamb clearance from columns |
| `A-GLAZ` (`A-GLAZ-IDEN`) | Windows, glazing frames, and window ID tags | `WIN1` / `WIN2` / `WIN3` | Unique sized types (e.g., `WIN1-36x48`); omit windows colliding with stair runs/landings |
| `A-GRID` | Architectural column/layout centerlines and bubbles | Datum reference | Do **not** synthesize extra structural columns at empty intersections |
| `S-GRID` | Primary structural column grids and axis bubbles | Datum Grids (`A..G`, `1..N`) | Beamforge emits grids strictly from **column-hosting axes only** |
| `S-COLS` | Structural columns (concrete, steel, masonry) | `C1` | Uniform square size matching `W1` thickness; dedupe `min_dist_ft >= 2.8` |
| `S-BEAM` | Structural framing beams, girders, and joists | `B1` | Match beam width to supporting column width; no parallel slivers `< 2.0 ft` |
| `S-SLAB` | Floor/roof structural slabs and decks | `S1` | Structural slab boundary per level |
| `S-FNDN` | Footings, foundation walls, grade beams, pile caps | `F1` | Ground floor (`levelElevationFt <= 0.1`) only: 1:1 per column, flush at Top of Footing; **zero** footings on upper floors |
| `A-ANNO-NOTE` | General plan notes, keynotes, and callout text | Non-geometric annotation | Parse for level/height/scale cues; never convert into model geometry |

---

## 3. Lineweights & Linetypes (NCS UDS / ISO 128)

### Standard Plotted Lineweights

| Line Weight (mm) | NCS UDS Name | Typical Architectural / Structural Use |
| :--- | :--- | :--- |
| **0.13 mm** | Extra Fine | Dense hatching, fine grid lines, micro-annotation *(avoid if plotting half-size)* |
| **0.18 mm** | Fine | Dimension lines, extension lines, leader lines, grid bubbles, light hatching |
| **0.25 mm** | Thin | Hidden/dashed lines, centerlines, minor components, cut-material thin fills |
| **0.35 mm** | Medium | Standard text/annotations, door swing arcs, window frames, secondary framing |
| **0.50 mm** | Wide | Primary cut elements: cut walls (`W1`/`W2`), structural columns (`C1`), section cut lines |
| **0.70 mm** | Extra Wide | Heavy structural steel/foundation profiles, property boundaries, major sheet borders/titles |

### Standard Linetype Conventions

| Linetype | Visual Pattern | Architectural / Structural Meaning | Extraction Guidance |
| :--- | :--- | :--- | :--- |
| **Continuous (Solid)** | `────────────` | Visible object edges, cut wall/column outlines, finished boundaries | Primary geometry boundaries |
| **Hidden / Dashed** | `─ ─ ─ ─ ─ ─` | Overhead beams (`B1`), soffits, elements below slab (footings `F1`), future or demolition work | Check context note/layer; dashed lines in floor plans frequently mean **overhead beam** or **footing below** |
| **Centerline (Dash-Dot)** | `── ─ ── ─ ──` | Column/wall axes, structural grid lines, symmetry lines, projections, existing elevation datum | Use for grid alignment & tagged reference/detail lines (`C1`/`W1` centrelines) — never ordinary model lines |
| **Phantom (Dash-Double-Dot)** | `── ─ ─ ── ─ ─` | Property/boundary lines, alternate positions, adjacent structures | Exclude from building shell walls |
| **Break Line** | `──/\/──` | Shortens long continuous walls, beams, corridors, or stairs on sheet | Never treat the zig-zag glyph as a wall corner or stair step |
| **Match Line** | `──◐──` | Sheet-split boundary (shaded half shows the active side considered) | Indicates partial plan; do not close an exterior wall polygon across a match line |

### Dimension Line Terminations

Standard plan dimensions (per PDF p. 34) use extension lines paired with consistent tick marks: **45° slash** (most common architectural), **arrow**, **dot**, or **accent tick**. Ignore dimension lines and extension lines when detecting walls or columns.

---

## 4. Architectural & Structural Drafting Symbols

| Symbol | Visual Form & Standard Notation | Purpose & Reading Rule | Beamforge Structure Phase 1 Action |
| :--- | :--- | :--- | :--- |
| **Column / Grid Bubble** | Circle containing a letter (`A`, `B`, `C`) or number (`1`, `2`, `3`) attached to a dash-dot line | Coordinate system locating structural columns and load-bearing walls | Anchor datum grids strictly to **column-hosting axes** |
| **Level / Datum Tag** | Circle with alternating filled/blank quadrants (target) + dashed horizontal line + elevation (e.g., `100'-0"`, `±0.00`) | Vertical benchmark for finished floor, Top of Footing, or structural slab elevation | Extract floor-to-floor elevations; distinguish ground vs upper floors |
| **Point Elevation** | Crosshair `+` + elevation value (boxed = new/required, unboxed = existing) | Spot elevation on plan or site | Informational / calibration context |
| **Building / Wall Section Callout** | Circle split horizontally (`Section # / Sheet #`, e.g., `AA / A-6` or `2 / A-4`) with filled arrow/triangle pointer on a heavy cut line | Shows where a vertical cut is taken and the viewing direction | Ignore cut line as wall/beam; use as sheet cross-reference |
| **Detail Callout Bubble** | Circle split horizontally (`Detail # / Sheet #`, e.g., `3 / L-5`, `5 / A-8`) tied to a box or loop on the plan | Points to a magnified construction detail | Ignore graphic outline; do not confuse with a column |
| **Elevation Marker** | Diamond/circle with directional filled triangle(s) and sheet ref (e.g., `1,2,3,4 / A-5`) | Indicates viewpoint direction for interior or exterior elevations | Non-structural annotation |
| **Door Swing & Door Tag** | Straight door leaf + thin 45°/90° swing arc; tag in oval or circle (e.g., `05`, `123B` using subscript for multiple doors per room) | Shows opening width, hinge side, swing direction, and schedule link | Map opening to `D1`/`D2`/`D3`; ignore swing arc for wall length |
| **Door Types (Plan)** | Single/exterior/interior swing, double-action, bifold, pocket sliding, bypass sliding, accordion, sliding glass (PDF pp. 27–29) | Differentiates door operation in frame, brick veneer, masonry, and interior partitions | Treat wall break as opening; keep jamb clearance $\ge 0.90\text{ ft}$ |
| **Window Tag & Types** | Hexagon containing letter/code (e.g., `A`, `E`); parallel glazing line(s) in wall break (double-hung, casement, slider, fixed, awning/hopper) | Links plan window symbol to window schedule (`WIN1/2/3`) | Cut host wall opening; verify no stair run/landing collision |
| **Partition Type Tag** | Diamond or triangle containing number (e.g., `5`) touching a wall | Links wall segment to partition assembly schedule | Helps distinguish `W1` exterior vs `W2` interior partition |
| **Stair UP / DN Arrow** | Parallel tread lines + diagonal break line + straight centerline arrow with `UP` or `DN` and riser/tread note (e.g., `Up 17R`, `11-1/2 T`) | Vertical circulation direction, riser count, and tread depth | Extract stair run/landing for `StairsEditScope`; suppress colliding windows |
| **North Arrow** | Circle with `N` and shaded/pointed indicator (**Project North** on floor plans, typically lower right; **Magnetic North** angled line on site plans only) | Orients building relative to site/plan sheet | Reference only; never rotate calibrated coordinates implicitly |
| **Revision Marker** | Revision cloud + small triangle containing revision number (e.g., `△2`) | Flags post-issue drawing changes | Ignore cloud geometry during CV wall/column detection |
| **Leader / Note Arrow** | Straight line (not curved) touching target object + circled note number (`③`) or note text | Links text callouts to specific elements | Read text if it gives wall thickness, column size, or beam depth |
| **Room / Space Number** | Rectangle/box (e.g., `1302`) and oval for ceiling height (`10'-0"`) or equipment number (`354`) | Identifies rooms and heights (not structural objects) | Ignore box outline for column/footing detection |

---

## 5. Material Hatch & Poché Standards

Standard cut fills (NCS UDS + PDF pp. 14–19, 22–25):

| Material | Plan / Section Indication | Typical Structural / Arch Element |
| :--- | :--- | :--- |
| **Solid Poché (Black / Dark Gray)** | Solid fill inside cut boundaries | Primary structural walls (`W1`), concrete/masonry columns (`C1`), cut cores |
| **Concrete (Cast-in-Place / Precast)** | Scattered triangles + dots (stipple/aggregate) | Columns (`C1`), beams (`B1`), slabs (`S1`), footings (`F1`) |
| **Concrete Block (CMU)** | Parallel diagonal hatching with paired lines / block joints | Load-bearing masonry walls, foundation walls |
| **Brick / Masonry** | Uniform 45° diagonal lines (common) or staggered brick joints | Exterior brick veneer / masonry walls (`W1`) |
| **Structural Steel** | Wide-flange (`I`/`H`) or channel profile; solid or closely spaced cross-hatch at small scale | Steel columns (`C1`), steel beams (`B1`) |
| **Wood / Stud Framing** | Wood-stud boxes with cross-diagonals or paired lines | Frame exterior walls, interior partitions (`W2`) |
| **Glass / Glazing** | Unfilled gap with 1–3 thin parallel lines in wall break | Windows (`WIN1/2/3`), curtain/glazed openings |
| **Insulation (Batt / Rigid)** | Continuous looping zig-zag (batt) or cross-hatch/grid (rigid board) | Wall cavity layers — do **not** inflate structural core thickness |
| **Earth / Gravel / Fill** | Alternating grouped diagonal strokes (earth) or small circles (porous fill/gravel) | Below-grade sections around `F1` footings |

> **Beamforge CV Rule:** Never use rigid fixed luminance cutoffs or hard-coded pixel thickness tolerances when detecting poché walls. Adapt thresholds to the drawing's dominant poché histogram peak and scale collinear wall-merging tolerances relative to `AvgThicknessPx`.

---

## 6. Beamforge Structure Phase 1 Checklist

1. **In scope:** Walls (`W1`, `W2`), columns (`C1`), beams (`B1`), slabs (`S1`), footings (`F1`, ground floor only), doors (`D1–D3`), windows (`WIN1–WIN3`), stairs (`UP`/`DN` runs & landings), and column-hosting datum grids (`S-GRID`).
2. **Out of scope (ignore during extraction):** Plumbing piping/fixtures, HVAC/AC piping, fire protection/sprinklers, electrical, landscape symbols, furniture, finishes, and revision clouds.
3. **Reference geometry:** Keep extracted wall centrelines and column center points as tagged, hideable, one-click-deletable reference/detail lines (`A-GRID` / `S-GRID` style) — never ordinary model lines that pollute schedules.
4. **Anti-hallucination checks:**
   - Do **not** treat circular detail callouts, north arrows, section bubbles, or room/equipment tags as columns (`C1`).
   - Do **not** treat door swing arcs or break lines as wall segments.
   - Do **not** invent footings (`F1`) on upper floors (`levelElevationFt > 0.1`).
   - Always verify calibration (`worldFt = (imagePx - originPx) / pixelsPerFoot`) before mapping symbol dimensions to Revit types.
