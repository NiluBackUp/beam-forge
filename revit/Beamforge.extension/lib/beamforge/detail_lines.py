# -*- coding: utf-8 -*-
"""Beamforge detail-line check layer (Revit 2024 / IronPython 2.7 safe).

Keeps wall centrelines and column reference points as tagged, hideable,
confirmed-deletable DetailCurves in the floor plan view (never ordinary model lines
that pollute schedules/exports).

Correction 7: tries setting BF_REF parameter on DetailCurve first; if Revit 2024
does not expose BF_REF on DetailCurve, falls back to dedicated line style
("Beamforge-CheckLine") plus persisted ElementIds in SQLite (detail_line_refs).
"""
from __future__ import print_function

DEFAULT_LINE_STYLE = "Beamforge-CheckLine"

try:
    from System.Collections.Generic import List
    from Autodesk.Revit.DB import (
        BuiltInCategory,
        Color,
        ElementId,
        FilteredElementCollector,
        GraphicsStyleType,
        Line,
        XYZ,
    )
    HAS_REVIT = True
except ImportError:
    HAS_REVIT = False


def plan_detail_line_commands(elements, cross_half_ft=0.5):
    """Pure Python planner returning tagged detail-line segments for walls and columns."""
    cmds = []
    for el in elements or []:
        cat = (el.get("category") or "").lower()
        bf_id = el.get("id") or ""
        geom = el.get("geometry") or {}
        if cat == "wall":
            s = geom.get("startFt") or {}
            e = geom.get("endFt") or {}
            cmds.append({
                "bfRef": "BF_REF:" + bf_id,
                "kind": "wall-centreline",
                "x1": float(s.get("x", 0.0)),
                "y1": float(s.get("y", 0.0)),
                "x2": float(e.get("x", 0.0)),
                "y2": float(e.get("y", 0.0)),
            })
        elif cat == "column":
            c = geom.get("centerFt") or {}
            cx = float(c.get("x", 0.0))
            cy = float(c.get("y", 0.0))
            cmds.append({
                "bfRef": "BF_REF:" + bf_id + ":H",
                "kind": "column-point",
                "x1": cx - cross_half_ft,
                "y1": cy,
                "x2": cx + cross_half_ft,
                "y2": cy,
            })
            cmds.append({
                "bfRef": "BF_REF:" + bf_id + ":V",
                "kind": "column-point",
                "x1": cx,
                "y1": cy - cross_half_ft,
                "x2": cx,
                "y2": cy + cross_half_ft,
            })
    return cmds


def _try_tag_detail_curve(curve_el, bf_ref):
    """Attempt BF_REF parameter tagging on DetailCurve; return True if supported."""
    try:
        p = curve_el.LookupParameter("BF_REF")
        if p is not None and not p.IsReadOnly:
            p.Set(bf_ref)
            return True
    except Exception:
        pass
    return False


def ensure_check_line_style(doc, style_name=DEFAULT_LINE_STYLE):
    """Return or create dedicated GraphicsStyle under OST_Lines for fallback tracking."""
    if not HAS_REVIT:
        return None
    lines_cat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines)
    if lines_cat is None:
        return None
    for sub in lines_cat.SubCategories:
        try:
            if sub.Name == style_name:
                return sub.GetGraphicsStyle(GraphicsStyleType.Projection)
        except Exception:
            continue
    new_sub = doc.Settings.Categories.NewSubcategory(lines_cat, style_name)
    new_sub.LineColor = Color(14, 165, 233)
    return new_sub.GetGraphicsStyle(GraphicsStyleType.Projection)


def create_detail_reference_layer(doc, view_plan, elements, style_name=DEFAULT_LINE_STYLE):
    """Create tagged DetailCurves on view_plan; return refs for SQLite fallback."""
    if not HAS_REVIT:
        raise RuntimeError("Revit API unavailable in detail_lines.create_detail_reference_layer.")
    z = float(view_plan.GenLevel.Elevation) if getattr(view_plan, "GenLevel", None) is not None else 0.0
    gstyle = ensure_check_line_style(doc, style_name)
    refs = []
    bf_ref_supported = False
    for cmd in plan_detail_line_commands(elements):
        p1 = XYZ(cmd["x1"], cmd["y1"], z)
        p2 = XYZ(cmd["x2"], cmd["y2"], z)
        if p1.DistanceTo(p2) < 0.01:
            continue
        dc = doc.Create.NewDetailCurve(view_plan, Line.CreateBound(p1, p2))
        if gstyle is not None:
            try:
                dc.LineStyle = gstyle
            except Exception:
                pass
        tagged = _try_tag_detail_curve(dc, cmd["bfRef"])
        if tagged:
            bf_ref_supported = True
        eid = int(dc.Id.Value) if hasattr(dc.Id, "Value") else int(dc.Id.IntegerValue)
        refs.append({"elementId": eid, "bfRef": cmd["bfRef"], "lineStyle": style_name, "paramTagged": tagged})
    return {"bfRefParamSupported": bf_ref_supported, "usedFallbackStyle": not bf_ref_supported, "refs": refs}


def set_detail_lines_visibility_state(state_map, element_ids, visible):
    """Pure state toggle helper (also unit-tested outside Revit)."""
    flag = bool(visible)
    changed = 0
    for eid in element_ids:
        state_map[int(eid)] = flag
        changed += 1
    return changed


def set_detail_lines_visibility(doc, view_plan, element_ids, visible):
    """Hide or unhide Beamforge detail-line ElementIds in the target floor plan view."""
    if not HAS_REVIT:
        raise RuntimeError("Revit API unavailable in detail_lines.set_detail_lines_visibility.")
    id_list = List[ElementId]()
    for eid in element_ids:
        id_list.Add(ElementId(int(eid)))
    if id_list.Count == 0:
        return 0
    if visible:
        view_plan.UnhideElements(id_list)
    else:
        view_plan.HideElements(id_list)
    return int(id_list.Count)


def validate_confirmed_delete(element_ids, expected_count, confirmed):
    """Enforce explicit confirmation and exact count match before deleting detail lines."""
    if not confirmed:
        raise ValueError("Deleting Beamforge detail lines requires explicit user confirmation.")
    actual = len(list(element_ids))
    if actual != int(expected_count):
        raise ValueError(
            "Confirmation count mismatch: expected {0} detail line(s), found {1}.".format(expected_count, actual)
        )
    return actual


def delete_detail_lines_confirmed(doc, element_ids, expected_count, confirmed):
    """Delete tagged detail lines only after explicit confirmation with exact count."""
    ids = list(element_ids)
    actual = validate_confirmed_delete(ids, expected_count, confirmed)
    if not HAS_REVIT:
        return actual
    for eid in ids:
        doc.Delete(ElementId(int(eid)))
    return actual
