# Image context index, checked thoroughly 21 Dec 2026

Every image Ikio sent, what it actually shows, and what Beamforge must learn from it. Do not guess beyond this.

## 01-project-base-point.jpg
3D underside/corner view of structural frame: columns, beams, slab edges, footings along perimeter. Blue project base point symbol sits at corner footing area, bottom centre. Ikio: "This blue thing is the project base point inside revit", also base survey point of the project.
Learn: base point is at building corner origin in this sample, not centre. Read its position from sample, build relative to it. Frame shows footings under perimeter columns, beams interconnecting.

## 02-column-footing-beam.jpg
Front view, single isolated column: footing block at bottom, green patterned column shaft, beam/block at top, column base on footing top, column top meeting beam. ViewCube FRONT.
Learn: category isolation example, one structural element visible at a time. Column colour/pattern distinct from footing and beam, filter marking. Base attached to footing top, never floating, never through footing.

## 03-frame-two-columns-beam.jpg
3D isolated frame: two green columns, each on rectangular footing, one beam spanning across column tops, beam ends flush near column faces.
Learn: beams interconnect columns end to end over column tops, rectangular grid logic. Every column has foundation. Isolation view style for structural category checking.

## 04-slab-colored-divided-3d.jpg
3D top view of full floor slab divided into large coloured pour zones: teal, purple, salmon, olive, orange, mint, red, lavender. Zones subdivided by lines, columns and edge beams visible through/above slab, small upstands/railings. Diagonal lines in some zones are slab subdivision/span lines.
Learn: slab division is by pour zone, not only by room. Each pour is separate Floor element, own filter, own colour. Room slabs and pour slabs both follow document inputs, names from document. This is the coloured divided look Ikio wants.

## 05-slab-colored-divided-top.jpg
Top plan view of same slab, ViewCube TOP, north up. Pour zones read clearly as rectangles, subdivisions inside zones, diagonal lines in teal, salmon and red zones.
Learn: plan readability check. Validator uses this: every zone covered exactly once, no overlap, no gap, total area matches. Colour per pour stays same in 3D and plan.

## 06-vg-filters-slab-overall.jpg
Visibility/Graphic Overrides dialog for 3D View: SLAB OVERALL 3D DRAWING, Filters tab. Filters listed: WASH (enabled, visibility unchecked, so hidden in this view), Beam at level 3, CMU, L2 SLAB NORTH POUR 2.1, 2.2, 2.3, 2.4, L2 SLAB POUR LOBBY, L2 SLAB SOUTH POUR 2.1, 2.2, 2.3, 2.4. Each slab pour filter has Projection/Surface pattern colour and Cut pattern colour, same colour both. Halftone unchecked. Add, Remove, Up, Down, Edit/New buttons. Note: "All document filters are defined and modified here".
Learn: exact filter naming from document, L2 level, NORTH/SOUTH, POUR number, LOBBY. WASH is wet area filter, hidden in slab overall view. Beam and CMU are separate category filters in same view. Filter order matters, top wins. Pattern overrides for both Projection/Surface and Cut, as Ikio said.

## 07-project-base-point-values.jpg
Close 3D view, project base point selected, blue symbol with axes near column base on slab. Text: Project Base Point, Shared Site, N/S 500' 0", E/W 500' 0", Elev 675' 6", Angle to True North 0.00 degrees. ThinkVision monitor, Workset1.
Learn: exact values to read and log from sample. Shared Site means shared coordinates in use. Never move silently, never invent. Missing values get revision cloud plus RFI.

## Corrections to earlier wording
- Slab colouring is pour-zone division first, room division where document says room. Both from document inputs.
- WASH filter exists but visibility off in slab overall view. Do not force it visible everywhere.
- Base point in sample is corner origin with shared site values above, not default zero.
- No revision cloud image was among these 7. Revision cloud rule is from Ikio's text, red clouds on floor plan marking problem area.
