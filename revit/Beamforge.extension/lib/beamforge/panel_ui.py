# -*- coding: utf-8 -*-
"""Primary Beamforge UI shell inside Revit 2024: classic Windows/Revit legacy light panel.

Per Ikio feedback (2026-12-20):
- Legacy Revit look: light grey (#F0F0F0), white panels (#FFFFFF), native Windows buttons,
  GroupBoxes, ComboBoxes, CheckBoxes, ProgressBar, plain text, bottom read-only Log TextBox.
- No dark modern sidebar, no emerald cards.
- Simple left navigation: Auto Run | Manual | CSM Library | Settings | Exit
- Editable Drawing Register table: every file/PDF page displays PNG thumbnail, name,
  assign type dropdown (Ground/First/Second/Foundation/Section/Elevation/Schedule/Reference/Ignore),
  Up/Down floor order, elevation (ft), Include checkbox, and AI suggestion/confidence.
  Ambiguous sheets NEVER dead-end — user assignment unblocks immediately.
- Shared _execute_floor_build_in_revit(...) reused by BOTH Auto Run and Manual Run
  (zero duplicate build logic, ExternalEvent dispatch, Stop between groups, Committing... lock,
  read-back disconnected==0 gate, 2s heartbeat timer preventing stale watchdog timeout).
- CSM Library page searches/imports/dedupes (SHA-256) local/sample Revit 2024 families.
"""
import json
import math
import os
try:
    import Queue
except ImportError:
    import queue as Queue
import subprocess
import sys
import threading
import time as _time
try:
    import urllib
    import urllib2
    _url_quote = urllib.quote
except ImportError:
    import urllib.parse as urllib
    import urllib.request as urllib2
    _url_quote = urllib.quote
import uuid

from beamforge import builder, config, detail_lines, shared_params, visual_review, wizard_ui
from beamforge.transform import PlanTransform

try:
    import clr
    clr.AddReference("PresentationFramework")
    clr.AddReference("PresentationCore")
    clr.AddReference("WindowsBase")
    from System import Uri, UriKind
    from System.Windows import (
        CornerRadius,
        FontWeights,
        GridLength,
        GridUnitType,
        HorizontalAlignment,
        MessageBox,
        MessageBoxButton,
        MessageBoxImage,
        MessageBoxResult,
        TextTrimming,
        TextWrapping,
        Thickness,
        VerticalAlignment,
        Visibility,
        Window,
    )
    from System.Windows.Controls import (
        Border,
        Button,
        Canvas,
        CheckBox,
        ColumnDefinition,
        ComboBox,
        Dock,
        DockPanel,
        Expander,
        Grid,
        GroupBox,
        Image as WpfImage,
        Orientation,
        ProgressBar,
        RowDefinition,
        ScrollBarVisibility,
        ScrollViewer,
        StackPanel,
        TextBlock,
        TextBox,
        WrapPanel,
    )
    from System.Windows.Media import Brushes, Color, SolidColorBrush
    from System.Windows.Media.Imaging import BitmapCacheOption, BitmapImage
    from System.Windows.Shapes import Ellipse as WpfEllipse, Line as WpfLine, Rectangle as WpfRect
    from System.Windows.Input import Key, Keyboard, ModifierKeys
    from Microsoft.Win32 import OpenFileDialog
    HAS_WPF = True
except Exception:
    HAS_WPF = False

try:
    from Autodesk.Revit.DB import FilteredElementCollector, Transaction, ViewPlan, ViewType
    from Autodesk.Revit.UI import ExternalEvent, IExternalEventHandler
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False


_ACTIVE_EVENT_REFS = []

if HAS_WPF and HAS_REVIT:
    class _PanelActionHandler(IExternalEventHandler):
        """Runs modeless WPF Revit mutations inside valid Revit API ExternalEvent context."""
        def __init__(self):
            self.queue = Queue.Queue()

        def Execute(self, uiapp):
            while True:
                try:
                    fn = self.queue.get_nowait()
                except Queue.Empty:
                    break
                try:
                    fn(uiapp)
                except Exception:
                    pass

        def GetName(self):
            return "BeamforgePanelActionHandler"


LOCKED_BUILD_SEQUENCE = (
    "detail_lines",
    "exterior_shell",
    "verify_gate",
    "interior_partitions",
    "beams",
    "slabs",
    "foundation",
    "stairs",
    "openings",
)

# Assignable drawing roles for editable register dropdown
ROLE_OPTIONS = (
    ("basement_plan", "Basement Plan"),
    ("ground_plan", "Ground Floor Plan"),
    ("first_floor_plan", "First Floor Plan"),
    ("second_floor_plan", "Second Floor Plan"),
    ("roof_plan", "Roof Plan"),
    ("foundation", "Foundation"),
    ("section", "Section"),
    ("elevation", "Elevation"),
    ("schedule", "Schedule"),
    ("reference", "Reference"),
    ("ignore", "Ignore"),
)
ROLE_TO_LABEL = dict(ROLE_OPTIONS)
LABEL_TO_ROLE = dict((lbl, key) for key, lbl in ROLE_OPTIONS)
ROLE_TO_LABEL["upper_plan"] = "First Floor Plan"
BUILDABLE_ROLES = set(["basement_plan", "ground_plan", "first_floor_plan", "second_floor_plan", "roof_plan", "upper_plan", "foundation"])

# Classic Windows / Revit legacy light palette
_HEX_BG_WIN = "#F0F0F0"
_HEX_BG_PANEL = "#FFFFFF"
_HEX_BG_BAR = "#E6E6E6"
_HEX_BORDER = "#ABADB3"
_HEX_TEXT = "#1A1A1A"
_HEX_MUTED = "#555555"
_HEX_GREEN = "#107C10"
_HEX_BLUE = "#005A9E"
_HEX_AMBER = "#9A5B00"
_HEX_RED = "#A80000"


def _hex_brush(hex_str):
    h = hex_str.lstrip("#")
    return SolidColorBrush(Color.FromRgb(int(h[0:2], 16), int(h[2:4], 16), int(h[4:6], 16)))


def _backend_base_url(env):
    host = env.get("BEAMFORGE_HOST", "127.0.0.1")
    port = int(env.get("BEAMFORGE_PORT", "8765"))
    return "http://{0}:{1}".format(host, port)


def _backend_request(env, method, path, payload=None, timeout_sec=30):
    url = _backend_base_url(env) + path
    headers = {"Content-Type": "application/json"}
    token = env.get("BEAMFORGE_BRIDGE_TOKEN", "")
    if token:
        headers["X-Beamforge-Token"] = token
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    req = urllib2.Request(url, data=data, headers=headers)
    req.get_method = lambda: method
    try:
        resp = urllib2.urlopen(req, timeout=timeout_sec)
        raw = resp.read().decode("utf-8")
        return json.loads(raw) if raw else {}
    except Exception as ex:
        detail = str(ex)
        try:
            body_raw = ex.read().decode("utf-8") if hasattr(ex, "read") else ""
            if body_raw:
                parsed = json.loads(body_raw)
                if isinstance(parsed, dict) and parsed.get("error"):
                    detail = parsed.get("error")
                elif isinstance(parsed, dict) and parsed.get("message"):
                    detail = str(parsed.get("httpStatus") or "") + " " + str(parsed.get("message"))
        except Exception:
            pass
        raise RuntimeError(detail)


def _plain_error(ex):
    s = str(ex)
    low = s.lower()
    if "refused" in low or "10061" in low or "failed to establish" in low:
        return "Backend is not running on 127.0.0.1:8765. Click Start Backend, then try again."
    if "422" in low or "marine" in low:
        return "This drawing is a marine vessel plan. Beamforge stops it and does not build walls, columns, or footings."
    if "revit" in low or "bridge" in low or "48884" in low:
        return "Revit is not connected. Open Revit 2024 and the Beamforge panel, then try again."
    if "timed out" in low or "timeout" in low:
        return "The action took too long. Check the Log and try again."
    return "Problem: " + s


def _guess_mime_type(file_path):
    ext = os.path.splitext(file_path or "")[1].lower()
    if ext in (".jpg", ".jpeg"): return "image/jpeg"
    if ext == ".png": return "image/png"
    if ext == ".webp": return "image/webp"
    if ext == ".bmp": return "image/bmp"
    if ext == ".pdf": return "application/pdf"
    if ext == ".dxf": return "image/vnd.dxf"
    if ext == ".dwg": return "application/acad"
    return "application/octet-stream"


def _build_multipart_body(file_path, field_name="file"):
    boundary = "----BeamforgeBoundary" + uuid.uuid4().hex
    filename = os.path.basename(file_path)
    mime = _guess_mime_type(file_path)
    with open(file_path, "rb") as f:
        file_bytes = f.read()
    head = (
        "--{0}\r\n"
        'Content-Disposition: form-data; name="{1}"; filename="{2}"\r\n'
        "Content-Type: {3}\r\n\r\n"
    ).format(boundary, field_name, filename, mime).encode("utf-8")
    tail = "\r\n--{0}--\r\n".format(boundary).encode("utf-8")
    return boundary, head + file_bytes + tail


def _upload_plan_file(env, floor_id, file_path):
    boundary, body = _build_multipart_body(file_path, "file")
    url = _backend_base_url(env) + "/api/floors/{0}/plans".format(floor_id)
    req = urllib2.Request(url, data=body, headers={"Content-Type": "multipart/form-data; boundary=" + boundary})
    req.get_method = lambda: "POST"
    resp = urllib2.urlopen(req, timeout=60)
    return json.loads(resp.read().decode("utf-8"))


def _resolve_repo_or_app_file(env, rel_path):
    candidates = []
    root = env.get("BEAMFORGE_ROOT")
    if root:
        candidates.append(os.path.join(root, rel_path))
    lib_dir = env.get("REVIT_LIBRARY_DIR")
    if lib_dir:
        candidates.append(os.path.join(os.path.dirname(os.path.abspath(lib_dir)), rel_path))
    cur = os.path.dirname(os.path.abspath(__file__))
    for _ in range(8):
        candidates.append(os.path.join(cur, rel_path))
        parent = os.path.dirname(cur)
        if parent == cur:
            break
        cur = parent
    for c in candidates:
        if os.path.isfile(c):
            return c
    return None


def _start_backend_process(env):
    root = env.get("BEAMFORGE_ROOT") or ""
    local_app = os.path.join(os.environ.get("LOCALAPPDATA", ""), "Programs", "Beamforge")
    candidates = [
        os.path.join(root, "Beamforge.exe"),
        os.path.join(root, "Beamforge.Backend.exe"),
        os.path.join(local_app, "Beamforge.exe"),
        os.path.join(local_app, "Beamforge.Backend.exe"),
    ]
    if env.get("REVIT_LIBRARY_DIR"):
        repo_root = os.path.dirname(os.path.abspath(env["REVIT_LIBRARY_DIR"]))
        candidates.append(os.path.join(repo_root, "dist", "beamforge-win-x64", "app", "Beamforge.exe"))
        candidates.append(os.path.join(repo_root, "dist", "beamforge-win-x64", "app", "Beamforge.Backend.exe"))
    exe = next((p for p in candidates if p and os.path.isfile(p)), None)
    if not exe:
        return False, "Beamforge.exe / Beamforge.Backend.exe not found. Run scripts/build-release.ps1 first."
    exe_dir = os.path.dirname(exe)
    try:
        from System.Diagnostics import Process, ProcessStartInfo
        psi = ProcessStartInfo()
        psi.FileName = exe
        psi.WorkingDirectory = exe_dir
        psi.UseShellExecute = False
        psi.CreateNoWindow = True
        Process.Start(psi)
        return True, "Started " + exe
    except Exception:
        try:
            subprocess.Popen([exe], cwd=exe_dir)
            return True, "Started " + exe
        except Exception as ex:
            return False, "Failed to start backend: " + str(ex)


def _is_backend_alive(env, timeout_sec=1.5):
    try:
        _backend_request(env, "GET", "/api/licence/status", timeout_sec=timeout_sec)
        return True
    except Exception:
        return False


def _ensure_backend_running(env, wait_sec=8.0):
    """Ensure local Beamforge backend is running; start it automatically if offline."""
    if _is_backend_alive(env, timeout_sec=1.5):
        return True, "Backend already running."
    ok, msg = _start_backend_process(env)
    if not ok:
        return False, msg
    deadline = _time.time() + float(wait_sec or 8.0)
    while _time.time() < deadline:
        _time.sleep(0.4)
        if _is_backend_alive(env, timeout_sec=1.5):
            return True, msg + " (ready)"
    return True, msg + " (starting...)"


def extraction_to_elements(extraction, ext_in=10.0, int_in=5.0, col_in=10.0, floor_ht_ft=10.0, keep_fixture_widths=False):
    elements = []
    for w in (extraction.get("walls") or []):
        is_ext = (w.get("kind") or "").lower() == "external"
        thk = float(w.get("thicknessIn") or (ext_in if is_ext else int_in)) if keep_fixture_widths else float(ext_in if is_ext else int_in)
        elements.append({
            "id": w.get("bfId"), "bfCode": "W1" if is_ext else "W2", "category": "wall",
            "familyName": "Basic Wall", "typeName": "W1" if is_ext else "W2",
            "geometry": {"kind": "external" if is_ext else "internal", "startFt": w.get("startFt"), "endFt": w.get("endFt")},
            "parameters": {"thicknessIn": thk, "heightFt": float(w.get("heightFt") or floor_ht_ft), "isStructural": bool(w.get("isStructural", is_ext))},
        })
    for c in (extraction.get("columns") or []):
        cw = float(c.get("widthIn") or col_in) if keep_fixture_widths else float(col_in)
        cd = float(c.get("depthIn") or col_in) if keep_fixture_widths else float(col_in)
        elements.append({
            "id": c.get("bfId"), "bfCode": "C1", "category": "column",
            "familyName": "Concrete-Square-Column", "typeName": "C1",
            "geometry": {"centerFt": c.get("centerFt")},
            "parameters": {"widthIn": cw, "depthIn": cd, "heightFt": float(c.get("heightFt") or floor_ht_ft)},
        })
    for b in (extraction.get("beams") or []):
        elements.append({
            "id": b.get("bfId"), "bfCode": "B1", "category": "beam",
            "familyName": "Concrete-Rectangular Beam", "typeName": "B1",
            "geometry": {"startFt": b.get("startFt"), "endFt": b.get("endFt"), "startColumnBfId": b.get("startColumnBfId"), "endColumnBfId": b.get("endColumnBfId")},
            "parameters": {"widthIn": float(b.get("widthIn") or 9.0), "depthIn": float(b.get("depthIn") or 12.0)},
        })
    for s in (extraction.get("slabs") or []):
        elements.append({
            "id": s.get("bfId"), "bfCode": "S1", "category": "slab",
            "familyName": "Floor", "typeName": "S1",
            "geometry": {"polygonFt": s.get("polygonFt") or [], "kind": s.get("kind") or "ground"},
            "parameters": {"thicknessIn": float(s.get("thicknessIn") or 5.0)},
        })
    for f in (extraction.get("footings") or []):
        elements.append({
            "id": f.get("bfId"), "bfCode": "F1", "category": "footing",
            "familyName": "Footing-Rectangular", "typeName": "F1",
            "geometry": {"centerFt": f.get("centerFt"), "columnBfId": f.get("columnBfId")},
            "parameters": {"lengthIn": float(f.get("lengthIn") or 72.0), "widthIn": float(f.get("widthIn") or 48.0), "depthIn": float(f.get("depthIn") or 18.0)},
        })
    for st in (extraction.get("stairs") or []):
        elements.append({
            "id": st.get("bfId"), "bfCode": "STR", "category": "stair",
            "familyName": "Stair", "typeName": "STR",
            "geometry": {"startFt": st.get("startFt"), "endFt": st.get("endFt")},
            "parameters": {"widthIn": float(st.get("widthIn") or 36.0), "riserIn": float(st.get("riserIn") or 7.0), "treadIn": float(st.get("treadIn") or 11.0)},
        })
    for o in (extraction.get("openings") or []):
        kind = (o.get("kind") or "door").lower()
        code = (o.get("bfCode") or ("D2" if kind == "door" else "WIN2")).upper()
        if kind == "window":
            if code == "W1": code = "WIN1"
            elif code == "W2": code = "WIN2"
            elif code == "W3": code = "WIN3"
        elements.append({
            "id": o.get("bfId"), "bfCode": code, "category": kind,
            "familyName": "", "typeName": code,
            "geometry": {"hostWallBfId": o.get("hostWallBfId"), "centerFt": o.get("centerFt")},
            "parameters": {
                "widthIn": float(o.get("widthIn") or 36.0),
                "heightIn": float(o.get("heightIn") or (84.0 if kind == "door" else 48.0)),
                "sillIn": float(0.0 if kind == "door" else (48.0 if o.get("sillIn") is None else o.get("sillIn"))),
            },
        })
    return elements


def render_elements_to_wpf_canvas(canvas, transform, elements, image_path=None, show_detail_refs=True, flagged_ids=None, zoom=1.0):
    if not HAS_WPF or canvas is None or transform is None:
        return 0
    canvas.Children.Clear()
    cw = float(canvas.Width or 840.0)
    ch = float(canvas.Height or 280.0)
    img_w = float(transform.image_w_px or 709.0)
    img_h = float(transform.image_h_px or 1050.0)
    base_fit = min((cw - 16.0) / max(img_w, 1.0), (ch - 16.0) / max(img_h, 1.0))
    fit = base_fit * max(0.25, min(6.0, float(zoom or 1.0)))
    off_x = (cw - img_w * fit) * 0.5
    off_y = (ch - img_h * fit) * 0.5

    def _to_canvas(ix, iy):
        return (off_x + ix * fit, off_y + iy * fit)

    if image_path and os.path.isfile(image_path):
        try:
            bi = BitmapImage()
            bi.BeginInit()
            bi.CacheOption = BitmapCacheOption.OnLoad
            bi.UriSource = Uri(os.path.abspath(image_path))
            bi.EndInit()
            bi.Freeze()
            img = WpfImage()
            img.Source = bi
            img.Width = img_w * fit
            img.Height = img_h * fit
            img.Opacity = 0.85
            Canvas.SetLeft(img, off_x)
            Canvas.SetTop(img, off_y)
            canvas.Children.Add(img)
        except Exception:
            pass

    drawn = 0
    for el in elements or []:
        cat = (el.get("category") or "").lower()
        geom = el.get("geometry") or {}
        if cat == "wall":
            s = geom.get("startFt") or {}
            e = geom.get("endFt") or {}
            p1i = transform.world_to_image(s.get("x", 0), s.get("y", 0))
            p2i = transform.world_to_image(e.get("x", 0), e.get("y", 0))
            p1 = _to_canvas(p1i[0], p1i[1])
            p2 = _to_canvas(p2i[0], p2i[1])
            ln = WpfLine()
            ln.X1, ln.Y1, ln.X2, ln.Y2 = p1[0], p1[1], p2[0], p2[1]
            wid = el.get("id") or ""
            is_flagged = bool(flagged_ids) and (wid in flagged_ids or (geom.get("sourceWallBfId") or "") in flagged_ids)
            ln.Stroke = Brushes.Crimson if is_flagged else (Brushes.SteelBlue if geom.get("kind") == "external" else Brushes.DarkOrange)
            ln.StrokeThickness = 5.0 if is_flagged else (3.0 if show_detail_refs else 1.5)
            canvas.Children.Add(ln)
            drawn += 1
        elif cat == "column":
            c = geom.get("centerFt") or {}
            pi = transform.world_to_image(c.get("x", 0), c.get("y", 0))
            pt = _to_canvas(pi[0], pi[1])
            rect = WpfRect()
            rect.Width = 7; rect.Height = 7; rect.Fill = Brushes.Crimson
            Canvas.SetLeft(rect, pt[0] - 3.5); Canvas.SetTop(rect, pt[1] - 3.5)
            canvas.Children.Add(rect)
            drawn += 1
        elif cat in ("door", "window"):
            c = geom.get("centerFt") or {}
            pi = transform.world_to_image(c.get("x", 0), c.get("y", 0))
            pt = _to_canvas(pi[0], pi[1])
            dot = WpfEllipse()
            dot.Width = 5; dot.Height = 5
            dot.Fill = Brushes.ForestGreen if cat == "door" else Brushes.RoyalBlue
            Canvas.SetLeft(dot, pt[0] - 2.5); Canvas.SetTop(dot, pt[1] - 2.5)
            canvas.Children.Add(dot)
            drawn += 1
    return drawn


def _load_frozen_thumb(thumb_path, max_w=64, max_h=48):
    """Load thumbnail safely with CacheOption.OnLoad + Freeze (no disk lock)."""
    try:
        if thumb_path and os.path.isfile(thumb_path):
            bi = BitmapImage()
            bi.BeginInit()
            bi.CacheOption = BitmapCacheOption.OnLoad
            bi.DecodePixelWidth = int(max_w * 2)
            bi.UriSource = Uri(os.path.abspath(thumb_path), UriKind.Absolute)
            bi.EndInit()
            bi.Freeze()
            im = WpfImage()
            im.Source = bi
            im.Width = float(max_w)
            im.Height = float(max_h)
            return im
    except Exception:
        pass
    return None


def _find_floor_plan_view(target_doc):
    av = target_doc.ActiveView
    if av is not None and isinstance(av, ViewPlan) and (not av.IsTemplate):
        return av
    for vp in FilteredElementCollector(target_doc).OfClass(ViewPlan):
        try:
            if (not vp.IsTemplate) and vp.ViewType == ViewType.FloorPlan:
                return vp
        except Exception:
            continue
    return av


def _execute_floor_build_in_revit(active_doc, env, floor_meta, elems, pre, raw_grids, opts,
                                  progress_cb=None, log_cb=None, cancel_check=None, commit_state_cb=None):
    """Single shared Revit build engine reused by BOTH Manual Run and Auto Run (zero duplication)."""
    def _emit_log(msg):
        if log_cb: log_cb(msg)
    def _emit_prog(pct, text, phase=-1, status="running"):
        if progress_cb: progress_cb(pct, text, phase, status)
    def _set_committing(flag):
        if commit_state_cb: commit_state_cb(bool(flag))
    def _is_cancelled():
        return bool(cancel_check()) if cancel_check else False

    floor_name = floor_meta["floorName"]
    floor_id_val = floor_meta.get("floorId")
    floor_elev_ft = float(floor_meta.get("levelElevationFt") or 0.0)
    floor_ht = float(floor_meta.get("floorHeightFt") or 10.0)
    is_upper_floor = bool(floor_meta.get("isUpperFloor"))
    top_elev_ft = floor_elev_ft + floor_ht
    top_lvl_name = "Level {0}".format(int(round(top_elev_ft / max(floor_ht, 1.0))) + 1)
    env_dir = env.get("BEAMFORGE_DATA_DIR")
    grids_data = (pre.get("grids") if pre else None) or raw_grids or []
    allow_brick = bool(opts.get("allowBrick", False))
    ext_mat = "brick" if allow_brick else "concrete-smooth"
    wall_plinth = bool(opts.get("wallBaseToPlinth", True))
    trim_top_cols = bool(opts.get("trimTopFloorColumnsToBeamTop", True))
    add_roof_slab = bool(opts.get("addRoofSlab", False))

    if active_doc is None:
        return {"ok": False, "error": "No active Revit document.", "cancelled": False, "gateOk": False, "disconnectedCount": 0}
    plan_view = _find_floor_plan_view(active_doc)
    if plan_view is None:
        return {"ok": False, "error": "No valid FloorPlan view found for detail lines.", "cancelled": False, "gateOk": False, "disconnectedCount": 0}

    norm_pkg = builder.normalize_to_builder_json(
        elems, floor_name=floor_name, level_elev_ft=floor_elev_ft, floor_ht_ft=floor_ht,
        top_level_name=top_lvl_name, tof_level_name="Top of Footing", footing_top_offset_ft=-4.0, grids=grids_data,
    )
    detail_refs = []
    built_ids = []
    try:
        _set_committing(True)
        t_dl = Transaction(active_doc, "Beamforge: detail_lines")
        t_dl.Start()
        try:
            shared_params.ensure_shared_parameters(active_doc, env_dir)
            dl_res = detail_lines.create_detail_reference_layer(active_doc, plan_view, elems)
            detail_refs = dl_res.get("refs") or []
            t_dl.Commit()
            if floor_id_val and detail_refs:
                try: _backend_request(env, "POST", "/api/floors/{0}/detail-lines/refs".format(floor_id_val), {"refs": detail_refs})
                except Exception: pass
        except Exception as ex_dl:
            try:
                if t_dl.HasStarted() and not t_dl.HasEnded(): t_dl.RollBack()
            except Exception: pass
            _emit_log("detail_lines FAILED: " + str(ex_dl))
        finally:
            _set_committing(False)

        if _is_cancelled():
            return {"ok": False, "cancelled": True, "gateOk": True, "detailRefs": detail_refs, "error": "Canceled before exterior shell.", "disconnectedCount": 0}

        _emit_prog(30, "Building exterior shell (W1 + C1) & datum grids...", 3, "running")
        ext_elems = [e for e in elems if (e["category"] == "wall" and (e["geometry"].get("kind") == "external")) or e["category"] == "column"]
        job_ext = {
            "jobId": uuid.uuid4().hex, "floorName": floor_name, "levelElevationFt": floor_elev_ft,
            "floorHeightFt": floor_ht, "topLevelName": top_lvl_name, "topOfFootingLevelName": "Top of Footing",
            "footingTopOffsetFt": -4.0, "preNormalized": True, "datum": norm_pkg.get("datum"),
            "footprintPoly": pre.get("footprintPoly") or [], "centroid": pre.get("centroid"),
            "wallBaseToPlinth": wall_plinth, "trimTopFloorColumnsToBeamTop": trim_top_cols,
            "addRoofSlab": add_roof_slab, "isTopFloor": is_upper_floor,
            "exteriorMaterial": ext_mat, "interiorMaterial": "gypsum", "allowBrick": allow_brick,
            "transactionOrder": ["columns", "walls"], "elements": ext_elems, "contextElements": elems, "createAnnotations": False,
        }
        _set_committing(True)
        try: res_ext = builder.execute_job(active_doc, env, job_ext)
        finally: _set_committing(False)
        for o in (res_ext.get("outcomes") or []): built_ids.append(o["bfId"])
        ext_errs = res_ext.get("errors") or []

        gate = builder.check_exterior_verify_gate(built_ids, elems)
        if not gate["ok"]:
            msg = "VERIFY GATE FAILED — missing: " + str(gate["missingExteriorOrColumns"])
            _emit_log(msg)
            _emit_prog(50, msg, 3, "error")
            return {"ok": False, "cancelled": False, "gateOk": False, "detailRefs": detail_refs, "error": msg, "disconnectedCount": 0}

        if _is_cancelled():
            _emit_log("Build cancelled after verify gate (between groups).")
            return {"ok": False, "cancelled": True, "gateOk": True, "detailRefs": detail_refs, "error": "Canceled between groups.", "disconnectedCount": 0}

        _emit_prog(65, "Building W2, beams, slabs, footings & openings...", 4, "running")
        rem_elems = [e for e in elems if e not in ext_elems]
        rem_order = ["beams", "walls", "slabs", "stairs", "openings"] if is_upper_floor else ["foundation", "beams", "walls", "slabs", "stairs", "openings"]
        job_rem = {
            "jobId": uuid.uuid4().hex, "floorName": floor_name, "levelElevationFt": floor_elev_ft,
            "floorHeightFt": floor_ht, "topLevelName": top_lvl_name, "topOfFootingLevelName": "Top of Footing",
            "footingTopOffsetFt": -4.0, "preNormalized": True,
            "footprintPoly": pre.get("footprintPoly") or [], "centroid": pre.get("centroid"),
            "wallBaseToPlinth": wall_plinth, "trimTopFloorColumnsToBeamTop": trim_top_cols,
            "addRoofSlab": add_roof_slab, "isTopFloor": is_upper_floor,
            "exteriorMaterial": ext_mat, "interiorMaterial": "gypsum", "allowBrick": allow_brick,
            "transactionOrder": rem_order, "elements": rem_elems, "contextElements": elems, "createAnnotations": False,
        }
        _set_committing(True)
        try: res_rem = builder.execute_job(active_doc, env, job_rem)
        finally: _set_committing(False)
        rem_errs = res_rem.get("errors") or []

        _emit_prog(88, "Live Revit read-back compare by BF_ID...", 5, "running")
        rb = builder.readback_from_revit_doc(active_doc, elems)
        disc_cnt = int(rb.get("disconnectedCount", 0))
        _emit_log("READ-BACK COMPARE (live doc): ok={0}, queried={1}/{2}, mismatches={3}, disconnected={4}".format(
            rb["ok"], rb.get("queriedCount", 0), len(elems), len(rb["mismatches"]), disc_cnt))

        tot_new = int(res_ext.get("newCount", 0)) + int(res_rem.get("newCount", 0))
        tot_upd = int(res_ext.get("updatedCount", 0)) + int(res_rem.get("updatedCount", 0))
        tot_skp = int(res_ext.get("skippedCount", 0)) + int(res_rem.get("skippedCount", 0))
        tot_inv = int(res_ext.get("invalidCount", 0)) + int(res_rem.get("invalidCount", 0))
        summary = {
            "floorId": floor_id_val, "floorName": floor_name,
            "newCount": tot_new, "updatedCount": tot_upd, "skippedCount": tot_skp, "invalidCount": tot_inv,
            "skippedIds": list(res_ext.get("skippedIds") or []) + list(res_rem.get("skippedIds") or []),
            "errors": list(ext_errs) + list(rem_errs), "datumStats": res_ext.get("datumStats") or {},
            "readbackOk": rb["ok"], "readbackMismatches": len(rb["mismatches"]), "disconnectedCount": disc_cnt,
            "records": (res_ext.get("outcomes") or []) + (res_rem.get("outcomes") or []),
        }
        log_path = builder.write_import_log(env, summary, floor_name=floor_name)
        _emit_log("SUMMARY TABLE: new={0} updated={1} skipped={2} invalid={3} | log: {4}".format(
            tot_new, tot_upd, tot_skp, tot_inv, log_path))

        thumb_path = None
        if opts.get("captureThumb"):
            try:
                cap = visual_review.capture_single_3d_thumbnail(active_doc, floor_name=floor_name, pixel_size=640)
                if cap.get("ok") and cap.get("path"):
                    thumb_path = cap["path"]
            except Exception as ex_cap:
                _emit_log("3D capture warning: " + str(ex_cap))

        readback_gate_ok = bool(rb["ok"]) and (disc_cnt == 0)
        return {
            "ok": readback_gate_ok, "cancelled": False, "gateOk": True,
            "newCount": tot_new, "updatedCount": tot_upd, "skippedCount": tot_skp, "invalidCount": tot_inv,
            "queriedCount": int(rb.get("queriedCount", 0)), "expectedCount": len(elems),
            "mismatches": len(rb["mismatches"]), "disconnectedCount": disc_cnt,
            "logPath": log_path, "detailRefs": detail_refs, "thumbPath": thumb_path,
            "error": None if readback_gate_ok else "Read-back gate failed (ok={0}, mismatches={1}, disconnected={2}).".format(
                rb["ok"], len(rb["mismatches"]), disc_cnt),
        }
    except Exception as ex:
        _set_committing(False)
        return {"ok": False, "cancelled": False, "gateOk": False, "detailRefs": detail_refs, "disconnectedCount": 0, "error": str(ex)}


def _ar_ensure_project_and_floor(env, state, floor_name, floor_order, floor_ht_ft):
    proj_id = state.get("projectId")
    if not proj_id:
        projs = _backend_request(env, "GET", "/api/projects", timeout_sec=5)
        match_p = next((p for p in (projs or []) if (p.get("name") or "").lower() == "auto-run structure"), None)
        if match_p: proj_id = match_p["id"]
        elif projs: proj_id = projs[0]["id"]
        else:
            created_p = _backend_request(env, "POST", "/api/projects", {"name": "Auto-Run Structure", "templateName": "US Imperial", "revitVersion": 2024})
            proj_id = created_p["id"]
        state["projectId"] = proj_id
    elev = float(floor_order) * float(floor_ht_ft)
    floors = _backend_request(env, "GET", "/api/projects/{0}/floors".format(proj_id), timeout_sec=5) or []
    match_f = next((f for f in floors if (f.get("name") or "").lower() == floor_name.lower() or abs(float(f.get("levelElevationFt") or 0.0) - elev) < 0.1), None)
    if match_f:
        return proj_id, match_f["id"], float(match_f.get("levelElevationFt") or elev)
    created_f = _backend_request(env, "POST", "/api/projects/{0}/floors".format(proj_id), {
        "name": floor_name, "levelElevationFt": elev, "floorHeightFt": float(floor_ht_ft), "sortOrder": int(floor_order) + 1
    })
    return proj_id, created_f["id"], elev


def _ar_dispatch_revit_build(dctx, cur_item, flr_id, floor_name, floor_order, flr_elev, is_upper, elems_prepped, pre, _ui_call, _set_stop_committing, _finish_fail, _finish_cancel):
    env = dctx["env"]; state = dctx["state"]; log_fn = dctx["log"]; apply_snap = dctx["apply_snap"]
    rid = dctx["runId"]; item_id = cur_item["itemId"]
    opts = dict(dctx["get_opts"]()); opts["captureThumb"] = True
    try:
        _backend_request(env, "POST", "/api/floors/{0}/elements/replace".format(flr_id), {"elements": elems_prepped}, timeout_sec=20)
        _backend_request(env, "POST", "/api/floors/{0}/approve".format(flr_id), {})
        r_bld = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "building"})
        apply_snap(r_bld.get("run"))
    except Exception as ex_b:
        _finish_fail(item_id, "Pre-build sync failed: " + str(ex_b))
        return

    floor_meta = {"floorId": flr_id, "floorName": floor_name, "levelElevationFt": flr_elev,
                  "floorHeightFt": float(opts.get("floorHeightFt") or 10.0), "isUpperFloor": is_upper}

    def _job(uiapp):
        uidoc = uiapp.ActiveUIDocument if uiapp is not None else None
        active_doc = uidoc.Document if uidoc is not None else dctx.get("doc")
        res = _execute_floor_build_in_revit(
            active_doc, env, floor_meta, elems_prepped, pre, [], opts,
            progress_cb=None, log_cb=lambda m: _ui_call(lambda: log_fn(m)),
            cancel_check=lambda: bool(dctx.get("cancelled") or state.get("cancelRequested")),
            commit_state_cb=_set_stop_committing,
        )
        def _after_build():
            if res.get("cancelled"): _finish_cancel(); return
            if res.get("detailRefs"): state["detailRefs"] = list(state.get("detailRefs") or []) + list(res["detailRefs"])
            try:
                _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "verifying"})
                _backend_request(env, "POST", "/api/autorun/runs/{0}/step".format(rid), {
                    "floorOrder": floor_order, "stageKey": "build_3d",
                    "title": "{0} — Build & Read-Back".format(floor_name),
                    "status": "done" if res.get("ok") else "failed",
                    "summary": "new={0} upd={1} skip={2} inv={3} | read-back {4}/{5} | disc={6}".format(
                        res.get("newCount", 0), res.get("updatedCount", 0), res.get("skippedCount", 0),
                        res.get("invalidCount", 0), res.get("queriedCount", 0), res.get("expectedCount", 0),
                        res.get("disconnectedCount", 0)),
                    "thumbPath": res.get("thumbPath") or cur_item.get("thumbPath"),
                })
            except Exception: pass
            if not res.get("ok"): _finish_fail(item_id, res.get("error") or "Read-back gate failed."); return
            try:
                r_done = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "done"})
                apply_snap(r_done.get("run"))
            except Exception: pass
            if dctx.get("queue"): dctx["queue"].pop(0)
            if dctx.get("queue") and not (dctx.get("cancelled") or state.get("cancelRequested")):
                _ui_call(lambda: _ar_dispatch_step(dctx))
        _ui_call(_after_build)

    dctx["run_in_revit"](_job)


def _ar_dispatch_step(dctx):
    env = dctx["env"]; state = dctx["state"]; log_fn = dctx["log"]; apply_snap = dctx["apply_snap"]
    rid = dctx.get("runId")
    if not rid: return

    def _ui_call(fn):
        try:
            disp = dctx.get("dispatcher")
            if disp is not None:
                from System import Action
                disp.BeginInvoke(Action(fn))
            else: fn()
        except Exception: fn()

    def _set_stop_committing(is_committing):
        def _upd():
            b = dctx["ar_ui"]["btn_stop"]
            b.Content = "Committing..." if is_committing else "Stop"
            b.IsEnabled = (not is_committing) and bool(state.get("busy"))
        _ui_call(_upd)

    def _finish_fail(item_id, msg):
        try:
            r = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "failed", "errorMessage": str(msg)})
            apply_snap(r.get("run"))
        except Exception: pass
        log_fn("AUTO-RUN FAILED: " + str(msg))
        dctx["queue"] = []

    def _finish_cancel():
        try:
            snap = _backend_request(env, "POST", "/api/autorun/runs/{0}/cancel".format(rid), {})
            apply_snap(snap)
        except Exception: pass
        log_fn("AUTO-RUN CANCELED.")
        dctx["queue"] = []

    if dctx.get("cancelled") or state.get("cancelRequested"): _finish_cancel(); return
    if not dctx.get("queue"): return

    cur_item = dctx["queue"][0]
    item_id = cur_item["itemId"]
    src_path = cur_item.get("sourcePath") or ""
    floor_order = max(0, int(cur_item.get("floorOrder") or 0))
    floor_name = cur_item.get("floorName") or ("Ground Floor" if floor_order == 0 else "Level {0}".format(floor_order + 1))
    is_upper = floor_order > 0 and cur_item.get("role") != "foundation"
    floor_ht = float(dctx["get_opts"]().get("floorHeightFt") or 10.0)

    def _safe_log(m):
        _ui_call(lambda: log_fn(m))

    def _safe_snap(sn):
        _ui_call(lambda: apply_snap(sn))

    def _bg_worker():
        try:
            _backend_request(env, "POST", "/api/autorun/runs/{0}/heartbeat".format(rid), {"currentLabel": "{0}: uploading & extracting".format(floor_name)})
            r_read = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "reading"})
            _safe_snap(r_read.get("run"))
            proj_id, flr_id, flr_elev = _ar_ensure_project_and_floor(env, state, floor_name, floor_order, floor_ht)
            r_ext = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "extracting"})
            _safe_snap(r_ext.get("run"))

            upload_path = src_path
            tp = cur_item.get("thumbPath") or ""
            if src_path.lower().endswith(".pdf") and tp and os.path.isfile(tp) and os.path.getsize(tp) > 0:
                upload_path = tp
            _safe_log("{0}: uploading sheet '{1}'".format(floor_name, os.path.basename(upload_path)))
            up = _upload_plan_file(env, flr_id, upload_path)
            plan_id = (up.get("plan") or {}).get("id")
            if not plan_id:
                pgs = up.get("pages") or []
                pg_idx = max(0, int(cur_item.get("pageNumber") or 1) - 1)
                if pg_idx < len(pgs):
                    plan_id = (pgs[pg_idx] or {}).get("id")
                elif pgs:
                    plan_id = (pgs[0] or {}).get("id")
            if not plan_id:
                _ui_call(lambda: _finish_fail(item_id, "Upload returned no planId for " + os.path.basename(upload_path)))
                return
            # Auto-calibrate from OCR bay dimensions & repeating gridlines before /extract (no manual Step 2 detour)
            try:
                cal_chk = _backend_request(env, "GET", "/api/floors/{0}/calibration".format(flr_id))
                if not (cal_chk.get("calibrated") and cal_chk.get("calibration")):
                    ac = _backend_request(env, "POST", "/api/floors/{0}/auto-calibrate".format(flr_id),
                        {"ocrHint": cur_item.get("extractedTextSnippet") or ""}, timeout_sec=60)
                    if ac.get("calibrated"):
                        _safe_log("{0}: auto-calibrated @ {1:.3f} px/ft origin=({2},{3})".format(
                            floor_name, float(ac.get("pixelsPerFoot") or 0), ac.get("originXPx"), ac.get("originYPx")))
                    else:
                        _safe_log("{0}: auto-calibrate skipped ({1})".format(floor_name, ac.get("reason") or "no grid scale"))
            except Exception as ex_ac:
                _safe_log("{0}: auto-calibrate note: {1}".format(floor_name, ex_ac))
            ext_res = _backend_request(env, "POST", "/api/plans/{0}/extract".format(plan_id), {}, timeout_sec=180)
            elems = [builder.normalize_element_record(e) for e in (ext_res.get("elements") or [])]
            if not elems:
                _ui_call(lambda: _finish_fail(item_id, "Zero elements extracted from " + os.path.basename(src_path)))
                return
            _backend_request(env, "POST", "/api/autorun/runs/{0}/step".format(rid), {
                "floorOrder": floor_order, "stageKey": "extract",
                "title": "{0} — Input & Extraction".format(floor_name), "status": "done",
                "summary": "Extracted {0} elements from {1}".format(len(elems), os.path.basename(src_path)),
                "thumbPath": cur_item.get("thumbPath"),
            })
            if dctx.get("cancelled") or state.get("cancelRequested"):
                _ui_call(_finish_cancel)
                return

            if is_upper:
                try: _backend_request(env, "POST", "/api/floors/{0}/auto-align".format(flr_id), {})
                except Exception as ex_al: _safe_log("Auto-align note ({0}): {1}".format(floor_name, ex_al))
                try:
                    _backend_request(env, "POST", "/api/floors/{0}/elements/replace".format(flr_id), {"elements": elems}, timeout_sec=20)
                    ec_res = _backend_request(env, "POST", "/api/floors/{0}/extend-columns-from-below".format(flr_id), {})
                    existing_ids = set(e.get("id") for e in elems if e.get("id"))
                    for ec in (ec_res.get("extendedColumns") or []):
                        if ec.get("id") not in existing_ids:
                            elems.append(ec); existing_ids.add(ec.get("id"))
                except Exception as ex_ec: _safe_log("Extend cols note ({0}): {1}".format(floor_name, ex_ec))
            else:
                cal_chk = _backend_request(env, "GET", "/api/floors/{0}/calibration".format(flr_id))
                if not (cal_chk.get("calibrated") and cal_chk.get("calibration")):
                    _ui_call(lambda: _finish_fail(item_id, "Ground Floor calibration missing. Set Origin X/Y & px/ft in Settings -> Advanced -> Save Origin."))
                    return

            pre = builder.prepare_floor_elements_for_build(elems, existing_grids=[], is_upper_floor=is_upper, floor_prefix="L2" if is_upper else "GF")
            elems_prepped = pre["elements"]
            ambs = builder.find_ambiguities(elems_prepped, min_confidence=0.80)
            unhosted = len([a for a in ambs if "host" in str(a.get("field") or "").lower() or "unhosted" in str(a.get("message") or "").lower()])
            vote_rep = ext_res.get("voteReport") or {}
            agr = float(vote_rep.get("agreementRate") if vote_rep.get("agreementRate") is not None else 0.90)
            loop_closed = not bool(pre["stats"].get("blockageWarnings"))
            r_vote = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {
                "itemId": item_id, "stage": "voting", "agreementRate": agr, "loopClosed": loop_closed,
                "unhostedOpenings": unhosted, "selectorCount": len(ambs),
            })
            _safe_snap(r_vote.get("run"))
            gate = r_vote.get("confidenceGate") or {}
            if not gate.get("autoProceed", True):
                dctx["pausedPayload"] = {"item": cur_item, "floorId": flr_id, "floorName": floor_name, "floorOrder": floor_order,
                                         "floorElevFt": flr_elev, "isUpper": is_upper, "elems": elems_prepped, "pre": pre, "ambs": ambs}
                _safe_log("PAUSED (selector ambiguity): {0} — {1}".format(floor_name, "; ".join(gate.get("reasons") or [])))
                return
            _ui_call(lambda: _ar_dispatch_revit_build(dctx, cur_item, flr_id, floor_name, floor_order, flr_elev, is_upper, elems_prepped, pre, _ui_call, _set_stop_committing, _finish_fail, _finish_cancel))
        except Exception as ex:
            err_s = str(ex)
            _ui_call(lambda: _finish_fail(item_id, err_s))

    # Run HTTP extract/align/vote off the WPF UI thread so the UI & 2s heartbeat stay responsive!
    # IronPython 2.7 safe: set .daemon property after construction, never pass as kwarg.
    if dctx.get("syncForTest"):
        _bg_worker()
    else:
        t = threading.Thread(target=_bg_worker)
        t.daemon = True
        t.start()


def _ar_resolve_selector_impl(dctx):
    pp = dctx.get("pausedPayload")
    if not pp: return
    ambs = pp.get("ambs") or []
    am = ambs[0] if ambs else {"sourceId": "unknown", "field": "category", "message": "Review flagged element."}
    ans = MessageBox.Show("Ambiguity on {0} ({1}):\n{2}\n\nYES = accept, NO = skip.".format(
        am.get("sourceId"), am.get("field"), am.get("message")), "Selector Pause — Confirm", MessageBoxButton.YesNo, MessageBoxImage.Question)
    choice = "accept" if ans == MessageBoxResult.Yes else "skip"
    rid = dctx["runId"]; item_id = pp["item"]["itemId"]
    try:
        snap = _backend_request(dctx["env"], "POST", "/api/autorun/runs/{0}/selector-answer".format(rid), {
            "itemId": item_id, "elementId": str(am.get("sourceId") or "unknown"),
            "field": str(am.get("field") or "category"), "userChoice": choice, "options": ["accept", "skip"],
        })
        dctx["apply_snap"](snap)
    except Exception as ex:
        dctx["log"]("Selector answer failed: " + str(ex)); return
    if ambs: ambs.pop(0)
    if not ambs:
        dctx["pausedPayload"] = None
        def _ui_call(fn):
            try:
                disp = dctx.get("dispatcher")
                if disp is not None:
                    from System import Action
                    disp.BeginInvoke(Action(fn))
                else: fn()
            except Exception: fn()
        def _set_stop(flag):
            b = dctx["ar_ui"]["btn_stop"]
            b.Content = "Committing..." if flag else "Stop"
            b.IsEnabled = (not flag) and bool(dctx["state"].get("busy"))
        def _ff(iid, m):
            try:
                r = _backend_request(dctx["env"], "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": iid, "stage": "failed", "errorMessage": str(m)})
                dctx["apply_snap"](r.get("run"))
            except Exception: pass
            dctx["queue"] = []
        def _fc():
            try: dctx["apply_snap"](_backend_request(dctx["env"], "POST", "/api/autorun/runs/{0}/cancel".format(rid), {}))
            except Exception: pass
            dctx["queue"] = []
        _ar_dispatch_revit_build(dctx, pp["item"], pp["floorId"], pp["floorName"], pp["floorOrder"],
                                 pp["floorElevFt"], pp["isUpper"], pp["elems"], pp["pre"], _ui_call, _set_stop, _ff, _fc)


def _read_revit_project_context(active_doc):
    """Read active Revit document title and length units safely (IronPython 2.7 / Revit 2024)."""
    ctx = {
        "name": "",
        "unitLabel": "ft",
        "unitSystem": "imperial",
        "unitTypeId": "",
    }
    if active_doc is None:
        return ctx
    try:
        raw_title = str(getattr(active_doc, "Title", "") or "").strip()
        if raw_title.lower().endswith(".rvt"):
            raw_title = raw_title[:-4].strip()
        if not raw_title:
            pi = getattr(active_doc, "ProjectInformation", None)
            if pi is not None:
                raw_title = str(getattr(pi, "Name", "") or "").strip()
        ctx["name"] = raw_title
    except Exception:
        pass
    try:
        from Autodesk.Revit.DB import SpecTypeId
        units = active_doc.GetUnits()
        fo = units.GetFormatOptions(SpecTypeId.Length)
        uid = fo.GetUnitTypeId()
        tid = str(getattr(uid, "TypeId", "") or "").lower()
        ctx["unitTypeId"] = tid
        if "millimeter" in tid:
            ctx["unitLabel"] = "mm"
            ctx["unitSystem"] = "metric"
        elif "centimeter" in tid:
            ctx["unitLabel"] = "cm"
            ctx["unitSystem"] = "metric"
        elif "meter" in tid:
            ctx["unitLabel"] = "m"
            ctx["unitSystem"] = "metric"
        elif "fractionalinches" in tid or "feetfractionalinches" in tid:
            ctx["unitLabel"] = "ft-in"
            ctx["unitSystem"] = "imperial"
        elif "inch" in tid:
            ctx["unitLabel"] = "in"
            ctx["unitSystem"] = "imperial"
        elif "feet" in tid:
            ctx["unitLabel"] = "ft"
            ctx["unitSystem"] = "imperial"
    except Exception:
        pass
    return ctx


def _read_revit_grids(active_doc):
    """Return live Revit grids classified as vertical (X-axis) or horizontal (Y-axis)."""
    out = []
    if active_doc is None:
        return out
    try:
        from Autodesk.Revit.DB import Element, FilteredElementCollector, Grid
        for g in FilteredElementCollector(active_doc).OfClass(Grid):
            try:
                nm = str(Element.Name.__get__(g) or "").strip()
                c = g.Curve
                if c is None:
                    continue
                p0 = c.GetEndPoint(0)
                p1 = c.GetEndPoint(1)
                dx = abs(float(p1.X) - float(p0.X))
                dy = abs(float(p1.Y) - float(p0.Y))
                if dy >= dx:
                    out.append({"name": nm, "orientation": "vertical", "posFt": round(float(p0.X), 4)})
                else:
                    out.append({"name": nm, "orientation": "horizontal", "posFt": round(float(p0.Y), 4)})
            except Exception:
                pass
    except Exception:
        pass
    return out


def _read_revit_levels(active_doc):
    """Return sorted list of live Revit levels: [{'name': str, 'elevationFt': float}]."""
    out = []
    if active_doc is None:
        return out
    try:
        from Autodesk.Revit.DB import FilteredElementCollector, Level
        lvs = list(FilteredElementCollector(active_doc).OfClass(Level))
        lvs.sort(key=lambda l: float(l.Elevation))
        for lv in lvs:
            nm = ""
            try:
                from Autodesk.Revit.DB import Element
                nm = str(Element.Name.__get__(lv) or "").strip()
            except Exception:
                pass
            out.append({"name": nm, "elevationFt": float(lv.Elevation)})
    except Exception:
        pass
    return out


def _set_revit_length_unit(active_doc, unit_label):
    """Change the active Revit document's Length display unit directly from Beamforge."""
    if active_doc is None:
        return False, "No active Revit document open."
    u = str(unit_label or "").strip().lower()
    try:
        from Autodesk.Revit.DB import FormatOptions, SpecTypeId, Transaction, UnitTypeId
        umap = {
            "mm": (UnitTypeId.Millimeters, "metric"),
            "cm": (UnitTypeId.Centimeters, "metric"),
            "m": (UnitTypeId.Meters, "metric"),
            "ft": (UnitTypeId.Feet, "imperial"),
            "in": (UnitTypeId.Inches, "imperial"),
            "ft-in": (UnitTypeId.FeetFractionalInches, "imperial"),
        }
        if u not in umap:
            return False, "Unsupported unit: " + str(unit_label)
        target_uid, unit_sys = umap[u]
        tx = Transaction(active_doc, "Beamforge: Set Project Length Units ({0})".format(u))
        tx.Start()
        try:
            units = active_doc.GetUnits()
            fo = FormatOptions(target_uid)
            units.SetFormatOptions(SpecTypeId.Length, fo)
            active_doc.SetUnits(units)
            tx.Commit()
        except Exception:
            if tx.HasStarted() and not tx.HasEnded():
                tx.RollBack()
            raise
        return True, "Revit Length units changed to {0} ({1}).".format(u, unit_sys)
    except Exception as ex:
        return False, "Failed to change Revit units: " + str(ex)


def _drawing_badge(row):
    """Return short format badge (DWG / DXF / IMG / PDF) from extension or fileName."""
    ext = str((row or {}).get("extension") or "").strip().lower()
    if not ext:
        fn = str((row or {}).get("fileName") or (row or {}).get("sourcePath") or "")
        ext = os.path.splitext(fn)[1].strip().lower()
    if ext == ".dwg":
        return "DWG"
    if ext == ".dxf":
        return "DXF"
    if ext in (".png", ".jpg", ".jpeg", ".webp", ".bmp"):
        return "IMG"
    return "PDF"


def _show_pdf_preview_dialog(row, on_changed=None):
    """Open a clean WPF preview popup for a single PDF / DWG / DXF sheet row with direct Assign Level / Role control."""
    if not HAS_WPF or not row:
        return
    try:
        badge = _drawing_badge(row)
        fname = str(row.get("fileName") or row.get("sheetNumber") or (badge + " Preview"))
        view_name = str(row.get("suggestedFloorName") or row.get("floorName") or "")
        role_lbl = ROLE_TO_LABEL.get(row.get("role") or "reference", "Reference")
        src_path = str(row.get("sourcePath") or row.get("filePath") or "")
        thumb_path = row.get("thumbnailPath") or row.get("imagePath") or row.get("renderedPath") or ""

        dlg = Window()
        dlg.Title = badge + " Preview — " + fname
        dlg.Width = 960
        dlg.Height = 720
        dlg.MinWidth = 560
        dlg.MinHeight = 420
        dlg.Background = Brushes.White

        root = DockPanel()
        root.Margin = Thickness(10)

        def _build_meta_text():
            cur_role_lbl = ROLE_TO_LABEL.get(row.get("role") or "reference", "Reference")
            cur_vn = str(row.get("suggestedFloorName") or row.get("floorName") or "")
            parts = ["Role: " + cur_role_lbl]
            if cur_vn:
                parts.append("Revit View: " + cur_vn)
            if row.get("sheetNumber"):
                parts.append("Sheet: " + str(row.get("sheetNumber")))
            if row.get("scaleHint"):
                parts.append("Scale: " + str(row.get("scaleHint")))
            if row.get("unitHint"):
                parts.append("Units: " + str(row.get("unitHint")))
            return "   |   ".join(parts)

        # Header
        hdr = Border()
        hdr.Background = _hex_brush("#F5F5F5")
        hdr.BorderBrush = _hex_brush("#DCDCDC")
        hdr.BorderThickness = Thickness(1)
        hdr.Padding = Thickness(10, 6, 10, 6)
        hdr.Margin = Thickness(0, 0, 0, 8)
        DockPanel.SetDock(hdr, Dock.Top)
        hsp = StackPanel()
        ht1 = TextBlock()
        ht1.Text = fname
        ht1.FontSize = 13.0
        ht1.FontWeight = FontWeights.SemiBold
        ht1.Foreground = _hex_brush(_HEX_TEXT)
        ht2 = TextBlock()
        ht2.Text = _build_meta_text()
        ht2.FontSize = 11.0
        ht2.Foreground = _hex_brush(_HEX_MUTED)
        ht2.TextWrapping = TextWrapping.Wrap
        hsp.Children.Add(ht1)
        hsp.Children.Add(ht2)
        hdr.Child = hsp
        root.Children.Add(hdr)

        # Bottom controls: direct Level / Role selector + Assign Level / Role button + Close
        btn_row = StackPanel()
        btn_row.Orientation = Orientation.Horizontal
        btn_row.HorizontalAlignment = HorizontalAlignment.Right
        btn_row.VerticalAlignment = VerticalAlignment.Center
        btn_row.Margin = Thickness(0, 8, 0, 0)
        DockPanel.SetDock(btn_row, Dock.Bottom)

        lbl_role = TextBlock()
        lbl_role.Text = "Level / Role:"
        lbl_role.FontSize = 11.0
        lbl_role.FontWeight = FontWeights.SemiBold
        lbl_role.Foreground = _hex_brush(_HEX_TEXT)
        lbl_role.VerticalAlignment = VerticalAlignment.Center
        lbl_role.Margin = Thickness(0, 0, 6, 0)
        btn_row.Children.Add(lbl_role)

        cmb_prev_role = ComboBox()
        cmb_prev_role.Width = 175
        cmb_prev_role.Height = 26
        cmb_prev_role.FontSize = 10.8
        cmb_prev_role.Margin = Thickness(0, 0, 8, 0)
        cmb_prev_role.VerticalAlignment = VerticalAlignment.Center
        sel_i = 0
        for ri, (_, r_lbl) in enumerate(ROLE_OPTIONS):
            cmb_prev_role.Items.Add(r_lbl)
            if r_lbl == role_lbl:
                sel_i = ri
        cmb_prev_role.SelectedIndex = sel_i
        btn_row.Children.Add(cmb_prev_role)

        b_assign = Button()
        b_assign.Content = "Assign Level / Role"
        b_assign.Height = 26
        b_assign.Padding = Thickness(12, 0, 12, 0)
        b_assign.Margin = Thickness(0, 0, 8, 0)
        b_assign.ToolTip = "Apply the selected Level or Role directly to this " + badge + " sheet/view."
        def _apply_role(s, a):
            if cmb_prev_role.SelectedItem is None:
                return
            picked_lbl = str(cmb_prev_role.SelectedItem)
            new_role = LABEL_TO_ROLE.get(picked_lbl, "reference")
            row["role"] = new_role
            row["selected"] = (new_role != "ignore")
            ht2.Text = _build_meta_text()
            if on_changed is not None:
                try:
                    on_changed()
                except Exception:
                    pass
        b_assign.Click += _apply_role
        btn_row.Children.Add(b_assign)

        b_close = Button()
        b_close.Content = "Close"
        b_close.Height = 26
        b_close.Padding = Thickness(14, 0, 14, 0)
        b_close.Click += lambda s, a: dlg.Close()
        btn_row.Children.Add(b_close)
        root.Children.Add(btn_row)

        # Preview body
        body_border = Border()
        body_border.BorderBrush = _hex_brush("#D0D0D0")
        body_border.BorderThickness = Thickness(1)
        body_border.Background = _hex_brush("#FAFAFA")
        sc = ScrollViewer()
        sc.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        sc.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        img = _load_frozen_thumb(thumb_path, 900, 640)
        if img is not None:
            img.Margin = Thickness(8)
            img.HorizontalAlignment = HorizontalAlignment.Center
            img.VerticalAlignment = VerticalAlignment.Center
            sc.Content = img
        else:
            no_prev = TextBlock()
            extra_hint = ""
            if badge in ("DWG", "DXF"):
                extra_hint = "\n\nTip: Restart Beamforge Backend (with ACadSharp support) and re-upload this " + badge + " file to render sheet previews and auto-split multi-view sheets."
            no_prev.Text = "No rendered preview image available for this " + badge + " sheet.\n\nPath: " + (src_path or "(none)") + extra_hint
            no_prev.Foreground = _hex_brush(_HEX_MUTED)
            no_prev.FontSize = 11.5
            no_prev.Margin = Thickness(20)
            no_prev.TextWrapping = TextWrapping.Wrap
            sc.Content = no_prev
        body_border.Child = sc
        root.Children.Add(body_border)

        dlg.Content = root
        dlg.ShowDialog()
    except Exception:
        pass


def _derive_default_view_name(row):
    """Derive an editable Revit view name from the PDF sheet row."""
    existing = str(row.get("suggestedFloorName") or "").strip()
    if existing:
        return existing
    fname = str(row.get("fileName") or "").strip()
    base = os.path.splitext(fname)[0] if fname else ""
    sheet = str(row.get("sheetNumber") or "").strip()
    if sheet and base and sheet.lower() not in base.lower():
        return "{0} - {1}".format(sheet, base)
    return base or ROLE_TO_LABEL.get(row.get("role") or "reference", "Sheet")


def _short_sheet_description(row):
    """Return a concise description of what parameters a PDF sheet provides for future modeling."""
    role = str(row.get("role") or "reference")
    src = str(row.get("classificationSource") or "")
    sn = str(row.get("sheetNumber") or "").strip()
    meta = []
    if sn: meta.append(sn)
    if row.get("scaleHint"): meta.append(str(row.get("scaleHint")))
    if row.get("unitHint"): meta.append(str(row.get("unitHint")))
    prefix = (" | ".join(meta) + " — ") if meta else ""
    if role in ("basement_plan", "ground_plan", "ground_floor_plan", "first_floor_plan", "second_floor_plan"):
        return prefix + "Floor Plan: walls, rooms, openings, grid bubbles & bay spacings"
    if role == "elevation":
        return prefix + "Elevation: datum levels, story heights, parapet & openings"
    if role == "section":
        return prefix + "Section: slab depths, wall heights, stairs & vertical datums"
    if role == "foundation":
        return prefix + "Foundation: footings, retaining walls & below-grade datums"
    if role == "schedule":
        return prefix + "Schedule: door/window sizes, sills, lintels & equipment specs"
    if "general_notes" in src or "notes" in str(row.get("suggestedFloorName") or "").lower():
        return prefix + "General Notes: governing codes, concrete/framing & stair rules"
    if "cover" in src or "cover" in str(row.get("suggestedFloorName") or "").lower():
        return prefix + "Cover Sheet: project data, GFA, revision status & drawing index"
    if "site" in src or "site" in str(row.get("suggestedFloorName") or "").lower():
        return prefix + "Site Plan: lot boundaries, access roads, setbacks & existing footprint"
    if role == "roof_plan" or "roof" in src or "roof" in str(row.get("suggestedFloorName") or "").lower():
        return prefix + "Roof Plan (topmost level): parapet, terrace slab, mumty/stair headroom, slope & roof drains (RD)"
    return prefix + "Reference sheet (kept active in background study context)"


def _render_register_rows_panel(panel, reg_rows, on_changed_fn, on_move_fn=None, on_delete_fn=None):
    """Render clutter-free Step 2 Assign rows: #, clickable PDF preview, sheet name, level/role, Revit view name, short description (Elev moved to Step 3!)."""
    panel.Children.Clear()
    if not reg_rows:
        tb = TextBlock()
        tb.Text = "No PDF sheets loaded yet. Click 'Upload PDF' in Step 1 or 'Upload More PDF' here."
        tb.Foreground = _hex_brush(_HEX_MUTED)
        tb.Margin = Thickness(8, 10, 8, 10)
        panel.Children.Add(tb)
        return

    b_border = _hex_brush("#DCDCDC")
    b_white = Brushes.White
    b_alt = _hex_brush("#F8F8F8")
    b_txt = _hex_brush(_HEX_TEXT)
    b_muted = _hex_brush(_HEX_MUTED)

    for idx, row in enumerate(reg_rows):
        row["selected"] = True
        wrap = Border()
        wrap.Background = b_white if idx % 2 == 0 else b_alt
        wrap.BorderBrush = b_border
        wrap.BorderThickness = Thickness(0, 0, 0, 1)
        wrap.Padding = Thickness(6, 4, 6, 4)
        g = Grid()
        for w in (32, 76, 155, 145, 190, 180):
            cd = ColumnDefinition()
            cd.Width = GridLength(w, GridUnitType.Pixel) if w != 180 else GridLength(1, GridUnitType.Star)
            g.ColumnDefinitions.Add(cd)

        # Col 0: Serial Number (#)
        sno = TextBlock()
        sno.Text = str(idx + 1)
        sno.FontSize = 11.2; sno.FontWeight = FontWeights.SemiBold
        sno.Foreground = b_muted
        sno.HorizontalAlignment = HorizontalAlignment.Center
        sno.VerticalAlignment = VerticalAlignment.Center
        Grid.SetColumn(sno, 0); g.Children.Add(sno)

        # Col 1: Clickable PDF / DWG / DXF Preview Thumbnail Button
        row_badge = _drawing_badge(row)
        btn_prev = Button()
        btn_prev.Width = 68; btn_prev.Height = 48
        btn_prev.Padding = Thickness(1); btn_prev.Margin = Thickness(0, 0, 6, 0)
        btn_prev.Background = Brushes.White
        btn_prev.BorderBrush = _hex_brush("#C8C8C8")
        btn_prev.BorderThickness = Thickness(1)
        btn_prev.ToolTip = "Click to preview this " + row_badge + " sheet."
        th = _load_frozen_thumb(row.get("thumbnailPath"), 64, 44)
        if th is not None:
            btn_prev.Content = th
        else:
            pt = TextBlock(); pt.Text = row_badge; pt.FontSize = 10
            pt.Foreground = b_muted; pt.HorizontalAlignment = HorizontalAlignment.Center; pt.VerticalAlignment = VerticalAlignment.Center
            btn_prev.Content = pt
        Grid.SetColumn(btn_prev, 1); g.Children.Add(btn_prev)

        # Col 2: PDF Sheet / File Name
        nm = TextBlock()
        nm.Text = str(row.get("fileName") or "")
        nm.FontSize = 11.2; nm.Foreground = b_txt; nm.VerticalAlignment = VerticalAlignment.Center
        nm.TextWrapping = TextWrapping.Wrap; nm.Margin = Thickness(2, 0, 6, 0)
        Grid.SetColumn(nm, 2); g.Children.Add(nm)

        # Col 3: Assigned Level / Role Dropdown (created before preview binding so preview stays in sync!)
        cmb = ComboBox()
        cmb.Height = 24; cmb.FontSize = 10.8; cmb.VerticalAlignment = VerticalAlignment.Center; cmb.Margin = Thickness(0, 0, 6, 0)
        cur_lbl = ROLE_TO_LABEL.get(row.get("role") or "reference", "Reference")
        sel_idx = 0
        for r_i, (_, r_lbl) in enumerate(ROLE_OPTIONS):
            cmb.Items.Add(r_lbl)
            if r_lbl == cur_lbl: sel_idx = r_i
        cmb.SelectedIndex = sel_idx
        Grid.SetColumn(cmb, 3); g.Children.Add(cmb)

        def _bind_prev(r_ref, b_ref, c_ref):
            def _on_prev_role_changed():
                new_lbl = ROLE_TO_LABEL.get(r_ref.get("role") or "reference", "Reference")
                for ci_i, (_, lbl_opt) in enumerate(ROLE_OPTIONS):
                    if lbl_opt == new_lbl:
                        c_ref.SelectedIndex = ci_i
                        break
                on_changed_fn()
            b_ref.Click += lambda s, a: _show_pdf_preview_dialog(r_ref, on_changed=_on_prev_role_changed)
        _bind_prev(row, btn_prev, cmb)

        # Col 4: Editable Revit View Name
        vname_tb = TextBox()
        vname_tb.Height = 24; vname_tb.FontSize = 10.8; vname_tb.VerticalAlignment = VerticalAlignment.Center
        vname_tb.Margin = Thickness(0, 0, 6, 0)
        vname_tb.ToolTip = "Revit view name created in Revit (FloorPlan for plans; Drafting View for notes/refs/elevations)."
        init_vn = _derive_default_view_name(row)
        if not row.get("suggestedFloorName"):
            row["suggestedFloorName"] = init_vn
        vname_tb.Text = init_vn
        def _bind_vn(r_ref, t_ref):
            def _vnc(s, a):
                r_ref["suggestedFloorName"] = str(t_ref.Text or "").strip()
            t_ref.TextChanged += _vnc
        _bind_vn(row, vname_tb)
        Grid.SetColumn(vname_tb, 4); g.Children.Add(vname_tb)

        def _bind_cmb(r_ref, c_ref, vn_ref):
            def _chg(s, a):
                lbl = str(c_ref.SelectedItem or "Reference")
                new_role = LABEL_TO_ROLE.get(lbl, "reference")
                r_ref["role"] = new_role
                r_ref["selected"] = True
                if not str(vn_ref.Text or "").strip():
                    auto_vn = _derive_default_view_name(r_ref)
                    r_ref["suggestedFloorName"] = auto_vn
                    vn_ref.Text = auto_vn
                on_changed_fn()
            c_ref.SelectionChanged += _chg
        _bind_cmb(row, cmb, vname_tb)

        # Col 5: Short description & key parameters for future modeling
        desc = TextBlock()
        desc.Text = _short_sheet_description(row)
        desc.FontSize = 10.2; desc.Foreground = b_muted
        desc.VerticalAlignment = VerticalAlignment.Center; desc.Margin = Thickness(4, 0, 2, 0)
        desc.TextWrapping = TextWrapping.Wrap
        Grid.SetColumn(desc, 5); g.Children.Add(desc)

        wrap.Child = g
        panel.Children.Add(wrap)


def _render_step_gallery_panel(slot, run_snap, pal, on_resume_fn, on_resolve_sel_fn=None):
    slot.Children.Clear()
    if not run_snap:
        slot.Visibility = Visibility.Collapsed
        return
    slot.Visibility = Visibility.Visible
    job = run_snap.get("job") or {}
    items = run_snap.get("items") or []
    steps = run_snap.get("steps") or []
    jstate = str(job.get("state") or "idle").lower()

    if jstate in ("completed", "failed", "canceled"):
        res_bar = Border()
        res_bar.Background = _hex_brush("#F5F5F5")
        res_bar.BorderBrush = pal["green"] if jstate == "completed" else (pal["red"] if jstate == "failed" else pal["amber"])
        res_bar.BorderThickness = Thickness(1); res_bar.Padding = Thickness(8, 6, 8, 6); res_bar.Margin = Thickness(0, 0, 0, 6)
        rdp = DockPanel()
        rbtns = StackPanel(); rbtns.Orientation = Orientation.Horizontal; DockPanel.SetDock(rbtns, Dock.Right)
        if jstate in ("failed", "canceled"):
            b_retry = Button(); b_retry.Content = "Retry Failed"; b_retry.Padding = Thickness(8, 2, 8, 2); b_retry.Margin = Thickness(0, 0, 6, 0)
            b_res = Button(); b_res.Content = "Resume"; b_res.Padding = Thickness(8, 2, 8, 2)
            b_retry.Click += lambda s, a: on_resume_fn(job.get("runId"), True)
            b_res.Click += lambda s, a: on_resume_fn(job.get("runId"), False)
            rbtns.Children.Add(b_retry); rbtns.Children.Add(b_res)
        rdp.Children.Add(rbtns)
        plan_done = len([i for i in items if i.get("role") in BUILDABLE_ROLES and i.get("itemState") == "done"])
        plan_tot = len([i for i in items if i.get("role") in BUILDABLE_ROLES and i.get("itemState") != "skipped"])
        rt = TextBlock()
        rt.Text = "Result: {0} — {1}/{2} floor(s) built ({3}%)  |  {4}".format(
            jstate.upper(), plan_done, plan_tot, int(round(float(job.get("progressPct") or 0))),
            str(job.get("errorMessage") or job.get("currentLabel") or ""))
        rt.FontWeight = FontWeights.SemiBold; rt.FontSize = 11.5
        rt.Foreground = res_bar.BorderBrush; rt.TextWrapping = TextWrapping.Wrap
        rdp.Children.Add(rt); res_bar.Child = rdp
        slot.Children.Add(res_bar)

    if jstate == "paused_selector":
        sb = Border(); sb.Background = _hex_brush("#FFF8E1"); sb.BorderBrush = pal["amber"]; sb.BorderThickness = Thickness(1)
        sb.Padding = Thickness(8, 6, 8, 6); sb.Margin = Thickness(0, 0, 0, 6)
        sdp = DockPanel()
        if on_resolve_sel_fn is not None:
            b_sel = Button(); b_sel.Content = "Resolve Selector"; b_sel.Padding = Thickness(8, 2, 8, 2)
            b_sel.Click += lambda s, a: on_resolve_sel_fn()
            DockPanel.SetDock(b_sel, Dock.Right); sdp.Children.Add(b_sel)
        st_txt = TextBlock()
        st_txt.Text = "Selector pause: confirm ambiguous element(s) to continue building."
        st_txt.Foreground = pal["amber"]; st_txt.FontWeight = FontWeights.SemiBold; st_txt.VerticalAlignment = VerticalAlignment.Center
        sdp.Children.Add(st_txt); sb.Child = sdp; slot.Children.Add(sb)

    hdr = TextBlock()
    hdr.Text = "Step Gallery Screenshots ({0})".format(len(steps))
    hdr.FontWeight = FontWeights.SemiBold; hdr.FontSize = 11.5; hdr.Margin = Thickness(0, 2, 0, 4)
    slot.Children.Add(hdr)

    for st in steps:
        row = Border(); row.Background = Brushes.White; row.BorderBrush = _hex_brush("#D0D0D0")
        row.BorderThickness = Thickness(1); row.Padding = Thickness(6, 4, 6, 4); row.Margin = Thickness(0, 0, 0, 4)
        dp = DockPanel()
        th = _load_frozen_thumb(st.get("thumbPath"), 64, 46)
        if th is not None:
            th.Margin = Thickness(0, 0, 8, 0)
            DockPanel.SetDock(th, Dock.Left); dp.Children.Add(th)
        bt = TextBlock(); bt.Text = str(st.get("status") or "").upper(); bt.FontSize = 10.5; bt.FontWeight = FontWeights.Bold
        bt.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(bt, Dock.Right)
        bt.Foreground = pal["green"] if bt.Text == "DONE" else (pal["red"] if bt.Text == "FAILED" else pal["blue"])
        dp.Children.Add(bt)
        sp = StackPanel(); sp.VerticalAlignment = VerticalAlignment.Center
        t1 = TextBlock(); t1.Text = str(st.get("title") or st.get("stageKey") or "Step"); t1.FontWeight = FontWeights.SemiBold; t1.FontSize = 11.5
        t2 = TextBlock(); t2.Text = str(st.get("summary") or ""); t2.FontSize = 10.5; t2.Foreground = _hex_brush(_HEX_MUTED); t2.TextWrapping = TextWrapping.Wrap
        sp.Children.Add(t1); sp.Children.Add(t2); dp.Children.Add(sp); row.Child = dp
        slot.Children.Add(row)


def _render_csm_rows(panel, families):
    panel.Children.Clear()
    if not families:
        tb = TextBlock(); tb.Text = "No matching families found in CSM Library."
        tb.Foreground = _hex_brush(_HEX_MUTED); tb.Margin = Thickness(8); panel.Children.Add(tb)
        return
    for i, f in enumerate(families):
        b = Border()
        b.Background = Brushes.White if i % 2 == 0 else _hex_brush("#F8F8F8")
        b.BorderBrush = _hex_brush("#E0E0E0"); b.BorderThickness = Thickness(0, 0, 0, 1)
        b.Padding = Thickness(6, 4, 6, 4)
        g = Grid()
        for w in (250, 160, 160, 52, 120):
            cd = ColumnDefinition()
            cd.Width = GridLength(w, GridUnitType.Pixel) if w != 120 else GridLength(1, GridUnitType.Star)
            g.ColumnDefinitions.Add(cd)
        vals = (
            str(f.get("familyName") or ""),
            str(f.get("revitCategory") or ""),
            str(f.get("phase") or ""),
            str(f.get("typeCount") or 1),
            str(f.get("sha256Hex") or "")[:12],
        )
        for ci, v in enumerate(vals):
            tb = TextBlock(); tb.Text = v; tb.FontSize = 11.0; tb.Foreground = _hex_brush(_HEX_TEXT)
            tb.Margin = Thickness(0, 0, 6, 0); tb.VerticalAlignment = VerticalAlignment.Center
            Grid.SetColumn(tb, ci); g.Children.Add(tb)
        b.Child = g; panel.Children.Add(b)


def _render_agents_rows(panel, agents, can_approve_all_base, val_errors, on_preview, on_approve):
    panel.Children.Clear()
    if not agents:
        tb = TextBlock(); tb.Text = "Confirm Intake page assignment first, then click 'Run Parallel 6-Agent Plan'."
        tb.Foreground = _hex_brush(_HEX_MUTED); tb.Margin = Thickness(8); panel.Children.Add(tb)
        return
    for i, a in enumerate(agents):
        b = Border()
        b.Background = Brushes.White if i % 2 == 0 else _hex_brush("#F8F8F8")
        b.BorderBrush = _hex_brush("#E0E0E0"); b.BorderThickness = Thickness(0, 0, 0, 1)
        b.Padding = Thickness(6, 4, 6, 4)
        g = Grid()
        for w in (148, 86, 62, 72, 220, 62, 74):
            cd = ColumnDefinition()
            cd.Width = GridLength(w, GridUnitType.Pixel) if w != 220 else GridLength(1, GridUnitType.Star)
            g.ColumnDefinitions.Add(cd)

        aid = str(a.get("agentId") or "")
        st = str(a.get("status") or "waiting")
        st_color = "#107C10" if st == "done" else ("#B45309" if st == "needs_user" else ("#B91C1C" if st == "failed" else _HEX_MUTED))
        planned_txt = "{0}{1}".format(a.get("plannedCount") or 0, " (sht)" if aid == "documentation" else "")
        ver_txt = str(a.get("verifiedPlacedCount") or 0)

        t_name = TextBlock(); t_name.Text = str(a.get("displayName") or aid); t_name.FontWeight = FontWeights.SemiBold; t_name.FontSize = 10.8; t_name.VerticalAlignment = VerticalAlignment.Center
        t_st = TextBlock(); t_st.Text = st; t_st.Foreground = _hex_brush(st_color); t_st.FontWeight = FontWeights.SemiBold; t_st.FontSize = 10.5; t_st.VerticalAlignment = VerticalAlignment.Center
        t_pl = TextBlock(); t_pl.Text = planned_txt; t_pl.FontSize = 10.8; t_pl.VerticalAlignment = VerticalAlignment.Center
        t_vr = TextBlock(); t_vr.Text = ver_txt; t_vr.FontSize = 10.8; t_vr.FontWeight = FontWeights.SemiBold; t_vr.VerticalAlignment = VerticalAlignment.Center
        t_nt = TextBlock(); t_nt.Text = str(a.get("note") or ""); t_nt.FontSize = 10.2; t_nt.Foreground = _hex_brush(_HEX_TEXT)
        t_nt.TextWrapping = TextWrapping.Wrap; t_nt.Margin = Thickness(0, 0, 6, 0); t_nt.VerticalAlignment = VerticalAlignment.Center

        for ci, ctrl in enumerate((t_name, t_st, t_pl, t_vr, t_nt)):
            Grid.SetColumn(ctrl, ci); g.Children.Add(ctrl)

        b_prev = Button(); b_prev.Content = "Preview"; b_prev.Height = 22; b_prev.FontSize = 10.0; b_prev.Margin = Thickness(0, 0, 4, 0)
        def _mk_prev(rec):
            def _h(s, e): on_preview(rec)
            return _h
        b_prev.Click += _mk_prev(a)
        Grid.SetColumn(b_prev, 5); g.Children.Add(b_prev)

        b_app = Button(); b_app.Height = 22; b_app.FontSize = 10.0
        if aid == "validator":
            b_app.Content = "Gate"; b_app.IsEnabled = False
        elif aid == "documentation":
            b_app.Content = "Active" if str(a.get("phaseScope") or "") == "phase-2" else "Phase 2"
            b_app.IsEnabled = False
        elif a.get("approved"):
            b_app.Content = "Approved"; b_app.IsEnabled = False
        elif aid == "mep" and not a.get("approvalRequired"):
            b_app.Content = "Optional"; b_app.IsEnabled = False
        else:
            b_app.Content = "Approve"
            b_app.IsEnabled = bool(can_approve_all_base) and int(val_errors or 0) == 0
        def _mk_app(agent_id):
            def _h(s, e): on_approve(agent_id)
            return _h
        b_app.Click += _mk_app(aid)
        Grid.SetColumn(b_app, 6); g.Children.Add(b_app)

        b.Child = g; panel.Children.Add(b)


def _build_agents_page(env, state, log_fn, headless):
    """Builds the classic Revit legacy light 'Agents' (6-agent parallel mode) tab at module scope (IPy 2.7 safe)."""
    scroll = ScrollViewer(); scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    scroll.Visibility = Visibility.Collapsed
    root = StackPanel(); root.Margin = Thickness(0, 0, 4, 4); scroll.Content = root

    ag_state = {"snap": None}

    def _btn_a(txt, mr=6):
        b = Button(); b.Content = txt; b.Height = 24; b.Padding = Thickness(8, 0, 8, 0)
        b.Margin = Thickness(0, 0, mr, 4); b.FontSize = 11.0
        return b

    # Top controls
    gb_top = GroupBox(); gb_top.Header = "6-Agent Parallel Mode (Agents 1-5 Plan in Parallel · Serial Single-Threaded Revit Build)"
    gb_top.Background = Brushes.White; gb_top.BorderBrush = _hex_brush(_HEX_BORDER); gb_top.Padding = Thickness(6); gb_top.Margin = Thickness(0, 0, 0, 6)
    sp_top = StackPanel(); gb_top.Content = sp_top
    bar = StackPanel(); bar.Orientation = Orientation.Horizontal
    chk_intake_ok = CheckBox(); chk_intake_ok.Content = "Intake page assignment confirmed"; chk_intake_ok.VerticalAlignment = VerticalAlignment.Center
    chk_intake_ok.Margin = Thickness(0, 0, 10, 4); chk_intake_ok.FontSize = 11.0
    btn_run_plan = _btn_a("Run 6-Agent Plan")
    btn_approve_all = _btn_a("Approve All"); btn_approve_all.IsEnabled = False
    btn_build_serial = _btn_a("Build Serially in Revit"); btn_build_serial.FontWeight = FontWeights.SemiBold; btn_build_serial.IsEnabled = False
    btn_unlock_p2 = _btn_a("Unlock Phase 2")
    btn_doc_run = _btn_a("Doc 02 Run / 03 Update", mr=0); btn_doc_run.IsEnabled = False
    for w in (chk_intake_ok, btn_run_plan, btn_approve_all, btn_build_serial, btn_unlock_p2, btn_doc_run): bar.Children.Add(w)
    sp_top.Children.Add(bar)

    lbl_gate = TextBlock(); lbl_gate.FontSize = 10.8; lbl_gate.Foreground = _hex_brush(_HEX_MUTED)
    lbl_gate.Text = "Confirm Intake assignment -> Plan -> Review agent overlays -> Approve (or Approve All) -> Build Serially. Provider cap: 2 parallel slots."
    sp_top.Children.Add(lbl_gate)
    root.Children.Add(gb_top)

    # Agents table
    gb_tbl = GroupBox(); gb_tbl.Header = "Agent Status & Honest Counters (Planned vs Verified in Revit — Never Mixed)"
    gb_tbl.Background = Brushes.White; gb_tbl.BorderBrush = _hex_brush(_HEX_BORDER); gb_tbl.Padding = Thickness(6); gb_tbl.Margin = Thickness(0, 0, 0, 6)
    sp_tbl = StackPanel(); gb_tbl.Content = sp_tbl

    hdr = Border(); hdr.Background = _hex_brush("#EAEAEA"); hdr.Padding = Thickness(6, 3, 6, 3)
    hg = Grid()
    for w in (148, 86, 62, 72, 220, 62, 74):
        cd = ColumnDefinition()
        cd.Width = GridLength(w, GridUnitType.Pixel) if w != 220 else GridLength(1, GridUnitType.Star)
        hg.ColumnDefinitions.Add(cd)
    for ci, ht in enumerate(("Agent", "Status", "Planned", "Verified", "Note / Phase", "Overlay", "Approval")):
        htb = TextBlock(); htb.Text = ht; htb.FontWeight = FontWeights.SemiBold; htb.FontSize = 10.5
        Grid.SetColumn(htb, ci); hg.Children.Add(htb)
    hdr.Child = hg; sp_tbl.Children.Add(hdr)

    rows_panel = StackPanel(); sp_tbl.Children.Add(rows_panel)

    # Footer separate totals
    ftr = Border(); ftr.Background = _hex_brush("#F4F4F4"); ftr.BorderBrush = _hex_brush("#DCDCDC"); ftr.BorderThickness = Thickness(0, 1, 0, 0)
    ftr.Padding = Thickness(8, 5, 8, 5); ftr.Margin = Thickness(0, 4, 0, 0)
    lbl_totals = TextBlock(); lbl_totals.FontSize = 11.0; lbl_totals.FontWeight = FontWeights.SemiBold
    lbl_totals.Text = "Model Totals — Planned: 0  |  Verified in Revit (BF_ID): 0  |  Disconnected: 0  |  Last Run New: 0  (Doc sheets tracked separately)"
    ftr.Child = lbl_totals; sp_tbl.Children.Add(ftr)
    root.Children.Add(gb_tbl)

    # Selected Agent Plan Overlay Preview (Read-only JSON / Documentation 01 Setup)
    gb_prev = GroupBox(); gb_prev.Header = "Selected Agent Plan Overlay Preview (Read-Only JSON)"
    gb_prev.Background = Brushes.White; gb_prev.BorderBrush = _hex_brush(_HEX_BORDER); gb_prev.Padding = Thickness(6); gb_prev.Margin = Thickness(0, 0, 0, 6)
    txt_prev = TextBox(); txt_prev.IsReadOnly = True; txt_prev.Height = 135
    try:
        from System.Windows.Media import FontFamily as _WpfFontFamily
        txt_prev.FontFamily = _WpfFontFamily("Consolas")
    except Exception:
        pass
    txt_prev.FontSize = 10.5; txt_prev.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; txt_prev.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
    txt_prev.Text = "Click 'Preview' on any agent row to inspect its typed JSON plan or Documentation read-only sheet preview."
    gb_prev.Content = txt_prev
    root.Children.Add(gb_prev)

    def _on_preview(rec):
        raw = str(rec.get("planSummaryJson") or "{}")
        try:
            pretty = json.dumps(json.loads(raw), indent=2)
        except Exception:
            pretty = raw
        gb_prev.Header = "Overlay Preview — {0} ({1}, scope={2})".format(rec.get("displayName"), rec.get("status"), rec.get("phaseScope"))
        txt_prev.Text = pretty

    def _apply_snap(snap):
        ag_state["snap"] = snap
        if not snap:
            _render_agents_rows(rows_panel, [], False, 0, _on_preview, _on_approve_one)
            btn_approve_all.IsEnabled = False; btn_build_serial.IsEnabled = False
            return
        agents = snap.get("agents") or []
        val_errs = int(snap.get("validatorErrorCount") or 0)
        can_all = bool(snap.get("canApproveAll")) and val_errs == 0
        can_bld = bool(snap.get("canBuildSerially")) and val_errs == 0
        btn_approve_all.IsEnabled = can_all
        btn_build_serial.IsEnabled = can_bld
        p2_open = bool((snap.get("documentationPreview") or {}).get("runEnabled"))
        btn_doc_run.IsEnabled = p2_open
        btn_unlock_p2.Content = "Phase 2 Active" if p2_open else "Unlock Phase 2"
        lbl_gate.Text = str(snap.get("buildLockReason") or "")
        lbl_gate.Foreground = _hex_brush("#B91C1C" if val_errs > 0 else ("#107C10" if can_bld else _HEX_MUTED))
        lbl_totals.Text = "Model Totals — Planned: {0}  |  Verified in Revit (BF_ID): {1}  |  Disconnected: {2}  |  Last Run New: {3}  (Doc sheets separate)".format(
            snap.get("totalPlannedCount") or 0,
            snap.get("totalVerifiedPlacedCount") or 0,
            snap.get("disconnectedCount") or 0,
            snap.get("newElementsLastBuild") or 0,
        )
        _render_agents_rows(rows_panel, agents, bool(snap.get("intakeConfirmed")), val_errs, _on_preview, _on_approve_one)

    def _on_approve_one(agent_id):
        flr_id = state.get("floorId")
        if not flr_id: return
        try:
            snap = _backend_request(env, "POST", "/api/floors/{0}/agents/{1}/approve".format(flr_id, agent_id), {})
            _apply_snap(snap); log_fn("Approved agent: " + str(agent_id))
        except Exception as ex:
            lbl_gate.Text = "Approve blocked: " + str(ex); log_fn("Approve error: " + str(ex))

    def _on_run_plan(s, a):
        flr_id = state.get("floorId")
        if not flr_id:
            lbl_gate.Text = "Select a floor in Manual or Auto Run first."; return
        if not bool(chk_intake_ok.IsChecked):
            lbl_gate.Text = "Check 'Intake page assignment confirmed' after confirming Drawing Register first."
            log_fn("6-Agent Plan blocked: Intake assignment not confirmed."); return
        try:
            snap = _backend_request(env, "POST", "/api/floors/{0}/agents/plan".format(flr_id), {"intakeConfirmed": True}, timeout_sec=60)
            _apply_snap(snap); log_fn("6-Agent parallel plan complete: planned={0}, validatorErrs={1}".format(snap.get("totalPlannedCount"), snap.get("validatorErrorCount")))
        except Exception as ex:
            lbl_gate.Text = "6-Agent plan failed: " + str(ex); log_fn("6-Agent plan error: " + str(ex))

    def _on_approve_all(s, a):
        flr_id = state.get("floorId")
        if not flr_id: return
        try:
            snap = _backend_request(env, "POST", "/api/floors/{0}/agents/approve-all".format(flr_id), {})
            _apply_snap(snap); log_fn("Approve All succeeded — serial Revit build unlocked.")
        except Exception as ex:
            lbl_gate.Text = "Approve All blocked: " + str(ex); log_fn("Approve All error: " + str(ex))

    def _on_build_serial(s, a):
        flr_id = state.get("floorId")
        if not flr_id: return
        if MessageBox.Show("Dispatch merged approved plan SERIALLY to Revit (1 transaction per phase, BF_ID dedup)?",
                           "Confirm Serial Revit Build", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes:
            return
        try:
            res = _backend_request(env, "POST", "/api/floors/{0}/agents/apply-serial".format(flr_id), {}, timeout_sec=240)
            _apply_snap(res.get("run"))
            log_fn("Serial build OK: planned={0}, verifiedPlaced={1}, new={2}, disconnected={3}".format(
                res.get("plannedCount"), res.get("verifiedPlacedCount"), res.get("newElements"), res.get("disconnectedCount")))
        except Exception as ex:
            lbl_gate.Text = "Serial build failed: " + str(ex); log_fn("Serial build error: " + str(ex))

    def _on_unlock_phase2(s, a):
        proj_id = state.get("projectId")
        if not proj_id: return
        try:
            res = _backend_request(env, "POST", "/api/projects/{0}/phase2/unlock".format(proj_id), {"enabled": True, "synthesizeFloors": True}, timeout_sec=120)
            log_fn("Phase 2 unlocked: " + str(res.get("floors") or "OK"))
            flr_id = state.get("floorId")
            if flr_id:
                snap = _backend_request(env, "GET", "/api/floors/{0}/agents/latest".format(flr_id), None)
                _apply_snap(snap)
        except Exception as ex:
            lbl_gate.Text = "Unlock Phase 2 failed: " + str(ex); log_fn("Phase 2 unlock error: " + str(ex))

    def _on_doc_run(s, a):
        proj_id = state.get("projectId")
        if not proj_id: return
        try:
            res = _backend_request(env, "POST", "/api/projects/{0}/documentation/run".format(proj_id), {}, timeout_sec=180)
            doc_r = res.get("documentation") or {}
            log_fn("Doc 02 Run OK: sheetsCreated={0} totalSheets={1} schedules={2} alum={3}".format(
                doc_r.get("sheetsCreated"), doc_r.get("totalSheets"), doc_r.get("totalSchedules"), doc_r.get("verifiedAluminiumCount")))
            flr_id = state.get("floorId")
            if flr_id:
                snap = _backend_request(env, "GET", "/api/floors/{0}/agents/latest".format(flr_id), None)
                _apply_snap(snap)
        except Exception as ex:
            lbl_gate.Text = "Doc 02 Run failed: " + str(ex); log_fn("Doc 02 Run error: " + str(ex))

    btn_run_plan.Click += _on_run_plan
    btn_approve_all.Click += _on_approve_all
    btn_build_serial.Click += _on_build_serial
    btn_unlock_p2.Click += _on_unlock_phase2
    btn_doc_run.Click += _on_doc_run
    _apply_snap(None)

    return scroll, {
        "apply_snapshot": _apply_snap,
        "btn_approve_all": btn_approve_all,
        "btn_build_serial": btn_build_serial,
        "lbl_totals": lbl_totals,
        "lbl_gate": lbl_gate,
    }


def _render_vg_live_rows(panel, elements, on_pick):
    panel.Children.Clear()
    if not elements:
        tb = TextBlock(); tb.Text = "Click 'Sync From Revit' to fetch live model elements (BF_ID, Family, Type, Pinned, Slab Offset)."
        tb.Foreground = _hex_brush(_HEX_MUTED); tb.Margin = Thickness(8); panel.Children.Add(tb)
        return
    for i, el in enumerate(elements):
        b = Border()
        b.Background = Brushes.White if i % 2 == 0 else _hex_brush("#F8F8F8")
        b.BorderBrush = _hex_brush("#E0E0E0"); b.BorderThickness = Thickness(0, 0, 0, 1)
        b.Padding = Thickness(6, 3, 6, 3)
        g = Grid()
        for w in (125, 86, 175, 160, 56, 70, 56):
            cd = ColumnDefinition()
            cd.Width = GridLength(w, GridUnitType.Pixel) if w != 160 else GridLength(1, GridUnitType.Star)
            g.ColumnDefinitions.Add(cd)
        off_s = "{0:.1f}\"".format(float(el["elevationOffsetIn"])) if el.get("elevationOffsetIn") is not None else ""
        vals = (
            str(el.get("bfId") or ""),
            str(el.get("category") or ""),
            str(el.get("familyName") or ""),
            str(el.get("typeName") or ""),
            "Yes" if el.get("pinned") else "No",
            off_s,
        )
        for ci, v in enumerate(vals):
            tb = TextBlock(); tb.Text = v; tb.FontSize = 10.5; tb.Foreground = _hex_brush(_HEX_TEXT)
            tb.VerticalAlignment = VerticalAlignment.Center; tb.Margin = Thickness(0, 0, 4, 0)
            Grid.SetColumn(tb, ci); g.Children.Add(tb)
        btn_pick = Button(); btn_pick.Content = "Select"; btn_pick.Height = 20; btn_pick.FontSize = 10.0
        def _mk_pick(row):
            def _h(s, a): on_pick(row)
            return _h
        btn_pick.Click += _mk_pick(el)
        Grid.SetColumn(btn_pick, 6); g.Children.Add(btn_pick)
        b.Child = g; panel.Children.Add(b)


def _build_vg_sync_page(env, state, log_fn, headless):
    """Builds the classic Revit legacy light 'VG & Sync' page at module scope (IPy 2.7 closure-safe)."""
    scroll = ScrollViewer(); scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    scroll.Visibility = Visibility.Collapsed
    root = StackPanel(); root.Margin = Thickness(0, 0, 4, 4); scroll.Content = root

    vg_state = {"selectedIds": [], "selectedCat": "", "liveElements": [], "liveFamilies": [], "lastPatch": None}

    def _btn_s(txt, mr=6, w=None):
        b = Button(); b.Content = txt; b.Height = 24; b.Padding = Thickness(8, 0, 8, 0)
        b.Margin = Thickness(0, 0, mr, 4); b.FontSize = 11.0
        if w is not None: b.Width = w
        return b

    def _grp(title):
        gb = GroupBox(); gb.Header = title; gb.Margin = Thickness(0, 0, 0, 6); gb.Padding = Thickness(6)
        gb.Background = Brushes.White; gb.BorderBrush = _hex_brush(_HEX_BORDER)
        sp = StackPanel(); gb.Content = sp
        return gb, sp

    # 1. Prompt bar (strict JSON patch -> explicit confirmation)
    gb_p, sp_p = _grp("Visibility / Graphics Prompt (Strict JSON Patch — Always Confirmed)")
    row_p = DockPanel()
    btn_prev_patch = _btn_s("Preview Action Patch", mr=0)
    DockPanel.SetDock(btn_prev_patch, Dock.Right); row_p.Children.Add(btn_prev_patch)
    txt_vg_prompt = TextBox(); txt_vg_prompt.Height = 24; txt_vg_prompt.Margin = Thickness(0, 0, 6, 0)
    txt_vg_prompt.Text = "hide and isolate beams and columns in 3D"
    row_p.Children.Add(txt_vg_prompt); sp_p.Children.Add(row_p)
    lbl_vg_status = TextBlock(); lbl_vg_status.FontSize = 10.5; lbl_vg_status.Foreground = _hex_brush(_HEX_MUTED)
    lbl_vg_status.Margin = Thickness(0, 3, 0, 0)
    lbl_vg_status.Text = "Try: 'hide and isolate beams and columns in 3D', 'shaded view', 'consistent colors', 'pin grids and levels', 'set bath slab 5 in below bedroom', 'remove detail lines'."
    sp_p.Children.Add(lbl_vg_status)
    root.Children.Add(gb_p)

    # 2. Quick VG, Display Style & Pin/Unpin controls
    gb_q, sp_q = _grp("View Style, Categories & Pin / Unpin")
    row_st = StackPanel(); row_st.Orientation = Orientation.Horizontal; row_st.Margin = Thickness(0, 0, 0, 4)
    lbl_sc = TextBlock(); lbl_sc.Text = "Scope:"; lbl_sc.VerticalAlignment = VerticalAlignment.Center; lbl_sc.Margin = Thickness(0, 0, 4, 0)
    cmb_scope = ComboBox(); cmb_scope.Width = 105; cmb_scope.Height = 23; cmb_scope.Margin = Thickness(0, 0, 10, 0)
    for sc in ("active_view", "3d_view"): cmb_scope.Items.Add(sc)
    cmb_scope.SelectedIndex = 0
    lbl_ds = TextBlock(); lbl_ds.Text = "Display Style:"; lbl_ds.VerticalAlignment = VerticalAlignment.Center; lbl_ds.Margin = Thickness(0, 0, 4, 0)
    cmb_style = ComboBox(); cmb_style.Width = 140; cmb_style.Height = 23; cmb_style.Margin = Thickness(0, 0, 6, 0)
    for ds in ("HiddenLine", "Shading", "ShadingWithEdges", "ConsistentColors", "Wireframe", "Realistic"): cmb_style.Items.Add(ds)
    cmb_style.SelectedIndex = 1
    btn_apply_style = _btn_s("Apply Style", mr=6)
    btn_reset_vg = _btn_s("Reset VG", mr=6)
    btn_del_dl = _btn_s("Remove Detail Lines", mr=0)
    for w in (lbl_sc, cmb_scope, lbl_ds, cmb_style, btn_apply_style, btn_reset_vg, btn_del_dl): row_st.Children.Add(w)
    sp_q.Children.Add(row_st)

    cat_wrap = WrapPanel(); cat_wrap.Margin = Thickness(0, 2, 0, 4)
    cat_checks = {}
    for ck in ("beams", "columns", "foundations", "walls", "slabs", "doors", "windows", "stairs", "grids", "levels"):
        cb = CheckBox(); cb.Content = ck.capitalize(); cb.Margin = Thickness(0, 0, 10, 2); cb.FontSize = 11.0
        cat_checks[ck] = cb; cat_wrap.Children.Add(cb)
    sp_q.Children.Add(cat_wrap)

    row_act = StackPanel(); row_act.Orientation = Orientation.Horizontal
    btn_hide = _btn_s("Hide")
    btn_isolate = _btn_s("Isolate")
    btn_unhide = _btn_s("Unhide")
    btn_pin = _btn_s("Pin")
    btn_unpin = _btn_s("Unpin")
    for b in (btn_hide, btn_isolate, btn_unhide, btn_pin, btn_unpin): row_act.Children.Add(b)
    sp_q.Children.Add(row_act)
    root.Children.Add(gb_q)

    # 3. Live Revit Sync & Loaded Family Type Swap
    gb_sy, sp_sy = _grp("Live Revit Model Sync & Loaded Family Type Swap")
    row_sy = StackPanel(); row_sy.Orientation = Orientation.Horizontal; row_sy.Margin = Thickness(0, 0, 0, 4)
    btn_sync_revit = _btn_s("Sync From Revit")
    btn_load_fams = _btn_s("Load Revit Families")
    lbl_sel = TextBlock(); lbl_sel.Text = "Selected: (none)"; lbl_sel.VerticalAlignment = VerticalAlignment.Center
    lbl_sel.Margin = Thickness(6, 0, 8, 0); lbl_sel.FontSize = 10.5
    cmb_swap_type = ComboBox(); cmb_swap_type.Width = 220; cmb_swap_type.Height = 23; cmb_swap_type.Margin = Thickness(0, 0, 6, 0)
    btn_swap_type = _btn_s("Swap Type", mr=0)
    for w in (btn_sync_revit, btn_load_fams, lbl_sel, cmb_swap_type, btn_swap_type): row_sy.Children.Add(w)
    sp_sy.Children.Add(row_sy)

    hdr_b = Border(); hdr_b.Background = _hex_brush("#EAEAEA"); hdr_b.Padding = Thickness(6, 3, 6, 3)
    hg = Grid()
    for w in (125, 86, 175, 160, 56, 70, 56):
        cd = ColumnDefinition()
        cd.Width = GridLength(w, GridUnitType.Pixel) if w != 160 else GridLength(1, GridUnitType.Star)
        hg.ColumnDefinitions.Add(cd)
    for ci, ht in enumerate(("BF_ID", "Category", "Family", "Type", "Pinned", "Offset", "")):
        htb = TextBlock(); htb.Text = ht; htb.FontWeight = FontWeights.SemiBold; htb.FontSize = 10.5
        Grid.SetColumn(htb, ci); hg.Children.Add(htb)
    hdr_b.Child = hg; sp_sy.Children.Add(hdr_b)

    live_rows_panel = StackPanel()
    live_sv = ScrollViewer(); live_sv.Height = 140; live_sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    live_sv.Content = live_rows_panel; sp_sy.Children.Add(live_sv)
    _render_vg_live_rows(live_rows_panel, [], lambda r: None)
    root.Children.Add(gb_sy)

    # 4. Per-Room Floor Slab Offset & Boundary Edit (Confirmed)
    gb_sl, sp_sl = _grp("Per-Room Floor Slab (e.g. Attached Bath -5 in Below Bedroom)")
    row_sl = StackPanel(); row_sl.Orientation = Orientation.Horizontal; row_sl.Margin = Thickness(0, 0, 0, 4)
    def _lbl(t):
        x = TextBlock(); x.Text = t; x.VerticalAlignment = VerticalAlignment.Center; x.Margin = Thickness(0, 0, 4, 0); x.FontSize = 11.0; return x
    txt_slab_id = TextBox(); txt_slab_id.Width = 110; txt_slab_id.Height = 23; txt_slab_id.Margin = Thickness(0, 0, 8, 0)
    txt_slab_room = TextBox(); txt_slab_room.Width = 120; txt_slab_room.Height = 23; txt_slab_room.Margin = Thickness(0, 0, 8, 0); txt_slab_room.Text = "Attached Bath"
    txt_slab_off = TextBox(); txt_slab_off.Width = 58; txt_slab_off.Height = 23; txt_slab_off.Margin = Thickness(0, 0, 8, 0); txt_slab_off.Text = "-5"
    btn_slab_apply = _btn_s("Preview & Confirm Slab Update", mr=0)
    for w in (_lbl("Slab BF_ID:"), txt_slab_id, _lbl("Room:"), txt_slab_room, _lbl("Offset (in):"), txt_slab_off, btn_slab_apply):
        row_sl.Children.Add(w)
    sp_sl.Children.Add(row_sl)
    row_bd = DockPanel()
    row_bd.Children.Add(_lbl("Boundary ft JSON (optional):"))
    txt_slab_bnd = TextBox(); txt_slab_bnd.Height = 23; txt_slab_bnd.Text = ""
    row_bd.Children.Add(txt_slab_bnd); sp_sl.Children.Add(row_bd)
    root.Children.Add(gb_sl)

    def _checked_cats():
        return [k for k, cb in cat_checks.items() if bool(cb.IsChecked)]

    def _confirm_and_apply_patch(patch):
        acts = patch.get("actions") or []
        if not acts:
            warns = "; ".join(patch.get("warnings") or ["No actionable commands."])
            lbl_vg_status.Text = warns; log_fn("VG prompt: " + warns); return
        lines = [str(a.get("description") or a.get("action")) for a in acts]
        msg = "Apply these Revit actions?\n\n- " + "\n- ".join(lines)
        if MessageBox.Show(msg, "Confirm Revit VG & Sync Action", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes:
            lbl_vg_status.Text = "Action cancelled by user."; return
        try:
            res = _backend_request(env, "POST", "/api/revit/vg/apply", {"confirmed": True, "patch": patch}, timeout_sec=60)
            st_msg = "Applied OK: view={0}, style={1}, affected={2}, actions={3}".format(
                res.get("activeViewName"), res.get("displayStyle"), res.get("affectedCount"), ", ".join(res.get("appliedActions") or []))
            lbl_vg_status.Text = st_msg; log_fn("VG: " + st_msg)
        except Exception as ex:
            lbl_vg_status.Text = "VG apply failed: " + str(ex); log_fn("VG apply error: " + str(ex))

    def _on_preview_patch(s, a):
        try:
            patch = _backend_request(env, "POST", "/api/revit/vg/parse", {
                "prompt": str(txt_vg_prompt.Text or ""),
                "scope": str(cmb_scope.SelectedItem or "active_view"),
                "selectedBfIds": list(vg_state["selectedIds"]),
            })
            vg_state["lastPatch"] = patch
            _confirm_and_apply_patch(patch)
        except Exception as ex:
            lbl_vg_status.Text = "VG parse failed: " + str(ex); log_fn("VG parse error: " + str(ex))

    def _quick_action(action_kind, style_name=None):
        sc = str(cmb_scope.SelectedItem or "active_view")
        cats = _checked_cats()
        ids = list(vg_state["selectedIds"])
        if action_kind not in ("reset_vg", "set_display_style", "remove_detail_lines") and not cats and not ids:
            lbl_vg_status.Text = "Select at least one category checkbox or element row first."; return
        act = {"action": action_kind, "scope": sc, "categories": cats, "targetBfIds": ids}
        if style_name:
            act["displayStyle"] = style_name
            act["description"] = "Set {0} Display Style to {1}.".format(sc, style_name)
        elif action_kind == "reset_vg":
            act["description"] = "Reset temporary hide/isolate and unhide Beamforge elements in {0}.".format(sc)
        elif action_kind == "remove_detail_lines":
            act["description"] = "Delete all Beamforge-tagged reference/detail lines (confirmed destructive)."
        else:
            act["description"] = "{0} categories [{1}] IDs [{2}] in {3}.".format(action_kind, ", ".join(cats), ", ".join(ids[:4]), sc)
        _confirm_and_apply_patch({"scope": sc, "requiresConfirmation": True, "actions": [act]})

    def _on_pick_el(row):
        bid = str(row.get("bfId") or "")
        if not bid: return
        if bid in vg_state["selectedIds"]:
            vg_state["selectedIds"].remove(bid)
        else:
            vg_state["selectedIds"].append(bid)
        vg_state["selectedCat"] = str(row.get("category") or "")
        lbl_sel.Text = "Selected: " + (", ".join(vg_state["selectedIds"][:3]) if vg_state["selectedIds"] else "(none)")
        if vg_state["selectedCat"] == "slabs":
            txt_slab_id.Text = bid
            if row.get("elevationOffsetIn") is not None:
                txt_slab_off.Text = str(row.get("elevationOffsetIn"))

    def _on_sync_revit(s, a):
        flr_id = state.get("floorId")
        if not flr_id:
            lbl_vg_status.Text = "Select a floor in Manual or run Auto Run first before syncing."; return
        try:
            res = _backend_request(env, "POST", "/api/floors/{0}/sync-from-revit".format(flr_id), {}, timeout_sec=30)
            elems = res.get("elements") or []
            vg_state["liveElements"] = elems
            _render_vg_live_rows(live_rows_panel, elems, _on_pick_el)
            lbl_vg_status.Text = "Synced {0} live Revit elements (view={1}, style={2}).".format(len(elems), res.get("activeViewName"), res.get("displayStyle"))
            log_fn(lbl_vg_status.Text)
        except Exception as ex:
            lbl_vg_status.Text = "Revit sync failed: " + str(ex); log_fn("Revit sync error: " + str(ex))

    def _on_load_fams(s, a):
        try:
            res = _backend_request(env, "GET", "/api/revit/live-families", timeout_sec=30)
            fams = res.get("families") or []
            vg_state["liveFamilies"] = fams
            cmb_swap_type.Items.Clear()
            for f in fams:
                cmb_swap_type.Items.Add("{0} | {1} : {2}".format(f.get("category"), f.get("familyName"), f.get("typeName")))
            if cmb_swap_type.Items.Count > 0: cmb_swap_type.SelectedIndex = 0
            lbl_vg_status.Text = "Loaded {0} live family types from active Revit document.".format(len(fams))
            log_fn(lbl_vg_status.Text)
        except Exception as ex:
            lbl_vg_status.Text = "Load Revit families failed: " + str(ex); log_fn("Live families error: " + str(ex))

    def _on_swap_type(s, a):
        if not vg_state["selectedIds"] or cmb_swap_type.SelectedItem is None:
            lbl_vg_status.Text = "Sync & select an element, load Revit families, then pick a target type."; return
        pick_txt = str(cmb_swap_type.SelectedItem)
        parts = pick_txt.split(" : ", 1)
        tname = parts[1].strip() if len(parts) == 2 else pick_txt
        fname = parts[0].split(" | ", 1)[1].strip() if " | " in parts[0] else ""
        patch = {
            "scope": str(cmb_scope.SelectedItem or "active_view"),
            "requiresConfirmation": True, "destructive": True,
            "actions": [{
                "action": "swap_type", "scope": str(cmb_scope.SelectedItem or "active_view"),
                "categories": _checked_cats(), "targetBfIds": list(vg_state["selectedIds"]),
                "targetFamilyName": fname, "targetTypeName": tname,
                "description": "Swap {0} to loaded Revit type '{1} : {2}'.".format(", ".join(vg_state["selectedIds"]), fname, tname),
            }]
        }
        _confirm_and_apply_patch(patch)

    def _on_slab_update(s, a):
        flr_id = state.get("floorId")
        sid = str(txt_slab_id.Text or "").strip()
        if not flr_id or not sid:
            lbl_vg_status.Text = "Select a floor and enter a Slab BF_ID."; return
        payload = {"roomName": str(txt_slab_room.Text or "").strip(), "confirmed": False}
        try: payload["elevationOffsetIn"] = float(str(txt_slab_off.Text or "0").strip())
        except ValueError: lbl_vg_status.Text = "Invalid Offset (in) number."; return
        raw_bnd = str(txt_slab_bnd.Text or "").strip()
        if raw_bnd:
            try: payload["boundaryFt"] = json.loads(raw_bnd)
            except ValueError as ex_b: lbl_vg_status.Text = "Invalid boundary JSON: " + str(ex_b); return
        try:
            prev = _backend_request(env, "POST", "/api/floors/{0}/slabs/{1}/update".format(flr_id, sid), payload, timeout_sec=30)
            if MessageBox.Show(str(prev.get("summary") or "Update slab?"), "Confirm Floor Slab Update", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes:
                lbl_vg_status.Text = "Slab update cancelled."; return
            payload["confirmed"] = True
            done = _backend_request(env, "POST", "/api/floors/{0}/slabs/{1}/update".format(flr_id, sid), payload, timeout_sec=60)
            lbl_vg_status.Text = str(done.get("summary") or "Slab updated."); log_fn(lbl_vg_status.Text)
        except Exception as ex:
            lbl_vg_status.Text = "Slab update failed: " + str(ex); log_fn("Slab update error: " + str(ex))

    btn_prev_patch.Click += _on_preview_patch
    btn_apply_style.Click += lambda s, a: _quick_action("set_display_style", str(cmb_style.SelectedItem or "Shading"))
    btn_reset_vg.Click += lambda s, a: _quick_action("reset_vg")
    btn_del_dl.Click += lambda s, a: _quick_action("remove_detail_lines")
    btn_hide.Click += lambda s, a: _quick_action("hide")
    btn_isolate.Click += lambda s, a: _quick_action("isolate")
    btn_unhide.Click += lambda s, a: _quick_action("unhide")
    btn_pin.Click += lambda s, a: _quick_action("pin")
    btn_unpin.Click += lambda s, a: _quick_action("unpin")
    btn_sync_revit.Click += _on_sync_revit
    btn_load_fams.Click += _on_load_fams
    btn_swap_type.Click += _on_swap_type
    btn_slab_apply.Click += _on_slab_update

    return scroll, {
        "set_live_rows": lambda rows: _render_vg_live_rows(live_rows_panel, rows, _on_pick_el),
        "lbl_status": lbl_vg_status,
    }


def _apply_autorun_snapshot_impl(snap, ar_ui, state, pal, update_gates_fn, render_gal_fn):
    if not snap: return
    job = snap.get("job") or {}
    jstate = str(job.get("state") or "idle").lower()
    state["autoRunState"] = jstate
    state["autoRunId"] = job.get("runId")
    pct = float(job.get("progressPct") or 0.0)
    ar_ui["prog"].Value = max(0.0, min(100.0, pct))
    ar_ui["prog_lbl"].Text = "{0}%  —  {1}".format(int(round(pct)), str(job.get("currentLabel") or jstate))
    if ar_ui.get("wiz_prog") is not None:
        try:
            ar_ui["wiz_prog"].Value = max(0.0, min(100.0, pct))
            ar_ui["wiz_prog_lbl"].Text = "{0}%".format(int(round(pct)))
        except Exception:
            pass
    is_active = jstate in ("running", "paused_selector")
    state["busy"] = is_active
    ar_ui["btn_stop"].IsEnabled = is_active
    ar_ui["btn_start"].IsEnabled = (not is_active) and bool(state.get("regRows") or state.get("intakePath") or state.get("intakeFiles"))
    update_gates_fn()
    render_gal_fn(snap)


def _save_register_to_backend(env, state, log_fn, apply_snap_fn):
    rid = state.get("autoRunId")
    rows = state.get("regRows") or []
    if not rid or not rows:
        return None
    order_seq = 0
    payload_items = []
    for r in rows:
        role = str(r.get("role") or "reference")
        sel = bool(r.get("selected")) and (role in BUILDABLE_ROLES)
        fo = order_seq if sel else -1
        if sel:
            order_seq += 1
        fn = r.get("suggestedFloorName") or ROLE_TO_LABEL.get(role, "").replace(" Plan", "")
        payload_items.append({
            "itemId": r["itemId"], "role": role, "floorOrder": fo, "floorName": fn if sel else "", "selected": sel,
        })
        r["floorOrder"] = fo
    snap = _backend_request(env, "PUT", "/api/autorun/runs/{0}/register".format(rid), {"items": payload_items})
    apply_snap_fn(snap)
    b_cnt = len([x for x in payload_items if x["selected"]])
    log_fn("Saved Drawing Register: {0} buildable floor sheet(s) assigned.".format(b_cnt))
    return snap


def build_panel_window(doc=None, floor_id=None, run_id=None, headless=False, initial_page="w_intake", return_handles=False):
    """Build the classic Windows/Revit 2024 legacy light WPF window."""
    if not HAS_WPF:
        raise RuntimeError("WPF assemblies unavailable outside Windows .NET WPF host.")
    env = config.load_env() if not headless else {}

    ext_handler = None; ext_event = None
    if (not headless) and HAS_REVIT:
        ext_handler = _PanelActionHandler()
        ext_event = ExternalEvent.Create(ext_handler)
        _ACTIVE_EVENT_REFS.append((ext_handler, ext_event))

    def _run_in_revit(fn):
        if ext_handler is not None and ext_event is not None:
            ext_handler.queue.put(fn); ext_event.Raise()
        elif doc is not None:
            fn(None)

    pal = {
        "green": _hex_brush(_HEX_GREEN), "blue": _hex_brush(_HEX_BLUE),
        "amber": _hex_brush(_HEX_AMBER), "red": _hex_brush(_HEX_RED),
        "muted": _hex_brush(_HEX_MUTED), "text": _hex_brush(_HEX_TEXT),
    }

    revit_ctx = _read_revit_project_context(doc)
    state = {
        "projectId": None, "projectName": revit_ctx.get("name") or "No project",
        "revitUnitsLabel": revit_ctx.get("unitLabel") or "ft",
        "revitUnitSystem": revit_ctx.get("unitSystem") or "imperial",
        "floorId": floor_id, "floorName": "Ground Floor",
        "planId": None, "planPath": None, "runId": run_id, "projects": [], "floors": [],
        "calibration": None, "extraction": None, "elements": [], "approved": False,
        "levelElevationFt": 0.0, "floorHeightFt": 10.0, "imageWPx": 0, "imageHPx": 0,
        "cancelRequested": False, "twoPtActive": False, "twoPtFirstPx": None, "detailRefs": [],
        "flaggedWallIds": set(), "zoom": 1.0, "busy": False, "busyStart": None, "builtDone": False,
        "activePage": "autorun", "intakePath": None, "intakeFiles": [], "autoRunState": "idle",
        "autoRunId": None, "regRows": [],
        "wiz": {"issues": [], "heatmap": None, "selectedIssue": None, "undo": []},
    }
    wiz_page_map = {}
    wiz_nav_map = {}
    wiz_handles_ref = {"refresh": None}

    win = Window()
    win.Title = "Beamforge — Revit 2024"
    win.Width = 1040
    win.Height = 760
    win.MinWidth = 860
    win.MinHeight = 600
    win.Background = _hex_brush(_HEX_BG_WIN)

    def _lbl(text, bold=False, fg=None, mr=6, size=11.5):
        t = TextBlock(); t.Text = text; t.FontSize = size
        t.Foreground = fg if fg is not None else pal["text"]
        if bold: t.FontWeight = FontWeights.SemiBold
        t.VerticalAlignment = VerticalAlignment.Center; t.Margin = Thickness(0, 0, mr, 0)
        return t

    def _btn(label, w=None, mr=6):
        b = Button(); b.Content = label; b.Margin = Thickness(0, 0, mr, 0)
        b.Padding = Thickness(8, 3, 8, 3); b.FontSize = 11.5
        if w: b.Width = w
        return b

    # Outer Layout: [Top Status Bar] / [Left Nav | Page Host] / [Bottom Log TextBox]
    outer = DockPanel()
    outer.Background = _hex_brush(_HEX_BG_WIN)

    # Top legacy status bar
    top_bar = Border()
    top_bar.Background = _hex_brush(_HEX_BG_BAR)
    top_bar.BorderBrush = _hex_brush(_HEX_BORDER); top_bar.BorderThickness = Thickness(0, 0, 0, 1)
    top_bar.Padding = Thickness(8, 5, 8, 5)
    DockPanel.SetDock(top_bar, Dock.Top)
    top_dp = DockPanel()
    top_r = StackPanel(); top_r.Orientation = Orientation.Horizontal; DockPanel.SetDock(top_r, Dock.Right)
    wiz_prog_lbl = _lbl("0%", fg=pal["muted"], size=10.5, mr=4)
    wiz_prog = ProgressBar(); wiz_prog.Width = 100; wiz_prog.Height = 14; wiz_prog.Minimum = 0; wiz_prog.Maximum = 100
    wiz_prog.Margin = Thickness(0, 0, 8, 0); wiz_prog.VerticalAlignment = VerticalAlignment.Center
    wiz_prog.ToolTip = "Progress of the current intake or build run."
    btn_undo = _btn("Undo")
    btn_undo.ToolTip = "Undo the last calibration, register, or step change (Ctrl+Z)"
    btn_undo.IsEnabled = False
    btn_save_draft = _btn("Save Draft")
    btn_save_draft.ToolTip = "Save the wizard draft to local data (Ctrl+S)"
    btn_start_backend = _btn("Start Backend")
    btn_start_backend.ToolTip = "Start the local Beamforge backend on 127.0.0.1:8765"
    btn_refresh = _btn("Refresh", mr=0)
    btn_refresh.ToolTip = "Refresh project, health, and licence status (F5)"
    for c in (wiz_prog_lbl, wiz_prog, btn_undo, btn_save_draft, btn_start_backend, btn_refresh):
        top_r.Children.Add(c)
    top_dp.Children.Add(top_r)
    top_l = StackPanel(); top_l.Orientation = Orientation.Horizontal
    health_lbl = _lbl("Backend: checking...", bold=True, mr=10)
    badge_border = Border(); badge_border.BorderBrush = _hex_brush(_HEX_BORDER); badge_border.BorderThickness = Thickness(1)
    badge_border.Background = _hex_brush("#FFFFFF"); badge_border.Padding = Thickness(5, 1, 5, 1); badge_border.Margin = Thickness(0, 0, 8, 0)
    badge_border.CornerRadius = CornerRadius(2); badge_border.VerticalAlignment = VerticalAlignment.Center
    lbl_standalone_badge = TextBlock(); lbl_standalone_badge.Text = "Offline: checking"; lbl_standalone_badge.FontSize = 10.5
    lbl_standalone_badge.FontWeight = FontWeights.SemiBold; lbl_standalone_badge.Foreground = _hex_brush(_HEX_MUTED)
    lbl_standalone_badge.ToolTip = "STANDALONE OFFLINE means external AI is blocked and only offline rules/local models run."
    badge_border.Child = lbl_standalone_badge
    lbl_serial_status = _lbl("Serial: checking...", fg=pal["muted"], size=10.5, mr=10)
    lbl_serial_status.ToolTip = "Serial status is read from the local .env only. No online licence check is made."
    lbl_top_proj = _lbl("Project: —", fg=pal["muted"], mr=8, size=10.5)
    lbl_top_proj.MaxWidth = 230; lbl_top_proj.TextTrimming = TextTrimming.CharacterEllipsis
    lbl_team_line = _lbl("AI: checking...", fg=pal["muted"], size=10.5)
    lbl_team_line.TextTrimming = TextTrimming.CharacterEllipsis; lbl_team_line.Margin = Thickness(0, 3, 0, 0)
    for c in (health_lbl, badge_border, lbl_serial_status, lbl_top_proj):
        top_l.Children.Add(c)
    top_dp.Children.Add(top_l)
    top_rows = StackPanel()
    top_rows.Children.Add(top_dp)
    top_rows.Children.Add(lbl_team_line)
    top_bar.Child = top_rows
    outer.Children.Add(top_bar)

    # Bottom read-only Log TextBox (classic Revit panel)
    log_gb = GroupBox(); log_gb.Header = "Log"; log_gb.Margin = Thickness(8, 4, 8, 8)
    DockPanel.SetDock(log_gb, Dock.Bottom)
    log_box = TextBox()
    log_box.Height = 96; log_box.IsReadOnly = True; log_box.TextWrapping = TextWrapping.Wrap
    log_box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; log_box.FontSize = 11.0
    log_gb.Content = log_box
    outer.Children.Add(log_gb)

    # Left simple legacy buttons
    nav_border = Border()
    nav_border.Background = _hex_brush(_HEX_BG_BAR)
    nav_border.BorderBrush = _hex_brush(_HEX_BORDER); nav_border.BorderThickness = Thickness(0, 0, 1, 0)
    nav_border.Padding = Thickness(8, 10, 8, 10); nav_border.Width = 116
    DockPanel.SetDock(nav_border, Dock.Left)
    nav_sp = StackPanel()
    brand_txt = TextBlock(); brand_txt.Text = "Beamforge"; brand_txt.FontWeight = FontWeights.Bold; brand_txt.FontSize = 13.0
    brand_txt.Margin = Thickness(2, 0, 0, 10); nav_sp.Children.Add(brand_txt)

    def _nav_btn(txt):
        b = Button(); b.Content = txt; b.Height = 28; b.Margin = Thickness(0, 0, 0, 6); b.FontSize = 11.5
        b.HorizontalContentAlignment = HorizontalAlignment.Left; b.Padding = Thickness(8, 0, 6, 0)
        return b

    def _wiz_nav_btn(txt, tip):
        b = Button(); b.Content = txt; b.Height = 34; b.Margin = Thickness(0, 0, 0, 5); b.FontSize = 12.0
        b.FontWeight = FontWeights.SemiBold; b.HorizontalContentAlignment = HorizontalAlignment.Left
        b.Padding = Thickness(8, 0, 6, 0); b.ToolTip = tip
        return b
    btn_nav_w_intake = _wiz_nav_btn("1  Intake", "Step 1: load PDF and auto-bind Revit project & units (Ctrl+1)")
    btn_nav_w_assign = _wiz_nav_btn("2  Assign", "Step 2: preview PDFs, assign roles & Revit view names (Ctrl+2)")
    btn_nav_w_grids = _wiz_nav_btn("3  Grids", "Step 3: study PDF context, Levels & Grids (Ctrl+3)")
    btn_nav_w_structure = _wiz_nav_btn("4  Structure", "Step 4: grid-anchored F1/C1/W1/W2/B1/S1 (Exact Z-Stack, Dual Path GLRS) (Ctrl+4)")
    btn_nav_w_qc = _wiz_nav_btn("5  QC", "Step 5: Structural Clash & Tolerance QC — colored 3D view, markers, auto-resolve & manual review (Ctrl+5)")
    for wk, wb in (("w_intake", btn_nav_w_intake), ("w_assign", btn_nav_w_assign),
                   ("w_grids", btn_nav_w_grids), ("w_structure", btn_nav_w_structure),
                   ("w_qc", btn_nav_w_qc)):
        wiz_nav_map[wk] = wb; nav_sp.Children.Add(wb)
    lbl_more_nav = TextBlock(); lbl_more_nav.Text = "Tools"; lbl_more_nav.FontSize = 10.0; lbl_more_nav.Foreground = _hex_brush(_HEX_MUTED)
    lbl_more_nav.Margin = Thickness(2, 6, 0, 4); nav_sp.Children.Add(lbl_more_nav)
    btn_nav_auto = _nav_btn("Auto Run")
    btn_nav_manual = _nav_btn("Manual")
    btn_nav_agents = _nav_btn("Agents")
    btn_nav_vg = _nav_btn("VG & Sync")
    btn_nav_csm = _nav_btn("CSM Library")
    btn_nav_settings = _nav_btn("Settings")
    btn_nav_exit = _nav_btn("Exit")
    # Sleek sidebar: show ONLY the 5 active steps + Settings + collapsed More + Exit
    for nb in (btn_nav_settings,):
        nav_sp.Children.Add(nb)
    nav_more = Expander(); nav_more.Header = "More"; nav_more.IsExpanded = False; nav_more.FontSize = 11.0; nav_more.Margin = Thickness(0, 2, 0, 6)
    nav_more_sp = StackPanel(); nav_more_sp.Margin = Thickness(2, 4, 0, 0)
    for _mb in (btn_nav_auto, btn_nav_manual, btn_nav_csm, btn_nav_agents, btn_nav_vg):
        nav_more_sp.Children.Add(_mb)
    nav_more.Content = nav_more_sp
    nav_sp.Children.Add(nav_more)
    nav_sp.Children.Add(btn_nav_exit)
    nav_border.Child = nav_sp
    outer.Children.Add(nav_border)

    # Pages container
    pages_host = Grid(); pages_host.Margin = Thickness(8, 8, 8, 4)
    outer.Children.Add(pages_host)

    # ============================================================
    # PAGE 1 — AUTO RUN (Simple 1-button default + collapsible Manual Register)
    # ============================================================
    pg_ar_scroll = ScrollViewer(); pg_ar_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    pg_ar = StackPanel(); pg_ar_scroll.Content = pg_ar

    ar_bar = StackPanel(); ar_bar.Orientation = Orientation.Horizontal; ar_bar.Margin = Thickness(0, 0, 0, 6)
    btn_ar_autodetect = _btn("Upload PDF & Build", w=140)
    btn_ar_autodetect.FontWeight = FontWeights.SemiBold
    btn_ar_autodetect.Height = 28
    btn_ar_stop = _btn("Stop", mr=8)
    btn_ar_stop.IsEnabled = False; btn_ar_stop.Height = 28
    chk_ar_full = CheckBox(); chk_ar_full.Content = "Auto-Run After Upload (1 confirm)"
    chk_ar_full.IsChecked = True; chk_ar_full.VerticalAlignment = VerticalAlignment.Center
    chk_ar_full.FontSize = 10.5; chk_ar_full.Margin = Thickness(2, 0, 0, 4)
    for b in (btn_ar_autodetect, btn_ar_stop, chk_ar_full):
        ar_bar.Children.Add(b)
    pg_ar.Children.Add(ar_bar)

    lbl_ar_source = _lbl("Click 'Upload PDF & Build' to auto-detect floors, scale, walls & build in Revit (1 confirm).", fg=pal["muted"], size=11.0)
    lbl_ar_source.Margin = Thickness(0, 0, 0, 8); pg_ar.Children.Add(lbl_ar_source)

    ar_prog_lbl = _lbl("0%  —  Idle", fg=pal["muted"], size=11.0)
    ar_prog_lbl.Margin = Thickness(0, 0, 0, 3); pg_ar.Children.Add(ar_prog_lbl)
    ar_prog = ProgressBar(); ar_prog.Height = 16; ar_prog.Minimum = 0; ar_prog.Maximum = 100; ar_prog.Margin = Thickness(0, 0, 0, 8)
    pg_ar.Children.Add(ar_prog)

    ar_gallery_slot = StackPanel(); ar_gallery_slot.Visibility = Visibility.Collapsed
    pg_ar.Children.Add(ar_gallery_slot)

    exp_ar_more = Expander(); exp_ar_more.Header = "More Options — Folder, Multi-File & Manual Sheet Register"
    exp_ar_more.IsExpanded = False; exp_ar_more.Margin = Thickness(0, 4, 0, 8); exp_ar_more.FontSize = 11.0
    ar_more_sp = StackPanel(); ar_more_sp.Margin = Thickness(0, 6, 0, 0)

    ar_more_bar = StackPanel(); ar_more_bar.Orientation = Orientation.Horizontal; ar_more_bar.Margin = Thickness(0, 0, 0, 6)
    btn_ar_folder = _btn("Select Folder")
    btn_ar_pdf = _btn("Upload PDF")
    btn_ar_files = _btn("Select Files")
    btn_ar_save = _btn("Save Register"); btn_ar_save.IsEnabled = False
    btn_ar_start = _btn("Start Auto Run"); btn_ar_start.FontWeight = FontWeights.SemiBold; btn_ar_start.IsEnabled = False
    for b in (btn_ar_folder, btn_ar_pdf, btn_ar_files, btn_ar_save, btn_ar_start):
        ar_more_bar.Children.Add(b)
    ar_more_sp.Children.Add(ar_more_bar)

    reg_gb = GroupBox(); reg_gb.Header = "Drawing Register — Assign Every File / Page Before Building"; reg_gb.Margin = Thickness(0, 0, 0, 4)
    reg_outer = StackPanel()
    hdr_b = Border(); hdr_b.Background = _hex_brush("#E6E6E6"); hdr_b.BorderBrush = _hex_brush("#C8C8C8"); hdr_b.BorderThickness = Thickness(0, 0, 0, 1); hdr_b.Padding = Thickness(6, 3, 6, 3)
    hg = Grid()
    for w in (72, 200, 155, 68, 58, 48, 150):
        cd = ColumnDefinition(); cd.Width = GridLength(w, GridUnitType.Pixel) if w != 150 else GridLength(1, GridUnitType.Star)
        hg.ColumnDefinitions.Add(cd)
    for ci, hl in enumerate(("Thumb", "File / Page", "Assign Type", "Order", "Elev ft", "Incl.", "AI Suggestion")):
        ht = TextBlock(); ht.Text = hl; ht.FontWeight = FontWeights.SemiBold; ht.FontSize = 11.0
        Grid.SetColumn(ht, ci); hg.Children.Add(ht)
    hdr_b.Child = hg; reg_outer.Children.Add(hdr_b)

    reg_scroll = ScrollViewer(); reg_scroll.MaxHeight = 260; reg_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    reg_rows_panel = StackPanel(); reg_rows_panel.Background = Brushes.White
    reg_scroll.Content = reg_rows_panel; reg_outer.Children.Add(reg_scroll)
    reg_gb.Content = reg_outer; ar_more_sp.Children.Add(reg_gb)

    exp_ar_more.Content = ar_more_sp
    pg_ar.Children.Add(exp_ar_more)
    pages_host.Children.Add(pg_ar_scroll)

    # ============================================================
    # PAGE 2 — MANUAL (Classic 4-step GroupBox workflow preserved)
    # ============================================================
    pg_mr_scroll = ScrollViewer(); pg_mr_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    pg_mr_scroll.Visibility = Visibility.Collapsed
    pg_mr = StackPanel(); pg_mr_scroll.Content = pg_mr

    gb1 = GroupBox(); gb1.Header = "Step 1 — Select Floor & Load Plan"; gb1.Margin = Thickness(0, 0, 0, 6)
    r1 = StackPanel(); r1.Orientation = Orientation.Horizontal; r1.Margin = Thickness(4)
    cmb_proj = ComboBox(); cmb_proj.Width = 155; cmb_proj.Margin = Thickness(0, 0, 8, 0)
    cmb_floor = ComboBox(); cmb_floor.Width = 145; cmb_floor.Margin = Thickness(0, 0, 8, 0)
    btn_new_proj = _btn("+ Project"); btn_new_floor = _btn("+ Floor")
    btn_upload = _btn("Upload & Analyze Plan"); btn_auto_run = _btn("Auto-Run")
    btn_reset_flow = _btn("Reset Floor", mr=0)
    for c in (_lbl("Project:"), cmb_proj, _lbl("Floor:"), cmb_floor, btn_new_proj, btn_new_floor, btn_upload, btn_auto_run, btn_reset_flow):
        r1.Children.Add(c)
    gb1.Content = r1; pg_mr.Children.Add(gb1)

    gb2 = GroupBox(); gb2.Header = "Step 2 — Align Origin & Extend Exterior Columns (Level 2+)"; gb2.Margin = Thickness(0, 0, 0, 6)
    r2 = StackPanel(); r2.Orientation = Orientation.Horizontal; r2.Margin = Thickness(4)
    btn_auto_align = _btn("Align to L1"); btn_ext_cols = _btn("Extend L1 Ext Cols")
    btn_open_cal = _btn("Edit Calibration (Settings)")
    cal_status = _lbl("Waiting for Step 1.", fg=pal["muted"], size=11.0)
    for c in (btn_auto_align, btn_ext_cols, btn_open_cal, cal_status): r2.Children.Add(c)
    gb2.Content = r2; pg_mr.Children.Add(gb2)

    s34 = Grid(); s34.Margin = Thickness(0, 0, 0, 6)
    s34.ColumnDefinitions.Add(ColumnDefinition()); s34.ColumnDefinitions.Add(ColumnDefinition())
    gb3 = GroupBox(); gb3.Header = "Step 3 — Approve Overlay"; gb3.Margin = Thickness(0, 0, 4, 0)
    r3 = StackPanel(); r3.Margin = Thickness(4)
    btn_approve = _btn("Approve Overlay"); btn_approve.IsEnabled = False; btn_approve.HorizontalAlignment = HorizontalAlignment.Left
    lbl_summary = _lbl("No plan loaded yet.", fg=pal["muted"], size=11.0); lbl_summary.Margin = Thickness(0, 4, 0, 0)
    r3.Children.Add(btn_approve); r3.Children.Add(lbl_summary); gb3.Content = r3
    Grid.SetColumn(gb3, 0); s34.Children.Add(gb3)

    gb4 = GroupBox(); gb4.Header = "Step 4 — Think & Build in Revit 2024"; gb4.Margin = Thickness(4, 0, 0, 0)
    r4 = StackPanel(); r4.Margin = Thickness(4)
    r4b = StackPanel(); r4b.Orientation = Orientation.Horizontal
    btn_build = _btn("Think & Build in Revit"); btn_build.IsEnabled = False
    btn_cancel = _btn("Cancel", mr=0); btn_cancel.IsEnabled = False
    r4b.Children.Add(btn_build); r4b.Children.Add(btn_cancel)
    lbl_build_hint = _lbl("Locked until Step 3 approved.", fg=pal["muted"], size=11.0); lbl_build_hint.Margin = Thickness(0, 4, 0, 0)
    r4.Children.Add(r4b); r4.Children.Add(lbl_build_hint); gb4.Content = r4
    Grid.SetColumn(gb4, 1); s34.Children.Add(gb4)
    pg_mr.Children.Add(s34)

    zr = StackPanel(); zr.Orientation = Orientation.Horizontal; zr.Margin = Thickness(0, 0, 0, 4)
    btn_zoom_out = _btn("-", w=28); lbl_zoom = _lbl("100%", mr=6); btn_zoom_in = _btn("+", w=28); btn_zoom_fit = _btn("Fit", w=42)
    for c in (btn_zoom_out, lbl_zoom, btn_zoom_in, btn_zoom_fit): zr.Children.Add(c)
    pg_mr.Children.Add(zr)

    overlay_canvas = Canvas(); overlay_canvas.Width = 840; overlay_canvas.Height = 270; overlay_canvas.Background = Brushes.WhiteSmoke; overlay_canvas.ClipToBounds = True
    cs = ScrollViewer(); cs.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto; cs.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; cs.Content = overlay_canvas
    cb_br = Border(); cb_br.BorderBrush = _hex_brush(_HEX_BORDER); cb_br.BorderThickness = Thickness(1); cb_br.Child = cs
    pg_mr.Children.Add(cb_br)

    lbl_prog_stage = _lbl("Idle — ready for Step 1.", fg=pal["muted"], size=11.0); lbl_prog_stage.Margin = Thickness(0, 6, 0, 2)
    prog = ProgressBar(); prog.Height = 14; prog.Minimum = 0; prog.Maximum = 100
    pg_mr.Children.Add(lbl_prog_stage); pg_mr.Children.Add(prog)
    pages_host.Children.Add(pg_mr_scroll)

    # ============================================================
    # PAGE 3 — CSM LIBRARY (Search, Import Folder, Dedupe, Missing Report)
    # ============================================================
    pg_csm = DockPanel(); pg_csm.Visibility = Visibility.Collapsed
    csm_top = StackPanel(); csm_top.Orientation = Orientation.Horizontal; csm_top.Margin = Thickness(0, 0, 0, 6)
    DockPanel.SetDock(csm_top, Dock.Top)
    txt_csm_q = TextBox(); txt_csm_q.Width = 220; txt_csm_q.Height = 24; txt_csm_q.Margin = Thickness(0, 0, 6, 0)
    btn_csm_search = _btn("Search")
    btn_csm_import = _btn("Import Folder")
    btn_csm_missing = _btn("Missing Report", mr=0)
    for c in (_lbl("Search:"), txt_csm_q, btn_csm_search, btn_csm_import, btn_csm_missing): csm_top.Children.Add(c)
    pg_csm.Children.Add(csm_top)

    lbl_csm_sum = _lbl("CSM Content Manager Library loads when backend is online.", fg=pal["muted"], size=11.0)
    DockPanel.SetDock(lbl_csm_sum, Dock.Top); lbl_csm_sum.Margin = Thickness(0, 0, 0, 6); pg_csm.Children.Add(lbl_csm_sum)

    csm_hdr = Border(); csm_hdr.Background = _hex_brush("#E6E6E6"); csm_hdr.BorderBrush = _hex_brush("#C8C8C8"); csm_hdr.BorderThickness = Thickness(1, 1, 1, 0); csm_hdr.Padding = Thickness(6, 3, 6, 3)
    DockPanel.SetDock(csm_hdr, Dock.Top)
    chg = Grid()
    for w in (250, 160, 160, 52, 120):
        cd = ColumnDefinition(); cd.Width = GridLength(w, GridUnitType.Pixel) if w != 120 else GridLength(1, GridUnitType.Star)
        chg.ColumnDefinitions.Add(cd)
    for ci, hl in enumerate(("Family Name", "Category", "Phase", "Types", "SHA-256")):
        ht = TextBlock(); ht.Text = hl; ht.FontWeight = FontWeights.SemiBold; ht.FontSize = 11.0
        Grid.SetColumn(ht, ci); chg.Children.Add(ht)
    csm_hdr.Child = chg; pg_csm.Children.Add(csm_hdr)

    csm_sc = ScrollViewer(); csm_sc.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    csm_rows_panel = StackPanel(); csm_rows_panel.Background = Brushes.White
    csm_sc.Content = csm_rows_panel
    csm_br = Border(); csm_br.BorderBrush = _hex_brush(_HEX_BORDER); csm_br.BorderThickness = Thickness(1); csm_br.Child = csm_sc
    pg_csm.Children.Add(csm_br)
    pages_host.Children.Add(pg_csm)

    # ============================================================
    # PAGE 3b — VG & SYNC (Module-scope IPy 2.7 closure-safe!)
    # ============================================================
    pg_vg_scroll, vg_handles = _build_vg_sync_page(env, state, lambda m: _log(m), headless)
    pages_host.Children.Add(pg_vg_scroll)

    # ============================================================
    # PAGE 3c — AGENTS (6-Agent Parallel Mode, module-scope IPy 2.7 safe!)
    # ============================================================
    pg_ag_scroll, ag_handles = _build_agents_page(env, state, lambda m: _log(m), headless)
    pages_host.Children.Add(pg_ag_scroll)

    # ============================================================
    # PAGE 4 — SETTINGS (Plain Parameters, Providers, Learning, Advanced collapsed)
    # ============================================================
    pg_st_scroll = ScrollViewer(); pg_st_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; pg_st_scroll.Visibility = Visibility.Collapsed
    pg_st = StackPanel(); pg_st_scroll.Content = pg_st

    gb_p = GroupBox(); gb_p.Header = "Parameters (Concrete Exterior · Gypsum Interior · Brick Off by Default)"; gb_p.Margin = Thickness(0, 0, 0, 8)
    ps = StackPanel(); ps.Margin = Thickness(6)
    pr1 = StackPanel(); pr1.Orientation = Orientation.Horizontal; pr1.Margin = Thickness(0, 0, 0, 6)
    txt_w1 = TextBox(); txt_w1.Text = "10"; txt_w1.Width = 44; txt_w1.Margin = Thickness(0, 0, 10, 0)
    txt_c1 = TextBox(); txt_c1.Text = "10"; txt_c1.Width = 44; txt_c1.Margin = Thickness(0, 0, 10, 0)
    txt_w2 = TextBox(); txt_w2.Text = "5"; txt_w2.Width = 44; txt_w2.Margin = Thickness(0, 0, 10, 0)
    txt_ht = TextBox(); txt_ht.Text = "10"; txt_ht.Width = 44; txt_ht.Margin = Thickness(0, 0, 10, 0)
    txt_sill = TextBox(); txt_sill.Text = "48"; txt_sill.Width = 44; txt_sill.Margin = Thickness(0, 0, 10, 0)
    for l, ctrl in (("W1 ext (in):", txt_w1), ("C1 col (in):", txt_c1), ("W2 int (in):", txt_w2), ("H (ft):", txt_ht), ("Sill (in):", txt_sill)):
        pr1.Children.Add(_lbl(l)); pr1.Children.Add(ctrl)
    ps.Children.Add(pr1)
    pr2 = StackPanel(); pr2.Orientation = Orientation.Horizontal; pr2.Margin = Thickness(0, 0, 0, 6)
    chk_plinth = CheckBox(); chk_plinth.Content = "Wall base to plinth"; chk_plinth.IsChecked = True; chk_plinth.Margin = Thickness(0, 0, 14, 0)
    chk_trim_cols = CheckBox(); chk_trim_cols.Content = "Trim top cols to beam top"; chk_trim_cols.IsChecked = True; chk_trim_cols.Margin = Thickness(0, 0, 14, 0)
    chk_roof_slab = CheckBox(); chk_roof_slab.Content = "Add roof slab"; chk_roof_slab.IsChecked = False; chk_roof_slab.Margin = Thickness(0, 0, 14, 0)
    chk_allow_brick = CheckBox(); chk_allow_brick.Content = "Allow brick (study only)"; chk_allow_brick.IsChecked = False
    for cf in (chk_plinth, chk_trim_cols, chk_roof_slab, chk_allow_brick): pr2.Children.Add(cf)
    ps.Children.Add(pr2)
    ir = StackPanel(); ir.Orientation = Orientation.Horizontal
    prompt_box = TextBox(); prompt_box.Width = 420; prompt_box.Margin = Thickness(0, 0, 6, 0)
    prompt_btn = _btn("Apply Instruction Patch", mr=0)
    ir.Children.Add(_lbl("Override:")); ir.Children.Add(prompt_box); ir.Children.Add(prompt_btn)
    ps.Children.Add(ir); gb_p.Content = ps; pg_st.Children.Add(gb_p)

    gb_pv = GroupBox(); gb_pv.Header = "Providers Health (Free · Online-Only)"; gb_pv.Margin = Thickness(0, 0, 0, 8)
    pvs = StackPanel(); pvs.Margin = Thickness(6)
    btn_probe = _btn("Probe Providers"); btn_probe.HorizontalAlignment = HorizontalAlignment.Left; btn_probe.Margin = Thickness(0, 0, 0, 6)
    lbl_pv_detail = _lbl("Click 'Probe Providers' to verify live provider status.", fg=pal["muted"], size=11.0)
    lbl_pv_detail.TextWrapping = TextWrapping.Wrap
    pvs.Children.Add(btn_probe); pvs.Children.Add(lbl_pv_detail); gb_pv.Content = pvs; pg_st.Children.Add(gb_pv)

    gb_lrn = GroupBox(); gb_lrn.Header = "Self-Learning & Study Folders"; gb_lrn.Margin = Thickness(0, 0, 0, 8)
    ls = StackPanel(); ls.Margin = Thickness(6)
    btn_learn_folder = _btn("Learn Folder"); btn_learn_folder.HorizontalAlignment = HorizontalAlignment.Left; btn_learn_folder.Margin = Thickness(0, 0, 0, 4)
    lbl_scoreboard = _lbl("Scoreboard loads when backend is online.", fg=pal["muted"], size=11.0)
    lbl_scoreboard.TextWrapping = TextWrapping.Wrap
    ls.Children.Add(btn_learn_folder); ls.Children.Add(lbl_scoreboard); gb_lrn.Content = ls; pg_st.Children.Add(gb_lrn)

    exp_adv = Expander(); exp_adv.Header = "Advanced (Calibration, Demo Fixture, Check Layer)"; exp_adv.IsExpanded = False
    adv_sp = StackPanel(); adv_sp.Margin = Thickness(6)
    acr = StackPanel(); acr.Orientation = Orientation.Horizontal; acr.Margin = Thickness(0, 0, 0, 6)
    txt_ox = TextBox(); txt_ox.Width = 56; txt_ox.Margin = Thickness(0, 0, 6, 0)
    txt_oy = TextBox(); txt_oy.Width = 56; txt_oy.Margin = Thickness(0, 0, 6, 0)
    txt_ppf = TextBox(); txt_ppf.Width = 56; txt_ppf.Margin = Thickness(0, 0, 8, 0)
    btn_save_cal = _btn("Save Origin"); btn_two_pt = _btn("2-Pt Scale", mr=0)
    for c in (_lbl("Origin X:"), txt_ox, _lbl("Y:"), txt_oy, _lbl("px/ft:"), txt_ppf, btn_save_cal, btn_two_pt): acr.Children.Add(c)
    amr = StackPanel(); amr.Orientation = Orientation.Horizontal
    btn_load_fix = _btn("Load Demo", mr=12)
    chk_refs = CheckBox(); chk_refs.Content = "Check Layer (BF__REF)"; chk_refs.IsChecked = True; chk_refs.VerticalAlignment = VerticalAlignment.Center; chk_refs.Margin = Thickness(0, 0, 10, 0)
    btn_del_refs = _btn("Delete Check Layer", mr=0)
    for c in (btn_load_fix, chk_refs, btn_del_refs): amr.Children.Add(c)
    adv_sp.Children.Add(acr); adv_sp.Children.Add(amr); exp_adv.Content = adv_sp
    pg_st.Children.Add(exp_adv)
    pages_host.Children.Add(pg_st_scroll)

    win.Content = outer

    def _log(msg):
        log_box.AppendText(msg + "\n")
        log_box.ScrollToEnd()

    def _switch_page(pk):
        if state.get("busy") and pk != state.get("activePage"): return
        state["activePage"] = pk
        pg_ar_scroll.Visibility = Visibility.Visible if pk == "autorun" else Visibility.Collapsed
        pg_mr_scroll.Visibility = Visibility.Visible if pk == "manual" else Visibility.Collapsed
        pg_ag_scroll.Visibility = Visibility.Visible if pk == "agents" else Visibility.Collapsed
        pg_vg_scroll.Visibility = Visibility.Visible if pk == "vg" else Visibility.Collapsed
        pg_csm.Visibility = Visibility.Visible if pk == "csm" else Visibility.Collapsed
        pg_st_scroll.Visibility = Visibility.Visible if pk == "settings" else Visibility.Collapsed
        for k, b in (("autorun", btn_nav_auto), ("manual", btn_nav_manual), ("agents", btn_nav_agents), ("vg", btn_nav_vg), ("csm", btn_nav_csm), ("settings", btn_nav_settings)):
            b.FontWeight = FontWeights.Bold if k == pk else FontWeights.Normal
        for wk, wv in wiz_page_map.items():
            wv.Visibility = Visibility.Visible if wk == pk else Visibility.Collapsed
        for wk, wb in wiz_nav_map.items():
            wb.FontWeight = FontWeights.Bold if wk == pk else FontWeights.Normal
        if pk == "csm" and not headless:
            _refresh_csm("")
        if pk == "agents" and not headless and state.get("floorId"):
            try:
                sa_latest = _backend_request(env, "GET", "/api/floors/{0}/agents/latest".format(state["floorId"]), timeout_sec=5)
                if sa_latest:
                    ag_handles["apply_snapshot"](sa_latest)
            except Exception:
                pass

    def _update_gates():
        busy = bool(state.get("busy"))
        calibrated = state["calibration"] is not None
        has_ext = bool(state["elements"])
        approved = bool(state["approved"])
        built_done = bool(state["builtDone"])
        is_upper = float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or ""))

        btn_nav_auto.IsEnabled = not busy; btn_nav_manual.IsEnabled = not busy; btn_nav_agents.IsEnabled = not busy; btn_nav_vg.IsEnabled = not busy
        btn_nav_csm.IsEnabled = not busy; btn_nav_settings.IsEnabled = not busy
        btn_ar_folder.IsEnabled = not busy; btn_ar_pdf.IsEnabled = not busy; btn_ar_autodetect.IsEnabled = not busy; btn_ar_files.IsEnabled = not busy
        btn_ar_save.IsEnabled = (not busy) and bool(state.get("autoRunId")) and bool(state.get("regRows"))
        btn_ar_stop.IsEnabled = busy

        lock_prev = busy or approved
        cmb_proj.IsEnabled = not busy; cmb_floor.IsEnabled = not busy
        btn_new_proj.IsEnabled = not busy; btn_new_floor.IsEnabled = not busy
        btn_refresh.IsEnabled = not busy; btn_start_backend.IsEnabled = not busy; btn_reset_flow.IsEnabled = not busy
        btn_upload.IsEnabled = not lock_prev; btn_load_fix.IsEnabled = not lock_prev
        txt_ox.IsEnabled = (not lock_prev) and has_ext; txt_oy.IsEnabled = (not lock_prev) and has_ext; txt_ppf.IsEnabled = (not lock_prev) and has_ext
        btn_save_cal.IsEnabled = (not lock_prev) and has_ext; btn_two_pt.IsEnabled = (not lock_prev) and has_ext
        btn_auto_align.IsEnabled = (not lock_prev) and has_ext and is_upper
        btn_ext_cols.IsEnabled = (not lock_prev) and has_ext and is_upper
        btn_approve.IsEnabled = (not busy) and calibrated and has_ext and (not approved)
        btn_build.IsEnabled = (not busy) and calibrated and has_ext and approved and (not built_done)
        btn_cancel.IsEnabled = busy

        if has_ext:
            lbl_summary.Text = "{0} walls, {1} cols, {2} openings".format(
                len([e for e in state["elements"] if e.get("category") == "wall"]),
                len([e for e in state["elements"] if e.get("category") == "column"]),
                len([e for e in state["elements"] if e.get("category") in ("door", "window")]))
        else: lbl_summary.Text = "No plan loaded yet."
        lbl_build_hint.Text = "Ready — click Think & Build." if (approved and not built_done) else ("Built." if built_done else "Locked until Step 3 approved.")
        cal_status.Text = "Origin locked: ({0:g}, {1:g}) @ {2:g} px/ft".format(
            state["calibration"]["originXPx"], state["calibration"]["originYPx"], state["calibration"]["pixelsPerFoot"]) if calibrated else ("Align or set origin in Settings -> Advanced." if has_ext else "Waiting for Step 1.")

    def _refresh_csm(q_text):
        if headless: return
        try:
            sm = _backend_request(env, "GET", "/api/csm/summary", timeout_sec=5)
            lbl_csm_sum.Text = "{0} families catalogued  |  Phase 1: {1}  |  Phase 2: {2}  |  Mapping rules: {3}".format(
                sm.get("totalFamilies", 0), sm.get("phase1Count", 0), sm.get("phase2Count", 0), sm.get("mappingRuleCount", 0))
            url = "/api/csm/search?q=" + _url_quote(str(q_text or ""), safe="")
            res = _backend_request(env, "GET", url, timeout_sec=5)
            _render_csm_rows(csm_rows_panel, res.get("families") or [])
        except Exception as ex:
            lbl_csm_sum.Text = "CSM Library unavailable: " + str(ex)

    def _on_csm_import(s, a):
        try:
            clr.AddReference("System.Windows.Forms")
            from System.Windows.Forms import FolderBrowserDialog, DialogResult as WinFormsDR
            fd = FolderBrowserDialog(); fd.Description = "Select folder of Revit .rfa families to index into CSM Library (SHA-256 deduped)"
            if fd.ShowDialog() == WinFormsDR.OK and fd.SelectedPath:
                res = _backend_request(env, "POST", "/api/csm/import-folder", {"folderPath": str(fd.SelectedPath)}, timeout_sec=60)
                _log("CSM IMPORT: scanned={0} added={1} deduped={2} total={3}".format(
                    res.get("scannedFiles", 0), res.get("addedCount", 0), res.get("deduplicatedCount", 0), res.get("totalLibraryCount", 0)))
                _refresh_csm(txt_csm_q.Text)
        except Exception as ex: _log("CSM import failed: " + str(ex))

    def _on_csm_missing(s, a):
        try:
            res = _backend_request(env, "GET", "/api/csm/missing-report?required=Door,Window,Column,Beam,Footing,Kitchen,Bath,Room%20Tag", timeout_sec=5)
            MessageBox.Show("Found ({0}): {1}\n\nMissing ({2}): {3}".format(
                len(res.get("found") or []), ", ".join(res.get("found") or []),
                len(res.get("missing") or []), ", ".join(res.get("missing") or []) or "None"),
                "CSM Missing Family Report", MessageBoxButton.OK, MessageBoxImage.Information)
        except Exception as ex: _log("CSM missing report failed: " + str(ex))

    btn_csm_search.Click += lambda s, a: _refresh_csm(txt_csm_q.Text)
    btn_csm_import.Click += _on_csm_import
    btn_csm_missing.Click += _on_csm_missing

    # Auto-Run register + 2s heartbeat + shared ExternalEvent dispatch
    _ar_ui = {"prog": ar_prog, "prog_lbl": ar_prog_lbl, "btn_start": btn_ar_start, "btn_stop": btn_ar_stop, "slot": ar_gallery_slot, "timer": None, "wiz_prog": wiz_prog, "wiz_prog_lbl": wiz_prog_lbl}
    _ar_dctx = {
        "env": env, "state": state, "ar_ui": _ar_ui, "log": _log, "doc": doc, "run_in_revit": _run_in_revit, "dispatcher": win.Dispatcher,
        "runId": None, "queue": [], "cancelled": False, "pausedPayload": None,
        "get_opts": lambda: {"floorHeightFt": float(txt_ht.Text or state.get("floorHeightFt") or 10.0), "allowBrick": bool(chk_allow_brick.IsChecked),
                             "wallBaseToPlinth": bool(chk_plinth.IsChecked), "trimTopFloorColumnsToBeamTop": bool(chk_trim_cols.IsChecked), "addRoofSlab": bool(chk_roof_slab.IsChecked)},
    }

    def _refresh_reg_ui():
        def _on_mv(idx, delta):
            rows = state.get("regRows") or []
            ni = idx + delta
            if 0 <= ni < len(rows):
                rows[idx], rows[ni] = rows[ni], rows[idx]
                _refresh_reg_ui()
        def _on_chg():
            b_cnt = len([r for r in (state.get("regRows") or []) if r.get("selected") and r.get("role") in BUILDABLE_ROLES])
            lbl_ar_source.Text = "{0} sheet(s) loaded  |  {1} assigned as buildable floor plan(s).".format(len(state.get("regRows") or []), b_cnt)
            btn_ar_start.IsEnabled = b_cnt > 0 and not state.get("busy")
        _render_register_rows_panel(reg_rows_panel, state.get("regRows") or [], _on_chg, _on_mv)
        _on_chg()
        try:
            if wiz_handles_ref.get("refresh"):
                wiz_handles_ref["refresh"]()
        except Exception:
            pass

    def _do_ar_resume(rid, retry_only):
        if not rid: return
        try:
            res = _backend_request(env, "POST", "/api/autorun/runs/{0}/resume".format(rid), {"retryFailedOnly": bool(retry_only)})
            _apply_ar_snap(res); _start_ar_poll()
            if not headless:
                rem = [i for i in (res.get("items") or []) if i.get("role") in BUILDABLE_ROLES and i.get("itemState") not in ("done", "skipped")]
                rem.sort(key=lambda x: int(x.get("floorOrder") or 0))
                _ar_dctx["runId"] = rid; _ar_dctx["cancelled"] = False; _ar_dctx["pausedPayload"] = None; _ar_dctx["queue"] = rem; state["cancelRequested"] = False
                if rem: _ar_dispatch_step(_ar_dctx)
        except Exception as ex_r: _log("Resume failed: " + str(ex_r))

    def _apply_ar_snap(snap):
        _apply_autorun_snapshot_impl(snap, _ar_ui, state, pal, _update_gates,
            lambda rs: _render_step_gallery_panel(ar_gallery_slot, rs, pal, _do_ar_resume, lambda: _ar_resolve_selector_impl(_ar_dctx)))
    _ar_dctx["apply_snap"] = _apply_ar_snap

    def _stop_ar_poll():
        try:
            if _ar_ui["timer"] is not None: _ar_ui["timer"].Stop(); _ar_ui["timer"] = None
        except Exception: pass

    def _start_ar_poll():
        if headless: return
        _stop_ar_poll()
        try:
            from System import TimeSpan
            from System.Windows.Threading import DispatcherTimer
            tm = DispatcherTimer(); tm.Interval = TimeSpan.FromMilliseconds(2000)
            def _on_tick(s, a):
                rid = state.get("autoRunId")
                if not rid: _stop_ar_poll(); return
                try:
                    # 2s heartbeat ping during active run prevents stale watchdog false fails!
                    if state.get("autoRunState") in ("running", "paused_selector"):
                        snap = _backend_request(env, "POST", "/api/autorun/runs/{0}/heartbeat".format(rid), {}, timeout_sec=5)
                    else:
                        snap = _backend_request(env, "GET", "/api/autorun/runs/{0}".format(rid), timeout_sec=5)
                    _apply_ar_snap(snap)
                    if str((snap.get("job") or {}).get("state") or "") in ("completed", "failed", "canceled"): _stop_ar_poll()
                except Exception as ex_p: _log("Auto-Run heartbeat/poll warning: " + str(ex_p))
            tm.Tick += _on_tick; _ar_ui["timer"] = tm; tm.Start()
        except Exception: pass

    def _do_intake(payload, append=False):
        if state.get("projectId"): payload["projectId"] = state["projectId"]
        try:
            res = _backend_request(env, "POST", "/api/autorun/intake", payload, timeout_sec=120)
            reg = res.get("register") or {}; snap = res.get("run") or {}
            new_items = list(reg.get("items") or [])
            if append and state.get("regRows"):
                existing = list(state.get("regRows") or [])
                state["regRows"] = existing + new_items
                if not state.get("autoRunId"):
                    state["autoRunId"] = (snap.get("job") or {}).get("runId")
            else:
                state["autoRunId"] = (snap.get("job") or {}).get("runId")
                state["regRows"] = new_items
                _apply_ar_snap(snap)
                exp_ar_more.IsExpanded = True
            # Title-Block-First verification & elevation derivation from Elevation sheets / live Revit Levels
            try:
                from beamforge import pdf_input_study
                rvt_levels = _read_revit_levels(doc)
                rvt_grids = _read_revit_grids(doc)
                study_rep = pdf_input_study.study_and_normalize_register_rows(
                    state["regRows"], unit_label=state.get("revitUnitsLabel") or "ft",
                    revit_levels=rvt_levels, revit_grids=rvt_grids)
                state["pdfStudyReport"] = study_rep
                if study_rep.get("correctedCount"):
                    _log("Title-Block Study: corrected {0} mislabeled sheet(s).".format(study_rep["correctedCount"]))
            except Exception as ex_st:
                _log("PDF Input Study note: " + str(ex_st))
            _refresh_reg_ui(); _update_gates()
            _log("Intake indexed {0} sheet(s) (total active: {1}).".format(len(new_items), len(state["regRows"])))
        except Exception as ex: _log("Intake failed: " + str(ex))

    def _on_ar_folder(s, a):
        try:
            clr.AddReference("System.Windows.Forms")
            from System.Windows.Forms import FolderBrowserDialog, DialogResult as WinFormsDR
            fd = FolderBrowserDialog(); fd.Description = "Select building drawings folder"
            if fd.ShowDialog() == WinFormsDR.OK and fd.SelectedPath:
                state["intakePath"] = str(fd.SelectedPath); _do_intake({"folderPath": state["intakePath"]})
        except Exception as ex: _log("Select Folder failed: " + str(ex))

    def _on_ar_pdf(s, a):
        dlg = OpenFileDialog()
        dlg.Multiselect = True
        dlg.Filter = "Drawings (PDF, DWG, DXF)|*.pdf;*.dwg;*.dxf|PDF Drawings|*.pdf|CAD Drawings|*.dwg;*.dxf"
        if dlg.ShowDialog():
            paths = [str(f) for f in dlg.FileNames]
            if paths:
                state["intakePath"] = paths[0]
                _do_intake({"filePaths": paths}, append=False)

    def _on_ar_pdf_append(s, a):
        dlg = OpenFileDialog()
        dlg.Multiselect = True
        dlg.Filter = "Drawings (PDF, DWG, DXF)|*.pdf;*.dwg;*.dxf|PDF Drawings|*.pdf|CAD Drawings|*.dwg;*.dxf"
        if dlg.ShowDialog():
            paths = [str(f) for f in dlg.FileNames]
            if paths:
                _do_intake({"filePaths": paths}, append=True)

    def _on_ar_files(s, a):
        dlg = OpenFileDialog(); dlg.Multiselect = True; dlg.Filter = "Drawings|*.pdf;*.png;*.jpg;*.jpeg;*.webp;*.dxf;*.dwg|All Files|*.*"
        if dlg.ShowDialog():
            state["intakeFiles"] = [str(f) for f in dlg.FileNames]; _do_intake({"filePaths": state["intakeFiles"]})

    def _on_ar_start(s, a):
        if not state.get("autoRunId") or not state.get("regRows"):
            _log("Load drawings first."); return
        try:
            snap = _save_register_to_backend(env, state, _log, _apply_ar_snap)
            plans = [i for i in (snap.get("items") or []) if i.get("role") in BUILDABLE_ROLES and i.get("itemState") != "skipped"]
            if not plans:
                MessageBox.Show("Assign at least one sheet as Ground / First / Second Floor Plan in the Drawing Register dropdowns first.",
                                "No Buildable Sheets Assigned", MessageBoxButton.OK, MessageBoxImage.Warning)
                return
            lines = ["Auto-Run — Approve Plan Preview ({0} floor sheet(s)):".format(len(plans))]
            for p in sorted(plans, key=lambda x: int(x.get("floorOrder") or 0)):
                lines.append("  [{0}] {1} ({2}) — {3}".format(p.get("floorOrder"), p.get("floorName"), p.get("role"), p.get("fileName")))
            lines.append("\nDefaults: W1={0}\" concrete-smooth, W2={1}\" gypsum, brick={2}.".format(
                txt_w1.Text, txt_w2.Text, "ON" if chk_allow_brick.IsChecked else "OFF"))
            if MessageBox.Show("\n".join(lines), "Auto-Run — Approve Plan Preview", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes:
                return
            rid = state["autoRunId"]
            started = _backend_request(env, "POST", "/api/autorun/runs/{0}/approve".format(rid), {})
            _apply_ar_snap(started); _start_ar_poll()
            if not headless:
                plans.sort(key=lambda x: int(x.get("floorOrder") or 0))
                _ar_dctx["runId"] = rid; _ar_dctx["cancelled"] = False; _ar_dctx["pausedPayload"] = None
                _ar_dctx["queue"] = plans; state["cancelRequested"] = False
                _ar_dispatch_step(_ar_dctx)
        except Exception as ex: _log("Start Auto Run failed: " + str(ex))

    def _on_ar_stop(s, a):
        _ar_dctx["cancelled"] = True; state["cancelRequested"] = True; _stop_ar_poll()
        rid = state.get("autoRunId")
        if rid and not headless:
            try: _apply_ar_snap(_backend_request(env, "POST", "/api/autorun/runs/{0}/cancel".format(rid), {})); _log("Canceled: " + str(rid))
            except Exception as ex: _log("Cancel warning: " + str(ex))

    def _on_ar_autodetect(s, a):
        dlg = OpenFileDialog(); dlg.Filter = "PDF Drawings|*.pdf|All Files|*.*"
        if not dlg.ShowDialog():
            return
        pdf_path = str(dlg.FileName)
        state["intakePath"] = pdf_path
        lbl_ar_source.Text = "Auto-detecting pages, OCR, grid scale, walls & 6-agent plans from {0}...".format(os.path.basename(pdf_path))
        _log("Auto-Detect PDF started: " + pdf_path)
        def _bg():
            try:
                payload = {"pdfPath": pdf_path}
                if state.get("projectId"): payload["projectId"] = state["projectId"]
                res = _backend_request(env, "POST", "/api/autorun/pdf-auto-detect", payload, timeout_sec=240)
                def _done():
                    # Domain routing results are not normal auto-detect runs: show their QA note and status.
                    if res.get("paused"):
                        lbl_ar_source.Text = "Auto-Detect paused: {0}".format(res.get("domain") or "unknown_unsupported")
                        _log("Auto-Detect paused for domain review.")
                        _log("Domain: " + str(res.get("domain") or "unknown_unsupported"))
                        if res.get("message"): _log("Message: " + str(res.get("message")))
                        if res.get("qaReport"): _log("QA: " + str(res.get("qaReport")))
                        if res.get("revisionCloudNote"): _log("Revision cloud note: " + str(res.get("revisionCloudNote")))
                        _update_gates()
                        return
                    if res.get("domain") == "civil_site" or res.get("pipelineAction") == "phase2_site_environment_only":
                        phase = res.get("phaseStatus") or "deferred-phase-2"
                        lbl_ar_source.Text = "Auto-Detect: civil site ({0})".format(phase)
                        _log("Domain: civil_site")
                        if res.get("qaReport"): _log("QA: " + str(res.get("qaReport")))
                        if res.get("revisionCloudNote"): _log("Revision cloud note: " + str(res.get("revisionCloudNote")))
                        env_count = res.get("environmentPlannedCount")
                        if env_count is not None:
                            _log("Environment planned={0} verified={1} new={2}".format(
                                env_count, res.get("environmentVerifiedCount") or 0, res.get("environmentNewCount") or 0))
                        _update_gates()
                        return
                    reg = res.get("register") or {}; snap = res.get("run") or {}
                    state["projectId"] = res.get("projectId") or state.get("projectId")
                    state["autoRunId"] = (snap.get("job") or {}).get("runId")
                    state["regRows"] = list(reg.get("items") or [])
                    _apply_ar_snap(snap); _refresh_reg_ui()
                    flrs = res.get("floors") or []
                    for f in flrs:
                        _log("Auto-detected {0} (p{1}, {2}): calibrated={3} ppf={4} walls={5} cols={6} ops={7}".format(
                            f.get("floorName"), f.get("pageNumber"), f.get("role"),
                            f.get("calibrated"), f.get("pixelsPerFoot"), f.get("walls"), f.get("columns"), f.get("openings")))
                    if flrs:
                        first_f = flrs[0]
                        state["floorId"] = first_f.get("floorId")
                        if first_f.get("sixAgentRun"):
                            ag_handles["apply_snapshot"](first_f["sixAgentRun"])
                        _switch_page("agents")
                    _update_gates()

                    # If 'Auto-Run After Upload' is checked, offer ONE single confirmation to approve & build ALL 0-error calibrated floors
                    if bool(chk_ar_full.IsChecked) and flrs and not headless:
                        ready_flrs = [f for f in flrs if f.get("calibrated") and f.get("sixAgentRun") and int((f.get("sixAgentRun") or {}).get("validatorErrorCount") or 0) == 0]
                        blocked_flrs = [f for f in flrs if f not in ready_flrs]
                        lines = []
                        for f in ready_flrs:
                            lines.append("- {0} (p{1}): {2}W / {3}C / {4}O @ {5:.2f} px/ft — 0 errors".format(
                                f.get("floorName"), f.get("pageNumber"), f.get("walls"), f.get("columns"), f.get("openings"), float(f.get("pixelsPerFoot") or 0)))
                        for f in blocked_flrs:
                            lines.append("- SKIPPED {0} (p{1}): calibrated={2}, errs={3}".format(
                                f.get("floorName"), f.get("pageNumber"), f.get("calibrated"), int((f.get("sixAgentRun") or {}).get("validatorErrorCount") or 0)))
                        if ready_flrs:
                            msg = "PDF Auto-Detect complete!\n\nReady to approve & build serially in Revit:\n" + "\n".join(lines) + "\n\nProceed with one-approve build?"
                            if MessageBox.Show(msg, "Confirm Full Auto-Run Build", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes:
                                def _bg_build():
                                    try:
                                        bres = _backend_request(env, "POST", "/api/autorun/build-detected-floors", {
                                            "confirmed": True,
                                            "floorIds": [f["floorId"] for f in ready_flrs],
                                        }, timeout_sec=300)
                                        def _bdone():
                                            _log("FULL AUTO-RUN DONE: ok={0} floors={1} verified={2} new={3} disconnected={4} stop={5}".format(
                                                bres.get("ok"), bres.get("floorsAttempted"), bres.get("totalVerifiedPlacedCount"),
                                                bres.get("totalNewElements"), bres.get("totalDisconnectedCount"), bres.get("stopReason") or "none"))
                                            bflrs = bres.get("floors") or []
                                            if bflrs and bflrs[-1].get("run"):
                                                ag_handles["apply_snapshot"](bflrs[-1]["run"])
                                            lbl_ar_source.Text = "Full Auto-Run {0}: verified={1}, new={2}, disconnected={3}".format(
                                                "COMPLETE" if bres.get("ok") else "STOPPED",
                                                bres.get("totalVerifiedPlacedCount"), bres.get("totalNewElements"), bres.get("totalDisconnectedCount"))
                                        if getattr(win, "Dispatcher", None) is not None:
                                            from System import Action as _A
                                            win.Dispatcher.BeginInvoke(_A(_bdone))
                                        else: _bdone()
                                    except Exception as ex_b:
                                        def _berr(): _log("FULL AUTO-RUN BUILD ERROR: " + str(ex_b))
                                        if getattr(win, "Dispatcher", None) is not None:
                                            from System import Action as _A
                                            win.Dispatcher.BeginInvoke(_A(_berr))
                                        else: _berr()
                                import threading as _th2
                                t2 = _th2.Thread(target=_bg_build)
                                t2.daemon = True
                                t2.start()
                if not headless and getattr(win, "Dispatcher", None) is not None:
                    from System import Action
                    win.Dispatcher.BeginInvoke(Action(_done))
                else:
                    _done()
            except Exception as ex:
                def _err():
                    lbl_ar_source.Text = "Auto-Detect PDF failed: " + str(ex)
                    _log("Auto-Detect PDF error: " + str(ex))
                if not headless and getattr(win, "Dispatcher", None) is not None:
                    from System import Action
                    win.Dispatcher.BeginInvoke(Action(_err))
                else:
                    _err()
        import threading as _th
        t = _th.Thread(target=_bg)
        t.daemon = True
        t.start()

    btn_ar_folder.Click += _on_ar_folder; btn_ar_pdf.Click += _on_ar_pdf; btn_ar_autodetect.Click += _on_ar_autodetect; btn_ar_files.Click += _on_ar_files
    btn_ar_save.Click += lambda s, a: _save_register_to_backend(env, state, _log, _apply_ar_snap)
    btn_ar_start.Click += _on_ar_start; btn_ar_stop.Click += _on_ar_stop

    # Navigation & Exit
    btn_nav_auto.Click += lambda s, a: _switch_page("autorun")
    btn_nav_manual.Click += lambda s, a: _switch_page("manual")
    btn_nav_agents.Click += lambda s, a: _switch_page("agents")
    btn_nav_vg.Click += lambda s, a: _switch_page("vg")
    btn_nav_csm.Click += lambda s, a: _switch_page("csm")
    btn_nav_settings.Click += lambda s, a: _switch_page("settings")
    btn_open_cal.Click += lambda s, a: (_switch_page("settings"), setattr(exp_adv, "IsExpanded", True))
    btn_nav_exit.Click += lambda s, a: win.Close() if (not state.get("busy") or MessageBox.Show("Run active. Cancel & close?", "Confirm Exit", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) else None

    # Backend health, team status, scoreboard, probe
    def _refresh_team():
        if headless: return
        try:
            info = _backend_request(env, "GET", "/api/ai/providers", timeout_sec=4)
            parts = []; det = []
            for p in (info.get("providers") or []):
                hs = str(p.get("healthStatus") or ("READY" if p.get("configured") else "OFFLINE")).upper()
                nm = p.get("name") or "?"
                parts.append("{0}:{1}".format(nm[:4], hs))
                det.append("{0} — {1} ({2}, {3}ms)".format(nm, hs, p.get("model") or "—", p.get("lastLatencyMs") or 0))
            lbl_team_line.Text = "AI: " + "  ".join(parts)
            lbl_pv_detail.Text = "\n".join(det) if det else "No providers configured."
        except Exception:
            lbl_team_line.Text = "AI: offline"

    def _on_probe(s, a):
        if headless: return
        try:
            res = _backend_request(env, "POST", "/api/ai/providers/probe", {}, timeout_sec=45)
            lines = ["{0}: {1} ({2}, {3}ms) {4}".format(
                r.get("name"), r.get("status"), r.get("resolvedModel") or r.get("model") or "",
                r.get("latencyMs") or 0, (r.get("message") or r.get("error") or "")[:60])
                for r in (res.get("results") or res.get("providers") or [])]
            lbl_pv_detail.Text = "\n".join(lines)
            _refresh_team()
        except Exception as ex: _log("Probe failed: " + str(ex))

    def _apply_status_badges(hres):
        try:
            standalone = bool(hres.get("standalone"))
            if standalone:
                lbl_standalone_badge.Text = "STANDALONE OFFLINE"
                lbl_standalone_badge.Foreground = _hex_brush(_HEX_GREEN)
            else:
                lbl_standalone_badge.Text = "Online AI allowed"
                lbl_standalone_badge.Foreground = _hex_brush(_HEX_MUTED)
            lic = hres.get("licence") if isinstance(hres.get("licence"), dict) else hres
            ss = str(lic.get("serialStatus") or "not-set")
            if ss == "configured":
                lbl_serial_status.Text = "Serial: " + str(lic.get("serialMasked") or "configured")
                lbl_serial_status.Foreground = _hex_brush(_HEX_GREEN)
            else:
                lbl_serial_status.Text = "Serial: not set"
                lbl_serial_status.Foreground = _hex_brush(_HEX_MUTED)
        except Exception as ex_b:
            _log("Status badge apply error: " + str(ex_b))

    def _check_health_and_load():
        if headless: return
        # Always refresh active Revit project name & input units directly from the Revit environment
        rctx = _read_revit_project_context(doc)
        r_name = rctx.get("name") or ""
        r_unit = rctx.get("unitLabel") or "ft"
        r_sys = rctx.get("unitSystem") or "imperial"
        state["revitUnitsLabel"] = r_unit
        state["revitUnitSystem"] = r_sys
        if r_name:
            state["projectName"] = r_name
        try:
            projs = _backend_request(env, "GET", "/api/projects", timeout_sec=5)
            health_lbl.Text = "Backend OK"; health_lbl.Foreground = pal["green"]
            try:
                _apply_status_badges(_backend_request(env, "GET", "/api/licence/status", timeout_sec=5))
            except Exception as ex_h:
                _log("Status badge error: " + str(ex_h))
            # Auto-bind (or create) project matching active Revit document name + units
            active_proj = None
            if r_name:
                active_proj = next((p for p in (projs or []) if str(p.get("name") or "").strip().lower() == r_name.lower()), None)
                if active_proj is None:
                    try:
                        tpl = "Metric" if r_sys == "metric" else "US Imperial"
                        active_proj = _backend_request(env, "POST", "/api/projects", {
                            "name": r_name, "templateName": tpl, "revitVersion": 2024
                        }, timeout_sec=5)
                        if active_proj:
                            projs = list(projs or []) + [active_proj]
                            _log("Auto-linked project '{0}' ({1} / {2}) from Revit.".format(r_name, r_sys, r_unit))
                    except Exception as ex_cp:
                        _log("Auto-project link warning: " + str(ex_cp))
            state["projects"] = projs; cmb_proj.Items.Clear()
            sel_i = 0
            for pi, p in enumerate(projs or []):
                cmb_proj.Items.Add(p.get("name") or p.get("id"))
                if active_proj is not None and p.get("id") == active_proj.get("id"):
                    sel_i = pi
            if projs:
                cmb_proj.SelectedIndex = sel_i
                chosen = projs[sel_i]
                state["projectId"] = chosen.get("id")
                state["projectName"] = chosen.get("name") or r_name or chosen.get("id")
            lbl_top_proj.Text = "Project: {0}  |  Units: {1}".format(state.get("projectName") or "—", r_unit)
            if wiz_handles_ref.get("sync_revit_ctx"):
                try: wiz_handles_ref["sync_revit_ctx"](state.get("projectName") or "—", r_unit, r_sys)
                except Exception: pass
            _refresh_team()
            sb = _backend_request(env, "GET", "/api/learning/scoreboard", timeout_sec=4)
            rows = sb.get("providers") or []
            lbl_scoreboard.Text = " | ".join(["{0}: {1:.1f}% ({2}v)".format(r.get("provider"), float(r.get("accuracy") or 0) * 100, r.get("totalVotes") or 0) for r in rows[:6]]) if rows else "No scoreboard rows yet."
        except Exception as ex:
            health_lbl.Text = "Backend OFFLINE"; health_lbl.Foreground = pal["red"]
            lbl_top_proj.Text = "Project: {0}  |  Units: {1}".format(state.get("projectName") or "—", r_unit)
            _log("Backend offline (" + str(ex) + ").")

    btn_probe.Click += _on_probe
    btn_refresh.Click += lambda s, a: _check_health_and_load()
    btn_start_backend.Click += lambda s, a: (_log(_ensure_backend_running(env, wait_sec=8.0)[1]), _check_health_and_load())

    # Manual Run core handlers (unchanged proven logic, sharing _execute_floor_build_in_revit!)
    def _redraw():
        cal = state["calibration"]
        if not cal: overlay_canvas.Children.Clear(); return
        tr = PlanTransform(cal["pixelsPerFoot"], cal["originXPx"], cal["originYPx"], cal.get("imageWPx") or state.get("imageWPx") or 709, cal.get("imageHPx") or state.get("imageHPx") or 1050)
        lbl_zoom.Text = "{0}%".format(int(round(float(state.get("zoom", 1.0)) * 100)))
        render_elements_to_wpf_canvas(overlay_canvas, tr, state["elements"], state["planPath"], bool(chk_refs.IsChecked), state.get("flaggedWallIds") or set(), float(state.get("zoom", 1.0)))

    def _load_cal():
        if headless or not state["floorId"]: state["calibration"] = None; _update_gates(); return
        try:
            res = _backend_request(env, "GET", "/api/floors/{0}/calibration".format(state["floorId"]))
            if res.get("calibrated") and res.get("calibration"):
                c = res["calibration"]; state["calibration"] = c
                txt_ox.Text = str(c["originXPx"]); txt_oy.Text = str(c["originYPx"]); txt_ppf.Text = str(c["pixelsPerFoot"])
            else: state["calibration"] = None
        except Exception: state["calibration"] = None
        _update_gates(); _redraw()

    def _load_floors(pid):
        state["projectId"] = pid; cmb_floor.Items.Clear(); state["floors"] = []
        if not pid or headless: state["floorId"] = None; _update_gates(); return
        try:
            floors = _backend_request(env, "GET", "/api/projects/{0}/floors".format(pid))
            state["floors"] = floors
            for f in floors: cmb_floor.Items.Add("{0} ({1} ft)".format(f.get("name"), f.get("levelElevationFt")))
            if floors: cmb_floor.SelectedIndex = 0
        except Exception as ex: _log("Floors error: " + str(ex))

    cmb_proj.SelectionChanged += lambda s, a: (_load_floors(state["projects"][cmb_proj.SelectedIndex]["id"]) if 0 <= cmb_proj.SelectedIndex < len(state["projects"]) else None)
    def _on_flr_chg(s, a):
        i = cmb_floor.SelectedIndex
        if 0 <= i < len(state["floors"]):
            f = state["floors"][i]; state["floorId"] = f["id"]; state["floorName"] = f.get("name") or "Ground Floor"
            state["levelElevationFt"] = float(f.get("levelElevationFt") or 0.0); state["floorHeightFt"] = float(f.get("floorHeightFt") or 10.0)
            state["elements"] = []; state["planPath"] = None; state["approved"] = False; state["builtDone"] = False
            _load_cal()
    cmb_floor.SelectionChanged += _on_flr_chg
    btn_new_proj.Click += lambda s, a: (_backend_request(env, "POST", "/api/projects", {"name": "Beamforge Structure", "templateName": "US Imperial", "revitVersion": 2024}), _check_health_and_load())
    btn_new_floor.Click += lambda s, a: (_backend_request(env, "POST", "/api/projects/{0}/floors".format(state["projectId"]), {"name": "Ground Floor" if not state["floors"] else "Level {0}".format(len(state["floors"]) + 1), "levelElevationFt": len(state["floors"]) * float(txt_ht.Text or 10.0), "floorHeightFt": float(txt_ht.Text or 10.0), "sortOrder": len(state["floors"]) + 1}), _load_floors(state["projectId"])) if state["projectId"] else None
    btn_reset_flow.Click += lambda s, a: (state.update({"elements": [], "planPath": None, "calibration": None, "approved": False, "builtDone": False}), _update_gates(), _redraw())
    btn_zoom_out.Click += lambda s, a: (state.__setitem__("zoom", max(0.5, state["zoom"] - 0.25)), _redraw())
    btn_zoom_in.Click += lambda s, a: (state.__setitem__("zoom", min(4.0, state["zoom"] + 0.25)), _redraw())
    btn_zoom_fit.Click += lambda s, a: (state.__setitem__("zoom", 1.0), _redraw())

    def _on_upload(s, a):
        if not state["floorId"]: _log("Select a floor first."); return
        dlg = OpenFileDialog(); dlg.Filter = "Floor Plans|*.jpg;*.jpeg;*.png;*.webp;*.pdf;*.dxf;*.dwg|All Files|*.*"
        if dlg.ShowDialog():
            state["planPath"] = dlg.FileName; state["busy"] = True; _update_gates()
            try:
                up = _upload_plan_file(env, state["floorId"], dlg.FileName)
                state["planId"] = (up.get("plan") or {}).get("id")
                res = _backend_request(env, "POST", "/api/plans/{0}/extract".format(state["planId"]), {}, timeout_sec=180)
                state["elements"] = [builder.normalize_element_record(e) for e in (res.get("elements") or [])]
                _log("Extracted {0} elements.".format(len(state["elements"])))
                if float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or "")): _on_auto_align(None, None)
            except Exception as ex: _log("Upload failed: " + str(ex))
            finally: state["busy"] = False; _update_gates(); _redraw()

    def _on_auto_align(s, a):
        if not state["floorId"]: return
        try:
            res = _backend_request(env, "POST", "/api/floors/{0}/auto-align".format(state["floorId"]), {})
            cal = res.get("calibration")
            if cal: state["calibration"] = cal; txt_ox.Text = str(cal["originXPx"]); txt_oy.Text = str(cal["originYPx"]); txt_ppf.Text = str(cal["pixelsPerFoot"]); state["approved"] = False; _update_gates(); _redraw()
        except Exception as ex: _log("Auto-align failed: " + str(ex))

    def _on_ext_cols(s, a):
        if not state["floorId"]: return
        try:
            if state["elements"]: _backend_request(env, "POST", "/api/floors/{0}/elements/replace".format(state["floorId"]), {"elements": state["elements"]}, timeout_sec=20)
            res = _backend_request(env, "POST", "/api/floors/{0}/extend-columns-from-below".format(state["floorId"]), {})
            eids = set(e.get("id") for e in state["elements"] if e.get("id"))
            for ec in (res.get("extendedColumns") or []):
                if ec.get("id") not in eids: state["elements"].append(ec); eids.add(ec.get("id"))
            state["approved"] = False; _update_gates(); _redraw()
        except Exception as ex: _log("Extend cols failed: " + str(ex))

    def _on_save_cal(s, a):
        if not state["floorId"]: return
        try:
            pl = {"pixelsPerFoot": float(txt_ppf.Text), "originXPx": float(txt_ox.Text), "originYPx": float(txt_oy.Text), "imageWPx": state.get("imageWPx") or 709, "imageHPx": state.get("imageHPx") or 1050, "rotationDeg": 0.0, "source": "revit-panel", "confirmed": True}
            res = _backend_request(env, "PUT", "/api/floors/{0}/calibration".format(state["floorId"]), pl)
            state["calibration"] = res.get("calibration") or pl; state["approved"] = False; _log("Saved calibration."); _update_gates(); _redraw()
        except Exception as ex: _log("Save calibration failed: " + str(ex))

    def _on_load_fix(s, a):
        is_l2 = ("2" in str(state.get("floorName") or "")) or (float(state.get("levelElevationFt") or 0.0) > 0.1)
        fx_name = "level-2-plan.expected.json" if is_l2 else "ground-floor-plan.expected.json"
        fx_path = _resolve_repo_or_app_file(env, os.path.join("tests", "fixtures", fx_name))
        if not fx_path: _log("Fixture not found: " + fx_name); return
        with open(fx_path, "r") as f: ext = json.load(f)
        state["extraction"] = ext
        state["elements"] = extraction_to_elements(ext, float(txt_w1.Text or 10), float(txt_w2.Text or 5), float(txt_c1.Text or 10), float(txt_ht.Text or 10), keep_fixture_widths=True)
        if not state["calibration"]: txt_ox.Text = "54" if is_l2 else "14"; txt_oy.Text = "129.5" if is_l2 else "164"; txt_ppf.Text = "16.5"
        _switch_page("manual"); _update_gates(); _redraw()

    def _on_approve(s, a):
        if not state["calibration"] or not state["elements"]: return
        state["approved"] = True
        if state["floorId"]:
            try: _backend_request(env, "POST", "/api/floors/{0}/approve".format(state["floorId"]), {})
            except Exception: pass
        _log("Approved {0} elements.".format(len(state["elements"]))); _update_gates()

    def _on_build(s, a):
        if not state["approved"]: return
        is_up = float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or ""))
        pre = builder.prepare_floor_elements_for_build(list(state["elements"]), existing_grids=(state.get("extraction") or {}).get("grids") or [], is_upper_floor=is_up, floor_prefix="L2" if is_up else "GF")
        elems = pre["elements"]; state["busy"] = True; state["cancelRequested"] = False; _update_gates()
        if state["floorId"]:
            try: _backend_request(env, "POST", "/api/floors/{0}/plan-before-build".format(state["floorId"]), {})
            except Exception: pass
        fm = {"floorId": state["floorId"], "floorName": state["floorName"], "levelElevationFt": float(state.get("levelElevationFt") or 0.0), "floorHeightFt": float(txt_ht.Text or 10.0), "isUpperFloor": is_up}
        opts = {"allowBrick": bool(chk_allow_brick.IsChecked), "wallBaseToPlinth": bool(chk_plinth.IsChecked), "trimTopFloorColumnsToBeamTop": bool(chk_trim_cols.IsChecked), "addRoofSlab": bool(chk_roof_slab.IsChecked), "captureThumb": False}
        def _do(uiapp):
            ad = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else doc
            res = _execute_floor_build_in_revit(ad, env, fm, elems, pre, [], opts,
                progress_cb=lambda p, t, ph, st: (setattr(prog, "Value", p), setattr(lbl_prog_stage, "Text", t)),
                log_cb=_log, cancel_check=lambda: bool(state.get("cancelRequested")))
            if res.get("detailRefs"): state["detailRefs"] = res["detailRefs"]
            if res.get("ok"): state["builtDone"] = True; prog.Value = 100
            state["busy"] = False; _update_gates()
        _run_in_revit(_do)

    def _on_auto_run_single(s, a):
        if not state["floorId"]: _log("Select a floor first."); return
        if not state["elements"]: _on_upload(None, None)
        if not state["calibration"] or not state["elements"]: _log("Set calibration first."); return
        if MessageBox.Show("Approve & build '{0}'?".format(state["floorName"]), "Auto-Run — Confirm Approve & Build", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes:
            _on_approve(None, None); _on_build(None, None)

    def _on_learn_folder(s, a):
        try:
            clr.AddReference("System.Windows.Forms")
            from System.Windows.Forms import FolderBrowserDialog, DialogResult as WinFormsDR
            fd = FolderBrowserDialog()
            if fd.ShowDialog() == WinFormsDR.OK and fd.SelectedPath:
                res = _backend_request(env, "POST", "/api/learning/ingest-folder", {"folderPath": str(fd.SelectedPath)}, timeout_sec=60)
                _log("LEARN FOLDER OK: files={0}".format(res.get("totalFiles", 0)))
        except Exception as ex: _log("Learn Folder failed: " + str(ex))

    def _on_interpret_patch(s, a):
        if not state["floorId"]:
            _log("Select an active floor before interpreting instructions.")
            return
        try:
            res = _backend_request(env, "POST", "/api/floors/{0}/interpret-instruction".format(state["floorId"]), {"instruction": prompt_box.Text})
            patch = res.get("patch") or []
            if not patch:
                _log("No parameter changes parsed from instruction.")
                return
            lines = ["Apply these parameter changes?"]
            for p in patch:
                lines.append("  {0}.{1}: {2} -> {3}".format(p.get("target"), p.get("parameter"), p.get("oldValue"), p.get("newValue")))
            if MessageBox.Show("\n".join(lines), "Confirm Parameter Patch (No Python Code)", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes:
                for p in patch:
                    if p.get("target") == "W1" and p.get("parameter") == "thicknessIn": txt_w1.Text = str(p.get("newValue"))
                    elif p.get("target") == "C1" and p.get("parameter") == "widthIn": txt_c1.Text = str(p.get("newValue"))
                    elif p.get("target") == "W2" and p.get("parameter") == "thicknessIn": txt_w2.Text = str(p.get("newValue"))
                    elif p.get("parameter") == "sillIn": txt_sill.Text = str(p.get("newValue"))
                _log("Applied confirmed JSON patch: " + json.dumps(patch))
        except Exception as ex:
            _log("Instruction error: " + str(ex))

    def _on_del_refs(s, a):
        ids = [r["elementId"] for r in (state.get("detailRefs") or [])]
        cnt = len(ids)
        if cnt == 0:
            _log("No Beamforge detail lines tracked for deletion.")
            return
        if MessageBox.Show("Delete EXACTLY {0} Beamforge detail line(s)?".format(cnt), "Confirm Detail Line Deletion", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes:
            return
        def _do_del(uiapp):
            ad = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else doc
            if ad is None: return
            t = Transaction(ad, "Beamforge: delete detail lines"); t.Start()
            try:
                deleted = detail_lines.delete_detail_lines_confirmed(ad, ids, cnt, True)
                t.Commit(); state["detailRefs"] = []; _log("Deleted {0} detail line(s).".format(deleted))
            except Exception as ex:
                try:
                    if t.HasStarted() and not t.HasEnded(): t.RollBack()
                except Exception: pass
                _log("Delete detail lines failed: " + str(ex))
        _run_in_revit(_do_del)

    def _on_canvas_click(s, a):
        if not state.get("twoPtActive"): return
        pt = a.GetPosition(overlay_canvas)
        if state.get("twoPtFirstPx") is None:
            state["twoPtFirstPx"] = (pt.X, pt.Y)
            _log("Point 1 captured ({0:.1f}, {1:.1f}). Click Point 2.".format(pt.X, pt.Y)); return
        p1 = state["twoPtFirstPx"]; p2 = (pt.X, pt.Y)
        state["twoPtActive"] = False; state["twoPtFirstPx"] = None
        dist_px = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        try:
            from pyrevit import forms
            real_str = forms.ask_for_string(default="10", prompt="Enter real distance between the 2 clicked points (feet):")
            if real_str:
                iw = float(state.get("imageWPx") or 709.0); ih = float(state.get("imageHPx") or 1050.0)
                fit = min((float(overlay_canvas.Width) - 16.0) / iw, (float(overlay_canvas.Height) - 16.0) / ih)
                txt_ppf.Text = "{0:.2f}".format((dist_px / max(fit, 1e-6)) / float(real_str))
                _on_save_cal(None, None)
        except Exception as ex: _log("2-Pt calibration error: " + str(ex))

    overlay_canvas.MouseLeftButtonDown += _on_canvas_click
    btn_upload.Click += _on_upload; btn_auto_run.Click += _on_auto_run_single; btn_auto_align.Click += _on_auto_align
    btn_ext_cols.Click += _on_ext_cols; btn_save_cal.Click += _on_save_cal; btn_load_fix.Click += _on_load_fix
    btn_approve.Click += _on_approve; btn_build.Click += _on_build; btn_learn_folder.Click += _on_learn_folder
    btn_cancel.Click += lambda s, a: state.__setitem__("cancelRequested", True)
    btn_two_pt.Click += lambda s, a: (state.__setitem__("twoPtActive", True), state.__setitem__("twoPtFirstPx", None), _switch_page("manual"), _log("2-Pt Calibrate active: click Point 1 then Point 2."))
    prompt_btn.Click += _on_interpret_patch
    btn_del_refs.Click += _on_del_refs
    chk_refs.Click += lambda s, a: _redraw()

    def _set_revit_unit_async(new_u, on_done):
        def _job(uiapp):
            ad = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else doc
            ok, msg = _set_revit_length_unit(ad, new_u)
            def _ui():
                on_done(ok, msg)
            try:
                from System import Action
                win.Dispatcher.BeginInvoke(Action(_ui))
            except Exception:
                _ui()
        _run_in_revit(_job)

    wiz_handles = wizard_ui.build_wizard({
        "env": env, "state": state, "log": _log, "pal": pal,
        "plain_error": _plain_error,
        "backend_request": _backend_request,
        "backend_base_url": _backend_base_url,
        "switch_page": _switch_page,
        "update_gates": _update_gates,
        "refresh_reg_ui": _refresh_reg_ui,
        "render_register_rows": _render_register_rows_panel,
        "preview_pdf": _show_pdf_preview_dialog,
        "save_register_to_backend": _save_register_to_backend,
        "apply_ar_snap": _apply_ar_snap,
        "open_pdf": lambda: _on_ar_pdf(None, None),
        "open_pdf_append": lambda: _on_ar_pdf_append(None, None),
        "open_folder": lambda: _on_ar_folder(None, None),
        "open_files": lambda: _on_ar_files(None, None),
        "set_revit_unit": lambda u: _set_revit_length_unit(doc, u),
        "set_revit_unit_async": _set_revit_unit_async,
        "run_in_revit": _run_in_revit,
        "dispatcher": win.Dispatcher,
        "read_revit_levels": lambda: _read_revit_levels(doc),
        "read_revit_grids": lambda: _read_revit_grids(doc),
        "doc": doc,
        "new_project": lambda: (setattr(lbl_top_proj, "Text", "Project: creating..."), _check_health_and_load(), _backend_request(env, "POST", "/api/projects", {"name": state.get("projectName") or "Beamforge Project", "templateName": "Default-Multi-discipline", "revitVersion": 2024}), _check_health_and_load()),
        "start_autorun": lambda: _on_ar_start(None, None),
        "refresh_health": _check_health_and_load,
        "render_overlay": render_elements_to_wpf_canvas,
        "buildable_roles": BUILDABLE_ROLES,
        "wiz_page_map": wiz_page_map,
        "headless": headless,
    })
    for wk in ("w_intake", "w_assign", "w_grids", "w_structure", "w_qc"):
        if wk in wiz_page_map:
            pages_host.Children.Add(wiz_page_map[wk])
    wiz_handles_ref["refresh"] = wiz_handles.get("refresh_assign")
    wiz_handles_ref["sync_revit_ctx"] = wiz_handles.get("sync_revit_ctx")
    if wiz_handles:
        btn_undo.Click += lambda s, a: wiz_handles["undo"]()
        btn_save_draft.Click += lambda s, a: wiz_handles["save_draft"]()
        if not headless:
            try:
                win.KeyDown += wiz_handles["on_key"]
            except Exception:
                pass
        for wk, wb in wiz_nav_map.items():
            def _mk_wiz_nav(page_key):
                def _h(s, a):
                    if page_key == "w_grids":
                        try:
                            wiz_handles["analyze_grids"]()
                        except Exception:
                            pass
                    elif page_key == "w_structure":
                        try:
                            wiz_handles["refresh_structure"]()
                        except Exception:
                            pass
                    _switch_page(page_key)
                return _h
            wb.Click += _mk_wiz_nav(wk)

    _switch_page(initial_page); _update_gates(); _refresh_reg_ui()
    handles = {
        "switch_page": _switch_page, "check_health_and_load": _check_health_and_load,
        "set_register_rows": lambda rows: (state.__setitem__("regRows", list(rows)), _refresh_reg_ui()),
        "set_csm_rows": lambda rows, sum_txt: (_render_csm_rows(csm_rows_panel, rows), setattr(lbl_csm_sum, "Text", sum_txt)),
        "vg": vg_handles,
        "agents": ag_handles,
        "apply_autorun_snapshot": _apply_ar_snap, "lbl_top_proj": lbl_top_proj, "health_lbl": health_lbl, "lbl_team_line": lbl_team_line,
    }
    if return_handles: return win, handles
    return win


def show_panel(doc=None, floor_id=None, run_id=None):
    """Open the classic Revit 2024 legacy Beamforge panel and auto-start the backend if offline."""
    env = config.load_env()
    try:
        _ensure_backend_running(env, wait_sec=8.0)
    except Exception:
        pass
    win, handles = build_panel_window(doc=doc, floor_id=floor_id, run_id=run_id, headless=False, return_handles=True)
    win.Show()
    try: handles["check_health_and_load"]()
    except Exception: pass
    return win
