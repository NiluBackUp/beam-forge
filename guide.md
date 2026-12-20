# Beamforge Floor-Plan-to-Revit Guide

This guide defines how Beamforge aligns, extracts, verifies, and builds **Level 0 (`Ground Floor`)** and **Level 1 (`Level 2`)** in Revit 2024 so built walls, doors, windows, columns, beams, and slabs match the uploaded floor-plan images with **zero guessed or assumed wall positions**.

> All paths in this guide are repository-relative (`%LOCALAPPDATA%` for local runtime data). Never store API keys, tokens, or personal machine paths in this file.

---

## 1. Golden Rule: Match the Uploaded Floor Plan Exactly

1. **Never assume wall positions.** Every `W1` exterior wall and `W2` interior partition must trace the actual poché/double-line wall centerline on the uploaded raster/CAD image after calibration (`worldFt = (imagePx - originPx) / pixelsPerFoot`).
2. **Never collapse distinct rooms or skip closet/hallway walls.** If a floor plan has a double-wall closet (e.g., Level 2 `Study` north closet), a short door-jamb stub (e.g., between `Bed1` and `Bed2` doors), or an entry door separating a suite (e.g., `Master Suite`), model those exact walls and doorways.
3. **Never place a door inside a solid wall or omit an ensuite door.** Measure every doorway gap directly between wall jamb pixels; place each door center at the midpoint of the actual opening arc/gap.
4. **Always verify visually on the aligned overlay before building.** Step 3 (`Approve Overlay`) must never be skipped or merged with Analyze or Build.

---

## 2. Calibrated Reference Specifications

### Level 0 — `Ground Floor` (`0'-0"` → `10'-0"`)
- **Source image:** `tests/fixtures/ground-floor-plan.jpg` (`709 × 1050 px`)
- **Expected fixture:** `tests/fixtures/ground-floor-plan.expected.json`
- **Calibration:** `originPx = (14.0, 164.0)`, `pixelsPerFoot = 16.5 px/ft`
- **Wall types & thicknesses:**
  - `W1` Exterior masonry: **`15.0"`** (`BF-CAD-15IN`), 15 segments (`GF-WL-E01..E15`), brick face oriented outward via `Wall.Flip()`, `WALL_KEY_REF_PARAM = CoreExterior`.
  - `W2` Interior partition: **`7.5"`** (`BF-CAD-7.5IN`, exact `E/2`), 11 segments (`GF-WL-I01..I11`).
    - *Note:* `GF-WL-I03` traces the low kitchen counter/breakfast-bar return (`y=9.79 ft`, `x=9.85..13.58 ft`) and is retained in the fixture for Test 14 parity (`11` interior walls).
- **Columns & footings:** Uniform **`15" × 15"`** square columns (`C1`), deduplicated (`min_dist_ft >= 2.8`) keeping outermost exterior columns; 1:1 pad footings (`F1`) snapped flush to `Top of Footing` (`-4'-0"`, offset `0`).
- **Openings:** `7` doors (`D1` front entry, `D-GAR` overhead garage door, `5` `D2` interior doors) + `9` exterior-only windows (`WIN1`/`WIN2`/`WIN3`).
- **Stair:** `GF-STR-01` (`38"` wide, running up toward Level 2 via `StairsEditScope`).

### Level 1 — `Level 2` (`10'-0"` → `20'-0"`)
- **Source image:** `tests/fixtures/level-2-plan.jpg` (`708 × 909 px`)
- **Expected fixture:** `tests/fixtures/level-2-plan.expected.json`
- **Calibration (aligned to Level 0 world origin):** `originPx = (54.0, 129.5)`, `pixelsPerFoot = 16.5 px/ft` (`dx = +40.0 px`, `dy = -34.5 px`, identical `529 px × 729 px` exterior shell, `0.00"` vertical drift across Grids `A–G` and `1–8`).
- **Exterior walls (`W1`, `15.0"`):** `L2-WL-E01..E14` stacked directly above Level 0 exterior axes.
- **Interior walls (`W2`, `7.5"`, pixel-verified against `level-2-plan.jpg`):**
  - `L2-WL-I01` (`x=9.94`): `Bed1` / `Bed2` divider
  - `L2-WL-I02` (`y=13.15`): North bedroom corridor wall (`Bed1` door at `x=11.64`, `Bed2` door at `x=15.21`)
  - `L2-WL-I03` (`x=21.94`): `Bed2` / `Hobbie` closet wall
  - `L2-WL-I04` (`y=19.97`): `Stair` / `Bath1` divider
  - `L2-WL-I05` (`x=9.67`): `Bath1` & `Bath2` east hallway wall (`Bath1` door at `y=21.55`)
  - `L2-WL-I06` (`y=25.97`): `Bath1` / `Bath2` wet wall
  - `L2-WL-I07` (`y=32.73`): `Bath2` / `Master bedroom` wall (`Bath2` ensuite door `L2-DR-07` at `x=5.64`)
  - `L2-WL-I08` (`y=19.97`, `x=22.06..32.64`): `Hobbie` / `Bed3` divider (`Bed3` door at `x=23.82`) — leaves the hallway above `Study`'s closet open as drawn
  - `L2-WL-I09` (`x=13.39`, `y=21.18..31.73`): `Study` & closet west wall (`Study` door at `y=29.36`)
  - `L2-WL-I10` (`x=22.06`, `y=19.97..31.73`): `Study` / `Bed3` divider
  - `L2-WL-I11` (`x=13.45`, `y=9.73..13.15`): `Bed1` / `Bed2` closet jamb partition between the two bedroom doors
  - `L2-WL-I12` (`y=25.97`, `x=9.67..13.39`): `Master Suite` entry doorway wall (`L2-DR-05` at `x=11.45`)
  - `L2-WL-I13` (`y=21.18`, `x=13.39..22.06`): `Hallway` / `Study` closet north wall
  - `L2-WL-I14` (`y=24.76`, `x=13.39..22.06`): `Study` north wall separating `Study` from the central closet
- **Upper-floor structural rules:**
  - **Zero footings** (`footingsOrig = 0, footingsSynth = 0`). Column bases sit on `Level 2` (`10'-0"`), never `Top of Footing`.
  - **Extend only exterior (`W1`-touching) columns** from the floor below — never auto-copy internal center piers (`GF-COL-07`), terrace posts (`GF-COL-04`), or lower-floor doors/windows.
  - Review any opening clearance warnings (`>= 0.90 ft` jamb clearance, e.g., `GF-COL-12` vs `L2-WN-08`).

---

## 3. Beam, Slab & Wall Vertical Stacking (Zero Overlap)

Inside every floor, Beamforge enforces exact vertical seating using the floor's verified `FloorType` thickness (`_resolve_floor_type()` in `revit/Beamforge.extension/lib/beamforge/builder.py`, default `5.0"` → `S1-5IN`):

| Element | Ground Floor (`0'-0"` → `10'-0"`) | Level 2 (`10'-0"` → `20'-0"`) | Rule |
|---|---|---|---|
| Footings (`F1`) | Top flush at `-4'-0"` | **None (`0`)** | Upper floors never synthesize or place footings |
| Columns (`C1`) | `-4'-0"` → `10'-0"` | `10'-0"` → `20'-0"` | Uniform square width matching `W1` thickness |
| Walls (`W1` / `W2`) | `0'-0"` → `8'-7"` | `10'-0"` → `18'-7"` | Top offset `-(slabIn + beamDepthIn) / 12` (`-1.4167 ft`) |
| Beams (`B1`) | `8'-7"` → `9'-7"` | `18'-7"` → `19'-7"` | Dropped by `-actual_slab_thk_ft` (`-0.4167 ft`); top flush under slab |
| Slab (`S1`, `5"`) | `0'-0"` (top) / `-0'-5"` (bot) | `9'-7"` → `10'-0"` (top) | Thickness matched via `_resolve_floor_type()` — **0.00" overlap** |

**Beam framing guarantees:**
- **Floor-scoped IDs:** Synthesized beams and footings carry a floor prefix (`GF-AUTO-BM-*`, `L2-AUTO-BM-*`, `GF-AUTO-FTG-*`) so multi-storey builds never collide or skip beams in `existing_by_bf_id`.
- **No overhangs outside walls:** `filter_unsupported_open_air_beams()` removes open-air beams outside `footprintPoly` with no wall underneath, and both `snap_and_extend_intersecting_beams()` (`snap_tol_ft = 0.85`) and `connect_all_abrupt_beam_ends()` refuse to extend endpoints outside the exterior wall envelope.
- **Full wall-to-beam coverage:** `min_beam_spacing_ft = 0.9` preserves beams over `1.33 ft` bump-out walls, and `_trim_collinear_overlap()` trims partial collinear overlaps instead of deleting whole wall beams.

---

## 4. Clean 4-Step pyRevit Workflow

1. **Upload & Analyze Plan** — Pick the target floor (`Ground Floor` or `Next Floor (1)`), upload the image/PDF/DXF (or load the calibrated fixture), and verify image dimensions update cleanly.
2. **Align Origin / Extend L1 Ext Cols** — Lock calibration (`originPx`, `pixelsPerFoot`) via `Auto-Align` or `2-Pt Calibrate`. On upper floors, run `Extend L1 Ext Cols` and check jamb-clearance warnings before approving.
3. **Approve Overlay** — Inspect **every** exterior wall, interior partition, closet wall, door arc, and window against the background image. Approve once per floor; Steps 1–2 lock after approval.
4. **Think & Build in Revit** — Runs `plan-before-build` (`THINK 1..5`) before any Revit `Transaction`, creates tagged detail lines + datum grids, builds `W1` + `C1`, runs the exterior verify gate, then builds remaining groups (`F1` on L1 only, `B1`, `W2`, `S1`, stair, `D`/`WIN`), and finishes with live `BF_ID` read-back comparison.

---

## 5. Overlay & Build Verification Checklist

- [ ] Every exterior `W1` line sits centered inside its gray poché band with outward brick orientation.
- [ ] Every interior `W2` partition (including closet walls, jamb stubs, and suite entry walls) matches the drawing's room layout — zero missing walls, zero furniture lines promoted to walls.
- [ ] Every door sits inside its actual doorway gap (check `Bath1`, `Bath2` ensuite, `Master Suite`, `Study`, `Bed1`, `Bed2`, `Bed3`).
- [ ] Every window sits on an exterior wall (`>= 0.90 ft` clear of columns and clear of stairs).
- [ ] Beams sit directly beneath the slab (`0.00"` overlap), over walls (`0` open-air overhangs), with `0` cross-floor `AUTO-BM` skips (`readbackMismatches = 0`).
- [ ] Upper floors have **`0` footings** and all column bases on the upper level.
