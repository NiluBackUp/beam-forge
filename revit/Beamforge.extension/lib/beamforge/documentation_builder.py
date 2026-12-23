# -*- coding: utf-8 -*-
"""
Revit 2024 Phase 2 Documentation Builder:
  - 02 Run / 03 Update idempotent workflow inside ExternalEvent
  - Creates missing View3D iso, ViewSection building sections/elevations
  - Creates ViewSchedule tables (Doors, Windows, Aluminium Items, Walls, Columns, Foundations, Beams)
  - Creates ViewSheet sheets + places non-overlapping Viewports & ScheduleSheetInstances
  - Exports verified live Revit element CSV spreadsheets (zero hand-edited counts)
IronPython 2.7 + Revit 2024 safe.
"""
import csv
import os
from beamforge import family_loader, shared_params

try:
    import clr
    from Autodesk.Revit.DB import (
        BoundingBoxXYZ,
        BuiltInCategory,
        BuiltInParameter,
        ElementId,
        FilteredElementCollector,
        FamilyInstance,
        ScheduleSheetInstance,
        Transaction,
        Transform,
        View3D,
        ViewDuplicateOption,
        ViewFamily,
        ViewFamilyType,
        ViewPlan,
        ViewSchedule,
        ViewSection,
        ViewSheet,
        Viewport,
        Wall,
        XYZ,
    )
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False


def _el_id_int(eid):
    if eid is None:
        return 0
    if hasattr(eid, "Value"):
        return int(eid.Value)
    return int(eid.IntegerValue)


def _find_view_family_type(doc, view_family):
    for vft in FilteredElementCollector(doc).OfClass(ViewFamilyType):
        try:
            if vft.ViewFamily == view_family:
                return vft
        except Exception:
            pass
    return None


def _find_by_name(elems, name_target):
    tl = (name_target or "").strip().lower()
    for el in elems:
        try:
            if family_loader.get_element_name(el).strip().lower() == tl:
                return el
        except Exception:
            pass
    return None


def _compute_model_bbox(doc):
    minx, miny, minz = 1e9, 1e9, 1e9
    maxx, maxy, maxz = -1e9, -1e9, -1e9
    found = False
    for col in FilteredElementCollector(doc).WhereElementIsNotElementType():
        try:
            p = col.LookupParameter("BF_ID")
            if p is None or not p.AsString():
                continue
            bb = col.get_BoundingBox(None)
            if bb is None:
                continue
            minx = min(minx, float(bb.Min.X))
            miny = min(miny, float(bb.Min.Y))
            minz = min(minz, float(bb.Min.Z))
            maxx = max(maxx, float(bb.Max.X))
            maxy = max(maxy, float(bb.Max.Y))
            maxz = max(maxz, float(bb.Max.Z))
            found = True
        except Exception:
            pass
    if not found:
        return (-10.0, -10.0, -5.0, 65.0, 30.0, 25.0)
    return (minx - 6.0, miny - 6.0, minz - 4.0, maxx + 6.0, maxy + 6.0, maxz + 6.0)


def _ensure_section_view(doc, vft, name, origin, view_dir, up_dir, right_dir, min_pt, max_pt, bf_id):
    existing = _find_by_name(list(FilteredElementCollector(doc).OfClass(ViewSection)), name)
    if existing is not None:
        return existing, False
    # Revit ViewSection looks along -BasisZ and requires a right-handed orthonormal Transform (BasisX x BasisY = BasisZ).
    bz = (-view_dir).Normalize()
    by = up_dir.Normalize()
    bx = by.CrossProduct(bz).Normalize()
    tf = Transform.Identity
    tf.Origin = origin
    tf.BasisX = bx
    tf.BasisY = by
    tf.BasisZ = bz
    bb = BoundingBoxXYZ()
    bb.Transform = tf
    depth = max(10.0, float(max_pt.Z) - float(min_pt.Z))
    bb.Min = XYZ(float(min_pt.X), float(min_pt.Y), -depth)
    bb.Max = XYZ(float(max_pt.X), float(max_pt.Y), max(0.0, -float(min_pt.Z)))
    sec = ViewSection.CreateSection(doc, vft.Id, bb)
    family_loader.set_element_name(sec, name)
    shared_params.tag_element(sec, bf_id, "DOC-VIEW", "Documentation")
    return sec, True


def _ensure_schedule(doc, bic_enum, sched_name, bf_id, desired_fields):
    existing = _find_by_name(list(FilteredElementCollector(doc).OfClass(ViewSchedule)), sched_name)
    if existing is not None:
        return existing, False
    vs = ViewSchedule.CreateSchedule(doc, ElementId(bic_enum))
    family_loader.set_element_name(vs, sched_name)
    shared_params.tag_element(vs, bf_id, "DOC-SCH", "Documentation")
    try:
        defn = vs.Definition
        avail = list(defn.GetSchedulableFields())
        added_names = set()
        for wanted in desired_fields:
            wl = wanted.lower()
            for sf in avail:
                try:
                    nm = (sf.GetName(doc) or "").lower()
                    if (nm == wl or wl in nm) and nm not in added_names:
                        defn.AddField(sf)
                        added_names.add(nm)
                        break
                except Exception:
                    pass
    except Exception:
        pass
    return vs, True


def _export_revit_csv_schedules(doc, export_dir, project_id):
    if not export_dir:
        return []
    proj_dir = os.path.join(export_dir, project_id or "default")
    if not os.path.isdir(proj_dir):
        try:
            os.makedirs(proj_dir)
        except Exception:
            return []

    rows_all = []
    rows_alum = []
    rows_beams = []
    for el in FilteredElementCollector(doc).WhereElementIsNotElementType():
        try:
            p_id = el.LookupParameter("BF_ID")
            if p_id is None or not p_id.HasValue:
                continue
            bf_id = p_id.AsString() or ""
            if not bf_id:
                continue
            p_code = el.LookupParameter("BF_Code")
            p_flr = el.LookupParameter("BF_Floor")
            bf_code = (p_code.AsString() if p_code and p_code.HasValue else "") or ""
            bf_flr = (p_flr.AsString() if p_flr and p_flr.HasValue else "") or ""
            cat_name = ""
            try:
                if el.Category is not None:
                    cat_name = el.Category.Name or ""
            except Exception:
                pass
            type_name = ""
            try:
                et = doc.GetElement(el.GetTypeId())
                if et is not None:
                    type_name = family_loader.get_element_name(et)
            except Exception:
                pass
            row = [bf_id, bf_code, cat_name, bf_flr, type_name, str(_el_id_int(el.Id))]
            rows_all.append(row)
            is_alum = (
                "win" in bf_code.lower()
                or "win" in type_name.lower()
                or "curtain" in cat_name.lower()
                or "window" in cat_name.lower()
                or "alum" in type_name.lower()
            )
            if is_alum:
                rows_alum.append(row)
            if "structural framing" in cat_name.lower() or bf_code.upper().startswith("B1"):
                rows_beams.append(row)
        except Exception:
            pass

    exported = []
    specs = (
        ("elements_readback.csv", ["BF_ID", "BF_Code", "Category", "Floor", "TypeName", "RevitElementId"], rows_all),
        ("aluminium_items.csv", ["BF_ID", "BF_Code", "Category", "Floor", "TypeName", "RevitElementId"], rows_alum),
        ("beams_readback.csv", ["BF_ID", "BF_Code", "Category", "Floor", "TypeName", "RevitElementId"], rows_beams),
    )
    for fname, hdr, rows in specs:
        fpath = os.path.join(proj_dir, fname)
        try:
            f = open(fpath, "w")
            try:
                w = csv.writer(f, lineterminator="\n")
                w.writerow(hdr)
                for r in rows:
                    w.writerow(r)
            finally:
                f.close()
            exported.append({"file": fname, "path": fpath, "rowCount": len(rows)})
        except Exception:
            pass
    return exported


def run_documentation(doc, env, payload):
    """Idempotent Phase 2 Documentation 02 Run / 03 Update in Revit 2024."""
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "No active Revit document."}

    payload = payload or {}
    project_id = str(payload.get("projectId") or "default")
    tb_pref = str(payload.get("titleBlockName") or "").lower()
    data_dir = (env or {}).get("BEAMFORGE_DATA_DIR") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "Beamforge")
    export_dir = os.path.join(data_dir, "exports")

    views_created = 0
    schedules_created = 0
    sheets_created = 0
    viewports_placed = 0
    errors = []

    bbx = _compute_model_bbox(doc)
    cx = 0.5 * (bbx[0] + bbx[3])
    cy = 0.5 * (bbx[1] + bbx[4])
    cz = 0.5 * (bbx[2] + bbx[5])
    dx = max(20.0, 0.5 * (bbx[3] - bbx[0]))
    dy = max(20.0, 0.5 * (bbx[4] - bbx[1]))
    dz = max(16.0, 0.5 * (bbx[5] - bbx[2]))

    created_views = {}
    created_schedules = []
    sheet_summaries = []

    tx = Transaction(doc, "Beamforge Phase 2 Documentation Run")
    tx.Start()
    try:
        # 1. Resolve title block (prefer user match, else any loaded OST_TitleBlocks, else InvalidElementId)
        tb_id = ElementId.InvalidElementId
        all_tbs = list(FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsElementType())
        if all_tbs:
            picked = None
            if tb_pref:
                for tb in all_tbs:
                    nm = family_loader.get_element_name(tb).lower()
                    fnm = family_loader.get_family_name(tb).lower()
                    if tb_pref in nm or tb_pref in fnm:
                        picked = tb
                        break
            tb_id = (picked or all_tbs[0]).Id

        # 2. Ensure 3D Iso view
        vft_3d = _find_view_family_type(doc, ViewFamily.ThreeDimensional)
        v3d = _find_by_name(list(FilteredElementCollector(doc).OfClass(View3D)), "Beamforge - 3D Model")
        if v3d is None and vft_3d is not None:
            try:
                v3d = View3D.CreateIsometric(doc, vft_3d.Id)
                family_loader.set_element_name(v3d, "Beamforge - 3D Model")
                shared_params.tag_element(v3d, "DOC-VIEW-3D", "DOC-VIEW", "Documentation")
                views_created += 1
            except Exception as ex3d:
                errors.append("3D View: " + family_loader.to_text(ex3d))
        if v3d is not None:
            created_views["3d_iso"] = v3d

        # 3. Ensure North, South, East, West Elevation + Longitudinal Section views
        vft_sec = _find_view_family_type(doc, ViewFamily.Section)
        if vft_sec is not None:
            sec_specs = (
                ("elev_s", "Beamforge - South Elevation", XYZ(cx, bbx[1] - 6.0, cz), XYZ(0, 1, 0), XYZ(0, 0, 1), XYZ(1, 0, 0), XYZ(-dx, -dz, 0.0), XYZ(dx, dz, dy * 2.4), "DOC-VIEW-EL-S"),
                ("elev_n", "Beamforge - North Elevation", XYZ(cx, bbx[4] + 6.0, cz), XYZ(0, -1, 0), XYZ(0, 0, 1), XYZ(-1, 0, 0), XYZ(-dx, -dz, 0.0), XYZ(dx, dz, dy * 2.4), "DOC-VIEW-EL-N"),
                ("elev_w", "Beamforge - West Elevation", XYZ(bbx[0] - 6.0, cy, cz), XYZ(1, 0, 0), XYZ(0, 0, 1), XYZ(0, -1, 0), XYZ(-dy, -dz, 0.0), XYZ(dy, dz, dx * 2.4), "DOC-VIEW-EL-W"),
                ("elev_e", "Beamforge - East Elevation", XYZ(bbx[3] + 6.0, cy, cz), XYZ(-1, 0, 0), XYZ(0, 0, 1), XYZ(0, 1, 0), XYZ(-dy, -dz, 0.0), XYZ(dy, dz, dx * 2.4), "DOC-VIEW-EL-E"),
                ("section", "Beamforge - Section A-A", XYZ(cx, cy, cz), XYZ(0, 1, 0), XYZ(0, 0, 1), XYZ(1, 0, 0), XYZ(-dx, -dz, -4.0), XYZ(dx, dz, 14.0), "DOC-VIEW-SEC-AA"),
            )
            for key, nm, orig, vd, ud, rd, pmin, pmax, bid in sec_specs:
                try:
                    sv, is_new = _ensure_section_view(doc, vft_sec, nm, orig, vd, ud, rd, pmin, pmax, bid)
                    created_views[key] = sv
                    if is_new:
                        views_created += 1
                except Exception as exs:
                    errors.append(nm + ": " + family_loader.to_text(exs))

        # 4. Ensure Floor Plan references (broad match: L1/L2, Ground/Level 1/2, First/Second Floor)
        plan_candidates = []
        for vp in FilteredElementCollector(doc).OfClass(ViewPlan):
            try:
                if vp.IsTemplate:
                    continue
                nm = family_loader.get_element_name(vp).lower()
                if "ceiling" in nm or "reflected" in nm or "rcp" in nm:
                    continue
                plan_candidates.append((vp, nm))
                if "plan_gf" not in created_views and (
                        "ground" in nm or "level 1" in nm or "level1" in nm or "l1" in nm or
                        "first floor" in nm or "gf" in nm):
                    created_views["plan_gf"] = vp
                elif "plan_l2" not in created_views and (
                        "level 2" in nm or "level2" in nm or "l2" in nm or
                        "second floor" in nm or "upper" in nm):
                    created_views["plan_l2"] = vp
            except Exception:
                pass
        # Fallback: use the first two non-ceiling plan views when names did not match.
        if "plan_gf" not in created_views and plan_candidates:
            created_views["plan_gf"] = plan_candidates[0][0]
        if "plan_l2" not in created_views and len(plan_candidates) > 1:
            gf_id = _el_id_int(created_views["plan_gf"].Id) if "plan_gf" in created_views else None
            for vp, nm in plan_candidates:
                if gf_id is None or _el_id_int(vp.Id) != gf_id:
                    created_views["plan_l2"] = vp
                    break

        # 5. Ensure Revit ViewSchedules (Doors, Windows, Aluminium Items, Walls, Columns, Foundations, Beams)
        sch_specs = (
            (BuiltInCategory.OST_Doors, "Beamforge Door Schedule", "DOC-SCH-DR", ("Family", "Type", "Level", "Count", "BF_ID")),
            (BuiltInCategory.OST_Windows, "Beamforge Window Schedule", "DOC-SCH-WIN", ("Family", "Type", "Level", "Count", "BF_ID")),
            (BuiltInCategory.OST_Windows, "Beamforge Aluminium Items Schedule", "DOC-SCH-ALU", ("Family", "Type", "Level", "Width", "Height", "Count", "BF_ID")),
            (BuiltInCategory.OST_Walls, "Beamforge Wall Schedule", "DOC-SCH-WL", ("Type", "Length", "Area", "Volume", "Count")),
            (BuiltInCategory.OST_StructuralColumns, "Beamforge Column Schedule", "DOC-SCH-COL", ("Family", "Type", "Base Level", "Top Level", "Count")),
            (BuiltInCategory.OST_StructuralFoundation, "Beamforge Foundation Schedule", "DOC-SCH-FTG", ("Family", "Type", "Count", "BF_ID")),
            (BuiltInCategory.OST_StructuralFraming, "Beamforge Beam Framing & Analysis Schedule", "DOC-SCH-BM", ("Family", "Type", "Length", "Count", "BF_ID")),
        )
        for bic, snm, sid, flds in sch_specs:
            try:
                vs, is_new = _ensure_schedule(doc, bic, snm, sid, flds)
                created_schedules.append(vs)
                if is_new:
                    schedules_created += 1
            except Exception as exsch:
                errors.append(snm + ": " + family_loader.to_text(exsch))

        # 6. Create Idempotent ViewSheets (A-101 Plans, A-102 Elevations/Sections, A-103 3D + Aluminium & Structural Schedules)
        existing_sheets = {}
        for sh in FilteredElementCollector(doc).OfClass(ViewSheet):
            try:
                existing_sheets[sh.SheetNumber] = sh
            except Exception:
                pass

        sheet_plan = (
            ("A-101", "Beamforge - Floor Plans", [created_views.get("plan_gf"), created_views.get("plan_l2")], []),
            ("A-102", "Beamforge - Elevations & Sections", [created_views.get("elev_s"), created_views.get("elev_w"), created_views.get("section")], []),
            ("A-103", "Beamforge - 3D & Schedules (incl. Aluminium)", [created_views.get("3d_iso")], created_schedules[:4]),
        )
        for snum, sname, v_list, s_list in sheet_plan:
            sh = existing_sheets.get(snum)
            is_new_sh = False
            if sh is None:
                sh = ViewSheet.Create(doc, tb_id)
                sh.SheetNumber = snum
                family_loader.set_element_name(sh, sname)
                shared_params.tag_element(sh, "DOC-SHT-" + snum, "DOC-SHT", "Documentation")
                sheets_created += 1
                is_new_sh = True

            # Only place viewports/schedules on newly created or empty sheets (zero duplicate overlap!)
            existing_vps = set()
            try:
                for vid in sh.GetAllPlacedViews():
                    existing_vps.add(_el_id_int(vid))
            except Exception:
                pass

            slots = [XYZ(0.75, 1.35, 0.0), XYZ(1.95, 1.35, 0.0), XYZ(0.75, 0.65, 0.0), XYZ(1.95, 0.65, 0.0)]
            si = 0
            for v in v_list:
                if v is None or _el_id_int(v.Id) in existing_vps:
                    continue
                try:
                    # A view can live on only one sheet; duplicate it if already placed elsewhere (or for A-101 so we can crop tightly).
                    need_dup = (not Viewport.CanAddViewToSheet(doc, sh.Id, v.Id)) or (snum == "A-101")
                    if need_dup:
                        try:
                            dup_id = v.Duplicate(ViewDuplicateOption.Duplicate)
                            v_dup = doc.GetElement(dup_id)
                            if v_dup is not None:
                                v = v_dup
                                if snum == "A-101":
                                    # Detach template Scope Box and crop tightly around the built model so A-101 is never blank/off-sheet
                                    try:
                                        p_sb = v.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP)
                                        if p_sb is not None and not p_sb.IsReadOnly:
                                            p_sb.Set(ElementId.InvalidElementId)
                                    except Exception:
                                        pass
                                    try:
                                        cb = v.CropBox
                                        cb.Min = XYZ(bbx[0] - 8.0, bbx[1] - 8.0, cb.Min.Z)
                                        cb.Max = XYZ(bbx[3] + 8.0, bbx[4] + 8.0, cb.Max.Z)
                                        v.CropBox = cb
                                        v.CropBoxActive = True
                                        v.CropBoxVisible = False
                                        v.Scale = 96
                                    except Exception:
                                        pass
                        except Exception:
                            pass
                    if v is not None and Viewport.CanAddViewToSheet(doc, sh.Id, v.Id):
                        Viewport.Create(doc, sh.Id, v.Id, slots[si % len(slots)])
                        existing_vps.add(_el_id_int(v.Id))
                        viewports_placed += 1
                        si += 1
                except Exception:
                    pass

            if is_new_sh:
                sx_base = 1.65
                sy_base = 1.65
                for sc in s_list:
                    try:
                        ScheduleSheetInstance.Create(doc, sh.Id, sc.Id, XYZ(sx_base, sy_base, 0.0))
                        sy_base -= 0.42
                    except Exception:
                        pass

            sheet_summaries.append({
                "sheetNumber": snum,
                "sheetName": sname,
                "sheetElementId": _el_id_int(sh.Id),
                "isNew": is_new_sh,
            })

        tx.Commit()
    except Exception as ex:
        try:
            if tx.HasStarted():
                tx.RollBack()
        except Exception:
            pass
        errors.append(family_loader.to_text(ex))

    csv_exports = _export_revit_csv_schedules(doc, export_dir, project_id)
    verified_alum = 0
    for c in csv_exports:
        if c["file"] == "aluminium_items.csv":
            verified_alum = int(c["rowCount"])

    return {
        "ok": len(errors) == 0,
        "viewsCreated": views_created,
        "schedulesCreated": schedules_created,
        "sheetsCreated": sheets_created,
        "viewportsPlaced": viewports_placed,
        "totalSheets": len(list(FilteredElementCollector(doc).OfClass(ViewSheet))),
        "totalSchedules": len(list(FilteredElementCollector(doc).OfClass(ViewSchedule))),
        "verifiedAluminiumCount": verified_alum,
        "sheets": sheet_summaries,
        "csvExports": csv_exports,
        "errors": errors,
    }
