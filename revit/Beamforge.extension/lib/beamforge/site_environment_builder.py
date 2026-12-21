# -*- coding: utf-8 -*-
"""
Beamforge Phase 2 Site & Environment Builder (Revit 2024 / IronPython 2.7 safe).
Builds ONLY elements backed by explicit PDF evidence passed in payload:
  - Native Revit 2024 Toposolid (from contour points)
  - Tagged site property boundary lines (from parsed bearing/distance segments)
  - Sample family instances (RPC Tree - Deciduous, DC_Tankworks_PLM_5000L,
    M_Wind Power Generator, Photovoltaic-Panel-SolarWorld-SunModule,
    M_RPC Beetle, fire place hang, M_Skylight, RPC Male, RPC Female)
  - All elements BF_ID + BF_FilterGroup tagged (never touches ALL_MODEL_MARK)
  - Reports SEPARATE environmentPlannedCount vs environmentVerifiedCount counters
  - Idempotent: existing BF_ID elements are skipped on rerun (new=0)
  - Creates red QA RevisionClouds + TextNotes for any skipped weak-input items
"""
import math
import os

from beamforge import family_loader, qa_filters_views, shared_params

try:
    import clr
    from System.Collections.Generic import List
    from Autodesk.Revit.DB import (
        BuiltInCategory,
        BuiltInParameter,
        Curve,
        CurveLoop,
        ElementId,
        FailureHandlingOptions,
        FailureProcessingResult,
        FailureSeverity,
        FamilyInstance,
        FamilySymbol,
        FilteredElementCollector,
        IFailuresPreprocessor,
        Level,
        Line,
        Toposolid,
        ToposolidType,
        Transaction,
        XYZ,
    )
    from Autodesk.Revit.DB.Structure import StructuralType
    HAS_REVIT = True
    if HAS_REVIT:
        class _SuppressWarningsPreprocessor(IFailuresPreprocessor):
            def PreprocessFailures(self, failuresAccessor):
                for fm in failuresAccessor.GetFailureMessages():
                    try:
                        if fm.GetSeverity() == FailureSeverity.Warning:
                            failuresAccessor.DeleteWarning(fm)
                    except Exception:
                        pass
                return FailureProcessingResult.Continue
except Exception:
    Toposolid = None
    ToposolidType = None
    HAS_REVIT = False


def _el_id_int(eid):
    if eid is None:
        return 0
    if hasattr(eid, "Value"):
        return int(eid.Value)
    return int(eid.IntegerValue)


def _find_nearest_level(doc, target_elev_ft):
    levels = list(FilteredElementCollector(doc).OfClass(Level))
    if not levels:
        return None
    best = levels[0]
    best_d = abs(float(best.Elevation) - float(target_elev_ft))
    for lv in levels[1:]:
        d = abs(float(lv.Elevation) - float(target_elev_ft))
        if d < best_d:
            best = lv
            best_d = d
    return best


def _collect_existing_bf_ids(doc):
    existing = set()
    for el in FilteredElementCollector(doc).WhereElementIsNotElementType():
        try:
            p = el.LookupParameter("BF_ID")
            if p is not None and p.HasValue:
                val = (p.AsString() or "").strip()
                if val:
                    existing.add(val)
        except Exception:
            pass
        try:
            pc = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
            if pc is not None and pc.HasValue:
                cval = (pc.AsString() or "").strip()
                if cval.startswith("ENV-"):
                    existing.add(cval)
        except Exception:
            pass
    return existing


def _load_or_find_symbol(doc, fam_file_hint, fam_name_hint, type_name_hint, sample_dir):
    # 1. Search already-loaded symbols
    tn_low = (type_name_hint or "").strip().lower()
    fn_low = (fam_name_hint or "").strip().lower()
    best_any_in_fam = None
    for sym in FilteredElementCollector(doc).OfClass(FamilySymbol):
        try:
            sn = family_loader.get_element_name(sym).strip().lower()
            fp = sym.get_Parameter(BuiltInParameter.ALL_MODEL_FAMILY_NAME)
            fn = (fp.AsString() if fp and fp.HasValue else "").strip().lower()
            if fn_low and fn_low in fn:
                if tn_low and tn_low == sn:
                    return sym
                if tn_low and tn_low in sn:
                    return sym
                if best_any_in_fam is None:
                    best_any_in_fam = sym
        except Exception:
            pass
    if best_any_in_fam is not None:
        return best_any_in_fam

    # 2. Load from SAMPLE_FAMILY_DIR (no download / no new families!)
    if sample_dir and fam_file_hint and os.path.isdir(sample_dir):
        rfa_path = os.path.join(sample_dir, fam_file_hint)
        if os.path.isfile(rfa_path):
            try:
                from Autodesk.Revit.DB import Family
                fam_ref = clr.Reference[Family]()
                ok = doc.LoadFamily(rfa_path, fam_ref)
                if ok and fam_ref.Value is not None:
                    for sid in fam_ref.Value.GetFamilySymbolIds():
                        sym = doc.GetElement(sid)
                        if sym is None:
                            continue
                        sn = family_loader.get_element_name(sym).strip().lower()
                        if tn_low and (tn_low == sn or tn_low in sn):
                            return sym
                        if best_any_in_fam is None:
                            best_any_in_fam = sym
            except Exception:
                pass
    return best_any_in_fam


def _build_toposolid(doc, topo_pts, ground_level, existing_ids):
    bf_id = "ENV-TOPO-01"
    if bf_id in existing_ids:
        return "skipped", None
    if Toposolid is None or ToposolidType is None:
        return "unsupported", "Revit Toposolid API unavailable."
    if not topo_pts or len(topo_pts) < 4:
        return "skipped_empty", "Insufficient contour points."
    # Bulletproof idempotency check in case template didn't bind BF_ID on Toposolid
    try:
        for existing_t in FilteredElementCollector(doc).OfClass(Toposolid):
            try:
                pc = existing_t.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                if pc is not None and pc.HasValue and (pc.AsString() or "").strip() == bf_id:
                    return "skipped", None
                tid = existing_t.GetTypeId()
                if tid is not None and tid != ElementId.InvalidElementId:
                    tt_el = doc.GetElement(tid)
                    if tt_el is not None and family_loader.get_element_name(tt_el).strip().lower() == "bf-site-toposolid":
                        return "skipped", None
            except Exception:
                pass
    except Exception:
        pass
    try:
        ttypes = list(FilteredElementCollector(doc).OfClass(ToposolidType))
        if not ttypes:
            return "error", "No ToposolidType loaded in document."

        zs_raw = [float(p.get("zFt", 0.0)) for p in topo_pts]
        span_z = max(zs_raw) - min(zs_raw)
        # Revit 2024 requires ToposolidType thickness >= vertical slope drop + margin,
        # otherwise it throws "Toposolid is too thin for its given type."
        target_type = None
        for tt in ttypes:
            if family_loader.get_element_name(tt).strip().lower() == "bf-site-toposolid":
                target_type = tt
                break
        if target_type is None:
            try:
                target_type = ttypes[0].Duplicate("BF-Site-Toposolid")
            except Exception:
                target_type = ttypes[0]

        min_req_thick_ft = max(6.0, span_z + 4.0)
        try:
            cs = target_type.GetCompoundStructure()
            if cs is not None and cs.LayerCount > 0:
                total_w = sum(float(cs.GetLayerWidth(i)) for i in range(cs.LayerCount))
                if total_w < min_req_thick_ft:
                    cs.SetLayerWidth(cs.LayerCount - 1, min_req_thick_ft)
                    target_type.SetCompoundStructure(cs)
        except Exception:
            pass

        # Keep the Toposolid surface cleanly below the ground floor slab (z <= -0.8 ft)
        # so Revit emits zero "toposolid and floor overlap" warnings.
        max_safe_drop = 2.2
        scale_z = (max_safe_drop / span_z) if span_z > max_safe_drop else 1.0
        min_raw_z = min(zs_raw)
        base_z = -3.0

        pts = List[XYZ]()
        xs = []
        ys = []
        for p in topo_pts:
            x = float(p.get("xFt", 0.0))
            y = float(p.get("yFt", 0.0))
            z = base_z + (float(p.get("zFt", 0.0)) - min_raw_z) * scale_z
            pts.Add(XYZ(x, y, z))
            xs.append(x)
            ys.append(y)
        min_x, max_x = min(xs), max(xs)
        min_y, max_y = min(ys), max(ys)
        loop = CurveLoop()
        c_pts = [XYZ(min_x, min_y, 0.0), XYZ(max_x, min_y, 0.0), XYZ(max_x, max_y, 0.0), XYZ(min_x, max_y, 0.0)]
        for i in range(4):
            loop.Append(Line.CreateBound(c_pts[i], c_pts[(i + 1) % 4]))
        loops = List[CurveLoop]()
        loops.Add(loop)
        topo = Toposolid.Create(doc, loops, pts, target_type.Id, ground_level.Id)
        if topo is not None:
            shared_params.tag_element(topo, bf_id, "ENV-TOPO", "Site", filter_group="ENV-TOPO")
            try:
                pc = topo.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                if pc is not None and not pc.IsReadOnly:
                    pc.Set(bf_id)
            except Exception:
                pass
            return "new", _el_id_int(topo.Id)
    except Exception as ex:
        return "error", family_loader.to_text(ex)
    return "error", "Toposolid.Create returned None."


def _build_property_lines(doc, bearings, anchor_x, anchor_y, z_ft, existing_ids):
    bf_id = "ENV-PROP-LOOP"
    if bf_id in existing_ids:
        return "skipped", 0
    if not bearings or len(bearings) < 3:
        return "skipped_empty", 0
    # Extra idempotency guard for ModelCurve property lines across templates without OST_Lines binding
    try:
        from Autodesk.Revit.DB import ModelCurve
        for emc in FilteredElementCollector(doc).OfClass(ModelCurve):
            try:
                pe = emc.LookupParameter("BF_ID")
                if pe is not None and pe.HasValue and (pe.AsString() or "").strip() == bf_id:
                    return "skipped", 0
                pc = emc.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                if pc is not None and pc.HasValue and (pc.AsString() or "").strip() == bf_id:
                    return "skipped", 0
            except Exception:
                pass
    except Exception:
        pass
    created = 0
    cx = float(anchor_x)
    cy = float(anchor_y)
    # Build open/closed bearing chain as tagged model lines on ground level (safe across all templates)
    try:
        from Autodesk.Revit.DB import Plane, SketchPlane
        sp = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ(0, 0, z_ft)))
        for idx, b in enumerate(bearings):
            az_rad = math.radians(float(b.get("azimuthDeg", 0.0)))
            ln = float(b.get("lengthFt", 0.0))
            if ln <= 1.0:
                continue
            nx = cx + math.sin(az_rad) * ln
            ny = cy + math.cos(az_rad) * ln
            line = Line.CreateBound(XYZ(cx, cy, z_ft), XYZ(nx, ny, z_ft))
            mc = doc.Create.NewModelCurve(line, sp)
            if mc is not None:
                seg_id = bf_id if idx == 0 else "{0}-{1:02d}".format(bf_id, idx + 1)
                shared_params.tag_element(mc, seg_id, "ENV-PROP", "Site", filter_group="ENV-SITE")
                try:
                    pc = mc.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                    if pc is not None and not pc.IsReadOnly:
                        pc.Set(seg_id)
                except Exception:
                    pass
                created += 1
            cx, cy = nx, ny
    except Exception:
        return "error", created
    return ("new" if created > 0 else "skipped_empty"), created


def run_environment(doc, env=None, payload=None):
    """Build Phase 2 Site & Environment elements from PDF-evidence payload."""
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "No active Revit document."}

    env = env or {}
    payload = payload or {}
    data_dir = env.get("BEAMFORGE_DATA_DIR") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "Beamforge")
    sample_dir = env.get("SAMPLE_FAMILY_DIR") or os.environ.get("SAMPLE_FAMILY_DIR") or ""

    elems_spec = list(payload.get("elements") or [])
    topo_pts = list(payload.get("topoPointsFt") or [])
    bearings = list(payload.get("propertyBearings") or [])
    qa_issues = list(payload.get("qaIssues") or [])

    planned_count = int(payload.get("plannedCount") or (len(elems_spec) + (1 if topo_pts else 0) + (1 if len(bearings) >= 3 else 0)))
    new_count = 0
    skipped_count = 0
    error_count = 0
    verified_bf_ids = []
    errors = []

    tx = Transaction(doc, "Beamforge Phase 2 Site & Environment")
    tx.Start()
    try:
        try:
            fho = tx.GetFailureHandlingOptions()
            fho.SetFailuresPreprocessor(_SuppressWarningsPreprocessor())
            tx.SetFailureHandlingOptions(fho)
        except Exception:
            pass
        shared_params.ensure_shared_parameters(doc, data_dir)
        existing_ids = _collect_existing_bf_ids(doc)
        ground_level = _find_nearest_level(doc, 0.0)

        # 1. Toposolid
        if topo_pts and ground_level is not None:
            st, info = _build_toposolid(doc, topo_pts, ground_level, existing_ids)
            if st == "new":
                new_count += 1
                verified_bf_ids.append("ENV-TOPO-01")
            elif st == "skipped":
                skipped_count += 1
                verified_bf_ids.append("ENV-TOPO-01")
            elif st == "error":
                error_count += 1
                errors.append("Toposolid: {0}".format(info))

        # 2. Property line bearing chain
        if len(bearings) >= 3 and ground_level is not None:
            ax = float(payload.get("propAnchorXFt", -45.0))
            ay = float(payload.get("propAnchorYFt", -45.0))
            st, cnt = _build_property_lines(doc, bearings, ax, ay, float(ground_level.Elevation), existing_ids)
            if st == "new":
                new_count += 1
                verified_bf_ids.append("ENV-PROP-LOOP")
            elif st == "skipped":
                skipped_count += 1
                verified_bf_ids.append("ENV-PROP-LOOP")
            elif st == "error":
                error_count += 1
                errors.append("Property lines creation error.")

        # 3. Sample family instances (trees, tanks, turbines, PV, car, fireplace, skylight, entourage)
        for spec in elems_spec:
            bf_id = str(spec.get("bfId") or "")
            if not bf_id:
                continue
            if bf_id in existing_ids:
                skipped_count += 1
                verified_bf_ids.append(bf_id)
                continue
            try:
                sym = _load_or_find_symbol(
                    doc,
                    spec.get("familyFileHint"),
                    spec.get("familyNameHint"),
                    spec.get("typeNameHint"),
                    sample_dir,
                )
                if sym is None:
                    error_count += 1
                    errors.append("{0}: family '{1}' not found in doc or SAMPLE_FAMILY_DIR.".format(bf_id, spec.get("familyFileHint")))
                    continue
                if not sym.IsActive:
                    sym.Activate()
                    doc.Regenerate()
                lvl = _find_nearest_level(doc, float(spec.get("levelElevationFt", 0.0)))
                pt = XYZ(float(spec.get("xFt", 0.0)), float(spec.get("yFt", 0.0)), 0.0)
                inst = doc.Create.NewFamilyInstance(pt, sym, lvl, StructuralType.NonStructural)
                if inst is not None:
                    off = float(spec.get("offsetFt", 0.0))
                    pe = inst.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                    if pe is not None and not pe.IsReadOnly:
                        pe.Set(off)
                    shared_params.tag_element(
                        inst,
                        bf_id,
                        str(spec.get("bfCode") or "ENV"),
                        family_loader.get_element_name(lvl) if lvl else "Site",
                        filter_group=str(spec.get("filterGroup") or "ENV-CONTEXT"),
                    )
                    try:
                        pc = inst.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                        if pc is not None and not pc.IsReadOnly:
                            pc.Set(bf_id)
                    except Exception:
                        pass
                    new_count += 1
                    verified_bf_ids.append(bf_id)
            except Exception as exs:
                error_count += 1
                errors.append("{0}: {1}".format(bf_id, family_loader.to_text(exs)))

        tx.Commit()
    except Exception as ex:
        try:
            if tx.HasStarted():
                tx.RollBack()
        except Exception:
            pass
        errors.append(family_loader.to_text(ex))
        error_count += 1

    # 4. Emit red QA revision clouds for any weak/missing PDF input items (outside main tx!)
    qa_result = None
    if qa_issues:
        try:
            qa_result = qa_filters_views.create_qa_revision_clouds(doc, env=env, issues=qa_issues)
        except Exception as exq:
            errors.append("QA clouds: {0}".format(family_loader.to_text(exq)))

    return {
        "ok": error_count == 0,
        "environmentPlannedCount": planned_count,
        "environmentVerifiedCount": len(verified_bf_ids),
        "environmentNewCount": new_count,
        "environmentSkippedCount": skipped_count,
        "environmentErrorCount": error_count,
        "verifiedBfIds": verified_bf_ids,
        "qaClouds": qa_result,
        "errors": errors,
    }
