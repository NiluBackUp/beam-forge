# Beamforge Repository Rules

## Workflow & Cost
- Work as a single agent. Do NOT use `/swarm` unless explicitly requested.
- Extend existing Beamforge code; do not rebuild working subsystems.
- Structure Phase 1 only until Architecture Phase is requested: no curtain walls, furniture, fixtures, finishes, loads, rebar, or schedules beyond element count checks.
- Only commit/push, close Revit, or run `BeamforgeSetup.exe --repair` when the user explicitly asks in that session.

## Locked Architecture Decisions (2026-12-20)
- **Primary shell:** pyRevit panel inside Revit 2024 (no native C# add-in for now).
- **Secondary shell:** Localhost web app is for **settings, projects, run history, lessons learned, parameter defaults, and repair only** — no Build button on localhost.
- **Prompting:** Free-text instructions map via Gemini to a strict JSON parameter patch requiring explicit user confirmation. **Never** generate or execute arbitrary AI-written Python code.
- **Destructive actions:** Always require explicit user confirmation showing exactly what will change or be deleted before executing.
- **Detail lines:** Keep wall centrelines and column points as tagged, hideable, one-click-deletable (confirmed) reference/detail lines — never ordinary model lines that pollute schedules.
- **Approval & build sequence:** Approve once per floor on the aligned overlay; build `W1` exterior walls + `C1` columns first, run the verify gate (stop before interior if it fails), then build `W2`, `B1`, `S1`, `F1`, and stair, then run read-back re-verification comparing built elements against the approved extraction.
- **Short type codes:** `W1` ext wall, `W2` int partition, `C1` column, `B1` beam, `S1` slab, `F1` footing. Windows use `WIN1/WIN2/WIN3`; doors use `D1/D2/D3`. Two thicknesses never share one type; size lives in type parameters.
- **Clean 4-step panel UI:** Keep the pyRevit panel focused on 4 numbered steps: (1) `Upload & Analyze Plan`, (2) `Align Origin / Extend L1 Ext Cols`, (3) `Approve Overlay` (never merged with Analyze or Build), (4) `Think & Build in Revit`. Remove dead or duplicate buttons and disable `Cancel` unless a run is active.

## Geometry, Overlay & AI Discipline
- **Single transform:** Use one shared transform module with `worldFt = (imagePx - originPx) / pixelsPerFoot` and its inverse. Never hard-code plan origin (e.g., `(60, 60)`) or silent scale defaults (e.g., `24 px/ft`). Missing calibration is a visible error state; persist calibration per floor in SQLite.
- **Gemini rules:** Always send strict `responseSchema` with `responseMimeType: application/json`, `temperature: 0`. Model name comes from `GEMINI_MODEL` in `.env` — verify it exists (fail fast on 400/404). Retry only `429`/`5xx` honoring `Retry-After`. Max 1 schema repair call.
- **Progress & terminal states:** Every long run must show progress with cancel support, emit heartbeats, and end in exactly one terminal state: `succeeded`, `failed-with-reason`, or `cancelled`. No endless spinner.
- **Never hallucinate or edit fixtures:** Do not edit `tests/fixtures/*.expected.json` to make wrong output pass. Log every playtest mismatch in `lessons-learned.md` (mistake, root cause, rule added) and fix the code/prompt/validator instead.
- **Revit families:** Always link/verify official US Imperial `.rfa` files from `REVIT_LIBRARY_DIR` / `config/families.json` with SHA-256 checks; never invent thumbnails or guess missing types.
- **Think-Before-Execute gate:** Every build must run `plan-before-build` **before** any Revit `Transaction` (checking calibration lock, upper-floor zero footings, vertical column load-path alignment vs lower floor, local decision model status, and build order).
- **Scale-relative CV tolerances:** Never hard-code fixed pixel thickness tolerances (`MergeCollinearWalls` scales with `AvgThicknessPx`) or rigid luminance cutoffs when a drawing has a dominant poché histogram peak.
- **ML training hygiene:** Always split local decision-model data strictly by `projectId` (never random row splits) and include `isUpperFloor` for footing decisions. Keep generated corpora/weights gitignored.

## Structural 3D Modeling Rules (Verified in Revit 2024)
- **Exterior wall orientation:** Always compute the closed exterior footprint polygon from **raw un-sliced** walls (column-sliced walls have gaps). Flip exterior walls via `Wall.Flip()` around centerline so brick/exterior faces outward (`Wall.Orientation`), then set `WALL_KEY_REF_PARAM = WallLocationLine.CoreExterior`.
- **Unique sized Revit types:** Two thicknesses or sizes never share one `FamilySymbol` name (e.g., use `WIN1-36x48`, `WIN1-58x48`, `B1-15x12`, `C1-15x15`, `F1-60x60`) so windows never fail with `"Can't cut instance"`.
- **Columns, footings & datum grids:** Keep columns uniform square size matching exterior wall thickness; deduplicate overlapping columns (`min_dist_ft >= 2.8`) keeping the outermost exterior column; ensure 1:1 footing per column snapped flush to `Top of Footing` (`offset = 0`, column top at `Level 2`). Generate datum grids (`A..G`, `1..N`) strictly from **column-hosting axes only** (zero orphan grids, zero extra columns at empty intersections).
- **Beams (zero abrupt ends, zero parallel slivers):** Place beams at `Level 2` with `0/0` start/end offsets; match beam width to supporting column width; drop redundant parallel sliver beams closer than `2.0 ft`; extend every free beam endpoint to intersect a perpendicular beam/column (drop non-structural stub beams with no support).
- **Walls, openings & stairs:** Slice walls cleanly around all column faces (`DisallowWallJoinAtEnd` **only** at column-touching ends; `AllowWallJoinAtEnd` at wall-to-wall corners). Attach wall tops to beam soffit (`Level 2 - beam_depth_ft`). Keep `>= 0.90 ft` opening jamb clearance from columns and omit windows colliding with a staircase run/landing. Import `StairsEditScope` from `Autodesk.Revit.DB` (not `.Architecture`) and run it outside normal `Transaction` blocks.
- **Multi-floor stacking & perimeter column extension:** When switching floors in the panel, always clear previous-floor elements/extractions/plan paths and read the uploaded image's actual `(width, height)`. Upper floors (`levelElevationFt > 0.1`) **never** synthesize or attach columns to `Top of Footing` — bases sit on the upper level (`Level 2`, etc.). Extend **only** exterior (`W1`-touching) columns upward from the floor below; never auto-copy internal center piers, canopy posts, or lower-floor doors/windows. Always check `>= 0.90 ft` jamb clearance between extended exterior columns and the upper floor's own openings.

## Revit 2024 / IronPython 2.7 Safety
- Never access bare `.Name` on Revit `Element` / `ElementType` in IronPython 2.7 — use `family_loader.get_element_name()` / `set_element_name()` (`Element.Name.__get__` / `BuiltInParameter`).
- Always use `clr.Reference[Family]()` / `clr.Reference[FamilySymbol]()` when calling `LoadFamily` / `LoadFamilySymbol`.
- Always check `threading.Thread` arguments for IronPython 2.7 compatibility (do not pass `daemon=` kwarg to `__init__`; set `t.daemon = True`).
- When diagnosing screenshot errors in **Build Runs**, **always check card timestamps first** against the latest `build-release.ps1` / `BeamforgeSetup.exe` timestamp — old failed runs persist in SQLite `beamforge.db`.

## Security, Tests & Shell Hygiene
- Never commit or print `.env`, `GEMINI_API_KEY`, `BEAMFORGE_BRIDGE_TOKEN`, `*.pfx`, `*.db`, blobs, `gemini-context/`, or `dist/`.
- Never include personal or absolute machine paths in committed rules, skills, docs, or code; use repo-relative paths and `%LOCALAPPDATA%` only.
- Test 07 (`Installer`) being blocked by a running Revit 2024 process is reported as **blocked**, not failed; never close Revit without asking.
- Keep PowerShell scripts compatible with Windows PowerShell 5.1 (no `&&`/`||`, no ternary `?:`, no null-coalescing `??`, and no POSIX utilities).
