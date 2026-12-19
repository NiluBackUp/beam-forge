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
    if projects:
        floors = json.loads(urlopen(base + "/api/projects/{0}/floors".format(projects[0]["id"])).read().decode("utf-8"))
        if floors:
            req = Request(base + "/api/floors/{0}/sync".format(floors[0]["id"]), data=b"{}", headers={"Content-Type": "application/json"})
            res = json.loads(urlopen(req).read().decode("utf-8"))
            forms.alert("Synced {0} elements. Deleted in Revit: {1}".format(res.get("checkedCount", 0), res.get("deletedInRevitCount", 0)))
except Exception as ex:
    forms.alert("Sync failed: " + str(ex))
