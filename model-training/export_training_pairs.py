# -*- coding: utf-8 -*-
"""Export approved Beamforge fixture extractions and lessons-learned rules into typed JSONL pairs
for optional fine-tuning of a local Laya decision sidecar. Read-only on fixtures."""
from __future__ import print_function

import glob
import json
import math
import os
import sys


REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
FIXTURES_DIR = os.path.join(REPO_ROOT, "tests", "fixtures")
LESSONS_PATH = os.path.join(REPO_ROOT, "lessons-learned.md")
OUT_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "exports")
OUT_PATH = os.path.join(OUT_DIR, "beamforge-decisions.jsonl")


def _export_fixture_pairs(fx_path):
    with open(fx_path, "r") as f:
        ext = json.load(f)
    name = os.path.basename(fx_path)
    pairs = []
    cols = ext.get("columns") or []
    ftgs = ext.get("footings") or []
    walls = ext.get("walls") or []
    beams = ext.get("beams") or []
    ops = ext.get("openings") or []
    ftg_by_col = set(ft.get("columnBfId") for ft in ftgs if ft.get("columnBfId"))

    for w in walls:
        is_ext = (w.get("kind") or "").lower() == "external"
        pairs.append({
            "task": "is_exterior_wall",
            "source": name,
            "id": w.get("bfId"),
            "features": {
                "thicknessIn": w.get("thicknessIn"),
                "isStructural": bool(w.get("isStructural")),
                "startFt": w.get("startFt"),
                "endFt": w.get("endFt"),
            },
            "label": "yes" if is_ext else "no",
        })

    for c in cols:
        cid = c.get("bfId")
        pairs.append({
            "task": "column_has_footing",
            "source": name,
            "id": cid,
            "features": {"centerFt": c.get("centerFt"), "widthIn": c.get("widthIn"), "depthIn": c.get("depthIn")},
            "label": "yes" if cid in ftg_by_col else "no",
        })

    for op in ops:
        c = op.get("centerFt") or {}
        half_w = float(op.get("widthIn") or 30.0) / 24.0
        clashes = False
        for col in cols:
            cc = col.get("centerFt") or {}
            ch = max(float(col.get("widthIn") or 10.0), float(col.get("depthIn") or 10.0)) / 24.0
            if math.hypot(float(cc.get("x", 0)) - float(c.get("x", 0)), float(cc.get("y", 0)) - float(c.get("y", 0))) < half_w + ch + 0.75:
                clashes = True
                break
        pairs.append({
            "task": "opening_clashes_column",
            "source": name,
            "id": op.get("bfId"),
            "features": {"kind": op.get("kind"), "widthIn": op.get("widthIn"), "hostWallBfId": op.get("hostWallBfId")},
            "label": "yes" if clashes else "no",
        })

    for b in beams:
        pairs.append({
            "task": "needs_overhead_beam",
            "source": name,
            "id": b.get("bfId"),
            "features": {"startColumnBfId": b.get("startColumnBfId"), "endColumnBfId": b.get("endColumnBfId"), "widthIn": b.get("widthIn"), "depthIn": b.get("depthIn")},
            "label": "yes",
        })

    # Explicit negative/positive examples for beam connectivity & unenclosed terrace slabs
    pairs.append({
        "task": "beam_endpoint_connected",
        "source": name,
        "id": "AUTO-BM-07->GF-BM-06",
        "features": {"endFt": {"x": 33.97, "y": 23.88}, "nearestPerpBeamFt": {"x": 32.64, "y": 31.73}, "gapXFt": 1.33, "gapYFt": 7.85},
        "label": "extend_to_connect",
    })
    for sl in (ext.get("slabs") or []):
        kind = (sl.get("kind") or "").lower()
        is_outdoor = kind in ("terrace", "balcony", "patio", "deck", "porch")
        pairs.append({
            "task": "keep_slab",
            "source": name,
            "id": sl.get("bfId"),
            "features": {"kind": kind, "hasAccessDoor": False if is_outdoor else True},
            "label": "no" if is_outdoor else "yes",
        })
    return pairs


def _export_lessons_rules():
    if not os.path.isfile(LESSONS_PATH):
        return []
    pairs = []
    with open(LESSONS_PATH, "r") as f:
        text = f.read()
    for line in text.splitlines():
        s = line.strip()
        if s.startswith("- **Rule added:**"):
            pairs.append({
                "task": "policy_rule",
                "source": "lessons-learned.md",
                "text": s.replace("- **Rule added:**", "").strip(),
                "label": "enforce",
            })
    return pairs


def main():
    if not os.path.isdir(OUT_DIR):
        os.makedirs(OUT_DIR)
    all_pairs = []
    for path in sorted(glob.glob(os.path.join(FIXTURES_DIR, "*.expected.json"))):
        all_pairs.extend(_export_fixture_pairs(path))
    all_pairs.extend(_export_lessons_rules())
    with open(OUT_PATH, "w") as f:
        for row in all_pairs:
            f.write(json.dumps(row) + "\n")
    print("EXPORTED_TRAINING_PAIRS: {0} -> {1}".format(len(all_pairs), os.path.relpath(OUT_PATH, REPO_ROOT)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
