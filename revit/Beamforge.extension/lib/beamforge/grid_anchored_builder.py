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
    """Resolve a grid intersection label like '3C', 'C3', '3AB', or '3A-B' to exact (x_ft, y_ft)."""
    s = str(label or "").strip().upper()
    s_clean = re.sub(r"[\s\-_/]+", "", s)
    x_map = dict((str(g.get("name") or "").strip().upper(), float(g.get("posFt", g.get("pos_ft", 0.0)))) for g in (x_grids or []))
    y_map = dict((str(g.get("name") or "").strip().upper(), float(g.get("posFt", g.get("pos_ft", 0.0)))) for g in (y_grids or []))

    # Explicit separator match (e.g. '3A-B', 'B-3A')
    m_sep = re.match(r"^([A-Z0-9]+)\s*[\-_/]\s*([A-Z0-9]+)$", s)
    if m_sep:
        p1, p2 = m_sep.group(1), m_sep.group(2)
        if p1 in x_map and p2 in y_map:
            return (x_map[p1], y_map[p2])
        if p2 in x_map and p1 in y_map:
            return (x_map[p2], y_map[p1])

    # Longest exact (X, Y) or (Y, X) split — handles alphanumeric grids like '3A' + 'B' = '3AB'
    for xn in sorted(x_map.keys(), key=lambda k: -len(k)):
        if s_clean.startswith(xn):
            rem = s_clean[len(xn):]
            if rem in y_map:
                return (x_map[xn], y_map[rem])
    for yn in sorted(y_map.keys(), key=lambda k: -len(k)):
        if s_clean.startswith(yn):
            rem = s_clean[len(yn):]
            if rem in x_map:
                return (x_map[rem], y_map[yn])

    raise ValueError("Grid intersection '{0}' not found in active datum grids.".format(label))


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


def compute_safe_wall_level_span(
    base_elev_ft,
    top_elev_ft=None,
    requested_base_off_ft=0.0,
    requested_top_off_ft=0.0,
    default_height_ft=9.186,
    min_height_ft=0.25,
):
    """Pure Revit-free wall constraint solver guaranteeing Top > Base ALWAYS.

    Beamforge permanent rule:
      - Default base offset = 0.0 and default top offset = 0.0 (strictly level-to-level).
      - Even if a caller requests non-zero offsets, if they would ever collapse or invert
        the wall ((top_elev + top_off) - (base_elev + base_off) < min_height_ft), both
        offsets are reset to 0.0 and, if levels are still too close, the top constraint is
        detached so Revit NEVER throws 'The top of the Wall is lower than the base of the Wall.'.

    Returns dict: {"attach_top": bool, "base_offset_ft": float, "top_offset_ft": float,
                   "height_ft": float, "clamped": bool}
    """
    b_el = float(base_elev_ft or 0.0)
    b_off = float(requested_base_off_ft or 0.0)
    t_off = float(requested_top_off_ft or 0.0)
    min_h = max(0.25, float(min_height_ft or 0.25))
    clamped = False

    if top_elev_ft is not None:
        t_el = float(top_elev_ft)
        raw_span = t_el - b_el
        eff_h = (t_el + t_off) - (b_el + b_off)
        if eff_h < min_h:
            # Reset offsets to 0.0 first (strict level-to-level)
            if abs(b_off) > 1e-6 or abs(t_off) > 1e-6:
                b_off = 0.0
                t_off = 0.0
                clamped = True
                eff_h = raw_span
        if eff_h >= min_h:
            return {
                "attach_top": True,
                "base_offset_ft": round(b_off, 4),
                "top_offset_ft": round(t_off, 4),
                "height_ft": round(eff_h, 4),
                "clamped": clamped,
            }
        # Levels coincide or are inverted -> detach top constraint and use safe unconnected height
        return {
            "attach_top": False,
            "base_offset_ft": 0.0,
            "top_offset_ft": 0.0,
            "height_ft": max(min_h, float(default_height_ft or 9.186)),
            "clamped": True,
        }

    return {
        "attach_top": False,
        "base_offset_ft": 0.0,
        "top_offset_ft": 0.0,
        "height_ft": max(min_h, float(default_height_ft or 9.186)),
        "clamped": False,
    }


def resolve_wall_endpoints(sp, x_grids, y_grids):
    """Resolve wall (sx, sy, ex, ey) in feet from exact mid-bay XY OR grid intersection labels.

    Allows interior W2 partition walls dividing rooms/toilets/corridors between grids to land
    EXACTLY where drawn on the floor plan, while keeping perimeter W1 walls grid-locked.
    """
    sxy = sp.get("start_xy_ft")
    exy = sp.get("end_xy_ft")
    if isinstance(sxy, (list, tuple)) and len(sxy) == 2 and isinstance(exy, (list, tuple)) and len(exy) == 2:
        return (float(sxy[0]), float(sxy[1]), float(exy[0]), float(exy[1]))
    sx, sy = resolve_grid_point(sp["start_grid"], x_grids, y_grids)
    ex, ey = resolve_grid_point(sp["end_grid"], x_grids, y_grids)
    return (sx, sy, ex, ey)


def compute_slab_polygon_ft(sp, x_grids, y_grids, level_walls=None, level_cols=None):
    """Revit-free polygonal slab solver returning (outer_pts_xy, opening_loops_xy).

    Priority (NEVER blindly forces a full-grid rectangle when non-rectangular cues exist!):
      1. Explicit `boundary_points_ft`: ordered [[x, y], ...] CCW polygon.
      2. Explicit `boundary_grids`: ordered grid intersection labels ['1A', '4A', '4D', '6D', '6F', '1F'].
      3. Derived convex hull from actual occupied wall/column points on that level (tight to building!).
      4. Fallback to `min_grid` / `max_grid` rectangle ONLY when no polygon or wall/col points exist.
    Also extracts any `openings` (stair/lift/lightwell void cutout loops).
    """
    def _clean_loop(pts):
        out = []
        for p in (pts or []):
            if not isinstance(p, (list, tuple)) or len(p) < 2:
                continue
            xy = (round(float(p[0]), 4), round(float(p[1]), 4))
            if not out or math.hypot(xy[0] - out[-1][0], xy[1] - out[-1][1]) > 0.08:
                out.append(xy)
        if len(out) >= 2 and math.hypot(out[0][0] - out[-1][0], out[0][1] - out[-1][1]) <= 0.08:
            out.pop()
        return out

    def _signed_area(pts):
        a = 0.0
        n = len(pts)
        for i in range(n):
            x0, y0 = pts[i]
            x1, y1 = pts[(i + 1) % n]
            a += x0 * y1 - x1 * y0
        return 0.5 * a

    def _convex_hull(pts):
        uniq = sorted(set((round(float(p[0]), 3), round(float(p[1]), 3)) for p in pts))
        if len(uniq) < 3:
            return []
        def _cross(o, a, b):
            return (a[0] - o[0]) * (b[1] - o[1]) - (a[1] - o[1]) * (b[0] - o[0])
        lower = []
        for p in uniq:
            while len(lower) >= 2 and _cross(lower[-2], lower[-1], p) <= 0:
                lower.pop()
            lower.append(p)
        upper = []
        for p in reversed(uniq):
            while len(upper) >= 2 and _cross(upper[-2], upper[-1], p) <= 0:
                upper.pop()
            upper.append(p)
        return lower[:-1] + upper[:-1]

    outer = []
    if sp.get("boundary_points_ft"):
        outer = _clean_loop(sp.get("boundary_points_ft"))
    if len(outer) < 3 and sp.get("boundary_grids"):
        gpts = []
        for gl in (sp.get("boundary_grids") or []):
            try:
                gpts.append(resolve_grid_point(gl, x_grids, y_grids))
            except Exception:
                pass
        outer = _clean_loop(gpts)
    if len(outer) < 3 and (level_walls or level_cols):
        occ = []
        for w in (level_walls or []):
            try:
                sx, sy, ex, ey = resolve_wall_endpoints(w, x_grids, y_grids)
                occ.append((sx, sy)); occ.append((ex, ey))
            except Exception:
                pass
        for c in (level_cols or []):
            try:
                occ.append(resolve_grid_point(c["grid"], x_grids, y_grids))
            except Exception:
                pass
        if len(occ) >= 3:
            outer = _clean_loop(_convex_hull(occ))
    if len(outer) < 3 and sp.get("min_grid") and sp.get("max_grid"):
        x0, y0 = resolve_grid_point(sp["min_grid"], x_grids, y_grids)
        x1, y1 = resolve_grid_point(sp["max_grid"], x_grids, y_grids)
        mnx, mxx = min(x0, x1), max(x0, x1)
        mny, mxy = min(y0, y1), max(y0, y1)
        if (mxx - mnx) >= 1.0 and (mxy - mny) >= 1.0:
            outer = [(mnx, mny), (mxx, mny), (mxx, mxy), (mnx, mxy)]

    if len(outer) >= 3 and _signed_area(outer) < 0:
        outer.reverse()

    openings = []
    for op_raw in (sp.get("openings") or []):
        loop_pts = []
        if isinstance(op_raw, dict):
            if op_raw.get("points_ft"):
                loop_pts = _clean_loop(op_raw["points_ft"])
            elif op_raw.get("grids"):
                gp = []
                for gl in op_raw["grids"]:
                    try:
                        gp.append(resolve_grid_point(gl, x_grids, y_grids))
                    except Exception:
                        pass
                loop_pts = _clean_loop(gp)
            elif op_raw.get("min_grid") and op_raw.get("max_grid"):
                try:
                    ox0, oy0 = resolve_grid_point(op_raw["min_grid"], x_grids, y_grids)
                    ox1, oy1 = resolve_grid_point(op_raw["max_grid"], x_grids, y_grids)
                    mnx, mxx = min(ox0, ox1), max(ox0, ox1)
                    mny, mxy = min(oy0, oy1), max(oy0, oy1)
                    if (mxx - mnx) >= 0.5 and (mxy - mny) >= 0.5:
                        loop_pts = [(mnx, mny), (mxx, mny), (mxx, mxy), (mnx, mxy)]
                except Exception:
                    pass
        elif isinstance(op_raw, (list, tuple)):
            if op_raw and isinstance(op_raw[0], (str,)):
                gp = []
                for gl in op_raw:
                    try:
                        gp.append(resolve_grid_point(gl, x_grids, y_grids))
                    except Exception:
                        pass
                loop_pts = _clean_loop(gp)
            else:
                loop_pts = _clean_loop(op_raw)
        if len(loop_pts) >= 3 and abs(_signed_area(loop_pts)) >= 1.0:
            # Revit Floor.Create expects inner void loops wound OPPOSITE (CW) to CCW outer loop
            if _signed_area(loop_pts) > 0:
                loop_pts.reverse()
            openings.append(loop_pts)

    return outer, openings


def _get_or_duplicate_sized_symbol(doc, base_sym, code_mark, kind, width_in=None, depth_in=None, thickness_in=None):
    """Duplicate a unique sized Revit FamilySymbol (e.g. C1-300x450, B1-230x450, F1-1500x1500x450)."""
    if base_sym is None or not HAS_REVIT:
        return base_sym
    try:
        mk = str(code_mark or kind.upper()).strip().upper()
        w_mm = int(round(float(width_in or 0.0) * 25.4))
        d_mm = int(round(float(depth_in or 0.0) * 25.4))
        t_mm = int(round(float(thickness_in or 0.0) * 25.4))
        if kind == "column" and w_mm > 0 and d_mm > 0:
            tgt = "{0}-{1}x{2}".format(mk, w_mm, d_mm)
        elif kind == "beam" and w_mm > 0 and d_mm > 0:
            tgt = "{0}-{1}x{2}".format(mk, w_mm, d_mm)
        elif kind == "footing" and w_mm > 0 and d_mm > 0 and t_mm > 0:
            tgt = "{0}-{1}x{2}x{3}".format(mk, w_mm, d_mm, t_mm)
        else:
            return base_sym

        fam = base_sym.Family
        if fam is not None:
            for sid in fam.GetFamilySymbolIds():
                cand = doc.GetElement(sid)
                if cand is not None and _get_name(cand).lower() == tgt.lower():
                    return cand

        dup = base_sym.Duplicate(tgt)
        w_ft = float(width_in) / 12.0 if width_in else 0.0
        d_ft = float(depth_in) / 12.0 if depth_in else 0.0
        t_ft = float(thickness_in) / 12.0 if thickness_in else 0.0

        def _set_first_param(el, names, val_ft):
            if val_ft <= 0.0:
                return
            for nm in names:
                p = el.LookupParameter(nm)
                if p is not None and not p.IsReadOnly:
                    try:
                        p.Set(val_ft)
                        return
                    except Exception:
                        pass

        if kind == "column":
            _set_first_param(dup, ("b", "Width", "Column Width", "Depth1"), w_ft)
            _set_first_param(dup, ("h", "Depth", "Column Depth", "Length"), d_ft)
        elif kind == "beam":
            _set_first_param(dup, ("b", "Width", "Beam Width"), w_ft)
            _set_first_param(dup, ("h", "Depth", "Height", "Beam Depth"), d_ft)
        elif kind == "footing":
            _set_first_param(dup, ("Width", "b", "Footing Width"), w_ft)
            _set_first_param(dup, ("Length", "l", "Depth", "Footing Length"), d_ft)
            _set_first_param(dup, ("Foundation Thickness", "Thickness", "h", "Height"), t_ft)
        return dup
    except Exception:
        return base_sym


def slice_wall_segment_around_columns(
    sx, sy, ex, ey, col_boxes, tol_perp_ft=0.65, clearance_ft=0.02, min_seg_ft=0.25
):
    """Pure Revit-free ACI 318 / BIMForum LOD 300 infill-wall slicer.

    Slices ANY wall line (sx, sy) -> (ex, ey) — horizontal, vertical, or 45-deg diagonal —
    cleanly around every column face along its path so NO wall ever runs end-to-end through
    or hides a structural column face.

    `col_boxes`: iterable of (cx, cy, half_w_ft, half_d_ft).
    Returns list of dicts:
      [{"x0": float, "y0": float, "x1": float, "y1": float,
        "touch_start": bool, "touch_end": bool}, ...]
    """
    length = math.hypot(float(ex) - float(sx), float(ey) - float(sy))
    if length < min_seg_ft:
        return []
    ux = (float(ex) - float(sx)) / length
    uy = (float(ey) - float(sy)) / length

    cuts = []
    for cb in (col_boxes or []):
        cx, cy, hw, hd = float(cb[0]), float(cb[1]), max(0.2, float(cb[2])), max(0.2, float(cb[3]))
        dx = cx - float(sx)
        dy = cy - float(sy)
        # Signed distance along wall & perpendicular distance from centerline
        t_proj = dx * ux + dy * uy
        perp = abs(dx * (-uy) + dy * ux)
        proj_half = abs(ux) * hw + abs(uy) * hd
        if perp > (max(hw, hd) + float(tol_perp_ft)):
            continue
        t0 = t_proj - proj_half - float(clearance_ft)
        t1 = t_proj + proj_half + float(clearance_ft)
        if t1 <= 0.0 or t0 >= length:
            continue
        cuts.append((max(0.0, t0), min(length, t1)))

    if not cuts:
        return [{"x0": float(sx), "y0": float(sy), "x1": float(ex), "y1": float(ey), "touch_start": False, "touch_end": False}]

    # Merge overlapping cut intervals
    cuts.sort(key=lambda c: c[0])
    merged = [list(cuts[0])]
    for c0, c1 in cuts[1:]:
        if c0 <= merged[-1][1] + 0.05:
            merged[-1][1] = max(merged[-1][1], c1)
        else:
            merged.append([c0, c1])

    # Keep complement infill spans strictly between column faces!
    segs = []
    cur = 0.0
    touch_prev = False
    for c0, c1 in merged:
        if (c0 - cur) >= min_seg_ft:
            segs.append({
                "x0": float(sx) + ux * cur,
                "y0": float(sy) + uy * cur,
                "x1": float(sx) + ux * c0,
                "y1": float(sy) + uy * c0,
                "touch_start": touch_prev,
                "touch_end": True,
            })
        cur = max(cur, c1)
        touch_prev = True
    if (length - cur) >= min_seg_ft:
        segs.append({
            "x0": float(sx) + ux * cur,
            "y0": float(sy) + uy * cur,
            "x1": float(ex),
            "y1": float(ey),
            "touch_start": touch_prev,
            "touch_end": False,
        })
    return segs


def build_walls_on_grids(
    doc, wall_specs, x_grids, y_grids, beam_depth_ft=1.0,
    opening_specs=None, library_dir=None,
    w1_type_name=None, w2_type_name=None, door_choice=None, window_choice=None,
    slab_thk_ft=0.5,
    base_offset_ft=0.0,
    top_offset_ft=0.0,
    level_cols=None,
    level_beams=None,
    stop_at_beam_soffit=True,
):
    """Create Basic Concrete W1 (Core Face: Exterior) & W2 (Core Face: Interior) infill walls.

    Permanent BIMForum LOD 300 / ACI 318 Rules:
      1. EVERY wall is sliced cleanly from column face to column face (`slice_wall_segment_around_columns`)
         with `DisallowWallJoinAtEnd` ONLY at column-touching ends — zero walls piercing column faces!
      2. Wall top stops strictly flush UNDERNEATH the beam soffit (`-(slab_thk_ft + beam_depth_ft)`)
         on every normal story (`story_h > drop + 1.0 ft`). On short plinth stories (e.g. +0 -> +350 mm),
         offset safely stays `0.0` so Revit NEVER throws 'The top of the Wall is lower than the base'.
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

    # Pre-index column footprints (cx, cy, half_w_ft, half_d_ft) per base level for column-face wall slicing!
    col_boxes_by_lv = {}
    for csp in (level_cols or []):
        try:
            cx_c, cy_c = resolve_grid_point(csp["grid"], x_grids, y_grids)
            clv = _resolve_level(levels, levels_norm, levels_sorted, csp.get("base_level"))
            if clv is None:
                continue
            hw_c = max(0.25, float(csp.get("width_in") or 12.0) / 24.0)
            hd_c = max(0.25, float(csp.get("depth_in") or 12.0) / 24.0)
            col_boxes_by_lv.setdefault(clv.Id.IntegerValue, []).append((cx_c, cy_c, hw_c, hd_c))
        except Exception:
            continue
    # Also scan live Structural Columns already placed in doc so callers without level_cols still slice cleanly!
    if not col_boxes_by_lv:
        for cel in FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralColumns).WhereElementIsNotElementType():
            try:
                bb = cel.get_BoundingBox(None)
                if bb is None:
                    continue
                cx_c = (bb.Min.X + bb.Max.X) * 0.5
                cy_c = (bb.Min.Y + bb.Max.Y) * 0.5
                hw_c = max(0.25, (bb.Max.X - bb.Min.X) * 0.5)
                hd_c = max(0.25, (bb.Max.Y - bb.Min.Y) * 0.5)
                lv_id_c = cel.LevelId.IntegerValue if cel.LevelId is not None else -1
                if lv_id_c != -1:
                    col_boxes_by_lv.setdefault(lv_id_c, []).append((cx_c, cy_c, hw_c, hd_c))
            except Exception:
                continue

    # Pre-index max beam depth per upper level so wall tops stop strictly flush under beam soffit!
    max_beam_depth_by_lv = {}
    for bsp in (level_beams or []):
        try:
            blv = _resolve_level(levels, levels_norm, levels_sorted, bsp.get("level"))
            if blv is None:
                continue
            bd_ft = max(0.0, float(bsp.get("depth_in") or 12.0) / 12.0)
            cur_mx = max_beam_depth_by_lv.get(blv.Id.IntegerValue, 0.0)
            if bd_ft > cur_mx:
                max_beam_depth_by_lv[blv.Id.IntegerValue] = bd_ft
        except Exception:
            continue

    wall_type_cache = {}
    wall_by_bf_id = {}
    placed_wall_segs = []
    created = []
    openings_created = []
    errors = []

    # Build W1 exterior walls BEFORE W2 interior walls so overlapping collinear W2 stubs are cleanly absorbed
    ordered_walls = sorted(list(wall_specs or []), key=lambda item: (0 if str(item.get("code") or "W1").strip().upper() == "W1" else 1))

    for sp in ordered_walls:
        try:
            code = str(sp.get("code") or "W1").strip().upper()
            thk_in = float(sp.get("thickness_in") or (10.0 if code == "W1" else 6.0))
            sx, sy, ex, ey = resolve_wall_endpoints(sp, x_grids, y_grids)
            length = math.hypot(ex - sx, ey - sy)
            if length < 0.25:
                errors.append("Skipped zero-length wall: {0}".format(sp.get("bf_id")))
                continue
            base_lv = _resolve_level(levels, levels_norm, levels_sorted, sp.get("base_level"))
            top_lv = _resolve_level(levels, levels_norm, levels_sorted, sp.get("top_level"))
            if base_lv is None:
                errors.append("Missing base level '{0}' for wall {1}".format(sp.get("base_level"), sp.get("bf_id")))
                continue
            if top_lv is None or top_lv.Elevation <= base_lv.Elevation + 0.05:
                higher = [l for l in levels_sorted if l.Elevation > base_lv.Elevation + 0.25]
                if higher:
                    top_lv = higher[0]

            # Overlap/collinear dedup guard: prevent Revit OverlapFailures.WallsOverlap warning!
            is_h = abs(ex - sx) >= abs(ey - sy)
            c_min = min(sx, ex) if is_h else min(sy, ey)
            c_max = max(sx, ex) if is_h else max(sy, ey)
            c_perp = ((sy + ey) * 0.5) if is_h else ((sx + ex) * 0.5)
            covered_by = None
            for lv_id, p_min, p_max, p_perp, p_ish, p_info in placed_wall_segs:
                if lv_id == base_lv.Id.IntegerValue and p_ish == is_h and abs(c_perp - p_perp) < 0.5:
                    ov = min(c_max, p_max) - max(c_min, p_min)
                    if ov > 0.5 and ov >= (c_max - c_min) * 0.5:
                        covered_by = p_info
                        break
            if covered_by is not None:
                # Re-map bf_id to the covering W1 wall so hosted doors/windows still cut cleanly
                bf_id_dup = str(sp.get("bf_id") or "")
                if bf_id_dup:
                    wall_by_bf_id[bf_id_dup] = covered_by
                continue

            is_topmost_lv = bool(levels_sorted) and (base_lv.Id.IntegerValue == levels_sorted[-1].Id.IntegerValue)
            req_base_off = float(sp.get("base_offset_ft") if sp.get("base_offset_ft") is not None else (base_offset_ft or 0.0))
            req_top_off = float(sp.get("top_offset_ft") if sp.get("top_offset_ft") is not None else (top_offset_ft or 0.0))
            # Smart Beam-Soffit Stop: drop wall top strictly beneath beam soffit when story is tall enough,
            # while keeping 0.0 offset safely on short plinth stories (zero 'top < base' errors!).
            if stop_at_beam_soffit and top_lv is not None and top_lv.Elevation > base_lv.Elevation + 0.25 and abs(req_top_off) < 1e-6:
                eff_beam_d = max_beam_depth_by_lv.get(top_lv.Id.IntegerValue, float(beam_depth_ft or 0.0))
                soffit_drop = float(slab_thk_ft or 0.0) + eff_beam_d
                story_h = float(top_lv.Elevation) - float(base_lv.Elevation)
                if soffit_drop > 0.05 and story_h > (soffit_drop + 1.0):
                    req_top_off = -round(soffit_drop, 4)
            if is_topmost_lv and (top_lv is None or top_lv.Elevation <= base_lv.Elevation + 0.25):
                # Topmost roof level: W1 perimeter becomes 1.20 m (3.94 ft) parapet; skip interior W2 partitions!
                if code != "W1":
                    continue
                span = compute_safe_wall_level_span(base_lv.Elevation, None, 0.0, 0.0, default_height_ft=3.937)
            else:
                span = compute_safe_wall_level_span(
                    base_lv.Elevation,
                    top_lv.Elevation if top_lv is not None else None,
                    requested_base_off_ft=req_base_off,
                    requested_top_off_ft=req_top_off,
                    default_height_ft=9.186,
                )
            if span["clamped"]:
                errors.append("Clamped wall {0} offsets to 0.0 (level-to-level) to prevent top < base error.".format(sp.get("bf_id")))
            height_ft = span["height_ft"]

            w_pref = str(sp.get("type_name") or "").strip() or (w1_type_name if code == "W1" else w2_type_name) or ""
            wt_key = "{0}:{1:g}:{2}".format(code, thk_in, w_pref)
            if wt_key not in wall_type_cache:
                wall_type_cache[wt_key] = _get_or_create_concrete_wall_type(
                    doc, code, thk_in, preferred_type_name=w_pref)
            wt = wall_type_cache[wt_key]

            # Slice this wall cleanly around EVERY column on base_lv (column-face to column-face — ZERO piercing!)
            infill_segs = slice_wall_segment_around_columns(
                sx, sy, ex, ey,
                col_boxes_by_lv.get(base_lv.Id.IntegerValue) or [],
                tol_perp_ft=0.65, clearance_ft=0.02, min_seg_ft=0.25,
            )
            if not infill_segs:
                continue

            from Autodesk.Revit.DB import WallUtils as _WallUtils
            loc_key = resolve_wall_location_line(code, sp.get("location_line"))
            bf_id = str(sp.get("bf_id") or "")
            primary_w_info = None
            for seg_i, sg_d in enumerate(infill_segs):
                seg_len = math.hypot(sg_d["x1"] - sg_d["x0"], sg_d["y1"] - sg_d["y0"])
                if seg_len < 0.25:
                    continue
                line = Line.CreateBound(
                    XYZ(sg_d["x0"], sg_d["y0"], base_lv.Elevation),
                    XYZ(sg_d["x1"], sg_d["y1"], base_lv.Elevation),
                )
                wall = Wall.Create(doc, line, wt.Id, base_lv.Id, height_ft, span["base_offset_ft"], False, code == "W1")

                # W1 exterior -> Core Face: Exterior | W2 interior -> Core Face: Interior
                p_loc = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)
                if p_loc is not None and not p_loc.IsReadOnly:
                    val = int(WallLocationLine.CoreExterior) if loc_key == "CoreExterior" else int(WallLocationLine.CoreInterior)
                    p_loc.Set(val)

                # Strict Revit write order: Base Offset -> Top Constraint -> Top Offset (flush under beam soffit!)
                p_boff = wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)
                if p_boff is not None and not p_boff.IsReadOnly:
                    p_boff.Set(float(span["base_offset_ft"]))
                if span["attach_top"] and top_lv is not None:
                    p_top = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)
                    p_off = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)
                    if p_top is not None and not p_top.IsReadOnly:
                        p_top.Set(top_lv.Id)
                    if p_off is not None and not p_off.IsReadOnly:
                        p_off.Set(float(span["top_offset_ft"]))

                # DisallowWallJoinAtEnd ONLY at column-touching ends so Revit never extends wall back into column!
                try:
                    if sg_d["touch_start"]:
                        _WallUtils.DisallowWallJoinAtEnd(wall, 0)
                    if sg_d["touch_end"]:
                        _WallUtils.DisallowWallJoinAtEnd(wall, 1)
                except Exception:
                    pass

                seg_bf = bf_id if len(infill_segs) == 1 else "{0}-s{1}".format(bf_id, seg_i + 1)
                w_info = (wall, base_lv, (sg_d["x0"], sg_d["y0"]), (sg_d["x1"], sg_d["y1"]), seg_len)
                if primary_w_info is None:
                    primary_w_info = w_info
                wall_by_bf_id[seg_bf] = w_info
                created.append({
                    "bf_id": seg_bf,
                    "code": code,
                    "wall_type": _get_name(wt),
                    "element_id": wall.Id.IntegerValue,
                    "location_line": loc_key,
                    "length_ft": round(seg_len, 3),
                    "top_offset_ft": round(float(span["top_offset_ft"]), 4),
                })
            if primary_w_info is not None:
                wall_by_bf_id[bf_id] = primary_w_info
                placed_wall_segs.append((base_lv.Id.IntegerValue, c_min, c_max, c_perp, is_h, primary_w_info))
        except Exception as ex:
            errors.append("Wall {0} failed: {1}".format(sp.get("bf_id"), ex))

    # Place hosted Door & Window openings (real wall cutouts!) — supports per-row family selection
    # Permanent QC Guard: prevents InfillFailures.InsertOverlapsOrOut & interior doors on upper exterior W1 walls
    if opening_specs:
        op_sym_cache = {}
        placed_inserts_by_wall = {}
        for op in opening_specs:
            try:
                h_id = str(op.get("host_wall_bf_id") or "")
                host_info = wall_by_bf_id.get(h_id)
                if host_info is None:
                    continue
                wall, base_lv, (sx, sy), (ex, ey), wlen = host_info
                code = str(op.get("code") or "WIN1").upper()
                is_door = code.startswith("D") or code.startswith("MD") or code.startswith("BAL")
                is_main_or_bal = code.startswith("MD") or code.startswith("BAL")
                host_type_nm = _get_name(wall.WallType).upper() if hasattr(wall, "WallType") else ""
                is_ext_w1 = ("W1" in host_type_nm) or ("EXTERIOR" in host_type_nm)
                # QC Rule 1: Every door/window MUST be hosted on a Wall (never a Column), and NO exterior doors
                # above ground floor UNLESS explicitly BAL*/MD* OR a balcony slab overhangs past that exterior wall!
                if not isinstance(wall, Wall):
                    errors.append("QC skipped opening {0}: host is not a Wall".format(op.get("bf_id")))
                    continue
                has_balcony_slab = bool(op.get("has_balcony", False))
                if is_door and (not is_main_or_bal) and (not has_balcony_slab) and is_ext_w1 and float(base_lv.Elevation) > 0.5:
                    errors.append("QC skipped exterior door {0} on upper-floor W1 wall {1} (no balcony slab overhang)".format(
                        op.get("bf_id"), h_id))
                    continue

                op_width_ft = max(2.0, float(op.get("width_in") or 36.0) / 12.0)
                hw = op_width_ft * 0.5
                min_off = 0.90 + hw
                max_off = wlen - 0.90 - hw
                if max_off < min_off:
                    errors.append("QC skipped opening {0}: wall {1} ({2:.2f} ft) too short for jamb clearance".format(
                        op.get("bf_id"), h_id, wlen))
                    continue
                off_ft = float(op.get("offset_ft") or (wlen * 0.5))
                off_ft = max(min_off, min(max_off, off_ft))

                # QC Rule 2: Prevent overlapping inserts (>= 0.50 ft clear gap between any two inserts on same wall)
                w_key = wall.Id.IntegerValue
                existing = placed_inserts_by_wall.setdefault(w_key, [])
                def _overlaps(cand_off):
                    for ex_off, ex_hw in existing:
                        if abs(cand_off - ex_off) < (hw + ex_hw + 0.50):
                            return True
                    return False
                if _overlaps(off_ft):
                    # Try shifting along the wall center/free space before skipping
                    placed_ok = False
                    for frac in (0.5, 0.25, 0.75, 0.35, 0.65):
                        cand = max(min_off, min(max_off, wlen * frac))
                        if not _overlaps(cand):
                            off_ft = cand
                            placed_ok = True
                            break
                    if not placed_ok:
                        errors.append("QC skipped overlapping opening {0} on wall {1}".format(op.get("bf_id"), h_id))
                        continue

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
                t = off_ft / max(wlen, 0.1)
                ox = sx + (ex - sx) * t
                oy = sy + (ey - sy) * t
                sill_ft = 0.0 if is_door else (float(op.get("sill_in") or 36.0) / 12.0)
                pt = XYZ(ox, oy, base_lv.Elevation + sill_ft)
                inst = doc.Create.NewFamilyInstance(pt, sym, wall, base_lv, StructuralType.NonStructural)
                existing.append((off_ft, hw))
                openings_created.append({"bf_id": op.get("bf_id"), "code": code, "element_id": inst.Id.IntegerValue})
            except Exception as ex_o:
                errors.append("Opening {0} failed: {1}".format(op.get("bf_id"), ex_o))

    return {"created": created, "openings_created": openings_created, "errors": errors}


def _collect_levels(doc):
    levels = {}
    levels_norm = {}
    levels_sorted = []
    for lv in FilteredElementCollector(doc).OfClass(Level):
        nm_l = _get_name(lv).lower()
        levels[nm_l] = lv
        levels_norm[_normalize_level_name(nm_l)] = lv
        levels_sorted.append(lv)
    levels_sorted.sort(key=lambda l: float(l.Elevation))
    return levels, levels_norm, levels_sorted


def _get_or_load_struct_symbol(doc, bic, preferred_name=None, library_dir=None, sub_dir="", fallback_rels=None):
    """Find a loaded FamilySymbol for Structural Columns/Beams/Footings or load official .rfa from library_dir."""
    import os
    pref = str(preferred_name or "").strip()
    syms = list(FilteredElementCollector(doc).OfCategory(bic).OfClass(FamilySymbol))
    if pref and not pref.lower().startswith("auto"):
        pref_low = pref.lower()
        for sym in syms:
            try:
                fn = _get_name(sym.Family).lower()
                tn = _get_name(sym).lower()
                if pref_low in (fn, tn, fn + " : " + tn) or os.path.splitext(pref_low)[0] == fn:
                    return sym
            except Exception:
                pass
        if library_dir and pref_low.endswith(".rfa") and sub_dir:
            root_dir = os.path.join(str(library_dir), sub_dir)
            if os.path.isdir(root_dir):
                for root, _, files in os.walk(root_dir):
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
    # Prefer Concrete family if already loaded
    for sym in syms:
        try:
            if "concrete" in _get_name(sym.Family).lower() or "concrete" in _get_name(sym).lower():
                return sym
        except Exception:
            pass
    if syms:
        return syms[0]
    if library_dir and fallback_rels:
        for rel in fallback_rels:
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


def resolve_unit_library_dir(env_lib_dir="", unit_label="ft", libraries_root=""):
    """Pick the unit-matched official Revit library folder:
    - Metric ('mm', 'cm', 'm') -> <Libraries>\\English\\US
    - Imperial ('ft', 'ft-in', 'in') -> <Libraries>\\English-Imperial\\US
    Falls back cleanly to env_lib_dir when present. Zero hardcoded personal paths.
    """
    import os
    u = str(unit_label or "ft").strip().lower()
    is_metric = u in ("mm", "cm", "m", "metric", "metric-mm")
    target_sub = os.path.join("English", "US") if is_metric else os.path.join("English-Imperial", "US")

    roots = []
    if libraries_root and os.path.isdir(str(libraries_root)):
        roots.append(str(libraries_root))
    if env_lib_dir:
        p = str(env_lib_dir).rstrip("\\/")
        # If REVIT_LIBRARY_DIR points inside ...\Libraries\English[-Imperial]\US, derive its sibling root
        parent2 = os.path.dirname(os.path.dirname(p))
        if parent2 and os.path.isdir(os.path.join(parent2, target_sub)):
            roots.append(parent2)
        if os.path.isdir(os.path.join(p, target_sub)):
            roots.append(p)
    # Probe standard drive letters for '<drive>:\revit contents\Libraries'
    for drv in ("C:\\", "D:\\", "E:\\", "F:\\"):
        cand = os.path.join(drv, "revit contents", "Libraries")
        if os.path.isdir(cand) and cand not in roots:
            roots.append(cand)

    for rt in roots:
        sub_p = os.path.join(rt, target_sub)
        if os.path.isdir(sub_p):
            return sub_p
    if env_lib_dir and os.path.isdir(str(env_lib_dir)):
        return str(env_lib_dir)
    return ""


def build_columns_on_grids(doc, col_specs, x_grids, y_grids, library_dir=None, extend_below_pct=0.15, slab_thk_ft=0.5, beam_depth_ft=1.0):
    """Place uniform structural Columns (C1) on grid intersections; dedup >= 2.8 ft.

    Permanent Rule (Column End = Footing Start):
    Lowest/ground-level columns automatically extend downward by `extend_below_pct` (default 15%)
    of their story height in the negative Z direction. Their exact bottom center coordinate is
    returned in `col_bottom_z_map` so rectangular F1 footings snap flush top-center underground.
    """
    if not HAS_REVIT:
        raise RuntimeError("Revit API unavailable outside Revit.")
    levels, levels_norm, levels_sorted = _collect_levels(doc)
    created = []
    errors = []
    placed_xy_by_lv = {}
    col_bottom_z_map = {}
    sym_cache = {}
    import os
    fb_cols = [
        os.path.join("Structural Columns", "Concrete", "M_Concrete-Square-Column.rfa"),
        os.path.join("Structural Columns", "Concrete", "M_Concrete-Rectangular-Column.rfa"),
        os.path.join("Structural Columns", "Concrete", "Concrete-Square-Column.rfa"),
        os.path.join("Structural Columns", "Concrete", "Concrete-Rectangular-Column.rfa"),
    ]
    for sp in (col_specs or []):
        try:
            cx, cy = resolve_grid_point(sp["grid"], x_grids, y_grids)
            base_lv = _resolve_level(levels, levels_norm, levels_sorted, sp.get("base_level"))
            top_lv = _resolve_level(levels, levels_norm, levels_sorted, sp.get("top_level"))
            if base_lv is None:
                errors.append("Missing base level '{0}' for column {1}".format(sp.get("base_level"), sp.get("bf_id")))
                continue
            if top_lv is None or top_lv.Elevation <= base_lv.Elevation:
                higher = [l for l in levels_sorted if l.Elevation > base_lv.Elevation + 0.5]
                top_lv = higher[0] if higher else base_lv

            # Deduplicate columns within 2.8 ft on the same level
            lv_key = base_lv.Id.IntegerValue
            seen_pts = placed_xy_by_lv.setdefault(lv_key, [])
            if any(math.hypot(cx - px, cy - py) < 2.8 for px, py in seen_pts):
                continue

            pick = str(sp.get("family_choice") or "Auto (Columns)").strip()
            mk_c = str(sp.get("code") or "C1").strip().upper()
            cw_in = float(sp.get("width_in") or 0.0)
            cd_in = float(sp.get("depth_in") or 0.0)
            ckey = "{0}|{1}|{2:g}x{3:g}".format(pick, mk_c, cw_in, cd_in)
            if ckey not in sym_cache:
                base_s = _get_or_load_struct_symbol(
                    doc, BuiltInCategory.OST_StructuralColumns, preferred_name=pick,
                    library_dir=library_dir, sub_dir="Structural Columns", fallback_rels=fb_cols)
                s = _get_or_duplicate_sized_symbol(doc, base_s, mk_c, "column", width_in=cw_in, depth_in=cd_in)
                if s is not None and not s.IsActive:
                    try:
                        s.Activate()
                    except Exception:
                        pass
                sym_cache[ckey] = s
            sym = sym_cache[ckey]
            if sym is None:
                errors.append("No Structural Column family available for {0}".format(sp.get("bf_id")))
                continue

            # Strictly the TRUE lowest level in the document (NEVER '<= 0.1', which breaks when basements exist below 0.0!)
            is_lowest = bool(levels_sorted) and (base_lv.Id.IntegerValue == levels_sorted[0].Id.IntegerValue)
            story_h = (float(top_lv.Elevation) - float(base_lv.Elevation)) if (top_lv is not None and top_lv.Elevation > base_lv.Elevation) else 10.0
            base_off_ft = -round(max(1.0, story_h * float(extend_below_pct or 0.15)), 4) if is_lowest else 0.0
            # BIMForum LOD 300 Exact Z-Stack (zero joint void, zero overlap!):
            # Column runs monolithically through the beam-column joint up to the SLAB SOFFIT (top_lv - slab_thk),
            # while beams frame flush into column side faces ([top_lv - slab_thk - beam_depth, top_lv - slab_thk]).
            top_drop_ft = -float(slab_thk_ft or 0.5)

            pt = XYZ(cx, cy, base_lv.Elevation)
            inst = doc.Create.NewFamilyInstance(pt, sym, base_lv, StructuralType.Column)
            if top_lv is not None and top_lv.Elevation > base_lv.Elevation:
                p_top = inst.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)
                p_off = inst.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM)
                if p_top is not None and not p_top.IsReadOnly:
                    p_top.Set(top_lv.Id)
                if p_off is not None and not p_off.IsReadOnly:
                    safe_top_off = top_drop_ft if (story_h > abs(top_drop_ft) + 0.5) else 0.0
                    p_off.Set(safe_top_off)
            p_boff = inst.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM)
            if p_boff is not None and not p_boff.IsReadOnly:
                p_boff.Set(base_off_ft)
            seen_pts.append((cx, cy))
            if is_lowest:
                gk = str(sp["grid"]).strip().upper()
                col_bottom_z_map[gk] = round(float(base_lv.Elevation) + base_off_ft, 4)
            created.append({
                "bf_id": str(sp.get("bf_id") or ""),
                "element_id": inst.Id.IntegerValue,
                "base_offset_ft": base_off_ft,
                "bottom_z_ft": round(float(base_lv.Elevation) + base_off_ft, 4),
            })
        except Exception as ex:
            errors.append("Column {0} failed: {1}".format(sp.get("bf_id"), ex))
    return {"created": created, "col_bottom_z_map": col_bottom_z_map, "errors": errors}


def build_beams_on_grids(doc, beam_specs, x_grids, y_grids, library_dir=None, col_half_w_ft=0.5, slab_thk_ft=0.5):
    """Place structural Beams (B1) column-face to column-face, flush underneath the floor slab soffit.

    - Trims each beam endpoint inward by `col_half_w_ft` so beams never pierce through columns.
    - Sets start/end elevation offsets to `-slab_thk_ft` so beam tops sit cleanly under the slab (zero clash).
    - Drops redundant parallel slivers closer than 2.0 ft.
    """
    if not HAS_REVIT:
        raise RuntimeError("Revit API unavailable outside Revit.")
    levels, levels_norm, levels_sorted = _collect_levels(doc)
    created = []
    errors = []
    seen_segs = []
    sym_cache = {}
    import os
    fb_beams = [
        os.path.join("Structural Framing", "Concrete", "M_Concrete-Rectangular Beam.rfa"),
        os.path.join("Structural Framing", "Concrete", "Concrete-Rectangular Beam.rfa"),
    ]
    for sp in (beam_specs or []):
        try:
            sx, sy = resolve_grid_point(sp["start_grid"], x_grids, y_grids)
            ex, ey = resolve_grid_point(sp["end_grid"], x_grids, y_grids)
            raw_len = math.hypot(ex - sx, ey - sy)
            if raw_len < 1.0:
                continue
            # Trim inward by column half-width so beam runs column-face to column-face
            trim = min(float(col_half_w_ft or 0.5), raw_len * 0.25)
            ux, uy = (ex - sx) / raw_len, (ey - sy) / raw_len
            sx_t, sy_t = sx + ux * trim, sy + uy * trim
            ex_t, ey_t = ex - ux * trim, ey - uy * trim
            length = math.hypot(ex_t - sx_t, ey_t - sy_t)
            if length < 0.5:
                continue
            lv = _resolve_level(levels, levels_norm, levels_sorted, sp.get("level"))
            if lv is None:
                errors.append("Missing level '{0}' for beam {1}".format(sp.get("level"), sp.get("bf_id")))
                continue
            # Drop redundant parallel sliver beams closer than 2.0 ft on the same level
            mx, my = (sx_t + ex_t) * 0.5, (sy_t + ey_t) * 0.5
            is_h = abs(ex_t - sx_t) >= abs(ey_t - sy_t)
            dup = False
            for slv_id, smx, smy, s_ish in seen_segs:
                if slv_id == lv.Id.IntegerValue and s_ish == is_h:
                    if (is_h and abs(my - smy) < 2.0 and abs(mx - smx) < length * 0.5) or (
                        (not is_h) and abs(mx - smx) < 2.0 and abs(my - smy) < length * 0.5
                    ):
                        dup = True
                        break
            if dup:
                continue

            pick = str(sp.get("family_choice") or "Auto (Beams)").strip()
            mk_b = str(sp.get("code") or "B1").strip().upper()
            bw_in = float(sp.get("width_in") or 0.0)
            bd_in = float(sp.get("depth_in") or 0.0)
            bkey = "{0}|{1}|{2:g}x{3:g}".format(pick, mk_b, bw_in, bd_in)
            if bkey not in sym_cache:
                base_s = _get_or_load_struct_symbol(
                    doc, BuiltInCategory.OST_StructuralFraming, preferred_name=pick,
                    library_dir=library_dir, sub_dir="Structural Framing", fallback_rels=fb_beams)
                s = _get_or_duplicate_sized_symbol(doc, base_s, mk_b, "beam", width_in=bw_in, depth_in=bd_in)
                if s is not None and not s.IsActive:
                    try:
                        s.Activate()
                    except Exception:
                        pass
                sym_cache[bkey] = s
            sym = sym_cache[bkey]
            if sym is None:
                errors.append("No Structural Framing family available for {0}".format(sp.get("bf_id")))
                continue

            z_off = -abs(float(slab_thk_ft or 0.5))
            line = Line.CreateBound(XYZ(sx_t, sy_t, lv.Elevation), XYZ(ex_t, ey_t, lv.Elevation))
            inst = doc.Create.NewFamilyInstance(line, sym, lv, StructuralType.Beam)
            for bip in (BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION, BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION):
                p = inst.get_Parameter(bip)
                if p is not None and not p.IsReadOnly:
                    p.Set(z_off)
            seen_segs.append((lv.Id.IntegerValue, mx, my, is_h))
            created.append({"bf_id": str(sp.get("bf_id") or ""), "element_id": inst.Id.IntegerValue})
        except Exception as ex:
            errors.append("Beam {0} failed: {1}".format(sp.get("bf_id"), ex))
    return {"created": created, "errors": errors}


def build_slabs_on_levels(doc, slab_specs, x_grids, y_grids, level_walls=None, level_cols=None):
    """Create true polygonal structural Floor Slabs (S1/S2) with optional void cutouts (stairs/lifts/shafts).

    Respects `boundary_points_ft`, `boundary_grids`, derived occupied wall/column hull, and `openings`
    instead of forcing a blind full-grid rectangle. Duplicates concrete FloorType to match exact thickness_in.
    """
    if not HAS_REVIT:
        raise RuntimeError("Revit API unavailable outside Revit.")
    from Autodesk.Revit.DB import CurveLoop, Floor, FloorType
    from System.Collections.Generic import List as _NetList
    levels, levels_norm, levels_sorted = _collect_levels(doc)
    ftypes = list(FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Floors).OfClass(FloorType))
    if not ftypes:
        ftypes = list(FilteredElementCollector(doc).OfClass(FloorType))
    if not ftypes:
        return {"created": [], "errors": ["No FloorType available in active Revit document."]}
    base_ft = next((ft for ft in ftypes if "concrete" in _get_name(ft).lower()), None)
    if base_ft is None:
        base_ft = next((ft for ft in ftypes if "standard" not in _get_name(ft).lower()), ftypes[0])
    ftype_cache = {}
    walls_by_lv = {}
    for w in (level_walls or []):
        lk = _normalize_level_name(w.get("base_level") or "")
        walls_by_lv.setdefault(lk, []).append(w)
    cols_by_lv = {}
    for c in (level_cols or []):
        lk = _normalize_level_name(c.get("base_level") or "")
        cols_by_lv.setdefault(lk, []).append(c)

    created = []
    errors = []
    for sp in (slab_specs or []):
        try:
            lv = _resolve_level(levels, levels_norm, levels_sorted, sp.get("level"))
            if lv is None:
                errors.append("Missing level '{0}' for slab {1}".format(sp.get("level"), sp.get("bf_id")))
                continue
            # Do NOT create an unwanted floor slab at the footing/ground bottom (0.0 ft) when F.F.L exists above!
            has_ffl_above = any(("f.f.l" in _get_name(l).lower() or "ffl" in _get_name(l).lower()) and l.Elevation > lv.Elevation + 0.5 for l in levels_sorted)
            if float(lv.Elevation) <= 0.1 and has_ffl_above:
                continue

            lv_norm = _normalize_level_name(_get_name(lv))
            outer_pts, opening_loops = compute_slab_polygon_ft(
                sp, x_grids, y_grids,
                level_walls=walls_by_lv.get(lv_norm),
                level_cols=cols_by_lv.get(lv_norm),
            )
            if len(outer_pts) < 3:
                errors.append("Skipped slab {0}: fewer than 3 valid boundary vertices.".format(sp.get("bf_id")))
                continue

            # Pick user-selected FloorType OR duplicate concrete FloorType sized to exact thickness_mm!
            pick = str(sp.get("family_choice") or "").strip()
            thk_in = float(sp.get("thickness_in") or 6.0)
            mk_s = str(sp.get("code") or "S1").strip().upper()
            chosen_ft = None
            if pick and not pick.lower().startswith("auto"):
                chosen_ft = next((ft for ft in ftypes if _get_name(ft).lower() == pick.lower()), None)
            if chosen_ft is None:
                ft_key = "{0}-{1}mm".format(mk_s, int(round(thk_in * 25.4)))
                if ft_key in ftype_cache:
                    chosen_ft = ftype_cache[ft_key]
                else:
                    existing_ft = next((ft for ft in ftypes if _get_name(ft).lower() == ft_key.lower()), None)
                    if existing_ft is not None:
                        chosen_ft = existing_ft
                    else:
                        try:
                            dup = base_ft.Duplicate(ft_key)
                            cs = dup.GetCompoundStructure()
                            if cs is not None and cs.LayerCount > 0:
                                cs.SetLayerWidth(0, thk_in / 12.0)
                                dup.SetCompoundStructure(cs)
                            chosen_ft = dup
                        except Exception:
                            chosen_ft = base_ft
                    ftype_cache[ft_key] = chosen_ft

            z = lv.Elevation
            loops = _NetList[CurveLoop]()
            outer_loop = CurveLoop()
            n_o = len(outer_pts)
            for i in range(n_o):
                p0 = XYZ(outer_pts[i][0], outer_pts[i][1], z)
                p1 = XYZ(outer_pts[(i + 1) % n_o][0], outer_pts[(i + 1) % n_o][1], z)
                outer_loop.Append(Line.CreateBound(p0, p1))
            loops.Add(outer_loop)
            for hole in opening_loops:
                h_loop = CurveLoop()
                n_h = len(hole)
                for i in range(n_h):
                    hp0 = XYZ(hole[i][0], hole[i][1], z)
                    hp1 = XYZ(hole[(i + 1) % n_h][0], hole[(i + 1) % n_h][1], z)
                    h_loop.Append(Line.CreateBound(hp0, hp1))
                loops.Add(h_loop)
            fl = Floor.Create(doc, loops, chosen_ft.Id, lv.Id)
            created.append({
                "bf_id": str(sp.get("bf_id") or ""),
                "element_id": fl.Id.IntegerValue,
                "vertices": len(outer_pts),
                "openings": len(opening_loops),
            })
        except Exception as ex:
            errors.append("Slab {0} failed: {1}".format(sp.get("bf_id"), ex))
    return {"created": created, "errors": errors}


def build_footings_on_grids(doc, footing_specs, x_grids, y_grids, library_dir=None, col_bottom_z_map=None, extend_below_pct=0.15):
    """Place 1:1 Rectangular Isolated Footings (F1) top-center flush at each ground column's extended bottom Z.

    Permanent Rule: column end (-15% default Z extension underground) == footing top-center start.
    """
    if not HAS_REVIT:
        raise RuntimeError("Revit API unavailable outside Revit.")
    levels, levels_norm, levels_sorted = _collect_levels(doc)
    created = []
    errors = []
    sym_cache = {}
    col_bottom_z_map = col_bottom_z_map or {}
    import os
    fb_ftgs = [
        os.path.join("Structural Foundations", "M_Footing-Rectangular.rfa"),
        os.path.join("Structural Foundations", "Footing-Rectangular.rfa"),
    ]
    for sp in (footing_specs or []):
        try:
            fx, fy = resolve_grid_point(sp["grid"], x_grids, y_grids)
            lv = _resolve_level(levels, levels_norm, levels_sorted, sp.get("level"))
            if lv is None:
                lv = levels_sorted[0] if levels_sorted else None
            if lv is None:
                continue
            # Hard structural rule: footings ONLY on the TRUE lowest level in the building (NEVER on Ground when Basements exist below 0.0!)
            is_lowest = bool(levels_sorted) and (lv.Id.IntegerValue == levels_sorted[0].Id.IntegerValue)
            if not is_lowest:
                continue
            pick = str(sp.get("family_choice") or "Auto (Foundations)").strip()
            mk_f = str(sp.get("code") or "F1").strip().upper()
            fw_in = float(sp.get("width_in") or 0.0)
            fd_in = float(sp.get("depth_in") or 0.0)
            ft_in = float(sp.get("thickness_in") or 0.0)
            fkey = "{0}|{1}|{2:g}x{3:g}x{4:g}".format(pick, mk_f, fw_in, fd_in, ft_in)
            if fkey not in sym_cache:
                pref = "" if pick.lower().startswith("auto") else pick
                base_s = _get_or_load_struct_symbol(
                    doc, BuiltInCategory.OST_StructuralFoundation, preferred_name=pref,
                    library_dir=library_dir, sub_dir="Structural Foundations", fallback_rels=fb_ftgs)
                if base_s is None and library_dir:
                    # Last-resort scan for ANY *Footing-Rectangular*.rfa (handles both M_ metric & imperial!)
                    sf_dir = os.path.join(str(library_dir), "Structural Foundations")
                    if os.path.isdir(sf_dir):
                        for root, _, files in os.walk(sf_dir):
                            for fn in files:
                                if "footing-rectangular" in fn.lower() and fn.lower().endswith(".rfa"):
                                    base_s = _get_or_load_struct_symbol(
                                        doc, BuiltInCategory.OST_StructuralFoundation, preferred_name=fn,
                                        library_dir=library_dir, sub_dir="Structural Foundations", fallback_rels=fb_ftgs)
                                    if base_s is not None:
                                        break
                            if base_s is not None:
                                break
                s = _get_or_duplicate_sized_symbol(doc, base_s, mk_f, "footing", width_in=fw_in, depth_in=fd_in, thickness_in=ft_in)
                if s is not None and not s.IsActive:
                    try:
                        s.Activate()
                    except Exception:
                        pass
                sym_cache[fkey] = s
            sym = sym_cache[fkey]
            if sym is None:
                errors.append("No Structural Foundation family available for {0}".format(sp.get("bf_id")))
                continue
            gk = str(sp["grid"]).strip().upper()
            if gk in col_bottom_z_map:
                ftg_top_z = float(col_bottom_z_map[gk])
            else:
                story_h = (float(levels_sorted[1].Elevation) - float(lv.Elevation)) if len(levels_sorted) >= 2 else 10.0
                ftg_top_z = float(lv.Elevation) - round(max(1.0, story_h * float(extend_below_pct or 0.15)), 4)
            pt = XYZ(fx, fy, ftg_top_z)
            inst = doc.Create.NewFamilyInstance(pt, sym, lv, StructuralType.Footing)
            off_val = ftg_top_z - float(lv.Elevation)
            for bip in (BuiltInParameter.INSTANCE_ELEVATION_PARAM, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM):
                p = inst.get_Parameter(bip)
                if p is not None and not p.IsReadOnly:
                    try:
                        p.Set(off_val)
                        break
                    except Exception:
                        pass
            created.append({
                "bf_id": str(sp.get("bf_id") or ""),
                "element_id": inst.Id.IntegerValue,
                "top_z_ft": round(ftg_top_z, 4),
            })
        except Exception as ex:
            errors.append("Footing {0} failed: {1}".format(sp.get("bf_id"), ex))
    return {"created": created, "errors": errors}


def load_library_tag_symbols(doc, library_dir):
    """Load official Structural & Architectural Tag .rfa families from the user's Revit Content Library.

    Matches unit library automatically (M_* tags for English\\US metric, non-M_* for English-Imperial\\US).
    Returns dict: {"loaded": [rel_paths], "errors": [str]}.
    """
    import os
    loaded = []
    errors = []
    if not HAS_REVIT or doc is None or not library_dir or not os.path.isdir(str(library_dir)):
        return {"loaded": loaded, "errors": errors}
    tag_specs = (
        (BuiltInCategory.OST_StructuralColumnTags, (
            os.path.join("Annotations", "Structural", "M_Structural Column Tag.rfa"),
            os.path.join("Annotations", "Structural", "Structural Column Tag.rfa"),
        )),
        (BuiltInCategory.OST_StructuralFramingTags, (
            os.path.join("Annotations", "Structural", "M_Structural Framing Tag.rfa"),
            os.path.join("Annotations", "Structural", "Structural Framing Tag.rfa"),
        )),
        (BuiltInCategory.OST_StructuralFoundationTags, (
            os.path.join("Annotations", "Structural", "M_Structural Foundation Tag.rfa"),
            os.path.join("Annotations", "Structural", "Structural Foundation Tag.rfa"),
        )),
        (BuiltInCategory.OST_WallTags, (
            os.path.join("Annotations", "Architectural", "M_Wall Tag.rfa"),
            os.path.join("Annotations", "Architectural", "Wall Tag.rfa"),
        )),
        (BuiltInCategory.OST_FloorTags, (
            os.path.join("Annotations", "Structural", "M_Slab Tag.rfa"),
            os.path.join("Annotations", "Structural", "Slab Tag.rfa"),
            os.path.join("Annotations", "Architectural", "M_Floor Tag.rfa"),
            os.path.join("Annotations", "Architectural", "Floor Tag.rfa"),
        )),
    )
    import clr
    for bic, rels in tag_specs:
        existing = list(FilteredElementCollector(doc).OfCategory(bic).OfClass(FamilySymbol))
        if existing:
            continue
        for rel in rels:
            full_p = os.path.join(str(library_dir), rel)
            if not os.path.isfile(full_p):
                continue
            try:
                fam_ref = clr.Reference[Family]()
                if doc.LoadFamily(full_p, fam_ref) and fam_ref.Value is not None:
                    for sid in fam_ref.Value.GetFamilySymbolIds():
                        sym = doc.GetElement(sid)
                        if sym is not None and not sym.IsActive:
                            try:
                                sym.Activate()
                            except Exception:
                                pass
                    loaded.append(rel)
                    break
            except Exception as ex:
                errors.append("{0}: {1}".format(rel, ex))
    return {"loaded": loaded, "errors": errors}


def auto_tag_elements_in_view(doc, view, elements, library_dir=None):
    """Automatically load official annotation tags from library_dir and place IndependentTags in view."""
    if not HAS_REVIT or view is None:
        return {"tagged": 0, "loaded_tags": [], "errors": []}
    # Ensure official tag families from D:\revit contents\Libraries\... are loaded first!
    tag_load = load_library_tag_symbols(doc, library_dir) if library_dir else {"loaded": [], "errors": []}
    # Unlocked 3D views cannot host IndependentTag annotations in Revit 2024
    try:
        from Autodesk.Revit.DB import View3D
        if isinstance(view, View3D) and not view.IsLocked:
            return {
                "tagged": 0,
                "loaded_tags": tag_load["loaded"],
                "errors": ["Active 3D view is unlocked — switch to a Floor Plan view (or lock 3D view) to place tags."] + tag_load["errors"],
            }
    except Exception:
        pass
    tagged = 0
    errors = list(tag_load["errors"])
    for el in (elements or []):
        try:
            if el is None:
                continue
            loc = el.Location
            pt = None
            if loc is not None:
                pt = loc.Point if hasattr(loc, "Point") else (loc.Curve.Evaluate(0.5, True) if hasattr(loc, "Curve") else None)
            if pt is None:
                bb = el.get_BoundingBox(view) or el.get_BoundingBox(None)
                if bb is not None:
                    pt = XYZ((bb.Min.X + bb.Max.X) * 0.5, (bb.Min.Y + bb.Max.Y) * 0.5, (bb.Min.Z + bb.Max.Z) * 0.5)
            if pt is None:
                continue
            IndependentTag.Create(
                doc, view.Id, Reference(el), True,
                TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, pt,
            )
            tagged += 1
        except Exception as ex:
            errors.append(str(ex))
    return {"tagged": tagged, "loaded_tags": tag_load["loaded"], "errors": errors}
