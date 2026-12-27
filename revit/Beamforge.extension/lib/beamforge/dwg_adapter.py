# -*- coding: utf-8 -*-
"""Teigha-free ASCII DXF Adapter producing Beamforge Building Model v2.0.

Zero Revit dependency, zero Teigha/ODA DLLs.
Compatible with IronPython 2.7 (Revit 2024 pyRevit) and CPython 3.

Note: Behavior follows docs/specs/dwg-adapter-behavior-spec.md.
Binary .dwg files are NOT parsed here (they use Revit's native ImportInstance/Link
geometry reader inside ExternalEvent, or user-exported DXF).
"""
from __future__ import division
import math
import re

from beamforge import building_model_schema as bms

_INSUNITS_TO_FT = {
    1: 1.0 / 12.0,     # inches
    2: 1.0,            # feet
    4: 1.0 / 304.8,    # millimeters
    5: 1.0 / 30.48,    # centimeters
    6: 1.0 / 0.3048,   # meters
}

DEFAULT_LAYER_MAP = (
    ("grid", ("S-GRID", "A-GRID", "GRID", "AXIS")),
    ("footing", ("S-FNDN", "S-FOOT", "FNDN", "FOOTING", "FOUNDATION")),
    ("column", ("S-COLS", "S-COL", "STR-COL", "COLUMN", "COL", "PIER")),
    ("beam", ("S-BEAM", "S-FRAM", "STR-BEAM", "BEAM", "GIRDER")),
    ("wall_interior", ("A-WALL-INTR", "A-WALL-PART", "WALL-INT", "PARTITION")),
    ("wall_exterior", ("A-WALL-EXTR", "S-WALL", "A-WALL", "WALL-EXT", "WALL")),
    ("slab", ("S-SLAB", "A-FLOR", "SLAB", "FLOOR")),
    ("door", ("A-DOOR", "DOOR")),
    ("window", ("A-GLAZ", "A-WIND", "WINDOW", "GLAZ")),
)

_RE_RECT_SIZE = re.compile(r"(\d{1,4}(?:\.\d+)?)\s*[xX]\s*(\d{1,4}(?:\.\d+)?)")


def map_layer_to_category(layer_name, custom_map=None):
    """Map a CAD layer name to a canonical Beamforge category using case-insensitive tokens."""
    up = str(layer_name or "").strip().upper()
    if custom_map and up in custom_map:
        return custom_map[up]
    for cat, tokens in DEFAULT_LAYER_MAP:
        for tok in tokens:
            if tok in up:
                return cat
    return "unknown"


def _prop_str(props, code, default=""):
    for c, v in props:
        if c == code:
            return v
    return default


def _prop_float(props, code, default=0.0):
    for c, v in props:
        if c == code:
            try:
                return float(v)
            except Exception:
                return default
    return default


def _prop_int(props, code, default=0):
    for c, v in props:
        if c == code:
            try:
                return int(float(v))
            except Exception:
                return default
    return default


def parse_dxf_text(dxf_text):
    """Parse ASCII DXF text into raw normalized dicts with explicit $INSUNITS detection."""
    norm = str(dxf_text or "").replace("\r\n", "\n").replace("\r", "\n")
    raw_lines = norm.split("\n")
    pairs = []
    i = 0
    while i + 1 < len(raw_lines):
        code_s = raw_lines[i].strip()
        val_s = raw_lines[i + 1].strip()
        if code_s:
            try:
                pairs.append((int(code_s), val_s))
            except Exception:
                pass
        i += 2

    insunits = 0
    for idx in range(len(pairs) - 1):
        if pairs[idx][0] == 9 and pairs[idx][1] == "$INSUNITS" and pairs[idx + 1][0] == 70:
            try:
                insunits = int(pairs[idx + 1][1])
            except Exception:
                insunits = 0
            break

    unit_to_ft = _INSUNITS_TO_FT.get(insunits)
    scale_factor = unit_to_ft if unit_to_ft is not None else 1.0

    lines = []
    polylines = []
    circles = []
    inserts = []
    texts = []

    in_entities = False
    idx = 0
    while idx < len(pairs):
        code, val = pairs[idx]
        if code == 2 and val.upper() == "ENTITIES":
            in_entities = True
            idx += 1
            continue
        if in_entities and code == 0 and val.upper() == "ENDSEC":
            break
        if not in_entities or code != 0:
            idx += 1
            continue

        etype = val.upper()
        idx += 1
        props = []
        while idx < len(pairs) and pairs[idx][0] != 0:
            props.append(pairs[idx])
            idx += 1

        layer = _prop_str(props, 8, "0")
        if etype == "LINE":
            lines.append({
                "layer": layer,
                "start": {"x": _prop_float(props, 10) * scale_factor, "y": _prop_float(props, 20) * scale_factor},
                "end": {"x": _prop_float(props, 11) * scale_factor, "y": _prop_float(props, 21) * scale_factor},
            })
        elif etype == "LWPOLYLINE":
            pts = []
            pending_x = None
            closed = (_prop_int(props, 70) & 1) == 1
            for c, v in props:
                if c == 10:
                    try:
                        pending_x = float(v) * scale_factor
                    except Exception:
                        pending_x = None
                elif c == 20 and pending_x is not None:
                    try:
                        pts.append({"x": pending_x, "y": float(v) * scale_factor})
                    except Exception:
                        pass
                    pending_x = None
            if len(pts) >= 2:
                polylines.append({"layer": layer, "points": pts, "closed": closed})
        elif etype == "CIRCLE":
            circles.append({
                "layer": layer,
                "center": {"x": _prop_float(props, 10) * scale_factor, "y": _prop_float(props, 20) * scale_factor},
                "radius": _prop_float(props, 40) * scale_factor,
            })
        elif etype == "INSERT":
            inserts.append({
                "layer": layer,
                "block": _prop_str(props, 2, "BLOCK"),
                "position": {"x": _prop_float(props, 10) * scale_factor, "y": _prop_float(props, 20) * scale_factor},
                "rotation": _prop_float(props, 50, 0.0),
                "scaleX": _prop_float(props, 41, 1.0),
                "scaleY": _prop_float(props, 42, 1.0),
            })
        elif etype in ("TEXT", "MTEXT"):
            texts.append({
                "layer": layer,
                "text": _prop_str(props, 1, ""),
                "position": {"x": _prop_float(props, 10) * scale_factor, "y": _prop_float(props, 20) * scale_factor},
            })

    return {
        "insunits": insunits,
        "unitToFt": unit_to_ft,
        "lines": lines,
        "polylines": polylines,
        "circles": circles,
        "inserts": inserts,
        "texts": texts,
    }


def _poly_area(pts):
    if len(pts) < 3:
        return 0.0
    s = 0.0
    n = len(pts)
    for i in range(n):
        j = (i + 1) % n
        s += pts[i]["x"] * pts[j]["y"] - pts[j]["x"] * pts[i]["y"]
    return abs(s) * 0.5


def _point_in_poly(pt, poly):
    x, y = pt["x"], pt["y"]
    inside = False
    n = len(poly)
    j = n - 1
    for i in range(n):
        xi, yi = poly[i]["x"], poly[i]["y"]
        xj, yj = poly[j]["x"], poly[j]["y"]
        if ((yi > y) != (yj > y)):
            denom = (yj - yi)
            if abs(denom) > 1e-12:
                x_int = (xj - xi) * (y - yi) / denom + xi
                if x < x_int:
                    inside = not inside
        j = i
    return inside


def _bbox_dims_in(pts):
    xs = [p["x"] for p in pts]
    ys = [p["y"] for p in pts]
    w_in = round((max(xs) - min(xs)) * 12.0, 2)
    d_in = round((max(ys) - min(ys)) * 12.0, 2)
    cx = round(0.5 * (max(xs) + min(xs)), 4)
    cy = round(0.5 * (max(ys) + min(ys)), 4)
    return cx, cy, w_in, d_in


def _is_closed_loop(poly):
    pts = poly["points"]
    if len(pts) < 3:
        return False
    if poly.get("closed"):
        return True
    dx = pts[0]["x"] - pts[-1]["x"]
    dy = pts[0]["y"] - pts[-1]["y"]
    return math.sqrt(dx * dx + dy * dy) <= 0.05


def _nearest_text_label(pt, texts, max_dist_ft=4.0):
    best = None
    best_d = max_dist_ft
    for t in texts:
        dx = t["position"]["x"] - pt["x"]
        dy = t["position"]["y"] - pt["y"]
        d = math.sqrt(dx * dx + dy * dy)
        if d <= best_d and str(t.get("text") or "").strip():
            best_d = d
            best = str(t["text"]).strip()
    return best


def dxf_to_building_model(dxf_text, sheet_id, file_name, sheet_kind="floor_plan", level_id="L0", project_name="DXF Project", custom_layer_map=None):
    """Convert ASCII DXF content directly into a canonical Building Model v2.0 dict.

    No silent defaults: missing $INSUNITS sets scale.status='blocked_missing_scale';
    missing thicknesses/sizes emit null + reviewStatus='blocked'.
    """
    parsed = parse_dxf_text(dxf_text)
    units_label = "mm" if parsed["insunits"] == 4 else ("m" if parsed["insunits"] == 6 else "ft-in")
    model = bms.make_empty_model(project_name, units=units_label)
    model["sources"].append({
        "sheetId": str(sheet_id),
        "fileName": str(file_name),
        "adapter": "dxf",
        "sheetKind": str(sheet_kind),
        "pageNumber": 1,
        "titleText": str(file_name),
        "parentSheetId": None,
        "levelHint": str(level_id),
    })

    if parsed["unitToFt"] is not None:
        model["scale"] = {
            "status": "confirmed",
            "source": "cad_insunits",
            "unitsPerDrawingUnit": parsed["unitToFt"],
            "pixelsPerFoot": None,
            "originPx": None,
            "affineResidualPx": 0.0,
            "sourceSheet": str(sheet_id),
            "confidence": 1.0,
            "assumption": None,
        }
    else:
        model["scale"] = {
            "status": "blocked_missing_scale",
            "source": "missing",
            "unitsPerDrawingUnit": None,
            "pixelsPerFoot": None,
            "originPx": None,
            "affineResidualPx": None,
            "sourceSheet": str(sheet_id),
            "confidence": 0.0,
            "assumption": "DXF $INSUNITS is missing/unitless (0). User must confirm units before build.",
        }

    texts = parsed["texts"]
    slab_loops = []

    # 1. Lines -> grids, beams, walls
    g_idx = 0
    b_idx = 0
    w_idx = 0
    for ln in parsed["lines"]:
        cat = map_layer_to_category(ln["layer"], custom_layer_map)
        s, e = ln["start"], ln["end"]
        dx, dy = e["x"] - s["x"], e["y"] - s["y"]
        if math.sqrt(dx * dx + dy * dy) < 0.05:
            continue
        if cat == "grid":
            g_idx += 1
            axis = "X" if abs(dx) < abs(dy) else "Y"
            pos = round(0.5 * (s["x"] + e["x"]), 4) if axis == "X" else round(0.5 * (s["y"] + e["y"]), 4)
            lbl = _nearest_text_label(s, texts, max_dist_ft=5.0) or _nearest_text_label(e, texts, max_dist_ft=5.0) or ("G%d" % g_idx)
            model["grids"].append(dict(
                id="GR-%d" % g_idx, label=lbl, axis=axis, positionFt=pos, isDerivedFromDimension=True,
                **bms.make_provenance(sheet_id, 0.95, None, "confirmed", [])
            ))
        elif cat == "beam":
            b_idx += 1
            mid = {"x": 0.5 * (s["x"] + e["x"]), "y": 0.5 * (s["y"] + e["y"])}
            lbl = _nearest_text_label(mid, texts, max_dist_ft=4.0)
            w_in, d_in = None, None
            if lbl:
                m = _RE_RECT_SIZE.search(lbl)
                if m:
                    w_in, d_in = float(m.group(1)), float(m.group(2))
                    if parsed["insunits"] == 4:
                        w_in, d_in = round(w_in / 25.4, 2), round(d_in / 25.4, 2)
            has_sz = w_in is not None and d_in is not None
            model["beams"].append(dict(
                id="BM-%d" % b_idx, mark="B1", levelId=level_id, startFt=s, endFt=e,
                widthIn=w_in, depthIn=d_in, trimmedToColumnFaces=False,
                startSupportId=None, endSupportId=None, typeNameVerbatim=lbl,
                **bms.make_provenance(
                    sheet_id, 0.9 if has_sz else 0.6,
                    None if has_sz else "Missing beam dimension label on layer '%s'." % ln["layer"],
                    "confirmed" if has_sz else "blocked",
                    [] if has_sz else ["missing_size"],
                )
            ))
        elif cat in ("wall_exterior", "wall_interior"):
            w_idx += 1
            is_ext = (cat == "wall_exterior")
            model["walls"].append(dict(
                id="WL-%d" % w_idx, mark="W1" if is_ext else "W2",
                kind="exterior" if is_ext else "interior_partition",
                levelId=level_id, topLevelId=None, startFt=s, endFt=e,
                thicknessIn=None,
                locationLine="CoreExterior" if is_ext else "CoreInterior",
                topTarget="beam_soffit" if is_ext else "slab_soffit",
                topOffsetFt=None, drawnExplicitly=True, trimmedToColumnFaces=False,
                typeNameVerbatim=ln["layer"],
                **bms.make_provenance(
                    sheet_id, 0.8,
                    "Wall thickness not specified on DXF layer '%s'; confirm before build." % ln["layer"],
                    "blocked", ["missing_thickness"],
                )
            ))

    # 2. Polylines -> closed columns, footings, slab loops; open polylines -> walls/beams
    c_idx = 0
    f_idx = 0
    for pl in parsed["polylines"]:
        cat = map_layer_to_category(pl["layer"], custom_layer_map)
        closed = _is_closed_loop(pl)
        pts = pl["points"]
        if closed and cat == "column":
            c_idx += 1
            cx, cy, w_in, d_in = _bbox_dims_in(pts)
            lbl = _nearest_text_label({"x": cx, "y": cy}, texts, max_dist_ft=4.0)
            model["columns"].append(dict(
                id="CL-%d" % c_idx, mark=lbl or ("C%d" % c_idx), levelId=level_id, topLevelId=None,
                centerFt={"x": cx, "y": cy}, gridLabel=None, lockedToGrid=False,
                shape="square" if abs(w_in - d_in) < 0.25 else "rectangular",
                widthIn=w_in if w_in > 0 else None, depthIn=d_in if d_in > 0 else None,
                diameterIn=None, rotationDeg=0.0, typeNameVerbatim=lbl,
                sizeSource="dwg_geometry",
                **bms.make_provenance(sheet_id, 0.92, None, "confirmed", [])
            ))
        elif closed and cat == "footing":
            f_idx += 1
            cx, cy, w_in, d_in = _bbox_dims_in(pts)
            is_fdn_doc = sheet_kind in ("foundation_plan", "schedule")
            model["footings"].append(dict(
                id="FT-%d" % f_idx, mark="F1", levelId=level_id, hostColumnId=None,
                centerFt={"x": cx, "y": cy}, widthIn=w_in, lengthIn=d_in, thicknessIn=None,
                sourceIsFoundationDoc=is_fdn_doc, typeNameVerbatim=None,
                **bms.make_provenance(
                    sheet_id, 0.85 if is_fdn_doc else 0.4,
                    "Footing thickness missing; confirm from foundation schedule." if is_fdn_doc else "Footing on non-foundation sheet.",
                    "blocked", ["missing_size"],
                )
            ))
        elif closed and cat == "slab":
            area = _poly_area(pts)
            if area >= 1.0:
                slab_loops.append({"layer": pl["layer"], "points": pts, "area": area})
        elif not closed and cat in ("wall_exterior", "wall_interior"):
            is_ext = (cat == "wall_exterior")
            for k in range(len(pts) - 1):
                w_idx += 1
                model["walls"].append(dict(
                    id="WL-%d" % w_idx, mark="W1" if is_ext else "W2",
                    kind="exterior" if is_ext else "interior_partition",
                    levelId=level_id, topLevelId=None, startFt=pts[k], endFt=pts[k + 1],
                    thicknessIn=None, locationLine="CoreExterior" if is_ext else "CoreInterior",
                    topTarget="slab_soffit", topOffsetFt=None, drawnExplicitly=True,
                    trimmedToColumnFaces=False, typeNameVerbatim=pl["layer"],
                    **bms.make_provenance(sheet_id, 0.8, "Wall thickness missing.", "blocked", ["missing_thickness"])
                ))

    # 3. Round columns (CIRCLE)
    for cir in parsed["circles"]:
        cat = map_layer_to_category(cir["layer"], custom_layer_map)
        if cat == "column" and cir["radius"] > 0:
            c_idx += 1
            dia_in = round(cir["radius"] * 2.0 * 12.0, 2)
            model["columns"].append(dict(
                id="CL-%d" % c_idx, mark="C%d" % c_idx, levelId=level_id, topLevelId=None,
                centerFt=cir["center"], gridLabel=None, lockedToGrid=False,
                shape="round", widthIn=None, depthIn=None, diameterIn=dia_in,
                rotationDeg=0.0, typeNameVerbatim=None, sizeSource="dwg_geometry",
                **bms.make_provenance(sheet_id, 0.92, None, "confirmed", [])
            ))

    # 4. Inserts -> doors / windows
    op_idx = 0
    for ins in parsed["inserts"]:
        cat = map_layer_to_category(ins["layer"], custom_layer_map)
        if cat in ("door", "window"):
            op_idx += 1
            model["openings"].append(dict(
                id="OP-%d" % op_idx, mark="D1" if cat == "door" else "WIN1",
                kind=cat, levelId=level_id, hostWallId=None, centerFt=ins["position"],
                widthIn=None, heightIn=None, sillIn=None, typeNameVerbatim=ins["block"],
                **bms.make_provenance(sheet_id, 0.75, "Opening size from block '%s' unverified." % ins["block"], "flagged", [])
            ))

    # 5. Classify outer slab loops vs inner void loops
    slab_loops.sort(key=lambda item: -item["area"])
    used_as_void = set()
    sl_idx = 0
    for i, outer in enumerate(slab_loops):
        if i in used_as_void:
            continue
        voids = []
        for j in range(i + 1, len(slab_loops)):
            if j in used_as_void:
                continue
            inner = slab_loops[j]
            # Check centroid/first vertex inside outer loop
            if _point_in_poly(inner["points"][0], outer["points"]):
                voids.append(inner["points"])
                used_as_void.add(j)
        sl_idx += 1
        model["slabs"].append(dict(
            id="SL-%d" % sl_idx, mark="S1", levelId=level_id,
            boundaryFt=outer["points"], voidsFt=voids, thicknessIn=None,
            isRoof=(sheet_kind == "roof_plan"), typeNameVerbatim=outer["layer"],
            **bms.make_provenance(
                sheet_id, 0.85,
                "Slab thickness missing from DXF layer '%s'; confirm before build." % outer["layer"],
                "blocked", ["missing_thickness"],
            )
        ))

    return model
