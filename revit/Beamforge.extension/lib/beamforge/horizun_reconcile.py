# -*- coding: utf-8 -*-
"""Revit-free arithmetic & rehearsal judgement for the Horizun "cannot lie" contract.

Adapted under the Apache License, Version 2.0 from:
  HorizunGroup/horizun-revit-mcp
  Copyright 2026 Horizun Group
  (src/Horizun.Revit/Core/Reconcile.cs & RehearsalRules.cs)

Zero Revit API dependency — unit-testable outside Revit.
IronPython 2.7 & CPython 3 compatible (no f-strings, no nonlocal).
"""
from __future__ import division
import math

FT3_TO_M3 = 0.0283168466
FT2_TO_M2 = 0.09290304
FT_TO_M = 0.3048
MM_PER_FT = 304.8


def to_m3(cubic_feet):
    return float(cubic_feet) * FT3_TO_M3


def to_m2(square_feet):
    return float(square_feet) * FT2_TO_M2


def to_m(feet):
    return float(feet) * FT_TO_M


def mm_to_ft(mm_val):
    return float(mm_val) / MM_PER_FT


def ft_to_mm(ft_val):
    return float(ft_val) * MM_PER_FT


def is_measurement(v):
    """True only for real finite numeric values (rejects bool, None, NaN, Inf)."""
    if v is None or isinstance(v, bool):
        return False
    try:
        fv = float(v)
    except Exception:
        return False
    return not (math.isnan(fv) or math.isinf(fv))


def compare(a, b, tolerance=0.01):
    """Compare two measurements of one quantity within relative tolerance (0.01 = 1%).

    Non-finite inputs return comparable=False, agree=False — never fabricates agreement.
    """
    if not is_measurement(a) or not is_measurement(b):
        return {
            "comparable": False,
            "agree": False,
            "difference": None,
            "differencePct": None,
        }
    fa = float(a)
    fb = float(b)
    biggest = max(abs(fa), abs(fb))
    delta = abs(fa - fb)
    rel = (delta / biggest) if biggest > 1e-9 else 0.0
    return {
        "comparable": True,
        "agree": (rel <= float(tolerance)),
        "difference": round(delta, 4),
        "differencePct": round(rel * 100.0, 1),
    }


def measured(intended, actual):
    """Both counts must be non-negative (never accept the -1 'never reported' sentinel)."""
    try:
        return int(intended) >= 0 and int(actual) >= 0
    except Exception:
        return False


def verified(intended, actual):
    """Intent is never evidence: counts pass only when measured and exactly equal."""
    return measured(intended, actual) and int(intended) == int(actual)


def verified_work(requested, intended, actual):
    """A request for n > 0 items cannot pass on an empty 0 == 0 checklist."""
    return verified(intended, actual) and not (int(requested) > 0 and int(intended) == 0)


class RehearsalChanges(object):
    """Net DocumentChanged delta folded across a dry-run TransactionGroup."""
    def __init__(self):
        self.created = set()
        self.deleted = set()
        self.modified = set()
        self.events = 0
        self.transactions = []

    def record(self, added=None, deleted=None, modified=None, transaction_names=None):
        self.events += 1
        for eid in (added or ()):
            i = int(eid)
            self.created.add(i)
            self.deleted.discard(i)
            self.modified.discard(i)
        for eid in (deleted or ()):
            i = int(eid)
            # Created and deleted inside the same rehearsal => net zero change
            if i in self.created:
                self.created.discard(i)
                continue
            self.deleted.add(i)
            self.modified.discard(i)
        for eid in (modified or ()):
            i = int(eid)
            if i not in self.created and i not in self.deleted:
                self.modified.add(i)
        for tn in (transaction_names or ()):
            if len(self.transactions) < 50:
                self.transactions.append(str(tn))


def judge_rehearsal(group_rolled_back, changes, present_fn):
    """Judge whether a dry-run rehearsal truly rolled back via fresh re-reads.

    present_fn(id) returns True (exists), False (absent), or None (unreadable).
    """
    unknown = 0
    created_still_present = []
    deleted_still_missing = []

    for eid in sorted(changes.created):
        p = present_fn(eid)
        if p is None:
            unknown += 1
        elif p is True:
            created_still_present.append(eid)

    for eid in sorted(changes.deleted):
        p = present_fn(eid)
        if p is None:
            unknown += 1
        elif p is False:
            deleted_still_missing.append(eid)

    ok = (
        bool(group_rolled_back)
        and unknown == 0
        and len(created_still_present) == 0
        and len(deleted_still_missing) == 0
    )
    if not group_rolled_back:
        note = "The rehearsal group did NOT confirm rollback — treat run as a real write until inspected."
    elif unknown > 0:
        note = "{0} id(s) could not be re-read after rollback; rollback is NOT verified.".format(unknown)
    elif created_still_present:
        note = "{0} element(s) created during rehearsal remain in model after rollback.".format(len(created_still_present))
    elif deleted_still_missing:
        note = "{0} element(s) deleted during rehearsal did not return after rollback.".format(len(deleted_still_missing))
    else:
        note = "Rolled back and re-read: every created id is gone and every deleted id is back."

    return {
        "rolledBackVerified": ok,
        "createdStillPresent": created_still_present,
        "deletedStillMissing": deleted_still_missing,
        "unknownCount": unknown,
        "note": note,
        "netCounts": {
            "created": len(changes.created),
            "deleted": len(changes.deleted),
            "modified": len(changes.modified),
            "events": changes.events,
        },
    }
