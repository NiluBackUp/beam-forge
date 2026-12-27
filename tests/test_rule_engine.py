# -*- coding: utf-8 -*-
"""Unit tests for Beamforge Pure Rule Engine v2.0 (zero Revit dependency)."""
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LIB = os.path.join(ROOT, "revit", "Beamforge.extension", "lib")
if LIB not in sys.path:
    sys.path.insert(0, LIB)

from beamforge import building_model_schema as bms
from beamforge import rule_engine as re_v2


def run_tests():
    # 1. Scale derivation from exact paired grid coords succeeds; bad residual blocks
    sc_ok = re_v2.derive_scale_from_grids([100.0, 300.0, 500.0], [0.0, 20.0, 40.0], source_sheet="S-00")
    assert sc_ok["status"] == "derived" and abs(sc_ok["pixelsPerFoot"] - 10.0) < 1e-4, sc_ok
    sc_bad = re_v2.derive_scale_from_grids([100.0, 315.0, 500.0], [0.0, 20.0, 40.0], max_residual_px=1.0, source_sheet="S-00")
    assert sc_bad["status"] == "blocked_missing_scale", sc_bad
    sc_empty = re_v2.derive_scale_from_grids([100.0], [0.0], source_sheet="S-00")
    assert sc_empty["status"] == "blocked_missing_scale", sc_empty

    # 2. Full rule engine pass
    m = bms.make_empty_model("RuleEngineTest", units="ft-in")
    m["scale"] = sc_ok
    m["sources"] = [
        {"sheetId": "S-00", "fileName": "plan.dxf", "adapter": "dxf", "sheetKind": "floor_plan"},
        {"sheetId": "S-01", "fileName": "enlarged.dxf", "adapter": "dxf", "sheetKind": "enlarged_plan"},
        {"sheetId": "A-E1", "fileName": "elev.pdf", "adapter": "pdf_vector", "sheetKind": "elevation"},
        {"sheetId": "S-F1", "fileName": "fdn.dxf", "adapter": "dxf", "sheetKind": "foundation_plan"},
    ]
    p = lambda s: bms.make_provenance(s, 0.95, None, "confirmed", [])

    # Valid elevation level + invalid floor-plan level (must be blocked!)
    m["levels"].append(dict(id="L0", name="GROUND", elevationFt=0.0, elevationSourceKind="elevation", **p("A-E1")))
    m["levels"].append(dict(id="L1", name="FAKE_L1", elevationFt=10.0, elevationSourceKind="elevation", **p("S-00")))

    m["grids"] = [
        dict(id="GA", label="A", axis="X", positionFt=0.0, isDerivedFromDimension=True, **p("S-00")),
        dict(id="GB", label="B", axis="X", positionFt=20.0, isDerivedFromDimension=True, **p("S-00")),
        dict(id="G1", label="1", axis="Y", positionFt=0.0, isDerivedFromDimension=True, **p("S-00")),
    ]

    # Column slightly off A1 (should snap & lock); locked col (must NEVER move!); off-grid col (must flag!)
    m["columns"] = [
        dict(id="C1", mark="C?", levelId="L0", centerFt={"x": 0.2, "y": -0.1}, gridLabel=None, lockedToGrid=False, shape="square", widthIn=None, depthIn=None, diameterIn=None, sizeSource="missing", **p("S-00")),
        dict(id="C2", mark="C2", levelId="L0", centerFt={"x": 20.3, "y": 0.0}, gridLabel="B1", lockedToGrid=True, shape="square", widthIn=24.0, depthIn=24.0, diameterIn=None, sizeSource="schedule", **p("S-00")),
        dict(id="C3", mark="C3", levelId="L0", centerFt={"x": 10.0, "y": 5.0}, gridLabel=None, lockedToGrid=False, shape="square", widthIn=16.0, depthIn=16.0, diameterIn=None, sizeSource="label", **p("S-00")),
    ]

    # Enlarged plan gives exact verbatim size to C1 and triggers conflict if C2 differs
    enlarged = [
        {"id": "EC1", "gridLabel": "A1", "mark": "H-C1", "shape": "rectangular", "widthIn": 18.0, "depthIn": 24.0, "typeNameVerbatim": "H-C1 18x24", "sourceSheet": "S-01"},
        {"id": "EC2", "gridLabel": "B1", "mark": "C2", "shape": "square", "widthIn": 30.0, "depthIn": 30.0, "typeNameVerbatim": "C2 30x30", "sourceSheet": "S-01"},
    ]

    # Beam A1 -> B1 (should trim inward to column faces!)
    m["beams"] = [
        dict(id="B1", mark="B1", levelId="L0", startFt={"x": 0.0, "y": 0.0}, endFt={"x": 20.3, "y": 0.0}, widthIn=16.0, depthIn=18.0, trimmedToColumnFaces=False, **p("S-00")),
    ]
    # Walls: drawn exterior with beam overhead -> beam_soffit; drawn partition without beam -> slab_soffit; undrawn -> blocked!
    m["walls"] = [
        dict(id="W1", mark="W1", kind="exterior", levelId="L0", topLevelId="L0", startFt={"x": 0.0, "y": 0.0}, endFt={"x": 20.3, "y": 0.0}, thicknessIn=8.0, locationLine="CoreExterior", topTarget="slab_soffit", drawnExplicitly=True, trimmedToColumnFaces=False, **p("S-00")),
        dict(id="W2", mark="W2", kind="interior_partition", levelId="L0", topLevelId="L0", startFt={"x": 0.0, "y": 8.0}, endFt={"x": 15.0, "y": 8.0}, thicknessIn=6.0, locationLine="CoreExterior", topTarget="beam_soffit", drawnExplicitly=True, trimmedToColumnFaces=False, **p("S-00")),
        dict(id="W3", mark="W1", kind="exterior", levelId="L0", topLevelId="L0", startFt={"x": 0.0, "y": 15.0}, endFt={"x": 10.0, "y": 15.0}, thicknessIn=8.0, locationLine="CoreExterior", topTarget="slab_soffit", drawnExplicitly=False, trimmedToColumnFaces=False, **p("S-00")),
    ]
    m["slabs"] = [
        dict(id="SL1", mark="S1", levelId="L0", boundaryFt=[{"x": 0, "y": 0}, {"x": 20, "y": 0}, {"x": 20, "y": 10}, {"x": 0, "y": 10}], voidsFt=[], thicknessIn=8.0, isRoof=False, **p("S-00")),
    ]
    # Footings: one valid (S-F1), one illegal (S-00 floor plan!)
    m["footings"] = [
        dict(id="F1", mark="F1", levelId="L0", centerFt={"x": 0.0, "y": 0.0}, widthIn=60.0, lengthIn=60.0, thicknessIn=20.0, sourceIsFoundationDoc=True, **p("S-F1")),
        dict(id="F2", mark="F2", levelId="L0", centerFt={"x": 20.3, "y": 0.0}, widthIn=60.0, lengthIn=60.0, thicknessIn=20.0, sourceIsFoundationDoc=True, **p("S-00")),
    ]

    res = re_v2.run_rule_engine(m, enlarged_cols=enlarged)
    out = res["model"]

    # Check level gate
    assert out["levels"][0]["reviewStatus"] == "confirmed"
    assert out["levels"][1]["reviewStatus"] == "blocked"

    # Check column snap + locked immutability + off-grid flag
    assert out["columns"][0]["centerFt"] == {"x": 0.0, "y": 0.0} and out["columns"][0]["lockedToGrid"] is True
    assert out["columns"][0]["mark"] == "H-C1" and out["columns"][0]["widthIn"] == 18.0
    assert out["columns"][1]["centerFt"]["x"] == 20.3, "Locked column was silently moved!"
    assert out["columns"][1]["reviewStatus"] == "blocked", "C2 size conflict should block!"
    assert "off_grid" in out["columns"][2]["flags"] and out["columns"][2]["reviewStatus"] == "flagged"

    # Check beam trimmed inward to column faces (0.75 ft = 18"/2, 1.0 ft = 24"/2)
    bm = out["beams"][0]
    assert bm["trimmedToColumnFaces"] is True
    assert abs(bm["startFt"]["x"] - 0.75) < 1e-3, bm["startFt"]
    assert abs(bm["endFt"]["x"] - 19.3) < 1e-3, bm["endFt"]

    # Check walls: W1 beam_soffit (-1.5 ft), W2 interior_partition -> CoreInterior & slab_soffit (-0.6667 ft), W3 blocked
    assert out["walls"][0]["topTarget"] == "beam_soffit" and abs(out["walls"][0]["topOffsetFt"] + 1.5) < 1e-3
    assert out["walls"][1]["locationLine"] == "CoreInterior" and out["walls"][1]["topTarget"] == "slab_soffit"
    assert abs(out["walls"][1]["topOffsetFt"] + (8.0 / 12.0)) < 1e-3
    assert out["walls"][2]["reviewStatus"] == "blocked"

    # Check foundation source gate
    assert out["footings"][0]["sourceIsFoundationDoc"] is True and out["footings"][0]["reviewStatus"] == "confirmed"
    assert out["footings"][1]["sourceIsFoundationDoc"] is False and out["footings"][1]["reviewStatus"] == "blocked"

    print("RULE_ENGINE_V2_TESTS_PASS (all invariants verified, blocked=%d, flagged=%d)" % (
        res["validation"]["blockedCount"], res["validation"]["flaggedCount"]
    ))


if __name__ == "__main__":
    run_tests()
