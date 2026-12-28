# -*- coding: utf-8 -*-
"""Unit tests for unit-aware, deterministic CAD + Vision grid extraction (IronPython 2.7 & CPython 3 safe)."""
import json
import os
import sys
import tempfile

_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
_LIB = os.path.join(_ROOT, "revit", "Beamforge.extension", "lib")
if _LIB not in sys.path:
    sys.path.insert(0, _LIB)

from beamforge import pdf_datum_extractor as pde


def test_parse_dim_token_to_mm():
    assert abs(pde.parse_dim_token_to_mm("11'-7 1/2\"", "ft-in") - 3543.3) < 0.2
    assert abs(pde.parse_dim_token_to_mm("14'-0\"", "ft-in") - 4267.2) < 0.2
    assert abs(pde.parse_dim_token_to_mm("4'-0\"", "ft-in") - 1219.2) < 0.2
    assert abs(pde.parse_dim_token_to_mm("3500", "mm") - 3500.0) < 0.01
    assert abs(pde.parse_dim_token_to_mm("500", "cm") - 5000.0) < 0.01
    assert abs(pde.parse_dim_token_to_mm("3.33", "m") - 3330.0) < 0.01
    assert abs(pde.parse_dim_token_to_mm("500 cm", "mm") - 5000.0) < 0.01
    assert abs(pde.parse_dim_token_to_mm("4.2 m", "mm") - 4200.0) < 0.01
    assert abs(pde.parse_dim_token_to_mm("144 in", "mm") - 3657.6) < 0.1
    assert pde.parse_dim_token_to_mm("", "mm") is None


def test_normalize_bays_to_mm_prevents_cm_double_conversion():
    # Final Sample bug regression: declaring 'cm' with ['500','333','500'] MUST yield [5000,3330,5000], NEVER [500,333,500]!
    vals, u = pde.normalize_bays_to_mm(["500", "333", "500"], "cm")
    assert u == "cm"
    assert [round(v) for v in vals] == [5000, 3330, 5000]

    # Even if Vision mistakenly labels a cm plan as 'mm', physics guard rescues it to cm -> mm!
    vals2, u2 = pde.normalize_bays_to_mm(["500", "333", "500"], "mm")
    assert u2 == "cm"
    assert [round(v) for v in vals2] == [5000, 3330, 5000]

    # True mm plan (Scribsave) stays mm
    vals3, u3 = pde.normalize_bays_to_mm(["3500", "3800", "4000", "1445"], "mm")
    assert u3 == "mm"
    assert [round(v) for v in vals3] == [3500, 3800, 4000, 1445]

    # True m plan rescues to mm
    vals4, u4 = pde.normalize_bays_to_mm(["5.0", "3.33", "5.0"], "m")
    assert u4 == "m"
    assert [round(v) for v in vals4] == [5000, 3330, 5000]

    # True ft-in plan (Winery) converts cleanly
    vals5, u5 = pde.normalize_bays_to_mm(["4'-0\"", "14'-0\"", "10'-3\""], "mm")
    assert u5 == "ft-in"
    assert abs(sum(vals5) - 8610.6) < 0.5


def test_accumulate_grids_from_bays_directions_and_sliver_drop():
    # Left-to-right X (Scribsave reversed alpha labels)
    xg = pde.accumulate_grids_from_bays(["E", "D", "C", "B", "A"], [3500.0, 3800.0, 4000.0, 1445.0], top_to_bottom=False)
    assert [g["name"] for g in xg] == ["E", "D", "C", "B", "A"]
    assert abs(xg[-1]["posFt"] * 304.8 - 12745.0) < 0.2

    # Top-to-bottom Y -> flips so bottommost (4) = 0 ft, topmost (1) = span!
    yg = pde.accumulate_grids_from_bays(["1", "2", "3", "4"], [5000.0, 3330.0, 5000.0], top_to_bottom=True)
    assert [g["name"] for g in yg] == ["4", "3", "2", "1"]
    assert abs(yg[0]["posFt"]) < 1e-6
    assert abs(yg[-1]["posFt"] * 304.8 - 13330.0) < 0.2

    # Sliver < 250 mm dropped (e.g. 152.4 mm wall offset)
    xg2 = pde.accumulate_grids_from_bays(["E", "D", "C"], [152.4, 3500.0, 3800.0], top_to_bottom=False)
    assert len(xg2) == 3
    assert abs(xg2[-1]["posFt"] * 304.8 - 7300.0) < 0.2


def test_score_bay_candidate_prefers_complete_checksum():
    good = {
        "xAxisLabelsLeftToRight": ["A", "B", "C", "D"],
        "yAxisLabelsTopToBottom": ["1", "2", "3", "4"],
        "xAxisOverallLabel": "1333",
        "yAxisOverallLabel": "1333",
    }
    bad = {
        "xAxisLabelsLeftToRight": ["A", "B", "C", "D"],
        "yAxisLabelsTopToBottom": ["2", "3", "4"],
        "xAxisOverallLabel": "1333",
        "yAxisOverallLabel": "1333",
    }
    s_good = pde._score_bay_candidate(good, [5000, 3330, 5000], [5000, 3330, 5000], "cm", "cm")
    s_bad = pde._score_bay_candidate(bad, [5000, 3330, 5000], [5000, 5000], "cm", "cm")
    assert s_good > s_bad


def test_extract_grids_from_cad_json_side_by_side_and_bubble_filter():
    # Two side-by-side floor plans separated by > 22 ft gap; noise texts on DIM/NOTE/FURN layers must be ignored.
    data = {
        "lines": [
            # Plan 1 X lines (0, 12, 24 ft)
            {"layer": "CPWD_GRID", "s": {"x": 10.0, "y": 0.0}, "e": {"x": 10.0, "y": 40.0}},
            {"layer": "CPWD_GRID", "s": {"x": 22.0, "y": 0.0}, "e": {"x": 22.0, "y": 40.0}},
            {"layer": "CPWD_GRID", "s": {"x": 34.0, "y": 0.0}, "e": {"x": 34.0, "y": 40.0}},
            # Plan 2 X lines (far right, gap = 36 ft -> must NOT merge with Plan 1!)
            {"layer": "CPWD_GRID", "s": {"x": 70.0, "y": 0.0}, "e": {"x": 70.0, "y": 40.0}},
            {"layer": "CPWD_GRID", "s": {"x": 82.0, "y": 0.0}, "e": {"x": 82.0, "y": 40.0}},
            # Horizontal Y lines (0, 15, 30 ft)
            {"layer": "CPWD_GRID", "s": {"x": 5.0, "y": 5.0}, "e": {"x": 40.0, "y": 5.0}},
            {"layer": "CPWD_GRID", "s": {"x": 5.0, "y": 20.0}, "e": {"x": 40.0, "y": 20.0}},
            {"layer": "CPWD_GRID", "s": {"x": 5.0, "y": 35.0}, "e": {"x": 40.0, "y": 35.0}},
        ],
        "texts": [
            {"layer": "CPWD_GRID", "text": "01", "p": {"x": 10.1, "y": 41.0}},
            {"layer": "CPWD_GRID", "text": "02", "p": {"x": 22.1, "y": 41.0}},
            {"layer": "CPWD_GRID", "text": "03", "p": {"x": 34.1, "y": 41.0}},
            {"layer": "CPWD_GRID", "text": "C", "p": {"x": 4.0, "y": 5.1}},
            {"layer": "CPWD_GRID", "text": "B", "p": {"x": 4.0, "y": 20.1}},
            {"layer": "CPWD_GRID", "text": "A", "p": {"x": 4.0, "y": 35.1}},
            # Noise texts that previously polluted CAD labels
            {"layer": "DIM", "text": "600", "p": {"x": 10.0, "y": 20.0}},
            {"layer": "FURN", "text": "Z", "p": {"x": 10.0, "y": 20.0}},
            {"layer": "NOTE", "text": "CB", "p": {"x": 4.0, "y": 20.0}},
        ],
    }
    fd, path = tempfile.mkstemp(suffix=".cad.json")
    try:
        with os.fdopen(fd, "w") as f:
            json.dump(data, f)
        res = pde.extract_grids_from_cad_json(path)
        assert res is not None
        xg, yg, src = res
        assert src == "cad_vector"
        assert [g["name"] for g in xg] == ["01", "02", "03"]
        assert abs(xg[-1]["posFt"] - 24.0) < 0.01
        assert [g["name"] for g in yg] == ["C", "B", "A"]
        assert abs(yg[-1]["posFt"] - 30.0) < 0.01
    finally:
        if os.path.isfile(path):
            os.remove(path)


def test_is_non_grid_sheet():
    assert pde._is_non_grid_sheet({"fileName": "A005 GENERAL NOTES 3.pdf"}) is True
    assert pde._is_non_grid_sheet({"suggestedFloorName": "Cover Sheet"}) is True
    assert pde._is_non_grid_sheet({"fileName": "studocu_p1.pdf"}) is True
    assert pde._is_non_grid_sheet({"suggestedFloorName": "LEVEL 1 - WINERY FLOOR PLAN"}) is False
    assert pde._is_non_grid_sheet({"suggestedFloorName": "THIRD BASEMENT FLOOR PLAN"}) is False
    assert pde._is_non_grid_sheet({"suggestedFloorName": "2ND FLOOR PLAN"}) is False


def test_find_cad_json_for_cropped_subview_and_offline_cad():
    import shutil
    tmp = tempfile.mkdtemp(prefix="bf_cad_test_")
    try:
        thumbs = os.path.join(tmp, "thumbs")
        cropped = os.path.join(thumbs, "cropped_views")
        os.makedirs(cropped)
        cj = os.path.join(thumbs, "drw_001.cad.json")
        sub_png = os.path.join(cropped, "drw_001_v1.png")
        with open(sub_png, "wb") as f:
            f.write(b"\x89PNG\r\n\x1a\n" + b"0" * 1200)
        cad_data = {
            "lines": [
                {"layer": "CPWD_GRID", "s": {"x": 0.0, "y": 0.0}, "e": {"x": 0.0, "y": 40.0}},
                {"layer": "CPWD_GRID", "s": {"x": 15.0, "y": 0.0}, "e": {"x": 15.0, "y": 40.0}},
                {"layer": "CPWD_GRID", "s": {"x": 0.0, "y": 0.0}, "e": {"x": 30.0, "y": 0.0}},
                {"layer": "CPWD_GRID", "s": {"x": 0.0, "y": 20.0}, "e": {"x": 30.0, "y": 20.0}},
            ],
            "texts": [
                {"layer": "CPWD_GRID", "text": "01", "p": {"x": 0.1, "y": 41.0}},
                {"layer": "CPWD_GRID", "text": "02", "p": {"x": 15.1, "y": 41.0}},
                {"layer": "CPWD_GRID", "text": "B", "p": {"x": -1.0, "y": 0.1}},
                {"layer": "CPWD_GRID", "text": "A", "p": {"x": -1.0, "y": 20.1}},
            ],
        }
        with open(cj, "w") as f:
            json.dump(cad_data, f)
        row = {"fileName": "plan.dwg", "role": "Reference", "fullImagePath": sub_png}
        assert pde._find_cad_json_for_row(row) == cj
        # Even in standalone/offline mode, extract_datums_with_gemini_vision MUST return exact CAD vector grids!
        rep = pde.extract_datums_with_gemini_vision([row], {"BEAMFORGE_STANDALONE": "true"}, unit_label="mm")
        assert rep is not None
        gs = rep["gridStudy"]
        assert [g["name"] for g in gs["xGrids"]] == ["01", "02"]
        assert [g["name"] for g in gs["yGrids"]] == ["B", "A"]
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def run_all():
    tests = [
        test_parse_dim_token_to_mm,
        test_normalize_bays_to_mm_prevents_cm_double_conversion,
        test_accumulate_grids_from_bays_directions_and_sliver_drop,
        test_score_bay_candidate_prefers_complete_checksum,
        test_extract_grids_from_cad_json_side_by_side_and_bubble_filter,
        test_is_non_grid_sheet,
        test_find_cad_json_for_cropped_subview_and_offline_cad,
    ]
    for fn in tests:
        fn()
    print("GRID_EXTRACTION_TESTS_PASS: %d/%d" % (len(tests), len(tests)))


if __name__ == "__main__":
    run_all()
