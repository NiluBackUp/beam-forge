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

## Export Beamforge Training Pairs
From the repo root (using Python 3):
```powershell
python model-training\export_training_pairs.py
```
Outputs `model-training/exports/beamforge-decisions.jsonl` derived from:
- `tests/fixtures/*.expected.json` (read-only; never modifies fixtures)
- `lessons-learned.md` (rule/mistake records)

## Recommended Open-Source Floor-Plan Datasets (Manual Download)
1. **ResPlan** — 17,000 residential plans natively in **JSON** (walls, doors, windows, room graphs, metric scale). Available on Kaggle / GitHub. Place under `model-training/datasets/resplan/`.
2. **CubiCasa5k** — 5,000 real-world residential plans (SVG vectors from https://github.com/CubiCasa/CubiCasa5k; pre-converted COCO JSON via Hugging Face `phungpx/cubicassa5k-coco` or Roboflow Universe). Place under `model-training/datasets/cubicasa5k/`.
3. **RPLAN** — 80,000 residential plans (Zenodo archive + JSON parsers in House-GAN++ on GitHub). Place under `model-training/datasets/rplan/`.

## Optional Sidecar Config
`laya_checker.py` reads `LAYA_SERVE_URL` (default `http://127.0.0.1:8791`). If `laya-serve` is not running, it returns `{"available": False}` cleanly so Beamforge never blocks or crashes.
