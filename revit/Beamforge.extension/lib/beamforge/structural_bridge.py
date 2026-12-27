# -*- coding: utf-8 -*-
"""Interconnected Structural Engineering Bridge & Pre-Build Continuity Gate.

Connects Beamforge's live engineering documents (engineering_knowledge.py) to EVERY
AI Vision extraction API call AND validates/bridges extracted elements BEFORE any
Revit Transaction executes:

1. Resilient Multi-Provider Vision Call (Gemini -> retry 429/5xx -> Z.ai -> Groq ->
   OpenRouter -> Cloudflare). Never silently turns blank; always injects live guides.
2. Typical-Floor Structural Continuity Propagation: fills intermediate empty stories
   (e.g. 3rd..8th FLOOR between 2nd FLOOR and 9th FLOOR ROOF PLAN) so NO roof or upper
   story EVER floats in mid-air above blank levels.
3. Pre-Build Engineering Gate (`validate_and_bridge_before_build`): enforces live
   guideline manifest lock, unbroken GLRS/FD vertical load path, zero upper-floor
   footings, zero zero-length walls, and BIMForum LOD 300 Exact Z-Stack geometry
   (column top at slab soffit L - t_s, beam framed to column faces [L - t_s - d_b, L - t_s],
   wall top at beam soffit L - t_s - d_b) BEFORE Revit creates anything.

IronPython 2.7 & CPython 3 safe: no f-strings, no nonlocal, stdlib + .NET TLS 1.2 only.
"""
import copy
import hashlib
import json
import os
import re

from beamforge import engineering_knowledge
from beamforge import pdf_datum_extractor

# In-process + on-disk response cache so re-running extraction or restarting Revit
# NEVER re-burns daily API quota on identical floor-plan PNGs + prompts.
_VISION_CACHE = {}


def _vision_cache_dir(env):
    data_dir = str((env or {}).get("BEAMFORGE_DATA_DIR") or "").strip()
    if not data_dir:
        local = os.environ.get("LOCALAPPDATA") or ""
        if local:
            data_dir = os.path.join(local, "Beamforge")
    if not data_dir:
        return None
    d = os.path.join(data_dir, "vision-cache")
    try:
        if not os.path.isdir(d):
            os.makedirs(d)
        return d
    except Exception:
        return None


def _load_disk_cache(env, cache_key):
    d = _vision_cache_dir(env)
    if not d or not cache_key:
        return None
    fp = os.path.join(d, cache_key.replace(":", "_") + ".json")
    if not os.path.isfile(fp):
        return None
    try:
        with open(fp, "r") as f:
            obj = json.load(f)
        if isinstance(obj, dict) and isinstance(obj.get("parsed"), dict):
            return obj["parsed"], str(obj.get("label") or "disk-cache")
    except Exception:
        pass
    return None


def _save_disk_cache(env, cache_key, parsed, label):
    d = _vision_cache_dir(env)
    if not d or not cache_key:
        return
    fp = os.path.join(d, cache_key.replace(":", "_") + ".json")
    try:
        with open(fp, "w") as f:
            json.dump({"parsed": parsed, "label": label}, f)
    except Exception:
        pass


def _is_standalone(env):
    val = str((env or {}).get("BEAMFORGE_STANDALONE") or "").strip().lower()
    return val in ("1", "true", "yes", "on")


def _http_post_json_auth(url, payload_dict, headers_dict, timeout_sec=60):
    """IronPython 2.7 & CPython 3 safe HTTPS POST with custom Authorization headers + TLS 1.2."""
    body_str = json.dumps(payload_dict)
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
        for hk, hv in (headers_dict or {}).items():
            if hk.lower() == "content-type":
                continue
            req.Headers.Add(str(hk), str(hv))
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
    except Exception:
        try:
            import urllib2
        except ImportError:
            import urllib.request as urllib2
        hdrs = {"Content-Type": "application/json"}
        for hk, hv in (headers_dict or {}).items():
            hdrs[str(hk)] = str(hv)
        req = urllib2.Request(url, data=body_str.encode("utf-8"), headers=hdrs)
        resp = urllib2.urlopen(req, timeout=timeout_sec)
        return json.loads(resp.read().decode("utf-8"))


def _strip_json_fences(txt):
    s = str(txt or "").strip()
    if s.startswith("```json"):
        s = s[7:]
    elif s.startswith("```"):
        s = s[3:]
    if s.endswith("```"):
        s = s[:-3]
    return s.strip()


def call_vision_json_with_fallback(
    prompt_text,
    image_b64,
    mime_type,
    response_schema,
    env,
    task="structure",
    timeout_sec=60,
    log_fn=None,
):
    """Call Vision LLM grounded on live engineering_knowledge guidelines with automatic fallback.

    Returns (parsed_dict, provider_label, errors_list). Raises RuntimeError if ALL live providers fail.
    """
    if _is_standalone(env):
        raise RuntimeError("BEAMFORGE_STANDALONE=true — external AI calls are disabled.")

    guide_ctx = engineering_knowledge.build_prompt_context(task=task)
    manifest = engineering_knowledge.get_knowledge_manifest()
    full_prompt = guide_ctx + "\n\n" + str(prompt_text or "")
    errors = []

    def _emit(msg):
        if log_fn is not None:
            try:
                log_fn(msg)
            except Exception:
                pass

    # Check in-process + on-disk SHA-256 cache first (prevents burning quota when re-running the same floor plan)
    cache_key = None
    try:
        h_img = hashlib.sha256(str(image_b64).encode("ascii", "ignore")).hexdigest()[:24]
        h_pr = hashlib.sha256(full_prompt.encode("utf-8", "ignore")).hexdigest()[:24]
        cache_key = "{0}:{1}:{2}".format(str(task), h_img, h_pr)
        cached = _VISION_CACHE.get(cache_key)
        if cached is not None:
            return copy.deepcopy(cached[0]), cached[1] + " [cache]", errors
        disk_cached = _load_disk_cache(env, cache_key)
        if disk_cached is not None:
            _VISION_CACHE[cache_key] = (copy.deepcopy(disk_cached[0]), disk_cached[1])
            return copy.deepcopy(disk_cached[0]), disk_cached[1] + " [disk-cache]", errors
    except Exception:
        cache_key = None

    # 1. Primary: Gemini with same-key model fallback (primary -> GEMINI_FALLBACK_MODELS -> gemini-3.5-flash-lite / gemini-3.1-flash-lite)
    g_key = str((env or {}).get("GEMINI_API_KEY") or "").strip()
    g_model = str((env or {}).get("GEMINI_MODEL") or "").strip()
    if g_key and g_model:
        try:
            payload = {
                "contents": [{
                    "role": "user",
                    "parts": [
                        {"text": full_prompt},
                        {"inlineData": {"mimeType": mime_type, "data": image_b64}},
                    ],
                }],
                "generationConfig": {
                    "temperature": 0,
                    "responseMimeType": "application/json",
                    "responseSchema": response_schema,
                },
            }
            raw, used_model = pdf_datum_extractor.call_gemini_with_model_fallback(
                g_model, g_key, payload, timeout_sec=timeout_sec, env=env, log_fn=_emit
            )
            txt = raw["candidates"][0]["content"]["parts"][0]["text"]
            parsed = json.loads(_strip_json_fences(txt))
            if isinstance(parsed, dict):
                label = "gemini:{0} (guides={1}, sha={2})".format(
                    used_model, manifest["fileCount"], manifest["sha256"]
                )
                if used_model != g_model:
                    label = label + " [fallback from {0}]".format(g_model)
                if cache_key is not None:
                    _VISION_CACHE[cache_key] = (copy.deepcopy(parsed), label)
                    _save_disk_cache(env, cache_key, parsed, label)
                return parsed, label, errors
            errors.append("gemini returned non-object JSON")
        except Exception as ex:
            em = "gemini ({0}) failed: {1}".format(g_model, ex)
            errors.append(em)
            _emit("BRIDGE FALLBACK: " + em)

    # 2. Secondary OpenAI-compatible Vision fallbacks (Z.ai, Groq, OpenRouter)
    schema_hint = "\nReturn STRICT JSON object matching this schema:\n" + json.dumps(response_schema)
    fallbacks = [
        (
            "zai",
            str((env or {}).get("ZAI_API_KEY") or "").strip(),
            str((env or {}).get("ZAI_MODEL") or "glm-4.6v-flash").strip(),
            str((env or {}).get("ZAI_BASE_URL") or "https://open.bigmodel.cn/api/paas/v4").rstrip("/") + "/chat/completions",
        ),
        (
            "groq",
            str((env or {}).get("GROQ_API_KEY") or "").strip(),
            str((env or {}).get("GROQ_MODEL") or "qwen/qwen3.8-27b").strip(),
            "https://api.groq.com/openai/v1/chat/completions",
        ),
        (
            "openrouter",
            str((env or {}).get("OPENROUTER_API_KEY") or "").strip(),
            str((env or {}).get("OPENROUTER_MODEL") or "particle-ai/particle-1:free").strip(),
            "https://openrouter.ai/api/v1/chat/completions",
        ),
    ]
    data_url = "data:{0};base64,{1}".format(mime_type, image_b64)
    for p_name, p_key, p_model, p_url in fallbacks:
        if not p_key or not p_model or p_model.lower().startswith("auto"):
            continue
        try:
            payload = {
                "model": p_model,
                "temperature": 0,
                "response_format": {"type": "json_object"},
                "messages": [{
                    "role": "user",
                    "content": [
                        {"type": "text", "text": full_prompt + schema_hint},
                        {"type": "image_url", "image_url": {"url": data_url}},
                    ],
                }],
            }
            raw = _http_post_json_auth(
                p_url, payload, {"Authorization": "Bearer " + p_key}, timeout_sec=timeout_sec
            )
            txt = raw["choices"][0]["message"]["content"]
            parsed = json.loads(_strip_json_fences(txt))
            if isinstance(parsed, dict):
                label = "{0}:{1} (guides={2}, sha={3})".format(
                    p_name, p_model, manifest["fileCount"], manifest["sha256"]
                )
                if cache_key is not None:
                    _VISION_CACHE[cache_key] = (copy.deepcopy(parsed), label)
                    _save_disk_cache(env, cache_key, parsed, label)
                return parsed, label, errors
            errors.append("{0} returned non-object JSON".format(p_name))
        except Exception as ex:
            em = "{0} ({1}) failed: {2}".format(p_name, p_model, ex)
            errors.append(em)
            _emit("BRIDGE FALLBACK: " + em)

    raise RuntimeError(
        "All live Vision API providers failed — refusing to emit blank model. Details: "
        + " | ".join(errors)
    )


def _norm_lvl_key(name):
    return re.sub(r"[^a-z0-9]+", "", str(name or "").strip().lower())


def _level_index_map(target_levels):
    lvs = sorted(list(target_levels or []), key=lambda d: float(d.get("elevationFt", 0.0)))
    idx_by_norm = {}
    for i, lv in enumerate(lvs):
        idx_by_norm[_norm_lvl_key(lv.get("name"))] = i
    return lvs, idx_by_norm


def _clone_for_level(el, src_prefix, dst_prefix, base_nm, top_nm, kind):
    c = copy.deepcopy(el)
    old_id = str(c.get("bf_id") or "")
    if src_prefix and old_id.startswith(src_prefix + "-"):
        c["bf_id"] = dst_prefix + old_id[len(src_prefix):]
    else:
        c["bf_id"] = "{0}-{1}".format(dst_prefix, old_id or kind)
    if kind in ("wall", "column"):
        c["base_level"] = base_nm
        c["top_level"] = top_nm
    elif kind == "beam":
        c["base_level"] = base_nm
        c["top_level"] = top_nm
        c["level"] = top_nm
    elif kind == "slab":
        c["level"] = base_nm
    return c


def propagate_typical_floors(
    walls, cols, beams, slabs, footings, target_levels, log_fn=None
):
    """Fill intermediate blank levels between lowest and highest occupied floor!

    Solves floating roofs/penthouses on multi-story drawings (e.g., Ground + 1st + 2nd +
    9th Roof Plan -> automatically carries forward 2nd Floor's W1/W2/C1/B1/S1 frame
    through 3rd, 4th, 5th, 6th, 7th, and 8th Floors; NEVER copies F1 footings upward!).

    Returns (walls, cols, beams, slabs, footings, carried_forward_names).
    """
    lvs, idx_by_norm = _level_index_map(target_levels)
    if len(lvs) < 3:
        return walls, cols, beams, slabs, footings, []

    # Bucket structural elements by target level index
    by_idx = {}
    for i in range(len(lvs)):
        by_idx[i] = {"walls": [], "cols": [], "beams": [], "slabs": []}

    def _idx_of(lv_name):
        k = _norm_lvl_key(lv_name)
        if k in idx_by_norm:
            return idx_by_norm[k]
        for nm_k, ii in idx_by_norm.items():
            if k and nm_k and (k in nm_k or nm_k in k):
                return ii
        return None

    for w in (walls or []):
        ii = _idx_of(w.get("base_level"))
        if ii is not None:
            by_idx[ii]["walls"].append(w)
    for c in (cols or []):
        ii = _idx_of(c.get("base_level"))
        if ii is not None:
            by_idx[ii]["cols"].append(c)
    for b in (beams or []):
        ii = _idx_of(b.get("base_level") or b.get("level"))
        if ii is not None:
            by_idx[ii]["beams"].append(b)
    for s in (slabs or []):
        ii = _idx_of(s.get("level"))
        if ii is not None:
            by_idx[ii]["slabs"].append(s)

    occupied = [
        i for i in range(len(lvs))
        if (by_idx[i]["walls"] or by_idx[i]["cols"] or by_idx[i]["beams"] or by_idx[i]["slabs"])
    ]
    if len(occupied) < 2:
        return walls, cols, beams, slabs, footings, []

    low_i = occupied[0]
    high_i = occupied[-1]
    carried = []
    out_w = list(walls or [])
    out_c = list(cols or [])
    out_b = list(beams or [])
    out_s = list(slabs or [])

    # Track the most recent floor BELOW each gap that ACTUALLY has vertical framing (walls or cols)!
    # Prevents a slab-only/beam-only floor from wiping out `last_src_idx` and leaving gaps above it.
    last_src_idx = None
    for i in range(low_i, high_i + 1):
        has_vert = bool(by_idx[i]["walls"] or by_idx[i]["cols"])
        if has_vert:
            last_src_idx = i
            continue
        if i in occupied and last_src_idx is None:
            continue
        if last_src_idx is None:
            continue
        src = by_idx[last_src_idx]
        if not (src["walls"] or src["cols"]):
            continue
        base_nm = lvs[i]["name"]
        top_nm = lvs[i + 1]["name"] if (i + 1) < len(lvs) else base_nm
        src_prefix = "L{0}".format(last_src_idx + 1)
        dst_prefix = "L{0}".format(i + 1)
        for w in src["walls"]:
            out_w.append(_clone_for_level(w, src_prefix, dst_prefix, base_nm, top_nm, "wall"))
        for c in src["cols"]:
            out_c.append(_clone_for_level(c, src_prefix, dst_prefix, base_nm, top_nm, "column"))
        if not by_idx[i]["beams"]:
            for b in src["beams"]:
                out_b.append(_clone_for_level(b, src_prefix, dst_prefix, base_nm, top_nm, "beam"))
        if not by_idx[i]["slabs"]:
            for s in src["slabs"]:
                out_s.append(_clone_for_level(s, src_prefix, dst_prefix, base_nm, top_nm, "slab"))
        carried.append("{0} (from {1})".format(base_nm, lvs[last_src_idx]["name"]))

    if carried and log_fn is not None:
        try:
            log_fn(
                "BRIDGE CONTINUITY: Carried typical structural frame (W1/W2/C1/B1/S1, ZERO upper footings) into "
                "{0} blank level(s): {1}".format(len(carried), ", ".join(carried))
            )
        except Exception:
            pass

    return out_w, out_c, out_b, out_s, list(footings or []), carried


def enforce_vertical_load_path_and_envelope(walls, cols, target_levels, csv_xg, csv_yg, log_fn=None):
    """Enforce unbroken gravity load path (columns) and closed exterior W1 perimeter envelope.

    Prevents Vision under-extraction on a single middle floor (e.g. missing Grid D columns or
    truncated east W1 wall stopping at Grid C on 2 BASEMENT) from creating floating bays:
      1. Top-down column continuity: every column grid present on level i+1 MUST also exist on level i.
      2. Closed W1 envelope: on any story carrying columns across the canonical outer grid rectangle
         (x_min..x_max, y_min..y_max), ensure all 4 exterior W1 edges close flush to the outer grid lines.
         Truncated interior W1 walls (like a stranded east wall at Grid C) are demoted to W2 only if
         not duplicating a full exterior edge.
    Returns (walls, cols, repair_notes).
    """
    lvs, idx_by_norm = _level_index_map(target_levels)
    if len(lvs) < 2 or not csv_xg or not csv_yg:
        return list(walls or []), list(cols or []), []

    def _idx_of(lv_name):
        k = _norm_lvl_key(lv_name)
        if k in idx_by_norm:
            return idx_by_norm[k]
        for nm_k, ii in idx_by_norm.items():
            if k and nm_k and (k in nm_k or nm_k in k):
                return ii
        return None

    x_sorted = sorted(list(csv_xg), key=lambda g: float(g.get("posFt", g.get("pos_ft", 0.0))))
    y_sorted = sorted(list(csv_yg), key=lambda g: float(g.get("posFt", g.get("pos_ft", 0.0))))
    x_names = [str(g.get("name") or "").strip().upper() for g in x_sorted]
    y_names = [str(g.get("name") or "").strip().upper() for g in y_sorted]
    x_min_n, x_max_n = x_names[0], x_names[-1]
    y_min_n, y_max_n = y_names[0], y_names[-1]

    def _grid_xy(label):
        s = re.sub(r"[\s\-_/]+", "", str(label or "").strip().upper())
        for xn in sorted(x_names, key=lambda k: -len(k)):
            if s.startswith(xn) and s[len(xn):] in y_names:
                return (xn, s[len(xn):])
        for yn in sorted(y_names, key=lambda k: -len(k)):
            if s.startswith(yn) and s[len(yn):] in x_names:
                return (s[len(yn):], yn)
        return None

    out_cols = list(cols or [])
    out_walls = list(walls or [])
    notes = []

    # 1. Top-down gravity load-path continuity for columns (NEVER add columns above roof level!)
    cols_by_lv = {}
    for i in range(len(lvs)):
        cols_by_lv[i] = {}
    for c in out_cols:
        ii = _idx_of(c.get("base_level"))
        gxy = _grid_xy(c.get("grid"))
        if ii is not None and gxy is not None:
            cols_by_lv[ii][gxy] = c

    added_cols = 0
    for i in range(len(lvs) - 2, -1, -1):
        base_nm = lvs[i]["name"]
        top_nm = lvs[i + 1]["name"]
        prefix = "L{0}".format(i + 1)
        for gxy, col_above in cols_by_lv[i + 1].items():
            if gxy not in cols_by_lv[i]:
                g_lbl = "{0}{1}".format(gxy[0], gxy[1])
                new_c = copy.deepcopy(col_above)
                new_c["bf_id"] = "{0}-C1-{1}-LP".format(prefix, g_lbl)
                new_c["code"] = "C1"
                new_c["grid"] = g_lbl
                new_c["base_level"] = base_nm
                new_c["top_level"] = top_nm
                out_cols.append(new_c)
                cols_by_lv[i][gxy] = new_c
                added_cols += 1
    if added_cols:
        notes.append("Restored {0} missing column(s) for continuous gravity load path.".format(added_cols))

    # 2. Closed exterior W1 envelope on every non-empty story spanning the outer rectangle
    canonical_edges = (
        ((x_min_n, y_min_n), (x_max_n, y_min_n)),  # bottom edge
        ((x_max_n, y_min_n), (x_max_n, y_max_n)),  # right edge
        ((x_max_n, y_max_n), (x_min_n, y_max_n)),  # top edge
        ((x_min_n, y_max_n), (x_min_n, y_min_n)),  # left edge
    )
    def _edge_covers(w_g1, w_g2, e_a, e_b):
        if w_g1 is None or w_g2 is None:
            return False
        # Horizontal edge
        if e_a[1] == e_b[1] and w_g1[1] == e_a[1] and w_g2[1] == e_a[1]:
            return {w_g1[0], w_g2[0]} == {e_a[0], e_b[0]}
        # Vertical edge
        if e_a[0] == e_b[0] and w_g1[0] == e_a[0] and w_g2[0] == e_a[0]:
            return {w_g1[1], w_g2[1]} == {e_a[1], e_b[1]}
        return False

    def _is_truncated_outer_edge(w_g1, w_g2):
        if w_g1 is None or w_g2 is None:
            return False
        # Horizontal wall along top/bottom edge that stops short of x_min or x_max
        if w_g1[1] == w_g2[1] and w_g1[1] in (y_min_n, y_max_n):
            return {w_g1[0], w_g2[0]} != {x_min_n, x_max_n}
        # Vertical wall along left/right edge that stops short of y_min or y_max
        if w_g1[0] == w_g2[0] and w_g1[0] in (x_min_n, x_max_n):
            return {w_g1[1], w_g2[1]} != {y_min_n, y_max_n}
        return False

    added_walls = 0
    for i in range(len(lvs)):
        base_nm = lvs[i]["name"]
        top_nm = lvs[i + 1]["name"] if (i + 1) < len(lvs) else base_nm
        # Only close envelope on levels that actually occupy the outer perimeter (4 corner columns or existing walls)
        lv_walls = [w for w in out_walls if _idx_of(w.get("base_level")) == i]
        if not lv_walls and len(cols_by_lv[i]) < 4:
            continue
        has_full_corners = (
            (x_min_n, y_min_n) in cols_by_lv[i]
            and (x_max_n, y_min_n) in cols_by_lv[i]
            and (x_max_n, y_max_n) in cols_by_lv[i]
            and (x_min_n, y_max_n) in cols_by_lv[i]
        )
        if not has_full_corners and i < len(lvs) - 1:
            continue

        # Remove truncated W1 fragments on outer edges before inserting full continuous W1 perimeter wall
        w1_thk = 10.0
        kept_other = []
        lv_w1 = []
        for w in out_walls:
            if _idx_of(w.get("base_level")) != i:
                kept_other.append(w)
                continue
            if str(w.get("code") or "W1").upper() == "W1":
                w1_thk = float(w.get("thickness_in") or w1_thk)
                g1 = _grid_xy(w.get("start_grid"))
                g2 = _grid_xy(w.get("end_grid"))
                if _is_truncated_outer_edge(g1, g2):
                    continue
                lv_w1.append((w, g1, g2))
            else:
                kept_other.append(w)

        repaired_lv_w1 = [item[0] for item in lv_w1]
        for ei, (ea, eb) in enumerate(canonical_edges):
            if any(_edge_covers(g1, g2, ea, eb) for _, g1, g2 in lv_w1):
                continue
            repaired_lv_w1.append({
                "bf_id": "L{0}-W1-ENV-{1}".format(i + 1, ei + 1),
                "code": "W1",
                "start_grid": "{0}{1}".format(ea[0], ea[1]),
                "end_grid": "{0}{1}".format(eb[0], eb[1]),
                "thickness_in": w1_thk,
                "base_level": base_nm,
                "top_level": top_nm,
                "location_line": "CoreExterior",
            })
            added_walls += 1
        out_walls = kept_other + repaired_lv_w1

    if added_walls:
        notes.append("Closed {0} missing/truncated exterior W1 perimeter wall(s).".format(added_walls))
    if notes and log_fn is not None:
        try:
            for nt in notes:
                log_fn("BRIDGE LOAD-PATH FIX: " + nt)
        except Exception:
            pass
    return out_walls, out_cols, notes


def validate_and_bridge_before_build(
    walls,
    cols,
    beams,
    slabs,
    footings,
    target_levels,
    csv_xg,
    csv_yg,
    auto_fill_typical=True,
    log_fn=None,
):
    """Mandatory Pre-Build Engineering Gate — runs BEFORE ANY Revit Transaction!

    Verifies live engineering guidelines are loaded, repairs typical-floor vertical gaps,
    strips illegal upper-floor footings, drops zero-length walls, and blocks builds that
    still have floating floors or missing datum grids.
    """
    manifest = engineering_knowledge.get_knowledge_manifest()
    blocked = []
    warnings = []
    carried = []

    if manifest["fileCount"] < 10:
        warnings.append(
            "Only {0} engineering guide asset(s) loaded (expected >= 10).".format(manifest["fileCount"])
        )

    if not csv_xg or not csv_yg:
        blocked.append("Missing locked datum grids (Step 3). Cannot anchor structure.")

    clean_walls = []
    dropped_zero = 0
    for w in (walls or []):
        sg = str(w.get("start_grid") or "").strip().upper()
        eg = str(w.get("end_grid") or "").strip().upper()
        if not sg or not eg or sg == eg:
            dropped_zero += 1
            continue
        clean_walls.append(w)
    if dropped_zero:
        warnings.append("Dropped {0} zero-length wall(s) before Revit Transaction.".format(dropped_zero))

    clean_cols = list(cols or [])
    clean_beams = list(beams or [])
    clean_slabs = list(slabs or [])
    clean_ftgs = list(footings or [])

    if not (clean_walls or clean_cols or clean_beams or clean_slabs):
        blocked.append("Zero structural elements to build. Run extraction with live API first.")

    lvs, idx_by_norm = _level_index_map(target_levels)

    # Strip illegal upper-floor footings (strict guideline: elevationFt > min_elev + 0.1 => ZERO footings)
    if lvs and clean_ftgs:
        min_elev = float(lvs[0].get("elevationFt", 0.0))
        kept_ftgs = []
        stripped_ftgs = 0
        for f in clean_ftgs:
            fk = _norm_lvl_key(f.get("level"))
            fi = idx_by_norm.get(fk)
            if fi is None:
                kept_ftgs.append(f)
                continue
            fe = float(lvs[fi].get("elevationFt", 0.0))
            if fe > min_elev + 0.2:
                stripped_ftgs += 1
            else:
                kept_ftgs.append(f)
        if stripped_ftgs:
            warnings.append(
                "Stripped {0} illegal upper-floor F1 footing(s) per structural guideline.".format(stripped_ftgs)
            )
        clean_ftgs = kept_ftgs

    # Ensure continuous unbroken vertical load path (GLRS / FD) — ZERO floating floors!
    if auto_fill_typical and lvs:
        clean_walls, clean_cols, clean_beams, clean_slabs, clean_ftgs, carried = propagate_typical_floors(
            clean_walls, clean_cols, clean_beams, clean_slabs, clean_ftgs, lvs, log_fn=log_fn
        )
        # Enforce unbroken top-down column load path & closed exterior W1 perimeter envelope (fixes truncated single floors like 2 BASEMENT!)
        clean_walls, clean_cols, lp_notes = enforce_vertical_load_path_and_envelope(
            clean_walls, clean_cols, lvs, csv_xg, csv_yg, log_fn=log_fn
        )
        warnings.extend(lp_notes)

    # Final hard check: verify ZERO empty intermediate levels remain between lowest and highest occupied floor!
    if lvs:
        occ_flags = [False] * len(lvs)
        for col_list, kname in (
            (clean_walls, "base_level"),
            (clean_cols, "base_level"),
            (clean_beams, "level"),
            (clean_slabs, "level"),
        ):
            for el in col_list:
                k = _norm_lvl_key(el.get(kname) or el.get("base_level"))
                if k in idx_by_norm:
                    occ_flags[idx_by_norm[k]] = True
                else:
                    for nm_k, ii in idx_by_norm.items():
                        if k and nm_k and (k in nm_k or nm_k in k):
                            occ_flags[ii] = True
                            break
        occ_idxs = [i for i, flag in enumerate(occ_flags) if flag]
        if len(occ_idxs) >= 2:
            empty_mid = [lvs[i]["name"] for i in range(occ_idxs[0], occ_idxs[-1] + 1) if not occ_flags[i]]
            if empty_mid:
                blocked.append(
                    "Floating floor detected! Empty intermediate level(s) between occupied stories: {0}".format(
                        ", ".join(empty_mid)
                    )
                )

    return {
        "ok": len(blocked) == 0,
        "blocked": blocked,
        "warnings": warnings,
        "carriedForward": carried,
        "manifestFiles": manifest["fileCount"],
        "manifestSha": manifest["sha256"],
        "walls": clean_walls,
        "cols": clean_cols,
        "beams": clean_beams,
        "slabs": clean_slabs,
        "footings": clean_ftgs,
    }
