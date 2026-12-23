# -*- coding: utf-8 -*-
"""
Beamforge QA Views, Rule-Based VG Filters, Base Point Reader & Revision Clouds (Revit 2024 / IronPython 2.7 safe).
Implements 21 Dec 2026 brief pack rules (05, 06, 09):
  - Rule-based ParameterFilterElement only (never SelectionFilterElement), keyed by BF_FilterGroup
  - Solid fill drafting pattern overrides for BOTH Projection/Surface and Cut foreground (never material change)
  - Saved 3D views: SLAB OVERALL 3D DRAWING + category-only 3D views with permanent visibility + read-back counts
  - Read & log Project Base Point + Survey Point (N/S, E/W, Elev, Angle to True North, Clipped, Active Site)
  - Red Revision Clouds in plan/section views only (unissued QA revision) + TextNote + small section marker + RFI log
"""
import json
import math
import os
import time

from beamforge import family_loader, shared_params

try:
    import clr
    from System.Collections.Generic import List
    from Autodesk.Revit.DB import (
        BasePoint,
        BoundingBoxXYZ,
        BuiltInCategory,
        BuiltInParameter,
        Color,
        Curve,
        ElementId,
        ElementParameterFilter,
        FillPatternElement,
        FillPatternTarget,
        FilteredElementCollector,
        Line,
        OverrideGraphicSettings,
        ParameterFilterElement,
        ParameterFilterRuleFactory,
        Revision,
        RevisionCloud,
        RevisionVisibility,
        TextNote,
        TextNoteType,
        Transaction,
        Transform,
        View3D,
        ViewFamily,
        ViewFamilyType,
        ViewOrientation3D,
        ViewPlan,
        ViewSection,
        XYZ,
    )
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False


# Default pastel palette matching images/04, images/05, images/06 (user-editable per project)
DEFAULT_FILTER_PALETTE = [
    (118, 178, 178),  # teal
    (194, 146, 209),  # purple
    (232, 152, 132),  # salmon
    (179, 189, 118),  # olive
    (240, 174, 112),  # orange
    (158, 212, 186),  # mint
    (224, 136, 146),  # rose
    (152, 162, 214),  # lavender
    (132, 186, 224),  # sky blue
    (216, 198, 128),  # warm sand
]

CATEGORY_COLORS = {
    "C1": (76, 175, 80),     # green columns (matches images/02 & 03)
    "B1": (66, 133, 244),    # steel blue beams
    "F1": (120, 134, 150),   # slate foundations
    "W1": (168, 178, 190),   # exterior concrete walls
    "W2": (214, 219, 224),   # interior gypsum partitions
    "WASH": (110, 185, 220), # wet-area depressed slabs
    "S1": (158, 212, 186),   # general slab fallback
    "R1": (106, 168, 128),   # roof
}


def _el_id_int(eid):
    if eid is None:
        return 0
    if hasattr(eid, "Value"):
        return int(eid.Value)
    return int(eid.IntegerValue)


def _get_solid_fill_id(doc):
    try:
        fp = FillPatternElement.GetFillPatternElementByName(doc, FillPatternTarget.Drafting, "<Solid fill>")
        if fp is not None:
            return fp.Id
    except Exception:
        pass
    for fp in FilteredElementCollector(doc).OfClass(FillPatternElement):
        try:
            pat = fp.GetFillPattern()
            if pat is not None and pat.Target == FillPatternTarget.Drafting and pat.IsSolidFill:
                return fp.Id
        except Exception:
            pass
    return ElementId.InvalidElementId


def _find_bf_filter_group_param_id(doc):
    try:
        it = doc.ParameterBindings.ForwardIterator()
        it.Reset()
        while it.MoveNext():
            k = it.Key
            if k is not None and getattr(k, "Name", None) == "BF_FilterGroup":
                return k.Id
    except Exception:
        pass
    # Fallback: check any element carrying BF_FilterGroup
    for el in FilteredElementCollector(doc).WhereElementIsNotElementType():
        try:
            p = el.LookupParameter("BF_FilterGroup")
            if p is not None:
                return p.Id
        except Exception:
            pass
    return ElementId.InvalidElementId


def _ensure_ogs(solid_id, rgb):
    ogs = OverrideGraphicSettings()
    col = Color(int(rgb[0]), int(rgb[1]), int(rgb[2]))
    if solid_id != ElementId.InvalidElementId:
        ogs.SetSurfaceForegroundPatternId(solid_id)
        ogs.SetSurfaceForegroundPatternColor(col)
        ogs.SetSurfaceForegroundPatternVisible(True)
        ogs.SetCutForegroundPatternId(solid_id)
        ogs.SetCutForegroundPatternColor(col)
        ogs.SetCutForegroundPatternVisible(True)
    return ogs


def _create_or_update_rule_filter(doc, name, bic_list, param_id, match_value):
    cat_ids = List[ElementId]()
    for bic in bic_list:
        cat_ids.Add(ElementId(bic))

    # Build rule-based ElementParameterFilter (never SelectionFilterElement!)
    epf = None
    if param_id != ElementId.InvalidElementId:
        try:
            rule = ParameterFilterRuleFactory.CreateEqualsRule(param_id, str(match_value))
        except Exception:
            try:
                rule = ParameterFilterRuleFactory.CreateEqualsRule(param_id, str(match_value), False)
            except Exception:
                rule = None
        if rule is not None:
            epf = ElementParameterFilter(rule)

    if epf is not None:
        try:
            if not ParameterFilterElement.ElementFilterIsAcceptableForParameterFilterElement(doc, cat_ids, epf):
                epf = None
        except Exception:
            epf = None

    existing = None
    name_low = (name or "").strip().lower()
    for pf in FilteredElementCollector(doc).OfClass(ParameterFilterElement):
        try:
            if family_loader.get_element_name(pf).strip().lower() == name_low:
                existing = pf
                break
        except Exception:
            pass

    if existing is not None:
        try:
            existing.SetCategories(cat_ids)
            if epf is not None:
                existing.SetElementFilter(epf)
        except Exception:
            pass
        return existing, False

    if epf is not None:
        pf = ParameterFilterElement.Create(doc, name, cat_ids, epf)
    else:
        pf = ParameterFilterElement.Create(doc, name, cat_ids)
    return pf, True


def _find_view_family_type(doc, view_family):
    for vft in FilteredElementCollector(doc).OfClass(ViewFamilyType):
        try:
            if vft.ViewFamily == view_family:
                return vft
        except Exception:
            pass
    return None


def _ensure_3d_view(doc, vft_3d, name):
    name_low = name.strip().lower()
    for v in FilteredElementCollector(doc).OfClass(View3D):
        try:
            if not v.IsTemplate and family_loader.get_element_name(v).strip().lower() == name_low:
                return v, False
        except Exception:
            pass
    v3d = View3D.CreateIsometric(doc, vft_3d.Id)
    family_loader.set_element_name(v3d, name)
    shared_params.tag_element(v3d, "BF-VIEW-" + name.replace(" ", "_")[:24], "DOC-VIEW", "QA")
    return v3d, True


def read_and_log_base_points(doc, data_dir=None):
    """Read Project Base Point & Survey Point (never silently move, never invent zero)."""
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "No active Revit document."}

    def _pt_info(bp):
        if bp is None:
            return None
        pos = bp.Position
        spos = bp.SharedPosition
        ns = round(float(spos.Y), 4) if spos else 0.0
        ew = round(float(spos.X), 4) if spos else 0.0
        el = round(float(spos.Z), 4) if spos else 0.0
        angle_deg = 0.0
        try:
            pa = bp.get_Parameter(BuiltInParameter.BASEPOINT_ANGLETON_PARAM)
            if pa is not None and pa.HasValue:
                angle_deg = round(math.degrees(float(pa.AsDouble())), 4)
        except Exception:
            pass
        clipped = None
        try:
            if bp.IsShared:
                clipped = bool(bp.Clipped)
        except Exception:
            clipped = None
        return {
            "isShared": bool(bp.IsShared),
            "internalOriginFt": {"x": round(float(pos.X), 4), "y": round(float(pos.Y), 4), "z": round(float(pos.Z), 4)},
            "sharedPositionFt": {"ns": ns, "ew": ew, "elev": el},
            "angleToTrueNorthDeg": angle_deg,
            "clipped": clipped,
        }

    pbp = None
    sp = None
    site_name = ""
    try:
        pbp = BasePoint.GetProjectBasePoint(doc)
    except Exception:
        pass
    try:
        sp = BasePoint.GetSurveyPoint(doc)
    except Exception:
        pass
    try:
        if doc.ActiveProjectLocation is not None:
            site_name = family_loader.get_element_name(doc.ActiveProjectLocation)
    except Exception:
        pass

    result = {
        "ok": True,
        "activeSite": site_name,
        "projectBasePoint": _pt_info(pbp),
        "surveyPoint": _pt_info(sp),
        "timestampUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "note": "Read-only capture; points never moved silently.",
    }
    if data_dir:
        try:
            log_dir = os.path.join(data_dir, "logs")
            if not os.path.isdir(log_dir):
                os.makedirs(log_dir)
            with open(os.path.join(log_dir, "base-points.json"), "w") as f:
                json.dump(result, f, indent=2)
        except Exception:
            pass
    return result


def apply_bf_filters_and_views(doc, env=None, payload=None):
    """
    Create/update rule-based ParameterFilterElements (Projection/Surface + Cut solid fill overrides),
    tag elements with BF_FilterGroup + Mark, and build saved 3D views:
      - SLAB OVERALL 3D DRAWING (all slabs coloured by room/pour filter, WASH hidden by default or configured)
      - BF-3D COLUMNS ONLY, BF-3D BEAMS ONLY, BF-3D SLABS ONLY, BF-3D FOUNDATIONS ONLY, BF-3D WALLS ONLY
    """
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "No active Revit document."}

    data_dir = (env or {}).get("BEAMFORGE_DATA_DIR") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "Beamforge")
    payload = payload or {}
    show_wash_in_overall = bool(payload.get("showWashInOverall", False))
    user_palette = payload.get("palette") or {}

    filters_created = 0
    views_created = 0
    group_counts = {}
    view_readbacks = []
    errors = []

    tx = Transaction(doc, "Beamforge VG Filters & Category 3D Views")
    tx.Start()
    try:
        shared_params.ensure_shared_parameters(doc, data_dir)
        solid_id = _get_solid_fill_id(doc)
        param_id = _find_bf_filter_group_param_id(doc)

        # 1. Assign BF_FilterGroup + Mark cleanly to every BF_ID-tagged model element
        floor_groups = set()
        for el in FilteredElementCollector(doc).WhereElementIsNotElementType():
            try:
                p_id = el.LookupParameter("BF_ID")
                if p_id is None or not p_id.HasValue:
                    continue
                bf_id = p_id.AsString() or ""
                if not bf_id or bf_id.startswith("DOC-") or bf_id.startswith("BF-VIEW"):
                    continue
                p_code = el.LookupParameter("BF_Code")
                p_flr = el.LookupParameter("BF_Floor")
                bf_code = (p_code.AsString() if p_code and p_code.HasValue else "") or ""
                bf_flr = (p_flr.AsString() if p_flr and p_flr.HasValue else "") or ""
                p_fg = el.LookupParameter("BF_FilterGroup")
                cur_fg = (p_fg.AsString() if p_fg and p_fg.HasValue else "") or ""
                if not cur_fg:
                    if el.Category is not None and _el_id_int(el.Category.Id) == int(BuiltInCategory.OST_Floors):
                        if "step-02" in bf_id.lower() or "bath" in bf_id.lower() or "wash" in bf_id.lower():
                            cur_fg = "WASH"
                        elif "step-01" in bf_id.lower() or "living" in bf_id.lower():
                            cur_fg = (bf_flr + " SLAB LIVING").strip()
                        else:
                            cur_fg = (bf_flr + " SLAB MAIN").strip()
                    elif bf_code.upper().startswith("C1"):
                        cur_fg = "C1"
                    elif bf_code.upper().startswith("B1"):
                        cur_fg = "B1"
                    elif bf_code.upper().startswith("F1"):
                        cur_fg = "F1"
                    elif bf_code.upper().startswith("W1"):
                        cur_fg = "W1"
                    elif bf_code.upper().startswith("W2"):
                        cur_fg = "W2"
                    elif bf_code.upper().startswith("R1"):
                        cur_fg = "R1"
                if cur_fg:
                    if p_fg is not None and not p_fg.IsReadOnly:
                        p_fg.Set(cur_fg)
                    # Note: Do NOT write shared group names into ALL_MODEL_MARK — Revit raises
                    # "Elements have duplicate Mark values" warnings. Filters key strictly off BF_FilterGroup.
                    group_counts[cur_fg] = group_counts.get(cur_fg, 0) + 1
                    if el.Category is not None and _el_id_int(el.Category.Id) == int(BuiltInCategory.OST_Floors):
                        floor_groups.add(cur_fg)
            except Exception:
                pass

        # 2. Create/update rule-based ParameterFilterElements for every structural category + slab zone
        filter_defs = [
            ("C1", [BuiltInCategory.OST_StructuralColumns], CATEGORY_COLORS["C1"]),
            ("B1", [BuiltInCategory.OST_StructuralFraming], CATEGORY_COLORS["B1"]),
            ("F1", [BuiltInCategory.OST_StructuralFoundation], CATEGORY_COLORS["F1"]),
            ("W1", [BuiltInCategory.OST_Walls], CATEGORY_COLORS["W1"]),
            ("W2", [BuiltInCategory.OST_Walls], CATEGORY_COLORS["W2"]),
            ("R1", [BuiltInCategory.OST_Roofs], CATEGORY_COLORS["R1"]),
        ]
        slab_sorted = sorted(floor_groups)
        for idx_s, sname in enumerate(slab_sorted):
            if sname.upper() == "WASH":
                rgb = user_palette.get(sname) or CATEGORY_COLORS["WASH"]
            else:
                rgb = user_palette.get(sname) or DEFAULT_FILTER_PALETTE[idx_s % len(DEFAULT_FILTER_PALETTE)]
            filter_defs.append((sname, [BuiltInCategory.OST_Floors], rgb))

        filter_objs = {}
        for fname, bics, rgb in filter_defs:
            try:
                pf, is_new = _create_or_update_rule_filter(doc, fname, bics, param_id, fname)
                if pf is not None:
                    filter_objs[fname] = (pf, _ensure_ogs(solid_id, rgb))
                    if is_new:
                        filters_created += 1
            except Exception as exf:
                errors.append("Filter '{0}': {1}".format(fname, family_loader.to_text(exf)))

        # 3. Create saved 3D Views (SLAB OVERALL 3D DRAWING + category-only 3D views)
        vft_3d = _find_view_family_type(doc, ViewFamily.ThreeDimensional)
        if vft_3d is not None:
            model_bics_all = [
                BuiltInCategory.OST_Walls,
                BuiltInCategory.OST_Doors,
                BuiltInCategory.OST_Windows,
                BuiltInCategory.OST_StructuralColumns,
                BuiltInCategory.OST_StructuralFraming,
                BuiltInCategory.OST_StructuralFoundation,
                BuiltInCategory.OST_Floors,
                BuiltInCategory.OST_Roofs,
                BuiltInCategory.OST_Stairs,
                BuiltInCategory.OST_Furniture,
                BuiltInCategory.OST_PlumbingFixtures,
                BuiltInCategory.OST_SpecialityEquipment,
                BuiltInCategory.OST_Casework,
                BuiltInCategory.OST_Grids,
                BuiltInCategory.OST_Levels,
            ]
            view_specs = [
                ("SLAB OVERALL 3D DRAWING", [BuiltInCategory.OST_Floors, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_StructuralFraming], True),
                ("BF-3D COLUMNS ONLY", [BuiltInCategory.OST_StructuralColumns], False),
                ("BF-3D BEAMS ONLY", [BuiltInCategory.OST_StructuralFraming], False),
                ("BF-3D SLABS ONLY", [BuiltInCategory.OST_Floors], False),
                ("BF-3D FOUNDATIONS ONLY", [BuiltInCategory.OST_StructuralFoundation], False),
                ("BF-3D WALLS ONLY", [BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows], False),
            ]
            for vname, visible_bics, is_overall in view_specs:
                try:
                    v3d, is_new = _ensure_3d_view(doc, vft_3d, vname)
                    if is_new:
                        views_created += 1
                    # Permanent Shaded display style so VG solid-fill overrides read crisply
                    try:
                        from Autodesk.Revit.DB import DisplayStyle
                        v3d.DisplayStyle = DisplayStyle.Shading
                    except Exception:
                        pass
                    vis_set = set(int(b) for b in visible_bics)
                    for bic in model_bics_all:
                        try:
                            cid = ElementId(bic)
                            if v3d.CanCategoryBeHidden(cid):
                                v3d.SetCategoryHidden(cid, int(bic) not in vis_set)
                        except Exception:
                            pass
                    # Apply all relevant filters + Projection/Surface & Cut solid fill overrides
                    for fname, (pf, ogs) in filter_objs.items():
                        try:
                            v3d.SetFilterOverrides(pf.Id, ogs)
                            if is_overall and fname.upper() == "WASH":
                                v3d.SetFilterVisibility(pf.Id, show_wash_in_overall)
                            else:
                                v3d.SetFilterVisibility(pf.Id, True)
                        except Exception:
                            pass
                    doc.Regenerate()
                    vis_cnt = len(list(FilteredElementCollector(doc, v3d.Id).WhereElementIsNotElementType()))
                    view_readbacks.append({"viewName": vname, "viewElementId": _el_id_int(v3d.Id), "visibleElementCount": vis_cnt})
                except Exception as exv:
                    errors.append("View '{0}': {1}".format(vname, family_loader.to_text(exv)))

        tx.Commit()
    except Exception as ex:
        try:
            if tx.HasStarted():
                tx.RollBack()
        except Exception:
            pass
        errors.append(family_loader.to_text(ex))

    return {
        "ok": len(errors) == 0,
        "filtersCreated": filters_created,
        "totalFilters": len(filter_objs) if 'filter_objs' in locals() else 0,
        "viewsCreated": views_created,
        "groupCounts": group_counts,
        "views": view_readbacks,
        "errors": errors,
    }


def _ensure_unissued_qa_revision(doc):
    target_desc = "Beamforge check - parameters not found / clashes"
    for rid in Revision.GetAllRevisionIds(doc):
        rev = doc.GetElement(rid)
        if rev is not None and not rev.Issued and (rev.Description or "").strip() == target_desc:
            return rev
    rev = Revision.Create(doc)
    rev.Description = target_desc
    try:
        rev.Visibility = RevisionVisibility.CloudAndTagVisible
    except Exception:
        pass
    return rev


def create_qa_revision_clouds(doc, env=None, issues=None):
    """Create red QA RevisionClouds + TextNote problem statements in Plan view (never 3D!)."""
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "No active Revit document."}
    issues = list(issues or [])
    if not issues:
        return {"ok": True, "cloudsCreated": 0, "rfiCount": 0, "errors": []}

    data_dir = (env or {}).get("BEAMFORGE_DATA_DIR") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "Beamforge")
    plan_view = None
    for vp in FilteredElementCollector(doc).OfClass(ViewPlan):
        try:
            if not vp.IsTemplate and vp.GenLevel is not None:
                nm = family_loader.get_element_name(vp).lower()
                if "ground" in nm or "l1" in nm or "level 1" in nm:
                    plan_view = vp
                    break
                if plan_view is None:
                    plan_view = vp
        except Exception:
            pass
    if plan_view is None:
        return {"ok": False, "error": "No plan ViewPlan available for revision clouds."}

    clouds_created = 0
    errors = []
    rfi_entries = []

    tx = Transaction(doc, "Beamforge QA Revision Clouds")
    tx.Start()
    try:
        rev = _ensure_unissued_qa_revision(doc)
        # Override RevisionCloud category line color to RED inside this plan view only
        try:
            rc_ogs = OverrideGraphicSettings()
            rc_ogs.SetProjectionLineColor(Color(220, 38, 38))
            rc_ogs.SetProjectionLineWeight(5)
            plan_view.SetCategoryOverrides(ElementId(BuiltInCategory.OST_RevisionClouds), rc_ogs)
        except Exception:
            pass

        tn_types = list(FilteredElementCollector(doc).OfClass(TextNoteType))
        tn_type_id = tn_types[0].Id if tn_types else ElementId.InvalidElementId
        z = float(plan_view.GenLevel.Elevation)

        existing_keys = set()
        for existing_rc in FilteredElementCollector(doc, plan_view.Id).OfClass(RevisionCloud):
            try:
                pe = existing_rc.LookupParameter("BF_ID")
                if pe is not None and pe.HasValue:
                    existing_keys.add((pe.AsString() or "").strip())
            except Exception:
                pass
            try:
                pc = existing_rc.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                if pc is not None and pc.HasValue:
                    cval = (pc.AsString() or "").strip()
                    if cval.startswith("QA-RC-"):
                        existing_keys.add(cval)
            except Exception:
                pass

        for iss in issues:
            try:
                cx = float(iss.get("x", 0.0))
                cy = float(iss.get("y", 0.0))
                pad = float(iss.get("padFt", 2.5))
                msg = str(iss.get("problemText") or iss.get("message") or "Missing parameter / clash — review RFI.")
                section_ref = str(iss.get("sectionRef") or "")
                key = str(iss.get("key") or msg[:32]).replace(" ", "_")
                bf_tag = "QA-RC-" + key
                if bf_tag in existing_keys:
                    rfi_entries.append({
                        "key": key,
                        "viewName": family_loader.get_element_name(plan_view),
                        "status": "skipped_existing",
                        "message": msg,
                        "sectionRef": section_ref,
                        "locationFt": {"x": cx, "y": cy},
                    })
                    continue

                pts = [
                    XYZ(cx - pad, cy + pad, z),
                    XYZ(cx + pad, cy + pad, z),
                    XYZ(cx + pad, cy - pad, z),
                    XYZ(cx - pad, cy - pad, z),
                ]
                curves = List[Curve]()
                for i in range(4):
                    curves.Add(Line.CreateBound(pts[i], pts[(i + 1) % 4]))
                rc = RevisionCloud.Create(doc, plan_view, rev.Id, curves)
                if rc is not None:
                    shared_params.tag_element(rc, bf_tag, "QA-RC", family_loader.get_element_name(plan_view))
                    try:
                        pc = rc.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                        if pc is not None and not pc.IsReadOnly:
                            pc.Set(bf_tag)
                    except Exception:
                        pass
                    clouds_created += 1
                    if tn_type_id != ElementId.InvalidElementId:
                        note_text = "BF QA: " + msg + ((" | Section: " + section_ref) if section_ref else "")
                        TextNote.Create(doc, plan_view.Id, XYZ(cx + pad + 0.5, cy + pad, z), note_text, tn_type_id)
                    # Small section/reference marker tick adjacent to cloud
                    try:
                        ml = Line.CreateBound(XYZ(cx - pad - 1.2, cy, z), XYZ(cx + pad + 1.2, cy, z))
                        doc.Create.NewDetailCurve(plan_view, ml)
                    except Exception:
                        pass
                    rfi_entries.append({
                        "key": key,
                        "viewName": family_loader.get_element_name(plan_view),
                        "cloudElementId": _el_id_int(rc.Id),
                        "status": "created",
                        "message": msg,
                        "sectionRef": section_ref,
                        "locationFt": {"x": cx, "y": cy},
                    })
            except Exception as exi:
                errors.append(family_loader.to_text(exi))

        tx.Commit()
    except Exception as ex:
        try:
            if tx.HasStarted():
                tx.RollBack()
        except Exception:
            pass
        errors.append(family_loader.to_text(ex))

    try:
        log_dir = os.path.join(data_dir, "logs")
        if not os.path.isdir(log_dir):
            os.makedirs(log_dir)
        with open(os.path.join(log_dir, "qa-revision-clouds.json"), "w") as f:
            json.dump({"entries": rfi_entries, "errors": errors}, f, indent=2)
    except Exception:
        pass

    return {
        "ok": len(errors) == 0,
        "cloudsCreated": clouds_created,
        "rfiCount": len(rfi_entries),
        "rfiEntries": rfi_entries,
        "errors": errors,
    }
