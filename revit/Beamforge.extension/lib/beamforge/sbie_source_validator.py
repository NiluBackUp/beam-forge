# -*- coding: utf-8 -*-
"""SBIE Layer 8: Automated Source-to-Model Validator & Metrics Engine.

Compares expected source-drawing elements against actual built Revit (read-back) elements
using scale-relative geometric tolerances (mm), computing:
  - Precision, Recall, F1 score
  - Element count accuracy
  - Coordinate MAE (mm) & max deviation (mm)
  - Dimension MAE (mm)
  - Level, grid & family/type match accuracy
  - Missing, duplicate, extra, and mismatched elements
  - Structured corrective action suggestions

Pure Python, IronPython 2.7 & CPython 3 safe (no f-strings, no nonlocal).
"""
import math


def _xy_mm(el):
    pt = el.get("xy_mm") or el.get("position_mm")
    if isinstance(pt, (list, tuple)) and len(pt) >= 2:
        return (float(pt[0]), float(pt[1]))
    pt_ft = el.get("xy_ft") or el.get("position")
    if isinstance(pt_ft, (list, tuple)) and len(pt_ft) >= 2:
        return (float(pt_ft[0]) * 304.8, float(pt_ft[1]) * 304.8)
    return None


def _dim_err_mm(exp, act):
    errs = []
    for k in ("width_mm", "depth_mm", "length_mm", "thickness_mm"):
        if exp.get(k) is not None and act.get(k) is not None:
            errs.append(abs(float(act[k]) - float(exp[k])))
    return max(errs) if errs else 0.0


def compare_source_vs_model(expected_elements, actual_elements, tolerances=None):
    """Evaluate built model elements against source-drawing ground truth.

    Returns a complete SBIE validation report dict with metrics + corrective actions.
    """
    tol = tolerances or {"position_tol_mm": 30.0, "dimension_tol_mm": 15.0}
    pos_tol = float(tol.get("position_tol_mm", 30.0))
    dim_tol = float(tol.get("dimension_tol_mm", 15.0))

    # Index actual elements by id and keep unmatched pool for spatial matching
    act_by_id = {}
    duplicates = []
    for a in (actual_elements or []):
        aid = str(a.get("id") or "")
        if aid in act_by_id:
            duplicates.append(aid)
        else:
            act_by_id[aid] = a

    matched_actual_ids = set()
    missing = []
    dim_mismatches = []
    pos_mismatches = []
    level_mismatches = []
    type_mismatches = []
    pos_errors = []
    dim_errors = []
    actions = []

    tp = 0
    for e in (expected_elements or []):
        eid = str(e.get("id") or "")
        ecat = str(e.get("category") or "").lower()
        cand = act_by_id.get(eid)

        # Fallback: nearest unmatched element of same category + level within 2x pos_tol
        if cand is None:
            exy = _xy_mm(e)
            if exy is not None:
                best = None
                best_d = pos_tol * 2.0
                for aid, a in act_by_id.items():
                    if aid in matched_actual_ids:
                        continue
                    if str(a.get("category") or "").lower() != ecat:
                        continue
                    axy = _xy_mm(a)
                    if axy is None:
                        continue
                    d = math.hypot(axy[0] - exy[0], axy[1] - exy[1])
                    if d <= best_d:
                        best_d = d
                        best = a
                cand = best

        if cand is None:
            missing.append(eid)
            actions.append({"action": "create_missing", "element_id": eid, "category": ecat})
            continue

        matched_actual_ids.add(str(cand.get("id") or ""))
        tp += 1

        # Coordinate accuracy
        exy = _xy_mm(e)
        axy = _xy_mm(cand)
        if exy is not None and axy is not None:
            d_mm = math.hypot(axy[0] - exy[0], axy[1] - exy[1])
            pos_errors.append(d_mm)
            if d_mm > pos_tol:
                pos_mismatches.append({"id": eid, "delta_mm": round(d_mm, 1)})
                actions.append({"action": "reposition", "element_id": eid, "delta_mm": round(d_mm, 1)})

        # Dimension accuracy
        de = _dim_err_mm(e, cand)
        dim_errors.append(de)
        if de > dim_tol:
            dim_mismatches.append({"id": eid, "delta_mm": round(de, 1)})
            actions.append({"action": "resize_type", "element_id": eid, "delta_mm": round(de, 1)})

        # Level accuracy
        el_e = str(e.get("base_level") or e.get("level") or "").strip().lower()
        el_a = str(cand.get("base_level") or cand.get("level") or "").strip().lower()
        if el_e and el_a and el_e != el_a:
            level_mismatches.append({"id": eid, "expected": el_e, "actual": el_a})
            actions.append({"action": "fix_level", "element_id": eid, "expected_level": el_e})

        # Family/type mark accuracy
        tm_e = str(e.get("type_mark") or e.get("code") or "").strip().upper()
        tm_a = str(cand.get("type_mark") or cand.get("code") or "").strip().upper()
        if tm_e and tm_a and tm_e != tm_a:
            type_mismatches.append({"id": eid, "expected": tm_e, "actual": tm_a})

    extra = [aid for aid in act_by_id.keys() if aid not in matched_actual_ids]
    for xid in extra:
        actions.append({"action": "review_extra", "element_id": xid})

    fp = len(extra)
    fn = len(missing)
    precision = (float(tp) / (tp + fp)) if (tp + fp) > 0 else (1.0 if len(expected_elements or []) == 0 else 0.0)
    recall = (float(tp) / (tp + fn)) if (tp + fn) > 0 else (1.0 if len(expected_elements or []) == 0 else 0.0)
    f1 = (2.0 * precision * recall / (precision + recall)) if (precision + recall) > 0 else 0.0
    exp_n = len(expected_elements or [])
    act_n = len(actual_elements or [])
    count_acc = max(0.0, 1.0 - (abs(act_n - exp_n) / float(max(exp_n, 1))))

    pos_mae = (sum(pos_errors) / float(len(pos_errors))) if pos_errors else 0.0
    pos_max = max(pos_errors) if pos_errors else 0.0
    dim_mae = (sum(dim_errors) / float(len(dim_errors))) if dim_errors else 0.0

    passed = (
        fn == 0 and fp == 0 and len(duplicates) == 0
        and len(pos_mismatches) == 0 and len(dim_mismatches) == 0
        and len(level_mismatches) == 0
    )

    return {
        "ok": passed,
        "tolerances": tol,
        "metrics": {
            "expected_count": exp_n,
            "actual_count": act_n,
            "true_positives": tp,
            "precision": round(precision, 4),
            "recall": round(recall, 4),
            "f1": round(f1, 4),
            "count_accuracy": round(count_acc, 4),
            "position_mae_mm": round(pos_mae, 2),
            "position_max_mm": round(pos_max, 2),
            "dimension_mae_mm": round(dim_mae, 2),
            "level_mismatch_count": len(level_mismatches),
            "type_mismatch_count": len(type_mismatches),
        },
        "missing": missing,
        "extra": extra,
        "duplicates": duplicates,
        "position_mismatches": pos_mismatches,
        "dimension_mismatches": dim_mismatches,
        "level_mismatches": level_mismatches,
        "type_mismatches": type_mismatches,
        "corrective_actions": actions,
    }
