# -*- coding: utf-8 -*-
"""Comprehensive tests for Horizun-style Reconcile, Guard, Tool Contract, Dispatcher & 7-Agent Orchestra."""
import math
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LIB = os.path.join(ROOT, "revit", "Beamforge.extension", "lib")
if LIB not in sys.path:
    sys.path.insert(0, LIB)

from beamforge import horizun_dispatcher as hdisp
from beamforge import horizun_guard as hguard
from beamforge import horizun_reconcile as hrec
from beamforge import horizun_tool_contract as htc
from beamforge import structural_agents as sa


def _make_mock_dispatcher():
    """In-memory mock Revit state proving Rehearsal -> Token -> Apply -> Read-Back without Revit open."""
    db = {}
    seq = [1000]
    levels = ["GROUND", "L1"]
    grids_x = [{"name": "A", "posFt": 0.0}]
    grids_y = [{"name": "1", "posFt": 0.0}]

    def _mk_create(cat):
        def _handler(args, ctx):
            pre = hguard.validate_pre_write_items(cat, args.get("items") or [], levels, lowest_level_name="GROUND")
            if not pre["validItems"] and pre["rejected"]:
                return {"ok": False, "errors": [str(r) for r in pre["rejected"]], "warnings": pre["warnings"]}
            if args.get("dry_run", True):
                ch = hrec.RehearsalChanges()
                sim_ids = [seq[0] + i + 1 for i in range(len(pre["validItems"]))]
                ch.record(added=sim_ids)
                verdict = hrec.judge_rehearsal(True, ch, lambda eid: False)
                return {"ok": verdict["rolledBackVerified"], "wouldCreate": len(sim_ids), "rehearsalVerdict": verdict, "warnings": pre["warnings"]}
            cids = []
            for it in pre["validItems"]:
                seq[0] += 1
                eid = seq[0]
                db[eid] = {"cat": cat, "item": it}
                cids.append(eid)
            return {"ok": True, "createdIds": cids, "warnings": pre["warnings"]}
        return _handler

    def _verify(args, ctx):
        exp = list(args.get("expectedIds") or [])
        present = [i for i in exp if i in db]
        chk = hguard.verify_requested("verify", len(exp), len(exp), len(present))
        return {"ok": chk["verified"], "verified": chk["verified"], "presentIds": present, "missingIds": [i for i in exp if i not in db], "warnings": []}

    handlers = {
        "read_drawing_data": lambda a, c: {"ok": True, "sources": len(a.get("sources") or []), "measuredFacts": [], "aiInterpretedFacts": [], "ambiguousItems": [], "warnings": []},
        "get_revit_levels": lambda a, c: {"ok": True, "levels": [{"name": n} for n in levels], "count": len(levels)},
        "get_revit_grids": lambda a, c: {"ok": True, "xGrids": grids_x, "yGrids": grids_y, "count": 2},
        "find_family_types": lambda a, c: {"ok": True, "types": [], "count": 0},
        "find_structural_family_types": lambda a, c: {"ok": True, "foundations": ["F1"], "columns": ["C1"], "beams": ["B1"], "walls": ["W1"], "floors": ["S1"]},
        "create_foundations": _mk_create("foundation"),
        "create_structural_column": _mk_create("column"),
        "create_structural_beams": _mk_create("beam"),
        "create_structural_floor": _mk_create("slab"),
        "create_element_alignment": lambda a, c: {"ok": True, "aligned": len(db), "offGrid": [], "warnings": []},
        "verify_model_changes": _verify,
    }
    return hdisp.HorizunDispatcher(handlers=handlers, max_slots=16, log_path=""), db


def run_tests():
    # 1. Reconcile "cannot lie" arithmetic
    assert hrec.is_measurement(10.0) and not hrec.is_measurement(float("nan")) and not hrec.is_measurement(float("inf"))
    assert not hrec.compare(float("nan"), 0.0)["agree"]
    assert not hrec.verified(-1, -1)
    assert not hrec.verified_work(5, 0, 0)
    assert hrec.verified_work(3, 3, 3)
    ch = hrec.RehearsalChanges()
    ch.record(added=[10, 11], deleted=[12])
    ch.record(deleted=[10])  # created+deleted inside run => net zero!
    assert ch.created == set([11]) and ch.deleted == set([12])
    assert hrec.judge_rehearsal(True, ch, lambda eid: False if eid == 11 else True)["rolledBackVerified"] is True
    assert hrec.judge_rehearsal(False, ch, lambda eid: False)["rolledBackVerified"] is False

    # 2. Tool contract & Gemini declarations (11 tools, rejects arbitrary code!)
    tools = htc.list_tools()
    assert len(tools) == 11, len(tools)
    decls = htc.export_gemini_function_declarations()
    assert len(decls) == 11
    assert not htc.validate_tool_call("exec_python", {"code": "print(1)"})["ok"]
    assert not htc.validate_tool_call("create_foundations", {"items": "not-a-list"})["ok"]

    # 3. Guard pre-write checks (upper-floor footing, invalid level, bad coords, duplicate)
    pre = hguard.validate_pre_write_items(
        "foundation",
        [
            {"bf_id": "F1", "level": "GROUND", "grid": "A1"},
            {"bf_id": "F1-DUP", "level": "GROUND", "grid": "A1"},
            {"bf_id": "F-UPPER", "level": "L1", "grid": "A1"},
            {"bf_id": "F-BADLV", "level": "MISSING", "grid": "A1"},
            {"bf_id": "F-NAN", "level": "GROUND", "grid": "B1", "x": float("nan")},
        ],
        ["GROUND", "L1"],
        lowest_level_name="GROUND",
    )
    assert len(pre["validItems"]) == 1 and len(pre["rejected"]) == 3 and len(pre["warnings"]) == 1, pre

    # 4. Dispatcher single-use token + replay refusal + read-back verification
    disp, db = _make_mock_dispatcher()
    ctx = {"docId": "proj_test", "sourceSheet": "S-F1"}
    no_tok = disp.dispatch("create_foundations", {"items": [{"bf_id": "F1", "level": "GROUND", "grid": "A1"}], "dry_run": False}, doc_ctx=ctx)
    assert not no_tok["ok"] and no_tok["errorCode"] == "TOKEN_REQUIRED"

    reh = disp.dispatch("create_foundations", {"items": [{"bf_id": "F1", "level": "GROUND", "grid": "A1"}], "dry_run": True}, doc_ctx=ctx)
    assert reh["ok"] and reh["confirmationToken"].startswith("bf_tok_") and len(db) == 0

    tok = reh["confirmationToken"]
    app = disp.dispatch("create_foundations", {"items": [{"bf_id": "F1", "level": "GROUND", "grid": "A1"}], "dry_run": False, "confirmation_token": tok}, doc_ctx=ctx)
    assert app["ok"] and app["verificationStatus"] == "verified" and len(db) == 1

    # Replay MUST fail!
    replay = disp.dispatch("create_foundations", {"items": [{"bf_id": "F1", "level": "GROUND", "grid": "A1"}], "dry_run": False, "confirmation_token": tok}, doc_ctx=ctx)
    assert not replay["ok"] and replay["errorCode"] == "TOKEN_REQUIRED"

    # 5. Full 7-Agent Orchestrator: rehearsal preview + live verified apply (Foundation -> Column -> Beam -> Slab -> QA)
    disp2, db2 = _make_mock_dispatcher()
    orch = sa.MultiAgentOrchestrator(disp2)
    elements = {
        "footings": [{"bf_id": "F1-A1", "level": "GROUND", "grid": "A1"}],
        "columns": [{"bf_id": "C1-A1", "level": "GROUND", "grid": "A1"}],
        "beams": [{"bf_id": "B1-1", "level": "L1", "start_grid": "A1", "end_grid": "B1"}],
        "slabs": [{"bf_id": "S1-1", "level": "L1", "min_grid": "A1", "max_grid": "B2"}],
    }
    dry = orch.execute_pipeline([{"fileName": "plan.dwg", "role": "floor_plan"}], elements, doc_ctx=ctx, apply_changes=False)
    assert dry["ok"] and len(db2) == 0 and len(dry["stageReports"]) == 4, dry

    live = orch.execute_pipeline([{"fileName": "plan.dwg", "role": "floor_plan"}], elements, doc_ctx=ctx, apply_changes=True)
    assert live["ok"] and len(db2) == 4 and live["qa"]["ok"] and len(live["createdIds"]) == 4, live

    # 6. Dependency gate MUST block Column agent if Foundation not yet verified!
    col_agent = sa.ColumnModelingAgent(disp2)
    blk = col_agent.run_stage({"stage": "column", "dependsOn": ["foundation"], "items": elements["columns"]}, set(), doc_ctx=ctx, apply_changes=True)
    assert not blk["ok"] and blk["errorCode"] == "DEPENDENCY_NOT_VERIFIED"

    print("HORIZUN_MULTI_AGENT_TESTS_PASS (6/6 groups, execLog=%d entries)" % len(disp2.exec_log))


if __name__ == "__main__":
    run_tests()
