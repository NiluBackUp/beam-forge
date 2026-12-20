# Dada Phase 2 Architecture Spec (2026-12-20, compacted)

Photo reference: cast concrete balcony, curved corner parapet with raised
curved end fin, cantilever slab, green safety netting during construction,
recessed sliding opening behind, exposed concrete finish, tie holes visible.
Model implication: balcony = cantilever slab extension + solid parapet wall
with curved corner + end fin, railing/netting above parapet to code height.

## 1. Balconies and deck slabs
- Slab extends outward where plan says deck/balcony, cantilever beams support.
- Material finishes per input study, edge profile from section.
- Parapet solid concrete where drawn, curved corners preserved, not squared.
- Railings around boundary, about 50% coverage rule from Dada data:
  parameter railingCoveragePct, default from input, selector if unclear.
- Sliding curtain wall/glazing at balcony opening from family library.

## 2. Windows, curtain walls, louvers
- Import families from project family environment when needed in workflow.
- Louvers/veneer screens where input shows them.
- Pattern-based curtain wall generated from input parameters (grid spacing,
  mullion type, panel type), boolean openings where needed.
- Exterior windows flipped outward, interior doors swing into room,
  swing derived from drawing arc, asserted in read-back.

## 3. Sections and clash review (mandatory loop)
- Section views created per input floor plan section marks.
- Section/3D bounding boxes adjusted to detail area.
- Auto-mark improper sections: overlaps, clashes, weird edge conditions,
  walls meeting abruptly.
- Exterior finish smooth: walls sliced between columns, columns visible,
  walls never through-and-through.
- User checks sections, marks flaws, RFI generated per flaw.

## 4. Roofs
- Gabled/sloped per input roof data. Edge slope control per edge A/B/C:
  slope on/off per edge gives hip/gable/flat outcomes, flat when all off.
- Slope angle from input/section, selector if unclear.

## 5. Floor loop and beam/slab rule
- Loop all floor plans till complete, user gate each floor.
- No beam from level below cuts slab above. Beam attached to slab base,
  top seated under slab, zero overlap, bbox proven.

## 6. Architecture families (after structure approved)
- Tables, chairs, beds, sofa, kitchen oven/fridge, faucets, WC, wash basin.
- Room logic: bedroom bed, living sofa+table, kitchen equipment, bath WC+basin.
- Families from architectural detailing if found, else library defaults,
  placed at input plan proximity, inferred marked + approved.

## 7. Stairs detailed
- Riser/tread from input or standard calculation, example 10"/10" only if
  input says so, else code standard selector.
- Start level 0 riser, half landing at mid floor height, continue riser/tread,
  end tread on upper slab, follow drawing arrow direction.
- Landing slab half level, railing at stairwell opening boundary anti-fall.
- Entrance steps 2+ where exterior level change shown.

## 8. Site/topography
- Exterior pathways, soil topography with elevation points from input,
  material parameters, Revit Toposolid/Topography API per version.

## 9. RFI loop
- Flaws marked, RFI issued, user fills/fixes, verify, issue resolved,
  transaction closed. Sections kept for record.
- Manual Revit edits copied back to codebase model + guide.md updated so
  repeated problems do not recur next generation.

## 10. Schedules
- Door, window, wall, foundation schedules with marks + ElementId + BF_ID.
- Wall volume total from wall schedule, quantities per type/level.
- Export schedules to spreadsheet at user-chosen location, refer later.

## 11. Sheets and annotations
- Sheets auto-created in input sample order, generic default title block.
- Elevations N/S/E/W, 3D views, sections, detail plans, all floor plans,
  project scope note. No copyrightable export content.
- Annotation tags walls/doors/windows from shared project parameters,
  leader lines, no annotation clashes, text from family parameters/ElementId.
- User review, manual edits reflected back to code, guide.md pack updated.

## Reference link from Dada
Area C zone plans and elevations PDF (rdos.bc.ca) as drawing set example:
plans + elevations sheet composition reference only, contents not verified
in this chat, do not invent its data.

## Phase decision needed from Ikio
This is Phase 2 architecture + documentation. Locked plan was structure
first. Pull forward only on Ikio word, in order: balconies/railings,
sections/clash/RFI, stairs detailed, roofs, families, topography,
schedules, sheets/annotations.
