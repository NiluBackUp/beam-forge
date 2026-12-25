# Beamforge Architecture Phase 2 Guide (Lessons from Live G+4 Build)

> **Purpose:** Generalized Architecture Phase 2 rules for adding **facades, cladding, louvers, window surrounds, chajjas, Toposolid site, boundary walls, landscape planting, entourage, furniture, sections, schedules, and sheets** cleanly **over a locked structural model** — without altering base structure or introducing clashes/warnings.
>
> **Companion guide:** [guide.md](guide.md) (Structure Phase 1) and [sketch2bim-2510-20838-guide.md](sketch2bim-2510-20838-guide.md) (`arXiv:2510.20838` two-phase pipeline).

---

## 1. Lock Structural Layout First
- Architecture Phase 2 is **strictly additive**: never move, resize, or delete base structural columns, beams, walls, slabs, or openings.
- All base structural elements remain **intact in schedules** (`BF Column Schedule`, `BF Beam Schedule`, `BF Wall Schedule`, `BF Door Schedule`, `BF Window Schedule`), even when concealed architecturally behind exterior plaster/stucco skins.

## 2. Exterior Column & Beam Concealment (Zero Pop-Out Rule)
- **Mistake caught:** When a `300×300 mm` structural column sits centered in a `215 mm` exterior brick wall, it protrudes `42.5 mm` outside the stucco face on every view (`{3D}`, elevations, close-ups).
- **Avoid:** Thickening the structural wall `CompoundStructure` to swallow columns triggers Revit's `"One element is completely inside another"` warning.
- **Rule:** Conceal upper-floor (`Level 1 → Roof/Mumty`) exterior column and beam protrusions using **thin flush architectural plaster skins** (`DirectShape` / finish layer, `20–35 mm` thick) placed strictly **outside** the structural face (`offset = colHalfWidth + 1 mm` to `+35 mm`) — **zero overlap warnings, zero grey concrete visible on upper facades.**

## 3. Column Cladding & Beam Soffit Termination (Ground-Floor Stilt Columns)
- **Mistake caught:** Dark granite wraps (`BF_GraniteCol_*`) placed at height `2.84 m` pierced `350 mm` upward through the `Level 1` beam soffit (`2.49 m`) and clashed visually with the cream fascia.
- **Rule:** Always clamp every ground-floor column cladding wrap strictly below the supporting beam soffit:
  $$h_{\text{wrap}} \le z_{\text{beam,soffit}} - 0.02\text{ m} \quad (\text{e.g., } 2.47\text{ m for } 2.49\text{ m soffit})$$

## 4. Exposed First-Floor Slab Edge Concealment (Stilt / Podium Buildings)
- **Mistake caught:** On stilt-parking buildings, upper levels (`2, 3, 4`) hide slab edges behind the lower storey's perimeter wall, while `Level 1` exposes its `211 mm` slab edge above the open parking beams.
- **Rule:** Drop `Level 1` exterior walls down by the **actual** `FLOOR_ATTR_THICKNESS_PARAM` (`-211 mm` for `160 mm + 51 mm` deck), extend height `+211 mm` so tops stay at `Level 2`, and trim `Level 0` perimeter walls down `-211 mm` so zero wall overlaps occur.

## 5. Host-Wall-Axis Window Surrounds & Chajjas (Zero Corner Wrap Bug)
- **Mistake caught:** Classifying windows by bounding-box proximity (`abs(ly) < 0.5`) misclassified the SW corner West-facade window as a South window, wrapping a sideways terracotta fin around `x = 0`.
- **Rule:** Always classify every window's facade face strictly by its **host wall centerline vector** (`dx > dy` → South/North; `dy > dx` → West/East) and midpoint coordinates — **never** by corner bounding-box proximity.
- Pair projecting off-white floor-band ledges (`0.38–0.45 m`) at every floor datum with vertical terracotta fins, spandrel panels, chajja sunshades, and vertical dark-charcoal stairwell louvers.
- **Louver Screen Clearance Rule:** Never place window chajja sunshades inside a louvered stairwell bay, and always offset continuous vertical louvers **proud of** the projecting floor-band ledges (e.g., `x = bandMax + 0.02 m`) bound with top/bottom frame rails so nothing slices through the louvers.

## 6. Mumty / Lift Machine Room Roof Finish
- Split `Mumty Roof` slab cleanly to match the PDF `ROOF PLAN` (`Lift Machine Room` + `Staircase Head Room`).
- Patch any open roof shaft holes inside the Lift Machine Room floor with a matching slab.
- Wrap all 4 Mumty exterior faces in the same cream-stucco finish (cut cleanly around the terrace access door!), topped with a projecting off-white cornice band + terracotta coping cap matching the main parapet.

## 7. Toposolid Site, Boundary Wall & Zero Overlap Rule
- **Mistake caught:** Creating a single rectangular `Toposolid` under the building triggers `"Highlighted toposolid and floor overlap"`.
- **Rule:** Always cut the **building footprint out as a clockwise inner `CurveLoop`** inside `Toposolid.Create`. Add the municipality road, paved driveway apron, side/rear setback walls, front piers, sliding MS gates, and planter beds around it.

## 8. Landscape Planting Scale & Parking Entourage
- **Mistake caught:** Default `M_RPC Shrub.rfa` height (`~1.5 m+`) overpowered the front boundary wall and gate.
- **Rule:** Always duplicate planting symbols into a scaled architectural type (e.g., `BF_Compact_Shrub_0.55m`, `Height = 0.55 m` / `1.8 ft`) for entry planters.
- Place parking entourage (`M_RPC Beetle.rfa` or equivalent) **inside clear ground-floor stilt bays** rotated to face the driveway entrance, never overlapping structural columns.

## 9. Documentation Package (Minimum Deliverable Set)
1. **Views:** `Level 0`, `Level 1` (with residential furniture staging), `Roof Level`, `Section A-B` (longitudinal), `Section C-D` (cross through stair/lift core), `{3D}` shaded perspective.
2. **Schedules (`5`):** `Wall`, `Structural Column`, `Structural Framing (Beam)`, `Door`, `Window`.
3. **Sheets (`A1` titleblock):** `A-101` Floor Plans & Furniture, `A-201` Detailed Sections, `A-301` Schedules, `A-401` 3D Facade & Site Perspective.

## 10. Ground-Floor Breeze-Block & Perforated Terracotta Screen Colonnades
- **Rule:** When upgrading open stilt/parking bays or solid ground-floor side walls, combine **matte-black steel column wraps** (`z = 0.00` to `beam soffit`) with **raised steel-framed modular terracotta breeze-block screen panels** (floating `~160 mm` above the slab and below the soffit, with crisp `~220 mm` vertical ventilation gaps between panels in wide `5.60 m` bays).
- **Window & Door Bay Clearance:** Never place solid cladding or brick screens across active glass or lobby entryways. Cut window reveal surrounds with **at least `60 mm` clearance** around the actual window bounding box on all 4 sides (`BooleanOperationsUtils` solid-vs-solid overlap must equal `0.000 m³`). In lobby openings, place freestanding fin screens strictly on one side so `>= 1.50 m` clear pedestrian access remains.

## 11. Rooftop Sky Garden, Walkability & Shaded-View Greenery
- **Zero Doorway Obstruction:** Never place vertical pergola slats, privacy screens, or steel posts in front of a Mumty / terrace access door. Relocate privacy screens to the outer parapet edge behind seating, and flank the doorway with accent planters and a clear `>= 1.40 m` landing.
- **Flush Furniture Elevation:** Always check the **top elevation of raised rooftop decks/platforms** before placing tables, chairs, sofas, or loungers (`z = deckTop`, never `level.Elevation` — otherwise chairs sink `150–220 mm` into the slab).
- **Architectural Decking & Trim:** Replace flat single-solid slabs with **grooved warm teak planks** (dark shadow base + alternating plank strips) and **large-format slate paver grids** with beige coping edges and recessed amber accent strips. Wrap plain gray Mumty roof caps with a dark charcoal perimeter trim lip.
- **3D Layered Foliage (No Gray RPC Hemispheres):** Revit Shaded/Hidden-Line views render default RPC shrubs as flat gray crossed hemispheres. For visual quality in 3D documentation, replace visible rooftop/planter shrubs with **multi-layered 3-tone botanical green `DirectShape` clusters** (deep forest, mid olive, bright foliage) set in dark soil troughs. Break overhead pergola vines into staggered organic leaf clusters rather than flat rectangular pads.
- **Group-Safe Deletion:** Before deleting or rebuilding decorated `DirectShape` elements wrapped inside a Revit `Group`, call `group.UngroupMembers()` first to avoid `"Last member of group instance was excluded"` warnings triggering transaction rollbacks.

## 12. Multi-Part Entourage Vehicles (Windshield & Clearance Rule)
- Place custom multi-part `OST_Entourage` vehicles (e.g., compact hatchback, tall SUV, 3-box sedan) centered in clear stilt bays facing the driveway gate (`0` clashes against structural columns or perimeter breeze-block walls).
- **Tinted Windshield Visibility:** When extruding a vehicle cabin and a tinted glass volume along the vehicle's width (`X`), ensure the glass polygon sits slightly **proud (`~20–35 mm`)** along the sloped front/rear windshield edges so the body-color cabin does not swallow the dark tinted glass.

## 13. Solid-vs-Solid vs BoundingBox Clash Verification
- Compound `DirectShape` cutout frames (such as U/O-shaped dark-charcoal window reveals) intentionally enclose a window's **axis-aligned bounding box**, producing false positives in simple AABB overlap checks.
- **Rule:** Always confirm flagged window–facade clashes using **`BooleanOperationsUtils.ExecuteBooleanOperation(..., BooleanOperationsType.Intersect)`** on the actual `Solid` geometry. Target **`0.000 m³` solid overlap** for windows, doors, and vehicles.

## 14. Pre-Existing Roof Slab Overlap Hygiene
- Never place a thick finish/screed slab (`Floor-Grnd-Susp_*`, e.g., `470 mm`) at the same elevation as the structural roof deck (`Floor-Upper_*`, e.g., `211 mm`) over the same footprint — this generates persistent `"Highlighted floors overlap."` warnings (`322596/360555`, `361441/362465`, `362089/362465` in `Project1`). Separate structural and finish slab elevations cleanly during initial Phase 1/2 setup.

## 15. Construction-Ready 9-Sheet A1 Package (Learned from Sample PDFs)
> **Rule:** Never repeat earlier layout, overflow, or schedule mistakes. Use this exact **single-building-focused** 9-sheet `A1` (`841 × 594 mm`, `Title_Blocks_A1_Metric : Standard`, printable canvas `x = [26..712] mm, y = [30..566] mm`) blueprint as the default final client deliverable:

| Sheet | Short Title (No `:`, ≤2 lines) | Scale | Required Content |
| --- | --- | --- | --- |
| `A-101` | `Plans - Ground, L1 & Roof` | `1:100` | 3 tightly cropped plans side-by-side + General Construction Notes |
| `A-102` | `Plans - L2, L4 & Mumty` | `1:100` | 3 tightly cropped plans side-by-side + Upper Floor & Datum Notes |
| `A-201` | `Sections A-B & C-D` | `1:85` | Longitudinal & cross-core sections (color-shaded) + Concrete/Rebar Notes |
| `A-202` | `Elevations - South & North` | `1:85` | Front & rear elevations + Facade Finish Schedule (`F1`–`F4`) |
| `A-203` | `Elevations - East & West` | `1:85` | Full side elevations stacked cleanly (GF breeze-block colonnade visible) |
| `A-204` | `Facade Wall Sections` | `1:45` + **`1:20`** | South wall section + East wall section + zoomed `1:20` callout + Specs column |
| `A-301` | `Structural Schedules` | — | Grouped `Column` & `Beam` schedules + **IS:456 `C1 (300×300)` & `B1 (250×400)` rebar cut-out details** |
| `A-302` | `Wall, Door & Window Sched.` | — | Grouped `Wall`, `Door` & `Window` schedules + **Indian Market Cost BOQ (INR ₹)** + **6 schematic opening elevations (`D1`, `D`, `M.D`, `V`, `W`, `W1`)** |
| `A-401` | `3D Views & Details` | Box-free | Hero 3D perspective + Rooftop sky-garden close-up + GF colonnade & vehicles close-up |
| `A-402` | `3D Views - All 4 Sides` | `1:145` | 2×2 grid of Front (South), Right (East), Back (North), Left (West) box-free 3D views + bottom presentation note |

### Verified Sheet-Creation Gotchas (Do Not Repeat)
1. **Focus One Building:** When a model contains multiple copies, crop all plans, sections, elevations, wall sections, and 3D views strictly to **one target building envelope** (note project-wide vs. single-building schedule counts explicitly).
2. **Prohibited Characters & Short Titles:** Revit forbids `:` inside `ViewSheet.Name` (always sanitize `:`, `\`, `/`, `{`, `}`, `[`, `]`, `|`, `;`, `<`, `>`, `?`, `` ` ``, `~`). Keep sheet titles ≤ 2 lines so they never overlap `"Owner"` in the titleblock.
3. **Never Delete Open UI Tabs:** Deleting a `ViewSheet` currently open in *any* Revit UI tab throws `One or more of the elementIds cannot be deleted`. Always **reuse/clear existing sheets** (`DeleteViewport`, delete `ScheduleSheetInstance`/`TextNote`, temp-rename `TMP-<id>`) before renumbering.
4. **Tight Plan Alignment (No Hidden Elevation Bubble Drift):** Hide `OST_Elev` and `OST_Sections` categories and enable `VIEWER_ANNOTATION_CROP_ACTIVE = 1` on duplicated sheet floor plans so 3 plans align cleanly side-by-side at `1:100` (`x = 142, 370, 598 mm`) with zero overhang over the titleblock.
5. **Prevent 3D Label Drift & Wireframe Box Clutter:** Moving a `3D` `Viewport` with `SetBoxCenter` after creation leaves title labels drifted far left. Always **delete and recreate** the `Viewport` directly at its final center with `LabelOffset = (0,0,0)` and `LabelLineLength = 165–175 mm`. Hide `OST_SectionBox` on all sheet 3D views for clean presentation renders.
6. **Schedules Must Group by `Type` + Include `Count`:** Setting `IsItemized = false` *without* a `ScheduleSortGroupField` on `Type` collapses every row into `<varies>`. Always sort/group by `Type`, add `ScheduleFieldType.Count`, widen `Type` columns to `~85 mm`, and show Grand Totals.
7. **Always Visually Inspect Captured Sheet PNGs:** Never report sheet completion from code return values alone — capture and inspect live sheet PNGs to verify margins, scales, labels, and zero titleblock overlap.

## 16. End-to-End PDF → Revit Model → Construction Set Workflow
1. **Phase 0–1 (Intake & Calibration):** Upload PDF/DWG/raster, classify pages offline, lock `worldFt = (imagePx - originPx) / pixelsPerFoot`, and reject unsupported domains.
2. **Phase 2–3 (Structure Lock & Clash Gates):** Build `Levels & Grids → Columns → Beams (soffit offset) → W1 (outward) → W2 → Slabs → Openings (clash-free jamb/soffit) → Stairs → Roof/Mumty`; confirm `0` hard clashes and top-level columns flush to beam tops.
3. **Phase 4 (Architecture & Landscape):** Add thin stucco concealment skins, clamped GF column wraps (`<= soffit - 0.02 m`), host-wall-axis window boxes/jali/louvers, GF steel-framed terracotta breeze-block colonnade, cutout `Toposolid`, 3D layered rooftop sky garden & foliage (zero gray RPC spheres), and multi-part `OST_Entourage` vehicles (`glass` proud along slopes).
4. **Phase 5 (Final Solid-vs-Solid Audit):** Check warnings, cars, doors, and windows using `BooleanOperationsUtils` (`0.000 m³` solid overlap on window reveals).
5. **Phase 6 (9-Sheet A1 Construction Package):** Run the blueprint in Section 15 (implemented in `revit/Beamforge.extension/lib/beamforge/architecture_phase.py` via `CLIENT_SHEET_SET_BLUEPRINT`, `INDIAN_BOQ_BENCHMARK_RATES`, `REBAR_DETAIL_SPECS`, `OPENING_ELEVATION_SCHEMATICS`, and `estimate_building_cost_inr()`), visually verify key sheets, and export PDF only when requested.
