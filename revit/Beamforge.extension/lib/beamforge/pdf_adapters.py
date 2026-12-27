# -*- coding: utf-8 -*-
"""PDF Vector & PDF Scan Adapters producing Beamforge Building Model v2.0.

Architecture rule: AI & PDF adapters ONLY read/classify drawings into the canonical
Building Model v2.0 JSON contract. They NEVER call the Revit API directly.

Two explicit adapter paths:
  1. pdf_vector_to_building_model(...) — consumes vector text spans & paths directly
     (grid bubbles, bay dimensions, column marks, elevation callouts) with high confidence.
  2. pdf_scan_to_building_model(...)   — consumes raster OCR / Vision classification dicts
     with lower confidence and explicit assumptions requiring review when uncalibrated.

IronPython 2.7 + CPython 3 compatible. Zero Revit dependency.
"""
from __future__ import division
import re

from beamforge import building_model_schema as bms
from beamforge import rule_engine as re_v2

_RE_ELEV_NUM = re.compile(r"([+-]?\d+(?:\.\d+)?)\s*(m|mm|ft)?", re.IGNORECASE)
_RE_RECT_MM = re.compile(r"(\d{3,4})\s*[xX]\s*(\d{3,4})")


def _init_pdf_source_model(project_name, units, sheet_id, file_name, adapter_name, sheet_kind, page_number=1):
    model = bms.make_empty_model(project_name, units=units)
    model["sources"].append({
        "sheetId": str(sheet_id),
        "fileName": str(file_name),
        "adapter": str(adapter_name),
        "sheetKind": str(sheet_kind),
        "pageNumber": int(page_number or 1),
        "titleText": str(file_name),
        "parentSheetId": None,
        "levelHint": None,
    })
    return model


def _ingest_levels(model, raw_levels, sheet_id, sheet_kind, confidence, adapter_note):
    for idx, lv in enumerate(raw_levels or []):
        elev = lv.get("elevationFt")
        is_valid_src = sheet_kind in ("elevation", "section")
        has_elev = elev is not None
        status = "confirmed" if (is_valid_src and has_elev and confidence >= 0.9) else ("flagged" if (is_valid_src and has_elev) else "blocked")
        assumption = None if status == "confirmed" else (
            "%s: level '%s' from sheetKind='%s' elev=%s." % (adapter_note, lv.get("name"), sheet_kind, str(elev))
        )
        model["levels"].append(dict(
            id=str(lv.get("id") or ("LV-%d" % (idx + 1))),
            name=str(lv.get("name") or ("Level %d" % (idx + 1))),
            elevationFt=float(elev) if has_elev else None,
            elevationSourceKind=sheet_kind if is_valid_src else "missing",
            isRoof=bool(lv.get("isRoof")),
            isBasement=bool(lv.get("isBasement")),
            **bms.make_provenance(sheet_id, confidence, assumption, status, [] if status != "blocked" else ["invalid_level_source"])
        ))


def _ingest_grids(model, raw_grids, sheet_id, confidence):
    for idx, g in enumerate(raw_grids or []):
        pos = g.get("positionFt")
        if pos is None:
            continue
        model["grids"].append(dict(
            id=str(g.get("id") or ("GR-%d" % (idx + 1))),
            label=str(g.get("label") or ("G%d" % (idx + 1))),
            axis="X" if str(g.get("axis") or "X").upper() == "X" else "Y",
            positionFt=float(pos),
            isDerivedFromDimension=bool(g.get("isDerivedFromDimension", True)),
            **bms.make_provenance(sheet_id, confidence, None if confidence >= 0.9 else "Raster OCR grid line — verify spacing.", "confirmed" if confidence >= 0.9 else "flagged", [])
        ))


def pdf_vector_to_building_model(
    vector_payload,
    sheet_id,
    file_name,
    sheet_kind="floor_plan",
    project_name="PDF Vector Project",
    units="mm",
    page_number=1,
):
    """Build a canonical v2.0 model from extracted PDF vector text/paths (no Revit API)."""
    model = _init_pdf_source_model(project_name, units, sheet_id, file_name, "pdf_vector", sheet_kind, page_number)

    grid_px = vector_payload.get("gridPxCoords") or []
    real_ft = vector_payload.get("gridRealFt") or []
    if grid_px and real_ft:
        model["scale"] = re_v2.derive_scale_from_grids(grid_px, real_ft, max_residual_px=1.0, source_sheet=sheet_id)
        if model["scale"]["status"] == "derived":
            model["scale"]["confidence"] = 0.98

    _ingest_levels(model, vector_payload.get("levels"), sheet_id, sheet_kind, 0.96, "PDF vector")
    _ingest_grids(model, vector_payload.get("grids"), sheet_id, 0.96)

    for idx, col in enumerate(vector_payload.get("columns") or []):
        w_in = col.get("widthIn")
        d_in = col.get("depthIn")
        has_sz = w_in is not None and d_in is not None
        model["columns"].append(dict(
            id=str(col.get("id") or ("C-%d" % (idx + 1))),
            mark=str(col.get("mark") or "C1"),
            levelId=str(col.get("levelId") or "L0"),
            topLevelId=col.get("topLevelId"),
            centerFt=col.get("centerFt") or {"x": 0.0, "y": 0.0},
            gridLabel=col.get("gridLabel"),
            lockedToGrid=False,
            shape=col.get("shape") or "rectangular",
            widthIn=float(w_in) if w_in is not None else None,
            depthIn=float(d_in) if d_in is not None else None,
            diameterIn=None,
            rotationDeg=float(col.get("rotationDeg") or 0.0),
            typeNameVerbatim=col.get("typeNameVerbatim"),
            sizeSource=str(col.get("sizeSource") or ("label" if has_sz else "missing")),
            **bms.make_provenance(
                sheet_id, 0.95 if has_sz else 0.7,
                None if has_sz else "Column size missing from PDF vector labels.",
                "confirmed" if has_sz else "blocked",
                [] if has_sz else ["missing_size"],
            )
        ))

    return model


def pdf_scan_to_building_model(
    vision_payload,
    sheet_id,
    file_name,
    sheet_kind="floor_plan",
    project_name="PDF Scan Project",
    units="ft-in",
    page_number=1,
):
    """Build a canonical v2.0 model from raster PDF Vision/OCR output (read/classify only).

    Lower default confidence forces user review before build.
    """
    model = _init_pdf_source_model(project_name, units, sheet_id, file_name, "pdf_scan", sheet_kind, page_number)

    ppf = vision_payload.get("pixelsPerFoot")
    if ppf is not None and float(ppf) > 0:
        model["scale"] = {
            "status": "derived",
            "source": "dimension_text",
            "unitsPerDrawingUnit": 1.0 / float(ppf),
            "pixelsPerFoot": float(ppf),
            "originPx": vision_payload.get("originPx"),
            "affineResidualPx": None,
            "sourceSheet": str(sheet_id),
            "confidence": 0.75,
            "assumption": "Scale estimated from scanned PDF OCR — confirm in Review UI.",
        }

    _ingest_levels(model, vision_payload.get("levels"), sheet_id, sheet_kind, 0.75, "PDF scan Vision")
    _ingest_grids(model, vision_payload.get("grids"), sheet_id, 0.75)

    for idx, wl in enumerate(vision_payload.get("walls") or []):
        thk = wl.get("thicknessIn")
        is_ext = str(wl.get("kind") or "exterior") == "exterior"
        model["walls"].append(dict(
            id=str(wl.get("id") or ("W-%d" % (idx + 1))),
            mark="W1" if is_ext else "W2",
            kind="exterior" if is_ext else "interior_partition",
            levelId=str(wl.get("levelId") or "L0"),
            topLevelId=wl.get("topLevelId"),
            startFt=wl.get("startFt") or {"x": 0.0, "y": 0.0},
            endFt=wl.get("endFt") or {"x": 0.0, "y": 0.0},
            thicknessIn=float(thk) if thk is not None else None,
            locationLine="CoreExterior" if is_ext else "CoreInterior",
            topTarget="beam_soffit" if is_ext else "slab_soffit",
            topOffsetFt=None,
            drawnExplicitly=bool(wl.get("drawnExplicitly", True)),
            trimmedToColumnFaces=False,
            typeNameVerbatim=wl.get("typeNameVerbatim"),
            **bms.make_provenance(
                sheet_id, 0.70,
                "Raster Vision wall — confirm thickness & alignment before build." if thk is None else "Raster Vision wall — verify alignment.",
                "blocked" if thk is None else "flagged",
                ["missing_thickness"] if thk is None else ["vision_extracted"],
            )
        ))

    return model
