# Beamforge Training & Architecture Context Snapshot (2026-12-20)

> Durable handoff capturing the verified state at commit `ff94170` (plus follow-on multi-project data training).
> No secrets, API keys, or absolute machine paths belong in this file.

## Verified Baseline at `ff94170`
- **Architecture (locked):**
  1. Deterministic CV geometry from calibrated pixels (`DeterministicPlanDetector.cs` + `PlanTransform.cs`).
  2. Free AI semantic classification only (`Gemini Flash` default, Groq, OpenRouter, Z.ai, Ollama `Qwen2.5-VL`). AI never invents coordinates.
  3. Local `Laya` offline decision gate (`LayaDecisionGate.cs`); below probability threshold or on provider disagreement → user selector item queued into `<DataDir>/training/active-learning-queue.jsonl`.
  4. Human approval on aligned overlay → `BF_ID` idempotent build in Revit 2024 → read-back verification.
  5. Every approved floor & selector answer exports typed JSONL training pairs (`LearningLoopExporter` → `approved-decisions.jsonl`, `selector-answers.jsonl`).
- **Licence boundaries (`docs/references/REFERENCE-GUIDE.md`):**
  - **Primary training data:** Beamforge's own approved extractions + Beamforge synthetic generator (zero licence trap, commercial-safe).
  - **Commercial-safe public sets:** `Swiss Dwellings` (CC BY 4.0), `MSD` (CC BY-SA 4.0 share-alike).
  - **Non-commercial research only (never ship or train commercial models):** `CubiCasa5K`, `FloorPlanCAD`, `ArchCAD-400K`, `CVC-FP`, `RPLAN`.
- **Verified `ground-floor-plan.jpg` Proof (`14,164 @ 16.5 px/ft`, $0, fixture untouched):**
  - Walls: **23/26** (`extra=2`, mean `0.54"`, max `6.24"`; missed `I01`, `I09`, `I11` — `I11` is a 1px porch threshold line)
  - Columns: **16/18** (`extra=1`, mean `0.37"`, max `1.48"`; 5 inferred)
  - Windows: **9/9 (100%)**, `extra=0`, mean `0.64"`
  - Doors: **6/7 (86%)**, `extra=2`, mean `0.34"`
  - Stairs: **1/1 (100%)**, mean `4.97"` (`< 6"` target)
  - Semantic (`--semantic-proof`): `gemini-3-flash-preview` HTTP 200 (**19/24 walls**, **15/15 openings**, 6 rooms, 9 beams, RC frame w/ masonry infill); `gemini-3.5-flash-lite` HTTP 200 (19/24 walls, 15/15 openings, 5 rooms, 2 beams). `9` cross-model subtype disagreements routed to selector prompts.
- **Verified Synthetic Benchmark (`--bench`):**
  - `clean-standard`, `thick-masonry-noisy`, `light-compact`: all **6/6 walls, 7/7 columns, 4/4 windows, 2/2 doors, 0 extra, 0.00" error**.
- **Verified Suites at `ff94170`:**
  - `Beamforge.Tests.exe`: **25 passed, 0 failed** (0 Warnings, 0 Errors)
  - IronPython 2.7.12 compile: **8/8 PASS**

## Next Phase: Multi-Project Data Training Expansion
1. Expand `SyntheticPlanBenchmark.cs` from 1 canonical layout to **multiple distinct architectural project archetypes** (rectangular, L-shaped villa, U-shaped courtyard, corridor apartment, garage + porch house, multi-bay commercial grid, duplex wing, stepped townhouse) across varied wall thicknesses, poché gray levels, scales, and noise/artifact profiles.
2. Run deterministic CV geometry benchmark across **all** archetype × style combinations and fix any real CV failure modes uncovered (without regressing `ground-floor-plan.jpg`).
3. Build a pure-C# multi-project **training corpus exporter + lightweight offline decision classifier trainer** (`LocalDecisionTrainer.cs`) so Beamforge trains, evaluates on a held-out project split (no data leakage), and exports typed JSONL + compact JSON model weights with zero Python/GPU dependency.
4. Keep `ground-floor-plan.expected.json` and `sample-first-floor-plan.expected.json` strictly read-only.
