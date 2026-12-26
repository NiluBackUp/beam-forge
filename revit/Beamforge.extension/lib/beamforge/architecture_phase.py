# -*- coding: utf-8 -*-
"""Beamforge Architecture Phase 2 rules & helpers (IronPython 2.7 safe).

Encapsulates the generalized lessons from docs/guides/architecture-guide.md:
  - Strictly additive over the locked structural model (schedules stay intact)
  - Thin exterior cream-stucco skins concealing upper-floor columns/beams (zero overlaps)
  - Ground-floor granite column wraps clamped strictly below beam soffit
  - Host-wall-axis facade classification (never corner bbox proximity)
  - Toposolid inner building-footprint cutout (zero floor overlap warning)
  - Scaled compact planting types & clear parking entourage placement
"""

DEFAULT_PLANT_HEIGHT_M = 0.55      # Compact ornamental planter shrub height (not oversized 1.5m default)
WRAP_BEAM_CLEAR_M = 0.02           # Gap below beam soffit for ground-floor column cladding wraps
COL_SKIN_OFFSET_M = 0.001          # Flush outside column face so zero inside-another warning fires
COL_SKIN_THICKNESS_M = 0.034       # Cream-stucco architectural plaster skin thickness

ARCHITECTURE_PHASE_ORDER = [
    "mumty_roof_finish",     # Patch roof holes, enclose Mumty, add cornice & coping
    "facade_stucco_skins",   # Conceal upper columns/beams without modifying structural walls
    "column_wraps_clamped",  # Ground-floor stilt cladding clamped below beam soffit
    "floor_bands_parapet",   # Projecting floor-band ledges & terracotta parapet coping
    "window_surrounds",      # Terracotta fins, spandrels & chajjas classified by host wall axis
    "louvers",               # Vertical dark-charcoal architectural louvers on stairwell bays
    "toposolid_site",        # Toposolid WITH clockwise building-footprint cutout loop
    "boundary_gate_road",    # Boundary wall, piers, MS gates, driveway apron, road
    "planting_and_cars",     # Scaled compact shrubs + clear stilt-parking entourage
    "furniture_staging",     # Library beds/dining tables on residential levels
    "sections_schedules",    # Detailed sections + Wall/Col/Beam/Door/Window schedules
    "sheets",                # A1 titleblock sheets (Plans, Sections, Schedules, 3D Site)
]


def clamp_column_wrap_height(beam_soffit_m, clear_m=WRAP_BEAM_CLEAR_M):
    """Return max granite cladding wrap height so it never clashes into the beam soffit above."""
    return max(0.0, float(beam_soffit_m) - float(clear_m))


def classify_facade_by_host_wall(p0_m, p1_m, footprint_min_x, footprint_max_x, footprint_min_y, footprint_max_y):
    """Classify a window's exterior facade STRICTLY by its host wall centerline axis.

    Never uses corner bounding-box proximity (prevents SW corner sideways-fin bugs).
    Returns one of: 'south', 'north', 'west', 'east', or None (interior wall).
    """
    dx = abs(float(p1_m[0]) - float(p0_m[0]))
    dy = abs(float(p1_m[1]) - float(p0_m[1]))
    mid_x = (float(p0_m[0]) + float(p1_m[0])) * 0.5
    mid_y = (float(p0_m[1]) + float(p1_m[1])) * 0.5
    tol = 1.0

    if dx > dy:
        if abs(mid_y - float(footprint_min_y)) < tol:
            return "south"
        if abs(mid_y - float(footprint_max_y)) < tol:
            return "north"
    elif dy > dx:
        if abs(mid_x - float(footprint_min_x)) < tol:
            return "west"
        if abs(mid_x - float(footprint_max_x)) < tol:
            return "east"
    return None


def get_architecture_status_line():
    """Compact summary string for the Beamforge pyRevit panel UI."""
    return "Architecture Phase 2: Stucco Skins | Breeze-Block | Rooftop Garden | 10-Sheet A1 Set (A-101..A-402) + INR BOQ"


# =============================================================================
# Phase 6 — Construction-Ready 10-Sheet A1 Package Blueprint (IronPython 2.7 safe)
# Mirrors docs/guides/architecture-guide.md Sections 15–16.
# =============================================================================

_PROHIBITED_SHEET_CHARS = (":", "\\", "/", "{", "}", "[", "]", "|", ";", "<", ">", "?", "`", "~")

CLIENT_SHEET_SET_BLUEPRINT = [
    {"number": "A-101", "title": "Plans - Ground, L1 & Roof",  "scale": 100, "kind": "plans",       "contents": ["Level 0", "Level 1", "Roof Level"]},
    {"number": "A-102", "title": "Plans - L2, L4 & Mumty",     "scale": 100, "kind": "plans",       "contents": ["Level 2", "Level 4", "Mumty Roof"]},
    {"number": "A-201", "title": "Sections A-B & C-D",         "scale": 85,  "kind": "sections",    "contents": ["Sec_AB_Longitudinal", "Sec_CD_CrossCore"]},
    {"number": "A-202", "title": "Elevations - South & North", "scale": 85,  "kind": "elevations",  "contents": ["Elev_South", "Elev_North"]},
    {"number": "A-203", "title": "Elevations - East & West",   "scale": 85,  "kind": "elevations",  "contents": ["Elev_West", "Elev_East"]},
    {"number": "A-204", "title": "Facade Wall Sections",       "scale": 45,  "kind": "wall_detail", "contents": ["WallSec_South (1:45)", "WallSec_East (1:45)", "WallSec_Detail (1:20)"]},
    {"number": "A-301", "title": "Structural Schedules",       "scale": 0,   "kind": "struct_sch",  "contents": ["Column Schedule (0 varies)", "Beam Schedule (0 varies)", "IS:456 C1 & B1 Rebar Details"]},
    {"number": "A-302", "title": "Wall, Door & Window Sched.", "scale": 0,   "kind": "arch_sch",    "contents": ["Wall/Door/Window Schedules (0 varies)", "INR Cost BOQ", "Opening Elevations"]},
    {"number": "A-401", "title": "3D Views & Details",         "scale": 100, "kind": "views_3d",    "contents": ["3D_Hero", "3D_RoofDetail", "3D_GF_Colonnade"]},
    {"number": "A-402", "title": "3D Views - All 4 Sides",     "scale": 145, "kind": "views_3d_4",  "contents": ["Front (South)", "Right (East)", "Back (North)", "Left (West)"]},
]

# Rules guaranteeing ZERO "<varies>" cells in every construction schedule
SCHEDULE_ZERO_VARIES_RULES = {
    "column": {"group_by": ["Base Level", "Type"], "totals": ["Length"]},
    "beam":   {"group_by": ["Reference Level", "Type"], "totals": ["Length"]},
    "wall":   {"group_by": ["Base Constraint", "Type", "Unconnected Height"], "totals": ["Length"]},
    "door":   {"group_by": ["Type", "Width", "Height"], "totals": []},
    "window": {"group_by": ["Type", "Width", "Height", "Sill Height"], "totals": []},
}

# Standardized Tier-2 Indian Market Rates (INR, 2025-26, excl. land & GST)
INDIAN_BOQ_BENCHMARK_RATES = [
    ("rcc_m25_m30_m3",         "RCC M25/M30 (Footings,Cols,Beams,Slabs)", "m3",   6800.0),
    ("tmt_fe500d_kg",          "TMT Fe500D Reinforcement Steel",          "kg",     72.0),
    ("brickwork_m2",           "Masonry Brickwork (215mm Ext/125mm Int)", "m2",   1150.0),
    ("plaster_stucco_m2",      "Cement Plaster & Stucco Finishes",        "m2",    420.0),
    ("terracotta_jali_m2",     "Terracotta Jali & Breeze-Block Screens",  "m2",   1850.0),
    ("steel_frames_kg",        "Matte-Black Steel Frames & Guardrails",   "kg",    140.0),
    ("sliding_alum_win_m2",    "Sliding Alum. Windows (Glazed + Mesh)",   "m2",   6500.0),
    ("flush_doors_nos",        "Flush Doors w/ Teak Frames (D/D1/MD)",    "nos", 11500.0),
    ("rooftop_deck_perg_m2",   "Rooftop Teak Deck, Pergola & Slate Tile", "m2",   3200.0),
    ("waterproofing_m2",       "Roof Waterproofing (SBS + Brick-Bat)",    "m2",    680.0),
]

REBAR_DETAIL_SPECS = {
    "C1": {"size_mm": (300, 300), "grade": "M25/M30", "main": "8-16mm Fe500D", "ties": "8mm @ 150 c/c (100 c/c confining)", "cover_mm": 40},
    "B1": {"size_mm": (250, 400), "grade": "M25/M30", "top": "2-12 + 1-16 ex.", "bot": "3-16mm Fe500D", "stirrups": "8mm 2-leg @ 125/200 c/c", "cover_mm": 25},
}

OPENING_ELEVATION_SCHEMATICS = [
    {"tag": "D1",  "w_mm": 900,  "h_mm": 2100, "sill_mm": 0,    "is_window": False},
    {"tag": "D",   "w_mm": 1050, "h_mm": 2100, "sill_mm": 0,    "is_window": False},
    {"tag": "M.D", "w_mm": 1200, "h_mm": 2100, "sill_mm": 0,    "is_window": False},
    {"tag": "V",   "w_mm": 600,  "h_mm": 700,  "sill_mm": 1500, "is_window": True},
    {"tag": "W",   "w_mm": 1500, "h_mm": 1350, "sill_mm": 900,  "is_window": True},
    {"tag": "W1",  "w_mm": 1500, "h_mm": 1800, "sill_mm": 629,  "is_window": True},
]

SHEET_QA_CHECKLIST = [
    "Focus single target building envelope on plans/sections/elevations/3D.",
    "Sanitize ViewSheet.Name (no ':' or prohibited characters); keep titles <= 2 lines.",
    "Reuse/clear open sheets instead of deleting open UI tabs.",
    "Hide OST_Elev/OST_Sections and enable AnnotationCrop on 3-up floor plans.",
    "Recreate 3D viewports at final center with LabelOffset=(0,0,0) & hide OST_SectionBox.",
    "Group schedules by Type with Count column & Grand Totals (avoid <varies>).",
    "Visually inspect captured sheet PNGs before reporting completion.",
]


def sanitize_sheet_title(title):
    """Strip Revit-prohibited characters from a proposed ViewSheet.Name."""
    out = str(title or "")
    for ch in _PROHIBITED_SHEET_CHARS:
        out = out.replace(ch, "-")
    return out.strip()


def estimate_building_cost_inr(quantities, mep_pct=0.15, built_up_sqm=None):
    """Return itemized BOQ total (INR) using INDIAN_BOQ_BENCHMARK_RATES."""
    lines = []
    civil_total = 0.0
    for key, label, unit, rate in INDIAN_BOQ_BENCHMARK_RATES:
        qty = float(quantities.get(key, 0.0))
        amt = qty * rate
        civil_total += amt
        lines.append({"key": key, "label": label, "unit": unit, "qty": qty, "rate_inr": rate, "amount_inr": round(amt, 2)})
    mep_amt = civil_total * float(mep_pct)
    grand_total = civil_total + mep_amt
    per_sqm = (grand_total / float(built_up_sqm)) if built_up_sqm else 0.0
    per_sqft = per_sqm / 10.7639 if per_sqm else 0.0
    return {
        "lines": lines,
        "civil_subtotal_inr": round(civil_total, 2),
        "mep_sanitary_inr": round(mep_amt, 2),
        "grand_total_inr": round(grand_total, 2),
        "rate_per_sqm_inr": round(per_sqm, 2),
        "rate_per_sqft_inr": round(per_sqft, 2),
    }


def get_sheet_set_workflow_summary():
    """Quick 10-sheet construction workflow text for the Beamforge pyRevit panel UI."""
    parts = [s["number"] + " " + s["title"] for s in CLIENT_SHEET_SET_BLUEPRINT]
    return "A1 Construction Set ({0} sheets): ".format(len(CLIENT_SHEET_SET_BLUEPRINT)) + " | ".join(parts)
