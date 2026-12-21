# Beamforge — Freebuf Handoff & Multi-Project Training Prompt

> **Purpose:** Shareable, self-contained handoff document and paste-ready prompt for **Freebuf** covering per-project domain classification, heavy multi-project data training (training rules, **not** cache), web-research hygiene, how Beamforge works end-to-end, how to open Revit 2024, and how to capture screenshots and verify builds.
>
> **Current Repo Baseline:** `origin/main` at **`c2df3f2`** · **`59/59` automated tests** · **`32/32` synthetic benchmark** · **`ALL_PARITY_OK=True`**.

---

## 1. Paste-Ready Prompt for Freebuf

```text
You are taking over data training, domain classification, and large-scale accuracy improvement for Beamforge (Revit 2024 + pyRevit + .NET 8 backend).

STRICT RULES (NO EXCEPTIONS):
1. TRAINING, NOT CACHE: Learn abstract, generalizable rules (signal patterns, host/material/elevation rules, scale-relative CV tolerances, failure modes, validator metrics). NEVER store exact XY coordinates, element positions, copied layouts, client names/addresses, project-specific IDs, or raw private PDF text as reusable truth.
2. PER-PROJECT DOMAIN ISOLATION: Every project MUST be classified into its own domain/setting profile before extraction or training (e.g., `building_residential`, `building_commercial`, `industrial_warehouse`, `marine_vessel_ga`, `civil_site`, `unknown_unsupported`). Never mix thresholds, rules, or training splits across incompatible domains.
3. STRICT ML HYGIENE: Split train/validation strictly by `projectId` (never random row splits). Every promoted rule or model weight MUST pass evaluation on an UNSEEN different project, be versioned, and support rollback.
4. HONEST DOMAIN GUARD: If a PDF is outside Beamforge's supported building domain (e.g., a ship/marine GA with LOA/LBP/ABL/BHD/FR frames/FZ1-FZ5/Tank Top/Main Deck/Inboard Profile), fail cleanly with HTTP 422, emit a QA report + revision cloud note, and build 0 fake walls, columns, or footings.
5. NO ARBITRARY AI CODE: Never generate or execute LLM-written Revit Python code. Free-text instructions map to strict typed JSON parameter patches only.
6. SECURITY & SECRETS: Never print, commit, or share `.env*`, API keys, bridge tokens, `*.pfx`, `*.db`, blobs, `dist/`, or personal absolute paths. Use repo-relative paths and `%LOCALAPPDATA%` only.
7. PHASE LOCK & COUNTERS: Keep Phase 1 (Structure) locked by default unless Phase 2 is explicitly unlocked. Never mix `plannedCount`, `verifiedPlacedCount`, `derived/synthesized`, `newCount`, `documentation`, or `environment` counters.

YOUR MISSION:
1. Search the web for official, permissively licensed standards/datasets/docs per project domain (check licenses before reuse; reject APILayer upsells, crypto/movie/sports APIs, and anything requiring bundled paid keys).
2. Expand the per-domain classification matrix and synthetic archetype generator so Beamforge handles massive, diverse, multi-floor, multi-wing, and irregular real-world projects accurately from scratch (zero cache).
3. Test every change against unseen projects + the existing 59-test suite + 32-case synthetic benchmark + live Revit 2024 verification with screenshots.
4. Log every mismatch and root cause in `lessons-learned.md` (never edit `tests/fixtures/*.expected.json` to force a pass).
5. Hold git pushes until human screenshots/logs pass, then push in small, secret-scanned commits.
```

---

## 2. Per-Project Classification & Isolated Settings Architecture

Each project in Beamforge must carry its own **domain classification profile** so a villa, a high-rise, a warehouse, and a ship GA are never analyzed with the same rules:

| Domain Key | Typical Signals | Default Pipeline Action | Key Parameters / Rules |
|---|---|---|---|
| `building_residential` | `Level 1/2`, `Bedroom`, `Kitchen`, `Bath`, `Foundation`, `3000 mm` / `10–14 ft` bays | **Build (Phase 1 → Phase 2)** | `W1/W2/C1/B1/S1/F1`, footings only at ground (`elev <= 0.1 ft`), uniform columns, B8/B9 beam rules |
| `building_commercial` | `Core`, `Lobby`, `Corridor`, `Grid A..N`, `Curtain Wall`, `MEP Shaft`, `Fire Exit` | **Build (large-project mode)** | Higher grid/column limits, multi-core stair voids, curtain wall panels, batch transaction chunking |
| `industrial_warehouse` | `Clear Span`, `Portal Frame`, `Steel Truss`, `Loading Dock`, `Grade Slab` | **Plan + validate (steel profile)** | Wide bays (`>= 25 ft`), steel framing defaults, isolated pad footings, no residential furniture rules |
| `marine_vessel_ga` | `>= 3` signals: `LOA`, `LBP`, `ABL`, `BHD`/`WTD`, `FR` frames, `FZ1–FZ5`, `TANK TOP`, `MAIN DECK`, `INBOARD PROFILE` | **Refuse cleanly (`HTTP 422`)** | `MarineDomainGuard`: `0` fake walls/columns/footings, QA report + red revision cloud note |
| `civil_site` | `Topography`, `Contour`, `Property Line`, `Bearing`, `Planting Schedule`, `Drainage` | **Phase 2 Site & Environment only** | `Toposolid` (`BF-Site-Toposolid`), bearing chain, `RPC Tree`, QA note if contours/bearings are weak |
| `unknown_unsupported` | Empty OCR (`0` chars), ambiguous scale, mixed conflicting sheets | **Pause for review (`QA cloud`)** | Never guess origin/scale/domain; flag sheet in Drawing Register + ask user confirmation |

### Isolation Rules
- Store **calibration** (`originPx`, `pixelsPerFoot`, `rotationDeg`), **domain profile**, **Phase 2 unlock flag**, **parameter defaults**, and **build runs** per `projectId` / `floorId` in SQLite (`%LOCALAPPDATA%\Beamforge\beamforge.db`).
- Keep **separate training buckets** per domain so residential room proportions never contaminate commercial core spacing, and marine `ABL`/`FR` rules never contaminate building `Foundation`/`Level 1` rules.
- Never load a previous project's geometry or cache as a shortcut when rebuilding a new PDF from scratch.

---

## 3. Heavy Web Research & Data Training Playbook

### A. Where to Research (Permissive / Official Sources Only)
- **Revit 2024 API & BIM standards:** Autodesk Revit 2024 API docs (`Toposolid`, `ParameterFilterElement`, `RevisionCloud`, `BasePoint`, `StairsEditScope`), buildingSMART IFC schemas, openBIM/BCF issue patterns.
- **Structural engineering norms:** ACI 318 (RC beam span/depth & deflection), ASCE 7 (conceptual load/framing patterns), steel clear-span standards — document exact assumptions and citations.
- **CV / Layout / Text2BIM research:**
  - `arXiv:2509.00543` (Text-to-Layout): structured schemas, deterministic wall-seeking greedy furniture placement, connectivity & overlap metrics (*never* LLM-generated Revit Python!).
  - Dimension-aware reconstruction: treat OCR dimension text, grid labels, and schedule marks as **metric constraints**, flagging conflicts as revision clouds.
  - PolyLayout / TestFit ordering: place most-constrained items first, recount legal spots after each placement.
- **Curated Public Site APIs (reference/config `config/public-apis.json`, OFF by default):**
  1. `nasa_power` (preferred free design climate — SB community, rounded coords, yearly cache)
  2. `pvgis_solar` (`v5_3` pinned; solar yield estimates, SARAH3 covers India/Asia/Europe)
  3. `open_meteo` (`/v1/elevation` only — **prototype/non-commercial tier**)
  4. `nominatim_osm` (**1 req/sec global app limit** — OFF by default, single lookup cached forever)
  5. `open_topo_data` (`srtm30m` — `1000/day` public testing cross-check only)

### B. Training & Evaluation Loop for Huge Projects
1. **Generate diverse synthetic archetypes** (L-shape, T-shape, courtyard, U-shape, multi-wing, skewed/rotated walls, multi-floor 3–10+ storeys, dense 200+ column grids, varied DPI/noise/thin-line/poché styles).
2. **Split strictly by `projectId`** (`80%` train / `20%` unseen validation projects).
3. **Measure real metrics per domain:**
   - CV geometry: wall/column/window/door precision, recall, F1, `maxErrIn`, `meanErrIn`.
   - Structural integrity: `disconnectedCount == 0`, 1:1 footing-to-column on ground (`0` footings on upper floors), zero parallel sliver beams (`>= 2.0 ft`), column-to-column beam splits (`B9`), stairwell void clipping (`B8`).
   - Layout & QA (`DeterministicLayoutRefiner`): `OverlapRate == 0.0`, `CirculationMinWidthFt >= 2.5 ft`, `CirculationReachableRatio`, `SpaceEfficiency`, `RequiredFurnitureMissing`.
   - Idempotency: **Run 2 must produce `new = 0`** across structure, documentation, QA clouds, and environment.
4. **Promote only after unseen-project proof:** Version every rule/weight JSON, record Brier/F1/accuracy deltas in `lessons-learned.md`, and keep rollback trivial.

---

## 4. How Beamforge Works (Key Files Map)

| Layer | Files | Purpose |
|---|---|---|
| **Domain Guard** | `src/Beamforge.Core/Geometry/MarineDomainGuard.cs` | Detects vessel GA PDFs (`>= 3` signals) → `HTTP 422`, `0` fake building elements |
| **CV & Geometry** | `src/Beamforge.Core/Geometry/DeterministicPlanDetector.cs`, `BeamPipelineV2.cs`, `ArchitecturePhase2Synthesizer.cs`, `SiteEnvironmentSynthesizer.cs`, `DeterministicLayoutRefiner.cs` | Offline CV/OCR extraction, B8/B9 beam analysis, Phase 2 rooms/slabs/roofs, generic PDF site/environment, deterministic furniture placer + metrics |
| **Public Site APIs** | `config/public-apis.json`, `src/Beamforge.Core/Site/PublicSiteApiService.cs` | 5 curated providers OFF by default, consent gate, rounded coords, cache/quota |
| **Backend API** | `src/Beamforge.Backend/BeamforgeServer.cs` | Localhost `127.0.0.1:8765` routes for projects, floors, Auto-Run, `/api/domain/check`, `/api/projects/{id}/qa/*`, `/api/projects/{id}/environment/run`, `/api/public-apis/*` |
| **Revit Bridge (IronPython 2.7)** | `revit/Beamforge.extension/startup.py`, `lib/beamforge/external_event.py`, `builder.py`, `documentation_builder.py`, `qa_filters_views.py`, `site_environment_builder.py`, `sample_rule_extractor.py`, `shared_params.py`, `panel_ui.py` | Thread-safe `ExternalEvent` queue, Revit 2024 builders, `BF_ID` + `BF_FilterGroup` tagging (never write shared group names into `ALL_MODEL_MARK`!), `Toposolid`, rule-based VG filters, saved 3D views, red revision clouds |
| **Rule Guides (Zero Coords)** | `docs/guides/environment-family-rules.json`, `docs/guides/marine-ga-domain-patterns.json` | Generalized schema/host/material/offset/domain rules — zero positions or client data |
| **Tests & Scripts** | `tests/Beamforge.Tests/Program.cs` (`59` tests), `scripts/train-and-verify-loop.ps1` | Automated build, corpus training, 32-case synth bench, 59 tests, silent repair, SHA-256 parity |

### Critical Revit 2024 / IronPython 2.7 Safety Rules
- Never access bare `.Name` on `Element`/`ElementType` — use `family_loader.get_element_name()` / `set_element_name()`.
- Always pass non-null `clr.Reference[ModelCurveArray](ModelCurveArray())` to `NewFootPrintRoof`.
- Use right-handed orthonormal `Transform` (`bx = by.CrossProduct(bz)`, looking along `-BasisZ`) for `ViewSection.CreateSection`.
- Level-hosted `NewFamilyInstance(pt, sym, level, NonStructural)` treats `pt.Z` as an **offset above `level`** — always pass `Z = 0.0` and zero `INSTANCE_ELEVATION_PARAM`.
- Never write shared group names (`C1`, `B1`, etc.) to `ALL_MODEL_MARK` — key rule-based `ParameterFilterElement`s strictly on `BF_FilterGroup` with `FillPatternTarget.Drafting` `<Solid fill>`.
- Attach `_SuppressWarningsPreprocessor` (`IFailuresPreprocessor`) to environment/stair `Transaction` blocks so non-error warnings do not stall automation with modal popups.
- `Toposolid`: duplicate/size `BF-Site-Toposolid` compound thickness `>= max(6.0, span_z + 4.0)` ft and keep surface below floor slab where applicable to prevent `"too thin"` and overlap errors.

---

## 5. How to Open, Run, Verify & Take Screenshots

### A. Build, Test & Repair Install (Close Revit First)
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ".\scripts\train-and-verify-loop.ps1" -Repair
```
Verify output shows:
- `TRAIN_CORPUS ...`
- `SYNTH_BENCH_SUMMARY total=32 passed=32 failed=0`
- `Beamforge Test Summary: 59 passed, 0 failed.`
- `ALL_PARITY_OK=True`
- `BACKEND_STARTED_PID=... status=ok families=35/35`

*(If running tests while Revit is open, `Test 07` Installer is reported **blocked**, not failed.)*

### B. Start Backend & Open Revit 2024 on a Blank Template
```powershell
# Optional Phase 2 + sample family directory:
$env:BEAMFORGE_PHASE2_ENABLED = "true"
$env:SAMPLE_FAMILY_DIR = "<path-to-sampleFamily-folder>"

# Start backend (127.0.0.1:8765):
Start-Process "$env:LOCALAPPDATA\Programs\Beamforge\Beamforge.Backend.exe"

# Open Revit 2024 on a blank template:
Start-Process "<Revit2024Dir>\Revit.exe" -ArgumentList "`"<TemplatesDir>\Default-Multi-discipline.rte`""
```
Inside Revit 2024: **pyRevit → Beamforge → Open Beamforge** → verify top bar says **`Backend OK`**.

### C. Check Health, Logs & Revit Journal
```powershell
# Health & active document:
Invoke-RestMethod "http://127.0.0.1:8765/api/health" | ConvertTo-Json -Depth 4

# Logs:
Get-Content "$env:LOCALAPPDATA\Beamforge\bridge.log" -Tail 25
Get-Content "$env:LOCALAPPDATA\Beamforge\logs\base-points.json"
Get-Content "$env:LOCALAPPDATA\Beamforge\logs\qa-revision-clouds.json"

# Latest Revit 2024 journal error scan:
$jDir = "$env:LOCALAPPDATA\Autodesk\Revit\Autodesk Revit 2024\Journals"
$jFile = Get-ChildItem $jDir -Filter "journal.*.txt" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
Select-String -Path $jFile.FullName -Pattern "Error - cannot be ignored|toposolids overlap|too thin"
```

### D. Take Clean Verification Screenshots (PowerShell)
```powershell
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
$b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
$out = ".\verify_revit_screenshot.png"
$bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
Write-Host "SAVED $out"
```
**Required screenshot checklist before claiming PASS:**
1. **4 sides + top** in Revit 3D view (`Default 3D View` — clean roofs, flush exterior columns, no floating walls, no stray columns).
2. **`SLAB OVERALL 3D DRAWING`** (colour-coded divided slabs via `BF_FilterGroup` VG filters).
3. **One category-only 3D view** (e.g., `BF-3D COLUMNS ONLY` or `BF-3D BEAMS ONLY`).
4. **Plan view (`L1 - Architectural`)** showing red QA revision cloud + `TextNote` + site plan (`Toposolid`, property lines, trees where evidence exists).
5. **Sheets `A-101..A-103`** (Phase 2 documentation) + separate counters report (`planned` vs `verified` vs `derived` vs `new`, `environment` separate from `structure`, `disconnected = 0`, Run 2 `new = 0`).

### E. Secret Scan Before Every Commit
```powershell
Select-String -Path (git diff --name-only) -Pattern "GEMINI_API_KEY=[A-Za-z0-9]|BEAMFORGE_BRIDGE_TOKEN=[A-Za-z0-9]|AIza[0-9A-Za-z_-]{20}|sk-[A-Za-z0-9_-]{20}"
```
Keep commits small, logical, and local until screenshots/logs are approved. Never commit `.env*`, `*.db`, `*.pfx`, blobs, `dist/`, or private paths.
