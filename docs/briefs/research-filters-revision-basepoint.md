# Beamforge research: view filters, revision clouds, base point, room slabs, 3D category views

Researched 21 Dec 2026. Autodesk Help and Revit API reference preferred. Beamforge target Revit 2024, pyRevit IronPython 2.7.9 panel, deterministic builder, BF_ID on every element. API names below are stable across 2024-2026 unless noted.

## 1. View filters: ParameterFilterElement

### What a filter is
- A filter is a document element, independent of any view. It becomes visible only when applied to a view with overrides. Creating a filter changes nothing on screen by itself.
- Two kinds: rule-based `ParameterFilterElement` (categories + parameter rules) and selection-based `SelectionFilterElement` (fixed set of element ids). Beamforge must use rule-based, because elements are rebuilt and ids change; rules on parameters survive rebuilds.
- Filter name in the sample project style: `L2 SLAB NORTH POUR 2.1`, `L2 SLAB SOUTH POUR 2.3`, `Beam at level 3`, `CMU`, `WASH`. Name = element name from input document. Beamforge rule: filter name must match the input document name of the element group, exactly.

### API
Namespace `Autodesk.Revit.DB`.

- `ParameterFilterElement.Create(doc, name, categoryIds)` and `ParameterFilterElement.Create(doc, name, categoryIds, elementFilter)`.
- Categories: `ICollection<ElementId>` of category ids, e.g. `new ElementId(BuiltInCategory.OST_Floors)`, `OST_StructuralFraming` (beams), `OST_StructuralColumns`, `OST_StructuralFoundation`, `OST_Walls`.
- Rules: build `ElementParameterFilter` from `ParameterFilterRuleFactory` rules, combine with `LogicalAndFilter` / `LogicalOrFilter`. The stored filter must be an `ElementParameterFilter` or a logical combination of only `ElementParameterFilter`s. Arbitrary `ElementFilter` types are rejected.
- Validate before create: `ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, categoryIdSet, elementFilter)` and `AllRuleParametersApplicable(doc, categoryIds, elementFilter)`. If false, do not create; log and revision-cloud the problem instead.
- Rule factories: `ParameterFilterRuleFactory.CreateEqualsRule(paramId, value)`, `CreateContainsRule`, `CreateBeginsWithRule`, `CreateNotEqualsRule`, etc. String rules need the parameter id of a text parameter. For Beamforge, filter on a dedicated project/shared parameter, e.g. `BF_FilterGroup` = `L2 SLAB NORTH POUR 2.1`, plus `BF_ID` prefix checks. Do not filter on Comments if Comments is used elsewhere; a dedicated parameter avoids collisions (Autodesk support gives the same warning for phase-filter workarounds).
- Read back: `filter.GetElementFilter()`, `filter.GetCategories()`, `filter.SetCategories(...)`, `filter.SetElementFilter(...)`, `filter.ClearRules()`.
- Find existing: `FilteredElementCollector(doc).OfClass(ParameterFilterElement)` and match by `Name`. Idempotent rerun: reuse if name exists, update rules/categories, never create duplicates with same name (Revit throws on duplicate filter name).

### Applying to a view: Visibility/Graphics Overrides, Filters tab
- `view.AddFilter(filterId)` adds with default overrides, no visual change.
- `view.SetFilterOverrides(filterId, overrideGraphicSettings)` sets graphics; if filter not yet applied, this also adds it.
- `view.SetFilterVisibility(filterId, bool)` hides/shows matching elements. This is the Visibility checkbox in VG dialog.
- `view.GetFilters()`, `view.GetOrderedFilters()`, `view.GetFilterOverrides(filterId)`, `view.RemoveFilter(filterId)`, `view.SetFilterOrder(...)` in newer API; order matters: top filter in VG list wins when an element matches multiple filters.
- Enable in View checkbox: filter present but disabled. API equivalent is removing/keeping; there is no simple enable flag in older API, so Beamforge should add/remove rather than fake disable.
- Filters are view-specific. Same filter can be applied to many views with different overrides per view. Use view templates to push a filter set to many views, but note: individual element overrides are not stored in view templates; filter overrides are.
- Override hierarchy: element override beats filter, filter beats category override, category beats object styles. If a slab does not colour, check for a stray element override first.

### OverrideGraphicSettings: projection/surface and cut
Set both, always. Sample screenshot shows Projection/Surface Patterns and Cut Patterns both overridden with the same colour per pour.

- Surface (projection): `SetSurfaceForegroundPatternId(solidFillId)`, `SetSurfaceForegroundPatternColor(color)`, `SetSurfaceForegroundPatternVisible(True)`, background equivalents `SetSurfaceBackgroundPatternId/Color`, `SetProjectionLineColor/Weight/PatternId`, `SetSurfaceTransparency(0-100)`.
- Cut: `SetCutForegroundPatternId(solidFillId)`, `SetCutForegroundPatternColor(color)`, `SetCutForegroundPatternVisible(True)`, background equivalents, `SetCutLineColor/Weight/PatternId`.
- Halftone: `SetHalftone(True/False)`. Detail level: `SetDetailLevel(...)`.
- Solid fill pattern: `FillPatternElement.GetFillPatternElementByName(doc, FillPatternTarget.Drafting, "<Solid fill>")`. Fill pattern must be a drafting pattern; model patterns throw ArgumentException. This is the most common failure.
- Colour only without pattern id does nothing visible in many views. Pattern id + colour + visible, all three.
- In shaded 3D, surface pattern colour shows; halftone has no effect on material colour in shaded views. For a strong colour read in 3D, surface foreground solid fill is the reliable route, not material change. Do not change element materials to colour-code; filters keep the model clean and schedules unaffected.

### Filter categories for Beamforge
Create one filter per element group, named from input document:
- Foundations: `F1`, `F2` (OST_StructuralFoundation)
- Columns: `C1`, `C2`, `C3` (OST_StructuralColumns)
- Beams: per level, e.g. `Beam at level 3` (OST_StructuralFraming)
- Walls: `W1` exterior, `W2` interior, `CMU` where input says so (OST_Walls)
- Slabs: per room/pour, e.g. `L2 SLAB NORTH POUR 2.1` (OST_Floors)
- Wet areas: `WASH` (OST_Floors, depressed slabs)
Each element carries `BF_FilterGroup` equal to its filter name and a Mark for scheduling. Filter rule: category + `BF_FilterGroup equals <filter name>`. That makes filter, schedule group and input name the same string. One source of truth.

## 2. Room floor slabs divided and coloured by pour/room

- One `Floor` element per room/pour, boundary from input document room enclosure, not one slab for whole floor. Divided slabs in screenshots: large floor plate split into coloured pour zones, each zone subdivided by grid/beam lines, diagonal split lines where slab shape changes.
- Naming pattern from sample: `<Level> SLAB <Zone> POUR <n.m>`, e.g. `L2 SLAB NORTH POUR 2.1` to `2.4`, `L2 SLAB POUR LOBBY`, `L2 SLAB SOUTH POUR 2.1` to `2.4`. Beamforge must copy names from input; if input gives room names instead of pours, use room name, do not invent pour numbers.
- Colour per pour/room via filter override, distinct pastel per group, same colour in projection/surface and cut, as in VG screenshot. Palette must be saved in project setup, user-editable, same group same colour across views and floors.
- Wet/WC slabs: separate filter `WASH`, depressed 5 to 10 in, own colour. In screenshot WASH filter exists with visibility off in slab overall view, showing filters also control visibility per view purpose.
- Slab edges: meet at beam/wall/column faces, no overlap, no gap. Validator: every room exactly one slab, no slab crosses wall, sum of slab areas matches floor plate area within tolerance, every slab has BF_ID, Mark, BF_FilterGroup.
- Schedules: floor schedule grouped by Mark / BF_FilterGroup gives pour quantities. Filter name = schedule group = input name.

## 3. 3D views per structural category

- Create: `View3D.CreateIsometric(doc, viewFamilyTypeId)` where type is ThreeDimensional `ViewFamilyType`. New view gets unique name; rename immediately, e.g. `3D - Columns`, `3D - Beams`, `3D - Foundations`, `3D - Slabs`, `SLAB OVERALL 3D DRAWING` style from sample.
- Orientation: `view.SetOrientation(ViewOrientation3D(eye, up, forward))`, `view.SetSectionBox(BoundingBoxXYZ)` for cropped checks.
- Isolation, permanent: `view.SetCategoryHidden(categoryId, hide)` for every model category except target. Warning from Autodesk: category hidden flag interacts with category class settings, filters and individually hidden elements; setting it may not change actual visibility if another mechanism overrides. Verify by read-back count of visible elements, not by flag alone.
- Isolation, temporary: `view.IsolateCategoryTemporary(categoryId)`, `IsolateElementsTemporary(ids)`, restore with `DisableTemporaryViewMode()`. Temporary is for user inspection, not saved deliverable views. Saved views must use permanent category/filter settings.
- Better pattern for Beamforge: one 3D view per category with all category filters applied, target category filter visible and coloured, others visibility off via `SetFilterVisibility`. That matches sample: slab overall 3D view with pour filters on, WASH and Beam at level 3 present but visibility off.
- View template per category view type so rerun reapplies same VG settings idempotently.

## 4. Revision clouds via API

### Classes
- `RevisionSettings.GetRevisionSettings(doc)`: project-wide `RevisionAlphabet`, `RevisionCloudSpacing` (arc length in paper space), `RevisionNumbering` (per sheet or per project).
- `Revision.Create(doc)`: new revision. Properties `Description`, `IssuedBy`, `IssuedTo`, `RevisionDate`, `NumberType` (Numeric/Alphabetic/None), `Issued`, `SequenceNumber`, `RevisionNumber`. `Revision.GetAllRevisionIds(doc)` ordered list.
- `RevisionCloud.Create(doc, view, revisionId, curves)`: curves `IList<Curve>` forming cloud sketch.
- `RevisionCloud.RevisionId`, `IsRevisionIssued()`, `GetSheetIds()`.

### Rules and pitfalls
- Revision must not be issued. Creating cloud on issued revision throws. Beamforge QA clouds need their own unissued revision, e.g. Description `Beamforge check - parameters not found / clashes`, never reuse an issued client revision.
- Clouds are view-specific. Can be created in most graphical views except 3D views and graphical column schedules. Can be placed directly on a ViewSheet. So: cloud in plan/section/elevation/sheet, never in the 3D category views. For a 3D clash, cloud the corresponding plan and section.
- Curves: non-empty, projected onto view plane, lines perpendicular to view plane rejected. Closed loop not required, self-intersection allowed, but Beamforge should draw clean closed rectangle around problem area, clockwise orientation for arc direction. Arc size from `RevisionCloudSpacing`; set once in setup.
- Tag: revision tag is a delta triangle showing revision number, placed with Tag by Category in UI; API route is `IndependentTag.Create(doc, tagTypeId, viewId, reference, addLeader, orientation, position)` referencing the cloud. Tag shows number only, not problem text.
- Problem text: revision cloud has no free-text property for the issue description. Put problem statement in: (a) Revision `Description` for the group, (b) a `TextNote` inside/near cloud in same view, (c) small section line/marker near cloud as Ikio specified, created as section view reference where possible, and (d) Beamforge guide/RFI log entry with BF_IDs, grid reference, view name. TextNote is the visible explanation; do not pretend cloud property holds it.
- Show setting per revision: None / Tag / Cloud and Tag. Default Cloud and Tag. If clouds invisible on sheet, check this first.
- Sheet revision schedule auto-includes revision when cloud visible on sheet or in view placed on sheet. QA revision will appear in sheet revision schedule unless Show=None or clouds removed before issue. Beamforge must warn user and offer cleanup: delete QA clouds or set Show=None before sheet issue. Never silently pollute issued revision schedule.
- Cleanup/idempotency: tag QA clouds with identifying data in guide log (view, revision id, cloud element id, BF_IDs). Rerun: delete previous Beamforge QA clouds for resolved issues, do not stack duplicates.
- Colour: cloud line colour comes from object styles/category graphics for revision clouds, red in Ikio reference. Set via category override in check views if needed; do not recolour issued client clouds.

### Beamforge revision cloud workflow
Trigger: parameter not found for column/beam/foundation/slab, overlap/clash cluster, missing input info.
1. Validator records issue: element BF_IDs, category, grid reference, view, problem text.
2. Ensure unissued Beamforge check revision exists.
3. In plan view for that level, draw cloud rectangle around issue area with margin.
4. Add delta tag, TextNote with problem, small section line near cloud pointing to section that shows issue.
5. Log in guide.md / RFI list. User resolves or confirms default; cloud removed on resolve.

## 5. Project base point vs survey point

### Concepts
- Project Base Point: blue circle with cross, origin of project coordinate system, internal reference for measuring/positioning in model. Fields N/S, E/W, Elevation, Angle to True North.
- Survey Point: triangle, origin of shared coordinate system, real-world/GIS reference for linking site/civil and other models.
- Internal Origin: hidden startup location, both points start there in new model. Model geometry far from internal origin causes precision problems; keep building near origin, use shared coordinates for real-world position. Revit practical limit about 10 km / 20 miles from origin.
- Ikio screenshot values: Project Base Point, Shared Site, N/S 500' 0", E/W 500' 0", Elev 675' 6", Angle to True North 0.00 degrees. That is a relocated base point with shared coordinates offset, typical office template setup to keep model near internal origin while reporting real coordinates.
- Angle to True North: rotation between Project North (model orthogonal) and True North (real). Setting it equals Rotate True North tool. Views choose Project North or True North orientation; most modelling views Project North, site plan True North.
- Clipped/unclipped: clipped point moves coordinate system with it; unclipped moves point only, coordinates update. Pinning base point disables Relocate Project and Rotate Project North.

### API
- `BasePoint.GetProjectBasePoint(doc)`, `BasePoint.GetSurveyPoint(doc)`. One of each per project.
- `basePoint.IsShared`: True for survey point, False for project base point.
- `basePoint.Position`, `basePoint.SharedPosition`, `basePoint.Location`, `basePoint.Clipped` (survey only; setting on project base point throws InvalidOperationException).
- `doc.ProjectLocations`: all sites. `ProjectLocation.GetProjectPosition(xyz)` gives shared position under a site, `GetTransform()` for conversion.
- `doc.ActiveProjectLocation`, `ProjectLocation.Name`.
- Limitations: clipped state and shared-coordinate relationship with links cannot be fully set via API; acquire/publish coordinates are UI workflows. Beamforge should read and report base/survey values, place model relative to project base point, and never move base/survey points silently. If input document gives N/S, E/W, Elev, Angle, show user and ask confirm before applying; pin after setup.
- Spot coordinates in views can report relative to project base point or survey point; check which before trusting a coordinate readout.

### Beamforge rule
Read base point and survey point at intake, log N/S, E/W, Elev, Angle to True North, clipped state, active site name in guide. Build grids/levels relative to project base point as in sample project. Revoke-sample rebuild must reproduce same base point setup from input document values, not from sample model access. If values missing in input, revision-cloud/RFI it, do not invent survey coordinates.

## 6. Implementation checklist

1. Setup: read base/survey point, revision settings, existing filters, fill patterns, view templates. Log all.
2. Create/update BF parameters: BF_ID, BF_FilterGroup, Mark on structural categories.
3. Build elements with input names, assign filter group = input name.
4. Create/update ParameterFilterElement per group, validate rules first.
5. Create 3D category views + slab overall view, apply filters, projection/surface and cut solid-fill overrides, visibility per view purpose.
6. Validator: filter coverage (every structural element matches exactly one group filter), slab area coverage, visible count per 3D view.
7. Issues: revision cloud + tag + text + section line in plan/section, log RFI.
8. Rerun idempotent: no duplicate filters/views/clouds, second run new elements 0.

## Sources

- Autodesk Revit API Developers Guide, View Filters: https://help.autodesk.com/view/RVT/2027/ENU?guid=Revit_API_Revit_API_Developers_Guide_Basic_Interaction_with_Revit_Elements_Views_View_Filters_html
- ParameterFilterElement class: https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/b231dc85-516a-5e75-c634-c6cd81b43fc5.htm
- View.SetFilterOverrides: https://help.autodesk.com/cloudhelp/2025/ENU/Revit-API-MainReference/files/html/4f523352-a258-97dc-002f-cf328ca34566.htm
- OverrideGraphicSettings class: https://help.autodesk.com/view/RVT/2026/ENU/?guid=eb2bd6b6-b7b2-5452-2070-2dbadb9e068a
- Apply a Filter (VG Filters tab): https://help.autodesk.com/view/RVT/2024/ENU?guid=GUID-FA7B0AD9-4F0F-4405-9DF7-35D30D7CBE7B
- About View Filters: https://help.autodesk.com/view/RVT/2027/ENU?guid=GUID-87A63C25-99A6-428D-A0FF-112E4FC9C3D7
- Revisions API guide: https://help.autodesk.com/cloudhelp/2015/ENU/Revit-API/files/GUID-8DECF873-1FFB-48CF-95CE-1A01BCC7C6CE.htm
- RevisionCloud.Create: https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/090c0da6-db59-d1e6-5dcf-4335c531ee9f.htm
- RevisionCloud class: https://help.autodesk.com/cloudhelp/2025/ENU/Revit-API-MainReference/files/html/43bdb2c4-2b9c-e3fa-4d6a-8c9970a9f7b6.htm
- Enter Revision Information: https://help.autodesk.com/view/RVT/2027/ENU/?guid=GUID-6D0F082A-B25F-4712-83C1-0DFE83D2000B
- Use Revision Clouds video/help: https://help.autodesk.com/view/RVT/2027/ENU/?guid=GUID-E87BE02E-8DE3-40B5-9246-4FDAD7E74C27
- Define the Project Base Point: https://help.autodesk.com/view/RVT/2027/ENU?guid=GUID-30D76259-CC67-4498-B06B-91F7517F9B65
- BasePoint class: https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/154074ae-d653-aaff-b84b-6336a1cbafaa.htm
- Move the Project Base Point: https://help.autodesk.com/cloudhelp/2025/ENU/Revit-Model/files/GUID-A973AC69-7095-4C09-BD7E-E3B6EAF36ABB.htm
- Specify Coordinates Before Linking Site Data: https://help.autodesk.com/view/RVT/2027/ENU?guid=GUID-4B2BA313-5792-44F4-B0EF-814812DDB028
- View3D.CreateIsometric: https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/a913253d-2a92-b345-2b9a-882c1b152511.htm
- View.SetCategoryHidden: https://help.autodesk.com/cloudhelp/2026/ENU/Revit-API-MainReference/files/html/87a1e1e2-ee81-1a73-19d7-895b1fa10158.htm
- View.IsolateCategoryTemporary: https://help.autodesk.com/cloudhelp/2027/ENU/Revit-API-MainReference/files/html/8bbe17bd-c0f3-d5c5-d94e-a2e04fc42b51.htm
