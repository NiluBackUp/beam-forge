# -*- coding: utf-8 -*-
"""Beamforge Structure Type Catalog (mm) — user-defined types inherited by extracted elements.

Implements docs/specs/bim-for-structure-tab.md:
  1. Define types (mm):
       - Column types:     Type mark C1, Width 300, Depth 450
       - Beam types:       Type mark B1, Width 230, Height 450
       - Slab types:       Type mark S1, Thickness 150
       - Foundation types: Type mark F1, Width 1500, Length 1500, Depth 450
  2. Extract and verify:
       - Inherit exact mm dimensions (converted cleanly to inches/feet for Revit API)
       - Tap rows to select, then tap a type mark to apply Mark + dimensions in bulk

Zero Revit dependency. IronPython 2.7 & CPython 3 safe (no f-strings, no nonlocal).
"""
from __future__ import division
import copy
import json
import os

MM_PER_INCH = 25.4
MM_PER_FOOT = 304.8

CATEGORIES = ("column", "beam", "slab", "foundation")

CATEGORY_META = {
    "column": {
        "title": "Column types",
        "row_kind": "col",
        "fields": (("width_mm", "Width"), ("depth_mm", "Depth")),
        "default_mark_prefix": "C",
    },
    "beam": {
        "title": "Beam types",
        "row_kind": "beam",
        "fields": (("width_mm", "Width"), ("height_mm", "Height")),
        "default_mark_prefix": "B",
    },
    "slab": {
        "title": "Slab types",
        "row_kind": "slab",
        "fields": (("thickness_mm", "Thickness"),),
        "default_mark_prefix": "S",
    },
    "foundation": {
        "title": "Foundation types",
        "row_kind": "footing",
        "fields": (("width_mm", "Width"), ("length_mm", "Length"), ("depth_mm", "Depth")),
        "default_mark_prefix": "F",
    },
}

ROW_KIND_TO_CATEGORY = {
    "col": "column",
    "column": "column",
    "beam": "beam",
    "slab": "slab",
    "footing": "foundation",
    "foundation": "foundation",
}


def mm_to_in(mm_val):
    return round(float(mm_val) / MM_PER_INCH, 4)


def mm_to_ft(mm_val):
    return round(float(mm_val) / MM_PER_FOOT, 5)


def default_catalog():
    """Return a fresh copy of the baseline mm type catalog from bim-for-structure-tab.md."""
    return {
        "column": [
            {"mark": "C1", "width_mm": 300.0, "depth_mm": 450.0},
        ],
        "beam": [
            {"mark": "B1", "width_mm": 230.0, "height_mm": 450.0},
        ],
        "slab": [
            {"mark": "S1", "thickness_mm": 150.0},
        ],
        "foundation": [
            {"mark": "F1", "width_mm": 1500.0, "length_mm": 1500.0, "depth_mm": 450.0},
        ],
    }


def _norm_mark(mark):
    return str(mark or "").strip().upper()


def _positive_float(val, field_name):
    v = float(val)
    if v <= 0.0:
        raise ValueError("'{0}' must be > 0 mm.".format(field_name))
    return round(v, 2)


def add_or_update_type(catalog, category, mark, dims_mm, family_choice=None):
    """Add a new type mark or update an existing one in the given category (all values in mm)."""
    cat = str(category or "").strip().lower()
    if cat not in CATEGORY_META:
        raise ValueError("Unknown structure category: " + str(category))
    mk = _norm_mark(mark)
    if not mk:
        raise ValueError("Type mark cannot be empty.")

    entry = {"mark": mk}
    for fkey, flbl in CATEGORY_META[cat]["fields"]:
        if fkey not in dims_mm or dims_mm[fkey] is None or str(dims_mm[fkey]).strip() == "":
            raise ValueError("{0} ({1}) is required for {2} '{3}'.".format(flbl, fkey, cat, mk))
        entry[fkey] = _positive_float(dims_mm[fkey], flbl)

    # Preserve or update library family selection per type mark!
    existing_fc = ""
    lst = catalog.setdefault(cat, [])
    for existing in lst:
        if _norm_mark(existing.get("mark")) == mk:
            existing_fc = str(existing.get("family_choice") or "").strip()
            break
    fc = family_choice if family_choice is not None else dims_mm.get("family_choice", existing_fc)
    entry["family_choice"] = str(fc or "").strip()

    for i, existing in enumerate(lst):
        if _norm_mark(existing.get("mark")) == mk:
            lst[i] = entry
            return entry
    lst.append(entry)
    return entry


def remove_type(catalog, category, mark):
    """Remove a type mark from category. Returns True if removed; keeps >= 0 items cleanly."""
    cat = str(category or "").strip().lower()
    mk = _norm_mark(mark)
    lst = catalog.get(cat) or []
    new_lst = [e for e in lst if _norm_mark(e.get("mark")) != mk]
    if len(new_lst) == len(lst):
        return False
    catalog[cat] = new_lst
    return True


def get_type(catalog, category, mark):
    """Look up a type entry by exact mark (case-insensitive)."""
    cat = ROW_KIND_TO_CATEGORY.get(str(category or "").strip().lower(), str(category or "").strip().lower())
    mk = _norm_mark(mark)
    for e in (catalog.get(cat) or []):
        if _norm_mark(e.get("mark")) == mk:
            return e
    return None


def get_first_type(catalog, category):
    cat = ROW_KIND_TO_CATEGORY.get(str(category or "").strip().lower(), str(category or "").strip().lower())
    lst = catalog.get(cat) or []
    return lst[0] if lst else None


def format_type_dims_mm(entry, category):
    """Human-readable dimension string in mm (e.g., '300x450 mm', '150 mm', '1500x1500x450 mm')."""
    cat = ROW_KIND_TO_CATEGORY.get(str(category or "").strip().lower(), str(category or "").strip().lower())
    if not entry:
        return "-"
    if cat == "column":
        return "{0:g}x{1:g} mm".format(float(entry["width_mm"]), float(entry["depth_mm"]))
    if cat == "beam":
        return "{0:g}x{1:g} mm".format(float(entry["width_mm"]), float(entry["height_mm"]))
    if cat == "slab":
        return "{0:g} mm".format(float(entry["thickness_mm"]))
    if cat == "foundation":
        return "{0:g}x{1:g}x{2:g} mm".format(
            float(entry["width_mm"]), float(entry["length_mm"]), float(entry["depth_mm"])
        )
    return "-"


def format_element_dims_mm(el, category):
    """Format an extracted element dict's active dimensions in mm."""
    cat = ROW_KIND_TO_CATEGORY.get(str(category or "").strip().lower(), str(category or "").strip().lower())
    if cat == "column":
        w = round(float(el.get("width_in") or 0.0) * MM_PER_INCH)
        d = round(float(el.get("depth_in") or 0.0) * MM_PER_INCH)
        return "{0:g}x{1:g} mm".format(w, d)
    if cat == "beam":
        w = round(float(el.get("width_in") or 0.0) * MM_PER_INCH)
        h = round(float(el.get("depth_in") or 0.0) * MM_PER_INCH)
        return "{0:g}x{1:g} mm".format(w, h)
    if cat == "slab":
        t = round(float(el.get("thickness_in") or 0.0) * MM_PER_INCH)
        return "{0:g} mm".format(t)
    if cat == "foundation":
        w = round(float(el.get("width_in") or 0.0) * MM_PER_INCH)
        l = round(float(el.get("depth_in") or 0.0) * MM_PER_INCH)
        d = round(float(el.get("thickness_in") or 0.0) * MM_PER_INCH)
        return "{0:g}x{1:g}x{2:g} mm".format(w, l, d)
    if cat == "wall":
        t = round(float(el.get("thickness_in") or 0.0) * MM_PER_INCH)
        return "{0:g} mm".format(t)
    return "-"


def inherit_type_into_element(el, category, catalog, preferred_mark=None, fallback_to_first=True):
    """Return a copy of element dict with Mark & mm dimensions inherited from the Type Catalog.

    Maps mm -> existing Beamforge CSV bus inch fields cleanly:
      - column:     width_mm -> width_in, depth_mm -> depth_in
      - beam:       width_mm -> width_in, height_mm -> depth_in
      - slab:       thickness_mm -> thickness_in
      - foundation: width_mm -> width_in, length_mm -> depth_in, depth_mm -> thickness_in
    """
    cat = ROW_KIND_TO_CATEGORY.get(str(category or "").strip().lower(), "")
    out = copy.deepcopy(el)
    if cat not in CATEGORY_META:
        return out

    mk = _norm_mark(preferred_mark if preferred_mark is not None else out.get("code"))
    entry = get_type(catalog, cat, mk) if mk else None
    if entry is None and fallback_to_first:
        entry = get_first_type(catalog, cat)
    if entry is None:
        return out

    out["code"] = _norm_mark(entry["mark"])
    if entry.get("family_choice"):
        out["family_choice"] = str(entry["family_choice"]).strip()
    if cat == "column":
        out["width_in"] = mm_to_in(entry["width_mm"])
        out["depth_in"] = mm_to_in(entry["depth_mm"])
    elif cat == "beam":
        out["width_in"] = mm_to_in(entry["width_mm"])
        out["depth_in"] = mm_to_in(entry["height_mm"])
    elif cat == "slab":
        out["thickness_in"] = mm_to_in(entry["thickness_mm"])
    elif cat == "foundation":
        out["width_in"] = mm_to_in(entry["width_mm"])
        out["depth_in"] = mm_to_in(entry["length_mm"])
        out["thickness_in"] = mm_to_in(entry["depth_mm"])
    return out


def apply_catalog_to_collections(cols, beams, slabs, footings, catalog, marks_map=None):
    """Inherit defined type-catalog parameters onto every extracted Column, Beam, Slab & Foundation."""
    mmap = marks_map or {}
    new_cols = [
        inherit_type_into_element(
            c, "column", catalog,
            preferred_mark=mmap.get("col:{0}".format(c.get("bf_id"))) or c.get("code"),
        )
        for c in (cols or [])
    ]
    new_beams = [
        inherit_type_into_element(
            b, "beam", catalog,
            preferred_mark=mmap.get("beam:{0}".format(b.get("bf_id"))) or b.get("code"),
        )
        for b in (beams or [])
    ]
    new_slabs = [
        inherit_type_into_element(
            s, "slab", catalog,
            preferred_mark=mmap.get("slab:{0}".format(s.get("bf_id"))) or s.get("code"),
        )
        for s in (slabs or [])
    ]
    new_ftgs = [
        inherit_type_into_element(
            f, "foundation", catalog,
            preferred_mark=mmap.get("footing:{0}".format(f.get("bf_id"))) or f.get("code"),
        )
        for f in (footings or [])
    ]
    return new_cols, new_beams, new_slabs, new_ftgs


def apply_mark_to_selected(elements_by_kind, selected_keys, target_category, target_mark, catalog):
    """Apply a user-tapped type mark (and its mm dimensions) to all selected rows matching target_category.

    `selected_keys` contains strings like 'col:L1-C1-A1', 'beam:L1-B1-1', 'slab:L1-S1-01', 'footing:L1-F1-A1'.
    Returns (updated_elements_by_kind, applied_count).
    """
    cat = ROW_KIND_TO_CATEGORY.get(str(target_category or "").strip().lower(), "")
    entry = get_type(catalog, cat, target_mark)
    if entry is None:
        raise ValueError("Type mark '{0}' is not defined under {1}.".format(target_mark, cat))
    row_kind = CATEGORY_META[cat]["row_kind"]
    sel_set = set(str(k) for k in (selected_keys or []))
    applied = 0
    lst = elements_by_kind.get(row_kind) or []
    new_lst = []
    for el in lst:
        key = "{0}:{1}".format(row_kind, el.get("bf_id"))
        if key in sel_set:
            new_lst.append(inherit_type_into_element(el, cat, catalog, preferred_mark=entry["mark"], fallback_to_first=False))
            applied += 1
        else:
            new_lst.append(el)
    out = dict(elements_by_kind)
    out[row_kind] = new_lst
    return out, applied


def build_prompt_type_hint(catalog):
    """Format user-defined Structure types (mm) so Vision assigns exact defined marks during extraction."""
    lines = ["USER-DEFINED STRUCTURE TYPES (mm) — use these exact Type marks when matching elements:"]
    for cat in CATEGORIES:
        entries = catalog.get(cat) or []
        if not entries:
            continue
        meta = CATEGORY_META[cat]
        parts = ["{0} ({1})".format(e["mark"], format_type_dims_mm(e, cat)) for e in entries]
        lines.append("- {0} ({1}): {2}".format(meta["title"], len(entries), ", ".join(parts)))
    return "\n".join(lines)


def resolve_library_dir_for_units(env_lib_dir="", unit_label="ft", libraries_root=""):
    """Resolve official Revit library folder matching project units:
    - Metric ('mm', 'cm', 'm', 'metric', 'metric-mm') -> <Libraries>\\English\\US
    - Imperial ('ft', 'ft-in', 'in', 'imperial', 'imperial-ft') -> <Libraries>\\English-Imperial\\US
    Zero hardcoded personal paths; probes libraries_root, env_lib_dir, and standard drive roots.
    """
    u = str(unit_label or "ft").strip().lower()
    is_metric = u in ("mm", "cm", "m", "metric", "metric-mm")
    target_sub = os.path.join("English", "US") if is_metric else os.path.join("English-Imperial", "US")
    roots = []
    if libraries_root and os.path.isdir(str(libraries_root)):
        roots.append(str(libraries_root))
    if env_lib_dir:
        p = str(env_lib_dir).strip().strip('"').strip("'").rstrip("\\/")
        if os.path.isdir(os.path.join(p, target_sub)):
            roots.append(p)
        p2 = os.path.dirname(os.path.dirname(p))
        if p2 and os.path.isdir(os.path.join(p2, target_sub)):
            roots.append(p2)
    for drv in ("C:\\", "D:\\", "E:\\", "F:\\"):
        cand = os.path.join(drv, "revit contents", "Libraries")
        if os.path.isdir(cand) and cand not in roots:
            roots.append(cand)
    for rt in roots:
        sub_p = os.path.join(rt, target_sub)
        if os.path.isdir(sub_p):
            return sub_p
    if env_lib_dir:
        p = str(env_lib_dir).strip().strip('"').strip("'")
        if os.path.isdir(p):
            return p
    return ""


def scan_library_families(library_dir, category, extra_doc_types=None):
    """Return sorted list of family/type dropdown choices for a Structure category from library_dir.

    Concrete / rectangular / footing families are sorted first so sensible defaults appear at top.
    """
    cat = ROW_KIND_TO_CATEGORY.get(str(category or "").strip().lower(), str(category or "").strip().lower())
    choices = []
    seen = set()

    def _add(lbl):
        s = str(lbl or "").strip()
        if s and s.lower() not in seen:
            seen.add(s.lower())
            choices.append(s)

    if cat == "column":
        _add("Auto (Columns)")
        sub_dirs = ("Structural Columns", "Columns")
    elif cat == "beam":
        _add("Auto (Beams)")
        sub_dirs = ("Structural Framing",)
    elif cat == "foundation":
        _add("Auto (Foundations)")
        sub_dirs = ("Structural Foundations",)
    elif cat == "slab":
        _add("Auto (Concrete Slab)")
        sub_dirs = ()
    else:
        return ["Auto"]

    for dt in (extra_doc_types or []):
        _add(dt)

    if library_dir and os.path.isdir(str(library_dir)) and sub_dirs:
        found = []
        for sub in sub_dirs:
            full_sub = os.path.join(str(library_dir), sub)
            if not os.path.isdir(full_sub):
                continue
            for root, _, files in os.walk(full_sub):
                for fn in files:
                    if fn.lower().endswith(".rfa"):
                        found.append(fn)

        def _rank(fn):
            low = fn.lower()
            if cat == "column":
                if "concrete-rectangular" in low or "concrete-square" in low:
                    return (0, low)
                if "concrete" in low:
                    return (1, low)
            elif cat == "beam":
                if "concrete-rectangular" in low:
                    return (0, low)
                if "concrete" in low:
                    return (1, low)
            elif cat == "foundation":
                if "footing-rectangular" in low:
                    return (0, low)
                if "footing" in low or "pile cap-rectangular" in low:
                    return (1, low)
            return (2, low)

        for fn in sorted(found, key=_rank):
            _add(fn)
    return choices


def default_catalog_path():
    local = os.environ.get("LOCALAPPDATA") or ""
    if not local:
        return None
    return os.path.join(local, "Beamforge", "structure-types.json")


def save_catalog(catalog, path=None):
    target = path or default_catalog_path()
    if not target:
        return False
    try:
        parent = os.path.dirname(target)
        if parent and not os.path.isdir(parent):
            os.makedirs(parent)
        with open(target, "w") as f:
            json.dump(catalog, f, indent=2)
        return True
    except Exception:
        return False


def load_catalog(path=None):
    target = path or default_catalog_path()
    if not target or not os.path.isfile(target):
        return default_catalog()
    try:
        with open(target, "r") as f:
            raw = json.load(f)
        if not isinstance(raw, dict):
            return default_catalog()
        cat = default_catalog()
        for k in CATEGORIES:
            items = raw.get(k)
            if isinstance(items, list) and len(items) > 0:
                valid = []
                for e in items:
                    if isinstance(e, dict) and e.get("mark"):
                        valid.append(add_or_update_type({k: []}, k, e["mark"], e))
                if valid:
                    cat[k] = valid
        return cat
    except Exception:
        return default_catalog()
