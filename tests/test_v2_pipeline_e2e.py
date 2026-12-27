# -*- coding: utf-8 -*-
"""End-to-end tests for Phases 4 (Revit Builder v2), 5 (Review UI), and 6 (PDF Vector & Scan Adapters)."""
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LIB = os.path.join(ROOT, "revit", "Beamforge.extension", "lib")
if LIB not in sys.path:
    sys.path.insert(0, LIB)

from beamforge import building_model_schema as bms
from beamforge import pdf_adapters as pa
from beamforge import review_ui as rui
from beamforge import revit_builder_v2 as rb2
from beamforge import rule_engine as re_v2


def run_tests():
    # 1. Static check: revit_builder_v2.py MUST NEVER call DeleteWarning (no warning suppression!)
    rb2_src = open(os.path.join(LIB, "beamforge", "revit_builder_v2.py"), "r").read()
    assert "DeleteWarning(" not in rb2_src, "revit_builder_v2.py must NEVER suppress warnings!"
    assert "TransactionGroup(" in rb2_src, "revit_builder_v2.py must use TransactionGroup!"
    assert "WarningCollector" in rb2_src, "revit_builder_v2.py must collect warnings verbatim!"

    # 2. PDF Vector adapter (elevation sheet -> valid high-confidence level)
    mv = pa.pdf_vector_to_building_model(
        {
            "gridPxCoords": [100.0, 300.0, 500.0],
            "gridRealFt": [0.0, 20.0, 40.0],
            "levels": [{"id": "L0", "name": "GROUND", "elevationFt": 0.0}],
            "grids": [{"id": "GA", "label": "A", "axis": "X", "positionFt": 0.0}],
            "columns": [{"id": "C1", "mark": "C1", "levelId": "L0", "centerFt": {"x": 0.0, "y": 0.0}, "widthIn": 16.0, "depthIn": 16.0}],
        },
        sheet_id="A-E1", file_name="elev_front.pdf", sheet_kind="elevation", project_name="VecTest"
    )
    assert mv["scale"]["status"] == "derived"
    assert mv["levels"][0]["reviewStatus"] == "confirmed"
    assert mv["columns"][0]["reviewStatus"] == "confirmed"

    # 3. PDF Scan adapter (lower confidence forces review; missing thickness blocks!)
    ms = pa.pdf_scan_to_building_model(
        {
            "pixelsPerFoot": 12.0,
            "levels": [{"id": "L1", "name": "Level 1", "elevationFt": 10.0}],
            "walls": [{"id": "W1", "kind": "exterior", "levelId": "L1", "startFt": {"x": 0, "y": 0}, "endFt": {"x": 20, "y": 0}, "thicknessIn": None}],
        },
        sheet_id="S-SCAN", file_name="scan_p1.pdf", sheet_kind="floor_plan", project_name="ScanTest"
    )
    res = re_v2.run_rule_engine(ms)
    assert not res["validation"]["canBuild"]
    assert res["model"]["levels"][0]["reviewStatus"] == "blocked"  # level from floor_plan -> blocked!
    assert res["model"]["walls"][0]["reviewStatus"] == "blocked"   # missing thickness -> blocked!

    # 4. Review UI lists blocked rows & unblocks ONLY after explicit confirmation
    rows = rui.collect_review_rows(res["model"])
    assert len(rows) >= 2
    assert rui.confirm_item(res["model"], "element", "levels", "L1", "Confirmed from site notes")
    assert rui.confirm_item(res["model"], "element", "walls", "W1", "Confirmed 8in wall")
    # Confirming without supplying missing thicknessIn must still FAIL validation (no silent defaults!)
    assert rb2.plan_build_summary(res["model"])["validation"]["canBuild"] is False
    res["model"]["walls"][0]["thicknessIn"] = 8.0
    for iss in res["model"]["reviewIssues"]:
        rui.confirm_item(res["model"], "issue", "reviewIssues", iss["issueId"], "Ack")
    summary = rb2.plan_build_summary(res["model"])
    assert summary["validation"]["canBuild"] is True, summary

    # 5. Verbatim Revit warning formatter
    txt = rui.format_warnings_report([{"category": "walls", "severity": "warning", "description": "Highlighted walls overlap.", "elementIds": [101, 102]}])
    assert "Highlighted walls overlap." in txt and "[101, 102]" in txt

    # 6. No Teigha DLL references in dwg_adapter.py
    da_src = open(os.path.join(LIB, "beamforge", "dwg_adapter.py"), "r").read()
    assert "TD_Mgd" not in da_src and "Teigha" in da_src  # docstring only says Teigha-free

    print("V2_PIPELINE_E2E_TESTS_PASS (6/6)")


if __name__ == "__main__":
    run_tests()
