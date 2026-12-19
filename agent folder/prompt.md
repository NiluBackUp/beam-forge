# Beamforge Build Prompt for Antigravity

Copy everything below the line into Antigravity in the Beamforge repo folder.

---

Read `architecture.md` and `workflow.md` in this repo first. They are the
specification. If anything in this prompt conflicts with them, follow them
and report the conflict.

## Mission

Build Beamforge by Jodiac: a local Windows application that reads a floor
plan (image or PDF, one floor at a time) with a Gemini AI agent, verifies
the extraction three times, lets the user correct and approve every
coordinate and parameter, then builds the model in Revit 2024 through a
pyRevit extension, generating one Dynamo `.dyn` per floor as a required
output. Free and open source, MIT for our code.

## How to work: /swarm with a hard limit of 5 agents

Use `/swarm`. **Maximum 5 agents working at once. Never exceed five.**
Assign exactly these roles and folder ownership:

1. **Frontend agent** - desktop popup shell, localhost UI, editable plan
   overlay, parameter editor, element browser, settings screen.
2. **Backend + DB agent** - local service on 127.0.0.1, SQLite, migrations,
   blob store, `.env` loading, GitHub update check.
3. **AI extraction agent** - Gemini workflow, strict JSON schema, pass 1
   extraction, pass 2 independent re-read comparison, pass 3 deterministic
   geometry validator.
4. **Revit bridge agent** - pyRevit extension, localhost Routes bridge with
   token, ExternalEvent builder with named transactions, Dynamo `.dyn`
   generator per floor, `config/families.json` curated family manifest.
5. **QA + installer agent** - tests, sample-plan fixture, signed `.exe`
   installer with download/repair flow, icon and favicon generation, docs.

Start with `/plan` and produce one shared plan before writing code. Then
run the build-verify-fix loop with `/goal` until every acceptance check in
`workflow.md` passes. Agents build only inside their owned folders; shared
JSON contracts (extraction, element, parameter, bridge job) are agreed
first and changed only in the open.

## Non-negotiable rules

- **Revit 2024 only** in v1. Installer detects installed Revit versions and
  stops clearly on unsupported ones. Revit closed during install.
- **Configuration from `.env` only.** `.env.example` already lists every
  endpoint and key name: Gemini key/model/base URL, backend host/port,
  database and blob paths, pyRevit Routes host/port, bridge token, pinned
  pyRevit download URL/version/SHA-256, family library repo, update repo,
  code-signing fields. Never hard-code an endpoint, port, path, or secret.
  Never commit `.env` or any secret; `.gitignore` already covers secrets,
  keys, certificates, database files, blobs, uploads, family cache, and
  generated Revit/Dynamo files. Keep it that way and verify with git status.
- **Local first.** SQLite database, local SHA-256 blob store, backend and
  bridge bound to 127.0.0.1 only. The only online call is Gemini reading
  the plan, plus installer/update/family downloads. No cloud database.
- **AI proposes, user approves, code builds.** Gemini returns strict JSON
  coordinates and parameters only. It never writes or executes arbitrary
  Revit code. Three verification passes (extraction, independent re-read,
  deterministic geometry checks) run before results are shown. Nothing is
  built without the user approving exact coordinates on the overlay.
- **Every parameter is user-editable.** Ship the defaults in
  `config/parameters.default.json` (external wall 9", internal 4.5",
  D1 3'-0"x7'-0", D2 2'-6"x7'-0", D3 2'-3"x7'-0", W1/W2 sill 3'-0",
  W3 sill 5'-0", lintel 7'-0", floor height 10'-0", ceiling 9'-0",
  slab 5", beam 9"x12", column 9"x12", footing 72"x48"x18",
  stair riser 7", tread 11"). The user can change any parameter for any
  element visible in the workspace, at global, project, floor, type, or
  single-element level, most specific wins.
- **Element identity.** Tag every built element with `BF_ID`, `BF_Code`
  (D1/D2/D3, W1/W2/W3, COL, BM, FTG, ...), `BF_Floor`. Map Beamforge ID to
  Revit UniqueId in SQLite. Edit, swap, move, or remove any element from
  the app by Beamforge ID.
- **Scope.** Architectural and structural walls with layered types,
  foundations and footings, columns, beams under the slab connecting
  columns with slab depth respected, floors and foundation slabs, stairs
  connecting floor to floor, ceilings with height references, doors and
  windows with sill heights, rooms, furniture and WC/plumbing fixtures
  placed by room. US Imperial template, feet and inches. Detect the
  construction system from plan notes instead of forcing one system.
- **Families.** Source library: https://github.com/NiluBackUp/beam-forge
  (`revit libs us/US`). Download only the curated subset in
  `config/families.json`, hash-verified and cached. Never download the
  whole library. Walls/floors/ceilings/roofs are system families from the
  US Imperial template.
- **Installer downloads everything required**, including pinned pyRevit,
  on machines with nothing installed. If pyRevit already exists and works,
  reuse it and preserve existing tools/settings (back up config, merge only
  Beamforge keys). If broken, stop and offer Repair. Uninstall keeps
  projects, database, blobs, and API keys. Updates via GitHub Releases,
  signature-checked.
- **Icons.** No icon exists. Generate the Beamforge icon set: installer
  icon, app icon, favicon, pyRevit ribbon icons in light and dark variants.
- **Sample fixture.** `sample-first-floor-plan.webp` (first floor,
  1/4" = 1'-0", family/dining/kitchen/deck/bath/bedroom/entry/porch/garage,
  door tags, stair notes, 2x6 exterior and 2x4 interior wall notes) is the
  end-to-end test input. Write its expected extraction once and test
  against it in every run.

## Deliverables, in order

1. Contracts and config: JSON schemas, `.env.example`, `.gitignore`,
   `config/parameters.default.json`, `config/families.json`,
   `migrations/0001_init.sql` applied by the backend on first run.
2. Backend + SQLite + blob store + health endpoint.
3. Gemini extraction with three-pass verification on the sample plan.
4. Frontend popup app with overlay approval and parameter editor.
5. pyRevit extension and builder, element group by element group, plus
   Dynamo `.dyn` generation per floor.
6. Signed `.exe` installer with download/repair/uninstall behaviour and
   generated icons/favicon.
7. End-to-end proof: clean install, sample plan in, approved build in
   Revit 2024, edit D1 and W2 by Beamforge ID, remove one furniture item,
   rerun the generated `.dyn`, uninstall with data preserved.

Report progress per agent, keep the swarm at five or fewer, and stop to ask
only when a decision is genuinely missing from `architecture.md` and
`workflow.md`.
