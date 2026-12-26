# -*- coding: utf-8 -*-
"""3D Solid Clash & Tolerance Checker for Beamforge (reused from ZyphrTools StructClashCheck).

IronPython 2.7 safe: no f-strings, no nonlocal.
Supports Structural Columns, Framing (Beams), Foundations, Walls, Floors, Doors, and Windows.
"""
try:
    from Autodesk.Revit.DB import (
        BooleanOperationsType,
        BooleanOperationsUtils,
        BuiltInCategory,
        ElementId,
        FilteredElementCollector,
        GeometryInstance,
        Options,
        Outline,
        Solid,
        ViewDetailLevel,
        XYZ,
        BoundingBoxIntersectsFilter,
    )
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False


CLASH_CATEGORIES = {
    "Columns": "OST_StructuralColumns",
    "Beams": "OST_StructuralFraming",
    "Foundations": "OST_StructuralFoundation",
    "Walls": "OST_Walls",
    "Floors": "OST_Floors",
    "Doors": "OST_Doors",
    "Windows": "OST_Windows",
}


def get_solids(element):
    """Extract non-empty 3D solids from a Revit element (adapted from StructClashCheck)."""
    solids = []
    opts = Options()
    opts.DetailLevel = ViewDetailLevel.Fine
    geom = element.get_Geometry(opts)
    if not geom:
        return solids

    def _collect(g_obj):
        for item in g_obj:
            if isinstance(item, Solid) and item.Volume > 1e-7 and item.Faces.Size > 0:
                solids.append(item)
            elif isinstance(item, GeometryInstance):
                inst = item.GetInstanceGeometry()
                if inst:
                    _collect(inst)

    _collect(geom)
    return solids


def compute_solid_pair_clash(solids_a, solids_b, tol_ft=0.0):
    """Evaluate 3D solid Boolean intersection and optional tolerance distance between two elements.

    Returns (is_clash, status_label, clash_pt_xyz, penetration_or_gap_ft) or None.
    """
    best_vol = 0.0
    best_pt = None
    for sa in solids_a:
        for sb in solids_b:
            try:
                inter = BooleanOperationsUtils.ExecuteBooleanOperation(sa, sb, BooleanOperationsType.Intersect)
            except Exception:
                continue
            if inter and inter.Volume > 1e-7 and inter.Volume > best_vol:
                best_vol = inter.Volume
                try:
                    best_pt = inter.ComputeCentroid()
                except Exception:
                    bb = inter.GetBoundingBox()
                    best_pt = (0.5 * (bb.Transform.OfPoint(bb.Min) + bb.Transform.OfPoint(bb.Max))) if bb is not None else sa.ComputeCentroid()
    if best_vol > 1e-7 and best_pt is not None:
        return True, "Overlap Clash", best_pt, (best_vol ** (1.0 / 3.0))

    if tol_ft > 1e-9:
        min_d = None
        closest = None
        for sa in solids_a:
            for sb in solids_b:
                try:
                    for edge in sa.Edges:
                        curve = edge.AsCurve()
                        if not curve:
                            continue
                        for pt in (curve.GetEndPoint(0), curve.Evaluate(0.5, True), curve.GetEndPoint(1)):
                            for face in sb.Faces:
                                proj = face.Project(pt)
                                if proj:
                                    d = pt.DistanceTo(proj.XYZPoint)
                                    if min_d is None or d < min_d:
                                        min_d = d
                                        closest = 0.5 * (pt + proj.XYZPoint)
                except Exception:
                    continue
        if min_d is not None and min_d <= tol_ft and closest is not None:
            return True, "Within Tolerance", closest, min_d
    return None


def run_category_pair_clash_check(doc, set_a_names, set_b_names, tol_ft=0.0, max_results=80):
    """Run solid Boolean clash detection between two category sets in the active Revit model."""
    if not HAS_REVIT or doc is None:
        return []
    bics_a = [getattr(BuiltInCategory, CLASH_CATEGORIES[n]) for n in set_a_names if n in CLASH_CATEGORIES]
    bics_b = [getattr(BuiltInCategory, CLASH_CATEGORIES[n]) for n in set_b_names if n in CLASH_CATEGORIES]
    elems_a = []
    for bic in bics_a:
        elems_a.extend(list(FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType()))
    id_set_b = set()
    for bic in bics_b:
        for eid in FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().ToElementIds():
            id_set_b.add(eid.IntegerValue)

    solids_cache = {}
    def _cached(el):
        ev = el.Id.IntegerValue
        if ev not in solids_cache:
            solids_cache[ev] = get_solids(el)
        return solids_cache[ev]

    pad = XYZ(tol_ft, tol_ft, tol_ft)
    seen = set()
    rows = []
    for ea in elems_a:
        if len(rows) >= max_results:
            break
        bb_a = ea.get_BoundingBox(None)
        if bb_a is None:
            continue
        bb_flt = BoundingBoxIntersectsFilter(Outline(bb_a.Min - pad, bb_a.Max + pad))
        sa = _cached(ea)
        if not sa:
            continue
        for bic in bics_b:
            for fid in FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().WherePasses(bb_flt).ToElementIds():
                if fid.IntegerValue == ea.Id.IntegerValue or fid.IntegerValue not in id_set_b:
                    continue
                pk = tuple(sorted((ea.Id.IntegerValue, fid.IntegerValue)))
                if pk in seen:
                    continue
                eb = doc.GetElement(fid)
                if eb is None:
                    continue
                sb = _cached(eb)
                if not sb:
                    continue
                res = compute_solid_pair_clash(sa, sb, tol_ft=tol_ft)
                if not res:
                    continue
                seen.add(pk)
                _, status_lbl, pt, metric_ft = res
                rows.append({
                    "id_a": ea.Id.IntegerValue,
                    "cat_a": ea.Category.Name if ea.Category else "",
                    "id_b": eb.Id.IntegerValue,
                    "cat_b": eb.Category.Name if eb.Category else "",
                    "status": status_lbl,
                    "metric_mm": round(metric_ft * 304.8, 1),
                    "xyz_ft": (round(pt.X, 2), round(pt.Y, 2), round(pt.Z, 2)),
                })
                if len(rows) >= max_results:
                    break
    return rows


def highlight_clash_pair(doc, uidoc, id_a, id_b):
    """Zoom to [id_a, id_b] and color Elem A in BLUE and Elem B in RED inside the active view."""
    if not HAS_REVIT or doc is None or uidoc is None:
        return False
    from Autodesk.Revit.DB import Color, FillPatternElement, OverrideGraphicSettings
    from System.Collections.Generic import List as _NetList
    ea_id = ElementId(int(id_a))
    eb_id = ElementId(int(id_b))
    fill_id = ElementId.InvalidElementId
    for pat in FilteredElementCollector(doc).OfClass(FillPatternElement):
        try:
            fp = pat.GetFillPattern()
            if fp and fp.IsSolidFill:
                fill_id = pat.Id
                break
        except Exception:
            pass

    def _ogs(r, g, b):
        o = OverrideGraphicSettings()
        c = Color(r, g, b)
        o.SetProjectionLineColor(c)
        o.SetProjectionLineWeight(6)
        o.SetSurfaceTransparency(10)
        if fill_id != ElementId.InvalidElementId:
            o.SetSurfaceForegroundPatternId(fill_id)
            o.SetSurfaceForegroundPatternColor(c)
        return o

    av = uidoc.ActiveView
    av.SetElementOverrides(ea_id, _ogs(35, 105, 225))  # Elem A = BLUE
    av.SetElementOverrides(eb_id, _ogs(220, 35, 35))   # Elem B = RED
    ids = _NetList[ElementId]()
    ids.Add(ea_id); ids.Add(eb_id)
    uidoc.Selection.SetElementIds(ids)
    uidoc.ShowElements(ids)
    return True


def clear_clash_pair_override(doc, view, id_a, id_b):
    """Clear graphic overrides on a manually resolved clash pair."""
    if not HAS_REVIT or doc is None or view is None:
        return
    from Autodesk.Revit.DB import OverrideGraphicSettings
    blank = OverrideGraphicSettings()
    for iv in (id_a, id_b):
        try:
            view.SetElementOverrides(ElementId(int(iv)), blank)
        except Exception:
            pass


def auto_resolve_structural_clashes(doc, clash_rows):
    """Auto-resolve structural clashes using native Revit geometry joining & beam elevation offset.

    - Walls vs Columns / Beams vs Columns: JoinGeometry (Column cuts Wall/Beam cleanly).
    - Beams vs Floors (Slabs): drop beam end offsets downward by slab thickness (default 0.5 ft).
    Returns dict: {"resolved_pairs": set, "resolved_count": int, "errors": list}
    """
    if not HAS_REVIT or doc is None:
        return {"resolved_pairs": set(), "resolved_count": 0, "errors": []}
    from Autodesk.Revit.DB import BuiltInParameter, JoinGeometryUtils
    resolved_pairs = set()
    errors = []

    for cl in (clash_rows or []):
        ida = int(cl.get("id_a", -1))
        idb = int(cl.get("id_b", -1))
        ca = str(cl.get("cat_a") or "")
        cb = str(cl.get("cat_b") or "")
        ea = doc.GetElement(ElementId(ida))
        eb = doc.GetElement(ElementId(idb))
        if ea is None or eb is None:
            continue
        pk = tuple(sorted((ida, idb)))
        try:
            # 1. Walls vs Columns OR Beams vs Columns -> JoinGeometry so Column cuts cleanly!
            if (ca in ("Walls", "Structural Framing") and cb == "Structural Columns") or (
                cb in ("Walls", "Structural Framing") and ca == "Structural Columns"
            ):
                col = eb if cb == "Structural Columns" else ea
                other = ea if col.Id == eb.Id else eb
                if not JoinGeometryUtils.AreElementsJoined(doc, col, other):
                    JoinGeometryUtils.JoinGeometry(doc, col, other)
                if not JoinGeometryUtils.IsCuttingElementInJoin(doc, col, other):
                    try:
                        JoinGeometryUtils.SwitchJoinOrder(doc, col, other)
                    except Exception:
                        pass
                resolved_pairs.add(pk)
            # 2. Beams vs Slabs -> lower beam end offsets below slab soffit!
            elif (ca == "Structural Framing" and cb == "Floors") or (cb == "Structural Framing" and ca == "Floors"):
                beam = ea if ca == "Structural Framing" else eb
                changed = False
                for bip in (BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION, BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION):
                    p = beam.get_Parameter(bip)
                    if p is not None and not p.IsReadOnly:
                        cur = float(p.AsDouble())
                        p.Set(cur - 0.5)
                        changed = True
                if changed:
                    resolved_pairs.add(pk)
        except Exception as ex:
            errors.append("{0}/{1}: {2}".format(ida, idb, ex))

    return {"resolved_pairs": resolved_pairs, "resolved_count": len(resolved_pairs), "errors": errors}

