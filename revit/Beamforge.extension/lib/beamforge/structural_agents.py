# -*- coding: utf-8 -*-
"""Beamforge Multi-Agent Structural BIM Orchestra (Horizun Architecture, Zero External MCP).

7 specialized modular agents sharing ONE canonical project model (Building Model v2.0),
calling ONLY typed predefined tools through HorizunDispatcher (NEVER arbitrary AI Python!):

  1. DrawingReaderAgent       — PDF/DWG/DXF extraction, measured vs AI-interpreted provenance
  2. StructuralPlanningAgent  — deterministic DAG dependency planner:
                                  Levels & Grids -> Foundation -> Column -> Beam -> Slab -> QA
  3. FoundationModelingAgent  — rehearsed/verified isolated foundations (F1)
  4. ColumnModelingAgent      — rehearsed/verified columns (C1) — BLOCKED until Foundations verified!
  5. BeamModelingAgent        — rehearsed/verified beams (B1) — BLOCKED until Columns verified!
  6. SlabModelingAgent        — rehearsed/verified slabs (S1) — BLOCKED until Beams verified!
  7. BeamQAAgent              — alignment check, read-back verify_model_changes, clash/warning report

IronPython 2.7 & CPython 3 safe (no f-strings, no nonlocal).
"""
from beamforge import structural_bridge

DEPENDENCY_CHAIN = ("foundation", "column", "beam", "slab")


class BaseAgent(object):
    name = "BaseAgent"

    def __init__(self, dispatcher):
        self.dispatcher = dispatcher

    def call_tool(self, tool_name, args=None, doc_ctx=None, run_in_revit_fn=None):
        return self.dispatcher.dispatch(tool_name, args=args, doc_ctx=doc_ctx, run_in_revit_fn=run_in_revit_fn)


class DrawingReaderAgent(BaseAgent):
    name = "DrawingReaderAgent"

    def run(self, sources, doc_ctx=None):
        return self.call_tool("read_drawing_data", {"sources": list(sources or []), "includeCadJson": True}, doc_ctx=doc_ctx)


class StructuralPlanningAgent(BaseAgent):
    name = "StructuralPlanningAgent"

    def build_plan(self, model_elements):
        """Deterministic DAG execution plan enforcing Foundation -> Column -> Beam -> Slab."""
        stages = []
        upstream = []
        mapping = (
            ("foundation", "create_foundations", model_elements.get("footings") or []),
            ("column", "create_structural_column", model_elements.get("columns") or []),
            ("beam", "create_structural_beams", model_elements.get("beams") or []),
            ("slab", "create_structural_floor", model_elements.get("slabs") or []),
        )
        for stage_key, tool_name, items in mapping:
            stages.append({
                "stage": stage_key,
                "tool": tool_name,
                "dependsOn": list(upstream),
                "count": len(items),
                "items": list(items),
                "verified": False,
                "createdIds": [],
            })
            upstream = [stage_key]
        return {
            "order": list(DEPENDENCY_CHAIN),
            "stages": stages,
        }


class _CategoryModelingAgent(BaseAgent):
    stage_key = ""
    tool_name = ""

    def run_stage(self, stage, verified_stages, doc_ctx=None, run_in_revit_fn=None, apply_changes=False):
        # Hard dependency gate: refuse downstream execution unless ALL upstream stages are verified!
        missing_deps = [d for d in (stage.get("dependsOn") or []) if d not in verified_stages]
        if missing_deps:
            return {
                "ok": False,
                "agent": self.name,
                "stage": self.stage_key,
                "errorCode": "DEPENDENCY_NOT_VERIFIED",
                "errors": ["Blocked '{0}': upstream stage(s) not yet verified: {1}".format(
                    self.stage_key, ", ".join(missing_deps)
                )],
            }

        items = stage.get("items") or []
        if not items:
            stage["verified"] = True
            return {"ok": True, "agent": self.name, "stage": self.stage_key, "skippedEmpty": True, "createdIds": []}

        # Step 1: Mandatory Rehearsal (dry_run=True -> rolled-back TransactionGroup + single-use token!)
        reh = self.call_tool(
            self.tool_name,
            {"items": items, "dry_run": True},
            doc_ctx=doc_ctx,
            run_in_revit_fn=run_in_revit_fn,
        )
        if not reh.get("ok"):
            return {"ok": False, "agent": self.name, "stage": self.stage_key, "phase": "rehearsal", "detail": reh}

        if not apply_changes:
            return {"ok": True, "agent": self.name, "stage": self.stage_key, "phase": "rehearsal_only", "detail": reh}

        # Step 2: Confirmed Apply consuming the single-use rehearsal token!
        token = reh.get("confirmationToken")
        app = self.call_tool(
            self.tool_name,
            {"items": items, "dry_run": False, "confirmation_token": token},
            doc_ctx=doc_ctx,
            run_in_revit_fn=run_in_revit_fn,
        )
        if app.get("ok") and app.get("verificationStatus") == "verified":
            stage["verified"] = True
            stage["createdIds"] = list(app.get("createdIds") or [])
        return {
            "ok": bool(app.get("ok")),
            "agent": self.name,
            "stage": self.stage_key,
            "phase": "apply",
            "createdIds": list(app.get("createdIds") or []),
            "verificationStatus": app.get("verificationStatus"),
            "detail": app,
        }


class FoundationModelingAgent(_CategoryModelingAgent):
    name = "FoundationModelingAgent"
    stage_key = "foundation"
    tool_name = "create_foundations"


class ColumnModelingAgent(_CategoryModelingAgent):
    name = "ColumnModelingAgent"
    stage_key = "column"
    tool_name = "create_structural_column"


class BeamModelingAgent(_CategoryModelingAgent):
    name = "BeamModelingAgent"
    stage_key = "beam"
    tool_name = "create_structural_beams"


class SlabModelingAgent(_CategoryModelingAgent):
    name = "SlabModelingAgent"
    stage_key = "slab"
    tool_name = "create_structural_floor"


class BeamQAAgent(BaseAgent):
    name = "BeamQAAgent"

    def run(self, created_ids, doc_ctx=None, run_in_revit_fn=None):
        align = self.call_tool("create_element_alignment", {"toleranceFt": 0.5}, doc_ctx=doc_ctx, run_in_revit_fn=run_in_revit_fn)
        verify = self.call_tool("verify_model_changes", {"expectedIds": list(created_ids or [])}, doc_ctx=doc_ctx, run_in_revit_fn=run_in_revit_fn)
        return {
            "ok": bool(align.get("ok")) and bool(verify.get("verified")),
            "agent": self.name,
            "alignment": align,
            "verification": verify,
        }


class MultiAgentOrchestrator(object):
    """Coordinates all 7 agents through HorizunDispatcher (rehearsal first, then verified apply)."""
    def __init__(self, dispatcher):
        self.dispatcher = dispatcher
        self.reader = DrawingReaderAgent(dispatcher)
        self.planner = StructuralPlanningAgent(dispatcher)
        self.agents = {
            "foundation": FoundationModelingAgent(dispatcher),
            "column": ColumnModelingAgent(dispatcher),
            "beam": BeamModelingAgent(dispatcher),
            "slab": SlabModelingAgent(dispatcher),
        }
        self.qa = BeamQAAgent(dispatcher)

    def execute_pipeline(self, sources, model_elements, doc_ctx=None, run_in_revit_fn=None, apply_changes=False):
        read_res = self.reader.run(sources, doc_ctx=doc_ctx)
        plan = self.planner.build_plan(model_elements)
        verified_stages = set()
        stage_reports = []
        all_created = []

        for st in plan["stages"]:
            ag = self.agents[st["stage"]]
            sr = ag.run_stage(st, verified_stages, doc_ctx=doc_ctx, run_in_revit_fn=run_in_revit_fn, apply_changes=apply_changes)
            stage_reports.append(sr)
            if not sr.get("ok"):
                return {
                    "ok": False,
                    "stoppedAt": st["stage"],
                    "drawingRead": read_res,
                    "stageReports": stage_reports,
                    "qa": None,
                    "execLogCount": len(self.dispatcher.exec_log),
                }
            if (apply_changes and (st.get("verified") or sr.get("skippedEmpty"))) or ((not apply_changes) and sr.get("ok")):
                verified_stages.add(st["stage"])
                if apply_changes:
                    all_created.extend(sr.get("createdIds") or [])

        qa_res = None
        if apply_changes:
            qa_res = self.qa.run(all_created, doc_ctx=doc_ctx, run_in_revit_fn=run_in_revit_fn)
        return {
            "ok": True if not apply_changes else bool(qa_res and qa_res.get("ok")),
            "applied": bool(apply_changes),
            "drawingRead": read_res,
            "stageReports": stage_reports,
            "createdIds": all_created,
            "qa": qa_res,
            "execLogCount": len(self.dispatcher.exec_log),
        }
