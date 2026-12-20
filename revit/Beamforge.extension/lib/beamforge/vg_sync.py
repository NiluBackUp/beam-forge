# -*- coding: utf-8 -*-
"""
IronPython 2.7 safe Revit 2024 Visibility/Graphics, DisplayStyle, Pin/Unpin,
Live Family Fetch, Type Swap, Per-Room Floor Slab Offset/Boundary Edit, and
Bidirectional Model Sync module for Beamforge.

Never accesses bare `.Name` on Revit Elements/Types — uses family_loader helpers only.
Never executes arbitrary AI-generated Python — executes strict whitelisted JSON actions only.
"""
from beamforge import family_loader
from beamforge import detail_lines

try:
    from Autodesk.Revit.DB import (
        BuiltInCategory,
        BuiltInParameter,
        CurveLoop,
        DisplayStyle,
        ElementId,
        FilteredElementCollector,
        Floor,
        FloorType,
        FamilySymbol,
        Line,
        TemporaryViewMode,
        Transaction,
        View3D,
        XYZ,
    )
    from System.Collections.Generic import List as ClrList
    HAS_REVIT = True
except ImportError:
    HAS_REVIT = False

_CATEGORY_MAP = {
    "beams": "OST_StructuralFraming",
    "columns": "OST_StructuralColumns",
    "foundations": "OST_StructuralFoundation",
    "walls": "OST_Walls",
    "slabs": "OST_Floors",
    "doors": "OST_Doors",
    "windows": "OST_Windows",
    "stairs": "OST_Stairs",
    "grids": "OST_Grids",
    "levels": "OST_Levels",
}

_REV_CAT_MAP = {
    "OST_StructuralFraming": "beams",
    "OST_StructuralColumns": "columns",
    "OST_StructuralFoundation": "foundations",
    "OST_Walls": "walls",
    "OST_Floors": "slabs",
    "OST_Doors": "doors",
    "OST_Windows": "windows",
    "OST_Stairs": "stairs",
    "OST_Grids": "grids",
    "OST_Levels": "levels",
}

_STYLE_ENUM_MAP = {
    "Wireframe": "Wireframe",
    "HiddenLine": "HLR",
    "Shading": "Shading",
    "ShadingWithEdges": "ShadingWithEdges",
    "ConsistentColors": "FlatColors",
    "Realistic": "Realistic",
}

_ALLOWED_ACTIONS = set([
    "hide", "unhide", "isolate", "reset_vg", "set_display_style",
    "pin", "unpin", "swap_type", "set_slab_offset", "update_slab_boundary", "remove_detail_lines",
])


def _get_bic(cat_key):
    if not HAS_REVIT:
        return None
    name = _CATEGORY_MAP.get((cat_key or "").lower())
    if not name:
        return None
    return getattr(BuiltInCategory, name, None)


def _get_bf_id(elem):
    try:
        p = elem.LookupParameter("BF_ID")
        if p and p.HasValue:
            return str(p.AsString() or "").strip()
    except Exception:
        pass
    try:
        p2 = elem.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
        if p2 and p2.HasValue:
            val = str(p2.AsString() or "").strip()
            if val.startswith("BF_ID:"):
                return val[6:].strip()
    except Exception:
        pass
    return ""


def _set_bf_id(elem, bf_id):
    if not bf_id:
        return
    try:
        p = elem.LookupParameter("BF_ID")
        if p and not p.IsReadOnly:
            p.Set(str(bf_id))
            return
    except Exception:
        pass
    try:
        p2 = elem.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)
        if p2 and not p2.IsReadOnly:
            p2.Set("BF_ID:" + str(bf_id))
    except Exception:
        pass


def _resolve_target_view(doc, scope):
    if not HAS_REVIT or doc is None:
        return None
    if (scope or "").lower() == "3d_view":
        col = FilteredElementCollector(doc).OfClass(View3D)
        best = None
        for v in col:
            try:
                if v.IsTemplate:
                    continue
                vname = family_loader.get_element_name(v)
                if vname in ("{3D}", "Beamforge 3D"):
                    return v
                if best is None:
                    best = v
            except Exception:
                continue
        if best is not None:
            return best
    return getattr(doc, "ActiveView", None)


def _to_id_list(elems):
    ids = ClrList[ElementId]()
    seen = set()
    for el in elems:
        try:
            eid = el.Id
            val = eid.IntegerValue
            if val not in seen:
                seen.add(val)
                ids.Add(eid)
        except Exception:
            continue
    return ids


def _collect_targets(doc, categories, target_bf_ids):
    found = []
    seen = set()
    id_set = set([str(x).strip().lower() for x in (target_bf_ids or []) if str(x).strip()])
    cats = [c.lower() for c in (categories or []) if c]

    # Collect by category first (strictly BuiltInCategory whitelist)
    for c in cats:
        bic = _get_bic(c)
        if bic is None:
            continue
        col = FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType()
        for el in col:
            try:
                iv = el.Id.IntegerValue
                if iv in seen:
                    continue
                if id_set:
                    bid = _get_bf_id(el).lower()
                    if bid not in id_set:
                        continue
                seen.add(iv)
                found.append(el)
            except Exception:
                continue

    # If BF_IDs given without categories, search across all tracked categories
    if id_set and not cats:
        for c_key in _CATEGORY_MAP.keys():
            bic = _get_bic(c_key)
            if bic is None:
                continue
            col = FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType()
            for el in col:
                try:
                    bid = _get_bf_id(el).lower()
                    if bid in id_set and el.Id.IntegerValue not in seen:
                        seen.add(el.Id.IntegerValue)
                        found.append(el)
                except Exception:
                    continue
    return found


def _get_type_and_family_names(doc, elem):
    fam_name = ""
    typ_name = ""
    try:
        tid = elem.GetTypeId()
        if tid and tid != ElementId.InvalidElementId:
            etype = doc.GetElement(tid)
            if etype is not None:
                typ_name = family_loader.get_element_name(etype)
                try:
                    p_fam = etype.get_Parameter(BuiltInParameter.SYMBOL_FAMILY_NAME_PARAM)
                    if p_fam and p_fam.HasValue:
                        fam_name = str(p_fam.AsString() or "")
                except Exception:
                    pass
                if not fam_name:
                    try:
                        fam_obj = getattr(etype, "Family", None)
                        if fam_obj is not None:
                            fam_name = family_loader.get_element_name(fam_obj)
                    except Exception:
                        pass
    except Exception:
        pass
    return fam_name, typ_name


def get_live_families(doc, category_filter=None):
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "No active Revit document.", "families": []}

    want_cat = (category_filter or "").strip().lower()
    out = []
    target_bics = []
    if want_cat:
        # Accept friendly name ("beams") or Revit name ("StructuralFraming")
        if want_cat in _CATEGORY_MAP:
            target_bics.append((want_cat, _get_bic(want_cat)))
        else:
            for k, ost in _CATEGORY_MAP.items():
                if ost.lower().endswith(want_cat) or k.lower() == want_cat:
                    target_bics.append((ost.replace("OST_", ""), _get_bic(k)))
    else:
        for k, ost in _CATEGORY_MAP.items():
            if k in ("grids", "levels"):
                continue
            target_bics.append((ost.replace("OST_", ""), _get_bic(k)))

    for label, bic in target_bics:
        if bic is None:
            continue
        col = FilteredElementCollector(doc).OfCategory(bic).WhereElementIsElementType()
        for etype in col:
            try:
                tname = family_loader.get_element_name(etype)
                fname = ""
                try:
                    pf = etype.get_Parameter(BuiltInParameter.SYMBOL_FAMILY_NAME_PARAM)
                    if pf and pf.HasValue:
                        fname = str(pf.AsString() or "")
                except Exception:
                    pass
                if not fname:
                    try:
                        fam_obj = getattr(etype, "Family", None)
                        if fam_obj is not None:
                            fname = family_loader.get_element_name(fam_obj)
                    except Exception:
                        pass
                is_active = False
                try:
                    is_active = bool(etype.IsActive)
                except Exception:
                    pass
                out.append({
                    "category": label,
                    "familyName": fname,
                    "typeName": tname,
                    "typeId": int(etype.Id.IntegerValue),
                    "isActive": is_active,
                })
            except Exception:
                continue

    return {
        "ok": True,
        "activeDocumentTitle": doc.Title if doc else None,
        "families": out,
    }


def _eid_int(eid):
    return int(eid.Value) if hasattr(eid, "Value") else int(eid.IntegerValue)


def _find_matching_type_id(doc, category_elem_id, target_family_name, target_type_name):
    want_fam = (target_family_name or "").strip().lower()
    want_typ = (target_type_name or "").strip().lower()
    if not want_typ and not want_fam:
        return None
    col = FilteredElementCollector(doc).OfCategoryId(category_elem_id).WhereElementIsElementType()
    partial = None
    for etype in col:
        try:
            tname = family_loader.get_element_name(etype)
            fname = ""
            try:
                pf = etype.get_Parameter(BuiltInParameter.SYMBOL_FAMILY_NAME_PARAM)
                if pf and pf.HasValue:
                    fname = str(pf.AsString() or "")
            except Exception:
                pass
            tl = tname.lower()
            fl = fname.lower()
            if want_typ and tl == want_typ and (not want_fam or want_fam in fl):
                return etype.Id
            if want_typ and (want_typ in tl or want_typ in (fl + " " + tl)):
                if partial is None:
                    partial = etype.Id
            elif not want_typ and want_fam and want_fam in fl:
                if partial is None:
                    partial = etype.Id
        except Exception:
            continue
    return partial


def _extract_floor_boundary_ft(floor_elem):
    pts = []
    try:
        sketch_id = floor_elem.SketchId
        if sketch_id and sketch_id != ElementId.InvalidElementId:
            sketch = floor_elem.Document.GetElement(sketch_id)
            if sketch is not None:
                profile = sketch.Profile
                if profile and profile.Size > 0:
                    curve_arr = profile.get_Item(0)
                    for i in range(curve_arr.Size):
                        p0 = curve_arr.get_Item(i).GetEndPoint(0)
                        pts.append({"x": round(float(p0.X), 3), "y": round(float(p0.Y), 3)})
    except Exception:
        pass
    return pts


def sync_model_elements(doc, floor_id=None):
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "No active Revit document.", "elements": []}

    active_view = getattr(doc, "ActiveView", None)
    vname = family_loader.get_element_name(active_view) if active_view is not None else ""
    dstyle = ""
    try:
        dstyle = str(active_view.DisplayStyle)
    except Exception:
        pass

    items = []
    for cat_key, ost_name in _CATEGORY_MAP.items():
        bic = _get_bic(cat_key)
        if bic is None:
            continue
        col = FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType()
        for el in col:
            try:
                bf_id = _get_bf_id(el)
                # Always include grids/levels + any BF_ID-tagged model element
                if not bf_id and cat_key not in ("grids", "levels"):
                    continue
                if not bf_id:
                    bf_id = "{0}-{1}".format(cat_key.upper()[:3], el.Id.IntegerValue)
                fname, tname = _get_type_and_family_names(doc, el)
                hidden = False
                try:
                    if active_view is not None:
                        hidden = bool(el.IsHidden(active_view))
                except Exception:
                    pass
                pinned = False
                try:
                    pinned = bool(el.Pinned)
                except Exception:
                    pass
                off_in = None
                lvl_ft = None
                b_pts = None
                if cat_key == "slabs":
                    try:
                        po = el.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)
                        if po and po.HasValue:
                            off_in = round(float(po.AsDouble()) * 12.0, 2)
                    except Exception:
                        pass
                    b_pts = _extract_floor_boundary_ft(el)
                if cat_key == "levels":
                    try:
                        lvl_ft = round(float(el.Elevation), 3)
                    except Exception:
                        pass
                items.append({
                    "bfId": bf_id,
                    "revitUniqueId": str(el.UniqueId),
                    "revitElementId": int(el.Id.IntegerValue),
                    "category": cat_key,
                    "familyName": fname,
                    "typeName": tname,
                    "pinned": pinned,
                    "hiddenInActiveView": hidden,
                    "levelElevationFt": lvl_ft,
                    "elevationOffsetIn": off_in,
                    "boundaryFt": b_pts if b_pts else None,
                })
            except Exception:
                continue

    return {
        "ok": True,
        "activeDocumentTitle": doc.Title if doc else None,
        "activeViewName": vname,
        "displayStyle": dstyle,
        "elements": items,
    }


def apply_visibility_patch(doc, patch):
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "No active Revit document."}

    actions = patch.get("actions") or []
    scope = patch.get("scope") or "active_view"
    target_view = _resolve_target_view(doc, scope)
    if target_view is None:
        return {"ok": False, "error": "No target Revit view available."}

    applied = []
    warnings = []
    affected = 0

    t = Transaction(doc, "Beamforge VG & Sync")
    try:
        t.Start()
        for act in actions:
            kind = str(act.get("action") or "").lower()
            if kind not in _ALLOWED_ACTIONS:
                warnings.append("Skipped unsupported action: " + kind)
                continue
            a_scope = act.get("scope") or scope
            v = _resolve_target_view(doc, a_scope) or target_view
            cats = act.get("categories") or []
            bf_ids = act.get("targetBfIds") or []

            if kind == "reset_vg":
                try:
                    v.DisableTemporaryViewMode(TemporaryViewMode.TemporaryHideIsolate)
                except Exception as ex_t:
                    warnings.append("DisableTemporaryViewMode note: " + str(ex_t))
                all_el = _collect_targets(doc, list(_CATEGORY_MAP.keys()), [])
                ids = _to_id_list(all_el)
                if ids.Count > 0:
                    try:
                        v.UnhideElements(ids)
                        affected += ids.Count
                    except Exception as ex_u:
                        warnings.append("UnhideElements note: " + str(ex_u))
                applied.append("reset_vg")

            elif kind == "set_display_style":
                style_key = act.get("displayStyle") or ""
                enum_name = _STYLE_ENUM_MAP.get(style_key)
                if not enum_name:
                    warnings.append("Unknown displayStyle: " + str(style_key))
                    continue
                ds_val = getattr(DisplayStyle, enum_name, None)
                if ds_val is None:
                    warnings.append("DisplayStyle enum missing: " + enum_name)
                    continue
                v.DisplayStyle = ds_val
                applied.append("set_display_style:" + style_key)
                affected += 1

            elif kind == "hide":
                targets = _collect_targets(doc, cats, bf_ids)
                ids = _to_id_list(targets)
                if ids.Count > 0:
                    v.HideElements(ids)
                    affected += ids.Count
                    applied.append("hide:{0}".format(ids.Count))
                else:
                    warnings.append("No matching elements found to hide.")

            elif kind == "unhide":
                targets = _collect_targets(doc, cats, bf_ids)
                ids = _to_id_list(targets)
                if ids.Count > 0:
                    v.UnhideElements(ids)
                    affected += ids.Count
                    applied.append("unhide:{0}".format(ids.Count))
                else:
                    warnings.append("No matching elements found to unhide.")

            elif kind == "isolate":
                targets = _collect_targets(doc, cats, bf_ids)
                ids = _to_id_list(targets)
                if ids.Count > 0:
                    v.IsolateElementsTemporary(ids)
                    affected += ids.Count
                    applied.append("isolate:{0}".format(ids.Count))
                else:
                    warnings.append("No matching elements found to isolate.")

            elif kind in ("pin", "unpin"):
                targets = _collect_targets(doc, cats, bf_ids)
                pin_val = (kind == "pin")
                cnt = 0
                for el in targets:
                    try:
                        el.Pinned = pin_val
                        cnt += 1
                    except Exception:
                        pass
                affected += cnt
                applied.append("{0}:{1}".format(kind, cnt))

            elif kind == "swap_type":
                targets = _collect_targets(doc, cats, bf_ids)
                want_fam = act.get("targetFamilyName")
                want_typ = act.get("targetTypeName")
                swapped = 0
                for el in targets:
                    try:
                        if el.Category is None:
                            continue
                        new_tid = _find_matching_type_id(doc, el.Category.Id, want_fam, want_typ)
                        if new_tid is not None:
                            sym = doc.GetElement(new_tid)
                            try:
                                if sym is not None and hasattr(sym, "IsActive") and not sym.IsActive:
                                    sym.Activate()
                            except Exception:
                                pass
                            el.ChangeTypeId(new_tid)
                            swapped += 1
                    except Exception as ex_sw:
                        warnings.append("Swap failed on {0}: {1}".format(_get_bf_id(el), ex_sw))
                affected += swapped
                applied.append("swap_type:{0}".format(swapped))
                if swapped == 0:
                    warnings.append("No loaded Revit family type matched '{0}'.".format(want_typ or want_fam or ""))

            elif kind == "set_slab_offset":
                targets = _collect_targets(doc, ["slabs"], bf_ids)
                room_kw = (act.get("roomKeyword") or "").strip().lower()
                off_in = float(act.get("elevationOffsetIn") or 0.0)
                cnt = 0
                for el in targets:
                    if room_kw and not bf_ids:
                        bid = _get_bf_id(el).lower()
                        if room_kw not in bid:
                            continue
                    po = el.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)
                    if po and not po.IsReadOnly:
                        po.Set(off_in / 12.0)
                        cnt += 1
                affected += cnt
                applied.append("set_slab_offset:{0}:{1:.2f}in".format(cnt, off_in))

            elif kind == "update_slab_boundary":
                targets = _collect_targets(doc, ["slabs"], bf_ids)
                pts = act.get("boundaryFt") or []
                if len(pts) < 3 or not targets:
                    warnings.append("update_slab_boundary requires target slab BF_ID and >=3 points.")
                    continue
                old_slab = targets[0]
                old_bf_id = _get_bf_id(old_slab)
                lvl_id = old_slab.LevelId
                ft_id = old_slab.GetTypeId()
                off_ft = 0.0
                if act.get("elevationOffsetIn") is not None:
                    off_ft = float(act.get("elevationOffsetIn")) / 12.0
                else:
                    po = old_slab.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)
                    if po and po.HasValue:
                        off_ft = float(po.AsDouble())
                loop = CurveLoop()
                for i in range(len(pts)):
                    a = pts[i]
                    b = pts[(i + 1) % len(pts)]
                    p0 = XYZ(float(a["x"]), float(a["y"]), 0.0)
                    p1 = XYZ(float(b["x"]), float(b["y"]), 0.0)
                    if p0.DistanceTo(p1) > 1e-4:
                        loop.Append(Line.CreateBound(p0, p1))
                loops = ClrList[CurveLoop]()
                loops.Add(loop)
                new_floor = Floor.Create(doc, loops, ft_id, lvl_id)
                _set_bf_id(new_floor, old_bf_id)
                pn = new_floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)
                if pn and not pn.IsReadOnly:
                    pn.Set(off_ft)
                doc.Delete(old_slab.Id)
                affected += 1
                applied.append("update_slab_boundary:{0}".format(old_bf_id))

            elif kind == "remove_detail_lines":
                dl_col = FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Lines).WhereElementIsNotElementType()
                found_dl_ids = []
                for dl in dl_col:
                    try:
                        is_bf = False
                        p_ref = dl.LookupParameter("BF_REF")
                        if p_ref and p_ref.HasValue and str(p_ref.AsString() or "").startswith("BF_REF:"):
                            is_bf = True
                        if not is_bf:
                            ls = getattr(dl, "LineStyle", None)
                            if ls is not None and family_loader.get_element_name(ls) == detail_lines.DEFAULT_LINE_STYLE:
                                is_bf = True
                        if is_bf:
                            found_dl_ids.append(_eid_int(dl.Id))
                    except Exception:
                        continue
                cnt = detail_lines.delete_detail_lines_confirmed(doc, found_dl_ids, len(found_dl_ids), True)
                affected += cnt
                applied.append("remove_detail_lines:{0}".format(cnt))

        t.Commit()
    except Exception as ex:
        try:
            if t.HasStarted():
                t.RollBack()
        except Exception:
            pass
        return {"ok": False, "error": str(ex), "appliedActions": applied, "warnings": warnings}

    dstyle_out = ""
    try:
        dstyle_out = str(target_view.DisplayStyle)
    except Exception:
        pass
    return {
        "ok": True,
        "activeViewName": family_loader.get_element_name(target_view),
        "displayStyle": dstyle_out,
        "affectedCount": affected,
        "appliedActions": applied,
        "warnings": warnings,
    }
