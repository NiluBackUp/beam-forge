# -*- coding: utf-8 -*-
"""Beamforge pyRevit configuration loader. Reads .env only; never hardcodes endpoints or secrets."""
import os


def find_root_dir():
    env_root = os.environ.get("BEAMFORGE_ROOT")
    if env_root and os.path.isdir(env_root):
        return os.path.abspath(env_root)

    cur = os.path.dirname(os.path.abspath(__file__))
    for _ in range(8):
        if os.path.isfile(os.path.join(cur, ".env.example")) or os.path.isfile(os.path.join(cur, ".env")):
            return cur
        parent = os.path.dirname(cur)
        if parent == cur:
            break
        cur = parent

    local_app = os.environ.get("LOCALAPPDATA", "")
    installed = os.path.join(local_app, "Beamforge")
    if os.path.isdir(installed):
        return installed
    return os.path.dirname(os.path.abspath(__file__))


def load_env():
    root = find_root_dir()
    values = {"BEAMFORGE_ROOT": root}

    candidates = [os.path.join(root, ".env.example")]
    local_app_env = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Beamforge", ".env")
    if local_app_env and os.path.isfile(local_app_env):
        candidates.append(local_app_env)
    root_env = os.path.join(root, ".env")
    if os.path.isfile(root_env):
        candidates.append(root_env)

    for path in candidates:
        if not os.path.isfile(path):
            continue
        with open(path, "r") as f:
            for raw in f:
                line = raw.strip()
                if not line or line.startswith("#") or "=" not in line:
                    continue
                k, v = line.split("=", 1)
                k = k.strip()
                v = v.strip()
                if (v.startswith('"') and v.endswith('"')) or (v.startswith("'") and v.endswith("'")):
                    v = v[1:-1]
                if v != "" or k not in values:
                    values[k] = v

    for k, v in os.environ.items():
        if v:
            values[k] = v

    return values


def constant_time_equals(a, b):
    if a is None or b is None:
        return False
    if len(a) != len(b):
        return False
    diff = 0
    for ca, cb in zip(a, b):
        diff |= ord(ca) ^ ord(cb)
    return diff == 0


def verify_bridge_token(headers, env):
    expected = env.get("BEAMFORGE_BRIDGE_TOKEN", "")
    if not expected:
        return False
    provided = None
    if headers:
        for k, v in headers.items():
            if k.lower() == "x-beamforge-token":
                provided = v
                break
    return constant_time_equals(provided, expected)
