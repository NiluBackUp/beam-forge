# Reusable Gridlines & Levels Guidelines (Project-Agnostic Rules Only)

> **Purpose:** Use this guide and the paired CSV templates (`grids-guideline-template.csv`,
> `levels-guideline-template.csv`) as the **rulebook** for every new project.
> It intentionally contains **NO project coordinates, NO room layouts, and NO copied elements**
> so every project stays genuinely unique and faithful to its own drawings.

## 1. Gridline Rules
1. **Column-hosting axes only:** Create datum grids (`A..Z` along `X`, `1..N` along `Y`) strictly along verified column-hosting structural lines. Never emit orphan grids or synthesize extra columns at empty intersections.
2. **Cluster & snap safely:** Cluster near-coincident column axes (`clusterTolFt = 2.20 ft` default, reduce on stepped bump-outs when real corner pilasters exist) and snap columns only within `snapTolFt = 0.75 ft` so structural walls never drift.
3. **Extend bubbles cleanly:** Span gridlines `5.0 ft` beyond the outermost structural column on each end for readable Revit bubbles.
4. **Cross-sheet verification:** Confirm bay spacing on **both** Floor Plans and Elevations/Sections. Watch for double-span bays and non-uniform grids — never assume every bay is equal.
5. **Convert units explicitly:** If drawings are metric (`mm`), convert to US Imperial (`ft = mm / 304.8`) and record both values in the exported project spreadsheet.
6. **Lock upper floors to lower-floor world origin:** Align every upper floor's `(originPx, pixelsPerFoot)` to Level 0/1 exterior walls before generating or checking grids.

## 2. Level Elevation Rules
1. **Ground datum at `0'-0"`:** Anchor the primary ground floor at `0.00 ft` (`0 mm`).
2. **Check for split-level slabs:** Inspect Sections for sunken living rooms, garages, or stepped entries. Give each stepped slab its own `elevationOffsetFt` instead of flattening everything to `0'-0"`.
3. **Foundation (`Top of Footing`) is Ground-Floor only:** Snap `F1` footing tops flush to `Top of Footing` (`offset = 0`). Upper floors (`levelElevationFt > 0.1 ft`) **never** synthesize or attach columns to footings.
4. **Exact vertical stack formula (zero overlap):**
   - Match the Revit `FloorType` thickness exactly to `slabIn` (default `5.0"`).
   - Seat `B1` beams at `beamTopOffsetFt = -slabIn / 12` (so beam top sits flush under slab bottom).
   - Attach `W1`/`W2` wall tops to `wallTopOffsetFt = -(slabIn + beamDepthIn) / 12` (flush under beam soffit).
   - Verify no `B1` beam overhangs past the exterior wall footprint without a wall below.
5. **Read ceiling/plenum bands as reference, not duplicate slabs:** A `Ceiling` datum in a Section defines clear height and structural zone depth (`levelAbove - ceiling`).

## 3. Input-to-Output Workflow for Every New Project
1. Read `docs/guidelines/grids-guideline-template.csv` and `docs/guidelines/levels-guideline-template.csv` as rules.
2. Measure the **new** project's own calibrated plans & sections (never copy another project's CSV values).
3. Export the **new** project's `<project>-grids.csv` and `<project>-levels.csv` via `GET /api/projects/{projectId}/grids-levels/export` (saved under `%LOCALAPPDATA%\Beamforge\guidelines\`).
4. Review the spreadsheet in Excel/Sheets (checking bay spacings, metric-to-imperial conversions, split-level drops, and `FootingsAllowed = false` on upper floors) **before** clicking `3. Approve Overlay` and `4. Think & Build in Revit`.
5. Keep any project-specific exceptions in that project's own export folder; promote **only generalizable rules** back into `docs/guidelines/` and `lessons-learned.md`.
