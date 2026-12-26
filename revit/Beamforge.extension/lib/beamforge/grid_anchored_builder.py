# -*- coding: utf-8 -*-
"""Grid-anchored Revit 2024 builder for Walls (W1 CoreExterior, W2 CoreInterior), Columns (C1), and auto-tags.

Reads grid intersection labels (e.g. '3C', '3F', '7F') directly from locked Revit Grids
(via datum_csv_bus) so every element lands with 0.00 in eccentricity across floors.
IronPython 2.7 safe: no f-strings, no nonlocal, no bare Element.Name access.
"""
import math
import re

try:
    from Autodesk.Revit.DB import (
        BuiltInCategory,
        BuiltInParameter,
        Element,
        Family,
        FamilySymbol,
        FilteredElementCollector,
        IndependentTag,
        Level,
        Line,
        Reference,
        TagMode,
        TagOrientation,
        Wall,
        WallKind,
        WallLocationLine,
        WallType,
        XYZ,
    )
    from Autodesk.Revit.DB.Structure import StructuralType
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False

_RE_GRID_PT = re.compile(r"^\s*([0-9]+)\s*([A-Za-z]+)\s*$")
_RE_GRID_PT_REV = re.compile(r"^\s*([A-Za-z]+)\s*([0-9]+)\s*$")


def resolve_grid_point(label, x_grids, y_grids):
    """Resolve a grid intersection label like '3C' or 'C3' to exact (x_ft, y_ft) tuple."""
    s = str(label or "").strip()
    m = _RE_GRID_PT.match(s)
    if m:
        xn, yn = m.group(1), m.group(2).upper()
    else:
        m2 = _RE_GRID_PT_REV.match(s)
        if not m2:
            raise ValueError("Invalid grid intersection label: '{0}'".format(label))
        yn, xn = m2.group(1).upper(), m2.group(2)

    gx = next((g for g in (x_grids or []) if str(g.get("name") or "").strip() == xn), None)
    gy = next((g for g in (y_grids or []) if str(g.get("name") or "").strip().upper() == yn), None)
    if gx is None or gy is None:
        raise ValueError("Grid intersection '{0}' not found in active datum grids.".format(label))
    return (float(gx.get("posFt", gx.get("pos_ft", 0.0))), float(gy.get("posFt", gy.get("pos_ft", 0.0))))


def resolve_wall_location_line(code, explicit_name=None):
    """Map W1 -> CoreExterior (Core Face: Exterior), W2 -> CoreInterior (Core Face: Interior)."""
    nm = str(explicit_name or "").strip().lower()
    if "exterior" in nm:
        return "CoreExterior"
    if "interior" in nm:
        return "CoreInterior"
    return "CoreExterior" if str(code or "W1").strip().upper() == "W1" else "CoreInterior"


def _get_name(el):
    try:
        return str(Element.Name.__get__(el) or "").strip()
    except Exception:
        return ""


def _get_or_create_concrete_wall_type(doc, code, thickness_in, preferred_type_name=None):
    """Return a unique sized Basic Concrete WallType (NEVER a Curtain Wall!), respecting user dropdown selection."""
    pref = str(preferred_type_name or "").strip()
    if pref and not pref.lower().startswith("auto"):
        for wt in FilteredElementCollector(doc).OfClass(WallType):
            try:
                if wt.Kind == WallKind.Basic and _get_name(wt).lower() == pref.lower():
                    return wt
            except Exception:
                pass

    thk_in = max(3.0, float(thickness_in or (10.0 if code == "W1" else 6.0)))
    thk_ft = thk_in / 12.0
    target_name = "{0}-Concrete-{1:g}in".format(code, thk_in)

    basic_types = []
    concrete_base = None
    for wt in FilteredElementCollector(doc).OfClass(WallType):
        try:
            if wt.Kind != WallKind.Basic:
                continue
        except Exception:
            continue
        nm = _get_name(wt)
        if nm.lower() == target_name.lower():
            return wt
        basic_types.append(wt)
        if concrete_base is None and "concrete" in nm.lower():
            concrete_base = wt

    if not basic_types:
        raise RuntimeError("No Basic WallType found in active Revit document.")
    base_wt = concrete_base if concrete_base is not None else basic_types[0]
    try:
        dup = base_wt.Duplicate(target_name)
        cs = dup.GetCompoundStructure()
        if cs is not None and cs.LayerCount > 0:
            if cs.LayerCount == 1:
                cs.SetLayerWidth(0, thk_ft)
            else:
                core_idx = cs.GetFirstCoreLayerIndex()
                if 0 <= core_idx < cs.LayerCount:
                    cs.SetLayerWidth(core_idx, thk_ft)
                else:
                    cs.SetLayerWidth(0, thk_ft)
            dup.SetCompoundStructure(cs)
        return dup
    except Exception:
        return base_wt


def _get_or_load_opening_symbol(doc, is_door, library_dir=None, preferred_name=None):
    """Find a loaded Door/Window FamilySymbol (respecting dropdown), or load an official .rfa from library_dir."""
    import os
    pref = str(preferred_name or "").strip()
    bic = BuiltInCategory.OST_Doors if is_door else BuiltInCategory.OST_Windows
    syms = list(FilteredElementCollector(doc).OfCategory(bic).OfClass(FamilySymbol))

    if pref and not pref.lower().startswith("auto"):
        pref_low = pref.lower()
        # Try matching already-loaded FamilySymbol by family name or "Family : Type"
        for sym in syms:
            try:
                fn = _get_name(sym.Family).lower()
                tn = _get_name(sym).lower()
                if pref_low in (fn, tn, fn + " : " + tn) or os.path.splitext(pref_low)[0] == fn:
                    return sym
            except Exception:
                pass
        # Try loading matching .rfa from library_dir
        if library_dir and pref_low.endswith(".rfa"):
            sub = "Doors" if is_door else "Windows"
            for root, _, files in os.walk(os.path.join(str(library_dir), sub)):
                for f in files:
                    if f.lower() == pref_low:
                        try:
                            import clr
                            fam_ref = clr.Reference[Family]()
                            if doc.LoadFamily(os.path.join(root, f), fam_ref) and fam_ref.Value is not None:
                                sids = list(fam_ref.Value.GetFamilySymbolIds())
                                if sids:
                                    return doc.GetElement(sids[0])
                        except Exception:
                            pass

    if syms:
        return syms[0]
    if library_dir:
        rel_cands = (
            [os.path.join("Doors", "Commercial", "Door-Passage-Single-Flush.rfa"),
             os.path.join("Doors", "Residential", "Door-Interior-Single-Flush_Panel-Wood.rfa")]
            if is_door else
            [os.path.join("Windows", "Window-Double-Hung.rfa"),
             os.path.join("Windows", "Window-Fixed.rfa")]
        )
        for rel in rel_cands:
            p = os.path.join(str(library_dir), rel)
            if os.path.isfile(p):
                try:
                    import clr
                    fam_ref = clr.Reference[Family]()
                    if doc.LoadFamily(p, fam_ref) and fam_ref.Value is not None:
                        sids = list(fam_ref.Value.GetFamilySymbolIds())
                        if sids:
                            return doc.GetElement(sids[0])
                except Exception:
                    pass
    return None


def _normalize_level_name(name):
    return re.sub(r"[^a-z0-9]+", "", str(name or "").strip().lower())


def _resolve_level(levels_by_name, levels_norm, levels_sorted, target_name):
    """Resolve a Revit Level robustly: exact lower -> normalized alnum -> best prefix/token match."""
    raw = str(target_name or "").strip()
    if not raw:
        return None
    low = raw.lower()
    if low in levels_by_name:
        return levels_by_name[low]
    norm = _normalize_level_name(raw)
    if norm in levels_norm:
        return levels_norm[norm]
    # Try matching "Level N" prefix when Vision appends descriptions (e.g. 'Level 1 Living Rm.' -> 'Level 1')
    m_lv = re.match(r"^\s*(?:t\.?o\.?\s+|u\.?s\.?\s+)?(level\s*\d+)\b", low)
    if m_lv:
        lv_key = re.sub(r"\s+", " ", m_lv.group(1))
        for k, lv in levels_by_name.items():
            if k == lv_key or re.sub(r"\s+", " ", k).startswith(lv_key + " "):
                return lv
    # Fallback: longest substring overlap in either direction
    best_lv = None
    best_len = 0
    for k, lv in levels_by_name.items():
        if len(k) >= 4 and (k in low or low in k) and len(k) > best_len:
            best_lv = lv
            best_len = len(k)
    return best_lv


def build_walls_on_grids(
    doc, wall_specs, x_grids, y_grids, beam_depth_ft=1.0,
    opening_specs=None, library_dir=None,
    w1_type_name=None, w2_type_name=None, door_choice=None, window_choice=None,
):
    """Create Basic Concrete W1 (Core Face: Exterior) & W2 (Core Face: Interior) walls + Door/Window cutouts.

    Caller must run inside an active Revit Transaction (via ExternalEvent for modeless WPF).
    """
    if not HAS_REVIT:
        raise RuntimeError("Revit API unavailable outside Revit.")

    levels = {}
    levels_norm = {}
    levels_sorted = []
    for lv in FilteredElementCollector(doc).OfClass(Level):
        nm_l = _get_name(lv).lower()
        levels[nm_l] = lv
        levels_norm[_normalize_level_name(nm_l)] = lv
        levels_sorted.append(lv)
    levels_sorted.sort(key=lambda l: float(l.Elevation))

    wall_type_cache = {}
    wall_by_bf_id = {}
    created = []
    openings_created = []
    errors = []

    for sp in (wall_specs or []):
        try:
            code = str(sp.get("code") or "W1").strip().upper()
            thk_in = float(sp.get("thickness_in") or (10.0 if code == "W1" else 6.0))
            sx, sy = resolve_grid_point(sp["start_grid"], x_grids, y_grids)
            ex, ey = resolve_grid_point(sp["end_grid"], x_grids, y_grids)
            length = math.hypot(ex - sx, ey - sy)
            if length < 0.25:
                errors.append("Skipped zero-length wall: {0}".format(sp.get("bf_id")))
                continue
            base_lv = _resolve_level(levels, levels_norm, levels_sorted, sp.get("base_level"))
            top_lv = _resolve_level(levels, levels_norm, levels_sorted, sp.get("top_level"))
            if base_lv is None:
                errors.append("Missing base level '{0}' for wall {1}".format(sp.get("base_level"), sp.get("bf_id")))
                continue
            if top_lv is None or top_lv.Elevation <= base_lv.Elevation:
                higher = [l for l in levels_sorted if l.Elevation > base_lv.Elevation + 0.5]
                if higher:
                    top_lv = higher[0]

            if top_lv is not None and top_lv.Elevation > base_lv.Elevation:
                height_ft = max(1.0, (top_lv.Elevation - base_lv.Elevation) - float(beam_depth_ft or 0.0))
            else:
                height_ft = 10.0

            w_pref = str(sp.get("type_name") or "").strip() or (w1_type_name if code == "W1" else w2_type_name) or ""
            wt_key = "{0}:{1:g}:{2}".format(code, thk_in, w_pref)
            if wt_key not in wall_type_cache:
                wall_type_cache[wt_key] = _get_or_create_concrete_wall_type(
                    doc, code, thk_in, preferred_type_name=w_pref)
            wt = wall_type_cache[wt_key]

            line = Line.CreateBound(XYZ(sx, sy, base_lv.Elevation), XYZ(ex, ey, base_lv.Elevation))
            wall = Wall.Create(doc, line, wt.Id, base_lv.Id, height_ft, 0.0, False, code == "W1")

            # Set exact Wall Location Line per locked rule:
            # W1 exterior -> Core Face: Exterior | W2 interior -> Core Face: Interior
            loc_key = resolve_wall_location_line(code, sp.get("location_line"))
            p_loc = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)
            if p_loc is not None and not p_loc.IsReadOnly:
                val = int(WallLocationLine.CoreExterior) if loc_key == "CoreExterior" else int(WallLocationLine.CoreInterior)
                p_loc.Set(val)

            if top_lv is not None and top_lv.Elevation > base_lv.Elevation:
                p_top = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)
                p_off = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)
                if p_top is not None and not p_top.IsReadOnly:
                    p_top.Set(top_lv.Id)
                if p_off is not None and not p_off.IsReadOnly:
                    p_off.Set(-float(beam_depth_ft or 0.0))

            bf_id = str(sp.get("bf_id") or "")
            wall_by_bf_id[bf_id] = (wall, base_lv, (sx, sy), (ex, ey), length)
            created.append({
                "bf_id": bf_id,
                "code": code,
                "wall_type": _get_name(wt),
                "element_id": wall.Id.IntegerValue,
                "location_line": loc_key,
                "length_ft": round(length, 3),
            })
        except Exception as ex:
            errors.append("Wall {0} failed: {1}".format(sp.get("bf_id"), ex))

    # Place hosted Door & Window openings (real wall cutouts!) — supports per-row family selection
    if opening_specs:
        op_sym_cache = {}
        for op in opening_specs:
            try:
                h_id = str(op.get("host_wall_bf_id") or "")
                host_info = wall_by_bf_id.get(h_id)
                if host_info is None:
                    continue
                wall, base_lv, (sx, sy), (ex, ey), wlen = host_info
                code = str(op.get("code") or "WIN1").upper()
                is_door = code.startswith("D")
                pick = str(op.get("family_choice") or "").strip() or (door_choice if is_door else window_choice) or ""
                cache_k = (is_door, pick)
                if cache_k not in op_sym_cache:
                    s_obj = _get_or_load_opening_symbol(doc, is_door, library_dir=library_dir, preferred_name=pick)
                    if s_obj is not None and not s_obj.IsActive:
                        try:
                            s_obj.Activate()
                        except Exception:
                            pass
                    op_sym_cache[cache_k] = s_obj
                sym = op_sym_cache[cache_k]
                if sym is None:
                    errors.append("No {0} family available for {1}".format("Door" if is_door else "Window", op.get("bf_id")))
                    continue
                off_ft = float(op.get("offset_ft") or (wlen * 0.5))
                # Clamp inside host wall preserving >= 0.90 ft jamb clearance
                off_ft = max(1.5, min(max(1.5, wlen - 1.5), off_ft))
                t = off_ft / max(wlen, 0.1)
                ox = sx + (ex - sx) * t
                oy = sy + (ey - sy) * t
                sill_ft = 0.0 if is_door else (float(op.get("sill_in") or 36.0) / 12.0)
                pt = XYZ(ox, oy, base_lv.Elevation + sill_ft)
                inst = doc.Create.NewFamilyInstance(pt, sym, wall, base_lv, StructuralType.NonStructural)
                openings_created.append({"bf_id": op.get("bf_id"), "code": code, "element_id": inst.Id.IntegerValue})
            except Exception as ex_o:
                errors.append("Opening {0} failed: {1}".format(op.get("bf_id"), ex_o))

    return {"created": created, "openings_created": openings_created, "errors": errors}


def auto_tag_elements_in_view(doc, view, elements):
    """Automatically place AIA/NCS IndependentTag annotations for created Revit elements."""
    if not HAS_REVIT or view is None:
        return {"tagged": 0, "errors": []}
    tagged = 0
    errors = []
    for el in (elements or []):
        try:
            loc = el.Location
            if loc is None:
                continue
            pt = loc.Point if hasattr(loc, "Point") else (loc.Curve.Evaluate(0.5, True) if hasattr(loc, "Curve") else None)
            if pt is None:
                continue
            IndependentTag.Create(
                doc, view.Id, Reference(el), True,
                TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, pt,
            )
            tagged += 1
        except Exception as ex:
            errors.append(str(ex))
    return {"tagged": tagged, "errors": errors}
