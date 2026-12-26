# Beamforge Master Guide

> **Status:** Authoritative single-entry reference for Beamforge developers, Revit 2024 users, and autonomous agents.  
> **Portability Guarantee:** Zero project-specific PDF names, zero hard-coded coordinates, zero personal absolute machine paths, zero secrets, and zero API keys. Use repo-relative paths and `%LOCALAPPDATA%` only.

---

## 1. Architecture & Pipeline Lock Status

Beamforge converts multi-sheet architectural/structural PDF drawing sets into verified Revit 2024 BIM models through a phased pipeline. **Steps 1–3 are PERMANENT and locked**; **Step 4+ are modular and evolvable**.

```mermaid
flowchart LR
    S0["Auto-Start Backend & Revit Context"] --> S1["Step 1: Intake [PERMANENT]"]
    S1 --> S2["Step 2: Assign [PERMANENT]"]
    S2 --> S3["Step 3: Grids & Levels [PERMANENT]"]
    S3 --> S4["Step 4: Overlay [EVOLVABLE]"]
    S4 --> S5["Step 5: Validate & Build [EVOLVABLE]"]
    S5 --> S6["Step 6: QA & Arch Phase 2 [EVOLVABLE]"]
    S6 --> S7["Step 7: 10-Sheet A1 Set [EVOLVABLE]"]
```

| Stage | Status | Primary Responsibility | Key Modules / Specs |
|---|---|---|---|
| **Auto-Start** | **PERMANENT** | Launch backend detached, poll `/api/licence/status`, bind active Revit doc & units | `panel_ui.py` |
| **Step 1 — Intake** | **PERMANENT** | PDF-only upload, active Revit context read, `ExternalEvent` unit switcher | `panel_ui.py` |
| **Step 2 — Assign** | **PERMANENT** | Clutter-free Title-Block-First sheet classification, `ground_plan` key, clickable previews | `pdf_input_study.py` |
| **Step 3 — Grids & Levels** | **PERMANENT** | Gemini Vision (TLS 1.2) → in-memory CSV bus → Revit Levels & Grids with Y-axis guard & 3D extents | `pdf_datum_extractor.py`, `datum_csv_bus.py`, `pdf_stack_setup.py` |
| **Step 4 — Overlay** | Modular / Evolvable | Place scaled floor-plan PDFs on locked Grids & Levels origin corners | [guide.md](guide.md) |
| **Step 5 — Validate & Build** | Modular / Evolvable | Think-Before-Execute gate, calibrated extraction, serial Revit structural build | [guide.md](guide.md), [sketch2bim-2510-20838-guide.md](sketch2bim-2510-20838-guide.md) |
| **Step 6 — QA & Arch Phase 2** | Modular / Evolvable | Read-back verify, clash checks, exterior skins, landscaping, entourage | [architecture-guide.md](architecture-guide.md) |
| **Step 7 — 10-Sheet A1 Set** | Modular / Evolvable | Plans, sections, elevations, grouped schedules, IS:456 rebar, BOQ, 3D perspectives | [architecture-guide.md](architecture-guide.md) |

---

## 2. Locked Permanent Pipeline (Steps 1–3)

> **Rule:** Do **not** alter the contracts, role keys, CSV schema, or Revit API guards of Steps 1–3 without explicit approval and full regression verification.

### Auto-Start & Runtime Safety
- Clicking **Open Beamforge** in the single `Beamforge.panel` ribbon tab calls `panel_ui.show_panel(...)`, which checks both `Beamforge.exe` and `Beamforge.Backend.exe`, starts the backend detached (`CreateNoWindow = True`), polls `/api/licence/status`, reads active Revit `doc.Title` and `SpecTypeId.Length`, and auto-binds the matching backend project (no manual `New Project`).
- **Modeless WPF Threading Rule:** Every Revit document write (`Apply Revit Units`, `Create Grids & Levels`, `Push Stacked PDFs`) **must** dispatch through `_run_in_revit` (`ExternalEvent`). Never call `Transaction.Start()` directly on the WPF UI thread.
- **IronPython 2.7 Safety:**
  - Never access bare `.Name` on Revit `Element` / `ElementType` — use `family_loader.get_element_name()` / `set_element_name()`.
  - Use `clr.Reference[Family]()` / `clr.Reference[FamilySymbol]()` for `LoadFamily` / `LoadFamilySymbol`.
  - Use `ViewPlan` (never non-existent `FloorPlanView`).
  - Set `t.daemon = True` after instantiating `threading.Thread` (do not pass `daemon=` kwarg).
  - Log full exceptions to the bottom `Log` box — no silent UI failures.

---

### Step 1 — Intake (`PERMANENT`)
- **PDF-only input** (`*.pdf`) rendered locally to non-zero PNGs (`Windows.Data.Pdf`, `$ErrorActionPreference = "Stop"`, reject 0-byte outputs) and read offline with `Windows.Media.Ocr` before classification.
- **Revit auto-context:** Reads the active Revit project title and active `SpecTypeId.Length` display unit automatically.
- **Live unit switcher:** Users switch Revit's Length display unit (`mm`, `cm`, `m`, `ft-in`, `ft`, `in`) directly from Beamforge via **`ExternalEvent`** (`doc.SetUnits` inside `_run_in_revit`).
- **Unit discipline:** Explicit conversion to Revit internal feet (`1 ft = 304.8 mm`) — never mix metric and imperial families inside `config/families.json`.

---

### Step 2 — Assign (`PERMANENT`)
- **Clutter-free table schema:** `# | Preview | PDF Sheet | Assigned Level / Role | Revit View Name | Description / Parameters`.
  - **No** `Order / Del`, `Incl.`, or `Elev` columns on Step 2 (all elevations live exclusively in Step 3).
  - Every sheet is included (floor plans → `FloorPlan` views; non-buildable sheets → dedicated `Drafting Views` and active `studyContext`).
- **Clickable preview:** Clicking a PDF thumbnail opens a full-size preview dialog. `Upload More PDF` appends additional PDFs without clearing existing sheets.
- **Title-Block-First classification** (`pdf_input_study.py`; full spec in [pdf-input-study-guide.md](pdf-input-study-guide.md)):
  1. **Sheet Number Prefix + Drawing Title** (`dwg. title`, `sheet no.`) and **Cover Sheet Drawing Set List** govern over body text.
  2. `COVER SHEET`, `GENERAL NOTES` (`A003–A005`, `NTS`), `SITE PLAN`, `CODE ANALYSIS`, and `ROOF PLAN` are always `reference` (`selected = False`) — never misclassified as `Ground Floor Plan`.
  3. **Elevation** (`A2xx`) and **Section** (`A3xx`) sheets classify before generic room/level keyword matches. Flag title-block cardinal typos when the view callout and Cover Sheet Drawing Set List disagree with the title block.
  4. **Canonical role key:** Always use **`"ground_plan"`** (matching `panel_ui.ROLE_OPTIONS` and `BUILDABLE_ROLES`), never `"ground_floor_plan"`.
  5. **Ambiguous text sheets** default to `reference` — never guess a buildable floor plan.
  6. Filter out truncated ceiling height annotations (`< 6 ft`) so bogus `0' CLG HT.` never appears.

---

### Step 3 — Grids & Levels Study (`PERMANENT`)
> Full API & research background: [revit-grids-levels-research-guide.md](revit-grids-levels-research-guide.md) and [../guidelines/grid-and-level-rules.md](../guidelines/grid-and-level-rules.md).

#### A. Gemini Vision Extraction (`pdf_datum_extractor.py`)
- Sends actual rendered **Floor Plan** and **Elevation** PNGs via **.NET `HttpWebRequest` + `SecurityProtocolType.Tls12`** (IronPython 2.7 `urllib2` TLS is broken inside Revit 2024).
- Model comes from `GEMINI_MODEL` in `.env` with `temperature: 0`, strict `responseSchema`, `responseMimeType: application/json`; skips cleanly when `BEAMFORGE_STANDALONE=true`.
- **Levels (from Elevations/Sections):** Verbatim datum names anchored at **Grade = `0'-0"`**; `(BELOW GRADE)` floors receive **negative elevations**; checksum verifies `Σ(ΔZ_story) = Z_top − Z_bottom`.
- **Grids (from Floor Plans):** Circular bubble labels (`1..N` along X, `A..Z` along Y) with cumulative bay offsets; checksum verifies `Σ(bay_i) = max(posFt) − min(posFt)`. Adjacent bays `< 3.0 ft` are flagged as **`Elbow (<3ft)`**.

#### B. In-Memory CSV Bus (`datum_csv_bus.py`)
- Single source of truth connecting **Vision Extractor → Step 3 UI Tables → `ExternalEvent` Revit Builder**.
- Uses `StringIO` + `csv` **strictly in memory** (IronPython 2.7 safe fallback to `io.StringIO`). **Zero intermediate CSV files written to disk.**
- **Levels CSV columns:** `name, elevation_ft, is_building_story, sheet_name`
- **Grids CSV columns:** `axis, name, pos_ft, bay_label`

#### C. Y-Axis Orientation Guard (Canonical Revit Plan Orientation)
- Both `pdf_datum_extractor.py` and `pdf_stack_setup.py` enforce canonical Revit orientation so horizontal grids are never mirrored vertically between PDF and Revit:
  - Grid **`A`** (first alphabetical Y-label) sits at **TOP (`+Y`)**.
  - Last alphabetical Y-label (e.g., **`F`**) sits at **BOTTOM (`0.0`)**.
  - When `'A'` sits below the last Y-grid, Y positions are inverted cleanly via `posFt = round(max_y - posFt, 4)`.

#### D. Atomic Revit Datum Creation (`pdf_stack_setup.py`)
Executed via `ExternalEvent` inside Revit 2024:
1. **Annotation Head Families:** Load `Grid Head - Circle.rfa` (`BuiltInParameter.GRID_HEAD_TAG`) and `Level Head - Circle.rfa` (`BuiltInParameter.LEVEL_HEAD_TAG`) from `%REVIT_LIBRARY_DIR%\Annotations` using `clr.Reference[Family]()`.
2. **Levels & `BLUE` / `BLACK` Markers:**
   - Set `BuiltInParameter.LEVEL_IS_BUILDING_STORY`:
     - **`1` (BLUE marker):** Floor / Roof plan levels. Query non-template `ViewPlan` elements with `GenLevel.Id == level.Id`; auto-create missing `FloorPlan` views via `ViewPlan.Create(doc, floorPlanViewFamilyType.Id, level.Id)` so the level head is clickable and appears in the Project Browser.
     - **`0` (BLACK marker):** Reference-only datums (e.g., `U.S. LEVEL TWO CEILING`, `T.O. ARCHITECTURAL SCREENS`).
3. **Grids & 3D Vertical Extents:**
   - Create orthogonal `Grid` lines with exact sheet bubble labels (`1..N`, `A..Z`).
   - Call `Grid.SetVerticalExtents(min_level_z - 3.0, max_level_z + 3.0)` so **every Grid intersects every Level** (including below-grade basements and roof screens).
   - Call `ShowBubbleInView(DatumEnds.End0 | End1, view)` and flag close-bay elbows `< 3.0 ft`.

---

## 3. Modular / Evolvable Pipeline (Step 4+)

> **Status:** Kept as-is for current operation and **scheduled for future refinement**. Do not treat Step 4+ implementation details as frozen contracts. Detailed structural/architectural specs remain in the linked companion guides.

- **Step 4 — Overlay:** Place scaled floor-plan PDFs at their origin corners on top of Step 3's locked Grids & Levels via `ExternalEvent` (single transform: `worldFt = (imagePx - originPx) / pixelsPerFoot`; missing calibration is a visible error state).
- **Step 5 — Validate & Build (Structure Phase 1):**
  - Run `plan-before-build` gate before any Revit `Transaction` (calibration lock, zero upper-floor footings, vertical load-path alignment, build order).
  - Approve once per floor on the aligned overlay.
  - Serial build order: `W1` exterior walls + `C1` columns (verify gate) → `B1` beams → `W2` interior partitions → `S1` slabs → `D1–D3` / `WIN1–WIN3` openings → `F1` footings (ground floor only, `levelElevationFt <= 0.1`) → `STR` stair (`StairsEditScope` from `Autodesk.Revit.DB` outside normal transactions).
  - Enforce key structural invariants documented in [guide.md](guide.md): outward `W1` wall orientation, unique sized `FamilySymbol` names, wall slicing at column faces, `>= 0.90 ft` opening-to-column jamb clearance, beam soffit clearance, uniform square columns, zero upper-floor footings, and `top_off_ft = -t_slab` for top-level columns.
- **Step 6 — QA, Live Sync & Architecture Phase 2:**
  - Read-back compare by `BF_ID` against approved extraction (`disconnected == 0`).
  - Free-text prompts map to strict whitelisted JSON action patches (never arbitrary AI-written Python). Destructive/visibility actions always require explicit confirmation.
  - Architecture Phase 2 (when requested): exterior stucco skins, clamped GF wraps, window surrounds, breeze-block colonnades, rooftop sky garden, multi-part entourage, and `BooleanOperationsUtils` clash checks — see [architecture-guide.md](architecture-guide.md).
- **Step 7 — 10-Sheet A1 Construction Set (`A-101`–`A-402`):**
  - Single-building plans (`1:100`), sections & elevations (`1:85`), facade wall sections (`1:45` / `1:20`), zero-`<varies>` grouped schedules with IS:456 rebar, Tier-2 Indian Market Cost BOQ, schematic opening elevations, 3D details (`A-401`), and 2×2 3D perspectives (`A-402`) — see [architecture-guide.md](architecture-guide.md).

---

## 4. Companion Guides & References

| Guide | Focus |
|---|---|
| [guide.md](guide.md) | Autonomous structural modeling phases, wall/column/opening/roof math invariants, and Phase 0–5 safety rules |
| [pdf-input-study-guide.md](pdf-input-study-guide.md) | Title-Block-First classification, elevation datum parsing, Grids vs Levels rules, and Black vs Blue level heads |
| [revit-grids-levels-research-guide.md](revit-grids-levels-research-guide.md) | Revit 2024 API `DatumPlane` / `Grid` / `Level` spec, academic PDF-to-BIM papers, and engineering checksums |
| [autocad-symbols-and-standards-guide.md](autocad-symbols-and-standards-guide.md) | Industry AutoCAD / AIA CAD Layer Guidelines (`A-WALL`, `S-COLS`, `A-GRID`, etc.) and drafting symbol standards |
| [architecture-guide.md](architecture-guide.md) | Architecture Phase 2 modeling, exterior finishes, landscaping, clash checks, and A1 construction sheet set |
| [sketch2bim-2510-20838-guide.md](sketch2bim-2510-20838-guide.md) | Sketch2BIM (`arXiv:2510.20838`) multi-agent pipeline, Agents `A1`–`A6`, and geometric verification equations |
| [../guidelines/grid-and-level-rules.md](../guidelines/grid-and-level-rules.md) | Project-agnostic grid/level CSV workflow and vertical stack formula |

---

## 5. Never-Repeat Engineering Guardrails

1. **Dead `FloorPlanView` import:** Never import `FloorPlanView` from `Autodesk.Revit.DB`; always use `ViewPlan`.
2. **TLS 1.2 in IronPython 2.7:** Always use `.NET HttpWebRequest` with `SecurityProtocolType.Tls12` for Gemini Vision HTTPS calls.
3. **Modeless WPF transactions:** Always marshal Revit writes through `_run_in_revit` (`ExternalEvent`).
4. **Role key consistency:** Keep Python study/extractor role keys aligned 1:1 with `panel_ui.ROLE_OPTIONS` (`"ground_plan"`, never `"ground_floor_plan"`).
5. **No disk leaks for CSV bus:** Keep Step 3 datum CSVs strictly in memory (`datum_csv_bus.py`).
6. **Zero silent defaults or guessed datums:** Missing calibration is a visible error state; real elevations come from Elevation/Section sheets anchored at Grade = `0'-0"`.
7. **Security & hygiene:** Never commit or print `.env`, `GEMINI_API_KEY`, `BEAMFORGE_BRIDGE_TOKEN`, `*.pfx`, `*.db`, `dist/`, or personal absolute paths. Log playtest mismatches in `lessons-learned.md` — never edit `tests/fixtures/*.expected.json` to mask bugs.
