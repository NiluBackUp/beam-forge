# Room floor slab colouring and division

Rule from Ikio, 21 Dec 2026: each room floor slab must be coloured and divided per room.

- One floor slab element per pour zone, and per room where document says room, boundary following the room enclosure (wall inner faces / column faces), not one big slab for the whole floor.
- Each room slab gets a distinct colour by room type, applied as filter pattern override only, never material change so rooms read clearly in plan and 3D. Same room type keeps the same colour across floors.
- Wet areas (WC, washroom, bath) keep the depressed slab rule, 5 to 10 in below normal slab, with their own colour.
- Balcony/deck slabs separate elements, separate colour.
- Slab edges meet without overlap or gap. Validator checks room slab coverage: every room has exactly one slab, no slab crosses a wall, total slab area matches room areas within tolerance.
- Colour mapping is user-editable in setup and saved per project. Default palette to be confirmed from Ikio's reference image.

Reference images received and checked: images/04, images/05, images/06. Palette from VG filter screenshot, division by pour.
