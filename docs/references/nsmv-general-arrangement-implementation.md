# NSMV General Arrangement: Reading and Beamforge Implementation

Source PDF (Dada link, 2026-12-20):
https://www.maritime.dot.gov/sites/marad.dot.gov/files/docs/national-defense/office-ship-operations/rrf/2586/nsmv-general-arrangement-rev1.pdf

Read directly in the browser viewer 2026-12-20. Facts below are from the
drawing itself, not secondary summaries. Small compartment labels inside
the deck plans were not legible at fit-to-page size and are not transcribed;
the agent must zoom per sheet during input study, never guess a label.

## Drawing identity (title block, all sheets)
NSMV Phase 3, General Arrangement, US Maritime Administration,
HEC (Herbert Engineering Corp.), drawing 2015-017-03-01, Rev 1,
8 sheets. Drawn 19 Dec 2016, Rev 1 28 Feb 2017. Sheets 2-8 scale 1:500.

## Sheet map (verified)
1. Principal Particulars: abbreviations, characteristics, accommodations,
   general cargo, drawing index, revisions. No ship view.
2. Waterline and Outboard Profiles. Levels 01-06, Main/2nd/3rd/4th Decks,
   Tank Top. Max air draft 44 m above baseline.
3. Inboard Profiles, Port and Starboard, with deck elevations and fire
   zones FZ5 aft to FZ1 forward.
4. Plans at 05 Level and 04 Level.
5. Plans at 03 Level (plus inset plan at top of MPS) and 02 Level.
6. Plans at 01 Level and Main Deck.
7. Plans at 2nd Deck and 3rd Deck.
8. Plans at 4th Deck, Tank Top, and Inner Bottom.
No transverse sections in the set. Profiles plus deck plans only, so
Beamforge must generate its own sections at bulkheads, marked as generated.

## Datum: deck levels, mm above baseline (Sheet 3)
Tank Top 1980, 4th Deck 8100, 3rd Deck 11100, 2nd Deck 13950,
Main Deck 16800, 01 Level 19650, 02 Level 22500, 03 Level 25350,
04 Level 28200, 05 Level 31050, 06 Level 33900.
Deck-to-deck 2850 mm through the superstructure. These become Revit levels
exactly, renamed to the plan names, baseline keel as datum origin.
Note 4th Deck aft portion sits lower, about 7230, verify on sheet 8 zoom.

## Grids: frame stations (Sheets 3 and 8)
Frame scale 0 at stern (AP at 0) to about 210 toward bow, numbered every 10.
Frame spacing 750 mm over the main length, 700 mm at each end, AP to FP.
Bulkhead frame numbers printed on sheet 8 centreline, examples
15, 33, 51, 70, 90, 108, 123, 141, 159, 176, 182, 190, 194, 200.
Frames are the longitudinal grids; centreline plus port/starboard is the
transverse reference. No letter grid exists, do not invent one.
Fire zones FZ5 to FZ1 lengths 24150, 27750, 39750, 39750, 22600 mm,
summing to the 154.00 m length between perpendiculars. Fire zone is a
project parameter on every compartment and bulkhead.

## Principal particulars (Sheet 1)
Length overall 159.74 m, LBP 154.00 m, beam 27.0 m, depth to main deck
16.8 m, design draft 6.50 m, load line draft 7.25 m, scantling draft
7.50 m, displacement at load line draft 19,237 MT, diesel-electric
15,700 kW, design speed 18 knots. Accommodation: 600 cadets, 100 officers/
faculty/staff/crew single cabins, 60 additional staff double occupancy.
RoRo deck area 1,015 m2, cargo crane 35 MT at 24 m.
Imperial equivalents are printed beside metric; project unit standard
decides which set drives geometry, the other is check-only.

## How Beamforge implements this GA (same workflow, ship mode)
Workflow unchanged: Upload and Analyze, Align, Approve Overlay, Think and
Build. Ship differences are parameters and type catalogue, not new workflow.

1. Input study: split 8 sheets, classify table/profile/deck plan by the
   sheet map above. OCR title block, revision, scale, particulars.
   Match to shared/project parameters. Catalogue: bulkhead, deck,
   compartment, stair/ladder, watertight door/hatch, railing, crane,
   ramp, helideck types. Zoom each deck plan for compartment labels.
2. Datum: frames as grids at 750/700 mm spacing, AP origin, centreline,
   levels from the ABL table above. Calibration per sheet from frame
   numbers plus centreline, registration residual gate across sheets.
3. Hull envelope as reference mass/detail lines only: shell outline per
   deck from profiles and plans, curved bow/stern preserved, no invented
   hull fairing.
4. Structure per deck: transverse watertight bulkheads at their printed
   frame numbers, longitudinal bulkheads, deck slabs with openings
   (stair, hatch, RoRo, machinery casing, top of MPS), pillars at girder
   intersections, girders under deck seated zero overlap, same beam/slab
   rule as buildings.
5. Compartments as rooms with GA tags, fire zone parameter, area schedule.
6. Vertical circulation: stair towers, ladders, lifts per GA arrows,
   half landings, anti-fall railings, escape route check per fire zone.
7. Openings: watertight doors, hatches, side ramp, shell doors, windows,
   flip/swing from drawing, jamb clearance, fire/watertight rating
   parameter from input study selector.
8. Outfit after structure gate: berths, desks, galley, heads, bridge
   consoles, helideck markings, crane, lifeboat davits from library,
   inferred marked and approved.
9. Sections generated at bulkheads plus centreline longitudinal section,
   section boxes fitted, clash/RFI loop same as buildings, generated
   sections labelled as Beamforge-generated since the GA has none.
10. Schedules/sheets: compartment, door/hatch, deck area, frame/bulkhead
    schedules, GA sheets in input order, annotations with leaders.

## Accuracy rules specific to this GA
- Scale from frame spacing and dimension text, never sheet border.
- Align every deck plan by frame numbers plus centreline before overlay.
- Two deck plans share each sheet 4-8: crop per plan, separate calibration.
- Thin bulkhead lines two-branch CV, door/hatch centres at jamb midpoint.
- Five-agent voting classification only, CV coordinates locked.
- Large sheet tiling, overlapping crops, merge dedup, count per deck.
- User gate per deck, flaws by frame/deck, example Frame 120 Main Deck.

## Honest limits
Revit is building BIM, not shipbuilding CAD. Hull surface, shell expansion,
stability, ABS class rules, piping/electrical systems are out of Phase 1.
Beamforge GA mode is an arrangement model: decks, bulkheads, compartments,
structure grid, outfit, schedules, sheets. Naval calculations stay in
specialist tools, values recorded as parameters only.
