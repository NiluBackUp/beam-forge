# -*- coding: utf-8 -*-
"""
pyRevit startup hook for Beamforge.
Registers both pyRevit Routes (when enabled) and a loopback-only HTTP bridge bound to 127.0.0.1
on PYREVIT_ROUTES_HOST:PYREVIT_ROUTES_PORT requiring X-Beamforge-Token on every call.
"""
import json
import os
import sys
import threading
import time
import traceback

LIB_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "lib")
if LIB_DIR not in sys.path:
    sys.path.insert(0, LIB_DIR)

from beamforge import config as bf_config
from beamforge.external_event import BridgeDispatcher

try:
    from BaseHTTPServer import BaseHTTPRequestHandler, HTTPServer
    from SocketServer import ThreadingMixIn
except ImportError:
    from http.server import BaseHTTPRequestHandler, HTTPServer
    from socketserver import ThreadingMixIn

_ENV = bf_config.load_env()
_DISPATCHER = BridgeDispatcher()


def _bridge_log(msg):
    try:
        data_dir = _ENV.get("BEAMFORGE_DATA_DIR") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "Beamforge")
        if data_dir and os.path.isdir(data_dir):
            with open(os.path.join(data_dir, "bridge.log"), "a") as f:
                f.write("[{0}] {1}\n".format(time.strftime("%Y-%m-%d %H:%M:%S"), msg))
    except Exception:
        pass


class _ThreadingHTTPServer(ThreadingMixIn, HTTPServer):
    daemon_threads = True


def _register_routes_or_server():
    host = _ENV.get("PYREVIT_ROUTES_HOST", "127.0.0.1")
    if host not in ("127.0.0.1", "localhost"):
        raise RuntimeError("Beamforge bridge must bind to 127.0.0.1 only.")
    port = int(_ENV.get("PYREVIT_ROUTES_PORT", "48884"))

    class BeamforgeBridgeHandler(BaseHTTPRequestHandler):
        def log_message(self, format, *args):
            pass

        def _send_json(self, code, obj):
            try:
                body = json.dumps(obj).encode("utf-8")
                self.send_response(code)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            except Exception as ex:
                _bridge_log("Failed sending HTTP {0} response: {1}".format(code, ex))

        def _authorized(self):
            return bf_config.verify_bridge_token(self.headers, _ENV)

        def do_GET(self):
            path = (self.path or "").split("?", 1)[0]
            try:
                if not self._authorized():
                    self._send_json(401, {"error": "Unauthorized: invalid X-Beamforge-Token"})
                    return
                if path == "/beamforge/ping":
                    self._send_json(200, {
                        "ok": _DISPATCHER.handler is not None,
                        "bridge": "listening",
                    })
                    return
                if path == "/beamforge/health":
                    res = _DISPATCHER.dispatch("health", {}, _ENV, timeout_sec=15)
                    self._send_json(200, res)
                    return
                if path == "/beamforge/revit/families":
                    cat_q = ""
                    if "?" in (self.path or ""):
                        qs = (self.path or "").split("?", 1)[1]
                        for part in qs.split("&"):
                            if part.startswith("category="):
                                cat_q = part.split("=", 1)[1]
                    res = _DISPATCHER.dispatch("live_families", {"category": cat_q}, _ENV, timeout_sec=30)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                self._send_json(404, {"error": "Not found"})
            except Exception as ex:
                _bridge_log("GET {0} error: {1}\n{2}".format(path, ex, traceback.format_exc()))
                self._send_json(500, {"ok": False, "error": str(ex)})

        def do_POST(self):
            path = (self.path or "").split("?", 1)[0]
            try:
                if not self._authorized():
                    self._send_json(401, {"error": "Unauthorized: invalid X-Beamforge-Token"})
                    return
                try:
                    length = int(self.headers.get("Content-Length", "0"))
                except ValueError:
                    self._send_json(400, {"ok": False, "error": "Invalid Content-Length header."})
                    return
                raw = self.rfile.read(length).decode("utf-8") if length > 0 else "{}"
                try:
                    payload = json.loads(raw)
                except ValueError as ex:
                    self._send_json(400, {"ok": False, "error": "Invalid JSON body: {0}".format(ex)})
                    return

                if path in ("/beamforge/build", "/beamforge/elements/update", "/beamforge/elements/delete"):
                    res = _DISPATCHER.dispatch("job", payload, _ENV, timeout_sec=240)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/sync":
                    res = _DISPATCHER.dispatch("sync", payload, _ENV, timeout_sec=30)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/cad/extract":
                    res = _DISPATCHER.dispatch("cad_extract", payload, _ENV, timeout_sec=120)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/vg/apply":
                    res = _DISPATCHER.dispatch("vg_apply", payload, _ENV, timeout_sec=60)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/revit/model-sync":
                    res = _DISPATCHER.dispatch("model_sync", payload, _ENV, timeout_sec=30)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/documentation/run":
                    res = _DISPATCHER.dispatch("documentation_run", payload, _ENV, timeout_sec=180)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/qa/base-points":
                    res = _DISPATCHER.dispatch("qa_base_points", payload, _ENV, timeout_sec=30)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/qa/filters-and-views":
                    res = _DISPATCHER.dispatch("qa_filters_views", payload, _ENV, timeout_sec=120)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/qa/revision-clouds":
                    res = _DISPATCHER.dispatch("qa_revision_clouds", payload, _ENV, timeout_sec=60)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/study/rules":
                    res = _DISPATCHER.dispatch("study_rules", payload, _ENV, timeout_sec=90)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                if path == "/beamforge/environment/run":
                    res = _DISPATCHER.dispatch("environment_run", payload, _ENV, timeout_sec=180)
                    self._send_json(200 if res.get("ok") else 422, res)
                    return
                self._send_json(404, {"error": "Not found"})
            except Exception as ex:
                _bridge_log("POST {0} error: {1}\n{2}".format(path, ex, traceback.format_exc()))
                self._send_json(500, {"ok": False, "error": str(ex)})

    def _serve():
        try:
            srv = _ThreadingHTTPServer((host, port), BeamforgeBridgeHandler)
            _bridge_log("Bridge listening on {0}:{1}".format(host, port))
            srv.serve_forever()
        except Exception as ex:
            _bridge_log("Bridge server failed on {0}:{1}: {2}".format(host, port, ex))

    t = threading.Thread(target=_serve, name="BeamforgeBridgeLoopback")
    t.setDaemon(True)
    t.start()


_register_routes_or_server()
