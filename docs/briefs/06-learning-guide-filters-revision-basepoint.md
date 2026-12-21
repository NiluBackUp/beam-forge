# Learning guide update: room slabs, filters, revision clouds, base point

Written in Ikio's words, cleaned only for spelling. This is how I want it implemented on the whole thing.

## Room slabs

When you add a room slab, make sure you make all the room slabs directly from the document inputs as given. Each room floor slab must be coloured and divided like this (see images/04-slab-colored-divided-3d.jpg and images/05-slab-colored-divided-top.jpg). Use filters to mark the slabs.

The slab is divided room by room / pour by pour, every part a different colour, like L2 SLAB NORTH POUR 2.1, 2.2, 2.3, 2.4, L2 SLAB POUR LOBBY, L2 SLAB SOUTH POUR 2.1 to 2.4 in the screenshot (images/06-vg-filters-slab-overall.jpg). WASH and CMU and Beam at level 3 are also filters in that view.

## Filter categories for every element

Make sure to add a filter category for all the elements such as beams, columns, floor slabs and other structural members of the model. Colour code each into category such that they can be scheduled with marks later.

Save the filter categories in the Visual Categories under Filters. Here you can add or make a new filter and add the related elements in the model. Make sure the names of the element match the input document name of element.

Assign the pattern overrides for both Projection/Surface and Cut. Add or make a new filter for both, and save as 3D views for each structural element visible one at a time, with the filter properties separately under Views, as in the screenshots attached.

So every category gets:
- One filter, named exactly as in the input document.
- Projection/Surface pattern override with its colour.
- Cut pattern override with the same colour.
- One saved 3D view where only that category is visible (columns only, beams only, slabs only, foundations only), plus the overall view like SLAB OVERALL 3D DRAWING.
- Marks on every element so the same categories schedule later.

## Revision clouds

About revision clouds: I have attached an image of a floor plan that has red clouds marking a particular part. For example the columns, when information is not found about any element, not only columns but for beams or foundation or floor slab portions, we can use revision cloud to mark them.

Make sure to add a small section line near the revision cloud, along with a text inside revision cloud property stating what is the problem related to the section, if parameters are not found or too many overlaps and clashes found in that area.

So: missing parameter, missing information, overlap, clash = red revision cloud around that area + small section line near it + text stating the problem. Never silently guess and never silently skip.

## Project base point and survey point

This blue thing is the project base point inside Revit (images/01-project-base-point.jpg). This is also the base point as well as the base survey point of the Revit project, in Ikio's words. In Revit terms project base point and survey point are two points, read both, they may coincide in this sample.

Information related to this (images/07-project-base-point-values.jpg): Project Base Point, Shared Site, N/S 500' 0", E/W 500' 0", Elev 675' 6", Angle to True North 0.00 degrees.

Read the base point and survey point from the sample project while studying it, save the values, and set the same in the blank project before placing anything. All grids, levels and elements are placed relative to this. If base point values are not found in the input document, mark it with a revision cloud and ask, do not assume zero.

## Training order, do not change

Right now go on with whatever we are doing, making sure the AI understands the input document and successfully reads the model inside sample project. Revoke its access to sample model and ask Beamforge to make the model from scratch from the input document given.

Use this to train the model: Drive file https://drive.google.com/file/d/19o2LP5x9Wkj-1frI5qr3Eh_dNoqQYTTJ/view?usp=drivesdk (wetransfer screenshot zip, screenshots inside).
