# -*- coding: utf-8 -*-
"""Thread-safe ExternalEvent queue ensuring all Revit mutations run in valid Revit API context."""
try:
    import Queue
except ImportError:
    import queue as Queue
import threading
from beamforge import builder
from beamforge import vg_sync

try:
    from Autodesk.Revit.UI import ExternalEvent, IExternalEventHandler
    HAS_UI = True
except ImportError:
    HAS_UI = False


class BridgeWorkItem(object):
    def __init__(self, kind, payload, env):
        self.kind = kind
        self.payload = payload
        self.env = env
        self.done_event = threading.Event()
        self.result = None


if HAS_UI:
    class BeamforgeExternalEventHandler(IExternalEventHandler):
        def __init__(self):
            self.queue = Queue.Queue()
            self.last_doc_title = None
            self.has_doc = False

        def Execute(self, uiapp):
            uidoc = uiapp.ActiveUIDocument
            doc = uidoc.Document if uidoc else None
            self.has_doc = doc is not None
            self.last_doc_title = doc.Title if doc else None

            while not self.queue.empty():
                try:
                    item = self.queue.get_nowait()
                except Queue.Empty:
                    break

                try:
                    if item.kind == "health":
                        item.result = {
                            "ok": True,
                            "revitVersion": int(uiapp.Application.VersionNumber),
                            "documentOpen": doc is not None,
                            "activeDocumentTitle": doc.Title if doc else None,
                        }
                    elif item.kind == "sync":
                        item.result = builder.sync_elements(doc, item.payload.get("expectedUniqueIds", []))
                    elif item.kind == "cad_extract":
                        item.result = builder.extract_cad_entities(doc, item.payload.get("filePath"))
                    elif item.kind == "vg_apply":
                        item.result = vg_sync.apply_visibility_patch(doc, item.payload)
                    elif item.kind == "live_families":
                        item.result = vg_sync.get_live_families(doc, item.payload.get("category"))
                    elif item.kind == "model_sync":
                        item.result = vg_sync.sync_model_elements(doc, item.payload.get("floorId"))
                    else:
                        item.result = builder.execute_job(doc, item.env, item.payload)
                except Exception as ex:
                    item.result = {"ok": False, "errors": [{"group": "external_event", "bfId": None, "message": str(ex)}]}
                finally:
                    item.done_event.set()

        def GetName(self):
            return "BeamforgeExternalEventHandler"


class BridgeDispatcher(object):
    def __init__(self):
        self.handler = BeamforgeExternalEventHandler() if HAS_UI else None
        self.ext_event = ExternalEvent.Create(self.handler) if HAS_UI else None

    def dispatch(self, kind, payload, env, timeout_sec=60):
        if not HAS_UI or self.handler is None or self.ext_event is None:
            return {"ok": False, "error": "Revit UI context not available."}
        item = BridgeWorkItem(kind, payload, env)
        self.handler.queue.put(item)
        self.ext_event.Raise()
        if not item.done_event.wait(timeout_sec):
            return {"ok": False, "error": "Timed out waiting for Revit ExternalEvent execution."}
        return item.result
