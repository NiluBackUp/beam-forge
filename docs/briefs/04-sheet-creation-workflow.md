# Beamforge sheet creation workflow

For the Documentation agent. Status: deferred-phase-2 until Ikio explicitly opens Phase 2, except the sheet plan can be previewed read-only.

## Workflow: Setup, Run, Update

### 01 Setup, once per project
- Pick sheet template/title block from the project, sheet size, numbering scheme, naming scheme.
- Pick which views go on sheets: floor plans per level, elevations north/south/east/west, sections, 3D views (right/left/top), schedules.
- Pick schedule definitions: door, window, aluminium items, wall volume, foundation, column, beam. Columns come from type/instance parameters and BF_ID.
- Save setup in SQLite per project. Setup is user-confirmed, never guessed.

### 02 Run
- Create views first if missing: plan per level, elevations, sections at marked cut lines, 3D views. Section boxes adjusted to the detail being shown; improper geometry (overlaps, clashes, weird edges) marked for the Validator/RFI list.
- Create sheets in input-sample order, place views without overlap, viewport titles on.
- Generate schedules from placed model elements only, read back by BF_ID: mark, type, size, quantity, level, location, specification. Aluminium sheet: every aluminium item on one sheet.
- Annotate: tags for walls, doors, windows from shared/project parameters, leader lines, annotation bounding-box clash check, shift or leader until clean.
- Report: sheets created, views placed, schedule rows, annotation clashes fixed vs flagged. Counts from Revit read-back only.

### 03 Update
- When the model changes, rerun. Sheets and schedules refresh from the model; numbers are never hand-edited.
- Elements deleted from the model disappear from schedules. New BF_ID elements appear. Renamed levels/views update sheet names.
- Second run with no model change creates 0 new sheets/views and changes 0 rows. Same dedup proof as the builder.

## Rules
- Nothing on a sheet that is not in the model. Planned-only elements stay out.
- No copyrightable exports. Generic default sheet if the project has no title block.
- User reviews sheets; discrepancies fixed in the model, then Update, never patched on the sheet.
- Export schedules to spreadsheet at a user-defined location on request.
