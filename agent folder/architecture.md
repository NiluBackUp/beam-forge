# Beamforge Architecture

Beamforge by Jodiac. A local Windows application that reads a floor plan
(image or PDF, one floor at a time), extracts coordinates with an AI agent,
lets the user correct and approve every coordinate and parameter, then builds
the model in Revit 2024 through a pyRevit extension, with a generated Dynamo
graph (`.dyn`, one per floor) as a required, inspectable output.

Free and open source. MIT licence for Beamforge's own code. Third-party
components keep their own licences (pyRevit is GPL v3; Autodesk family
library content is not relicensed by Beamforge).

## Locked decisions

- Revit **2024 only** in v1. The installer detects installed Revit versions
  and refuses unsupported ones clearly. Later versions arrive by update.
- One **.exe installer**, admin rights available, installs on machines with
  nothing pre-installed. It downloads every required file, including a
  pinned pyRevit, and preserves any existing pyRevit tools and settings.
- **Local SQLite** database. No cloud database. Numbered SQL migrations in
  `migrations/`. Blobs (plans, PDFs, generated `.dyn`, logs) stored locally,
  content-addressed by SHA-256. GitHub is for code, releases, and updates,
  never for user project blobs.
- AI agent uses a **Gemini API key from Google AI Studio**, supplied by the
  user, stored only on the local machine. The only online computing is
  Gemini reading the plan. Everything else is local.
- **Localhost popup application**, opened on click from Windows or from the
  Revit ribbon. Backend runs only while the app is open. No public web
  frontend, no login, single local user.
- Generated **Dynamo `.dyn` per floor is required** and is also given back
  to the AI agent as part of the repair/verification loop.
- The user **approves exact coordinates** before anything is built.
  Extraction is verified **three times** before results are presented.
- Updates through **GitHub Releases**. Projects, database, and API keys are
  **kept on uninstall**.
- No icon exists yet: favicon and icon generation is an explicit build task
  (installer icon, app icon, favicon, pyRevit ribbon icons, light and dark).

## Sample plan reference

`sample-first-floor-plan.webp` is the v1 reference input: a first floor plan
at 1/4" = 1'-0", overall 36'-0" wide, with family room, dining room, kitchen,
deck, bath, bedroom, entry, porch, and 1-car garage. It carries readable
dimensions, door tags (01-08, 19), stair notes (up 17 risers, down 15 risers
to basement), and wall construction notes (exterior 2x6 at 16" OC with vinyl
siding; interior 2x4). Beamforge must:

- read dimensions, tags, room names, and notes, not only line geometry;
- detect the construction system from the notes (this sample is US wood
  frame) instead of forcing one structural system on every plan;
- treat the sample as a test fixture with a known expected extraction, used
  by the QA agent in every verification run.

## System overview

```text
Beamforge desktop app (popup window, localhost UI)
  |
  v
Local backend (127.0.0.1 only, starts on click)
  |-- SQLite (beamforge.db) + migrations/
  |-- Local blob store (SHA-256 paths)
  |-- Gemini agent workflow (plan reading only, online)
  |-- Deterministic geometry validator (no AI)
  |-- Dynamo graph generator (one .dyn per floor)
  |
  v  localhost bridge, token required
pyRevit extension inside Revit 2024 (Beamforge.extension)
  |-- Ribbon: Open Beamforge, Build Approved Floor, Health Check, Repair
  |-- Routes API on 127.0.0.1:48884 (localhost only, never LAN)
  |-- ExternalEvent queue: all model changes in valid Revit API context
  |-- Python builder: transactions per element group, floor by floor
  v
Revit model (elements tagged BF_ID / BF_Code / BF_Floor)
```

## Components

### 1. Desktop app and frontend

- Popup application window (WebView2 shell or equivalent) rendering the
  localhost UI. Opened from the Windows shortcut or the Revit ribbon button;
  both start the backend if it is not running and focus the same window.
- Screens: projects, floor plan upload (image/PDF per floor), extraction
  review with editable overlay on the plan, parameter editor, build queue,
  element browser, settings (API key, endpoints, defaults), health check.
- The overlay is the approval surface: walls, openings, columns, stairs,
  rooms, and furniture shown on the plan image; every item selectable,
  draggable, and editable before approval.

### 2. Backend

- Local HTTP service bound to `127.0.0.1` only. Port and host come from
  `.env` (`BEAMFORGE_HOST`, `BEAMFORGE_PORT`), never hard-coded.
- Owns SQLite, blob storage, migrations, Gemini calls, validation, Dynamo
  generation, the Revit bridge client, update checks, and logging.
- PDF input is rendered page by page to images locally before AI reading.
- No endpoint is exposed to the LAN. The bridge token
  (`BEAMFORGE_BRIDGE_TOKEN`) is generated at install and required on every
  backend-to-Revit call.

### 3. AI agent workflow (Gemini)

- Key and model from `.env` (`GEMINI_API_KEY`, `GEMINI_MODEL`,
  `GEMINI_API_BASE_URL`). The key is never committed, never shipped in the
  installer, never written to the database in plain text.
- The agent returns strict structured JSON only, validated against a schema:
  scale, grids, walls, openings (D1/D2/D3, W1/W2/W3 with sill heights),
  rooms, columns, beams, footings, stairs, ceilings, furniture, fixtures,
  each with coordinates, confidence, and the plan evidence it came from.
- The agent never writes or executes arbitrary Revit code. It proposes
  coordinates and parameters; deterministic generators and the pyRevit
  builder do the building. AI repair retries are capped
  (`GEMINI_MAX_RETRIES`) and every retry is logged.

### 4. Three-pass verification

1. **Pass 1, extraction:** Gemini reads the plan into the JSON contract.
2. **Pass 2, independent re-read:** a second read compares against pass 1;
   disagreements are flagged item by item, never silently merged.
3. **Pass 3, deterministic geometry validation:** closed wall loops,
   openings hosted on walls, columns on grid/wall intersections, beam ends
   landing on columns, beams under slab with slab depth respected, stair
   riser/tread/headroom, sill and lintel heights, room closure, furniture
   inside its room and clear of door swings.

Only after all three passes does the user see results, correct them on the
overlay, and approve exact coordinates. No approval, no build.

### 5. Parameters: defaults the user can always change

`config/parameters.default.json` holds the shipped defaults (external wall
9", internal wall 4.5", D1 3'-0" x 7'-0", D2 2'-6" x 7'-0", D3 2'-3" x
7'-0", W1/W2 sill 3'-0", W3 sill 5'-0", lintel 7'-0", floor height 10'-0",
ceiling 9'-0", slab 5", beam 9" x 12", column 9" x 12", footing 72" x 48" x
18", stair riser 7", tread 11").

Every parameter is editable at four levels, most specific wins:
**global default -> project -> floor -> element type (D1, W2, ...) -> single
element**. This applies to every element visible in the workspace: walls,
doors, windows, columns, beams, footings, slabs, stairs, ceilings, rooms,
furniture, and fixtures. Changing a parameter after a build queues an update
job for the affected elements only.

### 6. Element identity and editing

- Every element carries a stable Beamforge ID plus shared parameters
  `BF_ID`, `BF_Code` (D1, W2, COL, BM, FTG, ...), and `BF_Floor` in Revit.
- SQLite maps Beamforge ID -> Revit UniqueId (stable) and ElementId
  (session). Edit, swap family/type, move, or remove any element from the
  app by Beamforge ID; the change is sent as a bridge job and applied in a
  Revit transaction. Deleting in Revit is detected on the next sync and
  reported, never silently recreated.

### 7. Revit execution: pyRevit extension

- `Beamforge.extension` with tab/panel/push-buttons: Open Beamforge, Build
  Approved Floor, Sync Elements, Health Check, Repair pyRevit.
- pyRevit is a Revit add-in running Python inside Revit; it can also launch
  Dynamo graphs. Beamforge uses both: direct Python building for reliability,
  and the generated `.dyn` per floor as the inspectable companion graph.
- All model changes run through an ExternalEvent handler in valid Revit API
  context, in named transactions per element group (foundation, columns,
  beams, walls, slabs, openings, stairs, ceilings, furniture), floor by
  floor, so one failure rolls back one group, not the whole floor.
- Build results (created UniqueIds, warnings, errors) return to the backend
  and are stored in `build_runs` / `build_errors`.

### 8. Families and template

- Family source: `https://github.com/NiluBackUp/beam-forge`
  (`revit libs us/US`, the US library: doors, windows, furniture, structural
  columns/framing/foundations including Footing-Rectangular, annotations).
- The installer and app download only a **curated subset** listed in
  `config/families.json` (Beamforge code -> .rfa path + type catalog .txt +
  SHA-256), never the whole library. Downloads are hash-verified and cached;
  Repair re-downloads anything missing or corrupt.
- Walls, floors, ceilings, and roofs are system families from a **US
  Imperial template** (feet/inches). Beamforge ships its own template with
  layered architectural wall types, floor types, and ceiling types, or uses
  Revit 2024's installed US Imperial template if present. Template choice is
  a project parameter.
- Furniture and WC/plumbing fixtures are placed by room from the library:
  beds/chairs/tables in bedrooms and living areas, kitchen counters and
  appliances in kitchens, WC/basin/shower in baths, each editable and
  removable like every other element.

### 9. Installer

- One signed `.exe`. Detects installed Revit versions; proceeds only with
  Revit 2024 in v1 and explains clearly otherwise. Revit must be closed
  during install.
- Downloads each required file: pinned pyRevit (version and SHA-256 from
  `.env` build config), Beamforge app/backend, curated family subset,
  template. Every download is hash/signature verified before use.
- pyRevit cases: not installed -> install pinned version and attach to
  Revit 2024; already installed and working -> reuse it, back up config,
  merge only Beamforge keys, preserve existing tools/settings; broken or
  too old -> stop, report, offer Repair. Never silently overwrite.
- Writes `.env` from `.env.example` with empty secret fields for the user to
  fill, generates the bridge token, creates the SQLite database by applying
  `migrations/`, creates shortcuts, and registers the extension directory.
- Uninstall removes Beamforge only, asks before removing pyRevit if
  Beamforge installed it, and always keeps projects, database, blobs, and
  API keys.

### 10. Configuration and secrets

- `.env.example` is committed and lists every endpoint and key name with
  empty or default values. `.env` is local only and covered by `.gitignore`,
  together with keys, certificates, database files, blobs, uploads,
  downloaded family cache, generated Revit/Dynamo files, and build output.
- No endpoint, URL, port, or path is hard-coded in source; all come from
  `.env` or `config/`. Code-signing credentials exist only on the build
  machine.

## Data model

SQLite tables (see `migrations/0001_init.sql`): `projects`, `floors`,
`plan_files`, `extractions`, `elements`, `build_runs`, `build_errors`,
`settings`, `schema_migrations`. Geometry and parameters are stored as JSON
per element so the parameter system stays flexible; identity, codes, floor,
and Revit mapping are real columns with indexes.

## Security rules

- Backend and pyRevit Routes bind to `127.0.0.1` only. Routes has no
  authentication of its own, so Beamforge adds its bridge token and never
  opens the port to the network.
- Gemini key, bridge token, and signing credentials never enter Git, the
  installer payload, logs, or the database in plain text.
- Downloads are pinned and hash-verified. Updates come from GitHub Releases
  and are signature-checked before install.
