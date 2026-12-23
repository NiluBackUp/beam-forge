# Winery Client Study — Platinum Bench Winery (2026-12-23)

Status: **Intake and study complete. Build is HELD.**
The Drive PDF was downloaded to a temp folder only. It is not copied into the repo.
Study used offline tools only (`BEAMFORGE_STANDALONE` client rule: no external AI).
Constructability gate has NOT passed yet because key data is missing, and Ikio has not approved an overlay.

## 1. Source and intake
- Project: Platinum Bench Winery, 4120 Black Sage Road, Oliver, BC.
- Set: architectural zoning set, revision 1, dated 2022.06.26, **"SUBMIT FOR ZONING"**. Not issued for construction.
- PDF: **13 pages**, verified by offline page renderer and text extraction.
- Offline intake run: `ar_20261222221544_cd4eaf` (Windows OCR + offline classifier).
- Evidence: `verify-studies-20261223/winery_intake_register.json` (raw auto-classifier output) and `winery_page_roles.json` (corrected register).
- Page previews (rendered from intake): `verify-studies-20261223/winery_previews/`.

### Page-role register (every page assigned)

| Page | Sheet | Drawing title | Required category | Register role | Note |
|---|---|---|---|---|---|
| 1 | A001 | Cover sheet / project info / drawing list | Reference | `reference` | Cover. |
| 2 | A002 | Site Plan | Reference | `reference` | Site topology source; not a floor. |
| 3 | A003 | General Notes 1 | Reference | `reference` | Auto said `ground_plan` 0.65; corrected. |
| 4 | A004 | General Notes 2 | Reference | `reference` | Generic HVAC/Electrical/Plumbing notes. |
| 5 | A005 | General Notes 3 | Reference | `reference` | Auto said `ground_plan` 0.65; corrected. |
| 6 | A100 | Level 1 - Winery - Floor Plan | Ground | `ground_plan` | Winery production level. |
| 7 | A101 | Level 2 - Tasting / Bakery - Floor Plan | First | `first_floor_plan` | Auto said `upper_plan`; corrected to First. |
| 8 | A102 | Level 3 - Living - Floor Plan | First (upper floor) | `second_floor_plan` | Existing classifier upper-floor role for Level 3. |
| 9 | A103 | Roof Plan | Reference | `reference` | Auto said `upper_plan`; corrected. Roof plan is not a floor. |
| 10 | A200 | East Elevation | Elevation | `elevation` | Front elevation. |
| 11 | A201 | West Elevation | Elevation | `elevation` | Drawing title says West; title block says East (sheet error). |
| 12 | A202 | North Elevation | Elevation | `elevation` | Side elevation. |
| 13 | A203 | South Elevation | Elevation | `elevation` | Side elevation. |

Counts: Ground 1, First 1, upper floor (`second_floor_plan`) 1, Elevation 4, Reference 6. Foundation 0, Section 0, Schedule 0, Ignore 0.

Auto-classifier errors corrected: A003 and A005 (notes read as rooms) and A103 (roof plan read as upper floor). A101 was generic `upper_plan` and is now First.

## 2. Project facts from the set
- Mixed use: winery, bakery, residential. Zoning AG1. Building form: 2 storeys + walk-out basement.
- Gross floor area proposed: Level 1 Winery 2784 ft² / 259 m²; Level 2 Tasting/Bakery 2784 ft² / 259 m²; Level 3 Living 2911 ft² / 271 m². Existing: 2016 ft² / 187 m².
- Site: Lot 2, Plan KAP30096, 13 acres / 5.28 ha, Black Sage Road and Kilback Road frontage.
- Existing winery and residence to be decommissioned on completion of new building. Existing tasting room 32'-0" x 63'-0" proposed for renovation to 32'-0" x 87'-0".
- General note 1.13: drawings are provisional unless marked "Issued For Construction". General note 1.6: architectural set contains no structural design; structural set governs.
- Consultant blanks on A001: geotechnical, HVAC/plumbing, electrical, survey, and civil contacts are blank/not provided. Structural engineer named, but no structural sheets in this PDF.

## 3. Wine floor study (source facts only)

### Level 1 — Winery (A100, Ground)
- Production room: 30'-0" x 44'-9", concrete, 14'-0" ceiling.
- Crush pad: 24'-0" x 30'-0" outside at upper side of plan.
- Concrete drive aisle: 25'-3 1/2" wide.
- Lab: 10'-0" x 10'-0", concrete, 14'-0" ceiling.
- WC: 6'-0" x 5'-7", concrete, 14'-0" ceiling.
- Storage: 30'-0" x 30'-0", concrete, 14'-0" ceiling.
- Elevator pit/shaft shown at right side; stair up shown along drive aisle side.
- No tanks, presses, crushers, fermenters, barrels, chillers, or equipment tags/schedule shown.
- No floor drains, trench drains, hose stations, pipe routes, or electrical devices shown.

### Level 2 — Tasting / Bakery (A101, First)
- Tasting: 30'-0" x 31'-0", concrete, 12'-0" ceiling.
- Baking: 9'-0" x 22'-0", concrete, 12'-0" ceiling.
- Packing: 10'-0" x 17'-6", concrete, 12'-0" ceiling.
- Prep: 19'-6" x 21'-6", concrete, 12'-0" ceiling.
- Office: 10'-0" x 10'-0", concrete, 12'-0" ceiling.
- WC: 5'-10" x 5'-10", concrete, 12'-0" ceiling.
- Small rooms marked W, H/C, M near Tasting/Packing; no equipment schedule or room finish schedule explains them. Do not assume use.
- Elevator and stair shown; exterior ramp/terrace and stairs shown at left/bottom.
- No ovens, mixers, sinks sizes, grease interceptor, exhaust hood, or equipment clearance schedule shown. Plumbing fixtures appear as symbols only.

### Level 3 — Living (A102, upper floor)
- Residential rooms: dining, living, master, en-suite, walk-in, linen, bedroom, kitchen, pantry, mud, hall, entry, office, flex, bath, guest, laundry, WC, elevator, stairs.
- Kitchen/bath/laundry fixture symbols shown only. No pipe sizes, risers, vents, or equipment schedule.

## 4. Mechanical, plumbing, electrical, drainage study

| Area | What the set shows | Missing / hold point |
|---|---|---|
| Mechanical equipment / HVAC | Generic notes on A004 (HVAC code, ventilation, commercial cooking exhaust per NFPA 96 / UL 300). Room label "M" on A101. | No mechanical drawings, no equipment list/sizes, no chillers/tanks/boilers/AHU/exhaust fan schedule, no equipment access or clearance data. |
| Plumbing | Generic notes on A004 (BC Plumbing Code, service water heating). Fixture symbols in WC/bath/kitchen/laundry. | No plumbing drawings, no pipe sizes/routes, no water service, no water heater, no floor drains/cleanouts, no process waste or grease/oil separation. |
| Electrical | Generic notes on A004 (CEC, fire alarm, emergency lighting, exit signs). | No electrical drawings, no service/panel/MCC schedule, no lighting/power plan, no loads or hazardous-area data. |
| Drainage | Roof plan A103 shows 4 "RD" marks and parapet; generic note 10.1 says roof venting/drainage per code. General note 3.2 covers temporary excavation drainage. | No roof drain pipe sizes/routing/discharge, no site grading/contours, no stormwater design, no trench drains, no process/wastewater design, no septic/well info, no oil/grease separator. |
| Fire protection | Generic note 18.1 says building is to be sprinklered per BCBC 2018; fire separation notes. | No sprinkler drawings, no fire alarm drawings, no hydraulic/water supply data. |

## 5. Site plan topology proposal (proposal only — no geometry created)
From A002 only:
- One access from Black Sage Road via existing driveway; Kilback Road frontage at the opposite side.
- Proposed building sits near the existing tasting room; existing winery/residence are to be decommissioned after completion.
- Vineyard surrounds the building on the west, north, and south sides.
- Topology proposal for Ikio review:
  1. Keep one main site entry from Black Sage Road.
  2. Separate visitor/tasting parking from service/crush-pad vehicle movement.
  3. Keep service access to the crush pad and drive aisle clear of visitor parking.
  4. Route roof and site drainage only after civil/survey provides grades, contours, and discharge points.
  5. Confirm utility entries, wastewater route, fire access, and setbacks with civil/mechanical/electrical engineers.
- A002 does not show contours, spot grades, storm drainage, utilities, parking counts, delivery turning paths, or setbacks. Those are missing inputs, not assumed.

## 6. Constructability gate — HELD
No geometry was extracted and no build was started. Current inputs cannot pass the offline constructability rules:
- **Window sill / openings fit / host wall:** no door/window schedule, no opening tags, no sill/lintel/head heights, no opening widths in plans. Cannot check.
- **MEP clearance:** no duct/pipe/equipment layout, no clearance values. Missing MEP data.
- **Equipment access:** no equipment schedule, no wall/door clearance or aisle data. Missing equipment data.
- **Foundation / structure:** no foundation plan, basement plan, structural sheets, footing sizes/elevation, or slab/column data.
- **Sections:** no building or wall sections in the PDF.
- **Drainage:** no site grading or drainage design.
- **Set status:** zoning submission only; not issued for construction.

Gate rule remains: build stays held until all missing data is supplied, `ConstructabilityChecker` returns `Passed == true` with zero issues/missing info, and Ikio approves the overlay. Any missing or clashing item gets a revision cloud + section reference + problem text; invent nothing.

## 7. Evidence / logs
- Raw offline intake register: `verify-studies-20261223/winery_intake_register.json`.
- Corrected 13-page role register: `verify-studies-20261223/winery_page_roles.json`.
- Page preview screenshots: `verify-studies-20261223/winery_previews/` (A002, A100, A101, A102, A103, A200, A201).
- Source PDF kept in system temp only, not in repo.
- No build, no overlay approval, no commit, no push.
