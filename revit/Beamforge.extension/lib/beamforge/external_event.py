# -*- coding: utf-8 -*-
"""Thread-safe ExternalEvent queue ensuring all Revit mutations run in valid Revit API context."""
try:
    import Queue
except ImportError:
    import queue as Queue
import threading
from beamforge import builder, documentation_builder, horizun_dispatcher, horizun_revit_tools, qa_filters_views, revit_builder_v2, rule_engine, sample_rule_extractor, site_environment_builder, vg_sync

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
                    elif item.kind == "documentation_run":
                        item.result = documentation_builder.run_documentation(doc, item.env, item.payload)
                    elif item.kind == "qa_base_points":
                        data_dir = (item.env or {}).get("BEAMFORGE_DATA_DIR")
                        item.result = qa_filters_views.read_and_log_base_points(doc, data_dir=data_dir)
                    elif item.kind == "qa_filters_views":
                        item.result = qa_filters_views.apply_bf_filters_and_views(doc, env=item.env, payload=item.payload)
                    elif item.kind == "qa_revision_clouds":
                        item.result = qa_filters_views.create_qa_revision_clouds(doc, env=item.env, issues=(item.payload or {}).get("issues", []))
                    elif item.kind == "study_rules":
                        item.result = sample_rule_extractor.extract_general_rules(doc, output_path=(item.payload or {}).get("outputPath"))
                    elif item.kind == "environment_run":
                        item.result = site_environment_builder.run_environment(doc, env=item.env, payload=item.payload)
                    elif item.kind == "horizun_dispatch":
                        pl = item.payload or {}
                        disp = horizun_dispatcher.HorizunDispatcher(handlers=horizun_revit_tools.build_default_handlers())
                        item.result = disp.dispatch(
                            pl.get("tool"),
                            args=pl.get("args") or {},
                            doc_ctx={"doc": doc, "uidoc": uidoc, "uiapp": uiapp, "docId": doc.Title if doc else "", "sourceSheet": pl.get("sourceSheet")},
                        )
                    elif item.kind == "build_v2":
                        raw_model = (item.payload or {}).get("model") or {}
                        enlarged = (item.payload or {}).get("enlargedColumns")
                        re_res = rule_engine.run_rule_engine(raw_model, enlarged_cols=enlarged)
                        item.result = revit_builder_v2.build_model_v2(doc, re_res["model"])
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
