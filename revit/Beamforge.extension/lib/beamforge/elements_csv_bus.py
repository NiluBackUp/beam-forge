# -*- coding: utf-8 -*-
"""In-memory CSV transport bus for grid-anchored structural elements (Walls, Columns, Beams, Openings).

Matches datum_csv_bus.py pattern: uses StringIO + csv strictly in memory (zero files written to disk).
Every wall, column, beam, and opening references locked Revit Grid labels (e.g., '3C', '3F', '7F')
instead of raw pixels, guaranteeing 0.00 in vertical stacking eccentricity across floors.

IronPython 2.7 safe: no f-strings, no nonlocal.
"""
import csv
try:
    from StringIO import StringIO
except ImportError:
    from io import StringIO


def serialize_walls_csv(walls):
    """Serialize wall specs: W1 exterior (CoreExterior), W2 interior (CoreInterior) + optional exact mid-bay XY."""
    import json as _j
    buf = StringIO()
    w = csv.writer(buf)
    w.writerow(["bf_id", "code", "start_grid", "end_grid", "thickness_in", "base_level", "top_level", "location_line", "start_xy_ft", "end_xy_ft"])
    for item in (walls or []):
        code = str(item.get("code") or "W1").strip().upper()
        loc_line = item.get("location_line")
        if not loc_line:
            loc_line = "CoreExterior" if code == "W1" else "CoreInterior"
        sxy = _j.dumps(list(item["start_xy_ft"])) if item.get("start_xy_ft") else ""
        exy = _j.dumps(list(item["end_xy_ft"])) if item.get("end_xy_ft") else ""
        w.writerow([
            str(item.get("bf_id") or "").strip(),
            code,
            str(item.get("start_grid") or "").strip(),
            str(item.get("end_grid") or "").strip(),
            "{0:.2f}".format(float(item.get("thickness_in") or (10.0 if code == "W1" else 5.0))),
            str(item.get("base_level") or "").strip(),
            str(item.get("top_level") or "").strip(),
            str(loc_line).strip(),
            sxy,
            exy,
        ])
    return buf.getvalue()


def parse_walls_csv(csv_text):
    import json as _j
    out = []
    if not csv_text or not str(csv_text).strip():
        return out
    for row in csv.DictReader(StringIO(str(csv_text))):
        code = str(row.get("code") or "W1").strip().upper()
        rec = {
            "bf_id": str(row.get("bf_id") or "").strip(),
            "code": code,
            "start_grid": str(row.get("start_grid") or "").strip(),
            "end_grid": str(row.get("end_grid") or "").strip(),
            "thickness_in": float(row.get("thickness_in") or (10.0 if code == "W1" else 5.0)),
            "base_level": str(row.get("base_level") or "").strip(),
            "top_level": str(row.get("top_level") or "").strip(),
            "location_line": str(row.get("location_line") or ("CoreExterior" if code == "W1" else "CoreInterior")).strip(),
        }
        for k in ("start_xy_ft", "end_xy_ft"):
            raw = str(row.get(k) or "").strip()
            if raw:
                try:
                    pts = _j.loads(raw)
                    if isinstance(pts, list) and len(pts) == 2:
                        rec[k] = [float(pts[0]), float(pts[1])]
                except Exception:
                    pass
        out.append(rec)
    return out


def serialize_columns_csv(columns):
    buf = StringIO()
    w = csv.writer(buf)
    w.writerow(["bf_id", "code", "grid", "width_in", "depth_in", "base_level", "top_level"])
    for item in (columns or []):
        w.writerow([
            str(item.get("bf_id") or "").strip(),
            str(item.get("code") or "C1").strip().upper(),
            str(item.get("grid") or "").strip(),
            "{0:.2f}".format(float(item.get("width_in") or 10.0)),
            "{0:.2f}".format(float(item.get("depth_in") or 10.0)),
            str(item.get("base_level") or "").strip(),
            str(item.get("top_level") or "").strip(),
        ])
    return buf.getvalue()


def parse_columns_csv(csv_text):
    out = []
    if not csv_text or not str(csv_text).strip():
        return out
    for row in csv.DictReader(StringIO(str(csv_text))):
        out.append({
            "bf_id": str(row.get("bf_id") or "").strip(),
            "code": str(row.get("code") or "C1").strip().upper(),
            "grid": str(row.get("grid") or "").strip(),
            "width_in": float(row.get("width_in") or 10.0),
            "depth_in": float(row.get("depth_in") or 10.0),
            "base_level": str(row.get("base_level") or "").strip(),
            "top_level": str(row.get("top_level") or "").strip(),
        })
    return out


def serialize_openings_csv(openings):
    """Serialize doors (D1-D3) & windows (WIN1-WIN3) hosted on walls with >= 0.90 ft jamb clearance."""
    buf = StringIO()
    w = csv.writer(buf)
    w.writerow(["bf_id", "code", "host_wall_bf_id", "offset_ft", "width_in", "height_in", "sill_in"])
    for item in (openings or []):
        w.writerow([
            str(item.get("bf_id") or "").strip(),
            str(item.get("code") or "WIN1").strip().upper(),
            str(item.get("host_wall_bf_id") or "").strip(),
            "{0:.3f}".format(float(item.get("offset_ft") or 0.0)),
            "{0:.2f}".format(float(item.get("width_in") or 36.0)),
            "{0:.2f}".format(float(item.get("height_in") or 48.0)),
            "{0:.2f}".format(float(item.get("sill_in") or 0.0)),
        ])
    return buf.getvalue()


def parse_openings_csv(csv_text):
    out = []
    if not csv_text or not str(csv_text).strip():
        return out
    for row in csv.DictReader(StringIO(str(csv_text))):
        out.append({
            "bf_id": str(row.get("bf_id") or "").strip(),
            "code": str(row.get("code") or "WIN1").strip().upper(),
            "host_wall_bf_id": str(row.get("host_wall_bf_id") or "").strip(),
            "offset_ft": float(row.get("offset_ft") or 0.0),
            "width_in": float(row.get("width_in") or 36.0),
            "height_in": float(row.get("height_in") or 48.0),
            "sill_in": float(row.get("sill_in") or 0.0),
        })
    return out


def serialize_beams_csv(beams):
    """Serialize structural beams (B1) placed at upper level with 0/0 offsets."""
    buf = StringIO()
    w = csv.writer(buf)
    w.writerow(["bf_id", "code", "start_grid", "end_grid", "width_in", "depth_in", "level"])
    for item in (beams or []):
        w.writerow([
            str(item.get("bf_id") or "").strip(),
            str(item.get("code") or "B1").strip().upper(),
            str(item.get("start_grid") or "").strip(),
            str(item.get("end_grid") or "").strip(),
            "{0:.2f}".format(float(item.get("width_in") or 10.0)),
            "{0:.2f}".format(float(item.get("depth_in") or 12.0)),
            str(item.get("level") or "").strip(),
        ])
    return buf.getvalue()


def parse_beams_csv(csv_text):
    out = []
    if not csv_text or not str(csv_text).strip():
        return out
    for row in csv.DictReader(StringIO(str(csv_text))):
        out.append({
            "bf_id": str(row.get("bf_id") or "").strip(),
            "code": str(row.get("code") or "B1").strip().upper(),
            "start_grid": str(row.get("start_grid") or "").strip(),
            "end_grid": str(row.get("end_grid") or "").strip(),
            "width_in": float(row.get("width_in") or 10.0),
            "depth_in": float(row.get("depth_in") or 12.0),
            "level": str(row.get("level") or "").strip(),
        })
    return out


def serialize_slabs_csv(slabs):
    """Serialize floor slabs (S1) supporting true polygonal boundaries + void cutouts."""
    import json as _j
    buf = StringIO()
    w = csv.writer(buf)
    w.writerow(["bf_id", "code", "min_grid", "max_grid", "thickness_in", "level", "boundary_json"])
    for item in (slabs or []):
        bobj = {}
        if item.get("boundary_grids"):
            bobj["boundary_grids"] = list(item["boundary_grids"])
        if item.get("boundary_points_ft"):
            bobj["boundary_points_ft"] = list(item["boundary_points_ft"])
        if item.get("openings"):
            bobj["openings"] = list(item["openings"])
        if item.get("family_choice"):
            bobj["family_choice"] = str(item["family_choice"])
        bjson = _j.dumps(bobj) if bobj else ""
        w.writerow([
            str(item.get("bf_id") or "").strip(),
            str(item.get("code") or "S1").strip().upper(),
            str(item.get("min_grid") or "").strip(),
            str(item.get("max_grid") or "").strip(),
            "{0:.2f}".format(float(item.get("thickness_in") or 6.0)),
            str(item.get("level") or "").strip(),
            bjson,
        ])
    return buf.getvalue()


def parse_slabs_csv(csv_text):
    import json as _j
    out = []
    if not csv_text or not str(csv_text).strip():
        return out
    for row in csv.DictReader(StringIO(str(csv_text))):
        rec = {
            "bf_id": str(row.get("bf_id") or "").strip(),
            "code": str(row.get("code") or "S1").strip().upper(),
            "min_grid": str(row.get("min_grid") or "").strip(),
            "max_grid": str(row.get("max_grid") or "").strip(),
            "thickness_in": float(row.get("thickness_in") or 6.0),
            "level": str(row.get("level") or "").strip(),
        }
        raw = str(row.get("boundary_json") or "").strip()
        if raw:
            try:
                bobj = _j.loads(raw)
                if isinstance(bobj, dict):
                    for bk in ("boundary_grids", "boundary_points_ft", "openings", "family_choice"):
                        if bobj.get(bk):
                            rec[bk] = bobj[bk]
            except Exception:
                pass
        out.append(rec)
    return out


def serialize_footings_csv(footings):
    """Serialize isolated footings (F1) strictly 1:1 under ground/foundation columns."""
    buf = StringIO()
    w = csv.writer(buf)
    w.writerow(["bf_id", "code", "grid", "width_in", "depth_in", "thickness_in", "level"])
    for item in (footings or []):
        w.writerow([
            str(item.get("bf_id") or "").strip(),
            str(item.get("code") or "F1").strip().upper(),
            str(item.get("grid") or "").strip(),
            "{0:.2f}".format(float(item.get("width_in") or 60.0)),
            "{0:.2f}".format(float(item.get("depth_in") or 60.0)),
            "{0:.2f}".format(float(item.get("thickness_in") or 18.0)),
            str(item.get("level") or "").strip(),
        ])
    return buf.getvalue()


def parse_footings_csv(csv_text):
    out = []
    if not csv_text or not str(csv_text).strip():
        return out
    for row in csv.DictReader(StringIO(str(csv_text))):
        out.append({
            "bf_id": str(row.get("bf_id") or "").strip(),
            "code": str(row.get("code") or "F1").strip().upper(),
            "grid": str(row.get("grid") or "").strip(),
            "width_in": float(row.get("width_in") or 60.0),
            "depth_in": float(row.get("depth_in") or 60.0),
            "thickness_in": float(row.get("thickness_in") or 18.0),
            "level": str(row.get("level") or "").strip(),
        })
    return out


def pack_elements_csv(walls, columns, openings, beams=None, slabs=None, footings=None):
    return {
        "wallsCsv": serialize_walls_csv(walls),
        "columnsCsv": serialize_columns_csv(columns),
        "openingsCsv": serialize_openings_csv(openings),
        "beamsCsv": serialize_beams_csv(beams or []),
        "slabsCsv": serialize_slabs_csv(slabs or []),
        "footingsCsv": serialize_footings_csv(footings or []),
    }


def unpack_elements_csv(bus):
    if not isinstance(bus, dict):
        return [], [], []
    return (
        parse_walls_csv(bus.get("wallsCsv") or ""),
        parse_columns_csv(bus.get("columnsCsv") or ""),
        parse_openings_csv(bus.get("openingsCsv") or ""),
    )


def unpack_elements_csv_full(bus):
    if not isinstance(bus, dict):
        return [], [], [], [], [], []
    return (
        parse_walls_csv(bus.get("wallsCsv") or ""),
        parse_columns_csv(bus.get("columnsCsv") or ""),
        parse_openings_csv(bus.get("openingsCsv") or ""),
        parse_beams_csv(bus.get("beamsCsv") or ""),
        parse_slabs_csv(bus.get("slabsCsv") or ""),
        parse_footings_csv(bus.get("footingsCsv") or ""),
    )
