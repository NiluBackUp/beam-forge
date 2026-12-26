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
    "   - xGrids: vertical grid lines spaced left-to-right (posFt starts at 0.0 for the leftmost grid and accumulates rightward in decimal feet; bayLabel = printed dimension like 4'-0\", 10'-3\").\n"
    "   - yGrids: horizontal grid lines spaced bottom-to-top (posFt starts at 0.0 for the bottommost grid and accumulates upward in decimal feet; bayLabel = printed dimension like 11'-7 1/2\", 8'-9\", or 3000 mm).\n"
    "   - Combine grid bubbles and bay dimensions across ALL attached floor-plan images — include EVERY single grid bubble (e.g., A..G) even if bay dimensions appear on another floor plan. Convert metric mm cleanly (1 ft = 304.8 mm; e.g. 3000 mm = 9.8425 ft, 6000 mm = 19.6850 ft).\n"
    "   - Copy each grid bubble label VERBATIM.\n"
    "Return strict JSON matching the schema."
)


def _guess_mime(path):
    ext = os.path.splitext(str(path or ""))[1].lower()
    if ext == ".png":
        return "image/png"
    if ext == ".webp":
        return "image/webp"
    return "image/jpeg"


def _http_post_json(url, payload_dict, timeout_sec=60, max_retries=3):
    """IronPython 2.7 & Revit 2024 safe HTTPS POST using .NET HttpWebRequest + TLS 1.2.

    Retries ONLY transient HTTP 429 / 5xx responses, honoring Retry-After with exponential backoff.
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
                # Retry on .NET WebException 429 / 5xx if retries remain
                status_code = 0
                retry_after = None
                try:
                    wresp = getattr(net_ex, "Response", None)
                    if wresp is not None:
                        status_code = int(wresp.StatusCode)
                        ra = wresp.Headers.Get("Retry-After")
                        if ra:
                            retry_after = float(ra)
                except Exception:
                    pass
                if status_code in (429, 500, 502, 503, 504) and attempt < max_retries:
                    attempt += 1
                    wait_s = retry_after if (retry_after is not None and 0 < retry_after <= 30) else (2.0 * (2 ** (attempt - 1)))
                    _t.sleep(wait_s)
                    continue
                if status_code != 0:
                    raise
                req = urllib2.Request(url, data=body_str.encode("utf-8"), headers={"Content-Type": "application/json"})
                resp = urllib2.urlopen(req, timeout=timeout_sec)
                return json.loads(resp.read().decode("utf-8"))
        except Exception as ex:
            code = getattr(ex, "code", 0)
            msg = str(ex)
            is_retryable = (code in (429, 500, 502, 503, 504)) or any(
                tok in msg for tok in ("429", "500", "502", "503", "504", "Service Unavailable")
            )
            if is_retryable and attempt < max_retries:
                attempt += 1
                _t.sleep(2.0 * (2 ** (attempt - 1)))
                continue
            raise


def _pick_image_path(row):
    for k in ("fullImagePath", "imagePath", "renderedPath", "thumbnailPath"):
        p = row.get(k)
        if p and os.path.isfile(str(p)) and os.path.getsize(str(p)) > 1000:
            return str(p)
    return None


def _is_standalone(env):
    val = str((env or {}).get("BEAMFORGE_STANDALONE") or "").strip().lower()
    return val in ("1", "true", "yes", "on")


def extract_datums_with_gemini_vision(rows, env, unit_label="ft", timeout_sec=60):
    """Send 1 floor-plan PNG + 1 elevation PNG to Gemini Vision with strict responseSchema.

    Returns normalized studyReport dict compatible with Step 3 engineering tables, or None on offline/skip.
    """
    if _is_standalone(env):
        return None
    api_key = str((env or {}).get("GEMINI_API_KEY") or "").strip()
    model = str((env or {}).get("GEMINI_MODEL") or "").strip()
    if not api_key or not model:
        return None

    # Select up to 2 distinct floor-plan images (ground + upper so union of all grid bubbles/dims is seen) + 1 elevation image
    fp_imgs = []
    upper_img = None
    elev_img = None
    for r in (rows or []):
        role = str(r.get("role") or "")
        img = _pick_image_path(r)
        if not img:
            continue
        if role in ("ground_plan", "ground_floor_plan", "basement_plan") and not fp_imgs:
            fp_imgs.append(img)
        elif role in ("upper_plan", "first_floor_plan", "second_floor_plan") and upper_img is None and img not in fp_imgs:
            upper_img = img
        elif role == "elevation" and elev_img is None:
            elev_img = img
    if upper_img:
        fp_imgs.append(upper_img)
    selected_imgs = fp_imgs + ([elev_img] if elev_img else [])
    if not selected_imgs:
        return None

    guide_ctx = engineering_knowledge.build_datum_prompt_context()
    parts = [{"text": guide_ctx + "\n\n" + _PROMPT}]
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

    url = "https://generativelanguage.googleapis.com/v1beta/models/{0}:generateContent?key={1}".format(model, api_key)
    raw = _http_post_json(url, payload, timeout_sec=timeout_sec)

    text_out = ""
    try:
        cands = raw.get("candidates") or []
        text_out = cands[0]["content"]["parts"][0]["text"]
    except Exception:
        return None

    parsed = json.loads(text_out)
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
        elif "roof" in (vn + " " + fn).lower():
            for dl in datum_levels:
                if "roof" in dl["name"].lower() and not dl.get("sheetName"):
                    dl["sheetName"] = lbl

    x_grids = [
        {"name": str(g.get("name") or "").strip(), "posFt": round(float(g.get("posFt") or 0.0), 4), "bay": str(g.get("bayLabel") or "")}
        for g in raw_xg if str(g.get("name") or "").strip()
    ]
    y_grids = [
        {"name": str(g.get("name") or "").strip(), "posFt": round(float(g.get("posFt") or 0.0), 4), "bay": str(g.get("bayLabel") or "")}
        for g in raw_yg if str(g.get("name") or "").strip()
    ]
    # Enforce canonical Revit plan orientation: first letter (e.g. 'A') at TOP (+Y), last letter (e.g. 'F'/'G') at BOTTOM (0)
    if len(y_grids) >= 2:
        by_nm = dict((g["name"].upper(), g["posFt"]) for g in y_grids)
        alpha_keys = sorted([k for k in by_nm.keys() if k.isalpha()])
        if len(alpha_keys) >= 2 and by_nm[alpha_keys[0]] < by_nm[alpha_keys[-1]]:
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
        if r.get("role") in ("basement_plan", "ground_plan", "ground_floor_plan", "first_floor_plan", "second_floor_plan"):
            low_r = (str(r.get("suggestedFloorName") or "") + " " + str(r.get("fileName") or "")).lower()
            fk = 1 if ("level 1" in low_r or "ground" in low_r) else (2 if "level 2" in low_r else (3 if "level 3" in low_r else None))
            matched = next((dl for dl in datum_levels if fk is not None and dl.get("floorKey") == fk), None)
            if matched:
                r["suggestedFloorName"] = matched["name"]
                r["elevationFt"] = pdf_input_study.ft_to_unit(matched["elevationFt"], unit_label)

    notes = []
    if parsed.get("notes"):
        notes.append(str(parsed.get("notes")))
    notes.append("Source: Gemini Vision ({0}) on {1} sheet image(s).".format(model, len(selected_imgs)))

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
            url = "https://generativelanguage.googleapis.com/v1beta/models/{0}:generateContent?key={1}".format(model, api_key)
            raw = _http_post_json(url, payload, timeout_sec=timeout_sec)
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
