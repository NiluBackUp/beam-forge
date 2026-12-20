# Sample Project Exported Family Catalogue (Study & Replay Reference)

> **Access, Scope & IP Rule:** These **82 Revit 2024 `.rfa` families** were exported from the external sample project (`sampleInputProject.rvt` / `sampleInputData.pdf`) into `%SAMPLE_FAMILY_DIR%\sampleFamily\`. Machine-readable SHA-256 hashes and exact embedded `PartAtom` metadata live in [sample-family-catalogue.json](sample-family-catalogue.json).
> - **Structure Phase 1 lock:** Do **NOT** mix these metric sample families into `config/families.json` (which stays strictly US Imperial for Test 02 & Phase 1 builds). Only `phase1-*` archetypes inform Structure Phase 1; all `phase2-*` families (tags, kitchen, bath, furniture, appliances, profiles, site) remain catalogued for **Architecture Phase 2** or explicit revoked-access replay.
> - **Zero absolute personal paths:** Always resolve the folder via environment variable `SAMPLE_FAMILY_DIR` (pointing to the folder containing `sampleFamily/`).

## 1. Real Inventory Summary (Parsed Directly From `.rfa` PartAtom XML — `82/82`, `0` Errors)

| Phase Bucket | Count | Categories Included | Phase Gate |
|---|---:|---|---|
| `phase1-structural` | 4 | Structural Columns (2), Structural Foundations (2) | Structural reference only (metric) |
| `phase1-opening` | 7 | Doors (5), Windows (2) | Hosted opening reference (note skylight & curtain panel) |
| `phase1-datum-annotation` | 2 | Grid Heads (1), Level Heads (1) | Datum head symbols |
| `phase2-annotation-tag` | 19 | Room/Door/Window/Planting/Property Tags, Section/Elevation/Callout Marks, View Title/Ref, Title Block (`A1 metric`), North Arrow, Spot Elevation | Phase 2 documentation & tagging |
| `phase2-architecture` | 9 | Profiles (6), Detail Items (2), Balusters (1) | Phase 2 stairs, railings, roof fascia, slab edge |
| `phase2-fixture-appliance` | 15 | Plumbing Fixtures (6), Specialty Equipment (7), Lighting Fixtures (2) | Phase 2 bath, kitchen, laundry, lighting |
| `phase2-furniture-casework` | 14 | Furniture (9), Casework (2), Entourage (3) | Phase 2 interior fit-out |
| `phase2-generic-model` | 8 | Generic Models (8 — includes **toilet, dishwasher, cooktop, washer!**) | Phase 2 (watch category mismatch!) |
| `phase2-site-landscape` | 2 | Planting (1), Site (1) | Phase 2 site |
| `phase2-other` | 2 | Electrical Equipment (1), Supports (1) | Phase 2 solar / railing support |
| **Total** | **82** | **33 distinct Revit categories** | **All Revit `2024`** |

## 2. Critical Revit API Placement Traps Caught From PartAtom XML

Calling the wrong `NewFamilyInstance(...)` overload crashes Revit API builds. Use these verified host rules:

| Host Type | Exact Families | Correct Revit API Overload (IronPython 2.7 safe) |
|---|---|---|
| **`Wall`** | `Single-Flush.rfa` (`800 x 2100`), `M_Double-Flush.rfa` (`1730 x 2134mm`), `Pocket_Slider_Door_5851.rfa` (`2.027 x 0.945`), `Single Window.rfa` (`Standard`) | `doc.Create.NewFamilyInstance(xyz, sym, hostWall, level, StructuralType.NonStructural)` |
| **`Roof`** | `M_Skylight.rfa` (`1180 x 1170mm`) | `doc.Create.NewFamilyInstance(xyz, sym, hostRoof, level, StructuralType.NonStructural)` |
| **`Face`** *(5 families!)* | `Bathtub-TOTO-Nexus-FBF794S.rfa`, `Faucet-8inch_Reach-Kohler-Purist-7507.rfa`, `Sink-Offset-Kohler-Vault-3823_4.rfa`, `SH_Lighting-Pendant-Litecontrol-Mod66-8_Foot_09.rfa`, `Trck_BswySystms_Cooper_RSA_Profile Series_AR111 Closed Back Integral Xfmr.rfa` | `doc.Create.NewFamilyInstance(faceRef, xyz, refDir, sym)` (pass floor top face for bathtub, counter face for sink/faucet, ceiling face for lighting) |
| **Curtain Panel** | `Curtain Wall Dbl Glass.rfa` | Swap onto a curtain-wall panel (`Wall` with `CurtainWall` kind) — **never** place in a basic `W1/W2` wall |
| **Non-hosted / Level** | Casework (`4500_Kitchen Island*.rfa`), Furniture (`Table-Dining 01 (M).rfa`, `Cabinet 1.rfa`, chairs, lounge), Miele appliances, `Lavatory-TOTO...`, `Walvit_Hung Bowl...`, `DC_Tankworks_PLM_5000L.rfa`, structural columns/foundations | `doc.Create.NewFamilyInstance(xyz, sym, level, StructuralType.Column/Footing/NonStructural)` |
| **Annotation Tags** | `M_Room Tag.rfa` (`Room Tag`, `Room Tag With Area`), `M_Door Tag.rfa`, `M_Window Tag.rfa`, `Planting Tag.rfa`, `Property Line Tag.rfa` | `IndependentTag.Create(doc, viewId, Reference(elem), addLeader, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, pt)` (Room tags: `doc.Create.NewRoomTag(LinkElementId(room.Id), uv, viewId)`) |
| **Profiles & Marks** | `M_Circular Handrail.rfa`, `M_Rectangular Handrail.rfa`, `M_Fascia-Flat.rfa`, `M_Slab Edge-Thickened.rfa`, `M_Dimension Lumber-Profile.rfa`, `M_Grid Head - Circle.rfa`, `M_Level Head - Circle.rfa`, `M_Section Head/Tail*.rfa`, `M_Elevation Mark*.rfa`, `A1 metric.rfa` | Assigned to system type / view template / sheet creation — **not** placed with `NewFamilyInstance` |

> **Category Mismatch Alert:** Four key architectural items are stored under **`Generic Models`** (not `Plumbing Fixtures` or `Specialty Equipment`):
> `Walvit_Hung Bowl_604118 W.rfa` (toilet), `Miele Built-under Dishwasher G 4101 U CS.rfa`, `Miele Induction Cooktop KM 6350 LPT.rfa`, and `Miele Washing Machine W 5820 WPS.rfa`. Match by `fileName` / `familyName` in the catalogue, **never** by category alone.

> **IronPython 2.7 Safety (always enforce when loading from `SAMPLE_FAMILY_DIR`):**
> - Call `doc.LoadFamily(path, fam_ref)` with `fam_ref = clr.Reference[Family]()`.
> - Never use bare `.Name` — use `family_loader.get_element_name()` / `set_element_name()`.
> - Verify SHA-256 against `sample-family-catalogue.json` before calling `LoadFamily`.

## 3. Room-by-Room Placement Map (Tied to `sample-input-study.md` Sheets `A102`, `A104`, `A105`)

| Level / Zone (`sampleInputData.pdf`) | Families From `sampleFamily/` | Placement Notes |
|---|---|---|
| **Foundation (`-800 mm`) & Piers** | `M_Pile-Steel Pipe.rfa` (`600mm Diameter`), `M_Pile Cap-600 Pile.rfa` (`600x600x900mm`), `M_Concrete-Round-Column with Drop Caps.rfa` (`M_1000`), `M_L-Anglel-Column.rfa` (`L127X127X9.5`), `M_Slab Edge-Thickened.rfa` (`600x300mm`) | Structural Phase 1 reference; cylindrical pier matches Page 1 interior 3D perspective |
| **Level 1 — Kitchen & Dining (`73 m²`)** | `4500_Kitchen Island.rfa`, `4500_Kitchen Island_DW.rfa`, `Miele Built-under Dishwasher G 4101 U CS.rfa`, `Miele Induction Cooktop KM 6350 LPT.rfa`, `Miele Built-in Rangehood DA 2210.rfa`, `Miele Built-in Microwave M 8260-2.rfa`, `Miele Oven H 5681 BP.rfa`, `Miele MasterCool KF 1911 Vi.rfa`, `Sink-Offset-Kohler-Vault-3823_4.rfa` (`Face`), `Faucet-8inch_Reach-Kohler-Purist-7507.rfa` (`Face`), `Bar Chair.rfa`, `Table-Dining 01 (M).rfa` (`1800 x 900 mm`), `Dining Chair (3).rfa`, `White Porcelain Plate.rfa`, `Water Glass.rfa`, `Wine Bottles.rfa` | Sink & faucet require countertop `Face` host; keep countertop/island out of `W1/W2` beam synthesis (`BeamPipelineV2` invariant `B2`) |
| **Level 1 — Living Rm (`70 m²`, `-550 mm` drop)** | `Sofa - Ottoman.rfa` (`W600XD600`), `Seating - Artemis - Lounge chair.rfa`, `Side Table 2 (2).rfa`, `Cabinet 1.rfa` (`W1500XD400XH530`), `M_TV - Flat Screen.rfa` (`0810mm`), `fire place hang.rfa`, `aalto vase - tall.rfa`, `Vase (3)-with Flower.rfa`, `Curtain Wall Dbl Glass.rfa` (double patio doors `106A/106B`) | Account for `-550 mm` (`-1'-9⅝"`) split-level slab drop (`Level 1 Living Rm`) |
| **Level 1 — Laundry / Mech / Bath (`103/104/105`)** | `Miele Washing Machine W 5820 WPS.rfa`, `Miele Tumble Dryer T 7944 C.rfa`, `Walvit_Hung Bowl_604118 W.rfa`, `Lavatory-TOTO-Luminist_Rectangle_Vessel_LLT151.rfa`, `M_Shower Stall-2D.rfa`, `Single-Flush.rfa` (`800 x 2100`) | Watch `Walvit` & `Miele Washer` under `Generic Models` |
| **Level 2 — Bedrooms (`202/204/206`) & Baths (`203/205/207`)** | `Bathtub-TOTO-Nexus-FBF794S.rfa` (`Face`), `Faucet-8inch_Reach-Kohler-Purist-7507.rfa` (`Face`), `Lavatory-TOTO-Luminist_Rectangle_Vessel_LLT151.rfa`, `Walvit_Hung Bowl_604118 W.rfa`, `M_Shower Stall-2D.rfa`, `Single-Flush.rfa`, `M_Double-Flush.rfa` (`1730 x 2134mm` linen `208A/208B`), `Pocket_Slider_Door_5851.rfa`, `Single Window.rfa` (`<46>`) | Bathtub requires floor/deck `Face` host; zero footings on Level 2 |
| **Stair (`A105`), Roof (`A104`) & Lighting** | `M_Baluster - Square.rfa` (`25mm`), `M_Circular Handrail.rfa` (`30mm`), `M_Rectangular Handrail.rfa` (`50x50mm`), `M_Support - Metal - Circular.rfa`, `M_Skylight.rfa` (`Roof`), `M_Fascia-Flat.rfa` (`19x235mm`), `SH_Lighting-Pendant...` (`Face`), `Trck_BswySystms_Cooper...` (`Face`), `Photovoltaic-Panel-SolarWorld...` | Profile & railing families bind to system types; lights host to ceiling `Face` |
| **Site, Carport & Entourage (`A101`)** | `DC_Tankworks_PLM_5000L.rfa` (`5000L`), `M_Wind Power Generator.rfa` (`9m`), `RPC Tree - Deciduous.rfa` (7 species), `M_RPC Beetle.rfa`, `RPC Male.rfa`, `RPC Female.rfa`, `Seat - Single with Island.rfa` | Out of Structure Phase 1 scope |
| **Tags, Marks & Sheets (`A001`–`A105`)** | `A1 metric.rfa`, `M_Room Tag.rfa` (`Room Tag With Area`), `M_Door Tag.rfa`, `M_Window Tag.rfa`, `M_Grid Head - Circle.rfa`, `M_Level Head - Circle.rfa`, `M_Section Head/Tail*.rfa`, `M_Elevation Mark*.rfa`, `M_Callout Head.rfa`, `M_Spot Elevation - Target Filled.rfa`, `M_View Title.rfa`, `M_View Reference.rfa`, `M_Break Line.rfa`, `North Arrow 2.rfa`, `Planting Tag.rfa`, `Property Line Tag.rfa`, `Brick - UK Standard.rfa`, `Cable Profile.rfa`, `M_Dimension Lumber-Profile.rfa`, `Help Button.rfa` | Load `M_Room Tag.rfa`, `M_Door Tag.rfa`, `M_Window Tag.rfa` on Phase 2 sheet/tag pass; verify `BF_ID` / `Type Mark` binding via `SharedParameterBinder` first |

## 4. Revoked-Access Replay Protocol (Recreating Later Without `sampleInputProject.rvt`)

When `sampleInputProject.rvt` is no longer accessible, recreate it strictly from:
1. **Inputs:** `SAMPLE_FAMILY_DIR` (SHA-256 verified against [sample-family-catalogue.json](sample-family-catalogue.json)) + [sample-input-study.md](sample-input-study.md) (`A102`, `A104`, `A105` grids/levels/rooms).
2. **Stage 1 (Structure Phase 1):** Create metric-converted US Imperial levels (`Foundation -2'-7½"`, `Living -1'-9⅝"`, `Level 1 0'-0"`, `Level 2 9'-10⅛"`, `Roof Line 19'-8¼"`) & column-hosting grids (`1–7 @ 9'-10⅛"`, `A–E @ 9'-10⅛"`, `E–F @ 19'-8¼"`), place footings/columns/beams/walls/slabs/stair & `Wall`-hosted openings with `SharedParameterBinder` + `BeamPipelineV2` (`B1–B7`).
3. **Stage 2 (Architecture Phase 2 — explicit user opt-in only):** Load `phase2-*` families via `doc.LoadFamily(..., clr.Reference[Family]())`, honor exact host types (`Face` vs `Level` vs `Wall` vs `Roof` vs `CurtainPanel`), place furniture/casework/appliances/plumbing by room map above, attach `M_Room Tag` / `M_Door Tag` / `M_Window Tag` using `IndependentTag.Create()`, and run multi-angle `visual_review.py` orbit critique (`NE/SE/SW/NW/Top`).
