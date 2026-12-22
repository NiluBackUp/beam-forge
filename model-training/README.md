# Beamforge `model-training/` (Optional Laya Decision Sidecar)

This folder stores **training scripts, schemas, and lightweight export tooling** for an optional **Laya** ("System 1" non-autoregressive decision model) checker sidecar — **never** commit datasets, model weights, or raw caches.

## Directory Layout (Heavy Subdirs Are Gitignored)
- `datasets/` — external open-source floor-plan datasets (gitignored)
- `weights/` — local fine-tuned checkpoints (gitignored)
- `cache/` — preprocessing / tokenization caches (gitignored)
- `exports/` — generated Beamforge JSONL decision pairs from `export_training_pairs.py` (gitignored `*.jsonl`)

## Role of Laya vs Gemini / LM Studio
- **Laya (`laya-serve`)** is a lightweight 322M–421M non-autoregressive **decision/classification** model (plus `laya-vision` backed by SmolVLM). It outputs typed decisions with probabilities (`yes/no`, `choice`, `score`) in ~35 ms.
- It is **not** a GGUF text-generation LLM for LM Studio and does **not** replace Gemini coordinates.
- Use it strictly as a **fast checker sidecar** alongside Gemini (or another VLM in LM Studio):
  - `is_exterior_wall` — verify exterior envelope vs interior partition
  - `wall_blocks_door` — flag duplicate/blocking walls before building
  - `opening_clashes_column` — flag tight window/door jambs
  - `column_has_footing` — flag unfooted columns
  - `needs_overhead_beam` — flag spans requiring a `B1` tie beam
  - `window_sill_valid` — window sill height and head fit
  - `opening_host_wall_valid` — opening has a host wall and edge clearance
  - `opening_fits_host_wall` — opening fits host wall length and height
  - `mep_clearance_ok` — MEP run keeps 0.5 ft clearance from column, beam and wall

## Export Beamforge Training Pairs
From the repo root (using Python 3):
```powershell
python model-training\export_training_pairs.py
```
Outputs `model-training/exports/beamforge-decisions.jsonl` derived from:
- `tests/fixtures/*.expected.json` (read-only; never modifies fixtures)
- `lessons-learned.md` (rule/mistake records)

## Dataset Licence Rule (audited 2026-12-23)

**Do not download or train on external datasets here.** Beamforge decision models train on Beamforge-owned synthetic projects plus read-only repo fixtures, split by `projectId` and isolated per domain.

| Dataset | Licence | Decision |
|---|---|---|
| ResPlan | Data CC BY 4.0, code MIT | Commercial-safe with attribution, but no rows or code are copied. Reference only. |
| CubiCasa5K | CC BY-NC 4.0 | Non-commercial. Reference only. No images, SVG, annotations or model copied. |
| RPLAN | Request only, no redistribution | Reference only. No data copied. |
| FloorPlanCAD / ArchCAD-400K / CVC-FP | CC BY-NC 4.0 | Reference only. No data copied. |

Full source table with commit hashes: `docs/references/licence-audit-2026-12-23.md` and `docs/references/licence-audit.csv`.

Rules: MIT/Apache-2.0/BSD/CC BY 4.0 allowed with attribution; GPL/AGPL/LGPL, non-commercial, research-only and unlicensed sources are reference only; never copy code or data from those. Hold `git push` until a human reviews screenshots and logs.

## Optional Sidecar Config
`laya_checker.py` reads `LAYA_SERVE_URL` (default `http://127.0.0.1:8791`). If `laya-serve` is not running, it returns `{"available": False}` cleanly so Beamforge never blocks or crashes.
