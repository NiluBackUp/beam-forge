# Beamforge Autonomous Structural Modeling Guide

> **Brand-new device guarantee:** This guide contains **generalized architectural and structural modeling rules only**. It contains zero project-specific PDF names, zero hard-coded coordinates, zero machine paths, and zero API keys. Any fresh Beamforge installation can read this guide + `config/phase-rules.json` and process an unseen multi-sheet PDF, DXF/DWG, or raster plan autonomously.

## Phase 0 — Setup & Unit Standard
1. Confirm the active unit standard before extraction (`us-imperial`, `imperial`, or `metric-mm`). Convert metric sheet dimensions (`mm`) explicitly into Revit internal feet (`1 ft = 304.8 mm`) when targeting a US Imperial template.
2. Load only verified families from the open Revit project or configured `REVIT_LIBRARY_DIR`. Never invent missing family symbols or mix metric and imperial families inside `config/families.json`.
3. Ask for (or read from sections/elevations) total storeys, floor-to-floor heights, and level elevations. Create Revit `Levels` matching input datums.
4. Keep **Structure Phase 1** clean (grids, levels, footings, columns, beams, walls, slabs, openings, stairs, datum tags) until **Architecture Phase 2** (furniture, fixtures, finishes, curtain walls, detailed schedules, sheets) is explicitly requested.

## Phase 1 — Autonomous Drawing Intake & Calibration
1. Render every PDF page locally to non-zero PNGs (`Windows.Data.Pdf`, `$ErrorActionPreference = "Stop"`, reject 0-byte outputs).
2. Read every rendered page with offline OCR (`Windows.Media.Ocr`) **before** classifying.
3. Classify each sheet autonomously using multi-tier evidence:
   - Learned user overrides (only actual role changes are saved to memory).
   - Explicit section titles (`building/cross/longitudinal/wall/stair section`) **before** generic level/room keyword matches.
   - Elevation vertical datum stacks (`Roof Line` + `Ceiling` + `Foundation` datum labels) → `elevation`, **never** buildable `foundation`.
   - Room legends and floor-plan phrases → buildable `ground_plan` / `upper_plan` / `second_floor_plan`.
   - Schedules, title/cover sheets, combined multi-level sheets, and 3D views → non-buildable context/reference.
4. Require **explicit locked calibration** (`worldFt = (imagePx - originPx) / pixelsPerFoot`) per sheet. Reject mismatched `(imageWPx, imageHPx)` calibration before running CV or AI extraction. Never invent silent scale defaults.
5. Wall extraction order:
   - Use primary neutral-grey poché detector with scale-relative tolerances.
   - If a color-filled Revit sheet yields `0` poché walls, run the color-stripped double-line thin-line fallback (`TrimNonColorOverhangs` + room-fill adjacency filter **before** collinear merging) to strip overhangs, grids, legends, and callout leaders.

## Phase 2 — Deterministic Build Sequence (Per Floor)
1. **Datum init:** Create `Levels` and `Grids` strictly from **column-hosting axes only** (zero orphan grids, zero extra columns at empty intersections).
2. **Approve once on aligned overlay** before any Revit `Transaction`.
3. **Exterior shell first:** Build `W1` exterior walls + `C1` columns (`C1` square size matches `W1` exterior thickness). Run the **verify gate** — stop before interior work if it fails.
4. **Wall orientation & slicing:**
   - Compute closed exterior footprint from **raw un-sliced** walls.
   - Flip `W1` exterior walls via `Wall.Flip()` so exterior face points outward (`Wall.Orientation`), then set `WALL_KEY_REF_PARAM = WallLocationLine.CoreExterior`.
   - Slice walls cleanly at every column face (`DisallowWallJoinAtEnd` only at column-touching ends; `AllowWallJoinAtEnd` at wall-to-wall corners).
   - Never share one `FamilySymbol` name across two thicknesses or sizes (`W1-10in`, `W2-5in`, `C1-10x10`, `B1-10x12`, `F1-60x60`, `WIN1-36x48`).
5. **Remaining structural elements:**
   - **Foundations (`F1`/`F2`):** Ground floor **only** (`levelElevationFt <= 0.1`), 1:1 centered under every column, column base flush to `Top of Footing` (`offset = 0`). **Upper floors NEVER have footings.**
   - **Beams (`B1`):** Placed along column tops at the upper level (`0/0` offsets), width matched to supporting column width, parallel slivers `< 2.0 ft` dropped, free ends extended to perpendicular beam/column support (drop unsupported stubs).
   - **Interior walls (`W2`):** Thinner than exterior (`default W2 = 5 in` when `W1 = 10 in`), tops attached to beam soffit (`upperLevel - beamDepthFt`).
   - **Openings (`D1–D3`, `WIN1–WIN3`):** Doors `7'-0"` head height on interior/exterior host walls; windows on exterior walls with consistent sill height (`4'-0"` default) and `>= 0.90 ft` jamb clearance from columns. Omit windows colliding with a staircase run/landing.
   - **Floor slabs (`S1`):** Sits flush on top of beams below (zero beam/slab overlap). Per-room slabs support sunken wet-area offsets (`bath` / `toilet` / `wc` depressed `5–10 in`, default `-5 in` when specified) with confirmation-gated boundary edits synced back to Beamforge.
   - **Stairs (`STR`):** Use `StairsEditScope` imported from `Autodesk.Revit.DB` outside normal `Transaction` blocks; cut matching upper slab opening.
6. **Multi-floor stacking:**
   - Clear previous-floor overlay/elements when switching floors.
   - Align upper-floor origin to Level 1 exterior walls before building.
   - Extend **only** exterior (`W1`-touching) columns upward from the floor below — never auto-copy interior piers, canopy posts, or lower-floor openings.

## Phase 3 — Mandatory Validation & Read-Back Gate
Run after every phase before continuing:
- Check wall-to-column face endpoints (zero walls passing through column cores).
- Check opening-to-column jamb clearance (`>= 0.90 ft`) and opening-vs-opening overlap.
- Check zero upper-floor footings (`levelElevationFt > 0.1`).
- Check interior vs exterior thickness hierarchy (`W2 < W1`).
- Flag blockage walls inside room circulation as review items — **never delete without explicit user confirmation**.
- Run live Revit read-back compare by `BF_ID` against approved extraction (`disconnected == 0` required).

## Phase 4 — Visibility, Graphics, Pin/Unpin & Live Sync
- Map free-text prompts to **strict whitelisted JSON action patches** — never generate or execute arbitrary Python code.
- Always require explicit confirmation before executing `hide`, `unhide`, `isolate`, `reset_vg`, `set_display_style` (`Wireframe`/`HiddenLine`/`Shading`/`ShadingWithEdges`/`ConsistentColors`/`Realistic`), `pin`/`unpin`, `swap_type`, `set_slab_offset`, `update_slab_boundary`, or destructive `remove_detail_lines`.
- Fetch available families/types **directly from the active Revit document** before offering type swaps.
- Sync live Revit edits (`BF_ID`, family, type, pinned, hidden, slab offset, boundary polygon) back into Beamforge SQLite so both environments stay aligned.

## Phase 5 — Revit 2024 / IronPython 2.7 & Safety Rules
- Never access bare `.Name` on Revit `Element` / `ElementType` — use `family_loader.get_element_name()` / `set_element_name()`.
- Always use `clr.Reference[Family]()` for `LoadFamily`, `OfCategoryId(ElementId)` for `ElementId` category filters, and set `t.daemon = True` after creating `threading.Thread`.
- Every long run must emit progress + heartbeats, support cancel, and end in `succeeded`, `failed-with-reason`, or `cancelled`.
- When learning from errors, record the root cause and generalized rule in `lessons-learned.md` — never edit test fixtures to hide bugs.

## Roof Closure, Column Flushness & Vertical Load-Path Invariants (Mathematical Rules)
- **Uniform Column Size (Exterior & Interior):** Every structural column on a floor shares **one** square size $b_c = d_c = \min(t_{W1})$ (never mix `15×15` vs `10×10` or `9×12` vs `10×10`).
- **Zero Exterior Column Protrusion:** After grid snapping (tight `snap_tol_ft = 0.40`), clamp every column center $(x_c, y_c)$ inside the outer `W1` wall face bounds:
  $$x_c \in [x_{\min} - t_{W1}/2 + b_c/2,\; x_{\max} + t_{W1}/2 - b_c/2], \quad y_c \in [y_{\min} - t_{W1}/2 + b_c/2,\; y_{\max} + t_{W1}/2 - b_c/2]$$
  Target protrusion $\delta = 0.00\text{ in}$.
- **Vertical Load-Path Continuity (Upper Floors → Lower Floor):**
  - Snap every upper-floor exterior `W1` wall centerline within `1.20 ft` onto its matching lower-floor `W1` wall centerline (zero stepped horizontal facade ledge).
  - Snap every existing upper-floor column within `1.50 ft` of a lower-floor column **exactly** onto $(x_{\text{lower}}, y_{\text{lower}})$ (target eccentricity $e = \sqrt{(x_u - x_l)^2 + (y_u - y_l)^2} = 0.00\text{ in}$, hard limit $\le 0.6\text{ in}$).
  - Extend every missing lower-floor **exterior** (`W1`-touching) column intersecting the upper-floor exterior wall envelope straight upward at exact $(x_{\text{lower}}, y_{\text{lower}})$ — **never** leave a building corner unsupported with zero column, and **never** extend lower-only wing columns into open air.
- **Zero Roof Spacing Gaps & Zero Overshoot:**
  - Compute outer roof bounds from **dominant longest perimeter `W1` segments** (never raw `Min/Max` over stray ticks).
  - Match flush architectural elevations with `overhangFt = 0.0` beyond outer `W1` wall face (`+t_{W1}/2`), `slopePct = 0.0` (flat — zero wedge gap), and `ROOF_LEVEL_OFFSET_PARAM = -0.45 ft`.
  - Lower exposed L-wing roofs tuck their wall-junction edge **`>= 1.25 ft`** (`>= 1.5 * t_W1`) inside the upper floor envelope (`uy1 - 1.25`, `uy0 + 1.25`, `ux1 - 1.25`, `ux0 + 1.25`).
  - Always attach exterior `W1` wall tops flush to `top_level` (`top_off_ft = 0.0`) so zero bright concrete band shows beneath the roof; union overlapping collinear wall spans and snap `W1` endpoints tight to perpendicular corners.
  - Default `window sillIn = 36.0 in` when missing, clamping window head below `floor_ht - 1.30 ft` so beams never cut across glazing.
