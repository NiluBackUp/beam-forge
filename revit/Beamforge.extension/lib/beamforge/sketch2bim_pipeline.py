# -*- coding: utf-8 -*-
"""Sketch2BIM (arXiv:2510.20838) two-phase pipeline & clash-free opening solver for Beamforge.

Encapsulates the generalized rules from docs/guides/guide.md and
docs/guides/sketch2bim-2510-20838-guide.md so every PDF uploaded inside
pyRevit Beamforge follows the same deterministic, user-input-driven workflow:
  Phase 1 (A1-A4): Intake -> Domain Guard -> Locked Calibration -> J_final JSON
                   -> Validate (clearance + topology) -> Approve Overlay Once
  Phase 2 (A5-A6): Deterministic dependency-ordered Revit synthesis +
                   Closed-loop error/clash fix + Read-back verify.

IronPython 2.7 safe: no f-strings, no type hints, no hardcoded machine paths.
"""
import os


# Dependency-consistent synthesis order (Sketch2BIM Phase 2 + Beamforge rules)
LOCKED_BUILD_ORDER = [
    "levels",
    "grids",
    "foundations",   # Ground floor ONLY (levelElevationFt <= 0.1)
    "columns",       # Uniform/matched sizes, vertically aligned
    "beams",         # Offset -slabThickness below slab top (no Z-fighting)
    "slabs",         # With stair/lift shaft cutouts on upper levels
    "exterior_walls",  # W1 oriented outward around centerline
    "interior_walls",  # W2 thinner than W1, attached to soffit
    "openings",      # Doors/windows shifted into clash-free bays
    "stairs",        # StairsEditScope outside normal Transaction
    "roof_parapet",  # Split parapet around Mumty walls (no overlap)
    "verify",        # Read-back check: 0 hard clashes, 0 errors
]

COL_CLEAR_PREFERRED_FT = 0.90  # 274 mm preferred jamb clearance from column face
COL_CLEAR_HARD_MIN_FT = 0.16   # ~50 mm absolute minimum non-overlap from column face
PERP_WALL_CLEAR_FT = 0.35      # clearance from perpendicular joined wall face
SIBLING_GAP_FT = 0.25          # minimum separation between adjacent openings on one wall


def get_content_dirs(env):
    """Return configured Revit Content/Templates & Library paths from .env (never hardcoded)."""
    env = env or {}
    return {
        "templates_dir": (env.get("REVIT_TEMPLATES_DIR") or "").strip(),
        "library_dir": (env.get("REVIT_LIBRARY_DIR") or "").strip(),
    }


def merge_intervals(intervals, max_len):
    """Merge overlapping [lo, hi] intervals clamped to [0, max_len]."""
    cleaned = []
    for item in intervals:
        lo = max(0.0, float(item[0]))
        hi = min(float(max_len), float(item[1]))
        if hi > lo:
            cleaned.append((lo, hi))
    cleaned.sort(key=lambda pair: pair[0])
    merged = []
    for lo, hi in cleaned:
        if not merged or lo > merged[-1][1]:
            merged.append([lo, hi])
        elif hi > merged[-1][1]:
            merged[-1][1] = hi
    return [(pair[0], pair[1]) for pair in merged]


def compute_free_bays(wall_len_ft, blocked_intervals, opening_width_ft):
    """Return unobstructed along-wall intervals [lo, hi] wide enough for opening_width_ft."""
    merged = merge_intervals(blocked_intervals, wall_len_ft)
    free = []
    cursor = 0.0
    for lo, hi in merged:
        if lo - cursor >= opening_width_ft:
            free.append((cursor, lo))
        if hi > cursor:
            cursor = hi
    if wall_len_ft - cursor >= opening_width_ft:
        free.append((cursor, wall_len_ft))
    return free


def resolve_clash_free_opening_position(
    wall_len_ft,
    desired_along_ft,
    opening_width_ft,
    col_intervals_ft,
    perp_wall_intervals_ft=None,
    sibling_intervals_ft=None,
    col_clear_preferred_ft=COL_CLEAR_PREFERRED_FT,
    col_clear_hard_min_ft=COL_CLEAR_HARD_MIN_FT,
    perp_wall_clear_ft=PERP_WALL_CLEAR_FT,
    sibling_gap_ft=SIBLING_GAP_FT,
):
    """Place an opening without intersecting any column, perpendicular wall, or sibling opening.

    Returns dict:
      {
        "status": "ok" | "shifted" | "blocked",
        "along_ft": float or None,
        "clearance_mode": "preferred" | "hard_min" | "none",
        "reason": str
      }
    """
    perp_wall_intervals_ft = perp_wall_intervals_ft or []
    sibling_intervals_ft = sibling_intervals_ft or []
    half_w = float(opening_width_ft) / 2.0

    def _blocked_for(col_clr):
        blk = []
        for lo, hi in col_intervals_ft:
            blk.append((lo - col_clr, hi + col_clr))
        for lo, hi in perp_wall_intervals_ft:
            blk.append((lo - perp_wall_clear_ft, hi + perp_wall_clear_ft))
        for lo, hi in sibling_intervals_ft:
            blk.append((lo - sibling_gap_ft, hi + sibling_gap_ft))
        return blk

    # 1. Check strict preferred clearance (0.90 ft)
    strict_bays = compute_free_bays(wall_len_ft, _blocked_for(col_clear_preferred_ft), opening_width_ft)
    for lo, hi in strict_bays:
        if desired_along_ft - half_w >= lo and desired_along_ft + half_w <= hi:
            return {
                "status": "ok",
                "along_ft": float(desired_along_ft),
                "clearance_mode": "preferred",
                "reason": "Clear of columns and joined walls (>= %.2f ft)." % col_clear_preferred_ft,
            }

    if strict_bays:
        best = min(strict_bays, key=lambda b: abs(((b[0] + b[1]) * 0.5) - desired_along_ft))
        return {
            "status": "shifted",
            "along_ft": (best[0] + best[1]) * 0.5,
            "clearance_mode": "preferred",
            "reason": "Shifted into nearest clear bay (>= %.2f ft column clearance)." % col_clear_preferred_ft,
        }

    # 2. Fallback to absolute hard non-overlap clearance (0.16 ft) for tight architectural bays
    hard_bays = compute_free_bays(wall_len_ft, _blocked_for(col_clear_hard_min_ft), opening_width_ft)
    if hard_bays:
        best = min(hard_bays, key=lambda b: abs(((b[0] + b[1]) * 0.5) - desired_along_ft))
        return {
            "status": "shifted",
            "along_ft": (best[0] + best[1]) * 0.5,
            "clearance_mode": "hard_min",
            "reason": "Tight bay: shifted to hard non-overlap center (>= %.2f ft)." % col_clear_hard_min_ft,
        }

    return {
        "status": "blocked",
        "along_ft": None,
        "clearance_mode": "none",
        "reason": "No unobstructed bay wide enough for %.2f ft opening; flag revision cloud." % opening_width_ft,
    }


def resolve_window_sill_below_beam_soffit(
    sill_ft,
    window_height_ft,
    beam_soffit_offset_ft,
    head_clear_ft=0.20,
    min_sill_ft=1.64,
):
    """Clamp window sill downward so head (including trim) clears overhead beam soffit."""
    max_head = float(beam_soffit_offset_ft) - float(head_clear_ft)
    head = float(sill_ft) + float(window_height_ft)
    if head <= max_head:
        return {"status": "ok", "sill_ft": float(sill_ft), "head_gap_ft": max_head - head}
    new_sill = max(float(min_sill_ft), max_head - float(window_height_ft))
    if new_sill + float(window_height_ft) <= max_head:
        return {"status": "lowered", "sill_ft": new_sill, "head_gap_ft": max_head - (new_sill + float(window_height_ft))}
    return {"status": "needs_shorter_type", "sill_ft": new_sill, "max_height_ft": max(0.0, max_head - new_sill)}


def resolve_column_top_offset_for_beam(beam_z_offset_ft):
    """Return FAMILY_TOP_LEVEL_OFFSET_PARAM so top-level columns end flush with beam top."""
    return min(0.0, float(beam_z_offset_ft))


def build_pipeline_summary(env):
    """Short human-readable status summary for the Beamforge pyRevit panel."""
    dirs = get_content_dirs(env)
    tpl = dirs["templates_dir"]
    tpl_ok = bool(tpl and os.path.isdir(tpl))
    tpl_label = ("Templates: ready" if tpl_ok else "Templates: set REVIT_TEMPLATES_DIR in .env")
    return "Sketch2BIM (2510.20838) | Opening-Col Clearance >= 0.90 ft | %s" % tpl_label
