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
base = "http://{0}:{1}".format(env.get("BEAMFORGE_HOST", "127.0.0.1"), env.get("BEAMFORGE_PORT", "8765"))

try:
    projects = json.loads(urlopen(base + "/api/projects").read().decode("utf-8"))
    if not projects:
        forms.alert("No Beamforge projects found. Open Beamforge and upload a floor plan first.")
    else:
        proj = projects[0]
        floors = json.loads(urlopen(base + "/api/projects/{0}/floors".format(proj["id"])).read().decode("utf-8"))
        if not floors:
            forms.alert("No floors found in project " + proj["name"])
        else:
            choice = forms.SelectFromList.show([f["name"] + " (" + f["id"] + ")" for f in floors], title="Select Approved Floor to Build")
            if choice:
                fid = choice.split("(")[-1].rstrip(")")
                req = Request(base + "/api/floors/{0}/build".format(fid), data=b"{}", headers={"Content-Type": "application/json"})
                resp = json.loads(urlopen(req).read().decode("utf-8"))
                ok = resp.get("bridgeResponse", {}).get("ok", False)
                forms.alert("Build {0}! .dyn saved at: {1}".format("succeeded" if ok else "had errors", resp.get("dynBlobPath")))
except Exception as ex:
    forms.alert("Beamforge build trigger failed: " + str(ex))
