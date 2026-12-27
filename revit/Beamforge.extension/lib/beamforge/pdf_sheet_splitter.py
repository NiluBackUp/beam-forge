# -*- coding: utf-8 -*-
"""Multi-View Sheet Detector & Auto-Cropper for Beamforge.

Handles real construction PDFs where a SINGLE sheet contains multiple drawings
(e.g., Sheet 1 has Floor Plan 1 + Floor Plan 2; Sheet 2 has Floor Plan 3 + Floor Plan 4;
or A103 has South Elevation + Longitudinal Section on the same page).

Uses Gemini Vision (GEMINI_MODEL from .env, temperature=0, strict responseSchema)
via pdf_datum_extractor._http_post_json, crops each viewport via .NET System.Drawing
(IronPython 2.7 inside Revit 2024) or Pillow fallback (CPython), and expands the
Step 2 register list so EVERY sub-view gets its own role, Revit view name, preview,
datum analysis, and Step 4 structural extraction.
"""
import base64
import json
import os

from beamforge import pdf_datum_extractor
from beamforge import engineering_knowledge

_ALLOWED_ROLES = (
    "basement_plan",
    "ground_plan",
    "first_floor_plan",
    "second_floor_plan",
    "roof_plan",
    "elevation",
    "section",
    "foundation",
    "schedule",
    "reference",
)

_MULTI_VIEW_SCHEMA = {
    "type": "OBJECT",
    "properties": {
        "views": {
            "type": "ARRAY",
            "items": {
                "type": "OBJECT",
                "properties": {
                    "title": {"type": "STRING"},
                    "role": {"type": "STRING"},
                    "scaleHint": {"type": "STRING"},
                    "xMinNorm": {"type": "NUMBER"},
                    "yMinNorm": {"type": "NUMBER"},
                    "xMaxNorm": {"type": "NUMBER"},
                    "yMaxNorm": {"type": "NUMBER"},
                },
                "required": ["title", "role", "xMinNorm", "yMinNorm", "xMaxNorm", "yMaxNorm"],
            },
        },
    },
    "required": ["views"],
}

_MULTI_VIEW_PROMPT = (
    "Inspect this architectural/structural drawing sheet image (from PDF, DWG, or DXF) and detect EVERY distinct drawing viewport on the page.\n"
    "A single sheet may contain:\n"
    "- 1 single drawing (e.g., one full-sheet floor plan, cover sheet, or general notes), OR\n"
    "- 2 or more drawings (e.g., 'Ground Floor Plan' and 'First Floor Plan' side-by-side, 'Roof Plan' + 'Section C-C', or 'Elevation W/X/Y/Z').\n"
    "Rules:\n"
    "1. Do NOT include the outer sheet border, title block column, or legend-only boxes as separate views unless the sheet has no drawings.\n"
    "2. For each distinct drawing viewport, return:\n"
    "   - title: verbatim callout/view title printed beneath or above that drawing (e.g., 'Level 1 - Floor Plan', 'South Elevation').\n"
    "   - role: strictly ONE of [basement_plan, ground_plan, first_floor_plan, second_floor_plan, roof_plan, elevation, section, foundation, schedule, reference].\n"
    "   - scaleHint: printed scale like '1:100', '1/8\" = 1\'-0\"', or ''.\n"
    "   - xMinNorm, yMinNorm, xMaxNorm, yMaxNorm: tight bounding box in 0..1000 normalized coordinates (0=left/top, 1000=right/bottom) including the drawing's grid bubbles and view title callout.\n"
    "3. Return views ordered left-to-right, top-to-bottom. Strict JSON only."
)


def normalize_role(role_raw, title_hint=""):
    combined = (str(title_hint or "") + " " + str(role_raw or "")).strip().lower().replace("-", "_").replace(" ", "_")
    r = str(role_raw or "reference").strip().lower().replace("-", "_").replace(" ", "_")
    if "basement" in combined or "sub_level" in combined or "cellar" in combined or "lower_level" in combined:
        return "basement_plan"
    if "schedule" in combined:
        return "schedule"
    if "elevation" in combined:
        return "elevation"
    if "section" in combined:
        return "section"
    if "foundation" in combined or "footing" in combined:
        return "foundation"
    if "roof_plan" in combined or "roof_framing" in combined or "terrace_plan" in combined or "mumty_plan" in combined or (r == "roof" or ("roof" in combined and "roof_line" not in combined)):
        return "roof_plan"
    if "ground" in combined or "main_level" in combined:
        return "ground_plan"
    if "1st_floor" in combined or "first_floor" in combined or "first_level" in combined or "level_2" in combined or "floor_2" in combined:
        return "first_floor_plan"
    if "2nd_floor" in combined or "second_floor" in combined or "second_level" in combined or "3rd_floor" in combined or "third_floor" in combined or "upper" in combined:
        return "second_floor_plan"
    if r in _ALLOWED_ROLES:
        return r
    if "level_1" in combined or "floor_1" in combined or "floor_plan_1" in combined:
        return "ground_plan"
    return "reference"


def crop_image_region(src_path, bbox_norm, dst_path, pad_px=12):
    """Crop normalized (0..1000) bbox from src_path into dst_path using .NET System.Drawing or PIL."""
    if not src_path or not os.path.isfile(src_path):
        return None
    x0n = max(0.0, min(999.0, float(bbox_norm.get("xMinNorm", 0.0))))
    y0n = max(0.0, min(999.0, float(bbox_norm.get("yMinNorm", 0.0))))
    x1n = max(x0n + 10.0, min(1000.0, float(bbox_norm.get("xMaxNorm", 1000.0))))
    y1n = max(y0n + 10.0, min(1000.0, float(bbox_norm.get("yMaxNorm", 1000.0))))

    parent = os.path.dirname(dst_path)
    if parent and not os.path.isdir(parent):
        os.makedirs(parent)

    # Primary path inside Revit 2024 IronPython 2.7: .NET System.Drawing
    try:
        import clr
        clr.AddReference("System.Drawing")
        from System.Drawing import Bitmap, Graphics, GraphicsUnit, Rectangle
        from System.Drawing.Imaging import ImageFormat
        src = Bitmap(str(src_path))
        try:
            w = src.Width
            h = src.Height
            rx = max(0, int((x0n / 1000.0) * w) - int(pad_px))
            ry = max(0, int((y0n / 1000.0) * h) - int(pad_px))
            rx2 = min(w, int((x1n / 1000.0) * w) + int(pad_px))
            ry2 = min(h, int((y1n / 1000.0) * h) + int(pad_px))
            rw = max(10, rx2 - rx)
            rh = max(10, ry2 - ry)
            rect = Rectangle(rx, ry, rw, rh)
            dst = Bitmap(rw, rh)
            try:
                g = Graphics.FromImage(dst)
                try:
                    g.DrawImage(src, Rectangle(0, 0, rw, rh), rect, GraphicsUnit.Pixel)
                finally:
                    g.Dispose()
                dst.Save(str(dst_path), ImageFormat.Png)
            finally:
                dst.Dispose()
        finally:
            src.Dispose()
        return str(dst_path)
    except Exception:
        pass

    # Clean fallback via Pillow (CPython tests)
    try:
        from PIL import Image
        im = Image.open(src_path)
        w, h = im.size
        rx = max(0, int((x0n / 1000.0) * w) - int(pad_px))
        ry = max(0, int((y0n / 1000.0) * h) - int(pad_px))
        rx2 = min(w, int((x1n / 1000.0) * w) + int(pad_px))
        ry2 = min(h, int((y1n / 1000.0) * h) + int(pad_px))
        im.crop((rx, ry, max(rx + 10, rx2), max(ry + 10, ry2))).save(dst_path, "PNG")
        return str(dst_path)
    except Exception:
        return None


def _is_standalone(env):
    return str((env or {}).get("BEAMFORGE_STANDALONE") or "").strip().lower() in ("1", "true", "yes", "on")


def detect_views_on_sheet(img_path, env, timeout_sec=45):
    """Detect all distinct viewports on a single sheet image via Gemini Vision.

    Returns list of view dicts (empty list on offline/error/standalone).
    """
    if _is_standalone(env) or not img_path or not os.path.isfile(img_path):
        return []
    api_key = str((env or {}).get("GEMINI_API_KEY") or "").strip()
    model = str((env or {}).get("GEMINI_MODEL") or "").strip()
    if not api_key or not model:
        return []

    with open(img_path, "rb") as f:
        b64 = base64.b64encode(f.read()).decode("ascii")
    guide_ctx = engineering_knowledge.build_sheet_split_prompt_context()
    payload = {
        "contents": [{
            "role": "user",
            "parts": [
                {"text": guide_ctx + "\n\n" + _MULTI_VIEW_PROMPT},
                {"inlineData": {"mimeType": pdf_datum_extractor._guess_mime(img_path), "data": b64}},
            ],
        }],
        "generationConfig": {
            "temperature": 0,
            "responseMimeType": "application/json",
            "responseSchema": _MULTI_VIEW_SCHEMA,
        },
    }
    raw, model = pdf_datum_extractor.call_gemini_with_model_fallback(model, api_key, payload, timeout_sec=timeout_sec, env=env)
    txt = raw["candidates"][0]["content"]["parts"][0]["text"]
    parsed = json.loads(txt)
    views = []
    for v in (parsed.get("views") or []):
        x0 = float(v.get("xMinNorm", 0.0))
        y0 = float(v.get("yMinNorm", 0.0))
        x1 = float(v.get("xMaxNorm", 1000.0))
        y1 = float(v.get("yMaxNorm", 1000.0))
        # Ignore tiny noisy slivers (<8% width or <8% height)
        if (x1 - x0) < 80.0 or (y1 - y0) < 80.0:
            continue
        v_title = " ".join(str(v.get("title") or "").strip().split())
        views.append({
            "title": v_title,
            "role": normalize_role(v.get("role"), title_hint=v_title),
            "scaleHint": str(v.get("scaleHint") or "").strip(),
            "xMinNorm": x0, "yMinNorm": y0, "xMaxNorm": x1, "yMaxNorm": y1,
        })
    return views


def split_multi_view_register_rows(rows, env, out_dir=None, log_fn=None):
    """Expand register rows that contain 2+ distinct drawing viewports into cropped sub-view rows.

    Returns (new_rows, stats_dict). Never loses single-view or reference sheets.
    """
    new_rows = []
    split_sheets = 0
    created_subviews = 0
    errors = []

    for r in (rows or []):
        # Avoid re-splitting already-cropped virtual sub-view rows
        if r.get("parentItemId"):
            new_rows.append(r)
            continue
        img_p = pdf_datum_extractor._pick_image_path(r)
        if not img_p:
            new_rows.append(r)
            continue
        try:
            views = detect_views_on_sheet(img_p, env)
        except Exception as ex:
            errors.append("{0}: {1}".format(r.get("fileName") or r.get("itemId"), ex))
            new_rows.append(r)
            continue

        if len(views) <= 1:
            # Single-view sheet: enrich name/role/scale only if missing or generic
            if len(views) == 1:
                v0 = views[0]
                if v0["title"] and not str(r.get("suggestedFloorName") or "").strip():
                    r["suggestedFloorName"] = v0["title"]
                if v0["scaleHint"] and not str(r.get("scaleHint") or "").strip():
                    r["scaleHint"] = v0["scaleHint"]
            new_rows.append(r)
            continue

        # Multi-view sheet detected: crop each viewport into its own PNG and expand into sub-view rows!
        split_sheets += 1
        base_id = str(r.get("itemId") or "drw")
        sheet_no = str(r.get("sheetNumber") or "").strip().upper()
        base_fname = str(r.get("fileName") or base_id)
        crop_root = out_dir or os.path.join(os.path.dirname(img_p), "cropped_views")
        total_v = len(views)
        if log_fn:
            log_fn("Multi-view sheet '{0}': detected {1} viewports — cropping...".format(base_fname, total_v))

        for idx, v in enumerate(views, start=1):
            sub_id = "{0}_v{1}".format(base_id, idx)
            dst_png = os.path.join(crop_root, "{0}.png".format(sub_id))
            cropped = crop_image_region(img_p, v, dst_png, pad_px=12)
            sub_row = dict(r)
            sub_row["itemId"] = sub_id
            sub_row["parentItemId"] = base_id
            sub_row["subViewIndex"] = idx
            sub_row["subViewCount"] = total_v
            sub_row["bboxNorm"] = {
                "xMinNorm": v["xMinNorm"], "yMinNorm": v["yMinNorm"],
                "xMaxNorm": v["xMaxNorm"], "yMaxNorm": v["yMaxNorm"],
            }
            sub_row["fileName"] = "{0} [{1}/{2}]".format(base_fname, idx, total_v)
            sub_row["role"] = v["role"]
            sub_row["selected"] = True
            sub_row["scaleHint"] = v["scaleHint"] or r.get("scaleHint") or ""
            v_title = v["title"] or "View {0}".format(idx)
            if sheet_no and not v_title.upper().startswith(sheet_no):
                sub_row["suggestedFloorName"] = "{0} - {1}".format(sheet_no, v_title)
            else:
                sub_row["suggestedFloorName"] = v_title
            sub_row["classificationSource"] = "vision_multi_view_crop"
            sub_row["confidence"] = 0.93
            if cropped and os.path.isfile(cropped):
                sub_row["fullImagePath"] = cropped
                sub_row["imagePath"] = cropped
                sub_row["thumbnailPath"] = cropped
            new_rows.append(sub_row)
            created_subviews += 1

    from beamforge import pdf_input_study
    ordered_rows = pdf_input_study.sort_rows_sequentially(new_rows)
    return ordered_rows, {
        "splitSheets": split_sheets,
        "createdSubviews": created_subviews,
        "totalRows": len(ordered_rows),
        "errors": errors,
    }
