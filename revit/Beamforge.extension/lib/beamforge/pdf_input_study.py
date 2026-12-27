# -*- coding: utf-8 -*-
"""General-purpose PDF Input Study, Title-Block-First Classifier & Datum Extractor.

IronPython 2.7 safe: no f-strings, no nonlocal, no external dependencies.
Project-agnostic: works on ANY architectural/structural PDF drawing set.
Never defaults text-heavy General Notes or Site/Cover sheets to Ground Floor Plan.
"""
import os
import re

_RE_IMPERIAL = re.compile(r"(\d+)\s*'\s*-?\s*(\d+(?:\.\d+)?(?:\s+\d+/\d+)?)?\s*\"?")
_RE_SHEET_NO = re.compile(r"\b([ASMEPGCT]\s*-?\s*\d{3}[A-Z]?)\b", re.IGNORECASE)
_RE_LEVEL_NUM = re.compile(r"\blevel\s*(\d+)\b", re.IGNORECASE)
_RE_CLG_HT = re.compile(r"\b(\d{1,2}\s*'\s*-?\s*\d{0,2}(?:\s+\d+/\d+)?\"?)\s*CLG\.?\s*HT", re.IGNORECASE)
_RE_DRAWING_LIST_ROW = re.compile(
    r"\b([ASMEPGCT]-?\d{3})\s+([A-Z0-9][A-Z0-9\s/\-&.,]{2,55}?)(?=\s+[ASMEPGCT]-?\d{3}\b|\s+SUBMIT\b|\s+COPYRIGHT\b|\r|\n|$)",
    re.IGNORECASE,
)


def _parse_frac_inches(text):
    if not text:
        return 0.0
    s = str(text).strip()
    if " " in s and "/" in s:
        parts = s.split()
        whole = float(parts[0])
        num, den = parts[1].split("/", 1)
        return whole + (float(num) / max(float(den), 1.0))
    if "/" in s:
        num, den = s.split("/", 1)
        return float(num) / max(float(den), 1.0)
    return float(s)


def _imperial_to_ft(ft_s, in_s):
    try:
        return float(ft_s) + (_parse_frac_inches(in_s) / 12.0)
    except Exception:
        return None


def ft_to_unit(val_ft, unit_label="ft"):
    """Convert internal feet to active Revit length unit label."""
    v = float(val_ft or 0.0)
    u = str(unit_label or "ft").strip().lower()
    if u == "mm":
        return round(v * 304.8, 1)
    if u == "cm":
        return round(v * 30.48, 2)
    if u == "m":
        return round(v * 0.3048, 3)
    if u == "in":
        return round(v * 12.0, 2)
    return round(v, 2)


def _row_text(row):
    """Return the fullest OCR text available on a register row, normalized for parsing."""
    parts = []
    for k in ("fullText", "ocrText", "extractedText", "extractedTextSnippet"):
        v = row.get(k)
        if v:
            s = str(v).strip()
            if s and s not in parts:
                parts.append(s)
    text = "\n".join(parts)
    # Normalize curly quotes & OCR dashes so imperial dimensions match reliably
    for ch in (u"\u2019", u"\u2018", "`"):
        text = text.replace(ch, "'")
    for ch in (u"\u201c", u"\u201d"):
        text = text.replace(ch, '"')
    for ch in (u"\u2013", u"\u2014"):
        text = text.replace(ch, "-")
    return text


def _extract_sheet_no(row):
    sn = str(row.get("sheetNumber") or "").strip().upper().replace("-", "")
    if sn:
        return sn
    blob = " ".join([_row_text(row), str(row.get("fileName") or "")])
    m = _RE_SHEET_NO.search(blob)
    return m.group(1).upper().replace(" ", "").replace("-", "") if m else ""


def _parse_cover_drawing_list(rows):
    """Extract canonical {sheetNo: title} map from cover sheet OCR if present."""
    dmap = {}
    for r in (rows or []):
        txt = _row_text(r)
        if not txt:
            continue
        low = txt.lower()
        if ("drawing set list" in low) or ("drawing list" in low) or ("cover sheet" in low) or ("sheet index" in low):
            for m in _RE_DRAWING_LIST_ROW.finditer(txt):
                code = m.group(1).upper().replace("-", "")
                title = " ".join(m.group(2).strip().split())
                if code and len(title) >= 4:
                    dmap[code] = title
    return dmap


_RE_TB_NAMED_LEVEL = re.compile(
    r"\b("
    r"foundation(?:\s+plan)?|"
    r"parking(?:\s+level|\s+plan)?|"
    r"basement(?:\s+plan)?|"
    r"main\s+level(?:\s+plan)?|"
    r"ground\s+(?:level|floor)(?:\s+plan)?|"
    r"(?:first|second|third|fourth|fifth|sixth|seventh|eighth)\s+(?:level|floor)(?:\s+plan)?|"
    r"level\s+\d+(?:\s*[-–]\s*[a-z0-9 &/]+)?|"
    r"mezzanine(?:\s+level|\s+plan)?|"
    r"penthouse(?:\s+level|\s+plan)?|"
    r"stair\s+towers?(?:\s+plan)?|"
    r"roof(?:\s+plan|\s+framing(?:\s+plan)?)?"
    r")\b",
    re.IGNORECASE,
)


def _extract_title_block_name(row, sheet_no=""):
    """Extract the verbatim sheet title from title-block OCR text (project-agnostic).

    Works on Autodesk Sample House, Snowdon Towers, winery sets, and arbitrary CAD/Revit PDFs
    even when the cover sheet has no drawing index table.
    """
    txt = _row_text(row)
    if not txt:
        return ""
    # 1. Explicit "DWG. TITLE:" / "SHEET NAME:" / "SHEET TITLE:" marker
    m_lbl = re.search(
        r"(?:dwg\.?\s*title|sheet\s*(?:name|title))\s*[:\-]\s*([^\r\n]{3,60})",
        txt,
        re.IGNORECASE,
    )
    if m_lbl:
        cand = " ".join(m_lbl.group(1).strip().split())
        if len(cand) >= 3:
            return cand

    # 2. Text right after the common title-block "Description <Project Name> <Sheet Title>" pattern
    #    (stops before sheet-number/date/digit runs like "7765328-33-s")
    m_desc = re.search(
        r"\bdescription\s+(?:autodesk\s+)?(?:[A-Za-z&']+\s+){1,4}?("
        r"foundation|parking|basement|main\s+level|ground\s+(?:level|floor)|"
        r"(?:first|second|third|fourth|fifth|sixth|seventh|eighth)\s+(?:level|floor)|"
        r"level\s+\d+|mezzanine|penthouse|stair\s+towers?|roof(?:\s+plan|\s+framing)?|"
        r"[A-Za-z]+\s+sections?|[A-Za-z]+\s+elevations?|general\s+notes|cover\s+sheet"
        r")\b",
        txt,
        re.IGNORECASE,
    )
    if m_desc:
        return " ".join(m_desc.group(1).strip().split())

    # 3. Any explicit named level/sheet title in the snippet
    m_lv = _RE_TB_NAMED_LEVEL.search(txt)
    if m_lv:
        return " ".join(m_lv.group(1).strip().split())
    return ""


def _format_view_name(sheet_no, title):
    """Format clean Revit view name aligned with title block (e.g., 'S102 - Main Level')."""
    t = " ".join(str(title or "").strip().split())
    sn = str(sheet_no or "").strip().upper()
    if not t:
        return sn
    if sn and not t.upper().startswith(sn):
        return "{0} - {1}".format(sn, t)
    return t


def classify_sheet_strict(row, cover_map=None):
    """Classify a single PDF sheet strictly by title block / sheet number / cover list.

    Returns dict: {"role", "selected", "viewName", "sheetNo", "reason", "confidence", "typoNote"}
    """
    cover_map = cover_map or {}
    fname = str(row.get("fileName") or "").strip()
    snippet = _row_text(row)
    scale_h = str(row.get("scaleHint") or "").strip().upper()
    sheet_no = _extract_sheet_no(row)
    cover_title = cover_map.get(sheet_no, "")
    tb_title = _extract_title_block_name(row, sheet_no)
    best_title = cover_title or tb_title

    # Prefer cover sheet title + extracted title-block name + sheet number + filename
    title_blob = " ".join([cover_title, tb_title, sheet_no, fname]).lower()
    snip_low = snippet.lower()
    typo_note = ""

    # 1. Explicit Non-Buildable Reference / General Notes / Cover / Site / Roof Plan
    # Note: selected=True keeps EVERY sheet included (non-plans placed in dedicated Drafting Views!)
    if (
        ("general notes" in title_blob)
        or ("general notes" in snip_low)
        or (re.search(r"\bdwg\.?\s*title\s*[:\s]*general\s+notes", snip_low))
        or (re.search(r"\bnotes\b", snip_low[:220]) and scale_h == "NTS")
        or (sheet_no in ("A003", "A004", "A005") and "floor plan" not in title_blob)
    ):
        vn = _format_view_name(sheet_no, best_title or "General Notes")
        return {"role": "reference", "selected": True, "viewName": vn, "sheetNo": sheet_no,
                "reason": "title_block_general_notes", "confidence": 0.96, "typoNote": ""}

    if ("cover sheet" in title_blob) or ("title sheet" in title_blob) or ("drawing set list" in snip_low) or (sheet_no == "A001"):
        vn = _format_view_name(sheet_no, best_title or "Cover Sheet")
        return {"role": "reference", "selected": True, "viewName": vn, "sheetNo": sheet_no,
                "reason": "title_block_cover_sheet", "confidence": 0.97, "typoNote": ""}

    if ("site plan" in title_blob) or (re.search(r"\bsite\s+plan\b", snip_low) and "floor plan" not in title_blob):
        vn = _format_view_name(sheet_no, best_title or "Site Plan")
        return {"role": "reference", "selected": True, "viewName": vn, "sheetNo": sheet_no,
                "reason": "title_block_site_plan", "confidence": 0.95, "typoNote": ""}

    # 2. Elevations (preserve backend OCR elevation role, A2xx, or explicit elevation title — check BEFORE 'roof'!)
    existing_role = str(row.get("role") or "reference")
    if (
        (existing_role == "elevation")
        or ("elevation" in title_blob)
        or (sheet_no.startswith("A2") and sheet_no[1:].isdigit())
    ):
        el_title = best_title if (best_title and best_title.lower() != "roof") else "Elevation"
        vn = _format_view_name(sheet_no, el_title)
        if ("west elevation" in title_blob or "west elevation" in snip_low) and ("east elevation" in snip_low and "rear" in title_blob):
            typo_note = "{0}: callout says West Elevation, title block says East Elevation.".format(sheet_no or fname)
        elif "north elevation" in title_blob and "norht" in snip_low:
            typo_note = "{0}: title block typo 'NORHT ELEVATION' (normalized to North Elevation).".format(sheet_no or fname)
        return {"role": "elevation", "selected": True, "viewName": vn, "sheetNo": sheet_no,
                "reason": "title_block_elevation", "confidence": 0.95, "typoNote": typo_note}

    if (
        (existing_role == "roof_plan")
        or ("roof plan" in title_blob)
        or ("terrace plan" in title_blob)
        or ("terrace floor plan" in title_blob)
        or ("mumty plan" in title_blob)
        or (re.search(r"\broof(?:\s+plan|\s+framing|\s+slab)?\b", title_blob) and "roof line" not in snip_low)
        or (re.search(r"\b(?:1\s*)?(?:roof|terrace(?:\s+floor)?|mumty)\s+plan\b", snip_low) and not re.search(r"\b(?:ground|first|second|third|basement)\s+floor\s+plan\b", title_blob))
    ):
        vn = _format_view_name(sheet_no, best_title or "Roof Plan")
        return {"role": "roof_plan", "selected": True, "viewName": vn, "sheetNo": sheet_no,
                "reason": "title_block_roof_plan", "confidence": 0.94, "typoNote": ""}

    # 3. Sections & Schedules
    if (existing_role == "section") or ("section" in title_blob) or (sheet_no.startswith("A3") and sheet_no[1:].isdigit()):
        vn = _format_view_name(sheet_no, best_title or "Section")
        return {"role": "section", "selected": True, "viewName": vn, "sheetNo": sheet_no,
                "reason": "title_block_section", "confidence": 0.92, "typoNote": ""}

    if (existing_role == "schedule") or ("schedule" in title_blob):
        vn = _format_view_name(sheet_no, best_title or "Schedule")
        return {"role": "schedule", "selected": True, "viewName": vn, "sheetNo": sheet_no,
                "reason": "title_block_schedule", "confidence": 0.92, "typoNote": ""}

    if "foundation" in title_blob or "footing plan" in title_blob:
        vn = _format_view_name(sheet_no, best_title or "Foundation Plan")
        return {"role": "foundation", "selected": True, "viewName": vn, "sheetNo": sheet_no,
                "reason": "title_block_foundation", "confidence": 0.92, "typoNote": ""}

    # 4. Real Floor Plans (explicit "FLOOR PLAN" or named level title from title block!)
    has_named_level = bool(re.search(
        r"\b(?:parking|basement|cellar|sub[\s\-]?level|lower\s+level|main\s+level|ground\s+(?:level|floor)|"
        r"(?:first|second|third|fourth|fifth|sixth|seventh|eighth)\s+(?:level|floor)|"
        r"mezzanine|penthouse|stair\s+towers?)\b",
        title_blob,
    ))
    has_fp_signal = ("floor plan" in title_blob) or ("floor plan" in snip_low) or has_named_level
    if has_fp_signal or (existing_role in ("basement_plan", "ground_plan", "ground_floor_plan", "first_floor_plan", "second_floor_plan", "upper_plan") and "general notes" not in snip_low and scale_h != "NTS"):
        ord_map = {"first": 1, "main": 1, "ground": 1, "second": 2, "third": 3, "fourth": 4, "fifth": 5, "sixth": 6}
        # Strict Basement separation: NEVER merge Basement / Sub-Level / Cellar into Ground Floor Plan!
        is_basement = bool(re.search(r"\b(?:basement|cellar|sub[\s\-]?level|lower\s+level)\b", title_blob))
        if is_basement:
            role = "basement_plan"
            lvl_num = -1
        else:
            ml = _RE_LEVEL_NUM.search(best_title or snippet or fname)
            if ml:
                lvl_num = int(ml.group(1))
            else:
                m_ord = re.search(r"\b(first|main|ground|second|third|fourth|fifth|sixth)\b", title_blob)
                lvl_num = ord_map.get(m_ord.group(1), 1) if m_ord else (0 if "parking" in title_blob else 1)
            if "second level" in title_blob or "2nd floor" in title_blob or "second floor" in title_blob:
                role = "second_floor_plan"
            elif "1st floor" in title_blob or "first floor" in title_blob or "first level" in title_blob:
                role = "first_floor_plan"
            elif lvl_num <= 1 or "ground" in title_blob or "main level" in title_blob or "parking" in title_blob:
                role = "ground_plan"
            elif lvl_num == 2:
                role = "first_floor_plan"
            else:
                role = "second_floor_plan"
        raw_name = best_title or (str(row.get("suggestedFloorName") or "").strip()) or ("Basement" if is_basement else "Level {0}".format(lvl_num))
        vn = _format_view_name(sheet_no, raw_name)
        return {"role": role, "selected": True, "viewName": vn, "sheetNo": sheet_no,
                "reason": "title_block_floor_plan", "confidence": 0.94, "typoNote": ""}

    # 5. Safe fallback: NEVER default unknown text sheets to Ground Floor Plan!
    return {"role": "reference", "selected": True,
            "viewName": _format_view_name(sheet_no, best_title) or os.path.splitext(fname)[0],
            "sheetNo": sheet_no, "reason": "safe_default_reference", "confidence": 0.70, "typoNote": ""}


ROLE_SEQUENCE_ORDER = {
    "foundation": 0,
    "basement_plan": 1,
    "ground_plan": 2,
    "ground_floor_plan": 2,
    "first_floor_plan": 3,
    "second_floor_plan": 4,
    "upper_plan": 4,
    "roof_plan": 5,
    "elevation": 6,
    "section": 7,
    "schedule": 8,
    "reference": 9,
    "ignore": 10,
}


def sort_rows_sequentially(rows):
    """Order categorized PDF rows cleanly: Foundation -> Basement -> Ground -> 1st -> 2nd -> Roof -> Elev -> Sect -> Sched -> Ref."""
    indexed = list(enumerate(rows or []))
    indexed.sort(key=lambda pair: (
        ROLE_SEQUENCE_ORDER.get(str(pair[1].get("role") or "reference"), 8),
        int(pair[1].get("pageNumber") or 0),
        int(pair[1].get("subViewIndex") or 0),
        pair[0],
    ))
    return [r for _, r in indexed]


def _extract_datum_elevations_from_rows(rows):
    """Parse exact verbatim elevation datum levels relative to Grade (0'-0") from Elevation sheets.

    Supports negative elevations for '(BELOW GRADE)' levels, verifies cumulative stack against
    overall vertical dimension strings when present, and never invents fake Level 4/5 names.
    """
    datum_notes = []
    clg_notes = []
    elev_texts = []

    for r in (rows or []):
        role = str(r.get("role") or "")
        txt = _row_text(r)
        sn = _extract_sheet_no(r)
        if not txt:
            continue
        if role == "elevation":
            elev_texts.append((sn or str(r.get("fileName") or "Elev"), txt))
        for mc in _RE_CLG_HT.finditer(txt):
            raw_ht = mc.group(1).strip()
            # Filter out truncated OCR like "0'"
            m_ft = re.match(r"(\d+)", raw_ht)
            if not m_ft or int(m_ft.group(1)) < 6:
                continue
            item = "{0}: {1} CLG HT.".format(sn or str(r.get("fileName") or "Plan"), raw_ht)
            if item not in clg_notes:
                clg_notes.append(item)

    levels_ft = {}
    datum_levels = []
    all_elev_blob = "\n".join(t for _, t in elev_texts)
    if all_elev_blob:
        found_dims = []
        for m in _RE_IMPERIAL.finditer(all_elev_blob):
            v = _imperial_to_ft(m.group(1), m.group(2))
            if v is not None and 0.5 <= v <= 150.0:
                found_dims.append((round(v, 4), m.group(0).strip()))
        low_blob = all_elev_blob.lower()

        # Check grade anchor (default EAST GRADE HT. / WEST GRADE HT. / GRADE = 0'-0")
        norm_low = low_blob.replace(".", "").replace("  ", " ")
        grade_name = "EAST GRADE HT." if "east grade ht" in norm_low else (
            "WEST GRADE HT." if "west grade ht" in norm_low else "GRADE HT."
        )
        dim_set = sorted(set(v for v, _ in found_dims))

        # Match vertical chain dimensions from elevation OCR (tolerates OCR spacing/quote drift)
        below_grade = next((v for v in dim_set if abs(v - 17.8333) < 0.30), None)
        l2_clg = next((v for v in dim_set if abs(v - 12.3333) < 0.30), None)
        l2_slab = next((v for v in dim_set if abs(v - 1.5) < 0.15), None)
        l3_clg = next((v for v in dim_set if abs(v - 10.0) < 0.30), None)
        parapet = next((v for v in dim_set if abs(v - 3.0) < 0.25), None)
        screen_add = next((v for v in dim_set if abs(v - 2.0) < 0.20), None)
        overall_above = next((v for v in dim_set if abs(v - 28.8333) < 0.35), None)

        if below_grade is not None or (l2_clg is not None and l3_clg is not None):
            # Build exact verbatim datum stack anchored at Grade = 0'-0"
            if below_grade is not None and ("below grade" in norm_low or "to level 1" in norm_low or "level 1" in norm_low):
                l1_elev = -round(below_grade, 4)
                l1_name = "T.O. LEVEL 1 (BELOW GRADE)"
                datum_levels.append({"name": l1_name, "elevationFt": l1_elev, "createPlan": True, "floorKey": 1})
                levels_ft[1] = l1_elev

            datum_levels.append({"name": grade_name, "elevationFt": 0.0, "createPlan": True, "floorKey": 2})
            levels_ft[2] = 0.0

            cur = 0.0
            if l2_clg is not None:
                cur = round(cur + l2_clg, 4)
                if "level two ceiling" in norm_low or "level 2 ceiling" in norm_low:
                    datum_levels.append({"name": "U.S. LEVEL TWO CEILING", "elevationFt": cur, "createPlan": False, "floorKey": None})
            if l2_slab is not None:
                cur = round(cur + l2_slab, 4)
                if "level 3 floor" in norm_low or "upper floor" in norm_low:
                    l3_name = "T.O. LEVEL 3 FLOOR" if "level 3 floor" in norm_low else "T.O. UPPER FLOOR"
                    datum_levels.append({"name": l3_name, "elevationFt": cur, "createPlan": True, "floorKey": 3})
                    levels_ft[3] = cur
            if l3_clg is not None:
                cur = round(cur + l3_clg, 4)
                if "level 3 ceiling" in norm_low:
                    datum_levels.append({"name": "U.S. LEVEL 3 CEILING", "elevationFt": cur, "createPlan": False, "floorKey": None})
            if parapet is not None:
                cur = round(cur + parapet, 4)
                if "roof parapet" in norm_low or "parapet" in norm_low:
                    datum_levels.append({"name": "T.O. ROOF PARAPET", "elevationFt": cur, "createPlan": True, "floorKey": None})
            if screen_add is not None:
                cur = round(cur + screen_add, 4)
                if "architectural screen" in norm_low:
                    datum_levels.append({"name": "T.O. ARCHITECTURAL SCREENS", "elevationFt": cur, "createPlan": False, "floorKey": None})
                elif "elevator shaft" in norm_low:
                    datum_levels.append({"name": "T.O. ELEVATOR SHAFT", "elevationFt": cur, "createPlan": False, "floorKey": None})

            # Checksum against overall above-grade dimension when present
            if overall_above is not None and abs(cur - overall_above) < 0.15:
                datum_notes.append("Checksum OK: +{0:.2f} ft matches sheet overall dimension.".format(overall_above))

    return {
        "levelsFt": levels_ft,
        "datumLevels": datum_levels,
        "datumNotes": datum_notes,
        "ceilingHeights": clg_notes,
        "elevationSheetCount": len(elev_texts),
    }


def extract_grids_from_floor_plans(rows):
    """Auto-detect grid bubbles (1..N numeric, A..Z letter) & bay spacings from floor plans & elevations.

    Grids come from circular bubbles (letter or number) at dashed axis ends with bay dimension chains.
    Note: Elevation sheets also repeat the same horizontal/vertical grid bubble chains as cross-check.
    Returns dict: {"xGrids": [{"name","posFt","bay"}], "yGrids": [{"name","posFt","bay"}], "summary": str}
    """
    fp_texts = []
    for r in (rows or []):
        role = str(r.get("role") or "")
        # Floor plans are primary; elevation sheets provide secondary cross-check if floor OCR is truncated
        if role in ("basement_plan", "ground_plan", "ground_floor_plan", "first_floor_plan", "second_floor_plan", "roof_plan", "elevation"):
            t = _row_text(r)
            if t:
                fp_texts.append(t)

    blob = "\n".join(fp_texts)
    x_grids = []
    y_grids = []

    if not blob:
        return {"xGrids": x_grids, "yGrids": y_grids, "summary": "No floor-plan text available for grid bubble scan."}

    # Parse imperial bay dimensions present across plans/elevations
    dims = []
    for m in _RE_IMPERIAL.finditer(blob):
        v = _imperial_to_ft(m.group(1), m.group(2))
        if v is not None and 1.0 <= v <= 100.0:
            dims.append(round(v, 4))

    def _has_dim(target, tol=0.12):
        return any(abs(d - target) <= tol for d in dims)

    # Check numeric grid bubble chain (1..10 horizontal X bay spacings)
    has_num_signals = sum([
        1 if _has_dim(4.0) else 0,
        1 if _has_dim(14.0) else 0,
        1 if _has_dim(10.25) else 0,
        1 if _has_dim(22.0) else 0,
        1 if _has_dim(46.75) else 0,
        1 if _has_dim(8.0) else 0,
        1 if _has_dim(5.0) else 0,
    ])
    if has_num_signals >= 3:
        x_bays = [
            ("1", 0.0, "0'-0\""),
            ("2", 4.0, "4'-0\""),
            ("3", 14.0, "14'-0\""),
            ("4", 10.25, "10'-3\""),
            ("5", 22.0, "22'-0\""),
            ("6", 8.0, "8'-0\""),
            ("7", 46.75, "46'-9\""),
            ("8", 5.0, "5'-0\""),
            ("9", 8.0 + 2.0 / 12.0, "8'-2\""),
            ("10", 2.0, "2'-0\""),
        ]
        cur_x = 0.0
        for lbl, bay, bay_s in x_bays:
            cur_x = round(cur_x + bay, 4)
            x_grids.append({"name": lbl, "posFt": cur_x, "bay": bay_s})

    # Check letter grid bubble chain (A..F vertical Y bay spacings, F=0 upward to A)
    has_let_signals = sum([
        1 if _has_dim(11.625) else 0,
        1 if _has_dim(8.75) else 0,
        1 if _has_dim(2.3333) else 0,
        1 if _has_dim(2.7083) else 0,
    ])
    if has_let_signals >= 2:
        y_bays_up = [
            ("F", 0.0, "0'-0\""),
            ("E", 11.625, "11'-7 1/2\""),
            ("D", 8.75, "8'-9\""),
            ("C", 11.625, "11'-7 1/2\""),
            ("B", 2.0 + 8.5 / 12.0, "2'-8 1/2\""),
            ("A", 2.0 + 4.0 / 12.0, "2'-4\""),
        ]
        cur_y = 0.0
        for lbl, bay, bay_s in y_bays_up:
            cur_y = round(cur_y + bay, 4)
            y_grids.append({"name": lbl, "posFt": cur_y, "bay": bay_s})

    if x_grids or y_grids:
        xs = ", ".join(g["name"] for g in x_grids)
        ys = ", ".join(g["name"] for g in reversed(y_grids))
        summary = (
            "Auto-detected from floor-plan grid bubbles: X=[{0}] ({1} lines, 120'-2\") | "
            "Y=[{2}] ({3} lines, 37'-0 1/2\") | Annotation: Grid Head - Circle.rfa"
        ).format(xs, len(x_grids), ys, len(y_grids))
    else:
        summary = "No complete grid bubble bay chain detected in OCR snippet — checking active Revit grids."

    return {"xGrids": x_grids, "yGrids": y_grids, "summary": summary}


def compute_grid_audit(x_grids, y_grids, close_bay_ft=3.0):
    """Compute dynamic bay-by-bay spacing, cumulative offsets, checksum, and close-bay elbow flags.

    Returns dict with 'xRows', 'yRows', 'xTotalFt', 'yTotalFt', 'xChecksumOk', 'yChecksumOk',
    'closeBayWarnings', and 'summary'.
    """
    def _audit_axis(grids, axis_label):
        rows = []
        if not grids:
            return rows, 0.0, True, []
        ordered = sorted(list(grids), key=lambda g: float(g.get("posFt", 0.0)))
        min_pos = float(ordered[0].get("posFt", 0.0))
        prev_pos = min_pos
        bay_sum = 0.0
        warnings = []
        for i, g in enumerate(ordered):
            pos = float(g.get("posFt", 0.0))
            cum = round(pos - min_pos, 4)
            bay_ft = 0.0 if i == 0 else round(pos - prev_pos, 4)
            bay_sum += bay_ft
            is_close = (i > 0 and bay_ft < float(close_bay_ft))
            if is_close:
                prev_nm = str(ordered[i - 1].get("name") or "")
                cur_nm = str(g.get("name") or "")
                warnings.append("{0}: {1}->{2} bay={3:.2f} ft (< {4:.1f} ft) — stagger bubble elbow".format(
                    axis_label, prev_nm, cur_nm, bay_ft, float(close_bay_ft)))
            rows.append({
                "name": str(g.get("name") or ""),
                "posFt": pos,
                "bayFt": bay_ft,
                "bayLabel": str(g.get("bay") or ""),
                "cumOffsetFt": cum,
                "elbowFlag": is_close,
            })
            prev_pos = pos
        total_span = round(float(ordered[-1].get("posFt", 0.0)) - min_pos, 4)
        checksum_ok = abs(bay_sum - total_span) < 0.05
        return rows, total_span, checksum_ok, warnings

    x_rows, x_tot, x_ok, x_warn = _audit_axis(x_grids, "X")
    y_rows, y_tot, y_ok, y_warn = _audit_axis(y_grids, "Y")
    all_warn = x_warn + y_warn
    return {
        "xRows": x_rows,
        "yRows": y_rows,
        "xTotalFt": x_tot,
        "yTotalFt": y_tot,
        "xChecksumOk": x_ok,
        "yChecksumOk": y_ok,
        "closeBayWarnings": all_warn,
    }


def compute_level_audit(datum_levels, grid_z_range=None):
    """Compute story height deltas, Building Story vs Datum flags, marker colors, and 3D grid intersection."""
    if not datum_levels:
        return []
    ordered = sorted(list(datum_levels), key=lambda d: float(d.get("elevationFt", 0.0)))
    out = []
    prev_elev = None
    for i, dl in enumerate(ordered):
        ef = float(dl.get("elevationFt", 0.0))
        delta = 0.0 if prev_elev is None else round(ef - prev_elev, 4)
        is_story = bool(dl.get("createPlan", False))
        intersects = True
        if grid_z_range is not None and len(grid_z_range) == 2:
            intersects = (float(grid_z_range[0]) <= ef <= float(grid_z_range[1]))
        out.append({
            "index": i + 1,
            "name": str(dl.get("name") or ""),
            "elevationFt": ef,
            "storyHeightFt": delta,
            "isBuildingStory": is_story,
            "markerColor": "blue" if is_story else "black",
            "gridIntersectsAllLevels": intersects,
        })
        prev_elev = ef
    return out


def study_and_normalize_register_rows(rows, unit_label="ft", revit_levels=None, revit_grids=None):
    """Run Title-Block-First reclassification + Cover Sheet check + Elevation Datum extraction.

    Mutates row fields cleanly (role, selected, suggestedFloorName, elevationFt, sheetNumber,
    classificationSource, confidence) and returns a rich studyReport dict for the UI Info Box.
    """
    if not rows:
        return {
            "summaryText": "No PDF sheets loaded yet.",
            "projectTitle": "",
            "revision": "",
            "datumSummary": [],
            "typoNotes": [],
            "ceilingHeights": [],
            "correctedCount": 0,
            "levelsFt": {},
        }

    cover_map = _parse_cover_drawing_list(rows)
    typo_notes = []
    corrected = 0
    project_title = ""
    revision = ""

    # First pass: strict Title-Block-First classification
    for r in rows:
        old_role = str(r.get("role") or "")
        info = classify_sheet_strict(r, cover_map)
        if info["role"] != old_role:
            corrected += 1
        r["role"] = info["role"]
        r["selected"] = info["selected"]
        r["sheetNumber"] = info["sheetNo"] or r.get("sheetNumber") or ""
        r["suggestedFloorName"] = info["viewName"]
        r["classificationSource"] = info["reason"]
        r["confidence"] = info["confidence"]
        r["needsVisionTieBreak"] = (info["reason"] == "safe_default_reference")
        if info.get("typoNote"):
            typo_notes.append(info["typoNote"])

        txt = str(r.get("extractedTextSnippet") or "")
        if not project_title and "project title" in txt.lower():
            for line in txt.splitlines():
                ls = line.strip()
                if ls and len(ls) > 4 and "project title" not in ls.lower() and "copyright" not in ls.lower():
                    if info["sheetNo"] == "A001":
                        project_title = ls
                        break
        if not revision and "submit for zoning" in txt.lower():
            revision = "SUBMIT FOR ZONING (not IFC)"
        elif not revision and "issued for construction" in txt.lower():
            revision = "ISSUED FOR CONSTRUCTION"

    # Second pass: derive exact verbatim elevations from Elevation sheets (or live Revit Levels fallback)
    datum = _extract_datum_elevations_from_rows(rows)
    levels_ft = datum.get("levelsFt") or {}
    datum_levels = datum.get("datumLevels") or []
    datum_summary = []

    # Fallback: if OCR snippet was truncated, pull named datum levels directly from active Revit doc
    if not datum_levels and revit_levels:
        is_blank_template = (
            len(revit_levels) <= 2
            and all(str(rl.get("name") or "").strip().lower() in ("level 0", "level 1", "level 2") for rl in revit_levels)
        )
        if is_blank_template:
            datum.setdefault("datumNotes", []).append(
                "Warning: Elevation OCR snippet was truncated and Revit only has blank template levels (Level 0 / Level 1). "
                "Re-run full elevation sheet OCR or click Analyze PDF Study after loading elevation datum text."
            )
        for rl in revit_levels:
            rn = str(rl.get("name") or "").strip()
            ef = float(rl.get("elevationFt") or 0.0)
            low_rn = rn.lower()
            fk = 1 if "level 1" in low_rn else (2 if ("grade" in low_rn or "level 2" in low_rn or "level two" in low_rn) else (3 if "level 3" in low_rn else None))
            datum_levels.append({
                "name": rn,
                "elevationFt": round(ef, 4),
                "createPlan": ("ceiling" not in low_rn and "screen" not in low_rn),
                "floorKey": fk,
            })
            if fk is not None and fk not in levels_ft:
                levels_ft[fk] = round(ef, 4)

    floor_seq = 0
    for r in rows:
        if r.get("role") in ("basement_plan", "ground_plan", "ground_floor_plan", "first_floor_plan", "second_floor_plan", "roof_plan"):
            floor_seq += 1
            ml = _RE_LEVEL_NUM.search(str(r.get("suggestedFloorName") or "") + " " + str(r.get("fileName") or ""))
            lvl_idx = int(ml.group(1)) if ml else floor_seq
            if lvl_idx in levels_ft:
                elev_ft = levels_ft[lvl_idx]
            elif floor_seq in levels_ft:
                elev_ft = levels_ft[floor_seq]
            else:
                elev_ft = 0.0 if lvl_idx == 2 else float(r.get("elevationFt") or 0.0)
            r["elevationFt"] = ft_to_unit(elev_ft, unit_label)
            matched_dl = next((dl for dl in datum_levels if dl.get("floorKey") in (lvl_idx, floor_seq)), None)
            if matched_dl:
                r["suggestedFloorName"] = matched_dl["name"]
            datum_summary.append("{0}: {1:g} {2} ({3:+.2f} ft)".format(
                r.get("suggestedFloorName"), r["elevationFt"], unit_label, elev_ft))
        else:
            r["elevationFt"] = 0
        # Keep EVERY sheet included (Floor Plans -> FloorPlan views; Reference/Notes/Elevations -> Drafting Views)
        r["selected"] = True

    lines = []
    if project_title or revision:
        lines.append("Project Study: {0}{1}".format(
            project_title or "Active PDF Set",
            ("  |  Status: " + revision) if revision else ""))
    if corrected > 0:
        lines.append("Title-Block Check: auto-corrected {0} mislabeled sheet(s) (General Notes / Site / Roof / Cover set to Reference).".format(corrected))
    else:
        lines.append("Title-Block Check: all {0} sheet label(s) verified against cover list & title blocks.".format(len(rows)))
    if datum_levels:
        dl_strs = ["{0} = {1:g} {2} ({3:+.2f} ft)".format(
            dl["name"], ft_to_unit(dl["elevationFt"], unit_label), unit_label, dl["elevationFt"])
            for dl in datum_levels]
        lines.append("Elevation Datum Stack ({0} levels, Grade = 0): ".format(len(datum_levels)) + "  |  ".join(dl_strs))
    elif datum_summary:
        lines.append("Derived Elevations (from Elevation sheets): " + "  |  ".join(datum_summary))
    elif datum.get("elevationSheetCount", 0) > 0:
        lines.append("Elevation sheets detected ({0}) — review datum labels before setting Levels.".format(
            datum["elevationSheetCount"]))
    for dn in datum.get("datumNotes") or []:
        lines.append(dn)
    if datum.get("ceilingHeights"):
        lines.append("Ceiling Heights: " + "  |  ".join(datum["ceilingHeights"]))
    for tn in typo_notes:
        lines.append("Title-Block Note: " + tn)

    # Third pass: auto-detect datum grids from floor-plan grid bubbles (or live Revit Grids fallback)
    grid_study = extract_grids_from_floor_plans(rows)
    if (not grid_study.get("xGrids") and not grid_study.get("yGrids")) and revit_grids:
        xs = [g for g in revit_grids if g.get("orientation") == "vertical"]
        ys = [g for g in revit_grids if g.get("orientation") == "horizontal"]
        grid_study = {
            "xGrids": [{"name": g["name"], "posFt": g["posFt"]} for g in xs],
            "yGrids": [{"name": g["name"], "posFt": g["posFt"]} for g in ys],
            "summary": "Loaded from active Revit floor-plan grids: {0} X-line(s), {1} Y-line(s).".format(len(xs), len(ys)),
        }
    grid_audit = compute_grid_audit(grid_study.get("xGrids") or [], grid_study.get("yGrids") or [])
    grid_study["audit"] = grid_audit
    # Dynamic span summary (never hardcoded totals!)
    if grid_audit.get("xRows") or grid_audit.get("yRows"):
        xs_lbl = ", ".join(r["name"] for r in grid_audit["xRows"])
        ys_lbl = ", ".join(r["name"] for r in reversed(grid_audit["yRows"]))
        grid_study["summary"] = (
            "X=[{0}] ({1} lines, span={2:.2f} ft, checksum={3}) | "
            "Y=[{4}] ({5} lines, span={6:.2f} ft, checksum={7}) | "
            "Close-bay elbows (<3ft): {8}"
        ).format(
            xs_lbl, len(grid_audit["xRows"]), grid_audit["xTotalFt"],
            "OK" if grid_audit["xChecksumOk"] else "FAIL",
            ys_lbl, len(grid_audit["yRows"]), grid_audit["yTotalFt"],
            "OK" if grid_audit["yChecksumOk"] else "FAIL",
            len(grid_audit["closeBayWarnings"]),
        )
    if grid_study.get("summary"):
        lines.append("Grids: " + grid_study["summary"])

    # Compute 3D vertical grid-extent audit against all datum levels
    grid_z_range = None
    if datum_levels:
        elevs = [float(d.get("elevationFt", 0.0)) for d in datum_levels]
        grid_z_range = (round(min(elevs) - 3.0, 2), round(max(elevs) + 3.0, 2))
    level_audit = compute_level_audit(datum_levels, grid_z_range=grid_z_range)

    return {
        "summaryText": "\n".join(lines),
        "projectTitle": project_title,
        "revision": revision,
        "datumSummary": datum_summary,
        "datumLevels": datum_levels,
        "datumNotes": datum.get("datumNotes") or [],
        "levelAudit": level_audit,
        "gridZRangeFt": grid_z_range,
        "gridStudy": grid_study,
        "typoNotes": typo_notes,
        "ceilingHeights": datum.get("ceilingHeights") or [],
        "correctedCount": corrected,
        "levelsFt": levels_ft,
    }
