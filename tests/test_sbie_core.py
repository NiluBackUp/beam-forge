# -*- coding: utf-8 -*-
"""SBIE Phase 1 Core Foundation Tests (Graph + IR/IDS + 5-State Model + Source-vs-Model Metrics)."""
import os
import sys

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LIB_DIR = os.path.join(REPO_ROOT, "revit", "Beamforge.extension", "lib")
if LIB_DIR not in sys.path:
    sys.path.insert(0, LIB_DIR)

from beamforge import structural_graph as sg
from beamforge import sbie_ir_and_ids as ir
from beamforge import sbie_source_validator as sv


def _sample_2nd_floor_inputs():
    mm = 1.0 / 304.8
    levels = [{"name": "2ND FLOOR", "elevationFt": 0.0}, {"name": "ROOF LEVEL", "elevationFt": 3200.0 * mm}]
    xg = [{"name": "E", "posFt": 0.0}, {"name": "D", "posFt": 3500*mm}, {"name": "C", "posFt": 7300*mm}, {"name": "B", "posFt": 11300*mm}, {"name": "A", "posFt": 12745*mm}]
    yg = [{"name": "1", "posFt": 0.0}, {"name": "2", "posFt": 4000*mm}, {"name": "3", "posFt": 7555*mm}, {"name": "4", "posFt": 9000*mm}, {"name": "5", "posFt": 12555*mm}]
    col_grids = ["E1","D1","C1","B1","E2","D2","C2","B2","C3","B3","A3","E4","D4","C5","A5"]
    cols = [{"bf_id": "L1-C1-" + g, "grid": g, "base_level": "2ND FLOOR", "top_level": "ROOF LEVEL"} for g in col_grids]
    ftgs = [{"bf_id": "L1-F1-" + g, "grid": g, "level": "2ND FLOOR"} for g in col_grids]
    beams = [
        {"bf_id": "L1-B1-1", "start_grid": "E1", "end_grid": "B1", "level": "2ND FLOOR"},
        {"bf_id": "L1-B1-2", "start_grid": "D4", "end_grid": "C5", "level": "2ND FLOOR"},
        {"bf_id": "L1-B1-3", "start_grid": "C5", "end_grid": "A5", "level": "2ND FLOOR"},
    ]
    slabs = [{"bf_id": "L1-S1-01", "level": "2ND FLOOR", "openings": [{"label": "Stair Shaft"}]}]
    walls = [{"bf_id": "L1-W1-1", "code": "W1", "base_level": "2ND FLOOR", "top_level": "ROOF LEVEL"}]
    return levels, xg, yg, ftgs, cols, beams, slabs, walls


def run_all():
    # 1. Verified 2ND FLOOR graph builds cleanly & passes integrity
    levels, xg, yg, ftgs, cols, beams, slabs, walls = _sample_2nd_floor_inputs()
    g = sg.build_graph_from_collections(levels, xg, yg, ftgs, cols, beams, slabs, walls, project_id="p_2nd", units="mm")
    res = g.validate_integrity(require_foundations=True)
    assert res["ok"], "Expected clean 2ND FLOOR graph, got: %s" % res["issues"]
    assert len(g.nodes("column")) == 15 and len(g.nodes("foundation")) == 15
    assert len(g.nodes("opening")) == 1
    order = g.topological_build_order()
    assert order.index("LVL:2ND FLOOR") < order.index("L1-F1-E1") < order.index("L1-C1-E1") < order.index("L1-B1-1") < order.index("L1-S1-01")
    print("[PASS] 1. StructuralGraph clean 2ND FLOOR + topological order")

    # 2. Orphan beam + duplicate node + floating upper column caught!
    g_bad = sg.StructuralGraph()
    g_bad.add_node("LVL:L1", "level", elevation_ft=0.0)
    g_bad.add_node("LVL:L2", "level", elevation_ft=10.0)
    g_bad.add_node("B_ORPHAN", "beam", elevation_ft=10.0)
    g_bad.add_edge("B_ORPHAN", "LVL:L2", "BELONGS_TO_LEVEL")
    g_bad.add_node("C_FLOAT", "column", elevation_ft=10.0)
    g_bad.add_edge("C_FLOAT", "LVL:L2", "BELONGS_TO_LEVEL")
    g_bad.add_node("C_FLOAT", "column", elevation_ft=10.0)  # duplicate!
    rb = g_bad.validate_integrity()
    codes = set(i["code"] for i in rb["issues"])
    assert not rb["ok"] and {"orphan_beam", "floating_column", "duplicate_node"}.issubset(codes), "Missing checks: %s" % codes
    print("[PASS] 2. StructuralGraph detects orphan_beam, floating_column, duplicate_node")

    # 3. SBIE IR + IDS valid & 5-state classification
    good_col = {
        "id": "L1-C1-E1", "category": "column", "width_mm": 300, "depth_mm": 300,
        "base_level": "2ND FLOOR", "top_level": "ROOF LEVEL", "position": [0, 0],
        "source_ref": "p2.pdf#E1", "confidence": 0.96, "status": "modeled",
    }
    amb_beam = {
        "id": "L1-B1-9", "category": "beam", "width_mm": 250, "depth_mm": 350,
        "start_pt": [0, 0], "end_pt": [11.5, 0], "level": "ROOF LEVEL",
        "source_ref": "p2.pdf#E1-D1", "confidence": 0.62, "assumptions": ["assumed depth"],
    }
    bad_slab = {
        "id": "L1-S1-X", "category": "slab", "thickness_mm": 150, "level": "2ND FLOOR",
        "boundary_pts": [[0, 0], [10, 0]], "source_ref": "p2.pdf",
    }
    missing_src = {"id": "L1-F1-X", "category": "foundation", "width_mm": 1500, "length_mm": 1500, "depth_mm": 450, "level": "GROUND", "position": [0, 0]}
    omitted = {"id": "L1-W2-N", "category": "wall", "thickness_mm": 125, "base_level": "L1", "top_level": "L2", "start_pt": [0, 0], "end_pt": [5, 0], "source_ref": "n/a", "status": "not_in_source"}
    rep_ir = ir.validate_ir_model([good_col, amb_beam, bad_slab, missing_src, omitted])
    sc = rep_ir["status_counts"]
    assert sc["modeled"] == 1 and sc["awaiting_confirmation"] == 1 and sc["failed"] == 2 and sc["not_in_source"] == 1, "Bad 5-state counts: %s" % sc
    print("[PASS] 3. SBIE IR/IDS 5-state status classification")

    # 4. IDS XML export well-formed with all 5 IFC structural entities
    xml_txt = ir.export_structural_ids_xml("SBIE Test")
    for tok in ("IFCCOLUMN", "IFCBEAM", "IFCFOOTING", "IFCSLAB", "IFCWALL", "Pset_SBIE_Traceability"):
        assert tok in xml_txt, "Missing token in IDS XML: " + tok
    print("[PASS] 4. buildingSMART IDS XML export")

    # 5. Scale-relative tolerances
    t_vec = ir.compute_scale_tolerances(50.0, is_scanned=False)
    t_scan = ir.compute_scale_tolerances(100.0, is_scanned=True)
    assert t_vec["position_tol_mm"] < t_scan["position_tol_mm"]
    print("[PASS] 5. Scale-relative configurable tolerances")

    # 6. Source-to-model exact match (100% precision/recall/F1, 0 mm MAE)
    exp = [
        {"id": "C1", "category": "column", "xy_mm": [0, 0], "width_mm": 300, "depth_mm": 300, "base_level": "2ND FLOOR", "type_mark": "C1"},
        {"id": "C2", "category": "column", "xy_mm": [3500, 0], "width_mm": 300, "depth_mm": 300, "base_level": "2ND FLOOR", "type_mark": "C1"},
    ]
    cmp_ok = sv.compare_source_vs_model(exp, exp, ir.compute_scale_tolerances(100.0, False))
    assert cmp_ok["ok"] and cmp_ok["metrics"]["f1"] == 1.0 and cmp_ok["metrics"]["position_mae_mm"] == 0.0
    print("[PASS] 6. Source-vs-model exact match (P=1.0, R=1.0, F1=1.0, MAE=0mm)")

    # 7. Source-vs-model detects missing, extra, duplicate, position shift, dim mismatch & emits actions
    act = [
        {"id": "C1", "category": "column", "xy_mm": [55, 0], "width_mm": 350, "depth_mm": 300, "base_level": "2ND FLOOR", "type_mark": "C2"},
        {"id": "C1", "category": "column", "xy_mm": [0, 0], "width_mm": 300, "depth_mm": 300, "base_level": "2ND FLOOR", "type_mark": "C1"},
        {"id": "C_EXTRA", "category": "column", "xy_mm": [9000, 9000], "width_mm": 300, "depth_mm": 300, "base_level": "2ND FLOOR", "type_mark": "C1"},
    ]
    cmp_bad = sv.compare_source_vs_model(exp, act, ir.compute_scale_tolerances(100.0, False))
    assert not cmp_bad["ok"]
    assert cmp_bad["missing"] == ["C2"] and cmp_bad["extra"] == ["C_EXTRA"] and cmp_bad["duplicates"] == ["C1"]
    assert len(cmp_bad["position_mismatches"]) == 1 and len(cmp_bad["dimension_mismatches"]) == 1
    assert len(cmp_bad["corrective_actions"]) >= 4
    print("[PASS] 7. Source-vs-model catches missing/extra/dup/pos/dim errors + generates fixes")

    print("SBIE_CORE_TESTS_PASS (7/7)")


if __name__ == "__main__":
    run_all()
