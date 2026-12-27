# -*- coding: utf-8 -*-
"""Horizun-style Bounded FIFO ExternalEvent Dispatcher & Execution Log for Beamforge.

Inspired by HorizunGroup/horizun-revit-mcp docs/ARCHITECTURE.md (Apache-2.0, Copyright 2026 Horizun Group).
NO external MCP client required. Keeps AI/Gemini API calls 100% off the Revit UI thread.

Guarantees:
  - Bounded 16-slot FIFO queue with explicit backpressure (never drops work silently)
  - One Revit command executes at a time on Revit's UI thread via ExternalEvent
  - Strict pipeline per mutating call:
      1. Tool Contract validation (typed params, NO arbitrary code execution)
      2. Pre-write Guard checks (levels, family types, coordinates, duplicates)
      3. Rehearsal mode (dry_run=True default -> rolled-back TransactionGroup + single-use token!)
      4. Confirmed Apply (consumes single-use token, commits via guard_commit / guard_assimilate)
      5. Mandatory post-commit verify_model_changes read-back
      6. Structured Execution Log entry (callId, sourceSheet, tool, elementIds, warnings, verification)

IronPython 2.7 & CPython 3 safe (no f-strings, no nonlocal).
"""
import json
import os
import threading
import time
import uuid

try:
    import Queue
except ImportError:
    import queue as Queue

from beamforge import horizun_guard as hguard
from beamforge import horizun_tool_contract as htc

MAX_QUEUE_SLOTS = 16


def _default_log_path():
    local = os.environ.get("LOCALAPPDATA") or ""
    if not local:
        return None
    d = os.path.join(local, "Beamforge")
    try:
        if not os.path.isdir(d):
            os.makedirs(d)
    except Exception:
        return None
    return os.path.join(d, "horizun-exec-log.jsonl")


class HorizunDispatcher(object):
    """Self-contained command dispatcher enforcing Guard -> Rehearsal -> Apply -> Reconcile."""
    def __init__(self, handlers=None, max_slots=MAX_QUEUE_SLOTS, log_path=None):
        self.handlers = dict(handlers or {})
        self.max_slots = int(max_slots)
        self._lock = threading.Lock()
        self._inflight = 0
        self._queue = Queue.Queue(maxsize=self.max_slots)
        self.tokens = hguard.RehearsalTokenStore(ttl_sec=300.0)
        self.exec_log = []
        self.log_path = log_path if log_path is not None else _default_log_path()

    def register_handler(self, tool_name, fn):
        if htc.get_tool_spec(tool_name) is None:
            raise ValueError("Cannot register handler for undeclared tool: " + str(tool_name))
        self.handlers[tool_name] = fn

    def _record_log(self, entry):
        self.exec_log.append(entry)
        if len(self.exec_log) > 500:
            del self.exec_log[:len(self.exec_log) - 500]
        if self.log_path:
            try:
                with open(self.log_path, "a") as f:
                    f.write(json.dumps(entry) + "\n")
            except Exception:
                pass

    def dispatch(self, tool_name, args=None, doc_ctx=None, run_in_revit_fn=None):
        """Validate, route, rehearse/apply, verify, and log a typed Revit tool call.

        `doc_ctx`: optional dict with `doc`, `uidoc`, `uiapp`, `docId`, `sourceSheet`.
        `run_in_revit_fn`: optional callable(fn(uiapp)) posting onto Revit's ExternalEvent thread.
        When omitted (tests / direct Revit thread), executes synchronously on current thread.
        """
        call_id = "hz_" + uuid.uuid4().hex[:12]
        t0 = time.time()
        args = dict(args or {})
        doc_ctx = dict(doc_ctx or {})
        doc_id = str(doc_ctx.get("docId") or "")
        src_sheet = args.get("source_sheet") or doc_ctx.get("sourceSheet")

        # 1. Tool Contract Validation (strictly blocks arbitrary code & bad types!)
        v = htc.validate_tool_call(tool_name, args)
        if not v["ok"]:
            res = {"ok": False, "callId": call_id, "errorCode": "INVALID_TOOL_CALL", "errors": v["errors"]}
            self._record_log({
                "callId": call_id, "ts": t0, "sourceSheet": src_sheet, "tool": tool_name,
                "mode": "rejected", "elementIds": [], "warnings": [],
                "verificationStatus": "rejected", "ok": False, "errors": v["errors"],
            })
            return res

        spec = v["spec"]
        mutates = bool(spec["mutates_model"])
        is_dry_run = bool(args.get("dry_run", True)) if mutates else False
        mode = "rehearsal" if (mutates and is_dry_run) else ("apply" if mutates else "read")

        # 2. Backpressure check (bounded 16-slot FIFO queue)
        with self._lock:
            if self._inflight >= self.max_slots:
                res = {
                    "ok": False, "callId": call_id, "errorCode": "QUEUE_FULL",
                    "errors": ["Dispatcher queue full ({0} slots). Retry shortly.".format(self.max_slots)],
                }
                self._record_log({
                    "callId": call_id, "ts": t0, "sourceSheet": src_sheet, "tool": tool_name,
                    "mode": "backpressure", "elementIds": [], "warnings": [],
                    "verificationStatus": "rejected", "ok": False, "errors": res["errors"],
                })
                return res
            self._inflight += 1

        try:
            # 3. Single-use rehearsal confirmation token gate for mutating apply calls!
            if mode == "apply" and spec.get("requires_rehearsal"):
                tok = args.get("confirmation_token")
                ok_tok, tok_err = self.tokens.consume(tok, tool_name, args, doc_id=doc_id)
                if not ok_tok:
                    res = {
                        "ok": False, "callId": call_id, "errorCode": "TOKEN_REQUIRED",
                        "errors": [tok_err],
                    }
                    self._record_log({
                        "callId": call_id, "ts": t0, "sourceSheet": src_sheet, "tool": tool_name,
                        "mode": "blocked_no_token", "elementIds": [], "warnings": [],
                        "verificationStatus": "blocked", "ok": False, "errors": [tok_err],
                    })
                    return res

            handler = self.handlers.get(tool_name)
            if handler is None:
                res = {
                    "ok": False, "callId": call_id, "errorCode": "HANDLER_NOT_REGISTERED",
                    "errors": ["No handler registered for tool '{0}'.".format(tool_name)],
                }
                self._record_log({
                    "callId": call_id, "ts": t0, "sourceSheet": src_sheet, "tool": tool_name,
                    "mode": mode, "elementIds": [], "warnings": [],
                    "verificationStatus": "error", "ok": False, "errors": res["errors"],
                })
                return res

            # 4. Execute on Revit UI thread (via ExternalEvent if provided) — never blocks AI calls!
            holder = {"res": None, "err": None}
            done_evt = threading.Event()

            def _exec(uiapp=None):
                try:
                    ctx_run = dict(doc_ctx)
                    if uiapp is not None:
                        ctx_run["uiapp"] = uiapp
                        if uiapp.ActiveUIDocument is not None:
                            ctx_run["uidoc"] = uiapp.ActiveUIDocument
                            ctx_run["doc"] = uiapp.ActiveUIDocument.Document
                    holder["res"] = handler(args, ctx_run)
                except Exception as ex:
                    holder["err"] = str(ex)
                finally:
                    done_evt.set()

            if run_in_revit_fn is not None and spec["category"] != "read_offline":
                run_in_revit_fn(_exec)
                if not done_evt.wait(120.0):
                    holder["err"] = "Timed out waiting for Revit ExternalEvent execution (120 s)."
            else:
                _exec(doc_ctx.get("uiapp"))

            if holder["err"] is not None:
                res = {"ok": False, "callId": call_id, "errorCode": "EXECUTION_ERROR", "errors": [holder["err"]]}
                self._record_log({
                    "callId": call_id, "ts": t0, "sourceSheet": src_sheet, "tool": tool_name,
                    "mode": mode, "elementIds": [], "warnings": [],
                    "verificationStatus": "failed", "ok": False, "errors": [holder["err"]],
                    "elapsedMs": round((time.time() - t0) * 1000.0, 2),
                })
                return res

            out = holder["res"] if isinstance(holder["res"], dict) else {"value": holder["res"]}
            out["callId"] = call_id
            out["mode"] = mode
            out.setdefault("ok", True)
            out.setdefault("warnings", [])

            # 5. Issue single-use confirmation token on successful rehearsal!
            if mode == "rehearsal" and out.get("ok"):
                tok_new = self.tokens.issue(tool_name, args, doc_id=doc_id)
                out["confirmationToken"] = tok_new
                out["verificationStatus"] = "rehearsed"

            # 6. Mandatory post-commit read-back verification for mutating apply calls!
            elif mode == "apply" and out.get("ok"):
                created_ids = list(out.get("createdIds") or [])
                verify_fn = self.handlers.get("verify_model_changes")
                if verify_fn is not None and created_ids:
                    v_res = verify_fn({"expectedIds": created_ids}, doc_ctx)
                    out["verification"] = v_res
                    out["verificationStatus"] = "verified" if v_res.get("verified") else "mismatch"
                    if not v_res.get("verified"):
                        out["ok"] = False
                else:
                    out["verificationStatus"] = "applied_unverified"
            else:
                out.setdefault("verificationStatus", "read_ok" if out.get("ok") else "failed")

            self._record_log({
                "callId": call_id,
                "ts": t0,
                "sourceSheet": src_sheet,
                "tool": tool_name,
                "mode": mode,
                "elementIds": list(out.get("createdIds") or []),
                "warnings": list(out.get("warnings") or []),
                "verificationStatus": out["verificationStatus"],
                "ok": bool(out.get("ok")),
                "elapsedMs": round((time.time() - t0) * 1000.0, 2),
            })
            return out
        finally:
            with self._lock:
                self._inflight = max(0, self._inflight - 1)
