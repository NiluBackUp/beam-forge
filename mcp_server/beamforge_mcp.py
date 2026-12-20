#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Zero-dependency Beamforge MCP server (stdio JSON-RPC 2.0).

Exposes safe local Beamforge tools for:
- backend status & AI orchestrator team (never leaks .env / .env.local secrets)
- structural pre-build validation
- training export & lessons-learned lookup
- active-window / screen screenshot capture for visual AI critique
- Revit 3D orbit screenshot capture trigger (when Revit bridge is online)
- read-only Revit 2024 API documentation lookup
"""
import json
import os
import subprocess
import sys
import time
import urllib.parse
import urllib.request

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PY_LIB = os.path.join(REPO_ROOT, "revit", "Beamforge.extension", "lib")
if PY_LIB not in sys.path:
    sys.path.insert(0, PY_LIB)

TOOLS = [
    {
        "name": "beamforge_status",
        "description": "Check local Beamforge backend status (projects & lessons count; never returns secrets).",
        "inputSchema": {"type": "object", "properties": {"baseUrl": {"type": "string", "default": "http://127.0.0.1:8765"}}},
    },
    {
        "name": "beamforge_ai_providers",
        "description": "Inspect online 3-model AI orchestrator status (Gemini, Z.ai, Groq, OpenRouter, Cloudflare, SambaNova), daily budgets, privacy labels, and blocked providers. Never exposes API keys.",
        "inputSchema": {"type": "object", "properties": {"baseUrl": {"type": "string", "default": "http://127.0.0.1:8765"}}},
    },
    {
        "name": "beamforge_ai_usage",
        "description": "Check today's UTC free-tier request counts, 429s, schema voids, and latencies.",
        "inputSchema": {"type": "object", "properties": {"baseUrl": {"type": "string", "default": "http://127.0.0.1:8765"}}},
    },
    {
        "name": "beamforge_orchestrate_plan",
        "description": "Dry-run the AI orchestrator team roster, concurrency limits, budgets, and privacy notices (0 API calls).",
        "inputSchema": {"type": "object", "properties": {"baseUrl": {"type": "string", "default": "http://127.0.0.1:8765"}}},
    },
    {
        "name": "beamforge_validate_plan",
        "description": "Run Beamforge structural pre-build validation on a fixture JSON (columns, footings, walls, beams, stair windows, outdoor slabs).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "fixturePath": {"type": "string", "default": "tests/fixtures/ground-floor-plan.expected.json"},
                "isUpperFloor": {"type": "boolean", "default": False},
            },
        },
    },
    {
        "name": "beamforge_take_screenshot",
        "description": "Capture a PNG screenshot of the Revit 2024 window (or full screen) into %LOCALAPPDATA%\\Beamforge\\captures\\ for visual AI critique.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "label": {"type": "string", "default": "playtest"},
                "targetProcess": {"type": "string", "default": "Revit"},
            },
        },
    },
    {
        "name": "beamforge_list_lessons",
        "description": "Read the latest numbered sections from lessons-learned.md so AI agents reuse verified Beamforge rules.",
        "inputSchema": {
            "type": "object",
            "properties": {"lastSections": {"type": "integer", "default": 5}},
        },
    },
    {
        "name": "beamforge_export_training",
        "description": "Export approved Beamforge fixtures and lessons-learned rules into typed JSONL pairs under model-training/exports/.",
        "inputSchema": {"type": "object", "properties": {}},
    },
    {
        "name": "beamforge_lookup_revit_docs",
        "description": "Search Autodesk Revit 2024 API / public web reference summaries over HTTPS (read-only).",
        "inputSchema": {
            "type": "object",
            "required": ["query"],
            "properties": {"query": {"type": "string"}},
        },
    },
]


def _http_get_json(url, timeout=6):
    req = urllib.request.Request(url, headers={"User-Agent": "Beamforge-MCP/2.0"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def _http_post_json(url, body=None, timeout=8):
    data = json.dumps(body or {}).encode("utf-8")
    req = urllib.request.Request(url, data=data, method="POST",
                                 headers={"User-Agent": "Beamforge-MCP/2.0", "Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def _load_env_safe_flags():
    """Read only boolean configured status from .env.example/.env/.env.local — NEVER return secret values."""
    keys = {}
    for fname in (".env.example", ".env", ".env.local"):
        fpath = os.path.join(REPO_ROOT, fname)
        if not os.path.isfile(fpath):
            continue
        with open(fpath, "r", encoding="utf-8", errors="ignore") as f:
            for line in f:
                t = line.strip()
                if not t or t.startswith("#") or "=" not in t:
                    continue
                k, v = t.split("=", 1)
                val = v.strip().strip('"').strip("'")
                if val:
                    keys[k.strip()] = val
    return {
        "aiProvider": keys.get("AI_PROVIDER", "gemini"),
        "orchestratorMode": keys.get("AI_ORCHESTRATOR_MODE", "majority3"),
        "voteProviders": [x.strip() for x in keys.get("AI_VOTE_PROVIDERS", "gemini,zai,groq").split(",") if x.strip()],
        "substituteChain": [x.strip() for x in keys.get("AI_SUBSTITUTE_CHAIN", "openrouter,cloudflare,sambanova").split(",") if x.strip()],
        "layaOnlyOnTie": keys.get("LAYA_ONLY_ON_TIE", "true").lower() == "true",
        "configured": {
            "gemini": bool(keys.get("GEMINI_API_KEY")),
            "zai": bool(keys.get("ZAI_API_KEY")),
            "groq": bool(keys.get("GROQ_API_KEY")),
            "openrouter": bool(keys.get("OPENROUTER_API_KEY")),
            "cloudflare": bool(keys.get("CLOUDFLARE_API_TOKEN") and keys.get("CLOUDFLARE_ACCOUNT_ID")),
            "sambanova": bool(keys.get("SAMBANOVA_API_KEY")),
            "ollama": bool(keys.get("OLLAMA_BASE_URL")),
        },
        "models": {
            "gemini": keys.get("GEMINI_MODEL", ""),
            "zai": keys.get("ZAI_MODEL", "glm-4.6v-flash"),
            "groq": keys.get("GROQ_MODEL", "qwen/qwen3.8-27b"),
            "openrouter": keys.get("OPENROUTER_MODEL", "auto-free-vision-structured"),
            "cloudflare": keys.get("CLOUDFLARE_MODEL", ""),
            "sambanova": keys.get("SAMBANOVA_MODEL", ""),
        },
        "blockedProviders": ["cerebras", "mistral", "github"],
    }


def _tool_status(args):
    base = (args.get("baseUrl") or "http://127.0.0.1:8765").rstrip("/")
    try:
        projects = _http_get_json(base + "/api/projects", timeout=4)
        lessons = _http_get_json(base + "/api/lessons", timeout=4)
        return {"ok": True, "backend": base, "projectCount": len(projects), "lessonCount": len(lessons)}
    except Exception as ex:
        return {"ok": False, "backend": base, "error": str(ex), "envSummary": _load_env_safe_flags()}


def _tool_ai_providers(args):
    base = (args.get("baseUrl") or "http://127.0.0.1:8765").rstrip("/")
    try:
        return {"ok": True, "source": "backend", "data": _http_get_json(base + "/api/ai/providers", timeout=5)}
    except Exception:
        return {"ok": True, "source": "env-flags-only", "data": _load_env_safe_flags()}


def _tool_ai_usage(args):
    base = (args.get("baseUrl") or "http://127.0.0.1:8765").rstrip("/")
    try:
        return {"ok": True, "data": _http_get_json(base + "/api/ai/usage", timeout=5)}
    except Exception as ex:
        return {"ok": False, "error": str(ex)}


def _tool_orchestrate_plan(args):
    base = (args.get("baseUrl") or "http://127.0.0.1:8765").rstrip("/")
    try:
        return {"ok": True, "source": "backend", "plan": _http_post_json(base + "/api/ai/orchestrate/plan", {}, timeout=5)}
    except Exception:
        return {"ok": True, "source": "env-flags-only", "plan": _load_env_safe_flags()}


def _tool_validate(args):
    from beamforge import builder, panel_ui
    rel = args.get("fixturePath") or "tests/fixtures/ground-floor-plan.expected.json"
    is_upper = bool(args.get("isUpperFloor", False))
    full = rel if os.path.isabs(rel) else os.path.join(REPO_ROOT, rel)
    if not os.path.isfile(full):
        return {"ok": False, "error": "Fixture not found: " + rel}
    with open(full, "r", encoding="utf-8") as f:
        ext = json.load(f)
    raw = panel_ui.extraction_to_elements(ext, 10, 5, 10, 10, keep_fixture_widths=True)
    prefix = "L2" if is_upper else "GF"
    pre = builder.prepare_floor_elements_for_build(
        raw, existing_grids=ext.get("grids") or [], is_upper_floor=is_upper, floor_prefix=prefix
    )
    beams = [e for e in pre["elements"] if e["category"] == "beam"]
    cols = [e for e in pre["elements"] if e["category"] == "column"]
    abrupt = 0
    for i, b in enumerate(beams):
        for k in ("startFt", "endFt"):
            pt = b["geometry"][k]
            if not builder._beam_endpoint_connected((pt["x"], pt["y"]), i, beams, cols):
                abrupt += 1
    return {"ok": abrupt == 0, "stats": pre["stats"], "abruptBeamEnds": abrupt, "gridsCount": len(pre["grids"])}


def _tool_take_screenshot(args):
    label = "".join(ch if ch.isalnum() or ch in ("-", "_") else "-" for ch in str(args.get("label") or "playtest"))[:40]
    proc_name = str(args.get("targetProcess") or "Revit").strip()
    local_app = os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")
    out_dir = os.path.join(local_app, "Beamforge", "captures")
    os.makedirs(out_dir, exist_ok=True)
    ts = time.strftime("%Y%m%d-%H%M%S")
    out_path = os.path.join(out_dir, "{0}-{1}.png".format(label, ts))
    ps_script = os.path.join(REPO_ROOT, "scripts", "capture-and-review.ps1")
    if os.path.isfile(ps_script):
        cmd = [
            "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ps_script,
            "-Mode", "screenshot", "-TargetProcess", proc_name, "-OutPath", out_path,
        ]
        res = subprocess.run(cmd, capture_output=True, text=True, timeout=25)
        return {
            "ok": res.returncode == 0 and os.path.isfile(out_path),
            "path": out_path,
            "stdout": res.stdout.strip(),
            "stderr": res.stderr.strip(),
        }
    return {"ok": False, "error": "scripts/capture-and-review.ps1 not found"}


def _tool_list_lessons(args):
    n = max(1, min(20, int(args.get("lastSections") or 5)))
    path = os.path.join(REPO_ROOT, "lessons-learned.md")
    if not os.path.isfile(path):
        return {"ok": False, "error": "lessons-learned.md not found"}
    with open(path, "r", encoding="utf-8") as f:
        text = f.read()
    parts = text.split("\n## ")
    sections = []
    for p in parts[1:]:
        sections.append("## " + p.strip())
    return {"ok": True, "totalSections": len(sections), "sections": sections[-n:]}


def _tool_export_training(_args):
    script = os.path.join(REPO_ROOT, "model-training", "export_training_pairs.py")
    proc = subprocess.run([sys.executable, script], capture_output=True, text=True, timeout=30)
    return {"ok": proc.returncode == 0, "stdout": proc.stdout.strip(), "stderr": proc.stderr.strip()}


def _tool_lookup_docs(args):
    query = (args.get("query") or "").strip()
    if not query:
        return {"ok": False, "error": "query is required"}
    url = "https://api.duckduckgo.com/?format=json&no_html=1&q=" + urllib.parse.quote("Revit 2024 API " + query)
    try:
        data = _http_get_json(url, timeout=8)
        topics = []
        for t in (data.get("RelatedTopics") or [])[:5]:
            if isinstance(t, dict) and t.get("Text"):
                topics.append({"text": t.get("Text"), "url": t.get("FirstURL", "")})
        return {
            "ok": True,
            "heading": data.get("Heading") or "",
            "abstract": data.get("AbstractText") or "",
            "abstractUrl": data.get("AbstractURL") or "",
            "related": topics,
        }
    except Exception as ex:
        return {"ok": False, "error": str(ex)}


def _handle_request(req):
    method = req.get("method")
    rid = req.get("id")
    params = req.get("params") or {}

    if method == "initialize":
        return {
            "jsonrpc": "2.0",
            "id": rid,
            "result": {
                "protocolVersion": "2024-11-05",
                "capabilities": {"tools": {}},
                "serverInfo": {"name": "beamforge-mcp", "version": "2.0.0"},
            },
        }
    if method == "tools/list":
        return {"jsonrpc": "2.0", "id": rid, "result": {"tools": TOOLS}}
    if method == "tools/call":
        name = params.get("name")
        args = params.get("arguments") or {}
        dispatch = {
            "beamforge_status": _tool_status,
            "beamforge_ai_providers": _tool_ai_providers,
            "beamforge_ai_usage": _tool_ai_usage,
            "beamforge_orchestrate_plan": _tool_orchestrate_plan,
            "beamforge_validate_plan": _tool_validate,
            "beamforge_take_screenshot": _tool_take_screenshot,
            "beamforge_list_lessons": _tool_list_lessons,
            "beamforge_export_training": _tool_export_training,
            "beamforge_lookup_revit_docs": _tool_lookup_docs,
        }
        fn = dispatch.get(name)
        if not fn:
            return {"jsonrpc": "2.0", "id": rid, "error": {"code": -32601, "message": "Unknown tool: " + str(name)}}
        result = fn(args)
        return {"jsonrpc": "2.0", "id": rid, "result": {"content": [{"type": "text", "text": json.dumps(result, indent=2)}]}}
    if rid is None:
        return None
    return {"jsonrpc": "2.0", "id": rid, "error": {"code": -32601, "message": "Method not found: " + str(method)}}


def main():
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
            resp = _handle_request(req)
            if resp is not None:
                sys.stdout.write(json.dumps(resp) + "\n")
                sys.stdout.flush()
        except Exception as ex:
            sys.stdout.write(json.dumps({"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": str(ex)}}) + "\n")
            sys.stdout.flush()


if __name__ == "__main__":
    main()
