# -*- coding: utf-8 -*-
"""Single-category builder enforcing strict ownership (e.g. stairs own landings, never floors/slabs)."""
import json
import os
import sys
import uuid

EXT_ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
LIB_DIR = os.path.join(EXT_ROOT, "lib")
if LIB_DIR not in sys.path:
    sys.path.insert(0, LIB_DIR)

from pyrevit import forms
from beamforge import builder, config, panel_ui


CATEGORIES = ["foundation", "columns", "beams", "walls", "slabs", "stairs", "openings"]

uiapp = __revit__ if "__revit__" in globals() else None
doc = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else None
if doc is None:
    forms.alert("Open a Revit 2024 project before running Build Category.")
else:
    choice = forms.SelectFromList.show(CATEGORIES, title="Select Single Category to Build (Strict Ownership)")
    if choice:
        env = config.load_env()
        fx_path = panel_ui._resolve_repo_or_app_file(env, os.path.join("tests", "fixtures", "ground-floor-plan.expected.json"))
        if not fx_path:
            forms.alert("Fixture JSON not found (tests/fixtures/ground-floor-plan.expected.json).")
        else:
            with open(fx_path, "r") as f:
                ext = json.load(f)
            raw = panel_ui.extraction_to_elements(ext, 10.0, 5.0, 10.0, 10.0, keep_fixture_widths=True)
            pre = builder.prepare_floor_elements_for_build(raw)
            owned = builder.enforce_category_ownership(pre["elements"], only_category=choice)
            norm = builder.normalize_to_builder_json(pre["elements"], floor_name="Ground Floor", grids=ext.get("grids") or [])
            job = {
                "jobId": uuid.uuid4().hex,
                "floorName": "Ground Floor",
                "levelElevationFt": 0.0,
                "floorHeightFt": 10.0,
                "topLevelName": "Level 2",
                "topOfFootingLevelName": "Top of Footing",
                "footingTopOffsetFt": -4.0,
                "preNormalized": True,
                "datum": norm.get("datum"),
                "onlyCategory": choice,
                "transactionOrder": [choice],
                "elements": owned,
                "contextElements": pre["elements"],
                "createAnnotations": False,
            }
            res = builder.execute_job(doc, env, job)
            log_path = builder.write_import_log(env, {
                "floorName": "Ground Floor",
                "onlyCategory": choice,
                "newCount": res.get("newCount", 0),
                "updatedCount": res.get("updatedCount", 0),
                "skippedCount": res.get("skippedCount", 0),
                "invalidCount": res.get("invalidCount", 0),
                "skippedIds": res.get("skippedIds") or [],
                "errors": res.get("errors") or [],
                "records": res.get("outcomes") or [],
            }, floor_name="ground-floor-" + choice)
            forms.alert(
                "Category '{0}' complete:\nnew={1} updated={2} skipped={3} invalid={4}\nLog: {5}".format(
                    choice, res.get("newCount", 0), res.get("updatedCount", 0),
                    res.get("skippedCount", 0), res.get("invalidCount", 0), log_path
                )
            )
