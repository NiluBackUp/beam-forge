#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""Zero-dependency Beamforge MCP server (stdio JSON-RPC 2.0).

Exposes safe local Beamforge inspection/validation/export tools plus a
read-only Revit API documentation web lookup tool. Never leaks secrets (.env).
"""
import json
import os
import subprocess
import sys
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
        "name": "beamforge_validate_plan",
        "description": "Run Beamforge structural pre-build validation on a fixture JSON (columns, footings, walls, beams, stair windows, outdoor slabs).",
        "inputSchema": {
            "type": "object",
            "properties": {"fixturePath": {"type": "string", "default": "tests/fixtures/ground-floor-plan.expected.json"}},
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
    req = urllib.request.Request(url, headers={"User-Agent": "Beamforge-MCP/1.0"})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def _tool_status(args):
    base = (args.get("baseUrl") or "http://127.0.0.1:8765").rstrip("/")
    try:
        projects = _http_get_json(base + "/api/projects", timeout=4)
        lessons = _http_get_json(base + "/api/lessons", timeout=4)
        return {"ok": True, "backend": base, "projectCount": len(projects), "lessonCount": len(lessons)}
    except Exception as ex:
        return {"ok": False, "backend": base, "error": str(ex)}


def _tool_validate(args):
    from beamforge import builder, panel_ui
    rel = args.get("fixturePath") or "tests/fixtures/ground-floor-plan.expected.json"
    full = rel if os.path.isabs(rel) else os.path.join(REPO_ROOT, rel)
    if not os.path.isfile(full):
        return {"ok": False, "error": "Fixture not found: " + rel}
    with open(full, "r") as f:
        ext = json.load(f)
    raw = panel_ui.extraction_to_elements(ext, 10, 5, 10, 10, keep_fixture_widths=True)
    pre = builder.prepare_floor_elements_for_build(raw, existing_grids=ext.get("grids") or [])
    beams = [e for e in pre["elements"] if e["category"] == "beam"]
    cols = [e for e in pre["elements"] if e["category"] == "column"]
    abrupt = 0
    for i, b in enumerate(beams):
        for k in ("startFt", "endFt"):
            pt = b["geometry"][k]
            if not builder._beam_endpoint_connected((pt["x"], pt["y"]), i, beams, cols):
                abrupt += 1
    return {"ok": abrupt == 0, "stats": pre["stats"], "abruptBeamEnds": abrupt, "grids": pre["grids"]}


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
                "serverInfo": {"name": "beamforge-mcp", "version": "1.0.0"},
            },
        }
    if method == "tools/list":
        return {"jsonrpc": "2.0", "id": rid, "result": {"tools": TOOLS}}
    if method == "tools/call":
        name = params.get("name")
        args = params.get("arguments") or {}
        dispatch = {
            "beamforge_status": _tool_status,
            "beamforge_validate_plan": _tool_validate,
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
