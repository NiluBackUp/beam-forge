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

LIB_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "lib")
if LIB_DIR not in sys.path:
    sys.path.insert(0, LIB_DIR)

from beamforge import config as bf_config
from beamforge.external_event import BridgeDispatcher

try:
    from BaseHTTPServer import BaseHTTPRequestHandler, HTTPServer
except ImportError:
    from http.server import BaseHTTPRequestHandler, HTTPServer

_ENV = bf_config.load_env()
_DISPATCHER = BridgeDispatcher()


def _register_routes_or_server():
    host = _ENV.get("PYREVIT_ROUTES_HOST", "127.0.0.1")
    if host not in ("127.0.0.1", "localhost"):
        raise RuntimeError("Beamforge bridge must bind to 127.0.0.1 only.")
    port = int(_ENV.get("PYREVIT_ROUTES_PORT", "48884"))

    class BeamforgeBridgeHandler(BaseHTTPRequestHandler):
        def log_message(self, format, *args):
            pass

        def _send_json(self, code, obj):
            body = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def _authorized(self):
            return bf_config.verify_bridge_token(self.headers, _ENV)

        def do_GET(self):
            if not self._authorized():
                self._send_json(401, {"error": "Unauthorized: invalid X-Beamforge-Token"})
                return
            if self.path == "/beamforge/health":
                res = _DISPATCHER.dispatch("health", {}, _ENV, timeout_sec=10)
                self._send_json(200, res)
                return
            self._send_json(404, {"error": "Not found"})

        def do_POST(self):
            if not self._authorized():
                self._send_json(401, {"error": "Unauthorized: invalid X-Beamforge-Token"})
                return
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length).decode("utf-8") if length > 0 else "{}"
            payload = json.loads(raw)

            if self.path in ("/beamforge/build", "/beamforge/elements/update", "/beamforge/elements/delete"):
                res = _DISPATCHER.dispatch("job", payload, _ENV, timeout_sec=120)
                self._send_json(200 if res.get("ok") else 422, res)
                return
            if self.path == "/beamforge/sync":
                res = _DISPATCHER.dispatch("sync", payload, _ENV, timeout_sec=30)
                self._send_json(200 if res.get("ok") else 422, res)
                return
            self._send_json(404, {"error": "Not found"})

    def _serve():
        try:
            srv = HTTPServer((host, port), BeamforgeBridgeHandler)
            srv.serve_forever()
        except Exception:
            pass

    t = threading.Thread(target=_serve, name="BeamforgeBridgeLoopback", daemon=True)
    t.start()


_register_routes_or_server()
