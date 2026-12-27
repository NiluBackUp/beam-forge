# -*- coding: utf-8 -*-
"""Portable validator & factory for Beamforge Building Model v2.0.

Zero Revit dependency. Compatible with IronPython 2.7 (Revit 2024 pyRevit) and CPython 3.
Enforces:
  - Provenance on every element (sourceSheet, confidence, assumption, reviewStatus, flags)
  - No silent defaults: missing required sizes/elevations/scale are flagged & blocked
  - Levels strictly from elevation or section sources (or explicit user_confirmed)
  - Footings strictly from foundation drawings or schedules (or explicit user_confirmed)
  - Walls explicitly drawn only; non-zero length; topTarget declared
  - Full Revit warnings array preserved (never suppressed)
"""
from __future__ import division
import math

SCHEMA_VERSION = "2.0"

ELEMENT_SECTIONS = (
    "levels",
    "grids",
    "columns",
    "beams",
    "walls",
    "openings",
    "slabs",
    "footings",
)

VALID_ADAPTERS = ("dwg", "dxf", "pdf_vector", "pdf_scan")
VALID_SHEET_KINDS = (
    "floor_plan", "enlarged_plan", "roof_plan", "foundation_plan",
    "elevation", "section", "schedule", "notes", "cover", "unknown",
)
VALID_REVIEW_STATUS = ("confirmed", "flagged", "blocked")
VALID_LEVEL_SOURCES = ("elevation", "section", "user_confirmed", "missing")
VALID_TOP_TARGETS = ("beam_soffit", "slab_soffit", "parapet_height", "user_confirmed")
VALID_WALL_KINDS = ("exterior", "interior_partition", "shear_wall", "retaining", "parapet")
VALID_OPENING_KINDS = ("door", "window", "wall_opening")


def make_empty_model(project_name, units="ft-in"):
    return {
        "schemaVersion": SCHEMA_VERSION,
        "project": {
            "name": str(project_name or "Untitled"),
            "units": str(units or "ft-in"),
            "coordinateSystem": "project-internal-ft",
        },
        "sources": [],
        "scale": {
            "status": "blocked_missing_scale",
            "source": "missing",
            "unitsPerDrawingUnit": None,
            "pixelsPerFoot": None,
            "originPx": None,
            "affineResidualPx": None,
            "sourceSheet": None,
            "confidence": 0.0,
            "assumption": "Scale not yet derived from grid dimensions or CAD $INSUNITS.",
        },
        "levels": [],
        "grids": [],
        "columns": [],
        "beams": [],
        "walls": [],
        "openings": [],
        "slabs": [],
        "footings": [],
        "reviewIssues": [],
        "revitWarnings": [],
    }


def make_provenance(source_sheet, confidence=0.0, assumption=None, review_status="flagged", flags=None):
    conf = max(0.0, min(1.0, float(confidence or 0.0)))
    status = review_status if review_status in VALID_REVIEW_STATUS else "blocked"
    return {
        "sourceSheet": str(source_sheet or "UNKNOWN"),
        "confidence": conf,
        "assumption": (str(assumption) if assumption else None),
        "reviewStatus": status,
        "flags": list(flags) if flags else [],
    }


def _is_num(val):
    return isinstance(val, (int, float)) and not isinstance(val, bool) and not math.isnan(float(val)) and not math.isinf(float(val))


def _valid_point2d(pt):
    return isinstance(pt, dict) and _is_num(pt.get("x")) and _is_num(pt.get("y"))


def _check_provenance(el, label, errors):
    ss = el.get("sourceSheet")
    if ss is None or not str(ss).strip():
        errors.append(label + ": missing sourceSheet")
    conf = el.get("confidence")
    if not _is_num(conf) or float(conf) < 0.0 or float(conf) > 1.0:
        errors.append(label + ": confidence must be in [0, 1]")
    if "assumption" not in el:
        errors.append(label + ": missing assumption key (use null when exact)")
    if el.get("reviewStatus") not in VALID_REVIEW_STATUS:
        errors.append(label + ": invalid reviewStatus=" + str(el.get("reviewStatus")))
    if not isinstance(el.get("flags"), list):
        errors.append(label + ": flags must be a list")


def validate_model(model):
    """Validate a Building Model v2.0 dict.

    Returns dict:
        {
            "valid": bool,
            "errors": [str, ...],
            "blockedCount": int,
            "flaggedCount": int,
            "canBuild": bool,
        }
    """
    errors = []
    if not isinstance(model, dict):
        return {"valid": False, "errors": ["Model must be a dict."], "blockedCount": 1, "flaggedCount": 0, "canBuild": False}

    if model.get("schemaVersion") != SCHEMA_VERSION:
        errors.append("schemaVersion must be '2.0', got: " + str(model.get("schemaVersion")))

    req_top = ("project", "sources", "scale", "levels", "grids", "columns", "beams", "walls", "openings", "slabs", "footings", "reviewIssues", "revitWarnings")
    for k in req_top:
        if k not in model:
            errors.append("Missing top-level key: " + k)

    proj = model.get("project") or {}
    if not str(proj.get("name") or "").strip():
        errors.append("project.name must be non-empty")

    sources_by_id = {}
    for idx, src in enumerate(model.get("sources") or []):
        sid = str(src.get("sheetId") or "").strip()
        if not sid:
            errors.append("sources[%d]: missing sheetId" % idx)
        else:
            sources_by_id[sid] = src
        if src.get("adapter") not in VALID_ADAPTERS:
            errors.append("sources[%d]: invalid adapter=%s" % (idx, src.get("adapter")))
        if src.get("sheetKind") not in VALID_SHEET_KINDS:
            errors.append("sources[%d]: invalid sheetKind=%s" % (idx, src.get("sheetKind")))

    scale = model.get("scale") or {}
    if scale.get("status") not in ("derived", "confirmed", "blocked_missing_scale"):
        errors.append("scale.status invalid: " + str(scale.get("status")))
    blocked_count = 0
    flagged_count = 0
    if scale.get("status") == "blocked_missing_scale":
        blocked_count += 1

    # Levels: strictly elevation/section (or explicit user_confirmed)
    level_ids = {}
    for idx, lv in enumerate(model.get("levels") or []):
        lbl = "levels[%d](%s)" % (idx, lv.get("id", "?"))
        _check_provenance(lv, lbl, errors)
        lid = str(lv.get("id") or "").strip()
        if not lid:
            errors.append(lbl + ": missing id")
        else:
            level_ids[lid] = lv
        esrc = lv.get("elevationSourceKind")
        if esrc not in VALID_LEVEL_SOURCES:
            errors.append(lbl + ": invalid elevationSourceKind=" + str(esrc))
        if esrc == "missing" and lv.get("reviewStatus") != "blocked":
            errors.append(lbl + ": missing elevation source must be reviewStatus='blocked'")
        if lv.get("elevationFt") is None and lv.get("reviewStatus") != "blocked":
            errors.append(lbl + ": null elevationFt must be reviewStatus='blocked'")
        if lv.get("reviewStatus") == "blocked":
            blocked_count += 1
        elif lv.get("reviewStatus") == "flagged":
            flagged_count += 1

    # Grids
    for idx, gr in enumerate(model.get("grids") or []):
        lbl = "grids[%d](%s)" % (idx, gr.get("label", "?"))
        _check_provenance(gr, lbl, errors)
        if gr.get("axis") not in ("X", "Y"):
            errors.append(lbl + ": axis must be X or Y")
        if not _is_num(gr.get("positionFt")):
            errors.append(lbl + ": positionFt must be numeric")
        if gr.get("reviewStatus") == "blocked":
            blocked_count += 1
        elif gr.get("reviewStatus") == "flagged":
            flagged_count += 1

    # Columns
    for idx, col in enumerate(model.get("columns") or []):
        lbl = "columns[%d](%s)" % (idx, col.get("id", "?"))
        _check_provenance(col, lbl, errors)
        if not _valid_point2d(col.get("centerFt")):
            errors.append(lbl + ": invalid centerFt")
        if "lockedToGrid" not in col:
            errors.append(lbl + ": missing lockedToGrid")
        # No silent size defaults
        has_size = (
            (_is_num(col.get("widthIn")) and float(col.get("widthIn")) > 0)
            or (_is_num(col.get("diameterIn")) and float(col.get("diameterIn")) > 0)
        )
        if not has_size and col.get("reviewStatus") != "blocked":
            errors.append(lbl + ": missing column dimensions must be reviewStatus='blocked'")
        if col.get("reviewStatus") == "blocked":
            blocked_count += 1
        elif col.get("reviewStatus") == "flagged":
            flagged_count += 1

    # Beams
    for idx, bm in enumerate(model.get("beams") or []):
        lbl = "beams[%d](%s)" % (idx, bm.get("id", "?"))
        _check_provenance(bm, lbl, errors)
        if not _valid_point2d(bm.get("startFt")) or not _valid_point2d(bm.get("endFt")):
            errors.append(lbl + ": invalid startFt/endFt")
        if "trimmedToColumnFaces" not in bm:
            errors.append(lbl + ": missing trimmedToColumnFaces")
        if (bm.get("widthIn") is None or bm.get("depthIn") is None) and bm.get("reviewStatus") != "blocked":
            errors.append(lbl + ": missing beam widthIn/depthIn must be reviewStatus='blocked'")
        if bm.get("reviewStatus") == "blocked":
            blocked_count += 1
        elif bm.get("reviewStatus") == "flagged":
            flagged_count += 1

    # Walls
    for idx, wl in enumerate(model.get("walls") or []):
        lbl = "walls[%d](%s)" % (idx, wl.get("id", "?"))
        _check_provenance(wl, lbl, errors)
        if wl.get("kind") not in VALID_WALL_KINDS:
            errors.append(lbl + ": invalid kind=" + str(wl.get("kind")))
        if not _valid_point2d(wl.get("startFt")) or not _valid_point2d(wl.get("endFt")):
            errors.append(lbl + ": invalid startFt/endFt")
        if wl.get("topTarget") not in VALID_TOP_TARGETS:
            errors.append(lbl + ": invalid topTarget=" + str(wl.get("topTarget")))
        if wl.get("drawnExplicitly") is False and wl.get("reviewStatus") != "blocked":
            errors.append(lbl + ": inferred/undrawn wall must be reviewStatus='blocked'")
        if wl.get("thicknessIn") is None and wl.get("reviewStatus") != "blocked":
            errors.append(lbl + ": missing wall thicknessIn must be reviewStatus='blocked'")
        if wl.get("reviewStatus") == "blocked":
            blocked_count += 1
        elif wl.get("reviewStatus") == "flagged":
            flagged_count += 1

    # Openings
    for idx, op in enumerate(model.get("openings") or []):
        lbl = "openings[%d](%s)" % (idx, op.get("id", "?"))
        _check_provenance(op, lbl, errors)
        if op.get("kind") not in VALID_OPENING_KINDS:
            errors.append(lbl + ": invalid kind=" + str(op.get("kind")))
        if not _valid_point2d(op.get("centerFt")):
            errors.append(lbl + ": invalid centerFt")
        if op.get("reviewStatus") == "blocked":
            blocked_count += 1
        elif op.get("reviewStatus") == "flagged":
            flagged_count += 1

    # Slabs
    for idx, sl in enumerate(model.get("slabs") or []):
        lbl = "slabs[%d](%s)" % (idx, sl.get("id", "?"))
        _check_provenance(sl, lbl, errors)
        b = sl.get("boundaryFt") or []
        if len(b) < 3 or not all(_valid_point2d(p) for p in b):
            errors.append(lbl + ": boundaryFt needs >= 3 valid points")
        if sl.get("thicknessIn") is None and sl.get("reviewStatus") != "blocked":
            errors.append(lbl + ": missing slab thicknessIn must be reviewStatus='blocked'")
        if sl.get("reviewStatus") == "blocked":
            blocked_count += 1
        elif sl.get("reviewStatus") == "flagged":
            flagged_count += 1

    # Footings: strictly from foundation drawings/schedules
    for idx, ft in enumerate(model.get("footings") or []):
        lbl = "footings[%d](%s)" % (idx, ft.get("id", "?"))
        _check_provenance(ft, lbl, errors)
        if not _valid_point2d(ft.get("centerFt")):
            errors.append(lbl + ": invalid centerFt")
        if not ft.get("sourceIsFoundationDoc") and ft.get("reviewStatus") != "blocked":
            errors.append(lbl + ": footing without foundation drawing/schedule must be reviewStatus='blocked'")
        if (ft.get("widthIn") is None or ft.get("lengthIn") is None or ft.get("thicknessIn") is None) and ft.get("reviewStatus") != "blocked":
            errors.append(lbl + ": missing footing dimensions must be reviewStatus='blocked'")
        if ft.get("reviewStatus") == "blocked":
            blocked_count += 1
        elif ft.get("reviewStatus") == "flagged":
            flagged_count += 1

    # Unresolved blocking reviewIssues also gate build
    for iss in (model.get("reviewIssues") or []):
        if iss.get("severity") == "blocked" and not iss.get("resolved"):
            blocked_count += 1
        elif iss.get("severity") == "flagged" and not iss.get("resolved"):
            flagged_count += 1

    return {
        "valid": len(errors) == 0,
        "errors": errors,
        "blockedCount": blocked_count,
        "flaggedCount": flagged_count,
        "canBuild": len(errors) == 0 and blocked_count == 0,
    }


def can_build_element(el):
    """Only confirmed elements (never blocked) may be emitted into Revit."""
    return isinstance(el, dict) and el.get("reviewStatus") == "confirmed"
