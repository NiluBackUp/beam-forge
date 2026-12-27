# -*- coding: utf-8 -*-
"""Horizun "cannot lie" Guard & Single-Use Rehearsal Token Store for Beamforge.

Adapted under the Apache License, Version 2.0 from:
  HorizunGroup/horizun-revit-mcp
  Copyright 2026 Horizun Group
  (src/Horizun.Revit/Core/Guard.cs)

Enforces:
  - SilentRollbackException when Revit rolls back without throwing
  - Pre-write request validation (family type, level, finite coordinates, duplicates, upper footings)
  - Single-use expiring confirmation tokens binding tool + args SHA-256 + document identity
  - Non-suppressing warning collection & honest read-back verification

IronPython 2.7 & CPython 3 safe (no f-strings, no nonlocal).
"""
from __future__ import division
import hashlib
import json
import math
import time
import uuid

from beamforge import horizun_reconcile as hrec

try:
    from Autodesk.Revit.DB import TransactionStatus
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False
    TransactionStatus = None


class SilentRollbackException(RuntimeError):
    """Raised when Revit rolled a transaction back without throwing an exception."""
    def __init__(self, what, status):
        self.status = status
        msg = (
            "'{0}' did not commit: Revit returned {1}. Nothing was written. "
            "Retry in smaller batches to isolate the failing element."
        ).format(what, status)
        super(SilentRollbackException, self).__init__(msg)


def _is_committed(status):
    if HAS_REVIT and TransactionStatus is not None:
        return status == TransactionStatus.Committed
    return str(status).lower().endswith("committed")


def _is_rolled_back(status):
    if HAS_REVIT and TransactionStatus is not None:
        return status == TransactionStatus.RolledBack
    return str(status).lower().endswith("rolledback")


def guard_commit(tx, what):
    """Commit Transaction/SubTransaction and prove TransactionStatus == Committed."""
    status = tx.Commit()
    if not _is_committed(status):
        raise SilentRollbackException(what, status)
    return status


def guard_assimilate(tg, what):
    """Assimilate TransactionGroup and prove TransactionStatus == Committed."""
    status = tg.Assimilate()
    if not _is_committed(status):
        raise SilentRollbackException(what, status)
    return status


def guard_rollback(tx_or_group):
    """Roll back and REPORT the actual status Revit returned — never assume."""
    status = tx_or_group.RollBack()
    return {
        "confirmed": _is_rolled_back(status),
        "status": str(status),
    }


def verify_write(what, intended, actual):
    """Verify a write landed by comparing intended count against post-commit read-back count."""
    meas = hrec.measured(intended, actual)
    ok = hrec.verified(intended, actual)
    note = None
    if not ok:
        if not meas:
            note = "UNMEASURED: intended={0}, actual={1}. Never reported is NOT a pass.".format(intended, actual)
        else:
            note = "MISMATCH: asked for {0}, model reports {1}. Do not treat as done.".format(intended, actual)
    return {
        "what": str(what),
        "intended": int(intended),
        "actual": int(actual),
        "measured": meas,
        "verified": ok,
        "note": note,
    }


def verify_requested(what, requested, intended, actual):
    """Verify work was actually requested, compared, AND matched after commit."""
    blk = verify_write(what, intended, actual)
    blk["requested"] = int(requested)
    if not hrec.verified_work(requested, intended, actual) and hrec.verified(intended, actual):
        blk["verified"] = False
        blk["measured"] = False
        blk["note"] = "NOTHING COMPARED: {0} item(s) requested and none reached read-back comparison.".format(requested)
    return blk


def reconcile_quantity(quantity, source_a, a, source_b, b, unit, tolerance=0.01):
    """Report BOTH measurements when two sources disagree — never quietly pick one."""
    cmp = hrec.compare(a, b, tolerance=tolerance)
    return {
        "quantity": str(quantity),
        "unit": str(unit),
        "sourceA": {"name": str(source_a), "value": round(float(a), 4) if hrec.is_measurement(a) else None},
        "sourceB": {"name": str(source_b), "value": round(float(b), 4) if hrec.is_measurement(b) else None},
        "comparable": cmp["comparable"],
        "agree": cmp["agree"],
        "difference": cmp["difference"],
        "differencePct": cmp["differencePct"],
    }


def args_digest(tool_name, args, doc_id=""):
    """Deterministic SHA-256 fingerprint binding a rehearsal token to exact tool + args + document."""
    clean = dict((k, v) for k, v in (args or {}).items() if k not in ("confirmation_token", "dry_run"))
    blob = json.dumps({"tool": str(tool_name), "doc": str(doc_id or ""), "args": clean}, sort_keys=True)
    return hashlib.sha256(blob.encode("utf-8")).hexdigest()


class RehearsalTokenStore(object):
    """Single-use expiring confirmation token registry (default TTL = 300 s)."""
    def __init__(self, ttl_sec=300.0):
        self.ttl_sec = float(ttl_sec)
        self._tokens = {}

    def issue(self, tool_name, args, doc_id=""):
        token = "bf_tok_" + uuid.uuid4().hex[:16]
        self._tokens[token] = {
            "digest": args_digest(tool_name, args, doc_id),
            "expiresAt": time.time() + self.ttl_sec,
            "used": False,
        }
        return token

    def consume(self, token, tool_name, args, doc_id=""):
        """Validate & consume a single-use token. Returns (ok, reason)."""
        rec = self._tokens.get(str(token or ""))
        if rec is None:
            return False, "TOKEN_NOT_FOUND: run dry_run=true rehearsal first to obtain a confirmation token."
        if rec["used"]:
            return False, "TOKEN_ALREADY_USED: single-use token cannot be replayed. Re-run rehearsal."
        if time.time() > rec["expiresAt"]:
            return False, "TOKEN_EXPIRED: rehearsal token expired. Re-run rehearsal."
        expected = args_digest(tool_name, args, doc_id)
        if rec["digest"] != expected:
            return False, "STALE_PLAN: arguments or document changed since rehearsal. Re-run rehearsal."
        rec["used"] = True
        return True, None


def validate_pre_write_items(
    category,
    items,
    available_levels,
    available_types=None,
    existing_keys=None,
    lowest_level_name=None,
):
    """Deterministic pre-write Guard checks BEFORE any Revit Transaction starts.

    Checks: level exists, family type exists (when provided), finite valid coordinates,
    duplicate detection, zero-length geometry, and zero upper-floor footings.
    Returns dict: {"ok": bool, "validItems": list, "rejected": list, "warnings": list}
    """
    lv_set = set(str(x).strip().lower() for x in (available_levels or []))
    type_set = set(str(x).strip().lower() for x in (available_types or [])) if available_types else None
    seen = set(existing_keys or ())
    valid_items = []
    rejected = []
    warnings = []
    low_key = str(lowest_level_name or "").strip().lower()

    for idx, it in enumerate(items or []):
        bid = str(it.get("bf_id") or it.get("id") or ("{0}_{1}".format(category, idx + 1)))
        lv_nm = str(it.get("level") or it.get("base_level") or "").strip()
        if lv_set and lv_nm.lower() not in lv_set:
            rejected.append({"bfId": bid, "code": "INVALID_LEVEL", "reason": "Level '{0}' not found in Revit.".format(lv_nm)})
            continue

        if category == "foundation" and low_key and lv_nm.lower() != low_key:
            rejected.append({"bfId": bid, "code": "UPPER_FLOOR_FOOTING_BLOCKED", "reason": "Footings allowed only on lowest level '{0}', got '{1}'.".format(lowest_level_name, lv_nm)})
            continue

        if type_set is not None:
            tname = str(it.get("type_name") or it.get("family_choice") or "").strip()
            if tname and not tname.lower().startswith("auto") and tname.lower() not in type_set:
                rejected.append({"bfId": bid, "code": "MISSING_FAMILY_TYPE", "reason": "Type '{0}' is not loaded in Revit.".format(tname)})
                continue

        # Validate coordinates if numeric point fields present
        bad_coord = False
        for ck in ("x", "y", "z"):
            if ck in it and it[ck] is not None and not hrec.is_measurement(it[ck]):
                bad_coord = True
        for pk in ("centerFt", "startFt", "endFt"):
            pt = it.get(pk)
            if isinstance(pt, dict):
                if not hrec.is_measurement(pt.get("x")) or not hrec.is_measurement(pt.get("y")):
                    bad_coord = True
        if bad_coord:
            rejected.append({"bfId": bid, "code": "INVALID_COORDS", "reason": "Non-finite or invalid coordinates."})
            continue

        # Zero-length check for linear elements (beams/walls)
        if isinstance(it.get("startFt"), dict) and isinstance(it.get("endFt"), dict):
            dx = float(it["endFt"]["x"]) - float(it["startFt"]["x"])
            dy = float(it["endFt"]["y"]) - float(it["startFt"]["y"])
            if math.sqrt(dx * dx + dy * dy) < 0.05:
                rejected.append({"bfId": bid, "code": "ZERO_LENGTH", "reason": "Segment length < 0.05 ft."})
                continue

        # Duplicate guard (idempotency!)
        dup_key = "{0}:{1}:{2}".format(category, lv_nm.lower(), str(it.get("grid") or "{0}->{1}".format(it.get("start_grid", ""), it.get("end_grid", ""))).upper())
        if dup_key in seen:
            warnings.append("Skipped duplicate {0} '{1}' ({2}).".format(category, bid, dup_key))
            continue
        seen.add(dup_key)
        valid_items.append(it)

    return {
        "ok": len(rejected) == 0,
        "validItems": valid_items,
        "rejected": rejected,
        "warnings": warnings,
    }
