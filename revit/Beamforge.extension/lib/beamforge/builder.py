# -*- coding: utf-8 -*-
"""
Revit 2024 Model Builder executed inside Revit API ExternalEvent context.
Builds in named transactions per element group so one group failure never rolls back an entire floor.
"""
import math
from beamforge import family_loader, shared_params

try:
    import clr
    from System.Collections.Generic import List
    from Autodesk.Revit.DB import (
        Arc,
        BuiltInCategory,
        BuiltInParameter,
        Ceiling,
        CurveArray,
        CurveLoop,
        DWGImportOptions,
        Element,
        ElementId,
        ElementTransformUtils,
        FailureProcessingResult,
        FailureSeverity,
        FamilyInstance,
        FilteredElementCollector,
        Floor,
        FloorType,
        GeometryInstance,
        IFailuresPreprocessor,
        ImportColorMode,
        ImportInstance,
        ImportPlacement,
        IndependentTag,
        Level,
        Line,
        LinkElementId,
        LocationPoint,
        Options,
        OverrideGraphicSettings,
        PolyLine,
        Reference,
        TagOrientation,
        Transaction,
        UV,
        ViewPlan,
        Wall,
        WallKind,
        WallType,
        XYZ,
    )
    from Autodesk.Revit.DB.Architecture import Room
    from Autodesk.Revit.DB.Structure import StructuralType
    HAS_REVIT = True
except ImportError as _revit_import_err:
    HAS_REVIT = False
    _REVIT_IMPORT_ERR = str(_revit_import_err)


GROUP_CATEGORY_MAP = {
    "foundation": ("footing",),
    "columns": ("column",),
    "beams": ("beam",),
    "walls": ("wall",),
    "slabs": ("slab",),
    "openings": ("door", "window", "opening"),
    "stairs": ("stair",),
    "ceilings": ("ceiling",),
    "rooms": ("room",),
    "furniture": ("furniture", "fixture"),
}


if HAS_REVIT:
    class _SuppressWarningsPreprocessor(IFailuresPreprocessor):
        def PreprocessFailures(self, failuresAccessor):
            try:
                for f in list(failuresAccessor.GetFailureMessages()):
                    if f.GetSeverity() == FailureSeverity.Warning:
                        failuresAccessor.DeleteWarning(f)
            except Exception:
                pass
            return FailureProcessingResult.Continue


def _attach_warning_suppressor(tx, clear_after_rollback=False):
    try:
        fopts = tx.GetFailureHandlingOptions()
        fopts.SetFailuresPreprocessor(_SuppressWarningsPreprocessor())
        if clear_after_rollback:
            fopts.SetClearAfterRollback(True)
        tx.SetFailureHandlingOptions(fopts)
    except Exception:
        pass


def _safe_rollback(tx):
    try:
        if tx is not None and tx.HasStarted() and not tx.HasEnded():
            tx.RollBack()
    except Exception:
        pass


def _short_curve_tolerance(doc):
    try:
        return max(0.01, float(doc.Application.ShortCurveTolerance))
    except Exception:
        return 0.01


def _get_element_name(elem):
    return family_loader.get_element_name(elem)


def _set_element_name(elem, name):
    return family_loader.set_element_name(elem, name)


def _element_id_int(elem_id):
    return family_loader.get_element_id_int(elem_id)


def _is_structural_column_symbol(sym):
    try:
        cat = sym.Category
        if cat is not None:
            bic_id = _element_id_int(cat.Id)
            return bic_id == int(BuiltInCategory.OST_StructuralColumns)
    except Exception:
        pass
    return True


def ensure_level(doc, name, elevation_ft):
    elev = float(elevation_ft)
    target_name = family_loader.to_text(name)
    for lvl in FilteredElementCollector(doc).OfClass(Level):
        lvl_name = _get_element_name(lvl)
        if lvl_name == target_name or abs(lvl.Elevation - elev) < 1e-3:
            return lvl
    lvl = Level.Create(doc, elev)
    _set_element_name(lvl, target_name)
    return lvl


def find_element_by_bf_id_or_unique_id(doc, bf_id, revit_unique_id=None):
    if revit_unique_id:
        try:
            el = doc.GetElement(revit_unique_id)
            if el is not None:
                return el
        except Exception:
            pass
    if not bf_id:
        return None
    target_id = family_loader.to_text(bf_id)
    for el in FilteredElementCollector(doc).WhereElementIsNotElementType():
        p = el.LookupParameter("BF_ID")
        if p is not None and p.AsString() == target_id:
            return el
    return None


def execute_job(doc, env, job):
    if not HAS_REVIT:
        return {"ok": False, "jobId": job.get("jobId", ""), "outcomes": [], "errors": [{"group": "revit", "bfId": None, "message": "Revit API imports unavailable: " + globals().get("_REVIT_IMPORT_ERR", "unknown")}]}
    if doc is None:
        return {"ok": False, "jobId": job.get("jobId", ""), "outcomes": [], "errors": [{"group": "revit", "bfId": None, "message": "No active Revit document."}]}

    action = job.get("action", "build_floor")
    if action == "update_elements":
        return _update_elements(doc, env, job)
    if action == "delete_elements":
        return _delete_elements(doc, job)

    floor_name = job.get("floorName", "First Floor")
    level_elev = float(job.get("levelElevationFt", 0.0))
    floor_ht = float(job.get("floorHeightFt", 10.0))
    elements = job.get("elements", [])
    order = job.get("transactionOrder") or [
        "foundation", "columns", "beams", "walls", "slabs", "openings", "stairs", "ceilings", "rooms", "furniture"
    ]

    outcomes = []
    errors = []
    walls_by_bf_id = {}
    built_for_tags = {"wall": [], "door": [], "window": [], "column": [], "room": []}
    level_cache = {}

    # Transaction 0: Shared parameters & Level
    t_init = Transaction(doc, "Beamforge Init: " + floor_name)
    t_init.Start()
    _attach_warning_suppressor(t_init, clear_after_rollback=True)
    try:
        shared_params.ensure_shared_parameters(doc, env.get("BEAMFORGE_DATA_DIR"))
        level = ensure_level(doc, floor_name, level_elev)
        level_cache[round(float(level.Elevation), 3)] = level
        t_init.Commit()
    except Exception as ex:
        _safe_rollback(t_init)
        return {"ok": False, "jobId": job.get("jobId", ""), "outcomes": [], "errors": [{"group": "init", "bfId": None, "message": family_loader.to_text(ex)}]}

    for group_name in order:
        cats = GROUP_CATEGORY_MAP.get(group_name, ())
        group_elems = [e for e in elements if e.get("category") in cats]
        if not group_elems:
            continue

        tx = Transaction(doc, "Beamforge {0}: {1}".format(floor_name, group_name))
        tx.Start()
        _attach_warning_suppressor(tx)
        try:
            for el in group_elems:
                bf_id = el.get("id")
                bf_code = el.get("bfCode", "")
                cat = el.get("category")
                geom = el.get("geometry") or {}
                parms = el.get("parameters") or {}
                diag = []
                try:
                    created = _create_single(
                        doc, env, level, floor_name, floor_ht, el, geom, parms,
                        walls_by_bf_id, level_cache, diag,
                    )
                    if created is not None:
                        shared_params.tag_element(created, bf_id, bf_code, floor_name)
                        if cat == "wall":
                            walls_by_bf_id[bf_id] = created
                        if cat in built_for_tags:
                            built_for_tags[cat].append(created)
                        outcomes.append({
                            "bfId": bf_id,
                            "bfCode": bf_code,
                            "revitUniqueId": created.UniqueId,
                            "revitElementId": _element_id_int(created.Id),
                            "status": "built",
                            "message": None,
                        })
                    else:
                        detail = "; ".join(diag) if diag else "Unsupported or missing family for " + bf_code
                        errors.append({"group": group_name, "bfId": bf_id, "message": detail})
                except Exception as el_ex:
                    errors.append({"group": group_name, "bfId": bf_id, "message": family_loader.to_text(el_ex)})
            tx.Commit()
        except Exception as grp_ex:
            _safe_rollback(tx)
            errors.append({"group": group_name, "bfId": None, "message": family_loader.to_text(grp_ex)})

    # Separate safe CAD underlay pass: import original AutoCAD drawing pinned & halftone underneath built walls
    cad_underlay = job.get("cadUnderlay")
    if cad_underlay and cad_underlay.get("filePath"):
        _import_cad_underlay(doc, floor_name, cad_underlay, errors)

    # Annotations disabled by default until explicitly requested via job["createAnnotations"] = True
    if job.get("createAnnotations", False) and any(built_for_tags.get(k) for k in built_for_tags):
        _create_annotation_tags(doc, env, floor_name, built_for_tags, errors)

    return {
        "ok": len(errors) == 0,
        "jobId": job.get("jobId", ""),
        "outcomes": outcomes,
        "errors": errors,
    }


def _project_point_on_wall_curve(wall_curve, pt, fallback_z):
    try:
        ir = wall_curve.Project(pt)
        if ir is not None and ir.XYZPoint is not None:
            return XYZ(ir.XYZPoint.X, ir.XYZPoint.Y, fallback_z)
    except Exception:
        pass
    return XYZ(pt.X, pt.Y, fallback_z)


def _create_single(doc, env, level, floor_name, floor_ht, el, geom, parms,
                   walls_by_bf_id, level_cache, diag):
    cat = el.get("category")
    bf_code = el.get("bfCode", "")
    fam_name = el.get("familyName", "")
    typ_name = el.get("typeName", "")
    z = float(level.Elevation)
    min_len = _short_curve_tolerance(doc)

    if cat == "wall":
        s = geom.get("startFt", {})
        e = geom.get("endFt", {})
        p1 = XYZ(float(s.get("x", 0)), float(s.get("y", 0)), z)
        p2 = XYZ(float(e.get("x", 0)), float(e.get("y", 0)), z)
        seg_len = p1.DistanceTo(p2)
        if seg_len < min_len:
            diag.append("Wall segment length ({0:.4f} ft) is shorter than Revit tolerance ({1:.4f} ft).".format(seg_len, min_len))
            return None
        wt = _resolve_wall_type(doc, parms.get("wallType") or typ_name or bf_code, parms.get("thicknessIn"))
        if wt is None:
            diag.append("No Basic WallType found in the active Revit document.")
            return None
        h = float(parms.get("heightFt", floor_ht))
        if h <= 0.0:
            h = float(floor_ht) if floor_ht > 0 else 10.0
        is_struct = bool(parms.get("isStructural", False))
        return Wall.Create(doc, Line.CreateBound(p1, p2), wt.Id, level.Id, h, 0.0, False, is_struct)

    if cat in ("door", "window"):
        host_id = geom.get("hostWallBfId")
        if not host_id:
            raise ValueError("Missing hostWallBfId for {0}.".format(cat))
        host = walls_by_bf_id.get(host_id) or find_element_by_bf_id_or_unique_id(doc, host_id)
        if host is None:
            raise ValueError("Host wall '{0}' not found in Revit.".format(host_id))
        if not isinstance(host, Wall):
            raise ValueError("Host element '{0}' is not a Revit Wall.".format(host_id))
        c = geom.get("centerFt", {})
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z)
        if host.Location is not None and hasattr(host.Location, "Curve") and host.Location.Curve is not None:
            pt = _project_point_on_wall_curve(host.Location.Curve, pt, z)
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, typ_name,
            parms.get("widthIn"), parms.get("heightIn"),
            category=cat, diag_out=diag,
        )
        if sym is None:
            return None
        inst = doc.Create.NewFamilyInstance(pt, sym, host, level, StructuralType.NonStructural)
        sill_val = parms.get("sillIn")
        if sill_val is not None and (cat == "window" or float(sill_val) > 0.0):
            sill_p = inst.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)
            if sill_p is not None and not sill_p.IsReadOnly:
                sill_p.Set(float(sill_val) / 12.0)
        return inst

    if cat == "opening":
        host_id = geom.get("hostWallBfId")
        if not host_id:
            raise ValueError("Missing hostWallBfId for opening.")
        host = walls_by_bf_id.get(host_id) or find_element_by_bf_id_or_unique_id(doc, host_id)
        if host is None:
            raise ValueError("Host wall '{0}' not found in Revit.".format(host_id))
        if not isinstance(host, Wall) or host.Location is None or not hasattr(host.Location, "Curve"):
            raise ValueError("Host wall '{0}' does not have a valid curve location.".format(host_id))
        wall_curve = host.Location.Curve
        wall_len = float(wall_curve.Length)
        if wall_len < 0.2:
            raise ValueError("Host wall '{0}' is too short ({1:.2f} ft) for an opening.".format(host_id, wall_len))

        c = geom.get("centerFt", {})
        cx = float(c.get("x", 0))
        cy = float(c.get("y", 0))
        p_start = wall_curve.GetEndPoint(0)
        p_end = wall_curve.GetEndPoint(1)
        dir_vec = (p_end - p_start).Normalize()
        rel = XYZ(cx - p_start.X, cy - p_start.Y, 0.0)
        s_mid = rel.X * dir_vec.X + rel.Y * dir_vec.Y
        half_w = float(parms.get("widthIn", 36.0)) / 24.0
        s1 = max(0.05, s_mid - half_w)
        s2 = min(wall_len - 0.05, s_mid + half_w)
        if s2 - s1 < 0.1:
            raise ValueError("Opening exceeds bounds of host wall '{0}' (len={1:.2f} ft).".format(host_id, wall_len))

        sill_ft = max(0.0, float(parms.get("sillIn", 0.0)) / 12.0)
        head_ft = sill_ft + float(parms.get("heightIn", 84.0)) / 12.0
        hp = host.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)
        if hp is not None and hp.HasValue:
            wall_ht = float(hp.AsDouble())
            if wall_ht > 0.5 and head_ft > wall_ht:
                head_ft = max(sill_ft + 0.5, wall_ht - 0.05)
        if head_ft <= sill_ft:
            raise ValueError("Invalid opening height (sill={0:.2f} ft, head={1:.2f} ft).".format(sill_ft, head_ft))

        p1 = XYZ(p_start.X + dir_vec.X * s1, p_start.Y + dir_vec.Y * s1, z + sill_ft)
        p2 = XYZ(p_start.X + dir_vec.X * s2, p_start.Y + dir_vec.Y * s2, z + head_ft)
        return doc.Create.NewOpening(host, p1, p2)

    if cat == "column":
        c = geom.get("centerFt", {})
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z)
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, typ_name,
            parms.get("widthIn"), None, depth_in=parms.get("depthIn"),
            category="column", diag_out=diag,
        )
        if sym is None:
            return None
        st = StructuralType.Column if _is_structural_column_symbol(sym) else StructuralType.NonStructural
        col = doc.Create.NewFamilyInstance(pt, sym, level, st)
        col_ht = float(parms.get("heightFt", floor_ht))
        if col_ht <= 0.0:
            col_ht = float(floor_ht) if floor_ht > 0 else 10.0
        top_elev = z + col_ht
        top_key = round(top_elev, 3)
        top_level = level_cache.get(top_key)
        if top_level is None:
            top_level = ensure_level(doc, "{0} Top".format(floor_name), top_elev)
            level_cache[top_key] = top_level
        p_base = col.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM)
        if p_base is not None and not p_base.IsReadOnly:
            p_base.Set(level.Id)
        p_top = col.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)
        if p_top is not None and not p_top.IsReadOnly:
            p_top.Set(top_level.Id)
        for offset_bip in (BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM):
            po = col.get_Parameter(offset_bip)
            if po is not None and not po.IsReadOnly:
                po.Set(0.0)
        return col

    if cat == "beam":
        s = geom.get("startFt", {})
        e = geom.get("endFt", {})
        slab_in = float(parms.get("slabThicknessIn", 5.0))
        beam_z = z + floor_ht - (slab_in / 12.0)
        p1 = XYZ(float(s.get("x", 0)), float(s.get("y", 0)), beam_z)
        p2 = XYZ(float(e.get("x", 0)), float(e.get("y", 0)), beam_z)
        if p1.DistanceTo(p2) < min_len:
            diag.append("Beam length is shorter than Revit tolerance.")
            return None
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, typ_name,
            parms.get("widthIn"), None, depth_in=parms.get("depthIn"),
            category="beam", diag_out=diag,
        )
        if sym is None:
            return None
        return doc.Create.NewFamilyInstance(Line.CreateBound(p1, p2), sym, level, StructuralType.Beam)

    if cat == "footing":
        c = geom.get("centerFt", {})
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z - 4.0)
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, typ_name,
            parms.get("widthIn"), None, depth_in=parms.get("lengthIn"),
            category="footing", diag_out=diag,
        )
        if sym is None:
            return None
        return doc.Create.NewFamilyInstance(pt, sym, level, StructuralType.Footing)

    if cat == "slab":
        pts = geom.get("polygonFt", [])
        if len(pts) < 3:
            diag.append("Slab polygon requires at least 3 vertices.")
            return None
        xyz_pts = [XYZ(float(p["x"]), float(p["y"]), z) for p in pts]
        loop = CurveLoop()
        edge_count = 0
        for i in range(len(xyz_pts)):
            a = xyz_pts[i]
            b = xyz_pts[(i + 1) % len(xyz_pts)]
            if a.DistanceTo(b) < min_len:
                continue
            loop.Append(Line.CreateBound(a, b))
            edge_count += 1
        if edge_count < 3:
            diag.append("Slab polygon has fewer than 3 valid edges.")
            return None
        floor_types = list(FilteredElementCollector(doc).OfClass(FloorType))
        if not floor_types:
            diag.append("No FloorType found in active Revit document.")
            return None
        ft = floor_types[0]
        loops = List[CurveLoop]()
        loops.Add(loop)
        return Floor.Create(doc, loops, ft.Id, level.Id)

    if cat == "room":
        c = geom.get("centerFt", {})
        rm = doc.Create.NewRoom(level, UV(float(c.get("x", 0)), float(c.get("y", 0))))
        if parms.get("name"):
            _set_element_name(rm, parms["name"])
        return rm

    if cat in ("furniture", "fixture"):
        c = geom.get("centerFt", {})
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z)
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, typ_name, category=cat, diag_out=diag,
        )
        if sym is None:
            return None
        return doc.Create.NewFamilyInstance(pt, sym, level, StructuralType.NonStructural)

    diag.append("Unsupported element category '{0}'.".format(cat or ""))
    return None


def _format_thickness_label(thickness_in):
    val = round(float(thickness_in), 2)
    if abs(val - round(val)) < 1e-6:
        return "{0}".format(int(round(val)))
    text = "{0:.2f}".format(val).rstrip("0").rstrip(".")
    return text


def _apply_wall_thickness(wall_type, target_ft):
    """Adjusts a duplicated Basic WallType's CompoundStructure width to match target_ft."""
    try:
        cs = wall_type.GetCompoundStructure()
        if cs is None or cs.LayerCount < 1:
            return False
        layers = list(cs.GetLayers())
        if len(layers) == 1:
            if abs(float(cs.GetLayerWidth(0)) - target_ft) > 1e-6:
                cs.SetLayerWidth(0, target_ft)
                wall_type.SetCompoundStructure(cs)
            return True

        total_w = float(cs.GetWidth())
        core_idx = -1
        max_w = -1.0
        for i in range(len(layers)):
            try:
                w = float(cs.GetLayerWidth(i))
                if w > max_w:
                    max_w = w
                    core_idx = i
            except Exception:
                pass
        for i in range(len(layers)):
            try:
                fn = getattr(layers[i], "Function", None)
                if fn is not None and str(fn) == "Structure":
                    other_w = total_w - float(cs.GetLayerWidth(i))
                    if target_ft - other_w > 0.005:
                        core_idx = i
                        break
            except Exception:
                pass

        if core_idx >= 0:
            other_w = total_w - float(cs.GetLayerWidth(core_idx))
            new_core_w = target_ft - other_w
            if new_core_w > 0.005:
                cs.SetLayerWidth(core_idx, new_core_w)
                wall_type.SetCompoundStructure(cs)
                return True

        if total_w > 1e-6:
            ratio = target_ft / total_w
            changed = False
            for i in range(len(layers)):
                try:
                    lw = float(cs.GetLayerWidth(i))
                    if lw > 0.0:
                        cs.SetLayerWidth(i, max(0.001, lw * ratio))
                        changed = True
                except Exception:
                    pass
            if changed:
                wall_type.SetCompoundStructure(cs)
                return True
    except Exception:
        pass
    return False


def _resolve_wall_type(doc, target_name, thickness_in=None):
    all_types = list(FilteredElementCollector(doc).OfClass(WallType))
    if not all_types:
        return None
    basic_types = []
    for wt in all_types:
        try:
            if wt.Kind == WallKind.Basic:
                basic_types.append(wt)
        except Exception:
            pass
    pool = basic_types if basic_types else all_types

    target = family_loader.to_text(target_name)
    target_low = target.lower()
    if target:
        for wt in pool:
            if _get_element_name(wt) == target:
                return wt
        for wt in pool:
            if _get_element_name(wt).lower() == target_low:
                return wt

    if thickness_in is not None:
        try:
            thick_val = float(thickness_in)
        except Exception:
            thick_val = 0.0
        if thick_val > 0.0:
            target_ft = thick_val / 12.0
            tol_ft = 0.15 / 12.0
            best_wt = None
            best_diff = None
            best_cs_wt = None
            best_cs_diff = None
            for wt in pool:
                try:
                    diff = abs(float(wt.Width) - target_ft)
                    if best_diff is None or diff < best_diff:
                        best_diff = diff
                        best_wt = wt
                    cs = wt.GetCompoundStructure()
                    if cs is not None and cs.LayerCount >= 1:
                        if best_cs_diff is None or diff < best_cs_diff:
                            best_cs_diff = diff
                            best_cs_wt = wt
                except Exception:
                    pass

            if best_wt is not None and best_diff is not None and best_diff <= tol_ft:
                return best_wt

            base_wt = best_cs_wt if best_cs_wt is not None else best_wt
            if base_wt is not None:
                dup_name = family_loader.sanitize_revit_name(target) if target else ""
                if not dup_name:
                    dup_name = "BF-CAD-{0}IN".format(_format_thickness_label(thick_val))
                dup_low = dup_name.lower()
                for wt in pool:
                    if _get_element_name(wt).lower() == dup_low:
                        return wt
                try:
                    new_wt = base_wt.Duplicate(dup_name)
                    _apply_wall_thickness(new_wt, target_ft)
                    return new_wt
                except Exception:
                    return base_wt

    return pool[0]


def _tag_anchor_point(elem):
    try:
        loc = elem.Location
        if loc is not None:
            if hasattr(loc, "Curve") and loc.Curve is not None:
                return loc.Curve.Evaluate(0.5, True)
            if isinstance(loc, LocationPoint) and loc.Point is not None:
                return loc.Point
    except Exception:
        pass
    try:
        bb = elem.get_BoundingBox(None)
        if bb is not None:
            return XYZ((bb.Min.X + bb.Max.X) * 0.5, (bb.Min.Y + bb.Max.Y) * 0.5, (bb.Min.Z + bb.Max.Z) * 0.5)
    except Exception:
        pass
    return None


def _import_cad_underlay(doc, floor_name, cad_underlay, errors):
    """Imports the source AutoCAD DWG/DXF pinned & halftone directly underneath built Revit walls."""
    import os
    file_path = cad_underlay.get("filePath")
    if not file_path or not os.path.isfile(file_path):
        return
    try:
        view = doc.ActiveView
    except Exception:
        return
    if view is None or not isinstance(view, ViewPlan):
        return
    try:
        if view.IsTemplate:
            return
    except Exception:
        return

    offset_x = float(cad_underlay.get("offsetXFt", 0.0) or 0.0)
    offset_y = float(cad_underlay.get("offsetYFt", 0.0) or 0.0)

    def _on_failures_processing(sender, args):
        try:
            fa = args.GetFailuresAccessor()
            for f in list(fa.GetFailureMessages()):
                if f.GetSeverity() == FailureSeverity.Warning:
                    fa.DeleteWarning(f)
            args.SetProcessingResult(FailureProcessingResult.Continue)
        except Exception:
            pass

    app = doc.Application
    app.FailuresProcessing += _on_failures_processing
    tx = Transaction(doc, "Beamforge {0}: cad_underlay".format(floor_name))
    try:
        tx.Start()
        _attach_warning_suppressor(tx, clear_after_rollback=True)
        opts = DWGImportOptions()
        opts.VisibleLayersOnly = True
        opts.ThisViewOnly = True
        opts.OrientToView = False
        opts.AutoCorrectAlmostVHLines = False
        opts.Placement = ImportPlacement.Origin
        opts.ColorMode = ImportColorMode.BlackAndWhite

        imp_ref = clr.Reference[ElementId]()
        ok = doc.Import(file_path, opts, view, imp_ref)
        if ok and imp_ref.Value is not None:
            imp_id = imp_ref.Value
            imp_el = doc.GetElement(imp_id)
            if imp_el is not None:
                if abs(offset_x) > 1e-4 or abs(offset_y) > 1e-4:
                    try:
                        was_pinned = bool(imp_el.Pinned)
                        if was_pinned:
                            imp_el.Pinned = False
                        ElementTransformUtils.MoveElement(doc, imp_id, XYZ(-offset_x, -offset_y, 0.0))
                    except Exception:
                        pass
                try:
                    imp_el.Pinned = True
                except Exception:
                    pass
                try:
                    ogs = OverrideGraphicSettings()
                    ogs.SetHalftone(True)
                    view.SetElementOverrides(imp_id, ogs)
                except Exception:
                    pass
        tx.Commit()
    except Exception as ex:
        _safe_rollback(tx)
        errors.append({"group": "cad_underlay", "bfId": None, "message": "CAD underlay warning: " + family_loader.to_text(ex)})
    finally:
        try:
            app.FailuresProcessing -= _on_failures_processing
        except Exception:
            pass


def _create_annotation_tags(doc, env, floor_name, built_for_tags, errors):
    """Creates IndependentTag and native RoomTag annotations in active ViewPlan in a separate safe transaction."""
    try:
        view = doc.ActiveView
    except Exception:
        return
    if view is None or not isinstance(view, ViewPlan):
        return
    try:
        if view.IsTemplate:
            return
    except Exception:
        return

    tag_specs = (
        ("wall", "TAG-WALL", "Wall Tag", "tag_wall"),
        ("door", "TAG-DOOR", "Door Tag", "tag_door"),
        ("window", "TAG-WINDOW", "Window Tag", "tag_window"),
        ("column", "TAG-COL", "Structural Column Tag", "tag_column"),
        ("room", "ROOM-TAG", "Room Tag", "tag_room"),
    )

    tx = Transaction(doc, "Beamforge {0}: annotations".format(floor_name))
    try:
        tx.Start()
        _attach_warning_suppressor(tx)
        for cat_key, code, fam_name, tag_cat in tag_specs:
            elems = built_for_tags.get(cat_key) or []
            if not elems:
                continue
            diag = []
            try:
                tag_sym = family_loader.find_or_load_symbol(
                    doc, env, code, fam_name, fam_name, category=tag_cat, diag_out=diag)
            except Exception as ex:
                tag_sym = None
                diag.append(family_loader.to_text(ex))
            if tag_sym is None:
                detail = "; ".join(diag) if diag else "Tag family not available for {0}".format(code)
                errors.append({"group": "annotations", "bfId": None, "message": detail})
                continue

            for elem in elems:
                try:
                    pt = _tag_anchor_point(elem)
                    if pt is None:
                        continue
                    if cat_key == "room":
                        rt = doc.Create.NewRoomTag(LinkElementId(elem.Id), UV(pt.X, pt.Y), view.Id)
                        if rt is not None and tag_sym is not None:
                            try:
                                rt.ChangeTypeId(tag_sym.Id)
                            except Exception:
                                pass
                    else:
                        IndependentTag.Create(doc, tag_sym.Id, view.Id, Reference(elem), False, TagOrientation.Horizontal, pt)
                except Exception as tag_ex:
                    errors.append({
                        "group": "annotations",
                        "bfId": None,
                        "message": "Tag {0} failed on element {1}: {2}".format(
                            code, _element_id_int(elem.Id), family_loader.to_text(tag_ex)),
                    })
        tx.Commit()
    except Exception as ex:
        _safe_rollback(tx)
        errors.append({"group": "annotations", "bfId": None, "message": family_loader.to_text(ex)})


def _update_elements(doc, env, job):
    outcomes = []
    errors = []
    tx = Transaction(doc, "Beamforge Update Elements")
    tx.Start()
    _attach_warning_suppressor(tx)
    try:
        for el in job.get("elements", []):
            bf_id = el.get("id")
            bf_code = el.get("bfCode", "")
            cat = el.get("category")
            parms = el.get("parameters") or {}
            target = find_element_by_bf_id_or_unique_id(doc, bf_id, el.get("revitUniqueId"))
            if target is None:
                errors.append({"group": "update", "bfId": bf_id, "message": "Element not found in Revit model."})
                continue

            if parms.get("sillIn") is not None:
                sp = target.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)
                if sp is not None and not sp.IsReadOnly:
                    sp.Set(float(parms["sillIn"]) / 12.0)

            if parms.get("widthIn") is not None or parms.get("heightIn") is not None or parms.get("depthIn") is not None:
                diag = []
                sym = family_loader.find_or_load_symbol(
                    doc, env, bf_code, el.get("familyName", ""), el.get("typeName", ""),
                    parms.get("widthIn"), parms.get("heightIn"),
                    depth_in=parms.get("depthIn"), category=cat, diag_out=diag,
                )
                if sym is not None and isinstance(target, FamilyInstance):
                    target.Symbol = sym

            outcomes.append({
                "bfId": bf_id,
                "bfCode": bf_code,
                "revitUniqueId": target.UniqueId,
                "revitElementId": _element_id_int(target.Id),
                "status": "built",
                "message": "Updated",
            })
        tx.Commit()
    except Exception as ex:
        _safe_rollback(tx)
        errors.append({"group": "update", "bfId": None, "message": family_loader.to_text(ex)})

    return {"ok": len(errors) == 0, "jobId": job.get("jobId", ""), "outcomes": outcomes, "errors": errors}


def _delete_elements(doc, job):
    outcomes = []
    errors = []
    tx = Transaction(doc, "Beamforge Delete Elements")
    tx.Start()
    _attach_warning_suppressor(tx)
    try:
        for el in job.get("elements", []):
            bf_id = el.get("id")
            target = find_element_by_bf_id_or_unique_id(doc, bf_id, el.get("revitUniqueId"))
            if target is not None:
                doc.Delete(target.Id)
            outcomes.append({"bfId": bf_id, "bfCode": el.get("bfCode", ""), "revitUniqueId": el.get("revitUniqueId"), "revitElementId": None, "status": "deleted", "message": None})
        tx.Commit()
    except Exception as ex:
        _safe_rollback(tx)
        errors.append({"group": "delete", "bfId": None, "message": family_loader.to_text(ex)})
    return {"ok": len(errors) == 0, "jobId": job.get("jobId", ""), "outcomes": outcomes, "errors": errors}


def sync_elements(doc, expected_unique_ids):
    if not HAS_REVIT or doc is None:
        return {"ok": False, "found": [], "missingUniqueIds": expected_unique_ids, "error": "No active Revit document."}

    found = []
    missing = []
    for uid in expected_unique_ids:
        el = None
        try:
            el = doc.GetElement(uid)
        except Exception:
            el = None
        if el is None:
            missing.append(uid)
        else:
            p_id = el.LookupParameter("BF_ID")
            p_code = el.LookupParameter("BF_Code")
            found.append({
                "bfId": p_id.AsString() if p_id else "",
                "bfCode": p_code.AsString() if p_code else "",
                "revitUniqueId": el.UniqueId,
                "revitElementId": _element_id_int(el.Id),
                "status": "built",
                "message": None,
            })
    return {"ok": True, "found": found, "missingUniqueIds": missing, "error": None}


def _cad_log(msg):
    try:
        import os, time
        d = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Beamforge")
        if os.path.isdir(d):
            with open(os.path.join(d, "cad_extract.log"), "a") as f:
                f.write("[{0}] {1}\n".format(time.strftime("%H:%M:%S"), msg))
    except Exception:
        pass


def extract_cad_entities(doc, file_path):
    """Temporarily imports an AutoCAD DWG/DXF inside a rolled-back transaction to read vector entities."""
    if not HAS_REVIT:
        return {"ok": False, "error": "Revit API imports unavailable: " + globals().get("_REVIT_IMPORT_ERR", "unknown")}
    if doc is None:
        return {"ok": False, "error": "No active Revit document is open."}
    if not file_path:
        return {"ok": False, "error": "No CAD file path was supplied."}

    lines = []
    arcs = []
    inserts = []
    texts = []
    layer_cache = {}
    _cad_log("START doc.Import file=" + str(file_path))

    def _on_failures_processing(sender, args):
        try:
            fa = args.GetFailuresAccessor()
            for f in list(fa.GetFailureMessages()):
                if f.GetSeverity() == FailureSeverity.Warning:
                    fa.DeleteWarning(f)
            args.SetProcessingResult(FailureProcessingResult.Continue)
        except Exception:
            pass

    app = doc.Application
    app.FailuresProcessing += _on_failures_processing
    tx = Transaction(doc, "Beamforge Temporary CAD Read")
    tx.Start()
    err_msg = None
    try:
        _attach_warning_suppressor(tx, clear_after_rollback=True)

        opts = DWGImportOptions()
        opts.VisibleLayersOnly = True
        opts.ThisViewOnly = False
        opts.OrientToView = False
        opts.AutoCorrectAlmostVHLines = False
        opts.Placement = ImportPlacement.Origin
        opts.ColorMode = ImportColorMode.BlackAndWhite

        view = doc.ActiveView
        imp_ref = clr.Reference[ElementId]()
        ok = doc.Import(file_path, opts, view, imp_ref)
        _cad_log("AFTER doc.Import ok=" + str(ok))
        if not ok or imp_ref.Value is None or imp_ref.Value == ElementId.InvalidElementId:
            err_msg = "Revit doc.Import returned False for '{0}'.".format(file_path)
        else:
            imp_elem = doc.GetElement(imp_ref.Value)
            if imp_elem is not None:
                geom_opts = Options()
                geom_opts.ComputeReferences = False
                geom_opts.IncludeNonVisibleObjects = False
                _collect_geom_entities(doc, imp_elem.get_Geometry(geom_opts), None, lines, arcs, inserts, layer_cache, 0)
            _cad_log("DONE geom lines={0} arcs={1} inserts={2}".format(len(lines), len(arcs), len(inserts)))
    except Exception as ex:
        err_msg = family_loader.to_text(ex)
        _cad_log("ERROR " + err_msg)
    finally:
        _safe_rollback(tx)
        try:
            app.FailuresProcessing -= _on_failures_processing
        except Exception:
            pass
        _cad_log("ROLLED BACK")

    if err_msg:
        return {"ok": False, "error": err_msg}
    return {"ok": True, "lines": lines, "arcs": arcs, "inserts": inserts, "texts": texts}


def _collect_geom_entities(doc, geom_elem, xform, lines, arcs, inserts, layer_cache, depth):
    if geom_elem is None or depth > 3:
        return
    if len(lines) >= 8000 and len(arcs) >= 2000:
        return
    for g in geom_elem:
        if isinstance(g, GeometryInstance):
            if len(inserts) >= 1000 and len(lines) >= 8000:
                continue
            sym_xform = g.Transform if xform is None else xform.Multiply(g.Transform)
            if len(inserts) < 1000:
                sym = getattr(g, "Symbol", None)
                sym_name = _get_element_name(sym) if sym else ""
                if sym_name:
                    orig = sym_xform.Origin
                    inserts.append({
                        "layer": _layer_name(doc, g, layer_cache),
                        "blockName": sym_name,
                        "positionFt": {"x": round(orig.X, 3), "y": round(orig.Y, 3)},
                        "rotationDeg": 0.0,
                        "scaleX": 1.0,
                        "scaleY": 1.0,
                    })
            if len(lines) < 8000 or len(arcs) < 2000:
                _collect_geom_entities(doc, g.GetSymbolGeometry(), sym_xform, lines, arcs, inserts, layer_cache, depth + 1)
        elif isinstance(g, Line):
            if len(lines) >= 8000:
                continue
            if not g.IsBound or g.Length < 0.35:
                continue
            p0 = xform.OfPoint(g.GetEndPoint(0)) if xform else g.GetEndPoint(0)
            p1 = xform.OfPoint(g.GetEndPoint(1)) if xform else g.GetEndPoint(1)
            lines.append({
                "layer": _layer_name(doc, g, layer_cache),
                "startFt": {"x": round(p0.X, 3), "y": round(p0.Y, 3)},
                "endFt": {"x": round(p1.X, 3), "y": round(p1.Y, 3)},
            })
        elif isinstance(g, PolyLine):
            if len(lines) >= 8000:
                continue
            coords = list(g.GetCoordinates())
            layer = _layer_name(doc, g, layer_cache)
            for i in range(len(coords) - 1):
                if len(lines) >= 8000:
                    break
                p0 = xform.OfPoint(coords[i]) if xform else coords[i]
                p1 = xform.OfPoint(coords[i + 1]) if xform else coords[i + 1]
                if p0.DistanceTo(p1) < 0.35:
                    continue
                lines.append({
                    "layer": layer,
                    "startFt": {"x": round(p0.X, 3), "y": round(p0.Y, 3)},
                    "endFt": {"x": round(p1.X, 3), "y": round(p1.Y, 3)},
                })
        elif isinstance(g, Arc):
            if len(arcs) >= 2000:
                continue
            if not g.IsBound or g.Radius < 0.25 or g.Radius > 15.0:
                continue
            c = xform.OfPoint(g.Center) if xform else g.Center
            arcs.append({
                "layer": _layer_name(doc, g, layer_cache),
                "centerFt": {"x": round(c.X, 3), "y": round(c.Y, 3)},
                "radiusFt": round(g.Radius, 3),
                "startAngleDeg": round(math.degrees(g.GetEndParameter(0)), 1),
                "endAngleDeg": round(math.degrees(g.GetEndParameter(1)), 1),
            })


def _layer_name(doc, geom_obj, layer_cache):
    try:
        gs_id = geom_obj.GraphicsStyleId
        if gs_id and gs_id != ElementId.InvalidElementId:
            key = _element_id_int(gs_id)
            if key in layer_cache:
                return layer_cache[key]
            name = "0"
            gs = doc.GetElement(gs_id)
            if gs and gs.GraphicsStyleCategory:
                cat_name = _get_element_name(gs.GraphicsStyleCategory)
                if cat_name:
                    name = cat_name
            layer_cache[key] = name
            return name
    except Exception:
        pass
    return "0"


def check_exterior_verify_gate(built_ids, approved_elements):
    """Verify W1 exterior walls and C1 columns built cleanly before placing W2 interior partitions."""
    built_set = set(built_ids or [])
    missing = []
    for el in approved_elements or []:
        cat = (el.get("category") or "").lower()
        geom = el.get("geometry") or {}
        is_ext_wall = (cat == "wall" and (geom.get("kind") or "").lower() == "external")
        if is_ext_wall or cat == "column":
            if el.get("id") not in built_set:
                missing.append(el.get("id"))
    return {"ok": len(missing) == 0, "missingExteriorOrColumns": missing}


def verify_readback_records(approved_elements, readback_elements, loc_tol_in=0.5):
    """Compare read-back Revit elements against approved extraction; return mismatch list."""
    approved_map = dict((e.get("id"), e) for e in (approved_elements or []) if e.get("id"))
    actual_map = dict((e.get("id"), e) for e in (readback_elements or []) if e.get("id"))
    mismatches = []

    for bf_id, exp in approved_map.items():
        if bf_id not in actual_map:
            mismatches.append({"bfId": bf_id, "kind": "missing", "message": "Missing in Revit read-back."})
            continue
        act = actual_map[bf_id]
        if (act.get("bfCode") or "") != (exp.get("bfCode") or ""):
            mismatches.append({
                "bfId": bf_id,
                "kind": "type_mismatch",
                "expected": exp.get("bfCode"),
                "actual": act.get("bfCode"),
            })
        ec = (exp.get("geometry") or {}).get("centerFt") or (exp.get("geometry") or {}).get("startFt")
        ac = (act.get("geometry") or {}).get("centerFt") or (act.get("geometry") or {}).get("startFt")
        if ec and ac:
            dist_in = math.hypot(float(ac.get("x", 0)) - float(ec.get("x", 0)), float(ac.get("y", 0)) - float(ec.get("y", 0))) * 12.0
            if dist_in > float(loc_tol_in):
                mismatches.append({
                    "bfId": bf_id,
                    "kind": "location_drift",
                    "driftIn": round(dist_in, 3),
                })

    for bf_id in actual_map:
        if bf_id not in approved_map:
            mismatches.append({"bfId": bf_id, "kind": "extra", "message": "Present in Revit but not in approved extraction."})

    return {"ok": len(mismatches) == 0, "mismatches": mismatches}


def plan_copy_to_next_floor(prev_floor_elements, next_floor_name, next_elev_ft, next_floor_ht_ft):
    """Copy aligned W1 exterior walls and C1 columns up to the next floor (interior W2 comes from new plan)."""
    copied = []
    for el in prev_floor_elements or []:
        cat = (el.get("category") or "").lower()
        geom = dict(el.get("geometry") or {})
        parms = dict(el.get("parameters") or {})
        is_ext_wall = (cat == "wall" and (geom.get("kind") or "").lower() == "external")
        if not (is_ext_wall or cat == "column"):
            continue
        geom["baseElevationFt"] = float(next_elev_ft)
        geom["topElevationFt"] = float(next_elev_ft) + float(next_floor_ht_ft)
        parms["heightFt"] = float(next_floor_ht_ft)
        copied.append({
            "sourceBfId": el.get("id"),
            "bfCode": el.get("bfCode"),
            "category": cat,
            "targetFloor": next_floor_name,
            "geometry": geom,
            "parameters": parms,
        })
    return copied
