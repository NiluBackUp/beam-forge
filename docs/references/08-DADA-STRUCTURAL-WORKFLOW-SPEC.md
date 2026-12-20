# Beamforge Structural Workflow Spec (Dada, 2026-12-20, compacted)

Source: Dada voice messages 14:12 IST, rewritten as structured design.
Conflicts with locked Beamforge rules are flagged at the end, not silently merged.

## 0. Training boundary
- Sample project Revit file was training/reference only. Access revoked.
- Production input is user PDF/document set + shared parameter text file.
- Never copy sample project elements; recreate from input data + parameters.

## 1. Shared parameters to project parameters
1. Prompt user for shared parameter file location/access.
2. Read shared parameter definitions from text file.
3. Bind as project parameters in current project, categories:
   columns, beams, foundations, floors/slabs, roofs, walls, doors, windows, grids, levels.
4. Every created element gets: ElementId (Revit), BF_ID, type mark, schedule-ready parameters.
5. Missing parameter for an input element: prompt user, never invent silently.

## 2. Input document study (before any modelling)
- Read all PDF pages: plans, sections, elevations, schedules, notes.
- Match every input item to project parameters:
  columns, foundations, beams, slabs, roofs, walls, finishes, doors, windows.
- Build type catalogue from input: column types C1/C2/C3..., beam types,
  floor types, floor finishes, wall finishes, foundation types F1/F2...,
  door types D1/D2..., window types.
- Save catalogue inside project for reuse. Ambiguity: user selector.

## 3. Datum first: grids, then levels
- Grids imported exactly from input: count horizontal + vertical axes,
  spacing, names (1,2,3... / A,B,C...). Verify against all PDF sheets.
- Levels: same count as input, exact heights, renamed to adjacent floor plan
  names (Ground Floor, First Floor...). No extra or missing levels.

## 4. Foundations
- Attached directly to column bottoms, grid-point aligned.
- F1: pile foundation, parameters from input study.
- F2: rectangular/square footing, width/depth in Edit Type properties.
- Foundation type per column from input; concrete/steel column material noted.

## 5. Columns
- Placed at grid intersections per input column study (C1/C2/C3 types).
- Type parameters: size, material (concrete/steel), base/top level, offsets.
- Tagged, type-marked, schedule-ready.
- Copy ground floor columns to next floor; exterior columns extend up,
  aligned, checked against upper openings.

## 6. Beams
- Interconnected members on rectangular grid lines, columns as edges/nodes.
- Type parameters: width/depth from input (example 100x200 mm, or 10"x20").
- Square beam width = column face width (example 10").
- Beam edge flipped from centreline to column edge line: flush exterior face,
  plain finish outside. No overhang past exterior line.
- Beam top seated under slab: slab thickness from exact FloorType,
  zero beam/slab overlap.

## 7. Walls
- Exterior 10", cast-in-place concrete default.
- Interior 5", gypsum board / metal stud partition default.
- Exterior wall location line: core face exterior, smooth intersections
  with columns and beams.
- Walls sliced between columns, never overlapping column volume.
- Wall types/finishes from input detail lines and parameters.

## 8. Slabs and room floors
- Room-wise slab script: living, bedroom, toilet, WC enclosed per room
  boundaries from input parameters.
- Ground floor slab added; wet areas (bath/WC) depressed 5-10" below
  normal slab level for water retention/drainage.
- Floor finishes per room type from catalogue.
- Next floor slab encloses rooms of that floor; stair opening owned by stair.

## 9. User check gate per floor (mandatory)
After ground floor walls/columns/beams placed:
1. Prompt user to check design in Revit.
2. Satisfied: proceed to next floor.
3. Not satisfied: user names wrong columns, wall intersections, beam layout,
   by grid reference (example grid 2 x B area).
4. AI analyses named area, user edits in real time inside Revit.
5. Proceed only with user-approved model. Repeat gate every floor.

## 10. Upper floors
- Add floor plan level, slab script runs, room slabs defined.
- Copy columns up, partition + exterior walls, openings as needed.
- Doors/windows auto-placed from input: default D1/D2 doors, window types
  from user library / Revit API docs families.
- Hosted openings: jamb clearance, head height, swing from drawing arc.

## 11. Identity and schedules
- Every element: Revit ElementId + BF_ID (floor-scoped) + type mark.
- Parameters complete enough for schedules: type, size, material, level, grid ref.
- Read-back verification after each floor before user gate.

## Conflicts to resolve with Dada (do not silently change locked rules)
1. Window codes: Dada says W1/W2 windows. Beamforge locked W1/W2 = walls,
   WIN1/WIN2/WIN3 = windows. Keep Beamforge codes, map Dada W1->WIN1 in input study.
2. Roofs and finishes: Dada includes now. Beamforge Phase 1 structure only,
   architecture/finishes Phase 2. Needs Ikio decision to pull forward.
3. Wet-area slab depression 5-10": new rule, add as parameter, default off
   until input study confirms per project.
4. Shared parameter file as source: new input. Bind read-only definitions,
   never overwrite user parameter file.
5. Real-time edit by grid reference: implement as selector + parameter patch
   confirmation, never arbitrary AI code execution.
