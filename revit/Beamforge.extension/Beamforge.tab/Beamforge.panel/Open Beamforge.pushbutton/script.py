# -*- coding: utf-8 -*-
"""Opens the primary Beamforge modeless WPF panel inside Autodesk Revit 2024."""
import os
import sys
import traceback

EXT_ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
LIB_DIR = os.path.join(EXT_ROOT, "lib")
if LIB_DIR not in sys.path:
    sys.path.insert(0, LIB_DIR)

try:
    from pyrevit import forms
    from beamforge import panel_ui

    uiapp = __revit__ if "__revit__" in globals() else None
    doc = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else None
    if doc is None:
        forms.alert("Open a Revit 2024 project (US Imperial template) before opening the Beamforge panel.")
    else:
        panel_ui.show_panel(doc=doc)
except Exception:
    err_text = traceback.format_exc()
    try:
        from pyrevit import forms
        forms.alert("Beamforge panel failed to open:\n\n" + err_text, title="Beamforge Panel Error")
    except Exception:
        print(err_text)
