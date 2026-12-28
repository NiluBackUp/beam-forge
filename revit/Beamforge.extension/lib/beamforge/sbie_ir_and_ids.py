# -*- coding: utf-8 -*-
"""SBIE Layers 5 & 7: Strict IR Schema Validator, buildingSMART IDS Rules & 5-State Model.

Pure Python, IronPython 2.7 & CPython 3 safe (zero Rust/pydantic-core dependencies so it runs
inside Revit 2024 directly!). Mirrors Pydantic strict contract checks + buildingSMART IDS
structural exchange requirements + XML export compatible with IfcTester.

5-State Element Status Model (SBIE Section 14):
  - modeled               (A: verified geometry + constraints + source ref)
  - modeled_unverified    (B: created, awaiting post-commit read-back verification)
  - awaiting_confirmation (C: ambiguous / unresolved assumption / missing non-default spec)
  - failed                (D: failed mandatory IDS/geometry validation)
  - not_in_source         (E: explicitly omitted because absent in source drawings)

No f-strings, no nonlocal.
"""
from xml.sax.saxutils import escape as _xml_esc

SCHEMA_VERSION = "sbie-ir-1.0"

VALID_STATUSES = (
    "modeled",
    "modeled_unverified",
    "awaiting_confirmation",
    "failed",
    "not_in_source",
)

# Machine-readable IDS-style structural requirements per category
IDS_REQUIREMENTS = {
    "column": {
        "ifc_entity": "IFCCOLUMN",
        "revit_category": "OST_StructuralColumns",
        "required": ("id", "category", "width_mm", "depth_mm", "base_level", "top_level", "position", "source_ref"),
        "positive_nums": ("width_mm", "depth_mm"),
    },
    "beam": {
        "ifc_entity": "IFCBEAM",
        "revit_category": "OST_StructuralFraming",
        "required": ("id", "category", "width_mm", "depth_mm", "start_pt", "end_pt", "level", "source_ref"),
        "positive_nums": ("width_mm", "depth_mm"),
    },
    "foundation": {
        "ifc_entity": "IFCFOOTING",
        "revit_category": "OST_StructuralFoundation",
        "required": ("id", "category", "width_mm", "length_mm", "depth_mm", "level", "position", "source_ref"),
        "positive_nums": ("width_mm", "length_mm", "depth_mm"),
    },
    "slab": {
        "ifc_entity": "IFCSLAB",
        "revit_category": "OST_Floors",
        "required": ("id", "category", "thickness_mm", "level", "boundary_pts", "source_ref"),
        "positive_nums": ("thickness_mm",),
    },
    "wall": {
        "ifc_entity": "IFCWALL",
        "revit_category": "OST_Walls",
        "required": ("id", "category", "thickness_mm", "base_level", "top_level", "start_pt", "end_pt", "source_ref"),
        "positive_nums": ("thickness_mm",),
    },
}


def compute_scale_tolerances(drawing_scale_denom=100.0, is_scanned=False):
    """Configurable drawing-scale-relative geometric tolerances in mm (never one fixed number!).

    Example:
      - Vector CAD / 1:50  -> pos_tol = 15 mm, dim_tol = 10 mm
      - Vector PDF / 1:100 -> pos_tol = 30 mm, dim_tol = 15 mm
      - Scanned PDF / 1:100 -> pos_tol = 60 mm, dim_tol = 30 mm
    """
    sc = max(10.0, float(drawing_scale_denom or 100.0))
    mult = 2.0 if is_scanned else 1.0
    return {
        "scale_denom": sc,
        "is_scanned": bool(is_scanned),
        "position_tol_mm": round(0.30 * sc * mult, 1),
        "dimension_tol_mm": round(0.15 * sc * mult, 1),
        "elevation_tol_mm": round(0.10 * sc * mult, 1),
    }


def _is_missing(val):
    if val is None:
        return True
    if isinstance(val, str) and not val.strip():
        return True
    if isinstance(val, (list, tuple, dict)) and len(val) == 0:
        return True
    return False


def validate_ir_element(el):
    """Validate a single SBIE Intermediate Representation element against IDS rules.

    Returns dict: {"id": str, "category": str, "ok": bool, "status": str, "errors": list, "warnings": list}.
    """
    eid = str((el or {}).get("id") or "<missing-id>")
    cat = str((el or {}).get("category") or "").strip().lower()
    errors = []
    warnings = []

    if cat not in IDS_REQUIREMENTS:
        return {
            "id": eid, "category": cat, "ok": False, "status": "failed",
            "errors": ["Unknown SBIE category: '{0}'.".format(cat)], "warnings": [],
        }

    spec = IDS_REQUIREMENTS[cat]
    for rk in spec["required"]:
        if _is_missing(el.get(rk)):
            errors.append("Missing required IDS field '{0}'.".format(rk))

    for pk in spec["positive_nums"]:
        raw = el.get(pk)
        if raw is not None:
            try:
                if float(raw) <= 0.0:
                    errors.append("IDS field '{0}' must be > 0 (got {1}).".format(pk, raw))
            except Exception:
                errors.append("IDS field '{0}' is not numeric (got {1}).".format(pk, raw))

    # Category-specific geometry checks (IDS handles metadata; SBIE checks geometry!)
    if cat == "slab":
        bp = el.get("boundary_pts") or []
        if isinstance(bp, (list, tuple)) and len(bp) < 3:
            errors.append("Slab boundary_pts must contain >= 3 ordered vertices (got {0}).".format(len(bp)))
    elif cat in ("beam", "wall"):
        p0 = el.get("start_pt")
        p1 = el.get("end_pt")
        if isinstance(p0, (list, tuple)) and isinstance(p1, (list, tuple)) and len(p0) >= 2 and len(p1) >= 2:
            if abs(float(p1[0]) - float(p0[0])) < 1e-3 and abs(float(p1[1]) - float(p0[1])) < 1e-3:
                errors.append("Zero-length {0}: start_pt equals end_pt.".format(cat))

    # Provenance / unresolved assumptions -> never silently claim verified!
    assumptions = el.get("assumptions") or []
    conf = el.get("confidence")
    if assumptions:
        warnings.append("Contains {0} unresolved assumption(s).".format(len(assumptions)))
    if conf is not None:
        try:
            if float(conf) < 0.70:
                warnings.append("Low extraction confidence ({0:.2f} < 0.70) — review required.".format(float(conf)))
        except Exception:
            pass

    req_status = str(el.get("status") or "").strip().lower()
    if req_status == "not_in_source":
        status = "not_in_source"
    elif errors:
        status = "failed"
    elif req_status == "awaiting_confirmation" or assumptions or (conf is not None and float(conf) < 0.70):
        status = "awaiting_confirmation"
    elif req_status in ("modeled", "modeled_unverified"):
        status = req_status
    else:
        status = "modeled_unverified"

    return {
        "id": eid,
        "category": cat,
        "ok": (len(errors) == 0),
        "status": status,
        "errors": errors,
        "warnings": warnings,
    }


def validate_ir_model(elements, schema_version=SCHEMA_VERSION):
    """Validate an entire SBIE IR element list and aggregate 5-state status counts."""
    counts = dict((s, 0) for s in VALID_STATUSES)
    results = []
    failed = 0
    for el in (elements or []):
        res = validate_ir_element(el)
        results.append(res)
        counts[res["status"]] = counts.get(res["status"], 0) + 1
        if not res["ok"]:
            failed += 1
    return {
        "schema_version": schema_version,
        "ok": (failed == 0),
        "total": len(results),
        "failed_count": failed,
        "status_counts": counts,
        "results": results,
    }


def export_structural_ids_xml(project_name="SBIE Structural Project"):
    """Export machine-readable buildingSMART IDS 1.0 XML compatible with IfcTester."""
    lines = [
        '<?xml version="1.0" encoding="utf-8"?>',
        '<ids:ids xmlns:ids="http://standards.buildingsmart.org/IDS" '
        'xmlns:xs="http://www.w3.org/2001/XMLSchema" '
        'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">',
        '  <ids:info>',
        '    <ids:title>{0} — Structural IDS Requirements</ids:title>'.format(_xml_esc(str(project_name))),
        '    <ids:version>1.0</ids:version>',
        '  </ids:info>',
        '  <ids:specifications>',
    ]
    for cat in ("column", "beam", "foundation", "slab", "wall"):
        spec = IDS_REQUIREMENTS[cat]
        lines.append('    <ids:specification name="SBIE {0}" ifcVersion="IFC4">'.format(_xml_esc(cat.title())))
        lines.append('      <ids:applicability minOccurs="0">')
        lines.append('        <ids:entity><ids:name><ids:simpleValue>{0}</ids:simpleValue></ids:name></ids:entity>'.format(spec["ifc_entity"]))
        lines.append('      </ids:applicability>')
        lines.append('      <ids:requirements>')
        for rk in spec["required"]:
            lines.append(
                '        <ids:property dataType="IFCLABEL" cardinality="required">'
                '<ids:propertySet><ids:simpleValue>Pset_SBIE_Traceability</ids:simpleValue></ids:propertySet>'
                '<ids:baseName><ids:simpleValue>{0}</ids:simpleValue></ids:baseName>'
                '</ids:property>'.format(_xml_esc(rk))
            )
        lines.append('      </ids:requirements>')
        lines.append('    </ids:specification>')
    lines.append('  </ids:specifications>')
    lines.append('</ids:ids>')
    return "\n".join(lines)
