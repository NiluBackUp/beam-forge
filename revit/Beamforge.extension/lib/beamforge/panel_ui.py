# -*- coding: utf-8 -*-
"""Primary Beamforge UI shell inside Revit 2024: modeless WPF window with native Canvas.

Per locked decisions (2026-12-20):
- Primary shell is this pyRevit panel inside Revit 2024 (no WebView2, no native C# add-in).
- Full interactive workflow:
  1. Backend health check + one-click Start Backend if offline
  2. Project & Floor selector loaded from backend API (+ New Project / + New Floor)
  3. Plan upload (PDF / image / DXF / DWG) for the selected floor
  4. Calibration: Origin X/Y px + px/ft fields + 2-point click calibration on Canvas;
     saved via token-protected PUT; missing calibration shows visible red error (no silent defaults)
  5. Load Extraction: Load Fixture (walkthrough) or Run Live Extract; renders plan underlay +
     W1/W2 wall centrelines + C1 column points + D/WIN markers strictly via PlanTransform
  6. Approve Once (enabled ONLY when calibrated AND extraction loaded)
  7. Free-text instruction -> strict JSON parameter patch with explicit Yes/No confirmation dialog
     (never generates or executes AI-written Python code)
  8. Build button running locked sequence:
     detail_lines -> exterior_shell (W1+C1) -> verify_gate (stop before W2 if fail!)
     -> interior_partitions (W2) -> beams (B1) -> slabs (S1) -> foundation (F1)
     -> stairs -> openings (D1-D3, WIN1-WIN3)
  9. Detail-line check layer hide/show toggle + confirmed delete showing exact count
 10. Read-back compare summary after build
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
try:
    import urllib2
except ImportError:
    import urllib.request as urllib2
import uuid

from beamforge import builder, config, detail_lines, shared_params
from beamforge.transform import PlanTransform

try:
    import clr
    clr.AddReference("PresentationFramework")
    clr.AddReference("PresentationCore")
    clr.AddReference("WindowsBase")
    from System import Uri
    from System.Windows import (
        MessageBox,
        MessageBoxButton,
        MessageBoxImage,
        MessageBoxResult,
        TextWrapping,
        Thickness,
        Window,
    )
    from System.Windows.Controls import (
        Border,
        Button,
        Canvas,
        CheckBox,
        ComboBox,
        Image as WpfImage,
        Orientation,
        ProgressBar,
        ScrollBarVisibility,
        ScrollViewer,
        StackPanel,
        TextBlock,
        TextBox,
    )
    from System.Windows.Media import Brushes
    from System.Windows.Media.Imaging import BitmapCacheOption, BitmapImage
    from System.Windows.Shapes import Ellipse as WpfEllipse, Line as WpfLine, Rectangle as WpfRect
    from Microsoft.Win32 import OpenFileDialog
    from Autodesk.Revit.DB import FilteredElementCollector, Transaction, ViewPlan, ViewType
    from Autodesk.Revit.UI import ExternalEvent, IExternalEventHandler
    HAS_WPF = True
except Exception:
    HAS_WPF = False


_ACTIVE_EVENT_REFS = []


if HAS_WPF:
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
        # Surface JSON error message on HTTP 400/401/404/500 instead of bare status text
        detail = str(ex)
        try:
            body_raw = ex.read().decode("utf-8") if hasattr(ex, "read") else ""
            if body_raw:
                parsed = json.loads(body_raw)
                if isinstance(parsed, dict) and parsed.get("error"):
                    detail = parsed.get("error")
        except Exception:
            pass
        raise RuntimeError(detail)


def _build_multipart_body(file_path, field_name="file"):
    boundary = "----BeamforgeBoundary" + uuid.uuid4().hex
    filename = os.path.basename(file_path)
    with open(file_path, "rb") as f:
        file_bytes = f.read()
    head = (
        "--{0}\r\n"
        'Content-Disposition: form-data; name="{1}"; filename="{2}"\r\n'
        "Content-Type: application/octet-stream\r\n\r\n"
    ).format(boundary, field_name, filename).encode("utf-8")
    tail = "\r\n--{0}--\r\n".format(boundary).encode("utf-8")
    return boundary, head + file_bytes + tail


def _upload_plan_file(env, floor_id, file_path):
    boundary, body = _build_multipart_body(file_path, "file")
    url = _backend_base_url(env) + "/api/floors/{0}/plans".format(floor_id)
    req = urllib2.Request(url, data=body, headers={
        "Content-Type": "multipart/form-data; boundary=" + boundary
    })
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
    candidates = [
        os.path.join(root, "Beamforge.Backend.exe"),
        os.path.join(os.environ.get("LOCALAPPDATA", ""), "Programs", "Beamforge", "Beamforge.Backend.exe"),
    ]
    if env.get("REVIT_LIBRARY_DIR"):
        repo_root = os.path.dirname(os.path.abspath(env["REVIT_LIBRARY_DIR"]))
        candidates.append(os.path.join(repo_root, "dist", "beamforge-win-x64", "app", "Beamforge.Backend.exe"))
    exe = next((p for p in candidates if p and os.path.isfile(p)), None)
    if not exe:
        return False, "Beamforge.Backend.exe not found. Run scripts/build-release.ps1 first."
    subprocess.Popen([exe], cwd=os.path.dirname(exe))
    return True, "Started " + exe


def extraction_to_elements(extraction, ext_in=10.0, int_in=5.0, col_in=10.0, floor_ht_ft=10.0, keep_fixture_widths=False):
    """Convert FloorExtraction dict into flat Beamforge element dicts using locked Phase 1 codes."""
    elements = []
    for w in (extraction.get("walls") or []):
        is_ext = (w.get("kind") or "").lower() == "external"
        thk = float(w.get("thicknessIn") or (ext_in if is_ext else int_in)) if keep_fixture_widths else float(ext_in if is_ext else int_in)
        elements.append({
            "id": w.get("bfId"),
            "bfCode": "W1" if is_ext else "W2",
            "category": "wall",
            "familyName": "Basic Wall",
            "typeName": "W1" if is_ext else "W2",
            "geometry": {"kind": "external" if is_ext else "internal", "startFt": w.get("startFt"), "endFt": w.get("endFt")},
            "parameters": {"thicknessIn": thk, "heightFt": float(w.get("heightFt") or floor_ht_ft), "isStructural": bool(w.get("isStructural", is_ext))},
        })
    for c in (extraction.get("columns") or []):
        cw = float(c.get("widthIn") or col_in) if keep_fixture_widths else float(col_in)
        cd = float(c.get("depthIn") or col_in) if keep_fixture_widths else float(col_in)
        elements.append({
            "id": c.get("bfId"),
            "bfCode": "C1",
            "category": "column",
            "familyName": "Concrete-Square-Column",
            "typeName": "C1",
            "geometry": {"centerFt": c.get("centerFt")},
            "parameters": {"widthIn": cw, "depthIn": cd, "heightFt": float(c.get("heightFt") or floor_ht_ft)},
        })
    for b in (extraction.get("beams") or []):
        elements.append({
            "id": b.get("bfId"),
            "bfCode": "B1",
            "category": "beam",
            "familyName": "Concrete-Rectangular Beam",
            "typeName": "B1",
            "geometry": {"startFt": b.get("startFt"), "endFt": b.get("endFt"), "startColumnBfId": b.get("startColumnBfId"), "endColumnBfId": b.get("endColumnBfId")},
            "parameters": {"widthIn": float(b.get("widthIn") or 9.0), "depthIn": float(b.get("depthIn") or 12.0)},
        })
    for s in (extraction.get("slabs") or []):
        elements.append({
            "id": s.get("bfId"),
            "bfCode": "S1",
            "category": "slab",
            "familyName": "Floor",
            "typeName": "S1",
            "geometry": {"polygonFt": s.get("polygonFt") or [], "kind": s.get("kind") or "ground"},
            "parameters": {"thicknessIn": float(s.get("thicknessIn") or 5.0)},
        })
    for f in (extraction.get("footings") or []):
        elements.append({
            "id": f.get("bfId"),
            "bfCode": "F1",
            "category": "footing",
            "familyName": "Footing-Rectangular",
            "typeName": "F1",
            "geometry": {"centerFt": f.get("centerFt"), "columnBfId": f.get("columnBfId")},
            "parameters": {"lengthIn": float(f.get("lengthIn") or 72.0), "widthIn": float(f.get("widthIn") or 48.0), "depthIn": float(f.get("depthIn") or 18.0)},
        })
    for st in (extraction.get("stairs") or []):
        elements.append({
            "id": st.get("bfId"),
            "bfCode": "STR",
            "category": "stair",
            "familyName": "Stair",
            "typeName": "STR",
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
            "id": o.get("bfId"),
            "bfCode": code,
            "category": kind,
            "familyName": "",
            "typeName": code,
            "geometry": {"hostWallBfId": o.get("hostWallBfId"), "centerFt": o.get("centerFt")},
            "parameters": {
                "widthIn": float(o.get("widthIn") or (36.0 if kind == "door" else 36.0)),
                "heightIn": float(o.get("heightIn") or (84.0 if kind == "door" else 48.0)),
                "sillIn": float(0.0 if kind == "door" else (48.0 if o.get("sillIn") is None else o.get("sillIn"))),
            },
        })
    return elements


def render_elements_to_wpf_canvas(canvas, transform, elements, image_path=None, show_detail_refs=True, flagged_ids=None, zoom=1.0):
    """Draw plan underlay + walls (W1/W2), columns (C1), and openings (D/WIN) strictly via PlanTransform."""
    if not HAS_WPF or canvas is None or transform is None:
        return 0
    canvas.Children.Clear()
    cw = float(canvas.Width or 920.0)
    ch = float(canvas.Height or 380.0)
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
            if is_flagged:
                ln.Stroke = Brushes.Crimson
                ln.StrokeThickness = 5.0
            else:
                ln.Stroke = Brushes.SteelBlue if geom.get("kind") == "external" else Brushes.DarkOrange
                ln.StrokeThickness = 3.0 if show_detail_refs else 1.5
            canvas.Children.Add(ln)
            drawn += 1
        elif cat == "column":
            c = geom.get("centerFt") or {}
            pi = transform.world_to_image(c.get("x", 0), c.get("y", 0))
            pt = _to_canvas(pi[0], pi[1])
            rect = WpfRect()
            rect.Width = 7
            rect.Height = 7
            rect.Fill = Brushes.Crimson
            Canvas.SetLeft(rect, pt[0] - 3.5)
            Canvas.SetTop(rect, pt[1] - 3.5)
            canvas.Children.Add(rect)
            drawn += 1
        elif cat in ("door", "window"):
            c = geom.get("centerFt") or {}
            pi = transform.world_to_image(c.get("x", 0), c.get("y", 0))
            pt = _to_canvas(pi[0], pi[1])
            dot = WpfEllipse()
            dot.Width = 5
            dot.Height = 5
            dot.Fill = Brushes.LimeGreen if cat == "door" else Brushes.DodgerBlue
            Canvas.SetLeft(dot, pt[0] - 2.5)
            Canvas.SetTop(dot, pt[1] - 2.5)
            canvas.Children.Add(dot)
            drawn += 1
    return drawn


def _label(text, bold=False, margin_right=6):
    tb = TextBlock()
    tb.Text = text
    tb.Margin = Thickness(0, 3, margin_right, 0)
    return tb


def _btn(label, width=None, margin_right=6):
    b = Button()
    b.Content = label
    b.Margin = Thickness(0, 0, margin_right, 0)
    b.Padding = Thickness(8, 3, 8, 3)
    if width:
        b.Width = width
    return b


def show_panel(doc=None, floor_id=None, run_id=None):
    """Open the complete modeless Beamforge WPF workflow panel inside Revit 2024."""
    if not HAS_WPF:
        raise RuntimeError("WPF assemblies unavailable outside Revit 2024 Windows host.")
    env = config.load_env()
    # ExternalEvent MUST be created here (inside IExternalCommand API context)
    # so modeless WPF button clicks never call Transaction.Start() outside API context.
    ext_handler = _PanelActionHandler()
    ext_event = ExternalEvent.Create(ext_handler)
    _ACTIVE_EVENT_REFS.append((ext_handler, ext_event))

    def _run_in_revit(fn):
        ext_handler.queue.put(fn)
        ext_event.Raise()
    state = {
        "projectId": None,
        "floorId": floor_id,
        "floorName": "Ground Floor",
        "planId": None,
        "planPath": None,
        "runId": run_id,
        "projects": [],
        "floors": [],
        "calibration": None,
        "extraction": None,
        "elements": [],
        "approved": False,
        "levelElevationFt": 0.0,
        "floorHeightFt": 10.0,
        "imageWPx": 0,
        "imageHPx": 0,
        "cancelRequested": False,
        "twoPtActive": False,
        "twoPtFirstPx": None,
        "detailRefs": [],
        "builtElements": [],
        "flaggedWallIds": set(),
        "zoom": 1.0,
    }

    win = Window()
    win.Title = "Beamforge — Revit 2024 Structure Panel"
    win.Width = 1000
    win.Height = 820

    scroller = ScrollViewer()
    root = StackPanel()
    root.Margin = Thickness(10)
    scroller.Content = root

    def _log(msg):
        log_box.AppendText(msg + "\n")
        log_box.ScrollToEnd()

    # Header & Backend Health (compact — Start Backend only highlighted when offline)
    hdr = StackPanel()
    hdr.Orientation = Orientation.Horizontal
    hdr.Margin = Thickness(0, 0, 0, 6)
    health_lbl = _label("Backend: checking...")
    btn_start_backend = _btn("Start Backend")
    btn_refresh = _btn("Refresh")
    hdr.Children.Add(health_lbl)
    hdr.Children.Add(btn_start_backend)
    hdr.Children.Add(btn_refresh)
    root.Children.Add(hdr)

    # STEP 1 — Project, Floor & Upload + Analyze Plan
    pf_row = StackPanel()
    pf_row.Orientation = Orientation.Horizontal
    pf_row.Margin = Thickness(0, 0, 0, 6)
    cmb_proj = ComboBox()
    cmb_proj.Width = 200
    cmb_proj.Margin = Thickness(0, 0, 8, 0)
    cmb_floor = ComboBox()
    cmb_floor.Width = 165
    cmb_floor.Margin = Thickness(0, 0, 8, 0)
    btn_new_proj = _btn("+ Project")
    btn_new_floor = _btn("+ Floor")
    btn_upload = _btn("1. Upload & Analyze Plan")
    btn_load_fix = _btn("Load Demo")
    pf_row.Children.Add(_label("Project:"))
    pf_row.Children.Add(cmb_proj)
    pf_row.Children.Add(_label("Floor:"))
    pf_row.Children.Add(cmb_floor)
    pf_row.Children.Add(btn_new_proj)
    pf_row.Children.Add(btn_new_floor)
    pf_row.Children.Add(btn_upload)
    pf_row.Children.Add(btn_load_fix)
    root.Children.Add(pf_row)

    # STEP 2 — Origin Alignment & Upper-Floor Column Extension
    cal_row = StackPanel()
    cal_row.Orientation = Orientation.Horizontal
    cal_row.Margin = Thickness(0, 0, 0, 4)
    txt_ox = TextBox(); txt_ox.Width = 54; txt_ox.Margin = Thickness(0, 0, 5, 0)
    txt_oy = TextBox(); txt_oy.Width = 54; txt_oy.Margin = Thickness(0, 0, 5, 0)
    txt_ppf = TextBox(); txt_ppf.Width = 54; txt_ppf.Margin = Thickness(0, 0, 6, 0)
    btn_save_cal = _btn("Save Origin")
    btn_two_pt = _btn("2-Pt Scale")
    btn_auto_align = _btn("2. Align to L1")
    btn_ext_cols = _btn("Extend L1 Ext Cols")
    cal_row.Children.Add(_label("Origin X:"))
    cal_row.Children.Add(txt_ox)
    cal_row.Children.Add(_label("Y:"))
    cal_row.Children.Add(txt_oy)
    cal_row.Children.Add(_label("px/ft:"))
    cal_row.Children.Add(txt_ppf)
    cal_row.Children.Add(btn_save_cal)
    cal_row.Children.Add(btn_two_pt)
    cal_row.Children.Add(btn_auto_align)
    cal_row.Children.Add(btn_ext_cols)
    root.Children.Add(cal_row)

    cal_status = TextBlock()
    cal_status.Text = "Step 2: Calibration REQUIRED (enter Origin X/Y + px/ft, use 2-Pt Scale, or click Align to L1)."
    cal_status.Foreground = Brushes.Firebrick
    cal_status.Margin = Thickness(0, 0, 0, 4)
    root.Children.Add(cal_status)

    # STEP 3 & 4 — Explicit Overlay Approval Gate -> Think & Build (clean 3-button bar!)
    act_row = StackPanel()
    act_row.Orientation = Orientation.Horizontal
    act_row.Margin = Thickness(0, 0, 0, 6)
    btn_approve = _btn("3. Approve Overlay")
    btn_approve.IsEnabled = False
    btn_build = _btn("4. Think & Build in Revit")
    btn_build.IsEnabled = False
    btn_cancel = _btn("Cancel")
    btn_cancel.IsEnabled = False
    act_row.Children.Add(btn_approve)
    act_row.Children.Add(btn_build)
    act_row.Children.Add(btn_cancel)
    root.Children.Add(act_row)

    # Native WPF Canvas overlay (compact zoom bar; mouse wheel also zooms!)
    zoom_row = StackPanel()
    zoom_row.Orientation = Orientation.Horizontal
    zoom_row.Margin = Thickness(0, 0, 0, 3)
    btn_zoom_out = _btn("-")
    lbl_zoom = _label("100%", margin_right=6)
    btn_zoom_in = _btn("+")
    btn_zoom_fit = _btn("Fit")
    for ctrl in (btn_zoom_out, lbl_zoom, btn_zoom_in, btn_zoom_fit):
        zoom_row.Children.Add(ctrl)
    root.Children.Add(zoom_row)

    overlay_canvas = Canvas()
    overlay_canvas.Width = 940
    overlay_canvas.Height = 460
    overlay_canvas.Background = Brushes.WhiteSmoke
    overlay_canvas.ClipToBounds = True
    canvas_scroll = ScrollViewer()
    canvas_scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
    canvas_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    canvas_scroll.Content = overlay_canvas
    border = Border()
    border.BorderBrush = Brushes.SlateGray
    border.BorderThickness = Thickness(1)
    border.Child = canvas_scroll
    root.Children.Add(border)

    # Footer — Defaults, Confirmable JSON Instruction Patch & Check Layer Toggle
    inputs = StackPanel()
    inputs.Orientation = Orientation.Horizontal
    inputs.Margin = Thickness(0, 6, 0, 4)
    txt_w1 = TextBox(); txt_w1.Text = "10"; txt_w1.Width = 40; txt_w1.Margin = Thickness(0, 0, 6, 0)
    txt_c1 = TextBox(); txt_c1.Text = "10"; txt_c1.Width = 40; txt_c1.Margin = Thickness(0, 0, 6, 0)
    txt_w2 = TextBox(); txt_w2.Text = "5"; txt_w2.Width = 40; txt_w2.Margin = Thickness(0, 0, 6, 0)
    txt_ht = TextBox(); txt_ht.Text = "10"; txt_ht.Width = 40; txt_ht.Margin = Thickness(0, 0, 6, 0)
    txt_sill = TextBox(); txt_sill.Text = "48"; txt_sill.Width = 40; txt_sill.Margin = Thickness(0, 0, 12, 0)
    for lbl, ctrl in (("W1:", txt_w1), ("C1:", txt_c1), ("W2:", txt_w2), ("H(ft):", txt_ht), ("Sill:", txt_sill)):
        inputs.Children.Add(_label(lbl))
        inputs.Children.Add(ctrl)
    chk_refs = CheckBox()
    chk_refs.Content = "Check Layer (BF__REF)"
    chk_refs.IsChecked = True
    chk_refs.Margin = Thickness(0, 3, 8, 0)
    btn_del_refs = _btn("Delete Check Layer")
    inputs.Children.Add(chk_refs)
    inputs.Children.Add(btn_del_refs)
    root.Children.Add(inputs)

    inst_row = StackPanel()
    inst_row.Orientation = Orientation.Horizontal
    inst_row.Margin = Thickness(0, 0, 0, 6)
    prompt_box = TextBox(); prompt_box.Width = 560; prompt_box.Margin = Thickness(0, 0, 8, 0)
    prompt_btn = _btn("Apply Instruction Patch")
    inst_row.Children.Add(_label("Override:"))
    inst_row.Children.Add(prompt_box)
    inst_row.Children.Add(prompt_btn)
    root.Children.Add(inst_row)

    # Progress & Log Area
    prog = ProgressBar()
    prog.Height = 16
    prog.Minimum = 0
    prog.Maximum = 100
    prog.Margin = Thickness(0, 0, 0, 4)
    root.Children.Add(prog)

    log_box = TextBox()
    log_box.Height = 160
    log_box.IsReadOnly = True
    log_box.TextWrapping = TextWrapping.Wrap
    log_box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    root.Children.Add(log_box)

    def _update_gates():
        calibrated = state["calibration"] is not None
        has_ext = bool(state["elements"])
        is_upper = float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or ""))
        btn_auto_align.IsEnabled = is_upper
        btn_ext_cols.IsEnabled = is_upper and has_ext
        btn_approve.IsEnabled = calibrated and has_ext
        btn_build.IsEnabled = calibrated and has_ext and state["approved"]
        if calibrated:
            c = state["calibration"]
            cal_status.Text = "Origin locked: ({0:g}, {1:g}) px @ {2:g} px/ft — review overlay, then click '3. Approve Overlay'.".format(
                c["originXPx"], c["originYPx"], c["pixelsPerFoot"])
            cal_status.Foreground = Brushes.DarkGreen
        else:
            cal_status.Text = "Step 2: Calibration REQUIRED (enter Origin X/Y + px/ft, use 2-Pt Scale, or click Align to L1)."
            cal_status.Foreground = Brushes.Firebrick

    def _redraw_canvas():
        cal = state["calibration"]
        if not cal:
            overlay_canvas.Children.Clear()
            return
        img_w = cal.get("imageWPx") or state.get("imageWPx") or 709
        img_h = cal.get("imageHPx") or state.get("imageHPx") or 1050
        tr = PlanTransform(cal["pixelsPerFoot"], cal["originXPx"], cal["originYPx"], img_w, img_h)
        zval = float(state.get("zoom", 1.0))
        lbl_zoom.Text = "{0}%".format(int(round(zval * 100)))
        render_elements_to_wpf_canvas(
            overlay_canvas, tr, state["elements"], state["planPath"],
            bool(chk_refs.IsChecked), flagged_ids=state.get("flaggedWallIds") or set(), zoom=zval,
        )

    def _set_zoom(val):
        state["zoom"] = max(0.5, min(4.0, float(val)))
        _redraw_canvas()

    btn_zoom_out.Click += lambda s, a: _set_zoom(state["zoom"] - 0.25)
    btn_zoom_in.Click += lambda s, a: _set_zoom(state["zoom"] + 0.25)
    btn_zoom_fit.Click += lambda s, a: _set_zoom(1.0)

    def _on_win_resize(sender, args):
        try:
            new_w = max(600.0, float(win.ActualWidth) - 60.0)
            overlay_canvas.Width = new_w
            _redraw_canvas()
        except Exception:
            pass

    def _on_wheel_zoom(sender, args):
        try:
            delta = 0.2 if args.Delta > 0 else -0.2
            _set_zoom(state["zoom"] + delta)
            args.Handled = True
        except Exception:
            pass

    win.SizeChanged += _on_win_resize
    overlay_canvas.MouseWheel += _on_wheel_zoom

    def _load_calibration_from_backend():
        if not state["floorId"]:
            state["calibration"] = None
            _update_gates()
            return
        try:
            res = _backend_request(env, "GET", "/api/floors/{0}/calibration".format(state["floorId"]))
            if res.get("calibrated") and res.get("calibration"):
                c = res["calibration"]
                state["calibration"] = c
                txt_ox.Text = str(c["originXPx"])
                txt_oy.Text = str(c["originYPx"])
                txt_ppf.Text = str(c["pixelsPerFoot"])
            else:
                state["calibration"] = None
        except Exception as ex:
            state["calibration"] = None
            _log("Calibration fetch failed: " + str(ex))
        _update_gates()
        _redraw_canvas()

    def _load_floors_for_project(project_id):
        state["projectId"] = project_id
        cmb_floor.Items.Clear()
        state["floors"] = []
        if not project_id:
            state["floorId"] = None
            _update_gates()
            return
        try:
            floors = _backend_request(env, "GET", "/api/projects/{0}/floors".format(project_id))
            state["floors"] = floors
            for f in floors:
                cmb_floor.Items.Add("{0} ({1} ft)".format(f.get("name"), f.get("levelElevationFt")))
            if floors:
                cmb_floor.SelectedIndex = 0
            else:
                state["floorId"] = None
                _update_gates()
        except Exception as ex:
            _log("Failed loading floors: " + str(ex))

    def _check_health_and_load():
        try:
            # Call /api/projects directly (never /api/health!) to avoid self-deadlock:
            # /api/health probes pyRevit Routes (48884), which runs on Revit's UI thread.
            projs = _backend_request(env, "GET", "/api/projects", timeout_sec=5)
            health_lbl.Text = "Backend OK"
            health_lbl.Foreground = Brushes.DarkGreen
            state["projects"] = projs
            cmb_proj.Items.Clear()
            for p in projs:
                cmb_proj.Items.Add(p.get("name") or p.get("id"))
            if projs:
                cmb_proj.SelectedIndex = 0
            else:
                _log("No projects yet — click '+ Project' to create one.")
        except Exception as ex:
            health_lbl.Text = "Backend OFFLINE"
            health_lbl.Foreground = Brushes.Firebrick
            _log("Backend offline (" + str(ex) + "). Click 'Start Backend'.")

    def _on_proj_changed(sender, args):
        idx = cmb_proj.SelectedIndex
        if 0 <= idx < len(state["projects"]):
            _load_floors_for_project(state["projects"][idx]["id"])

    def _get_image_size(path):
        try:
            if path and os.path.isfile(path):
                from System.Windows.Media.Imaging import BitmapImage
                from System import Uri, UriKind
                bi = BitmapImage()
                bi.BeginInit()
                bi.UriSource = Uri(path, UriKind.Absolute)
                bi.EndInit()
                return int(bi.PixelWidth), int(bi.PixelHeight)
        except Exception:
            pass
        return 0, 0

    def _on_floor_changed(sender, args):
        idx = cmb_floor.SelectedIndex
        if 0 <= idx < len(state["floors"]):
            flr = state["floors"][idx]
            state["floorId"] = flr["id"]
            state["floorName"] = flr.get("name") or "Ground Floor"
            state["levelElevationFt"] = float(flr.get("levelElevationFt") or 0.0)
            state["floorHeightFt"] = float(flr.get("floorHeightFt") or 10.0)
            txt_ht.Text = "{0:g}".format(state["floorHeightFt"])
            # Clear stale floor geometry so Level 1 walls never bleed onto Level 2!
            state["extraction"] = None
            state["elements"] = []
            state["planPath"] = None
            state["planId"] = None
            state["detailRefs"] = []
            state["flaggedWallIds"] = set()
            state["approved"] = False
            state["imageWPx"] = 0
            state["imageHPx"] = 0
            _log("Selected floor: {0} (elev={1:g} ft, id={2}) — cleared previous floor overlay.".format(
                state["floorName"], state["levelElevationFt"], state["floorId"]))
            _load_calibration_from_backend()

    cmb_proj.SelectionChanged += _on_proj_changed
    cmb_floor.SelectionChanged += _on_floor_changed
    btn_refresh.Click += lambda s, a: _check_health_and_load()

    def _on_start_backend(sender, args):
        ok, msg = _start_backend_process(env)
        _log(msg)
        if ok:
            _check_health_and_load()

    btn_start_backend.Click += _on_start_backend

    def _on_new_proj(sender, args):
        try:
            created = _backend_request(env, "POST", "/api/projects", {"name": "Beamforge Structure", "templateName": "US Imperial", "revitVersion": 2024})
            _log("Created project: " + created.get("name", ""))
            _check_health_and_load()
        except Exception as ex:
            _log("Create project failed: " + str(ex))

    def _on_new_floor(sender, args):
        if not state["projectId"]:
            _log("Select or create a project first.")
            return
        idx = len(state["floors"])
        name = "Ground Floor" if idx == 0 else "Next Floor ({0})".format(idx)
        elev = idx * float(txt_ht.Text or 10.0)
        try:
            created = _backend_request(env, "POST", "/api/projects/{0}/floors".format(state["projectId"]),
                                       {"name": name, "levelElevationFt": elev, "floorHeightFt": float(txt_ht.Text or 10.0), "sortOrder": idx + 1})
            _log("Created floor: " + created.get("name", ""))
            _load_floors_for_project(state["projectId"])
        except Exception as ex:
            _log("Create floor failed: " + str(ex))

    btn_new_proj.Click += _on_new_proj
    btn_new_floor.Click += _on_new_floor

    def _on_upload(sender, args):
        if not state["floorId"]:
            _log("Select an active floor before uploading a plan.")
            return
        dlg = OpenFileDialog()
        dlg.Filter = "Floor Plans|*.jpg;*.jpeg;*.png;*.webp;*.pdf;*.dxf;*.dwg|All Files|*.*"
        if dlg.ShowDialog():
            state["planPath"] = dlg.FileName
            iw, ih = _get_image_size(dlg.FileName)
            state["imageWPx"] = iw
            state["imageHPx"] = ih
            state["planId"] = None
            state["calibration"] = None
            state["approved"] = False
            try:
                up = _upload_plan_file(env, state["floorId"], dlg.FileName)
                state["planId"] = (up.get("plan") or {}).get("id")
                _log("Step 1: Uploaded {0} ({1}x{2} px). Running live extraction...".format(
                    os.path.basename(dlg.FileName), iw, ih))
                btn_cancel.IsEnabled = True
                res = _backend_request(env, "POST", "/api/plans/{0}/extract".format(state["planId"]), {}, timeout_sec=180)
                state["elements"] = res.get("elements") or []
                _log("Step 1 complete: extracted {0} elements.".format(len(state["elements"])))
                # On upper floors, automatically attempt origin alignment to Level 1 immediately
                if float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or "")):
                    _on_auto_align(None, None)
            except Exception as ex:
                _log("Upload & Analyze failed: " + str(ex))
            finally:
                btn_cancel.IsEnabled = False
                _update_gates()
                _redraw_canvas()

    btn_upload.Click += _on_upload

    def _save_cal_values(ox, oy, ppf, w=0, h=0, src="revit-panel"):
        if not state["floorId"]:
            _log("Select an active floor before saving calibration.")
            return
        if ppf <= 0:
            _log("pixelsPerFoot must be > 0.")
            return
        if w <= 0 or h <= 0:
            w = state.get("imageWPx") or 709
            h = state.get("imageHPx") or 1050
        payload = {
            "pixelsPerFoot": float(ppf),
            "originXPx": float(ox),
            "originYPx": float(oy),
            "imageWPx": int(w),
            "imageHPx": int(h),
            "rotationDeg": 0.0,
            "source": src,
            "confirmed": True,
        }
        try:
            res = _backend_request(env, "PUT", "/api/floors/{0}/calibration".format(state["floorId"]), payload)
            state["calibration"] = res.get("calibration") or payload
            state["approved"] = False
            _log("Saved calibration: origin=({0:g},{1:g}), {2:g} px/ft".format(ox, oy, ppf))
            _update_gates()
            _redraw_canvas()
        except Exception as ex:
            _log("Save calibration failed: " + str(ex))

    def _on_save_cal(sender, args):
        try:
            _save_cal_values(float(txt_ox.Text), float(txt_oy.Text), float(txt_ppf.Text))
        except Exception:
            _log("Enter valid numeric Origin X, Origin Y, and px/ft values.")

    btn_save_cal.Click += _on_save_cal

    def _on_two_pt(sender, args):
        state["twoPtActive"] = True
        state["twoPtFirstPx"] = None
        _log("2-Pt Calibrate active: click Point 1, then Point 2 on the canvas.")

    def _on_canvas_click(sender, args):
        if not state["twoPtActive"]:
            return
        pt = args.GetPosition(overlay_canvas)
        if state["twoPtFirstPx"] is None:
            state["twoPtFirstPx"] = (pt.X, pt.Y)
            _log("Captured Point 1 at canvas ({0:.1f}, {1:.1f}). Click Point 2.".format(pt.X, pt.Y))
            return
        p1 = state["twoPtFirstPx"]
        p2 = (pt.X, pt.Y)
        state["twoPtActive"] = False
        state["twoPtFirstPx"] = None
        dist_px = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        try:
            from pyrevit import forms
            real_str = forms.ask_for_string(default="10", prompt="Enter real distance between the 2 clicked points (feet):")
            if real_str:
                dist_ft = float(real_str)
                img_w = 709.0
                img_h = 1050.0
                fit = min((float(overlay_canvas.Width) - 16.0) / img_w, (float(overlay_canvas.Height) - 16.0) / img_h)
                ppf = (dist_px / max(fit, 1e-6)) / dist_ft
                txt_ppf.Text = "{0:.2f}".format(ppf)
                _save_cal_values(float(txt_ox.Text or 0), float(txt_oy.Text or 0), ppf)
        except Exception as ex:
            _log("2-Pt calibration error: " + str(ex))

    def _on_auto_align(sender, args):
        if not state["floorId"]:
            _log("Select an active floor before auto-aligning.")
            return
        try:
            _log("Auto-aligning origin against Level 1 exterior poché walls...")
            res = _backend_request(env, "POST", "/api/floors/{0}/auto-align".format(state["floorId"]), {})
            cal = res.get("calibration")
            if cal:
                state["calibration"] = cal
                txt_ox.Text = str(cal["originXPx"])
                txt_oy.Text = str(cal["originYPx"])
                txt_ppf.Text = str(cal["pixelsPerFoot"])
                state["imageWPx"] = cal.get("imageWPx") or state.get("imageWPx")
                state["imageHPx"] = cal.get("imageHPx") or state.get("imageHPx")
                state["approved"] = False
                _log("AUTO-ALIGN OK: " + str(res.get("summary") or ""))
                _update_gates()
                _redraw_canvas()
            else:
                _log("Auto-align returned no calibration: " + str(res.get("error") or res))
        except Exception as ex:
            _log("Auto-align failed: " + str(ex))

    overlay_canvas.MouseLeftButtonDown += _on_canvas_click
    btn_two_pt.Click += _on_two_pt
    btn_auto_align.Click += _on_auto_align

    def _on_interpret(sender, args):
        if not state["floorId"]:
            _log("Select an active floor before interpreting instructions.")
            return
        try:
            res = _backend_request(env, "POST", "/api/floors/{0}/interpret-instruction".format(state["floorId"]),
                                   {"instruction": prompt_box.Text})
            patch = res.get("patch") or []
            lines = ["Apply these parameter changes?"]
            for p in patch:
                lines.append("  {0}.{1}: {2} -> {3}".format(p.get("target"), p.get("parameter"), p.get("oldValue"), p.get("newValue")))
            ans = MessageBox.Show("\n".join(lines), "Confirm Parameter Patch (No Python Code)", MessageBoxButton.YesNo, MessageBoxImage.Question)
            if ans == MessageBoxResult.Yes:
                for p in patch:
                    if p.get("target") == "W1" and p.get("parameter") == "thicknessIn":
                        txt_w1.Text = str(p.get("newValue"))
                    elif p.get("target") == "C1" and p.get("parameter") == "widthIn":
                        txt_c1.Text = str(p.get("newValue"))
                    elif p.get("target") == "W2" and p.get("parameter") == "thicknessIn":
                        txt_w2.Text = str(p.get("newValue"))
                    elif p.get("parameter") == "sillIn":
                        txt_sill.Text = str(p.get("newValue"))
                _log("Applied confirmed JSON patch: " + json.dumps(patch))
            else:
                _log("Cancelled parameter patch — defaults unchanged.")
        except Exception as ex:
            _log("Instruction error: " + str(ex))

    prompt_btn.Click += _on_interpret

    def _on_load_fixture(sender, args):
        is_l2 = ("2" in str(state.get("floorName") or "")) or (float(state.get("levelElevationFt") or 0.0) > 0.1)
        fx_name = "level-2-plan.expected.json" if is_l2 else "ground-floor-plan.expected.json"
        img_name = "level-2-plan.jpg" if is_l2 else "ground-floor-plan.jpg"
        fx_path = _resolve_repo_or_app_file(env, os.path.join("tests", "fixtures", fx_name))
        img_path = _resolve_repo_or_app_file(env, os.path.join("tests", "fixtures", img_name))
        if not fx_path:
            _log("Fixture JSON not found (tests/fixtures/" + fx_name + ").")
            return
        with open(fx_path, "r") as f:
            ext = json.load(f)
        state["extraction"] = ext
        # Always switch underlay to the matching floor's fixture image
        if img_path:
            state["planPath"] = img_path
            iw, ih = _get_image_size(img_path)
            if iw > 0 and ih > 0:
                state["imageWPx"] = iw
                state["imageHPx"] = ih
        state["elements"] = extraction_to_elements(
            ext, float(txt_w1.Text or 10), float(txt_w2.Text or 5), float(txt_c1.Text or 10), float(txt_ht.Text or 10), keep_fixture_widths=True
        )
        # Check for potential blocking/duplicate walls and highlight in red on canvas
        pre = builder.prepare_floor_elements_for_build(state["elements"], existing_grids=ext.get("grids") or [], is_upper_floor=is_l2)
        blockages = pre.get("blockages") or []
        state["flaggedWallIds"] = set(b["wallId"].split("__S")[0] for b in blockages if b.get("wallId"))
        state["approved"] = False
        _log("Loaded fixture '{0}': {1} elements (upper={2}, pre-check: {3} footings synth, {4} walls sliced, {5} beams synth, {6} openings nudged, {7} blockage warnings).".format(
            fx_name, len(state["elements"]), is_l2, pre["stats"]["footingsSynth"], pre["stats"]["wallsSliced"],
            pre["stats"]["beamsSynth"], pre["stats"]["openingsAdjusted"], pre["stats"]["blockageWarnings"]))
        if blockages:
            for b in blockages:
                _log("  [RED BLOCKAGE] {0}: {1}".format(b["wallId"], b["reason"]))
        if not state["calibration"]:
            if is_l2:
                txt_ox.Text = "54"
                txt_oy.Text = "129.5"
                txt_ppf.Text = "16.5"
            else:
                txt_ox.Text = "14"
                txt_oy.Text = "164"
                txt_ppf.Text = "16.5"
        _update_gates()
        _redraw_canvas()

    def _on_extend_cols(sender, args):
        if not state["floorId"]:
            _log("Select an upper floor (e.g. Level 2) before extending exterior columns.")
            return
        try:
            res = _backend_request(env, "POST", "/api/floors/{0}/extend-columns-from-below".format(state["floorId"]), {})
            _log("EXTEND L1 EXTERIOR COLUMNS: extended={0}, alreadyPresent={1}, skippedInternalOrCanopy={2} ({3}), keptUpperInternal={4}".format(
                res.get("extendedExteriorCount", 0), res.get("alreadyPresentCount", 0),
                res.get("skippedInternalOrCanopyCount", 0), ", ".join(res.get("skippedLowerColumnIds") or []),
                res.get("keptUpperInternalCount", 0)))
            for w in (res.get("openingClearanceWarnings") or []):
                _log("  [CLEARANCE WARN] " + str(w))
            elems_res = _backend_request(env, "GET", "/api/floors/{0}/elements".format(state["floorId"]))
            if isinstance(elems_res, list):
                state["elements"] = elems_res
            state["approved"] = False
            _update_gates()
            _redraw_canvas()
        except Exception as ex:
            _log("Extend columns failed: " + str(ex))

    btn_load_fix.Click += _on_load_fixture
    btn_ext_cols.Click += _on_extend_cols

    def _on_approve(sender, args):
        if not state["calibration"] or not state["elements"]:
            _log("Calibration and extraction are both required before approval.")
            return
        state["approved"] = True
        if state["floorId"]:
            try:
                _backend_request(env, "POST", "/api/floors/{0}/approve".format(state["floorId"]), {})
            except Exception:
                pass
        _log("Approved {0} elements once for floor '{1}'. Build unlocked.".format(len(state["elements"]), state["floorName"]))
        _update_gates()

    btn_approve.Click += _on_approve

    def _on_build(sender, args):
        if not state["approved"]:
            _log("Approve coordinates once before building.")
            return
        raw_elems = list(state["elements"])
        raw_grids = (state.get("extraction") or {}).get("grids") or []
        floor_elev_ft = float(state.get("levelElevationFt") or 0.0)
        is_upper_floor = floor_elev_ft > 0.1 or ("2" in str(state.get("floorName") or ""))
        pre = builder.prepare_floor_elements_for_build(raw_elems, existing_grids=raw_grids, is_upper_floor=is_upper_floor)
        blockages = pre.get("blockages") or []
        if blockages:
            state["flaggedWallIds"] = set(b["wallId"].split("__S")[0] for b in blockages if b.get("wallId"))
            _redraw_canvas()
            msg_lines = ["Potential blocking / duplicate walls highlighted in RED:"]
            for b in blockages:
                msg_lines.append("  - {0}: {1}".format(b["wallId"], b["reason"]))
            msg_lines.append("")
            msg_lines.append("Click YES to DELETE these flagged wall(s) before building, or NO to KEEP them.")
            ans = MessageBox.Show("\n".join(msg_lines), "Confirm Blocking Wall Cleanup", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            if ans == MessageBoxResult.Yes:
                drop_ids = set(b["wallId"] for b in blockages)
                drop_src = set(b["wallId"].split("__S")[0] for b in blockages)
                elems = [e for e in pre["elements"] if e.get("id") not in drop_ids and ((e.get("geometry") or {}).get("sourceWallBfId") not in drop_src)]
                _log("User confirmed DELETE of {0} flagged blocking wall(s).".format(len(drop_ids)))
            else:
                elems = pre["elements"]
                _log("User chose KEEP for flagged wall(s).")
        else:
            elems = pre["elements"]

        st = pre["stats"]
        _log("Pre-build geometry: cols={0} (deduped={1}), footings={2}+{3} synth, walls={4}->{5} sliced, beams={6}+{7} synth (widthMatched={8}), openings_adjusted={9}, blockages={10}".format(
            st["columns"], st["columnsDeduped"], st["footingsOrig"], st["footingsSynth"],
            st["wallsOrig"], st["wallsSliced"], st["beamsOrig"], st["beamsSynth"],
            st["beamsWidthMatched"], st["openingsAdjusted"], st["blockageWarnings"]))

        # Component 7: Ambiguity guard before modifying Revit document
        ambs = builder.find_ambiguities(elems, min_confidence=0.80)
        if ambs:
            lines = ["Ambiguous / low-confidence elements found:"]
            for am in ambs[:12]:
                lines.append("  - {0} ({1}): {2}".format(am["sourceId"], am["field"], am["message"]))
            if len(ambs) > 12:
                lines.append("  ... (+{0} more)".format(len(ambs) - 12))
            lines.append("Proceed with build anyway? (NO cancels without modifying Revit.)")
            ans_amb = MessageBox.Show("\n".join(lines), "Ambiguity Guard — Confirm Parameters", MessageBoxButton.YesNo, MessageBoxImage.Question)
            if ans_amb != MessageBoxResult.Yes:
                _log("Build cancelled at ambiguity guard ({0} flagged).".format(len(ambs)))
                return

        floor_name = state["floorName"]
        floor_id_val = state["floorId"]
        floor_ht = float(txt_ht.Text or state.get("floorHeightFt") or 10.0)
        top_elev_ft = floor_elev_ft + floor_ht
        top_lvl_name = "Level {0}".format(int(round(top_elev_ft / max(floor_ht, 1.0))) + 1)
        env_dir = env.get("BEAMFORGE_DATA_DIR")
        grids_data = pre.get("grids") or raw_grids

        # Think-Before-Execute AI Pre-Flight Reasoning Gate (NEVER execute blindly!)
        if floor_id_val:
            try:
                _log("THINK-BEFORE-EXECUTE: running AI & structural reasoning plan before touching Revit...")
                plan_res = _backend_request(env, "POST", "/api/floors/{0}/plan-before-build".format(floor_id_val), {})
                for idx_step, step in enumerate(plan_res.get("thinkingSteps") or [], 1):
                    _log("  [THINK {0}] {1}".format(idx_step, step))
                if plan_res.get("readyToExecute") is False:
                    ans_plan = MessageBox.Show(
                        "AI Think-Before-Execute flagged issues before build:\n\n" +
                        "\n".join(["- " + str(w) for w in (plan_res.get("warnings") or [])[:10]]) +
                        "\n\nContinue building anyway? (NO stops cleanly before modifying Revit.)",
                        "Think-Before-Execute Warning", MessageBoxButton.YesNo, MessageBoxImage.Warning)
                    if ans_plan != MessageBoxResult.Yes:
                        _log("Build halted by Think-Before-Execute gate.")
                        return
            except Exception as ex_plan:
                _log("Think-Before-Execute skipped (backend unreachable): " + str(ex_plan))

        norm_pkg = builder.normalize_to_builder_json(
            elems, floor_name=floor_name, level_elev_ft=floor_elev_ft, floor_ht_ft=floor_ht,
            top_level_name=top_lvl_name, tof_level_name="Top of Footing", footing_top_offset_ft=-4.0,
            grids=grids_data,
        )

        state["cancelRequested"] = False
        btn_build.IsEnabled = False
        btn_cancel.IsEnabled = True
        prog.Value = 5
        _log("Queued build in Revit ExternalEvent context (normalized ft JSON v2.0, {0} datum grids)...".format(len(grids_data)))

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

        def _do_build(uiapp):
            try:
                uidoc = uiapp.ActiveUIDocument if uiapp is not None else None
                active_doc = uidoc.Document if uidoc is not None else doc
                if active_doc is None:
                    _log("No active Revit document.")
                    return
                plan_view = _find_floor_plan_view(active_doc)
                if plan_view is None:
                    _log("No valid FloorPlan view found for detail lines.")
                    return

                built_ids = []
                counts = {}

                # 1. Detail lines check layer (always in a valid 2D FloorPlan ViewPlan!)
                t_dl = Transaction(active_doc, "Beamforge: detail_lines")
                t_dl.Start()
                try:
                    shared_params.ensure_shared_parameters(active_doc, env_dir)
                    dl_res = detail_lines.create_detail_reference_layer(active_doc, plan_view, elems)
                    state["detailRefs"] = dl_res["refs"]
                    counts["detail_lines"] = len(dl_res["refs"])
                    _log("detail_lines: created {0} (bfRefParamSupported={1}, usedFallbackStyle={2})".format(
                        len(dl_res["refs"]), dl_res["bfRefParamSupported"], dl_res["usedFallbackStyle"]))
                    t_dl.Commit()
                    if floor_id_val and dl_res["refs"]:
                        try:
                            _backend_request(env, "POST", "/api/floors/{0}/detail-lines/refs".format(floor_id_val), {"refs": dl_res["refs"]})
                        except Exception:
                            pass
                except Exception as ex:
                    try:
                        if t_dl.HasStarted() and not t_dl.HasEnded():
                            t_dl.RollBack()
                    except Exception:
                        pass
                    _log("detail_lines FAILED: " + str(ex))
                prog.Value = 15

                # 2. Exterior shell (W1 + C1) — preNormalized=True (already sliced around columns, footings 100% on L1 only!)
                ext_elems = [e for e in elems if (e["category"] == "wall" and (e["geometry"].get("kind") == "external")) or e["category"] == "column"]
                job_ext = {
                    "jobId": uuid.uuid4().hex,
                    "floorName": floor_name,
                    "levelElevationFt": floor_elev_ft,
                    "floorHeightFt": floor_ht,
                    "topLevelName": top_lvl_name,
                    "topOfFootingLevelName": "Top of Footing",
                    "footingTopOffsetFt": -4.0,
                    "preNormalized": True,
                    "datum": norm_pkg.get("datum"),
                    "footprintPoly": pre.get("footprintPoly") or [],
                    "centroid": pre.get("centroid"),
                    "transactionOrder": ["columns", "walls"],
                    "elements": ext_elems,
                    "contextElements": elems,
                    "createAnnotations": False,
                }
                res_ext = builder.execute_job(active_doc, env, job_ext)
                ds = res_ext.get("datumStats") or {}
                if ds.get("levelsCreated") or ds.get("gridsCreated"):
                    _log("datum init: levelsCreated={0}, gridsCreated={1} (BF_ID tagged)".format(
                        ds.get("levelsCreated", 0), ds.get("gridsCreated", 0)))
                for o in (res_ext.get("outcomes") or []):
                    built_ids.append(o["bfId"])
                ext_errs = res_ext.get("errors") or []
                counts["exterior_shell"] = len(res_ext.get("outcomes") or [])
                _log("exterior_shell (W1+C1): new={0} updated={1} skipped={2} invalid={3}, extWallsFlipped={4}".format(
                    res_ext.get("newCount", 0), res_ext.get("updatedCount", 0),
                    res_ext.get("skippedCount", 0), res_ext.get("invalidCount", 0),
                    res_ext.get("extWallsFlipped", 0)))
                for wd in (res_ext.get("wallDiag") or [])[:5]:
                    _log("  [wall diag] " + str(wd))
                for err in ext_errs[:5]:
                    _log("  [ext err] {0}: {1}".format(err.get("bfId"), err.get("message")))
                prog.Value = 40

                # 3. Exterior Verify Gate — halt before W2 interior if failed!
                gate = builder.check_exterior_verify_gate(built_ids, elems)
                if not gate["ok"]:
                    _log("VERIFY GATE FAILED — stopping before W2 interior. Missing: " + str(gate["missingExteriorOrColumns"]))
                    return
                _log("verify_gate: PASS (all W1 + C1 verified before W2)")

                if state["cancelRequested"]:
                    _log("Build cancelled after verify gate.")
                    return

                # 4. Remaining sequence: F1 (L1 only), B1 (full grid!), W2, S1, stair, D/WIN
                rem_elems = [e for e in elems if e not in ext_elems]
                rem_order = ["beams", "walls", "slabs", "stairs", "openings"] if is_upper_floor else ["foundation", "beams", "walls", "slabs", "stairs", "openings"]
                job_rem = {
                    "jobId": uuid.uuid4().hex,
                    "floorName": floor_name,
                    "levelElevationFt": floor_elev_ft,
                    "floorHeightFt": floor_ht,
                    "topLevelName": top_lvl_name,
                    "topOfFootingLevelName": "Top of Footing",
                    "footingTopOffsetFt": -4.0,
                    "preNormalized": True,
                    "footprintPoly": pre.get("footprintPoly") or [],
                    "centroid": pre.get("centroid"),
                    "transactionOrder": rem_order,
                    "elements": rem_elems,
                    "contextElements": elems,
                    "createAnnotations": False,
                }
                res_rem = builder.execute_job(active_doc, env, job_rem)
                for o in (res_rem.get("outcomes") or []):
                    built_ids.append(o["bfId"])
                rem_errs = res_rem.get("errors") or []
                _log("remaining groups (F1/B1/W2/S1/stair/D/WIN): new={0} updated={1} skipped={2} invalid={3}, extOpeningsFlipped={4}".format(
                    res_rem.get("newCount", 0), res_rem.get("updatedCount", 0),
                    res_rem.get("skippedCount", 0), res_rem.get("invalidCount", 0),
                    res_rem.get("extOpeningsFlipped", 0)))
                for err in rem_errs[:10]:
                    _log("  [rem err] {0} ({1}): {2}".format(err.get("bfId"), err.get("group"), err.get("message")))
                prog.Value = 90

                # 5. Genuine live Revit read-back compare by BF_ID (never list-vs-list!)
                rb = builder.readback_from_revit_doc(active_doc, elems)
                _log("READ-BACK COMPARE (live doc): ok={0}, queried={1}/{2}, mismatches={3}".format(
                    rb["ok"], rb.get("queriedCount", 0), len(elems), len(rb["mismatches"])))

                # 6. Persisted JSON import log summary table
                tot_new = int(res_ext.get("newCount", 0)) + int(res_rem.get("newCount", 0))
                tot_upd = int(res_ext.get("updatedCount", 0)) + int(res_rem.get("updatedCount", 0))
                tot_skp = int(res_ext.get("skippedCount", 0)) + int(res_rem.get("skippedCount", 0))
                tot_inv = int(res_ext.get("invalidCount", 0)) + int(res_rem.get("invalidCount", 0))
                skp_ids = list(res_ext.get("skippedIds") or []) + list(res_rem.get("skippedIds") or [])
                all_errs = list(ext_errs) + list(rem_errs)
                summary = {
                    "floorId": floor_id_val,
                    "floorName": floor_name,
                    "newCount": tot_new,
                    "updatedCount": tot_upd,
                    "skippedCount": tot_skp,
                    "invalidCount": tot_inv,
                    "skippedIds": skp_ids,
                    "errors": all_errs,
                    "datumStats": res_ext.get("datumStats") or {},
                    "readbackOk": rb["ok"],
                    "readbackMismatches": len(rb["mismatches"]),
                    "records": (res_ext.get("outcomes") or []) + (res_rem.get("outcomes") or []),
                }
                log_path = builder.write_import_log(env, summary, floor_name=floor_name)
                _log("SUMMARY TABLE: new={0} updated={1} skipped={2} invalid={3} | import log: {4}".format(
                    tot_new, tot_upd, tot_skp, tot_inv, log_path))
                prog.Value = 100
            except Exception as ex:
                _log("BUILD ERROR: " + str(ex))
            finally:
                btn_cancel.IsEnabled = False
                _update_gates()

        _run_in_revit(_do_build)

    btn_build.Click += _on_build

    def _on_toggle_refs(sender, args):
        _redraw_canvas()
        if not state["detailRefs"]:
            return
        ids = [r["elementId"] for r in state["detailRefs"]]
        vis = bool(chk_refs.IsChecked)

        def _do_toggle(uiapp):
            uidoc = uiapp.ActiveUIDocument if uiapp is not None else None
            active_doc = uidoc.Document if uidoc is not None else doc
            if active_doc is None or active_doc.ActiveView is None:
                return
            t = Transaction(active_doc, "Beamforge: toggle detail lines")
            t.Start()
            try:
                cnt = detail_lines.set_detail_lines_visibility(active_doc, active_doc.ActiveView, ids, vis)
                t.Commit()
                _log("Detail lines visibility={0} ({1} elements)".format(vis, cnt))
            except Exception as ex:
                try:
                    if t.HasStarted() and not t.HasEnded():
                        t.RollBack()
                except Exception:
                    pass
                _log("Toggle detail lines failed: " + str(ex))

        _run_in_revit(_do_toggle)

    chk_refs.Click += _on_toggle_refs

    def _on_del_refs(sender, args):
        ids = [r["elementId"] for r in state["detailRefs"]]
        cnt = len(ids)
        if cnt == 0:
            _log("No Beamforge detail lines tracked for deletion.")
            return
        ans = MessageBox.Show(
            "Delete EXACTLY {0} Beamforge detail line(s) from the active view?".format(cnt),
            "Confirm Detail Line Deletion",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
        )
        if ans != MessageBoxResult.Yes:
            _log("Cancelled detail-line deletion.")
            return

        def _do_delete(uiapp):
            uidoc = uiapp.ActiveUIDocument if uiapp is not None else None
            active_doc = uidoc.Document if uidoc is not None else doc
            if active_doc is None:
                return
            t = Transaction(active_doc, "Beamforge: delete detail lines")
            t.Start()
            try:
                deleted = detail_lines.delete_detail_lines_confirmed(active_doc, ids, cnt, True)
                t.Commit()
                state["detailRefs"] = []
                _log("Deleted {0} detail line(s).".format(deleted))
            except Exception as ex:
                try:
                    if t.HasStarted() and not t.HasEnded():
                        t.RollBack()
                except Exception:
                    pass
                _log("Delete detail lines failed: " + str(ex))

        _run_in_revit(_do_delete)

    btn_del_refs.Click += _on_del_refs

    def _on_cancel(sender, args):
        state["cancelRequested"] = True
        if state["runId"]:
            try:
                _backend_request(env, "POST", "/api/runs/{0}/cancel".format(state["runId"]))
            except Exception:
                pass
        _log("Cancel requested.")

    btn_cancel.Click += _on_cancel

    win.Content = scroller
    _check_health_and_load()
    win.Show()
    return win
