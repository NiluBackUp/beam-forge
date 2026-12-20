# BEAMFORGE combined brief

Compiled from Ikio's messages, 20 Dec 2026. "Rivet" = Autodesk Revit, Revit API in C# (.NET), pyRevit extension.

## 1. Project brief: PDF floor plan to structural and architectural model

### Phase 0: Setup
1. On launch, ask the unit standard (US imperial, imperial or metric). Load the matching Revit template. Take every door, window, wall, column, beam, slab, stair and room tag family only from that template or project. Never create geometry from scratch when a family exists.
2. Ask number of storeys and floor-to-floor height. Create Levels from those inputs.
3. Ask for the ground floor PDF, link/import it on Level 1 as underlay.

### Phase 1: Read the PDF
1. Extract vector lines, text and symbols. If scanned, OCR + line detection.
2. Scale using a known dimension or user-picked reference.
3. Detect wall centrelines, exterior vs interior walls, door/window symbols, room labels with coordinates.
4. Preview everything detected, user corrects before anything is built.

### Phase 2: Ground floor build, in order
1. Foundation slab at ground level.
2. Columns at every wall corner and junction. Size from exterior wall thickness: 10 in wall = 10x10 in column.
3. Walls between columns. Exterior 10 in, interior 5 in. Each wall ends on the face of the column, not its centre.
4. Rooms: every enclosed area becomes a Room, named from PDF text, room tag placed.
5. Doors: interior rooms get wooden doors, 7 ft head height, inserted into host wall at PDF point.
6. Windows: exterior walls only, PDF positions, same 4 ft sill height everywhere.
7. Beams along tops of columns at storey height.
8. Floor slab on top of beams.

### Phase 3: Validation after every phase
- Doors must not overlap each other, windows, columns or wall ends. Move or flag.
- Every wall starts and ends on a column face.
- Every room enclosed and has a door.
- Report warnings before moving on.

### Phase 4: First floor
Ask first floor PDF. Copy exterior walls and columns up. Interior walls from new PDF, 5 in. Repeat rooms, doors, windows (from new PDF), validation, beams, top slab.

### Phase 5: Staircase
Read stair provision/opening in PDF. Stair from ground floor to first floor slab, cut slab opening to match.

### Rules
- Transactions for every change, user can undo a phase.
- Each phase a separate class (PdfReader, ColumnPlacer, WallBuilder, RoomCreator, DoorPlacer, etc.).
- Place from PDF coordinates, never hard-coded values.
- Log every placed and skipped element.
- Hardest part: reliably reading the PDF, especially door swings and room labels. Vector PDF far easier than scan; decide early which to support.

## 2. UI and architecture addendum

### Add-in or standalone
- Revit add-in (recommended): dockable panel + ribbon tab inside Revit. Revit provides UI, views, family loading. Families, types, views from the open project.
- Standalone: own window imitating Revit. Cannot read .rfa directly; needs headless Revit or Autodesk Platform Services, slower and more complex.
- Suggestion: add-in with custom BEAMFORGE workspace window (WPF) mirroring Revit layout, own branding, not pixel-for-pixel copy (trademark).

### Shell layout
- Top: ribbon tabs Import, Structure, Openings, Rooms, Stair, Validate.
- Left: Project Browser tree (Levels, Views, Families, Rooms) + Properties panel.
- Centre: viewport with Plan, Top, Left, Right, Back, 3D switcher. In add-in these are real Revit views, created automatically per level.
- Bottom: Documents tray, PDFs/floor plans loaded, one per level; click sets underlay.
- Right/bottom status bar: validation and clash log with click-to-zoom.

### Family and type mapping
Scan project/template for wall, column, beam, slab, door, window, stair, room tag types; build mapping table (exterior wall 10 in maps to 10x10 column, interior 5 in own type). Missing type: ask user to pick/load. Mapping editable in UI, saved per unit standard.

### Clash and annotation control
- Geometry clash pass after each phase (walls vs columns, doors vs windows, doors vs beams) using Revit intersection filters, auto-nudge where safe.
- Room tags at room centre; bounding-box test vs each other and walls; shift or leader if overlap. Same for dimensions/annotations.
- Nothing placed without clash check; unfixable goes to log.

## 3. Core workflow (Ikio's words, cleaned)

PDF input, reader reads it, understands column and wall placement. Columns marked as points, walls as centrelines. Import as detail lines into a .dyn file, open in Dynamo. Define outer walls as exterior walls, named W1. Columns set up from points. Height and width inputs for columns and walls reflect in Revit. Exterior first, interior later; system must understand interior vs exterior difference. Column width matches wall width. Height input reflects in Revit.

Interior walls smaller: exterior 10 in, interior partition 5 in. Edit Type fully modifiable: column 10x10 in, exterior wall 10 in. Heights: exterior walls, columns, partition walls same for now, Level 0 to Level 1, project default levels.

## 4. Placement rules and fixes

- Every wall flipped so brick side faces exterior, core face exterior.
- Exterior windows/doors flipped facing exterior side.
- Ground floor beams at Level 2, no start/end offset.
- Walls end at column faces at corners; column base attached to top of footing.
- Beams at every column intersection; interior wall tops attach to bottom of beams.
- Every column must have a foundation beneath it. Column base attached to foundation top, column top to Level 2.
- Walls must not clash/go over columns. Walls break/slice at column faces, columns visible, walls end at side faces.
- Windows must not clash with columns/structural elements; reposition if they do.
- Beams must interconnect over column tops, forming a rectangular grid, touching each column end to end. Exterior and interior walls have beams above their tops; walls connect to beam bottoms.
- Interior doors must not merge with walls; door opening visible, doors flipped in place. Same for windows.
- No walls blocking rooms / making rooms inaccessible. Potential blockage walls marked red, ask user confirm keep or delete before cleanup.
- Recheck plan for missing partition walls against reference image.
- Rework beam system properly; it is crucial.

## 5. Learning / training stage

Input document: engineering drawings with elevations, floor plans, parameters for columns, beams, wall types, foundations, sections. Analyse PDFs, extract parameters, make JSON files for fully fledged building design from the pyRevit extension. Sample project data contains the exact model from the input document; study it and learn exactly how it is modelled. Then access to sample project is revoked; given only the input document, rebuild the exact model in a blank Revit project. Ask if anything needed; mark problems before proceeding.

Connect column to column parameters, beam to beam, wall to wall, roof to roof, slab to floor slab, foundation to foundation. Create JSON from family type parameters in folders. Use those families to recreate the model. After studying, report element IDs, JSON formats and understanding, then test in blank project.

## 6. Rebuild stage (after training)

Access shared parameters, use as project parameters from the text file at the location. Prompt user that shared parameter access is needed. This creates family instances with project parameter access. Read PDF input, match with project parameters: columns, foundations, beams, slabs, roofs, etc. Create family categories: column types, beam types, floor types, floor finishes, wall finishes; save for project use.

Import grids exactly as project data; match PDF for grid count on horizontal and vertical axes. Create levels matching input PDF count, heights and names adjacent to floor plans. Place columns at grid points per input column study (C1, C2, C3 types).

Foundations attached directly to column bottoms. Foundation types defined: F1 pile foundations with parameters from input study; F2 rectangular/square footing with width/depth in Edit Type. Columns concrete or steel. Beams interconnect columns in rectangular grid; beam type parameters, e.g. depth 200 width 100, or 10 in wide 20 in deep; square beams sized from column face (column 10 in, beam width 10 in). Beam edge flipped from centreline to column edge line for plain exterior finish.

Walls: exterior 10 in, interior 5 in. Exterior default cast-in-place concrete, interior gypsum board / metal stud partition. Exterior walls at core face exterior for smooth intersections. Walls sliced so they do not overlap columns.

After ground floor walls/columns/beams, prompt user to check design. If not satisfied, user mentions wrong columns, wall intersections, beam layout by grid reference (e.g. grid 2 x B); AI analyses and lets user edit in real time in Revit. Proceed with user-defined model.

Next: floor slab at Level 2, automatic slab script enclosing rooms (living, bedroom, toilet, WC) from input parameters. Room slabs defined; washroom/WC slab depressed 5 to 10 in below normal slab for water retention. Copy columns ground to first floor (Level 0 to Level 1 or as named). Every element has element ID, parameter and type mark for schedules. Doors/windows automatic from input data, default D1, D2, W1, W2 from user library / Revit API docs. Continue partition and exterior walls, wall openings for Level 2.

## 7. Upper floors, balcony, railings, curtain walls, sections, roof

Second floor slab extendable portions: deck/balcony extensions with material finishes per input. Railings around boundaries, about 50% coverage as per provided data. Import window/curtain wall libraries, louvres, whenever needed from family environment. User checks outcomes; sectional views created per floor plan input; section boxes adjusted to view details. Mark sections not according to input. Bounding box focused on improper geometry: overlaps, clashes, weird edge conditions. Exterior finish smooth, walls/columns sliced, columns visible. Flip doors/windows correctly. Pattern-based curtain wall Boolean family from input parameters if needed. Manual user changes in Revit copied back to codebase model; make guides so repeated problems do not recur.

Roofs: gabled/sloped per input. Control slope per edge: e.g. sides A, B, C; AB sloped, C not = 3-faced roof; all slopes off = flat roof in Edit Parameters. Loop all floor plans. Beams from level below must not cut top floor slab; beams attached at base of floor slab.

Architecture families after structure: tables, chairs, beds (bedroom bed, living sofa+table, kitchen oven/fridge), faucets, toilet/WC, wash basins. Import families found in architectural detailing, place in good proximity to plan. Then RFIs and finishes. Fix sections: walls meeting abruptly, sectional 3D views.

Stairs: riser/tread, 10 in / 10 in or standards from internet; 18, 12, 7 or 2 steps as needed; landing at mid floor height per input; Level 0 to Level 1, half landing, continue to Level 2, follow arrow, end with tread on second floor slab. Railings where stair ends, boundary to prevent fall. Balconies: sliding curtain walls, cantilevered beam extension per input. Exterior pathways: topography with elevation points via Revit API, soil topography with material parameters.

User checks full detail; flaws/RFIs fixed by user, check, issue resolved, transaction closed, keep sections.

## 8. Schedules and sheets

After issues resolved, mark model transaction complete. Schedule creation: quantity parameters for windows, doors, walls, foundations; door/window schedule inputs from web standards; wall volume from wall schedule; foundation schedule with mark; doors/windows with mark and element ID in database. Export schedules to spreadsheet format at user-defined location for later reference.

Sheets automatic, arranged as input sample: elevations north/south/east/west, 3D right/left/top views, sections as detail plans, project scope. No copyrightable exports. Rough views of all sections, details, ground/first/third/all floors, properly annotated. Annotation tags for walls, doors, windows using shared project parameters; clean, no clashes, leader lines, text exported from family parameters / element ID. User reviews; discrepancies modified in Revit reflected in code. Make guide.md pack for future reference. All level floor plans in sheets, generic default sheet with all building model data.
