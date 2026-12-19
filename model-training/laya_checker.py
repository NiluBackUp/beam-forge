# -*- coding: utf-8 -*-
"""Optional client adapter for a local Laya decision sidecar (laya-serve).
Degrades gracefully to {available: False} when offline — never blocks Beamforge."""
import json
import os
try:
    import urllib2
except ImportError:
    import urllib.request as urllib2


DEFAULT_LAYA_URL = "http://127.0.0.1:8791"


def _resolve_url(base_url=None):
    return (base_url or os.environ.get("LAYA_BASE_URL") or os.environ.get("LAYA_SERVE_URL") or DEFAULT_LAYA_URL).rstrip("/")


def check_sidecar(base_url=None, timeout_sec=1.5):
    url = _resolve_url(base_url) + "/health"
    try:
        resp = urllib2.urlopen(url, timeout=timeout_sec)
        raw = resp.read().decode("utf-8")
        return {"available": True, "url": url, "body": json.loads(raw) if raw else {}}
    except Exception as ex:
        return {"available": False, "url": url, "reason": str(ex)}


def decide(task, features, base_url=None, timeout_sec=3.0):
    url = _resolve_url(base_url) + "/decide"
    payload = json.dumps({"task": task, "features": features}).encode("utf-8")
    try:
        req = urllib2.Request(url, data=payload, headers={"Content-Type": "application/json"})
        resp = urllib2.urlopen(req, timeout=timeout_sec)
        raw = resp.read().decode("utf-8")
        data = json.loads(raw) if raw else {}
        return {"available": True, "task": task, "decision": data}
    except Exception as ex:
        return {"available": False, "task": task, "reason": str(ex)}
