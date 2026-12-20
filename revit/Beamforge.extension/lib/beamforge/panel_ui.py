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
        CornerRadius,
        FontWeights,
        HorizontalAlignment,
        MessageBox,
        MessageBoxButton,
        MessageBoxImage,
        MessageBoxResult,
        TextWrapping,
        Thickness,
        VerticalAlignment,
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
        Grid,
        Image as WpfImage,
        Orientation,
        ProgressBar,
        ScrollBarVisibility,
        ScrollViewer,
        StackPanel,
        TextBlock,
        TextBox,
    )
    from System.Windows.Media import Brushes, Color, SolidColorBrush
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


def _guess_mime_type(file_path):
    ext = os.path.splitext(file_path or "")[1].lower()
    if ext in (".jpg", ".jpeg"):
        return "image/jpeg"
    if ext == ".png":
        return "image/png"
    if ext == ".webp":
        return "image/webp"
    if ext == ".bmp":
        return "image/bmp"
    if ext == ".pdf":
        return "application/pdf"
    if ext == ".dxf":
        return "image/vnd.dxf"
    if ext == ".dwg":
        return "application/acad"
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
        "busy": False,
        "busyStart": None,
        "currentStep": 1,
        "builtDone": False,
        "phaseIndex": -1,
    }

    import time as _time

    def _brush(r, g, b):
        return SolidColorBrush(Color.FromRgb(r, g, b))

    _C_BLUE_BG = _brush(232, 242, 255)
    _C_BLUE_BD = _brush(37, 99, 235)
    _C_BLUE_FG = _brush(29, 78, 216)
    _C_GREEN_BG = _brush(232, 248, 238)
    _C_GREEN_BD = _brush(22, 163, 74)
    _C_GREEN_FG = _brush(21, 128, 61)
    _C_GRAY_BG = _brush(245, 247, 250)
    _C_GRAY_BD = _brush(203, 213, 225)
    _C_GRAY_FG = _brush(100, 116, 139)
    _C_RED_BG = _brush(254, 236, 236)
    _C_RED_BD = _brush(220, 38, 38)
    _C_RED_FG = _brush(185, 28, 28)
    _C_AMBER_BG = _brush(254, 245, 224)
    _C_AMBER_BD = _brush(217, 119, 6)
    _C_AMBER_FG = _brush(146, 64, 14)

    def _make_step_card(title_text):
        card = Border()
        card.CornerRadius = CornerRadius(5)
        card.BorderThickness = Thickness(1.5)
        card.BorderBrush = _C_GRAY_BD
        card.Background = _C_GRAY_BG
        card.Padding = Thickness(8, 5, 8, 5)
        card.Margin = Thickness(0, 0, 0, 5)
        inner = StackPanel()
        hdr_txt = TextBlock()
        hdr_txt.Text = title_text
        hdr_txt.FontWeight = FontWeights.SemiBold
        hdr_txt.FontSize = 11.5
        hdr_txt.Foreground = _C_GRAY_FG
        hdr_txt.Margin = Thickness(0, 0, 0, 4)
        inner.Children.Add(hdr_txt)
        card.Child = inner
        return card, inner, hdr_txt

    win = Window()
    win.Title = "Beamforge — Revit 2024 Guided 4-Step Structure Panel"
    win.Width = 1020
    win.Height = 860

    scroller = ScrollViewer()
    root = StackPanel()
    root.Margin = Thickness(10)
    scroller.Content = root

    def _log(msg):
        log_box.AppendText(msg + "\n")
        log_box.ScrollToEnd()

    # Header & Backend Health
    hdr = DockPanel()
    hdr.Margin = Thickness(0, 0, 0, 6)
    health_lbl = _label("Backend: checking...")
    health_lbl.FontWeight = FontWeights.SemiBold
    btn_start_backend = _btn("Start Backend")
    btn_refresh = _btn("Refresh")
    btn_reset_flow = _btn("Start Over / Next Floor")
    btn_reset_flow.Margin = Thickness(12, 0, 0, 0)
    left_hdr = StackPanel()
    left_hdr.Orientation = Orientation.Horizontal
    left_hdr.Children.Add(health_lbl)
    left_hdr.Children.Add(btn_start_backend)
    left_hdr.Children.Add(btn_refresh)
    left_hdr.Children.Add(btn_reset_flow)
    hdr.Children.Add(left_hdr)
    root.Children.Add(hdr)

    # Compact AI Team Status Row (Gemini, Groq, Z.ai, OpenRouter, Cloudflare, SambaNova, Laya — real health)
    team_row = StackPanel()
    team_row.Orientation = Orientation.Horizontal
    team_row.Margin = Thickness(0, 0, 0, 6)
    team_title = TextBlock()
    team_title.Text = "AI Team:"
    team_title.FontSize = 11.0
    team_title.FontWeight = FontWeights.SemiBold
    team_title.VerticalAlignment = VerticalAlignment.Center
    team_title.Margin = Thickness(0, 0, 6, 0)
    team_row.Children.Add(team_title)
    agent_chips = {}
    for ag_key, ag_label in (("gemini", "Gemini"), ("groq", "Groq"), ("zai", "Z.ai"), ("openrouter", "OpenRouter"), ("cloudflare", "Cloudflare"), ("sambanova", "SambaNova"), ("laya", "Laya")):
        cb = Border()
        cb.CornerRadius = CornerRadius(3)
        cb.BorderThickness = Thickness(1)
        cb.BorderBrush = Brushes.LightGray
        cb.Background = Brushes.WhiteSmoke
        cb.Padding = Thickness(6, 2, 6, 2)
        cb.Margin = Thickness(0, 0, 4, 0)
        ct = TextBlock()
        ct.Text = ag_label + ": ..."
        ct.FontSize = 10.5
        ct.FontWeight = FontWeights.SemiBold
        cb.Child = ct
        team_row.Children.Add(cb)
        agent_chips[ag_key] = (cb, ct, ag_label)
    adv_note = TextBlock()
    adv_note.Text = "  (Visual review: advisory only)"
    adv_note.FontSize = 10.0
    adv_note.Foreground = Brushes.DimGray
    adv_note.VerticalAlignment = VerticalAlignment.Center
    team_row.Children.Add(adv_note)
    root.Children.Add(team_row)

    # Visual 4-Step Progress Stepper Bar
    stepper_bar = Grid()
    stepper_bar.Margin = Thickness(0, 0, 0, 6)
    step_labels = ("1. Plan", "2. Align & Columns", "3. Approve Overlay", "4. Build in Revit")
    step_chips = []
    step_chip_txts = []
    for i, sl in enumerate(step_labels):
        stepper_bar.ColumnDefinitions.Add(ColumnDefinition())
        chip = Border()
        chip.CornerRadius = CornerRadius(4)
        chip.BorderThickness = Thickness(1.5)
        chip.Margin = Thickness(0 if i == 0 else 4, 0, 0, 0)
        chip.Padding = Thickness(6, 4, 6, 4)
        txt = TextBlock()
        txt.Text = sl
        txt.FontSize = 11.5
        txt.FontWeight = FontWeights.SemiBold
        txt.HorizontalAlignment = HorizontalAlignment.Center
        chip.Child = txt
        Grid.SetColumn(chip, i)
        stepper_bar.Children.Add(chip)
        step_chips.append(chip)
        step_chip_txts.append(txt)
    root.Children.Add(stepper_bar)

    # STEP 1 CARD — Select Floor & Load Plan
    step1_card, step1_inner, step1_hdr = _make_step_card("STEP 1 — Select Floor & Load Plan")
    pf_row = StackPanel()
    pf_row.Orientation = Orientation.Horizontal
    cmb_proj = ComboBox()
    cmb_proj.Width = 200
    cmb_proj.Margin = Thickness(0, 0, 8, 0)
    cmb_floor = ComboBox()
    cmb_floor.Width = 170
    cmb_floor.Margin = Thickness(0, 0, 8, 0)
    btn_new_proj = _btn("+ Project")
    btn_new_floor = _btn("+ Floor")
    btn_upload = _btn("Upload & Analyze Plan")
    btn_load_fix = _btn("Load Demo")
    btn_auto_run = _btn("Auto-Run")
    btn_auto_run.ToolTip = "Runs Upload/Analyze -> Align/Extend -> single confirm gate -> Think & Build in one click."
    btn_learn_folder = _btn("Learn Folder")
    btn_learn_folder.ToolTip = "Select a local study folder (PDFs, images, DXF/DWG, exported .rfa) to ingest read-only for self-learning."
    pf_row.Children.Add(_label("Project:"))
    pf_row.Children.Add(cmb_proj)
    pf_row.Children.Add(_label("Floor:"))
    pf_row.Children.Add(cmb_floor)
    pf_row.Children.Add(btn_new_proj)
    pf_row.Children.Add(btn_new_floor)
    pf_row.Children.Add(btn_upload)
    pf_row.Children.Add(btn_load_fix)
    pf_row.Children.Add(btn_auto_run)
    pf_row.Children.Add(btn_learn_folder)
    step1_inner.Children.Add(pf_row)
    root.Children.Add(step1_card)

    # STEP 2 CARD — Align Origin & Upper-Floor Column Extension
    step2_card, step2_inner, step2_hdr = _make_step_card("STEP 2 — Align Origin & Extend Exterior Columns (Level 2+)")
    cal_row = StackPanel()
    cal_row.Orientation = Orientation.Horizontal
    txt_ox = TextBox(); txt_ox.Width = 54; txt_ox.Margin = Thickness(0, 0, 5, 0)
    txt_oy = TextBox(); txt_oy.Width = 54; txt_oy.Margin = Thickness(0, 0, 5, 0)
    txt_ppf = TextBox(); txt_ppf.Width = 54; txt_ppf.Margin = Thickness(0, 0, 6, 0)
    btn_save_cal = _btn("Save Origin")
    btn_two_pt = _btn("2-Pt Scale")
    btn_auto_align = _btn("Align to L1")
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
    step2_inner.Children.Add(cal_row)
    cal_status = TextBlock()
    cal_status.Text = "Waiting for Step 1 (Load or analyze a floor plan first)."
    cal_status.Foreground = _C_GRAY_FG
    cal_status.FontSize = 11
    cal_status.Margin = Thickness(0, 3, 0, 0)
    step2_inner.Children.Add(cal_status)
    root.Children.Add(step2_card)

    # STEP 3 & 4 SIDE-BY-SIDE CARDS — Explicit Approve -> Think & Build (forward-only!)
    s34_grid = Grid()
    s34_grid.Margin = Thickness(0, 0, 0, 5)
    s34_grid.ColumnDefinitions.Add(ColumnDefinition())
    s34_grid.ColumnDefinitions.Add(ColumnDefinition())

    step3_card, step3_inner, step3_hdr = _make_step_card("STEP 3 — Inspect Overlay & Approve Once")
    step3_card.Margin = Thickness(0, 0, 4, 0)
    s3_row = StackPanel()
    s3_row.Orientation = Orientation.Horizontal
    btn_approve = _btn("Approve Overlay")
    btn_approve.IsEnabled = False
    lbl_summary = _label("No plan loaded yet.", margin_right=6)
    lbl_summary.FontSize = 11
    lbl_summary.Foreground = _C_GRAY_FG
    s3_row.Children.Add(btn_approve)
    s3_row.Children.Add(lbl_summary)
    step3_inner.Children.Add(s3_row)
    Grid.SetColumn(step3_card, 0)
    s34_grid.Children.Add(step3_card)

    step4_card, step4_inner, step4_hdr = _make_step_card("STEP 4 — Think & Build in Revit 2024")
    step4_card.Margin = Thickness(4, 0, 0, 0)
    s4_row = StackPanel()
    s4_row.Orientation = Orientation.Horizontal
    btn_build = _btn("Think & Build in Revit")
    btn_build.IsEnabled = False
    btn_cancel = _btn("Cancel Active Run")
    btn_cancel.IsEnabled = False
    lbl_build_hint = _label("Locked until Step 3 approved.", margin_right=4)
    lbl_build_hint.FontSize = 11
    lbl_build_hint.Foreground = _C_GRAY_FG
    s4_row.Children.Add(btn_build)
    s4_row.Children.Add(btn_cancel)
    s4_row.Children.Add(lbl_build_hint)
    step4_inner.Children.Add(s4_row)
    Grid.SetColumn(step4_card, 1)
    s34_grid.Children.Add(step4_card)
    root.Children.Add(s34_grid)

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
    overlay_canvas.Width = 960
    overlay_canvas.Height = 360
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

    # Detailed 6-Phase Progress Card
    prog_card = Border()
    prog_card.CornerRadius = CornerRadius(5)
    prog_card.BorderThickness = Thickness(1)
    prog_card.BorderBrush = _C_GRAY_BD
    prog_card.Background = Brushes.White
    prog_card.Padding = Thickness(8, 6, 8, 6)
    prog_card.Margin = Thickness(0, 6, 0, 4)
    prog_stack = StackPanel()
    prog_hdr = DockPanel()
    prog_hdr.Margin = Thickness(0, 0, 0, 3)
    lbl_prog_pct = TextBlock()
    lbl_prog_pct.Text = "0%  ·  00:00"
    lbl_prog_pct.FontWeight = FontWeights.Bold
    lbl_prog_pct.FontSize = 11.5
    lbl_prog_pct.Foreground = _C_GRAY_FG
    DockPanel.SetDock(lbl_prog_pct, Dock.Right)
    lbl_prog_stage = TextBlock()
    lbl_prog_stage.Text = "Idle — ready for Step 1 (Upload & Analyze Plan or Load Demo)."
    lbl_prog_stage.FontSize = 11.5
    lbl_prog_stage.FontWeight = FontWeights.SemiBold
    lbl_prog_stage.Foreground = _C_GRAY_FG
    prog_hdr.Children.Add(lbl_prog_pct)
    prog_hdr.Children.Add(lbl_prog_stage)
    prog_stack.Children.Add(prog_hdr)

    prog = ProgressBar()
    prog.Height = 16
    prog.Minimum = 0
    prog.Maximum = 100
    prog.Foreground = _C_BLUE_BD
    prog.Margin = Thickness(0, 0, 0, 4)
    prog_stack.Children.Add(prog)

    phase_names = ("Plan", "Align", "Think", "Shell W1+C1", "Interior+Openings", "Read-Back")
    phase_grid = Grid()
    phase_chips = []
    phase_txts = []
    for i, pname in enumerate(phase_names):
        phase_grid.ColumnDefinitions.Add(ColumnDefinition())
        pc = Border()
        pc.CornerRadius = CornerRadius(3)
        pc.BorderThickness = Thickness(1)
        pc.BorderBrush = _C_GRAY_BD
        pc.Background = _C_GRAY_BG
        pc.Margin = Thickness(0 if i == 0 else 3, 0, 0, 0)
        pc.Padding = Thickness(4, 2, 4, 2)
        pt = TextBlock()
        pt.Text = pname
        pt.FontSize = 10.2
        pt.Foreground = _C_GRAY_FG
        pt.HorizontalAlignment = HorizontalAlignment.Center
        pc.Child = pt
        Grid.SetColumn(pc, i)
        phase_grid.Children.Add(pc)
        phase_chips.append(pc)
        phase_txts.append(pt)
    prog_stack.Children.Add(phase_grid)
    prog_card.Child = prog_stack
    root.Children.Add(prog_card)

    # Footer — Defaults, Confirmable JSON Instruction Patch & Check Layer Toggle
    inputs = StackPanel()
    inputs.Orientation = Orientation.Horizontal
    inputs.Margin = Thickness(0, 2, 0, 4)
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
    inst_row.Margin = Thickness(0, 0, 0, 5)
    prompt_box = TextBox(); prompt_box.Width = 560; prompt_box.Margin = Thickness(0, 0, 8, 0)
    prompt_btn = _btn("Apply Instruction Patch")
    inst_row.Children.Add(_label("Override:"))
    inst_row.Children.Add(prompt_box)
    inst_row.Children.Add(prompt_btn)
    root.Children.Add(inst_row)

    log_box = TextBox()
    log_box.Height = 135
    log_box.IsReadOnly = True
    log_box.TextWrapping = TextWrapping.Wrap
    log_box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    root.Children.Add(log_box)

    def _style_chip(chip, txt, state_name, label_override=None):
        if label_override is not None:
            txt.Text = label_override
        if state_name == "done":
            chip.Background = _C_GREEN_BG; chip.BorderBrush = _C_GREEN_BD; txt.Foreground = _C_GREEN_FG
        elif state_name == "active":
            chip.Background = _C_BLUE_BG; chip.BorderBrush = _C_BLUE_BD; txt.Foreground = _C_BLUE_FG
        elif state_name == "error":
            chip.Background = _C_RED_BG; chip.BorderBrush = _C_RED_BD; txt.Foreground = _C_RED_FG
        elif state_name == "warn":
            chip.Background = _C_AMBER_BG; chip.BorderBrush = _C_AMBER_BD; txt.Foreground = _C_AMBER_FG
        else:
            chip.Background = _C_GRAY_BG; chip.BorderBrush = _C_GRAY_BD; txt.Foreground = _C_GRAY_FG

    def _set_progress(pct, stage_text, active_phase=-1, status="running"):
        if state.get("busyStart") is None and status == "running":
            state["busyStart"] = _time.time()
        elapsed = int(max(0, _time.time() - state["busyStart"])) if state.get("busyStart") else 0
        mm, ss = divmod(elapsed, 60)
        p_int = int(max(0, min(100, round(float(pct)))))
        prog.Value = p_int
        lbl_prog_pct.Text = "{0}%  ·  {1:02d}:{2:02d}".format(p_int, mm, ss)
        lbl_prog_stage.Text = stage_text
        if status == "done":
            prog.Foreground = _C_GREEN_BD; lbl_prog_stage.Foreground = _C_GREEN_FG; lbl_prog_pct.Foreground = _C_GREEN_FG
        elif status == "error":
            prog.Foreground = _C_RED_BD; lbl_prog_stage.Foreground = _C_RED_FG; lbl_prog_pct.Foreground = _C_RED_FG
        elif status == "cancelled":
            prog.Foreground = _C_AMBER_BD; lbl_prog_stage.Foreground = _C_AMBER_FG; lbl_prog_pct.Foreground = _C_AMBER_FG
        else:
            prog.Foreground = _C_BLUE_BD; lbl_prog_stage.Foreground = _C_BLUE_FG; lbl_prog_pct.Foreground = _C_BLUE_FG
        for i, pname in enumerate(phase_names):
            if status == "done":
                _style_chip(phase_chips[i], phase_txts[i], "done", "✓ " + pname)
            elif i < active_phase:
                _style_chip(phase_chips[i], phase_txts[i], "done", "✓ " + pname)
            elif i == active_phase:
                kind = "error" if status == "error" else ("warn" if status == "cancelled" else "active")
                prefix = "× " if status == "error" else ("● " if status == "running" else "")
                _style_chip(phase_chips[i], phase_txts[i], kind, prefix + pname)
            else:
                _style_chip(phase_chips[i], phase_txts[i], "idle", pname)

    def _update_gates():
        busy = bool(state.get("busy"))
        calibrated = state["calibration"] is not None
        has_ext = bool(state["elements"])
        approved = bool(state["approved"])
        built_done = bool(state.get("builtDone"))
        is_upper = float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or ""))

        # Compute forward-only wizard step (1..4)
        if built_done or approved:
            step = 4
        elif calibrated and has_ext:
            step = 3
        elif has_ext:
            step = 2
        else:
            step = 1
        state["currentStep"] = step

        # Update top stepper chips
        for i, sl in enumerate(step_labels):
            snum = i + 1
            if built_done or snum < step:
                _style_chip(step_chips[i], step_chip_txts[i], "done", "✓ " + sl)
            elif snum == step:
                _style_chip(step_chips[i], step_chip_txts[i], "active", "● " + sl)
            else:
                _style_chip(step_chips[i], step_chip_txts[i], "idle", sl)

        # Highlight active step card border/header
        cards = (
            (1, step1_card, step1_hdr),
            (2, step2_card, step2_hdr),
            (3, step3_card, step3_hdr),
            (4, step4_card, step4_hdr),
        )
        for snum, card, hdr_txt in cards:
            if built_done or snum < step:
                card.BorderBrush = _C_GREEN_BD; card.Background = _C_GREEN_BG; hdr_txt.Foreground = _C_GREEN_FG
            elif snum == step:
                card.BorderBrush = _C_BLUE_BD; card.Background = _C_BLUE_BG; hdr_txt.Foreground = _C_BLUE_FG
            else:
                card.BorderBrush = _C_GRAY_BD; card.Background = _C_GRAY_BG; hdr_txt.Foreground = _C_GRAY_FG

        # STRICT forward-only + busy lock: never let user press previous step while approved or running!
        lock_prev = busy or approved
        cmb_proj.IsEnabled = not busy
        cmb_floor.IsEnabled = not busy
        btn_new_proj.IsEnabled = not busy
        btn_new_floor.IsEnabled = not busy
        btn_refresh.IsEnabled = not busy
        btn_start_backend.IsEnabled = not busy
        btn_reset_flow.IsEnabled = not busy
        btn_upload.IsEnabled = not lock_prev
        btn_load_fix.IsEnabled = not lock_prev

        txt_ox.IsEnabled = (not lock_prev) and has_ext
        txt_oy.IsEnabled = (not lock_prev) and has_ext
        txt_ppf.IsEnabled = (not lock_prev) and has_ext
        btn_save_cal.IsEnabled = (not lock_prev) and has_ext
        btn_two_pt.IsEnabled = (not lock_prev) and has_ext
        btn_auto_align.IsEnabled = (not lock_prev) and has_ext and is_upper
        btn_ext_cols.IsEnabled = (not lock_prev) and has_ext and is_upper

        btn_approve.IsEnabled = (not busy) and calibrated and has_ext and (not approved)
        btn_build.IsEnabled = (not busy) and calibrated and has_ext and approved and (not built_done)
        btn_cancel.IsEnabled = busy

        if has_ext:
            w_cnt = len([e for e in state["elements"] if e.get("category") == "wall"])
            c_cnt = len([e for e in state["elements"] if e.get("category") == "column"])
            o_cnt = len([e for e in state["elements"] if e.get("category") in ("door", "window")])
            lbl_summary.Text = "{0} walls · {1} cols · {2} openings".format(w_cnt, c_cnt, o_cnt)
        else:
            lbl_summary.Text = "No plan loaded yet."

        if approved and not built_done:
            lbl_build_hint.Text = "Ready — click Think & Build."
            lbl_build_hint.Foreground = _C_BLUE_FG
        elif built_done:
            lbl_build_hint.Text = "Built — use Start Over / Next Floor."
            lbl_build_hint.Foreground = _C_GREEN_FG
        else:
            lbl_build_hint.Text = "Locked until Step 3 approved."
            lbl_build_hint.Foreground = _C_GRAY_FG

        if calibrated:
            c = state["calibration"]
            cal_status.Text = "Origin locked: ({0:g}, {1:g}) px @ {2:g} px/ft{3}".format(
                c["originXPx"], c["originYPx"], c["pixelsPerFoot"],
                "  (Steps 1-2 locked after approval)" if approved else "  — proceed to Step 3.")
            cal_status.Foreground = _C_GREEN_FG
        elif has_ext:
            cal_status.Text = "Step 2 REQUIRED: click 'Save Origin', '2-Pt Scale', or 'Align to L1'."
            cal_status.Foreground = Brushes.Firebrick
        else:
            cal_status.Text = "Waiting for Step 1 (Upload & Analyze Plan or Load Demo)."
            cal_status.Foreground = _C_GRAY_FG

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

    def _set_agent_chip(ag_key, status_txt):
        tup = agent_chips.get(ag_key)
        if not tup:
            return
        cb, ct, ag_label = tup
        ct.Text = "{0}: {1}".format(ag_label, status_txt)
        if status_txt == "PASS":
            cb.Background = Brushes.Honeydew
            cb.BorderBrush = Brushes.SeaGreen
            ct.Foreground = Brushes.DarkGreen
        elif status_txt in ("DEGRADED", "READY"):
            cb.Background = Brushes.LightGoldenrodYellow
            cb.BorderBrush = Brushes.Goldenrod
            ct.Foreground = Brushes.DarkGoldenrod
        elif status_txt in ("DISABLED", "ERROR"):
            cb.Background = Brushes.MistyRose
            cb.BorderBrush = Brushes.IndianRed
            ct.Foreground = Brushes.Firebrick
        else:
            cb.Background = Brushes.WhiteSmoke
            cb.BorderBrush = Brushes.Silver
            ct.Foreground = Brushes.DimGray

    def _refresh_team_status():
        try:
            info = _backend_request(env, "GET", "/api/ai/providers", timeout_sec=4)
            by_name = dict((p.get("name", "").lower(), p) for p in (info.get("providers") or []))
            blocked = set(x.lower() for x in (info.get("blockedProviders") or []))
            for ag_key in ("gemini", "groq", "zai", "openrouter", "cloudflare", "sambanova"):
                p = by_name.get(ag_key)
                if ag_key in blocked:
                    _set_agent_chip(ag_key, "DISABLED")
                elif p:
                    hs = str(p.get("healthStatus") or "").upper()
                    if not hs:
                        hs = "READY" if p.get("configured") else "OFFLINE"
                    _set_agent_chip(ag_key, hs)
                    tip = "model={0} last={1} {2}ms".format(p.get("model") or "", p.get("lastStatus") or "unknown", p.get("lastLatencyMs") or 0)
                    if p.get("lastError"):
                        tip += " err=" + str(p.get("lastError"))[:80]
                    try:
                        agent_chips[ag_key][0].ToolTip = tip
                    except Exception:
                        pass
                else:
                    _set_agent_chip(ag_key, "OFFLINE")
            # Laya sidecar probe (quick, non-blocking fallback)
            laya_url = (info.get("layaBaseUrl") or "http://127.0.0.1:8791").rstrip("/")
            try:
                _resp_laya = urllib2.urlopen(laya_url + "/health", timeout=1.5)
                _resp_laya.read()
                _set_agent_chip("laya", "PASS")
            except Exception:
                _set_agent_chip("laya", "OFFLINE")
        except Exception:
            for ag_key in ("gemini", "groq", "zai", "openrouter", "cloudflare", "sambanova", "laya"):
                _set_agent_chip(ag_key, "OFFLINE")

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
            _refresh_team_status()
        except Exception as ex:
            health_lbl.Text = "Backend OFFLINE"
            health_lbl.Foreground = Brushes.Firebrick
            for ag_key in ("gemini", "groq", "zai", "openrouter", "cloudflare", "sambanova", "laya"):
                _set_agent_chip(ag_key, "OFFLINE")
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
            state["builtDone"] = False
            state["busyStart"] = None
            state["imageWPx"] = 0
            state["imageHPx"] = 0
            _set_progress(0, "Idle — Step 1 ready for '{0}'.".format(state["floorName"]), active_phase=-1, status="running")
            _log("Selected floor: {0} (elev={1:g} ft, id={2}) — cleared previous floor overlay.".format(
                state["floorName"], state["levelElevationFt"], state["floorId"]))
            _load_calibration_from_backend()

    cmb_proj.SelectionChanged += _on_proj_changed
    cmb_floor.SelectionChanged += _on_floor_changed
    btn_refresh.Click += lambda s, a: _check_health_and_load()

    def _on_start_backend(sender, args):
        import time
        ok, msg = _start_backend_process(env)
        _log(msg)
        if ok:
            # Wait briefly for Kestrel to bind 127.0.0.1:8765 before probing
            for _ in range(10):
                try:
                    _backend_request(env, "GET", "/api/projects", timeout_sec=2)
                    break
                except Exception:
                    time.sleep(0.4)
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

    def _on_reset_flow(sender, args):
        if state.get("busy"):
            return
        if state.get("elements") or state.get("approved"):
            ans = MessageBox.Show(
                "Reset Steps 1–4 for '{0}' so you can load or re-align a plan?\n(Built elements already inside Revit are NOT deleted.)".format(state.get("floorName") or "this floor"),
                "Start Over / Next Floor", MessageBoxButton.YesNo, MessageBoxImage.Question)
            if ans != MessageBoxResult.Yes:
                return
        state["extraction"] = None
        state["elements"] = []
        state["planPath"] = None
        state["planId"] = None
        state["calibration"] = None
        state["approved"] = False
        state["builtDone"] = False
        state["flaggedWallIds"] = set()
        state["busyStart"] = None
        _set_progress(0, "Reset complete — ready for Step 1.", active_phase=-1, status="running")
        _log("Flow reset for '{0}' — ready for Step 1.".format(state.get("floorName") or "floor"))
        _update_gates()
        _redraw_canvas()

    btn_reset_flow.Click += _on_reset_flow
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
            state["builtDone"] = False
            state["busy"] = True
            state["busyStart"] = _time.time()
            _update_gates()
            _set_progress(12, "Phase 1/6 — Uploading plan & extracting geometry...", active_phase=0, status="running")
            try:
                up = _upload_plan_file(env, state["floorId"], dlg.FileName)
                state["planId"] = (up.get("plan") or {}).get("id")
                _log("Step 1: Uploaded {0} ({1}x{2} px). Running live extraction...".format(
                    os.path.basename(dlg.FileName), iw, ih))
                _set_progress(35, "Phase 1/6 — Running CV + AI extraction...", active_phase=0, status="running")
                res = _backend_request(env, "POST", "/api/plans/{0}/extract".format(state["planId"]), {}, timeout_sec=180)
                raw_els = res.get("elements") or []
                state["elements"] = [builder.normalize_element_record(e) for e in raw_els]
                _log("Step 1 complete: extracted {0} elements.".format(len(state["elements"])))
                # On upper floors, automatically attempt origin alignment to Level 1 immediately
                if float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or "")):
                    _set_progress(68, "Phase 2/6 — Aligning upper floor origin to Level 1...", active_phase=1, status="running")
                    _on_auto_align(None, None)
                _set_progress(100, "Step 1 complete — proceed to Step 2 / Step 3.", active_phase=1, status="done")
            except Exception as ex:
                _log("Upload & Analyze failed: " + str(ex))
                _set_progress(0, "Extraction failed — check log below.", active_phase=0, status="error")
            finally:
                state["busy"] = False
                _update_gates()
                _redraw_canvas()

    btn_upload.Click += _on_upload

    def _on_learn_folder(sender, args):
        try:
            import clr as _clr
            _clr.AddReference("System.Windows.Forms")
            from System.Windows.Forms import FolderBrowserDialog, DialogResult as WinFormsDR
            fd = FolderBrowserDialog()
            fd.Description = "Select study folder (PDFs, images, DXF/DWG, exported .rfa families) for read-only learning manifest"
            if fd.ShowDialog() == WinFormsDR.OK and fd.SelectedPath:
                _log("Ingesting study folder (read-only hashes/metadata)...")
                res = _backend_request(env, "POST", "/api/learning/ingest-folder", {"folderPath": str(fd.SelectedPath)}, timeout_sec=60)
                counts = res.get("countsByExtension") or {}
                _log("LEARN FOLDER OK: id={0} label='{1}' files={2} counts={3}".format(
                    res.get("studyId"), res.get("folderLabel"), res.get("totalFiles", 0), str(counts)))
                _log("  manifest: " + str(res.get("manifestPath") or ""))
        except Exception as ex:
            _log("Learn Folder failed: " + str(ex))

    btn_learn_folder.Click += _on_learn_folder

    def _on_auto_run(sender, args):
        if not state["floorId"]:
            _log("Select an active floor before running Auto-Run.")
            return
        # Step 1: ensure elements exist (upload if needed)
        if not state.get("elements"):
            _on_upload(None, None)
        if not state.get("elements"):
            _log("Auto-Run stopped: no extracted elements found.")
            return
        # Step 2: align origin / extend exterior columns for upper floors if calibrated
        is_upper = float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or ""))
        if is_upper and not state.get("calibration"):
            try:
                _on_auto_align(None, None)
            except Exception:
                pass
        if not state.get("calibration"):
            _log("Auto-Run paused: set Origin X/Y & px/ft in Step 2 (or click Save Origin), then click Auto-Run again.")
            return
        if is_upper:
            try:
                _on_extend_cols(None, None)
            except Exception:
                pass
        # Explicit user confirmation gate (never bypass approval silently!)
        msg = (
            "Auto-Run ready to approve and build '{0}' in Revit 2024:\n"
            "  - Elements: {1}\n"
            "  - Origin: ({2}, {3}) px @ {4} px/ft\n"
            "  - Floor role: {5}\n\n"
            "Proceed to Approve Overlay & Think/Build?"
        ).format(
            state.get("floorName") or "Floor",
            len(state.get("elements") or []),
            state["calibration"].get("originXPx"),
            state["calibration"].get("originYPx"),
            state["calibration"].get("pixelsPerFoot"),
            "Upper (zero footings)" if is_upper else "Ground (footings + plinth)",
        )
        ans = MessageBox.Show(msg, "Auto-Run — Confirm Approve & Build", MessageBoxButton.YesNo, MessageBoxImage.Question)
        if ans != MessageBoxResult.Yes:
            _log("Auto-Run cancelled before Approve/Build.")
            return
        _on_approve(None, None)
        _on_build(None, None)

    btn_auto_run.Click += _on_auto_run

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

    def _sync_elements_to_backend(floor_id, elements):
        if not floor_id or not elements:
            return False
        try:
            _backend_request(env, "POST", "/api/floors/{0}/elements/replace".format(floor_id), {"elements": list(elements)}, timeout_sec=20)
            return True
        except Exception as ex_sync:
            _log("Backend sync warning: " + str(ex_sync))
            return False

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
            # Upload fixture image if this floor has no plan uploaded yet so Align to L1 works
            if state["floorId"] and not state.get("planId"):
                try:
                    up = _upload_plan_file(env, state["floorId"], img_path)
                    state["planId"] = (up.get("plan") or {}).get("id")
                except Exception:
                    pass
        state["elements"] = extraction_to_elements(
            ext, float(txt_w1.Text or 10), float(txt_w2.Text or 5), float(txt_c1.Text or 10), float(txt_ht.Text or 10), keep_fixture_widths=True
        )
        # Sync fixture elements to SQLite so THINK-BEFORE-EXECUTE & Extend L1 Ext Cols see the real floor!
        if state["floorId"]:
            _sync_elements_to_backend(state["floorId"], state["elements"])
        # Check for potential blocking/duplicate walls and highlight in red on canvas
        pre = builder.prepare_floor_elements_for_build(
            state["elements"], existing_grids=ext.get("grids") or [], is_upper_floor=is_l2,
            floor_prefix="L2" if is_l2 else "GF",
        )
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
            # Ensure backend SQLite holds the active floor's exact elements first!
            if state["elements"]:
                _sync_elements_to_backend(state["floorId"], state["elements"])
            res = _backend_request(env, "POST", "/api/floors/{0}/extend-columns-from-below".format(state["floorId"]), {})
            _log("EXTEND L1 EXTERIOR COLUMNS: extended={0}, alreadyPresent={1}, skippedInternalOrCanopy={2} ({3}), keptUpperInternal={4}".format(
                res.get("extendedExteriorCount", 0), res.get("alreadyPresentCount", 0),
                res.get("skippedInternalOrCanopyCount", 0), ", ".join(res.get("skippedLowerColumnIds") or []),
                res.get("keptUpperInternalCount", 0)))
            for w in (res.get("openingClearanceWarnings") or []):
                _log("  [CLEARANCE WARN] " + str(w))
            # Merge extended columns directly into memory — NEVER wipe existing floor elements!
            ext_cols = res.get("extendedColumns") or []
            if ext_cols:
                existing_ids = set(e.get("id") for e in (state["elements"] or []) if e.get("id"))
                for ec in ext_cols:
                    if ec.get("id") not in existing_ids:
                        state["elements"].append(ec)
                        existing_ids.add(ec.get("id"))
            state["approved"] = False
            _log("Review updated overlay, then click '3. Approve Overlay' to unlock build ({0} elements ready).".format(len(state["elements"])))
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
        state["builtDone"] = False
        if state["floorId"]:
            try:
                _backend_request(env, "POST", "/api/floors/{0}/approve".format(state["floorId"]), {})
            except Exception:
                pass
        _set_progress(35, "Approved — Steps 1–3 locked. Ready for Step 4 (Think & Build).", active_phase=2, status="running")
        _log("Approved {0} elements once for floor '{1}'. Steps 1–3 locked; Step 4 unlocked.".format(len(state["elements"]), state["floorName"]))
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
        flr_pfx = "L2" if is_upper_floor else "GF"
        pre = builder.prepare_floor_elements_for_build(raw_elems, existing_grids=raw_grids, is_upper_floor=is_upper_floor, floor_prefix=flr_pfx)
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
        _log("Pre-build geometry: cols={0} (deduped={1}), footings={2}+{3} synth, walls={4}->{5} sliced, beams={6}+{7} synth (widthMatched={8}, openAirDropped={9}, stubsDropped={10}), openings_adjusted={11}, blockages={12}".format(
            st["columns"], st["columnsDeduped"], st["footingsOrig"], st["footingsSynth"],
            st["wallsOrig"], st["wallsSliced"], st["beamsOrig"], st["beamsSynth"],
            st["beamsWidthMatched"], st.get("beamsOpenAirDropped", 0), st.get("beamsStubsDropped", 0),
            st["openingsAdjusted"], st["blockageWarnings"]))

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

        # Think-Before-Execute AI Pre-Flight Reasoning Gate (sync prepared elements first so AI thinks over REAL geometry!)
        state["busy"] = True
        state["busyStart"] = _time.time()
        _update_gates()
        _set_progress(8, "Phase 3/6 — Running Think-Before-Execute reasoning gate...", active_phase=2, status="running")
        if floor_id_val:
            _sync_elements_to_backend(floor_id_val, elems)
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
                        state["busy"] = False
                        _set_progress(0, "Halted by Think-Before-Execute gate.", active_phase=2, status="cancelled")
                        _update_gates()
                        return
            except Exception as ex_plan:
                _log("Think-Before-Execute skipped (backend unreachable): " + str(ex_plan))

        norm_pkg = builder.normalize_to_builder_json(
            elems, floor_name=floor_name, level_elev_ft=floor_elev_ft, floor_ht_ft=floor_ht,
            top_level_name=top_lvl_name, tof_level_name="Top of Footing", footing_top_offset_ft=-4.0,
            grids=grids_data,
        )

        state["cancelRequested"] = False
        _set_progress(15, "Phase 3/6 — Queued build in Revit 2024 ExternalEvent...", active_phase=2, status="running")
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
                _set_progress(28, "Phase 4/6 — Building exterior shell (W1 + C1) & datum grids...", active_phase=3, status="running")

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
                    "wallBaseToPlinth": True,
                    "trimTopFloorColumnsToBeamTop": True,
                    "addRoofSlab": False,
                    "isTopFloor": is_upper_floor,
                    "exteriorMaterial": "concrete-smooth",
                    "interiorMaterial": "gypsum",
                    "allowBrick": False,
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
                _set_progress(52, "Phase 4/6 — Exterior verify gate checking W1 + C1...", active_phase=3, status="running")

                # 3. Exterior Verify Gate — halt before W2 interior if failed!
                gate = builder.check_exterior_verify_gate(built_ids, elems)
                if not gate["ok"]:
                    _log("VERIFY GATE FAILED — stopping before W2 interior. Missing: " + str(gate["missingExteriorOrColumns"]))
                    _set_progress(52, "Verify gate FAILED — stopped before W2 interior.", active_phase=3, status="error")
                    return
                _log("verify_gate: PASS (all W1 + C1 verified before W2)")

                if state["cancelRequested"]:
                    _log("Build cancelled after verify gate.")
                    _set_progress(52, "Cancelled cleanly after exterior verify gate.", active_phase=3, status="cancelled")
                    return
                _set_progress(62, "Phase 5/6 — Building W2, beams, slabs, footings & openings...", active_phase=4, status="running")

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
                    "wallBaseToPlinth": True,
                    "trimTopFloorColumnsToBeamTop": True,
                    "addRoofSlab": False,
                    "isTopFloor": is_upper_floor,
                    "exteriorMaterial": "concrete-smooth",
                    "interiorMaterial": "gypsum",
                    "allowBrick": False,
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
                _set_progress(88, "Phase 6/6 — Live Revit read-back compare by BF_ID...", active_phase=5, status="running")

                # 5. Genuine live Revit read-back compare by BF_ID (never list-vs-list!) + disconnected check
                rb = builder.readback_from_revit_doc(active_doc, elems)
                _log("READ-BACK COMPARE (live doc): ok={0}, queried={1}/{2}, mismatches={3}, disconnected={4}".format(
                    rb["ok"], rb.get("queriedCount", 0), len(elems), len(rb["mismatches"]), rb.get("disconnectedCount", 0)))
                for mm in (rb.get("mismatches") or [])[:5]:
                    _log("  [readback] {0}: {1}".format(mm.get("bfId"), mm.get("kind") or mm.get("message")))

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
                state["builtDone"] = True
                _set_progress(100, "Succeeded — new={0} updated={1} skipped={2} invalid={3} (read-back {4}/{5}).".format(
                    tot_new, tot_upd, tot_skp, tot_inv, rb.get("queriedCount", 0), len(elems)), active_phase=5, status="done")
            except Exception as ex:
                _log("BUILD ERROR: " + str(ex))
                _set_progress(prog.Value, "Build failed: " + str(ex), active_phase=4, status="error")
            finally:
                state["busy"] = False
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
