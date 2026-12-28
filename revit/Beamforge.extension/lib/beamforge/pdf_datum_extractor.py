# -*- coding: utf-8 -*-
"""Real PDF Datum Extractor (Levels from Elevations, Grids from Floor Plans) inside Beamforge.

Uses Gemini Vision with strict responseSchema, temperature=0, and GEMINI_MODEL from .env
on the actual rendered PNG image(s) of the uploaded PDF — ZERO hardcoded projects.
Respects BEAMFORGE_STANDALONE=true (skips external AI cleanly and returns None).
IronPython 2.7 safe: no f-strings, no nonlocal, stdlib urllib2 + base64 + json only.
"""
import base64
import json
import os
try:
    import urllib2
except ImportError:
    import urllib.request as urllib2

from beamforge import pdf_input_study
from beamforge import engineering_knowledge


_RESPONSE_SCHEMA = {
    "type": "OBJECT",
    "properties": {
        "levels": {
            "type": "ARRAY",
            "items": {
                "type": "OBJECT",
                "properties": {
                    "name": {"type": "STRING"},
                    "elevationFt": {"type": "NUMBER"},
                    "isBuildingStory": {"type": "BOOLEAN"},
                },
                "required": ["name", "elevationFt", "isBuildingStory"],
            },
        },
        "xGrids": {
            "type": "ARRAY",
            "items": {
                "type": "OBJECT",
                "properties": {
                    "name": {"type": "STRING"},
                    "posFt": {"type": "NUMBER"},
                    "bayLabel": {"type": "STRING"},
                },
                "required": ["name", "posFt"],
            },
        },
        "yGrids": {
            "type": "ARRAY",
            "items": {
                "type": "OBJECT",
                "properties": {
                    "name": {"type": "STRING"},
                    "posFt": {"type": "NUMBER"},
                    "bayLabel": {"type": "STRING"},
                },
                "required": ["name", "posFt"],
            },
        },
        "notes": {"type": "STRING"},
    },
    "required": ["levels", "xGrids", "yGrids"],
}

_PROMPT = (
    "You are an expert BIM structural/architectural engineer reading actual construction PDF sheets.\n"
    "Extract ONLY what is explicitly printed on the attached image(s). NEVER invent missing values.\n"
    "1. From any ELEVATION sheet image, read EVERY horizontal datum level line and its vertical dimension chain.\n"
    "   - Anchor 0.0 ft at the GRADE line (e.g., EAST GRADE HT. / WEST GRADE HT. / GRADE).\n"
    "   - Levels labeled (BELOW GRADE) or below Grade MUST have NEGATIVE elevationFt (e.g., -17.8333 for 17'-10\" below).\n"
    "   - Accumulate all above-grade segments upward in decimal feet (1 in = 1/12 ft) and double-check against any overall dimension.\n"
    "   - Copy each level's name VERBATIM from the sheet.\n"
    "   - Set isBuildingStory=true for floor/roof plans (e.g. LEVEL 1, GRADE, LEVEL 3 FLOOR, ROOF PARAPET) and false for ceilings/screens.\n"
    "2. From any FLOOR PLAN sheet image, read EVERY circular/hex/square grid bubble (single letter A..Z or number 1..N) and its bay spacing dimension chain.\n"
    "   - CRITICAL AXIS ORIENTATION RULE: NEVER swap X and Y axes!\n"
    "     * xGrids: vertical grid lines whose bubbles sit along the BOTTOM or TOP edge, ordered strictly LEFT-TO-RIGHT (even if reverse alphabetical like E, D, C, B, A!). posFt starts at 0.0 for the leftmost grid bubble and accumulates rightward.\n"
    "     * yGrids: horizontal grid lines whose bubbles sit along the LEFT or RIGHT edge, ordered strictly BOTTOM-TO-TOP (e.g., 1, 2, 3, 4, 5 or A..H). posFt starts at 0.0 for the bottommost grid bubble and accumulates upward.\n"
    "   - CRITICAL PROPERTY LINE / SETBACK EXCLUSION RULE: NEVER include dimensions outside the outermost grid bubbles (such as PROPERTY LINE, SETBACK, LOT LINE, EAVES, ROAD, or thin wall-edge offsets like 152.4 mm / 2150 mm / 4150 mm) as grid bays! Start 0.0 at the FIRST grid bubble and stop at the LAST grid bubble.\n"
    "   - CHECKSUM RULE: Verify that the sum of bay dimensions between the first and last grid bubble EXACTLY equals the printed OVERALL building grid dimension (e.g., 3500+3800+4000+1445 = 12745 mm). If including an outer setback breaks that sum, EXCLUDE the setback.\n"
    "   - Convert metric mm cleanly (1 ft = 304.8 mm; e.g. 3000 mm = 9.8425 ft, 4000 mm = 13.1234 ft, 3555 mm = 11.6634 ft, 1445 mm = 4.7408 ft).\n"
    "   - Do NOT invent level names from class/sheet metadata like 'SECTION: CE III-3B'. Copy real elevation/grid bubble labels VERBATIM.\n"
    "Return strict JSON matching the schema."
)


def _guess_mime(path):
    ext = os.path.splitext(str(path or ""))[1].lower()
    if ext == ".png":
        return "image/png"
    if ext == ".webp":
        return "image/webp"
    return "image/jpeg"


DEFAULT_GEMINI_FALLBACK_MODELS = (
    "gemini-3.5-flash-lite",
    "gemini-3.1-flash-lite",
)

# In-process per-model cooldown map: model_name -> unix_ts when eligible again
_MODEL_COOLDOWNS = {}
_LAST_GEMINI_CALL_TS = [0.0]


def _read_http_error_body(ex):
    """Safely extract HTTP response body text from .NET WebException or urllib2 HTTPError."""
    try:
        wresp = getattr(ex, "Response", None)
        if wresp is not None:
            from System.IO import StreamReader
            from System.Text import Encoding
            sr = StreamReader(wresp.GetResponseStream(), Encoding.UTF8)
            txt = sr.ReadToEnd()
            sr.Close()
            return str(txt or "")
    except Exception:
        pass
    try:
        if hasattr(ex, "read"):
            raw = ex.read()
            if isinstance(raw, bytes):
                return raw.decode("utf-8", "ignore")
            return str(raw or "")
    except Exception:
        pass
    return str(ex or "")


def _is_hard_quota_429(err_text):
    """True when HTTP 429 means daily/account quota is exhausted (retrying same model won't help)."""
    low = str(err_text or "").lower()
    return any(tok in low for tok in (
        "exceeded your current quota",
        "quota exceeded",
        "perday",
        "per_day",
        "billing details",
        "limit: 0",
    ))


def build_gemini_model_chain(primary_model, env=None):
    """Ordered, deduplicated list of Gemini models: primary -> .env fallbacks -> live defaults."""
    chain = []
    seen = set()

    def _add(m):
        mm = str(m or "").strip()
        if mm and mm not in seen:
            seen.add(mm)
            chain.append(mm)

    _add(primary_model)
    extra = str((env or {}).get("GEMINI_FALLBACK_MODELS") or "").strip()
    if extra:
        for tok in extra.split(","):
            _add(tok)
    for tok in DEFAULT_GEMINI_FALLBACK_MODELS:
        _add(tok)
    return chain


def _http_post_json(url, payload_dict, timeout_sec=60, max_retries=3):
    """IronPython 2.7 & Revit 2024 safe HTTPS POST using .NET HttpWebRequest + TLS 1.2.

    Retries ONLY transient HTTP 429 / 5xx responses, honoring Retry-After with exponential backoff.
    Immediately raises on hard daily-quota 429 so caller can fail over to the next model fast.
    """
    import time as _t
    body_str = json.dumps(payload_dict)
    attempt = 0
    while True:
        try:
            try:
                from System.Net import HttpWebRequest, ServicePointManager, SecurityProtocolType
                from System.Text import Encoding
                from System.IO import StreamReader
                try:
                    ServicePointManager.SecurityProtocol = (
                        ServicePointManager.SecurityProtocol | SecurityProtocolType.Tls12
                    )
                except Exception:
                    pass
                req = HttpWebRequest.Create(url)
                req.Method = "POST"
                req.ContentType = "application/json"
                req.Timeout = int(timeout_sec * 1000)
                req.ReadWriteTimeout = int(timeout_sec * 1000)
                data = Encoding.UTF8.GetBytes(body_str)
                req.ContentLength = data.Length
                rs = req.GetRequestStream()
                rs.Write(data, 0, data.Length)
                rs.Close()
                resp = req.GetResponse()
                sr = StreamReader(resp.GetResponseStream(), Encoding.UTF8)
                raw_txt = sr.ReadToEnd()
                sr.Close()
                resp.Close()
                return json.loads(raw_txt)
            except Exception as net_ex:
                # Retry on .NET WebException transient 429 / 5xx if retries remain
                status_code = 0
                retry_after = None
                err_body = ""
                try:
                    wresp = getattr(net_ex, "Response", None)
                    if wresp is not None:
                        status_code = int(wresp.StatusCode)
                        ra = wresp.Headers.Get("Retry-After")
                        if ra:
                            retry_after = float(ra)
                        err_body = _read_http_error_body(net_ex)
                except Exception:
                    pass
                if status_code == 429 and _is_hard_quota_429(err_body):
                    raise RuntimeError("HTTP Error 429 (quota exhausted): " + err_body[:240])
                if status_code in (429, 500, 502, 503, 504) and attempt < max_retries:
                    attempt += 1
                    wait_s = retry_after if (retry_after is not None and 0 < retry_after <= 15) else min(8.0, 1.5 * (2 ** (attempt - 1)))
                    _t.sleep(wait_s)
                    continue
                if status_code != 0:
                    raise RuntimeError("HTTP Error {0}: {1}".format(status_code, (err_body or str(net_ex))[:240]))
                req = urllib2.Request(url, data=body_str.encode("utf-8"), headers={"Content-Type": "application/json"})
                resp = urllib2.urlopen(req, timeout=timeout_sec)
                return json.loads(resp.read().decode("utf-8"))
        except Exception as ex:
            code = getattr(ex, "code", 0)
            msg = str(ex)
            err_body = _read_http_error_body(ex) if code else msg
            if code == 429 and _is_hard_quota_429(err_body):
                raise RuntimeError("HTTP Error 429 (quota exhausted): " + err_body[:240])
            if "quota exhausted" in msg.lower():
                raise
            is_retryable = (code in (429, 500, 502, 503, 504)) or (
                any(tok in msg for tok in ("HTTP Error 500", "HTTP Error 502", "HTTP Error 503", "HTTP Error 504", "Service Unavailable"))
            )
            if is_retryable and attempt < max_retries:
                attempt += 1
                _t.sleep(min(8.0, 1.5 * (2 ** (attempt - 1))))
                continue
            raise


def call_gemini_with_model_fallback(primary_model, api_key, payload_dict, timeout_sec=60, env=None, log_fn=None, min_interval_sec=1.5):
    """Call Gemini generateContent across primary + fallback models with cooldown & pacing.

    Skips models recently marked quota-exhausted (600s) or 404 deprecated (3600s) so
    multi-floor extractions succeed fast instead of looping on 429.
    Returns (raw_response_dict, used_model_name).
    """
    import time as _t
    chain = build_gemini_model_chain(primary_model, env=env)
    now = _t.time()

    # Prefer models NOT currently cooling down; if all are cooling down, still try them in order
    ready = [m for m in chain if _MODEL_COOLDOWNS.get(m, 0.0) <= now]
    ordered = ready if ready else chain
    errors = []

    for idx, mdl in enumerate(ordered):
        # Gentle RPM pacing between consecutive calls
        elapsed = _t.time() - _LAST_GEMINI_CALL_TS[0]
        if elapsed < min_interval_sec:
            _t.sleep(min_interval_sec - elapsed)
        url = "https://generativelanguage.googleapis.com/v1beta/models/{0}:generateContent?key={1}".format(mdl, api_key)
        try:
            _LAST_GEMINI_CALL_TS[0] = _t.time()
            raw = _http_post_json(url, payload_dict, timeout_sec=timeout_sec, max_retries=2)
            if idx > 0 and log_fn is not None:
                try:
                    log_fn("GEMINI MODEL FALLBACK OK: switched {0} -> {1}".format(primary_model, mdl))
                except Exception:
                    pass
            return raw, mdl
        except Exception as ex:
            em = str(ex)
            low = em.lower()
            if "404" in low or "no longer available" in low or "not found" in low:
                _MODEL_COOLDOWNS[mdl] = _t.time() + 3600.0
            elif "quota exhausted" in low or _is_hard_quota_429(em):
                _MODEL_COOLDOWNS[mdl] = _t.time() + 600.0
            elif "429" in low or "too many requests" in low:
                _MODEL_COOLDOWNS[mdl] = _t.time() + 60.0
            elif "401" in low or "403" in low or "api_key_invalid" in low:
                # Auth failure affects ALL models on same key — fail fast!
                raise
            errors.append("{0}: {1}".format(mdl, em[:180]))
            if log_fn is not None:
                try:
                    log_fn("GEMINI MODEL FALLBACK: {0} failed ({1}) — trying next model...".format(mdl, em[:100]))
                except Exception:
                    pass

    raise RuntimeError("All Gemini models failed: " + " | ".join(errors))


_BAY_ARRAY_SCHEMA = {
    "type": "OBJECT",
    "properties": {
        "dimensionUnit": {"type": "STRING"},
        "xAxisLabelsLeftToRight": {"type": "ARRAY", "items": {"type": "STRING"}},
        "xAxisBayLabelsLeftToRight": {"type": "ARRAY", "items": {"type": "STRING"}},
        "xAxisOverallLabel": {"type": "STRING"},
        "yAxisLabelsTopToBottom": {"type": "ARRAY", "items": {"type": "STRING"}},
        "yAxisBayLabelsTopToBottom": {"type": "ARRAY", "items": {"type": "STRING"}},
        "yAxisOverallLabel": {"type": "STRING"},
        "roomAreaHintSqm": {"type": "NUMBER"},
    },
    "required": [
        "dimensionUnit",
        "xAxisLabelsLeftToRight", "xAxisBayLabelsLeftToRight",
        "yAxisLabelsTopToBottom", "yAxisBayLabelsTopToBottom",
    ],
}

_BAY_ARRAY_PROMPT = (
    "You are a senior structural BIM engineer reading structural GRID bubbles and printed BAY dimensions.\n"
    "Do NOT do mental arithmetic or cumulative sums — copy the exact printed strings verbatim.\n"
    "1. dimensionUnit: identify the EXACT drawing dimension unit from context (room areas, wall thickness, scale, ticks):\n"
    "   - 'ft-in' if dimensions look like 14'-0\", 11'-7 1/2\", 4'-6\"\n"
    "   - 'mm' if typical bay dimensions are 2400..12000 (e.g., 3500, 4000, 1445) and walls are 100..300\n"
    "   - 'cm' if typical bay dimensions are 240..1200 (e.g., 500, 333, 450) and walls are 15..40 (NOTE: 500 on a 1:100 plan with 41 M2 room IS 500 cm = 5000 mm, NOT 500 mm!)\n"
    "   - 'm' if typical bay dimensions are 2.4..12.0 (e.g., 5.00, 3.33, 4.20)\n"
    "   - 'in' if pure inches (e.g., 144, 168)\n"
    "2. xAxisLabelsLeftToRight: EVERY vertical grid line bubble printed along the TOP OR BOTTOM edge, strictly LEFT to RIGHT (keep exact printed order — e.g., ['A','B','C','D'], ['E','D','C','B','A'], or ['1','2','3','4','5','6','7','8','9','10']).\n"
    "3. xAxisBayLabelsLeftToRight: for EACH adjacent pair of xAxis bubbles (EXACTLY len(xAxisLabels)-1 strings!), copy the printed bay dimension verbatim (e.g., ['500','333','500'] or ['3500','3800','4000','1445'] or [\"4'-0\\\"\",\"14'-0\\\"\"]).\n"
    "   NEVER include outer wall-edge slivers (<250 mm like 152.4 / 10 / 40) or PROPERTY LINE / SETBACK dimensions outside the outermost grid bubbles (like 2150 or 4150 or 275).\n"
    "4. yAxisLabelsTopToBottom: EVERY horizontal grid line bubble printed along the LEFT OR RIGHT edge, strictly TOP to BOTTOM (keep exact printed order — e.g., ['1','2','3','4'] if 1 is at top, OR ['5','4','3','2','1'] if 5 is at top, OR ['A','B','C','D','E','F']).\n"
    "5. yAxisBayLabelsTopToBottom: for EACH adjacent pair of yAxis bubbles (EXACTLY len(yAxisLabels)-1 strings!), copy the printed bay dimension verbatim going TOP to BOTTOM.\n"
    "   If a bay is subdivided (e.g., 167 + 167 = 334), read the GRID-TO-GRID total chain (334 or 333), NOT interior door/window sub-dimensions!\n"
    "   NEVER include PROPERTY LINE / SETBACK dimensions outside the topmost or bottommost grid bubbles.\n"
    "6. xAxisOverallLabel / yAxisOverallLabel: printed overall building dimension (if shown, else '').\n"
    "7. roomAreaHintSqm: one printed room area in m^2 if visible (e.g., 41 for '41 M2'), else 0.\n"
    "Return strict JSON matching the schema. Verify len(bayLabels) == len(labels) - 1 BEFORE returning!"
)


def parse_dim_token_to_mm(token, unit_hint="mm"):
    """Parse any printed architectural dimension string (imperial ft-in, mm, cm, m, in) to mm deterministically."""
    import re as _re
    s = str(token or "").strip()
    if not s:
        return None
    s = s.replace(",", "").replace("\u2019", "'").replace("\u201d", '"').replace("\u2032", "'").replace("\u2033", '"')
    # 1. Imperial feet-inches (with optional fraction): e.g. 11'-7 1/2", 14'-0", 10' 6", 4'
    m_imp = _re.match(r"^\s*(\d+(?:\.\d+)?)\s*'\s*(?:-\s*|\s*)?(?:(\d+)(?:\s+(\d+)\s*/\s*(\d+))?\s*\"?)?\s*$", s)
    if m_imp and ("'" in s or str(unit_hint).lower() in ("ft-in", "ft")):
        ft = float(m_imp.group(1))
        inch = float(m_imp.group(2)) if m_imp.group(2) else 0.0
        if m_imp.group(3) and m_imp.group(4) and float(m_imp.group(4)) != 0.0:
            inch += float(m_imp.group(3)) / float(m_imp.group(4))
        return (ft * 12.0 + inch) * 25.4
    # 2. Explicit unit suffix
    m_suf = _re.match(r"^\s*(\d+(?:\.\d+)?)\s*(mm|cm|m|in|\")\s*$", s, _re.I)
    if m_suf:
        val = float(m_suf.group(1))
        u = m_suf.group(2).lower()
        if u == "mm":
            return val
        if u == "cm":
            return val * 10.0
        if u == "m":
            return val * 1000.0
        if u in ("in", '"'):
            return val * 25.4
    # 3. Bare number scaled by unit_hint
    m_num = _re.search(r"(\d+(?:\.\d+)?)", s)
    if not m_num:
        return None
    val = float(m_num.group(1))
    uh = str(unit_hint or "mm").strip().lower()
    if uh == "cm":
        return val * 10.0
    if uh == "m":
        return val * 1000.0
    if uh == "in":
        return val * 25.4
    if uh in ("ft", "ft-in"):
        return val * 304.8
    return val


def normalize_bays_to_mm(bay_labels, declared_unit="mm"):
    """Parse raw bay strings to mm AND apply hard structural-bay physics check against 10x/1000x unit errors."""
    u = str(declared_unit or "mm").strip().lower()
    if any("'" in str(bl or "") for bl in (bay_labels or [])):
        u = "ft-in"
    # Parse raw numeric values FIRST (without unit scaling) when bare numbers might be cm/m/mm
    raw_vals = []
    explicit_unit = (u == "ft-in")
    for bl in (bay_labels or []):
        s = str(bl or "").strip().lower()
        if any(tok in s for tok in ("mm", "cm", "m", "in", "'", '"')):
            explicit_unit = True
        v = parse_dim_token_to_mm(bl, unit_hint="mm" if not explicit_unit else u)
        if v is not None and v > 0.0:
            raw_vals.append(v)
    if not raw_vals:
        return [], u
    if explicit_unit:
        vals = []
        for bl in (bay_labels or []):
            v = parse_dim_token_to_mm(bl, unit_hint=u)
            if v is not None and v > 0.0:
                vals.append(v)
        return vals, u

    # Bare numeric array: apply physics check directly on raw median (real bays: 2.4 m .. 12.0 m!)
    svals = sorted(raw_vals)
    med = svals[len(svals) // 2]
    mx = max(svals)
    if med >= 1800.0:
        # Unambiguously millimeters (e.g., 3500, 3800, 4000, 1445)
        return raw_vals, "mm"
    if 150.0 <= med <= 999.0 and mx < 1600.0:
        # Unambiguously centimeters (e.g., 500, 333, 500 -> 5000, 3330, 5000 mm!)
        return [v * 10.0 for v in raw_vals], "cm"
    if 1.5 <= med <= 15.0 and mx < 30.0:
        # Unambiguously meters (e.g., 5.0, 3.33, 5.0 -> 5000, 3330, 5000 mm!)
        return [v * 1000.0 for v in raw_vals], "m"
    # Otherwise honor declared unit
    scale = 10.0 if u == "cm" else (1000.0 if u == "m" else (25.4 if u == "in" else 1.0))
    return [v * scale for v in raw_vals], u


def accumulate_grids_from_bays(labels, bays_mm, min_bay_mm=250.0, top_to_bottom=False):
    """Deterministically accumulate grid coordinates in ft from bay dimensions in mm (zero LLM arithmetic!).

    When top_to_bottom=True (for horizontal Y grids read from top edge down), reverses coordinates
    so Revit Y=0 sits at the BOTTOMMOST grid line and Y=span sits at the TOPMOST grid line!
    """
    lbls = [str(x or "").strip() for x in (labels or []) if str(x or "").strip()]
    bays = [float(b) for b in (bays_mm or []) if float(b) >= float(min_bay_mm)]
    if len(lbls) < 2 or len(bays) == 0:
        return []
    if len(bays) > len(lbls) - 1:
        bays = bays[:len(lbls) - 1]
    if not top_to_bottom:
        out = [{"name": lbls[0], "posFt": 0.0, "bay": ""}]
        acc_mm = 0.0
        for i, b_mm in enumerate(bays):
            if i + 1 >= len(lbls):
                break
            acc_mm += b_mm
            out.append({
                "name": lbls[i + 1],
                "posFt": round(acc_mm / 304.8, 4),
                "bay": "{0:g} mm".format(round(b_mm, 1)),
            })
        return out

    # Top-to-bottom input -> accumulate downward, then flip so bottommost grid = 0.0 ft, topmost = span!
    total_mm = sum(bays)
    top_down = [{"name": lbls[0], "mm": 0.0, "bay": ""}]
    acc = 0.0
    for i, b_mm in enumerate(bays):
        if i + 1 >= len(lbls):
            break
        acc += b_mm
        top_down.append({"name": lbls[i + 1], "mm": acc, "bay": "{0:g} mm".format(round(b_mm, 1))})
    out = []
    for i in range(len(top_down) - 1, -1, -1):
        cur = top_down[i]
        bay_lbl = top_down[i + 1]["bay"] if (i + 1) < len(top_down) else ""
        out.append({
            "name": cur["name"],
            "posFt": round((total_mm - cur["mm"]) / 304.8, 4),
            "bay": bay_lbl,
        })
    return out


def normalize_axis_direction(grids, axis_kind="Y"):
    """Kept for backward compatibility; top_to_bottom reading now handles exact Y direction directly."""
    return grids


def _cluster_1d(vals, tol):
    if not vals:
        return []
    vals = sorted(vals)
    groups = [[vals[0]]]
    for v in vals[1:]:
        if abs(v - groups[-1][-1]) <= tol:
            groups[-1].append(v)
        else:
            groups.append([v])
    return [sum(g) / float(len(g)) for g in groups]


def _pick_primary_plan_cluster(coords, gap_ft=22.0):
    """If an A1 sheet holds multiple side-by-side floor plans, return the first complete plan cluster."""
    if len(coords) < 3:
        return coords
    sc = sorted(coords)
    clusters = [[sc[0]]]
    for v in sc[1:]:
        if (v - clusters[-1][-1]) > gap_ft:
            clusters.append([v])
        else:
            clusters[-1].append(v)
    if len(clusters) == 1:
        return sc
    # Prefer the largest cluster with at least 2 axes; tie-break leftmost (Plan 1)
    best = max(clusters, key=lambda cl: (len(cl), -cl[0]))
    return best


def _is_non_grid_sheet(row):
    """True when a sheet is notes/cover/index/schedule/legend rather than a grid-bearing floor plan."""
    blob = " ".join([
        str((row or {}).get("fileName") or ""),
        str((row or {}).get("suggestedFloorName") or ""),
        str((row or {}).get("sheetTitle") or ""),
        str((row or {}).get("sheetNumber") or ""),
    ]).upper()
    bad = (
        "GENERAL NOTE", "DESIGN NOTE", "SHEET INDEX", "TITLE SHEET", "COVER",
        "LEGEND", "SYMBOL", "SCHEDULE", "SPECIFICATION", "STUDOCU",
        "TABLE OF CONTENT", "INDEX OF DRAWING", "DETAILS",
    )
    return any(tok in blob for tok in bad)


def _is_plan_role(role_str):
    return str(role_str or "") in (
        "ground_plan", "ground_floor_plan", "first_floor_plan",
        "second_floor_plan", "upper_plan", "basement_plan", "roof_plan",
    )


def extract_grids_from_cad_json(cad_json_path, snap_tol_ft=0.25):
    """Extract EXACT native vector grid coordinates (0.001 mm precision) directly from a DWG/DXF .cad.json sidecar.

    Handles multi-plan A1 sheets by isolating the primary plan cluster when grid gaps exceed 22 ft.
    Returns (x_grids, y_grids, 'cad_vector') or None if fewer than 2 X/Y grid lines exist.
    """
    if not cad_json_path or not os.path.isfile(str(cad_json_path)):
        return None
    try:
        with open(str(cad_json_path), "r") as f:
            data = json.load(f)
    except Exception:
        return None
    v_xs = []
    h_ys = []
    for ln in (data.get("lines") or []):
        lyr = str(ln.get("layer") or "").upper()
        if "GRID" not in lyr and "AXIS" not in lyr:
            continue
        s = ln.get("s") or {}
        e = ln.get("e") or {}
        x0, y0 = float(s.get("x", 0.0)), float(s.get("y", 0.0))
        x1, y1 = float(e.get("x", 0.0)), float(e.get("y", 0.0))
        dx, dy = abs(x1 - x0), abs(y1 - y0)
        length = (dx * dx + dy * dy) ** 0.5
        if length < 8.0:
            continue
        if dx < 0.15 and dy >= 8.0:
            v_xs.append(0.5 * (x0 + x1))
        elif dy < 0.15 and dx >= 8.0:
            h_ys.append(0.5 * (y0 + y1))

    xs = _pick_primary_plan_cluster(_cluster_1d(v_xs, snap_tol_ft))
    ys = _pick_primary_plan_cluster(_cluster_1d(h_ys, snap_tol_ft))
    if len(xs) < 2 or len(ys) < 2:
        return None

    # Snap ONLY real grid-bubble labels (GRID/AXIS/TEXT layer, 1-2 chars, excluding dimension numbers >= 100!)
    bubble_texts = []
    for tx in (data.get("texts") or []):
        t_lyr = str(tx.get("layer") or "").upper()
        if "DIM" in t_lyr or "NOTE" in t_lyr or "FURN" in t_lyr:
            continue
        t_raw = str(tx.get("text") or "").strip().upper()
        if not t_raw:
            continue
        is_grid_num = t_raw.isdigit() and 1 <= int(t_raw) <= 30 and len(t_raw) <= 2
        is_grid_alpha = t_raw.isalpha() and len(t_raw) == 1
        if not (is_grid_num or is_grid_alpha):
            continue
        p = tx.get("p") or {}
        prio = 0 if ("GRID" in t_lyr or "AXIS" in t_lyr) else 1
        bubble_texts.append((prio, t_raw, float(p.get("x", 0.0)), float(p.get("y", 0.0))))

    x_lo, x_hi = xs[0] - 8.0, xs[-1] + 8.0
    y_lo, y_hi = ys[0] - 8.0, ys[-1] + 8.0

    def _label_axis(coords, is_x):
        y_vals_all = [float((ln.get("s") or {}).get("y", 0.0)) for ln in (data.get("lines") or []) if "GRID" in str(ln.get("layer") or "").upper() or "AXIS" in str(ln.get("layer") or "").upper()]
        x_vals_all = [float((ln.get("s") or {}).get("x", 0.0)) for ln in (data.get("lines") or []) if "GRID" in str(ln.get("layer") or "").upper() or "AXIS" in str(ln.get("layer") or "").upper()]
        out = []
        used_lbls = set()
        min_c = coords[0]
        for idx, c in enumerate(coords):
            best_lbl = None
            best_key = (9, 9.9)
            for prio, t_raw, tx, ty in bubble_texts:
                if t_raw in used_lbls:
                    continue
                if is_x and not (x_lo <= tx <= x_hi):
                    continue
                if (not is_x) and not (y_lo <= ty <= y_hi):
                    continue
                d = abs(tx - c) if is_x else abs(ty - c)
                if d >= 2.5:
                    continue
                edge_pen = 0
                if is_x and y_vals_all:
                    if min(y_vals_all) + 6.0 < ty < max(y_vals_all) - 6.0:
                        edge_pen = 2
                elif (not is_x) and x_vals_all:
                    if min(x_vals_all) + 6.0 < tx < max(x_vals_all) - 6.0:
                        edge_pen = 2
                k = (prio + edge_pen, d)
                if k < best_key:
                    best_key = k
                    best_lbl = t_raw
            lbl = best_lbl if best_lbl else (str(idx + 1) if is_x else chr(ord("A") + (idx % 26)))
            used_lbls.add(lbl)
            bay_s = ""
            if idx > 0:
                bay_mm = (c - coords[idx - 1]) * 304.8
                bay_s = "{0:g} mm".format(round(bay_mm, 1))
            out.append({"name": lbl, "posFt": round(c - min_c, 4), "bay": bay_s})
        return out

    xg = _label_axis(xs, True)
    yg = _label_axis(ys, False)
    return xg, yg, "cad_vector"


def _score_bay_candidate(parsed, x_mm, y_mm, x_u, y_u):
    xl = [s for s in (parsed.get("xAxisLabelsLeftToRight") or []) if str(s or "").strip()]
    yl = [s for s in (parsed.get("yAxisLabelsTopToBottom") or []) if str(s or "").strip()]
    score = 0
    if len(xl) >= 2 and len(x_mm) == len(xl) - 1:
        score += 15
    if len(yl) >= 2 and len(y_mm) == len(yl) - 1:
        score += 15
    # Checksum bonus against printed overall dimension
    x_ov_raw = str(parsed.get("xAxisOverallLabel") or "").strip()
    y_ov_raw = str(parsed.get("yAxisOverallLabel") or "").strip()
    if x_ov_raw and x_mm:
        x_ov = parse_dim_token_to_mm(x_ov_raw, unit_hint=x_u)
        if x_ov and x_ov > 0 and abs(sum(x_mm) - x_ov) / x_ov <= 0.06:
            score += 8
    if y_ov_raw and y_mm:
        y_ov = parse_dim_token_to_mm(y_ov_raw, unit_hint=y_u)
        if y_ov and y_ov > 0 and abs(sum(y_mm) - y_ov) / y_ov <= 0.06:
            score += 8
    # Plausible bay range bonus (350 mm .. 18000 mm)
    for b in (x_mm + y_mm):
        if 350.0 <= b <= 18000.0:
            score += 2
        else:
            score -= 4
    return score


def extract_grids_deterministically_with_vision(plan_img_path, env, timeout_sec=60):
    """Multi-model unit-aware bay-array grid pass (zero LLM arithmetic, handles mm/cm/m/ft-in!).

    Tries primary & secondary model and picks the candidate with highest N/(N-1) & overall-checksum score.
    Returns (x_grids, y_grids, used_label) or None.
    """
    if _is_standalone(env) or not plan_img_path or not os.path.isfile(plan_img_path):
        return None
    # Priority #1: exact native vector CAD coordinates when a .cad.json sidecar exists!
    cad_cand = os.path.splitext(str(plan_img_path))[0] + ".cad.json"
    cad_res = extract_grids_from_cad_json(cad_cand)
    if cad_res is not None:
        return cad_res

    api_key = str((env or {}).get("GEMINI_API_KEY") or "").strip()
    model = str((env or {}).get("GEMINI_MODEL") or "").strip()
    if not api_key or not model:
        return None
    with open(plan_img_path, "rb") as f:
        b64 = base64.b64encode(f.read()).decode("ascii")
    payload = {
        "contents": [{
            "role": "user",
            "parts": [
                {"text": _BAY_ARRAY_PROMPT},
                {"inlineData": {"mimeType": _guess_mime(plan_img_path), "data": b64}},
            ],
        }],
        "generationConfig": {
            "temperature": 0,
            "responseMimeType": "application/json",
            "responseSchema": _BAY_ARRAY_SCHEMA,
        },
    }

    # Query up to 2 distinct models from .env chain and score by N/(N-1) + overall checksum + bay physics!
    try_models = build_gemini_model_chain(model, env=env)[:2]
    best = None
    best_score = -999
    for mdl in try_models[:2]:
        try:
            raw, used = call_gemini_with_model_fallback(mdl, api_key, payload, timeout_sec=timeout_sec, env=env)
            txt = raw["candidates"][0]["content"]["parts"][0]["text"]
            parsed = json.loads(txt)
            du = str(parsed.get("dimensionUnit") or "mm").strip().lower()
            x_mm, xu = normalize_bays_to_mm(parsed.get("xAxisBayLabelsLeftToRight"), du)
            y_mm, yu = normalize_bays_to_mm(parsed.get("yAxisBayLabelsTopToBottom"), du)
            sc = _score_bay_candidate(parsed, x_mm, y_mm, xu, yu)
            xg = accumulate_grids_from_bays(parsed.get("xAxisLabelsLeftToRight"), x_mm, top_to_bottom=False)
            yg = accumulate_grids_from_bays(parsed.get("yAxisLabelsTopToBottom"), y_mm, top_to_bottom=True)
            if len(xg) >= 2 and len(yg) >= 2 and sc > best_score:
                best_score = sc
                best = (xg, yg, "{0}({1})".format(used, xu))
                # Perfect N/(N-1) + both checksums -> stop early (save quota!)
                if sc >= 46:
                    break
        except Exception:
            continue
    return best


def _pick_image_path(row):
    for k in ("fullImagePath", "imagePath", "renderedPath", "thumbnailPath"):
        p = row.get(k)
        if p and os.path.isfile(str(p)) and os.path.getsize(str(p)) > 1000:
            return str(p)
    return None


def _is_standalone(env):
    val = str((env or {}).get("BEAMFORGE_STANDALONE") or "").strip().lower()
    return val in ("1", "true", "yes", "on")


def _find_cad_json_for_row(row):
    """Resolve the .cad.json sidecar for a DWG/DXF row, including cropped sub-views inside cropped_views/."""
    import re as _re_cj
    explicit = str((row or {}).get("cadJsonPath") or "").strip()
    if explicit and os.path.isfile(explicit):
        return explicit
    img = _pick_image_path(row or {})
    if not img:
        return None
    direct = os.path.splitext(img)[0] + ".cad.json"
    if os.path.isfile(direct):
        return direct
    parent_dir = os.path.dirname(img)
    if os.path.basename(parent_dir).lower() == "cropped_views":
        base = os.path.splitext(os.path.basename(img))[0]
        base = _re_cj.sub(r"_v\d+$", "", base, flags=_re_cj.I)
        up = os.path.join(os.path.dirname(parent_dir), base + ".cad.json")
        if os.path.isfile(up):
            return up
    return None


def _pick_best_cad_grids_from_rows(rows):
    """Scan all non-notes/non-elevation rows with .cad.json sidecars and return the richest vector grid tuple."""
    best = None
    for r in (rows or []):
        role_s = str((r or {}).get("role") or "").lower()
        if role_s in ("elevation", "section", "notes", "cover", "schedule", "detail"):
            continue
        if _is_non_grid_sheet(r):
            continue
        cj = _find_cad_json_for_row(r)
        if not cj:
            continue
        cr = extract_grids_from_cad_json(cj)
        if cr is not None:
            if best is None or (len(cr[0]) + len(cr[1])) > (len(best[0]) + len(best[1])):
                best = cr
    return best


def extract_datums_with_gemini_vision(rows, env, unit_label="ft", timeout_sec=60):
    """Extract Levels + Grids from PDF/DWG sheets using native CAD vectors first + Gemini Vision strict JSON schema.

    - For DWG/DXF with .cad.json sidecars: extracts EXACT native vector grids (even if Gemini is offline/429).
    - For PDFs: runs Gemini Vision for Levels + unit-aware deterministic bay-array pass for Grids.
    Returns normalized studyReport dict compatible with Step 3 engineering tables, or None on offline/skip.
    """
    best_cad_res = _pick_best_cad_grids_from_rows(rows)
    standalone = _is_standalone(env)
    api_key = str((env or {}).get("GEMINI_API_KEY") or "").strip()
    model = str((env or {}).get("GEMINI_MODEL") or "").strip()
    can_call_ai = (not standalone) and bool(api_key) and bool(model)

    if not can_call_ai and best_cad_res is None:
        return None

    # Select up to 2 distinct floor-plan images (ground + upper) + up to 2 distinct elevation images (e.g., Front + Rear so basements are captured!)
    fp_imgs = []
    upper_img = None
    elev_imgs = []
    for r in (rows or []):
        role = str(r.get("role") or "")
        if role in ("ground_plan", "ground_floor_plan", "basement_plan", "upper_plan", "first_floor_plan", "second_floor_plan", "roof_plan"):
            if _is_non_grid_sheet(r):
                continue
        img = _pick_image_path(r)
        if not img:
            continue
        if role in ("ground_plan", "ground_floor_plan", "basement_plan") and not fp_imgs:
            fp_imgs.append(img)
        elif role in ("upper_plan", "first_floor_plan", "second_floor_plan", "roof_plan") and upper_img is None and img not in fp_imgs:
            upper_img = img
        elif role == "elevation" and len(elev_imgs) < 2 and img not in elev_imgs:
            elev_imgs.append(img)
    if upper_img:
        fp_imgs.append(upper_img)
    selected_imgs = fp_imgs + elev_imgs

    # Fallback: if roles weren't assigned yet, pick first non-notes image so DWG/PDF Vision still has context
    if not selected_imgs:
        for r in (rows or []):
            if _is_non_grid_sheet(r):
                continue
            img = _pick_image_path(r)
            if img:
                selected_imgs.append(img)
                break

    if not selected_imgs and best_cad_res is None:
        return None

    # Harvest explicit metric elevation callouts (e.g., -8.40, -5.60, -2.80, ±0.00, +2.80, +19.60) from ALL OCR rows
    # so Vision NEVER guesses arbitrary 12'-0" (3658 mm) floor heights when drawings print real elevations!
    import re as _re_el
    ocr_elev_hints = []
    seen_el = set()
    for r in (rows or []):
        nm_h = str(r.get("suggestedFloorName") or r.get("fileName") or "").strip()
        txt_h = str(r.get("ocrText") or "")
        for m in _re_el.findall(r"(?:±|\+\/\-|\+|\-)\s*\d{1,2}\.\d{2}\b", txt_h):
            val_clean = m.replace(" ", "")
            key = (nm_h[:28], val_clean)
            if key not in seen_el and len(ocr_elev_hints) < 24:
                seen_el.add(key)
                ocr_elev_hints.append("{0}: {1}m".format(nm_h[:28], val_clean))
    elev_hint_block = ""
    if ocr_elev_hints:
        elev_hint_block = (
            "\n\nPRINTED ELEVATION HINTS FROM SHEET OCR (convert meters to feet via 1 m = 3.28084 ft; DO NOT invent 12 ft/3658 mm story heights!):\n- "
            + "\n- ".join(ocr_elev_hints)
        )

    parsed = {}
    ai_err_note = ""
    if can_call_ai and selected_imgs:
        try:
            guide_ctx = engineering_knowledge.build_datum_prompt_context()
            parts = [{"text": guide_ctx + "\n\n" + _PROMPT + elev_hint_block}]
            for img_path in selected_imgs:
                with open(img_path, "rb") as f:
                    b64 = base64.b64encode(f.read()).decode("ascii")
                parts.append({
                    "inlineData": {
                        "mimeType": _guess_mime(img_path),
                        "data": b64,
                    }
                })

            payload = {
                "contents": [{"role": "user", "parts": parts}],
                "generationConfig": {
                    "temperature": 0,
                    "responseMimeType": "application/json",
                    "responseSchema": _RESPONSE_SCHEMA,
                },
            }

            raw, model = call_gemini_with_model_fallback(model, api_key, payload, timeout_sec=timeout_sec, env=env)
            cands = raw.get("candidates") or []
            text_out = cands[0]["content"]["parts"][0]["text"]
            parsed = json.loads(text_out)
        except Exception as _ai_ex:
            if best_cad_res is None:
                raise
            ai_err_note = "AI levels skipped ({0}); using exact native CAD vector grids.".format(str(_ai_ex)[:120])
            model = "cad_only"
    elif best_cad_res is not None:
        model = "cad_only"

    raw_levels = parsed.get("levels") or []
    raw_xg = parsed.get("xGrids") or []
    raw_yg = parsed.get("yGrids") or []

    datum_levels = []
    levels_ft = {}
    for i, lv in enumerate(raw_levels):
        nm = str(lv.get("name") or "").strip()
        if not nm:
            continue
        ef = round(float(lv.get("elevationFt") or 0.0), 4)
        is_story = bool(lv.get("isBuildingStory", True))
        low_nm = nm.lower()
        fk = 1 if "level 1" in low_nm else (2 if ("grade" in low_nm or "level 2" in low_nm or "level two" in low_nm) else (3 if "level 3" in low_nm else None))
        datum_levels.append({
            "name": nm,
            "elevationFt": ef,
            "createPlan": is_story,
            "floorKey": fk,
            "sheetName": "",
        })
        if fk is not None:
            levels_ft[fk] = ef

    # Map floor-plan sheets onto matching datum levels for Step 3 showcase
    for r in (rows or []):
        rr = str(r.get("role") or "")
        fn = str(r.get("fileName") or "").strip()
        sn = str(r.get("sheetNumber") or "").strip()
        vn = str(r.get("suggestedFloorName") or "").strip()
        lbl = ("{0} ({1})".format(vn, sn) if sn else (vn or fn))
        if rr in ("ground_plan", "ground_floor_plan"):
            for dl in datum_levels:
                if dl.get("floorKey") == 1 and not dl.get("sheetName"):
                    dl["sheetName"] = lbl
        elif rr in ("first_floor_plan",):
            for dl in datum_levels:
                if dl.get("floorKey") == 2 and not dl.get("sheetName"):
                    dl["sheetName"] = lbl
        elif rr in ("second_floor_plan",):
            for dl in datum_levels:
                if dl.get("floorKey") == 3 and not dl.get("sheetName"):
                    dl["sheetName"] = lbl
        elif rr == "roof_plan" or "roof" in (vn + " " + fn).lower() or "terrace" in (vn + " " + fn).lower():
            for dl in datum_levels:
                if ("roof" in dl["name"].lower() or "terrace" in dl["name"].lower()) and not dl.get("sheetName"):
                    dl["sheetName"] = lbl

    x_grids = [
        {"name": str(g.get("name") or "").strip(), "posFt": round(float(g.get("posFt") or 0.0), 4), "bay": str(g.get("bayLabel") or "")}
        for g in raw_xg if str(g.get("name") or "").strip()
    ]
    y_grids = [
        {"name": str(g.get("name") or "").strip(), "posFt": round(float(g.get("posFt") or 0.0), 4), "bay": str(g.get("bayLabel") or "")}
        for g in raw_yg if str(g.get("name") or "").strip()
    ]
    # Priority #1 for DWG/DXF: exact native vector grids already scanned from .cad.json sidecars!
    if best_cad_res is not None:
        x_grids, y_grids, bay_model = best_cad_res
        model = "{0}+bays:{1}".format(model, bay_model) if model != "cad_only" else bay_model
    elif can_call_ai:
        # Prefer deterministic bay-array extraction from the first real grid-bearing floor-plan image!
        plan_img_for_bays = None
        for r in (rows or []):
            if _is_plan_role(r.get("role")) and not _is_non_grid_sheet(r):
                p_cand = _pick_image_path(r)
                if p_cand:
                    plan_img_for_bays = p_cand
                    break
        if plan_img_for_bays:
            try:
                det_res = extract_grids_deterministically_with_vision(plan_img_for_bays, env, timeout_sec=timeout_sec)
                if det_res is not None:
                    x_grids, y_grids, bay_model = det_res
                    model = "{0}+bays:{1}".format(model, bay_model)
            except Exception:
                pass
    # Only flip Y for canonical A-at-top if Y itself contains pure letters AND is not intentionally reversed
    if len(y_grids) >= 2:
        by_nm = dict((g["name"].upper(), g["posFt"]) for g in y_grids)
        alpha_keys = sorted([k for k in by_nm.keys() if k.isalpha()])
        if len(alpha_keys) == len(y_grids) and len(alpha_keys) >= 2 and by_nm[alpha_keys[0]] < by_nm[alpha_keys[-1]] and "bays:" not in model:
            max_y = max(g["posFt"] for g in y_grids)
            for g in y_grids:
                g["posFt"] = round(max_y - g["posFt"], 4)
            y_grids.sort(key=lambda g: g["posFt"])

    grid_audit = pdf_input_study.compute_grid_audit(x_grids, y_grids)
    xs_lbl = ", ".join(r["name"] for r in grid_audit["xRows"])
    ys_lbl = ", ".join(r["name"] for r in reversed(grid_audit["yRows"]))
    g_sum = (
        "X=[{0}] ({1} lines, span={2:.2f} ft, checksum={3}) | "
        "Y=[{4}] ({5} lines, span={6:.2f} ft, checksum={7}) | "
        "Close-bay elbows (<3ft): {8} [Vision:{9}]"
    ).format(
        xs_lbl, len(grid_audit["xRows"]), grid_audit["xTotalFt"],
        "OK" if grid_audit["xChecksumOk"] else "FAIL",
        ys_lbl, len(grid_audit["yRows"]), grid_audit["yTotalFt"],
        "OK" if grid_audit["yChecksumOk"] else "FAIL",
        len(grid_audit["closeBayWarnings"]), model,
    )

    grid_z_range = None
    if datum_levels:
        elevs = [float(d["elevationFt"]) for d in datum_levels]
        grid_z_range = (round(min(elevs) - 3.0, 2), round(max(elevs) + 3.0, 2))
    level_audit = pdf_input_study.compute_level_audit(datum_levels, grid_z_range=grid_z_range)

    # Apply extracted datum elevations & verbatim names back onto Step 2 register rows
    for r in (rows or []):
        if r.get("role") in ("basement_plan", "ground_plan", "ground_floor_plan", "first_floor_plan", "second_floor_plan", "roof_plan"):
            low_r = (str(r.get("suggestedFloorName") or "") + " " + str(r.get("fileName") or "")).lower()
            fk = 1 if ("level 1" in low_r or "ground" in low_r) else (2 if "level 2" in low_r else (3 if "level 3" in low_r else None))
            matched = next((dl for dl in datum_levels if fk is not None and dl.get("floorKey") == fk), None)
            if matched:
                r["suggestedFloorName"] = matched["name"]
                r["elevationFt"] = pdf_input_study.ft_to_unit(matched["elevationFt"], unit_label)

    notes = []
    if parsed.get("notes"):
        notes.append(str(parsed.get("notes")))
    if ai_err_note:
        notes.append(ai_err_note)
    notes.append("Source: {0} on {1} sheet image(s).".format(model, len(selected_imgs)))

    from beamforge import datum_csv_bus
    csv_bus = datum_csv_bus.pack_csv_bus(datum_levels, x_grids, y_grids)

    return {
        "source": "gemini_vision",
        "datumCsv": csv_bus,
        "datumLevels": datum_levels,
        "levelAudit": level_audit,
        "levelsFt": levels_ft,
        "gridZRangeFt": grid_z_range,
        "datumNotes": notes,
        "gridStudy": {
            "xGrids": x_grids,
            "yGrids": y_grids,
            "audit": grid_audit,
            "summary": g_sum,
        },
        "summaryText": "Vision Study ({0}): {1} levels extracted | {2}".format(model, len(datum_levels), g_sum),
    }


_ANCHOR_SCHEMA = {
    "type": "OBJECT",
    "properties": {
        "xMinNorm": {"type": "NUMBER"},
        "xMaxNorm": {"type": "NUMBER"},
        "yTopNorm": {"type": "NUMBER"},
        "yBotNorm": {"type": "NUMBER"},
    },
    "required": ["xMinNorm", "xMaxNorm", "yTopNorm", "yBotNorm"],
}


def detect_sheet_grid_alignment(img_path, image_w_px, image_h_px, x_grids, y_grids, env, timeout_sec=30):
    """Locate outermost grid axes (e.g. Grid 1, Grid 10, Grid A, Grid F) inside a floor-plan PNG.

    Returns dict: {"origin_px": (ox, oy), "pixels_per_foot": ppf, "ok": bool}
    so Grid (min_X, min_Y) on the PDF locks EXACTLY onto Revit's (min_x_ft, min_y_ft).
    """
    xs = sorted(list(x_grids or []), key=lambda g: float(g.get("posFt", 0.0)))
    ys = sorted(list(y_grids or []), key=lambda g: float(g.get("posFt", 0.0)))
    x_span_ft = (float(xs[-1]["posFt"]) - float(xs[0]["posFt"])) if len(xs) >= 2 else 120.1667
    y_span_ft = (float(ys[-1]["posFt"]) - float(ys[0]["posFt"])) if len(ys) >= 2 else 37.0417
    x_min_nm = xs[0]["name"] if xs else "1"
    x_max_nm = xs[-1]["name"] if xs else "10"
    y_bot_nm = ys[0]["name"] if ys else "F"
    y_top_nm = ys[-1]["name"] if ys else "A"

    api_key = str((env or {}).get("GEMINI_API_KEY") or "").strip()
    model = str((env or {}).get("GEMINI_MODEL") or "").strip()
    if (not _is_standalone(env)) and api_key and model and os.path.isfile(img_path):
        try:
            with open(img_path, "rb") as f:
                b64 = base64.b64encode(f.read()).decode("ascii")
            guide_ctx = engineering_knowledge.build_datum_prompt_context()
            prompt = (
                guide_ctx + "\n\n"
                "Locate the exact centerlines of the 4 outermost structural GRID lines on this floor plan sheet "
                "(do NOT include the outer sheet border or title block).\n"
                "Return normalized coordinates from 0 to 1000 (0=left/top edge of image, 1000=right/bottom edge of image):\n"
                "- xMinNorm: X of leftmost vertical dashed grid line (Grid '{0}')\n"
                "- xMaxNorm: X of rightmost vertical dashed grid line (Grid '{1}')\n"
                "- yTopNorm: Y of topmost horizontal dashed grid line (Grid '{2}')\n"
                "- yBotNorm: Y of bottommost horizontal dashed grid line (Grid '{3}')\n"
            ).format(x_min_nm, x_max_nm, y_top_nm, y_bot_nm)
            payload = {
                "contents": [{"role": "user", "parts": [
                    {"text": prompt},
                    {"inlineData": {"mimeType": _guess_mime(img_path), "data": b64}},
                ]}],
                "generationConfig": {
                    "temperature": 0,
                    "responseMimeType": "application/json",
                    "responseSchema": _ANCHOR_SCHEMA,
                },
            }
            raw, model = call_gemini_with_model_fallback(model, api_key, payload, timeout_sec=timeout_sec, env=env)
            txt = raw["candidates"][0]["content"]["parts"][0]["text"]
            res = json.loads(txt)
            x1_px = (float(res["xMinNorm"]) / 1000.0) * float(image_w_px)
            x2_px = (float(res["xMaxNorm"]) / 1000.0) * float(image_w_px)
            yt_px = (float(res["yTopNorm"]) / 1000.0) * float(image_h_px)
            yb_px = (float(res["yBotNorm"]) / 1000.0) * float(image_h_px)
            if (x2_px - x1_px) > 50.0 and (yb_px - yt_px) > 30.0:
                ppf_x = (x2_px - x1_px) / max(x_span_ft, 1.0)
                return {
                    "ok": True,
                    "origin_px": (x1_px, yb_px),
                    "pixels_per_foot": ppf_x,
                    "target_ft": (float(xs[0]["posFt"]) if xs else 0.0, float(ys[0]["posFt"]) if ys else 0.0),
                    "source": "vision_grid_anchor",
                }
        except Exception:
            pass

    # Fallback: Arch D 36"x24" @ 3/16"=1'-0" (192 ft wide)
    ppf_fb = float(image_w_px) / 192.0
    return {
        "ok": False,
        "origin_px": (float(image_w_px) * 0.13, float(image_h_px) * 0.72),
        "pixels_per_foot": ppf_fb,
        "target_ft": (0.0, 0.0),
        "source": "arch_d_fallback",
    }
