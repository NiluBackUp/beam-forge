# Beamforge Workflow

How Beamforge is built (Antigravity swarm) and how Beamforge works
(user workflow). Architecture decisions live in `architecture.md`; the
copy-paste build prompt lives in `prompt.md`.

## Build workflow: Antigravity swarm, maximum 5 agents

Use `/swarm`. **Hard limit: 5 agents working at once.** No agent spawns
extra agents beyond the five. The five roles:

| # | Agent | Owns | Must not touch |
|---|-------|------|----------------|
| 1 | Frontend | Desktop popup shell, localhost UI, plan overlay editor, parameter editor, element browser | Backend internals, Revit code |
| 2 | Backend + DB | Local service, SQLite, `migrations/`, blob store, `.env` loading, update check | UI, Revit code |
| 3 | AI extraction | Gemini agent workflow, JSON schema, three-pass verification, geometry validator | UI, installer |
| 4 | Revit bridge | pyRevit extension, Routes bridge, ExternalEvent builder, Dynamo `.dyn` generator, family manifest | UI, AI prompts |
| 5 | QA + installer | Tests, sample-plan fixture, `.exe` installer, download/repair flow, icons/favicon, docs | Feature code except fixes it proves with a failing test |

Rules for the swarm:

- All five share one JSON contract (extraction schema, element schema,
  parameter schema, bridge job schema). Contract changes are proposed in
  the open, agreed, then applied by the owning agent only.
- Each agent works in its own folders. Cross-folder changes go through the
  contract or a request to the owning agent.
- `/plan` first: the swarm produces one plan against `architecture.md`
  before writing code. `/goal` drives the build-verify-fix loop until the
  acceptance checks below pass.
- Every agent reads `.env.example` for configuration names and never invents
  a hard-coded endpoint, port, path, or key. Secrets stay out of Git;
  `.gitignore` is part of the deliverable, not an afterthought.
- The sample plan (`sample-first-floor-plan.webp`) is the shared test
  fixture. Its expected extraction (rooms, dimensions, door tags, stairs,
  wall notes) is written once by Agent 3 and checked by Agent 5.

## Build order

1. **Contracts and config first.** JSON schemas, `.env.example`,
   `.gitignore`, `config/parameters.default.json`, `config/families.json`
   skeleton, `migrations/0001_init.sql`. Nothing else starts until these
   exist, because every agent builds against them.
2. **Backend + DB** with migrations applied on first run, blob store,
   settings, and health endpoint.
3. **AI extraction** against the sample plan: pass 1, pass 2 comparison,
   pass 3 geometry validation, confidence and disagreement reporting.
4. **Frontend** overlay and parameter editor against mocked extraction,
   then wired to the real backend.
5. **Revit bridge**: pyRevit extension, health check, one element group at
   a time (walls first, then openings, columns, beams, footings, slabs,
   stairs, ceilings, furniture), Dynamo `.dyn` generation per floor.
6. **Installer**: Revit 2024 detection, pinned pyRevit download with hash
   check, curated family subset download, `.env` creation, shortcuts,
   uninstall that keeps user data. Icons and favicon generated here.
7. **End-to-end verification** on a clean machine profile: install, enter
   Gemini key, upload sample plan, approve, build in Revit 2024, edit one
   door and one window by Beamforge ID, remove one furniture item, rerun
   the generated `.dyn`, uninstall and confirm data remains.

## User workflow

1. **Install.** Run the `.exe`. It detects Revit 2024, downloads pyRevit and
   the curated families, creates `.env`, the database, and shortcuts.
2. **Configure.** Open Beamforge from Windows or the Revit ribbon. Paste the
   Gemini API key from Google AI Studio into Settings. Endpoints and model
   are editable there and stored locally.
3. **Create project.** Choose the US Imperial template and confirm global
   default parameters. Defaults are starting points, never fixed values.
4. **Upload one floor.** Image or PDF for that floor. PDF pages render
   locally; the plan image is stored in the local blob store.
5. **AI reading, verified three times.** Pass 1 extraction, pass 2
   independent re-read with disagreements flagged, pass 3 deterministic
   geometry validation. Progress and confidence shown per element group.
6. **Review and approve.** The plan overlay shows every wall, opening
   (D1/D2/D3, W1/W2/W3 with sill heights), column, beam, footing, stair,
   ceiling, room, furniture item, and fixture. Select anything to change
   its parameters, move it, swap its type, or delete it. Parameter changes
   can apply to one element, its type, its floor, or the whole project.
   Approve exact coordinates to unlock building.
7. **Build.** Beamforge generates the floor's Dynamo `.dyn`, sends the
   approved job through the localhost bridge, and the pyRevit builder
   creates elements in Revit 2024 in named transactions, group by group.
   Created elements are tagged `BF_ID` / `BF_Code` / `BF_Floor` and mapped
   back into SQLite. Errors return per element with a repair suggestion;
   the AI may propose a fix, the user approves it.
8. **Next floor.** Repeat upload, verify, approve, build. Stairs connect
   floor to floor; levels and ceiling heights come from parameters.
9. **Edit later.** Any element can be changed or removed from the app by
   Beamforge ID at any time. Parameter edits queue update jobs for only
   the affected elements. The generated `.dyn` per floor stays available
   to inspect or rerun in Dynamo.
10. **Update.** Beamforge checks GitHub Releases when enabled, downloads
    the signed installer, and upgrades in place. Projects, database, blobs,
    and keys are preserved across updates and uninstall.

## Acceptance checks

- Clean-machine install with no pyRevit present ends with a working Revit
  2024 ribbon tab and a passing health check.
- Existing pyRevit install with other extensions is preserved untouched
  except the added Beamforge extension and merged config keys.
- Sample plan extraction passes all three verification passes, with door
  tags, room names, stair notes, and wall construction notes captured.
- No build happens without explicit user approval of coordinates.
- Every built element is findable and editable by Beamforge ID; changing
  D1 width or W2 sill height updates only the intended elements.
- One `.dyn` per floor is generated, opens in Dynamo for Revit 2024, and
  matches the approved coordinates.
- `.env`, keys, database, blobs, and generated Revit files never appear in
  Git status. `.env.example` contains names and defaults only.
- Uninstall keeps projects, database, and API keys.
