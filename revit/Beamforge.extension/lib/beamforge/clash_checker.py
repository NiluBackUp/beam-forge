# -*- coding: utf-8 -*-
"""3D Solid Clash, Tolerance, Colored 3D View, Markers & Auto-Resolve QC for Beamforge.

Preserves ALL features from ZyphrTools StructClashCheck.pushbutton (script.py & script.xaml):
  - Multi-category Set A vs Set B solid Boolean intersection + tolerance proximity check (mm)
  - 8-color COLOR_MAP, customizable Set A / Set B category override colors
  - Automatic unique isometric 3D clash view ('Clash Check (<tol>mm)') with transparent category
    overrides + opaque magenta clashing element overrides
  - Clash point XYZ coordinates in meters + tagged/hideable/one-click-deletable 3D markers
  - Native Revit Auto-Resolve (JoinGeometry Column-cuts-Wall/Beam, beam soffit drop, wall soffit drop)
  - Manual review View (BLUE/RED highlight + zoom + foreground) & Mark Reviewed workflow
  - Revit 2024 ElementId(Int64) & IronPython 2.7 safe (no f-strings, no nonlocal, no bare .Name)
"""
try:
    from Autodesk.Revit.DB import (
        BooleanOperationsType,
        BooleanOperationsUtils,
        BoundingBoxIntersectsFilter,
        BuiltInCategory,
        BuiltInParameter,
        Color,
        DirectShape,
        Element,
        ElementId,
        FillPatternElement,
        FilteredElementCollector,
        GeometryCreationUtilities,
        GeometryInstance,
        GeometryObject,
        JoinGeometryUtils,
        Line,
        Options,
        Outline,
        OverrideGraphicSettings,
        Solid,
        UnitTypeId,
        UnitUtils,
        View,
        View3D,
        ViewDetailLevel,
        ViewFamily,
        ViewFamilyType,
        XYZ,
    )
    from System import Int64 as _Int64
    from System.Collections.Generic import List as _NetList
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False


CLASH_CATEGORIES = {
    "Beams": "OST_StructuralFraming",
    "Columns": "OST_StructuralColumns",
    "Foundations": "OST_StructuralFoundation",
    "Walls": "OST_Walls",
    "Floors": "OST_Floors",
}

COLOR_RGB_MAP = {
    "Red": (220, 35, 35),
    "Green": (30, 175, 60),
    "Blue": (35, 105, 225),
    "Orange": (235, 125, 20),
    "Magenta": (200, 45, 175),
    "Yellow": (230, 195, 25),
    "Cyan": (20, 180, 205),
    "Teal": (15, 145, 130),
}

MARKER_TAG = "BF_CLASH_MARKER"


def _eid(val):
    """Revit 2024 Int64-safe ElementId constructor."""
    try:
        return ElementId(_Int64(int(val)))
    except Exception:
        return ElementId(int(val))


def _eid_int(eid):
    if eid is None:
        return -1
    try:
        return int(eid.Value)
    except Exception:
        return int(eid.IntegerValue)


def _get_name(el):
    try:
        return str(Element.Name.__get__(el) or "").strip()
    except Exception:
        return ""


def _set_name(el, name):
    try:
        Element.Name.__set__(el, str(name))
    except Exception:
        pass


def bic_to_element_id(bic):
    """Safely convert a BuiltInCategory to ElementId across Revit versions."""
    try:
        return ElementId(bic)
    except TypeError:
        return ElementId(int(bic))


def get_solids(element):
    """Extract non-empty 3D solids from a Revit element (from StructClashCheck)."""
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


def get_solid_fill_id(document):
    """Return a solid fill pattern ElementId for surface overrides."""
    for pat in FilteredElementCollector(document).OfClass(FillPatternElement):
        try:
            fp = pat.GetFillPattern()
            if fp and fp.IsSolidFill:
                return pat.Id
        except Exception:
            pass
    return ElementId.InvalidElementId


def build_override(color_rgb, fill_id, line_weight=3, surface_transparency=25):
    """Create OverrideGraphicSettings for a category or clashing element."""
    c = Color(int(color_rgb[0]), int(color_rgb[1]), int(color_rgb[2]))
    ogs = OverrideGraphicSettings()
    ogs.SetProjectionLineColor(c)
    ogs.SetProjectionLineWeight(int(line_weight))
    ogs.SetSurfaceTransparency(int(surface_transparency))
    if fill_id != ElementId.InvalidElementId:
        ogs.SetSurfaceForegroundPatternId(fill_id)
        ogs.SetSurfaceForegroundPatternColor(c)
    return ogs


def get_unique_view_name(doc, base_name):
    """Ensure a 3D clash view name does not collide with existing views."""
    existing = set(_get_name(v) for v in FilteredElementCollector(doc).OfClass(View).ToElements())
    if base_name not in existing:
        return base_name
    idx = 2
    while "{0} ({1})".format(base_name, idx) in existing:
        idx += 1
    return "{0} ({1})".format(base_name, idx)


def compute_solid_pair_clash(solids_a, solids_b, tol_ft=0.0):
    """Evaluate 3D solid Boolean intersection and optional proximity check between two elements.

    Returns (True, status_label, clash_pt_xyz, metric_mm) or None.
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
        pen_ft = best_vol ** (1.0 / 3.0)
        pen_mm = UnitUtils.ConvertFromInternalUnits(pen_ft, UnitTypeId.Millimeters) if HAS_REVIT else (pen_ft * 304.8)
        return True, "Overlap Clash", best_pt, float(pen_mm)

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
            gap_mm = UnitUtils.ConvertFromInternalUnits(min_d, UnitTypeId.Millimeters) if HAS_REVIT else (min_d * 304.8)
            return True, "Within Tolerance", closest, float(gap_mm)

    return None


def run_category_pair_clash_check(doc, set_a_names, set_b_names, tol_mm=20.0, only_beyond_tol=True, max_results=120):
    """Run solid Boolean clash & tolerance check between two category sets in the active Revit model."""
    if not HAS_REVIT or doc is None:
        return []
    tol_ft = UnitUtils.ConvertToInternalUnits(max(0.0, float(tol_mm or 0.0)), UnitTypeId.Millimeters)
    bics_a = [getattr(BuiltInCategory, CLASH_CATEGORIES[n]) for n in set_a_names if n in CLASH_CATEGORIES]
    bics_b = [getattr(BuiltInCategory, CLASH_CATEGORIES[n]) for n in set_b_names if n in CLASH_CATEGORIES]
    if not bics_a or not bics_b:
        return []

    elems_a = []
    for bic in bics_a:
        elems_a.extend(list(FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType()))
    id_set_b = set()
    for bic in bics_b:
        for fid in FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().ToElementIds():
            id_set_b.add(_eid_int(fid))

    solids_cache = {}
    def _cached(el):
        ev = _eid_int(el.Id)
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
        ea_i = _eid_int(ea.Id)
        for bic in set(bics_b):
            for fid in FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().WherePasses(bb_flt).ToElementIds():
                fid_i = _eid_int(fid)
                if fid_i == ea_i or fid_i not in id_set_b:
                    continue
                pk = tuple(sorted((ea_i, fid_i)))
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
                _, status_lbl, pt, metric_mm = res
                if only_beyond_tol and status_lbl == "Overlap Clash" and metric_mm <= float(tol_mm or 0.0):
                    continue
                seen.add(pk)
                x_m = UnitUtils.ConvertFromInternalUnits(pt.X, UnitTypeId.Meters)
                y_m = UnitUtils.ConvertFromInternalUnits(pt.Y, UnitTypeId.Meters)
                z_m = UnitUtils.ConvertFromInternalUnits(pt.Z, UnitTypeId.Meters)
                rows.append({
                    "id_a": ea_i,
                    "cat_a": _get_name(ea.Category) if ea.Category else "",
                    "id_b": fid_i,
                    "cat_b": _get_name(eb.Category) if eb.Category else "",
                    "status": status_lbl,
                    "metric_mm": round(metric_mm, 1),
                    "xyz_ft": (round(pt.X, 3), round(pt.Y, 3), round(pt.Z, 3)),
                    "xyz_m": (round(x_m, 3), round(y_m, 3), round(z_m, 3)),
                })
                if len(rows) >= max_results:
                    break
    return rows


def create_colored_clash_3d_view(
    doc,
    uidoc,
    set_a_names,
    set_b_names,
    clash_rows,
    tol_mm=20.0,
    color_a_name="Red",
    color_b_name="Green",
):
    """Create a unique colored isometric 3D clash view preserving StructClashCheck visibility overrides.

    Must be called inside an open Revit Transaction. Returns created View3D (or None).
    """
    if not HAS_REVIT or doc is None:
        return None
    vft = next(
        (t for t in FilteredElementCollector(doc).OfClass(ViewFamilyType) if t.ViewFamily == ViewFamily.ThreeDimensional),
        None,
    )
    if vft is None:
        return None

    bics_a = [getattr(BuiltInCategory, CLASH_CATEGORIES[n]) for n in set_a_names if n in CLASH_CATEGORIES]
    bics_b = [getattr(BuiltInCategory, CLASH_CATEGORIES[n]) for n in set_b_names if n in CLASH_CATEGORIES]
    fill_id = get_solid_fill_id(doc)
    ogs_a = build_override(COLOR_RGB_MAP.get(color_a_name, (220, 35, 35)), fill_id, line_weight=2, surface_transparency=35)
    ogs_b = build_override(COLOR_RGB_MAP.get(color_b_name, (30, 175, 60)), fill_id, line_weight=2, surface_transparency=35)
    ogs_clash = build_override((255, 0, 120), fill_id, line_weight=7, surface_transparency=0)

    view_title = get_unique_view_name(doc, "Clash Check ({0:.0f}mm)".format(float(tol_mm or 0.0)))
    new_3d = View3D.CreateIsometric(doc, vft.Id)
    _set_name(new_3d, view_title)

    for bic in set(bics_a):
        try:
            new_3d.SetCategoryOverrides(bic_to_element_id(bic), ogs_a)
        except Exception:
            pass
    for bic in set(bics_b):
        try:
            new_3d.SetCategoryOverrides(bic_to_element_id(bic), ogs_b)
        except Exception:
            pass

    clash_ids = set()
    for cl in (clash_rows or []):
        clash_ids.add(int(cl["id_a"]))
        clash_ids.add(int(cl["id_b"]))
    for iv in clash_ids:
        try:
            new_3d.SetElementOverrides(_eid(iv), ogs_clash)
        except Exception:
            pass
    return new_3d


def place_clash_point_markers(doc, clash_rows, radius_ft=0.35):
    """Place tagged, hideable, 1-click-deletable 3D DirectShape marker cubes at each clash XYZ point.

    Must be called inside an open Revit Transaction. Returns count created.
    """
    if not HAS_REVIT or doc is None:
        return 0
    created = 0
    from Autodesk.Revit.DB import CurveLoop
    for cl in (clash_rows or []):
        try:
            px, py, pz = cl["xyz_ft"]
            r = float(radius_ft)
            pts = [
                XYZ(px - r, py - r, pz - r),
                XYZ(px + r, py - r, pz - r),
                XYZ(px + r, py + r, pz - r),
                XYZ(px - r, py + r, pz - r),
            ]
            cloop = CurveLoop()
            for i in range(4):
                cloop.Append(Line.CreateBound(pts[i], pts[(i + 1) % 4]))
            loops = _NetList[CurveLoop]()
            loops.Add(cloop)
            box = GeometryCreationUtilities.CreateExtrusionGeometry(loops, XYZ(0, 0, 1), r * 2.0)
            ds = DirectShape.CreateElement(doc, bic_to_element_id(BuiltInCategory.OST_GenericModel))
            glist = _NetList[GeometryObject]()
            glist.Add(box)
            ds.SetShape(glist)
            _set_name(ds, "{0} {1}/{2}".format(MARKER_TAG, cl["id_a"], cl["id_b"]))
            try:
                p = ds.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
                if p is not None and not p.IsReadOnly:
                    p.Set(MARKER_TAG)
            except Exception:
                pass
            created += 1
        except Exception:
            continue
    return created


def clear_clash_point_markers(doc):
    """One-click delete all tagged BF_CLASH_MARKER objects from the active Revit document."""
    if not HAS_REVIT or doc is None:
        return 0
    to_del = []
    for el in FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_GenericModel).OfClass(DirectShape):
        try:
            nm = _get_name(el)
            p = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
            cmt = str(p.AsString() or "") if p is not None else ""
            if nm.startswith(MARKER_TAG) or cmt == MARKER_TAG:
                to_del.append(el.Id)
        except Exception:
            continue
    if to_del:
        id_list = _NetList[ElementId]()
        for eid in to_del:
            id_list.Add(eid)
        doc.Delete(id_list)
    return len(to_del)


def focus_revit_view_and_select(uidoc, uiapp, id_list, pad_ft=4.0):
    """Reveal, zoom, select AFTER view switch, repaint, and bring Revit window to foreground."""
    try:
        uidoc.ShowElements(id_list)
    except Exception:
        pass
    try:
        av = uidoc.ActiveView
        doc_cur = uidoc.Document
        min_x = min_y = min_z = 1e18
        max_x = max_y = max_z = -1e18
        found = False
        for eid in id_list:
            el = doc_cur.GetElement(eid)
            if el is None:
                continue
            bb = el.get_BoundingBox(av) or el.get_BoundingBox(None)
            if bb is None:
                continue
            found = True
            min_x = min(min_x, bb.Min.X); min_y = min(min_y, bb.Min.Y); min_z = min(min_z, bb.Min.Z)
            max_x = max(max_x, bb.Max.X); max_y = max(max_y, bb.Max.Y); max_z = max(max_z, bb.Max.Z)
        if found and av is not None:
            p = float(pad_ft)
            for uv in uidoc.GetOpenUIViews():
                if uv.ViewId == av.Id:
                    uv.ZoomAndCenterRectangle(XYZ(min_x - p, min_y - p, min_z - p), XYZ(max_x + p, max_y + p, max_z + p))
                    break
    except Exception:
        pass
    try:
        uidoc.Selection.SetElementIds(id_list)
        uidoc.RefreshActiveView()
    except Exception:
        pass
    try:
        if uiapp is not None:
            import ctypes as _ct
            hwnd = uiapp.MainWindowHandle
            if hwnd is not None and int(hwnd.ToInt64()) != 0:
                _ct.windll.user32.SetForegroundWindow(hwnd.ToInt64())
    except Exception:
        pass


def highlight_clash_pair(doc, uidoc, id_a, id_b, uiapp=None):
    """Zoom to [id_a, id_b], color Elem A = BLUE, Elem B = RED, and highlight both in Revit."""
    if not HAS_REVIT or doc is None or uidoc is None:
        return False
    ea_id = _eid(id_a)
    eb_id = _eid(id_b)
    fill_id = get_solid_fill_id(doc)
    av = uidoc.ActiveView
    av.SetElementOverrides(ea_id, build_override((35, 105, 225), fill_id, line_weight=6, surface_transparency=10))
    av.SetElementOverrides(eb_id, build_override((220, 35, 35), fill_id, line_weight=6, surface_transparency=10))
    ids = _NetList[ElementId]()
    ids.Add(ea_id); ids.Add(eb_id)
    focus_revit_view_and_select(uidoc, uiapp, ids, pad_ft=4.0)
    return True


def clear_clash_pair_override(doc, view, id_a, id_b):
    """Clear graphic overrides on a manually resolved clash pair."""
    if not HAS_REVIT or doc is None or view is None:
        return
    blank = OverrideGraphicSettings()
    for iv in (id_a, id_b):
        try:
            view.SetElementOverrides(_eid(iv), blank)
        except Exception:
            pass


def auto_resolve_structural_clashes(doc, clash_rows):
    """Multi-pass structural clash auto-resolver using native Revit JoinGeometry, soffit drops & regeneration.

    Handles ALL structural clash pairs:
      1. Walls vs Columns / Beams vs Columns -> JoinGeometry (Column cuts Wall/Beam cleanly).
      2. Columns vs Floors (Slabs)           -> trim column top offset to slab soffit (or JoinGeometry).
      3. Beams vs Floors (Slabs)             -> drop beam end offsets flush below slab soffit.
      4. Walls vs Beams                      -> drop wall top offset beneath beam soffit (only if wall stays >= 0.75 ft!).
      5. Beams vs Beams                      -> JoinGeometry clean miter/butt joint.
      6. Walls vs Walls                      -> JoinGeometry clean corner/overlap join.
      7. Foundations vs Columns              -> JoinGeometry (Column seats cleanly on Footing).
      8. Foundations vs Foundations          -> intentionally left flagged for manual engineering review.
    Returns dict: {"resolved_pairs": set, "resolved_count": int, "skipped_manual": int, "errors": list}
    """
    if not HAS_REVIT or doc is None:
        return {"resolved_pairs": set(), "resolved_count": 0, "skipped_manual": 0, "errors": []}
    resolved_pairs = set()
    skipped_manual = 0
    errors = []

    def _safe_join(cutter, cut_target):
        if not JoinGeometryUtils.AreElementsJoined(doc, cutter, cut_target):
            JoinGeometryUtils.JoinGeometry(doc, cutter, cut_target)
        if not JoinGeometryUtils.IsCuttingElementInJoin(doc, cutter, cut_target):
            try:
                JoinGeometryUtils.SwitchJoinOrder(doc, cutter, cut_target)
            except Exception:
                pass
        return JoinGeometryUtils.AreElementsJoined(doc, cutter, cut_target)

    def _overlap_height_ft(ea, eb):
        try:
            ba = ea.get_BoundingBox(None)
            bb = eb.get_BoundingBox(None)
            if ba is not None and bb is not None:
                ov = min(float(ba.Max.Z), float(bb.Max.Z)) - max(float(ba.Min.Z), float(bb.Min.Z))
                if 0.02 < ov < 3.0:
                    return ov
        except Exception:
            pass
        return 0.5

    # Pass 1: Offset adjustments (Beams vs Floors, Columns vs Floors, Walls vs Beams)
    offset_changed = False
    for cl in (clash_rows or []):
        ida = int(cl.get("id_a", -1))
        idb = int(cl.get("id_b", -1))
        ca = str(cl.get("cat_a") or "")
        cb = str(cl.get("cat_b") or "")
        ea = doc.GetElement(_eid(ida))
        eb = doc.GetElement(_eid(idb))
        if ea is None or eb is None:
            continue
        pk = tuple(sorted((ida, idb)))
        try:
            if (ca == "Structural Framing" and cb == "Floors") or (cb == "Structural Framing" and ca == "Floors"):
                beam = ea if ca == "Structural Framing" else eb
                slab = eb if ca == "Structural Framing" else ea
                drop_ft = max(0.25, min(1.5, _overlap_height_ft(beam, slab)))
                changed = False
                for bip in (BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION, BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION):
                    p = beam.get_Parameter(bip)
                    if p is not None and not p.IsReadOnly:
                        p.Set(float(p.AsDouble()) - drop_ft)
                        changed = True
                if changed:
                    resolved_pairs.add(pk)
                    offset_changed = True
            elif (ca == "Structural Columns" and cb == "Floors") or (cb == "Structural Columns" and ca == "Floors"):
                col = ea if ca == "Structural Columns" else eb
                slab = eb if ca == "Structural Columns" else ea
                drop_ft = max(0.25, min(1.5, _overlap_height_ft(col, slab)))
                p_top = col.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM)
                p_b = col.get_BoundingBox(None)
                col_h = (float(p_b.Max.Z) - float(p_b.Min.Z)) if p_b is not None else 10.0
                if p_top is not None and not p_top.IsReadOnly and col_h > drop_ft + 0.75:
                    p_top.Set(float(p_top.AsDouble()) - drop_ft)
                    resolved_pairs.add(pk)
                    offset_changed = True
                elif _safe_join(slab, col):
                    resolved_pairs.add(pk)
            elif (ca == "Walls" and cb == "Structural Framing") or (cb == "Walls" and ca == "Structural Framing"):
                wall = ea if ca == "Walls" else eb
                beam = eb if ca == "Walls" else ea
                drop_ft = max(0.25, min(2.0, _overlap_height_ft(wall, beam)))
                p = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)
                p_ht = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)
                cur_h = float(p_ht.AsDouble()) if (p_ht is not None) else 0.0
                if p is not None and not p.IsReadOnly and cur_h >= drop_ft + 0.75:
                    p.Set(float(p.AsDouble()) - drop_ft)
                    resolved_pairs.add(pk)
                    offset_changed = True
                elif _safe_join(beam, wall):
                    resolved_pairs.add(pk)
        except Exception as ex:
            errors.append("{0}/{1}: {2}".format(ida, idb, ex))

    if offset_changed:
        try:
            doc.Regenerate()
        except Exception:
            pass

    # Pass 2: Native JoinGeometry across Walls/Beams vs Columns, Beams vs Beams, Walls vs Walls, Foundations vs Columns
    for cl in (clash_rows or []):
        ida = int(cl.get("id_a", -1))
        idb = int(cl.get("id_b", -1))
        ca = str(cl.get("cat_a") or "")
        cb = str(cl.get("cat_b") or "")
        pk = tuple(sorted((ida, idb)))
        if pk in resolved_pairs:
            continue
        ea = doc.GetElement(_eid(ida))
        eb = doc.GetElement(_eid(idb))
        if ea is None or eb is None:
            continue
        try:
            if (ca in ("Walls", "Structural Framing") and cb == "Structural Columns") or (
                cb in ("Walls", "Structural Framing") and ca == "Structural Columns"
            ):
                col = eb if cb == "Structural Columns" else ea
                other = ea if col.Id == eb.Id else eb
                if _safe_join(col, other):
                    resolved_pairs.add(pk)
            elif (ca == "Structural Columns" and cb == "Structural Foundation") or (
                cb == "Structural Columns" and ca == "Structural Foundation"
            ):
                col = ea if ca == "Structural Columns" else eb
                ftg = eb if col.Id == ea.Id else ea
                if _safe_join(col, ftg):
                    resolved_pairs.add(pk)
            elif (ca == "Structural Framing" and cb == "Structural Framing") or (ca == "Walls" and cb == "Walls"):
                if _safe_join(ea, eb):
                    resolved_pairs.add(pk)
            elif ca == "Structural Foundation" and cb == "Structural Foundation":
                skipped_manual += 1
        except Exception as ex:
            errors.append("{0}/{1}: {2}".format(ida, idb, ex))

    try:
        doc.Regenerate()
    except Exception:
        pass

    return {
        "resolved_pairs": resolved_pairs,
        "resolved_count": len(resolved_pairs),
        "skipped_manual": skipped_manual,
        "errors": errors,
    }
