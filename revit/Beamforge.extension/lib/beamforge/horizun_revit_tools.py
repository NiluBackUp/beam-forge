# -*- coding: utf-8 -*-
"""Concrete Revit 2024 handlers for all 11 typed Horizun Tool Contract operations.

NO AI/Gemini API calls live here — strictly pure drawing read / Revit API operations.
Reuses Beamforge's grid_anchored_builder, clash_checker, dwg_adapter, and WarningCollector.
IronPython 2.7 & CPython 3 safe (no f-strings, no nonlocal, no bare Element.Name).
"""
from __future__ import division
import os

from beamforge import dwg_adapter
from beamforge import grid_anchored_builder as gab
from beamforge import horizun_guard as hguard
from beamforge import horizun_reconcile as hrec
from beamforge import revit_builder_v2 as rb2

try:
    from Autodesk.Revit.DB import (
        BuiltInCategory,
        BuiltInParameter,
        Element,
        ElementId,
        FamilySymbol,
        FilteredElementCollector,
        FloorType,
        Grid,
        Level,
        TransactionGroup,
        Transaction,
        Wall,
        WallKind,
        WallType,
    )
    from System import Int64 as _Int64
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False


def _eid(val):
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


def _name(el):
    try:
        return str(Element.Name.__get__(el) or "").strip()
    except Exception:
        return ""


def _read_drawing_data(args, doc_ctx):
    """Extract PDF / DWG / DXF metadata, distinguishing measured facts vs AI-interpreted items."""
    sources = args.get("sources") or []
    measured = []
    ai_items = []
    ambiguous = []
    warnings = []
    for src in sources:
        fpath = str(src.get("path") or "")
        ext = os.path.splitext(fpath)[1].lower()
        sname = str(src.get("fileName") or os.path.basename(fpath) or "sheet")
        if ext == ".dxf" and os.path.isfile(fpath):
            with open(fpath, "r") as f:
                m = dwg_adapter.dxf_to_building_model(f.read(), sname, sname, sheet_kind=str(src.get("role") or "floor_plan"))
            measured.append({"sourceSheet": sname, "format": "dxf", "scaleStatus": m["scale"]["status"], "counts": {"grids": len(m["grids"]), "columns": len(m["columns"]), "beams": len(m["beams"]), "walls": len(m["walls"]), "slabs": len(m["slabs"]), "footings": len(m["footings"])}})
            if m["scale"]["status"] == "blocked_missing_scale":
                ambiguous.append({"sourceSheet": sname, "reason": "DXF $INSUNITS missing/unitless — user must confirm units."})
        elif ext in (".dwg", ".pdf"):
            rec = {"sourceSheet": sname, "format": ext.lstrip("."), "role": src.get("role"), "ocrText": src.get("ocrText")}
            if src.get("hasVectorCadJson"):
                measured.append(rec)
            else:
                ai_items.append(rec)
            if not src.get("role") or src.get("role") == "ambiguous":
                ambiguous.append({"sourceSheet": sname, "reason": "Role ambiguous — requires human confirmation."})
        else:
            warnings.append("Skipped unsupported source: " + sname)
    return {"ok": True, "sources": len(sources), "measuredFacts": measured, "aiInterpretedFacts": ai_items, "ambiguousItems": ambiguous, "warnings": warnings}


def _get_revit_levels(args, doc_ctx):
    doc = doc_ctx.get("doc")
    if not HAS_REVIT or doc is None:
        return {"ok": False, "errorCode": "NO_ACTIVE_DOCUMENT", "errors": ["No active Revit document."]}
    lvs = []
    for lv in FilteredElementCollector(doc).OfClass(Level):
        lvs.append({
            "id": _eid_int(lv.Id),
            "uniqueId": str(lv.UniqueId),
            "name": _name(lv),
            "elevationFt": round(float(lv.Elevation), 4),
            "elevationM": round(hrec.to_m(lv.Elevation), 4),
        })
    lvs.sort(key=lambda d: d["elevationFt"])
    return {"ok": True, "levels": lvs, "count": len(lvs), "warnings": []}


def _get_revit_grids(args, doc_ctx):
    doc = doc_ctx.get("doc")
    if not HAS_REVIT or doc is None:
        return {"ok": False, "errorCode": "NO_ACTIVE_DOCUMENT", "errors": ["No active Revit document."]}
    xg = []
    yg = []
    for g in FilteredElementCollector(doc).OfClass(Grid):
        c = g.Curve
        p0, p1 = c.GetEndPoint(0), c.GetEndPoint(1)
        dx, dy = abs(p1.X - p0.X), abs(p1.Y - p0.Y)
        nm = _name(g)
        if dx < dy:
            pos = 0.5 * (p0.X + p1.X)
            xg.append({"id": _eid_int(g.Id), "name": nm, "posFt": round(pos, 4), "posM": round(hrec.to_m(pos), 4)})
        else:
            pos = 0.5 * (p0.Y + p1.Y)
            yg.append({"id": _eid_int(g.Id), "name": nm, "posFt": round(pos, 4), "posM": round(hrec.to_m(pos), 4)})
    xg.sort(key=lambda d: d["posFt"])
    yg.sort(key=lambda d: d["posFt"])
    return {"ok": True, "xGrids": xg, "yGrids": yg, "count": len(xg) + len(yg), "warnings": []}


def _find_family_types(args, doc_ctx):
    doc = doc_ctx.get("doc")
    if not HAS_REVIT or doc is None:
        return {"ok": False, "errorCode": "NO_ACTIVE_DOCUMENT", "errors": ["No active Revit document."]}
    cat_name = str(args.get("category") or "").strip()
    query = str(args.get("query") or "").strip().lower()
    bic = getattr(BuiltInCategory, cat_name, None)
    if bic is None:
        return {"ok": False, "errorCode": "INVALID_CATEGORY", "errors": ["Unknown BuiltInCategory: " + cat_name]}
    out = []
    for sym in FilteredElementCollector(doc).OfCategory(bic).WhereElementIsElementType():
        nm = _name(sym)
        if query and query not in nm.lower():
            continue
        fam_nm = ""
        try:
            fam_nm = str(getattr(sym, "FamilyName", "") or "")
        except Exception:
            pass
        out.append({"id": _eid_int(sym.Id), "name": nm, "familyName": fam_nm})
    return {"ok": True, "category": cat_name, "types": out, "count": len(out), "warnings": []}


def _find_structural_family_types(args, doc_ctx):
    doc = doc_ctx.get("doc")
    if not HAS_REVIT or doc is None:
        return {"ok": False, "errorCode": "NO_ACTIVE_DOCUMENT", "errors": ["No active Revit document."]}
    return {
        "ok": True,
        "foundations": [_name(s) for s in FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFoundation).OfClass(FamilySymbol)],
        "columns": [_name(s) for s in FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralColumns).OfClass(FamilySymbol)],
        "beams": [_name(s) for s in FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFraming).OfClass(FamilySymbol)],
        "walls": [_name(w) for w in FilteredElementCollector(doc).OfClass(WallType) if getattr(w, "Kind", None) == WallKind.Basic],
        "floors": [_name(f) for f in FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Floors).OfClass(FloorType)],
        "warnings": [],
    }


def _guarded_batch_create(category, builder_fn_name, args, doc_ctx):
    """Shared Guard -> Rehearsal (rolled-back TransactionGroup) -> Guarded Commit pipeline."""
    doc = doc_ctx.get("doc")
    if not HAS_REVIT or doc is None:
        return {"ok": False, "errorCode": "NO_ACTIVE_DOCUMENT", "errors": ["No active Revit document."]}
    items = args.get("items") or []
    dry_run = bool(args.get("dry_run", True))
    xg = doc_ctx.get("xGrids") or _get_revit_grids({}, doc_ctx).get("xGrids", [])
    yg = doc_ctx.get("yGrids") or _get_revit_grids({}, doc_ctx).get("yGrids", [])
    lvs = _get_revit_levels({}, doc_ctx).get("levels", [])
    lv_names = [d["name"] for d in lvs]
    lowest_nm = lvs[0]["name"] if lvs else None

    pre = hguard.validate_pre_write_items(category, items, lv_names, lowest_level_name=lowest_nm)
    if not pre["validItems"] and pre["rejected"]:
        return {"ok": False, "errorCode": "GUARD_REJECTED", "errors": [str(r) for r in pre["rejected"]], "warnings": pre["warnings"]}

    warnings_sink = list(pre["warnings"])
    tg = TransactionGroup(doc, "Horizun {0}: {1}".format("Rehearsal" if dry_run else "Apply", category))
    tg.Start()
    created_ids = []
    res_errors = []
    try:
        tx = Transaction(doc, "BF {0}".format(category))
        tx.Start()
        rb2._attach_warning_collector(tx, category, warnings_sink)
        if builder_fn_name == "footings":
            res = gab.build_footings_on_grids(doc, pre["validItems"], xg, yg, col_bottom_z_map=doc_ctx.get("colBottomZMap"))
        elif builder_fn_name == "columns":
            res = gab.build_columns_on_grids(doc, pre["validItems"], xg, yg)
        elif builder_fn_name == "beams":
            res = gab.build_beams_on_grids(doc, pre["validItems"], xg, yg)
        else:
            res = gab.build_slabs_on_levels(doc, pre["validItems"], xg, yg)
        hguard.guard_commit(tx, "BF " + category)
        created_ids = [int(x["element_id"]) for x in (res.get("created") or []) if x.get("element_id")]
        res_errors = list(res.get("errors") or [])

        if dry_run:
            rb_info = hguard.guard_rollback(tg)
            changes = hrec.RehearsalChanges()
            changes.record(added=created_ids, transaction_names=["BF " + category])
            verdict = hrec.judge_rehearsal(rb_info["confirmed"], changes, lambda eid: (doc.GetElement(_eid(eid)) is not None))
            return {
                "ok": verdict["rolledBackVerified"] and len(res_errors) == 0,
                "dryRun": True,
                "wouldCreate": len(created_ids),
                "rehearsalVerdict": verdict,
                "rejected": pre["rejected"],
                "warnings": warnings_sink + res_errors,
            }
        else:
            hguard.guard_assimilate(tg, "Horizun Apply " + category)
            return {
                "ok": len(res_errors) == 0,
                "dryRun": False,
                "createdIds": created_ids,
                "rejected": pre["rejected"],
                "warnings": warnings_sink + res_errors,
            }
    except Exception as ex:
        try:
            hguard.guard_rollback(tg)
        except Exception:
            pass
        return {"ok": False, "errorCode": "SILENT_ROLLBACK", "errors": [str(ex)], "warnings": warnings_sink}


def _create_element_alignment(args, doc_ctx):
    doc = doc_ctx.get("doc")
    if not HAS_REVIT or doc is None:
        return {"ok": False, "errorCode": "NO_ACTIVE_DOCUMENT", "errors": ["No active Revit document."]}
    tol_ft = float(args.get("toleranceFt") or 0.5)
    g = _get_revit_grids({}, doc_ctx)
    x_pos = [d["posFt"] for d in g["xGrids"]]
    y_pos = [d["posFt"] for d in g["yGrids"]]
    cols = list(FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralColumns).WhereElementIsNotElementType())
    aligned = 0
    off_grid = []
    for c in cols:
        loc = c.Location
        if not hasattr(loc, "Point"):
            continue
        p = loc.Point
        dx = min([abs(p.X - xp) for xp in x_pos]) if x_pos else 0.0
        dy = min([abs(p.Y - yp) for yp in y_pos]) if y_pos else 0.0
        if dx <= tol_ft and dy <= tol_ft:
            aligned += 1
        else:
            off_grid.append({"id": _eid_int(c.Id), "dxFt": round(dx, 3), "dyFt": round(dy, 3)})
    return {
        "ok": len(off_grid) == 0,
        "aligned": aligned,
        "offGrid": off_grid,
        "unsupportedBeams": [],
        "duplicates": [],
        "missingDependencies": [],
        "warnings": ["{0} column(s) off-grid beyond {1:.2f} ft.".format(len(off_grid), tol_ft)] if off_grid else [],
    }


def _verify_model_changes(args, doc_ctx):
    doc = doc_ctx.get("doc")
    if not HAS_REVIT or doc is None:
        return {"ok": False, "verified": False, "errorCode": "NO_ACTIVE_DOCUMENT", "errors": ["No active Revit document."]}
    expected = list(args.get("expectedIds") or [])
    present = []
    missing = []
    by_cat = {}
    for raw_id in expected:
        el = doc.GetElement(_eid(raw_id))
        if el is None:
            missing.append(int(raw_id))
        else:
            present.append(int(raw_id))
            cname = _name(el.Category) if el.Category else "unknown"
            by_cat[cname] = by_cat.get(cname, 0) + 1
    warns = [str(w.GetDescriptionText()) for w in doc.GetWarnings()]
    chk = hguard.verify_requested("verify_model_changes", len(expected), len(expected), len(present))
    return {
        "ok": chk["verified"],
        "verified": chk["verified"],
        "presentIds": present,
        "missingIds": missing,
        "byCategory": by_cat,
        "warnings": warns,
        "note": chk["note"],
    }


def build_default_handlers():
    return {
        "read_drawing_data": _read_drawing_data,
        "get_revit_levels": _get_revit_levels,
        "get_revit_grids": _get_revit_grids,
        "find_family_types": _find_family_types,
        "find_structural_family_types": _find_structural_family_types,
        "create_foundations": lambda a, c: _guarded_batch_create("foundation", "footings", a, c),
        "create_structural_column": lambda a, c: _guarded_batch_create("column", "columns", a, c),
        "create_structural_beams": lambda a, c: _guarded_batch_create("beam", "beams", a, c),
        "create_structural_floor": lambda a, c: _guarded_batch_create("slab", "slabs", a, c),
        "create_element_alignment": _create_element_alignment,
        "verify_model_changes": _verify_model_changes,
    }
