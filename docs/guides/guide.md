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
3. Classify each sheet autonomously using multi-tier evidence (full rules in [pdf-input-study-guide.md](pdf-input-study-guide.md)):
   - **Title-Block-First priority:** Always check the `dwg. title`, `sheet no.`, and Cover Sheet **Drawing Set List** before body text. General Notes (`A003–A005`, `NTS`), Cover Sheets (`A001`), Site Plans (`A002`), and Roof Plans (`A103`) are **always `reference` (`selected = False`)** — never `Ground Floor Plan`.
   - Learned user overrides (only actual role changes are saved to memory).
   - Explicit section titles (`building/cross/longitudinal/wall/stair section`) **before** generic level/room keyword matches.
   - Elevation vertical datum stacks (`T.O.` / `U.S.` / `Roof Line` / `Ceiling` / `Foundation` datum labels) → `elevation`, **never** buildable `foundation`. Parse real story heights from elevation sheets to auto-populate Level elevations (never guess `0/10/20/30`). Flag title-block typos (e.g., view callout `West` vs title block `East`).
   - Explicit floor-plan titles (`LEVEL 1 - FLOOR PLAN`, etc.) → buildable `ground_floor_plan` / `first_floor_plan` / `second_floor_plan`.
   - Schedules, title/cover sheets, combined multi-level sheets, and 3D views → non-buildable context/reference (kept active in background `studyContext`).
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

## Sketch2BIM Multi-Agent Pipeline Reference
- For the complete two-phase human-AI collaborative pipeline (`arXiv:2510.20838`), Agents `A1`–`A6`, geometric verification equations (1)–(14), Beamforge reconstruction guide, and the G+4 (`d.pdf`) extraction spec, see [sketch2bim-2510-20838-guide.md](sketch2bim-2510-20838-guide.md).
- For **Architecture Phase 2 & Construction Sheet Set** (exterior column concealment skins, clamped GF wraps, host-wall-axis window surrounds, breeze-block colonnades, rooftop sky garden, multi-part entourage, solid-vs-solid clash checks, and the complete **9-sheet A1 construction package + Indian Market Cost BOQ + IS:456 rebar detailing**), see [architecture-guide.md](architecture-guide.md).

## Mandatory Opening–Column & Joined-Wall Clearance Invariant (Zero Clashes)
Every window (`W`/`W1`/`V`) and door (`M.D`/`D`/`D1`) **must** be validated against **both** structural columns **and** perpendicular joined walls on its host wall before committing:
1. Project every column whose vertical span overlaps $[z_{\min}^{\text{op}}, z_{\max}^{\text{op}}]$ and perpendicular distance to the host wall centerline is $\le b_c/2 + 0.50\text{ ft}$ into a forbidden along-wall interval $[s_c - b_c/2 - c_{\text{jamb}},\; s_c + b_c/2 + c_{\text{jamb}}]$ with preferred jamb clearance $c_{\text{jamb}} = 0.90\text{ ft}$ ($274\text{ mm}$) and hard non-overlap floor $c_{\min} = 0.16\text{ ft}$ ($50\text{ mm}$).
2. Project every perpendicular joined interior/exterior wall crossing the host wall centerline on the same storey into a forbidden interval $[s_w - t_w/2 - 0.35\text{ ft},\; s_w + t_w/2 + 0.35\text{ ft}]$.
3. Merge forbidden intervals with already-placed sibling openings (plus `0.25 ft` separation) and compute the **free bays** $[l_i, r_i]$ with $r_i - l_i \ge w_{\text{op}}$.
4. If the proposed opening center $s_{\text{op}}$ violates any forbidden interval, **shift it to the center of the nearest valid free bay** $(l_i + r_i)/2$ — never leave an opening intersecting a column (`gap < 0`).
5. Only if no free bay fits at $c_{\min} = 0.16\text{ ft}$ may a narrow bay try a smaller approved window type or flag a QA revision cloud for user confirmation.
6. **Window Head / Sill vs. Overhead Beam Soffit:** Every window head (including outer trim/header bounding box `Max.Z`) must clear the lowest overhead beam soffit by at least $c_{\text{head}} = 0.20\text{ ft}$ ($61\text{ mm}$):
   $$z_{\text{sill}} + h_{\text{win}} \le z_{\text{beam,soffit}} - 0.20\text{ ft}$$
   If exceeded, lower the sill height (down to `MIN_SILL = 0.50 m` / `1.64 ft`) before resizing the window type height.
7. **Top-Level Column Termination Flush to Beam Top:** Whenever beams sit offset below the slab top by `-t_slab` (`Z_OFFSET_VALUE = -t_slab`), every column terminating at a top level (`Roof Level`, `Mumty Roof`, or uppermost storey) **must** set:
   $$\text{FAMILY\_TOP\_LEVEL\_OFFSET\_PARAM} = -t_{\text{slab}}$$
   Columns must **never** extend upward past the top of their supporting top-level beam.
8. **Configurable Revit Content / Templates Folder:** Point `REVIT_LIBRARY_DIR` / `REVIT_TEMPLATES_DIR` in `.env` (never hard-coded machine paths) to your local Revit Content/Templates directory containing official `.rte` templates and `.rfa` libraries.

## Reordered Beamforge Autonomous Pipeline (Sketch2BIM `arXiv:2510.20838` + User Inputs)
1. **Step 1 — Intake & Domain Guard:** Upload PDF/DWG/raster; classify pages offline; collect user inputs (unit standard, storeys, floor heights, template/family folder). Reject unsupported domains (e.g., marine `422`) before planning.
2. **Step 2 — Calibrate & Extract (`J_final`):** Lock `worldFt = (imagePx - originPx) / pixelsPerFoot`, extract walls/columns/openings/beams/slabs into structured JSON, and align upper floors onto lower exterior walls and columns.
3. **Step 3 — Validate & Approve Overlay:** Run the **Opening–Column & Joined-Wall Clearance Gate**, beam/slab soffit check, zero upper-floor footings check, and clickable revision cloud review. **Approve once per floor on the aligned overlay.**
4. **Step 4 — Serial Build, Verify & QA:** Execute in strict dependency order: `Levels & Grids → Columns → Beams (offset below slab soffit) → Exterior W1 (oriented outward) → Interior W2 → Slabs → Openings (clash-free) → Stairs → Roof/Parapet/Mumty → Read-Back Verify (0 hard clashes, 0 errors)`.

5. **Step 5 — Architecture Phase 2 & Landscaping:** Add thin exterior stucco skins (concealing columns/beams), clamped GF column wraps (`<= soffit - 0.02 m`), host-wall-axis window boxes/jali/louvers, GF steel-framed terracotta breeze-block colonnade, cutout `Toposolid`, 3D layered rooftop sky garden & foliage (zero gray RPC spheres), and multi-part `OST_Entourage` vehicles (`glass` proud along slopes). Verify `0.000 m³` solid-vs-solid window reveal overlap via `BooleanOperationsUtils`.
6. **Step 6 — 10-Sheet A1 Construction Set (`A-101`–`A-402`):** Generate tightly cropped single-building plans (`1:100`), sections & 4 elevations (`1:85`), facade wall sections (`1:45` + `1:20` callout), **zero-`<varies>` grouped schedules** (`Base Level`/`Reference Level`/`Base Constraint` + `SUM Length` totals) with IS:456 `C1`/`B1` rebar cut-outs, Tier-2 Indian Market Cost BOQ (INR ₹), 6 schematic opening elevations, box-free 3D detail views (`A-401`), and a 2×2 4-side 3D perspective sheet (`A-402`, `No Title` viewport type + centered `TextNote` labels). Visually verify captured PNGs before delivery.

## Verified Golden Workflow: PDF → Assign → Grids & Levels → Revit (Locked 2026-12-26)
> Detailed companions: [pdf-input-study-guide.md](pdf-input-study-guide.md) and [revit-grids-levels-research-guide.md](revit-grids-levels-research-guide.md).

**Exact verified sequence inside the Beamforge pyRevit panel (never skip or bypass):**
1. **Auto-Start Backend (`Open Beamforge`):** `panel_ui.show_panel(...)` automatically checks and starts `Beamforge.exe` / `Beamforge.Backend.exe` detached (`CreateNoWindow = True`), polls `/api/licence/status`, reads the active Revit `doc.Title` and `SpecTypeId.Length` units, and auto-binds the matching backend project (no manual `New Project`).
2. **Step 1 — Intake (PDF only for now):**
   - Upload PDF (`*.pdf`).
   - Users can switch Revit's live Length display unit (`mm`, `cm`, `m`, `ft-in`, `ft`, `in`) directly from Beamforge via **`ExternalEvent`** (`_run_in_revit`) — never run `Transaction.Start()` directly on the modeless WPF UI thread.
3. **Step 2 — Assign (clutter-free, all sheets included):**
   - Columns: `# | Preview | PDF Sheet | Assigned Level / Role | Revit View Name | Description / Parameters` (`Order / Del`, `Incl.`, and `Elev` removed from Assign — all elevations live in Step 3).
   - **Title-Block-First classification** (`pdf_input_study.py`): Cover Sheet Drawing Set List + `dwg. title` + `sheet no.` govern over body text (`GENERAL NOTES`, `COVER SHEET`, `SITE PLAN`, `ROOF PLAN` → `reference`, never `Ground Floor Plan`).
   - Always use role key **`"ground_plan"`** (matching `ROLE_OPTIONS` / `BUILDABLE_ROLES`), never `"ground_floor_plan"`.
   - Clickable PDF thumbnail opens a full preview dialog; `Upload More PDF` appends extra PDFs without clearing existing sheets.
4. **Step 3 — Grids & Levels Study (`Read Sheets via Vision` → in-memory CSV Bus → `Create Grids & Levels in Revit`):**
   - **`pdf_datum_extractor.py`** sends actual rendered Floor Plan & Elevation PNGs via **.NET `HttpWebRequest` + TLS 1.2** to `GEMINI_MODEL` (`temperature: 0`, strict `responseSchema`, `application/json`; skips cleanly when `BEAMFORGE_STANDALONE=true`).
   - Extracts **verbatim Levels** anchored at Grade = `0'-0"` (negative elevations for `(BELOW GRADE)` floors, `isBuildingStory` flags, vertical checksum) and **circular Grid Bubbles** (`1..N` horizontal X, `A..Z` vertical Y, bay spacings, cumulative offsets, close-bay `< 3.0 ft` elbow warnings).
   - **`datum_csv_bus.py`** transports both tables **strictly in memory** (`StringIO` + `csv`, zero files saved to disk) as the single source of truth shared between Vision extractor → Step 3 UI tables → `ExternalEvent` Revit builder.
   - **`pdf_stack_setup.py`** executes atomically inside Revit:
     - Loads `Grid Head - Circle.rfa` (`GRID_HEAD_TAG`) and `Level Head - Circle.rfa` (`LEVEL_HEAD_TAG`) from `REVIT_LIBRARY_DIR\Annotations` using `clr.Reference[Family]()`.
     - Creates/renames Levels with `BuiltInParameter.LEVEL_IS_BUILDING_STORY` (`1` for floor/roof plans → **BLUE** marker with attached `ViewPlan`; `0` for ceiling/screen datums → **BLACK** marker).
     - Creates datum Grids with `Grid.SetVerticalExtents(min_level_z - 3 ft, max_level_z + 3 ft)` so every Grid intersects **every** Level (including below-grade basements) and calls `ShowBubbleInView(DatumEnds.End0/End1, view)`.
5. **Step 4 — Overlay:** Place scaled floor-plan PDFs at their origin corners on top of the laid-out Grids & Levels via `ExternalEvent` (`unit_to_ft` applied before placement).

### Never-Repeat Bugs Fixed in This Milestone
- **Dead `FloorPlanView` import in `pdf_stack_setup.py`:** `FloorPlanView` does not exist in `Autodesk.Revit.DB` (use `ViewPlan`); it silently flipped `HAS_REVIT = False` and blocked `Create Grids & Levels in Revit`.
- **IronPython 2.7 `urllib2` TLS failure:** Use `.NET HttpWebRequest` with `SecurityProtocolType.Tls12` for HTTPS Gemini Vision calls inside Revit 2024.
- **Modeless WPF `Transaction` crash:** Every Revit write (`Apply Revit Units`, `Create Grids & Levels`, `Push Stacked PDFs`) must dispatch through `_run_in_revit` (`ExternalEvent`).
- **Role key mismatch (`ground_floor_plan` vs `ground_plan`):** Keep Python study/extractor role keys aligned 1:1 with `panel_ui.ROLE_OPTIONS`.
- **Truncated OCR snippets & silent UI errors:** Read full sheet PNGs via Vision into the in-memory CSV bus, ignore truncated `< 6 ft` ceiling heights (no `0' CLG HT.`), and always log full exceptions to the bottom `Log` box.
- **Duplicate Beamforge ribbon tabs & stale `Beamforge.exe`:** Keep a single `Beamforge.panel` (5 flat buttons); launch backend via `_ensure_backend_running` checking both `Beamforge.exe` and `Beamforge.Backend.exe`.


---

## Locked Session Update (2026-12-26 — Multi-View PDF Categorizer, Full Structural Frame & Overlap-Free Revit Build)

### 1. Clean 4-Step Workflow
`1 Intake` → `2 Assign` → `3 Grids` → `4 Structure`
- Legacy `4 Overlay`, `5 Validate`, `6 Build`, `7 QA` sidebar steps removed.
- All Revit writes execute inside `ExternalEvent` (`_run_in_revit`) — never directly from modeless WPF threads.

### 2. Multi-View Sheet Detection, Auto-Cropping & Sequential Categorizer
- **Title-Block-First Naming (`pdf_input_study.py`):** Extracts verbatim sheet titles and 3-digit sheet numbers (`A102 - Level 1`, `S102 - Main Level`, `S103 - Second Level`, `S104 - Third Level`, `S107 - Roof`, `S108 - Stair Towers`). Always classify `elevation`/`section`/`schedule` **before** `roof` (so `"Roof Line"` on elevation sheets never triggers `roof_plan`), and exclude 4-digit metric dimensions like `M3000` from sheet-number regex.
- **Multi-View Auto-Cropping (`pdf_sheet_splitter.py`):** Automatically detects 2+ distinct drawing viewports on a single sheet (e.g., `Basement` + `Ground` on `p1`, `1st` + `2nd` on `p2`, or `South Elevation` + `Longitudinal Section` on `A103`), crops each into its own PNG via `.NET System.Drawing` (`GraphicsUnit.Pixel`, Pillow fallback for CPython tests), and creates individual virtual sub-view rows (`[1/N]`, `[2/N]`).
- **Strict Sequential Categorizer (`ROLE_SEQUENCE_ORDER` + `sort_rows_sequentially`):** **`basement_plan` (`Basement Plan`) is strictly separated from `ground_plan` (`Ground Floor Plan`)** everywhere (`panel_ui.py`, `pdf_input_study.py`, `pdf_datum_extractor.py`, `pdf_sheet_splitter.py`). Rows always sort cleanly:
  `Foundation → Basement Plan → Ground Floor Plan → First Floor Plan → Second Floor Plan → Elevation → Section → Schedule → Reference`.

### 3. Multi-Floor Vision Datum Extraction (`pdf_datum_extractor.py` + `pdf_stack_setup.py`)
- Always send **both** a `ground_plan`/`basement_plan` **and** an `upper_plan` alongside the `elevation` sheet so Vision reads the union of grid bubbles and bay dimensions across floors (e.g., partial dimension chains split across ground and upper plan sheets).
- Never hard-code `"A"`/`"F"` for Y-grid orientation flipping — compare the first and last alphabetical Y-axis labels generically.
- When `create_named_datum_grids` finds existing grid names in the active Revit document, report **`already existed`** (never misleadingly `skipped`).

### 4. Full Structural Frame in `4 Structure` (`elements_csv_bus.py` + `grid_anchored_builder.py` + `wizard_ui.py`)
- **In-memory CSV bus:** `elements_csv_bus.py` transports `W1`, `W2`, `C1`, `B1`, `S1`, `F1`, `D1/WIN1` strictly in memory via `StringIO` + `csv` (`unpack_elements_csv_full`, backward-compatible 3-tuple `unpack_elements_csv`).
- **Alphanumeric grid resolution:** Never split grid intersections with naive `([0-9]+)([A-Za-z]+)` regex — use longest exact `(X, Y)` / `(Y, X)` match against locked grids so labels like `3A` + `B` (`3AB`, `3A-B`, `B-3A`) resolve cleanly.
- **Per-row `Type / Family` dropdowns & `0% → 100%` loader:** Every row in the Step 4 table owns a `ComboBox` matching its category (`W1/W2` Basic WallTypes with Concrete first and never Curtain Walls; `D*` Doors; `WIN*` Windows; `C1` Structural Columns; `B1` Structural Framing; `F1` Structural Foundations). Controls lock while extraction/build runs and reset cleanly on error.
- **Build sequence inside Revit `Transaction`:** `F1` footings → `C1` columns → `W1/W2` walls + hosted door/window cutouts → `B1` beams → `S1` floor slabs → auto-tag.
- **Level resolution fallback:** `_resolve_level(...)` matches exact → normalized alphanumeric → `Level N` prefix → substring overlap, and `_extract_structure_elements()` maps Vision story levels to actual Revit `Level` names so builds never fail on descriptive suffixes.
- **Footings guideline:** Place 1:1 `F1` footings strictly on the **lowest/ground level** (`base_elev_ft <= 0.1 ft` or `fi == 0` / lowest document level when above `0.0 ft`, e.g. `F.F.L` at `+4.92 ft`). **Never** place footings on upper floors.

### 5. Overlap-Free Walls & Never-Repeat Bugs
- **Collinear wall overlap (`OverlapFailures.WallsOverlap`):** Always build **`W1` exterior walls before `W2` interior walls** on each level. Skip any collinear overlapping wall (`perp < 0.5 ft`, overlap `>= 50%`) and **re-map its `bf_id` to the covering `W1` wall** so hosted doors/windows still cut cleanly with **zero lost inserts** and **zero Revit warnings**.
- **Existing Revit wall cleanup:** Before deleting any duplicate overlapping wall in a live model, always check `wall.FindInserts(...)` and re-host doors/windows onto the covering wall first.
- **HTTP `429`/`5xx` resilience:** `_http_post_json` retries transient `429`/`5xx` errors honoring `Retry-After` with exponential backoff (max 3 retries).
- **IronPython 2.7 safety:** Always use `.NET System.Drawing` with `GraphicsUnit.Pixel` for image cropping, `clr.Reference[Family]()` for `LoadFamily`, `Element.Name.__get__` for names, and `t.daemon = True` for threads.

### 6. Verification Snapshot (2026-12-26)
- Multi-view sequential categorizer + auto-crop playtest: **PASSED** (`14` cropped views across `4` sheets, `0` errors; Basement/Ground/1st/2nd visually verified).
- Full-frame Vision extraction (`X=[1,2,3,3A,4,5,6]`, `Y=[A..E]`): **PASSED** (`F1=24`, `C1=33`, `W1/W2=11`, `B1=15`, `S1=2`, `D/WIN=3`, `bad_grid_skipped=0`).
- Live Revit multi-wall overlap warning fix: re-hosted `2` doors from duplicate `W2` onto covering `W1`, deleted duplicate `W2`, **`0` Revit warnings remaining**.
- Installed pyRevit extension synced under `%LOCALAPPDATA%\Programs\Beamforge\revit\Beamforge.extension\lib\beamforge\`.

### 7. Permanent Rule — Column End = Footing Start (`-15%` Z) & Unit-Matched Library Resolution (2026-12-27)
- **Column → Footing snap (underground):** Ground/lowest-level `C1` structural columns **always extend `15%` of their story height downward** in the negative Z direction (`base_offset_ft = -0.15 * story_height_ft`, minimum `1.0 ft`).
- Build **`C1` columns before `F1` footings** so every rectangular footing (`Footing-Rectangular.rfa`) places its **top-center point flush at that exact extended column bottom center `(cx, cy, col_bottom_z)`** — zero gap, zero clash, *column end IS footing start underground*.
- Display **`Col Bot (-15%)`** in the **`End`** column of every `F1` row in **`4 Structure`** (never blank/`-`).
- **Unit-matched Revit library dropdowns (`resolve_unit_library_dir`):**
  - Metric projects (`mm`, `cm`, `m`) → `<Libraries>\English\US\`
  - Imperial projects (`ft-in`, `ft`, `in`) → `<Libraries>\English-Imperial\US\`
  - Always combine active-document loaded `FamilySymbol`s with `.rfa` files from the unit-matched library subfolder (prioritizing `Footing-Rectangular.rfa` for `F1`).
- **QC Panel (`5 QC`):** Includes **`Audit Doors & Windows`** (column clearance `< 2.2 ft` + upper exterior `W1` door check), **`Isolate Selected 2`** (`IsolateElementsTemporary` + bounding-box clash check), and **`Reset View (Unhide All)`**.

### 8. Permanent Opening Hosting, Balcony Overhang & Solid Clash Reuse (2026-12-27)
- **Wall-Host Mandate:** Every Door and Window **must** be hosted on a `Wall` (`isinstance(wall, Wall)`), never on a `Column`.
- **Upper-Floor Exterior Door Guard:** Above the ground/base floor (`elev > 0.5 ft`), exterior `W1` walls **never** host regular doors (`D1`/`D2`) **unless** a **balcony / overhanging floor slab** extends beyond that wall OR the opening is explicitly coded `BAL*` / `MD*`.
- **Partition Wall (`W2`) Mandate:** Always extract every interior partition wall (`W2`, 5–8 in) dividing bedrooms, bathrooms, kitchens, corridors, and staircase cores with `CoreInterior`.
- **3D Solid Clash Reuse (`clash_checker.py`):** Adapted from `ZyphrTools/StructClashCheck.pushbutton/script.py` using `BooleanOperationsUtils.ExecuteBooleanOperation(..., Intersect)` and wired directly into **`5 QC → Run Solid Clash Check`**.

### 9. Permanent Rule — Name/Role Level Mapping (Zero Floating Floors, 2026-12-27)
- **Root cause of floating buildings:** Never map `fp_rows[fi] → story_lvs[fi]` blindly by array index! Multi-view detail crops (e.g. `STAIRCASE BASEMENT`, `STEP DETAIL`, `CALLOUT`) previously shifted real floors upward (`1ST FLOOR` → `TERRACE`, `2ND FLOOR` → `MUMTY`), leaving an empty floating gap at `1ST FLOOR LEVEL (4600 mm)`.
- **Permanent fix (`wizard_ui.py`):**
  - Filter out zoomed detail/staircase/callout/section crops before full-floor extraction.
  - Match each full floor plan **by name/role → exact Revit `Level`** (`basement` → lowest, `ground`/`f.f.l` → `F.F.L`/`GROUND LVL`, `1st` → `1ST FLOOR LEVEL`, `2nd` → `2ND FLOOR`, `terrace`/`roof` → `TERRACE`, `mumty` → `MUMTY`).
  - Keep **1 best (largest) PNG per target `Level`**, and always set `top_level` to the **next higher actual Revit `Level`** (`story_lvs[lv_idx + 1]`).
  - Skip zero-length walls (`start_grid == end_grid`) at extraction time before populating the table.

### 10. Structural Modeling & Load-Path Concepts Reference (2026-12-27)
- Added [structural-modeling-concepts-guide.md](structural-modeling-concepts-guide.md) synthesizing the 98-page *Building Structures: Modeling and Analysis Concepts* engineering deck (Dr. G. Kumaran, Annamalai University):
  - **7-Stage Integrated Process:** `Conception → Modeling → Analysis → Design → Detailing → Drafting → Costing`
  - **System Decomposition:** `GLRS` (gravity), `LLRS` (lateral, 75/25 shear wall/frame split), and `FD` (rigid floor diaphragm aligned at identical level elevations)
  - **Load Transfer Paths:** Single, Dual (`S1 → B1 → C1 → F1`), Mixed, Complex, and Three-Step paths + area-to-line/point tributary rules
  - **Slab & Opening Behavior:** RC two-way solid slab vs one-way deck/plank, membrane edge-beam rule, **4-sided framed slab openings**, beam-depth moment stiffness effect
  - **Linked Frames, Meshing & Compatibility:** `1D/2D/3D` elements, orphan DOF prevention, linked axial+shear coupling, real column-to-column beams for predictable quad meshing
  - **Substructure & Transfer Members:** `-15%` underground `C1` extension + flush top-center `F1` footing; never leave discontinued upper columns floating without a transfer girder.

### 11. Exact Z-Stack, LOD 300 Joint & Zero-Floating-Floor Bridge Gate (2026-12-27)
At every story level `L` (slab thickness `t_s = 0.5 ft`, beam depth `d_b = 1.0 ft`):
- **Slab `S1`:** spans `[L - t_s, L]` (top flush at Level `L`). **Never** place an unwanted floor slab at `GROUND LVL (0.0 ft)` when `F.F.L` exists above it!
- **Beam `B1`:** spans `[L - t_s - d_b, L - t_s]` (trimmed inward `col_half_w_ft` to frame flush into column side faces; top flush beneath slab soffit — zero beam-vs-slab overlap, zero beam-vs-column overlap).
- **Column `C1`:** base at `L_base` (`-15%` underground on lowest level only), top at **`L_top - t_s`** (BIMForum LOD 300: runs monolithically through the beam-column joint node right up to the **slab soffit** — eliminates the `1.0 ft` joint air gap!).
- **Wall `W1/W2`:** base at `L_base`, top at **`L_top - t_s - d_b`** (stops cleanly at beam soffit, trimmed inward to column faces).
- **Structural Continuity Bridge (`structural_bridge.py`):** Mandatory gate **before** any Revit `Transaction`:
  - Resilient multi-provider Vision API call (`gemini` → `zai` → `groq` → `openrouter`) grounded on live `engineering_knowledge.py` guidelines — never silently produces a blank model.
  - **Typical-floor continuity propagation:** Whenever intermediate levels are blank between the lowest and highest occupied floor (e.g., `3rd..8th FLOOR` blank between `2nd FLOOR` and `9th FLOOR ROOF PLAN`), automatically carries forward the supporting floor's `W1/W2/C1/B1/S1` frame vertically (never copying `F1` footings upward!).
  - Blocks `Transaction.Start()` cleanly if missing grids, zero elements, or floating intermediate stories remain.
- **5 QC Toolbar:** Streamlined to **`Run Structure QC`** (dedicated per-pair quota across `Walls vs Cols`, `Beams vs Cols`, `Beams vs Slabs`, `Foundations vs Foundations`, real world-space `ComputeCentroid()` XYZ) + **`Resolve Clashes`** (`JoinGeometry` + beam soffit drop) + per-row **`View`** (BLUE/RED highlight + zoom) and **`Mark OK`** (Yellow `USER OK`).

### 12. Real 13-Level Structural Build Learnings (Revit 2024 Metric — `0` Warnings, 2026-12-27)
Verified end-to-end on a 14-page multi-story building drawing set (`3` basements + Ground + `8` upper floors + Roof/Mumty, uniform `2.80 m` story height, `A..D × 1..4` grid, `0` warnings across `768+` native elements):
- **`CompoundStructure.EndCap` rule:** When creating single-layer RC types via `CompoundStructure.CreateSingleLayerCompoundStructure(...)`, always set `EndCap = EndCapCondition.Exterior` for `WallType` and `EndCapCondition.NoEndCap` for `FloorType` (avoid modifying metal-deck templates like `CorusComFlor` directly).
- **`OST_StructuralFoundation` filter:** Always chain `.OfClass(typeof(FamilySymbol))` when querying footing symbols so Foundation Slab `FloorType`s never trigger `InvalidCastException`.
- **Unique `ALL_MODEL_MARK` discipline:** Never assign a shared category code (e.g., `"C1"`) to `ALL_MODEL_MARK` across multiple instances — Revit raises duplicate-Mark warnings. Store the **unique `BF_ID`** (`L1-C1-A1`, `L1-F1-A1`, `L2-B1-A1-B1`, `L1-S1-01`) in `Mark` and the short type code (`F1`/`C1`/`B1`/`S1`/`W1`/`W2`) in `Comments`.
- **Multi-loop slab voids (`Floor.Create`):** Cut stair/lift shafts via clockwise inner `CurveLoop`s inset cleanly from outer edges (`0.20–0.40 m` clearance). For double-height spaces (`VOID TO 7th FLOOR`), end the slab cleanly at the supporting grid line (`y = 5.00`) and place a protective `1.10 m` balustrade along the void edge (starting past any adjacent core shear wall so walls never overlap).
- **Per-level unique partitions (`W2`):** Never blindly copy ground-floor partitions upward when distinct floor plans exist (e.g., Registry, Switch Room, Coordinators, Info Desk, Staffs, Deputy Director, Director, Meeting Room, 8th Void). Start partitions at the inner face of adjacent core shear walls (`DisallowWallJoinAtEnd` at column/core faces) to maintain `0` overlapping-wall warnings.
- **Rooms, Room Tags & Sections:** Create `ViewSection.CreateSection` cuts through both the core shaft and any double-height void + rooftop mumty headroom. Place **one `Room` + `NewRoomTag` per enclosed zone** (avoiding redundant rooms in open-corridor zones) and cross-check computed `Area (m²)` against printed plan areas.
- **RFI Discipline (AR-only sets):** Architectural drawing sets typically omit footing sizes, concrete/steel grades, rebar, stirrups, and cover — flag an explicit **RFI revision cloud / note** instead of pretending assumed reinforcement is approved.

### 13. Locked Pipeline (Steps 1–4), Vision 429 Failover, Structure Type Catalog & Clean-Room v2 Architecture (2026-12-27)
Steps **1 Intake → 2 Assign (PDF / DWG / DXF) → 3 Grids & Levels → 4 Structure** are verified and locked:
- **PDF + DWG + DXF in Assign (`panel_ui.py`, `wizard_ui.py`):** Step 2 (`Upload More PDF / DWG`) accepts `*.pdf;*.dwg;*.dxf` via `/api/autorun/intake`, keeping serial numbers, previews, editable levels/roles, and Revit view names unified across PDF and CAD inputs.
- **Vision HTTP 429 Quota Failover & Persistent Disk Cache (`pdf_datum_extractor.py`, `pdf_sheet_splitter.py`, `structural_bridge.py`):**
  - Never rely on a single Vision model (`gemini-3-flash-preview` free-tier daily quota exhausts quickly; `gemini-2.5-flash` / `2.5-flash-lite` return `404`).
  - `call_gemini_with_model_fallback(...)` cascades `GEMINI_MODEL` → `GEMINI_FALLBACK_MODELS` → `gemini-3.5-flash-lite` → `gemini-3.1-flash-lite`, detects hard daily-quota `429` messages for instant failover, caches per-model cooldowns (`600s` quota / `3600s` 404 / `60s` RPM), and spaces requests by `1.5s`.
  - Every successful Vision response is cached under `%LOCALAPPDATA%\Beamforge\vision-cache\` by `sha256(task + image + prompt)`, so re-runs and reloads burn `0` API calls.
  - Multi-floor extraction preserves already-extracted floors if a later floor hits total quota exhaustion, handing gaps cleanly to `propagate_typical_floors(...)`.
- **Structure Tab Restructure (`structure_type_catalog.py`, `docs/specs/bim-for-structure-tab.md`):**
  - **`1. Define types (mm)`** starts with **1 default type mark per category only** (`C1 300×450`, `B1 230×450`, `S1 150`, `F1 1500×1500×450`), with **`+`** / **`-`** header buttons, per-row `S.No.`, editable mm fields, `Save`, and `×` remove — persisted to `%LOCALAPPDATA%\Beamforge\structure-types.json`.
  - **`2. Extract and verify`** inherits defined mm types directly into extracted rows separated into distinct labeled sections (`Foundations`, `Columns`, `Walls`, `Beams`, `Slabs`), with per-section `S.No.` resetting at `1`, `Mark` dropdown sourced strictly from Section 1 (live-updating `Size (mm)`), **no `Sel` column**, **no `Type / Family` column**, and working **`Inspect`** button on every row.
- **Gravity Load-Path & Closed Exterior `W1` Envelope (`structural_bridge.py`):**
  - `enforce_vertical_load_path_and_envelope(...)` runs automatically before any Revit `Transaction`: enforces top-down column continuity (restoring missing intermediate-floor columns like dropped Grid `D` columns on `2 BASEMENT`) and closes truncated exterior `W1` walls flush to the outer grid rectangle (`A..D × 1..4`).
- **Floor Slab Category Safety (`grid_anchored_builder.py`):**
  - Always filter `FloorType` strictly by `BuiltInCategory.OST_Floors` in `build_slabs_on_levels` so Revit never selects the foundation-slab `"Standard"` type (`OST_StructuralFoundation`).
- **Revit 2024 `Inspect` Zoom & Highlight Sequence (`wizard_ui.py`):**
  - Always construct `ElementId(System.Int64(int(eid_val)))`, verify `doc.GetElement(eid)` exists, call `uidoc.ShowElements(id_list)` **first**, zoom the active `UIView` via `ZoomAndCenterRectangle(bb.Min - 4ft, bb.Max + 4ft)`, call `uidoc.Selection.SetElementIds(id_list)` **after**, then call `uidoc.RefreshActiveView()` and `SetForegroundWindow(uiapp.MainWindowHandle)`.
- **Clean-Room v2 Foundation (Phases 0–6, Zero Teigha DLLs):**
  - Audit: [phase0-architecture-audit.md](../audit/phase0-architecture-audit.md) | DWG spec: [dwg-adapter-behavior-spec.md](../specs/dwg-adapter-behavior-spec.md)
  - Schema: [building-model.v2.schema.json](../../contracts/building-model.v2.schema.json) + `building_model_schema.py` (mandatory provenance `sourceSheet`/`confidence`/`assumption`/`reviewStatus`, no silent defaults, elevation/section-only levels, foundation-only footings, drawn-only walls).
  - Pure zero-Revit `rule_engine.py`, Teigha-free `dwg_adapter.py`, `pdf_adapters.py`, `review_ui.py`, and `revit_builder_v2.py` (`TransactionGroup` + 1 `Transaction`/category + `_DocCache` + non-suppressing `WarningCollector` adapted with Clear BSD attribution from `ian-quinn/manicotti`). No verbatim code copied from `mcc-amplify-v5` (no license file).

### 14. Binary `.dwg` Support (`ACadSharp`), Multi-Sheet Splitting, Horizun Multi-Agent Architecture, Step `5 QC` & Zero Default Wall Offsets (2026-12-27)
- **Teigha-Free Binary `.dwg` Reader (`src/Beamforge.Core/Cad/ACadSharpDwgReader.cs`, `ACadSharp 3.8.67`, MIT License):**
  - Reads binary `.dwg` (`AC1009`–`AC1032`) and `.dxf` in pure managed C# with zero Teigha DLLs or AutoCAD dependency; reads `$INSUNITS`, expands recursive `INSERT` blocks (`maxDepth = 3`), extracts `Line`, `LwPolyline`, `Polyline2D`, `Arc` (handled above `Circle` so `CS8120` never occurs), `Circle`, `TextEntity`, `MText`, and `Dimension`.
  - **Outlier-resistant rendering:** Computes `0.5%..99.5%` percentile core bounds whenever no explicit sheet frame is given, preventing stray far-outlier entities (e.g. a mirrored fixture line at `-28191.9 ft`) from crushing an entire drawing into a corner speck.
  - **Automatic Model Space sheet-frame slicing (`CadSheetSlice`):** Detects closed 4-vertex sheet border `LwPolyline` rectangles (`40..800 ft × 30..600 ft`, aspect `0.5..2.5`), deduplicates concentric inner/mid/outer frames (keeping outermost), skips empty boxes (`< 25` lines), orders top-to-bottom / left-to-right, and renders each sheet to a crisp `1600×1130` PNG with layer-aware Z-ordering (`hatch/furn/slab → grid → footing → wall → dashed orange beam → door/window → column`) and clean bitmap labels (`'`, `&`, up to `80` chars).
  - **Clean MText decoding:** Strips `\pxq[lcrj];` / `\p` formatting codes **before** collapsing whitespace and converts `%%P` → `+/-`, `%%D` → `DEG`, `%%C` → `DIA`.
  - **Intake integration (`src/Beamforge.Core/Geometry/DrawingIntakeClassifier.cs`):** Emits one `DrawingIntakeItem` per detected DWG/DXF sheet with its own PNG preview, `.cad.json`, and `.cadtext.txt` sidecar, and merges batch Windows OCR results without overwriting pre-seeded CAD vector text on mixed PDF+DWG uploads.
  - **Backend deployment note:** When updating `%LOCALAPPDATA%\Programs\Beamforge\`, both `Beamforge.exe` and `Beamforge.Backend.exe` hold locks on `Beamforge.Core.dll`; stop both before copying updated binaries and `ACadSharp.dll`, and verify live via `GET /api/licence/status` and `POST /api/autorun/intake`.
- **Format-Aware Assign UI & Multi-View Cropping (`panel_ui.py`, `wizard_ui.py`, `pdf_sheet_splitter.py`):**
  - Added `_drawing_badge(row)` (`DWG` / `DXF` / `IMG` / `PDF`) across Step 2 Assign thumbnails, Step 4 overlay thumbnails, tooltips, and preview dialog title/empty-state hints (no more `"PDF"` label on `.dwg` files).
  - Upgraded preview decode size to `900×640` (`DecodePixelWidth = 1800`) and fixed `_bind_prev` callback (`on_change()` → `on_changed_fn()`).
  - Multi-view Vision splitter prompt explicitly handles PDF, DWG, and DXF sheets (`.NET System.Drawing` writes each cropped sub-view PNG inside Revit 2024 IronPython 2.7). Verified on a real 5-sheet `AC1032` residential working drawing: **`5/5` A1 sheets → `12/12` sub-views (`0` errors)** and live Vision extracted **`7/7` levels (`+0` to `+13850 mm`), `7/7` X-grids, and `8/8` Y-grids**.
- **Step `5 QC` Structural Clash Checker (`clash_checker.py`, `wizard_ui.py`, `panel_ui.py`):**
  - Ported the user's `StructClashCheck` coordination workflow: Set A/B category checkboxes, 8-color `COLOR_RGB_MAP`, `0–250 mm` tolerance slider (`default 20 mm`), colored 3D clash view (`Clash Check (<tol>mm)`), `BF_CLASH_MARKER` `DirectShape` cubes, `Auto-Resolve Clashes` (`JoinGeometry` + guarded beam/wall soffit drop), and `View`/`Reviewed` highlight workflow (`BLUE`/`RED`, `ElementId(Int64)`, `ShowElements` → `ZoomAndCenterRectangle` → `SetElementIds`).
- **Horizun Multi-Agent Architecture (`docs/architecture/horizun-multi-agent-architecture.md`):**
  - Integrated directly inside pyRevit with **Apache License 2.0 attribution** to `HorizunGroup/horizun-revit-mcp` (Copyright 2026 Horizun Group) — **zero external MCP client** and **zero arbitrary AI-generated Python execution**:
    - `horizun_reconcile.py` (Revit-free verification arithmetic + `judge_rehearsal`)
    - `horizun_tool_contract.py` (11 typed Revit operations + `export_gemini_function_declarations()`)
    - `horizun_guard.py` (`SilentRollbackException`, `guard_commit`/`guard_assimilate`/`guard_rollback`, single-use expiring `RehearsalTokenStore`, `validate_pre_write_items`)
    - `horizun_dispatcher.py` (bounded 16-slot FIFO `ExternalEvent` dispatcher with `QUEUE_FULL` backpressure + JSONL log at `%LOCALAPPDATA%\Beamforge\horizun-exec-log.jsonl`)
    - `horizun_revit_tools.py` (concrete Revit handlers reusing `grid_anchored_builder`, `dwg_adapter`, and `revit_builder_v2._attach_warning_collector`)
    - `structural_agents.py` (7-agent orchestra enforcing `Foundation → Column → Beam → Slab → QA` gates; rehearsal previews all stages, apply blocks downstream until upstream verified)
    - `external_event.py` (`horizun_dispatch` route)
  - Sleek sidebar cleanup in `panel_ui.py`: main sidebar shows `1 Intake`, `2 Assign`, `3 Grids`, `4 Structure`, `5 QC`, `Settings`, collapsed `More` (`Auto Run`, `Manual`, `CSM Library`, `Agents`, `VG & Sync`), and `Exit`.
- **Permanent Rule — Zero Default Wall Offsets (Level-to-Level, 2026-12-27):**
  - **Mistake & Root Cause:** `build_walls_on_grids` forced a default negative `WALL_TOP_OFFSET = -(slab_thk_ft + beam_depth_ft) = -1.50 ft`. On plinth/short stories (e.g. `GROUND LVL +0 mm` → `GROUND FLOOR LVL +350 mm = 1.1483 ft`), `1.1483 - 1.50 = -0.3517 ft < 0`, triggering **9 un-ignorable Revit errors** (`"The top of the Wall is lower than the base of the Wall."`, OK button disabled).
  - **Permanent Fix (`grid_anchored_builder.py`, `revit_builder_v2.py`, `builder.py`, `clash_checker.py`, `wizard_ui.py`):**
    - Default wall `Base Offset = 0.0` and `Top Offset = 0.0` everywhere — walls connect cleanly **level-to-level**.
    - Pure Revit-free `compute_safe_wall_level_span(...)` resets non-zero offsets to `0.0` whenever `(top + top_off) - (base + base_off) < 0.25 ft`, and detaches top constraint with safe unconnected height if two levels coincide or invert.
    - Always write Revit wall parameters in strict order: `WALL_BASE_OFFSET (0.0)` → `WALL_HEIGHT_TYPE (top_lv)` → `WALL_TOP_OFFSET (0.0)`.
    - Columns (`build_columns_on_grids`) and `Auto-Resolve` (`clash_checker.py`) also clamp negative drops on short stories (`< 1.0 ft` wall height / `<= abs(drop) + 0.5 ft` story height).
- **Verified Baselines (2026-12-27):**
  - `WALL_SPAN_PLAYTEST_PASS (5/5)`, `HORIZUN_MULTI_AGENT_TESTS_PASS (6/6)`, `V2_PIPELINE_E2E_TESTS_PASS (6/6)`, `STRUCTURE_TYPE_CATALOG_TESTS_PASS (7/7)`, `RULE_ENGINE_V2_TESTS_PASS`, `BUILDING_MODEL_V2_TESTS_PASS (8/8)`, `DWG_ADAPTER_TESTS_PASS (3/3)`.
  - `Beamforge.Backend` & `Beamforge.Tests`: `0 Warning(s), 0 Error(s)`; `Beamforge.Tests` `65 passed, 0 failed, 1 blocked` (`07. Installer` blocked only while Revit 2024 is open).

### 15. Unit-Matched Library Dropdowns, Library Annotation Tags, Multi-Pass QC Auto-Resolve, Polygonal Slabs & Mid-Bay `W2` Partitions (2026-12-28)
- **Unit-Matched Revit Content Libraries (`structure_type_catalog.py`, `wizard_ui.py`):**
  - **Rule:** Automatically pick the unit-matched official Revit library folder — never leave type marks without a library dropdown:
    - Metric (`mm`, `cm`, `m`, `metric`, `metric-mm`) → `<Libraries>\English\US` (`M_*` families & tags)
    - Imperial (`ft`, `ft-in`, `in`, `imperial`, `imperial-ft`) → `<Libraries>\English-Imperial\US` (imperial families & tags)
  - `resolve_library_dir_for_units(env_lib_dir, unit_label, libraries_root)` probes `REVIT_LIBRARIES_ROOT`, `REVIT_LIBRARY_DIR` (and its sibling root when pointing inside `English\US` / `English-Imperial\US`), and `<drive>:\revit contents\Libraries` — zero hardcoded personal paths.
  - Step **4 Structure → `1. Define types`** displays the active library banner (`US Metric (English\US)` vs `US Imperial (English-Imperial\US)`) and gives **every type-mark row** (`C1`, `+ C2`, `B1`, `+ B2`, `S1`, `+ S2`, `F1`, `+ F2`) its own **Library Family `ComboBox`** sorted with concrete/rectangular/footing families first. Selecting a family or clicking `Save` persists `family_choice` in `%LOCALAPPDATA%\Beamforge\structure-types.json` and inherits it directly into Revit builds.
  - `_get_or_duplicate_sized_symbol(...)` duplicates unique sized types (`C1-300x450`, `B1-230x450`, `F1-1500x1500x450`) from the chosen library `.rfa` family.
- **Library-Backed Auto-Tagging (`grid_anchored_builder.py`):**
  - `load_library_tag_symbols(doc, library_dir)` loads official US Metric / US Imperial tag `.rfa` families before calling `IndependentTag.Create(...)`:
    - `Annotations\Structural\{M_}Structural Column Tag.rfa`
    - `Annotations\Structural\{M_}Structural Framing Tag.rfa`
    - `Annotations\Structural\{M_}Structural Foundation Tag.rfa`
    - `Annotations\Architectural\{M_}Wall Tag.rfa`
    - `Annotations\Structural\{M_}Slab Tag.rfa` (fallback `{M_}Floor Tag.rfa`)
  - Uses `clr.Reference[Family]()` safely in IronPython 2.7, tags all 5 categories (footings, columns, walls, beams, slabs), and skips cleanly with an explicit message if the active `View3D` is unlocked.
- **Multi-Pass QC `Auto-Resolve Clashes` (`clash_checker.py`, `wizard_ui.py`):**
  - **Pass 1 (Offset adjustments + `doc.Regenerate()`):**
    - `Beams vs Floors`: measure actual Z overlap height (`0.25..1.5 ft`) and drop `STRUCTURAL_BEAM_END0/1_ELEVATION` flush beneath slab soffit.
    - `Columns vs Floors`: trim `FAMILY_TOP_LEVEL_OFFSET_PARAM` below slab soffit (only when column stays `> drop + 0.75 ft`), else `JoinGeometry`.
    - `Walls vs Beams`: drop `WALL_TOP_OFFSET` below beam soffit (only when wall stays `>= drop + 0.75 ft`), else `JoinGeometry`.
  - **Pass 2 (`JoinGeometry` + `SwitchJoinOrder` + `doc.Regenerate()`):**
    - `Walls/Beams vs Columns` (Column cuts cleanly), `Columns vs Foundations`, `Beams vs Beams`, `Walls vs Walls`.
    - `Foundations vs Foundations` remain intentionally flagged for manual engineering review (`skipped_manual`).
  - Re-runs clash detection automatically and refreshes the `BF_CLASH_MARKER` cubes so only genuinely unresolved clashes stay marked red.
- **True Polygonal Slabs + Void Cutouts (`grid_anchored_builder.py`, `elements_csv_bus.py`, `wizard_ui.py`):**
  - **Rule:** Never blindly emit a full-grid bounding rectangle for `S1/S2` floor slabs.
  - Vision schema extracts ordered CCW `boundary_grids` (L/T/U/stepped shapes, setbacks) **and** `openings` (staircase shafts, lift cores, lightwells).
  - `compute_slab_polygon_ft(...)` resolves priority: (1) `boundary_points_ft`, (2) `boundary_grids`, (3) convex hull derived from actual occupied walls/columns on that level, (4) `min_grid`/`max_grid` fallback only if no polygon or frame exists.
  - Enforces **CCW outer loop** + **CW inner void loops** for `Floor.Create(doc, loops, ft.Id, lv.Id)` and duplicates a concrete `FloorType` sized to exact `thickness_mm`.
- **Exact Mid-Bay Interior Partition Walls `W2` (`grid_anchored_builder.py`, `elements_csv_bus.py`, `wizard_ui.py`):**
  - Interior `W2` partitions dividing bedrooms, bathrooms, kitchens, corridors, and shafts rarely sit on structural grid centerlines. Vision emits optional normalized `start_frac_x/y`, `end_frac_x/y` (`0..1` across the locked grid envelope), mapped to exact `start_xy_ft`/`end_xy_ft` in `elements_csv_bus.py` and consumed directly by `resolve_wall_endpoints(...)`, while keeping perimeter `W1` walls grid-locked and all wall defaults at `Base Offset = 0.0`, `Top Offset = 0.0`.
- **Verified Live Rehearsal (Revit 2024, rolled back cleanly):**
  - `8/8` official `.rfa` families & annotation tags loaded with `0` errors.
  - L-shaped 6-vertex concrete `Floor` slab with 1 rectangular stair shaft void (`2` `CurveLoop`s) accepted natively.
  - Mid-bay `W2` wall (`0.0 / 0.0` offsets) + `JoinGeometry` column cut passed (`joinOk=true`).
  - Python suites: `LIBS_SLABS_W2_PLAYTEST_PASS (5/5)`, `STRUCTURE_TYPE_CATALOG_TESTS_PASS (7/7)`, `HORIZUN_MULTI_AGENT_TESTS_PASS (6/6)`, `V2_PIPELINE_E2E_TESTS_PASS (6/6)`.

### 16. Deterministic Printed Bay-Array Grid Extraction, Setback Exclusion & Non-Rectangular Slab Playbook (2026-12-28)
Verified live against a rotated/chamfered `2ND FLOOR PLAN` residential sheet (`scribsave-531489410.pdf`, `E..A × 1..5`, `mm`, **0.0 mm grid error, 0 Revit warnings**):
- **Mistakes Caught & Root Causes:**
  1. **Property-line setbacks & wall-edge slivers leaked into grids:** Old Vision prompt returned cumulative `posFt` directly, accidentally treating `2150 mm` / `4150 mm` property-line setbacks and `152.4 mm` wall-edge offsets as grid bays (shifting `1..5` by `+2150 mm` and inflating `E..A` from `12745 mm` to `15450 mm`).
  2. **LLM mental addition errors & swapped axes:** Light Vision models mis-added bay chains when asked for cumulative `posFt` and sometimes swapped horizontal `X` / vertical `Y` axes or reversed numeric `Y` labels (`5..1`).
  3. **Forced rectangular slabs & dropped mid-bay walls:** Diagonal/chamfered corners (`D4 → C5`), balcony overhangs (`B1 → A1 → A3`), and staircase shaft void cutouts were lost when slabs assumed `min_grid/max_grid`.
  4. **Wall-in-beam / column-in-wall warnings:** Continuous walls running through columns or up into `B1` beam zones fired `"One element is completely inside another"` warnings.
- **Permanent Rules Added (`pdf_datum_extractor.py`, `grid_anchored_builder.py`, `wizard_ui.py`):**
  - **Zero LLM Mental Arithmetic:** `_BAY_ARRAY_PROMPT` + `_BAY_ARRAY_SCHEMA` asks Vision **only** for the printed bubble arrays (`bottomAxisLabelsLeftToRight`, `leftAxisLabelsBottomToTop`) and adjacent bay arrays (`bottomAxisBaysMmLeftToRight`, `leftAxisBaysMmBottomToTop`), explicitly excluding `<300 mm` wall-edge slivers and `PROPERTY LINE` / `SETBACK` dimensions outside the outermost bubbles.
  - **Deterministic Python Accumulation:** `accumulate_grids_from_bays(...)` sums `posFt` directly in Python (`0.0 mm` rounding error), preferring `gemini-3.1-flash-lite` for the dedicated bay pass, and `normalize_axis_direction(...)` ensures numeric `Y` grids always run bottom-to-top (`1..5`, never `5..1`) while preserving intentional horizontal bubble order (e.g. `E, D, C, B, A`).
  - **Non-Rectangular Slab & Void Rule:** Vision prompt traces exact outer corners including `45°` diagonal chamfers, L/T/U setbacks, and balconies (never property lines) into CCW `boundary_grids`, plus CW `openings` for stair/lift/lightwell void cutouts.
  - **Column-Only Rule:** Emit `C1` strictly where a square/rectangular column box is physically drawn — never invent columns on empty balcony edges or wall T-junctions.
  - **Zero-Warning Wall/Beam Finish:** Slice walls/beams cleanly column-face to column-face (`DisallowWallJoinAtEnd` at column-touching ends), keep default wall offsets `0.0 / 0.0` level-to-level, and let QC `Auto-Resolve` drop walls flush to beam soffits (`-500 mm` on a `3200 mm` story with `150 mm` slab + `350 mm` beam) whenever `cur_h >= drop + 0.75 ft`.
- **Live Revit 2024 Verification (`Project1`, `0` warnings, `0` errors):**
  - Grids: `E=0, D=3500, C=7300, B=11300, A=12745 mm` × `1=0, 2=4000, 3=7555, 4=9000, 5=12555 mm` (`0.0 mm` error vs printed overall `12745 mm` and bay chain `12555 mm`).
  - Model: `15` `C1-300x300` columns, `21` column-face-sliced `W1/W2` walls (including `45°` diagonal `D4→C5` and mid-bay Bedroom/Bath partitions), `21` `B1-250x350` beams under slab soffit, `1` 7-vertex polygonal `S1` concrete slab (`125.59 m²`) with staircase shaft void cutout.
  - Visually verified both `2ND FLOOR` plan view and `{3D}` view side-by-side against the input PDF.

### 17. BIMForum LOD 300 / ACI 318 Infill-Wall Slicing & Smart Beam-Soffit Stop (2026-12-28)
- **Engineering Standards Basis (BIMForum LOD 300 + ACI 318):**
  - Never run a single continuous wall through structural column cores (prevents unintended composite restraint / short-column effect in moment frames). Terminate every infill wall cleanly at the adjacent **column face** with `WallUtils.DisallowWallJoinAtEnd` at column-touching ends (`AllowWallJoinAtEnd` at free wall-to-wall corners).
  - Stop infill wall tops **strictly underneath the beam soffit** (`-(slab_thk_ft + beam_depth_ft)`) on normal stories to prevent beam-in-wall clash and short-column/deflection restraint.
- **Reconciling Short Plinth Stories with Beam-Soffit Stops (`grid_anchored_builder.py`, `wizard_ui.py`):**
  - `slice_wall_segment_around_columns(...)` automatically splits ANY continuous wall (horizontal, vertical, or `45°` diagonal) around every column footprint `(cx, cy, half_w_ft, half_d_ft)` on that level, exposing every column face cleanly (`clearance = 0.02 ft`).
  - `build_walls_on_grids(..., level_cols=g_cols, level_beams=g_beams, stop_at_beam_soffit=True)` drops `WALL_TOP_OFFSET = -(slab_thk_ft + eff_beam_depth_ft)` (derived from actual user `S1`/`B1` catalog dimensions!) whenever `story_h > soffit_drop + 1.0 ft` (e.g., `4000 - 150 - 350 = 3500 mm`), while clamping safely to `0.0` on short plinth stories (e.g., `+0 → +350 mm`) so Revit **never** throws `"The top of the Wall is lower than the base of the Wall."`.
  - If `level_cols` is omitted by a caller, `build_walls_on_grids` automatically scans live `OST_StructuralColumns` already placed in the Revit document so walls still slice cleanly around column faces.
- **Verified Baselines:** `COL_FACE_SLICER_PLAYTEST_PASS (4/4)`, `STRUCTURE_TYPE_CATALOG_TESTS_PASS (7/7)`, `HORIZUN_MULTI_AGENT_TESTS_PASS (6/6)`, `V2_PIPELINE_E2E_TESTS_PASS (6/6)`.

### 18. Structural BIM Intelligence Engine (SBIE) — Phase 0 Audit, Licence Register & Phase 1 Core (2026-12-28)
Developed on recoverable branch `sbie/phase1-foundation` (leaving `main` untouched) with zero redundant agent bloat:
- **Phase 0 Documentation (`docs/sbie/`):**
  - [01-existing-architecture-audit.md](../sbie/01-existing-architecture-audit.md): 20-point audit across 41 Python modules, 6 C# projects, 5 JSON schemas, bottlenecks, risks, and keep/refactor/replace matrix.
  - [02-research-and-licence-register.md](../sbie/02-research-and-licence-register.md): Verified 15+ external repos & licences:
    - **Commercial-safe active stack:** `ACadSharp 3.8.67` (MIT), `Horizun` pattern (Apache-2.0), `PaddleOCR` (Apache-2.0, Phase 2 sidecar), `Docling` code (MIT, Phase 2 sidecar), `NetworkX` pattern (BSD-3), `Pydantic` pattern (MIT), `manicotti` pattern (Clear BSD), `buildingSMART IDS`, `IfcOpenShell`/`IfcTester` (LGPL-3.0+, Phase 3 optional sidecar), Gemini API ToS.
    - **Flagged / excluded from closed bundling:** `CubiCasa5k` (`CC BY-NC 4.0`), `Ultralytics YOLO` (`AGPL-3.0` without Enterprise licence), `PN-EngineeringDatasets` (Research/Training Only), `Struct2BIM` (unavailable under exact URL).
  - [03-sbie-architecture-and-roadmap.md](../sbie/03-sbie-architecture-and-roadmap.md): 6-layer SBIE architecture mapping 12 conceptual agent roles onto the existing 7-agent Horizun orchestra + deterministic pure-Python engines, 14-step dependency DAG, and Phase 2/3 roadmap.
- **Phase 1 Pure-Python Core (`revit/Beamforge.extension/lib/beamforge/`, IronPython 2.7 & CPython 3 safe):**
  - `structural_graph.py` (Layer 4): NetworkX-style directed graph (`BELONGS_TO_LEVEL`, `ON_GRID`, `ASSOCIATED_FOUNDATION`, `SUPPORTS`, `FRAMES_INTO`, `SUPPORTED_BY`, `CONTAINS_OPENING`, `HOSTED_IN`) catching `orphan_beam`, `floating_column`, `missing_foundation`, `unsupported_slab`, `duplicate_node`, `contradictory_category`, and `dangling_edge`, plus `topological_build_order()`.
  - `sbie_ir_and_ids.py` (Layers 5 & 7): Versioned `sbie-ir-1.0` contract + buildingSMART IDS structural rules (`column`, `beam`, `foundation`, `slab`, `wall`), configurable scale-relative tolerances (`compute_scale_tolerances`), **5-state status model** (`modeled`, `modeled_unverified`, `awaiting_confirmation`, `failed`, `not_in_source`), and `export_structural_ids_xml(...)` for `IfcTester`.
  - `sbie_source_validator.py` (Layer 8): Source-to-model comparison reporting precision, recall, F1, count accuracy, coordinate MAE/max (mm), dimension MAE (mm), level/type mismatches, missing/extra/duplicate lists, and corrective actions.
- **Verified Baselines (`ALL_7_SUITES_PASSED`):**
  - `SBIE_CORE_TESTS_PASS (7/7)`, `STRUCTURE_TYPE_CATALOG_TESTS_PASS (7/7)`, `HORIZUN_MULTI_AGENT_TESTS_PASS (6/6)`, `V2_PIPELINE_E2E_TESTS_PASS (6/6)`, `BUILDING_MODEL_V2_TESTS_PASS (8/8)`, `RULE_ENGINE_V2_TESTS_PASS`, `DWG_ADAPTER_TESTS_PASS (3/3)`.

### 19. Unit-Aware Deterministic CAD + Vision Grid Engine — 4-Project Alignment Fix (2026-12-28)
Replaced fragile single-shot Vision grid extraction with a deterministic, unit-aware CAD-first + multi-model bay-array engine verified 1:1 against **all 4 real uploaded projects** (`mm`, `cm`, `ft-in`, and native binary `.dwg`):
- **Root Causes Found & Eliminated:**
  1. **10× centimeter scaling bug (`Final Sample.pdf`):** Declaring `cm` on `['500','333','500']` double-converted (`500 → 5000 → 500 mm`), producing a `1.33 m` grid instead of `13.33 m` and dropping Grid `1`.
  2. **Non-grid sheet selection bug (`winery.pdf` / `scribsave`):** Selecting `A005 GENERAL NOTES` or a cover sheet returned empty grids instead of skipping non-grid sheets to the real floor plan (`A100 LEVEL 1 - WINERY FLOOR PLAN`).
  3. **DWG entity truncation bug (`VIDESH BHAWAN` `.dwg`):** `ACadSharpDwgReader.cs` called `.Take(8000)` / `.Take(10000)` before prioritizing `GRID`/`AXIS` layer lines and texts, silently dropping X-grids `06` and `07` on dense A1 sheets.
  4. **Side-by-side multi-plan merging & noisy CAD bubbles:** A1 DWG sheets holding two floor plans side-by-side could merge into double X-grids, and `DIM`/`NOTE`/`FURN` texts polluted bubble labels (`600`, `CB`, etc.).
- **Permanent Fixes Applied:**
  - `src/Beamforge.Core/Cad/ACadSharpDwgReader.cs`: Prioritize `GRID`/`AXIS` layer lines (then `COL`/`WALL`/`BEAM`/`SLAB`/`FOOT` structural layers) and `GRID`/`AXIS` texts before `.Take(...)` JSON caps (`0 Warning(s), 0 Error(s)`).
  - `revit/Beamforge.extension/lib/beamforge/pdf_datum_extractor.py`:
    - `parse_dim_token_to_mm(...)` parses imperial `ft-in` with fractions (`11'-7 1/2"`), explicit suffixes (`mm`/`cm`/`m`/`in`), and bare numbers.
    - `normalize_bays_to_mm(...)` inspects raw numeric median **before** scaling (`≥1800` → `mm`, `150..999` & max `<1600` → `cm×10`, `1.5..15` & max `<30` → `m×1000`) so `cm`/`m` plans never suffer 10×/1000× collapse.
    - `accumulate_grids_from_bays(..., min_bay_mm=250.0, top_to_bottom=...)` accumulates exact coordinates in Python with zero LLM arithmetic and handles both top-to-bottom (`1..4`) and bottom-to-top (`1..5`) Y orders.
    - `extract_grids_from_cad_json(...)` (Priority #1 for DWG/DXF) isolates the primary plan cluster when horizontal/vertical gaps exceed `22 ft`, skips `DIM`/`NOTE`/`FURN` labels, and prefers outer-edge `GRID`/`AXIS` bubbles.
    - `_is_non_grid_sheet(...)` skips `GENERAL NOTES`, `COVER`, `SHEET INDEX`, `LEGEND`, `SCHEDULE`, and `STUDOCU` pages when picking floor plans; `_find_cad_json_for_row(...)` resolves `.cad.json` sidecars even for cropped `cropped_views/*_v1.png` sub-views, and `extract_datums_with_gemini_vision(...)` scans CAD vector grids **before** Gemini calls (so DWG grids succeed even when AI is offline/429).
    - `_score_bay_candidate(...)` scores up to 2 models from `GEMINI_MODEL` / `GEMINI_FALLBACK_MODELS` in `.env` by `N/(N-1)` count match + overall checksum + bay-range physics.
- **4-Project Verified Alignment Table (`input == output`):**
  - **Final Sample (`cm`, `THIRD BASEMENT`):** `X=[A,B,C,D]` (`0, 5000, 8330, 13330 mm`) × `Y=[4,3,2,1]` (`0, 5000, 8330, 13330 mm`) — **43.73 ft × 43.73 ft** (fixed from broken `1.33 m` & missing Grid `1`). Verified live in Revit 2024 `Project1` `Level 1` screenshot with reference dimensions.
  - **Scribsave (`mm`, `2ND FLOOR PLAN`):** `X=[E,D,C,B,A]` (`0, 3500, 7300, 11300, 12745 mm`) × `Y=[1,2,3,4,5]` (`0, 4000, 7555, 9000, 12555 mm`) — **0.0 mm error** (all property-line setbacks & `152.4 mm` sliver excluded).
  - **Winery (`ft-in`, `A100 LEVEL 1`):** `X=[1..10]` (`120.17 ft / 36,627 mm`) × `Y=[F..A]` (`37.04 ft / 11,290 mm`) — **0.0 mm error**.
  - **VIDESH BHAWAN (`.dwg`, `cad_vector`):** `X=[01..07]` (`0, 3750, 8550, 11530, 15280, 18730, 19230 mm` on `drw_003.cad.json`) × `Y=[H..A]` (`0, 1225, 3400, 7600, 14100, 20600, 26975, 28200 mm`) — **exact vector match**.
- **Verified Suites (`ALL_8_SUITES_PASSED`):** `tests/test_grid_extraction.py` (`7/7`) + all 7 prior suites (`SBIE_CORE 7/7`, `STRUCTURE_TYPE_CATALOG 7/7`, `HORIZUN 6/6`, `V2_E2E 6/6`, `BUILDING_MODEL_V2 8/8`, `RULE_ENGINE_V2`, `DWG_ADAPTER 3/3`).






