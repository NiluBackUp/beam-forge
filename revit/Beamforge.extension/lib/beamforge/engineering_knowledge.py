# -*- coding: utf-8 -*-
"""Runtime Civil/Structural Engineering Knowledge & Guidelines Loader for Beamforge.

Dynamically reads docs/guides/*.md, config/*.json, and config/structural-training/*
from disk (with mtime-aware caching and SHA-256 manifest) so every Vision/LLM prompt
and validator is genuinely grounded in the live engineering guidelines — NEVER stale
hardcoded prose.

IronPython 2.7 & CPython 3 safe: no f-strings, no nonlocal, stdlib only.
"""
import hashlib
import io
import json
import os
import re

_CACHE = {"sig": None, "bundle": None}

_CORE_GUIDE_FILES = (
    ("config", "phase-rules.json"),
    ("config", "civil-engineering-glossary.json"),
    ("config", os.path.join("structural-training", "structural_knowledge.json")),
    ("config", os.path.join("structural-training", "structural_validation_rules.json")),
    ("config", os.path.join("structural-training", "revit_family_mapping.json")),
    ("config", os.path.join("structural-training", "rfi_rules.md")),
    ("config", os.path.join("structural-training", "examples.jsonl")),
    ("docs/guides", "guide.md"),
    ("docs/guides", "structural-modeling-concepts-guide.md"),
    ("docs/guides", "structural-intelligence-architecture.md"),
    ("docs/guides", "autocad-symbols-and-standards-guide.md"),
    ("docs/guides", "pdf-input-study-guide.md"),
    ("docs/guides", "BEAMFORGE-MASTER-GUIDE.md"),
    ("docs/guides", "domain-classification-matrix.json"),
)


def _find_root_dirs(explicit_root=None):
    """Return ordered list of candidate Beamforge root directories containing docs/guides or config."""
    candidates = []
    if explicit_root:
        candidates.append(explicit_root)
    env_root = os.environ.get("BEAMFORGE_HOME") or os.environ.get("BEAMFORGE_ROOT")
    if env_root:
        candidates.append(env_root)

    here = os.path.dirname(os.path.abspath(__file__))
    cur = here
    for _ in range(7):
        parent = os.path.dirname(cur)
        if parent == cur:
            break
        candidates.append(cur)
        cur = parent
    candidates.append(cur)

    local_app = os.environ.get("LOCALAPPDATA") or ""
    if local_app:
        candidates.append(os.path.join(local_app, "Programs", "Beamforge"))

    seen = set()
    uniq = []
    for c in candidates:
        nc = os.path.normcase(os.path.abspath(c))
        if nc in seen:
            continue
        seen.add(nc)
        if os.path.isdir(os.path.join(c, "docs", "guides")) or os.path.isdir(os.path.join(c, "config")):
            uniq.append(os.path.abspath(c))
    return uniq


def _read_text(path):
    try:
        with io.open(path, "r", encoding="utf-8") as f:
            return f.read()
    except Exception:
        with open(path, "r") as f:
            data = f.read()
            try:
                return data.decode("utf-8", "ignore")
            except Exception:
                return data


def _try_json(raw):
    if not raw:
        return None
    try:
        return json.loads(raw)
    except Exception:
        return None


def _resolve_asset(roots, folder, rel_name):
    rel = os.path.join(folder.replace("/", os.sep), rel_name)
    for r in roots:
        p = os.path.join(r, rel)
        if os.path.isfile(p):
            return p
    return None


def load_knowledge(explicit_root=None, force_reload=False):
    """Load all live engineering guides, glossary, and training files (mtime-cached)."""
    roots = _find_root_dirs(explicit_root)
    sig_parts = []
    resolved = []
    for folder, rel_name in _CORE_GUIDE_FILES:
        p = _resolve_asset(roots, folder, rel_name)
        key = folder + "/" + rel_name.replace("\\", "/")
        if p:
            try:
                st = os.stat(p)
                sig_parts.append("{0}:{1}:{2}".format(p, int(st.st_mtime), int(st.st_size)))
            except Exception:
                sig_parts.append(p)
        resolved.append((key, p))

    sig = "|".join(sig_parts)
    if (not force_reload) and explicit_root is None and _CACHE["sig"] == sig and _CACHE["bundle"] is not None:
        return _CACHE["bundle"]

    assets = {}
    parsed = {}
    manifest_files = []
    sha = hashlib.sha256()

    for key, p in resolved:
        if not p:
            continue
        raw = _read_text(p)
        assets[key] = raw
        try:
            raw_b = raw.encode("utf-8")
        except Exception:
            raw_b = raw
        sha.update((key + "\n").encode("utf-8"))
        sha.update(raw_b)
        manifest_files.append({"key": key, "chars": len(raw), "path": p})
        if key.endswith(".json"):
            obj = _try_json(raw)
            if obj is not None:
                parsed[key] = obj

    examples = []
    ex_raw = assets.get("config/structural-training/examples.jsonl", "")
    for line in ex_raw.splitlines():
        line = line.strip()
        if not line:
            continue
        obj = _try_json(line)
        if obj is not None:
            examples.append(obj)

    bundle = {
        "roots": roots,
        "assets": assets,
        "parsed": parsed,
        "examples": examples,
        "manifest": {
            "fileCount": len(manifest_files),
            "files": manifest_files,
            "totalChars": sum(x["chars"] for x in manifest_files),
            "sha256": sha.hexdigest()[:16],
        },
    }
    if explicit_root is None:
        _CACHE["sig"] = sig
        _CACHE["bundle"] = bundle
    return bundle


def get_knowledge_manifest(explicit_root=None):
    return load_knowledge(explicit_root=explicit_root)["manifest"]


def _extract_headings(md_text, limit=6, from_end=False):
    out = []
    for line in (md_text or "").splitlines():
        s = line.strip()
        if s.startswith("## "):
            title = s[3:].strip()
            if title and title not in out:
                out.append(title)
    if from_end:
        return out[-limit:] if limit > 0 else out
    return out[:limit]


def _compact_glossary(parsed):
    gl = parsed.get("config/civil-engineering-glossary.json") or {}
    elev = gl.get("elevationAbbreviations") or {}
    elem = gl.get("elementAbbreviations") or {}
    layers = gl.get("aiaNcsLayerMap") or {}
    sys_c = gl.get("structuralSystemConcepts") or {}

    elev_keys = ["TOS", "TOC", "TOB", "TOF", "FFL", "SSL", "NGL", "FGL", "PL", "US", "TO", "CLG"]
    elev_str = ", ".join("{0}={1}".format(k, str(elev[k]).split("(")[0].strip()) for k in elev_keys if k in elev)

    elem_keys = ["C1", "B1", "PB", "GB", "TB", "TG", "S1", "SOG", "WS", "F1", "W1", "W2", "SW", "LNT", "PRPT", "MMTY", "TYP", "UNO", "RFI"]
    elem_str = ", ".join("{0}".format(k) for k in elem_keys if k in elem)

    layer_str = ", ".join("{0}->{1}".format(k, (layers[k] or {}).get("beamforgeCode", "")) for k in sorted(layers.keys()) if (layers[k] or {}).get("beamforgeCode"))
    lines = []
    if elev_str:
        lines.append("Elevation Terms: " + elev_str)
    if elem_str:
        lines.append("Structural Terms: " + elem_str)
    if layer_str:
        lines.append("AIA/NCS Layer Map: " + layer_str)
    paths = sys_c.get("gravityLoadPaths") or []
    if paths:
        lines.append("Load Paths: " + " | ".join(paths[:3]))
    return lines


def _compact_training_rules(parsed):
    sk = parsed.get("config/structural-training/structural_knowledge.json") or {}
    vr = parsed.get("config/structural-training/structural_validation_rules.json") or {}
    pr = parsed.get("config/phase-rules.json") or {}
    lines = []
    stds = sk.get("standards") or []
    if stds:
        lines.append("Standards (verify_edition={0}): {1}".format(bool(sk.get("verify_edition", True)), ", ".join(stds)))
    rule = sk.get("rule") or ""
    if rule:
        lines.append("Golden Rule: " + rule)
    checks = vr.get("checks") or []
    if checks:
        lines.append("Validation Checks: " + ", ".join(checks) + " (missing=>" + str(vr.get("missing") or "revision_cloud_rfi") + ")")
    invs = vr.get("phase1Invariants") or []
    if invs:
        lines.append("Phase-1 Invariants: " + "; ".join(invs))
    defs = pr.get("defaults") or {}
    if defs:
        lines.append(
            "Defaults: W1={0}in, W2={1}in, min_jamb={2}ft, col_dedup={3}ft, sliver_beam_drop={4}ft".format(
                defs.get("exteriorWallThicknessIn", 10),
                defs.get("interiorWallThicknessIn", 5),
                defs.get("minOpeningJambClearanceFt", 0.9),
                defs.get("minColumnDedupDistFt", 2.8),
                defs.get("parallelSliverBeamDropFt", 2.0),
            )
        )
    return lines


def build_prompt_context(task="structure", explicit_root=None):
    """Build a concise, dynamically-loaded engineering guideline digest for any AI Vision task.

    task: 'datum' | 'sheet_split' | 'structure' | 'rfi_check'
    """
    bundle = load_knowledge(explicit_root=explicit_root)
    manifest = bundle["manifest"]
    parsed = bundle["parsed"]
    assets = bundle["assets"]

    lines = [
        "=== BEAMFORGE LIVE ENGINEERING GUIDELINES (files={0}, sha={1}) ===".format(
            manifest["fileCount"], manifest["sha256"]
        )
    ]
    lines.extend(_compact_training_rules(parsed))
    lines.extend(_compact_glossary(parsed))

    gl = parsed.get("config/civil-engineering-glossary.json") or {}
    z_env = (gl.get("structuralSystemConcepts") or {}).get("exactZStackEnvelope") or {}
    if task in ("structure", "rfi_check") and z_env:
        lines.append(
            "Exact Z-Stack: slab={0}; beam={1}; col={2}; wall={3}".format(
                z_env.get("slab", ""), z_env.get("beam", ""), z_env.get("column", ""), z_env.get("wall", "")
            )
        )
    join_h = gl.get("lod300JoinHierarchy") or []
    if task in ("structure",) and join_h:
        lines.append("LOD 300 Join Order: " + " -> ".join(join_h))

    if task == "datum":
        h = _extract_headings(assets.get("docs/guides/pdf-input-study-guide.md", ""), limit=5)
        if h:
            lines.append("PDF Input Rules Loaded: " + " | ".join(h))
        lines.append("Grids live on FLOOR PLANS (bubbles 1..N / A..Z). Levels live on ELEVATIONS/SECTIONS anchored at Grade=0.0 ft (below grade is NEGATIVE).")
    elif task == "sheet_split":
        h = _extract_headings(assets.get("docs/guides/pdf-input-study-guide.md", ""), limit=4)
        if h:
            lines.append("Sheet Rules Loaded: " + " | ".join(h))
        lines.append("Classify by Title Block first (A0xx Notes/Cover/Site/Roof=reference, A2xx=elevation, A3xx=section). Separate basement_plan from ground_plan strictly. Auto-crop multi-view sheets cleanly.")
    elif task == "structure":
        h = _extract_headings(assets.get("docs/guides/structural-modeling-concepts-guide.md", ""), limit=5)
        if h:
            lines.append("Structural Concepts Loaded: " + " | ".join(h))
        lines.append("GLRS/LLRS/FD: Keep continuous vertical load path (S1->B1->C1->F1). Zero footings on upper floors (elev > 0.1 ft). Frame slab openings on all 4 sides. Never invent missing grade/rebar/cover.")

    # Include compact relevant training examples for task grounding
    rel_ex = [ex for ex in (bundle["examples"] or []) if (ex.get("task") or "") in (task, "rfi_check", "z_stack", "footing_placement")]
    if rel_ex:
        ex_bits = ["[{0} => {1}]".format(ex.get("input", ""), ex.get("output", "")) for ex in rel_ex[:3]]
        lines.append("Training Examples: " + " ; ".join(ex_bits))

    # Include live marker from guide.md so edits to guide.md immediately reflect in prompt digest
    g_md = assets.get("docs/guides/guide.md", "")
    if g_md:
        gh = _extract_headings(g_md, limit=4, from_end=True)
        if gh:
            lines.append("Latest Active Guide Headings: " + " | ".join(gh))

    lines.append("=== END GUIDELINES ===")
    return "\n".join(lines)


def build_datum_prompt_context(explicit_root=None):
    return build_prompt_context(task="datum", explicit_root=explicit_root)


def build_sheet_split_prompt_context(explicit_root=None):
    return build_prompt_context(task="sheet_split", explicit_root=explicit_root)


def build_structure_prompt_context(explicit_root=None):
    return build_prompt_context(task="structure", explicit_root=explicit_root)


def validate_member_record(record, explicit_root=None):
    """Validate an engineering member record against structural_knowledge.json RFI rules.

    Missing concrete/steel grade, rebar, stirrups, cover, or anchorage emits RFI — NEVER invents values.
    """
    bundle = load_knowledge(explicit_root=explicit_root)
    sk = bundle["parsed"].get("config/structural-training/structural_knowledge.json") or {}
    req_map = sk.get("requiredForDetailing") or {}

    m_type = str((record or {}).get("type") or "").strip().lower()
    mark = str((record or {}).get("mark") or "").strip() or "UNKNOWN"
    source = str((record or {}).get("source") or "").strip()
    required = list(req_map.get(m_type) or [])

    missing = []
    for fld in required:
        val = (record or {}).get(fld)
        if val is None or (isinstance(val, str) and not val.strip()):
            missing.append(fld)

    if not source:
        missing.append("source")

    if missing:
        return {
            "ok": False,
            "mark": mark,
            "type": m_type,
            "validation": "revision_cloud_rfi",
            "missingFields": missing,
            "rfiNote": "RFI: Member '{0}' ({1}) missing {2}. Stop detailing this member; do not invent values.".format(
                mark, m_type, ", ".join(missing)
            ),
        }
    return {
        "ok": True,
        "mark": mark,
        "type": m_type,
        "validation": "approved",
        "missingFields": [],
        "rfiNote": "",
    }


def _safe_norm(s):
    return re.sub(r"\s+", " ", str(s or "")).strip()
