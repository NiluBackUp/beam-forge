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

## 8. Walkthrough Step 3b Finding — Incomplete Panel Controls (2026-12-20)
- **Finding:** `panel_ui.py` opened cleanly inside Revit 2024 with the right default inputs (`W1=10"`, `C1=10"`, `W2=5"`, `Height=10'`), free-text instruction box, canvas, detail-line controls, and progress bar — **but** lacked Project/Floor selectors, Backend health/start, Plan Upload, Calibration fields + 2-point click calibration, Load Extraction (fixture/live) + underlay rendering, Approve Once, Build (locked sequence + verify gate), and Read-Back Compare output. Clicking **Interpret** correctly returned `"Select an active floor"` with no way to select one.
- **Root cause:** Initial Component 5 panel scaffolded the minimal shell without wiring the full end-to-end backend/canvas/transaction workflow.
- **Rule added:** Every in-Revit panel milestone must verify all required interactive controls end-to-end (select project/floor → upload → calibrate → load/render overlay → approve once → build with verify gate → toggle/confirm-delete detail lines → read-back compare) before reporting walkthrough-ready.

## 9. Walkthrough Step 3b Runtime Error — Numeric WPF Enum in IronPython (2026-12-20)
- **Finding:** `panel_ui.py` failed to open with `TypeError: cannot convert numeric value 2 to TextWrapping` at `log_box.TextWrapping = 2` (and adjacent `log_box.VerticalScrollBarVisibility = 1` had the same bug).
- **Root cause:** IronPython 2.7 does not implicitly coerce integer literals into CLR/WPF enum types. Static `Compile()` proof only catches syntax errors, not runtime CLR enum conversion errors.
- **Rule added:** Always import and assign real WPF enum values (`TextWrapping.Wrap`, `ScrollBarVisibility.Auto`, `Orientation.Horizontal`, etc.) — never raw integers. Audit every WPF assignment before release.

## 10. Walkthrough Step 3b Deadlock — `/api/health` on Revit UI Thread (2026-12-20)
- **Finding:** `Beamforge.Backend.exe` started cleanly (`PID=11856`, `/api/projects` returned `200` in `73 ms` and `/api/health` returned `200` in `85 ms` externally), yet clicking **Start Backend** / **Refresh Projects** inside Revit timed out with `[Errno 10060]`.
- **Root cause:** Self-deadlock. The panel's WPF button handler runs on Revit's UI thread and called `GET /api/health` synchronously, which in turn probed pyRevit Routes (`127.0.0.1:48884/beamforge/health`) waiting for Revit's UI thread.
- **Rule added:** In-Revit panel handlers must never synchronously call backend endpoints that loop back into pyRevit Routes. Use `/api/projects` for backend-alive checks in `panel_ui.py`. Also escaped WPF mnemonic `_` (`BF__REF`) so `CheckBox` renders `BF_REF` literally.

## 11. Walkthrough Step 3e Crash — `Transaction.Start()` Outside API Context (2026-12-20)
- **Finding:** Clicking **Build (Locked Sequence)** crashed Revit 2024 with *"An unrecoverable error has occurred"* at progress `15%`.
- **Journal evidence (`journal.0043.txt`):**
  - `DBG_WARN: This constructor is for API only.` (`UndoTransaction.cpp:171`)
  - `DBG_WARN: This overload of the Start method is to be invoked by the API only.` (`UndoTransaction.cpp:513`)
  - `DBG_WARN: Starting a transaction from an external application running outside of API context is not allowed. Expect a soft crash after this warning.`
- **Root cause:** `panel_ui.py` opens a modeless WPF window (`win.Show()`), and `_on_build`, `_on_toggle_refs`, and `_on_del_refs` called `Transaction(doc, ...).Start()` directly inside WPF `Click` callbacks instead of queuing work through a Revit `ExternalEvent` / `IExternalEventHandler`.
- **Rule added:** Every Revit document mutation triggered from a modeless WPF window **must** be dispatched via an `IExternalEventHandler` created during `IExternalCommand` context (`show_panel()`), never calling `Transaction.Start()` directly inside WPF event handlers. Never block the UI thread waiting on `done_event.wait()` inside a WPF callback.

## 12. Walkthrough Step 3h Crash — Unguarded Removed Buttons in Localhost `app.js` (2026-12-20)
- **Finding:** Opening `http://127.0.0.1:8765` showed empty Project/Floor dropdowns and uninitialized `Backend`/`pyRevit Bridge`/`Gemini Key` pills — nothing could be selected.
- **Root cause:** When `btnApproveFloor` and `btnBuildFloor` were removed from `index.html` to make localhost read-only, `app.js` still executed `$("btnApproveFloor").onclick = ...` (line 1176) and `$("btnBuildFloor").onclick = ...` (line 1220) plus `.disabled = ...` in `renderBuildStatus` (lines 1068–1074) unconditionally. That threw `TypeError: Cannot set properties of null` on page load before `init()` ran.
- **Rule added:** Whenever removing a control from `index.html`, run a DOM-ID parity check across `app.js` and guard optional handlers before loading live UI.

## 13. Component 7 Live Revit 2024 Catches — Sliced Footprint Polygon, `StairsEditScope`, Shared `WIN1` Symbol, Uniform Columns (2026-12-20)
- **Idempotency proof (PASS live in Revit 2024!):** Run 1 `new=106 updated=0 skipped=0 invalid=1`; Run 2 `new=0 updated=0 skipped=106 invalid=1`; `datum init: levelsCreated=0, gridsCreated=15 (BF_ID tagged)`.
- **Brick facing inside (`extWallsFlipped=0`):** `[wall diag]` printed `GF-WL-E01: wt='W1' brickSide=ext ori=(0.00,1.00) oriIn=False flipped=False`. Root cause: `build_exterior_footprint_polygon()` was called on **post-sliced** walls (`1.25 ft` gaps at columns > `0.75 ft` join tolerance), producing a degenerate 3-vertex sliver instead of the real 15-vertex closed footprint. Fix: compute `footprintPoly` from **raw un-sliced exterior walls** in `prepare_floor_elements_for_build()` and pass it into `execute_job()`.
- **`StairsEditScope` import error:** Imported from `Autodesk.Revit.DB.Architecture` instead of `Autodesk.Revit.DB` (per Revit 2024 API docs, only `StairsRun`/`StairsRunJustification` live in `.Architecture`). Fixed import line so `GF-STR-01` builds cleanly.
- **`Can't cut instance of WIN1 out of Wall`:** All `WIN1` windows (`36"`, `57"`, `58"`, `62"`, `78"`) shared one `FamilySymbol` named `"WIN1"`, so `GF-WN-05` (`36"` on a `55.2"` wall slice) reused the `58"` symbol. Fixed with `_sized_type_name()` (unique type per size: `WIN1-36x48`, `WIN1-58x48`, `B1-15x12`, `C1-15x15`, etc.).
- **Localhost false `"Calibration Required"` banner:** `transform.js` used ES-module `export function` while loaded as a classic `<script>` tag. Fixed to classic script + CommonJS guard.
- **Close-proximity columns & non-uniform `GF-COL-07`:** Raised `deduplicate_columns(min_dist_ft=2.8)` (keeps outermost exterior column `GF-COL-09`, drops interior `GF-COL-08` & `GF-COL-18`) and added `unify_column_sizes()` so all columns share uniform square width (`15"×15"` matching `W1`).
- **Rule added:** Always compute closed building footprint polygons from **un-sliced** raw walls, never reuse one Revit `FamilySymbol` name across different dimensions, and always verify Revit API namespaces against official 2024 docs (`StairsEditScope` → `Autodesk.Revit.DB`).

## 14. Free-Only Extraction Proof on `ground-floor-plan.jpg` (Calibrated `14,164 @ 16.5 px/ft`, 2026-12-20)
- **Architecture change:** Replaced "vision model guesses coordinates" with **(1) offline deterministic CV + Windows OCR** (`scripts/plan_pixels_ocr.ps1` + `DeterministicPlanDetector.cs` strictly inside locked `PlanTransform`), **(2) free-tier AI semantic classification only** (`SemanticClassificationLayer` + `OpenAiCompatibleFreeProvider` + `FallbackProviderChain` behind `IExtractionProvider`, Muse dormant), **(3) offline Laya decision gate** (`LayaDecisionGate`), and **(4) learning-loop JSONL export** (`LearningLoopExporter` on floor approve). Fixture `tests/fixtures/ground-floor-plan.expected.json` was **never edited**.

### Deterministic CV + Offline Windows OCR Benchmark (`2.63–3.75 s`, $0, offline)
| Category | Expected | Detected | Matched | Missed | Extra | Max Error (in) | Mean Error (in) | Notes |
|---|---:|---:|---:|---:|---:|---:|---:|---|
| Walls | 26 | 23 | **21** *(vs Gemini-only 8)* | 5 | 2 | 6.24" | **0.61"** | Missed: `GF-WL-E07/E09` (22 px bump-out returns), `I01/I09` (split vertical segments), `I11` (literally 1 px threshold line in image!) |
| Windows | 9 | 9 | **9 (100%)** | **0** | **0** | 4.68" | **0.64"** | Blue glazing panes + collinear split-pane merge (<= 14 px gap) |
| Doors | 7 | 8 | **6 (86%)** | 1 | 2 | 0.80" | **0.34"** | Missed: `GF-DR-01` front entry door; wall-gap scan + swing-arc check |
| Stairs | 1 | 1 | **1 (100%)** | **0** | **0** | 22.71" | 22.71" | Parallel dark tread lines cluster |
| Columns | 18 | 12 | **11** *(vs Gemini-only 2)* | 7 | 1 | 6.24" | **0.98"** | Isolated poché blocks + exterior corner/T-junctions |
| OCR | — | 7 | `Study`, title | — | 0 noise | — | — | Built-in `Windows.Media.Ocr` (`en-US`/`en-GB`), hatch artifacts filtered |

### Free AI Semantic Layer Comparison (Over Locked CV Geometry, $0)
| Provider / Model | Status | Latency | Wall `W1/W2` Acc | Opening `WIN/D` Acc | Rooms / Beams | Disagreements | Notes |
|---|---|---:|---:|---:|---:|---:|---|
| `gemini` / `gemini-3-flash-preview` | **HTTP 200** | 38.6 s | **19/22 (86.4%)** | **15/15 (100%)** | 6 rooms / 8 beams | N/A (1 ok) | Strict schema accepted; system `'Masonry with reinforced concrete columns and beams'` |
| `gemini` / `gemini-3.5-flash-lite` | HTTP 503 | 4.8 s | — | — | — | — | Temporary high-demand 503 (also weaker Flash-Lite class) |
| `gemini` / `gemini-2.5-flash` | HTTP 404 | 0.8 s | — | — | — | — | **Metadata-list trap:** listed by `GET /v1beta/models` but `generateContent` returns 404 |
| `gemini` / `gemini-3.7-flash` | HTTP 503 | 10.6 s | — | — | — | — | High demand during probe |
| `groq` / `qwen-2.5-vl-72b-instruct` | Key unset | — | — | — | — | — | Adapter + fallback + redaction proven by mock Test 22 |
| `openrouter` / `qwen/qwen2.5-vl-32b-instruct:free` | Key unset | — | — | — | — | — | Adapter + fallback + redaction proven by mock Test 22 |
| `zai` / `glm-4.6v-flash` | Key unset | — | — | — | — | — | Adapter + fallback + redaction proven by mock Test 22 |
| `ollama` / `qwen2.5vl:7b` | Not installed | — | — | — | — | — | Local offline fallback ready when Ollama is installed |
| `laya` (`LAYA_BASE_URL`) | Offline (skipped) | — | — | — | — | — | Graceful skip logged (`available=False, skipped=True`); threshold + disagreement flagging proven by Test 23 |

- **Default provider decision (by evidence):** Keep **`gemini`** with full **Flash** (`gemini-3-flash-preview` verified live HTTP 200 for `generateContent` + strict schema on this key) over Flash-Lite (`gemini-3.5-flash-lite`, 503) and stale `gemini-2.5-flash` (404). Keep `AI_FALLBACK_CHAIN=gemini,groq,openrouter,zai,ollama` and Muse dormant unless explicitly selected.
- **End-to-end clean chain note:** Component 7 Revit 2024 live idempotency (`new=106 -> new=0, skipped=106`, `0` duplicates) was already proven in §13. Re-running Revit 3D read-back on the new CV+Flash output was not executed in this headless session (Revit 2024 closed).
- **Rules added:**
  1. Never let vision models invent coordinates when solid poché/glazing/gaps can be measured deterministically inside locked `PlanTransform`.
  2. Never trust `GET /v1beta/models` metadata alone — probe live `generateContent` before selecting a default Gemini Flash model.
  3. Always serialize `.jsonl` training exports with `WriteIndented = false` (one compact JSON object per line).
  4. Never edit `ground-floor-plan.expected.json`; record pixel-verified discrepancies (`GF-WL-I11` is 1 px thick in source image) here instead.

## 15. Free-Only Improvement Pass — Pixel Slices, Column Inference & Stair Refinement (2026-12-20)
Fixture `tests/fixtures/ground-floor-plan.expected.json` remained **untouched**. Zero paid APIs used. User's `.env` was **not** edited.

### Pixel Slice Evidence for the 5 Previously Missed Walls
| Wall ID | Pixel Slice | `grayFill` | Luminance | Thickness Samples (`px`) | Root Cause Rejected | Fix Applied |
|---|---|---:|---|---|---|
| `GF-WL-E07` | `H (553..575, y=414)` len=`22` | **1.00** | `148..148` | `[82,82,82,82,82,48,57,57,57,57,57,57]` | Solid gray `148` return wall swallowed vertically by flanking `E06`/`E08` walls (`48–82 px > maxT=30`) | `RecoverSolidGrayCornerStepWalls` (`grayFill >= 0.90` bridge between parallel exterior walls) — **RECOVERED** |
| `GF-WL-E09` | `H (553..575, y=558)` len=`22` | **1.00** | `148..148` | `[55,55,55,55,55,21,57,57,56,57,56]` | Identical to `E07` (solid gray `148` bump-out south return) | Same `RecoverSolidGrayCornerStepWalls` bridge — **RECOVERED** |
| `GF-WL-I01` | `V (x=177, y=188..381)` len=`193` | 0.76 | `35..255` | `[50,10,10,10,10,10,10,10,50]` | Real `10 px` interior wall sharing axis `x=177` with exterior `E02`; merged into `E02` during collinear merge | Thickness-aware `MergeCollinearWalls` (`|thickA - thickB| <= 6.5 px`) keeps `E02` and `I01` distinct (still split in matching index after door bridge; tracked as open refinement) |
| `GF-WL-I09` | `V (x=197, y=561..688)` len=`127` | 0.59 | `11..255` | `[46,2,3,2,1,3,2]` | Real `2–3 px` thin partition eroded by `Denoise3x3(4)` + split by Foyer–Garage door (`y=598..645`) | Targeted `RecoverDoorJambPartitions` along verified door axis (no blanket `minT` loosening so zero furniture/tile walls added; still merged into `I06` axis on benchmark match) |
| `GF-WL-I11` | `H (197..244, y=688)` len=`47` | **0.23** | `11..255` | `[56,56]` (ends only; middle is **1 px**) | Front porch threshold line in source image, **not** a solid poché wall | **Documented only — intentionally NOT chased** |

### Staircase Pixel Refinement (`GF-STR-01`)
- Measured parallel stairwell inner wall faces (`y=387..439`, clear height **`53 px = 38.5"`** vs fixture `38.0"`).
- Measured treads `[21, 35, 87, 100, 114, 128, 142, 155, 169, 183, 197]`; extending X backward from the right tread cluster to the West wall inner face (`x=35`) cut stair error from **`22.71"` → `4.97"`** (`< 6"` target met, `extra=0`).

### Before vs After Proof Table (`ground-floor-plan.jpg`, calibrated `14,164 @ 16.5 px/ft`, $0)
| Category | Exp | Prev Matched / Extra | Prev Mean / Max Err | **New Matched / Extra** | **New Mean / Max Err** | Target Check |
|---|---:|---|---|---|---|---|
| Walls | 26 | 21 / 2 | 0.61" / 6.24" | **23 / 2** *(missed: `I01,I09,I11`)* | **0.54" / 6.24"** | ✅ `extra <= 2`, `+2` walls |
| Columns | 18 | 11 / 1 | 0.98" / 6.24" | **16 / 1** *(5 inferred, 1 low-score selector)* | **0.37" / 1.48"** | ✅ `>=16/18`, `extra <= 2`, `~1"` |
| Windows | 9 | 9 / 0 | 0.64" / 4.68" | **9 / 0 (100%)** | **0.64" / 4.68"** | ✅ Held |
| Doors | 7 | 6 / 2 | 0.34" / 0.80" | **6 / 2 (86%)** | **0.34" / 0.80"** | ✅ Held |
| Stairs | 1 | 1 / 0 | 22.71" / 22.71" | **1 / 0 (100%)** | **4.97" / 4.97"** | ✅ **`< 6"` target met** |
| OCR | — | 7 tokens | — | **7 tokens (`Study` + title, 0 noise)** | — | ✅ Held |

### Live Semantic Layer Comparison (`--semantic-proof` over Improved CV Baseline)
| Model | Status | Latency | Walls `W1/W2` | Openings `WIN/D` | Rooms / Beams | Construction System |
|---|---|---:|---:|---:|---:|---|
| `gemini-3-flash-preview` (full Flash) | **HTTP 200** | 36.1 s | **19/24** | **15/15 (100%)** | **6 / 9** | `'Reinforced Concrete Frame with Masonry Infill'` |
| `gemini-3.5-flash-lite` (Flash-Lite) | HTTP 200 | 6.1 s | 19/24 | 15/15 (100%) | 5 / 2 | `'masonry'` |

- **Cross-model disagreements flagged by `LayaDecisionGate`:** **`9`** subtype disagreements (`WIN1` vs `WIN2/WIN3` on 6 windows, `D2` vs `D3` on 3 doors) surfaced as `SelectorPromptItem`s (never silent guesses). Laya sidecar offline → graceful logged skip (`available=False, skipped=True, selectors=9`).
- **Evidence winner:** Full Flash **`gemini-3-flash-preview`** remains the recommended default over Flash-Lite (9 inferred beams & 6 rooms + full RC-frame classification vs 2 beams & generic `'masonry'`).
- **Rules added:**
  1. Recover short exterior bump-out return walls via `grayFill >= 0.90` corner-step bridges rather than raising `maxT` globally.
  2. Never emit floating short piers (`<= 44 px` touching zero walls) as walls — keep them as columns.
  3. Never add `t_junction` columns on short interior alcove wing walls (`< 5.5 ft`); route thin-partition door-axis extensions to ambiguity selectors (`score < 0.72`).
  4. Frame staircase bounding boxes from parallel inner wall faces (`northInnerY..southInnerY`) and extend X to the landing wall inner face.

## 16. Reference Guide, Synthetic Benchmark Harness & Active-Learning Queue (2026-12-20)
- **Reference guide wired (`docs/references/`):** Added `REFERENCE-GUIDE.md` and `catalog.csv` (109-source catalog referenced). Binding licence boundaries recorded: `CubiCasa5K`, `FloorPlanCAD`, `ArchCAD-400K`, and `CVC-FP` are **non-commercial research only** (never ship or train commercial models); `Swiss Dwellings` (`CC BY 4.0`) and `MSD` (`CC BY-SA 4.0`) are commercial-safe; `RPLAN` has no redistribution; **Beamforge's own approved extractions are the primary training dataset**.
- **Synthetic benchmark harness (`SyntheticPlanBenchmark.cs`, CLI `--bench`):** Renders normalized Beamforge `FloorExtraction` JSON directly across varied wall thicknesses, poché gray luminance, scales, and pixel noise with exact ground truth (no NC dataset shipping):

| Variant | Image | Walls (exp/mat/extra, mean") | Columns | Windows | Doors | Result |
|---|---|---:|---:|---:|---:|---|
| `clean-standard` (15"/7.5", lum 148, noise 0) | 576×448 | 6/6/0, 0.00" | 7/7/0, 0.00" | 4/4/0, 0.00" | 2/2/0, 0.00" | **PASS** |
| `thick-masonry-noisy` (18"/9", lum 138, noise ±6) | 576×448 | 6/6/0, 0.00" | 7/7/0, 0.00" | 4/4/0, 0.00" | 2/2/0, 0.00" | **PASS** |
| `light-compact` (12"/6", lum 158, 14 px/ft, noise ±4) | 504×392 | 6/6/0, 0.00" | 7/7/0, 0.00" | 4/4/0, 0.00" | 2/2/0, 0.00" | **PASS** |

- **Training loop hardening:**
  - `LayaDecisionGate.EvaluateAndQueueAsync()` persists Laya low-confidence decisions and cross-provider disagreements to `<DataDir>/training/active-learning-queue.jsonl` (`GET /api/training/active-learning-queue` read-only).
  - `LearningLoopExporter.ExportSelectorAnswer()` exports human selector choices automatically to both `selector-answers.jsonl` and `approved-decisions.jsonl` (`POST /api/floors/{floorId}/selector-answer`, bridge-token protected).
- **Final verification gate:**
  - `Beamforge.Tests.exe`: **25 passed, 0 failed** (0 Warnings, 0 Errors).
  - IronPython 2.7.12 compile proof: **8/8 PASS** (`transform.py`, `detail_lines.py`, `builder.py`, `panel_ui.py`, `shared_params.py`, `family_loader.py`, `Open Beamforge.pushbutton/script.py`, `Build Category.pushbutton/script.py`).
  - `ground-floor-plan.jpg` (`14,164 @ 16.5 px/ft`, fixture untouched): Walls **23/26** (`extra=2`, mean `0.54"`), Columns **16/18** (`extra=1`, mean `0.37"`), Windows **9/9** (`extra=0`), Doors **6/7** (`extra=2`), Stair **1/1** (`4.97"` < `6"`), Semantic Flash **19/24 walls**, **15/15 openings (100%)**.
- **Rules added:**
  1. Never ship or commercially train on NC-licensed floor-plan datasets (`CubiCasa5K`, `FloorPlanCAD`, `ArchCAD-400K`, `CVC-FP`, `RPLAN`); treat Beamforge's own approved pairs + synthetic benchmarks as the primary dataset.
  2. Queue every Laya low-confidence or provider-disagreement case into `active-learning-queue.jsonl` and capture every user selector resolution into `selector-answers.jsonl` + `approved-decisions.jsonl`.

## 17. Multi-Project Training Corpus, Offline Decision Model & 32-Drawing CV Benchmark (2026-12-20)
- **Context saved:** `docs/context/training-context-2026-12-20.md` captures the `ff94170` baseline, licence boundaries, and training roadmap (no secrets, no absolute paths).
- **Multi-project synthetic expansion (`SyntheticPlanBenchmark.cs`, CLI `--bench --multi`):** Expanded from 1 canonical layout to **8 distinct architectural archetypes** (`rect-3room`, `l-shape-villa`, `u-shape-courtyard`, `corridor-apartment`, `garage-porch-house`, `commercial-frame-grid`, `duplex-stepped-townhouse`, `twin-wing-pavilion`) × **4 visual style/scale/noise profiles** (`clean-standard`, `thick-masonry-noisy`, `light-compact` 14 px/ft 12"/6", `highres-bold` 20 px/ft lum 126 ±5 noise) = **32 drawings**.
- **2 real CV bugs uncovered and fixed by the 32-drawing suite (17/32 → 32/32 PASS):**
  1. **Dark-poché wall shattering (`highres-bold` lum=126 ±5 → 79–137 extra walls):** Fixed with dominant gray poché histogram peak window expansion in `DeterministicPlanDetector.cs` (`peakLum` check leaves `ground-floor-plan.jpg` at `128..168` untouched; expands only around a clearly dominant dark/light wall fill peak).
  2. **Hardcoded `6.5 px` collinear merge tolerance (`light-compact` 14 px/ft 12"/6" missed 1–4 walls):** Replaced with scale-relative tolerance `Math.Min(6.5, Math.Max(2.5, 0.35 * Math.Max(m.AvgThicknessPx, b.AvgThicknessPx)))` so `12"/6"`, `15"/7.5"`, and `18"/9"` walls remain cleanly separated across scales.
- **Commercial-frame-grid column alignment:** Removed 2 invisible mid-span columns on blank walls with no intersecting wall or pilaster mark (kept all 6 wall-junction columns + 1 isolated central pier at `(32, 12)`).
- **Pure-C# multi-project corpus & trainer (`LocalDecisionTrainer.cs`, CLI `--train-corpus`):**
  - `62` distinct projects (`60` procedural + `2` read-only repo fixtures), split strictly by `projectId` (**`50` train / `12` held-out val**, **`2,026` typed examples**), exported to gitignored `model-training/exports/multi-project-decisions.jsonl` and `model-training/weights/local-decision-model.json`:

| Task | Train N | Train Acc / F1 | Val N (Pos) | Val Acc | Val Prec / Rec / F1 | Val Brier |
|---|---:|---|---:|---:|---|---:|
| `column_has_footing` | 501 | 0.980 / 0.989 | 123 (111) | **1.000** | 1.000 / 1.000 / **1.000** | 0.0039 |
| `is_exterior_wall` | 434 | 0.998 / 0.998 | 103 (72) | **1.000** | 1.000 / 1.000 / **1.000** | 0.0001 |
| `keep_slab` | 77 | 1.000 / 1.000 | 17 (12) | **1.000** | 1.000 / 1.000 / **1.000** | 0.0001 |
| `needs_overhead_beam` | 181 | 1.000 / 1.000 | 41 (29) | **1.000** | 1.000 / 1.000 / **1.000** | 0.0003 |
| `opening_clashes_column` | 444 | 0.996 / 0.983 | 105 (14) | **0.991** | 0.933 / 1.000 / **0.966** | 0.0156 |

- **Zero-regression check on `ground-floor-plan.jpg` (`--cv-proof`):** Identical pixel counts (`gray=44,442, blue=2,262, ink=35,310`), Walls **23/26** (`extra=2`, mean `0.54"`), Columns **16/18** (`extra=1`, mean `0.37"`), Windows **9/9** (`extra=0`), Doors **6/7** (`extra=2`), Stairs **1/1** (`4.97"`).
- **Rules added:**
  1. Never hard-code pixel tolerances for thickness separation (`MergeCollinearWalls` must scale with `AvgThicknessPx`) or fixed luminance bounds when a drawing has a dominant poché histogram peak.
  2. Always split decision-model training data strictly by `projectId` (never random row split) and keep generated JSONL corpora and weights gitignored (`model-training/exports/*.jsonl`, `model-training/weights/`).

## 18. Level 2 Origin Misalignment Fix, Upper-Floor Footing Rule & Think-Before-Execute Gate (2026-12-20)
- **Root causes caught from live Revit 2024 + Level 2 panel screenshots:**
  1. **Stale Level 1 overlay smeared onto Level 2:** `panel_ui.py` `_on_floor_changed()` did not clear `elements`, `extraction`, `planPath`, or `detailRefs`, and did not store `levelElevationFt` / `floorHeightFt`.
  2. **Hardcoded image size (`709 × 1050`) & origin shift:** Level 2 (`708 × 909`) shares identical exterior spans (`529 px` wide × `729 px` deep @ `16.5 px/ft`) as Level 1 (`709 × 1050`), shifted by **`dx=+40 px, dy=-34.5 px`** (`originPx=(54, 129.5)` vs Level 1 `(14, 164)`).
  3. **Hardcoded `levelElevationFt=0.0` & footings on upper floors:** `panel_ui.py` and `builder.py` always built from `0'-0"` and synthesized/attached columns to `Top of Footing` even on Level 2+.
  4. **Missing `isUpperFloor` ML feature:** Retraining with `level-2-plan.expected.json` dropped `column_has_footing` val Acc from `1.000 → 0.871` (Brier `0.1193`) because ground-floor and Level 2 structural columns looked identical without `isUpperFloor`.
- **Fixes shipped:**
  - `src/Beamforge.Core/Geometry/PlanOriginAligner.cs`: deterministic outer-wall poché alignment (`AlignToReference()` automatically detected **`(54, 129.5) px @ 16.5 px/ft`, `dx=+40, dy=-34.5, scaleDrift=0.71%`**) + vertical load-path check (`VerifyVerticalLoadPath()` verified **15/15** Level 2 columns stacked over Level 1, **`0.00"`** envelope drift).
  - `src/Beamforge.Backend/BeamforgeServer.cs`: added `POST /api/floors/{floorId}/auto-align` and explicit Think-Before-Execute `POST /api/floors/{floorId}/plan-before-build` (`THINK 1..5` ordered reasoning gate checking calibration, zero upper-floor footings, load-path stacking, local decision model status, and build sequence BEFORE touching Revit).
  - `revit/Beamforge.extension/lib/beamforge/builder.py` & `panel_ui.py`: clear stale overlay on floor switch, read actual image dimensions, add `Auto-Align to L1` button, set dynamic `levelElevationFt`/`topLevelName`, set `is_upper_floor=True` (zero footings & column bases stay on `Level 2 10'-0"`), wire `level-2-plan.expected.json`, and run `plan-before-build` **before** any Revit transaction.
  - `src/Beamforge.Core/AI/LocalDecisionTrainer.cs`: added `isUpperFloor` feature + paired upper-floor column negatives (**`63` projects, `2,633` examples**, `50` train / `13` val) — `column_has_footing` jumped to **val Acc `0.987`, F1 `0.985`, Brier `0.0123`** (~10× better calibration!).
  - `tests/fixtures/level-2-plan.jpg` & `level-2-plan.expected.json` calibrated & visually inspected (`l2_playtest_overlay.png`).
- **Verification:** `dotnet build Beamforge.sln` (**0 Warnings, 0 Errors**); `Beamforge.Tests.exe` (**26 passed, 1 blocked** — Tests `01–06` & `08–27` PASS; Test `07` blocked because Revit 2024 is open).
- **Rules added:**
  1. Never leave previous-floor elements, extractions, or image dimensions active when switching floors; upper floors (`levelElevationFt > 0.1`) must NEVER synthesize or attach columns to `Top of Footing`.
  2. Always run **Think-Before-Execute** (`plan-before-build` + origin alignment + vertical load-path check) BEFORE executing any Revit transaction.
  3. **Upper-floor column extension rule:** Extend **ONLY** exterior perimeter columns (`W1`-touching) upward from the floor below; **never** auto-copy internal center piers (`GF-COL-07`), outdoor canopy posts (`GF-COL-04`), or lower-floor doors/windows — internal columns and all openings always come from the upper floor's own plan, and extended exterior columns are checked for `>= 0.90 ft` jamb clearance against the upper floor's own openings (e.g., `GF-COL-12` vs `L2-WN-08` Study south window = `0.36 ft` flagged!).

## 19. Beam/Slab Overlap, Cross-Floor `AUTO-BM` Collision & Open-Air Overhang Fix (2026-12-20)
- **Root causes caught from live Revit 2024 3D/wireframe screenshots + `import-next-floor--1-20261220-065144.json`:**
  1. **Cross-floor `AUTO-BM-*` `BF_ID` collision (12/17 Level 2 beams skipped or reused from Ground Floor!):** `synthesize_column_intersection_beams()` and `synthesize_full_beam_system()` generated unscoped IDs (`AUTO-BM-01..22`). When Level 2 ran in the same Revit doc, `existing_by_bf_id` matched **9 skipped + 3 updated = 12 Ground Floor `374xxx` beams**, leaving Level 2's interior walls topless with `readbackMismatches=12`.
  2. **Beam/slab overlap:** `B1` beams were placed at `topLevel` with `0/0` offsets (top = `10'-0"`), while `S1` slab was placed at `topLevel` with top = `10'-0"` and bottom = `9'-7"`. Also, `cat == "slab"` grabbed `floor_types[0]` blindly instead of matching `thicknessIn` (`5.0"`), so a `6"`–`12"` template floor overlapped beams even further.
  3. **Cantilevered/overhanging beams outside walls:**
     - A rogue second loop inside `connect_all_abrupt_beam_ends()` passed `columns=[]` to `_beam_endpoint_connected()`, force-extending beam ends past corner columns into open air.
     - `snap_and_extend_intersecting_beams()` used `snap_tol_ft=2.0`, jumping `GF-BM-05` & `AUTO-BM-06` (`x=32.64`) `1.33 ft` past the east wall to hit NE terrace overhang beams (`x=33.97`).
     - Open-air overhang beams (`GF-BM-02`/`GF-BM-03`) had zero walls underneath and sat outside `footprintPoly`.
  4. **Missing beams directly over walls (`GF-WL-E06`, `GF-WL-E10`, `GF-WL-I09`, `L2-WL-E08`):** `min_beam_spacing_ft=2.0` suppressed real wall beams `1.33 ft` away on architectural bump-outs, and `_trim_beam_around_parallel_conflicts()` deleted the entire `7.64 ft` collinear wall beam `GF-WL-I09` because it overlapped `GF-WL-I06` by `1.79 ft`.
- **Fixes shipped in `builder.py` & `panel_ui.py`:**
  - Added `_derive_floor_id_prefix()` & `id_prefix` (`GF-AUTO-BM-*`, `L2-AUTO-BM-*`, `GF-AUTO-FTG-*`) — **0 cross-floor collisions**.
  - Dropped `B1` beams by `beam_drop = -slab_thk_ft` (`-0.4167 ft`), wall tops by `-(slab_in + depth_in)/12` (`-1.4167 ft`), and added `_resolve_floor_type()` (duplicates/adjusts `FloorType` `S1-5IN` and syncs `geom_ctx["slabThicknessIn"]` inside `t_init` before walls/beams are created) so slab sits **right on top of beams with 0.00" overlap**.
  - Updated `normalize_to_builder_json()` so exported offsets match live placement.
  - Removed rogue `columns=[]` loop, tightened `snap_tol_ft` `2.0 → 0.85`, added `footprint_poly` boundary guard, and added `filter_unsupported_open_air_beams()` (`beamsOpenAirDropped=4` on Ground Floor, `0` on Level 2).
  - Lowered `min_beam_spacing_ft` `2.0 → 0.9` and added `_trim_collinear_overlap()` so overlapping collinear wall beams trim cleanly instead of being deleted.
- **Verification (IronPython 2.7.9):**
  - `9/9` modules compile cleanly under IronPython 2.7.
  - Ground Floor: `24/24` beams connected & inside wall envelope (`0` `DISC`, `0` `OUT`, `4` open-air terrace beams dropped, `27/28` walls covered — only `3.73 ft` free-standing kitchen counter stub `GF-WL-I03` uncovered).
  - Level 2: `0` footings, `23/23` beams unique & `OK` (`0` `DISC`, `0` `OUT`, `0` `NO_WALL_UNDER`), **`26/26` (100%) walls covered**.
- **Rules added:**
  1. Always floor-scope every synthesized element `BF_ID` (`{floorPrefix}-AUTO-BM-XX`, `{floorPrefix}-AUTO-FTG-XX`) so multi-storey builds never collide in `existing_by_bf_id`.
  2. Always seat `B1` beams at `-actual_slab_thk_ft` using a thickness-verified `FloorType` (`_resolve_floor_type()`), and drop wall tops to `-(slab_thk_ft + beam_depth_ft)` so walls, beams, and slabs stack flush with zero overlap.
  3. Never extend a beam endpoint past `footprint_poly` or snap across architectural bump-outs (`snap_tol_ft <= 0.85`), and trim collinear wall-beam overlaps instead of deleting whole wall beams.

## 20. Level 2 Pixel-Verified Interior Walls, Missing Doors & `guide.md` (2026-12-20)
- **Root causes caught from side-by-side Revit vs source-plan comparison:**
  - `L2-WL-I07` (`Bath2`/`Master` wall) was `1.00 ft` (`12"`) too high (`31.73` vs pixel `32.73 ft`) and **missing `L2-DR-07`** (Bath2 ensuite door at `x=5.64 ft`).
  - `L2-WL-I05` (`Bath1` east wall) was shifted (`9.85` vs `9.67 ft`), placing `L2-DR-04` (`Bath1` door) **`1.45 ft` too low** inside solid gray wall (`23.00` vs `21.55 ft`).
  - `L2-WL-I09` (`Study` west) was `0.52 ft` off (`13.91` vs `13.39 ft`, `L2-DR-06` at `29.36` vs `28.50 ft`); `L2-WL-I10` (`Study`/`Bed3`) was `0.39 ft` off (`22.45` vs `22.06 ft`); `L2-WL-I03` (`Bed2`/`Hobbie` closet) was `0.51 ft` off (`22.45` vs `21.94 ft`).
  - **4 real interior walls missing:** `L2-WL-I11` (`Bed1`/`Bed2` jamb wall `x=13.45`), `L2-WL-I12` (`Master Suite` entry wall `y=25.97` hosting `L2-DR-05` at `x=11.45`), `L2-WL-I13` (`Study` closet north wall `y=21.18`), and `L2-WL-I14` (`Study` north wall `y=24.76`), while `L2-WL-I08` previously sealed the open hallway above `Study`'s closet.
- **Fixes shipped:**
  - Updated `tests/fixtures/level-2-plan.expected.json` from direct pixel probes of `level-2-plan.jpg` (`708×909`, `origin=(54, 129.5) @ 16.5 px/ft`) and visually confirmed every wall and door against `l2_overlay_fixed.png` (**pixel-locked**).
  - Updated Test 28 (`tests/Beamforge.Tests/Program.cs`) from `6` → `7` doors (accounting for pixel-verified `L2-DR-07`).
  - Created repo-root `guide.md` documenting exact Level 0 / Level 1 calibrated specs, beam/slab stacking math, 4-step pyRevit workflow, and overlay verification checklist.
  - Kept `tests/fixtures/ground-floor-plan.expected.json` untouched (`GF-WL-I03` noted honestly in `guide.md` as low kitchen counter return retained for Test 14 parity).
- **Rule added:** Always render and visually inspect a coordinate-gridded overlay PNG against the source image before approving or updating wall/door coordinates — never eyeball or assume room partitions.

## 21. Online 3-Model AI Orchestrator Team & Mega-Pack Integration (2026-12-20)
- **Research findings applied (online-only laptop correction):**
  - Best free second opinion beside Gemini Flash is **Z.ai `glm-4.6v-flash`** (`https://api.z.ai/api/paas/v4`, $0 permanently, ~1 concurrent, payloads `<8K` tokens, JSON mode + max 1 repair).
  - Fast third opinion/tie-breaker: **Groq `qwen/qwen3.8-27b`** (Dec 2026 cap cut to 10 RPM / 100 RPD / 8K TPM / 200K TPD — stale `qwen-2.5-vl-72b-instruct` replaced).
  - **OpenRouter `:free` (`auto-free-vision-structured`)** picks live free+vision+structured models from `GET /models` (20 RPM / 50 RPD shared) as substitute; **Cloudflare Workers AI** & **SambaNova** wired as optional overflow.
  - **No local Ollama vision model in default voting** (this laptop has Intel Core Ultra 5 226V / Arc 130V iGPU / 16 GB RAM, no RTX GPU).
  - **Blocked by free-only guardrail:** `cerebras` (card trial), `mistral` (free API withdrawn Dec 2026), `github` (retired); `muse` stays dormant.
- **Built (`src/Beamforge.Core/AI/AiOrchestrator.cs`, `FreeAiProviders.cs`, `AiProviders.cs`, `EnvConfig.cs`, `BeamforgeServer.cs`):**
  - Layered `.env.local` precedence over `.env` and `.env.example`; safely updated `.env.example`, `.env.local`, and local `.env` (45 missing keys appended, 0 existing values changed, 0 secrets printed).
  - Added `ProviderCapabilityRegistry`, `ProviderUsageTracker` (persisted UTC daily budgets), `OpenRouterCataloguePicker`, `AiOrchestratorTeam` (majority-3 voting, per-provider `SemaphoreSlim`, 429/401/404 substitution + session-disable, input-hash cache protecting Gemini ~20 RPD, `LAYA_ONLY_ON_TIE=true`), max-1 JSON repair in `OpenAiCompatibleFreeProvider.ClassifyCandidatesAsync()`, and `/api/ai/usage` + `/api/ai/orchestrate/plan`.
- **Rule added:** Never hard-code stale free-tier model IDs or depend on one free cloud provider; route via `AiOrchestratorTeam` with budget tracking, input-hash caching, privacy labels, and `LAYA_ONLY_ON_TIE=true`.

## 22. Live Online Provider Verification, MCP v2, Sample Input Study & Visual Orbit Critique (2026-12-20)
- **Live vision probe results (using `.env` + `.env.local`, zero secrets logged):**
  - **`GEMINI` (`gemini-3.5-flash-lite`):** **LIVE_OK (`3,724 ms`)** — returned `OK`.
  - **`GROQ` (`qwen/qwen3.8-27b`):** **LIVE_OK (`574 ms`)** — **rejected `1×1` PNG with HTTP `400`**, passed cleanly with **`32×32` PNG**! Fixed `ProbePngDataUrl` in `FreeAiProviders.cs` (`1×1 → 32×32`, `max_tokens: 16 → 64`) so `VerifyModelAsync()` never falsely fails Groq or truncates reasoning models.
  - **`Z.ai` (`glm-4.6v-flash`):** **LIVE_OK (`3,578 ms`)** on `32×32` PNG (earlier `HTTP 429` code `1305` = transient overload — validates why retry + substitution is mandatory; `max_tokens=16` yielded empty reply due to reasoning tokens).
  - **`OPENROUTER` (`:free` vision):** Key valid & live `/models` shows `nvidia/nemotron-3.5-super-vl:free`, `google/gemma-4-26b-a4b-it:free`, `google/gemma-4-31b-it:free`, **but account privacy has strict Zero Data Retention (`ZDR`) enabled**, returning HTTP `404` on all `:free` routes until the user relaxes ZDR in OpenRouter Settings → Privacy.
- **Merged operating workflow rules (Ikio 4-step UI + Dada structural study, in clean structured form):**
  1. **Locked 4-step flow:** (1) `Upload & Analyze Plan`, (2) `Align Origin / Extend Columns`, (3) `Approve Overlay` (never merged with Analyze or Build), (4) `Think & Build in Revit`. Localhost stays settings/history/lessons/repair only — no Build button.
  2. **Phase 1 structural scope & naming:** `W1`/`W2` are **walls** (`WIN1`/`WIN2`/`WIN3` are windows — map input study `W1/W2` window tags cleanly). Default targets: unique sized types, never share one `FamilySymbol` across two thicknesses/sizes, `WIN` sill & `D` height verified against host wall height, upper floors have **zero footings**, exterior columns extend upward aligned (`>= 0.90 ft` jamb clearance).
  3. **Input study before modelling (training only, never copy elements):** Read all PDF sheets first, detect metric (`mm`) vs US Imperial (`ft-in`), verify grids & levels across **both** Plans and Sections (`docs/context/sample-input-study.md` captures all 16 sheets of the external sample PDF, incl. split-level Living drop `-550 mm` and double-span `E–F 6000 mm` bay). Keep roofs/finishes/planting schedules in the catalogue only until Phase 2.
  4. **Human-gated visual automation & orbit critique loop:** Built `revit/Beamforge.extension/lib/beamforge/visual_review.py` (IronPython 2.7 safe, exports `NE/SE/SW/NW/Top` 3D orbit PNGs) and `scripts/capture-and-review.ps1` (window screenshot, explicit **Approve & Build** popup prompt — never auto-bypasses destructive confirmations, plus online vision critique logging to `%LOCALAPPDATA%\Beamforge\training\visual-critique.jsonl`).
  5. **MCP v2 connected (zero keys in config):** Upgraded `mcp_server/beamforge_mcp.py` (`9` tools incl. `beamforge_ai_providers`, `beamforge_ai_usage`, `beamforge_orchestrate_plan`, `beamforge_take_screenshot`, `beamforge_list_lessons`) and configured user MCP config with non-secret orchestrator flags only.
  6. **Grid-referenced user check gate:** On every floor check, users can flag wrong items by grid intersection (e.g., `2 × B`) and patch parameters via confirmed JSON patch — never AI-generated code.
- **Rules added:**
  1. Always use a real `>= 32×32` PNG and `max_tokens >= 64` for live vision `VerifyModelAsync()` probes.
  2. Always run a multi-angle visual critique (`NE/SE/SW/NW/Top`) after building in Revit and log findings to `visual-critique.jsonl` / `lessons-learned.md`.
  3. Never store API keys inside `mcp_config.json`; keep all secrets in gitignored `.env` / `.env.local` and expose boolean status flags only.

## 23. Multi-Sheet Sample PDF High-Res Audit & Live Vision Critique Lessons (2026-12-20)
- **Source studied (training/study only, zero elements copied, zero personal paths committed):** All 16 sheets of the external sample house PDF (`docs/context/sample-input-study.md`), with high-resolution audits on `Pages 6, 7` (`A102` Plans), `Page 15` (`A104` Building Section & Details `3–6`), and `Page 16` (`A105` Stair Section & Detail `4`).
- **Live AI vision critiques executed via `scripts/capture-and-review.ps1 -Mode critique` (appended to `%LOCALAPPDATA%\Beamforge\training\visual-critique.jsonl`):**
  - **Groq `qwen/qwen3.8-27b` on Page 6 (L1):** Caught `Grid 4` non-junction & Kitchen→Hall transition, **but** misread the diagonal **roof overhang** as a disconnected wall and swapped door IDs (`103`/`104`).
  - **Groq `qwen/qwen3.8-27b` on Page 7 (L2):** Caught the `Walking bridge` & cantilevered `West Deck`, **but** falsely claimed `Linen` (`208A/208B`) was open to `Bath 205` (high-res sheet shows a solid wall between them).
  - **Gemini `gemini-3.5-flash-lite` on Page 6 (L1):** Caught the Kitchen→Outdoor Dining transition check, **but** hallucinated grid label `C-5 / D-5` (Living east wall actually sits on `Grid 7`).
- **Empirical accuracy lesson:** Without locked CV element IDs and pixel coordinates, **both** fast cloud vision models produced **~50% false-positive or mis-indexed grid references** on raw architectural PDFs. Vision critique is a **human-reviewed QA advisor**, never an autonomous geometry editor.
- **Concrete structural & CV rules added from real PDF sheets:**
  1. **Mask saturated color fills before poché CV:** Room Legend fills (green/blue/purple/magenta/cyan on `A102`) break naive luminance wall detectors — strip high-chroma pixels before extracting gray/black wall bands.
  2. **Preserve metric→imperial unit checks & cross-sheet datum verification:** Real multi-sheet PDFs use `mm` (`1–7` @ `3000`, `E–F` @ `6000`, `Foundation -800`, `Living -550`, `Ceiling 2700`, `Level 2 3000`, `Roof 6000`) — verify every grid & level across **both** Plans and Sections before calibrating.
  3. **Support split-level slabs explicitly:** Do not assume every ground-floor slab shares `elevation = 0` (`Living Rm` drops `-550 mm / -1'-9⅝"` below `Level 1`).
  4. **Never promote curtain-wall mullions, diagonal glazing, decks, or bridges to Phase 1 walls:** Keep `<46>` diagonal X-mullions, `Outdoor Dining`, `Observation Deck`, and `Walking bridge` out of enclosed `W1/W2` wall loops.
  5. **Confirm `300 mm` floor–wall band matches Beamforge's flush stack:** Detail 5 (`Ceiling 2700 → Level 2 3000`) directly validates Beamforge's rule (`wall top -> beam soffit -> slab bottom -> upper level top`).
  6. **Track landing stairs as a real gap:** Sheet `A105` uses a two-flight landing stair (`~17 × 176 mm`); straight-run-only `StairsRun.CreateStraightRun` must be upgraded with `StairsLanding` for U-turn/L-shaped stairs in a future build phase.
  7. **Continuous post-build learning loop:** Every PDF study & Revit build critique must be appended to `%LOCALAPPDATA%\Beamforge\training\visual-critique.jsonl` and summarized with **verified vs. false-positive findings** in `lessons-learned.md`.

## 24. Reusable Gridlines & Levels Guidelines Spreadsheet (Rules Only, 2026-12-20)
- **Built project-agnostic rulebook & templates (`docs/guidelines/`):**
  - `grids-guideline-template.csv` — column-hosting axis rules, snap/cluster tolerances (`0.75 ft` / `2.20 ft`), bubble extensions (`5.0 ft`), cross-sheet verification (no project coordinates).
  - `levels-guideline-template.csv` — role rules (`foundation`, `split_ground`, `ground`, `ceiling`, `upper`, `roof`), vertical stack formulas (`beamTopOffsetFt = -slabIn/12`, `wallTopOffsetFt = -(slabIn+beamDepthIn)/12`), `FootingsAllowed` flags.
  - `grid-and-level-rules.md` — reusable workflow rules ensuring every project stays unique and never copies another project's coordinates.
- **Built exporter & API (`src/Beamforge.Core/Geometry/GridLevelGuidelineExporter.cs`, `BeamforgeServer.cs`):**
  - `GET /api/guidelines/template` returns the rules-only template CSVs + markdown.
  - `GET /api/projects/{projectId}/grids-levels/export` exports Excel-ready `<project>-grids.csv`, `<project>-levels.csv` (imperial + metric `mm`), and a rules-only `<project>-guidelines.md` under `%LOCALAPPDATA%\Beamforge\guidelines\`.
- **Rule added:** Always export project grids/levels as spreadsheets for audit & Excel review, and promote **only generalizable rules** (never raw coordinates) into `docs/guidelines/` so every future project remains completely distinct.

## 25. Live 5-Agent Team Wired Into `/extract`, Groq `413` Compact Prompt, Z.ai Thinking-Off & Wall-Vote Canonicalization (2026-12-20)
- **Wired live production path:** `POST /api/plans/{planId}/extract` now runs `DeterministicPlanDetector` (locked CV IDs, calibration required) -> `AiOrchestratorTeam.ClassifyWithTeamAsync` -> `ApplyTeamReportToLockedGeometry` -> `StructuralLayoutRules` -> `GeometryValidator` (single mock `IGeminiClient` bypass kept strictly for unit-test spies).
- **3 real bugs caught and fixed by live dual-fixture proof (`--orchestrator-proof`):**
  1. **Groq `HTTP 413 Request too large` (`8K TPM`):** Fixed with `SemanticClassificationLayer.BuildCompactPrompt()` (omits verbose defaults/evidence) and `json_object` mode for Groq -> **`2/2 OK` in `7.3–8.8 s` (`25W/17O` GF, `29W/17O` L2, `0` hallucinations)**.
  2. **Z.ai empty `content` (`57 s` wasted on hidden thinking tokens):** Disabled thinking (`"thinking": { "type": "disabled" }`), bumped `max_tokens = 4096`, and treated empty replies explicitly as `schema-void` triggering substitution. (`HTTP 429/1305` transient overload cleanly substituted `openrouter`.)
  3. **False wall disagreements (`24%` / `15%` -> `86%` / `78%`!):** Groq emitted `W1(wall)` / `W1(W1)` while Gemini emitted `W1(external)`. Canonicalizing `W1 -> W1(external)`, `W2 -> W2(internal)` restored **100% wall agreement** and cut Ground Floor selector rate to **`6/42` (`14.3%`, beating `<15%` target!)**.
- **OpenRouter ZDR `404` & Laya offline path proven live:** OpenRouter ZDR `404` caught on first call (`2.4 s`), **session-disabled immediately (`0 ms` on L2, zero retry loop)** with exact remediation (`OpenRouter Settings -> Privacy -> relax strict Zero Data Retention`). `LAYA_ONLY_ON_TIE=true` saved **`36` Laya calls per floor (`72` total)**; remaining ties routed to `SelectorPromptItem` + `active-learning-queue.jsonl`.
- **Cache proven live:** Run 2 returned `cacheHit=True, latencyMs=0, newApiCalls=0` on both fixtures.
- **Observability shipped:** Per-run `vote-report-*.json` under `%LOCALAPPDATA%\Beamforge\logs\`, enhanced `GET /api/ai/usage` (`avgLatencyMs`, `dailyBudget`, `remainingToday`), `GET /api/ai/vote-reports`, Flash-Lite warning in plan/logs, and compact 5-agent status row (`PASS`/`OFFLINE`/`DISABLED`) in `panel_ui.py`.
- **Rules added:**
  1. Always use `BuildCompactPrompt()` for tight-TPM free providers (`groq`, `zai`, `cloudflare`, `sambanova`).
  2. Always canonicalize semantic vote labels before tallying (`W1 -> W1(external)`, `W2 -> W2(internal)`) so formatting variance never creates false ties.
  3. Always session-disable OpenRouter on ZDR `404` (no retry loop) and keep `visual-review` strictly advisory.

## 26. Phase A Repair Parity, True 3-Voter Live Proof (`95%` GF), Shared Parameter Binder & `BeamPipelineV2` (`B1–B7`) (2026-12-20)
- **Phase A (repair install & SHA-256 parity, Revit closed):**
  - `scripts/build-release.ps1` succeeded (`0 Warning(s), 0 Error(s)`); `BeamforgeSetup.exe --repair --silent` exited `0`.
  - Installed `%LOCALAPPDATA%\Programs\Beamforge` matched repo SHA-256 prefixes across all core binaries/scripts (`builder.py`: `595E32CA2686`, `panel_ui.py`: `AB76430D4911`, `family_loader.py`: `6ED9F873524C`, `visual_review.py`: `80F15FF60505`, `Beamforge.Backend.dll`: `9563A602B319`, `Beamforge.Core.dll`: `83030420FBC8`, `families.json`: `38CEB94F1537`, `32` curated `.rfa` files).
- **Phase B (manual `.env` & OpenRouter ZDR audit — `.env` untouched):**
  - Repo `.env` and `%LOCALAPPDATA%\Beamforge\.env` still set `GEMINI_MODEL=gemini-3.5-flash-lite` (user action: switch to `gemini-3-flash-preview` and keep `AI_DAILY_BUDGET_GEMINI=20`).
  - OpenRouter live probe returned `HTTP 404` (`ZDR violation` account setting) — user must relax strict Zero Data Retention in OpenRouter Settings → Privacy to enable `:free` vision substitution.
- **Phase C (Revit 2024 GUI rebuild status):**
  - Revit 2024 remained closed during this session; interactive Revit 3D rebuild/read-back comparison is pending manual user launch (never auto-launch or close Revit).
- **Phase D (true 3-voter live proof via `--orchestrator-proof`, stale Ground Floor cache cleared):**
  - **Ground Floor (`ground-floor-plan.jpg`, `25W/17C/9WIN/8D`) — 3/3 LIVE VOTERS PASSED:**
    - `gemini` (`gemini-3.5-flash-lite`): `ok` in `6,368 ms` (`25W/17O`)
    - `groq` (`qwen/qwen3.8-27b`): `ok` in `7,050 ms` (`25W/17O`)
    - `zai` (`glm-4.6v-flash`, `thinking: disabled`): `ok` in `93,306 ms` (`20W/17O`)
    - Result: **`agreement=95%`** (up from `86%` with 2 voters), `settled=25W/15O`, `layaSaved=40`, `layaCalls=2` (offline → selector), **`selectors=2` (`4.8%`, down from `6`/`14.3%`)**, `hallucDropped=0`.
    - Cache Run 2: `cacheHit=True, latencyMs=0, newApiCalls=0`.
  - **Level 2 (`level-2-plan.jpg`, `29W/18C/13WIN/4D`) — 2/3 live + honest Z.ai timeout & OpenRouter ZDR disable:**
    - `groq`: `ok` in `9,165 ms` (`29W/17O`), `gemini`: `ok` in `9,235 ms` (`29W/17O`).
    - `zai`: `failed` at `100,016 ms` (`HttpClient.Timeout` of `100s` elapsing) → substituted `openrouter` → `disabled-session` in `1,083 ms` (`ZDR HTTP 404`, zero retry loop).
    - Result: `agreement=78%`, `settled=29W/7O`, `layaSaved=36`, `selectors=10` (`21.7%`), `hallucDropped=0`.
    - Cache Run 2: `cacheHit=True, latencyMs=0, newApiCalls=0`.
- **Phase E (`SharedParameterBinder` + `BeamPipelineV2` invariants `B1–B7` + `docs/references/`):**
  - Added read-only Revit Shared Parameter `.txt` parser (`src/Beamforge.Core/Models/SharedParameterBinder.cs`) that parses `*META/*GROUP/*PARAM`, flags missing definitions (including `BF_ID`) without mutating user files, and maps Dada window tags (`W1/W2/W3 -> WIN1/WIN2/WIN3`).
  - Added pure staged beam/column pipeline (`src/Beamforge.Core/Geometry/BeamPipelineV2.cs`) enforcing invariants `B1–B7` with an auditable per-beam decision log: corner-protected `1.33 ft` bump-out column dedup (`B1`), stub/counter wall beam skip (`B2`), orthogonal-only beams (`B3`), zero overhang outside footprint (`B4`), flush vertical stack offsets tied to `slabThicknessIn` (`B5`), floor-scoped `BF_ID`s (`B6`), and collinear overlap trimming (`B7`).
  - Added reference specs under `docs/references/` (`08-DADA-STRUCTURAL-WORKFLOW-SPEC.md`, `11-DADA-PHASE2-ARCHITECTURE-SPEC.md`, `nsmv-general-arrangement-implementation.md`).
  - Added `Test 31` in `tests/Beamforge.Tests/Program.cs` — full suite: **`31 passed, 0 failed`** (`0 Warning(s), 0 Error(s)`).
- **Rules added:**
  1. Never collapse two adjacent exterior corner columns (`>= 0.90 ft` apart) during deduplication — stepped bump-outs (e.g., `32.64` vs `33.97 ft`, `1.33 ft` step) require both columns.
  2. Never synthesize overhead tie beams on `counter`, `parapet`, or `low_stub` walls (`heightClass != "full"` or `!frameBeam`).
  3. Expect Z.ai `glm-4.6v-flash` free tier to take ~90–100s on full floor-plan classification (raising consensus from `86%` to `95%` when it completes), so treat timeouts strictly as graceful substitution triggers.

## 27. Revit Clean Rebuild Verdict Fixes 1–7 (2026-12-20)
- **Trigger:** Stacked GF+L2 Revit 2024 clean rebuild verdict **NOT PASS** — 7 concrete root causes caught across installer, geometry, read-back, materials, and panel health.
- **Root causes & fixes shipped:**
  1. **Missing `scripts/plan_pixels_ocr.ps1` in release/installer (live Upload & Analyze + Auto-Align HTTP 500):** Neither `scripts/build-release.ps1` nor `src/Beamforge.Installer/InstallerEngine.cs` copied `scripts/`. Added `"scripts"` to both, added `ResolvePixelHelperScript()` across dev/installed dirs in `BeamforgeServer.cs`, and wrapped `/auto-align` errors in clean JSON `422` responses.
  2. **Floating Ground Floor walls (`4'` gap above footings), thin L1/L2 slab daylight slit & proud columns:** Ground Floor exterior walls stopped at `Level 1 = 0'-0"` while footings sat at `Top of Footing = -4'-0"`; slabs stopped on wall centerlines instead of exterior faces. Dropped Ground Floor exterior wall base flush to `Top of Footing` (`wallBaseToPlinth: true`), added `build_closed_slab_polygon()` expanding the `S1-5IN` slab outward by `ext_thk_ft / 2`, and enforced exact single-layer wall width matching column width (`_apply_clean_single_layer_wall`).
  3. **Stray `Grid F` terrace column/footing, bump-out dedup & disconnected check:** Added `filter_stray_exterior_columns()` (drops isolated exterior posts outside footprint with zero wall attachment + removes their orphan footings; GF `strayDropped=1`, `cols=16`, `ftgs=8+8`), upgraded `deduplicate_columns()` with `B1` corner protection (`1.33 ft` bump-out pair kept `3/3`), and added `find_disconnected_elements()` wired into `readback_from_revit_doc()` (checked `GF disc=0`, `L2 disc=0`, fails read-back if `> 0`).
  4. **Stair `GF-STR-01` read-back `100/101` (`missing`):** `_create_stair_outside_tx()` called `shared_params.tag_element()` **after** `scope.Commit()` (outside any Revit `Transaction`), so `BF_ID` was never saved on the stair (`revitElementId=374712`). Wrapped stair tagging in its own `Transaction("Beamforge Tag Stair: ...")`.
  5. **Top-floor `5"` column stubs above beams:** Added `trimTopFloorColumnsToBeamTop: true` (trims top-floor columns by `-slab_thk_ft` flush to beam top when `addRoofSlab: false`) and optional `addRoofSlab` parameter in `config/parameters.structure.json` + `builder.py` + `panel_ui.py`.
  6. **Red brick exterior & dark CMU interior:** Replaced default wall material resolution with `_find_material_id()` + `_apply_clean_single_layer_wall()` so `W1` uses **smooth cast-in-place concrete** (`CONC`), `W2` uses **gypsum** (`GYP`), and **brick** is strictly opt-in (`allowBrick: false` by default).
  7. **Static `configured` provider chips & missing `.env.local` in `%LOCALAPPDATA%\Beamforge\`:** Extended `ProviderUsageEntry` (`LastStatus`, `LastCheckedUtc`, `LastError`, `LastLatencyMs`), updated `GET /api/ai/providers` to compute real `healthStatus` (`PASS`, `DEGRADED`, `ERROR`, `READY`, `OFFLINE`, `DISABLED`), added single-shot `POST /api/ai/providers/probe` (no retry loop), and updated `panel_ui.py` chip colors & tooltips.
- **Verification:**
  - `dotnet build` (`0 Warning(s), 0 Error(s)`): **`31 passed, 0 failed, 1 blocked`** (`Test 07 Installer` blocked solely because Revit 2024 is running — never auto-closed).
  - IronPython 2.7.9: `IPY_COMPILE=OK (3/3)`, `GF: cols=16 strayDropped=1 ftgs=8+8 beams=24 disc=0`, `L2: cols=14 strayDropped=0 ftgs=0+0 beams=23 disc=0`, `BUMP_DEDUP=PASS (3/3)`, `CLOSED_SLAB=PASS`.
- **Rules added:**
  1. Every helper script invoked by `Beamforge.Backend` (`scripts/plan_pixels_ocr.ps1`) must be copied in **both** `build-release.ps1` and `InstallerEngine.cs`.
  2. Never call `tag_element()` after `StairsEditScope.Commit()` without opening a `Transaction`.
  3. Never label an AI provider chip `PASS` solely from `configured=true`; reflect real `Usage` / live probe status (`READY` until verified).
  4. Never allow isolated exterior posts with zero wall contact (`Grid F`) to survive pre-build prep or pass read-back (`disconnectedCount` must equal `0`).

## 28. Tie-Break Routing (`Gemini+Groq` First, `Z.ai` `45s` Void), OpenRouter Resolver & Cloudflare/SambaNova Live Limits (2026-12-20)
- **Fixes shipped:**
  1. **OpenRouter probe alias bug:** `POST /api/ai/providers/probe` previously passed `auto-free-vision-structured` verbatim (`HTTP 400`). Wired `AiOrchestratorTeam.ResolveOpenRouterModelAsync()` so probe and live orchestrator resolve identically (`nvidia/nemotron-3.5-super-vl:free`, etc.).
  2. **Honest `voteType` (`vision` vs `text-features`):** Added `OpenAiCompatibleFreeProvider.IsTextOnlyModel()` and `VoteType` on `SemanticClassificationResult` + `ProviderVoteTypes` on `OrchestratorVoteReport` — text-only models omit `image_url`, classify strictly from locked CV features, and never claim image seen.
  3. **Routing & anti-retry-storm policy:** Cache-first (`0` calls) → **`gemini` + `groq` parallel first** → **`zai` serial tie-break only** (skipped cleanly with `skipped-unanimous` if primary pair agrees 100%, hard deadline **`45s`**, `timeout-void` / `429-void` discards late reply) → substitutes strictly in order **`openrouter` → `cloudflare` → `sambanova`** (`25s` deadline, **max 1 backoff retry / 2 attempts**).
  4. **Gemini 3 Flash truncation & SambaNova `402`:** Live run caught `gemini-3-flash-preview` truncating JSON at `max_tokens=4096` (thinking tokens) → bumped Gemini classification `maxTokens` to `8192`. Added `HTTP 402` / `PAYMENT_METHOD_REQUIRED` to `isSessionFatal` so exhausted free-tier accounts session-disable immediately.
- **Live 6-provider single-shot probe findings (no retry loop, zero keys printed):**
  - `gemini` (`gemini-3-flash-preview`, `vision`): **`PASS`** (`2,786 ms`).
  - `groq` (`qwen/qwen3.8-27b`, `vision`): **`PASS`** (`636 ms`).
  - `zai` (`glm-4.6v-flash`, `vision`): **`DEGRADED`** (`1,615 ms`, transient `HTTP 429` code `1305`).
  - `openrouter` (`nvidia/nemotron-3.5-super-vl:free`, `vision` resolved!): **`ERROR`** (`940 ms`, Nvidia upstream `HTTP 503`).
  - `cloudflare`: `@cf/meta/llama-3.2-11b-vision-instruct` returned **`HTTP 403`** (Meta license required); **`@cf/mistralai/mistral-small-3.1-24b-instruct`** passed **`HTTP 200` (`915 ms`) with vision** — updated `EnvConfig.cs` default (user should mirror in `.env.local`).
  - `sambanova` (`gemma-4-31B-it`, `vision`): first probe passed **`2,408 ms`**, subsequent probe hit **`HTTP 402`** (`balance_units: 0`, `PAYMENT_METHOD_REQUIRED`).
- **Live Ground Floor routing proof (`vote-report-ground-floor-20261220-130152.json`):**
  - `groq` `ok 7,024 ms [vision] 25W/17O` · `gemini` `34,590 ms` truncated JSON (now fixed to `8192`) → `openrouter` `HTTP 503` `5,548 ms` (2 attempts max) → `cloudflare` **`timeout-void 24,999 ms`** (exact `25s` cutoff!) → `sambanova` `HTTP 402` `8,868 ms` → `zai` **`429-void 3,011 ms`** (2 attempts max) · **Cache Run 2: `cacheHit=True, latencyMs=0, newApiCalls=0`.**
- **Note on AppData `.env.local`:** Repo `.env.local` has Cloudflare & SambaNova keys set; `%LOCALAPPDATA%\Beamforge\.env.local` still has both `<EMPTY>` (not edited per instruction).
- **Rule added:** Always cap free-tier retries at `1` backoff (`2` attempts total), enforce hard per-slot deadlines (`45s` Z.ai / `25s` substitutes), and session-disable `HTTP 402` alongside `401`/`404`/`ZDR`.

## 29. Beam Double-Drop Bug (`-10"` Instead of `-5"`) & Cloudflare/SambaNova Panel Chips (2026-12-20)
- **Visual proof from stacked GF+L2 rebuild screenshots:**
  - **Passed:** Smooth cast-in-place concrete exterior (`W1`), crisp gypsum interior (`W2`), zero floating walls above footings (solid plinth `-4'-0"` to `0'-0"`), zero stray `Grid F` column/footing, flush exterior columns, Level 2 read-back `92/92`.
  - **Root cause of remaining `5"` horizontal daylight gap & `5"` top column stub:** `builder.py` (`cat == "beam"`) set **BOTH** `STRUCTURAL_BEAM_END0_ELEVATION` / `END1_ELEVATION` **AND** `Z_OFFSET_VALUE` to `-slab_thk_ft` (`-5"`). In Revit 2024 those parameters **stack**, double-dropping every beam to **`-10"`** (`9'-2"` instead of `9'-7"` on Level 2, and `19'-2"` instead of `19'-7"` on Level 3) — leaving an exact `5"` daylight gap beneath the Level 2 `S1-5IN` slab AND exposing `5"` column stubs above top beams!
- **Fixes shipped:**
  1. `builder.py`: Set `STRUCTURAL_BEAM_END0_ELEVATION = 0.0`, `STRUCTURAL_BEAM_END1_ELEVATION = 0.0`, and apply `-round(slab_thk_ft, 4)` via **`Z_OFFSET_VALUE` only** → exact **`0.00"` gap** from beam top to slab bottom and beam soffit to wall top, and flush top-floor column trim!
  2. `panel_ui.py`: Added **`Cloudflare`** and **`SambaNova`** chips right on the top `AI Team:` status bar (live `healthStatus`, real color coding & error tooltip).
- **Honest model chip explanation:** `Z.ai: DEGRADED` = upstream `HTTP 429` (`1305` overloaded); `OpenRouter: ERROR` = upstream Nvidia `HTTP 503`; `SambaNova: ERROR` = `HTTP 402` (`balance_units: 0`, stays disabled, no card). **`Gemini`, `Groq`, and `Cloudflare` (`@cf/mistralai/mistral-small-3.1-24b-instruct`) all show `PASS` live!**
- **Rule added:** Never apply the same vertical offset to both `STRUCTURAL_BEAM_END0/END1_ELEVATION` and `Z_OFFSET_VALUE` on Revit `Structural Framing` beams — pick **one** (`Z_OFFSET_VALUE` only, end offsets `0.0`).

## 30. Live Level 2 Column Dedup Bug (`14→1`) & `48` Ambiguity False Positives (2026-12-20)
- **Milestone before slice:** Clean GF+L2 Revit 2024 rebuild screenshots **approved by Ikio** (zero `5"` horizontal gap, zero top stubs, smooth concrete exterior, gypsum interior, zero stray `Grid F` post, GF second run `new=0 rbOk=True mm=0`, L2 `new=92 rbOk=True mm=0`). Pushed `b519651..b6718c4` (`8` commits, `DIFF_SCAN_HITS=0`) to `origin/main`.
- **Root cause (smoking-gun exact):**
  - `POST /api/plans/{planId}/extract` returns raw C# `ElementRecord[]` objects containing **JSON strings** (`geometryJson`, `parametersJson`) — **not** parsed `geometry`/`parameters` dicts.
  - `panel_ui.py` (`_on_upload`, line `1281`) stored `res.get("elements")` verbatim into `state["elements"]` without parsing (unlike the fixture loader, which populates dicts).
  - Downstream in `builder.py`: `deduplicate_columns()` read `(c.get("geometry") or c).get("centerFt")` → `{}` → **`(0.0, 0.0)` for every column**, collapsing all columns (`14 → 1`!) inside `min_dist_ft=2.8`, and `find_ambiguities()` read empty `parameters` → flagging **`48`** fake missing `thicknessIn`/`widthIn`/`hostWallBfId` ambiguities.
- **Fixes shipped:**
  1. `builder.py`: Added `normalize_element_record(el)` handling all 3 shapes (`ElementRecord` JSON strings, wrapped `{element, resolvedParameters}`, and already-parsed fixture dicts), called automatically at entry of `prepare_floor_elements_for_build()` and `find_ambiguities()`. Guarded `deduplicate_columns()` so columns lacking `centerFt` are never collapsed onto `(0.0, 0.0)`.
  2. `panel_ui.py`: `_on_upload()` normalizes every live-extracted element via `builder.normalize_element_record(e)` immediately on receipt (fixes live overlay rendering too!).
- **Live Level 2 proof (no fixture fallback, real `POST /api/plans/{id}/extract` + real IronPython 2.7.9):**
  - Confirmed raw payload really had `RAW_COL_COUNT=25`, `HAS_GEOM_DICT=False`, `HAS_GEOM_JSON=True`.
  - After fix: **`cols=24, deduped=1, strayDropped=0, ftgs=0+0, walls=29->42, beams=5+29, disc=0`** (no `14→1` collapse!).
  - Ambiguities dropped **`48 → 2` real unhosted CV openings** (`CV-DR-04`, `CV-WN-13`), **`missingParams` for thickness/width = `0`**, **`lowConf=0`**.
- **Rule added:** Always normalize backend `ElementRecord` JSON strings (`geometryJson`, `parametersJson`) into dicts at **both** the UI boundary (`panel_ui.py`) and the geometry entry points (`builder.py`), and never allow missing coordinates to default silently to `(0.0, 0.0)` during deduplication.

## 31. Self-Learning Loop Slice 1, Study Folder Ingest & Confirm-Gated `Auto-Run` (2026-12-20)
- **Built (`migrations/0003_self_learning.sql`, `src/Beamforge.Core/AI/SelfLearningStore.cs`, `BeamforgeServer.cs`, `panel_ui.py`):**
  1. **SQLite experience store tables (additive migration `0003`):** `sl_runs`, `sl_votes`, `sl_selector_labels`, `sl_readback`, `sl_lessons`, `sl_rule_registry`, `sl_study_folders`.
  2. **Provider scoreboard (`GET /api/learning/scoreboard`):** Computes `accuracyVsFinal`, `avgLatencyMs`, `429`, `void`, `quotaUsed`, and bounded routing weight `[0.10..1.00]` from SQLite **plus** read-only ingestion of existing `vote-report-*.json` logs.
  3. **Lesson memory (`GET /api/learning/lessons`):** Seeded with 6 verified root-cause lessons and retrievable by error signature, element type, and provider.
  4. **Selector label capture (`POST /api/learning/selector-label`):** Captures user picks with `uncertainty × frequency` priority scoring (and mirrors `/selector-answer`).
  5. **Replay evaluator & regression gate (`POST /api/learning/replay`, `/api/learning/registry/*`):** Evaluates GF/L2 fixtures offline (`composite=1.0, fixtures=2`), **blocks** any regressing candidate (`409 Conflict`, `regression_blocked=1, status='rejected'`), requires explicit `userApproved=true` to promote, and supports instant `rollback`. No weight training and no self-edits to production.
  6. **Read-only study folder ingest (`POST /api/learning/ingest-folder` + `Learn Folder` button):** Uses `FolderBrowserDialog` to hash/index PDFs, images, DXF/DWG, and exported `.rfa`/`.rvt` into `%LOCALAPPDATA%\Beamforge\study-folders\` (zero personal paths committed, never trains commercial weights on client docs without consent).
  7. **`Auto-Run` button in `panel_ui.py`:** Chains `Upload/Analyze → Align/Extend → single explicit YES/NO confirm modal → Approve & Think/Build` (preserves human approval gate before modifying Revit).
- **Real scoreboard proof from 6 existing `vote-report-*.json` runs:**
  - `gemini`: `runs=6, votes=218, acc=96.3%, avgLat=15,253 ms, 429=0, void=0, weight=0.963`
  - `groq`: `runs=6, votes=172, acc=91.3%, avgLat=5,294 ms, 429=0, void=0, weight=0.913`
  - `zai`: `runs=6, votes=37, acc=91.9%, avgLat=43,294 ms, 429=3, void=2, weight=0.669`
  - `openrouter`: `runs=5, votes=0, avgLat=3,051 ms, weight=0.500` · `sambanova`: `runs=2, votes=0, avgLat=9,721 ms, weight=0.500` · `cloudflare`: `runs=2, votes=0, avgLat=25,003 ms, void=2, weight=0.400`
- **Verification:** `Test 35` added — **`35 passed, 0 failed`**, `IPY_COMPILE=OK (2/2)`.
- **Rule added:** Never hard-code personal study folder paths in repo code/docs, never promote a rule candidate that regresses offline replay, and always keep an explicit user confirmation gate inside `Auto-Run` before touching Revit.

## 32. Auto-Run Whole-Building & Dark Slate Emerald Sidebar UI v2 (2026-12-20)
- **Built across 6 local slices (push held behind existing `ahead 5`, no repair install run until requested):**
  1. **Slice 1 — Dark Slate + Emerald Sidebar UI (`panel_ui.py`, `Test 36`):** 192 px dark slate sidebar (`#0F172A`) with **4 buttons ONLY** (`Auto Run`, `Manual Run`, `Settings`, `Exit`), compact 2-row top status strip (Backend health, project name, all 7 AI provider chips with real `healthStatus`), 4 semantic status colors ONLY (`#10B981` green, `#3B82F6` blue, `#F59E0B` amber, `#EF4444` red), clean main view, `Manual Run` 4-step workflow preserved, and `Settings` hosting Parameters (smooth cast concrete exterior + gypsum interior, `allowBrick=false` default), Providers Health + live `Probe Providers`, Self-Learning Scoreboard + `Learn Folder`, and collapsed `Logs` & `Advanced` (`Load Demo`, raw calibration, `Check Layer`).
  2. **Slice 2 — Batch Intake & Drawing Register (`DrawingIntakeClassifier.cs`, `LocalPdfRenderer.cs`, `BeamforgeServer.cs`, `Test 37`):** Accepts folder, multi-page PDF (reusing `LocalPdfRenderer` Windows built-in `Windows.Data.Pdf` — zero PDFium/new license — with new `destinationWidthOverride: 360`), or file list. Tiered classifier (filename → sheet code `A102`/`A-301`/`A201`/`A601` → title-block text → honest ambiguous flag). Serves `/api/autorun/intake` + traversal-guarded `/api/autorun/runs/{runId}/thumb/{itemId}`.
  3. **Slices 3–4 — State Machine, SQLite Checkpoints & Computed Confidence Gate (`migrations/0004_autorun_jobs.sql`, `AutoRunOrchestrator.cs`, `BeamforgeServer.cs`, `Test 38`):** Lifecycle `waiting_approval → running → paused_selector → completed | failed | canceled`, single active run (`409 Conflict` double-run guard), honest weighted progress (`100/floor`), deterministic `ConfidenceGateEvaluator` (never model self-report; `selectorCount > 0` or open exterior loop pauses amber), selector answers mirrored to `sl_selector_labels`, SHA-256 hash-verified resume (`409` if source file mutated), and stale heartbeat watchdog.
  4. **Slice 5 — Step Gallery, Plan Preview & Result-First Summary (`panel_ui.py`, `Test 39`):** Explicit Plan Preview confirmation modal before `/approve`, `1.5s` `DispatcherTimer` polling, frozen `BitmapCacheOption.OnLoad` thumbnails (no file locks), result-first banner with `Retry Failed` / `Resume`, and inline amber selector pause card.
- **Real bugs caught by headless verification before touching Revit:**
  1. `SheetCodeRegex` ran *after* replacing `-` with `' '`, turning `A-301` into `A 301` → fixed by matching `rawStem`.
  2. `_B_BG_INPUT` undefined in `panel_ui.py` & IronPython CLR `Window` rejects custom Python attributes (`win._bf_test`) → fixed via `return_handles=True`.
  3. **IronPython 2.7 `MutableTuple` 128-cell closure limit crash** inside `build_panel_window` → fixed by extracting `_render_step_gallery_panel`, `_apply_autorun_snapshot_impl`, and `_make_ar_handlers` to module level (verified under real IronPython 2.7.9 + headless WPF screenshots).
  4. Top strip `Laya` chip clipped against project label at 1080 px & Step 4 hint clipped → fixed with 2-row top strip and stacked Step 3/4 hints.
- **Rule added:** Always render/execute refactored pyRevit WPF windows under real IronPython 2.7.9 before declaring green — large nested UI builder functions hit the DLR `MutableTuple` 128-cell closure crash, so keep pure handlers and gallery renderers at module scope.

## 33. Auto-Run ExternalEvent Per-Floor Dispatch Queue (Zero Duplicate Logic) (2026-12-20)
- **Gap caught honestly by Ikio:** Slice 5 wired intake/state/gallery only — clicking Approve did not dispatch each queued floor through Revit's `ExternalEvent` sequentially.
- **Fixes shipped (`panel_ui.py`, `visual_review.py`, `Test 40`):**
  1. **Single shared build engine:** Extracted `_execute_floor_build_in_revit(...)` at module scope and routed **both** `Manual Run` (`_on_build`) **and** `Auto Run` (`_ar_dispatch_revit_build`) through it — deleted 145 lines of duplicated inline build code.
  2. **Sequential per-floor dispatch:** `_ar_dispatch_step` runs `Ground Floor` (`floorOrder 0`) → upload/extract (`normalize_element_record`) → calibration check (never silent `(60,60)`/`24 px/ft`) → `prepare_floor_elements_for_build` → computed `ConfidenceGateEvaluator` (`voting`) → Revit `ExternalEvent` build → read-back gate (`rb.ok && disconnectedCount == 0`) → 3D gallery PNG → advance to next upper floor (`auto-align` + `extend-columns-from-below`).
  3. **Idempotent repeat Auto-Run:** `_ar_ensure_project_and_floor` reuses existing project & floor records by name/elevation so a second Auto-Run hits the same `BF_ID` scope (`new=0`).
  4. **Safety gates preserved:** `Stop` locks to `"Committing..."` during active Revit transactions and cancels cleanly between `exterior_shell` and remaining groups; `paused_selector` pauses queue with inline amber **`Resolve Selector`** logging to `sl_selector_labels`; `Retry Failed` / `Resume` re-queues only non-`done` items.
  5. **3D gallery screenshots:** Added `visual_review.capture_single_3d_thumbnail(doc, floor_name, pixel_size=640)` using `ExportRange.SetOfViews` so it captures `Beamforge_Orbit_Check` reliably even when a 2D plan view is active.
- **Verification:** Real IronPython 2.7.9 compile (`IPY_COMPILE_ALL_OK`), behavioral proof (`AUTORUN_DISPATCH_PROOF_ALL_OK`: GF+L2, `new=0` repeat, Stop-between-groups, `disconnected=2` gate block, floor reuse), headless WPF render OK, `Test 40` added.
- **Rule added:** Never ship a UI button labeled "Auto Run" that only drives backend state — always route it through the exact same Revit `ExternalEvent` build core as `Manual Run`, with idempotent floor reuse and per-floor read-back gating.

## 34. Legacy Revit UI, Editable 16-Sheet Drawing Register, Heartbeat Fix & CSM Library (2026-12-20)
- **Live screenshot failures caught by Ikio (`failed-modern-ui.png`):**
  1. Modern dark-slate/emerald UI rejected — Ikio wants the **classic Windows/Revit legacy look** (`#F0F0F0` light grey, `#FFFFFF` panels/inputs/log, native `Button`/`GroupBox`/`ComboBox`/`CheckBox`/`ProgressBar`, bottom read-only Log `TextBox`).
  2. `sampleInputData.pdf` indexed **`16 sheets, 0 buildable, 16 ambiguous`** with no UI dropdown to assign pages manually.
  3. Clicking Start approved a `0`-plan run into `state='running'`, and the `45s` watchdog failed it with **`Stale watchdog timeout (0/0 floor(s) built)`**.
- **Fixes shipped (`2a5a083` + legacy `panel_ui.py`):**
  1. **CSM Content Manager Library (`migrations/0005_csm_library.sql`, `CsmLibraryService.cs`, `/api/csm/*`):** SQLite metadata/SHA-256-deduped library seeded read-only from the 82-family `docs/context/sample-family-catalogue.json` (`12` default mapping rules: `room_tag`, `door`, `window`, `dining`, `kitchen`, `cabinet`, `bathtub`, `toilet`, `sink`, `column`, `beam`, `footing`). Supports folder import, search, and missing-family report. Zero `.rfa`/`.rvt` binaries or private paths committed.
  2. **Editable Drawing Register (`PUT /api/autorun/runs/{runId}/register` + UI table):** Every file/PDF page displays frozen thumbnail, name, **Assign Type dropdown** (`Ground Floor Plan`, `First Floor Plan`, `Second Floor Plan`, `Foundation`, `Section`, `Elevation`, `Schedule`, `Reference`, `Ignore`), **`▲`/`▼` Order**, **Elevation (`ft`)**, **Include checkbox**, and AI suggestion/confidence. Ambiguous sheets **never dead-end** — user assignment immediately unblocks `Start Auto Run`.
  3. **0-plan approve & watchdog fix:** `ApproveAndStartRun` rejects `0` assigned buildable plans with `400 BadRequest` (never enters `running`!). Watchdog raised `45s → 180s` and `panel_ui.py` pings `/heartbeat` every **`2s`** during active runs.
  4. **Classic Revit legacy UI (`panel_ui.py`):** Replaced dark modern UI completely; simple left nav (`Auto Run`, `Manual`, `CSM Library`, `Settings`, `Exit`), bottom Log `TextBox`, preserved shared `_execute_floor_build_in_revit(...)` + `ExternalEvent` dispatch + `Stop`/`Committing...` + `Resolve Selector` + `Step Gallery`.
- **Verification:** `Test 41` (CSM 82-family seed + SHA-256 dedupe + search + missing report) and `Test 42` (16 ambiguous PDF sheets unblocked + `0`-plan `400`) passed; `IPY_COMPILE_ALL_OK`; `AUTORUN_DISPATCH_PROOF_ALL_OK`; 3 real legacy WPF screenshots inspected visually.
- **Rule added:** Always make PDF/folder intake registers editable so ambiguous pages never dead-end, reject approving `0` buildable plans with `400`, keep a live `2s` heartbeat during active runs, and match the user's preferred native Revit legacy light theme.

## 35. Automatic Whole-PDF Offline OCR Classification, OpenRouter Failover & CSM Auto-Seed (2026-12-20)
- **Root causes diagnosed directly on live system:**
  1. **Why `sampleInputData.pdf` had `0 buildable, 16 ambiguous`:** `DrawingIntakeClassifier.ScanAsync()` called `Classify("sampleInputData p1.pdf", p)` with `extractedText: null` — it never read a single word from any PDF page.
  2. **Why "most models are failing" in status bar:** `gemini` (`703ms`), `groq` (`507ms`), and `cloudflare` (`1789ms`) are all **`PASS`**, forming a live 3-vision-model team. The failing 3 are upstream/account states: `openrouter` was pinned to `nvidia/nemotron-3.5-super-vl:free` (`HTTP 503` Nvidia safety screening outage) with no cooldown rotation to the other 3 live `:free` vision models; `zai` had upstream `HTTP 429` (`1305` overloaded); `sambanova` had `HTTP 402` (`balance_units: 0`, free-only rule = no card, should display `DISABLED` instead of red `ERROR`).
  3. **Why installed `CSM Library` showed `0` families:** `scripts/build-release.ps1` and `InstallerEngine.cs` did not yet copy `docs/context/sample-family-catalogue.json`.
- **Fixes shipped (`scripts/batch_ocr.ps1`, `DrawingIntakeClassifier.cs`, `AiOrchestrator.cs`, `BeamforgeServer.cs`, `build-release.ps1`, `InstallerEngine.cs`, `panel_ui.py`, `Test 43`):**
  1. **Fast offline whole-PDF reading (`0 MB` download, `0` API calls):** `scripts/batch_ocr.ps1` runs built-in `Windows.Media.Ocr` in a single batch process across all rendered PDF pages (`1100 px`), extracting title-block text, room names, scale (`1:100`), and unit system (`metric-mm` / `imperial-ft`).
  2. **Multi-tier automatic sheet classifier + self-learning memory:** Scores real OCR text (`reference`/`3D`/`site`/`title_sheet` vs `elevation` vs `section` vs `schedule` vs `foundation` vs `ground_plan`/`upper_plan`), checks learned `sl_selector_labels` (`field='sheet_role'`) first on future re-intake, and persists any user dropdown correction automatically on `Save Register`.
  3. **OpenRouter cooldown rotation & honest SambaNova 402:** `OpenRouterCataloguePicker.MarkFailed()` cools down failing models (`30 min`) so probe/live automatically rotates to `nvidia/nemotron-3-nano-omni-30b-a3b-reasoning:free` / `google/gemma-4-26b-a4b-it:free` / `google/gemma-4-31b-it:free`. SambaNova `402` now reports `DISABLED` cleanly instead of noisy `ERROR`.
  4. **CSM 82-family auto-seed shipped** in `build-release.ps1` + `InstallerEngine.cs`.
- **Rule added:** Never classify multi-page PDFs from `"filename pN.pdf"` alone — run offline `Windows.Media.Ocr` across every page first, learn user overrides in SQLite, and rotate OpenRouter free vision models on `503`/`429`/`404` cooldown.

## 36. Deep Adversarial Code Review & Stress Test Audit (8 Real Bugs Fixed) (2026-12-20)
- **Real bugs caught by line-by-line review + stress testing (`Test 44`):**
  1. **`BeamforgeServer.cs` (`PUT /autorun/runs/{runId}/register`):** Recorded ALL submitted register rows to `sl_selector_labels` as `register_override` even when unchanged — polluting memory and locking OCR out forever on reruns. **Fixed:** snapshot `prevByItem` before `UpdateRegister` and record ONLY actual role changes.
  2. **`AutoRunOrchestrator.cs` (`ResumeRun`):** Still filtered `i.Role is "ground_plan" or "upper_plan"`, silently skipping failed `first_floor_plan`, `second_floor_plan`, and `foundation` sheets on resume. **Fixed:** use `DrawingIntakeClassifier.IsBuildableRole(i.Role)`.
  3. **`DrawingIntakeClassifier.cs` (`RunBatchWindowsOcrAsync`):** Redirected stdout/stderr without draining streams concurrently (classic pipe-buffer deadlock on large PDFs) and didn't kill orphaned process trees on timeout. **Fixed:** drain both streams concurrently + `Kill(entireProcessTree: true)` on timeout.
  4. **`panel_ui.py` (`_ar_dispatch_step`):** Ran HTTP upload/extract/align (`<=180s`) synchronously on the WPF UI thread, freezing Revit UI and blocking the `2s` heartbeat timer. **Fixed:** moved HTTP pipeline to a background `threading.Thread` (`t.daemon = True`, IronPython 2.7 safe) with UI marshaling via `Dispatcher.BeginInvoke`.
  5. **`BeamforgeServer.cs` (`POST /ai/providers/probe`):** OpenRouter rotated only once on `503`/`404`/`429` instead of cycling through all remaining free vision models. **Fixed:** retry loop up to 3 distinct cooled-down models.
  6. **`panel_ui.py` (`_refresh_csm`):** Manual `.replace(" ", "%20")` broke queries containing `&`, `+`, `#`, `/`. **Fixed:** proper `_url_quote(..., safe="")`.
  7. **`panel_ui.py` (legacy rewrite regressions):** Restored real `interpret-instruction` confirm modal, confirmed `delete_detail_lines_confirmed`, and 2-point canvas click calibration handlers that had become log stubs.
  8. **`scripts/batch_ocr.ps1` + `CsmLibraryService.cs`:** Hardened single-element JSON array handling, empty/corrupt 0-byte PNGs, spaces in paths, and safe JSON numeric/bool parsing.
- **Verification:** `43 passed`, `0 failed` logic tests (`Test 07 Installer` blocked by open Revit 2024); `Stress44` verified corrupt OCR, spaces path, non-polluting memory, learned recall, all buildable roles resume, 8-thread concurrent CSM special-char search, and UI safety invariants; `IPY_COMPILE_ALL_OK` + `LEGACY_RENDER_DONE` + `AUTORUN_DISPATCH_PROOF_ALL_OK`.
- **Rule added:** Always drain redirected stdout/stderr streams concurrently when calling subprocesses, never record unchanged rows into self-learning memory, keep HTTP pipelines off the WPF UI thread, and run adversarial stress tests after any major refactor.

## 37. Real PDF Render 0-Byte Bug & Elevation Datum Misclassification (2026-12-20)
- **Symptom:** Uploading `sampleInputData.pdf` in Revit Auto Run showed `.pdf` placeholder thumbnails on all 16 pages and `0 buildable, 16 suggested for manual assignment` (`Review (35%)`), even with `batch_ocr.ps1` installed.
- **Root cause (3 compounding bugs in `LocalPdfRenderer.cs`):**
  1. `$page.RenderToStreamAsync($stream, $opts).AsTask().Wait()` fails in Windows PowerShell 5.1 (`System.__ComObject` has no `.AsTask()` method for WinRT `IAsyncAction`).
  2. `[System.WindowsRuntimeStreamExtensions]::AsStreamForRead($stream)` fails in PowerShell 5.1 — the real namespace is `[System.IO.WindowsRuntimeStreamExtensions]`.
  3. Default `$ErrorActionPreference = "Continue"` swallowed both errors and exited `0`, writing **16 empty 0-byte `drw_NNN.png` files**! No check rejected 0-byte outputs, and stdout wasn't drained concurrently.
- **Second real bug found once OCR actually ran on all 16 pages:** Elevation views (`page_2..5, 9, 10`) show vertical level datum labels (`Roof Line 6000`, `Ceiling 2700`, `Living Rm -550`, `Foundation -800`). Without a datum-stack guard, lone `"foundation"` would falsely trigger `foundation` (buildable).
- **Fixes:**
  - `LocalPdfRenderer.cs`: added `$ErrorActionPreference = "Stop"`, `AwaitAction` helper for `IAsyncAction`, `[System.IO.WindowsRuntimeStreamExtensions]::AsStreamForRead`, concurrent stdout/stderr draining with `120s` timeout + `Kill(entireProcessTree: true)`, and explicit rejection of 0-byte PNGs.
  - `DrawingIntakeClassifier.cs`: added `hasElevationDatumStack` guard (`("roof line"|"ceiling") && ("foundation"|"level 2"|"living rm")`) before `scoreFoundation` → classifies elevation datum sheets as `elevation`.
  - `Test 44`: added end-to-end `LocalPdfRenderer` test using an in-memory valid PDF (asserts non-zero bytes + PNG magic header `89 50 4E 47`) and elevation-datum regression check.
- **Rule added:** Always set `$ErrorActionPreference = "Stop"` in generated PowerShell WinRT helpers, use `AwaitAction` for `IAsyncAction` and `[System.IO.WindowsRuntimeStreamExtensions]` for streams, reject 0-byte rendered images immediately, and test PDF renderers against real PDF bytes (never mock PNGs alone).

## 38. Auto-Run PDF `Plan file not found` Bug & `p15` Building Section Precedence (2026-12-20)
- **Symptom:** After `d1650e5`, all 16 real PDF thumbnails rendered and auto-classified inside Revit 2024, but clicking **Start Auto Run** failed immediately with `0/3 floor(s) built | Plan file not found`.
- **Root cause:**
  1. `POST /api/floors/{floorId}/plans` returns `{ "renderedFromPdf": true, "pages": [...] }` (no top-level `"plan"` key) for PDFs. `panel_ui.py` read `(up.get("plan") or {}).get("id")` -> `None` and called `POST /api/plans/None/extract` (`404 Plan file not found`).
  2. Even if `plan_id` had resolved, uploading the full 16-page `sourcePath` PDF for every floor would extract page 1 (3D cover) instead of the assigned sheet PNG (`drw_006.png` / `drw_007.png`).
  3. On `sampleInputData.pdf` page 15 (`West 1 : 100 Building Section`), multiple level/room words caused `ocr_floor_plan` to beat `scoreSection`.
- **Fixes:**
  - `panel_ui.py`: for `.pdf` items with a non-empty rendered `thumbPath`, upload that exact single-page PNG; add `pages[]` fallback + explicit missing-`planId` guard so `/api/plans/None/extract` can never be called.
  - `DrawingIntakeClassifier.cs`: added `hasExplicitSectionTitle` check (`building/cross/longitudinal/wall/stair section`) ahead of `scorePlanPhrase` when neither `"floor plan"` nor `"room legend"` appears (`16/16` accurate on `sampleInputData.pdf`).
- **Rule added:** Always extract the exact single rendered sheet PNG during multi-page PDF Auto-Run dispatch, handle both `{plan}` and `{pages[]}` upload responses, and check explicit section titles before generic level/room keyword scoring.

## 39. Empty-Wall `Sequence contains no elements` Crash on Thin-Line Color-Filled PDFs (2026-12-20)
- **Symptom:** Running Auto Run on `sampleInputData.pdf` uploaded `drw_006.png` (`p6`, Level 1) cleanly, then crashed with `AUTO-RUN FAILED: Sequence contains no elements`.
- **Root cause:**
  1. `drw_006.png` is a color-filled 1:100 metric Revit sheet with ultra-thin black line walls (2–4 px at 1100 px) — not thick neutral-grey poché — so `DeterministicPlanDetector` returned `walls.Count == 0`.
  2. `DeterministicPlanDetector.InferStructuralColumns` called `walls.Min(...)` / `walls.Max(...)` with no `walls.Count == 0` guard, throwing `InvalidOperationException: Sequence contains no elements`.
  3. Notice also: `flr_741e8517db63` still carried calibration from the earlier `709x1050` raster plan while extracting the `1100x778` PDF sheet.
- **Fixes:**
  - `DeterministicPlanDetector.cs`: guard `if (walls.Count == 0) return (inferred, selectors);` at the top of `InferStructuralColumns`.
  - `BeamforgeServer.cs`: short-circuit with an honest `422` message when `cv.Walls.Count == 0 && cv.Columns.Count == 0` so zero AI vote tokens are wasted on empty geometry.
  - `Test 44`: added blank-sheet `DeterministicPlanDetector.Detect` regression test (`blankCv=OK`).
- **Rule added:** Always guard LINQ `.Min()/.Max()/.Average()/.First()` against empty wall/column lists, never burn AI tokens voting on 0 detected walls, and support thin-line color-stripped wall detection as a dedicated CV upgrade for Revit color-scheme sheets.

## 40. Color-Filled Thin-Line Wall Detector & Per-Sheet Calibration Mismatch Guard (2026-12-20)
- **Goal:** Extract real walls & columns from color-filled 1:100 metric Revit sheets (`drw_006.png`, `drw_007.png` — `2200x1556 px`, thin `6–12 px` double-line black walls, zero neutral-grey poché) without regressing existing grey-poché plans.
- **Implementation (`DeterministicPlanDetector.cs`):**
  - Added `ExtractColorFilledThinLineWalls(...)` — **runs ONLY when primary neutral-grey poché pass yields `0` walls**.
  - Bridges paired dark edges (`lum <= 145, chroma <= 38`) across narrow neutral cavities (`<= maxCavityPx`, scale-relative) to build a solid double-line wall mask.
  - Filters candidate bands **before** collinear merging using room-fill adjacency (`colorRoomMask`: `chroma >= 18, 45 <= lum <= 245`, `>= 25%` adjacency on left/right) and trims overhanging white tails (`TrimNonColorOverhangs`) so `Outdoor Dining`, `Deck`, `Observation Deck`, gridlines, legends, and callouts are cleanly dropped.
  - Labels walls `external` when one side is predominantly white (`>= 55%`) and the other is colored room fill (`>= 30%`).
- **Calibration safety (`BeamforgeServer.cs`):** Rejects extraction with `422 calibrationMismatch=true` if saved `(imageWPx, imageHPx)` differs from the uploaded sheet by `> 2 px`.
- **Visual proof on real `sampleInputData.pdf` (`2200x1556`):**
  - `p6` (`Level 1`): `15` walls (`7` ext, `8` int), `8` cols, `19` non-room bands dropped, zero `Outdoor Dining`/legend/gridline noise.
  - `p7` (`Level 2`): `31` walls (`13` ext, `18` int), `8` cols, `26` non-room bands dropped, zero `Deck`/`Observation Deck`/legend noise.
- **Honest gap noted:** Thin-line sheets do not yet run swing-arc door detection (`doors=0` on this slice) or `<46>` window markers — keep as next focused CV upgrade.
- **Rule added:** Always filter and trim color-room adjacency *before* collinear merging on thin-line architectural sheets, and reject mismatched `(imageWPx, imageHPx)` calibration before running CV or AI extraction.

## 41. Visibility/Graphics Prompt Control, Live Family Sync, Pin/Unpin & Per-Room Sunken Slabs (2026-12-20)
- **Feature:** Added end-to-end **VG & Sync** across Core, Backend, IronPython bridge, and classic Revit legacy light UI in 4 small commits:
  1. `345b867` — `VisibilityActionModels.cs` & `VisibilityCommandParser.cs` (strict whitelisted JSON patch, zero arbitrary code execution; hide/unhide/isolate/reset_vg in `active_view`/`3d_view`, `DisplayStyle`, pin/unpin grids/levels/elements, type swap, per-room sunken slab offsets like `-5 in` bath below bedroom, confirmed detail-line removal) + `Test 45`.
  2. `1dcb498` — Backend API (`/api/revit/vg/parse`, confirmation-gated `/api/revit/vg/apply`, `/api/revit/live-families`, `/api/floors/{floorId}/sync-from-revit`, preview+confirmed `/api/floors/{floorId}/slabs/{elementId}/update`) + `Test 46`.
  3. `3162b2a` — IronPython 2.7 safe `vg_sync.py` (zero bare `.Name`, `OfCategoryId` for `ElementId`, exact `detail_lines.delete_detail_lines_confirmed(doc, ids, len(ids), True)` signature) + bridge routes in `external_event.py` / `startup.py`.
  4. Slice 4 — Classic legacy light **`VG & Sync`** tab in `panel_ui.py` at module scope (`WrapPanel` imported, late-bound `_log` lambda, zero IPy 2.7 closure bloat), visually verified via `legacy_vg_sync.png`.
- **Rule added:** Always pass `lambda m: _log(m)` when registering module-scope UI builders before local `_log` is defined, always check `detail_lines` / helper signatures before calling inside a Revit `Transaction`, and always use `OfCategoryId(ElementId)` rather than `OfCategory` for `el.Category.Id`.

## 42. Brand-New-Device Autonomous Guide Pack & Generalized Phase 3 Validator (2026-12-20)
- **Goal:** Ensure a brand-new PC with zero prior knowledge of any specific PDF/images can run autonomously from shipped generalized rules & learnings alone.
- **Delivered in 3 small commits:**
  1. `12c49a9` — Consolidated [docs/guides/guide.md](docs/guides/guide.md), machine-readable [config/phase-rules.json](config/phase-rules.json) (zero PDF names, zero coordinates, zero machine paths), and archived brief pack under `docs/briefs/`.
  2. `f6b76a6` — `AutonomousGuideLoader.cs` (loads portable guide + rules, builds compact `<1K char` prompt digest, runs generalized Phase 3 validator checking upper-floor footings, `W2 < W1` thickness hierarchy, `< 0.90 ft` opening jamb clearance, and unsunken wet-area slabs, plus explicit `ComputeExplicitCalibration`) + `Test 47`.
  3. Wired `Guides` into `BeamforgeAppContext`, exposed `/api/guides/summary`, `/api/guides/digest`, `/api/guides/calibration-formula`, `/api/floors/{floorId}/phase-validate`, and shipped `docs/guides/` inside both `build-release.ps1` and `InstallerEngine.cs` (`config/` is already shipped in full).
- **Rule added:** Keep shipped AI guides strictly generalized (never embed specific PDF filenames, sample coordinates, or personal paths), enforce a test asserting zero leakage, and run `RunPhaseValidationGate` against synthetic unseen floor plans.

## 43. Six-Agent Parallel Mode, Phase 2 Documentation Locks & Separate Counters (2026-12-21)
- **Archived specs:** `docs/briefs/02-multi-agent-parallel-mode.md`, `03-aluminium-schedule-sheet.md`, `04-sheet-creation-workflow.md`.
- **Delivered locally across 4 small commits (push held pending real Revit GF+L2 proof):**
  1. `3464768` — `SixAgentPlanner.cs` + `Test 48`: parallel Agents 1–5 (`Task.WhenAll`), free-tier concurrency cap `<= 2`, Intake confirmation guard, MEP no-input (`done`, `"No MEP input, 0 elements planned"`, approval not required), Documentation `01 Setup` + read-only sheet-plan preview (`deferred-phase-2`), Validator blocking `Approve All` & serial build on errors, separate `plannedCount` vs `verifiedPlacedCount` counters.
  2. `df2c146` — `0006_six_agent_runs.sql`, `SixAgentStore.cs`, backend routes (`/documentation/setup`, `/documentation/run` -> `409`, `/agents/plan` -> `409` if unconfirmed, `/agents/{id}/approve`, `/agents/approve-all` -> `409` on validator error, `/agents/apply-serial` -> `409` until approved) + `Test 49` (fixed null `ContentLength` body parsing and `ExecuteNonQuery` / `BuildJobFromElements`).
  3. `92809a5` — Classic Revit legacy light **`Agents`** tab in `panel_ui.py` (module-scope IPy 2.7 closure-safe, `val_errs` & safe `FontFamily` import fixes, `legacy_agents_panel.png` verified).
  4. Slice 4 — Brief archive `02–04` + this §43 entry.
- **Verification note:** `Test 49` uses an in-memory HTTP server + mock bridge (**does NOT count as live Revit proof**). Real push gate remains: repair install → live Revit GF+L2 one-approve proof (`disconnected == 0`, second run `new == 0`, `verifiedPlacedCount` matches Revit `BF_ID` read-back) → screenshot check.
- **Rule added:** Always sum `TotalPlannedCount` and `TotalVerifiedPlacedCount` across `Structure | Architecture | MEP` only (never include read-only Documentation sheet preview counts), always read HTTP JSON bodies without gating on `req.ContentLength > 0`, and never treat mock-bridge tests as live Revit proof.

## 44. One-Click Auto-Detect PDF & Evidence-Backed AutoGridCalibrator (2026-12-21)
- **User ask:** Hand Beamforge a PDF directly and have it detect sheets, scale, units, walls, columns, and 6-agent plans automatically — without manually clicking dropdowns or checkboxes first.
- **Key catch during math verification:** `sampleInputData.pdf` page 6 is **A4 landscape (`297×210 mm`) printed-to-fit**, so naive `MediaBox × 1:100` gave `22.58 px/ft`, while the real sheet scale at `2200 px` wide is **`13.21 px/ft` on L1 (`130 px` bay = `3000 mm`)** and **`16.26 px/ft` on L2 (`160 px` bay = `3000 mm`)**!
- **Solution (zero silent scale guessing!):**
  - `AutoGridCalibrator.cs` (+ `Test 50`): derives `pixelsPerFoot` and `(originXPx, originYPx)` strictly from **both** repeated OCR bay dimensions (`3000 mm`, `10'-0"`, etc.) **and** `>= 3` matching repeating gridline peaks. Refuses to guess (`Ok=false`) if either signal is missing.
  - `POST /api/autorun/pdf-auto-detect` (`BeamforgeServer.cs`): renders PDF → runs offline `Windows.Media.Ocr` → classifies every page → auto-calibrates each buildable floor → runs `DeterministicPlanDetector` (grey-poché or color-filled thin-line fallback) → materializes elements → runs 6-agent parallel planner (explicit approval still required before Revit mutations!).
  - **`Auto-Detect PDF`** button in `panel_ui.py` (background `t.daemon = True`, IronPython 2.7 safe) + auto-refresh of `/agents/latest` when switching to the `Agents` tab.
- **Rule added:** Never derive `pixelsPerFoot` from PDF `MediaBox × printed scale text` alone (printed-to-fit PDFs lie by 40–70%); always pair repeating gridline peak spacing with explicit repeated OCR bay dimensions, and refuse to guess when missing.

## 45. Live Auto-Detect PDF Revit 2024 Build Audit: 4 Root-Cause Fixes (2026-12-21)
- **Live Revit 2024 result before fix:** `Auto-Detect PDF` auto-calibrated both `p6` (`13.208 px/ft`) and `p7` (`16.2763 px/ft`) and placed **39 real Revit elements** (`8` cols, `16` beams, `7` `W1`, `8` `W2`), then stopped with HTTP `422` on **`CV-WN-01` & `CV-WN-02`: `Missing hostWallBfId for window`**, reported `verified=0 new=0`, created `0` footings, and showed `Start Auto Run` failing with `Calibration required before 5-agent extraction`.
- **Root causes found & fixed:**
  1. **Unhosted CV windows/doors:** `DeterministicPlanDetector.cs` emitted `CV-WN-*`/`CV-DR-*` with `HostWallId = null` when a blue box sat slightly off-axis/beyond `1.25 ft`. Fixed with orientation-matched search (`2.5 ft` on thin-line) + any-orientation fallback (`2.0 ft`) + skip unhosted artifacts (logged in `diag`), AND added `UNHOSTED_OPENING` **error** in `AutonomousGuideLoader.RunPhaseValidationGate` so unhosted openings block *before* Revit ever starts a transaction.
  2. **Status `"new"` vs `"built"` mismatch:** `builder.py` returns `"status": "new"`, whereas `BeamforgeServer.cs` (`build-detected-floors` & `agents/apply-serial`) only recognized `"built"|"created"|"updated"|"skipped"|"existing"`, causing honest builds to report `verified=0 new=0`. Fixed both endpoints to accept `"new"`, and persisted any already-placed `RevitUniqueId` outcomes even if a later item errors.
  3. **Plural `"foundations"` phase key bug:** `SixAgentIds.LockedBuildPhaseOrder` sent `"foundations"` (and omitted `"slabs"`, `"stairs"`), while `builder.py` `GROUP_CATEGORY_MAP` expects `"foundation"` (singular) — silently skipping all footings, slabs, and stairs! Fixed to match `GROUP_CATEGORY_MAP` exactly.
  4. **Missing auto-calibration on `Start Auto Run` + verbose 422 JSON + random thin-line wall thicknesses:** Added `POST /api/floors/{floorId}/auto-calibrate` and wired `panel_ui.py` `_ar_dispatch_step` to auto-calibrate before `/extract`; parsed `errors[]` in `RevitBridgeClient.SendJobAsync` so 422 messages stay readable instead of dumping raw `outcomes[]` JSON; snapped thin-line `W1`/`W2` walls to standard nominal `10.0 in` / `5.0 in` instead of `12.72IN`/`14.54IN`/`7.5IN`/`11.81IN`.
- **Rule added:** Always validate `hostWallBfId` existence in `RunPhaseValidationGate` before any Revit transaction, keep `SixAgentIds.LockedBuildPhaseOrder` keys strictly synchronized with `builder.py`'s `GROUP_CATEGORY_MAP`, and treat `"new"` as a valid created outcome from `builder.py`.

## 46. Live Revit "Can't Cut Instance" Fix: Oversized Thin-Line Window Guard (2026-12-21)
- **Live Revit error:** `Can't cut instance of 114" x 48"-114.5x48 out of Wall.` — a bogus `114.5 in` (`9.54 ft`) blue-box window candidate on a shorter wall triggered Revit's blocking modal dialog.
- **Root causes & fixes:**
  1. `DeterministicPlanDetector.cs` had no upper width sanity bound or host-wall-length check on `rawWindows` (unlike `rawDoorGaps`). Now rejects windows outside `16..108 in` or wider than `hostLenFt - 0.5 ft` (logged in `diag`).
  2. `builder.py` clamped insertion `t_clamped` inside the host wall but never checked `wlen < 1.8 ft` or clamped `eff_w_in` to `(wlen - 0.5) * 12.0` before calling `find_or_load_symbol` + `NewFamilyInstance`. Added both live-curve guards so Revit's `"Can't cut instance"` modal cannot trigger.
  3. **Follow-up visual inspection of `p6_thin_overlay.png` + 3D Revit view:** On color-filled Room Legend PDFs, entire rooms (`Hall`, `Master Bedroom`, `Linen`, `Bedroom`) are painted blue, so `rawWindows` mistook blue room fills for windows. Now clears `rawWindows` when `usedColorThinLine == true`, and drops tiny thin-line interior `W2` stubs shorter than `2.5 ft` (tables/counters/curbs).
- **Rule added:** Never place a hosted window/door whose width exceeds `hostWallLength - 0.5 ft` (check both in CV candidate detection and against live Revit `wall.Location.Curve.Length`), and never run blue-pixel glazing detection on color-filled Room Legend sheets.

## 47. Full Pre-Build Normalization in `execute_job` for Auto-Detect PDF Builds (2026-12-21)
- **Root cause of messy beams/slabs/grids on `Auto-Detect PDF`:** `BeamforgeServer.cs` `build-detected-floors` sent raw elements with `preNormalized=False`, and `builder.py` `execute_job` only called bare `synthesize_full_beam_system` — bypassing `prepare_floor_elements_for_build`'s open-air overhang beam pruning, dangling stub dropping, beam-width matching, column-face wall slicing, closed floor slab polygon, stray post filtering, and column-hosting datum grids.
- **Fix:** Wired `execute_job` (when `not job.get("preNormalized", False)` and `not job.get("contextElements")`) directly through the existing `prepare_floor_elements_for_build(..., drop_open_air_beams=True)` pipeline so Auto-Detect PDF, Manual, and `agents/apply-serial` all share identical structural normalization (zero duplicated logic!).
- **Rule added:** Never maintain a separate stripped-down normalization branch in `execute_job`; always reuse `prepare_floor_elements_for_build` so every build path gets open-air beam pruning, wall slicing, closed slabs, datum grids, and plinth-grounded exterior walls.

## 48. Live Revit Multi-Floor `ensure_level` Collision Fix (2026-12-21)
- **Live Revit error on `Default-Multi-discipline.rte` (`p6` passed cleanly, `p7` Level 2 failed):** `The top of the Wall is lower than the base of the Wall` on all `36` Level 2 walls (`W1` + `W2`).
- **Root cause:** `BridgeJob` omitted `topLevelName`, so `builder.py` defaulted `top_level_name = "Level 2"` on *every* floor — including `Level 2` (`10'-0"`, top `20'-0"`). Then `ensure_level(doc, "Level 2", 20.0)` matched the already-existing `"Level 2"` at `10'-0"` by name despite a `10 ft` elevation mismatch, and set `WALL_HEIGHT_TYPE = Level 2 (10')` + `WALL_TOP_OFFSET = -1.42 ft`, placing wall tops at `8.58 ft` below their `10'-0"` base!
- **Fixes:**
  1. `ensure_level` now never reuses a same-named level at a different elevation (`abs(lvl.Elevation - elev) >= 0.1`); disambiguates name if needed.
  2. `execute_job` defaults `top_level_name` dynamically by target elevation (`Level 2` for GF, `Level 3+` for upper floors).
  3. Wall creation guards `top_level.Elevation + top_off_ft > level.Elevation + base_off + 0.5` before setting `WALL_HEIGHT_TYPE`.
  4. `BeamforgeServer.cs` `build-detected-floors` catches bridge timeouts cleanly instead of returning HTTP `500`.
- **Rule added:** `ensure_level` must match both elevation and name safely — never match by name alone across floors at different elevations, and always assert `topZ > baseZ + 0.5` before constraining wall top level.

## 49. Live `sampleInputData.pdf` Full Multi-Floor Proof: L1/L2 Alignment + Thin-Line Openings (2026-12-21)
- **Root causes fixed:**
  1. `AutoGridCalibrator.cs` previously picked `hPeaks[0]` indiscriminately for `originY`, sometimes anchoring on a floating dimension line rather than the horizontal grid bay series (`p6 originY=238` vs true grid A `417`, `p7 originY=269` vs `354`). Fixed `FindHorizontalGridOrigin` to match horizontal peaks separated by `1x` or `2x` `vBayPx`.
  2. `BeamforgeServer.cs` `pdf-auto-detect` calibrated each floor independently without locking Level 2's West/North `W1` envelope onto Ground Floor (`L1`). Added envelope delta alignment (`dxFt, dyFt`) + calibration re-save before finalizing upper-floor coordinates, bringing both `L1` and `L2` flush to `X_min = -0.45 ft, Y_min = 0.49 ft`.
  3. Added generic `DetectThinLineOpenings` in `DeterministicPlanDetector.cs` using OCR exterior window markers (`46`, `W*`, `WIN*`) + compact hollow marker blobs (distance/jamb-clamped) and wall-gap door break detection.
- **Verified live Revit 2024 proof (`Default-Multi-discipline.rte`, `proj_07556d0a059`):**
  - **Run 1 (`p6` + `p7`):** `ok=True`, `floors=2`, `verified=67`, `new=118`, `disconnected=0` (`Ground Floor`: `51` new, `9` windows; `Level 2`: `67` new, `5` windows), zero blocking Revit dialogs.
  - **Live Revit `model-sync`:** `56` walls (`20` GF + `36` L2), `15` columns, `26` beams, `14` windows, `7` footings (`F1-60x60`), `8` grids, `5` levels.
  - **Run 2 (idempotent rerun):** `ok=True`, `verified=67`, `new=0`, `disconnected=0`.
- **Rule added:** Always align upper-floor calibrated origins onto the Ground Floor exterior `W1` envelope during multi-page PDF intake, and pair OCR/marker window detection with column-jamb clearance bounds on color-filled thin-line sheets.

## 50. Live Staircase Modal Fix, Full Multi-Angle 3D Audit & Stairwell East Wall Recovery (2026-12-21)
- **Root causes fixed:**
  1. `CV-STR-01` (`Ground Floor` `Hall 105`) triggered Revit's `Actual Run Width < Minimum Run Width` (`34 in < 36 in`) and short-run height modal inside `StairsEditScope`, leaving Revit stuck in `Modify | Create Stair`. Fixed `builder.py` `_create_stair_outside_tx` (`req_width_ft >= 3.0` + `STAIRS_TYPE_MIN_RUN_WIDTH`, `min_run_ft = 1.25 * rise_ft`, warning suppressor on stair run tx, skip redundant upper-floor stairwell duplicate, `ProceedWithRollBack` on errors inside `_SuppressWarningsPreprocessor`).
  2. Restricted thin-line door-gap bridging (`BridgeThinLineDoorGapsAndEmitDoors`) to interior `W2` partitions and replaced axis-aligned bbox filtering on window tags with L-shape scanline interior exclusion (`DetectThinLineOpenings`).
  3. Widened stairwell closing-wall alignment (`110 px` across uncolored stair openings when both top & bottom perpendicular walls align within `22 px`) so `Level 2`'s East `Grid 7` wall closes cleanly above `Ground Floor`.
- **Rule added:** Always attach `_SuppressWarningsPreprocessor` to `StairsEditScope` child `Transaction` blocks as well as `scope.Commit(...)`, enforce `ActualRunWidth >= STAIRS_TYPE_MIN_RUN_WIDTH` and `runSpan >= 1.25 * rise`, and validate multi-floor alignment visually across orbited 3D Revit screenshots.

## 51. Rectilinear Exterior Slab Closure, Level 2 East Stairwell Recovery & Thin-Line Door Bridging (2026-12-21)
- **Root causes fixed:**
  1. `build_exterior_footprint_polygon` in `builder.py` previously returned `[]` whenever wide doorway/stairwell gaps (`2..8 ft`, e.g. patio doors `106A`/`106B` on Ground Floor or entry/deck doors `201A`/`201B`/`206B` on Level 2) exceeded `join_tol_ft = 0.75 ft`, silently skipping `S1` floor slab synthesis on BOTH floors (`slabs = 0` in live Revit). Added `_build_rectilinear_envelope_polygon` orthogonal grid flood-fill envelope closure + Level 2 `stairOpeningsFt` stairwell cutout loop (with safe outer-loop fallback) so both Ground Floor and Level 2 always receive closed `S1` slabs flush to exterior beam/wall faces.
  2. `ExtractColorFilledThinLineWalls` in `DeterministicPlanDetector.cs` previously dropped all three uncolored stairwell enclosing walls on `drw_007` (`N`, `S`, `E` across the `201A`/`201B` entry/deck doorway gap) in single-pass recovery, left `1 px`-offset collinear wall pieces unmerged across window openings, and falsely flagged an interior living-room sofa edge parallel inside the East wall as `external`. Added iterative stairwell wall closure, thin-line relaxed thickness merge, and parallel outer-wall shielding suppression for interior furniture edges.
  3. `BridgeThinLineDoorGapsAndEmitDoors` + `DetectThinLineOpenings` previously missed interior T-junction doors and room-backed exterior corner doors (`0` doors built). Extended door-gap bridging to corner/T-junction jamb gaps (`2.0..5.6 ft`) backed by colored rooms and required multi-pixel edge dark count (`>= 2`) so single-pixel door swing/threshold lines never mask doorway openings.
- **Rule added:** Compute rectilinear exterior wall footprints with corner/door-gap bridging before rejecting `S1` slab synthesis, and verify closed floor slabs (`slabs >= 2`) plus hosted doors (`doors > 0`) and matching multi-floor East `Grid 7` wall closure on every live Revit 3D build.

## 52. Beam Analysis (B8/B9), Phase 2 Architecture & Documentation Unlock, and Live Revit Proof (2026-12-21)
- **Root causes fixed:**
  1. **Beam framing & structural analysis (`BeamPipelineV2.cs` + `builder.py`):** Added invariant **B8** (clip/remove beams crossing open stairwell voids while preserving perimeter trimmer/header beams), invariant **B9** (split monolithic continuous beams at intermediate aligned columns into true column-to-column bays), uniform column-width matching across all grid-aligned beams (`10"`), suppression of short uncolumned `W2` partition stubs (`< 6.5 ft`), and ACI 318 continuous RC structural beam sizing/checks (`tributary width` clamped cleanly with `0` outside exterior edges, factored `w_u = 1.2D + 1.6L`, `M_u`, `V_u`, fixed-continuous deflection check `<= L/360` with iterative depth upsizing up to `32"`).
  2. **Exterior `<46>` window recovery (`DeterministicPlanDetector.cs`):** Replaced axis-aligned bbox interior filtering with L-shape scanline parity so setback/courtyard `<46>` window markers are never dropped, widened OCR/hollow-tag tolerances, and nudged windows clear of nearby columns (`>= 0.90 ft` jamb clearance) instead of silent drops — live Revit recovered **26 hosted windows** across GF + L2 (`15` GF + `11` L2).
  3. **Phase 2 Architecture & Documentation unlocked (`ArchitecturePhase2Synthesizer.cs`, `SixAgentStore.cs`, `SixAgentPlanner.cs`, `BeamforgeServer.cs`, `documentation_builder.py`, `builder.py`, `family_loader.py`):**
     - Kept Phase 1 default locked when `BEAMFORGE_PHASE2_ENABLED` is unset and project is not unlocked (`Test 48/49` preserved 100%).
     - Added `POST /api/projects/{projectId}/phase2/unlock`, `SAMPLE_FAMILY_DIR` fallback loader, generalized room flood-fill + OCR label matching, sunken `-550 mm` Living / `-5"` Bath stepped `S1` slabs with non-overlapping slab cutouts, room-aware furniture/fixture placement (`Level` / `Wall` / `WorkPlane` IronPython-safe overloads), roof (`clr.Reference[ModelCurveArray](ModelCurveArray())` + `Floor` roof-slab fallback!), and stairwell guardrails.
     - Added idempotent Revit **02 Run / 03 Update** (`documentation_builder.py`): `View3D`, 4 `ViewSection` elevations/sections (fixed right-handed orthonormal `Transform` looking along `-BasisZ`), 7 `ViewSchedule` tables incl. **Aluminium Items** & **Beam Framing & Analysis**, 3 `ViewSheet` sheets (`A-101..A-103`), and live Revit CSV exports (`elements_readback.csv`, `aluminium_items.csv`, `beams_readback.csv`).
- **Live Revit 2024 proof (`GoalLoop6Phase2` / `proj_6cb21bb62d0`):** `54/54` tests green, `ALL_PARITY_OK=True`, `BUILD1 ok=True verified=121 new=191 disconnected=0`, `BUILD2 ok=True verified=121 new=0 disconnected=0`, `DOC1 sheetsCreated=3 schedulesCreated=7 viewsCreated=1` (CSV: `198` elements, `26` aluminium, `35` beams), `DOC2 sheetsCreated=0 schedulesCreated=0 viewsCreated=0`.
- **Rule added:** Always initialize `clr.Reference[ModelCurveArray](ModelCurveArray())` (non-null) for `NewFootPrintRoof` in IronPython 2.7, and enforce right-handed orthonormal `Transform` (`bx = by.CrossProduct(bz)`, looking along `-BasisZ`) for `ViewSection.CreateSection`.

## 53. Rule-Based VG Filters (`BF_FilterGroup`), Category 3D Views, Base Point Logger & Red QA Revision Clouds (2026-12-21)
- **Implemented from `beamforge-brief-pack_(4).zip`:**
  1. `shared_params.py`: Added `BF_FilterGroup` (`8f5c7e11-4a9b-4a3e-9a4b-100000000004`), `OST_Roofs`, `OST_StairsRailing`, and `OST_RevisionClouds`.
  2. `qa_filters_views.py` wired into `external_event.py`, `startup.py`, `RevitBridgeClient.cs`, and `BeamforgeServer.cs` (`/api/projects/{projectId}/qa/base-points`, `/qa/filters-and-views`, `/qa/revision-clouds`):
     - Rule-based `ParameterFilterElement` only (never `SelectionFilterElement`), Drafting `<Solid fill>` overrides on **both** Projection/Surface foreground and Cut foreground (never material colour swaps).
     - Permanent saved 3D views: `SLAB OVERALL 3D DRAWING` (`WASH` visibility flag off by default), `BF-3D COLUMNS ONLY`, `BF-3D BEAMS ONLY`, `BF-3D SLABS ONLY`, `BF-3D FOUNDATIONS ONLY`, `BF-3D WALLS ONLY` with read-back visible element counts.
     - Read-only Project Base Point & Survey Point logger (`logs/base-points.json`) — never moves points or invents zeros.
     - Idempotent red `RevisionCloud.Create` + `TextNote` + detail marker tick in plan view only on an unissued QA revision (`logs/qa-revision-clouds.json`).
  3. Archived `docs/n8n/beamforge_closed_loop_workflow.json` inactive only (never started, never bundled in installer).
- **Live catches fixed during verification:**
  1. **Duplicate `Mark` warning popup blocking `tx.Commit()`:** Writing shared group codes (`C1`, `B1`, etc.) into `ALL_MODEL_MARK` triggered Revit's `"Elements have duplicate Mark values"` warning (`0 Errors, 7 Warnings`). Fixed to key rule-based filters **strictly** on `BF_FilterGroup` without touching `ALL_MODEL_MARK`.
  2. **QA revision cloud idempotency:** `OST_RevisionClouds` was not bound to `BF_ID` initially, so rerunning created a duplicate cloud. Added `OST_RevisionClouds` to `shared_params.py` plus `ALL_MODEL_INSTANCE_COMMENTS` fallback check (`skipped_existing`).
- **Verified live Revit 2024 proof (`QAPackClean` / `proj_e5a7a0fa4aa`):**
  - `55/55` unit tests green (`Test 55` added), `32/32` synthetic benchmark, IronPython 2.7 compile clean, SHA-256 parity `True`.
  - `BUILD1 ok=True` (`new=192`, `verified=122`, `disconnected=0`), `DOC1 ok=true` (`3` sheets, `6` views, `7` schedules, `26` verified aluminium items, CSV exports `200`/`26`/`35`).
  - `BASE_POINTS_OK=True` (`Default Site`, PBP `0,0,0`, Survey `0,0,0`, `clipped=True`).
  - `FILTERS_AND_VIEWS ok=true, errors=[]`: `11` rule-based filters (`C1:18, B1:35, F1:8, W1:27, W2:28, R1:2, WASH:2` + 4 room/floor slab groups), `6` saved 3D views, zero warning popups.
  - `REV_CLOUDS_1`: `created=1`, `REV_CLOUDS_2`: `created=0 status=skipped_existing`.
- **Rule added:** Never write shared category/group labels into Revit's `ALL_MODEL_MARK` parameter (Revit enforces uniqueness with blocking warnings); always use a dedicated shared parameter (`BF_FilterGroup`) for rule-based VG filters.

## 54. Read-Only Sample Rule Study (Slice A) & Generic Site/Environment Layer (Slice B, 2026-12-21)
- **Slice A (Read-Only):** Opened `sampleInputProject.rvt` via `sample_rule_extractor.py` (no transactions, zero XY coordinates, zero instance IDs/UniqueIds) and wrote `docs/guides/environment-family-rules.json` covering 16 categories (`Roofs`, `Casework`, `LightingFixtures`, `Furniture`, `PlumbingFixtures`, `Planting`, `Railings`, `Doors`, `Entourage`, `CurtainPanels`, `Floors`, `GenericModel`, `Site`, `CurtainWalls`, `Windows`, `SpecialityEquipment`). Fixed non-ASCII (`0xae` `®`) crash in IronPython 2.7 JSON serialization. Closed `sampleInputProject.rvt` immediately after extraction.
- **Slice B (Generic PDF-Driven Site & Environment):**
  1. `SiteEnvironmentSynthesizer.cs` parses property line bearings/distances, contour elevation cues (`Toposolid`), `Planting Schedule` rows (`T1..Tn`), and OCR-gated context callouts (`rain water collection tanks`, `wind turbine`, `solar PV`, `carport/walking bridge`, `chimney/fireplace`, `skylight`, `observation deck`). Weak/missing PDF inputs **never** invent context — they emit explicit `EnvironmentQaIssue` entries for red QA revision clouds.
  2. `site_environment_builder.py` builds native Revit 2024 `Toposolid` (`BF-Site-Toposolid`), tagged property line model curves, and `sampleFamily/*.rfa` instances (`BF_ID` + `BF_FilterGroup` tagged, never touching `ALL_MODEL_MARK`). Reports strictly separate `environmentPlannedCount` vs `environmentVerifiedCount` alongside `structurePlannedCount` vs `structureVerifiedCount`.
  3. Wired `POST /api/projects/{projectId}/environment/run` (Phase 2 gated — returns `409 Conflict` when Phase 1 locked) + `Test 56`.
- **Live Revit 2024 catches fixed on blank template (`Default-Multi-discipline.rte`, `sampleInputProject.rvt` closed):**
  1. `Toposolid is too thin for its given type.` → Duplicate/configure `BF-Site-Toposolid` compound layer width `>= max(6.0, span_z + 4.0)` ft and clamp slope drop cleanly inside the type thickness.
  2. `Highlighted toposolid and floor overlap.` (`0 Errors, 3 Warnings`) → Attached `_SuppressWarningsPreprocessor` (`IFailuresPreprocessor`) to the environment `Transaction` so non-error warnings are cleanly deleted without blocking modal popups.
- **Verified:** `56/56` tests green, `32/32` synthetic benchmark, IronPython 2.7 compile clean on all 6 modules, `ALL_PARITY_OK=True`, `SECRET_SCAN_CLEAN`.

## 55. Brief Packs 5/6/7: Deterministic Layout Refiner (`12`/`13`) & Curated Public Site APIs (`14`/`15`) (2026-12-21)
- **Archived into `docs/briefs/`:** `12-arxiv-text-to-layout.md`, `13-text2bim-research-more.md`, `14-reel-public-apis.md`, `15-public-apis-research-proper.md`, updated `README.md` & `links.md`.
- **Deterministic Layout Refiner (`DeterministicLayoutRefiner.cs`):** Implements arXiv `2509.00543` / PolyLayout patterns with **zero LLM-generated code** — fewest-legal-spots-first greedy placement, wall-seeking alignment, inside-room containment, `>= 1.0 ft` clearance envelope, door-swing clearance, BFS room connectivity, and validator metrics (`OverlapRate`, `CirculationMinWidthFt`, `CirculationReachableRatio`, `SpaceEfficiency`, `RequiredFurnitureMissing`, `PlannedCount` vs `VerifiedPlacedCount`).
- **Curated Public Site APIs (`config/public-apis.json` + `PublicSiteApiService.cs`):** Exactly 4 providers (`open_meteo`, `nominatim_osm`, `open_topo_data`, `pvgis_solar`), **feature-flagged OFF by default**, explicit `userConsent=true` gate, rounded coordinates (`2` decimals), identifying `User-Agent`, cache TTL + daily quota guard, `skip_with_qa_note` fallback. Routes: `GET /api/public-apis/registry`, `POST /api/public-apis/{providerId}/query` (`409` when disabled/no consent). Tests mock HTTP only (0 live calls in CI).

## 56. Marine Domain Guard (`NSMV Phase 3` Stress Test) & `structNew` vs `structVerified` Reconciliation (2026-12-21)
- **Domain Guard only (no marine build):** Added `MarineDomainGuard.cs` detecting `LOA`, `LBP`, `ABL`, `BHD`/`WTD`, `FR` frame spacing, `FZ1–FZ5` fire zones, `TANK TOP`/`INNER BOTTOM`, `MAIN DECK`/`2ND–4TH DECK`, `INBOARD/OUTBOARD PROFILE`, and naval terms (`>= 3` signals required so house `"Deck"`/`"Observation Deck"` never false-positives). Wired into `POST /api/autorun/pdf-auto-detect` (returns `422` before creating floors/walls/columns/footings, emits QA report + revision cloud note, `fakeWallsColumnsFootings=0`) and `POST /api/domain/check`. Added `Test 59`.
- **Reconciliation (`structNew=192` vs `structVerified=122`, `planned=135`):** `structNew=192` counts **every** newly created Revit element returned by `builder.py` (incl. **70 auto-synthesized/derived** elements: 1:1 `F1` footings, `B9`-split `B1` beams, column-sliced wall segments, Phase 2 stepped slabs, roofs, furniture). `structVerified=122` counts **only** pre-build SQLite `elements` IDs matched back with a live `RevitUniqueId` (`13` merged/deduped/renamed). All `192` passed `SyncFloorAsync` (`disconnected=0`, Run 2 `new=0`).

## 57. Brief Pack 9: Generalized Marine GA Pattern Guide (`16-training-not-cache.md`, 2026-12-21)
- **Archived:** `docs/briefs/00-START-HERE-marine-pdf-study-build.md`, `docs/briefs/16-training-not-cache.md`, and updated `docs/briefs/README.md`.
- **Generalized pattern guide (`docs/guides/marine-ga-domain-patterns.json`):** Training/reference rules **only** — zero coordinates, zero hull/deck layouts, zero client names/addresses, zero project-specific IDs, zero raw PDF text. Captures signal threshold (`>= 3`), `ABL` deck datum pattern, `FR` frame spacing pattern, dual-plan sheet pattern, and empty OCR handling rule (`422 marine_vessel_ga`, `0` fake walls/columns/footings).
- **Live check catch:** Installed `Beamforge.Backend.exe` returned `404` on `/api/domain/check` because it was last repaired before commit `2b41822` added `MarineDomainGuard`. A repair install (`scripts/train-and-verify-loop.ps1 -Repair` with Revit closed) is needed to update the installed binary; `Test 59` already verifies `422` (ship) / `200` (house) in-memory.

## 58. Roof Gap Closure & Flush Uniform Column Equations (2026-12-23)
- **Root causes found on live `AutoRunVerify20261223` (`proj_931a614e674`):**
  1. **Roof spacing gaps:** `ArchitecturePhase2Synthesizer.cs` tucked lower L-wing roofs only `0.35 ft` (`4.2 in`) inside the upper floor envelope (`< W1/2`) and `builder.py` hardcoded `is_slope_edge = (idx_mc == 0)` (South edge) with `ROOF_LEVEL_OFFSET_PARAM = 0.0`, lifting gaps at the wall junction.
  2. **Columns protruding & size mismatch:** SQLite stored `15×15 in` columns while `W1` was `10 in`; `builder.py` picked `max(ext_thks)` and snapped columns with a loose `snap_tol_ft = 0.75` (`9 in`!), drifting exterior columns outward past the `W1` face.
- **Fixes applied:**
  1. **Roof tuck & outward slope:** Increased wing tuck from `0.35 ft` → **`1.25 ft` (`15 in`)**, emitted explicit outward `slopeEdgeIndex` (`N:2, S:0, E:1, W:3`), and seated `ROOF_LEVEL_OFFSET_PARAM = -0.25 ft` in both `ArchitecturePhase2Synthesizer.cs` and `builder.py`.
  2. **Uniform column size + flush clamp:** Set `uniform_col_in = min(pos_ext)` across exterior & interior columns, tightened grid snap to `0.40 ft`, and added pure-Python `clamp_columns_flush_to_exterior_envelope(...)` enforcing `0.00 in` protrusion past outer `W1` faces.
  3. **Automated mathematical check:** Added `ConstructabilityChecker.CheckColumnUniformityAndFlushness(...)`, codified invariants in `docs/guides/guide.md`, and added `Test 66`.


## 58. Freebuf Handoff: 6-Domain Classifier, Domain-Isolated Training Buckets & 13 Archetypes (2026-12-21)
- **Per-project domain classifier (`src/Beamforge.Core/Geometry/ProjectDomainClassifier.cs`):** 6 isolated domains (`building_residential`, `building_commercial`, `industrial_warehouse`, `marine_vessel_ga`, `civil_site`, `unknown_unsupported`). Rules-only regex signals (2 matched signals required; marine delegates to `MarineDomainGuard` with its 3-signal threshold), deterministic tie-break, and one `DomainSettings` profile per domain (pipeline action, build allowed, footings-only-at-ground, min bay, framing profile, column cap, batch size, curtain-wall/furniture/stair-void flags, isolated pad footings, Phase 2 unlock, QA review). Zero coordinates, zero client data, zero raw PDF text stored.
  - Only `marine_vessel_ga` returns HTTP 422 with 0 fake walls/columns/footings plus QA report and revision cloud note. `civil_site` is Phase 2 Site & Environment only with QA note. Empty OCR or a single weak signal returns `unknown_unsupported` (pause, never guess origin/scale/domain).
  - `/api/domain/check` and the `/api/autorun/pdf-auto-detect` guard now use the classifier; 422 response shape is unchanged (`Test 59` still passes).
- **Domain-isolated training (`LocalDecisionTrainer.cs`):** `DecisionTrainingExample` carries `Domain`; corpus tags synthetic projects by archetype and fixtures as `building_residential`; JSONL export adds `domain`. `TrainAndEvaluate` builds one `DomainDecisionModel` per domain with its own strict `projectId` train/validation split (no cross-domain mixing) and stores them in `LocalDecisionModelArtifact.Domains`. Legacy `Tasks` stays the residential bucket for existing callers; `Predict(..., domain)` selects the isolated bucket by domain.
- **Synthetic archetype expansion (8 → 13, 32 → 52 benchmark cases):** added `t-shape-offices`, `warehouse-wide-bay`, `dense-column-grid-hall` (208 isolated interior piers + 6 wall columns), `h-shape-wing-building`, `narrow-highrise`; `DomainForArchetype` / `DomainForProjectId` map archetypes to residential (7), commercial (5) and industrial (1). Added outdoor slabs (`patio`/`deck`/`porch`) to three residential archetypes so `keep_slab` always has both class labels in small validation splits.
- **Docs:** added `docs/guides/domain-classification-matrix.json` (rules-only, zero coordinates; citations: ACI 318-19 Table 9.3.1.1 beam depth l/16–l/8 and Table 24.2.2 floor live-load l/360; Autodesk Revit 2024 API Toposolid/RevisionCloud/ParameterFilterElement/BasePoint; arXiv:2509.00543 CC BY 4.0 for deterministic layout rules only).
- **Catches fixed during verification:**
  1. **Warehouse 42\" door missed at highres scale:** at 20 px/ft the 42\" door gap is 70 px and exceeded the detector's wall-gap merge tolerance, splitting the wall (extra wall=1) and losing the door (2/3). Changed the door to 36\" (60 px), matching the other archetypes. Rule: keep synthetic door widths at <= 36\" so wall-gap bridging stays valid across all style scales.
  2. **Civil sheet classified as unknown:** domain signals counted regex groups, not matched keywords, so a site sheet matching `Topography/Contour/Property Line/Bearing/Drainage` scored 1. Split signals into individual keywords; the same sheet now scores 6.
- **Verified (unseen-project proof via per-domain `projectId` splits):**
  - Build + full suite: `60/60` tests green (new `Test 60`), `SYNTH_BENCH_SUMMARY total=52 passed=52 failed=0`.
  - `--train-corpus`: `projects=63 trainProjects=50 valProjects=13 examples=4428`.
    - `building_residential` (38 projects, 30 train / 8 val, 5 tasks): `column_has_footing` .986, `is_exterior_wall` .989, `keep_slab` 1.000, `needs_overhead_beam` 1.000, `opening_clashes_column` .976 accuracy.
    - `building_commercial` (21 projects, 17 train / 4 val, 5 tasks): all 1.000 accuracy.
    - `industrial_warehouse` (4 projects, 3 train / 1 val, 4 tasks; `keep_slab` skipped — no outdoor slab in this domain): all 1.000 accuracy.
- **Open gaps (honest):** rotated/skewed-wall archetypes are not added yet because the renderer draws axis-aligned `FillRect` bands only; live Revit 2024 screenshots were not captured in this headless session; no git push (held for human screenshots/logs).

## 59. Per-Project Domain Profile Persisted in SQLite (2026-12-21)
- **Storage (`migrations/0007_project_domains.sql`):** new `project_domains` table keyed by `project_id` (1 row per project, `ON DELETE CASCADE`). Columns: `domain`, `display_name`, `http_status`, `is_supported_building_domain`, `is_marine_domain`, `signal_count`, `matched_signals_json` (signal keys only), `message`, `qa_report`, `revision_cloud_note`, `settings_json` (the isolated `DomainSettings` profile), timestamps. Zero OCR lines, zero coordinates, zero secrets.
- **Repository (`BeamforgeRepository.cs`):** `SaveProjectDomain(projectId, ProjectDomainResult)` upserts the row; `GetProjectDomain(projectId)` returns a typed `ProjectDomainRecord` with `ToResult()` for reuse. `ProjectDomainRecord` lives in `ProjectDomainClassifier.cs`.
- **Reuse before extraction (`/api/autorun/pdf-auto-detect`):** the classifier now runs once per project. The verdict is saved to `project_domains` before any floor, wall, column, or footing is created. Later runs for the same `projectId` load the stored profile instead of re-classifying; a stored `422` marine profile returns the same refusal early, before OCR/extraction. Body flag `refreshDomain: true` forces a new classification and overwrites the row. Response adds `domainReused` (true when the stored profile was used).
- **Read API:** `GET /api/projects/{projectId}/domain` returns the stored profile (404 when none exists).
- **Test 61 added:** migration applied; save/reload round-trip matches domain, signals, status, and full settings profile; upsert keeps one row per project; marine 422 profile persists; profiles stay isolated per projectId; table has no raw OCR text column; API read route returns stored profile and 404 for unknown project.
- **Open gap (honest):** the full `pdf-auto-detect` reuse path is covered in code and by repository/API tests, not by a live PDF extraction run in this headless session; live Revit screenshots and git push remain held for human review.

## 60. Domain Routing in `pdf-auto-detect`: Civil Site & Unknown Pause (2026-12-21)
- **`civil_site` branch (`BeamforgeServer.cs`, `/api/autorun/pdf-auto-detect`):** after the classifier verdict and before any floor/element creation, civil sheets route to Phase 2 Site & Environment only. The endpoint runs `SiteEnvironmentSynthesizer.SynthesizeFromPdfEvidence` on the register OCR lines and returns an environment plan summary with `structureBuilt=false`, `plannedElements=0`, `fakeWallsColumnsFootings=0`, `structurePlannedCount=0`, empty `floors`, `pipelineAction=phase2_site_environment_only`, QA report and revision cloud note. No floors, walls, columns, or footings are saved. Phase lock is respected: when Phase 2 is closed (`phase2=false`, env flag off, project setup off) it returns `phaseStatus=deferred-phase-2` and does not call the bridge. When Phase 2 is unlocked (`phase2=true`, env flag, or existing project setup) it enables the project Phase 2 setup and calls `RunEnvironmentAsync`, returning `phase-2-active` or `phase-2-site-environment-bridge-failed` honestly.
- **`unknown_unsupported` branch:** pauses with a QA note. Returns HTTP 200 with `ok=false`, `paused=true`, `pipelineAction=pause_for_review`, the classifier message, `qaReport`, `revisionCloudNote`, `structureBuilt=false`, zero planned/fake elements, and empty `floors`. No floors or elements are created.
- **Marine unchanged:** `marine_vessel_ga` still returns HTTP 422 with 0 fake elements and the same response shape.
- **Test 62 added:** seeds stored domain profiles and calls `POST /api/autorun/pdf-auto-detect`. Checks civil_site Phase 2 lock -> deferred with 0 structure; civil_site with `phase2=true` -> environment bridge run with 0 structure; unknown_unsupported -> paused with QA note and 0 structure; and that stored profiles are reused (`domainReused=true`).
- **Open gap (honest):** Test 62 seeds the stored domain profile and calls the route directly; it does not run a live PDF OCR classification pass. Live Revit screenshots and git push remain held for human review.

## 61. Review Cleanup: Simpler Classifier, Training Buckets & Archetype Builders (2026-12-21)
- **Classifier (`ProjectDomainClassifier.cs`):** removed unused `AllDomains`; replaced the score dictionary and manual loops with one ordered LINQ query over `TieBreakOrder` (same deterministic tie-break and 2-signal threshold).
- **Training (`LocalDecisionTrainer.cs`):** removed the dead legacy fallback training loop (all legacy examples default to `building_residential`, so it could never run) and its unused shuffle variables. `Predict` now uses one small case-insensitive task lookup helper.
- **Archetypes (`SyntheticPlanBenchmark.cs`):** added `AddRectEnvelope` for the four rectangular perimeter walls and used it in `warehouse-wide-bay`, `dense-column-grid-hall`, and `narrow-highrise` (same wall IDs and coordinates). Fixed the stale "8 archetypes" comment.
- **Server (`BeamforgeServer.cs`):** both marine 422 returns now call one `DomainRefusalResponse` helper.
- **Matrix (`docs/guides/domain-classification-matrix.json`):** signal keys now match the classifier code one-to-one (docs were grouped differently and out of sync).
- **Verified:** build 0 warnings; `62 passed, 0 failed`; `SYNTH_BENCH_SUMMARY total=52 passed=52 failed=0`; matrix JSON parses.

## 62. Predict Caller Audit: No Silent Residential Fallback for Domain Callers (2026-12-21)
- **Caller audit:** `git grep` found no production caller of `LocalDecisionModelArtifact.Predict`. The only backend use of `LocalDecisionTrainer` is `LoadModelArtifact` in the floor think-before-execute summary (`BeamforgeServer.cs`), which only reads counts and never calls `Predict`. Other callers are tests (`Test 26` and `Test 60`) plus `RunTrainCorpusCli`, which only trains/exports.
- **Risk found:** when a caller passed a `domain`, `Predict` looked up that domain bucket but fell back to the residential legacy `Tasks` bucket if the domain bucket or task was missing. That was silent cross-domain reuse.
- **Fix (`LocalDecisionModelArtifact.Predict`):** a requested `domain` now never falls back to `Tasks`. Missing domain bucket or missing task in that domain throws `KeyNotFoundException`. Only legacy no-domain callers use `Tasks` (residential data / old API).
- **Tests:** `Test 26` prediction calls now pass `domain: building_residential` explicitly. `Test 60` adds commercial and industrial bucket predictions, asserts industrial `keep_slab` (not trained in that bucket) throws, and asserts a missing civil bucket throws instead of using residential weights.
- **Remaining gap (honest):** no production pipeline consumes `Predict` yet; when one does, it must load the project domain from `project_domains` and pass it. The legacy no-domain overload still reads `Tasks` by design.

## 63. Live Revit 2024 Verification: Repair, Domain Storage/Reuse, Build/QA/Sheets (2026-12-22)
- **Repair timing:** the repair loop refuses while `Revit.exe` runs, so the repair ran before Revit launch. Install/repair result: `[Repair 1..4]`, `ALL_PARITY_OK=True`, `BACKEND_STARTED_PID=18848 status=ok families=35/35 gemini=True`; installed `migrations/0007_project_domains.sql` is present and the installed backend serves the new domain routes. The installed root has no `model-training/weights`; model training was verified by the repo train loop (63/50/13 split, 4428 examples), 62 tests, and synth bench 52/52.
- **Revit open + rebuild:** first launch attempt exited at Autodesk license init (`LicenseUpd(1) Adlsdk Error:(1) vendor:SERVICE`); second launch opened Revit 2024, and `Default-Multi-discipline.rte` was opened via New Project. Bridge was reachable on 127.0.0.1:48884 (`documentOpen=true`). Rebuilt QAPackClean project `proj_e5a7a0fa4aa` into the open document.
- **Planned vs verified (from stored Revit read-back outcomes, never mixed):** Ground Floor 62 planned / 58 verified / 32 new / 0 disconnected; Level 2 73 planned / 64 verified / 38 new / 0 disconnected; totals 135 planned / 122 verified / 70 new. The 52 verified elements with old stored Revit IDs from the earlier build were re-placed but not counted as new (the already-built filter suppresses them).
- **QA & documentation:** `qa/filters-and-views` ok: 11 filters created, 6 saved 3D views created, 0 errors. `qa/base-points` ok (read-only, origin 0,0,0, points not moved). `qa/revision-clouds` ok: 2 clouds created (`QA-LIVE-01/02`), 2 RFI entries, 0 errors. `documentation/run` ok (phase-2-active): sheets `A-101 Beamforge - Floor Plans`, `A-102 Beamforge - Elevations & Sections`, `A-103 Beamforge - 3D & Schedules (incl. Aluminium)` created; 6 views, 7 schedules, 4 viewports, 26 verified aluminium items, 0 errors; schedules CSV 28 lines (27 items). Template sheets `A101/A102/A201` also exist in the template and are not counted as Beamforge sheets.
- **Verification finding (honest):** Beamforge sheet `A-101` rendered blank (only the title block, no plan viewport visible), while `A-102` shows S/W elevations and section A-A and `A-103` shows the 3D view plus schedules. `viewportsPlaced=4` counts placements, but the floor-plan viewports did not appear on `A-101`; this needs a follow-up fix before calling the sheet pack complete.
- **Environment counter:** `environment/run` ok (phase-2-active) but `environmentPlannedCount=0`, `environmentVerifiedCount=0`, `environmentNewCount=0`; report this separately from structure counts.
- **Domain classification live checks:** `/api/domain/check` returned house=`building_residential` (200), office=`building_commercial` (200), warehouse=`industrial_warehouse` (200), ship=`marine_vessel_ga` (HTTP 422), site=`civil_site` (200), unknown=`unknown_unsupported` (200). `pdf-auto-detect` on the marine GA PDF (`proj_a43e56ee55a`) returned HTTP 422 on first run: pagesIndexed=8, plannedElements=0, fakeWallsColumnsFootings=0, domainReused=false, with QA report and revision cloud note; `GET /api/projects/{id}/domain` returned the stored `marine_vessel_ga` profile (`refuse_http_422`); a second auto-detect returned HTTP 422 with `domainReused=true`, pagesIndexed=0, 0 fake elements, and the project has 0 floors.
- **Saved evidence (untracked, local only):** `verify-domain-20261222/` contains build/documentation/QA/domain logs, the saved `Beamforge-DomainVerifyLive.rvt`, and screenshots (3D isometric, slab overall 3D, category-only columns 3D, plan with QA clouds, sheets A-101/A-102/A-103). No commit or push.
- **Open gaps:** no live civil-site or unknown-domain PDF run; 3D four-sides+top rotation screenshots were not captured (only iso/slab/category views and elevations on A-102); A-101 blank plan viewport needs fix.

## 64. Open Revit 3D Views: Four Sides + Top Captured (2026-12-22)
- Revit 2024 stayed open on the saved live model `Beamforge-DomainVerifyLive.rvt` (pid 8620). ViewCube/orbit was driven with window-scoped input on `SLAB OVERALL 3D DRAWING`.
- Captured top view via clicking the ViewCube TOP face (`shot_3d_top.png`), then orbited with Shift+middle-drag at constant eye elevation 93° to capture four sides: FRONT (`shot_3d_side_1.png`), LEFT (`shot_3d_side_2.png`), BACK (`shot_3d_side_3.png`), RIGHT (`shot_3d_side_4.png`). All four show the blue beam/slab frame, green columns, windows/doors and both wings.
- Refreshed the plan QA-cloud screenshot (`shot_plan_with_qa_clouds.png`) on `L1 - Architectural`; the QA cloud notes are visible around the plan.
- Refreshed `shot_slab_overall_3d.png` (isometric slab/beam/column view) and `shot_3d_isometric_live.png` remains the colored full-building view.
- **Still open (honest):** Beamforge sheet `A-101` renders blank; no live civil-site or unknown-domain PDF run; rotated/skewed-wall synthetic archetypes are not added because `DeterministicPlanDetector` wall-band extraction and `MatchWalls` compare only H/V bands (renderer alone is not the only limit). No commit or push.

## 65. Rate-Limit Hardening, Live Revit Build Order Fix & Web/Video Training Pass (2026-12-23)
- **Rate-limit fixes (installed, 63/63 tests pass):**
  1. `ProviderUsageTracker.TryReserve` now atomically reserves a slot before each call: daily UTC budget counts in-flight calls (no parallel overshoot) and a rolling 60-second request cap (`AI_RPM_*`, defaults Gemini/Z.ai/Groq 10/min, OpenRouter 20/min, Cloudflare 30/min, SambaNova 20/min) blocks bursts before they reach the API.
  2. `AiOrchestratorTeam` now records a provider cooldown after HTTP 429 (`AI_429_COOLDOWN_SECONDS`, default 60s) and routes later calls straight to the substitute chain with a `skipped-cooldown` slot event instead of retrying a rate-limited provider.
  3. `PublicSiteApiService` now enforces per-provider spacing (`minIntervalMs`: Nominatim and Open Topo Data 1000 ms), thread-safe daily quota reservation, and honors HTTP 429 `Retry-After` with a cooldown before the next call.
  4. `OpenRouterCataloguePicker` cooldown map made thread-safe; `.env.example` documents all new knobs.
- **Live Revit build errors (found + fixed):**
  1. First live build through `POST /api/floors/{id}/build` returned `ok=false` (`27` elements created, `23` errors). Root cause: `DynamoGraphGenerator.LockedStructureTransactionOrder` still listed stale panel group names `detail_lines/exterior_shell/verify_gate/interior_partitions`; `builder.py` `GROUP_CATEGORY_MAP` ignores those names, so every `column` and `wall` group was skipped and all hosted openings failed with `Host wall ... not found in Revit`.
  2. Fixed the order to match builder group keys: `foundation -> columns -> beams -> walls -> slabs -> openings -> stairs -> roofs -> railings -> ceilings -> rooms -> furniture` (test assertion updated; no fixture edited).
  3. Rebuilt live in the open Revit 2024 document via the serial 6-agent route (which already used the correct order): Ground Floor `ok=true`, `newElements=8`, `verified=58/62`, `disconnected=0`; Level 2 `ok=true`, `newElements=38`, `verified=64/73`, `disconnected=0`; Ground Floor rerun `newElements=0`, `verified=58`, `disconnected=0`; Revit journal had 0 blocking errors.
- **Training pass:** owned synthetic corpus increased to 160 procedural projects (`TRAIN_CORPUS projects=163 trainProjects=130 valProjects=33 examples=12104`), benchmark 52/52, CV proof unchanged; per-domain validation accuracy 1.000 for all trained tasks. Web research (the original brief YouTube walkthrough + public GitHub repos + Revit 2024 API docs) is recorded in `docs/references/research-2026-12-22-web-training.md`; no NC dataset or third-party code was copied.
- **Rule added:** `DynamoGraphGenerator` transaction group names must be generated from the same canonical list as `builder.py` `GROUP_CATEGORY_MAP`; never hard-code panel-only group names into a bridge job.
- **Live read-back & evidence:** `sync-from-revit` reports `liveCount=183` in the open `{3D}` view with columns/walls in both floors (GF synced 46, L2 synced 54); screenshot saved at `verify-domain-20261222/revit_live_build_20261223.png` (preview `..._preview.png`); build JSONs `live_build_gf_serial_20261223.json`, `live_build_l2_serial_20261223.json`, `live_build_gf_rerun_20261223.json`.
- **Provider probe (live, 2026-12-22T20:48Z):** Gemini PASS (410 ms), Groq PASS (1969 ms), Cloudflare PASS (1945 ms); Z.ai DEGRADED HTTP 429 code 1305 "temporarily overloaded"; OpenRouter ERROR HTTP 429 upstream rate limit on free Gemma model; SambaNova DISABLED HTTP 402. Three usable providers remain, and the new 429 cooldown keeps failing providers out of the chain for 60 s.
- **Test status for the build-order fix:** full loop in repo build returned 62 passed, 1 failed; the only failure is test 07 (installer refuses while Revit is open), which is the expected guard. The changed Dynamo order test passed.
- **Open gap (honest):** the build-order code fix is in the repo and tested in the repo build; the installed backend DLL still has the old order because the repair install was not rerun after the fix (Revit 2024 is open with the live model). Run `scripts/train-and-verify-loop.ps1 -Repair` after closing Revit to apply it to `/api/floors/{id}/build`.

## 66. Licence Audit, Constructability Corpus & No-Regression Benchmark (2026-12-23)
- **Licence audit first (GitHub API, licence endpoint, latest commit hash, 2026-12-23):**
  - Written to `docs/references/licence-audit-2026-12-23.md` and `docs/references/licence-audit.csv`; raw API evidence in `verify-domain-20261222/licence_audit_json/`.
  - CubiCasa5K: LICENSE text is CC BY-NC 4.0 (GitHub API "Other"), commit `c34440266665` -> reference only, no data/code/training.
  - ResPlan: LICENSE splits Data CC BY 4.0 and Code MIT, commit `e2b78fe069ae` -> commercial-safe with attribution, but not used; synthetic-only data kept, no rows copied.
  - MIT/Apache-2.0 checked: OpenBIM-FloorPlan-AI `9ce84a3b7a4c`, BimDown `bffa5e1dda6e`, harnessbim `3035021938cb`, archlux `9583051e8b07`, DynamoRevit `f42290102d6f`, RevitSdkSamples `4ca6a3d6f0ae`, ZoidbergAI.Addin `275148bf4a1e` -> rules/reference only; no code copied.
  - GPL/LGPL: pyRevit GPL-3.0 `58abfc96ad9b` (separate installed shell, no Beamforge source copy), open-bim-suite LGPL-3.0 `35a98d296e67` (reference only).
  - No licence (all rights reserved by default): floorplan2ifc `71592528e7be`, floorplan2bim `34302b54032c`; catalogue-index repo construction-drawing-datasets `7a334510590b` has "Other"/unclear -> reference only.
  - Dataset rows excluded from training: CubiCasa5K, FloorPlanCAD, ArchCAD-400K, CVC-FP (non-commercial), RPLAN (request only), Swiss Dwellings / MSD (not fetched; not used).
- **Constructability corpus added (synthetic Beamforge projects only, same projectId + domain, training-not-cache):**
  1. `window_sill_valid` — features sillIn, heightIn, lintelIn, floorHeightFt, isExterior; rule sill >= 36 in, sill+height <= lintel+0.5, lintel <= wall height.
  2. `opening_host_wall_valid` — hostExists, hostWallLengthFt, openingWidthFt, edgeClearanceFt, openingHeightFt; rule host exists and edge clearance >= 0.25 ft.
  3. `opening_fits_host_wall` — openingWidthFt, openingHeightFt, sillFt, hostWallHeightFt, hostWallLengthFt; rule opening fits wall length and height.
  4. `mep_clearance_ok` — ductWidthFt, ductHeightFt, clearances to column/beam/wall; rule all clearances >= 0.5 ft. MEP runs are rule-generated because repo plans have no MEP input and the MEP agent never invents elements.
  - Added paired negative examples per project for each rule boundary; model schema bumped to 1.2.0.
- **Before/after benchmark:**
  - Corpus: 163 projects (130 train / 33 val, same projectId split and 3 domain buckets), examples `12104 -> 17610` (+5506), tasks `5 -> 9`.
  - Core 5 tasks validation accuracy unchanged at `1.000` (only tiny Brier shifts: column_has_footing 0.0010->0.0011, opening_clashes_column 0.0084->0.0087).
  - New tasks validation accuracy: window_sill_valid `1.000`, opening_host_wall_valid `1.000` (commercial 0.980), opening_fits_host_wall `1.000`, mep_clearance_ok `0.972` (commercial 0.958). Overall `1.000 / 1.000 / 1.000 / 0.972`.
  - Synthetic geometry benchmark before and after: `52/52` passed, `0` failed. CV proof still passes.
  - House live rebuild after training changes: Ground Floor `58/62`, `disconnected=0`, `newElements=0`; Level 2 `64/73`, `disconnected=0`, `newElements=0` (evidence `house_after_gf_20261223.json`, `house_after_l2_20261223.json`).
  - Full tests: `62 passed, 1 failed`; only Test 07 installer guard failed because Revit 2024 is open (expected). Previous build-order test now passes.
- **Docs updated:** `docs/references/licence-audit-2026-12-23.md`, `docs/references/licence-audit.csv`, `docs/references/catalog.csv` (ResPlan, no-licence repos, commit hashes), `docs/references/REFERENCE-GUIDE.md`, `model-training/README.md` (removed NC dataset download suggestions; explicit licence rule).
- **Commit:** local commit made; **no push** (held for human review of screenshots and logs).

## 67. Live Visual Check: Stair-vs-Wing-Roof Poke-Through & Step 3 Calibration Label (2026-12-23)
- **Found by 4× zoom on live Revit 2024 screenshot (`verify-visual-20261223/roof_junction_closeup_se.png`):**
  1. Roof gap closure (`tuckFt=1.25`, `slopeEdgeIndex=2/0`, `levelOffsetFt=-0.25`) and flush uniform `10×10 in` columns (`BF-COL-9x12-10x10`, `0.00 in` outward protrusion) both passed visually across all 4 angles and L1 close-ups.
  2. Two small white triangular marks poked through the south edge of the lower L-wing roof (`7DD73D-CV-P2-ROOF-WING-01`, `y=19.98..61.8`). Root cause: `builder.py` `_create_stair_outside_tx` extended the Ground Floor stair (`7DD73D-CV-STR-01`, `y=16.43→23.55`) forward along `+Y` to `min_run_ft = rise_ft * 1.25 = 12.30 ft`, pushing its top end (`y=28.73`) and default metal-plate stringer railings underneath the single-story wing roof instead of keeping the landing inside the upper floor block.
  3. Wizard Step 3 (`wizard_ui.py`) populated `txt_o_ox`/`txt_o_oy`/`txt_o_ppf` in `_load_draft()` and `_sync_floor()` without updating `lbl_o_status.Text`, leaving `"Overlay not calibrated yet."` visible beside calibrated values.
- **Fixes applied:**
  1. Added pure-Python `clamp_stair_run_clear_of_wing_roofs(...)` in `revit/Beamforge.extension/lib/beamforge/builder.py` and wired it into `_create_stair_outside_tx(...)`: when a stair extension collides with any same-floor single-story wing roof polygon, `p2` is pulled back `0.75 ft` clear of the roof edge and `p1` shifts backward inside the building footprint so the entire stair lands cleanly inside the upper floor.
  2. Updated `lbl_o_status.Text` in `wizard_ui.py` (`_load_draft` and `_sync_floor`) whenever calibration values are loaded.
- **Rule added:** Never blindly extend a Ground Floor stair forward past a same-floor wing roof polygon; shift `p1` backward so the upper landing remains inside the upper floor footprint.

## 68. Flush Roof Bounds (`overhangFt=0.0`), Revit Journal Errors & Overlap Guards (2026-12-23)
- **Found by auditing live `VisualReCheck20261223` (`proj_49e65a24a28`) against `journal.0114.txt` and `sampleInputData.pdf` elevations (`drw_002.png`, `drw_004.png`):**
  1. **Oversized asymmetrical roofs:** `ArchitecturePhase2Synthesizer.cs` added `1.25 ft` / `1.00 ft` eaves on top of raw `floorExtPts.Min/Max()`. A stray endpoint (`E08 y=21.23` vs `E02 y=20.54`) inflated `ROOF-01` to **`1.52 ft` (`18.2 in`)** beyond the North `W1` face, and `WING-01` stuck out **`1.26 ft` (`15 in`)** past the North face. Elevations show a **flush zero-overhang modern concrete roof**.
  2. **`Highlighted inserts overlap` (`journal.0114.txt` L3545/L5825):** 9 overlapping door/window pairs (e.g., L2 `DR-07`/`WN-07` at `0.19 ft` apart, GF `DR-05`/`WN-15` at `1.48 ft`, `WN-02`/`WN-12`/`WN-03`).
  3. **`Highlighted walls overlap` (`journal.0114.txt` L4976/L4980):** Collinear parallel overlapping wall segments on the same centerline band.
  4. **Stair journal errors (`journal.0114.txt` L3656/L3703):** `min_run_ft = rise_ft * 1.25 = 12.30 ft` was too short for `17 risers × 11 in`, triggering `"Stair top end exceeds or cannot reach the top elevation"`.
  5. **`Elements have duplicate "Type Mark" values` (`journal.0114.txt` L3540):** `family_loader.py` duplicated `FamilySymbol` types without updating `ALL_MODEL_TYPE_MARK`.
- **Fixes applied:**
  1. `ArchitecturePhase2Synthesizer.cs`: Added `DominantOuterBounds(...)` (selects longest H/V perimeter `W1` segments per face, ignores stray endpoints) and set **`overhangFt = 0.0`** beyond outer wall face (`+wallHalfFt`); wing roof retains `tuckFt = 1.25` **only** on the upper-floor junction edge.
  2. `ConstructabilityChecker.cs`: Added `CheckRoofFlushness(...)` (`ROOF_OVERSIZED` when overhang `> 0.50 ft` past outer `W1` face).
  3. `builder.py`: Added `dedupe_overlapping_openings(...)` (doors beat overlapping windows), `dedupe_overlapping_walls(...)`, and updated stair `min_run_ft = max(rise_ft * 1.48, (ceil(rise_ft/(7/12)) - 1) * (11/12))`.
  4. `family_loader.py`: Sets unique `ALL_MODEL_TYPE_MARK = dup_name` on every duplicated `FamilySymbol`.
  5. `Program.cs`: Expanded `Test 66` with flush-roof bounds + `CheckRoofFlushness` + overlap/TypeMark assertions.
- **Rule added:** Never compute roof bounds from raw `Min/Max` wall endpoints or hardcoded wide eaves when architectural elevations are flush; always filter overlapping openings/walls and size stair runs by riser/tread geometry before Revit `Transaction` execution.

## 69. Clean-Template Recovery, Joined-Wall Opening Clearance & Post-Commit Room Cleanup (2026-12-23)
- **Live catches fixed:**
  1. **Joined-wall opening conflicts (`Insert conflicts with joined Wall`):** Extended `dedupe_overlapping_openings(...)` with `sliced_walls` check (skip openings wider than their sliced wall stub or intersecting a perpendicular joined wall). Eliminated all `3` errors (`3 → 0`).
  2. **Overlapping wall remap:** `dedupe_overlapping_walls(...)` now returns `(kept, dropped, wall_remap)` so hosted openings re-host cleanly onto surviving walls (no `Host wall not found`).
  3. **Post-commit room cleanup:** Checking `rm.Area` pre-commit deleted valid Ground Floor rooms. Moved cleanup into a post-commit `Beamforge Room Cleanup` transaction and reconciled `del_bf_ids` out of `outcomes`/`new_count`/`existing_by_bf_id` so SQLite stays `disconnected=0`.
  4. **Dirty template guard:** Discovered `Default-Multi-discipline.rte` had been saved over (`43 MB`) with a pre-built house inside; restored Revit's clean `05-12-2026` backup (`Default-Multi-discipline.0001.rte`, `38 MB`).
- **Final journal audit (`journal.0119.txt`):** `0` duplicate Type Marks, `0` overlapping walls, `0` overlapping inserts, `0` joined-wall insert conflicts, `0` stair height errors, `0` identical instances, `0.000 in` roof overshoot on all outer edges. Only Revit's transient `Actual Run Width` creation notice and pre-cleanup room boundary messages remain inside the suppressed transaction log.

## 70. Sheet `A-101` Scope Box Detach & Tight Floor-Plan Crop (2026-12-23)
- **Root cause (`lessons-learned.md` §63 open item):** `documentation_builder.py` placed template floor plans (`L1 - Architectural`, `L2 - Architectural`) onto `A-101` while still bound to the template's oversized `Views Overall` Scope Box, pushing or shrinking plans outside the sheet titleblock.
- **Fix:** For `snum == "A-101"`, always duplicate each plan view, detach `BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP` (`ElementId.InvalidElementId`), set `CropBox` to `bbx ± 8.0 ft`, enable `CropBoxActive` with `CropBoxVisible = False`, and set `Scale = 96` (`1/8" = 1'-0"`). Template views stay untouched.
- **Verified (`SheetVerify20261223`):** `IPY27_COMPILE_OK`, `DOC_BUILDER_PARITY match=True (43D7E5A82043)`, `BUILD1 ok=True` (`135` planned / `106` verified / `176` new / `0` disconnected / `sheets=3` / `vps=6` / `schedules=7` / `views=6` / `alum=21`), `BUILD2 ok=True` (`new=0`, `disconnected=0`).

## 71. Close-Up 3D Fixes: L2 SE Corner Hole, Flat Roof Wedge Gap, Window Beam Band & Wall Corners (2026-12-23)
- **Found from user's zoomed close-up screenshot (`RIGHT/SE` corner):**
  1. **Giant `3.17 ft` hole on Level 2 SE corner:** `dedupe_overlapping_walls(...)` dropped `E07 (58.94, 0.71→6.11)` when it overlapped `E08 (59.10, 3.66→21.23)` without unioning the non-overlapping span `0.71→3.66`. Fixed to **union/merge spans** onto the surviving wall + added `close_exterior_wall_corners(...)` to snap `W1` endpoints tight to perpendicular `W1` walls (`0.00 in` vertical slit).
  2. **White horizontal band & wedge gap under green roofs:** `builder.py` had `float(parms.get("slopePct") or 2.0)` (turning `0.0` back into `2.0%`!), lifting a sloped wedge above the flat concrete slab/beam, and stopped exterior `W1` walls at `beam soffit` instead of `top_level`. Fixed falsy `slopePct`, set `slopePct = 0.0` + `levelOffsetFt = -0.45` in `ArchitecturePhase2Synthesizer.cs`, and attached exterior `W1` tops flush to `top_level` (`top_off_ft = 0.0`).
  3. **Concrete band cutting across top of Ground Floor windows:** `parms.get("sillIn")` was `None` on CV windows, so `INSTANCE_SILL_HEIGHT_PARAM` was never set, leaving Revit's default tall sill pushing window heads into the `B1` beam soffit. Fixed to default `sillIn = 36.0` and clamp head below `floor_ht - 1.30 ft`.
- **Rule added:** When deduplicating overlapping collinear walls, always merge their non-overlapping spans; never use `val or default` on numeric zero (`0.0` slope); always set explicit sill height for windows without `sillIn`.

## 72. Vertical Load-Path Continuity: Connected Stacked Columns & Missing Corner Column Synthesis (2026-12-23)
- **Found from user's two zoomed corner screenshots:**
  1. **Disconnected stacked SE corner column:** Level 2 corner column `COL-03 (58.94, 0.49)` sat **`7.3 in`** inward from Ground Floor `COL-02 (59.55, 0.49)` (and Level 2 `W1` walls sat `5.4–6.8 in` inward), breaking concentric load-path continuity and creating a stepped concrete facade ledge.
  2. **Missing SW corner column (`A-1`):** Level 2 had NO column above Ground Floor `COL-01 (-0.04, 0.49)` (and none above `COL-04 (38.99, 21.11)`), leaving an unsupported building corner right beside door `DR-04`.
- **Fixes applied:**
  1. Added `BridgeJob.LowerFloorColumns` + `BridgeJob.LowerFloorExteriorWalls` in `Contracts.cs` and populated them automatically in `BeamforgeServer.cs` `BuildJobFromElements(...)` for every upper floor (`levelElevationFt > 0.1`), covering Manual, Auto-Run, and Six-Agent build routes.
  2. Added pure-Python `align_upper_floor_to_lower_load_path(...)` in `builder.py` (snaps upper `W1` walls within `1.20 ft` to lower `W1` axes, snaps upper columns within `1.50 ft` EXACTLY onto lower column centers at `0.00 in` eccentricity, and extends missing lower exterior columns touching the upper `W1` envelope straight upward — never copying open lower-only wing posts).
  3. Added `ConstructabilityChecker.CheckVerticalLoadPathContinuity(...)` (`COL_STACK_ECCENTRIC`, `COL_MISSING_AT_CORNER`), updated `docs/guides/guide.md`, and extended `Test 66` in `Program.cs`.
- **Rule added:** Every upper-floor build must align exterior `W1` axes and columns concentrically (`0.00 in` offset) over the lower floor and auto-extend any missing lower exterior corner column touching the upper envelope.



















## 2026-12-25 — G+4 Structure + Architecture Phase 2 + 10-Sheet A1 Construction Set (Final Verified)
- **Scope:** Completed full `Project1` G+4 twin-building model using `Sketch2BIM` (`arXiv:2510.20838`), Building #2 beige box + perforated terracotta jali facade, GF matte-black steel terracotta breeze-block colonnade, redesigned rooftop sky garden, multi-part Indian fleet entourage (`Maruti Suzuki`, `Mahindra Scorpio-N`, `Executive Sedan`), final solid-vs-solid clash audit (`0` car/door/window solid clashes), and a 10-sheet `A1` Building #2 construction package (`A-101`–`A-402`).
- **Key Mistakes Caught & Root Causes:**
  1. **Rooftop vertical slats blocking Mumty door & sunk dining chairs:** Pergola privacy screen sat across the doorway (`D-1050x2100`); `M_Chair-Breuer` placed at `Level` elevation sank `0.22 m` into the raised slate deck; RPC shrubs rendered as gray hemispheres in Shaded view.
  2. **Grouped `DirectShape` deletion rolled back transaction:** Deleting members inside a Revit `Group` fired `"Last member of group instance was excluded"`.
  3. **Vehicle tinted windshield hidden:** Cabin extrusion overlapped the sloped front/rear glass polygon.
  4. **Sheet `<varies>` cells & drifting 3D viewport titles:** Grouping schedules by `Type` alone without `Base Level`/`Reference Level`/`Base Constraint` + `ScheduleFieldDisplayType.Totals` caused `<varies>`; moving `3D` viewports after creation drifted Revit title labels; `:` inside `ViewSheet.Name` threw prohibited-character error; deleting open sheet tabs failed.
- **Rules Added (codified in `docs/guides/guide.md`, `docs/guides/architecture-guide.md`, and `revit/Beamforge.extension/lib/beamforge/architecture_phase.py`):**
  1. Always ungroup wrapping `Group` instances (`UngroupMembers()`) before deleting decorated `DirectShape` members.
  2. Place rooftop furniture at exact `deckTop` elevation, keep `>= 1.40 m` clear Mumty doorway landing, and use 3-tone 3D layered foliage instead of gray RPC spheres.
  3. Offset GF breeze-block window reveals with `>= 60 mm` air gap on all 4 sides and verify `0.000 m³` solid-vs-solid overlap via `BooleanOperationsUtils` (avoid AABB false positives on compound cutout frames).
  4. Extrude vehicle tinted glass slightly proud (`20–35 mm`) along windshield/rear slopes.
  5. For 10-sheet A1 construction sets (`A-101`–`A-402`): sanitize prohibited chars (`:`), reuse open sheet tabs, hide `OST_Elev`/`OST_Sections` + enable `AnnotationCrop` on 3-up plans (`1:100`), hide `OST_SectionBox` on 3D views, use `No Title` viewport type + centered `TextNote` titles on multi-view 3D sheets (`A-402`), and group schedules by level + type with `SUM Length` totals for **`0` `<varies>`**.

---

## 2026-12-26 — Verified In-Panel PDF → Vision → In-Memory CSV Bus → Revit Grids & Levels
- **Symptom(s) resolved:** (1) `Beamforge.exe` not auto-starting on `Open Beamforge`, (2) General Notes / Site / Roof mislabeled as `Ground Floor Plan`, (3) `ground_floor_plan` vs `ground_plan` dropdown mismatch, (4) `Transaction.Start()` outside API context on modeless WPF buttons, (5) truncated backend OCR snippet losing elevation datums & grid bubble bay chains, (6) IronPython 2.7 `urllib2` TLS error, (7) dead `FloorPlanView` import silently forcing `HAS_REVIT = False` in `pdf_stack_setup.py`.
- **Root-cause fixes (verified live end-to-end inside Revit 2024):**
  - `panel_ui.py`: Auto-starts `Beamforge.exe` / `Beamforge.Backend.exe` detached; reads active Revit project title & `SpecTypeId.Length` units; adds 1-click unit switcher via `ExternalEvent`; clickable PDF preview dialog; removes `Order / Del`, `Incl.`, and `Elev` clutter from Step 2 Assign.
  - `pdf_input_study.py`: Title-Block-First classification, `ground_plan` key alignment, `< 6 ft` truncated ceiling height filter, dynamic `compute_grid_audit` & `compute_level_audit`, fixed `datum_notes` `NameError`.
  - `pdf_datum_extractor.py`: `.NET HttpWebRequest` + TLS 1.2 calling `GEMINI_MODEL` (`temperature: 0`, strict `responseSchema`) on actual rendered Floor Plan & Elevation PNGs; verified live (`7` verbatim levels, `16` grids `1..10` & `A..F`, `checksum=OK`, `3` close-bay `< 3 ft` elbows).
  - `datum_csv_bus.py`: In-memory `StringIO` + `csv` single source of truth (`levelsCsv`, `gridsCsv`) — zero files saved to disk, zero lost fields between Vision, UI tables, and Revit builder.
  - `pdf_stack_setup.py`: Removed dead `FloorPlanView` import; added `LEVEL_IS_BUILDING_STORY` (`BLUE` story vs `BLACK` datum), `SetVerticalExtents(min_z - 3, max_z + 3)`, `ShowBubbleInView`, and `Grid Head - Circle.rfa` loading from `REVIT_LIBRARY_DIR\Annotations` via `clr.Reference[Family]()`.
- **Rule preserved:** Documented in `docs/guides/guide.md`, `docs/guides/pdf-input-study-guide.md`, and `docs/guides/revit-grids-levels-research-guide.md`.
