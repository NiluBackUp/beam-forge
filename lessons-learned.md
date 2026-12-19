# Beamforge Lessons Learned (Playtest Log)

Every playtest mismatch is logged here with raw evidence, root cause, and the rule added.
**Never** edit `tests/fixtures/*.expected.json` to make wrong output pass.

---

## 1. `GF-WL-I11` Pixel-Projection Offset (`ground-floor-plan.jpg`)
- **Date:** 2026-12-20
- **Finding:** Pixel-projection regression (`originPx=(14, 164)`, `pixelsPerFoot=16.5`, `rotationDeg=0`, `flipY=false`) matched **25 / 26 walls** (`705 / 710 = 99.3%` samples). Only `GF-WL-I11` missed (`55%` hit rate, `maxErrIn = 4.36"`).
- **Exact definition of `maxErrIn`:** Maximum Euclidean distance in inches from any sampled wall-centreline pixel (excluding door/window opening spans) to the nearest dark-gray wall poché or blue glazing pixel within a `±8 px` search window, computed as `(bestPixelDistance / pixelsPerFoot) * 12`.
- **Raw pixel evidence (`x=195..245`, `y=670..696`):**
  - `y=676`: `#++#######################` (dark north face of the return wall)
  - `y=678..680`: `#+++++++++++++++++++++++++` (gray poché body)
  - `y=682..696`: open white space (except right edge garage wall `x>=232`)
  - Actual drawn centerline: `y = 678.5 px` → **`31.18 ft`** (`(678.5 - 164) / 16.5`).
  - Fixture centerline: `y = 31.73 ft` → **`687.5 px`** (`9 px` / `6.5"` south of the drawn return wall).
- **Root cause:** **Fixture centerline interpretation error** — the short foyer/garage return wall (`6 px` thick) was snapped to the adjacent thicker exterior porch wall centerline (`y=687.5 px`) instead of its own drawn centerline (`y=678.5 px`). The fixture stays **untouched**.
- **Rule added:** When extracting/calibrating thin return walls meeting thicker exterior walls (L/T-junctions), measure the wall's own poché band centerline first; do not snap its perpendicular coordinate onto a thicker neighbor's centerline. Check `maxErrIn` per wall in pixel-projection verification.

---

## 2. Verification Gates Status
- **Gate A (CLOSED — PASS 4/4):** Executed `revit/Beamforge.extension/lib/beamforge/transform.py` directly against `tests/fixtures/transform-vectors.json` using **both** `%APPDATA%\pyRevit-Master\bin\cengines\CPY3123\python.exe` (`TRANSFORM_PY_PARITY_PASS: 4/4`) **and** real **IronPython 2.7.12** (`%APPDATA%\pyRevit-Master\bin\netfx\engines\IPY2712PR\pyRevitLabs.IronPython.dll`, `IPY27_TRANSFORM_PARITY_PASS: 4/4`). All 4 pyRevit modules (`panel_ui.py`, `detail_lines.py`, `builder.py`, `transform.py`) compiled cleanly under IronPython 2.7.12 with **0 syntax fixes needed**.
- **Gate B (BLOCKED BY QUOTA — HTTP 429):** Live call with `.env` key (`GEMINI_MODEL=gemini-3.1-pro-preview`) succeeded on `VerifyModelAsync` (`HTTP 200`), proving live model verification works; `generateContent` hit free-tier `HTTP 429` (`generate_content_free_tier_input_token_count` quota exceeded) and terminated cleanly after 3 retries without hanging. Re-run `Beamforge.Tests.exe --gate-b` after enabling billing or switching `GEMINI_MODEL` to a model with available quota (e.g. `gemini-2.5-flash`) to confirm strict `responseSchema` acceptance end-to-end.
- **Defaults precedence (RESOLVED):** `EnvConfig.DefaultParametersPath` now resolves `config/parameters.structure.json` at runtime for Phase 1 projects (`W1=10"`, `W2=5"`, `C1=10"×10"`, `B1=9"×12"`, `S1=5"`, `F1=72"×48"×18"`, `48"` uniform exterior sill). `config/parameters.default.json` is kept strictly for pre-v2 legacy compatibility.
- **Live Python catch (`builder.py`):** `verify_readback_records` initially failed outside Revit with `NameError: name 'math' is not defined` because `import math` was nested inside `try: import clr`. Moved `import math` to module top-level.

---

## 3. Minimal API Auth Order Bug (Test 15)
- **Date:** 2026-12-20
- **Finding:** `PUT /api/floors/{floorId}/calibration` returned `400` instead of `401` when called without `X-Beamforge-Token`.
- **Root cause:** ASP.NET Core Minimal API attempted JSON body binding (`FloorCalibrationRecord body`) before executing the handler's `HasValidBridgeToken` check.
- **Rule added:** All bridge-token-protected Minimal API endpoints must check `HasValidBridgeToken(req, ctx.Env)` **first** and deserialize `req.Body` manually only after authentication succeeds.

---

## 4. `FamilyManifestService.CheckCache()` False Missing-Family Warning
- **Date:** 2026-12-19
- **Finding:** `POST /api/floors/{id}/verify-before-build` warned `Missing core library families in cache: D1, D2, D3, W1, W2, W3, COL` even when `REVIT_LIBRARY_DIR` pointed directly to the verified US Imperial library.
- **Root cause:** `CheckCache()` inspected `FAMILY_CACHE_DIR` only, whereas `EnsureSingleFileAsync()` already fell back to `ResolveFromLinkedLibrary()`.
- **Rule added:** `CheckCache()` checks `FAMILY_CACHE_DIR` first and falls back to SHA-256 verification directly against `REVIT_LIBRARY_DIR` before reporting a family missing.

---

## 5. Earlier Session Fixes (Summary)
- **SQLite cross-floor ID collision:** Level 2 elements overwrote Level 1 elements sharing unprefixed IDs. Fixed with `L1-`/`L2-` prefixes and auto-rename collision guard in `BeamforgeRepository.ReplaceFloorElementsFromDraft()`.
- **Stale `build_runs` cards confused with new errors:** Always check `build_runs` UTC timestamps against `BeamforgeSetup.exe` and `%LOCALAPPDATA%\Programs\Beamforge` file timestamps before diagnosing screenshot errors.
- **IronPython 2.7 `.Name` & `threading.Thread`:** Use `family_loader.get_element_name()` / `set_element_name()` and set `t.daemon = True` after creating `Thread`.

## 6. Gate B Live Gemini Findings (2026-12-20)
- **Model metadata vs `generateContent` mismatch (`gemini-2.5-flash`):** `GET /v1beta/models/gemini-2.5-flash` returned `HTTP 200`, yet `generateContent` returned `HTTP 404` (*"no longer available to new users. Please update your code to use models/gemini-3.5-flash-lite"*). Fail-fast policy stopped at **0 retries** cleanly.
- **Weak `responseSchema` array items (`gemini-3.5-flash-lite`):** Defining `items: { type: "OBJECT" }` without item `properties`/`required` caused Gemini's strict constrained decoder to emit 1 empty stub `{}` per array, leading to `NullReferenceException` when reading `wall.StartFt`.
- **Rule added:** Every array inside `BuildExtractionResponseSchema()` must declare full item `properties` and `required` fields, and `TryValidateExtractionJson()` must assert non-null `bfId`/`startFt`/`endFt`/`centerFt`/`hostWallBfId` on every item before returning a parsed `FloorExtraction`.
- **Live Gate B result after fix (`gemini-3.5-flash-lite`, exit `0`, key never printed):** `VerifyModelAsync=HTTP 200`, `generateContent=HTTP 200`, `GATE_B_SCHEMA_ACCEPTED=true`. Raw uncalibrated counts vs fixture: walls `8` vs `26`, columns `2` vs `18`, beams `1` vs `8`, openings `3` vs `16`, rooms `1` vs `8`, scale `25.00` vs `16.50 px/ft`; wall midpoint compare (`<=2.5 ft`): `matched=2 missed=24 extra=6 maxErrIn=22.08"`. Confirms strict schema works live while raw single-pass extraction on a dimensionless plan requires 2-point calibration + 3-pass/human overlay review.
- **Post-walkthrough extraction fix order (locked by user 2026-12-20):**
  1. Calibration before extraction: pass confirmed `originPx`/`pixelsPerFoot` into prompt as fixed facts.
  2. Overlapping crop extraction with merge/dedup + validator count sanity checks failing low-count extractions into repair.
  3. Model comparison on calibrated playtest recorded in `lessons-learned.md`, plus fix `VerifyModelAsync` so metadata-200 / generate-404 deprecated models are reported invalid.

## 7. Walkthrough Step 3a Catches (2026-12-20)
- **`Open Beamforge.pushbutton/script.py` still launched `Beamforge.exe`:** Updated to call `panel_ui.show_panel(doc=doc)` inside Revit 2024 (IronPython 2.7.12 compile passed) and reinstalled.
- **Silent `BeamforgeSetup.exe --repair` without `--silent` / `-Wait`:** Because `Beamforge.Installer` is a `WinExe`, PowerShell `&` does not wait for exit. Always run `Start-Process BeamforgeSetup.exe -ArgumentList "--silent","--repair" -Wait -PassThru -NoNewWindow` so repair completes and logs print cleanly.
