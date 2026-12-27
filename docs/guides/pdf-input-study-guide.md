# Beamforge PDF Input Study Guide

> **Purpose:** General, project-agnostic rules for accurately reading, classifying, and extracting datum elevations, grids, and background context from ANY uploaded architectural/structural PDF drawing set.
> **Learned from:** Real-world multi-page PDF intake review (`2026-12-26`). Every rule applies to **all future PDFs**, never hardcoded to a single project.

---

## 1. Title-Block-First Sheet Classification (Never Body-Text Guessing)

Naive full-page OCR keyword matching fails catastrophically on **General Notes** sheets because body paragraphs mention words like *"ground"*, *"floor"*, *"slab"*, *"footings"*, and *"walls"*.

### Mandatory Priority Order
1. **Sheet Number Prefix + Drawing Title (Highest Priority)**
   - **Reference / Non-Buildable (`role = "reference"`, `selected = False`):**
     - Title or sheet text matches: `COVER SHEET`, `TITLE SHEET`, `DRAWING SET LIST`, `GENERAL NOTES`, `NOTES`, `SPECIFICATIONS`, `SITE PLAN`, `LOCATION PLAN`, `KEY PLAN`, `CODE ANALYSIS`.
     - Sheet number matches `A0xx` / `G0xx` / `T0xx` (cover, site, general notes) with no explicit floor plan title.
     - Scale is `NTS` (Not To Scale) with `NOTES` / `LEGEND` / `INDEX`.
   - **Roof / Terrace Plan (`role = "roof_plan"`, `selected = True` — topmost part of building):**
     - Title matches: `ROOF PLAN`, `ROOF FRAMING`, `TERRACE PLAN`, `TERRACE FLOOR PLAN`, `MUMTY PLAN` (always check `elevation`/`section` first so `"Roof Line"` on elevations stays `elevation`).
     - Maps to the topmost `Roof` / `Terrace` / highest building `Level` (zero footings!).
   - **Elevation (`role = "elevation"`, `selected = False`):**
     - View callout or title contains `ELEVATION`, `NORTH ELEVATION`, `SOUTH ELEVATION`, `EAST ELEVATION`, `WEST ELEVATION`, `FRONT`, `REAR`, `SIDE`.
     - Sheet number matches `A2xx`.
     - **Important Typo Guard:** If the title block says one cardinal direction (e.g., `EAST ELEVATION`) but the **view callout** AND **cover sheet drawing list** both say another (e.g., `WEST ELEVATION`), flag the discrepancy in the study info box and prefer the callout + drawing list.
   - **Section (`role = "section"`, `selected = False`):**
     - Title contains `SECTION`, `WALL SECTION`, `DETAIL SECTION`, or sheet number `A3xx`.
   - **Schedule (`role = "schedule"`, `selected = False`):**
     - Title contains `SCHEDULE`, `DOOR SCHEDULE`, `WINDOW SCHEDULE`, `FINISH SCHEDULE`.
   - **Foundation (`role = "foundation"`, `selected = False`):**
     - Title contains `FOUNDATION PLAN`, `FOOTING PLAN`, `PILING PLAN`, or sheet number `S100`/`S0xx` foundation.
   - **Buildable Floor Plans (`selected = True`):**
     - Must explicitly match a floor-plan title (NOT `GENERAL NOTES`, NOT `SITE PLAN`, NOT `ROOF PLAN`, NOT `COVER SHEET`).
     - `LEVEL 1` / `GROUND FLOOR` / `MAIN FLOOR` / `LOWER LEVEL` / `FLOOR PLAN 1` → `ground_floor_plan`
     - `LEVEL 2` / `FIRST FLOOR` / `SECOND FLOOR` (when Level 1 is Ground) → `first_floor_plan`
     - `LEVEL 3` / `UPPER FLOOR` / `THIRD FLOOR` → `second_floor_plan`
     - Ordered strictly by parsed level number (`LEVEL 1 < LEVEL 2 < LEVEL 3 < ...`).

2. **Cover Sheet Drawing Set List Cross-Check**
   - Always scan `A001` / Cover Sheet OCR for `Axxx <Title>` entries.
   - Use this canonical table to verify and correct individual sheet titles and detect title-block typos.

3. **Never Default to `Ground Floor Plan`**
   - When a sheet is ambiguous or has text-heavy notes, classify it as **`reference`** (`selected = False`) and mark it for review — **never** auto-assign an ambiguous text sheet as a buildable `Ground Floor Plan`.

---

## 2. Elevation & Vertical Datum Extraction (Zero Guesswork)

**Rule:** Never fill floor elevations with arbitrary `0, 10, 20, 30, 40, 50` placeholders when Elevation sheets exist in the PDF.

### How to Derive Real Level Elevations
1. Scan all **`elevation`** and **`section`** sheets for datum labels:
   - `T.O.` (Top of), `U.S.` (Underside of), `F.F.L.` (Finished Floor Level), `GRADE`, `PARAPET`, `CEILING`, `ROOF`.
2. Parse imperial (`17'-10"`, `12'-4"`, `1'-6"`, `10'-0"`, `3'-0"`) and metric (`3050 mm`, `3.20 m`) vertical dimension strings.
3. Anchor the vertical datum stack at the **Grade line (`0'-0"`)** — never assume the lowest below-grade floor is `0'-0"`.
   - Floors labeled `(BELOW GRADE)` receive **negative elevations** relative to Grade (e.g., `T.O. LEVEL 1 (BELOW GRADE)` = **`-17'-10"` / `-17.833 ft` / `-5435.6 mm`**).
   - Above-grade levels accumulate upward verbatim from the elevation sheet:
     - `EAST GRADE HT.` = **`0'-0"`** (`0.000 ft` / `0.0 mm`)
     - `U.S. LEVEL TWO CEILING` = **`+12'-4"`** (`+12.333 ft` / `+3759.2 mm`)
     - `T.O. LEVEL 3 FLOOR` = **`+13'-10"`** (`12'-4" + 1'-6"` = `+13.833 ft` / `+4216.4 mm`)
     - `U.S. LEVEL 3 CEILING` = **`+23'-10"`** (`13'-10" + 10'-0"` = `+23.833 ft` / `+7264.4 mm`)
     - `T.O. ROOF PARAPET` = **`+26'-10"`** (`23'-10" + 3'-0"` = `+26.833 ft` / `+8178.8 mm`)
     - `T.O. ARCHITECTURAL SCREENS` = **`+28'-10"`** (`26'-10" + 2'-0"` = `+28.833 ft` / `+8788.4 mm`)
   - **Checksum rule:** Verify the sum of the vertical dimension segments matches the overall dimension string printed on the sheet (`12'-4" + 1'-6" + 10'-0" + 3'-0" + 2'-0" = 28'-10"`).
   - **Verbatim naming rule:** Always name Revit `Levels` verbatim from the elevation sheet datum labels — never invent generic `Level 4` / `Level 5` names.
4. Convert all derived elevations cleanly into the active **Revit project length unit** (`mm`, `cm`, `m`, `in`, or `ft`) before displaying in the **Elev** column and **Grids & Levels Study** step.
5. **Ceiling Heights:** Also extract explicit `CLG HT.` annotations from floor plans (`14'-0" CLG HT.`, `12'-0" CLG HT.`) to display in the Project Description box.

---

## 3. Background Input Study Context (Active Even When Not Placed)

Non-floor-plan sheets (Cover, Site Plan, General Notes, Elevations, Sections, Schedules, Roof Plan) are **NOT** placed as floor-plan image underlays in Revit, **but remain actively loaded in `studyContext`**:
- **Cover Sheet:** Project title, address, building form, applicable codes, gross floor areas (GFA), consultants, revision status (`SUBMIT FOR ZONING` vs `ISSUED FOR CONSTRUCTION`).
- **Site Plan:** Lot area, frontage roads, setbacks, existing vs proposed footprint notes.
- **General Notes:** Building code governing rules (e.g., BCBC 2018 / IS / IBC), stair rise/run limits, guard heights, concrete/framing standards, moisture clearances.
- **Elevations:** Vertical datum elevations, parapet heights, overall building height, title-block discrepancies.
- **Roof Plan:** Parapet notes, roof slope (`2%` / `1:50`), roof drain (`RD`) locations.

The **Project Descriptions & Derived Elevations** info box surfaces this extracted context directly inside **Step 2 — Assign** and **Step 3 — Grids & Levels**, driving the Revit Level elevations automatically without manual re-typing.

---

## 5. Grids vs Levels — Never Confuse Them

| Feature | Where to Read It | Visual Marker on Drawing | Output in Revit |
|---|---|---|---|
| **Grids** | **Floor Plans** (`A100`, `A101`, `A102`, ...) | **Circular bubble** containing a **single letter (`A, B, C...`) or number (`1, 2, 3...`)** at the end of a dashed axis line, connected by a **bay spacing dimension chain** | Vertical & horizontal Revit `Grid` elements labeled with the **exact bubble label** |
| **Levels** | **Elevations / Sections** (`A200–A203`, ...) | **Horizontal datum line** with labels like `T.O.`, `U.S.`, `GRADE`, `PARAPET` and a **vertical dimension chain** | Revit `Level` elements named **verbatim** from the sheet, anchored at Grade = `0'-0"` |

### Rules for Auto-Detecting Datum Grids (No Manual User Entry)
1. Never ask the user to manually type comma-separated grid offsets when floor plans contain grid bubbles and bay dimensions.
2. Scan **floor plan** sheets for:
   - **Numeric bubble chain** (`1, 2, 3, ..., N`) + horizontal bay spacings → vertical grid lines along **X** (labeled `1..N` verbatim).
   - **Letter bubble chain** (`A, B, C, ..., Z`) + vertical bay spacings → horizontal grid lines along **Y** (labeled `A..Z` verbatim, top-to-bottom).
3. Accumulate bay spacings from `0'-0"` and verify the **total span checksum** matches the overall building dimension when printed.
4. Keep **exact bubble labels** when creating Revit `Grid` objects (never swap `A..F` onto X when the drawing puts `1..10` on X!).
5. Lay down **Levels and Grids FIRST** inside **Step 3 — Grids & Levels**, then overlay floor-plan PDFs at their origin corners inside **Step 4 — Overlay**.

---

## 6. Complete Verified Workflow Record (Locked 2026-12-26)

1. **Auto-Start Backend:** Clicking **Open Beamforge** automatically starts `Beamforge.exe` / `Beamforge.Backend.exe` detached and waits for `/api/licence/status`.
2. **Revit Context & Unit Switcher (`Step 1 — Intake`):** Reads active Revit `Project` name and `Length` units automatically. Users can switch Revit units (`mm`, `cm`, `m`, `ft-in`, `ft`, `in`) directly from Beamforge via `ExternalEvent` (`_run_in_revit`) — never run a Revit `Transaction` directly on the WPF UI thread.
3. **PDF Only & Title-Block-First Assignment (`Step 2 — Assign`):**
   - Serial numbers (`#`), clickable PDF preview thumbnails, no `Order / Del` column, no `Incl.` checkbox — **every sheet is included** (Floor Plans → `FloorPlan` views; Notes/Cover/Site/Roof/Elevations → dedicated `Drafting Views`).
   - Uses `"ground_plan"` (matching `ROLE_OPTIONS` / `BUILDABLE_ROLES`) — never `"ground_floor_plan"`.
   - Filters out truncated ceiling heights (`< 6 ft`) so bogus `0' CLG HT.` never appears.
   - `Upload More PDF` appends additional PDFs without clearing existing sheets.
4. **Grids & Levels Study (`Step 3 — Grids`):**
   - Pulls exact verbatim `Levels` from **Elevation sheets** (or live Revit Levels fallback) anchored at Grade = `0'-0"` (negative elevations for `(BELOW GRADE)` floors).
   - Pulls exact `Grids` (`1..10`, `A..F`) from **Floor Plan grid bubbles & bay dimensions** automatically (read-only display, zero manual typing).
   - Keeps all non-floor-plan PDFs active in `Background Input Study Context`.
5. **Overlay (`Step 4 — Overlay`):** Places floor-plan PDFs aligned at their origin corners on top of the laid-out Grids & Levels via `ExternalEvent`.

---

## 7. Black vs Blue Level Markers — Project Browser Plan Views Rule

In Revit, a **black level head** means the `Level` element exists mathematically, but has **no attached plan view** in the Project Browser (it does not appear under *Floor Plans* or *Structural Plans* until manually added via **View → Plan Views → Floor Plan / Structural Plan**). A **blue level head** means a plan view is attached and clickable.

### Mandatory Beamforge Rule
1. After creating or renaming any `Level` intended as a buildable/viewable floor (or roof):
   - Query all non-template `ViewPlan` elements whose `GenLevel.Id == level.Id`.
   - If no `FloorPlan` view exists for that level, **automatically create one** with `ViewPlan.Create(doc, floorPlanViewFamilyType.Id, level.Id)` and name it to match the `Level`.
   - When creating structural documentation, also support creating a matching `StructuralPlan` (`ViewFamily.StructuralPlan`) with the same logic.
2. Reference-only datum markers (e.g., `U.S. LEVEL TWO CEILING`, `U.S. LEVEL 3 CEILING`, `T.O. ARCHITECTURAL SCREENS`) stay as **black datum levels** by design (they are height references, not floor plans).
3. Log how many missing plan views were added to the Project Browser so the user never has to hunt under **View → Plan Views** manually.

