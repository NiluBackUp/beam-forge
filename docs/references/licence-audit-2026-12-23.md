# Licence Audit for Training Sources (2026-12-23)

Scope: every GitHub repository, dataset and code library considered as a training or rule source
for Beamforge decision models. Checked through the GitHub API on 2026-12-23 (metadata, licence
endpoint, latest commit on the default branch). No external repository or dataset was cloned,
downloaded, or copied into Beamforge source or weights.

Beamforge audit base commit: `c25e6addc85650aa654ccc4978fd4bf53979c40a`.
Machine-readable table: `docs/references/licence-audit.csv`.
Raw GitHub API evidence: `verify-domain-20261222/licence_audit_json/` (local, untracked).

## Decision rule

| Licence | Use |
|---|---|
| MIT, Apache-2.0, BSD, CC BY 4.0 (with attribution) | Allowed for code reuse or data training if attribution is recorded. |
| GPL-3.0, AGPL-3.0, LGPL-3.0 | Reference only. No Beamforge source copy. Keep the separate component and its licence intact. |
| CC BY-NC, CC BY-NC-SA, research-only, gated | Reference only. No code copy, no data rows, no training, no shipped artifact. |
| No licence file / no SPDX licence | Reference only. All rights reserved by default. No copy. |
| CC BY-SA 4.0 | Share-alike. Not mixed into Beamforge weights unless the whole derived dataset follows that licence. |

## GitHub sources checked (licence and latest commit hash)

| Source | URL | Licence | Latest commit | Commercial use | Beamforge use |
|---|---|---|---|---|---|
| CubiCasa/CubiCasa5k | https://github.com/CubiCasa/CubiCasa5k | CC BY-NC 4.0 (LICENSE says Creative Commons Attribution-NonCommercial 4.0; GitHub API reports "Other") | `c34440266665` | No | Reference only. No images, SVG, annotations, model, or code copied. Not used for training. Benchmark reference only after separate legal review. |
| m-agour/ResPlan | https://github.com/m-agour/ResPlan | Data CC BY 4.0; code MIT | `e2b78fe069ae` | Data: yes with attribution; code: yes with notice | Audited, but not used. Licence grants only authors' contributions (annotations, graph, splits); source renderings come from public listings. Beamforge keeps 100% synthetic training data; no rows or code copied. |
| Chunling1/OpenBIM-FloorPlan-AI | https://github.com/Chunling1/OpenBIM-FloorPlan-AI | MIT | `9ce84a3b7a4c` | Yes with notice | Rules/ideas only (wall/window/door segmentation split, dark-CAD domain adaptation). No code copied. |
| JouleDown/BimDown | https://github.com/JouleDown/BimDown | MIT | `bffa5e1dda6e` | Yes with notice | Rules only (CSV/GeoJSON per level, validate/render). No code copied. |
| pj1840/floorplan2ifc | https://github.com/pj1840/floorplan2ifc | No licence (GitHub licence endpoint 404) | `71592528e7be` | No (all rights reserved) | Reference only. No pipeline code copied; only general wall-centreline and opening-host concepts are recorded as ideas. |
| jjjzhu-5847/floorplan2bim | https://github.com/jjjzhu-5847/floorplan2bim | No licence (GitHub licence endpoint 404) | `34302b54032c` | No | Reference only. No code or data copied. |
| ReverseZoom2151/harnessbim | https://github.com/ReverseZoom2151/harnessbim | Apache-2.0 | `3035021938cb` | Yes | Rules only (verification-as-reward). No code copied. |
| joeylukoji/archlux | https://github.com/joeylukoji/archlux | Apache-2.0 | `9583051e8b07` | Yes | Rules only (plan repair checks). No code copied. |
| DynamoDS/DynamoRevit | https://github.com/DynamoDS/DynamoRevit | Apache-2.0 | `f42290102d6f` | Yes | API/pattern reference only. No code copied. |
| pyrevitlabs/pyRevit | https://github.com/pyrevitlabs/pyRevit | GPL-3.0 | `58abfc96ad9b` | GPL duties apply to pyRevit itself | Already used as a separate installed shell. Beamforge does not copy pyRevit code into MIT source and does not train on it. GPL notice stays in LICENSE. |
| OpenAEC-Foundation/open-bim-suite | https://github.com/OpenAEC-Foundation/open-bim-suite | LGPL-3.0 | `35a98d296e67` | LGPL duties if linked | Reference only. No code copied or linked. |
| EverseDevelopment/ZoidbergAI.Addin | https://github.com/EverseDevelopment/ZoidbergAI.Addin | MIT | `275148bf4a1e` | Yes with notice | Reference only (in-Revit prompt shell). No code copied. |
| jeremytammik/RevitSdkSamples | https://github.com/jeremytammik/RevitSdkSamples | MIT | `4ca6a3d6f0ae` | Yes with notice | API-pattern reference only (Wall.Create, StairsEditScope, levels/grids). No code copied. |
| AimadLakSD/construction-drawing-datasets | https://github.com/AimadLakSD/construction-drawing-datasets | No SPDX (GitHub reports "Other") | `7a334510590b` | Unclear | Catalogue/index only. No dataset files copied. |

## Dataset licences checked (not downloaded, not used for training)

| Dataset | Source | Licence | Decision |
|---|---|---|---|
| CubiCasa5K | https://github.com/CubiCasa/CubiCasa5k / Zenodo 2613548 | CC BY-NC 4.0 (non-commercial) | Excluded from training and shipped artifacts. Reference only. |
| ResPlan | https://github.com/m-agour/ResPlan | CC BY 4.0 data (attribution), MIT code | Commercial-safe with attribution, but still excluded from training to keep synthetic-only data. No rows copied. |
| FloorPlanCAD | https://floorplancad.github.io/ | CC BY-NC 4.0 annotations | Excluded. Reference only. |
| ArchCAD-400K | https://arxiv.org/html/2503.22346v1 | CC BY-NC 4.0, gated | Excluded. Reference only. |
| CVC-FP | https://dag.cvc.uab.es/dataset/cvc-fp-database-for-structural-floor-plan-analysis/ | CC BY-NC 4.0 | Excluded. Reference only. |
| RPLAN | http://staff.ustc.edu.cn/~fuxm/projects/DeepLayout/index.html | Request only, no redistribution | Excluded. Reference only. |
| Swiss Dwellings | https://doi.org/10.5281/zenodo.7788422 | CC BY 4.0 | Commercial-safe, not downloaded, not used. |
| MSD (Modified Swiss Dwellings) | https://arxiv.org/abs/2407.10121 | CC BY-SA 4.0 | Share-alike; not downloaded, not used. |

## Third-party runtime components already in the repo

| Component | Licence | Action |
|---|---|---|
| pyRevit (installed shell) | GPL-3.0 | Keep separate; no Beamforge code copied from it. |
| Autodesk Revit family library / templates | Autodesk terms | Not relicensed by Beamforge. Curated subset only. |
| .NET 8 runtime / ASP.NET Core | MIT | Framework dependency, no training use. |
| No NuGet packages in `src/Beamforge.Core` or `tests/Beamforge.Tests` | n/a | Pure C# core and tests. |

## What actually trained (this pass)

- 100% Beamforge-owned synthetic procedural projects (160 projects + 2 read-only repo fixtures = 163 projects; 130 train / 33 validation; split strictly by projectId; isolated per domain).
- Before/after: examples 12,104 -> 17,610 (+5,506); tasks 5 -> 9; core 5 task validation accuracy stays 1.000; new task validation accuracy 1.000 / 1.000 / 1.000 / 0.972 (window sill / host wall / opening fit / MEP clearance); synthetic benchmark 52/52 before and after; house live build 58/62 and 64/73 with disconnected 0.
- Added four rule-generated constructability tasks under the same `projectId` and `domain`:
  `window_sill_valid`, `opening_host_wall_valid`, `opening_fits_host_wall`, `mep_clearance_ok`.
- No external dataset rows, no downloaded GitHub code, no cached external images were added.
- Training-not-cache: the JSONL corpus and model artifact are generated fresh by `--train-corpus` on every run; they are not loaded from a cache. `model-training/exports/*.jsonl` and `model-training/weights/` stay gitignored.

## UX wizard pass attribution log (2026-12-23, reference only)

- BimDown (MIT, commit `bffa5e1dda6e`): ideas only for scaled underlay, render-and-check diff, per-level CSV/GeoJSON export, schedule query, and exact fix. No code copied. Our implementation uses the existing Beamforge transform, constructability checker, and overlay diff heatmap.
- OpenBIM-FloorPlan-AI (MIT, commit `9ce84a3b7a4c`): intake classification ideas only; existing Beamforge DrawingIntakeClassifier stays in use, no code copied.
- DynamoRevit (Apache-2.0, commit `f42290102d6f`) and RevitSdkSamples (MIT, commit `4ca6a3d6f0ae`): native Revit API pattern reference only; no code copied.
- pyRevit (GPL-3.0, commit `58abfc96ad9b`): stays a separate installed shell. The Beamforge panel and wizard are Beamforge code in this repo. No pyRevit code copied.
- No new third-party code or data was added by the wizard UX pass.

## Rules locked after this audit

1. Audit licence and record commit hash before any external source is used.
2. MIT/Apache-2.0/BSD/CC BY 4.0 sources may be used with attribution; GPL/AGPL/LGPL, non-commercial, research-only, and unlicensed sources are reference only.
3. No code or data copy from a reference-only source.
4. Keep synthetic Beamforge training data, strict projectId split, per-domain isolation, and training-not-cache.
5. Hold git push until a human reviews screenshots and logs.
