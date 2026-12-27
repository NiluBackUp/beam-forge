# -*- coding: utf-8 -*-
"""Unit tests for Structure Type Catalog (mm) matching docs/specs/bim-for-structure-tab.md."""
import os
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LIB = os.path.join(ROOT, "revit", "Beamforge.extension", "lib")
if LIB not in sys.path:
    sys.path.insert(0, LIB)

from beamforge import structure_type_catalog as stc


def run_tests():
    # 1. Exact baseline defaults from bim-for-structure-tab.md
    cat = stc.default_catalog()
    assert stc.get_type(cat, "column", "C1") == {"mark": "C1", "width_mm": 300.0, "depth_mm": 450.0}
    assert stc.get_type(cat, "beam", "B1") == {"mark": "B1", "width_mm": 230.0, "height_mm": 450.0}
    assert stc.get_type(cat, "slab", "S1") == {"mark": "S1", "thickness_mm": 150.0}
    assert stc.get_type(cat, "foundation", "F1") == {"mark": "F1", "width_mm": 1500.0, "length_mm": 1500.0, "depth_mm": 450.0}

    # 2. Add custom types per category + validate > 0 mm
    stc.add_or_update_type(cat, "column", "C2", {"width_mm": 400, "depth_mm": 600})
    stc.add_or_update_type(cat, "beam", "B2", {"width_mm": 300, "height_mm": 600})
    assert len(cat["column"]) == 2 and len(cat["beam"]) == 2
    try:
        stc.add_or_update_type(cat, "slab", "S-BAD", {"thickness_mm": 0})
        assert False, "Expected ValueError for 0 mm thickness"
    except ValueError:
        pass

    # 3. Inheritance converts mm -> inches accurately for Revit CSV bus
    cols = [{"bf_id": "L1-C1-A1", "code": "C1", "grid": "A1", "width_in": 10.0, "depth_in": 10.0}]
    beams = [{"bf_id": "L1-B1-1", "code": "B1", "start_grid": "A1", "end_grid": "B1", "width_in": 10.0, "depth_in": 12.0}]
    slabs = [{"bf_id": "L1-S1-01", "code": "S1", "min_grid": "A1", "max_grid": "D4", "thickness_in": 6.0}]
    ftgs = [{"bf_id": "L1-F1-A1", "code": "F1", "grid": "A1", "width_in": 60.0, "depth_in": 60.0, "thickness_in": 18.0}]
    nc, nb, ns, nf = stc.apply_catalog_to_collections(cols, beams, slabs, ftgs, cat)
    assert abs(nc[0]["width_in"] - 300.0 / 25.4) < 1e-3 and abs(nc[0]["depth_in"] - 450.0 / 25.4) < 1e-3
    assert abs(nb[0]["width_in"] - 230.0 / 25.4) < 1e-3 and abs(nb[0]["depth_in"] - 450.0 / 25.4) < 1e-3
    assert abs(ns[0]["thickness_in"] - 150.0 / 25.4) < 1e-3
    assert abs(nf[0]["width_in"] - 1500.0 / 25.4) < 1e-3 and abs(nf[0]["thickness_in"] - 450.0 / 25.4) < 1e-3

    # 4. Tap-to-apply updates ONLY selected rows of matching category
    by_kind = {"col": nc + [{"bf_id": "L1-C1-B1", "code": "C1", "grid": "B1", "width_in": 11.811, "depth_in": 17.7165}]}
    updated, cnt = stc.apply_mark_to_selected(by_kind, ["col:L1-C1-B1"], "column", "C2", cat)
    assert cnt == 1
    assert updated["col"][0]["code"] == "C1"
    assert updated["col"][1]["code"] == "C2"
    assert abs(updated["col"][1]["width_in"] - 400.0 / 25.4) < 1e-3
    assert abs(updated["col"][1]["depth_in"] - 600.0 / 25.4) < 1e-3

    # 5. Vision prompt hint contains exact defined mm types
    hint = stc.build_prompt_type_hint(cat)
    assert "C1 (300x450 mm)" in hint and "C2 (400x600 mm)" in hint
    assert "B1 (230x450 mm)" in hint and "S1 (150 mm)" in hint and "F1 (1500x1500x450 mm)" in hint

    # 6. Persist & reload round-trip
    fd, tmp_path = tempfile.mkstemp(suffix=".json")
    os.close(fd)
    try:
        assert stc.save_catalog(cat, tmp_path)
        reloaded = stc.load_catalog(tmp_path)
        assert stc.get_type(reloaded, "column", "C2")["width_mm"] == 400.0
    finally:
        if os.path.isfile(tmp_path):
            os.remove(tmp_path)

    # 7. Remove type
    assert stc.remove_type(cat, "column", "C2") is True
    assert len(cat["column"]) == 1

    print("STRUCTURE_TYPE_CATALOG_TESTS_PASS (7/7)")


if __name__ == "__main__":
    run_tests()
