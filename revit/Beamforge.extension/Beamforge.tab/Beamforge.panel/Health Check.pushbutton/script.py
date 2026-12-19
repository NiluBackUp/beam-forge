# -*- coding: utf-8 -*-
import json
import os
import sys

EXT_ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
LIB_DIR = os.path.join(EXT_ROOT, "lib")
if LIB_DIR not in sys.path:
    sys.path.insert(0, LIB_DIR)

try:
    from urllib2 import Request, urlopen
except ImportError:
    from urllib.request import Request, urlopen

from beamforge import config as bf_config
from pyrevit import forms

env = bf_config.load_env()
bridge_ping_url = "http://{0}:{1}/beamforge/ping".format(env.get("PYREVIT_ROUTES_HOST", "127.0.0.1"), env.get("PYREVIT_ROUTES_PORT", "48884"))
backend_url = "http://{0}:{1}/api/health".format(env.get("BEAMFORGE_HOST", "127.0.0.1"), env.get("BEAMFORGE_PORT", "8765"))

uidoc = __revit__.ActiveUIDocument
doc = uidoc.Document if uidoc else None
lines = ["Beamforge Health Check (Revit {0})".format(__revit__.Application.VersionNumber)]
try:
    req = Request(bridge_ping_url, headers={"X-Beamforge-Token": env.get("BEAMFORGE_BRIDGE_TOKEN", "")})
    b_res = json.loads(urlopen(req).read().decode("utf-8"))
    lines.append("pyRevit Bridge: {0} (docOpen={1}, doc={2})".format(
        "OK" if b_res.get("ok") else "NOT READY",
        doc is not None,
        doc.Title if doc else "None"))
except Exception as ex:
    lines.append("pyRevit Bridge: ERROR - " + str(ex))

try:
    h_res = json.loads(urlopen(backend_url).read().decode("utf-8"))
    lines.append("Backend: OK (v{0}, families={1}/{2})".format(h_res.get("appVersion"), h_res["families"]["valid"], h_res["families"]["total"]))
except Exception as ex:
    lines.append("Backend: OFFLINE - " + str(ex))

forms.alert("\n".join(lines))
