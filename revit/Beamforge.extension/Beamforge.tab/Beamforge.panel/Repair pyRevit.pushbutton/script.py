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
setup_candidates = [
    os.path.join(root, "BeamforgeSetup.exe"),
    os.path.join(root, "src", "Beamforge.Installer", "bin", "Release", "net8.0-windows", "BeamforgeSetup.exe"),
    os.path.join(root, "src", "Beamforge.Installer", "bin", "Debug", "net8.0-windows", "BeamforgeSetup.exe"),
]
setup_exe = next((p for p in setup_candidates if os.path.isfile(p)), None)
if setup_exe:
    try:
        from System.Diagnostics import Process, ProcessStartInfo
        psi = ProcessStartInfo()
        psi.FileName = setup_exe
        psi.Arguments = "--repair"
        psi.WorkingDirectory = root
        psi.UseShellExecute = True
        Process.Start(psi)
    except Exception:
        subprocess.Popen([setup_exe, "--repair"], cwd=root)
    forms.alert("Launched Beamforge Repair flow.")
else:
    forms.alert("Run BeamforgeSetup.exe --repair to repair pyRevit config and curated family cache.")
