# -*- coding: utf-8 -*-
"""Unit tests for Teigha-free DXF Adapter -> Building Model v2.0."""
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LIB = os.path.join(ROOT, "revit", "Beamforge.extension", "lib")
if LIB not in sys.path:
    sys.path.insert(0, LIB)

from beamforge import dwg_adapter as da
from beamforge import rule_engine as re_v2

SAMPLE_DXF_MM = "\n".join([
    "0", "SECTION", "2", "HEADER",
    "9", "$INSUNITS", "70", "4",
    "0", "ENDSEC",
    "0", "SECTION", "2", "ENTITIES",
    # Grid X at x=0 and x=6000mm
    "0", "LINE", "8", "S-GRID", "10", "0", "20", "0", "11", "0", "21", "6000",
    "0", "LINE", "8", "S-GRID", "10", "6000", "20", "0", "11", "6000", "21", "6000",
    # Column 400x400mm centered at (0,0)
    "0", "LWPOLYLINE", "8", "S-COLS", "70", "1",
    "10", "-200", "20", "-200", "10", "200", "20", "-200",
    "10", "200", "20", "200", "10", "-200", "20", "200",
    # Slab 6000x6000mm with inner void 1500x1500mm
    "0", "LWPOLYLINE", "8", "S-SLAB", "70", "1",
    "10", "0", "20", "0", "10", "6000", "20", "0",
    "10", "6000", "20", "6000", "10", "0", "20", "6000",
    "0", "LWPOLYLINE", "8", "S-SLAB", "70", "1",
    "10", "1000", "20", "1000", "10", "2500", "20", "1000",
    "10", "2500", "20", "2500", "10", "1000", "20", "2500",
    # Beam with dimension text
    "0", "TEXT", "8", "S-ANNO", "1", "B1 400x300", "10", "3000", "20", "0",
    "0", "LINE", "8", "S-BEAM", "10", "0", "20", "0", "11", "6000", "21", "0",
    # Exterior wall + footing
    "0", "LINE", "8", "A-WALL-EXTR", "10", "0", "20", "0", "11", "6000", "21", "0",
    "0", "LWPOLYLINE", "8", "S-FNDN", "70", "1",
    "10", "-900", "20", "-900", "10", "900", "20", "-900",
    "10", "900", "20", "900", "10", "-900", "20", "900",
    "0", "ENDSEC", "0", "EOF",
])


def run_tests():
    # 1. floor_plan DXF parses mm -> ft properly, creates slab with 1 inner void, blocks footing!
    m = da.dxf_to_building_model(SAMPLE_DXF_MM, "S-00", "plan.dxf", sheet_kind="floor_plan", level_id="L0")
    assert m["scale"]["status"] == "confirmed"
    assert abs(m["scale"]["unitsPerDrawingUnit"] - (1.0 / 304.8)) < 1e-6
    assert len(m["grids"]) == 2
    assert len(m["columns"]) == 1
    assert abs(m["columns"][0]["widthIn"] - (400.0 / 25.4)) < 0.2, m["columns"][0]
    assert len(m["slabs"]) == 1 and len(m["slabs"][0]["voidsFt"]) == 1, m["slabs"]
    assert len(m["beams"]) == 1 and abs(m["beams"][0]["depthIn"] - (300.0 / 25.4)) < 0.2, m["beams"][0]
    assert len(m["walls"]) == 1 and m["walls"][0]["reviewStatus"] == "blocked"  # missing thickness -> never silent!
    assert len(m["footings"]) == 1 and m["footings"][0]["sourceIsFoundationDoc"] is False

    # 2. Run pure rule engine -> footing remains blocked, beam trims to column face!
    res = re_v2.run_rule_engine(m)
    assert res["model"]["footings"][0]["reviewStatus"] == "blocked"
    assert res["model"]["beams"][0]["trimmedToColumnFaces"] is True
    assert not res["validation"]["canBuild"]

    # 3. Missing $INSUNITS blocks scale!
    no_units = SAMPLE_DXF_MM.replace("\"70\", \"4\"", "\"70\", \"0\"").replace("70\n4", "70\n0")
    m2 = da.dxf_to_building_model(no_units, "S-00", "nounits.dxf", sheet_kind="floor_plan")
    assert m2["scale"]["status"] == "blocked_missing_scale"

    print("DWG_ADAPTER_TESTS_PASS (3/3, Teigha-free)")


if __name__ == "__main__":
    run_tests()
