# -*- coding: utf-8 -*-
"""Structured Tool Contract for Beamforge's internal Horizun-style Revit Dispatcher.

Inspired by HorizunGroup/horizun-revit-mcp docs/TOOLS.md (Apache-2.0, Copyright 2026 Horizun Group).
NO external MCP client required. NO arbitrary AI-generated Python execution allowed.
Every Revit operation is declared with:
  - name, description, category ('read' | 'write' | 'verify')
  - mutates_model, requires_rehearsal, dry_run_default
  - typed input_schema + deterministic validation rules
  - expected_output + structured error codes

Zero Revit API dependency. IronPython 2.7 & CPython 3 safe.
"""
from __future__ import division
import math

TOOL_SPECS = {
    "read_drawing_data": {
        "name": "read_drawing_data",
        "description": "Extract structured drawing pages, OCR/vector text, CAD layers, grids, levels, and source sheet provenance from PDF/DWG/DXF inputs.",
        "category": "read",
        "mutates_model": False,
        "requires_rehearsal": False,
        "required_params": ("sources",),
        "param_types": {
            "sources": "list",
            "includeCadJson": "bool",
        },
        "expected_output": "dict{sources, measuredFacts, aiInterpretedFacts, ambiguousItems, warnings}",
        "error_codes": ("SOURCE_MISSING", "UNSUPPORTED_FORMAT", "UNITLESS_DRAWING"),
    },
    "get_revit_levels": {
        "name": "get_revit_levels",
        "description": "Read all native Revit Levels sorted by elevation with ElementId, UniqueId, elevationFt, and elevationM.",
        "category": "read",
        "mutates_model": False,
        "requires_rehearsal": False,
        "required_params": (),
        "param_types": {},
        "expected_output": "dict{levels:[{id,uniqueId,name,elevationFt,elevationM}], count}",
        "error_codes": ("NO_ACTIVE_DOCUMENT",),
    },
    "get_revit_grids": {
        "name": "get_revit_grids",
        "description": "Read all native Revit Grids classified by axis (X/Y) with exact coordinates in feet and meters.",
        "category": "read",
        "mutates_model": False,
        "requires_rehearsal": False,
        "required_params": (),
        "param_types": {},
        "expected_output": "dict{xGrids, yGrids, count}",
        "error_codes": ("NO_ACTIVE_DOCUMENT",),
    },
    "find_family_types": {
        "name": "find_family_types",
        "description": "Search loaded Revit FamilySymbols/ElementTypes filtered by BuiltInCategory name and optional query string.",
        "category": "read",
        "mutates_model": False,
        "requires_rehearsal": False,
        "required_params": ("category",),
        "param_types": {
            "category": "str",
            "query": "str",
        },
        "expected_output": "dict{category, types:[{id,name,familyName}], count}",
        "error_codes": ("NO_ACTIVE_DOCUMENT", "INVALID_CATEGORY"),
    },
    "find_structural_family_types": {
        "name": "find_structural_family_types",
        "description": "Return all loaded structural family/element types grouped by Foundations, Columns, Beams, Walls, and Floors (OST_Floors only).",
        "category": "read",
        "mutates_model": False,
        "requires_rehearsal": False,
        "required_params": (),
        "param_types": {},
        "expected_output": "dict{foundations, columns, beams, walls, floors}",
        "error_codes": ("NO_ACTIVE_DOCUMENT",),
    },
    "create_foundations": {
        "name": "create_foundations",
        "description": "Create isolated/rectangular structural foundations (F1) strictly on the lowest building level with Guard + Rehearsal + read-back verification.",
        "category": "write",
        "mutates_model": True,
        "requires_rehearsal": True,
        "required_params": ("items",),
        "param_types": {
            "items": "list",
            "dry_run": "bool",
            "confirmation_token": "str",
            "source_sheet": "str",
        },
        "expected_output": "dict{createdIds, skippedDuplicates, verification, warnings}",
        "error_codes": ("INVALID_LEVEL", "MISSING_FAMILY_TYPE", "INVALID_COORDS", "UPPER_FLOOR_FOOTING_BLOCKED", "TOKEN_REQUIRED", "SILENT_ROLLBACK"),
    },
    "create_structural_column": {
        "name": "create_structural_column",
        "description": "Create structural columns (C1) anchored to grids with verified base/top levels and unbroken gravity load-path checks.",
        "category": "write",
        "mutates_model": True,
        "requires_rehearsal": True,
        "required_params": ("items",),
        "param_types": {
            "items": "list",
            "dry_run": "bool",
            "confirmation_token": "str",
            "source_sheet": "str",
        },
        "expected_output": "dict{createdIds, skippedDuplicates, verification, warnings}",
        "error_codes": ("INVALID_LEVEL", "MISSING_FAMILY_TYPE", "INVALID_COORDS", "LOAD_PATH_GAP", "TOKEN_REQUIRED", "SILENT_ROLLBACK"),
    },
    "create_structural_beams": {
        "name": "create_structural_beams",
        "description": "Create structural framing beams (B1) trimmed to supporting column faces with soffit offsets beneath slab.",
        "category": "write",
        "mutates_model": True,
        "requires_rehearsal": True,
        "required_params": ("items",),
        "param_types": {
            "items": "list",
            "dry_run": "bool",
            "confirmation_token": "str",
            "source_sheet": "str",
        },
        "expected_output": "dict{createdIds, skippedDuplicates, verification, warnings}",
        "error_codes": ("INVALID_LEVEL", "MISSING_FAMILY_TYPE", "ZERO_LENGTH", "MISSING_UPSTREAM_COLUMNS", "TOKEN_REQUIRED", "SILENT_ROLLBACK"),
    },
    "create_structural_floor": {
        "name": "create_structural_floor",
        "description": "Create structural floor slabs (S1) strictly using OST_Floors types with validated closed outer CurveLoop and optional inner void loops.",
        "category": "write",
        "mutates_model": True,
        "requires_rehearsal": True,
        "required_params": ("items",),
        "param_types": {
            "items": "list",
            "dry_run": "bool",
            "confirmation_token": "str",
            "source_sheet": "str",
        },
        "expected_output": "dict{createdIds, skippedDuplicates, verification, warnings}",
        "error_codes": ("INVALID_LEVEL", "MISSING_FLOOR_TYPE", "UNCLOSED_BOUNDARY", "MISSING_UPSTREAM_FRAMING", "TOKEN_REQUIRED", "SILENT_ROLLBACK"),
    },
    "create_element_alignment": {
        "name": "create_element_alignment",
        "description": "Validate geometric grid alignment, base/top constraints, beam-to-column support, slab boundary closure, duplicates, and dependency integrity.",
        "category": "verify",
        "mutates_model": False,
        "requires_rehearsal": False,
        "required_params": (),
        "param_types": {
            "toleranceFt": "float",
            "levelName": "str",
        },
        "expected_output": "dict{aligned, offGrid, unsupportedBeams, duplicates, missingDependencies, ok}",
        "error_codes": ("NO_ACTIVE_DOCUMENT",),
    },
    "verify_model_changes": {
        "name": "verify_model_changes",
        "description": "Mandatory post-commit read-back re-reading created/expected ElementIds, categories, levels, positions, counts, and verbatim Revit warnings.",
        "category": "verify",
        "mutates_model": False,
        "requires_rehearsal": False,
        "required_params": ("expectedIds",),
        "param_types": {
            "expectedIds": "list",
            "expectedByCategory": "dict",
        },
        "expected_output": "dict{verified, presentIds, missingIds, byCategory, warnings, note}",
        "error_codes": ("NO_ACTIVE_DOCUMENT", "READBACK_MISMATCH"),
    },
}


def list_tools(category=None):
    out = []
    for nm in sorted(TOOL_SPECS.keys()):
        sp = TOOL_SPECS[nm]
        if category and sp["category"] != category:
            continue
        out.append(sp)
    return out


def get_tool_spec(tool_name):
    return TOOL_SPECS.get(str(tool_name or "").strip())


def _is_finite_num(v):
    if isinstance(v, bool) or not isinstance(v, (int, float)):
        return False
    return not (math.isnan(float(v)) or math.isinf(float(v)))


def validate_tool_call(tool_name, args):
    """Validate tool name and typed input parameters strictly BEFORE touching Revit API.

    Returns dict: {"ok": bool, "errors": [str, ...], "spec": dict|None}
    """
    spec = get_tool_spec(tool_name)
    if spec is None:
        return {"ok": False, "errors": ["Unknown or disallowed tool: '{0}'. Arbitrary code execution is disabled.".format(tool_name)], "spec": None}

    if args is None:
        args = {}
    if not isinstance(args, dict):
        return {"ok": False, "errors": ["Tool arguments must be a JSON object/dict."], "spec": spec}

    errors = []
    for req in spec["required_params"]:
        if req not in args or args[req] is None:
            errors.append("Missing required parameter '{0}' for tool '{1}'.".format(req, tool_name))

    ptypes = spec["param_types"]
    for k, expected in ptypes.items():
        if k not in args or args[k] is None:
            continue
        val = args[k]
        if expected == "list" and not isinstance(val, (list, tuple)):
            errors.append("Parameter '{0}' must be a list.".format(k))
        elif expected == "dict" and not isinstance(val, dict):
            errors.append("Parameter '{0}' must be a dict.".format(k))
        elif expected == "bool" and not isinstance(val, bool):
            errors.append("Parameter '{0}' must be a boolean.".format(k))
        elif expected == "str" and not isinstance(val, basestring if _is_py2() else str):
            errors.append("Parameter '{0}' must be a string.".format(k))
        elif expected == "float" and not _is_finite_num(val):
            errors.append("Parameter '{0}' must be a finite number.".format(k))

    return {"ok": len(errors) == 0, "errors": errors, "spec": spec}


def _is_py2():
    try:
        _ = basestring
        return True
    except NameError:
        return False


def export_gemini_function_declarations():
    """Return strict Gemini functionDeclarations JSON schema for typed tool calling (no raw code!)."""
    decls = []
    type_map = {"list": "ARRAY", "dict": "OBJECT", "bool": "BOOLEAN", "str": "STRING", "float": "NUMBER"}
    for nm in sorted(TOOL_SPECS.keys()):
        sp = TOOL_SPECS[nm]
        props = {}
        for pk, pt in sp["param_types"].items():
            props[pk] = {"type": type_map.get(pt, "STRING")}
        decls.append({
            "name": sp["name"],
            "description": sp["description"],
            "parameters": {
                "type": "OBJECT",
                "properties": props,
                "required": list(sp["required_params"]),
            },
        })
    return decls
