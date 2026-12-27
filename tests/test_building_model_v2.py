# -*- coding: utf-8 -*-
"""Unit tests for Beamforge Building Model v2.0 schema & validator."""
import json
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LIB = os.path.join(ROOT, "revit", "Beamforge.extension", "lib")
if LIB not in sys.path:
    sys.path.insert(0, LIB)

from beamforge import building_model_schema as bms


def _sample_confirmed_model():
    m = bms.make_empty_model("TestTower", units="mm")
    m["sources"] = [
        {"sheetId": "S-00", "fileName": "overall.dxf", "adapter": "dxf", "sheetKind": "floor_plan"},
        {"sheetId": "S-F1", "fileName": "foundation.dxf", "adapter": "dxf", "sheetKind": "foundation_plan"},
        {"sheetId": "A-E1", "fileName": "elev_front.pdf", "adapter": "pdf_vector", "sheetKind": "elevation"},
    ]
    m["scale"] = {
        "status": "confirmed",
        "source": "grid_dimensions",
        "unitsPerDrawingUnit": 1.0 / 304.8,
        "pixelsPerFoot": None,
        "originPx": None,
        "affineResidualPx": 0.4,
        "sourceSheet": "S-00",
        "confidence": 0.99,
        "assumption": None,
    }
    p = lambda s, c=0.98: bms.make_provenance(s, c, None, "confirmed", [])
    m["levels"].append(dict(id="L0", name="GROUND", elevationFt=0.0, elevationSourceKind="elevation", isRoof=False, isBasement=False, **p("A-E1")))
    m["grids"].append(dict(id="GX-A", label="A", axis="X", positionFt=0.0, isDerivedFromDimension=True, **p("S-00")))
    m["columns"].append(dict(id="C-A1", mark="C1", levelId="L0", topLevelId=None, centerFt={"x": 0.0, "y": 0.0}, gridLabel="A1", lockedToGrid=True, shape="square", widthIn=16.0, depthIn=16.0, diameterIn=None, rotationDeg=0.0, typeNameVerbatim="C1 400x400", sizeSource="enlarged_plan", **p("S-00")))
    m["beams"].append(dict(id="B-1", mark="B1", levelId="L0", startFt={"x": 0.67, "y": 0.0}, endFt={"x": 19.33, "y": 0.0}, widthIn=16.0, depthIn=12.0, trimmedToColumnFaces=True, startSupportId="C-A1", endSupportId="C-B1", typeNameVerbatim="B1 400x300", **p("S-00")))
    m["walls"].append(dict(id="W-1", mark="W1", kind="exterior", levelId="L0", topLevelId=None, startFt={"x": 0.67, "y": 0.0}, endFt={"x": 19.33, "y": 0.0}, thicknessIn=8.0, locationLine="CoreExterior", topTarget="beam_soffit", topOffsetFt=-1.0, drawnExplicitly=True, trimmedToColumnFaces=True, typeNameVerbatim="W1 200mm", **p("S-00")))
    m["slabs"].append(dict(id="SL-1", mark="S1", levelId="L0", boundaryFt=[{"x": 0, "y": 0}, {"x": 20, "y": 0}, {"x": 20, "y": 20}, {"x": 0, "y": 20}], voidsFt=[], thicknessIn=8.0, isRoof=False, typeNameVerbatim="S1 200mm", **p("S-00")))
    m["footings"].append(dict(id="F-A1", mark="F1", levelId="L0", hostColumnId="C-A1", centerFt={"x": 0.0, "y": 0.0}, widthIn=70.0, lengthIn=70.0, thicknessIn=20.0, sourceIsFoundationDoc=True, typeNameVerbatim="F1 1800x1800x500", **p("S-F1")))
    return m


def run_tests():
    # 1. Schema JSON parses cleanly
    schema_path = os.path.join(ROOT, "contracts", "building-model.v2.schema.json")
    with open(schema_path, "r") as f:
        schema = json.load(f)
    assert schema["properties"]["schemaVersion"]["const"] == "2.0"

    # 2. Valid confirmed model passes and canBuild=True
    m = _sample_confirmed_model()
    res = bms.validate_model(m)
    assert res["valid"], res["errors"]
    assert res["canBuild"], res

    # 3. Missing scale blocks build
    m_noscale = _sample_confirmed_model()
    m_noscale["scale"]["status"] = "blocked_missing_scale"
    res = bms.validate_model(m_noscale)
    assert res["valid"] and not res["canBuild"] and res["blockedCount"] >= 1

    # 4. Footing without foundation doc MUST be blocked (cannot be confirmed!)
    m_bad_ftg = _sample_confirmed_model()
    m_bad_ftg["footings"][0]["sourceIsFoundationDoc"] = False
    res = bms.validate_model(m_bad_ftg)
    assert not res["valid"], "expected error for non-foundation-source confirmed footing"

    # 5. Missing level elevation without blocked status fails
    m_bad_lv = _sample_confirmed_model()
    m_bad_lv["levels"][0]["elevationFt"] = None
    res = bms.validate_model(m_bad_lv)
    assert not res["valid"], "expected error for null elevationFt when confirmed"

    # 6. Missing column size without blocked status fails
    m_bad_col = _sample_confirmed_model()
    m_bad_col["columns"][0]["widthIn"] = None
    m_bad_col["columns"][0]["diameterIn"] = None
    res = bms.validate_model(m_bad_col)
    assert not res["valid"], "expected error for silent missing column size"

    # 7. Unresolved blocked review issue blocks build
    m_iss = _sample_confirmed_model()
    m_iss["reviewIssues"].append({"issueId": "I-1", "severity": "blocked", "code": "OFF_GRID", "message": "Column off grid", "elementIds": ["C-A1"], "resolved": False})
    res = bms.validate_model(m_iss)
    assert res["valid"] and not res["canBuild"] and res["blockedCount"] == 1

    # 8. Undrawn wall marked confirmed fails
    m_bad_wl = _sample_confirmed_model()
    m_bad_wl["walls"][0]["drawnExplicitly"] = False
    res = bms.validate_model(m_bad_wl)
    assert not res["valid"]

    print("BUILDING_MODEL_V2_TESTS_PASS (8/8)")


if __name__ == "__main__":
    run_tests()
