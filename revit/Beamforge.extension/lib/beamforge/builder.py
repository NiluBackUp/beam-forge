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
        FamilyPlacementType,
        FilteredElementCollector,
        Floor,
        FloorType,
        GeometryInstance,
        Grid,
        IFailuresPreprocessor,
        ImportColorMode,
        ImportInstance,
        ImportPlacement,
        IndependentTag,
        Level,
        Line,
        LinkElementId,
        LocationPoint,
        ModelCurveArray,
        Options,
        OverrideGraphicSettings,
        Plane,
        PolyLine,
        Reference,
        RoofType,
        SketchPlane,
        TagOrientation,
        Transaction,
        UV,
        ViewPlan,
        Wall,
        WallKind,
        WallLocationLine,
        WallType,
        WallUtils,
        XYZ,
    )
    from Autodesk.Revit.DB.Architecture import Room
    try:
        from Autodesk.Revit.DB.Architecture import Railing, RailingType
        HAS_RAILING_API = True
    except Exception:
        HAS_RAILING_API = False
    from Autodesk.Revit.DB.Structure import StructuralType
    # StairsEditScope lives in Autodesk.Revit.DB; StairsRun/Justification live in .Architecture!
    try:
        from Autodesk.Revit.DB import StairsEditScope
        from Autodesk.Revit.DB.Architecture import StairsRun, StairsRunJustification
        HAS_STAIRS_API = True
    except Exception:
        HAS_STAIRS_API = False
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
    "roofs": ("roof",),
    "railings": ("railing",),
    "ceilings": ("ceiling",),
    "rooms": ("room",),
    "furniture": ("furniture", "fixture"),
}


if HAS_REVIT:
    class _SuppressWarningsPreprocessor(IFailuresPreprocessor):
        def PreprocessFailures(self, failuresAccessor):
            has_error = False
            try:
                for f in list(failuresAccessor.GetFailureMessages()):
                    sev = f.GetSeverity()
                    if sev == FailureSeverity.Warning:
                        failuresAccessor.DeleteWarning(f)
                    elif sev == FailureSeverity.Error:
                        has_error = True
                        try:
                            failuresAccessor.ResolveFailure(f)
                        except Exception:
                            pass
                if has_error:
                    return FailureProcessingResult.ProceedWithRollBack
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


def ensure_level(doc, name, elevation_ft, prefer_existing_at_elev=True):
    elev = float(elevation_ft)
    target_name = family_loader.to_text(name)
    levels = list(FilteredElementCollector(doc).OfClass(Level))
    if prefer_existing_at_elev:
        for lvl in levels:
            if abs(lvl.Elevation - elev) < 1e-3:
                return lvl
    by_name = {}
    for lvl in levels:
        lname = _get_element_name(lvl)
        if lname:
            by_name[lname] = lvl
        if lname == target_name and abs(lvl.Elevation - elev) < 0.1:
            return lvl
    # Never reuse a same-named level at a DIFFERENT elevation (e.g. Level 2 @ 10ft vs roof @ 20ft!)
    unique_name = target_name
    if unique_name in by_name:
        unique_name = "{0} ({1:g} ft)".format(target_name, elev)
        n = 2
        while unique_name in by_name:
            unique_name = "{0} ({1})".format(target_name, n)
            n += 1
    lvl = Level.Create(doc, elev)
    _set_element_name(lvl, unique_name)
    return lvl


# ---------------------------------------------------------------------------
# Pure-Python Structural Geometry Rules (unit-tested outside Revit as well)
# ---------------------------------------------------------------------------

def _seg_pts(geom):
    s = geom.get("startFt") or {}
    e = geom.get("endFt") or {}
    return (float(s.get("x", 0.0)), float(s.get("y", 0.0))), (float(e.get("x", 0.0)), float(e.get("y", 0.0)))


def _build_rectilinear_envelope_polygon(segs, bridge_gap_ft=12.0, axis_tol_ft=0.95):
    """Build a closed orthogonal perimeter polygon from axis-aligned exterior walls even when
    wide doorway/window/stairwell gaps (> join_tol_ft) break strict endpoint-to-endpoint chaining."""
    h_runs = []
    v_runs = []
    for p1, p2 in segs:
        dx = abs(p2[0] - p1[0])
        dy = abs(p2[1] - p1[1])
        if dy <= dx:
            h_runs.append((0.5 * (p1[1] + p2[1]), min(p1[0], p2[0]), max(p1[0], p2[0])))
        else:
            v_runs.append((0.5 * (p1[0] + p2[0]), min(p1[1], p2[1]), max(p1[1], p2[1])))
    if not h_runs or not v_runs:
        return []

    def _cluster_coords(vals, tol):
        clusters = []
        for v in sorted(vals):
            if clusters and abs(v - clusters[-1][-1]) <= tol:
                clusters[-1].append(v)
            else:
                clusters.append([v])
        return [round(sum(c) / float(len(c)), 4) for c in clusters]

    def _snap(val, anchors):
        best = min(anchors, key=lambda a: abs(a - val))
        return best if abs(best - val) <= axis_tol_ft else round(val, 4)

    def _merge_runs(runs, perp_anchors, gap_limit):
        grouped = {}
        for perp, lo, hi in runs:
            ap = _snap(perp, perp_anchors)
            grouped.setdefault(ap, []).append((lo, hi))
        out = []
        for ap, spans in grouped.items():
            spans.sort()
            cur_lo, cur_hi = spans[0]
            for s_lo, s_hi in spans[1:]:
                if s_lo <= cur_hi + gap_limit:
                    cur_hi = max(cur_hi, s_hi)
                else:
                    out.append((ap, cur_lo, cur_hi))
                    cur_lo, cur_hi = s_lo, s_hi
            out.append((ap, cur_lo, cur_hi))
        return out

    y_anchors = _cluster_coords([r[0] for r in h_runs], axis_tol_ft)
    x_anchors = _cluster_coords([r[0] for r in v_runs], axis_tol_ft)
    mh = _merge_runs(h_runs, y_anchors, bridge_gap_ft)
    mv = _merge_runs(v_runs, x_anchors, bridge_gap_ft)

    # Extend dangling wall endpoints up to corner_gap_ft onto crossing/approaching orthogonal wall lines
    corner_gap = min(float(bridge_gap_ft), 8.5)
    mh_ext = []
    for y, lo, hi in mh:
        for vx, vlo, vhi in mv:
            if vlo - corner_gap <= y <= vhi + corner_gap:
                if abs(vx - lo) <= corner_gap:
                    lo = min(lo, vx)
                if abs(vx - hi) <= corner_gap:
                    hi = max(hi, vx)
        mh_ext.append((y, _snap(lo, x_anchors), _snap(hi, x_anchors)))

    mv_ext = []
    for x, lo, hi in mv:
        for hy, hlo, hhi in mh_ext:
            if hlo - corner_gap <= x <= hhi + corner_gap:
                if abs(hy - lo) <= corner_gap:
                    lo = min(lo, hy)
                if abs(hy - hi) <= corner_gap:
                    hi = max(hi, hy)
        mv_ext.append((x, _snap(lo, y_anchors), _snap(hi, y_anchors)))

    xs = sorted(set(x_anchors))
    ys = sorted(set(y_anchors))
    if len(xs) < 2 or len(ys) < 2:
        return []

    nx = len(xs) - 1
    ny = len(ys) - 1
    # Map wall coverage on grid edges (h_wall[j][i] = segment along ys[j] from xs[i]..xs[i+1])
    h_wall = [[False] * nx for _ in range(ny + 1)]
    v_wall = [[False] * (nx + 1) for _ in range(ny)]
    x_idx = dict((v, idx) for idx, v in enumerate(xs))
    y_idx = dict((v, idx) for idx, v in enumerate(ys))

    for y, lo, hi in mh_ext:
        j = y_idx.get(y)
        if j is None:
            continue
        for i in range(nx):
            mid = 0.5 * (xs[i] + xs[i + 1])
            if lo - 0.1 <= mid <= hi + 0.1:
                h_wall[j][i] = True
    for x, lo, hi in mv_ext:
        i = x_idx.get(x)
        if i is None:
            continue
        for j in range(ny):
            mid = 0.5 * (ys[j] + ys[j + 1])
            if lo - 0.1 <= mid <= hi + 0.1:
                v_wall[j][i] = True

    # Flood-fill outside cells on padded grid (-1..nx, -1..ny)
    outside = set()
    q = [(-1, -1)]
    outside.add((-1, -1))
    qi = 0
    while qi < len(q):
        ci, cj = q[qi]
        qi += 1
        for di, dj in ((1, 0), (-1, 0), (0, 1), (0, -1)):
            ni, nj = ci + di, cj + dj
            if ni < -1 or ni > nx or nj < -1 or nj > ny:
                continue
            if (ni, nj) in outside:
                continue
            # Check crossing wall edge between (ci, cj) and (ni, nj)
            blocked = False
            if di == 1 and 0 <= ci + 1 <= nx and 0 <= cj < ny:
                blocked = v_wall[cj][ci + 1]
            elif di == -1 and 0 <= ci <= nx and 0 <= cj < ny:
                blocked = v_wall[cj][ci]
            elif dj == 1 and 0 <= ci < nx and 0 <= cj + 1 <= ny:
                blocked = h_wall[cj + 1][ci]
            elif dj == -1 and 0 <= ci < nx and 0 <= cj <= ny:
                blocked = h_wall[cj][ci]
            if not blocked:
                outside.add((ni, nj))
                q.append((ni, nj))

    inside = set((i, j) for i in range(nx) for j in range(ny) if (i, j) not in outside)
    if not inside:
        # Fallback to outer envelope rectangle when flood-fill could not isolate interior
        return [(xs[0], ys[0]), (xs[-1], ys[0]), (xs[-1], ys[-1]), (xs[0], ys[-1])]

    # Trace directed boundary edges keeping inside on the left (CCW)
    directed = {}
    for (i, j) in inside:
        if (i, j - 1) not in inside:
            directed.setdefault((i, j), []).append((i + 1, j))
        if (i + 1, j) not in inside:
            directed.setdefault((i + 1, j), []).append((i + 1, j + 1))
        if (i, j + 1) not in inside:
            directed.setdefault((i + 1, j + 1), []).append((i, j + 1))
        if (i - 1, j) not in inside:
            directed.setdefault((i, j + 1), []).append((i, j))

    loops = []
    used_edges = set()
    for start_v, nexts in list(directed.items()):
        for nxt in nexts:
            if (start_v, nxt) in used_edges:
                continue
            loop = [start_v]
            cur_v = start_v
            cur_nxt = nxt
            while True:
                used_edges.add((cur_v, cur_nxt))
                if cur_nxt == start_v:
                    break
                loop.append(cur_nxt)
                cands = [cand for cand in directed.get(cur_nxt, []) if (cur_nxt, cand) not in used_edges]
                if not cands:
                    break
                cur_v = cur_nxt
                cur_nxt = cands[0]
            if len(loop) >= 4:
                loops.append(loop)

    if not loops:
        return [(xs[0], ys[0]), (xs[-1], ys[0]), (xs[-1], ys[-1]), (xs[0], ys[-1])]

    best_loop = max(loops, key=lambda lp: abs(sum(
        xs[lp[k][0]] * ys[lp[(k + 1) % len(lp)][1]] - xs[lp[(k + 1) % len(lp)][0]] * ys[lp[k][1]]
        for k in range(len(lp))
    )))
    pts = [(xs[vi], ys[vj]) for (vi, vj) in best_loop]
    # Remove collinear intermediate grid vertices
    simplified = []
    m = len(pts)
    for k in range(m):
        p_prev = pts[(k - 1) % m]
        p_cur = pts[k]
        p_next = pts[(k + 1) % m]
        dx1, dy1 = p_cur[0] - p_prev[0], p_cur[1] - p_prev[1]
        dx2, dy2 = p_next[0] - p_cur[0], p_next[1] - p_cur[1]
        if abs(dx1 * dy2 - dy1 * dx2) < 1e-6 and (dx1 * dx2 + dy1 * dy2) > 0:
            continue
        simplified.append(p_cur)
    return simplified if len(simplified) >= 3 else pts


def build_exterior_footprint_polygon(elements, join_tol_ft=0.75):
    """Chain exterior wall segments into an ordered closed polygon [(x, y), ...] for inside/outside tests.
    Falls back to rectilinear orthogonal envelope tracing when door/stair openings split exterior runs."""
    segs = []
    for el in (elements or []):
        if (el.get("category") or "").lower() != "wall":
            continue
        geom = el.get("geometry") or {}
        if (geom.get("kind") or "").lower() != "external":
            continue
        p1, p2 = _seg_pts(geom)
        if math.hypot(p2[0] - p1[0], p2[1] - p1[1]) > 0.05:
            segs.append((p1, p2))
    if len(segs) < 3:
        return []

    used = [False] * len(segs)
    used[0] = True
    poly = [segs[0][0], segs[0][1]]
    chain_broken = False
    for _ in range(len(segs) - 1):
        cur = poly[-1]
        best_idx = -1
        best_dist = None
        best_next = None
        for i in range(len(segs)):
            if used[i]:
                continue
            a, b = segs[i]
            da = math.hypot(a[0] - cur[0], a[1] - cur[1])
            db = math.hypot(b[0] - cur[0], b[1] - cur[1])
            if da <= db:
                if best_dist is None or da < best_dist:
                    best_dist = da
                    best_idx = i
                    best_next = b
            else:
                if best_dist is None or db < best_dist:
                    best_dist = db
                    best_idx = i
                    best_next = a
        if best_idx < 0 or best_dist is None or best_dist > join_tol_ft:
            chain_broken = True
            break
        used[best_idx] = True
        poly.append(best_next)

    closed = (not chain_broken) and len(poly) >= 4 and math.hypot(poly[-1][0] - poly[0][0], poly[-1][1] - poly[0][1]) <= join_tol_ft
    if closed:
        poly.pop()
        if len(poly) >= 3:
            return poly
    rect_poly = _build_rectilinear_envelope_polygon(segs)
    if len(rect_poly) >= 3:
        return rect_poly
    return poly if len(poly) >= 3 else []


def footprint_centroid(elements):
    """Average midpoint of exterior walls (fallback when polygon is open)."""
    xs = []
    ys = []
    for el in (elements or []):
        if (el.get("category") or "").lower() != "wall":
            continue
        geom = el.get("geometry") or {}
        if (geom.get("kind") or "").lower() != "external":
            continue
        p1, p2 = _seg_pts(geom)
        xs.append(0.5 * (p1[0] + p2[0]))
        ys.append(0.5 * (p1[1] + p2[1]))
    if not xs:
        return None
    return (sum(xs) / float(len(xs)), sum(ys) / float(len(ys)))


def point_in_polygon(pt, polygon):
    """Even-odd ray casting test for rectilinear/arbitrary closed 2D polygon."""
    if not polygon or len(polygon) < 3:
        return False
    x = float(pt[0])
    y = float(pt[1])
    inside = False
    n = len(polygon)
    j = n - 1
    for i in range(n):
        xi, yi = float(polygon[i][0]), float(polygon[i][1])
        xj, yj = float(polygon[j][0]), float(polygon[j][1])
        if ((yi > y) != (yj > y)):
            x_int = (xj - xi) * (y - yi) / ((yj - yi) if abs(yj - yi) > 1e-12 else 1e-12) + xi
            if x < x_int:
                inside = not inside
        j = i
    return inside


def needs_exterior_wall_flip(mid_xy, orientation_xy, polygon, centroid_xy=None, probe_ft=0.5):
    """Return True if a Revit exterior wall's Orientation (exterior/brick normal) points INTO the building."""
    ox, oy = float(orientation_xy[0]), float(orientation_xy[1])
    mag = math.hypot(ox, oy)
    if mag < 1e-6:
        return False
    nx, ny = ox / mag, oy / mag
    mx, my = float(mid_xy[0]), float(mid_xy[1])
    if polygon and len(polygon) >= 3:
        test_pt = (mx + nx * float(probe_ft), my + ny * float(probe_ft))
        return point_in_polygon(test_pt, polygon)
    if centroid_xy is not None:
        vx = mx - float(centroid_xy[0])
        vy = my - float(centroid_xy[1])
        return (nx * vx + ny * vy) < 0.0
    return False


def needs_opening_flip(facing_xy, host_exterior_orientation_xy):
    """Return True if a hosted exterior door/window faces inward relative to its host wall's exterior normal."""
    fx, fy = float(facing_xy[0]), float(facing_xy[1])
    hx, hy = float(host_exterior_orientation_xy[0]), float(host_exterior_orientation_xy[1])
    return (fx * hx + fy * hy) < 0.0


def slice_wall_around_columns(wall_el, columns, snap_tol_ft=0.35, min_seg_ft=0.15):
    """Split a wall wherever ANY column hits its start, middle, or end so walls stop flush at column faces."""
    geom = wall_el.get("geometry") or {}
    s = geom.get("startFt") or {}
    e = geom.get("endFt") or {}
    x1, y1 = float(s.get("x", 0.0)), float(s.get("y", 0.0))
    x2, y2 = float(e.get("x", 0.0)), float(e.get("y", 0.0))
    dx, dy = x2 - x1, y2 - y1
    seg_len = math.hypot(dx, dy)
    if seg_len < min_seg_ft or not columns:
        return [wall_el]

    ux, uy = dx / seg_len, dy / seg_len
    cuts = []
    for col in columns:
        cg = col.get("geometry") or col
        c = cg.get("centerFt") or {}
        cx, cy = float(c.get("x", 0.0)), float(c.get("y", 0.0))
        parms = col.get("parameters") or col
        w_ft = float(parms.get("widthIn") or 10.0) / 12.0
        d_ft = float(parms.get("depthIn") or (w_ft * 12.0)) / 12.0
        half_proj = abs(ux) * (w_ft * 0.5) + abs(uy) * (d_ft * 0.5)
        half_perp = abs(-uy) * (w_ft * 0.5) + abs(ux) * (d_ft * 0.5)

        rx, ry = cx - x1, cy - y1
        s_col = rx * ux + ry * uy
        perp = abs(-rx * uy + ry * ux)
        if perp > half_perp + float(snap_tol_ft):
            continue
        if s_col + half_proj <= -float(snap_tol_ft) or s_col - half_proj >= seg_len + float(snap_tol_ft):
            continue
        cuts.append((max(0.0, s_col - half_proj), min(seg_len, s_col + half_proj)))

    if not cuts:
        return [wall_el]

    # Merge overlapping cut intervals
    cuts.sort()
    merged = [list(cuts[0])]
    for a, b in cuts[1:]:
        if a <= merged[-1][1] + 0.01:
            if b > merged[-1][1]:
                merged[-1][1] = b
        else:
            merged.append([a, b])

    spans = []
    cur = 0.0
    for a, b in merged:
        if a - cur >= min_seg_ft:
            spans.append((cur, a))
        cur = max(cur, b)
    if seg_len - cur >= min_seg_ft:
        spans.append((cur, seg_len))

    if not spans:
        # Columns completely fill the span — omit redundant wall stub so it never overlaps columns!
        return []

    base_id = wall_el.get("id") or ""
    result = []
    for idx, (s0, s1) in enumerate(spans):
        sub = dict(wall_el)
        sub_geom = dict(geom)
        sub_geom["startFt"] = {"x": round(x1 + ux * s0, 4), "y": round(y1 + uy * s0, 4)}
        sub_geom["endFt"] = {"x": round(x1 + ux * s1, 4), "y": round(y1 + uy * s1, 4)}
        sub_geom["sourceWallBfId"] = base_id
        sub["geometry"] = sub_geom
        sub["id"] = base_id if len(spans) == 1 else "{0}__S{1}".format(base_id, idx + 1)
        result.append(sub)
    return result


def dedupe_overlapping_openings(openings, min_gap_ft=0.15, sliced_walls=None):
    """Drop overlapping duplicate inserts and openings colliding with joined perpendicular walls.

    Doors take precedence over overlapping windows on the same wall or within 0.8 ft perpendicular distance.
    Returns (kept_openings, dropped_count).
    """
    walls_by_id = {}
    wall_segs = []
    for w in (sliced_walls or []):
        wid = w.get("id")
        if wid:
            walls_by_id[wid] = w
        wp1, wp2 = _seg_pts(w.get("geometry") or {})
        wl = math.hypot(wp2[0] - wp1[0], wp2[1] - wp1[1])
        if wl >= 0.25:
            wall_segs.append((wid, wp1, wp2, abs(wp2[0] - wp1[0]) >= abs(wp2[1] - wp1[1])))

    ordered = sorted(
        list(openings or []),
        key=lambda e: (0 if (e.get("category") or "").lower() == "door" else 1, str(e.get("id") or "")),
    )
    kept = []
    dropped = 0
    for op in ordered:
        og = op.get("geometry") or {}
        c = og.get("centerFt") or {}
        cx, cy = float(c.get("x", 0.0)), float(c.get("y", 0.0))
        hw = float((op.get("parameters") or {}).get("widthIn") or 36.0) / 24.0
        conflict = False
        for k in kept:
            kg = k.get("geometry") or {}
            kc = kg.get("centerFt") or {}
            kx, ky = float(kc.get("x", 0.0)), float(kc.get("y", 0.0))
            khw = float((k.get("parameters") or {}).get("widthIn") or 36.0) / 24.0
            dist = math.hypot(cx - kx, cy - ky)
            if dist < (hw + khw + float(min_gap_ft)):
                conflict = True
                break
        if not conflict and wall_segs:
            hid = og.get("hostWallBfId")
            hw_el = walls_by_id.get(hid)
            if hw_el is not None:
                hp1, hp2 = _seg_pts(hw_el.get("geometry") or {})
                hl = math.hypot(hp2[0] - hp1[0], hp2[1] - hp1[1])
                h_is_h = abs(hp2[0] - hp1[0]) >= abs(hp2[1] - hp1[1])
                # Skip openings wider than their sliced wall stub (forces collision with joined end walls)
                if hl < (2.0 * hw + 0.45):
                    conflict = True
                else:
                    # Also check perpendicular joined walls slicing through the opening width
                    for owid, op1, op2, o_is_h in wall_segs:
                        if owid == hid or o_is_h == h_is_h:
                            continue
                        if h_is_h:
                            wx = 0.5 * (op1[0] + op2[0])
                            wy0, wy1 = min(op1[1], op2[1]), max(op1[1], op2[1])
                            if abs(wx - cx) < (hw + 0.25) and (wy0 - 0.55) <= cy <= (wy1 + 0.55):
                                conflict = True
                                break
                        else:
                            wy = 0.5 * (op1[1] + op2[1])
                            wx0, wx1 = min(op1[0], op2[0]), max(op1[0], op2[0])
                            if abs(wy - cy) < (hw + 0.25) and (wx0 - 0.55) <= cx <= (wx1 + 0.55):
                                conflict = True
                                break
        if conflict:
            dropped += 1
        else:
            kept.append(op)
    return kept, dropped


def align_upper_floor_to_lower_load_path(upper_elements, lower_cols, lower_ext_walls, col_size_in=10.0, id_prefix="", match_tol_ft=1.50, wall_snap_tol_ft=1.20):
    """Enforce vertical load-path continuity between an upper floor and the floor directly below.

    Pure Python (IronPython 2.7 safe):
      1. Snap upper exterior W1 wall centerlines onto parallel lower exterior W1 centerlines within wall_snap_tol_ft
         (eliminates horizontal facade step ledges like 5.4-6.8 in between Ground Floor and Level 2).
      2. Snap existing upper columns within match_tol_ft of any lower column EXACTLY onto (lower.x, lower.y)
         (0.00 in eccentricity between stacked columns).
      3. Extend missing lower exterior (W1-touching) columns that lie on/near the upper floor exterior wall envelope
         straight upward onto (lower.x, lower.y) (never leaves an unsupported corner like A-1 with zero column;
         never copies columns sitting out on an open lower-only wing).
    Returns (updated_elements, stats_dict).
    """
    if not lower_cols and not lower_ext_walls:
        return list(upper_elements or []), {"snappedWalls": 0, "snappedCols": 0, "extendedCols": 0}

    l_wsegs = []
    for lw in (lower_ext_walls or []):
        lg = lw.get("geometry") or {}
        lp1, lp2 = _seg_pts(lg)
        if math.hypot(lp2[0] - lp1[0], lp2[1] - lp1[1]) >= 1.0:
            is_h = abs(lp2[0] - lp1[0]) >= abs(lp2[1] - lp1[1])
            l_wsegs.append((is_h, lp1, lp2))

    # 1. Snap upper W1 walls onto matching lower W1 centerlines
    snapped_walls = 0
    out = []
    upper_ext_segs = []
    for el in (upper_elements or []):
        if (el.get("category") or "").lower() == "wall" and ((el.get("geometry") or {}).get("kind") or "").lower() == "external":
            nel = dict(el)
            ng = dict(el.get("geometry") or {})
            p1, p2 = _seg_pts(ng)
            if math.hypot(p2[0] - p1[0], p2[1] - p1[1]) >= 1.0:
                is_h = abs(p2[0] - p1[0]) >= abs(p2[1] - p1[1])
                off = 0.5 * (p1[1] + p2[1]) if is_h else 0.5 * (p1[0] + p2[0])
                a0, a1 = (min(p1[0], p2[0]), max(p1[0], p2[0])) if is_h else (min(p1[1], p2[1]), max(p1[1], p2[1]))
                best_d = wall_snap_tol_ft
                best_off = None
                for lis_h, lp1, lp2 in l_wsegs:
                    if lis_h != is_h:
                        continue
                    la0, la1 = (min(lp1[0], lp2[0]), max(lp1[0], lp2[0])) if is_h else (min(lp1[1], lp2[1]), max(lp1[1], lp2[1]))
                    ov = min(a1, la1) - max(a0, la0)
                    if ov < 1.5:
                        continue
                    loff = 0.5 * (lp1[1] + lp2[1]) if is_h else 0.5 * (lp1[0] + lp2[0])
                    d = abs(off - loff)
                    if d <= best_d:
                        best_d = d
                        best_off = loff
                if best_off is not None and abs(best_off - off) > 0.01:
                    if is_h:
                        ng["startFt"] = {"x": round(p1[0], 4), "y": round(best_off, 4)}
                        ng["endFt"] = {"x": round(p2[0], 4), "y": round(best_off, 4)}
                    else:
                        ng["startFt"] = {"x": round(best_off, 4), "y": round(p1[1], 4)}
                        ng["endFt"] = {"x": round(best_off, 4), "y": round(p2[1], 4)}
                    nel["geometry"] = ng
                    snapped_walls += 1
                    p1, p2 = _seg_pts(ng)
                upper_ext_segs.append((is_h, p1, p2))
            out.append(nel)
        else:
            out.append(el)

    def _pt_near_segs(px, py, segs, tol):
        for _is_h, sp1, sp2 in segs:
            if _is_h:
                sy = 0.5 * (sp1[1] + sp2[1])
                sx0, sx1 = min(sp1[0], sp2[0]), max(sp1[0], sp2[0])
                if abs(py - sy) <= tol and (sx0 - tol) <= px <= (sx1 + tol):
                    return True
            else:
                sx = 0.5 * (sp1[0] + sp2[0])
                sy0, sy1 = min(sp1[1], sp2[1]), max(sp1[1], sp2[1])
                if abs(px - sx) <= tol and (sy0 - tol) <= py <= (sy1 + tol):
                    return True
        return False

    lower_pts = []
    for lc in (lower_cols or []):
        cg = lc.get("geometry") or {}
        cpt = cg.get("centerFt") or {}
        if "x" in cpt and "y" in cpt:
            lx, ly = float(cpt["x"]), float(cpt["y"])
            is_ext_lc = (not l_wsegs) or _pt_near_segs(lx, ly, l_wsegs, 1.25)
            lower_pts.append((lx, ly, is_ext_lc, lc))

    # 2. Snap existing upper columns EXACTLY onto lower column centers (0.00 in eccentricity)
    snapped_cols = 0
    matched_upper_pts = []
    final_out = []
    for el in out:
        if (el.get("category") or "").lower() == "column":
            nel = dict(el)
            ng = dict(el.get("geometry") or {})
            cpt = dict(ng.get("centerFt") or {})
            cx, cy = float(cpt.get("x", 0.0)), float(cpt.get("y", 0.0))
            best_d = match_tol_ft
            best_l = None
            for lx, ly, _is_ext_lc, _lc in lower_pts:
                d = math.hypot(cx - lx, cy - ly)
                if d <= best_d:
                    best_d = d
                    best_l = (lx, ly)
            if best_l is not None:
                if best_d > 0.005:
                    snapped_cols += 1
                cpt["x"] = round(best_l[0], 4)
                cpt["y"] = round(best_l[1], 4)
                ng["centerFt"] = cpt
                nel["geometry"] = ng
                cx, cy = best_l[0], best_l[1]
            matched_upper_pts.append((cx, cy))
            final_out.append(nel)
        else:
            final_out.append(el)

    # 3. Extend missing lower exterior columns onto matching upper floor exterior envelope (e.g. A-1 corner!)
    extended_cols = 0
    prefix = "{0}-".format(id_prefix.strip("-")) if id_prefix else ""
    existing_ids = set(str(e.get("id") or "") for e in final_out)
    ext_idx = 1
    for lx, ly, is_ext_lc, lc in lower_pts:
        if not is_ext_lc:
            continue
        if upper_ext_segs and not _pt_near_segs(lx, ly, upper_ext_segs, 1.50):
            continue
        if any(math.hypot(ux - lx, uy - ly) < 2.4 for ux, uy in matched_upper_pts):
            continue
        cand_id = "{0}EXT-COL-{1:02d}".format(prefix, ext_idx)
        while cand_id in existing_ids:
            ext_idx += 1
            cand_id = "{0}EXT-COL-{1:02d}".format(prefix, ext_idx)
        existing_ids.add(cand_id)
        ext_idx += 1
        final_out.append({
            "id": cand_id,
            "bfCode": "C1",
            "category": "column",
            "familyName": lc.get("familyName") or "Concrete-Rectangular-Column",
            "typeName": "C1-{0:g}x{0:g}".format(float(col_size_in)),
            "geometry": {
                "centerFt": {"x": round(lx, 4), "y": round(ly, 4)},
                "extendedFromLower": True,
            },
            "parameters": {
                "widthIn": float(col_size_in),
                "depthIn": float(col_size_in),
            },
        })
        matched_upper_pts.append((lx, ly))
        extended_cols += 1

    # 4. Keep any upper-floor flush roof polygon synchronized with the aligned upper exterior W1 outer faces
    if upper_ext_segs and snapped_walls > 0:
        half_w_ft = float(col_size_in) / 24.0
        h_ys = [0.5 * (p1[1] + p2[1]) for is_h, p1, p2 in upper_ext_segs if is_h]
        v_xs = [0.5 * (p1[0] + p2[0]) for is_h, p1, p2 in upper_ext_segs if not is_h]
        if h_ys and v_xs:
            rx0, rx1 = min(v_xs) - half_w_ft, max(v_xs) + half_w_ft
            ry0, ry1 = min(h_ys) - half_w_ft, max(h_ys) + half_w_ft
            synced = []
            for el in final_out:
                if (el.get("category") or "").lower() == "roof":
                    nel = dict(el)
                    ng = dict(el.get("geometry") or {})
                    ng["polygonFt"] = [
                        {"x": round(rx0, 3), "y": round(ry0, 3)},
                        {"x": round(rx1, 3), "y": round(ry0, 3)},
                        {"x": round(rx1, 3), "y": round(ry1, 3)},
                        {"x": round(rx0, 3), "y": round(ry1, 3)},
                    ]
                    nel["geometry"] = ng
                    synced.append(nel)
                else:
                    synced.append(el)
            final_out = synced

    return final_out, {"snappedWalls": snapped_walls, "snappedCols": snapped_cols, "extendedCols": extended_cols}


def dedupe_overlapping_walls(walls, offset_tol_ft=0.25, min_overlap_ft=1.0):
    """Remove redundant collinear overlapping wall segments to eliminate Revit 'Highlighted walls overlap' errors.

    Keeps exterior (W1) and longer walls when two parallel walls occupy the same centerline band, MERGES the
    non-overlapping span of the dropped segment into the surviving wall (so corners never open holes!), and
    returns a remap dict {dropped_wall_id: kept_wall_id} so hosted openings re-host onto the surviving wall.
    Returns (kept_walls, dropped_count, wall_remap).
    """
    ordered = sorted(
        list(walls or []),
        key=lambda w: (
            0 if ((w.get("geometry") or {}).get("kind") or "").lower() == "external" else 1,
            -math.hypot(
                (_seg_pts(w.get("geometry") or {})[1][0] - _seg_pts(w.get("geometry") or {})[0][0]),
                (_seg_pts(w.get("geometry") or {})[1][1] - _seg_pts(w.get("geometry") or {})[0][1]),
            ),
        ),
    )
    kept = []
    wall_remap = {}
    dropped = 0
    for w in ordered:
        p1, p2 = _seg_pts(w.get("geometry") or {})
        dx, dy = p2[0] - p1[0], p2[1] - p1[1]
        L = math.hypot(dx, dy)
        if L < 0.05:
            dropped += 1
            continue
        is_h = abs(dx) >= abs(dy)
        a0, a1 = (min(p1[0], p2[0]), max(p1[0], p2[0])) if is_h else (min(p1[1], p2[1]), max(p1[1], p2[1]))
        off = 0.5 * (p1[1] + p2[1]) if is_h else 0.5 * (p1[0] + p2[0])
        matched_idx = None
        for idx_k, k in enumerate(kept):
            kp1, kp2 = _seg_pts(k.get("geometry") or {})
            kdx, kdy = kp2[0] - kp1[0], kp2[1] - kp1[1]
            kis_h = abs(kdx) >= abs(kdy)
            if kis_h != is_h:
                continue
            koff = 0.5 * (kp1[1] + kp2[1]) if kis_h else 0.5 * (kp1[0] + kp2[0])
            if abs(off - koff) > offset_tol_ft:
                continue
            ka0, ka1 = (min(kp1[0], kp2[0]), max(kp1[0], kp2[0])) if kis_h else (min(kp1[1], kp2[1]), max(kp1[1], kp2[1]))
            ov = min(a1, ka1) - max(a0, ka0)
            if ov > min_overlap_ft:
                matched_idx = idx_k
                break
        if matched_idx is not None:
            # Union span onto surviving wall so removing E07 never leaves a 3.17 ft hole beside E08!
            k = kept[matched_idx]
            kg = dict(k.get("geometry") or {})
            kp1, kp2 = _seg_pts(kg)
            ka0, ka1 = (min(kp1[0], kp2[0]), max(kp1[0], kp2[0])) if is_h else (min(kp1[1], kp2[1]), max(kp1[1], kp2[1]))
            new_a0, new_a1 = min(a0, ka0), max(a1, ka1)
            if is_h:
                cy = 0.5 * (kp1[1] + kp2[1])
                kg["startFt"] = {"x": round(new_a0, 4), "y": round(cy, 4)}
                kg["endFt"] = {"x": round(new_a1, 4), "y": round(cy, 4)}
            else:
                cx = 0.5 * (kp1[0] + kp2[0])
                kg["startFt"] = {"x": round(cx, 4), "y": round(new_a0, 4)}
                kg["endFt"] = {"x": round(cx, 4), "y": round(new_a1, 4)}
            kept[matched_idx] = dict(k, geometry=kg)
            dropped += 1
            if w.get("id") and k.get("id"):
                wall_remap[w.get("id")] = k.get("id")
        else:
            kept.append(w)
    return kept, dropped, wall_remap


def close_exterior_wall_corners(walls, snap_tol_ft=0.90):
    """Snap exterior W1 endpoints to meet perpendicular exterior W1 walls so corners have zero vertical slit."""
    ext_indices = [
        i for i, w in enumerate(walls or [])
        if ((w.get("geometry") or {}).get("kind") or "").lower() == "external"
    ]
    if len(ext_indices) < 2:
        return list(walls or [])
    out = [dict(w, geometry=dict(w.get("geometry") or {})) for w in walls]
    for i in ext_indices:
        gi = out[i]["geometry"]
        p1, p2 = _seg_pts(gi)
        is_h = abs(p2[0] - p1[0]) >= abs(p2[1] - p1[1])
        pts = [[p1[0], p1[1]], [p2[0], p2[1]]]
        changed = False
        for end_idx in (0, 1):
            ex, ey = pts[end_idx][0], pts[end_idx][1]
            best_d = snap_tol_ft
            best_val = None
            for j in ext_indices:
                if j == i:
                    continue
                jp1, jp2 = _seg_pts(out[j]["geometry"])
                j_is_h = abs(jp2[0] - jp1[0]) >= abs(jp2[1] - jp1[1])
                if j_is_h == is_h:
                    continue
                if is_h:
                    # perpendicular wall is vertical at x=jx
                    jx = 0.5 * (jp1[0] + jp2[0])
                    jy0, jy1 = min(jp1[1], jp2[1]), max(jp1[1], jp2[1])
                    if (jy0 - snap_tol_ft) <= ey <= (jy1 + snap_tol_ft):
                        d = abs(ex - jx)
                        if 0.01 < d <= best_d:
                            best_d = d
                            best_val = jx
                else:
                    # perpendicular wall is horizontal at y=jy
                    jy = 0.5 * (jp1[1] + jp2[1])
                    jx0, jx1 = min(jp1[0], jp2[0]), max(jp1[0], jp2[0])
                    if (jx0 - snap_tol_ft) <= ex <= (jx1 + snap_tol_ft):
                        d = abs(ey - jy)
                        if 0.01 < d <= best_d:
                            best_d = d
                            best_val = jy
            if best_val is not None:
                if is_h:
                    pts[end_idx][0] = round(best_val, 4)
                else:
                    pts[end_idx][1] = round(best_val, 4)
                changed = True
        if changed:
            gi["startFt"] = {"x": pts[0][0], "y": pts[0][1]}
            gi["endFt"] = {"x": pts[1][0], "y": pts[1][1]}
    return out


def rehost_and_reposition_openings(openings, sliced_walls, margin_ft=0.90):
    """Map each opening onto its matching sliced wall sub-segment and nudge clear of column faces/wall ends."""
    by_source = {}
    by_id = {}
    for w in (sliced_walls or []):
        wid = w.get("id")
        src = (w.get("geometry") or {}).get("sourceWallBfId") or wid
        by_id[wid] = w
        by_source.setdefault(src, []).append(w)

    repositioned = []
    adjusted_count = 0
    for op in (openings or []):
        new_op = dict(op)
        og = dict(op.get("geometry") or {})
        parms = dict(op.get("parameters") or {})
        orig_host = og.get("hostWallBfId")
        candidates = by_source.get(orig_host) or ([by_id[orig_host]] if orig_host in by_id else [])
        if not candidates:
            repositioned.append(new_op)
            continue

        c = og.get("centerFt") or {}
        cx, cy = float(c.get("x", 0.0)), float(c.get("y", 0.0))
        half_w = float(parms.get("widthIn") or 30.0) / 24.0

        # Pick sliced segment whose span contains or is closest to opening center
        best_w = None
        best_dist = None
        best_proj = None
        for w in candidates:
            p1, p2 = _seg_pts(w.get("geometry") or {})
            dx, dy = p2[0] - p1[0], p2[1] - p1[1]
            L = math.hypot(dx, dy)
            if L < 0.05:
                continue
            ux, uy = dx / L, dy / L
            t = (cx - p1[0]) * ux + (cy - p1[1]) * uy
            clamped = max(0.0, min(L, t))
            px, py = p1[0] + ux * clamped, p1[1] + uy * clamped
            d = math.hypot(cx - px, cy - py)
            if best_dist is None or d < best_dist:
                best_dist = d
                best_w = w
                best_proj = (p1, ux, uy, L, t)

        if best_w is not None and best_proj is not None:
            p1, ux, uy, L, t = best_proj
            og["hostWallBfId"] = best_w.get("id")
            lo = half_w + float(margin_ft)
            hi = L - half_w - float(margin_ft)
            if hi >= lo:
                new_t = max(lo, min(hi, t))
            else:
                new_t = L * 0.5
            if abs(new_t - t) > 0.02:
                og["centerFt"] = {"x": round(p1[0] + ux * new_t, 4), "y": round(p1[1] + uy * new_t, 4)}
                og["repositionedForClearance"] = True
                adjusted_count += 1
        new_op["geometry"] = og
        new_op["parameters"] = parms
        repositioned.append(new_op)
    return repositioned, adjusted_count


def _derive_floor_id_prefix(elements=None, floor_name=None):
    """Return a short unique uppercase floor prefix (e.g. 'GF', 'L2') so synthesized AUTO-* BF_IDs
    never collide across storeys inside the same Revit document."""
    counts = {}
    for el in (elements or []):
        eid = str(el.get("id") or el.get("bfId") or "")
        if "-" in eid and not eid.startswith("AUTO-"):
            head = eid.split("-", 1)[0].strip().upper()
            if head and len(head) <= 8:
                counts[head] = counts.get(head, 0) + 1
    if counts:
        return max(counts, key=counts.get)
    raw = "".join(ch for ch in str(floor_name or "FLR").upper() if ch.isalnum())
    return (raw[:8] or "FLR")


def synthesize_missing_column_footings(columns, existing_footings, default_len_in=60.0, default_wid_in=60.0, default_dep_in=18.0, id_prefix=""):
    """Ensure EVERY column has an isolated F1 footing beneath it (never leave a column floating without foundation)."""
    existing = list(existing_footings or [])
    prefix = "{0}-".format(id_prefix.strip("-")) if id_prefix else ""
    synth = []
    idx = 1
    for col in (columns or []):
        if find_matching_footing(col, existing + synth) is not None:
            continue
        col_id = col.get("id") or col.get("bfId") or "COL-{0}".format(idx)
        c = (col.get("geometry") or col).get("centerFt") or {}
        synth.append({
            "id": "{0}AUTO-FTG-{1:02d}".format(prefix, idx),
            "bfCode": "F1",
            "category": "footing",
            "ownerCategory": "foundation",
            "familyName": "Footing-Rectangular",
            "typeName": "F1",
            "geometry": {
                "centerFt": {"x": round(float(c.get("x", 0.0)), 4), "y": round(float(c.get("y", 0.0)), 4)},
                "columnBfId": col_id,
                "synthesized": True,
            },
            "parameters": {
                "lengthIn": float(default_len_in),
                "widthIn": float(default_wid_in),
                "depthIn": float(default_dep_in),
            },
        })
        idx += 1
    return synth


def _is_parallel_close_beam(a, b, min_spacing_ft=0.9, min_overlap_ft=0.75):
    """Return True when two parallel beams overlap lengthwise and sit closer than min_spacing_ft."""
    ap1, ap2 = _seg_pts(a.get("geometry") or a)
    bp1, bp2 = _seg_pts(b.get("geometry") or b)
    ah = abs(ap2[1] - ap1[1]) <= abs(ap2[0] - ap1[0])
    bh = abs(bp2[1] - bp1[1]) <= abs(bp2[0] - bp1[0])
    if ah != bh:
        return False
    if ah:
        gap = abs(0.5 * (ap1[1] + ap2[1]) - 0.5 * (bp1[1] + bp2[1]))
        ov = min(max(ap1[0], ap2[0]), max(bp1[0], bp2[0])) - max(min(ap1[0], ap2[0]), min(bp1[0], bp2[0]))
    else:
        gap = abs(0.5 * (ap1[0] + ap2[0]) - 0.5 * (bp1[0] + bp2[0]))
        ov = min(max(ap1[1], ap2[1]), max(bp1[1], bp2[1])) - max(min(ap1[1], ap2[1]), min(bp1[1], bp2[1]))
    return gap < float(min_spacing_ft) and ov > float(min_overlap_ft)


def _trim_collinear_overlap(beam, keeper, axis_tol_ft=0.35, min_len_ft=0.75):
    """If synthesized beam runs collinearly along keeper and partially overlaps it (like GF-WL-I09 overlapping
    GF-WL-I06 from 24.09..25.88), trim ONLY the overlapping stub instead of deleting the entire beam."""
    bg = beam.get("geometry") or beam
    kg = keeper.get("geometry") or keeper
    p1, p2 = _seg_pts(bg)
    q1, q2 = _seg_pts(kg)
    bh = abs(p2[1] - p1[1]) <= abs(p2[0] - p1[0])
    kh = abs(q2[1] - q1[1]) <= abs(q2[0] - q1[0])
    if bh != kh:
        return beam, False
    if bh:
        if abs(0.5 * (p1[1] + p2[1]) - 0.5 * (q1[1] + q2[1])) > axis_tol_ft:
            return beam, False
        y = 0.5 * (p1[1] + p2[1])
        a0, a1 = min(p1[0], p2[0]), max(p1[0], p2[0])
        b0, b1 = min(q1[0], q2[0]), max(q1[0], q2[0])
        if a1 <= b0 + 0.05 or a0 >= b1 - 0.05:
            return beam, False
        # Completely covered
        if a0 >= b0 - 0.1 and a1 <= b1 + 0.1:
            return None, True
        # Trim the overlapping end, keeping the longer remaining segment
        segs = []
        if a0 < b0:
            segs.append((a0, b0))
        if a1 > b1:
            segs.append((b1, a1))
        if not segs:
            return None, True
        s0, s1 = max(segs, key=lambda pair: pair[1] - pair[0])
        if (s1 - s0) < min_len_ft:
            return None, True
        nb = dict(beam, geometry=dict(bg))
        nb["geometry"]["startFt"] = {"x": round(s0, 4), "y": round(y, 4)}
        nb["geometry"]["endFt"] = {"x": round(s1, 4), "y": round(y, 4)}
        return nb, True
    else:
        if abs(0.5 * (p1[0] + p2[0]) - 0.5 * (q1[0] + q2[0])) > axis_tol_ft:
            return beam, False
        x = 0.5 * (p1[0] + p2[0])
        a0, a1 = min(p1[1], p2[1]), max(p1[1], p2[1])
        b0, b1 = min(q1[1], q2[1]), max(q1[1], q2[1])
        if a1 <= b0 + 0.05 or a0 >= b1 - 0.05:
            return beam, False
        if a0 >= b0 - 0.1 and a1 <= b1 + 0.1:
            return None, True
        segs = []
        if a0 < b0:
            segs.append((a0, b0))
        if a1 > b1:
            segs.append((b1, a1))
        if not segs:
            return None, True
        s0, s1 = max(segs, key=lambda pair: pair[1] - pair[0])
        if (s1 - s0) < min_len_ft:
            return None, True
        nb = dict(beam, geometry=dict(bg))
        nb["geometry"]["startFt"] = {"x": round(x, 4), "y": round(s0, 4)}
        nb["geometry"]["endFt"] = {"x": round(x, 4), "y": round(s1, 4)}
        return nb, True


def _trim_beam_around_parallel_conflicts(beam_list, min_spacing_ft=0.9):
    """Drop redundant synthesized side-by-side beams closer than min_spacing_ft to a main column/wall beam,
    while trimming partial collinear wall-beam overlaps instead of deleting whole wall beams."""
    def _rank(b):
        bg = b.get("geometry") or b
        is_synth = 1 if bg.get("synthesized") else 0
        p1, p2 = _seg_pts(bg)
        length = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        return (is_synth, -length)

    ordered = sorted(list(beam_list or []), key=_rank)
    kept = []
    dropped_ids = set()
    for b in ordered:
        bg = b.get("geometry") or b
        cur = b
        dropped = False
        for k in kept:
            if cur is None:
                dropped = True
                break
            if not _is_parallel_close_beam(cur, k, min_spacing_ft=min_spacing_ft):
                continue
            if not (cur.get("geometry") or cur).get("synthesized"):
                continue
            trimmed, did_trim = _trim_collinear_overlap(cur, k)
            if did_trim:
                cur = trimmed
                if cur is None:
                    dropped = True
                    break
                continue
            # Side-by-side duplicate closer than min_spacing_ft
            dropped = True
            break
        if dropped or cur is None:
            dropped_ids.add(b.get("id"))
            continue
        kept.append(cur)
    return kept, dropped_ids


def synthesize_full_beam_system(columns, walls, existing_beams, default_width_in=10.0, default_depth_in=12.0, axis_tol_ft=0.5, dup_tol_ft=1.25, min_beam_spacing_ft=0.9, id_prefix="", stair_zones=None):
    """Build a continuous interconnecting B1 beam grid linking ALL columns AND running above qualifying W1/W2 walls,
    rejecting redundant side-by-side slivers closer than min_beam_spacing_ft (0.9 ft), skipping non-structural stubs
    (<6.5 ft uncolumned W2 or non-full heightClass), and avoiding interior stairwell voids."""
    prefix = "{0}-".format(id_prefix.strip("-")) if id_prefix else ""
    cols = list(columns or [])
    existing = list(existing_beams or [])
    col_beams = synthesize_column_intersection_beams(
        cols, existing, default_width_in=default_width_in, default_depth_in=default_depth_in,
        axis_tol_ft=axis_tol_ft, dup_tol_ft=dup_tol_ft, id_prefix=id_prefix,
    )
    pool = existing + col_beams
    wall_beams = []
    idx = len(col_beams) + 1

    for w in (walls or []):
        if (w.get("category") or "").lower() != "wall":
            continue
        wp = w.get("parameters") or {}
        h_class = str(wp.get("heightClass") or "full").strip().lower()
        if h_class != "full" or wp.get("frameBeam") is False:
            continue
        p1, p2 = _seg_pts(w.get("geometry") or {})
        seg_len = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        if seg_len < 0.75:
            continue
        is_ext = ((w.get("bfCode") or "").upper().startswith("W1") or bool(wp.get("isExterior")) or float(wp.get("thicknessIn") or 9.0) >= 8.5)
        # Skip short non-load-bearing interior partition stubs (< 6.5 ft) with no column support at either end
        if (not is_ext) and seg_len < 6.5:
            if not (_end_touches_column(p1, cols, 1.35) or _end_touches_column(p2, cols, 1.35)):
                continue
        horiz = abs(p2[1] - p1[1]) <= abs(p2[0] - p1[0])
        covered = False
        for b in pool:
            bp1, bp2 = _seg_pts(b.get("geometry") or b)
            b_horiz = abs(bp2[1] - bp1[1]) <= abs(bp2[0] - bp1[0])
            if horiz and b_horiz and abs(0.5 * (p1[1] + p2[1]) - 0.5 * (bp1[1] + bp2[1])) <= min_beam_spacing_ft:
                wlo, whi = min(p1[0], p2[0]), max(p1[0], p2[0])
                blo, bhi = min(bp1[0], bp2[0]) - 0.5, max(bp1[0], bp2[0]) + 0.5
                if blo <= wlo and bhi >= whi:
                    covered = True
                    break
            elif (not horiz) and (not b_horiz) and abs(0.5 * (p1[0] + p2[0]) - 0.5 * (bp1[0] + bp2[0])) <= min_beam_spacing_ft:
                wlo, whi = min(p1[1], p2[1]), max(p1[1], p2[1])
                blo, bhi = min(bp1[1], bp2[1]) - 0.5, max(bp1[1], bp2[1]) + 0.5
                if blo <= wlo and bhi >= whi:
                    covered = True
                    break
        if covered:
            continue
        beam_el = {
            "id": "{0}AUTO-BM-{1:02d}".format(prefix, idx),
            "bfCode": "B1",
            "category": "beam",
            "ownerCategory": "beams",
            "familyName": "Concrete-Rectangular Beam",
            "typeName": "B1",
            "geometry": {
                "startFt": {"x": round(p1[0], 4), "y": round(p1[1], 4)},
                "endFt": {"x": round(p2[0], 4), "y": round(p2[1], 4)},
                "aboveWallBfId": w.get("id"),
                "synthesized": True,
            },
            "parameters": {
                "widthIn": float(default_width_in),
                "depthIn": float(default_depth_in),
            },
        }
        wall_beams.append(beam_el)
        pool.append(beam_el)
        idx += 1

    # Drop any synthesized side-by-side sliver beams closer than min_beam_spacing_ft (trimming partial collinear overlaps)
    existing_ids = set(b.get("id") for b in existing)
    kept, _ = _trim_beam_around_parallel_conflicts(existing + col_beams + wall_beams, min_spacing_ft=min_beam_spacing_ft)
    result = [b for b in kept if b.get("id") not in existing_ids]
    if stair_zones:
        result, _ = filter_beams_crossing_stairwells(result, stair_zones)
    return result


def compute_stair_exclusion_zones(stairs):
    """Return list of open stairwell bounding boxes (x0, y0, x1, y1) from stair runs."""
    zones = []
    for st_el in (stairs or []):
        sg = st_el.get("geometry") or {}
        sp1 = sg.get("startFt") or {}
        sp2 = sg.get("endFt") or {}
        sx1, sy1 = float(sp1.get("x", 0.0)), float(sp1.get("y", 0.0))
        sx2, sy2 = float(sp2.get("x", 0.0)), float(sp2.get("y", 0.0))
        if math.hypot(sx2 - sx1, sy2 - sy1) < 2.0:
            continue
        hw = max(1.25, float((st_el.get("parameters") or {}).get("widthIn") or 36.0) / 24.0 - 0.15)
        is_v = abs(sy2 - sy1) >= abs(sx2 - sx1)
        if is_v:
            x0, x1 = sx1 - hw, sx1 + hw
            y0, y1 = min(sy1, sy2) + 0.35, max(sy1, sy2) - 0.35
        else:
            x0, x1 = min(sx1, sx2) + 0.35, max(sx1, sx2) - 0.35
            y0, y1 = sy1 - hw, sy1 + hw
        if (x1 - x0) >= 1.8 and (y1 - y0) >= 2.2:
            zones.append((round(x0, 3), round(y0, 3), round(x1, 3), round(y1, 3)))
    return zones


def filter_beams_crossing_stairwells(beams, stair_zones, edge_pad_ft=0.35):
    """Remove or clip beam segments whose centerlines cut across the interior of an open stairwell void,
    while preserving stairwell perimeter trimmer/header beams along opening edges."""
    if not stair_zones:
        return list(beams or []), 0
    out = []
    clipped_count = 0
    for b in (beams or []):
        bg = b.get("geometry") or b
        p1, p2 = _seg_pts(bg)
        horiz = abs(p2[1] - p1[1]) <= abs(p2[0] - p1[0])
        coord = 0.5 * (p1[1] + p2[1]) if horiz else 0.5 * (p1[0] + p2[0])
        a0 = min(p1[0], p2[0]) if horiz else min(p1[1], p2[1])
        a1 = max(p1[0], p2[0]) if horiz else max(p1[1], p2[1])
        spans = [(a0, a1)]
        modified = False
        for zbox in stair_zones:
            zx0, zy0, zx1, zy1 = zbox[0] + edge_pad_ft, zbox[1] + edge_pad_ft, zbox[2] - edge_pad_ft, zbox[3] - edge_pad_ft
            if zx1 <= zx0 or zy1 <= zy0:
                continue
            cut_lo, cut_hi = (zx0, zx1) if horiz else (zy0, zy1)
            c_lo, c_hi = (zy0, zy1) if horiz else (zx0, zx1)
            if coord < c_lo or coord > c_hi:
                continue
            nxt = []
            for s0, s1 in spans:
                if s1 <= cut_lo + 0.05 or s0 >= cut_hi - 0.05:
                    nxt.append((s0, s1))
                    continue
                modified = True
                if s0 < cut_lo - 0.1:
                    nxt.append((s0, cut_lo))
                if s1 > cut_hi + 0.1:
                    nxt.append((cut_hi, s1))
            spans = nxt
        if not modified:
            out.append(b)
            continue
        clipped_count += 1
        valid = [(lo, hi) for (lo, hi) in spans if (hi - lo) >= 1.2]
        for idx, (lo, hi) in enumerate(valid):
            nb = dict(b)
            ng = dict(bg)
            if horiz:
                ng["startFt"] = {"x": round(lo, 4), "y": round(coord, 4)}
                ng["endFt"] = {"x": round(hi, 4), "y": round(coord, 4)}
            else:
                ng["startFt"] = {"x": round(coord, 4), "y": round(lo, 4)}
                ng["endFt"] = {"x": round(coord, 4), "y": round(hi, 4)}
            if len(valid) > 1:
                nb["id"] = "{0}__SW{1}".format(b.get("id") or "BM", idx + 1)
            nb["geometry"] = ng
            out.append(nb)
    return out, clipped_count


def split_beams_at_columns(beams, columns, axis_tol_ft=0.65, min_span_ft=1.2):
    """Split continuous beams passing over intermediate columns into clear column-to-column bays."""
    cols = list(columns or [])
    if not cols:
        return list(beams or []), 0
    out = []
    split_count = 0
    for b in (beams or []):
        bg = b.get("geometry") or b
        p1, p2 = _seg_pts(bg)
        dx, dy = p2[0] - p1[0], p2[1] - p1[1]
        L = math.hypot(dx, dy)
        if L < (2.0 * min_span_ft):
            out.append(b)
            continue
        ux, uy = dx / L, dy / L
        hits = []
        for col in cols:
            cc = (col.get("geometry") or col).get("centerFt") or {}
            cx, cy = float(cc.get("x", 0.0)), float(cc.get("y", 0.0))
            rx, ry = cx - p1[0], cy - p1[1]
            s = rx * ux + ry * uy
            perp = abs(-rx * uy + ry * ux)
            if perp <= float(axis_tol_ft) and float(min_span_ft) < s < (L - float(min_span_ft)):
                if not any(abs(h[0] - s) < float(min_span_ft) for h in hits):
                    hits.append((s, col.get("id") or col.get("bfId"), cx, cy))
        if not hits:
            out.append(b)
            continue
        hits.sort(key=lambda item: item[0])
        pts = [(0.0, bg.get("startColumnBfId"), p1[0], p1[1])]
        horiz = abs(dy) <= abs(dx)
        for s, cid, cx, cy in hits:
            pts.append((s, cid, cx, cy))
        pts.append((L, bg.get("endColumnBfId"), p2[0], p2[1]))
        segs = []
        for k in range(len(pts) - 1):
            s0, cid0, x0, y0 = pts[k]
            s1, cid1, x1, y1 = pts[k + 1]
            sx0 = p1[0] + ux * s0 if not horiz else (x0 if k > 0 else p1[0])
            sy0 = p1[1] + uy * s0 if horiz else (y0 if k > 0 else p1[1])
            sx1 = p1[0] + ux * s1 if not horiz else (x1 if k + 1 < len(pts) - 1 else p2[0])
            sy1 = p1[1] + uy * s1 if horiz else (y1 if k + 1 < len(pts) - 1 else p2[1])
            if math.hypot(sx1 - sx0, sy1 - sy0) < float(min_span_ft):
                continue
            nb = dict(b)
            ng = dict(bg)
            ng["startFt"] = {"x": round(sx0, 4), "y": round(sy0, 4)}
            ng["endFt"] = {"x": round(sx1, 4), "y": round(sy1, 4)}
            if cid0:
                ng["startColumnBfId"] = cid0
            if cid1:
                ng["endColumnBfId"] = cid1
            nb["geometry"] = ng
            nb["id"] = "{0}__B{1}".format(b.get("id") or "BM", len(segs) + 1)
            segs.append(nb)
        if len(segs) > 1:
            split_count += (len(segs) - 1)
            out.extend(segs)
        else:
            out.append(b)
    return out, split_count


def analyze_and_size_beams(beams, columns, walls, slab_thickness_in=5.0, min_depth_in=12.0):
    """Run tributary load, factored moment/shear, deflection (L/360), and ACI L/16 depth sizing across beams."""
    blist = list(beams or [])
    cols = list(columns or [])
    Ec_ksi = 3600.0
    out = []
    max_span = 0.0
    min_span = 999.0 if blist else 0.0
    max_depth = float(min_depth_in)
    unsupported = 0
    all_pass = True

    for i, b in enumerate(blist):
        nb = dict(b)
        bg = dict(b.get("geometry") or {})
        bp = dict(b.get("parameters") or {})
        p1, p2 = _seg_pts(bg)
        span_ft = max(0.5, math.hypot(p2[0] - p1[0], p2[1] - p1[1]))
        horiz = abs(p2[1] - p1[1]) <= abs(p2[0] - p1[0])
        coord = 0.5 * (p1[1] + p2[1]) if horiz else 0.5 * (p1[0] + p2[0])
        a0 = min(p1[0], p2[0]) if horiz else min(p1[1], p2[1])
        a1 = max(p1[0], p2[0]) if horiz else max(p1[1], p2[1])

        left_gap, right_gap = None, None
        for j, q in enumerate(blist):
            if i == j:
                continue
            qp1, qp2 = _seg_pts(q.get("geometry") or {})
            qh = abs(qp2[1] - qp1[1]) <= abs(qp2[0] - qp1[0])
            if qh != horiz:
                continue
            b0 = min(qp1[0], qp2[0]) if qh else min(qp1[1], qp2[1])
            b1 = max(qp1[0], qp2[0]) if qh else max(qp1[1], qp2[1])
            if min(a1, b1) - max(a0, b0) < 1.0:
                continue
            qc = 0.5 * (qp1[1] + qp2[1]) if qh else 0.5 * (qp1[0] + qp2[0])
            d = qc - coord
            if d > 0.5 and (right_gap is None or d < right_gap):
                right_gap = min(d, 14.0)
            elif d < -0.5 and (left_gap is None or -d < left_gap):
                left_gap = min(-d, 14.0)

        trib_ft = max(2.0, min(14.0, 0.5 * (left_gap or 0.0) + 0.5 * (right_gap or 0.0)))
        w_in = float(bp.get("widthIn") or 10.0)
        d_in = float(max(float(min_depth_in), min(32.0, 2.0 * math.ceil((span_ft * 12.0 / 16.0) / 2.0))))
        has_wall = _beam_has_wall_underneath(nb, walls, tol_ft=0.75)
        span_in = span_ft * 12.0
        allow_in = round(span_in / 360.0, 4)
        for _bump in range(6):
            self_klf = (w_in / 12.0) * (d_in / 12.0) * 0.150
            slab_klf = (float(slab_thickness_in) / 12.0) * 0.150 * trib_ft
            wall_klf = 0.45 if has_wall else 0.0
            dead_klf = round(self_klf + slab_klf + wall_klf, 3)
            live_klf = round(0.040 * trib_ft, 3)
            icr = max(100.0, 0.50 * w_in * (d_in ** 3) / 12.0)
            w_serv = (dead_klf + live_klf) / 12.0
            defl_in = round(2.1 * w_serv * (span_in ** 4) / (384.0 * Ec_ksi * icr), 4)
            if defl_in <= allow_in * 1.15 or d_in >= 32.0:
                break
            d_in = min(32.0, d_in + 2.0)
        bp["depthIn"] = d_in
        wu_klf = round(1.2 * dead_klf + 1.6 * live_klf, 3)
        mom_kft = round(wu_klf * span_ft * span_ft / 10.0, 2)
        shear_k = round(1.15 * wu_klf * span_ft / 2.0, 2)

        sup = 0
        for pt in (p1, p2):
            if _beam_endpoint_connected(pt, i, blist, cols, tol_ft=1.25):
                sup += 1
        if sup < 2:
            unsupported += 1
        ok_b = (sup == 2 and defl_in <= allow_in * 1.15)
        if not ok_b:
            all_pass = False

        max_span = max(max_span, span_ft)
        min_span = min(min_span, span_ft)
        max_depth = max(max_depth, d_in)

        bp["beamAnalysis"] = {
            "spanFt": round(span_ft, 2),
            "widthIn": round(w_in, 2),
            "depthIn": round(d_in, 2),
            "tributaryWidthFt": round(trib_ft, 2),
            "deadLoadKlf": dead_klf,
            "liveLoadKlf": live_klf,
            "factoredWuKlf": wu_klf,
            "maxMomentKipFt": mom_kft,
            "maxShearKip": shear_k,
            "deflectionIn": defl_in,
            "allowableDeflectionIn": allow_in,
            "supports": sup,
            "pass": ok_b,
        }
        nb["geometry"] = bg
        nb["parameters"] = bp
        out.append(nb)

    summary = {
        "count": len(out),
        "maxSpanFt": round(max_span, 2),
        "minSpanFt": round(min_span, 2),
        "maxDepthIn": round(max_depth, 2),
        "unsupportedCount": unsupported,
        "allPass": all_pass,
    }
    return out, summary


def detect_room_blockages(walls, openings, rooms=None):
    """Identify potential blocking/duplicate walls that obstruct doors or leave rooms inaccessible."""
    flagged = []
    seen = set()
    wlist = list(walls or [])
    olist = list(openings or [])

    # 1. Duplicate/overlapping parallel wall segments
    for i in range(len(wlist)):
        w1 = wlist[i]
        p1, p2 = _seg_pts(w1.get("geometry") or {})
        l1 = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        if l1 < 0.05:
            continue
        for j in range(i + 1, len(wlist)):
            w2 = wlist[j]
            q1, q2 = _seg_pts(w2.get("geometry") or {})
            l2 = math.hypot(q2[0] - q1[0], q2[1] - q1[1])
            if l2 < 0.05:
                continue
            same_fwd = math.hypot(p1[0] - q1[0], p1[1] - q1[1]) < 0.25 and math.hypot(p2[0] - q2[0], p2[1] - q2[1]) < 0.25
            same_rev = math.hypot(p1[0] - q2[0], p1[1] - q2[1]) < 0.25 and math.hypot(p2[0] - q1[0], p2[1] - q1[1]) < 0.25
            if same_fwd or same_rev:
                wid = w2.get("id")
                if wid not in seen:
                    seen.add(wid)
                    flagged.append({"wallId": wid, "reason": "Duplicate wall overlapping {0}".format(w1.get("id"))})

    # 2. Non-host walls directly crossing/blocking a door swing/opening center
    for op in olist:
        if (op.get("category") or "").lower() != "door":
            continue
        host_id = (op.get("geometry") or {}).get("hostWallBfId")
        host_src = host_id.split("__S")[0] if host_id else ""
        c = (op.get("geometry") or {}).get("centerFt") or {}
        cx, cy = float(c.get("x", 0.0)), float(c.get("y", 0.0))
        half_w = float((op.get("parameters") or {}).get("widthIn") or 30.0) / 24.0
        for w in wlist:
            wid = w.get("id")
            wsrc = (w.get("geometry") or {}).get("sourceWallBfId") or wid
            if wid == host_id or wsrc == host_src:
                continue
            p1, p2 = _seg_pts(w.get("geometry") or {})
            dx, dy = p2[0] - p1[0], p2[1] - p1[1]
            L = math.hypot(dx, dy)
            if L < 0.05:
                continue
            u = max(0.0, min(1.0, ((cx - p1[0]) * dx + (cy - p1[1]) * dy) / (L * L)))
            px, py = p1[0] + u * dx, p1[1] + u * dy
            dist = math.hypot(cx - px, cy - py)
            if dist < half_w * 0.65:
                if wid not in seen:
                    seen.add(wid)
                    flagged.append({"wallId": wid, "reason": "Potentially blocks door {0} (dist={1:.2f} ft)".format(op.get("id"), dist)})

    return flagged


def normalize_element_record(el):
    """Normalize ANY backend element shape (raw ElementRecord with geometryJson/parametersJson
    strings, wrapped {element, resolvedParameters}, or already-parsed fixture dict) into the
    canonical dict with parsed geometry{} and parameters{} dicts."""
    import json as _json
    if not isinstance(el, dict):
        return el
    src = el.get("element") if isinstance(el.get("element"), dict) else el
    out = dict(src)
    try:
        _str_types = (basestring,)
    except NameError:
        _str_types = (str,)
    geom = out.get("geometry")
    if not isinstance(geom, dict):
        raw_g = out.get("geometryJson")
        if isinstance(raw_g, _str_types):
            try:
                geom = _json.loads(raw_g) if raw_g else {}
            except Exception:
                geom = {}
        elif isinstance(raw_g, dict):
            geom = raw_g
        else:
            geom = {}
    out["geometry"] = geom if isinstance(geom, dict) else {}

    parms = out.get("parameters")
    if not isinstance(parms, dict):
        raw_p = out.get("parametersJson")
        if isinstance(raw_p, _str_types):
            try:
                parms = _json.loads(raw_p) if raw_p else {}
            except Exception:
                parms = {}
        elif isinstance(raw_p, dict):
            parms = raw_p
        else:
            parms = {}
    if isinstance(el.get("resolvedParameters"), dict) and el.get("resolvedParameters"):
        merged_p = dict(parms)
        for rk, rv in el["resolvedParameters"].items():
            if rk not in merged_p or merged_p[rk] is None:
                merged_p[rk] = rv
        parms = merged_p
    out["parameters"] = parms if isinstance(parms, dict) else {}

    if out.get("confidence") is None and out["parameters"].get("confidence") is not None:
        out["confidence"] = out["parameters"]["confidence"]
    return out


def _col_is_near_exterior_wall_corner(col_xy, walls, tol_ft=1.25):
    """Return True if col_xy sits near >= 2 non-parallel exterior walls (a stepped corner/bump-out)."""
    hits_h = 0
    hits_v = 0
    cx, cy = float(col_xy[0]), float(col_xy[1])
    for w in (walls or []):
        wg = w.get("geometry") or w
        if (wg.get("kind") or "").lower() != "external":
            continue
        p1, p2 = _seg_pts(wg)
        dx, dy = p2[0] - p1[0], p2[1] - p1[1]
        l2 = dx * dx + dy * dy
        if l2 < 1e-6:
            continue
        u = max(0.0, min(1.0, ((cx - p1[0]) * dx + (cy - p1[1]) * dy) / l2))
        if math.hypot(cx - (p1[0] + u * dx), cy - (p1[1] + u * dy)) <= tol_ft:
            if abs(dy) <= abs(dx):
                hits_h += 1
            else:
                hits_v += 1
    return hits_h >= 1 and hits_v >= 1


def deduplicate_columns(columns, min_dist_ft=2.0, centroid_xy=None, walls=None):
    """Collapse overlapping/adjacent columns within min_dist_ft, ALWAYS keeping the exterior one
    (farthest from building centroid) and returning dropped column IDs so orphan footings are dropped too.
    B1 corner protection: stepped exterior bump-out corner pairs (>= 0.90 ft apart) are BOTH preserved."""
    cols = [normalize_element_record(c) for c in (columns or [])]
    if not cols:
        return [], 0, set()
    valid_cols = []
    missing_coord_cols = []
    for col in cols:
        cc = (col.get("geometry") or col).get("centerFt")
        if isinstance(cc, dict) and (cc.get("x") is not None) and (cc.get("y") is not None):
            valid_cols.append(col)
        else:
            missing_coord_cols.append(col)
    if not valid_cols:
        # Never collapse columns with missing/unparsed centerFt onto (0,0)!
        return cols, 0, set()
    cols = valid_cols
    if centroid_xy is None:
        xs = [float(((c.get("geometry") or c).get("centerFt") or {}).get("x", 0.0)) for c in cols]
        ys = [float(((c.get("geometry") or c).get("centerFt") or {}).get("y", 0.0)) for c in cols]
        centroid_xy = (sum(xs) / float(len(xs)), sum(ys) / float(len(ys)))
    cx0, cy0 = float(centroid_xy[0]), float(centroid_xy[1])

    def _dist_out(col):
        cc = (col.get("geometry") or col).get("centerFt") or {}
        return math.hypot(float(cc.get("x", 0.0)) - cx0, float(cc.get("y", 0.0)) - cy0)

    # Sort outermost (exterior) columns first so interior duplicates are always the ones dropped
    ordered = sorted(cols, key=_dist_out, reverse=True)
    kept = []
    dropped_ids = set()
    for col in ordered:
        c = (col.get("geometry") or col).get("centerFt") or {}
        cx, cy = float(c.get("x", 0.0)), float(c.get("y", 0.0))
        col_corner = _col_is_near_exterior_wall_corner((cx, cy), walls) if walls else False
        dup = False
        for k in kept:
            kc = (k.get("geometry") or k).get("centerFt") or {}
            kx, ky = float(kc.get("x", 0.0)), float(kc.get("y", 0.0))
            d = math.hypot(kx - cx, ky - cy)
            if d < float(min_dist_ft):
                k_corner = _col_is_near_exterior_wall_corner((kx, ky), walls) if walls else False
                if col_corner and k_corner and d >= 0.90:
                    # B1: protect stepped exterior bump-out corner pair (e.g. 1.33 ft step)
                    continue
                dup = True
                break
        if dup:
            cid = col.get("id") or col.get("bfId")
            if cid:
                dropped_ids.add(cid)
        else:
            kept.append(col)
    kept.extend(missing_coord_cols)
    return kept, len(dropped_ids), dropped_ids


def filter_stray_exterior_columns(columns, walls, footprint_poly, tol_ft=1.25):
    """Drop isolated stray columns (e.g. unattached Grid F terrace posts) that sit OUTSIDE
    the exterior wall footprint with NO wall touching them, returning (kept, dropped_ids)."""
    if not footprint_poly or len(footprint_poly) < 3 or not walls:
        return list(columns or []), set()
    kept = []
    dropped = set()
    for col in (columns or []):
        c = (col.get("geometry") or col).get("centerFt") or {}
        cx, cy = float(c.get("x", 0.0)), float(c.get("y", 0.0))
        inside_or_on = _point_inside_or_on_footprint((cx, cy), footprint_poly, 0.75)
        touches_wall = False
        for w in walls:
            wg = w.get("geometry") or w
            p1, p2 = _seg_pts(wg)
            dx, dy = p2[0] - p1[0], p2[1] - p1[1]
            l2 = dx * dx + dy * dy
            if l2 < 1e-6:
                continue
            u = max(0.0, min(1.0, ((cx - p1[0]) * dx + (cy - p1[1]) * dy) / l2))
            if math.hypot(cx - (p1[0] + u * dx), cy - (p1[1] + u * dy)) <= tol_ft:
                touches_wall = True
                break
        if (not inside_or_on) and (not touches_wall):
            cid = col.get("id") or col.get("bfId")
            if cid:
                dropped.add(cid)
            continue
        kept.append(col)
    return kept, dropped


def find_disconnected_elements(elements, tol_ft=1.5):
    """Audit live/prepared elements for zero disconnected structural columns or beams."""
    cols = [e for e in (elements or []) if (e.get("category") or "").lower() == "column"]
    walls = [e for e in (elements or []) if (e.get("category") or "").lower() == "wall"]
    beams = [e for e in (elements or []) if (e.get("category") or "").lower() == "beam"]

    def _pt_dist_seg(px, py, p1, p2):
        dx, dy = p2[0] - p1[0], p2[1] - p1[1]
        l2 = dx * dx + dy * dy
        if l2 < 1e-6:
            return math.hypot(px - p1[0], py - p1[1])
        u = max(0.0, min(1.0, ((px - p1[0]) * dx + (py - p1[1]) * dy) / l2))
        return math.hypot(px - (p1[0] + u * dx), py - (p1[1] + u * dy))

    disconnected = []
    for c in cols:
        cc = (c.get("geometry") or {}).get("centerFt") or {}
        if not cc:
            continue
        cx, cy = float(cc.get("x", 0.0)), float(cc.get("y", 0.0))
        attached = False
        for seg_el in (walls + beams):
            p1, p2 = _seg_pts(seg_el.get("geometry") or {})
            if _pt_dist_seg(cx, cy, p1, p2) <= tol_ft:
                attached = True
                break
        if not attached:
            disconnected.append({"id": c.get("id"), "category": "column", "reason": "Isolated column with no attached wall or beam."})

    for b in beams:
        p1, p2 = _seg_pts(b.get("geometry") or {})
        supported = False
        for c in cols:
            cc = (c.get("geometry") or {}).get("centerFt") or {}
            if not cc:
                continue
            if _pt_dist_seg(float(cc.get("x", 0.0)), float(cc.get("y", 0.0)), p1, p2) <= tol_ft:
                supported = True
                break
        if not supported:
            if _beam_has_wall_underneath(b, walls, tol_ft=tol_ft):
                supported = True
        if not supported:
            for w in walls:
                wp1, wp2 = _seg_pts(w.get("geometry") or {})
                for px, py in (p1, p2, (0.5 * (p1[0] + p2[0]), 0.5 * (p1[1] + p2[1]))):
                    if _pt_dist_seg(px, py, wp1, wp2) <= tol_ft:
                        supported = True
                        break
                if supported:
                    break
        if not supported:
            disconnected.append({"id": b.get("id"), "category": "beam", "reason": "Unsupported beam with no column or wall contact."})
    return disconnected


def build_closed_slab_polygon(footprint_poly, ext_wall_thk_in=15.0):
    """Expand a rectilinear exterior wall centerline polygon outward by half wall thickness
    so floor slabs close flush to the exterior beam/wall face (zero daylight slit between storeys)."""
    if not footprint_poly or len(footprint_poly) < 3:
        return list(footprint_poly or [])
    off = max(0.0, float(ext_wall_thk_in or 0.0) / 24.0)
    if off < 1e-4:
        return list(footprint_poly)
    n = len(footprint_poly)
    # Compute signed area to know CCW vs CW winding
    area2 = 0.0
    for i in range(n):
        x1, y1 = float(footprint_poly[i][0]), float(footprint_poly[i][1])
        x2, y2 = float(footprint_poly[(i + 1) % n][0]), float(footprint_poly[(i + 1) % n][1])
        area2 += x1 * y2 - x2 * y1
    ccw = area2 >= 0.0
    edges = []
    for i in range(n):
        x1, y1 = float(footprint_poly[i][0]), float(footprint_poly[i][1])
        x2, y2 = float(footprint_poly[(i + 1) % n][0]), float(footprint_poly[(i + 1) % n][1])
        dx, dy = x2 - x1, y2 - y1
        ln = math.hypot(dx, dy)
        if ln < 1e-6:
            continue
        nx, ny = (dy / ln, -dx / ln) if ccw else (-dy / ln, dx / ln)
        edges.append(((x1 + nx * off, y1 + ny * off), (x2 + nx * off, y2 + ny * off), dx / ln, dy / ln))
    m = len(edges)
    if m < 3:
        return list(footprint_poly)
    out = []
    for i in range(m):
        p1, _, ux1, uy1 = edges[(i - 1) % m]
        p2, _, ux2, uy2 = edges[i]
        det = ux1 * uy2 - uy1 * ux2
        if abs(det) < 1e-6:
            out.append((round(p2[0], 4), round(p2[1], 4)))
        else:
            rx, ry = p2[0] - p1[0], p2[1] - p1[1]
            t = (rx * uy2 - ry * ux2) / det
            out.append((round(p1[0] + t * ux1, 4), round(p1[1] + t * uy1, 4)))
    return out


def _point_inside_or_on_footprint(pt, poly, tol=0.65):
    """Return True if pt is inside poly or within tol ft of any exterior wall polygon edge."""
    if not poly or len(poly) < 3:
        return True
    if point_in_polygon(pt, poly):
        return True
    n = len(poly)
    for i in range(n):
        a = poly[i]
        b = poly[(i + 1) % n]
        dx, dy = b[0] - a[0], b[1] - a[1]
        L = math.hypot(dx, dy)
        if L < 1e-6:
            continue
        u = max(0.0, min(1.0, ((pt[0] - a[0]) * dx + (pt[1] - a[1]) * dy) / (L * L)))
        if math.hypot(pt[0] - (a[0] + u * dx), pt[1] - (a[1] + u * dy)) <= float(tol):
            return True
    return False


def _beam_has_wall_underneath(beam, walls, tol_ft=0.75):
    """Return True if any wall segment runs collinearly underneath beam with > 0.25 ft overlap."""
    p1, p2 = _seg_pts(beam.get("geometry") or beam)
    bh = abs(p2[1] - p1[1]) <= abs(p2[0] - p1[0])
    for w in (walls or []):
        if (w.get("category") or "").lower() != "wall":
            continue
        wp1, wp2 = _seg_pts(w.get("geometry") or {})
        wh = abs(wp2[1] - wp1[1]) <= abs(wp2[0] - wp1[0])
        if bh != wh:
            continue
        if bh and abs(0.5 * (p1[1] + p2[1]) - 0.5 * (wp1[1] + wp2[1])) <= tol_ft:
            ov = min(max(p1[0], p2[0]), max(wp1[0], wp2[0])) - max(min(p1[0], p2[0]), min(wp1[0], wp2[0]))
            if ov > 0.25:
                return True
        elif (not bh) and abs(0.5 * (p1[0] + p2[0]) - 0.5 * (wp1[0] + wp2[0])) <= tol_ft:
            ov = min(max(p1[1], p2[1]), max(wp1[1], wp2[1])) - max(min(p1[1], p2[1]), min(wp1[1], wp2[1]))
            if ov > 0.25:
                return True
    return False


def filter_unsupported_open_air_beams(beams, walls, footprint_poly, tol_ft=0.65):
    """Drop open-air overhang beams that sit outside the exterior wall footprint with NO wall underneath
    (e.g. unenclosed NE terrace roof-overhang beams)."""
    if not footprint_poly or len(footprint_poly) < 3:
        return list(beams or []), 0
    kept = []
    dropped = 0
    for b in (beams or []):
        p1, p2 = _seg_pts(b.get("geometry") or b)
        mid = (0.5 * (p1[0] + p2[0]), 0.5 * (p1[1] + p2[1]))
        mid_in = _point_inside_or_on_footprint(mid, footprint_poly, tol_ft)
        p1_in = _point_inside_or_on_footprint(p1, footprint_poly, tol_ft)
        p2_in = _point_inside_or_on_footprint(p2, footprint_poly, tol_ft)
        if (not mid_in or (not p1_in and not p2_in)) and not _beam_has_wall_underneath(b, walls, tol_ft=0.75):
            dropped += 1
            continue
        kept.append(b)
    return kept, dropped


def snap_and_extend_intersecting_beams(beams, snap_tol_ft=0.85, footprint_poly=None):
    """Extend beam endpoints that sit within snap_tol_ft (0.85 ft) of a perpendicular intersecting beam
    so every T-junction and L-corner beam connects cleanly centerline-to-centerline without jumping across
    bump-outs or overhanging outside the exterior wall footprint."""
    blist = [dict(b, geometry=dict(b.get("geometry") or {})) for b in (beams or [])]
    snapped = 0
    for i in range(len(blist)):
        bg = blist[i]["geometry"]
        p1, p2 = _seg_pts(bg)
        horiz = abs(p2[1] - p1[1]) <= abs(p2[0] - p1[0])
        for end_key, pt, other_pt in (("startFt", p1, p2), ("endFt", p2, p1)):
            pt_was_in = _point_inside_or_on_footprint(pt, footprint_poly, 0.65)
            best_pos = None
            best_gap = None
            for j in range(len(blist)):
                if i == j:
                    continue
                qg = blist[j]["geometry"]
                q1, q2 = _seg_pts(qg)
                q_horiz = abs(q2[1] - q1[1]) <= abs(q2[0] - q1[0])
                if horiz == q_horiz:
                    continue
                if horiz:
                    qx = 0.5 * (q1[0] + q2[0])
                    qlo, qhi = min(q1[1], q2[1]) - snap_tol_ft, max(q1[1], q2[1]) + snap_tol_ft
                    gap = abs(pt[0] - qx)
                    if qlo <= pt[1] <= qhi and 0.02 < gap <= snap_tol_ft:
                        cand_xy = (qx, pt[1])
                        if pt_was_in and not _point_inside_or_on_footprint(cand_xy, footprint_poly, 0.65):
                            continue
                        # Do not reverse beam direction
                        if (pt[0] <= other_pt[0] and qx < other_pt[0]) or (pt[0] >= other_pt[0] and qx > other_pt[0]):
                            if best_gap is None or gap < best_gap:
                                best_gap = gap
                                best_pos = {"x": round(qx, 4), "y": round(pt[1], 4)}
                else:
                    qy = 0.5 * (q1[1] + q2[1])
                    qlo, qhi = min(q1[0], q2[0]) - snap_tol_ft, max(q1[0], q2[0]) + snap_tol_ft
                    gap = abs(pt[1] - qy)
                    if qlo <= pt[0] <= qhi and 0.02 < gap <= snap_tol_ft:
                        cand_xy = (pt[0], qy)
                        if pt_was_in and not _point_inside_or_on_footprint(cand_xy, footprint_poly, 0.65):
                            continue
                        if (pt[1] <= other_pt[1] and qy < other_pt[1]) or (pt[1] >= other_pt[1] and qy > other_pt[1]):
                            if best_gap is None or gap < best_gap:
                                best_gap = gap
                                best_pos = {"x": round(pt[0], 4), "y": round(qy, 4)}
            if best_pos is not None:
                bg[end_key] = best_pos
                snapped += 1
    return blist, snapped


def match_beam_widths_to_columns(beams, columns, match_tol_ft=1.5):
    """Set every beam's widthIn to match its supporting column(s) so beam & column widths align flush."""
    cols = list(columns or [])
    if not cols:
        return list(beams or []), 0
    col_by_id = dict((c.get("id") or c.get("bfId"), c) for c in cols if (c.get("id") or c.get("bfId")))

    def _col_span_width_in(col, beam_is_horiz):
        p = col.get("parameters") or col
        w_in = float(p.get("widthIn") or 10.0)
        d_in = float(p.get("depthIn") or w_in)
        # For horizontal X-axis beam, beam width runs along Y (column depthIn); for Y-axis beam, along X (widthIn)
        return d_in if beam_is_horiz else w_in

    def _nearest_col(pt_xy):
        best = None
        best_d = None
        for c in cols:
            cc = (c.get("geometry") or c).get("centerFt") or {}
            d = math.hypot(float(cc.get("x", 0.0)) - pt_xy[0], float(cc.get("y", 0.0)) - pt_xy[1])
            if d <= float(match_tol_ft) and (best_d is None or d < best_d):
                best_d = d
                best = c
        return best

    def _col_mode_w(beam_is_horiz):
        ws = [round(float((c.get("parameters") or c).get("depthIn" if beam_is_horiz else "widthIn") or 10.0), 2) for c in cols]
        return max(set(ws), key=ws.count) if ws else 10.0

    def _on_col_axis(p1, p2, beam_is_horiz):
        coord = 0.5 * (p1[1] + p2[1]) if beam_is_horiz else 0.5 * (p1[0] + p2[0])
        hits = []
        for c in cols:
            cc = (c.get("geometry") or c).get("centerFt") or {}
            c_coord = float(cc.get("y" if beam_is_horiz else "x", 0.0))
            if abs(c_coord - coord) <= 0.65:
                hits.append(_col_span_width_in(c, beam_is_horiz))
        return hits

    out = []
    updated = 0
    for b in (beams or []):
        nb = dict(b)
        bg = dict(b.get("geometry") or {})
        bp = dict(b.get("parameters") or {})
        p1, p2 = _seg_pts(bg)
        beam_is_horiz = abs(p2[1] - p1[1]) <= abs(p2[0] - p1[0])

        c_start = col_by_id.get(bg.get("startColumnBfId")) or _nearest_col(p1)
        c_end = col_by_id.get(bg.get("endColumnBfId")) or _nearest_col(p2)
        widths = []
        if c_start is not None:
            widths.append(_col_span_width_in(c_start, beam_is_horiz))
        if c_end is not None:
            widths.append(_col_span_width_in(c_end, beam_is_horiz))
        if not widths:
            widths = _on_col_axis(p1, p2, beam_is_horiz)
        target_w = round(min(widths), 2) if widths else _col_mode_w(beam_is_horiz)
        old_w = float(bp.get("widthIn") or 0.0)
        if abs(old_w - target_w) > 0.01:
            bp["widthIn"] = target_w
            updated += 1
        nb["geometry"] = bg
        nb["parameters"] = bp
        out.append(nb)
    return out, updated


def unify_column_sizes(columns, target_in=None):
    """Make all columns uniform square size (matching exterior wall width / mode column width)."""
    cols = list(columns or [])
    if not cols:
        return []
    if target_in is None:
        counts = {}
        for c in cols:
            p = c.get("parameters") or c
            w = round(float(p.get("widthIn") or 10.0), 2)
            d = round(float(p.get("depthIn") or w), 2)
            if abs(w - d) < 0.1:
                counts[w] = counts.get(w, 0) + 1
        target_in = max(counts, key=counts.get) if counts else 15.0
    out = []
    for c in cols:
        nc = dict(c)
        np = dict(c.get("parameters") or {})
        np["widthIn"] = float(target_in)
        np["depthIn"] = float(target_in)
        nc["parameters"] = np
        out.append(nc)
    return out


def filter_unenclosed_outdoor_slabs(slabs, doors=None):
    """Omit unenclosed outdoor terrace/balcony/patio/deck slabs when no door opens onto them."""
    out = []
    removed = 0
    door_pts = []
    for d in (doors or []):
        dc = (d.get("geometry") or {}).get("centerFt") or {}
        door_pts.append((float(dc.get("x", 0.0)), float(dc.get("y", 0.0))))
    for sl in (slabs or []):
        sg = sl.get("geometry") or {}
        kind = (sg.get("kind") or "").lower()
        if kind in ("terrace", "balcony", "patio", "deck", "porch"):
            poly = [(float(p.get("x", 0.0)), float(p.get("y", 0.0))) for p in (sg.get("polygonFt") or [])]
            has_door = False
            for dp in door_pts:
                if poly and point_in_polygon(dp, poly):
                    has_door = True
                    break
            if not has_door:
                removed += 1
                continue
        out.append(sl)
    return out, removed
def filter_windows_clashing_stairs(openings, stairs, pad_ft=1.25):
    """Remove exterior windows that directly overlap a staircase run/landing footprint."""
    st_list = list(stairs or [])
    if not st_list:
        return list(openings or []), 0
    kept = []
    removed = 0
    for op in (openings or []):
        if (op.get("category") or "").lower() != "window":
            kept.append(op)
            continue
        oc = (op.get("geometry") or {}).get("centerFt") or {}
        ox, oy = float(oc.get("x", 0.0)), float(oc.get("y", 0.0))
        hit = False
        for st in st_list:
            sg = st.get("geometry") or {}
            sp1 = sg.get("startFt") or {}
            sp2 = sg.get("endFt") or {}
            half_w = float((st.get("parameters") or {}).get("widthIn") or 38.0) / 24.0
            sx_lo = min(float(sp1.get("x", 0.0)), float(sp2.get("x", 0.0))) - pad_ft
            sx_hi = max(float(sp1.get("x", 0.0)), float(sp2.get("x", 0.0))) + pad_ft
            sy_lo = min(float(sp1.get("y", 0.0)), float(sp2.get("y", 0.0))) - half_w - 0.5
            sy_hi = max(float(sp1.get("y", 0.0)), float(sp2.get("y", 0.0))) + half_w + 0.5
            if sx_lo <= ox <= sx_hi and sy_lo <= oy <= sy_hi:
                hit = True
                break
        if hit:
            removed += 1
        else:
            kept.append(op)
    return kept, removed


def _beam_endpoint_connected(pt, idx, beams, columns, tol_ft=0.35):
    for c in columns:
        cc = (c.get("geometry") or c).get("centerFt") or {}
        if math.hypot(float(cc.get("x", 0.0)) - pt[0], float(cc.get("y", 0.0)) - pt[1]) <= tol_ft + 0.25:
            return True
    for j, b in enumerate(beams):
        if j == idx:
            continue
        q1, q2 = _seg_pts(b.get("geometry") or b)
        dx, dy = q2[0] - q1[0], q2[1] - q1[1]
        L = math.hypot(dx, dy)
        if L < 0.05:
            continue
        u = max(0.0, min(1.0, ((pt[0] - q1[0]) * dx + (pt[1] - q1[1]) * dy) / (L * L)))
        if math.hypot(pt[0] - (q1[0] + u * dx), pt[1] - (q1[1] + u * dy)) <= tol_ft:
            return True
    return False


def connect_all_abrupt_beam_ends(beams, columns, max_extend_ft=12.0, footprint_poly=None):
    """Guarantee ZERO abrupt/floating beam ends AND zero cantilevered overhangs past the exterior wall footprint:
    1. Extend every free endpoint straight along its axis to hit the nearest perpendicular beam or column
       without ever exiting footprint_poly
    2. Drop any synthesized stub beam whose free end still cannot reach a support."""
    blist = [dict(b, geometry=dict(b.get("geometry") or {})) for b in (beams or [])]
    cols = list(columns or [])
    extended = 0
    dropped = 0

    for _pass in range(3):
        # Pass A: Extend free endpoints onto nearest perpendicular beam/column within max_extend_ft
        for i in range(len(blist)):
            bg = blist[i]["geometry"]
            p1, p2 = _seg_pts(bg)
            horiz = abs(p2[1] - p1[1]) <= abs(p2[0] - p1[0])
            for end_key, pt, other_pt in (("startFt", p1, p2), ("endFt", p2, p1)):
                if _beam_endpoint_connected(pt, i, blist, cols):
                    continue
                pt_was_in = _point_inside_or_on_footprint(pt, footprint_poly, 0.65)
                best_pos = None
                best_gap = None
                dir_sign = 1.0 if (pt[0] >= other_pt[0] if horiz else pt[1] >= other_pt[1]) else -1.0
                for j in range(len(blist)):
                    if i == j:
                        continue
                    q1, q2 = _seg_pts(blist[j]["geometry"])
                    q_horiz = abs(q2[1] - q1[1]) <= abs(q2[0] - q1[0])
                    if horiz == q_horiz:
                        continue
                    if horiz:
                        qx = 0.5 * (q1[0] + q2[0])
                        qlo, qhi = min(q1[1], q2[1]) - 0.5, max(q1[1], q2[1]) + 0.5
                        step = (qx - pt[0]) * dir_sign
                        if qlo <= pt[1] <= qhi and -0.1 <= step <= max_extend_ft:
                            if pt_was_in and not _point_inside_or_on_footprint((qx, pt[1]), footprint_poly, 0.65):
                                continue
                            if best_gap is None or abs(step) < best_gap:
                                best_gap = abs(step)
                                best_pos = {"x": round(qx, 4), "y": round(pt[1], 4)}
                    else:
                        qy = 0.5 * (q1[1] + q2[1])
                        qlo, qhi = min(q1[0], q2[0]) - 0.5, max(q1[0], q2[0]) + 0.5
                        step = (qy - pt[1]) * dir_sign
                        if qlo <= pt[0] <= qhi and -0.1 <= step <= max_extend_ft:
                            if pt_was_in and not _point_inside_or_on_footprint((pt[0], qy), footprint_poly, 0.65):
                                continue
                            if best_gap is None or abs(step) < best_gap:
                                best_gap = abs(step)
                                best_pos = {"x": round(pt[0], 4), "y": round(qy, 4)}
                if best_pos is not None:
                    bg[end_key] = best_pos
                    extended += 1

        # Pass B: Drop any synthesized stub beam that STILL has an unconnected free end
        next_list = []
        changed = False
        for i, b in enumerate(blist):
            bg = b["geometry"]
            p1, p2 = _seg_pts(bg)
            c1 = _beam_endpoint_connected(p1, i, blist, cols)
            c2 = _beam_endpoint_connected(p2, i, blist, cols)
            if bg.get("synthesized") and not (c1 and c2):
                dropped += 1
                changed = True
                continue
            next_list.append(b)
        blist = next_list
        if not changed:
            break
    # Note: Do NOT force-extend beam ends that already rest cleanly on a column (columns=[])
    # — that previously shot cantilevered beams past corner columns into empty air where no wall exists!
    return blist, extended, dropped


def clamp_columns_flush_to_exterior_envelope(columns, walls, col_size_in=10.0):
    """Mathematically guarantee zero exterior column protrusion beyond W1 outer wall faces.
    For square column width b_c and exterior wall centerline envelope [wx0..wx1, wy0..wy1]
    with thickness t_w, outer faces sit at wx0 - t_w/2, wx1 + t_w/2, wy0 - t_w/2, wy1 + t_w/2.
    Every column center (cx, cy) is clamped into:
      cx in [wx0 - t_w/2 + b_c/2, wx1 + t_w/2 - b_c/2]
      cy in [wy0 - t_w/2 + b_c/2, wy1 + t_w/2 - b_c/2]
    Result: max outer protrusion == 0.00 in.
    """
    cols = list(columns or [])
    ext_walls = [w for w in (walls or []) if ((w.get("geometry") or {}).get("kind") or "").lower() == "external"]
    if not cols or not ext_walls:
        return cols, 0
    xs = []
    ys = []
    thks = []
    for w in ext_walls:
        wg = w.get("geometry") or {}
        s = wg.get("startFt") or {}
        e = wg.get("endFt") or {}
        xs.extend([float(s.get("x", 0.0)), float(e.get("x", 0.0))])
        ys.extend([float(s.get("y", 0.0)), float(e.get("y", 0.0))])
        t = float((w.get("parameters") or {}).get("thicknessIn") or 10.0)
        if t > 0:
            thks.append(t)
    wx0, wx1 = min(xs), max(xs)
    wy0, wy1 = min(ys), max(ys)
    tw_ft = (min(thks) if thks else float(col_size_in)) / 12.0
    bc_ft = float(col_size_in) / 12.0
    min_cx = wx0 - (tw_ft * 0.5) + (bc_ft * 0.5)
    max_cx = wx1 + (tw_ft * 0.5) - (bc_ft * 0.5)
    min_cy = wy0 - (tw_ft * 0.5) + (bc_ft * 0.5)
    max_cy = wy1 + (tw_ft * 0.5) - (bc_ft * 0.5)
    clamped = []
    moved_count = 0
    for c in cols:
        nc = dict(c)
        ng = dict(c.get("geometry") or {})
        cpt = dict(ng.get("centerFt") or {})
        ox = float(cpt.get("x", 0.0))
        oy = float(cpt.get("y", 0.0))
        nx = max(min_cx, min(max_cx, ox)) if min_cx <= max_cx else ox
        ny = max(min_cy, min(max_cy, oy)) if min_cy <= max_cy else oy
        if abs(nx - ox) > 1e-4 or abs(ny - oy) > 1e-4:
            moved_count += 1
            cpt["x"] = round(nx, 4)
            cpt["y"] = round(ny, 4)
            ng["centerFt"] = cpt
            nc["geometry"] = ng
        clamped.append(nc)
    return clamped, moved_count


def derive_and_snap_grids_to_columns(columns, existing_grids=None, snap_tol_ft=0.40, cluster_tol_ft=2.2, master_grids=None):
    """Build minimal clean X (A,B,C...) and Y (1,2,3...) datum grids — NO unnecessary C1/C2 or
    tight double-bubble grids (e.g., 1/2 at 0.90 ft or F/G at 1.33 ft). If master_grids is supplied,
    use it directly. Columns only snap to a grid when within snap_tol_ft (never drift structural walls!)."""
    cols = list(columns or [])
    if not cols:
        return cols, list(master_grids or []), {}

    if master_grids:
        new_grids = list(master_grids)
        final_x = [(float(g["positionFt"]), str(g["label"])) for g in new_grids if (g.get("axis") or "").upper() == "X"]
        final_y = [(float(g["positionFt"]), str(g["label"])) for g in new_grids if (g.get("axis") or "").upper() == "Y"]
    else:
        base_grids = list(existing_grids or [])

        def _cluster_axes(vals, tol):
            clusters = []
            for v in sorted(round(float(x), 2) for x in vals):
                if clusters and abs(v - clusters[-1][-1]) <= float(tol):
                    clusters[-1].append(v)
                else:
                    clusters.append([v])
            # Pick representative position (mode/median, keeping primary column line)
            return [round(cl[0], 2) if len(cl) == 1 else round(sum(cl) / float(len(cl)), 2) for cl in clusters]

        x_axes = _cluster_axes([((c.get("geometry") or c).get("centerFt") or {}).get("x", 0.0) for c in cols], cluster_tol_ft)
        y_axes = _cluster_axes([((c.get("geometry") or c).get("centerFt") or {}).get("y", 0.0) for c in cols], cluster_tol_ft)

        # Keep exact base grid line when close (<= snap_tol_ft)
        base_x = [round(float(g["positionFt"]), 2) for g in base_grids if (g.get("axis") or "").upper() == "X"]
        base_y = [round(float(g["positionFt"]), 2) for g in base_grids if (g.get("axis") or "").upper() == "Y"]
        x_axes = sorted(set(min(base_x, key=lambda b: abs(b - a)) if (base_x and min(abs(b - a) for b in base_x) <= snap_tol_ft) else a for a in x_axes))
        y_axes = sorted(set(min(base_y, key=lambda b: abs(b - a)) if (base_y and min(abs(b - a) for b in base_y) <= snap_tol_ft) else a for a in y_axes))

        min_x = min(x_axes) - 5.0
        max_x = max(x_axes) + 5.0
        min_y = min(y_axes) - 5.0
        max_y = max(y_axes) + 5.0

        new_grids = []
        alpha = "ABCDEFGHIJKLMNOPQRSTUVWXYZ"
        final_x = []
        for i, pos in enumerate(x_axes):
            lbl = alpha[i] if i < len(alpha) else "X{0}".format(i + 1)
            final_x.append((pos, lbl))
            new_grids.append({
                "id": "GRD-" + str(lbl),
                "label": str(lbl),
                "axis": "X",
                "positionFt": pos,
                "spanMinFt": round(min_y, 2),
                "spanMaxFt": round(max_y, 2),
            })

        final_y = []
        for j, pos in enumerate(y_axes):
            lbl = str(j + 1)
            final_y.append((pos, lbl))
            new_grids.append({
                "id": "GRD-" + str(lbl),
                "label": str(lbl),
                "axis": "Y",
                "positionFt": pos,
                "spanMinFt": round(min_x, 2),
                "spanMaxFt": round(max_x, 2),
            })

    snapped_cols = []
    col_grid_map = {}
    for c in cols:
        nc = dict(c)
        ng = dict(c.get("geometry") or {})
        cc = dict(ng.get("centerFt") or {})
        cx, cy = float(cc.get("x", 0.0)), float(cc.get("y", 0.0))
        nx_pos, nx_lbl = min(final_x, key=lambda pair: abs(pair[0] - cx)) if final_x else (cx, "A")
        ny_pos, ny_lbl = min(final_y, key=lambda pair: abs(pair[0] - cy)) if final_y else (cy, "1")
        # Snap column ONLY if within snap_tol_ft so merged tight display grids never pull real walls out of place!
        snapped_x = nx_pos if abs(nx_pos - cx) <= float(snap_tol_ft) else cx
        snapped_y = ny_pos if abs(ny_pos - cy) <= float(snap_tol_ft) else cy
        ng["centerFt"] = {"x": snapped_x, "y": snapped_y}
        ng["gridIntersection"] = "{0}-{1}".format(nx_lbl, ny_lbl)
        nc["geometry"] = ng
        snapped_cols.append(nc)
        col_grid_map[c.get("id") or ""] = ng["gridIntersection"]

    return snapped_cols, new_grids, col_grid_map


def prepare_floor_elements_for_build(elements, existing_grids=None, is_upper_floor=False, floor_prefix=None, drop_open_air_beams=True):
    """Apply pure-Python pre-build geometry normalization:
    0. Capture closed un-sliced exterior footprint polygon BEFORE slicing walls!
    1. Deduplicate any overlapping/close columns (< 2.8 ft), keeping the exterior one
    2. Unify all columns to a single uniform square size matching exterior wall width
    3. Synthesize missing footings so 100% of columns have a foundation (ground floor only)
    4. Slice ALL walls (W1 + W2) around ALL column faces (start, middle, end)
    5. Re-host and nudge doors/windows clear of column faces / wall ends
    6. Drop open-air overhang beams with no wall underneath (when drop_open_air_beams=True)
    7. Synthesize full interconnecting beam grid across columns AND above all W1/W2 walls (floor-scoped AUTO-BM IDs)
    8. Match EVERY beam width to its supporting column width & snap intersecting beam ends inside footprint
    9. Detect potential blocking/duplicate walls (returned separately for user confirmation)
    """
    raw = [normalize_element_record(e) for e in (elements or [])]
    id_prefix = floor_prefix if floor_prefix is not None else _derive_floor_id_prefix(raw)
    raw_footprint_poly = build_exterior_footprint_polygon(raw)
    raw_centroid = footprint_centroid(raw)
    walls = [e for e in raw if (e.get("category") or "").lower() == "wall"]
    raw_cols = [e for e in raw if (e.get("category") or "").lower() == "column"]
    deduped_cols, cols_deduped, dropped_col_ids = deduplicate_columns(raw_cols, min_dist_ft=2.8, centroid_xy=raw_centroid, walls=walls)
    # Drop stray isolated exterior posts (e.g. unattached Grid F terrace column + footing!)
    deduped_cols, stray_col_ids = filter_stray_exterior_columns(deduped_cols, walls, raw_footprint_poly, tol_ft=1.25)
    dropped_col_ids = dropped_col_ids | stray_col_ids
    cols_deduped += len(stray_col_ids)
    # Match uniform column width to exterior wall thickness (or mode square column size)
    ext_thks = [float((w.get("parameters") or {}).get("thicknessIn") or 0) for w in walls if ((w.get("geometry") or {}).get("kind") or "").lower() == "external"]
    # Uniform square column size across ALL exterior & interior columns: never exceed thinnest W1 wall
    # so columns stay flush with exterior walls (0.00 in protrusion) and share a single Revit type.
    pos_ext = [t for t in ext_thks if t > 0]
    uniform_col_in = min(pos_ext) if pos_ext else None
    sized_cols = unify_column_sizes(deduped_cols, target_in=uniform_col_in)
    # Snap every column cleanly onto a named X-Y grid intersection (tight 0.40 ft tol avoids drifting off walls)
    snapped_cols, aligned_grids, col_grid_map = derive_and_snap_grids_to_columns(sized_cols, existing_grids=existing_grids)
    cols, cols_clamped_flush = clamp_columns_flush_to_exterior_envelope(snapped_cols, walls, col_size_in=(uniform_col_in or 10.0))
    # Remove any footings belonging to dropped interior duplicate columns so no double foundation appears!
    ftgs = [
        e for e in raw
        if (e.get("category") or "").lower() == "footing"
        and ((e.get("geometry") or {}).get("columnBfId") not in dropped_col_ids)
    ]
    beams = [e for e in raw if (e.get("category") or "").lower() == "beam"]
    ops = [e for e in raw if (e.get("category") or "").lower() in ("door", "window", "opening")]
    others = [e for e in raw if (e.get("category") or "").lower() not in ("column", "footing", "wall", "beam", "door", "window", "opening")]

    if is_upper_floor:
        # Upper floors (Level 2+) NEVER synthesize or place footings below grade.
        ftgs = []
        synth_ftgs = []
        all_ftgs = []
    else:
        synth_ftgs = synthesize_missing_column_footings(cols, ftgs, id_prefix=id_prefix)
        all_ftgs = ftgs + synth_ftgs

    walls, walls_overlap_dropped, wall_remap = dedupe_overlapping_walls(walls)
    walls = close_exterior_wall_corners(walls, snap_tol_ft=0.90)
    if wall_remap:
        remapped_ops = []
        for _op in ops:
            _og = dict(_op.get("geometry") or {})
            _hid = _og.get("hostWallBfId")
            if _hid in wall_remap:
                _og["hostWallBfId"] = wall_remap[_hid]
                _op = dict(_op, geometry=_og)
            remapped_ops.append(_op)
        ops = remapped_ops
    sliced_walls = []
    for w in walls:
        sliced_walls.extend(slice_wall_around_columns(w, cols))

    stairs = [e for e in raw if (e.get("category") or "").lower() == "stair"]
    slabs_raw = [e for e in others if (e.get("category") or "").lower() == "slab"]
    non_slab_others = [e for e in others if (e.get("category") or "").lower() != "slab"]
    filtered_ops, stair_win_removed = filter_windows_clashing_stairs(ops, stairs)
    rehosted_ops, adjusted_ops = rehost_and_reposition_openings(filtered_ops, sliced_walls)
    rehosted_ops, ops_overlap_dropped = dedupe_overlapping_openings(rehosted_ops, min_gap_ft=0.15, sliced_walls=sliced_walls)
    doors_only = [e for e in rehosted_ops if (e.get("category") or "").lower() == "door"]
    kept_slabs, outdoor_slabs_removed = filter_unenclosed_outdoor_slabs(slabs_raw, doors=doors_only)
    # Close the main floor slab band flush to the exterior wall outer face (eliminates L1/L2 daylight slit!)
    if raw_footprint_poly:
        eff_ext_in = uniform_col_in if (uniform_col_in and uniform_col_in > 0) else 12.0
        closed_poly = build_closed_slab_polygon(raw_footprint_poly, eff_ext_in)
        poly_pts = [{"x": p[0], "y": p[1]} for p in closed_poly]
        stair_holes = []
        if is_upper_floor and stairs:
            for st_el in stairs:
                sg = st_el.get("geometry") or {}
                sp1 = sg.get("startFt") or {}
                sp2 = sg.get("endFt") or {}
                sx1, sy1 = float(sp1.get("x", 0.0)), float(sp1.get("y", 0.0))
                sx2, sy2 = float(sp2.get("x", 0.0)), float(sp2.get("y", 0.0))
                hw = max(1.25, float((st_el.get("parameters") or {}).get("widthIn") or 36.0) / 24.0 - 0.15)
                if math.hypot(sx2 - sx1, sy2 - sy1) < 2.0:
                    continue
                is_v = abs(sy2 - sy1) >= abs(sx2 - sx1)
                if is_v:
                    hx0, hx1 = sx1 - hw, sx1 + hw
                    hy0, hy1 = min(sy1, sy2) + 0.35, max(sy1, sy2) - 0.35
                else:
                    hx0, hx1 = min(sx1, sx2) + 0.35, max(sx1, sx2) - 0.35
                    hy0, hy1 = sy1 - hw, sy1 + hw
                # Clamp hole safely inside outer slab polygon so Floor.Create never fails on boundary touch
                corners = [(hx0, hy0), (hx1, hy0), (hx1, hy1), (hx0, hy1)]
                if all(point_in_polygon(pt, closed_poly) for pt in corners) and (hx1 - hx0) >= 1.8 and (hy1 - hy0) >= 2.5:
                    stair_holes.append([
                        {"x": round(hx0, 3), "y": round(hy0, 3)},
                        {"x": round(hx1, 3), "y": round(hy0, 3)},
                        {"x": round(hx1, 3), "y": round(hy1, 3)},
                        {"x": round(hx0, 3), "y": round(hy1, 3)},
                    ])
        # Collect interior stepped slab regions (e.g. -550mm sunken Living or -5" Bath) so main S1 cuts cleanly around them
        stepped_holes = []
        main_slab_indices = []
        for idx_s, s_el in enumerate(kept_slabs):
            sg = s_el.get("geometry") or {}
            skind = (sg.get("kind") or "").lower()
            if skind == "interior_stepped":
                spoly = sg.get("polygonFt") or []
                if len(spoly) >= 3:
                    stepped_holes.append([{"x": round(float(p["x"]), 3), "y": round(float(p["y"]), 3)} for p in spoly])
            else:
                main_slab_indices.append(idx_s)
        all_holes = list(stair_holes) + stepped_holes

        if main_slab_indices:
            main_idx = main_slab_indices[0]
            updated_slabs = []
            for idx_s, s_el in enumerate(kept_slabs):
                if idx_s == main_idx:
                    sg = dict(s_el.get("geometry") or {})
                    sg["polygonFt"] = poly_pts
                    if all_holes:
                        sg["stairOpeningsFt"] = all_holes
                    s_el = dict(s_el, geometry=sg)
                updated_slabs.append(s_el)
            kept_slabs = updated_slabs
        else:
            slab_geom = {"polygonFt": poly_pts}
            if all_holes:
                slab_geom["stairOpeningsFt"] = all_holes
            main_slab = {
                "id": "{0}-AUTO-SLB-01".format(id_prefix),
                "bfCode": "S1",
                "category": "slab",
                "familyName": "Floor",
                "typeName": "S1",
                "geometry": slab_geom,
                "parameters": {"thicknessIn": 5.0},
            }
            kept_slabs = [main_slab] + kept_slabs
    others = kept_slabs + non_slab_others

    # Exclude stairwell void beams, synthesize column-to-column & full-wall framing, split monolithic spans at columns, and analyze loads
    stair_zones = compute_stair_exclusion_zones(stairs)
    beams_open_air_dropped = 0
    if drop_open_air_beams and raw_footprint_poly:
        beams, beams_open_air_dropped = filter_unsupported_open_air_beams(beams, walls, raw_footprint_poly)

    eff_col_w_in = float(cols[0]["parameters"]["widthIn"]) if cols else 10.0
    synth_beams = synthesize_full_beam_system(
        cols, walls, beams, default_width_in=eff_col_w_in, id_prefix=id_prefix, stair_zones=stair_zones)
    # Re-filter synthesized column beams that span across open terrace air (e.g. to an isolated terrace post)
    if drop_open_air_beams and raw_footprint_poly:
        synth_beams, oa_synth = filter_unsupported_open_air_beams(synth_beams, walls, raw_footprint_poly)
        beams_open_air_dropped += oa_synth
    stair_cleared_beams, beams_stair_clipped = filter_beams_crossing_stairwells(beams + synth_beams, stair_zones)
    split_beams, beams_col_split = split_beams_at_columns(stair_cleared_beams, cols)
    matched_beams, beams_width_matched = match_beam_widths_to_columns(split_beams, cols)
    snapped_beams, beams_snapped = snap_and_extend_intersecting_beams(matched_beams, footprint_poly=raw_footprint_poly)
    ext_beams, beams_ext, beams_stub_dropped = connect_all_abrupt_beam_ends(snapped_beams, cols, footprint_poly=raw_footprint_poly)
    slab_thk_ref = float((kept_slabs[0].get("parameters") or {}).get("thicknessIn") or 5.0) if kept_slabs else 5.0
    all_beams, beam_analysis_summary = analyze_and_size_beams(ext_beams, cols, sliced_walls, slab_thickness_in=slab_thk_ref)
    blockages = detect_room_blockages(sliced_walls, rehosted_ops)

    return {
        "elements": cols + all_ftgs + sliced_walls + all_beams + rehosted_ops + others,
        "footprintPoly": raw_footprint_poly,
        "centroid": raw_centroid,
        "grids": aligned_grids,
        "columnGridMap": col_grid_map,
        "stats": {
            "columns": len(cols),
            "columnsDeduped": cols_deduped,
            "strayColumnsDropped": len(stray_col_ids),
            "droppedColumnIds": sorted(dropped_col_ids),
            "uniformColIn": float(cols[0]["parameters"]["widthIn"]) if cols else 0.0,
            "gridsCount": len(aligned_grids),
            "footingsOrig": len(ftgs),
            "footingsSynth": len(synth_ftgs),
            "wallsOrig": len(walls),
            "wallsSliced": len(sliced_walls),
            "beamsOrig": len(beams),
            "beamsSynth": len(synth_beams),
            "beamsWidthMatched": beams_width_matched,
            "beamsColSplit": beams_col_split,
            "beamsStairClipped": beams_stair_clipped,
            "beamAnalysis": beam_analysis_summary,
            "beamsSnapped": beams_snapped + beams_ext,
            "beamsStubsDropped": beams_stub_dropped,
            "beamsOpenAirDropped": beams_open_air_dropped,
            "stairWindowsRemoved": stair_win_removed,
            "outdoorSlabsRemoved": outdoor_slabs_removed,
            "openingsAdjusted": adjusted_ops,
            "blockageWarnings": len(blockages),
        },
        "blockages": blockages,
    }


def trim_wall_endpoints_to_columns(start_ft, end_ft, columns, snap_tol_ft=0.75, min_len_ft=0.1):
    """Trim wall start/end points back to the face of corner/junction columns along the wall axis."""
    x1, y1 = float(start_ft.get("x", 0.0)), float(start_ft.get("y", 0.0))
    x2, y2 = float(end_ft.get("x", 0.0)), float(end_ft.get("y", 0.0))
    dx = x2 - x1
    dy = y2 - y1
    seg_len = math.hypot(dx, dy)
    if seg_len < min_len_ft or not columns:
        return dict(start_ft), dict(end_ft), False

    ux = dx / seg_len
    uy = dy / seg_len
    s_start = 0.0
    s_end = seg_len
    trimmed = False

    for col in columns:
        c = (col.get("geometry") or {}).get("centerFt") or col.get("centerFt") or {}
        cx, cy = float(c.get("x", 0.0)), float(c.get("y", 0.0))
        parms = col.get("parameters") or {}
        w_in = float(parms.get("widthIn") or col.get("widthIn") or 10.0)
        d_in = float(parms.get("depthIn") or col.get("depthIn") or w_in)
        w_ft = w_in / 12.0
        d_ft = d_in / 12.0
        max_half = max(w_ft, d_ft) * 0.5
        half_proj = abs(ux) * (w_ft * 0.5) + abs(uy) * (d_ft * 0.5)

        rx = cx - x1
        ry = cy - y1
        s_col = rx * ux + ry * uy
        perp = abs(-rx * uy + ry * ux)
        if perp > max_half + 0.35:
            continue

        dist_start = abs(s_col - 0.0)
        dist_end = abs(seg_len - s_col)
        if dist_start <= max_half + float(snap_tol_ft) and s_col + half_proj > s_start:
            cand = s_col + half_proj
            if s_end - cand >= min_len_ft:
                s_start = cand
                trimmed = True
        elif dist_end <= max_half + float(snap_tol_ft) and s_col - half_proj < s_end:
            cand = s_col - half_proj
            if cand - s_start >= min_len_ft:
                s_end = cand
                trimmed = True

    if not trimmed or (s_end - s_start) < min_len_ft:
        return dict(start_ft), dict(end_ft), False

    return (
        {"x": round(x1 + ux * s_start, 4), "y": round(y1 + uy * s_start, 4)},
        {"x": round(x1 + ux * s_end, 4), "y": round(y1 + uy * s_end, 4)},
        True,
    )


def _beam_covers_pair(beam, p1, p2, tol_ft=1.5):
    bp1, bp2 = _seg_pts(beam.get("geometry") or beam)
    d_fwd = math.hypot(bp1[0] - p1[0], bp1[1] - p1[1]) + math.hypot(bp2[0] - p2[0], bp2[1] - p2[1])
    d_rev = math.hypot(bp1[0] - p2[0], bp1[1] - p2[1]) + math.hypot(bp2[0] - p1[0], bp2[1] - p1[1])
    return min(d_fwd, d_rev) <= float(tol_ft) * 2.0


def synthesize_column_intersection_beams(columns, existing_beams, default_width_in=9.0, default_depth_in=12.0, axis_tol_ft=0.25, dup_tol_ft=1.5, id_prefix=""):
    """Add orthogonal B1 beams between nearest adjacent aligned columns wherever no beam already spans them."""
    cols = list(columns or [])
    if len(cols) < 2:
        return []
    prefix = "{0}-".format(id_prefix.strip("-")) if id_prefix else ""
    existing = list(existing_beams or [])
    existing_pairs = set()
    for b in existing:
        bg = b.get("geometry") or b
        sc = bg.get("startColumnBfId")
        ec = bg.get("endColumnBfId")
        if sc and ec:
            existing_pairs.add(tuple(sorted((sc, ec))))

    def _cxy(col):
        c = (col.get("geometry") or {}).get("centerFt") or col.get("centerFt") or {}
        return float(c.get("x", 0.0)), float(c.get("y", 0.0))

    seen_pairs = set(existing_pairs)
    synth = []
    idx_counter = 1

    for i in range(len(cols)):
        c1 = cols[i]
        id1 = c1.get("id") or c1.get("bfId") or "COL-{0}".format(i + 1)
        x1, y1 = _cxy(c1)

        # Nearest neighbor in each cardinal direction (+X, -X, +Y, -Y)
        nearest = {"px": None, "nx": None, "py": None, "ny": None}
        for j in range(len(cols)):
            if i == j:
                continue
            c2 = cols[j]
            x2, y2 = _cxy(c2)
            dx = x2 - x1
            dy = y2 - y1
            if abs(dy) <= float(axis_tol_ft) and abs(dx) > 1.0:
                key = "px" if dx > 0 else "nx"
                dist = abs(dx)
                if nearest[key] is None or dist < nearest[key][0]:
                    nearest[key] = (dist, j, x2, y2)
            elif abs(dx) <= float(axis_tol_ft) and abs(dy) > 1.0:
                key = "py" if dy > 0 else "ny"
                dist = abs(dy)
                if nearest[key] is None or dist < nearest[key][0]:
                    nearest[key] = (dist, j, x2, y2)

        for key in ("px", "nx", "py", "ny"):
            item = nearest[key]
            if item is None:
                continue
            _, j, x2, y2 = item
            c2 = cols[j]
            id2 = c2.get("id") or c2.get("bfId") or "COL-{0}".format(j + 1)
            pair = tuple(sorted((id1, id2)))
            if pair in seen_pairs:
                continue
            if any(_beam_covers_pair(b, (x1, y1), (x2, y2), dup_tol_ft) for b in existing):
                seen_pairs.add(pair)
                continue
            # Also skip if collinear existing beam passes through both column centers
            covered_by_collinear = False
            for b in existing:
                bp1, bp2 = _seg_pts(b.get("geometry") or b)
                if abs(bp1[1] - bp2[1]) <= axis_tol_ft and abs(y1 - bp1[1]) <= axis_tol_ft and abs(y2 - bp1[1]) <= axis_tol_ft:
                    lo, hi = min(bp1[0], bp2[0]) - dup_tol_ft, max(bp1[0], bp2[0]) + dup_tol_ft
                    if lo <= x1 <= hi and lo <= x2 <= hi:
                        covered_by_collinear = True
                        break
                if abs(bp1[0] - bp2[0]) <= axis_tol_ft and abs(x1 - bp1[0]) <= axis_tol_ft and abs(x2 - bp1[0]) <= axis_tol_ft:
                    lo, hi = min(bp1[1], bp2[1]) - dup_tol_ft, max(bp1[1], bp2[1]) + dup_tol_ft
                    if lo <= y1 <= hi and lo <= y2 <= hi:
                        covered_by_collinear = True
                        break
            if covered_by_collinear:
                seen_pairs.add(pair)
                continue

            seen_pairs.add(pair)
            synth.append({
                "id": "{0}AUTO-BM-{1:02d}".format(prefix, idx_counter),
                "bfCode": "B1",
                "category": "beam",
                "ownerCategory": "beams",
                "familyName": "Concrete-Rectangular Beam",
                "typeName": "B1",
                "geometry": {
                    "startFt": {"x": round(x1, 4), "y": round(y1, 4)},
                    "endFt": {"x": round(x2, 4), "y": round(y2, 4)},
                    "startColumnBfId": id1,
                    "endColumnBfId": id2,
                    "synthesized": True,
                },
                "parameters": {
                    "widthIn": float(default_width_in),
                    "depthIn": float(default_depth_in),
                },
            })
            idx_counter += 1
    return synth


def find_matching_footing(column_el, footing_elements, max_dist_ft=1.0):
    """Find the footing supporting a column (by columnBfId first; unclaimed nearest center as fallback)."""
    col_id = column_el.get("id") or column_el.get("bfId")
    cg = column_el.get("geometry") or column_el
    cc = cg.get("centerFt") or {}
    cx, cy = float(cc.get("x", 0.0)), float(cc.get("y", 0.0))
    for f in (footing_elements or []):
        fg = f.get("geometry") or f
        if col_id and (fg.get("columnBfId") == col_id or f.get("columnBfId") == col_id):
            return f
    best = None
    best_d = None
    for f in (footing_elements or []):
        fg = f.get("geometry") or f
        # Never let a different column steal a footing explicitly assigned to another column
        assigned_col = fg.get("columnBfId") or f.get("columnBfId")
        if assigned_col and col_id and assigned_col != col_id:
            continue
        fc = fg.get("centerFt") or {}
        d = math.hypot(float(fc.get("x", 0.0)) - cx, float(fc.get("y", 0.0)) - cy)
        if d <= float(max_dist_ft) and (best_d is None or d < best_d):
            best_d = d
            best = f
    return best


def compute_interior_wall_top_offset_ft(wall_el, beam_elements, default_beam_depth_in=12.0, overlap_tol_ft=1.0, slab_thickness_in=5.0):
    """Return negative top offset (ft) from upper level so walls attach flush to bottom of beams beneath slab."""
    slab_in = max(0.0, float(slab_thickness_in or 0.0))
    if not beam_elements:
        return -round(slab_in / 12.0, 4) if slab_in > 0 else 0.0
    wg = wall_el.get("geometry") or wall_el
    p1, p2 = _seg_pts(wg)
    w_horiz = abs(p2[1] - p1[1]) <= abs(p2[0] - p1[0])
    matched_depth_in = None
    for b in beam_elements:
        bg = b.get("geometry") or b
        bp = b.get("parameters") or b
        bp1, bp2 = _seg_pts(bg)
        b_horiz = abs(bp2[1] - bp1[1]) <= abs(bp2[0] - bp1[0])
        if w_horiz and b_horiz and abs(p1[1] - bp1[1]) <= overlap_tol_ft:
            if max(p1[0], p2[0]) >= min(bp1[0], bp2[0]) - overlap_tol_ft and min(p1[0], p2[0]) <= max(bp1[0], bp2[0]) + overlap_tol_ft:
                matched_depth_in = float(bp.get("depthIn") or default_beam_depth_in)
                break
        if (not w_horiz) and (not b_horiz) and abs(p1[0] - bp1[0]) <= overlap_tol_ft:
            if max(p1[1], p2[1]) >= min(bp1[1], bp2[1]) - overlap_tol_ft and min(p1[1], p2[1]) <= max(bp1[1], bp2[1]) + overlap_tol_ft:
                matched_depth_in = float(bp.get("depthIn") or default_beam_depth_in)
                break
    depth_in = matched_depth_in if matched_depth_in is not None else float(default_beam_depth_in)
    return -round((slab_in + depth_in) / 12.0, 4)


def _detect_brick_side(doc, wall_type):
    """Inspect CompoundStructure layers to report whether brick is on exterior (layer 0) or interior (last)."""
    try:
        cs = wall_type.GetCompoundStructure()
        if cs is None or cs.LayerCount < 1:
            return "unknown"
        layers = list(cs.GetLayers())
        n = len(layers)
        for i in range(n):
            mid = layers[i].MaterialId
            if mid is None or mid == ElementId.InvalidElementId:
                continue
            mat = doc.GetElement(mid)
            mname = _get_element_name(mat).lower() if mat is not None else ""
            if "brick" in mname or "masonry" in mname:
                if i == 0 or i < n * 0.5:
                    return "ext"
                return "int"
    except Exception:
        pass
    return "unknown"


def _end_touches_column(pt_xy, columns, tol_ft=1.25):
    for col in (columns or []):
        c = (col.get("geometry") or col).get("centerFt") or {}
        if math.hypot(float(c.get("x", 0.0)) - pt_xy[0], float(c.get("y", 0.0)) - pt_xy[1]) <= float(tol_ft):
            return True
    return False


def _orient_and_anchor_wall(doc, wall, is_external, footprint_poly, centroid_xy, diag_log=None, bf_id="", columns=None):
    """Regenerate, disallow wall auto-joins ONLY at column-touching ends (clean miter at wall-wall corners!),
    flip exterior wall so brick faces OUT, set Core Face: Exterior."""
    flipped = False
    try:
        loc_j = wall.Location
        if loc_j is not None and hasattr(loc_j, "Curve") and loc_j.Curve is not None:
            e0 = loc_j.Curve.GetEndPoint(0)
            e1 = loc_j.Curve.GetEndPoint(1)
            if _end_touches_column((e0.X, e0.Y), columns):
                WallUtils.DisallowWallJoinAtEnd(wall, 0)
            else:
                WallUtils.AllowWallJoinAtEnd(wall, 0)
            if _end_touches_column((e1.X, e1.Y), columns):
                WallUtils.DisallowWallJoinAtEnd(wall, 1)
            else:
                WallUtils.AllowWallJoinAtEnd(wall, 1)
    except Exception:
        pass
    try:
        doc.Regenerate()
    except Exception:
        pass
    if is_external:
        try:
            wt = doc.GetElement(wall.GetTypeId())
            wt_name = _get_element_name(wt) if wt is not None else "?"
            brick_side = _detect_brick_side(doc, wt) if wt is not None else "unknown"
            loc = wall.Location
            if loc is not None and hasattr(loc, "Curve") and loc.Curve is not None:
                mid = loc.Curve.Evaluate(0.5, True)
                ori = wall.Orientation
                ori_in = needs_exterior_wall_flip((mid.X, mid.Y), (ori.X, ori.Y), footprint_poly, centroid_xy)
                # Flip if exterior side faces IN, OR if brick layer is on interior side while Orientation faces OUT
                should_flip = (not ori_in) if (brick_side == "int") else ori_in
                if should_flip:
                    wall.Flip()
                    flipped = True
                    try:
                        doc.Regenerate()
                    except Exception:
                        pass
                if diag_log is not None and len(diag_log) < 5:
                    diag_log.append("{0}: wt='{1}' brickSide={2} ori=({3:.2f},{4:.2f}) oriIn={5} flipped={6}".format(
                        bf_id, wt_name, brick_side, ori.X, ori.Y, ori_in, flipped))
        except Exception as ex:
            if diag_log is not None and len(diag_log) < 5:
                diag_log.append("{0}: orient_err={1}".format(bf_id, ex))
    try:
        lp = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)
        if lp is not None and not lp.IsReadOnly:
            lp.Set(int(WallLocationLine.CoreExterior))
    except Exception:
        pass
    return flipped


def _orient_exterior_opening(inst, host_wall):
    """Flip door/window hosted on an exterior wall so its exterior face matches the wall's outward normal."""
    try:
        if not isinstance(host_wall, Wall):
            return False
        h_ori = host_wall.Orientation
        f_ori = inst.FacingOrientation
        if needs_opening_flip((f_ori.X, f_ori.Y), (h_ori.X, h_ori.Y)):
            if inst.CanFlipFacing:
                inst.flipFacing()
                return True
    except Exception:
        pass
    return False


def _snap_footing_top_to_level(doc, footing_inst, target_top_z):
    """Ensure a footing's top face (BoundingBox.Max.Z) sits flush at target_top_z (no gap to column base)."""
    try:
        doc.Regenerate()
        bb = footing_inst.get_BoundingBox(None)
        if bb is None:
            return
        delta = float(target_top_z) - float(bb.Max.Z)
        if abs(delta) > 1e-3:
            off_p = footing_inst.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)
            if off_p is not None and not off_p.IsReadOnly:
                off_p.Set(float(off_p.AsDouble()) + delta)
            else:
                ElementTransformUtils.MoveElement(doc, footing_inst.Id, XYZ(0.0, 0.0, delta))
    except Exception:
        pass


def build_bf_id_index(doc):
    """Scan active Revit doc ONCE and return {BF_ID: Element} so re-runs update in place instead of duplicating."""
    index = {}
    if not HAS_REVIT or doc is None:
        return index
    for el in FilteredElementCollector(doc).WhereElementIsNotElementType():
        try:
            p = el.LookupParameter("BF_ID")
            if p is not None and p.HasValue:
                val = p.AsString()
                if val and val not in index:
                    index[val] = el
        except Exception:
            continue
    return index


def _sized_type_name(base_code, cat, parms):
    """Ensure two different sizes NEVER share one Revit FamilySymbol type name (fixes WIN1 58\" vs 36\" cut error!)."""
    code = family_loader.sanitize_revit_name(base_code or cat.upper())
    p = parms or {}
    w = p.get("widthIn")
    h = p.get("heightIn")
    d = p.get("depthIn")
    l = p.get("lengthIn")
    if cat in ("door", "window") and w is not None and h is not None:
        return "{0}-{1}x{2}".format(code, _format_thickness_label(w), _format_thickness_label(h))
    if cat in ("column", "beam") and w is not None and d is not None:
        return "{0}-{1}x{2}".format(code, _format_thickness_label(w), _format_thickness_label(d))
    if cat == "footing" and w is not None and l is not None:
        return "{0}-{1}x{2}".format(code, _format_thickness_label(l), _format_thickness_label(w))
    return code


def _update_existing_in_place(doc, env, existing_el, el, geom, parms, diag):
    """Idempotent in-place parameter/type update for an existing BF_ID element (zero duplicates)."""
    cat = (el.get("category") or "").lower()
    bf_code = el.get("bfCode", "")
    changed = False
    try:
        if cat == "wall":
            wt = _resolve_wall_type(doc, parms.get("wallType") or el.get("typeName") or bf_code, parms.get("thicknessIn"))
            if wt is not None and existing_el.GetTypeId() != wt.Id:
                existing_el.ChangeTypeId(wt.Id)
                changed = True
        elif cat in ("door", "window"):
            sill_val = parms.get("sillIn")
            if sill_val is not None:
                sp = existing_el.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)
                if sp is not None and not sp.IsReadOnly and abs(float(sp.AsDouble()) - (float(sill_val) / 12.0)) > 1e-4:
                    sp.Set(float(sill_val) / 12.0)
                    changed = True
        elif cat in ("column", "beam", "footing"):
            sized_type = _sized_type_name(el.get("typeName") or bf_code, cat, parms)
            sym = family_loader.find_or_load_symbol(
                doc, env, bf_code, el.get("familyName", ""), sized_type,
                parms.get("widthIn"), parms.get("heightIn"),
                depth_in=parms.get("depthIn") or parms.get("lengthIn"),
                category=cat, diag_out=diag,
            )
            if sym is not None and isinstance(existing_el, FamilyInstance) and existing_el.Symbol.Id != sym.Id:
                existing_el.Symbol = sym
                changed = True
    except Exception:
        pass
    return changed


# ---------------------------------------------------------------------------
# Component 7: Clean Chain (Normalized ft JSON, Ownership, Ambiguity, Datum,
# Import Log JSON, Live BF_ID Read-Back)
# ---------------------------------------------------------------------------

def enforce_category_ownership(elements, only_category=None):
    """Enforce strict single-category ownership so nothing imports twice.
    Example: stair landings always belong to 'stairs', never 'slabs'/'floors'."""
    out = []
    seen_ids = set()
    only = (only_category or "").strip().lower() or None
    for el in (elements or []):
        item = dict(el)
        cat = (item.get("category") or "").lower()
        geom = item.get("geometry") or {}
        kind = (geom.get("kind") or "").lower()
        if kind in ("landing", "stair_landing", "stair-landing") or "landing" in (item.get("typeName") or "").lower():
            item["category"] = "stair"
            item["ownerCategory"] = "stairs"
            cat = "stair"
        elif not item.get("ownerCategory"):
            item["ownerCategory"] = {
                "wall": "walls",
                "column": "columns",
                "beam": "beams",
                "footing": "foundation",
                "slab": "slabs",
                "stair": "stairs",
                "roof": "roofs",
                "railing": "railings",
                "room": "rooms",
                "furniture": "furniture",
                "fixture": "furniture",
                "door": "openings",
                "window": "openings",
                "opening": "openings",
            }.get(cat, cat)

        if only and item["ownerCategory"] != only and cat != only:
            continue
        eid = item.get("id") or item.get("sourceId")
        if eid and eid in seen_ids:
            continue
        if eid:
            seen_ids.add(eid)
        out.append(item)
    return out


def normalize_to_builder_json(elements, floor_name="Ground Floor", level_elev_ft=0.0, floor_ht_ft=10.0,
                              top_level_name="Level 2", tof_level_name="Top of Footing", footing_top_offset_ft=-4.0,
                              grids=None):
    """Single upfront unit-conversion step producing builder-ready JSON strictly in Revit internal feet."""
    owned = enforce_category_ownership(elements)
    records = []
    has_ftg = any((e.get("category") or "").lower() == "footing" for e in owned)
    slab_thk_in = max([float((e.get("parameters") or {}).get("thicknessIn") or 5.0) for e in owned if (e.get("category") or "").lower() == "slab"] or [5.0])
    slab_thk_ft = round(slab_thk_in / 12.0, 4)
    for el in owned:
        cat = (el.get("category") or "").lower()
        geom = el.get("geometry") or {}
        parms = el.get("parameters") or {}
        is_ext_wall = (cat == "wall" and (geom.get("kind") or "").lower() == "external")

        base_lvl = floor_name
        top_lvl = top_level_name
        base_off_ft = float(parms.get("baseOffsetFt", 0.0))
        top_off_ft = float(parms.get("topOffsetFt", 0.0))
        if cat == "column" and has_ftg:
            base_lvl = tof_level_name
            top_lvl = top_level_name
        elif cat == "footing":
            base_lvl = tof_level_name
            top_lvl = tof_level_name
        elif cat == "beam":
            base_lvl = top_level_name
            top_lvl = top_level_name
            base_off_ft = -slab_thk_ft
            top_off_ft = -slab_thk_ft
        elif cat == "wall":
            top_lvl = top_level_name
            top_off_ft = -round((slab_thk_in + 12.0) / 12.0, 4)  # attach flush to beam soffit beneath slab

        params_ft = {}
        for k, v in parms.items():
            if v is None:
                continue
            if k.endswith("In") and isinstance(v, (int, float)):
                params_ft[k[:-2] + "Ft"] = round(float(v) / 12.0, 6)
            else:
                params_ft[k] = v

        records.append({
            "sourceId": el.get("id") or "",
            "bfCode": el.get("bfCode") or "",
            "category": cat,
            "ownerCategory": el.get("ownerCategory") or cat,
            "type": el.get("typeName") or el.get("bfCode") or "",
            "baseLevel": base_lvl,
            "topLevel": top_lvl,
            "baseOffsetFt": round(base_off_ft, 6),
            "topOffsetFt": round(top_off_ft, 6),
            "isExternal": is_ext_wall,
            "geometryFt": geom,
            "parametersFt": params_ft,
            "confidence": float(el.get("confidence", 1.0)),
        })

    levels = [
        {"sourceId": "LVL-GF", "name": floor_name, "elevationFt": float(level_elev_ft)},
        {"sourceId": "LVL-TOP", "name": top_level_name, "elevationFt": float(level_elev_ft) + float(floor_ht_ft)},
    ]
    if has_ftg:
        levels.insert(0, {"sourceId": "LVL-TOF", "name": tof_level_name, "elevationFt": float(level_elev_ft) + float(footing_top_offset_ft)})

    return {
        "schemaVersion": "2.0",
        "units": "revit-internal-feet",
        "datum": {"levels": levels, "grids": list(grids or [])},
        "elements": records,
    }


def find_ambiguities(elements, min_confidence=0.80):
    """Flag low-confidence or missing thickness/offset/level parameters BEFORE modifying the Revit doc."""
    issues = []
    for raw_el in (elements or []):
        el = normalize_element_record(raw_el)
        eid = el.get("id") or el.get("sourceId") or ""
        cat = (el.get("category") or "").lower()
        parms = el.get("parameters") or el.get("parametersFt") or {}
        conf = el.get("confidence")
        if conf is not None and float(conf) < float(min_confidence):
            issues.append({"sourceId": eid, "category": cat, "field": "confidence", "message": "Low confidence ({0:.2f})".format(float(conf))})
        if cat == "wall" and not (parms.get("thicknessIn") or parms.get("thicknessFt")):
            issues.append({"sourceId": eid, "category": cat, "field": "thickness", "message": "Missing wall thickness"})
        if cat == "column" and not (parms.get("widthIn") or parms.get("widthFt")):
            issues.append({"sourceId": eid, "category": cat, "field": "width", "message": "Missing column width"})
        if cat in ("door", "window") and not ((el.get("geometry") or el.get("geometryFt") or {}).get("hostWallBfId")):
            issues.append({"sourceId": eid, "category": cat, "field": "hostWallBfId", "message": "Missing host wall"})
    return issues


def ensure_datum_levels_and_grids(doc, datum_dict, floor_name="Ground Floor"):
    """Initialize Levels (Level.Create) and Grids (Grid.Create) from datum JSON, tagged with BF_ID."""
    if not HAS_REVIT or doc is None or not datum_dict:
        return {"levelsCreated": 0, "gridsCreated": 0}
    lvl_count = 0
    grd_count = 0
    levels = datum_dict.get("levels") or []
    grids = datum_dict.get("grids") or []

    existing_grids = {}
    for g in FilteredElementCollector(doc).OfClass(Grid):
        try:
            gname = _get_element_name(g)
            if gname:
                existing_grids[gname] = g
        except Exception:
            continue

    for lspec in levels:
        lname = lspec.get("name") or floor_name
        elev = float(lspec.get("elevationFt", 0.0))
        ex = None
        for lv in FilteredElementCollector(doc).OfClass(Level):
            if _get_element_name(lv) == lname or abs(lv.Elevation - elev) < 1e-3:
                ex = lv
                break
        if ex is None:
            ex = Level.Create(doc, elev)
            _set_element_name(ex, lname)
            lvl_count += 1
        shared_params.tag_element(ex, lspec.get("sourceId") or ("LVL-" + lname), "LVL", floor_name)

    for gspec in grids:
        label = family_loader.to_text(gspec.get("label") or gspec.get("id") or "")
        if not label:
            continue
        if label in existing_grids:
            shared_params.tag_element(existing_grids[label], gspec.get("id") or ("GRD-" + label), "GRD", floor_name)
            continue
        axis = (gspec.get("axis") or "X").upper()
        pos = float(gspec.get("positionFt", 0.0))
        span_lo = float(gspec.get("spanMinFt", -5.0))
        span_hi = float(gspec.get("spanMaxFt", 50.0))
        if axis == "X":
            p1, p2 = XYZ(pos, span_lo, 0.0), XYZ(pos, span_hi, 0.0)
        else:
            p1, p2 = XYZ(span_lo, pos, 0.0), XYZ(span_hi, pos, 0.0)
        try:
            gr = Grid.Create(doc, Line.CreateBound(p1, p2))
            _set_element_name(gr, label)
            shared_params.tag_element(gr, gspec.get("id") or ("GRD-" + label), "GRD", floor_name)
            existing_grids[label] = gr
            grd_count += 1
        except Exception:
            pass
    return {"levelsCreated": lvl_count, "gridsCreated": grd_count}


def clamp_stair_run_clear_of_wing_roofs(p1_xy, p2_xy, min_run_ft, same_floor_roof_polys=None, wall_bounds_xy=None, clearance_ft=0.75):
    """Ensure a ground-floor stair rising to an upper floor never pushes its top end under a same-floor wing roof.

    Pure Python (IronPython 2.7 safe). When span < min_run_ft, extends forward unless doing so would push p2
    inside any same-floor single-story wing roof polygon; in that case shifts p1 backward along -dir so p2 stays
    clear of the wing roof junction (by clearance_ft), landing cleanly inside the upper floor footprint.
    """
    x1, y1 = float(p1_xy[0]), float(p1_xy[1])
    x2, y2 = float(p2_xy[0]), float(p2_xy[1])
    dx, dy = x2 - x1, y2 - y1
    span = math.hypot(dx, dy)
    if span < 1e-6:
        return (x1, y1), (x2, y2)
    ux, uy = dx / span, dy / span
    target_run = max(span, float(min_run_ft or 0.0))
    cx2 = x1 + ux * target_run
    cy2 = y1 + uy * target_run

    shifted = False
    for poly in (same_floor_roof_polys or []):
        if not poly or len(poly) < 3:
            continue
        xs = [float(pt.get("x", 0.0)) for pt in poly]
        ys = [float(pt.get("y", 0.0)) for pt in poly]
        rx0, rx1 = min(xs), max(xs)
        ry0, ry1 = min(ys), max(ys)
        pad = 1.5
        if abs(uy) >= abs(ux):
            if not (rx0 - pad <= x1 <= rx1 + pad or rx0 - pad <= cx2 <= rx1 + pad):
                continue
            if uy > 0 and y1 < ry1 and cy2 > (ry0 - clearance_ft):
                cy2 = ry0 - clearance_ft
                y1 = cy2 - target_run * uy
                x1 = cx2 - target_run * ux
                shifted = True
            elif uy < 0 and y1 > ry0 and cy2 < (ry1 + clearance_ft):
                cy2 = ry1 + clearance_ft
                y1 = cy2 - target_run * uy
                x1 = cx2 - target_run * ux
                shifted = True
        else:
            if not (ry0 - pad <= y1 <= ry1 + pad or ry0 - pad <= cy2 <= ry1 + pad):
                continue
            if ux > 0 and x1 < rx1 and cx2 > (rx0 - clearance_ft):
                cx2 = rx0 - clearance_ft
                x1 = cx2 - target_run * ux
                y1 = cy2 - target_run * uy
                shifted = True
            elif ux < 0 and x1 > rx0 and cx2 < (rx1 + clearance_ft):
                cx2 = rx1 + clearance_ft
                x1 = cx2 - target_run * ux
                y1 = cy2 - target_run * uy
                shifted = True

    if shifted and wall_bounds_xy is not None:
        wx0, wy0, wx1, wy1 = wall_bounds_xy
        # Clamp p1 inside exterior wall bounds if backward shift overshoot occurred
        if uy > 0 and y1 < wy0 + 1.0:
            y1 = wy0 + 1.0
        elif uy < 0 and y1 > wy1 - 1.0:
            y1 = wy1 - 1.0
        if ux > 0 and x1 < wx0 + 1.0:
            x1 = wx0 + 1.0
        elif ux < 0 and x1 > wx1 - 1.0:
            x1 = wx1 - 1.0

    return (round(x1, 4), round(y1, 4)), (round(cx2, 4), round(cy2, 4))


def _create_stair_outside_tx(doc, base_level, top_level, el, floor_name, same_floor_roof_polys=None, wall_bounds_xy=None):
    """Create a straight Revit stair using StairsEditScope (must execute when NO Transaction is open)."""
    if not HAS_REVIT or not HAS_STAIRS_API or doc is None or base_level is None or top_level is None:
        return None, "StairsEditScope API unavailable in this Revit host."
    geom = el.get("geometry") or {}
    parms = el.get("parameters") or {}
    s = geom.get("startFt") or {}
    e = geom.get("endFt") or {}
    z = float(base_level.Elevation)
    p1 = XYZ(float(s.get("x", 0.0)), float(s.get("y", 0.0)), z)
    p2 = XYZ(float(e.get("x", 0.0)), float(e.get("y", 0.0)), z)
    span_ft = p1.DistanceTo(p2)
    if span_ft < 1.0:
        return None, "Stair run length is shorter than 1.0 ft."

    # Guarantee enough horizontal tread length to reach top_level without 'cannot reach top elevation' errors
    # (standard 7" max riser, 11" tread depth), while keeping top landing clear of any same-floor wing roof.
    rise_ft = max(1.0, float(top_level.Elevation) - z)
    est_risers = max(2, int(math.ceil(rise_ft / (7.0 / 12.0))))
    min_run_ft = max(rise_ft * 1.48, (est_risers - 1) * (11.0 / 12.0))
    np1, np2 = clamp_stair_run_clear_of_wing_roofs(
        (p1.X, p1.Y), (p2.X, p2.Y), min_run_ft,
        same_floor_roof_polys=same_floor_roof_polys,
        wall_bounds_xy=wall_bounds_xy,
        clearance_ft=0.75,
    )
    p1 = XYZ(np1[0], np1[1], z)
    p2 = XYZ(np2[0], np2[1], z)

    # Keep run width >= stair type minimum (default 3.5 ft so template types never emit Minimum Run Width warnings)
    req_width_ft = max(3.5, float(parms.get("widthIn") or 42.0) / 12.0)

    scope = StairsEditScope(doc, "Beamforge: " + (el.get("id") or "stair"))
    try:
        stairs_id = scope.Start(base_level.Id, top_level.Id)
        st_type_obj = doc.GetElement(doc.GetElement(stairs_id).GetTypeId()) if doc.GetElement(stairs_id) is not None else None
        if st_type_obj is not None:
            try:
                p_min_w = st_type_obj.get_Parameter(BuiltInParameter.STAIRS_TYPE_MIN_RUN_WIDTH)
                if p_min_w is not None and p_min_w.HasValue:
                    req_width_ft = max(req_width_ft, float(p_min_w.AsDouble()) + 0.1)
            except Exception:
                pass
        tx = Transaction(doc, "Beamforge Stair Run")
        tx.Start()
        _attach_warning_suppressor(tx, clear_after_rollback=True)
        try:
            run = StairsRun.CreateStraightRun(doc, stairs_id, Line.CreateBound(p1, p2), StairsRunJustification.Center)
            if run is not None:
                try:
                    run.ActualRunWidth = float(req_width_ft)
                except Exception:
                    pass
                try:
                    p_rw = run.get_Parameter(BuiltInParameter.STAIRS_RUN_ACTUAL_RUN_WIDTH)
                    if p_rw is not None and not p_rw.IsReadOnly:
                        p_rw.Set(float(req_width_ft))
                except Exception:
                    pass
            try:
                doc.Regenerate()
            except Exception:
                pass
            tx.Commit()
        except Exception as rex:
            _safe_rollback(tx)
            if scope.IsActive:
                scope.Cancel()
            return None, family_loader.to_text(rex)
        scope.Commit(_SuppressWarningsPreprocessor())
        st_el = doc.GetElement(stairs_id)
        if st_el is not None:
            # Tag BF_ID/BF_Code/BF_Floor inside an explicit Transaction AFTER scope.Commit()!
            tx_tag = Transaction(doc, "Beamforge Tag Stair: " + (el.get("id") or "stair"))
            tx_tag.Start()
            _attach_warning_suppressor(tx_tag, clear_after_rollback=True)
            try:
                shared_params.tag_element(st_el, el.get("id") or "", el.get("bfCode") or "STR", floor_name)
                tx_tag.Commit()
            except Exception:
                _safe_rollback(tx_tag)
        return st_el, None
    except Exception as ex:
        try:
            if scope.IsActive:
                scope.Cancel()
        except Exception:
            pass
        return None, family_loader.to_text(ex)


def readback_from_revit_doc(doc, expected_elements, loc_tol_in=2.0):
    """Query live geometry, type, and level directly from active Revit doc by BF_ID (never list-vs-list!)."""
    if not HAS_REVIT or doc is None:
        return {"ok": False, "queriedCount": 0, "mismatches": [{"bfId": None, "kind": "no_doc", "message": "No active Revit document."}]}
    idx = build_bf_id_index(doc)
    actual_records = []
    for exp in (expected_elements or []):
        bf_id = exp.get("id")
        if not bf_id or bf_id not in idx:
            continue
        el = idx[bf_id]
        p_code = el.LookupParameter("BF_Code")
        code = p_code.AsString() if (p_code is not None and p_code.HasValue) else ""
        rec = {"id": bf_id, "bfCode": code, "revitElementId": _element_id_int(el.Id), "geometry": {}}
        try:
            loc = el.Location
            if loc is not None:
                if hasattr(loc, "Curve") and loc.Curve is not None:
                    p0 = loc.Curve.GetEndPoint(0)
                    p1 = loc.Curve.GetEndPoint(1)
                    rec["geometry"]["startFt"] = {"x": round(p0.X, 4), "y": round(p0.Y, 4)}
                    rec["geometry"]["endFt"] = {"x": round(p1.X, 4), "y": round(p1.Y, 4)}
                elif isinstance(loc, LocationPoint) and loc.Point is not None:
                    rec["geometry"]["centerFt"] = {"x": round(loc.Point.X, 4), "y": round(loc.Point.Y, 4)}
        except Exception:
            pass
        actual_records.append(rec)

    res = verify_readback_records(expected_elements, actual_records, loc_tol_in=loc_tol_in)
    res["queriedCount"] = len(actual_records)
    # Disconnected element check (must be 0!)
    disconnected = find_disconnected_elements(expected_elements, tol_ft=1.5)
    res["disconnectedCount"] = len(disconnected)
    res["disconnectedElements"] = disconnected
    if disconnected:
        res["ok"] = False
        for d in disconnected:
            res.setdefault("mismatches", []).append({
                "bfId": d.get("id"),
                "kind": "disconnected",
                "message": d.get("reason") or "Disconnected element."
            })
    return res


def write_import_log(env, summary_dict, floor_name="floor"):
    """Persist structured JSON import log (timestamps, counts, skippedIds, invalid, inputHash, table) to logs dir."""
    import hashlib, json, os, time
    base_dir = (env or {}).get("BEAMFORGE_DATA_DIR") or os.path.join(os.environ.get("LOCALAPPDATA", "."), "Beamforge")
    log_dir = os.path.join(base_dir, "logs")
    if not os.path.isdir(log_dir):
        os.makedirs(log_dir)
    ts = time.strftime("%Y%m%d-%H%M%S", time.gmtime())
    safe_floor = "".join(ch if ch.isalnum() else "-" for ch in str(floor_name)).strip("-").lower() or "floor"
    payload = dict(summary_dict or {})
    payload.setdefault("timestampUtc", time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()))
    if "inputHash" not in payload:
        payload["inputHash"] = hashlib.sha256(json.dumps(payload.get("records", []), sort_keys=True).encode("utf-8")).hexdigest()[:16]
    out_path = os.path.join(log_dir, "import-{0}-{1}.json".format(safe_floor, ts))
    with open(out_path, "w") as f:
        json.dump(payload, f, indent=2)
    return out_path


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
    context_elements = job.get("contextElements") or elements
    order = job.get("transactionOrder") or [
        "foundation", "columns", "beams", "walls", "slabs", "openings", "stairs", "roofs", "railings", "ceilings", "rooms", "furniture"
    ]

    # Precompute structural geometry context once across the full floor
    ctx_columns = [e for e in context_elements if (e.get("category") or "").lower() == "column"]
    ctx_footings = [e for e in context_elements if (e.get("category") or "").lower() == "footing"]
    ctx_beams = [e for e in context_elements if (e.get("category") or "").lower() == "beam"]
    ctx_walls = [e for e in context_elements if (e.get("category") or "").lower() == "wall"]
    # Use explicit pre-slice closed exterior footprint polygon when supplied (sliced walls have column gaps!)
    ctx_poly = job.get("footprintPoly") or build_exterior_footprint_polygon(context_elements)
    ctx_centroid = job.get("centroid") or footprint_centroid(context_elements)
    has_footings = len(ctx_footings) > 0
    footing_depth_offset_ft = float(job.get("footingTopOffsetFt", -4.0))
    top_elev = level_elev + (floor_ht if floor_ht > 0 else 10.0)
    if abs(level_elev) <= 0.1:
        default_top_name = "Level 2"
    else:
        step_num = max(3, int(round(top_elev / max(floor_ht, 1.0))) + 1)
        default_top_name = "Level {0}".format(step_num)
    top_level_name = job.get("topLevelName") or default_top_name
    tof_level_name = job.get("topOfFootingLevelName", "Top of Footing")

    # Run full pre-build normalization (same pipeline as Manual mode!) when not already pre-normalized:
    # deduplicates/unifies columns, drops stray posts, slices walls around column faces, synthesizes
    # ground-floor footings + closed slab band, drops open-air overhang beams & dangling stubs,
    # matches beam widths to columns, connects abrupt beam ends, and derives column-hosting datum grids.
    id_prefix = _derive_floor_id_prefix(context_elements, floor_name=floor_name)
    datum_to_use = job.get("datum")
    pre_stats = {}
    if not job.get("preNormalized", False) and (not job.get("contextElements")) and (len(ctx_columns) > 0 or len(ctx_walls) > 0):
        # Upper floors: align exterior W1 walls + stack/extend columns concentrically over lower floor load path!
        if level_elev > 0.1:
            l_cols = job.get("lowerFloorColumns") or []
            l_ewalls = job.get("lowerFloorExteriorWalls") or []
            if l_cols or l_ewalls:
                ext_thks_u = [
                    float((w.get("parameters") or {}).get("thicknessIn") or 10.0)
                    for w in context_elements
                    if (w.get("category") or "").lower() == "wall" and ((w.get("geometry") or {}).get("kind") or "").lower() == "external"
                ]
                u_col_in = min([t for t in ext_thks_u if t > 0.5] or [10.0])
                context_elements, lp_stats = align_upper_floor_to_lower_load_path(
                    context_elements, l_cols, l_ewalls, col_size_in=u_col_in, id_prefix=id_prefix,
                )
        pre = prepare_floor_elements_for_build(
            context_elements,
            existing_grids=(datum_to_use or {}).get("grids") if datum_to_use else None,
            is_upper_floor=(level_elev > 0.1),
            floor_prefix=id_prefix,
            drop_open_air_beams=True,
        )
        elements = pre["elements"]
        context_elements = pre["elements"]
        pre_stats = pre.get("stats") or {}
        if not job.get("footprintPoly") and pre.get("footprintPoly"):
            ctx_poly = pre["footprintPoly"]
        if not job.get("centroid") and pre.get("centroid"):
            ctx_centroid = pre["centroid"]
        if not datum_to_use and pre.get("grids"):
            datum_to_use = {"grids": pre["grids"]}
        ctx_columns = [e for e in context_elements if (e.get("category") or "").lower() == "column"]
        ctx_footings = [e for e in context_elements if (e.get("category") or "").lower() == "footing"]
        ctx_beams = [e for e in context_elements if (e.get("category") or "").lower() == "beam"]
        has_footings = len(ctx_footings) > 0

    ext_wall_ids = set(
        e.get("id") for e in context_elements
        if (e.get("category") or "").lower() == "wall" and ((e.get("geometry") or {}).get("kind") or "").lower() == "external"
    )
    geom_ctx = {
        "columns": ctx_columns,
        "footings": ctx_footings,
        "beams": ctx_beams,
        "footprintPoly": ctx_poly,
        "centroid": ctx_centroid,
        "hasFootings": has_footings,
        "footingTopElev": level_elev + footing_depth_offset_ft,
        "extWallIds": ext_wall_ids,
        "slabThicknessIn": max(
            [float((s.get("parameters") or {}).get("thicknessIn") or 5.0) for s in context_elements if (s.get("category") or "").lower() == "slab"] or [5.0]
        ),
        "wallBaseToPlinth": bool(job.get("wallBaseToPlinth", True)),
        "trimTopFloorColumnsToBeamTop": bool(job.get("trimTopFloorColumnsToBeamTop", True)),
        "addRoofSlab": bool(job.get("addRoofSlab", False)),
        "hasRoofSlab": bool(job.get("addRoofSlab", False)),
        "isTopFloor": bool(job.get("isTopFloor", level_elev > 0.1)),
        "allowBrick": bool(job.get("allowBrick", False)),
        "exteriorMaterial": job.get("exteriorMaterial") or "concrete-smooth",
        "interiorMaterial": job.get("interiorMaterial") or "gypsum",
        "topLevel": None,
        "tofLevel": None,
    }

    outcomes = []
    errors = []
    walls_by_bf_id = {}
    built_for_tags = {"wall": [], "door": [], "window": [], "column": [], "room": []}
    level_cache = {}
    new_count = 0
    updated_count = 0
    skipped_count = 0
    invalid_count = 0
    skipped_ids = []

    # Pre-index existing BF_ID elements in active doc so re-runs NEVER duplicate columns/walls/etc.!
    existing_by_bf_id = build_bf_id_index(doc)

    datum_stats = {"levelsCreated": 0, "gridsCreated": 0}
    # Transaction 0: Shared parameters & Datum Levels/Grids (Level.Create + Grid.Create, BF_ID tagged)
    t_init = Transaction(doc, "Beamforge Init: " + floor_name)
    t_init.Start()
    _attach_warning_suppressor(t_init, clear_after_rollback=True)
    try:
        shared_params.ensure_shared_parameters(doc, env.get("BEAMFORGE_DATA_DIR"))
        level = ensure_level(doc, floor_name, level_elev)
        level_cache[round(float(level.Elevation), 3)] = level
        top_level = ensure_level(doc, top_level_name, level_elev + floor_ht)
        level_cache[round(float(top_level.Elevation), 3)] = top_level
        geom_ctx["topLevel"] = top_level
        if has_footings:
            tof_level = ensure_level(doc, tof_level_name, level_elev + footing_depth_offset_ft)
            level_cache[round(float(tof_level.Elevation), 3)] = tof_level
            geom_ctx["tofLevel"] = tof_level
        if datum_to_use:
            datum_stats = ensure_datum_levels_and_grids(doc, datum_to_use, floor_name=floor_name)
        # Ensure exact S1 FloorType exists & sync slabThicknessIn BEFORE walls/beams are placed!
        _ft, _actual_slab_ft = _resolve_floor_type(doc, "S1", geom_ctx.get("slabThicknessIn", 5.0))
        if _ft is not None and _actual_slab_ft > 0.0:
            geom_ctx["slabThicknessIn"] = round(_actual_slab_ft * 12.0, 3)
        t_init.Commit()
    except Exception as ex:
        _safe_rollback(t_init)
        return {"ok": False, "jobId": job.get("jobId", ""), "outcomes": [], "errors": [{"group": "init", "bfId": None, "message": family_loader.to_text(ex)}]}

    for group_name in order:
        cats = GROUP_CATEGORY_MAP.get(group_name, ())
        group_elems = [e for e in elements if e.get("category") in cats]
        if not group_elems:
            continue

        # Stairs require StairsEditScope OUTSIDE a normal Transaction!
        if group_name == "stairs":
            # Only create stairs where stairs ascend to an existing upper floor (or on Ground Floor; upper top-landing depictions stay cutaways)
            if level_elev > 0.1 and not bool(job.get("buildUpperStairs", False)):
                for el in group_elems:
                    bf_id = el.get("id")
                    skipped_count += 1
                    if bf_id:
                        skipped_ids.append(bf_id)
                continue
            same_floor_roof_polys = []
            for _re in elements:
                if _re.get("category") == "roof":
                    _rpoly = (_re.get("geometry") or {}).get("polygonFt") or []
                    if len(_rpoly) >= 3:
                        same_floor_roof_polys.append(_rpoly)
            wall_bounds_xy = None
            _wxs, _wys = [], []
            for _we in elements:
                if _we.get("category") == "wall":
                    _wg = _we.get("geometry") or {}
                    for _pk in ("startFt", "endFt"):
                        _wp = _wg.get(_pk) or {}
                        if "x" in _wp and "y" in _wp:
                            _wxs.append(float(_wp["x"]))
                            _wys.append(float(_wp["y"]))
            if _wxs and _wys:
                wall_bounds_xy = (min(_wxs), min(_wys), max(_wxs), max(_wys))
            for el in group_elems:
                bf_id = el.get("id")
                bf_code = el.get("bfCode", "STR")
                if bf_id and bf_id in existing_by_bf_id:
                    ex_el = existing_by_bf_id[bf_id]
                    skipped_count += 1
                    skipped_ids.append(bf_id)
                    outcomes.append({"bfId": bf_id, "bfCode": bf_code, "revitUniqueId": ex_el.UniqueId, "revitElementId": _element_id_int(ex_el.Id), "status": "skipped", "message": "Existing BF_ID reused (no duplicate)"})
                    continue
                st_el, st_err = _create_stair_outside_tx(
                    doc, level, top_level, el, floor_name,
                    same_floor_roof_polys=same_floor_roof_polys,
                    wall_bounds_xy=wall_bounds_xy,
                )
                if st_el is not None:
                    existing_by_bf_id[bf_id] = st_el
                    new_count += 1
                    outcomes.append({"bfId": bf_id, "bfCode": bf_code, "revitUniqueId": st_el.UniqueId, "revitElementId": _element_id_int(st_el.Id), "status": "new", "message": None})
                else:
                    invalid_count += 1
                    errors.append({"group": "stairs", "bfId": bf_id, "message": st_err or "Stair creation failed."})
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
                # Idempotent BF_ID check: update in place or skip if already present in doc!
                if bf_id and bf_id in existing_by_bf_id:
                    existing_el = existing_by_bf_id[bf_id]
                    if cat == "wall":
                        walls_by_bf_id[bf_id] = existing_el
                    did_update = _update_existing_in_place(doc, env, existing_el, el, geom, parms, diag)
                    if did_update:
                        status = "updated"
                        updated_count += 1
                    else:
                        status = "skipped"
                        skipped_count += 1
                        skipped_ids.append(bf_id)
                    outcomes.append({
                        "bfId": bf_id,
                        "bfCode": bf_code,
                        "revitUniqueId": existing_el.UniqueId,
                        "revitElementId": _element_id_int(existing_el.Id),
                        "status": status,
                        "message": "Existing BF_ID reused (no duplicate)",
                    })
                    continue

                try:
                    created = _create_single(
                        doc, env, level, floor_name, floor_ht, el, geom, parms,
                        walls_by_bf_id, level_cache, diag, geom_ctx=geom_ctx,
                    )
                    if created is not None:
                        shared_params.tag_element(created, bf_id, bf_code, floor_name)
                        if bf_id:
                            existing_by_bf_id[bf_id] = created
                        if cat == "wall":
                            walls_by_bf_id[bf_id] = created
                        if cat in built_for_tags:
                            built_for_tags[cat].append(created)
                        new_count += 1
                        outcomes.append({
                            "bfId": bf_id,
                            "bfCode": bf_code,
                            "revitUniqueId": created.UniqueId,
                            "revitElementId": _element_id_int(created.Id),
                            "status": "new",
                            "message": None,
                        })
                    else:
                        invalid_count += 1
                        detail = "; ".join(diag) if diag else "Unsupported or missing family for " + bf_code
                        errors.append({"group": group_name, "bfId": bf_id, "message": detail})
                except Exception as el_ex:
                    invalid_count += 1
                    errors.append({"group": group_name, "bfId": bf_id, "message": family_loader.to_text(el_ex)})
            tx.Commit()
        except Exception as grp_ex:
            _safe_rollback(tx)
            errors.append({"group": group_name, "bfId": None, "message": family_loader.to_text(grp_ex)})
        if group_name == "rooms":
            try:
                tx_rc = Transaction(doc, "Beamforge Room Cleanup")
                tx_rc.Start()
                _attach_warning_suppressor(tx_rc, clear_after_rollback=True)
                lvl_id_int = _element_id_int(level.Id)
                seen_sigs = set()
                to_del = []
                del_bf_ids = set()
                for _rm in FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType():
                    try:
                        if _element_id_int(_rm.LevelId) != lvl_id_int:
                            continue
                        _a = float(_rm.Area)
                        _p = float(_rm.Perimeter)
                        _drop = (_a <= 0.05)
                        if not _drop:
                            _sig = (round(_a, 1), round(_p, 1))
                            if _sig in seen_sigs:
                                _drop = True
                            else:
                                seen_sigs.add(_sig)
                        if _drop:
                            to_del.append(_rm.Id)
                            _p_bf = _rm.LookupParameter("BF_ID")
                            if _p_bf is not None and _p_bf.HasValue and _p_bf.AsString():
                                del_bf_ids.add(str(_p_bf.AsString()))
                    except Exception:
                        continue
                for _rid in to_del:
                    try:
                        doc.Delete(_rid)
                    except Exception:
                        pass
                if to_del:
                    tx_rc.Commit()
                    if del_bf_ids:
                        for _o in outcomes:
                            if _o.get("bfId") in del_bf_ids and _o.get("status") == "new":
                                _o["status"] = "skipped"
                                _o["revitUniqueId"] = None
                                _o["revitElementId"] = None
                                _o["message"] = "Unenclosed or redundant room skipped cleanly."
                                new_count = max(0, new_count - 1)
                                skipped_count += 1
                                skipped_ids.append(_o["bfId"])
                                existing_by_bf_id.pop(_o["bfId"], None)
                else:
                    tx_rc.RollBack()
            except Exception:
                try:
                    if tx_rc.HasStarted() and not tx_rc.HasEnded():
                        tx_rc.RollBack()
                except Exception:
                    pass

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
        "newCount": new_count,
        "updatedCount": updated_count,
        "skippedCount": skipped_count,
        "invalidCount": invalid_count,
        "skippedIds": skipped_ids,
        "datumStats": datum_stats,
        "extWallsFlipped": int(geom_ctx.get("extWallsFlipped", 0)),
        "extOpeningsFlipped": int(geom_ctx.get("extOpeningsFlipped", 0)),
        "wallDiag": geom_ctx.get("wallDiag") or [],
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
                   walls_by_bf_id, level_cache, diag, geom_ctx=None):
    cat = el.get("category")
    bf_code = el.get("bfCode", "")
    fam_name = el.get("familyName", "")
    typ_name = el.get("typeName", "")
    z = float(level.Elevation)
    min_len = _short_curve_tolerance(doc)
    gctx = geom_ctx or {}

    if cat == "wall":
        s = geom.get("startFt", {})
        e = geom.get("endFt", {})
        # If not pre-sliced around columns, trim endpoints as fallback
        if geom.get("sourceWallBfId") is not None:
            s_trim, e_trim = s, e
        else:
            s_trim, e_trim, _ = trim_wall_endpoints_to_columns(s, e, gctx.get("columns") or [])
        p1 = XYZ(float(s_trim.get("x", 0)), float(s_trim.get("y", 0)), z)
        p2 = XYZ(float(e_trim.get("x", 0)), float(e_trim.get("y", 0)), z)
        seg_len = p1.DistanceTo(p2)
        if seg_len < min_len:
            diag.append("Wall segment length ({0:.4f} ft) is shorter than Revit tolerance ({1:.4f} ft).".format(seg_len, min_len))
            return None
        is_ext = (geom.get("kind") or "").lower() == "external"
        wt = _resolve_wall_type(
            doc, parms.get("wallType") or typ_name or bf_code, parms.get("thicknessIn"),
            is_external=is_ext,
            allow_brick=bool(gctx.get("allowBrick", False)),
            ext_material=gctx.get("exteriorMaterial") or "concrete-smooth",
            int_material=gctx.get("interiorMaterial") or "gypsum",
        )
        if wt is None:
            diag.append("No Basic WallType found in the active Revit document.")
            return None
        h = float(parms.get("heightFt", floor_ht))
        if h <= 0.0:
            h = float(floor_ht) if floor_ht > 0 else 10.0
        base_off = float(parms.get("baseOffsetFt", 0.0))
        # Close floating air gap under Ground Floor exterior walls: drop wall base flush to Top of Footing/plinth!
        if is_ext and level.Elevation <= 0.1 and gctx.get("wallBaseToPlinth", True) and gctx.get("tofLevel") is not None and abs(base_off) < 1e-4:
            base_off = float(gctx["tofLevel"].Elevation - level.Elevation)
            h = h - base_off
        is_struct = bool(parms.get("isStructural", False))
        wall = Wall.Create(doc, Line.CreateBound(p1, p2), wt.Id, level.Id, h, base_off, False, is_struct)
        # Rule 1: Regenerate, disallow auto-join over columns, flip exterior wall so brick faces OUT, set Core Face: Exterior
        wdiag = gctx.setdefault("wallDiag", [])
        flipped_w = _orient_and_anchor_wall(
            doc, wall, is_ext, gctx.get("footprintPoly") or [], gctx.get("centroid"),
            diag_log=wdiag, bf_id=el.get("id") or "", columns=gctx.get("columns") or [],
        )
        if is_ext:
            gctx["extWallsFlipped"] = int(gctx.get("extWallsFlipped", 0)) + (1 if flipped_w else 0)
        # Rule 5b: Attach exterior W1 wall tops flush to top_level (zero white gap under flat roof/slab!);
        # keep interior W2 partition tops tucked neatly beneath overhead beam soffits.
        top_level = gctx.get("topLevel")
        if top_level is not None and (gctx.get("beams") or []):
            top_off_ft = 0.0 if is_ext else compute_interior_wall_top_offset_ft(
                el, gctx.get("beams") or [], slab_thickness_in=gctx.get("slabThicknessIn", 5.0))
            if float(top_level.Elevation) + float(top_off_ft) > float(level.Elevation) + float(base_off) + 0.5:
                try:
                    p_top_lvl = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)
                    if p_top_lvl is not None and not p_top_lvl.IsReadOnly:
                        p_top_lvl.Set(top_level.Id)
                    p_top_off = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)
                    if p_top_off is not None and not p_top_off.IsReadOnly:
                        p_top_off.Set(float(top_off_ft))
                except Exception:
                    pass
        return wall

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
        eff_parms = dict(parms)
        eff_w_in = float(eff_parms.get("widthIn") or 30.0)
        win_ht_ft = float(eff_parms.get("heightIn") or 48.0) / 12.0
        if host.Location is not None and hasattr(host.Location, "Curve") and host.Location.Curve is not None:
            wc = host.Location.Curve
            pt = _project_point_on_wall_curve(wc, pt, z)
            wlen = float(wc.Length)
            if wlen < 1.8:
                raise ValueError("Host wall '{0}' is too short ({1:.2f} ft) to cut {2}.".format(host_id, wlen, cat))
            # Clamp opening width to live host wall length so Revit never pops "Can't cut instance"
            max_w_in = (wlen - 0.5) * 12.0
            if eff_w_in > max_w_in:
                eff_w_in = round(max(18.0, max_w_in), 1)
                eff_parms["widthIn"] = eff_w_in
            half_w_ft = eff_w_in / 24.0
            p0 = wc.GetEndPoint(0)
            p1 = wc.GetEndPoint(1)
            dvec = (p1 - p0).Normalize()
            t_along = (pt.X - p0.X) * dvec.X + (pt.Y - p0.Y) * dvec.Y
            margin = half_w_ft + 0.15
            if wlen > margin * 2.0:
                t_clamped = max(margin, min(wlen - margin, t_along))
            else:
                t_clamped = wlen * 0.5
            pt = XYZ(p0.X + dvec.X * t_clamped, p0.Y + dvec.Y * t_clamped, z)
        sized_type = _sized_type_name(typ_name or bf_code, cat, eff_parms)
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, sized_type,
            eff_parms.get("widthIn"), eff_parms.get("heightIn"),
            category=cat, diag_out=diag,
        )
        if sym is None:
            return None
        inst = doc.Create.NewFamilyInstance(pt, sym, host, level, StructuralType.NonStructural)
        sill_val = parms.get("sillIn")
        if cat == "window" and sill_val is None:
            sill_val = 36.0
        if sill_val is not None and (cat == "window" or float(sill_val) > 0.0):
            sill_ft = max(0.0, float(sill_val) / 12.0)
            # Clamp sill height so window head stays strictly below beam soffit (zero concrete band across glass!)
            try:
                hp = host.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)
                host_ht_ft = float(hp.AsDouble()) if (hp is not None and hp.HasValue) else float(floor_ht)
                if cat == "window" and host_ht_ft > 1.0:
                    clear_ht_ft = min(host_ht_ft, float(floor_ht) - 1.15) if float(floor_ht) > 5.0 else host_ht_ft
                    max_sill_ft = max(0.5, clear_ht_ft - win_ht_ft - 0.15)
                    if sill_ft > max_sill_ft:
                        sill_ft = max_sill_ft
            except Exception:
                pass
            sill_p = inst.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)
            if sill_p is not None and not sill_p.IsReadOnly:
                sill_p.Set(sill_ft)
        # Rule 2: Regenerate & flip doors/windows on exterior walls so exterior faces outward;
        # also flip interior doors whose family faces opposite the wall normal for clean visible opening
        try:
            doc.Regenerate()
        except Exception:
            pass
        host_src = host_id.split("__S")[0]
        if host_id in (gctx.get("extWallIds") or set()) or host_src in (gctx.get("extWallIds") or set()):
            if _orient_exterior_opening(inst, host):
                gctx["extOpeningsFlipped"] = int(gctx.get("extOpeningsFlipped", 0)) + 1
        elif cat == "door":
            try:
                if inst.CanFlipFacing:
                    inst.flipFacing()
            except Exception:
                pass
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
        tof_level = gctx.get("tofLevel")
        matched_ftg = find_matching_footing(el, gctx.get("footings") or [])
        # Rule 4b: Column base attaches to Top of Footing ONLY on ground floor (never plunge upper-floor columns down to grade!)
        is_upper = float(level.Elevation) > 0.1
        base_level = tof_level if ((not is_upper) and tof_level is not None and matched_ftg is not None) else level
        base_z = float(base_level.Elevation)
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), base_z)
        sized_type = _sized_type_name(typ_name or bf_code, "column", parms)
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, sized_type,
            parms.get("widthIn"), None, depth_in=parms.get("depthIn"),
            category="column", diag_out=diag,
        )
        if sym is None:
            return None
        st = StructuralType.Column if _is_structural_column_symbol(sym) else StructuralType.NonStructural
        col = doc.Create.NewFamilyInstance(pt, sym, base_level, st)
        col_ht = float(parms.get("heightFt", floor_ht))
        if col_ht <= 0.0:
            col_ht = float(floor_ht) if floor_ht > 0 else 10.0
        top_elev = z + col_ht
        top_key = round(top_elev, 3)
        top_level = gctx.get("topLevel") or level_cache.get(top_key)
        if top_level is None:
            top_level = ensure_level(doc, "Level 2", top_elev)
            level_cache[top_key] = top_level
        p_base = col.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM)
        if p_base is not None and not p_base.IsReadOnly:
            p_base.Set(base_level.Id)
        p_top = col.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)
        if p_top is not None and not p_top.IsReadOnly:
            p_top.Set(top_level.Id)
        slab_thk_ft = max(0.0, float(gctx.get("slabThicknessIn", 5.0)) / 12.0)
        trim_top_stub = bool(gctx.get("trimTopFloorColumnsToBeamTop", True)) and (not bool(gctx.get("hasRoofSlab", False))) and bool(gctx.get("isTopFloor", False))
        top_off = -round(slab_thk_ft, 4) if trim_top_stub else 0.0
        p_base_off = col.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM)
        if p_base_off is not None and not p_base_off.IsReadOnly:
            p_base_off.Set(0.0)
        p_top_off = col.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM)
        if p_top_off is not None and not p_top_off.IsReadOnly:
            p_top_off.Set(float(top_off))
        return col

    if cat == "beam":
        s = geom.get("startFt", {})
        e = geom.get("endFt", {})
        # Seat beams flush directly BENEATH the floor slab (beam TOP = topLevel - slab_thk_ft; ZERO overlap with slab!)
        slab_thk_ft = max(0.0, float(gctx.get("slabThicknessIn", 5.0)) / 12.0)
        beam_level = gctx.get("topLevel") or ensure_level(doc, "Level 2", z + floor_ht)
        beam_z = float(beam_level.Elevation)
        p1 = XYZ(float(s.get("x", 0)), float(s.get("y", 0)), beam_z)
        p2 = XYZ(float(e.get("x", 0)), float(e.get("y", 0)), beam_z)
        if p1.DistanceTo(p2) < min_len:
            diag.append("Beam length is shorter than Revit tolerance.")
            return None
        sized_type = _sized_type_name(typ_name or bf_code, "beam", parms)
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, sized_type,
            parms.get("widthIn"), None, depth_in=parms.get("depthIn"),
            category="beam", diag_out=diag,
        )
        if sym is None:
            return None
        beam_inst = doc.Create.NewFamilyInstance(Line.CreateBound(p1, p2), sym, beam_level, StructuralType.Beam)
        beam_drop = -round(slab_thk_ft, 4)
        # Apply beam drop via Z_OFFSET_VALUE ONLY (keep Start/End Level Offsets = 0.0!).
        # Setting both END0/END1 AND Z_OFFSET_VALUE double-drops beams by -2*slab_thk_ft, leaving a 5" daylight gap!
        for bip_zero in (
            BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION,
            BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION,
        ):
            try:
                pz0 = beam_inst.get_Parameter(bip_zero)
                if pz0 is not None and not pz0.IsReadOnly:
                    pz0.Set(0.0)
            except Exception:
                pass
        try:
            pz_off = beam_inst.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE)
            if pz_off is not None and not pz_off.IsReadOnly:
                pz_off.Set(beam_drop)
        except Exception:
            pass
        return beam_inst

    if cat == "footing":
        c = geom.get("centerFt", {})
        tof_level = gctx.get("tofLevel") or level
        tof_z = float(tof_level.Elevation) if gctx.get("tofLevel") is not None else (z - 4.0)
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), tof_z)
        sized_type = _sized_type_name(typ_name or bf_code, "footing", parms)
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, sized_type,
            parms.get("widthIn"), None, depth_in=parms.get("lengthIn"),
            category="footing", diag_out=diag,
        )
        if sym is None:
            return None
        ftg = doc.Create.NewFamilyInstance(pt, sym, tof_level, StructuralType.Footing)
        _snap_footing_top_to_level(doc, ftg, tof_z)
        return ftg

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
        target_slab_in = float(parms.get("thicknessIn") or gctx.get("slabThicknessIn", 5.0))
        ft, actual_ft = _resolve_floor_type(doc, typ_name or bf_code or "S1", target_slab_in)
        if ft is None:
            diag.append("No FloorType found in active Revit document.")
            return None
        loops_outer = List[CurveLoop]()
        loops_outer.Add(loop)
        holes = geom.get("stairOpeningsFt") or []
        slb_el = None
        if holes:
            try:
                loops_with_holes = List[CurveLoop]()
                loops_with_holes.Add(loop)
                # Revit expects opposite orientation for inner CurveLoop openings vs outer loop
                outer_area2 = 0.0
                for i in range(len(xyz_pts)):
                    pa = xyz_pts[i]
                    pb = xyz_pts[(i + 1) % len(xyz_pts)]
                    outer_area2 += pa.X * pb.Y - pb.X * pa.Y
                for hpoly in holes:
                    if len(hpoly) < 3:
                        continue
                    hpts = [XYZ(float(p["x"]), float(p["y"]), z) for p in hpoly]
                    h_area2 = 0.0
                    for i in range(len(hpts)):
                        pa = hpts[i]
                        pb = hpts[(i + 1) % len(hpts)]
                        h_area2 += pa.X * pb.Y - pb.X * pa.Y
                    if (outer_area2 >= 0.0 and h_area2 > 0.0) or (outer_area2 < 0.0 and h_area2 < 0.0):
                        hpts.reverse()
                    hloop = CurveLoop()
                    h_edges = 0
                    for i in range(len(hpts)):
                        pa = hpts[i]
                        pb = hpts[(i + 1) % len(hpts)]
                        if pa.DistanceTo(pb) >= min_len:
                            hloop.Append(Line.CreateBound(pa, pb))
                            h_edges += 1
                    if h_edges >= 3:
                        loops_with_holes.Add(hloop)
                slb_el = Floor.Create(doc, loops_with_holes, ft.Id, level.Id)
            except Exception:
                slb_el = None
        if slb_el is None:
            slb_el = Floor.Create(doc, loops_outer, ft.Id, level.Id)
        if slb_el is not None:
            off_ft = parms.get("elevationOffsetFt")
            if off_ft is None and parms.get("elevationOffsetIn") is not None:
                off_ft = float(parms["elevationOffsetIn"]) / 12.0
            if off_ft is not None and abs(float(off_ft)) > 1e-4:
                try:
                    p_off = slb_el.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)
                    if p_off is not None and not p_off.IsReadOnly:
                        p_off.Set(float(off_ft))
                except Exception:
                    pass
        return slb_el

    if cat == "roof":
        pts = geom.get("polygonFt", [])
        if len(pts) < 3:
            diag.append("Roof polygon requires at least 3 vertices.")
            return None
        roof_lvl = gctx.get("topLevel") or level
        rz = float(roof_lvl.Elevation)
        rtypes = list(FilteredElementCollector(doc).OfClass(RoofType))
        if not rtypes:
            diag.append("No RoofType loaded in active Revit document.")
            return None
        rt = rtypes[0]
        ca = CurveArray()
        r_pts = [XYZ(float(p["x"]), float(p["y"]), rz) for p in pts]
        for i in range(len(r_pts)):
            a = r_pts[i]
            b = r_pts[(i + 1) % len(r_pts)]
            if a.DistanceTo(b) >= min_len:
                ca.Append(Line.CreateBound(a, b))
        mc_arr = ModelCurveArray()
        mc_ref = clr.Reference[ModelCurveArray](mc_arr)
        roof_el = None
        try:
            roof_el = doc.Create.NewFootPrintRoof(ca, roof_lvl, rt, mc_ref)
            _raw_slope = geom.get("slopePct")
            if _raw_slope is None:
                _raw_slope = parms.get("slopePct")
            slope_val = (float(_raw_slope) / 100.0) if _raw_slope is not None else 0.0
            if roof_el is not None and mc_ref.Value is not None:
                # Set slope cleanly via indexed property (DefinesSlope[mc], SlopeAngle[mc]) + ROOF_SLOPE parameter.
                # Respect explicit slopeEdgeIndex from ArchitecturePhase2Synthesizer so L-wing roofs drain outward
                # without lifting a daylight wedge gap at the upper-floor wall junction.
                slope_edge_idx = int(geom.get("slopeEdgeIndex", parms.get("slopeEdgeIndex", 0)) or 0)
                for idx_mc, mc in enumerate(mc_ref.Value):
                    try:
                        is_slope_edge = (idx_mc == slope_edge_idx and slope_val > 0.001)
                        try:
                            roof_el.DefinesSlope[mc] = is_slope_edge
                        except Exception:
                            pass
                        p_def = mc.get_Parameter(BuiltInParameter.ROOF_CURVE_IS_SLOPE_DEFINING)
                        if p_def is not None and not p_def.IsReadOnly:
                            p_def.Set(1 if is_slope_edge else 0)
                        if is_slope_edge:
                            try:
                                roof_el.SlopeAngle[mc] = slope_val
                            except Exception:
                                pass
                            p_slp = mc.get_Parameter(BuiltInParameter.ROOF_SLOPE)
                            if p_slp is not None and not p_slp.IsReadOnly:
                                p_slp.Set(slope_val)
                    except Exception:
                        pass
            if roof_el is not None:
                try:
                    lvl_off_ft = float(geom.get("levelOffsetFt", parms.get("levelOffsetFt", -0.45)))
                    p_roff = roof_el.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM)
                    if p_roff is not None and not p_roff.IsReadOnly:
                        p_roff.Set(lvl_off_ft)
                except Exception:
                    pass
        except Exception as rex:
            # Fallback: create a clean structural/architectural roof slab at roof_lvl
            try:
                rloop = CurveLoop()
                for i in range(len(r_pts)):
                    a = r_pts[i]
                    b = r_pts[(i + 1) % len(r_pts)]
                    if a.DistanceTo(b) >= min_len:
                        rloop.Append(Line.CreateBound(a, b))
                rloops = List[CurveLoop]()
                rloops.Add(rloop)
                ft, _ = _resolve_floor_type(doc, typ_name or "R1", float(parms.get("thicknessIn") or 6.0))
                if ft is not None:
                    roof_el = Floor.Create(doc, rloops, ft.Id, roof_lvl.Id)
            except Exception as fex:
                diag.append("Roof creation failed ({0}; slab fallback: {1}).".format(
                    family_loader.to_text(rex), family_loader.to_text(fex)))
                return None
        return roof_el

    if cat == "railing":
        if not HAS_RAILING_API:
            diag.append("Railing API unavailable in this Revit host.")
            return None
        pts = geom.get("pathFt") or geom.get("polygonFt") or []
        if len(pts) < 2:
            diag.append("Railing requires at least 2 points.")
            return None
        rtypes = list(FilteredElementCollector(doc).OfClass(RailingType))
        if not rtypes:
            diag.append("No RailingType in active Revit document.")
            return None
        rloop = CurveLoop()
        r_pts = [XYZ(float(p["x"]), float(p["y"]), z) for p in pts]
        edges = 0
        for i in range(len(r_pts) - 1):
            if r_pts[i].DistanceTo(r_pts[i + 1]) >= min_len:
                rloop.Append(Line.CreateBound(r_pts[i], r_pts[i + 1]))
                edges += 1
        if edges < 1:
            return None
        return Railing.Create(doc, rloop, rtypes[0].Id, level.Id)

    if cat == "room":
        c = geom.get("centerFt", {})
        rm = doc.Create.NewRoom(level, UV(float(c.get("x", 0)), float(c.get("y", 0))))
        if parms.get("name"):
            _set_element_name(rm, parms["name"])
        return rm

    if cat in ("furniture", "fixture"):
        c = geom.get("centerFt", {})
        pt_world = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z)
        pt_level = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), 0.0)
        sym = family_loader.find_or_load_symbol(
            doc, env, bf_code, fam_name, typ_name, category=cat, diag_out=diag,
        )
        if sym is None:
            return None
        inst = None
        try:
            ptype = sym.Family.FamilyPlacementType
        except Exception:
            ptype = None
        # Handle Wall-hosted / Face-based / WorkPlane-based Phase 2 fixtures safely in IronPython 2.7
        if ptype == FamilyPlacementType.OneLevelBasedHosted:
            best_w = None
            best_d = 999.0
            for wid, w_el in (walls_by_bf_id or {}).items():
                try:
                    if isinstance(w_el, Wall) and w_el.Location is not None:
                        d = float(w_el.Location.Curve.Distance(pt_world))
                        if d < best_d and d < 4.5:
                            best_d = d
                            best_w = w_el
                except Exception:
                    pass
            if best_w is not None:
                try:
                    inst = doc.Create.NewFamilyInstance(pt_level, sym, best_w, level, StructuralType.NonStructural)
                except Exception:
                    inst = None
        elif ptype == FamilyPlacementType.WorkPlaneBased:
            try:
                sp = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, pt_world))
                inst = doc.Create.NewFamilyInstance(pt_world, sym, sp, StructuralType.NonStructural)
            except Exception:
                inst = None
        if inst is None:
            try:
                # Pass Z=0.0 relative to host Level so Revit never double-adds level.Elevation as Offset from Level!
                inst = doc.Create.NewFamilyInstance(pt_level, sym, level, StructuralType.NonStructural)
            except Exception as ex_inst:
                # Fallback to SketchPlane WorkPlane if Family requires work plane or face
                try:
                    sp = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, pt_world))
                    inst = doc.Create.NewFamilyInstance(pt_world, sym, sp, StructuralType.NonStructural)
                except Exception:
                    diag.append("Instance placement failed for '{0}': {1}".format(fam_name or bf_code, family_loader.to_text(ex_inst)))
                    return None
        if inst is not None:
            try:
                ep = inst.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                if ep is not None and not ep.IsReadOnly:
                    ep.Set(0.0)
            except Exception:
                pass
        rot_deg = float(geom.get("rotationDeg") or 0.0)
        if inst is not None and abs(rot_deg) > 0.5:
            try:
                axis = Line.CreateBound(pt_world, XYZ(pt_world.X, pt_world.Y, pt_world.Z + 10.0))
                ElementTransformUtils.RotateElement(doc, inst.Id, axis, math.radians(rot_deg))
            except Exception:
                pass
        # Never allow tall casework/furniture to poke through overhead slab/beams/roof
        if inst is not None:
            try:
                max_h_ft = max(5.5, min(7.0, float(floor_ht or 10.0) - 2.0))
                for p_nm in ("Height", "Casework Height", "Cabinet Height"):
                    hp = inst.LookupParameter(p_nm)
                    if hp is not None and not hp.IsReadOnly and hp.HasValue and float(hp.AsDouble()) > max_h_ft:
                        hp.Set(max_h_ft)
            except Exception:
                pass
        return inst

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


def _find_material_id(doc, material_kind):
    """Find a real Revit MaterialId matching 'concrete-smooth', 'gypsum', or 'brick' (no brick unless requested)."""
    try:
        from Autodesk.Revit.DB import Material
        mats = list(FilteredElementCollector(doc).OfClass(Material))
    except Exception:
        return None
    mk = (material_kind or "concrete-smooth").lower()
    if mk == "brick":
        terms = ("brick", "masonry")
        excl = ()
    elif mk == "gypsum":
        terms = ("gypsum", "drywall", "plaster", "white")
        excl = ("brick", "cmu", "block", "concrete")
    else:
        terms = ("concrete, cast-in-place", "cast-in-place concrete", "cast in place", "smooth concrete", "concrete")
        excl = ("brick", "cmu", "block", "precast")
    for term in terms:
        for m in mats:
            mn = _get_element_name(m).lower()
            if term in mn and not any(ex in mn for ex in excl):
                return m.Id
    return None


def _apply_clean_single_layer_wall(doc, wall_type, target_ft, material_kind):
    """Set a wall type to exact target_ft width with clean smooth concrete / gypsum / opt-in brick material."""
    try:
        cs = wall_type.GetCompoundStructure()
        if cs is None or cs.LayerCount < 1:
            return False
        mat_id = _find_material_id(doc, material_kind)
        if mat_id is not None:
            from Autodesk.Revit.DB import CompoundStructureLayer, MaterialFunctionAssignment
            single = List[CompoundStructureLayer]()
            single.Add(CompoundStructureLayer(target_ft, MaterialFunctionAssignment.Structure, mat_id))
            cs.SetLayers(single)
            wall_type.SetCompoundStructure(cs)
            return True
    except Exception:
        pass
    return _apply_wall_thickness(wall_type, target_ft)


def _resolve_wall_type(doc, target_name, thickness_in=None, is_external=True, allow_brick=False, ext_material="concrete-smooth", int_material="gypsum"):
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

    mat_kind = ("brick" if (is_external and allow_brick) else (ext_material if is_external else int_material))
    mat_tag = "BRICK" if mat_kind == "brick" else ("GYP" if mat_kind == "gypsum" else "CONC")

    target = family_loader.to_text(target_name)
    thick_val = 0.0
    if thickness_in is not None:
        try:
            thick_val = float(thickness_in)
        except Exception:
            thick_val = 0.0
    if thick_val > 0.0:
        clean_base = family_loader.sanitize_revit_name(target) if target else ("W1" if is_external else "W2")
        sized_name = "{0}-{1}IN-{2}".format(clean_base, _format_thickness_label(thick_val), mat_tag)
        sized_low = sized_name.lower()
        target_ft = thick_val / 12.0
        for wt in pool:
            if _get_element_name(wt).lower() == sized_low:
                return wt
        # Prefer duplicating a plain single-layer generic/concrete wall (never brick unless requested!)
        base_wt = None
        for wt in pool:
            wn = _get_element_name(wt).lower()
            if mat_kind == "brick" and "brick" in wn:
                base_wt = wt
                break
            if mat_kind != "brick" and ("generic" in wn or "concrete" in wn) and "brick" not in wn:
                base_wt = wt
                break
        if base_wt is None:
            base_wt = pool[0]
        try:
            new_wt = base_wt.Duplicate(sized_name)
            _apply_clean_single_layer_wall(doc, new_wt, target_ft, mat_kind)
            try:
                p_tm = new_wt.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)
                if p_tm is not None and not p_tm.IsReadOnly:
                    p_tm.Set(str(sized_name))
            except Exception:
                pass
            return new_wt
        except Exception:
            return base_wt

    target_low = target.lower()
    if target:
        for wt in pool:
            if _get_element_name(wt) == target:
                return wt
        for wt in pool:
            if _get_element_name(wt).lower() == target_low:
                return wt

    return pool[0]


def _get_floor_type_thickness_ft(floor_type):
    try:
        cs = floor_type.GetCompoundStructure()
        if cs is not None and cs.LayerCount >= 1:
            return float(cs.GetWidth())
    except Exception:
        pass
    try:
        p = floor_type.get_Parameter(BuiltInParameter.FLOOR_ATTR_DEFAULT_THICKNESS_PARAM)
        if p is not None and p.HasValue:
            return float(p.AsDouble())
    except Exception:
        pass
    return 0.0


def _resolve_floor_type(doc, target_name, thickness_in=5.0):
    """Find or duplicate a FloorType matching exact thickness_in (so S1 slab never overlaps B1 beams!).
    Returns (floor_type, actual_thickness_ft)."""
    pool = list(FilteredElementCollector(doc).OfClass(FloorType))
    if not pool:
        return None, float(thickness_in or 5.0) / 12.0
    thick_val = float(thickness_in or 5.0)
    if thick_val <= 0.0:
        thick_val = 5.0
    target_ft = thick_val / 12.0
    tol_ft = 0.05 / 12.0

    # Check exact thickness match on any existing FloorType first
    sized_label = "{0}-{1}IN".format(family_loader.sanitize_revit_name(target_name or "S1"), _format_thickness_label(thick_val))
    sized_low = sized_label.lower()
    for ft in pool:
        if _get_element_name(ft).lower() == sized_low:
            actual = _get_floor_type_thickness_ft(ft)
            if abs(actual - target_ft) <= tol_ft:
                return ft, actual
            if _apply_wall_thickness(ft, target_ft):
                return ft, _get_floor_type_thickness_ft(ft) or target_ft
            return ft, actual or target_ft

    best_ft = None
    best_diff = None
    base_cs_ft = None
    for ft in pool:
        try:
            w = _get_floor_type_thickness_ft(ft)
            diff = abs(w - target_ft)
            if w > 1e-4 and (best_diff is None or diff < best_diff):
                best_diff = diff
                best_ft = ft
            cs = ft.GetCompoundStructure()
            if cs is not None and cs.LayerCount >= 1 and base_cs_ft is None:
                base_cs_ft = ft
        except Exception:
            pass

    if best_ft is not None and best_diff is not None and best_diff <= tol_ft:
        return best_ft, _get_floor_type_thickness_ft(best_ft)

    base = base_cs_ft if base_cs_ft is not None else (best_ft if best_ft is not None else pool[0])
    try:
        new_ft = base.Duplicate(sized_label)
        try:
            p_tm = new_ft.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)
            if p_tm is not None and not p_tm.IsReadOnly:
                p_tm.Set(str(sized_label))
        except Exception:
            pass
        if _apply_wall_thickness(new_ft, target_ft):
            return new_ft, _get_floor_type_thickness_ft(new_ft) or target_ft
        return new_ft, _get_floor_type_thickness_ft(new_ft) or target_ft
    except Exception:
        return base, _get_floor_type_thickness_ft(base) or target_ft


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
            if tag_sym is None and cat_key != "room":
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
                    elif tag_sym is not None:
                        IndependentTag.Create(doc, tag_sym.Id, view.Id, Reference(elem), False, TagOrientation.Horizontal, pt)
                except Exception:
                    pass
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
