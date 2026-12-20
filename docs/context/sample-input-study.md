# Sample Project Input Study (Training Reference Only)

> **Access & IP Rule:** The external sample package (`sampleInputData.pdf`,
> `sampleInputProject.rvt` — Autodesk Revit Basic Sample Project) is for
> **workflow & schema study only**. Never copy its Revit elements into Beamforge
> fixtures or builds, and never store absolute personal paths in committed docs.

## 1. Sheet Inventory (16 Pages, `1123 × 794 pt` Landscape)

| Page | Sheet | Content | Structural Study Value |
|---:|---|---|---|
| 1 | — | Interior 3D perspective | Shows cylindrical concrete pier (`C2` archetype), dark overhead beam, curtain-wall wing |
| 2 | — | East elevation (`A–G`) | Shows sloped site, carport, rainwater tanks, level datums |
| 3 | — | South elevation (`7–1`) | Confirms window/door heights & roof line alignment |
| 4 | — | North/rear elevation (`1–7`) | Confirms grade cut & basement/foundation transition |
| 5 | — | West elevation (`A–G`) | Confirms gable end & observation deck framing |
| 6 | — | Level 1 Floor Plan (`1:100`) | Grids `1–7`, `A–G`, split-level Living drop (`-550 mm`), rooms `101–106B` |
| 7 | — | Level 2 Floor Plan (`1:100`) | Grids `1–7`, `A–F`, bedrooms `202/204/206`, baths `203/205/207`, Entry `201`, Deck |
| 8 | — | Site Plan | Property bearings, site orientation, roof footprint |
| 9–10 | — | Longitudinal & Cross Sections | Confirms floor-to-floor heights & stair rise |
| 11 | `A102` | Combined Plans Sheet | Both Level 1 & Level 2 with title block & Room Legends |
| 12 | `A001` | Title Sheet | Project metadata & Revit "How do I" topic table |
| 13 | `A101` | Site Plan Sheet | Planting schedule (out of Structure Phase 1 scope) |
| 14 | `A103` | South & Longitudinal Section | Verifies datums across sheets |
| 15 | `A104` | West, Building Section & Details `3–6` | **Key structural sheet:** Wall/Roof, Floor/Wall, Foundation Details |
| 16 | `A105` | East & Stair Sections (`1`, `4`) | **Key stair sheet:** Exact riser/landing/guard geometry between `0` and `3000 mm` |

## 2. Datum Verification Across Sheets (Metric → US Imperial)

### Grids
- **Numbered axis (`1–7`):** `6` equal bays × `3000 mm` = **`18,000 mm`** (`9'-10⅛"` per bay, `59'-0¾"` total)
- **Lettered axis (`A–F` / `G`):**
  - `A–B`: `3000 mm` (`9'-10⅛"`)
  - `B–C`: `3000 mm` (`9'-10⅛"`)
  - `C–D`: `3000 mm` (`9'-10⅛"`)
  - `D–E`: `3000 mm` (`9'-10⅛"`)
  - `E–F`: `6000 mm` (`19'-8¼"`) — note double-span bay!
  - `G`: Deck/overhang reference axis on Level 1 elevations/plans.

### Levels
| Sheet Label | Metric Elevation | US Imperial Equivalent | Beamforge Rule Learned |
|---|---:|---:|---|
| `Foundation` | `-800 mm` | `-2'-7½"` | Below-grade pad/strip footing datum |
| `Level 1 Living Rm` | `-550 mm` | `-1'-9⅝"` | **Split-level slab drop** — never assume single flat ground slab |
| `Level 1` | `0 mm` | `0'-0"` | Main ground datum |
| `Ceiling` | `2700 mm` | `8'-10⁵⁄₁₆"` | `300 mm` (`~11.8"`) structural/plenum band below Level 2 |
| `Level 2` | `3000 mm` | `9'-10⅛"` | Upper floor datum (zero footings!) |
| `Roof Line` | `6000 mm` | `19'-8¼"` | Upper roof/parapet datum (Phase 2 catalogue only) |

## 3. Structural Patterns Learned for Beamforge Input Study
1. **Always check units first:** Real multi-sheet PDFs may be **metric (mm)** even when the Revit target template is US Imperial (`ft-in`). Convert explicitly and never assume `px/ft` without calibration.
2. **Multi-sheet cross-verification beats single-plan extraction:** Grid spacing (`3000` vs `6000 mm`) and level elevations must be verified across **both** Plans (`A102`) and Sections (`A103–A105`).
3. **Catalogue before modelling (Phase 1 vs Phase 2):** Record distinct types (`C1` rectangular / `C2` cylindrical pier, `F1` pile / `F2` pad footing, `W1` exterior / `W2` interior, `S1` standard / sunken slab) and keep **roofs, curtain walls, finishes, and planting schedules** in the catalogue only — do **not** build them until Architecture Phase 2 is explicitly requested.
4. **Reference marks:** `<46>` window/opening tags appear repeatedly around Level 1 & Level 2 — map input tags cleanly to Beamforge's short codes (`WIN1/WIN2/WIN3`, `D1/D2/D3`) without overwriting `W1/W2` wall codes.
5. **Visual critique matters:** Multi-angle 3D captures (`NE/SE/SW/NW/Top`) catch split-level drops, beam/slab overlap, and overhanging beams immediately after build.

## 4. High-Resolution Sheet Audit (`Pages 6, 7, 15, 16`)

### Openings & Room Areas (Sheet `A102`, Pages 6–7)
- **Level 1 (`Page 6`):**
  - Doors: `103` (Hall→Mech), `104` (Hall→Bath), `105` (Hall→Laundry/Stair), `106A`/`106B` (Living→South Deck double doors).
  - Windows/glazing: `8 × <46>` (`4` east + `4` west along Living Room wing `C–F`).
  - Legend areas: `Kitchen & Dining 73 m²`, `Living 70 m²`, `Hall 24 m²`.
- **Level 2 (`Page 7`):**
  - Doors: `201A` (Entry Bridge north), `201B` (Entry→Observation Deck), `202` (Bed), `203` (Bath), `204` (Bed), `205` (Bath), `206A` (Master Bed), `206B` (Master→West Deck), `208A`/`208B` (Linen double doors).
  - Windows: `6 × <46>` (`3` north along `A`, `3` south along `C`).
  - Legend areas: `Entry Hall 30 m²`, `Master Bedroom 27 m²`, `Bedroom 204 14 m²`, `Bedroom 202 14 m²`.

### Structural Section Details (`A104` Page 15 & `A105` Page 16)
- **Detail 4 (Wall–Roof):** Sloped gable roof meeting Grid `A` exterior wall at `Roof Line 6000 mm` (Phase 2 catalogue only).
- **Detail 5 (Floor–Wall):** **`300 mm` (`~11.8"`) structural floor/ceiling band** between `Ceiling 2700` and `Level 2 3000` — confirms Beamforge's flush stack (`wall top -> beam soffit -> slab bottom -> upper level top`).
- **Detail 6 (Foundation) & Wall Section 3:** Perimeter wall footing down to `-800 mm` (`-2'-7½"`), with sunken `Level 1 Living Rm` slab at `-550 mm` (`-1'-9⅝"`).
- **Sheet `A105` (Main Stair Detail):** Two-flight **landing stair** between Grids `A`–`C` (`6000 mm`) at Grid `6–7`, rising `0 -> 3000 mm` (~`17` risers × `~176 mm / 6.9"`). Beamforge currently supports single straight runs (`StairsRun.CreateStraightRun`) — landing stairs are logged as a Phase 2 enhancement.

## 5. Live Online Vision Critique Benchmark (`capture-and-review.ps1`)

Tested live on rendered `1400 px` PNGs of `sampleInputData.pdf` (logged to `%LOCALAPPDATA%\Beamforge\training\visual-critique.jsonl`):

| Provider & Model | Sheet | Real Issues Caught | Hallucinations / False Positives Caught |
|---|---|---|---|
| **Groq** `qwen/qwen3.8-27b` | Page 6 (L1) | Spotted `Grid 4` non-junction & Kitchen→Hall open transition | Called diagonal **roof overhang** a disconnected wall; swapped door IDs (`103`/`104`) |
| **Groq** `qwen/qwen3.8-27b` | Page 7 (L2) | Correctly flagged `Walking bridge` & cantilevered `West Deck` | Claimed `Linen` (`208A/208B`) was open to `Bath 205` (actually walled off!) |
| **Gemini** `gemini-3.5-flash-lite` | Page 6 (L1) | Correctly flagged Kitchen→Outdoor Dining transition check | Cited **`C-5 / D-5`** (Living east wall is actually on **`Grid 7`**, not `Grid 5`) |

## 6. Beamforge Capability Gap Matrix Exposed by This PDF
| Real Multi-Sheet PDF Feature | Current Beamforge State | Lesson / Action |
|---|---|---|
| Saturated Room Legend color fills | Grayscale poché CV vulnerable to mid-lum colored fills | Strip/mask high-saturation pixels before wall poché thresholding |
| Split-level slabs (`-550 mm` drop) | Single slab elevation per floor | Add per-slab `elevationOffsetFt` support during multi-sheet import |
| Curtain-wall diagonal glazing (`<46>` × 8) | Excluded by Phase 1 scope | Filter diagonal thin glazing lines so CV never promotes mullions to walls |
| Two-flight landing stair (`A105`) | Straight-run only (`CreateStraightRun`) | Add `StairsLanding` + second run support in future stair upgrade |
| Open Decks / Observation Deck / Bridge | Filtered when no door opens onto them | Never copy `Observation Deck` / `Outdoor Dining` / `Bridge` as enclosed interior rooms |
| Full-sheet vision QA accuracy | ~50% false-positive grid references without locked IDs | Keep vision critiques **advisory only**; always anchor AI to locked CV IDs & pixel coords |

