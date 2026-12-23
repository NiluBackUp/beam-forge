# Marine NSMV Study + Winery Client Study — 2026-12-23

## Scope guard
- Same house PDF/project is not rebuilt here.
- Training first, no fake build.
- Push is on hold. No commit or push for this study work.

## 1. Marine study (NSMV) — Verified
- Live `POST /api/autorun/pdf-auto-detect` on the actual NSMV PDF returned **HTTP 422**.
- Domain: `marine_vessel_ga`, `signalCount: 5` (`ABL, FIRE_ZONES, TANK_TOP, MAIN_DECK, NAVAL_MISC`).
- `plannedElements: 0`, `fakeWallsColumnsFootings: 0`, `pagesIndexed: 8`, `domainReused: false`.
- Project `proj_bc1c6a1b0e9` stored domain profile with `allowedToBuildStructure: false`; `GET /floors` returned `[]` (0 floors, 0 elements).
- Response includes QA report and revision cloud note: `BF QA: Unsupported marine/vessel GA (...). Zero walls/columns/footings built.`
- Temp autorun output and downloaded temp PDF were deleted. No NSMV coordinates or layout are stored in the repo or database.
- Evidence: `verify-studies-20261223/marine_nsmv_guard.json`, `marine_stored_domain.json`, `marine_floors.json`, `marine_project_id.txt`.

## 2. General marine training patterns — Derived (general rules only)
Source of truth: `docs/guides/marine-ga-domain-patterns.json`.
- Domain guard needs **at least 3 distinct signals**; a building plan that mentions "Deck" or "Observation Deck" alone stays `building`.
- Deck datum pattern: Above Baseline (ABL) vertical decks; no below-grade concrete footings.
- Frame spacing pattern: regular longitudinal frame stations replace 2D architectural column grids.
- Dual-plan sheet pattern: one page can hold 2+ deck plans at small scale.
- Empty OCR handling: vector/CAD GA PDFs can have 0 text characters; use raster/high-DPI fallback or explicit domain check; never invent walls/columns/footings.
- Never store exact coordinates, element positions, client names/addresses, copied layouts, project IDs, or raw private PDF text.

## 3. Winery client study — Intake and study complete; build held
- Drive file received and downloaded to temp only (not copied into repo). PDF has **13 pages**.
- Offline intake run `ar_20261222221544_cd4eaf`; every page assigned. Corrected register: `verify-studies-20261223/winery_page_roles.json`.
- Roles: Ground 1 (A100 Level 1 Winery), First 1 (A101 Level 2 Tasting/Bakery), upper floor `second_floor_plan` 1 (A102 Level 3 Living), Elevation 4 (A200-A203), Reference 6 (A001-A005, A103 roof). Foundation/Section/Schedule/Ignore 0.
- Auto-classifier fixes: A003 and A005 notes read as `ground_plan` -> Reference; A103 roof read as `upper_plan` -> Reference; A101 generic `upper_plan` -> First.
- Full study, missing-data list, MEP/plumbing/electrical/drainage findings, site topology proposal, and constructability hold: `docs/studies/winery-client-study-2026-12-23.md`.
- Build is held: no geometry extracted, no build, no overlay approval. Missing foundation/structural, MEP/plumbing/electrical, equipment schedule, opening schedule, sections, drainage/grading; set is zoning submission only.

## 4. Clash-free constructable first — New code + Verified by test
- New offline `ConstructabilityChecker` (`src/Beamforge.Core/AI/ConstructabilityChecker.cs`) checks:
  - window sill minimum, sill/lintel conflict, lintel above floor;
  - host wall present, opening on host wall, opening edge clearance, opening fits host wall;
  - MEP clearance to column/beam/wall, or missing MEP data;
  - equipment wall/door clearance and access aisle, or missing equipment data.
- Every issue carries `ProblemText`, `RevisionCloudNote` (`BF QA: ...`), `SectionRef`, and cloud anchor/pad. Missing data is reported as missing; no geometry is invented.
- `qa_filters_views.py` now writes optional `problemText` and `sectionRef` into the red revision-cloud note text and RFI log.
- `equipment_access_ok` added as the 10th local decision task (5 core + 5 constructability).

## 5. Standalone rule — New code + Verified by test
- `BEAMFORGE_STANDALONE=true` sets `EnvConfig.StandaloneMode`.
- In standalone mode `AiOrchestratorTeam.ClassifyWithTeamAsync` makes **0 external provider calls**, skips external-AI cache reuse, logs the offline-only rule, and returns zero provider results.
- Offline deterministic rules and local trained model remain available for client workflow.
- `.env.example` documents `BEAMFORGE_STANDALONE=false` as the default; set `true` for client workflow.
- Env note: backend running at `http://127.0.0.1:8765`, Revit closed. Keys are not printed.

## 6. Training run — Verified
- Corpus regenerated fresh with `--train-corpus` (training-not-cache, no external dataset rows).
- Result: `projects=163 trainProjects=130 valProjects=33 examples=18262`, 10 binary tasks.
- New `equipment_access_ok`: validation N=72, accuracy=0.917, F1=0.912, Brier=0.0562.
- `mep_clearance_ok`: validation N=72, accuracy=0.917, F1=0.917, Brier=0.0548.
- Log: `verify-studies-20261223/train_corpus_20261223.log`.
- Model outputs `model-training/exports/multi-project-decisions.jsonl` and `model-training/weights/local-decision-model.json` stay gitignored.

## 7. Report split

### Planned (not done / held)
- Winery page intake, wine floor exploration, MEP/plumbing/electrical/drainage/site topology proposal, clash/constructability gate, overlay approval, Revit build. All held until Drive file arrives and gates pass.
- No Revit build or push in this study turn.

### Verified (observed)
- NSMV live guard HTTP 422 result and zero elements/floors.
- Training run metrics and 10th task.
- Release build succeeded (0 warnings, 0 errors).
- Full test suite: **64 passed, 0 failed** (Test 26 multi-project training and Test 64 standalone/marine/constructability).
- Log: `verify-studies-20261223/test_run_20261223.log`.

### Derived (general rules)
- Marine generalized pattern guide (general signals/patterns; no NSMV layout values).
- Winery intake page-role register and study checklist template.

### New (files changed/added)
- `src/Beamforge.Core/AI/ConstructabilityChecker.cs` (new)
- `src/Beamforge.Core/AI/LocalDecisionTrainer.cs` (10th task)
- `src/Beamforge.Core/Configuration/EnvConfig.cs` (standalone flag)
- `src/Beamforge.Core/AI/AiOrchestrator.cs` (standalone gate)
- `revit/Beamforge.extension/lib/beamforge/qa_filters_views.py` (problem text + section ref in cloud/RFI)
- `tests/Beamforge.Tests/Program.cs` (task count 10, equipment predictions, Test 64)
- `.env.example` (standalone flag documentation)
- `docs/studies/2026-12-23-marine-winery-study.md` (this report)
- `docs/studies/winery-client-study-2026-12-23.md` (winery checklist/template)
- `docs/studies/winery-client-study-2026-12-23.md` (updated with actual intake/study)
- `verify-studies-20261223/winery_intake_register.json` (raw offline intake)
- `verify-studies-20261223/winery_page_roles.json` (corrected 13-page roles)
- `verify-studies-20261223/winery_previews/*.png` (rendered page previews)
- `verify-studies-20261223/*` (evidence JSON/logs)

## 8. Environment (separate)
- Workspace: `D:\New folder (2)\beam-forge` (win32, Git Bash).
- Backend: `http://127.0.0.1:8765`, PID 13652 at check time, health `status=ok`.
- Revit: closed; no Revit build in this turn.
- Standalone default: `false` in code/example; client workflow requires `BEAMFORGE_STANDALONE=true`.
- Secrets: not printed; `.env` and `.env.local` untouched.

## 9. Screenshots / logs / evidence
- No UI screenshot was captured in this backend/CLI study turn.
- Evidence files: `verify-studies-20261223/marine_nsmv_guard.json`, `marine_stored_domain.json`, `marine_floors.json`, `marine_project_id.txt`, `train_corpus_20261223.log`.
- Test run log: `verify-studies-20261223/test_run_20261223.log` (64 passed, 0 failed).
- Backend at PID 13652 was not restarted in this turn, so it still runs the previous build; restart it before using `BEAMFORGE_STANDALONE=true` or `ConstructabilityChecker` through the API.
