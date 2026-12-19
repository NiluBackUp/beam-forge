# -*- coding: utf-8 -*-
import os
import subprocess
import sys

EXT_ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
LIB_DIR = os.path.join(EXT_ROOT, "lib")
if LIB_DIR not in sys.path:
    sys.path.insert(0, LIB_DIR)

from beamforge import config as bf_config
from pyrevit import forms

env = bf_config.load_env()
root = env["BEAMFORGE_ROOT"]
candidates = [
    os.path.join(root, "Beamforge.exe"),
    os.path.join(root, "src", "Beamforge.Desktop", "bin", "Release", "net8.0-windows", "Beamforge.exe"),
    os.path.join(root, "src", "Beamforge.Desktop", "bin", "Debug", "net8.0-windows", "Beamforge.exe"),
]
exe = next((p for p in candidates if os.path.isfile(p)), None)
if exe:
    try:
        from System.Diagnostics import Process, ProcessStartInfo
        psi = ProcessStartInfo()
        psi.FileName = exe
        psi.WorkingDirectory = root
        psi.UseShellExecute = True
        Process.Start(psi)
    except Exception:
        subprocess.Popen([exe], cwd=root)
else:
    host = env.get("BEAMFORGE_HOST", "127.0.0.1")
    port = env.get("BEAMFORGE_PORT", "8765")
    forms.alert("Beamforge.exe not found at {0}. Open http://{1}:{2} after starting the backend.".format(root, host, port))
