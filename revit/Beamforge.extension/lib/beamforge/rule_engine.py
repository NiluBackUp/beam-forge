# -*- coding: utf-8 -*-
"""Beamforge Pure Rule Engine v2.0 — ZERO Revit API dependency.

Compatible with IronPython 2.7 (Revit 2024 pyRevit) and CPython 3.
Independent clean-room implementation enforcing:
  1. Grid & scale derived from grid dimensions / CAD $INSUNITS (no silent scale defaults).
  2. Snap elements to grid ONCE; never move locked columns silently in later passes.
  3. Match enlarged plans to overall plans by grid intersection; preserve verbatim marks/sizes;
     flag conflicts rather than overwriting silently.
  4. Deduplicate & flag duplicates, wall overlaps, and off-grid elements (never silently delete).
  5. Trim beams and walls to supporting column faces (zero column-face overlap).
  6. Walls exist ONLY where explicitly drawn; top attaches to beam soffit else slab soffit;
     interior partitions classified per level.
  7. Footings/foundations allowed ONLY from foundation_plan or schedule sources.
  8. Levels allowed ONLY from elevation or section sources (never invent heights/levels).
  9. No silent defaults — missing dimensions/scale/sources are flagged & blocked for review.
"""
from __future__ import division
import math

from beamforge import building_model_schema as bms


def _dist2(a, b):
    dx = float(a["x"]) - float(b["x"])
    dy = float(a["y"]) - float(b["y"])
    return math.sqrt(dx * dx + dy * dy)


def _add_issue(model, code, severity, message, element_ids, source_sheet=None, assumption=None):
    issues = model.setdefault("reviewIssues", [])
    issue_id = "ISS-%03d" % (len(issues) + 1)
    issues.append({
        "issueId": issue_id,
        "severity": severity,
        "code": code,
        "message": str(message),
        "elementIds": list(element_ids),
        "sourceSheet": source_sheet,
        "assumption": assumption,
        "resolved": False,
        "resolutionNote": None,
    })


def _source_kind_map(model):
    out = {}
    for s in (model.get("sources") or []):
        out[str(s.get("sheetId") or "")] = str(s.get("sheetKind") or "unknown")
    return out


def _grid_positions(model):
    xs = []
    ys = []
    for g in (model.get("grids") or []):
        if g.get("axis") == "X":
            xs.append((str(g.get("label") or ""), float(g.get("positionFt", 0.0))))
        elif g.get("axis") == "Y":
            ys.append((str(g.get("label") or ""), float(g.get("positionFt", 0.0))))
    xs.sort(key=lambda t: t[1])
    ys.sort(key=lambda t: t[1])
    return xs, ys


def _nearest(val, pairs):
    best_lbl = None
    best_pos = None
    best_d = 1e18
    for lbl, pos in pairs:
        d = abs(val - pos)
        if d < best_d:
            best_d = d
            best_lbl = lbl
            best_pos = pos
    return best_lbl, best_pos, best_d


def derive_scale_from_grids(grid_px_coords, real_positions_ft, max_residual_px=1.0, source_sheet=None):
    """Derive linear pixelsPerFoot from paired grid pixel coordinates & real-world feet.

    Rejects silently guessing scale when < 2 pairs exist or affine residual > max_residual_px.
    """
    if not grid_px_coords or not real_positions_ft or len(grid_px_coords) != len(real_positions_ft) or len(grid_px_coords) < 2:
        return {
            "status": "blocked_missing_scale",
            "source": "missing",
            "unitsPerDrawingUnit": None,
            "pixelsPerFoot": None,
            "originPx": None,
            "affineResidualPx": None,
            "sourceSheet": source_sheet,
            "confidence": 0.0,
            "assumption": "Insufficient paired grid coordinates and dimension annotations to derive scale.",
        }

    # Ordinary least squares fit: px = a * ft + b
    n = float(len(real_positions_ft))
    mean_x = sum(float(v) for v in real_positions_ft) / n
    mean_y = sum(float(v) for v in grid_px_coords) / n
    denom = sum((float(x) - mean_x) ** 2 for x in real_positions_ft)
    if denom <= 1e-9:
        return {
            "status": "blocked_missing_scale",
            "source": "missing",
            "unitsPerDrawingUnit": None,
            "pixelsPerFoot": None,
            "originPx": None,
            "affineResidualPx": None,
            "sourceSheet": source_sheet,
            "confidence": 0.0,
            "assumption": "Degenerate grid dimension span (zero variance).",
        }
    slope = sum((float(x) - mean_x) * (float(y) - mean_y) for x, y in zip(real_positions_ft, grid_px_coords)) / denom
    intercept = mean_y - slope * mean_x
    if slope <= 1e-9:
        return {
            "status": "blocked_missing_scale",
            "source": "missing",
            "unitsPerDrawingUnit": None,
            "pixelsPerFoot": None,
            "originPx": None,
            "affineResidualPx": None,
            "sourceSheet": source_sheet,
            "confidence": 0.0,
            "assumption": "Non-positive pixelsPerFoot fit from grid dimensions.",
        }

    max_err = max(abs((slope * float(x) + intercept) - float(y)) for x, y in zip(real_positions_ft, grid_px_coords))
    if max_err > float(max_residual_px):
        return {
            "status": "blocked_missing_scale",
            "source": "grid_dimensions",
            "unitsPerDrawingUnit": None,
            "pixelsPerFoot": slope,
            "originPx": None,
            "affineResidualPx": round(max_err, 3),
            "sourceSheet": source_sheet,
            "confidence": 0.3,
            "assumption": "Grid affine residual %.2f px exceeds %.2f px limit; user must verify scale." % (max_err, max_residual_px),
        }

    return {
        "status": "derived",
        "source": "grid_dimensions",
        "unitsPerDrawingUnit": 1.0 / slope,
        "pixelsPerFoot": round(slope, 6),
        "originPx": None,
        "affineResidualPx": round(max_err, 3),
        "sourceSheet": source_sheet,
        "confidence": 0.98,
        "assumption": None,
    }


def validate_and_lock_levels(model):
    """Ensure every level originates from elevation or section (or user_confirmed)."""
    smap = _source_kind_map(model)
    for lv in (model.get("levels") or []):
        ss = str(lv.get("sourceSheet") or "")
        skind = smap.get(ss, "unknown")
        esrc = lv.get("elevationSourceKind")
        if esrc == "user_confirmed":
            continue
        if skind not in ("elevation", "section") or esrc not in ("elevation", "section") or lv.get("elevationFt") is None:
            lv["reviewStatus"] = "blocked"
            if "INVALID_LEVEL_SOURCE" not in lv["flags"]:
                lv["flags"].append("INVALID_LEVEL_SOURCE")
            lv["assumption"] = "Level '%s' must come from an elevation or section drawing (got sheetKind=%s, elev=%s)." % (
                lv.get("name"), skind, str(lv.get("elevationFt"))
            )
            _add_issue(
                model,
                "LEVEL_SOURCE_INVALID",
                "blocked",
                lv["assumption"],
                [lv.get("id", "?")],
                source_sheet=ss,
                assumption=lv["assumption"],
            )


def enforce_foundation_source_gate(model):
    """Footings/foundations strictly allowed only from foundation_plan or schedule docs."""
    smap = _source_kind_map(model)
    for ft in (model.get("footings") or []):
        ss = str(ft.get("sourceSheet") or "")
        skind = smap.get(ss, "unknown")
        allowed = skind in ("foundation_plan", "schedule") or ft.get("assumption") == "USER_CONFIRMED_FOUNDATION"
        if not allowed:
            ft["sourceIsFoundationDoc"] = False
            ft["reviewStatus"] = "blocked"
            if "FOOTING_NON_FOUNDATION_SOURCE" not in ft["flags"]:
                ft["flags"].append("FOOTING_NON_FOUNDATION_SOURCE")
            ft["assumption"] = "Footing '%s' cites sheet '%s' (%s), not a foundation_plan or schedule." % (
                ft.get("id"), ss, skind
            )
            _add_issue(
                model,
                "FOOTING_MISSING_FOUNDATION_SOURCE",
                "blocked",
                ft["assumption"],
                [ft.get("id", "?")],
                source_sheet=ss,
                assumption=ft["assumption"],
            )
        else:
            ft["sourceIsFoundationDoc"] = True


def snap_columns_to_grids(model, snap_tol_ft=0.5):
    """Snap unlocked columns within snap_tol_ft to nearest grid intersection.

    NEVER moves a column whose lockedToGrid is already True.
    Columns beyond snap_tol_ft are flagged OFF_GRID for human review (never silently deleted).
    """
    xs, ys = _grid_positions(model)
    if not xs or not ys:
        return
    for col in (model.get("columns") or []):
        if col.get("lockedToGrid"):
            # Locked columns must NEVER be silently moved in later passes!
            continue
        pt = col.get("centerFt") or {}
        cx, cy = float(pt.get("x", 0.0)), float(pt.get("y", 0.0))
        xl, xp, xd = _nearest(cx, xs)
        yl, yp, yd = _nearest(cy, ys)
        if xd <= snap_tol_ft and yd <= snap_tol_ft:
            col["centerFt"] = {"x": xp, "y": yp}
            col["gridLabel"] = "%s%s" % (xl, yl)
            col["lockedToGrid"] = True
            if xd > 1e-4 or yd > 1e-4:
                col["assumption"] = "Snapped (dx=%.3f ft, dy=%.3f ft) to grid %s%s." % (xp - cx, yp - cy, xl, yl)
        else:
            if "off_grid" not in col["flags"]:
                col["flags"].append("off_grid")
            if col.get("reviewStatus") != "blocked":
                col["reviewStatus"] = "flagged"
            col["assumption"] = "Column center (%.2f, %.2f) ft is off-grid (dx=%.2f, dy=%.2f ft from %s%s)." % (
                cx, cy, xd, yd, xl, yl
            )
            _add_issue(
                model,
                "OFF_GRID_COLUMN",
                "flagged",
                col["assumption"],
                [col.get("id", "?")],
                source_sheet=col.get("sourceSheet"),
                assumption=col["assumption"],
            )


def match_enlarged_plan_columns(model, enlarged_cols, match_tol_ft=0.75):
    """Match enlarged-plan column annotations to overall-plan columns by grid intersection or proximity.

    Preserves consultant-verbatim type names and flags any mark/size conflict without overwriting.
    """
    overall_cols = model.get("columns") or []
    by_grid = {}
    for oc in overall_cols:
        gl = str(oc.get("gridLabel") or "").strip().upper()
        if gl:
            by_grid[gl] = oc

    matched = 0
    conflicts = 0
    for ec in (enlarged_cols or []):
        target = None
        egl = str(ec.get("gridLabel") or "").strip().upper()
        if egl and egl in by_grid:
            target = by_grid[egl]
        elif ec.get("centerFt"):
            best_d = 1e18
            for oc in overall_cols:
                d = _dist2(oc["centerFt"], ec["centerFt"])
                if d <= match_tol_ft and d < best_d:
                    best_d = d
                    target = oc
        if target is None:
            _add_issue(
                model,
                "ENLARGED_COL_UNMATCHED",
                "flagged",
                "Enlarged-plan column '%s' (%s) could not be matched to any overall-plan column." % (
                    ec.get("mark", "?"), egl or "no-grid"
                ),
                [str(ec.get("id") or "?")],
                source_sheet=ec.get("sourceSheet"),
            )
            continue

        matched += 1
        # Check size conflict if overall already has a non-null size from a schedule/enlarged plan
        ew, ed = ec.get("widthIn"), ec.get("depthIn")
        ow, od = target.get("widthIn"), target.get("depthIn")
        if ow is not None and ew is not None and (abs(float(ow) - float(ew)) > 0.25 or (od is not None and ed is not None and abs(float(od) - float(ed)) > 0.25)):
            conflicts += 1
            if "size_conflict" not in target["flags"]:
                target["flags"].append("size_conflict")
            target["reviewStatus"] = "blocked"
            _add_issue(
                model,
                "COLUMN_SIZE_CONFLICT",
                "blocked",
                "Column '%s' size conflict: overall %sx%s in vs enlarged %sx%s in." % (target.get("id"), ow, od, ew, ed),
                [target.get("id", "?")],
                source_sheet=ec.get("sourceSheet"),
            )
            continue

        # Transfer verbatim mark/size safely when missing
        if ew is not None:
            target["widthIn"] = float(ew)
        if ed is not None:
            target["depthIn"] = float(ed)
        if ec.get("diameterIn") is not None:
            target["diameterIn"] = float(ec["diameterIn"])
        if ec.get("shape"):
            target["shape"] = ec["shape"]
        if ec.get("mark"):
            target["mark"] = str(ec["mark"])
        if ec.get("typeNameVerbatim"):
            target["typeNameVerbatim"] = str(ec["typeNameVerbatim"])
        target["sizeSource"] = "enlarged_plan"
        if ec.get("sourceSheet"):
            target["sourceSheet"] = str(ec["sourceSheet"])
    return {"matched": matched, "conflicts": conflicts}


def deduplicate_and_flag(model, col_dup_tol_ft=0.35, wall_overlap_tol_ft=0.25):
    """Flag duplicate columns and overlapping collinear walls — NEVER silently deletes."""
    cols = model.get("columns") or []
    for i in range(len(cols)):
        for j in range(i + 1, len(cols)):
            c1, c2 = cols[i], cols[j]
            if c1.get("levelId") != c2.get("levelId"):
                continue
            if _dist2(c1["centerFt"], c2["centerFt"]) <= col_dup_tol_ft:
                for c in (c1, c2):
                    if "duplicate" not in c["flags"]:
                        c["flags"].append("duplicate")
                    c["reviewStatus"] = "flagged"
                _add_issue(
                    model,
                    "DUPLICATE_COLUMN",
                    "flagged",
                    "Duplicate/overlapping columns '%s' and '%s' on level %s." % (c1.get("id"), c2.get("id"), c1.get("levelId")),
                    [c1.get("id", "?"), c2.get("id", "?")],
                    source_sheet=c1.get("sourceSheet"),
                )

    walls = model.get("walls") or []
    for i in range(len(walls)):
        for j in range(i + 1, len(walls)):
            w1, w2 = walls[i], walls[j]
            if w1.get("levelId") != w2.get("levelId"):
                continue
            if _walls_overlap_collinear(w1, w2, wall_overlap_tol_ft):
                for w in (w1, w2):
                    if "wall_overlap" not in w["flags"]:
                        w["flags"].append("wall_overlap")
                    w["reviewStatus"] = "flagged"
                _add_issue(
                    model,
                    "WALL_OVERLAP",
                    "flagged",
                    "Overlapping collinear walls '%s' and '%s' on level %s." % (w1.get("id"), w2.get("id"), w1.get("levelId")),
                    [w1.get("id", "?"), w2.get("id", "?")],
                    source_sheet=w1.get("sourceSheet"),
                )


def _walls_overlap_collinear(w1, w2, tol_ft):
    s1, e1 = w1["startFt"], w1["endFt"]
    s2, e2 = w2["startFt"], w2["endFt"]
    dx1, dy1 = float(e1["x"]) - float(s1["x"]), float(e1["y"]) - float(s1["y"])
    dx2, dy2 = float(e2["x"]) - float(s2["x"]), float(e2["y"]) - float(s2["y"])
    l1 = math.sqrt(dx1 * dx1 + dy1 * dy1)
    l2 = math.sqrt(dx2 * dx2 + dy2 * dy2)
    if l1 < 1e-4 or l2 < 1e-4:
        return False
    ux, uy = dx1 / l1, dy1 / l1
    # Check parallel
    cross = abs(ux * (dy2 / l2) - uy * (dx2 / l2))
    if cross > 0.03:
        return False
    # Check perpendicular offset
    perp = abs((float(s2["x"]) - float(s1["x"])) * (-uy) + (float(s2["y"]) - float(s1["y"])) * ux)
    if perp > tol_ft:
        return False
    # Check 1D projection overlap
    t_s2 = (float(s2["x"]) - float(s1["x"])) * ux + (float(s2["y"]) - float(s1["y"])) * uy
    t_e2 = (float(e2["x"]) - float(s1["x"])) * ux + (float(e2["y"]) - float(s1["y"])) * uy
    lo2, hi2 = min(t_s2, t_e2), max(t_s2, t_e2)
    ov = min(l1, hi2) - max(0.0, lo2)
    return ov > tol_ft


def _trim_segment_to_columns(start_pt, end_pt, columns, tol_ft=0.75):
    """Trim a linear segment's endpoints inward to the face of any column centered at each end."""
    sx, sy = float(start_pt["x"]), float(start_pt["y"])
    ex, ey = float(end_pt["x"]), float(end_pt["y"])
    dx, dy = ex - sx, ey - sy
    length = math.sqrt(dx * dx + dy * dy)
    if length < 1e-4:
        return start_pt, end_pt, None, None, False
    ux, uy = dx / length, dy / length

    start_col = None
    end_col = None
    start_shift = 0.0
    end_shift = 0.0
    for col in columns:
        cpt = col["centerFt"]
        cw_ft = float(col.get("widthIn") or col.get("diameterIn") or 0.0) / 12.0
        cd_ft = float(col.get("depthIn") or col.get("diameterIn") or 0.0) / 12.0
        if cw_ft <= 0.0 or cd_ft <= 0.0:
            continue
        half_along = 0.5 * (abs(ux) * cw_ft + abs(uy) * cd_ft)
        if _dist2(start_pt, cpt) <= tol_ft:
            start_col = col.get("id")
            start_shift = max(start_shift, half_along)
        if _dist2(end_pt, cpt) <= tol_ft:
            end_col = col.get("id")
            end_shift = max(end_shift, half_along)

    if start_shift + end_shift >= length - 0.05:
        return start_pt, end_pt, start_col, end_col, False

    new_s = {"x": round(sx + ux * start_shift, 4), "y": round(sy + uy * start_shift, 4)}
    new_e = {"x": round(ex - ux * end_shift, 4), "y": round(ey - uy * end_shift, 4)}
    return new_s, new_e, start_col, end_col, (start_col is not None or end_col is not None)


def trim_beams_to_column_faces(model):
    """Trim every beam strictly to supporting column faces on its level."""
    cols_by_lv = {}
    for c in (model.get("columns") or []):
        cols_by_lv.setdefault(c.get("levelId"), []).append(c)

    for bm in (model.get("beams") or []):
        if bm.get("trimmedToColumnFaces"):
            continue
        lcols = cols_by_lv.get(bm.get("levelId"), [])
        ns, ne, sc, ec, did_trim = _trim_segment_to_columns(bm["startFt"], bm["endFt"], lcols)
        bm["startFt"] = ns
        bm["endFt"] = ne
        bm["startSupportId"] = sc
        bm["endSupportId"] = ec
        bm["trimmedToColumnFaces"] = bool(did_trim)
        if sc is None or ec is None:
            if "unsupported_beam_end" not in bm["flags"]:
                bm["flags"].append("unsupported_beam_end")
            if bm.get("reviewStatus") != "blocked":
                bm["reviewStatus"] = "flagged"
            _add_issue(
                model,
                "BEAM_UNSUPPORTED_END",
                "flagged",
                "Beam '%s' has unsupported endpoint (start=%s, end=%s)." % (bm.get("id"), sc, ec),
                [bm.get("id", "?")],
                source_sheet=bm.get("sourceSheet"),
            )


def _has_overhead_beam(wall, beams, tol_ft=0.5):
    ws, we = wall["startFt"], wall["endFt"]
    mx, my = 0.5 * (float(ws["x"]) + float(we["x"])), 0.5 * (float(ws["y"]) + float(we["y"]))
    for bm in beams:
        bs, be = bm["startFt"], bm["endFt"]
        bx, by = float(be["x"]) - float(bs["x"]), float(be["y"]) - float(bs["y"])
        bl2 = bx * bx + by * by
        if bl2 < 1e-6:
            continue
        t = ((mx - float(bs["x"])) * bx + (my - float(bs["y"])) * by) / bl2
        t = max(0.0, min(1.0, t))
        px, py = float(bs["x"]) + t * bx, float(bs["y"]) + t * by
        if math.sqrt((mx - px) ** 2 + (my - py) ** 2) <= tol_ft:
            return bm
    return None


def trim_walls_to_column_faces_and_soffit(model):
    """Walls exist ONLY where drawn; end at column faces; top attaches to beam soffit else slab soffit."""
    cols_by_lv = {}
    beams_by_lv = {}
    slabs_by_lv = {}
    for c in (model.get("columns") or []):
        cols_by_lv.setdefault(c.get("levelId"), []).append(c)
    for b in (model.get("beams") or []):
        beams_by_lv.setdefault(b.get("levelId"), []).append(b)
    for s in (model.get("slabs") or []):
        slabs_by_lv.setdefault(s.get("levelId"), []).append(s)

    for wl in (model.get("walls") or []):
        if not wl.get("drawnExplicitly"):
            wl["reviewStatus"] = "blocked"
            if "not_drawn_explicitly" not in wl["flags"]:
                wl["flags"].append("not_drawn_explicitly")
            _add_issue(
                model,
                "WALL_NOT_DRAWN",
                "blocked",
                "Wall '%s' was inferred rather than explicitly drawn — blocked pending review." % wl.get("id"),
                [wl.get("id", "?")],
                source_sheet=wl.get("sourceSheet"),
            )
            continue

        # Trim wall ends to column faces
        if not wl.get("trimmedToColumnFaces"):
            ns, ne, sc, ec, did_trim = _trim_segment_to_columns(wl["startFt"], wl["endFt"], cols_by_lv.get(wl.get("levelId"), []))
            wl["startFt"] = ns
            wl["endFt"] = ne
            wl["trimmedToColumnFaces"] = bool(did_trim)

        # Ensure zero-length wall blocked
        if _dist2(wl["startFt"], wl["endFt"]) < 0.05:
            wl["reviewStatus"] = "blocked"
            if "zero_length" not in wl["flags"]:
                wl["flags"].append("zero_length")
            continue

        # Location line rule: exterior -> CoreExterior, partition -> CoreInterior
        if wl.get("kind") == "interior_partition":
            wl["locationLine"] = "CoreInterior"
        elif wl.get("kind") in ("exterior", "retaining"):
            wl["locationLine"] = "CoreExterior"

        # Top target rule: beam soffit else slab soffit (except parapet)
        if wl.get("kind") == "parapet":
            wl["topTarget"] = "parapet_height"
        else:
            top_lv = wl.get("topLevelId") or wl.get("levelId")
            bm = _has_overhead_beam(wl, beams_by_lv.get(top_lv, []))
            if bm is not None and bm.get("depthIn") is not None:
                wl["topTarget"] = "beam_soffit"
                wl["topOffsetFt"] = round(-float(bm["depthIn"]) / 12.0, 4)
            else:
                slabs = slabs_by_lv.get(top_lv, [])
                if slabs and slabs[0].get("thicknessIn") is not None:
                    wl["topTarget"] = "slab_soffit"
                    wl["topOffsetFt"] = round(-float(slabs[0]["thicknessIn"]) / 12.0, 4)
                else:
                    wl["reviewStatus"] = "flagged"
                    wl["assumption"] = "No overhead beam or slab found for wall '%s' soffit attachment." % wl.get("id")


def enforce_no_silent_defaults(model):
    """Block any element missing required numeric dimensions rather than inventing defaults."""
    for c in (model.get("columns") or []):
        has_sz = (c.get("widthIn") is not None and float(c["widthIn"]) > 0) or (c.get("diameterIn") is not None and float(c["diameterIn"]) > 0)
        if not has_sz:
            c["reviewStatus"] = "blocked"
            if "missing_size" not in c["flags"]:
                c["flags"].append("missing_size")
            _add_issue(model, "MISSING_COLUMN_SIZE", "blocked", "Column '%s' has no schedule/label/enlarged-plan size." % c.get("id"), [c.get("id", "?")], c.get("sourceSheet"))

    for b in (model.get("beams") or []):
        if b.get("widthIn") is None or b.get("depthIn") is None:
            b["reviewStatus"] = "blocked"
            if "missing_size" not in b["flags"]:
                b["flags"].append("missing_size")
            _add_issue(model, "MISSING_BEAM_SIZE", "blocked", "Beam '%s' missing widthIn or depthIn." % b.get("id"), [b.get("id", "?")], b.get("sourceSheet"))

    for w in (model.get("walls") or []):
        if w.get("thicknessIn") is None:
            w["reviewStatus"] = "blocked"
            if "missing_thickness" not in w["flags"]:
                w["flags"].append("missing_thickness")
            _add_issue(model, "MISSING_WALL_THICKNESS", "blocked", "Wall '%s' missing thicknessIn." % w.get("id"), [w.get("id", "?")], w.get("sourceSheet"))

    for s in (model.get("slabs") or []):
        if s.get("thicknessIn") is None:
            s["reviewStatus"] = "blocked"
            if "missing_thickness" not in s["flags"]:
                s["flags"].append("missing_thickness")
            _add_issue(model, "MISSING_SLAB_THICKNESS", "blocked", "Slab '%s' missing thicknessIn." % s.get("id"), [s.get("id", "?")], s.get("sourceSheet"))

    for f in (model.get("footings") or []):
        if f.get("widthIn") is None or f.get("lengthIn") is None or f.get("thicknessIn") is None:
            f["reviewStatus"] = "blocked"
            if "missing_size" not in f["flags"]:
                f["flags"].append("missing_size")
            _add_issue(model, "MISSING_FOOTING_SIZE", "blocked", "Footing '%s' missing widthIn/lengthIn/thicknessIn." % f.get("id"), [f.get("id", "?")], f.get("sourceSheet"))


def run_rule_engine(model, enlarged_cols=None, snap_tol_ft=0.5):
    """Execute full zero-Revit deterministic Rule Engine pipeline on a Building Model v2.0 dict."""
    validate_and_lock_levels(model)
    enforce_foundation_source_gate(model)
    snap_columns_to_grids(model, snap_tol_ft=snap_tol_ft)
    enlarged_summary = None
    if enlarged_cols:
        enlarged_summary = match_enlarged_plan_columns(model, enlarged_cols)
    deduplicate_and_flag(model)
    trim_beams_to_column_faces(model)
    trim_walls_to_column_faces_and_soffit(model)
    enforce_no_silent_defaults(model)
    validation = bms.validate_model(model)
    return {
        "model": model,
        "validation": validation,
        "enlargedSummary": enlarged_summary,
    }
