# -*- coding: utf-8 -*-
"""In-memory CSV transport bus for Levels and Grids between Vision, UI tables, and Revit builder.

Never writes any file to disk — uses StringIO + csv in memory so zero datum fields are lost
between layers (Extractor -> Step 3 Tables -> ExternalEvent Revit Builder).
IronPython 2.7 safe: handles both StringIO and io.StringIO cleanly.
"""
import csv
try:
    from StringIO import StringIO
except ImportError:
    from io import StringIO


def serialize_levels_csv(datum_levels):
    """Serialize datum level dicts into an in-memory CSV string."""
    buf = StringIO()
    w = csv.writer(buf)
    w.writerow(["name", "elevation_ft", "is_building_story", "sheet_name"])
    for dl in (datum_levels or []):
        nm = str(dl.get("name") or "").strip()
        if not nm:
            continue
        ef = float(dl.get("elevationFt") if dl.get("elevationFt") is not None else dl.get("elevation_ft") or 0.0)
        is_story = "1" if bool(dl.get("createPlan", dl.get("isBuildingStory", True))) else "0"
        sn = str(dl.get("sheetName") or "").strip()
        w.writerow([nm, "{0:.4f}".format(ef), is_story, sn])
    return buf.getvalue()


def serialize_grids_csv(x_grids, y_grids):
    """Serialize X (vertical) and Y (horizontal) datum grids into an in-memory CSV string."""
    buf = StringIO()
    w = csv.writer(buf)
    w.writerow(["axis", "name", "pos_ft", "bay_label"])
    for g in (x_grids or []):
        nm = str(g.get("name") or "").strip()
        if not nm:
            continue
        pos = float(g.get("posFt") if g.get("posFt") is not None else g.get("pos_ft") or 0.0)
        bay = str(g.get("bay") or g.get("bayLabel") or "").strip()
        w.writerow(["X", nm, "{0:.4f}".format(pos), bay])
    for g in (y_grids or []):
        nm = str(g.get("name") or "").strip()
        if not nm:
            continue
        pos = float(g.get("posFt") if g.get("posFt") is not None else g.get("pos_ft") or 0.0)
        bay = str(g.get("bay") or g.get("bayLabel") or "").strip()
        w.writerow(["Y", nm, "{0:.4f}".format(pos), bay])
    return buf.getvalue()


def parse_levels_csv(csv_text):
    """Parse in-memory levels CSV string back into normalized level_specs dicts."""
    out = []
    if not csv_text or not str(csv_text).strip():
        return out
    reader = csv.DictReader(StringIO(str(csv_text)))
    for row in reader:
        nm = str(row.get("name") or "").strip()
        if not nm:
            continue
        ef = float(row.get("elevation_ft") or 0.0)
        is_story = str(row.get("is_building_story") or "1").strip() in ("1", "true", "True", "yes")
        sn = str(row.get("sheet_name") or "").strip()
        low_nm = nm.lower()
        fk = 1 if "level 1" in low_nm else (2 if ("grade" in low_nm or "level 2" in low_nm or "level two" in low_nm) else (3 if "level 3" in low_nm else None))
        out.append({
            "name": nm,
            "elevationFt": ef,
            "elevation_ft": ef,
            "createPlan": is_story,
            "isBuildingStory": is_story,
            "sheetName": sn,
            "floorKey": fk,
        })
    return out


def parse_grids_csv(csv_text):
    """Parse in-memory grids CSV string back into (x_grids, y_grids)."""
    x_grids = []
    y_grids = []
    if not csv_text or not str(csv_text).strip():
        return x_grids, y_grids
    reader = csv.DictReader(StringIO(str(csv_text)))
    for row in reader:
        ax = str(row.get("axis") or "").strip().upper()
        nm = str(row.get("name") or "").strip()
        if not nm:
            continue
        pos = float(row.get("pos_ft") or 0.0)
        bay = str(row.get("bay_label") or "").strip()
        item = {"name": nm, "posFt": pos, "bay": bay}
        if ax == "X":
            x_grids.append(item)
        elif ax == "Y":
            y_grids.append(item)
    return x_grids, y_grids


def pack_csv_bus(datum_levels, x_grids, y_grids):
    """Return an in-memory CSV bundle dict ready for state['datumCsv']."""
    return {
        "levelsCsv": serialize_levels_csv(datum_levels),
        "gridsCsv": serialize_grids_csv(x_grids, y_grids),
    }


def unpack_csv_bus(bus):
    """Unpack state['datumCsv'] into (datum_levels, x_grids, y_grids)."""
    if not isinstance(bus, dict):
        return [], [], []
    levels = parse_levels_csv(bus.get("levelsCsv") or "")
    xs, ys = parse_grids_csv(bus.get("gridsCsv") or "")
    return levels, xs, ys
