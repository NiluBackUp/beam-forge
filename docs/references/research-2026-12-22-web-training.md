# Web Research Notes — Training and Rule Extraction (2026-12-22)

Purpose: record what Beamforge read from the internet and YouTube, and which generalized
rules were kept. No dataset rows, no client plans, and no third-party code were copied.
Only rule text and citations are stored here. Public datasets marked non-commercial are
listed as references only and are never shipped or used to train shipped weights.

## 1. YouTube walkthrough (the link in the original Beamforge brief)

- Source: https://youtu.be/SAb0avQlPb8 — "90 Pages of PDF Drawings to Revit: My AI + JSON Workflow"
  by Kenneth Wu, AIA (KW Academy), published 2026-12-06.
- Workflow shown:
  1. A reader program uses AI to read the drawing set and write component data to JSON.
  2. A builder button inside Revit reads the local JSON file and creates elements with no AI call.
  3. Sheet catalogue first: sheet number, title, discipline, and scale per page.
  4. Reference points next: origin, scale, levels, and grids are checked by a human before walls.
  5. Walls: centerline, base level, top level, wall type; one thick wall must produce one wall.
  6. Element ownership: a stair landing belongs to the stair category, not the floor category, so
     a second import stage does not create it twice.
  7. Import preview reports new, updated, skipped, and invalid elements; a source ID tracks
     existing elements on rerun; a journal log records each run.
  8. After each stage the model is laid back on the source drawing to check alignment and limits.
  9. Honest limits: roofs needed 17 imports in one day, doors/windows still used placeholder
     families, and a model on screen is a review start, not proof of correctness.
- Rules kept for Beamforge:
  - Keep JSON component data separate from Markdown documentation rules.
  - Keep AI reading and the local builder as separate steps.
  - Always confirm origin, scale, levels, and grids before building walls.
  - Always give each physical element one category owner (no double creation across stages).
  - Preview and log new/updated/skipped/invalid counts and source IDs for every build stage.
  - Show an overlay check after each stage, and keep the human approval gate.

## 2. GitHub projects and datasets checked (readme/summary only)

- OpenBIM-FloorPlan-AI — https://github.com/Chunling1/OpenBIM-FloorPlan-AI — MIT.
  Semantic segmentation of walls, windows, and doors (UNet + ResNet34, ONNX CPU inference),
  domain adaptation for dark-background CAD drawings, browser annotation tool, mask-to-IFC loop.
  Rule kept: separate geometry classes (wall/window/door) and test domain adaptation on dark
  CAD sheets before trusting a model trained on marketing-style plans.
- BimDown — https://github.com/JouleDown/BimDown (also mirrored as NovaShang/BimDown) — MIT.
  Plain-text BIM: CSV tables plus GeoJSON per level, CLI validate/render/SQL/IFC, Revit add-in.
  Rule kept: normalized, diffable, validatable element tables with one level per file.
- floorplan2ifc — https://github.com/pj1840/floorplan2ifc.
  Pipeline: raster plan -> wall/door/window segmentation -> skeletonization and junction graph ->
  wall centerline + simplification -> merge wall stubs across door/window gaps -> locate openings
  on the merged walls -> IFC; per-sample scale calibration from a door width reference.
  Rule kept: merge wall centerlines across openings only after measuring wall thickness, and
  calibrate scale from explicit dimensions or door widths.
- floorplan2bim — https://github.com/jjjzhu-5847/floorplan2bim.
  Rules: thin wall pixels to centerlines, keep straight horizontal/vertical runs, measure thickness
  across each run, join ends at corners and T-junctions, treat door/window pixels inside a wall as
  openings hosted by that wall. Rule kept: host openings to the measured wall centerline.
- ResPlan — https://github.com/m-agour/ResPlan — data CC BY 4.0, code MIT.
  17,000 residential plans with vector walls, doors, windows, rooms, balconies, metric scale,
  room-connectivity graph edges (`via_door`, `adjacency`, `via_window`, `direct`), canonical
  splits by bedroom count. License is commercial-safe with attribution, but the data itself is
  not downloaded or merged here; no rows were added to Beamforge weights.
- CubiCasa5K — https://github.com/CubiCasa/CubiCasa5k — CC BY-NC-SA 4.0 (non-commercial).
  5,000 plans with 80+ polygon categories. Reference/benchmark only; never shipped or used for
  commercial training.
- Datasets already listed in `docs/references/REFERENCE-GUIDE.md` (Swiss Dwellings CC BY 4.0,
  MSD CC BY-SA 4.0, FloorPlanCAD/CVC-FP/ArchCAD-400K NC) keep the same licence limits.

## 3. Revit 2024 API references checked

- What's New in Revit 2024 API — Toposolid replaces TopographySurface/SiteSubRegion; use
  Toposolid.Create / Toposolid.CreateSubDivision for site surfaces.
- Autodesk "Creating and Editing Stairs" — use `StairsEditScope` (namespace Autodesk.Revit.DB)
  for new stairs/runs/landings, then Commit the scope.
- Autodesk "Walls" API table — Wall.Create curve/level/height/offset overloads; wall structural
  usage follows the wall type function and structural flag.
- Rules kept match existing Beamforge lessons: Toposolid thickness/topology checks, stairs scope
  outside normal transactions, wall type/function determines structural usage.

## 4. What changed in Beamforge training from this research

- No public dataset rows or YouTube code were copied into the repo.
- Beamforge-owned synthetic training corpus expanded from 60 to 160 procedural projects
  (13 archetypes, jittered sizes/scales/noise), keeping the strict projectId split and per-domain
  isolation. `--train-corpus` now builds 163 projects (130 train / 33 validation), 12,104 examples,
  and all validation task accuracies are 1.000 in the owned synthetic set.
- The YouTube + GitHub workflow rules were verified against the existing build contract:
  category ownership, source-ID idempotency, per-stage counts, overlay/human gate, and level/grid
  checks are already implemented; the live build bug found on 2026-12-23 was the stale Dynamo
  transaction order (see `lessons-learned.md` entry 65), not a training data issue.
