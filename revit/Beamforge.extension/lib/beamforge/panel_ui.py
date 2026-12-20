# -*- coding: utf-8 -*-
"""Primary Beamforge UI shell inside Revit 2024: modeless dark-slate WPF window with sidebar.

Per locked decisions (2026-12-20) & Auto-Run UI v2 mockups 01-03:
- Primary shell is this pyRevit panel inside Revit 2024 (no WebView2, no native C# add-in).
- Clean dark-slate + emerald sidebar with 4 buttons ONLY:
    Auto Run | Manual Run | Settings | Exit
- Top status strip: Backend health, active project name, compact AI Team chips (real healthStatus).
- 4 status colors ONLY:
    Green #10B981 (done/pass) | Blue #3B82F6 (working) | Amber #F59E0B (needs you) | Red #EF4444 (failed)
- Main view uncluttered: fixture/demo, raw calibration fields, check layer, debug logs,
  and parameter defaults live inside Settings (Advanced & Logs collapsed Expanders).
- Manual Run preserves the full 4-step forward-only workflow:
    detail_lines -> exterior_shell (W1+C1) -> verify_gate -> W2/B1/S1/F1/stair/openings -> read-back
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
import time as _time
try:
    import urllib2
except ImportError:
    import urllib.request as urllib2
import uuid

from beamforge import builder, config, detail_lines, shared_params, visual_review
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
        Image as WpfImage,
        Orientation,
        ProgressBar,
        RowDefinition,
        ScrollBarVisibility,
        ScrollViewer,
        StackPanel,
        TextBlock,
        TextBox,
    )
    from System.Windows.Markup import XamlReader
    from System.Windows.Media import Brushes, Color, SolidColorBrush
    from System.Windows.Media.Imaging import BitmapCacheOption, BitmapImage
    from System.Windows.Shapes import Ellipse as WpfEllipse, Line as WpfLine, Rectangle as WpfRect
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

# Dark slate + emerald palette (mockups 01-03; 4 status colors ONLY)
_HEX_BG_MAIN = "#0B1220"
_HEX_BG_SIDEBAR = "#0F172A"
_HEX_BG_TOP = "#111827"
_HEX_BG_CARD = "#1E293B"
_HEX_BG_INPUT = "#0F172A"
_HEX_BG_BTN = "#243044"
_HEX_BG_BTN_HOVER = "#334155"
_HEX_BORDER = "#334155"
_HEX_BORDER_SUBTLE = "#1E293B"
_HEX_TEXT_MAIN = "#F8FAFC"
_HEX_TEXT_BODY = "#E2E8F0"
_HEX_TEXT_MUTED = "#94A3B8"
_HEX_TEXT_DIM = "#64748B"

# 4 semantic status colors ONLY
_HEX_GREEN = "#10B981"   # Done / Pass / Primary Emerald Accent
_HEX_GREEN_DK = "#059669"
_HEX_BLUE = "#3B82F6"    # Working / Active
_HEX_AMBER = "#F59E0B"   # Needs person / Degraded / Selector pause
_HEX_RED = "#EF4444"     # Failed / Error
_HEX_SLATE = "#64748B"   # Queued / Idle


_DARK_RESOURCE_XAML = """
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <Style TargetType="{x:Type Button}">
    <Setter Property="Background" Value="#243044"/>
    <Setter Property="Foreground" Value="#F8FAFC"/>
    <Setter Property="BorderBrush" Value="#334155"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="Padding" Value="10,5,10,5"/>
    <Setter Property="FontSize" Value="12"/>
    <Setter Property="Cursor" Value="Hand"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="{x:Type Button}">
          <Border x:Name="Bd"
                  Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}"
                  CornerRadius="6"
                  Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}"
                              VerticalAlignment="Center"
                              RecognizesAccessKey="True"/>
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="Bd" Property="Opacity" Value="0.88"/>
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="Bd" Property="Opacity" Value="0.76"/>
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="Bd" Property="Opacity" Value="0.42"/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType="{x:Type TextBox}">
    <Setter Property="Background" Value="#0F172A"/>
    <Setter Property="Foreground" Value="#F8FAFC"/>
    <Setter Property="BorderBrush" Value="#334155"/>
    <Setter Property="BorderThickness" Value="1"/>
    <Setter Property="CaretBrush" Value="#10B981"/>
    <Setter Property="Padding" Value="6,3,6,3"/>
    <Setter Property="FontSize" Value="11.5"/>
  </Style>
  <Style TargetType="{x:Type CheckBox}">
    <Setter Property="Foreground" Value="#E2E8F0"/>
    <Setter Property="FontSize" Value="11.5"/>
  </Style>
  <Style TargetType="{x:Type Expander}">
    <Setter Property="Foreground" Value="#E2E8F0"/>
    <Setter Property="FontSize" Value="12"/>
  </Style>
  <Style TargetType="{x:Type ComboBox}">
    <Setter Property="Foreground" Value="#0F172A"/>
    <Setter Property="Background" Value="#E2E8F0"/>
    <Setter Property="BorderBrush" Value="#334155"/>
    <Setter Property="FontSize" Value="11.5"/>
    <Setter Property="Padding" Value="5,2,5,2"/>
  </Style>
  <Style TargetType="{x:Type ProgressBar}">
    <Setter Property="Background" Value="#243044"/>
    <Setter Property="Foreground" Value="#10B981"/>
    <Setter Property="BorderThickness" Value="0"/>
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="{x:Type ProgressBar}">
          <Grid x:Name="TemplateRoot">
            <Border Background="{TemplateBinding Background}" CornerRadius="6"/>
            <Rectangle x:Name="PART_Track" Fill="Transparent"/>
            <Decorator x:Name="PART_Indicator" HorizontalAlignment="Left">
              <Border Background="{TemplateBinding Foreground}" CornerRadius="6"/>
            </Decorator>
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>
"""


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
        return "image/acad"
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
                "widthIn": float(o.get("widthIn") or 36.0),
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
    cw = float(canvas.Width or 820.0)
    ch = float(canvas.Height or 340.0)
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
                ln.Stroke = Brushes.DodgerBlue if geom.get("kind") == "external" else Brushes.Orange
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
            dot.Fill = Brushes.MediumSpringGreen if cat == "door" else Brushes.DeepSkyBlue
            Canvas.SetLeft(dot, pt[0] - 2.5)
            Canvas.SetTop(dot, pt[1] - 2.5)
            canvas.Children.Add(dot)
            drawn += 1
    return drawn


def _hex_brush(hex_str):
    h = hex_str.lstrip("#")
    return SolidColorBrush(Color.FromRgb(int(h[0:2], 16), int(h[2:4], 16), int(h[4:6], 16)))


def _hex_alpha_brush(hex_str, alpha):
    h = hex_str.lstrip("#")
    return SolidColorBrush(Color.FromArgb(int(alpha), int(h[0:2], 16), int(h[2:4], 16), int(h[4:6], 16)))


def _load_frozen_thumb(thumb_path, max_w=112):
    """Load a thumbnail bitmap safely without locking the source file on disk."""
    try:
        if thumb_path and os.path.isfile(thumb_path):
            bi = BitmapImage()
            bi.BeginInit()
            bi.CacheOption = BitmapCacheOption.OnLoad
            bi.DecodePixelWidth = int(max_w)
            bi.UriSource = Uri(os.path.abspath(thumb_path), UriKind.Absolute)
            bi.EndInit()
            bi.Freeze()
            im = WpfImage()
            im.Source = bi
            im.Width = float(max_w)
            im.MaxHeight = 96.0
            im.Margin = Thickness(0, 0, 12, 0)
            return im
    except Exception:
        pass
    return None


def _status_kind_from_state(st):
    s = str(st or "").lower()
    if s in ("done", "completed", "pass"):
        return "done"
    if s in ("working", "running", "reading", "extracting", "voting", "building", "verifying", "selected"):
        return "working"
    if s in ("needs_you", "paused_selector", "amber", "degraded", "canceled", "cancelled"):
        return "amber"
    if s in ("failed", "error"):
        return "failed"
    return "idle"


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
    """Single shared Revit build engine reused by BOTH Manual Run and Auto Run (zero duplication).

    Sequence: detail_lines -> exterior_shell (W1+C1) -> verify_gate -> [Stop check between groups]
              -> remaining (F1 Ground only, B1, W2, S1, stair, openings) -> read-back + disconnected check
              -> import log -> optional 3D gallery screenshot.
    """
    def _emit_log(msg):
        if log_cb:
            log_cb(msg)

    def _emit_prog(pct, text, phase=-1, status="running"):
        if progress_cb:
            progress_cb(pct, text, phase, status)

    def _set_committing(flag):
        if commit_state_cb:
            commit_state_cb(bool(flag))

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
        top_level_name=top_lvl_name, tof_level_name="Top of Footing", footing_top_offset_ft=-4.0,
        grids=grids_data,
    )

    detail_refs = []
    built_ids = []
    try:
        # 1. Detail lines check layer
        _set_committing(True)
        t_dl = Transaction(active_doc, "Beamforge: detail_lines")
        t_dl.Start()
        try:
            shared_params.ensure_shared_parameters(active_doc, env_dir)
            dl_res = detail_lines.create_detail_reference_layer(active_doc, plan_view, elems)
            detail_refs = dl_res.get("refs") or []
            t_dl.Commit()
            if floor_id_val and detail_refs:
                try:
                    _backend_request(env, "POST", "/api/floors/{0}/detail-lines/refs".format(floor_id_val), {"refs": detail_refs})
                except Exception:
                    pass
        except Exception as ex_dl:
            try:
                if t_dl.HasStarted() and not t_dl.HasEnded():
                    t_dl.RollBack()
            except Exception:
                pass
            _emit_log("detail_lines FAILED: " + str(ex_dl))
        finally:
            _set_committing(False)

        if _is_cancelled():
            return {"ok": False, "cancelled": True, "gateOk": True, "detailRefs": detail_refs, "error": "Canceled before exterior shell.", "disconnectedCount": 0}

        # 2. Exterior shell (W1 + C1)
        _emit_prog(28, "Phase 4/6 — Building exterior shell (W1 + C1) & datum grids...", 3, "running")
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
            "wallBaseToPlinth": wall_plinth,
            "trimTopFloorColumnsToBeamTop": trim_top_cols,
            "addRoofSlab": add_roof_slab,
            "isTopFloor": is_upper_floor,
            "exteriorMaterial": ext_mat,
            "interiorMaterial": "gypsum",
            "allowBrick": allow_brick,
            "transactionOrder": ["columns", "walls"],
            "elements": ext_elems,
            "contextElements": elems,
            "createAnnotations": False,
        }
        _set_committing(True)
        try:
            res_ext = builder.execute_job(active_doc, env, job_ext)
        finally:
            _set_committing(False)
        for o in (res_ext.get("outcomes") or []):
            built_ids.append(o["bfId"])
        ext_errs = res_ext.get("errors") or []

        # 3. Verify gate (W1 + C1 must succeed before W2/remaining!)
        _emit_prog(52, "Phase 4/6 — Exterior verify gate checking W1 + C1...", 3, "running")
        gate = builder.check_exterior_verify_gate(built_ids, elems)
        if not gate["ok"]:
            msg = "VERIFY GATE FAILED — missing: " + str(gate["missingExteriorOrColumns"])
            _emit_log(msg)
            _emit_prog(52, "Verify gate FAILED — stopped before W2 interior.", 3, "error")
            return {"ok": False, "cancelled": False, "gateOk": False, "detailRefs": detail_refs, "error": msg, "disconnectedCount": 0}

        # Clean Stop checkpoint between exterior shell and remaining groups
        if _is_cancelled():
            _emit_log("Build cancelled after verify gate (between groups).")
            _emit_prog(52, "Cancelled cleanly after exterior verify gate.", 3, "cancelled")
            return {"ok": False, "cancelled": True, "gateOk": True, "detailRefs": detail_refs, "error": "Canceled between groups.", "disconnectedCount": 0}

        # 4. Remaining groups (F1 Ground only, B1, W2, S1, stair, openings)
        _emit_prog(62, "Phase 5/6 — Building W2, beams, slabs, footings & openings...", 4, "running")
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
            "wallBaseToPlinth": wall_plinth,
            "trimTopFloorColumnsToBeamTop": trim_top_cols,
            "addRoofSlab": add_roof_slab,
            "isTopFloor": is_upper_floor,
            "exteriorMaterial": ext_mat,
            "interiorMaterial": "gypsum",
            "allowBrick": allow_brick,
            "transactionOrder": rem_order,
            "elements": rem_elems,
            "contextElements": elems,
            "createAnnotations": False,
        }
        _set_committing(True)
        try:
            res_rem = builder.execute_job(active_doc, env, job_rem)
        finally:
            _set_committing(False)
        rem_errs = res_rem.get("errors") or []

        # 5. Live Revit read-back + disconnected check
        _emit_prog(88, "Phase 6/6 — Live Revit read-back compare by BF_ID...", 5, "running")
        rb = builder.readback_from_revit_doc(active_doc, elems)
        disc_cnt = int(rb.get("disconnectedCount", 0))
        _emit_log("READ-BACK COMPARE (live doc): ok={0}, queried={1}/{2}, mismatches={3}, disconnected={4}".format(
            rb["ok"], rb.get("queriedCount", 0), len(elems), len(rb["mismatches"]), disc_cnt))

        tot_new = int(res_ext.get("newCount", 0)) + int(res_rem.get("newCount", 0))
        tot_upd = int(res_ext.get("updatedCount", 0)) + int(res_rem.get("updatedCount", 0))
        tot_skp = int(res_ext.get("skippedCount", 0)) + int(res_rem.get("skippedCount", 0))
        tot_inv = int(res_ext.get("invalidCount", 0)) + int(res_rem.get("invalidCount", 0))
        summary = {
            "floorId": floor_id_val,
            "floorName": floor_name,
            "newCount": tot_new,
            "updatedCount": tot_upd,
            "skippedCount": tot_skp,
            "invalidCount": tot_inv,
            "skippedIds": list(res_ext.get("skippedIds") or []) + list(res_rem.get("skippedIds") or []),
            "errors": list(ext_errs) + list(rem_errs),
            "datumStats": res_ext.get("datumStats") or {},
            "readbackOk": rb["ok"],
            "readbackMismatches": len(rb["mismatches"]),
            "disconnectedCount": disc_cnt,
            "records": (res_ext.get("outcomes") or []) + (res_rem.get("outcomes") or []),
        }
        log_path = builder.write_import_log(env, summary, floor_name=floor_name)
        _emit_log("SUMMARY TABLE: new={0} updated={1} skipped={2} invalid={3} | import log: {4}".format(
            tot_new, tot_upd, tot_skp, tot_inv, log_path))

        # 6. Optional 3D build screenshot for Auto-Run Step Gallery
        thumb_path = None
        if opts.get("captureThumb"):
            try:
                cap = visual_review.capture_single_3d_thumbnail(active_doc, floor_name=floor_name, pixel_size=640)
                if cap.get("ok") and cap.get("path"):
                    thumb_path = cap["path"]
            except Exception as ex_cap:
                _emit_log("3D gallery capture warning: " + str(ex_cap))

        readback_gate_ok = bool(rb["ok"]) and (disc_cnt == 0)
        return {
            "ok": readback_gate_ok,
            "cancelled": False,
            "gateOk": True,
            "newCount": tot_new,
            "updatedCount": tot_upd,
            "skippedCount": tot_skp,
            "invalidCount": tot_inv,
            "queriedCount": int(rb.get("queriedCount", 0)),
            "expectedCount": len(elems),
            "mismatches": len(rb["mismatches"]),
            "disconnectedCount": disc_cnt,
            "logPath": log_path,
            "detailRefs": detail_refs,
            "thumbPath": thumb_path,
            "error": None if readback_gate_ok else "Read-back gate failed (ok={0}, mismatches={1}, disconnected={2}).".format(
                rb["ok"], len(rb["mismatches"]), disc_cnt),
        }
    except Exception as ex:
        _set_committing(False)
        return {"ok": False, "cancelled": False, "gateOk": False, "detailRefs": detail_refs, "disconnectedCount": 0, "error": str(ex)}


def _ar_ensure_project_and_floor(env, state, floor_name, floor_order, floor_ht_ft):
    """Reuse existing project & floor by name/elevation so repeat Auto-Run achieves new=0 idempotency."""
    proj_id = state.get("projectId")
    if not proj_id:
        projs = _backend_request(env, "GET", "/api/projects", timeout_sec=5)
        match_p = next((p for p in (projs or []) if (p.get("name") or "").lower() == "auto-run structure"), None)
        if match_p:
            proj_id = match_p["id"]
        elif projs:
            proj_id = projs[0]["id"]
        else:
            created_p = _backend_request(env, "POST", "/api/projects", {
                "name": "Auto-Run Structure", "templateName": "US Imperial", "revitVersion": 2024
            })
            proj_id = created_p["id"]
        state["projectId"] = proj_id

    elev = float(floor_order) * float(floor_ht_ft)
    floors = _backend_request(env, "GET", "/api/projects/{0}/floors".format(proj_id), timeout_sec=5) or []
    match_f = next(
        (f for f in floors if (f.get("name") or "").lower() == floor_name.lower()
         or abs(float(f.get("levelElevationFt") or 0.0) - elev) < 0.1),
        None
    )
    if match_f:
        return proj_id, match_f["id"], float(match_f.get("levelElevationFt") or elev)
    created_f = _backend_request(env, "POST", "/api/projects/{0}/floors".format(proj_id), {
        "name": floor_name, "levelElevationFt": elev, "floorHeightFt": float(floor_ht_ft), "sortOrder": int(floor_order) + 1
    })
    return proj_id, created_f["id"], elev


def _ar_dispatch_step(dctx):
    """Module-level sequential Auto-Run floor dispatcher: Ground -> read-back gate -> Upper sequential."""
    env = dctx["env"]
    state = dctx["state"]
    log_fn = dctx["log"]
    apply_snap = dctx["apply_snap"]
    rid = dctx.get("runId")
    if not rid:
        return

    def _ui_call(fn):
        try:
            disp = dctx.get("dispatcher")
            if disp is not None:
                from System import Action
                disp.BeginInvoke(Action(fn))
            else:
                fn()
        except Exception:
            fn()

    def _set_stop_committing(is_committing):
        def _upd():
            b = dctx["ar_ui"]["btn_stop"]
            if is_committing:
                b.Content = "Committing..."
                b.IsEnabled = False
            else:
                b.Content = "Stop"
                b.IsEnabled = bool(state.get("busy"))
        _ui_call(_upd)

    def _finish_fail(item_id, msg):
        try:
            r = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {
                "itemId": item_id, "stage": "failed", "errorMessage": str(msg)
            })
            apply_snap(r.get("run"))
        except Exception:
            pass
        log_fn("AUTO-RUN FAILED: " + str(msg))
        dctx["queue"] = []

    def _finish_cancel():
        try:
            snap = _backend_request(env, "POST", "/api/autorun/runs/{0}/cancel".format(rid), {})
            apply_snap(snap)
        except Exception:
            pass
        log_fn("AUTO-RUN CANCELED cleanly.")
        dctx["queue"] = []

    if dctx.get("cancelled") or state.get("cancelRequested"):
        _finish_cancel()
        return

    if not dctx.get("queue"):
        return

    cur_item = dctx["queue"][0]
    item_id = cur_item["itemId"]
    src_path = cur_item.get("sourcePath") or ""
    floor_order = int(cur_item.get("floorOrder") or 0)
    floor_name = cur_item.get("floorName") or ("Ground Floor" if floor_order == 0 else "Level {0}".format(floor_order + 1))
    is_upper = floor_order > 0
    floor_ht = float(dctx["get_opts"]().get("floorHeightFt") or 10.0)

    try:
        # Stage 1: reading -> extracting
        _backend_request(env, "POST", "/api/autorun/runs/{0}/heartbeat".format(rid), {"currentLabel": "{0}: uploading & extracting".format(floor_name)})
        r_read = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "reading"})
        apply_snap(r_read.get("run"))

        proj_id, flr_id, flr_elev = _ar_ensure_project_and_floor(env, state, floor_name, floor_order, floor_ht)
        r_ext = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "extracting"})
        apply_snap(r_ext.get("run"))

        up = _upload_plan_file(env, flr_id, src_path)
        plan_id = (up.get("plan") or {}).get("id")
        ext_res = _backend_request(env, "POST", "/api/plans/{0}/extract".format(plan_id), {}, timeout_sec=180)
        raw_els = ext_res.get("elements") or []
        elems = [builder.normalize_element_record(e) for e in raw_els]
        if not elems:
            _finish_fail(item_id, "Zero elements extracted from " + os.path.basename(src_path))
            return

        _backend_request(env, "POST", "/api/autorun/runs/{0}/step".format(rid), {
            "floorOrder": floor_order, "stageKey": "extract",
            "title": "{0} — Input & Extraction".format(floor_name),
            "status": "done", "summary": "Extracted {0} normalized elements from {1}".format(len(elems), os.path.basename(src_path)),
            "thumbPath": cur_item.get("thumbPath"),
        })

        if dctx.get("cancelled") or state.get("cancelRequested"):
            _finish_cancel()
            return

        # Stage 2: Calibration / L1 alignment & exterior column extension (no silent origin defaults!)
        if is_upper:
            try:
                _backend_request(env, "POST", "/api/floors/{0}/auto-align".format(flr_id), {})
            except Exception as ex_al:
                log_fn("Auto-Run auto-align note ({0}): {1}".format(floor_name, ex_al))
            try:
                _backend_request(env, "POST", "/api/floors/{0}/elements/replace".format(flr_id), {"elements": elems}, timeout_sec=20)
                ec_res = _backend_request(env, "POST", "/api/floors/{0}/extend-columns-from-below".format(flr_id), {})
                ext_cols = ec_res.get("extendedColumns") or []
                existing_ids = set(e.get("id") for e in elems if e.get("id"))
                for ec in ext_cols:
                    if ec.get("id") not in existing_ids:
                        elems.append(ec)
                        existing_ids.add(ec.get("id"))
            except Exception as ex_ec:
                log_fn("Auto-Run extend-cols note ({0}): {1}".format(floor_name, ex_ec))
        else:
            cal_chk = _backend_request(env, "GET", "/api/floors/{0}/calibration".format(flr_id))
            if not (cal_chk.get("calibrated") and cal_chk.get("calibration")):
                _finish_fail(item_id, "Ground Floor calibration missing. Set Origin X/Y & px/ft once in Settings -> Advanced.")
                return

        # Stage 3: Prep + computed confidence gate (never model self-report!)
        pre = builder.prepare_floor_elements_for_build(
            elems, existing_grids=[], is_upper_floor=is_upper, floor_prefix="L2" if is_upper else "GF")
        elems_prepped = pre["elements"]
        ambs = builder.find_ambiguities(elems_prepped, min_confidence=0.80)
        unhosted = len([a for a in ambs if "host" in str(a.get("field") or "").lower() or "unhosted" in str(a.get("message") or "").lower()])
        vote_rep = ext_res.get("voteReport") or {}
        agr = float(vote_rep.get("agreementRate") if vote_rep.get("agreementRate") is not None else 0.90)
        loop_closed = not bool(pre["stats"].get("blockageWarnings"))
        r_vote = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {
            "itemId": item_id, "stage": "voting",
            "agreementRate": agr, "loopClosed": loop_closed,
            "unhostedOpenings": unhosted, "selectorCount": len(ambs),
        })
        apply_snap(r_vote.get("run"))
        gate = r_vote.get("confidenceGate") or {}
        if not gate.get("autoProceed", True):
            # Pause cleanly right here until user answers selector via inline amber button!
            dctx["pausedPayload"] = {
                "item": cur_item, "floorId": flr_id, "floorName": floor_name,
                "floorOrder": floor_order, "floorElevFt": flr_elev, "isUpper": is_upper,
                "elems": elems_prepped, "pre": pre, "ambs": ambs,
            }
            log_fn("AUTO-RUN PAUSED (selector): {0} — {1}".format(floor_name, "; ".join(gate.get("reasons") or [])))
            return

        _ar_dispatch_revit_build(dctx, cur_item, flr_id, floor_name, floor_order, flr_elev, is_upper, elems_prepped, pre, _ui_call, _set_stop_committing, _finish_fail, _finish_cancel)
    except Exception as ex:
        _finish_fail(item_id, str(ex))


def _ar_dispatch_revit_build(dctx, cur_item, flr_id, floor_name, floor_order, flr_elev, is_upper, elems_prepped, pre, _ui_call, _set_stop_committing, _finish_fail, _finish_cancel):
    """Queue the current floor's build on Revit ExternalEvent reusing _execute_floor_build_in_revit."""
    env = dctx["env"]
    state = dctx["state"]
    log_fn = dctx["log"]
    apply_snap = dctx["apply_snap"]
    rid = dctx["runId"]
    item_id = cur_item["itemId"]
    opts = dict(dctx["get_opts"]())
    opts["captureThumb"] = True

    try:
        _backend_request(env, "POST", "/api/floors/{0}/elements/replace".format(flr_id), {"elements": elems_prepped}, timeout_sec=20)
        _backend_request(env, "POST", "/api/floors/{0}/approve".format(flr_id), {})
        r_bld = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "building"})
        apply_snap(r_bld.get("run"))
    except Exception as ex_b:
        _finish_fail(item_id, "Pre-build sync failed: " + str(ex_b))
        return

    floor_meta = {
        "floorId": flr_id, "floorName": floor_name,
        "levelElevationFt": flr_elev, "floorHeightFt": float(opts.get("floorHeightFt") or 10.0),
        "isUpperFloor": is_upper,
    }

    def _job(uiapp):
        uidoc = uiapp.ActiveUIDocument if uiapp is not None else None
        active_doc = uidoc.Document if uidoc is not None else dctx.get("doc")
        res = _execute_floor_build_in_revit(
            active_doc, env, floor_meta, elems_prepped, pre, [], opts,
            progress_cb=None,
            log_cb=lambda m: _ui_call(lambda: log_fn(m)),
            cancel_check=lambda: bool(dctx.get("cancelled") or state.get("cancelRequested")),
            commit_state_cb=_set_stop_committing,
        )

        def _after_build():
            if res.get("cancelled"):
                _finish_cancel()
                return
            if res.get("detailRefs"):
                state["detailRefs"] = list(state.get("detailRefs") or []) + list(res["detailRefs"])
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
            except Exception:
                pass
            if not res.get("ok"):
                _finish_fail(item_id, res.get("error") or "Read-back gate failed.")
                return
            try:
                r_done = _backend_request(env, "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": item_id, "stage": "done"})
                apply_snap(r_done.get("run"))
            except Exception:
                pass
            # Pop finished floor & sequentially advance to next upper floor!
            if dctx.get("queue"):
                dctx["queue"].pop(0)
            if dctx.get("queue") and not (dctx.get("cancelled") or state.get("cancelRequested")):
                _ui_call(lambda: _ar_dispatch_step(dctx))

        _ui_call(_after_build)

    dctx["run_in_revit"](_job)


def _ar_resolve_selector_impl(dctx):
    """Answer one pending selector ambiguity and resume the paused floor immediately."""
    pp = dctx.get("pausedPayload")
    if not pp:
        return
    ambs = pp.get("ambs") or []
    am = ambs[0] if ambs else {"sourceId": "unknown", "field": "category", "message": "Review flagged element."}
    msg = "Ambiguity on {0} ({1}):\n{2}\n\nClick YES to accept & continue, or NO to skip this element.".format(
        am.get("sourceId"), am.get("field"), am.get("message"))
    ans = MessageBox.Show(msg, "Selector Pause — Confirm Element", MessageBoxButton.YesNo, MessageBoxImage.Question)
    choice = "accept" if ans == MessageBoxResult.Yes else "skip"
    rid = dctx["runId"]
    item_id = pp["item"]["itemId"]
    try:
        snap = _backend_request(dctx["env"], "POST", "/api/autorun/runs/{0}/selector-answer".format(rid), {
            "itemId": item_id, "elementId": str(am.get("sourceId") or "unknown"),
            "field": str(am.get("field") or "category"), "userChoice": choice,
            "options": ["accept", "skip"],
        })
        dctx["apply_snap"](snap)
    except Exception as ex:
        dctx["log"]("Selector answer failed: " + str(ex))
        return
    if ambs:
        ambs.pop(0)
    if not ambs:
        # Clear paused payload and immediately dispatch the Revit ExternalEvent build!
        dctx["pausedPayload"] = None
        def _ui_call(fn):
            try:
                disp = dctx.get("dispatcher")
                if disp is not None:
                    from System import Action
                    disp.BeginInvoke(Action(fn))
                else:
                    fn()
            except Exception:
                fn()
        def _set_stop_committing(is_committing):
            b = dctx["ar_ui"]["btn_stop"]
            b.Content = "Committing..." if is_committing else "Stop"
            b.IsEnabled = (not is_committing) and bool(dctx["state"].get("busy"))
        def _finish_fail(iid, m):
            try:
                r = _backend_request(dctx["env"], "POST", "/api/autorun/runs/{0}/item-state".format(rid), {"itemId": iid, "stage": "failed", "errorMessage": str(m)})
                dctx["apply_snap"](r.get("run"))
            except Exception:
                pass
            dctx["queue"] = []
        def _finish_cancel():
            try:
                snap2 = _backend_request(dctx["env"], "POST", "/api/autorun/runs/{0}/cancel".format(rid), {})
                dctx["apply_snap"](snap2)
            except Exception:
                pass
            dctx["queue"] = []
        _ar_dispatch_revit_build(
            dctx, pp["item"], pp["floorId"], pp["floorName"], pp["floorOrder"],
            pp["floorElevFt"], pp["isUpper"], pp["elems"], pp["pre"],
            _ui_call, _set_stop_committing, _finish_fail, _finish_cancel)


def _render_step_gallery_panel(slot, run_snap, pal, card_fn, btn_fn, on_resume_fn, on_resolve_sel_fn=None):
    """Populate Auto-Run Step Gallery & Result-First summary outside closure-heavy scope."""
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
        res_card = card_fn(padding=(14, 12, 14, 12), margin=(0, 0, 0, 10))
        res_card.BorderBrush = pal["green"] if jstate == "completed" else (pal["red"] if jstate == "failed" else pal["amber"])
        rdp = DockPanel()
        rbtns = StackPanel()
        rbtns.Orientation = Orientation.Horizontal
        rbtns.VerticalAlignment = VerticalAlignment.Center
        DockPanel.SetDock(rbtns, Dock.Right)
        if jstate in ("failed", "canceled"):
            b_retry = btn_fn("Retry Failed", primary=True, margin_right=6)
            b_res = btn_fn("Resume", margin_right=0)
            b_retry.Click += lambda s, a: on_resume_fn(job.get("runId"), True)
            b_res.Click += lambda s, a: on_resume_fn(job.get("runId"), False)
            rbtns.Children.Add(b_retry)
            rbtns.Children.Add(b_res)
        rdp.Children.Add(rbtns)
        plan_done = len([i for i in items if i.get("role") in ("ground_plan", "upper_plan") and i.get("itemState") == "done"])
        plan_tot = len([i for i in items if i.get("role") in ("ground_plan", "upper_plan")])
        r_stack = StackPanel()
        r_title = TextBlock()
        r_title.Text = "Result: {0}  ·  {1}/{2} floor(s) built  ·  {3}%".format(
            jstate.upper(), plan_done, plan_tot, int(round(float(job.get("progressPct") or 0))))
        r_title.FontSize = 13.5
        r_title.FontWeight = FontWeights.Bold
        r_title.Foreground = pal["green"] if jstate == "completed" else (pal["red"] if jstate == "failed" else pal["amber"])
        r_sub = TextBlock()
        r_sub.Text = str(job.get("errorMessage") or job.get("currentLabel") or "")
        r_sub.FontSize = 11.2
        r_sub.Foreground = pal["muted"]
        r_sub.Margin = Thickness(0, 2, 0, 0)
        r_stack.Children.Add(r_title)
        r_stack.Children.Add(r_sub)
        rdp.Children.Add(r_stack)
        res_card.Child = rdp
        slot.Children.Add(res_card)

    if jstate == "paused_selector":
        sel_card = card_fn(padding=(14, 10, 14, 10), margin=(0, 0, 0, 10))
        sel_card.BorderBrush = pal["amber"]
        sdp_sel = DockPanel()
        if on_resolve_sel_fn is not None:
            b_sel = btn_fn("Resolve Selector", primary=False, margin_right=0)
            b_sel.BorderBrush = pal["amber"]
            b_sel.Foreground = pal["amber"]
            b_sel.Click += lambda s, a: on_resolve_sel_fn()
            DockPanel.SetDock(b_sel, Dock.Right)
            sdp_sel.Children.Add(b_sel)
        s_txt = TextBlock()
        s_txt.Text = "Paused for ambiguity review (selector). Confirm flagged items before continuing."
        s_txt.FontSize = 12.0
        s_txt.FontWeight = FontWeights.SemiBold
        s_txt.Foreground = pal["amber"]
        s_txt.VerticalAlignment = VerticalAlignment.Center
        sdp_sel.Children.Add(s_txt)
        sel_card.Child = sdp_sel
        slot.Children.Add(sel_card)

    gal_hdr = TextBlock()
    gal_hdr.Text = "Step Gallery Screenshots ({0})".format(len(steps))
    gal_hdr.FontSize = 14.5
    gal_hdr.FontWeight = FontWeights.Bold
    gal_hdr.Foreground = pal["main"]
    gal_hdr.Margin = Thickness(0, 2, 0, 8)
    slot.Children.Add(gal_hdr)

    for st in steps:
        scard = card_fn(padding=(12, 10, 12, 10), margin=(0, 0, 0, 8))
        sk = _status_kind_from_state(st.get("status"))
        tone = pal["green"] if sk == "done" else (pal["blue"] if sk == "working" else (pal["amber"] if sk == "amber" else (pal["red"] if sk == "failed" else pal["border"])))
        scard.BorderBrush = tone
        sdp = DockPanel()
        th = _load_frozen_thumb(st.get("thumbPath"), max_w=112)
        if th is not None:
            DockPanel.SetDock(th, Dock.Left)
            sdp.Children.Add(th)
        badge = TextBlock()
        badge.Text = str(st.get("status") or "").upper()
        badge.FontSize = 11.0
        badge.FontWeight = FontWeights.Bold
        badge.Foreground = pal["muted"] if sk == "idle" else tone
        badge.VerticalAlignment = VerticalAlignment.Center
        DockPanel.SetDock(badge, Dock.Right)
        sdp.Children.Add(badge)
        info_sp = StackPanel()
        info_sp.VerticalAlignment = VerticalAlignment.Center
        trow = StackPanel()
        trow.Orientation = Orientation.Horizontal
        sdot = WpfEllipse()
        sdot.Width = 10
        sdot.Height = 10
        sdot.Fill = badge.Foreground
        sdot.Margin = Thickness(0, 0, 8, 0)
        sdot.VerticalAlignment = VerticalAlignment.Center
        st_lbl = TextBlock()
        st_lbl.Text = str(st.get("title") or st.get("stageKey") or "Step")
        st_lbl.FontSize = 13.0
        st_lbl.FontWeight = FontWeights.SemiBold
        st_lbl.Foreground = pal["main"]
        trow.Children.Add(sdot)
        trow.Children.Add(st_lbl)
        sum_lbl = TextBlock()
        sum_lbl.Text = str(st.get("summary") or "")
        sum_lbl.FontSize = 11.2
        sum_lbl.Foreground = pal["muted"]
        sum_lbl.TextWrapping = TextWrapping.Wrap
        sum_lbl.Margin = Thickness(18, 2, 12, 0)
        info_sp.Children.Add(trow)
        info_sp.Children.Add(sum_lbl)
        sdp.Children.Add(info_sp)
        scard.Child = sdp
        slot.Children.Add(scard)


def _apply_autorun_snapshot_impl(snap, ar_ui, state, pal, apply_row_fn, update_gates_fn, render_gal_fn):
    """Apply backend Auto-Run snapshot to Auto-Run page widgets (module-level for IronPython 2.7 closure limit)."""
    if not snap:
        return
    job = snap.get("job") or {}
    items = snap.get("items") or []
    jstate = str(job.get("state") or "idle").lower()
    state["autoRunState"] = jstate
    state["autoRunId"] = job.get("runId")
    pct = float(job.get("progressPct") or 0.0)
    ar_ui["prog"].Value = max(0.0, min(100.0, pct))
    ar_ui["prog"].Foreground = pal["green"] if jstate == "completed" else (pal["red"] if jstate == "failed" else (pal["amber"] if jstate in ("paused_selector", "canceled") else pal["blue"]))
    ar_ui["prog_lbl"].Text = "Progress {0}%  ·  {1}  ·  {2}".format(
        int(round(pct)), str(job.get("currentLabel") or jstate),
        "Stop only enabled during run" if jstate in ("running", "paused_selector") else "Ready")
    apply_row_fn(ar_ui["row_intake"], "done", "DONE")
    gf_items = [i for i in items if i.get("role") == "ground_plan"]
    up_items = [i for i in items if i.get("role") == "upper_plan"]
    if gf_items:
        gs = str(gf_items[0].get("itemState") or "queued")
        apply_row_fn(ar_ui["row_gf"], _status_kind_from_state(gs), gs.upper())
    if up_items:
        usts = [str(i.get("itemState") or "queued") for i in up_items]
        if any(x == "failed" for x in usts):
            apply_row_fn(ar_ui["row_upper"], "failed", "FAILED")
        elif any(x == "needs_you" for x in usts):
            apply_row_fn(ar_ui["row_upper"], "amber", "NEEDS YOU")
        elif all(x == "done" for x in usts):
            apply_row_fn(ar_ui["row_upper"], "done", "DONE")
        elif any(x in ("reading", "extracting", "voting", "building", "verifying") for x in usts):
            apply_row_fn(ar_ui["row_upper"], "working", "WORKING")
        else:
            apply_row_fn(ar_ui["row_upper"], "idle", "QUEUED")
    if jstate == "completed":
        apply_row_fn(ar_ui["row_verify"], "done", "DONE")
    elif jstate == "failed":
        apply_row_fn(ar_ui["row_verify"], "failed", "FAILED")
    sel_tot = sum(int(i.get("selectorCount") or 0) for i in items)
    if sel_tot > 0 or jstate == "paused_selector":
        apply_row_fn(ar_ui["row_sel"], "amber", "{0} PENDING".format(max(1, sel_tot)))
    else:
        apply_row_fn(ar_ui["row_sel"], "done" if jstate == "completed" else "idle", "NONE")
    is_active = jstate in ("running", "paused_selector")
    state["busy"] = is_active
    ar_ui["btn_stop"].IsEnabled = is_active
    ar_ui["btn_start"].IsEnabled = (not is_active) and bool(state.get("intakePath") or state.get("intakeFiles"))
    update_gates_fn()
    render_gal_fn(snap)


def _make_ar_handlers(ar_ui, state, env, log_fn, apply_row_fn, apply_snap_fn, start_poll_fn, stop_poll_fn, on_cancel_fn, txt_w1, txt_w2, chk_allow_brick, headless, dispatch_ctx=None):
    """Build Auto-Run intake/start/stop handlers outside build_panel_window closure scope."""
    def _on_select_folder(sender, args):
        try:
            clr.AddReference("System.Windows.Forms")
            from System.Windows.Forms import FolderBrowserDialog, DialogResult as WinFormsDR
            fd = FolderBrowserDialog()
            fd.Description = "Select building drawings folder (PDFs, PNG/JPG/WEBP, DXF/DWG)"
            if fd.ShowDialog() == WinFormsDR.OK and fd.SelectedPath:
                state["intakePath"] = str(fd.SelectedPath)
                state["intakeFiles"] = []
                ar_ui["lbl_source"].Text = "Folder selected: " + state["intakePath"]
                ar_ui["lbl_source"].Foreground = ar_ui["pal"]["main"]
                apply_row_fn(ar_ui["row_intake"], "working", "SELECTED")
                ar_ui["btn_start"].IsEnabled = True
                log_fn("Auto-Run intake folder set: " + state["intakePath"])
        except Exception as ex:
            log_fn("Select Folder failed: " + str(ex))

    def _on_select_pdf(sender, args):
        dlg = OpenFileDialog()
        dlg.Filter = "PDF Drawings|*.pdf|All Files|*.*"
        if dlg.ShowDialog():
            state["intakePath"] = str(dlg.FileName)
            state["intakeFiles"] = [str(dlg.FileName)]
            ar_ui["lbl_source"].Text = "PDF selected: " + os.path.basename(state["intakePath"])
            ar_ui["lbl_source"].Foreground = ar_ui["pal"]["main"]
            apply_row_fn(ar_ui["row_intake"], "working", "SELECTED")
            ar_ui["btn_start"].IsEnabled = True
            log_fn("Auto-Run intake PDF set: " + state["intakePath"])

    def _on_select_files(sender, args):
        dlg = OpenFileDialog()
        dlg.Multiselect = True
        dlg.Filter = "Drawings|*.pdf;*.png;*.jpg;*.jpeg;*.webp;*.dxf;*.dwg|All Files|*.*"
        if dlg.ShowDialog():
            files = [str(f) for f in dlg.FileNames]
            state["intakePath"] = None
            state["intakeFiles"] = files
            ar_ui["lbl_source"].Text = "{0} drawing file(s) selected.".format(len(files))
            ar_ui["lbl_source"].Foreground = ar_ui["pal"]["main"]
            apply_row_fn(ar_ui["row_intake"], "working", "SELECTED")
            ar_ui["btn_start"].IsEnabled = len(files) > 0
            log_fn("Auto-Run intake files set: " + str(len(files)))

    def _on_start(sender, args):
        payload = {}
        if state.get("intakePath") and os.path.isdir(state["intakePath"]):
            payload["folderPath"] = state["intakePath"]
        elif state.get("intakeFiles"):
            payload["filePaths"] = list(state["intakeFiles"])
        else:
            log_fn("Select a folder, PDF, or drawing files first.")
            return
        if state.get("projectId"):
            payload["projectId"] = state["projectId"]
        apply_row_fn(ar_ui["row_intake"], "working", "SCANNING")
        try:
            res = _backend_request(env, "POST", "/api/autorun/intake", payload, timeout_sec=90)
            reg = res.get("register") or {}
            snap = res.get("run") or {}
            plans = [i for i in (reg.get("items") or []) if i.get("role") in ("ground_plan", "upper_plan")]
            preview_lines = [
                "Auto-Run Plan Preview ({0} floor plan(s), {1} ambiguous, {2} skipped):".format(
                    len(plans), reg.get("ambiguousCount", 0), reg.get("skippedCount", 0))
            ]
            for pl in plans:
                preview_lines.append("  [{0}] {1} ({2}) — {3}".format(
                    pl.get("floorOrder"), pl.get("suggestedFloorName"), pl.get("role"), pl.get("fileName")))
            preview_lines.append("")
            preview_lines.append("Defaults: W1={0}\" concrete-smooth, W2={1}\" gypsum, brick={2}.".format(
                txt_w1.Text, txt_w2.Text, "ON" if chk_allow_brick.IsChecked else "OFF"))
            preview_lines.append("Approve whole run once? (Selector pauses only on ambiguity.)")
            ans = MessageBox.Show("\n".join(preview_lines), "Auto-Run — Approve Plan Preview", MessageBoxButton.YesNo, MessageBoxImage.Question)
            apply_snap_fn(snap)
            if ans != MessageBoxResult.Yes:
                log_fn("Auto-Run plan preview held in waiting_approval.")
                return
            rid = (snap.get("job") or {}).get("runId")
            started = _backend_request(env, "POST", "/api/autorun/runs/{0}/approve".format(rid), {})
            apply_snap_fn(started)
            start_poll_fn()
            log_fn("Auto-Run started: " + str(rid))
            # Dispatch sequential per-floor build queue (Ground -> read-back gate -> Upper sequential!)
            if dispatch_ctx is not None and not headless:
                items = [i for i in (started.get("items") or []) if i.get("role") in ("ground_plan", "upper_plan") and i.get("itemState") != "skipped"]
                items.sort(key=lambda x: int(x.get("floorOrder") or 0))
                dispatch_ctx["runId"] = rid
                dispatch_ctx["cancelled"] = False
                dispatch_ctx["pausedPayload"] = None
                dispatch_ctx["queue"] = items
                state["cancelRequested"] = False
                _ar_dispatch_step(dispatch_ctx)
        except Exception as ex_ar:
            apply_row_fn(ar_ui["row_intake"], "failed", "FAILED")
            log_fn("Auto-Run intake failed: " + str(ex_ar))

    def _on_stop(sender, args):
        if dispatch_ctx is not None:
            dispatch_ctx["cancelled"] = True
        state["cancelRequested"] = True
        rid = state.get("autoRunId")
        stop_poll_fn()
        if rid and not headless:
            try:
                snap = _backend_request(env, "POST", "/api/autorun/runs/{0}/cancel".format(rid), {})
                apply_snap_fn(snap)
                log_fn("Auto-Run canceled: " + str(rid))
                return
            except Exception as ex_c:
                log_fn("Auto-Run cancel warning: " + str(ex_c))
        on_cancel_fn(sender, args)

    return _on_select_folder, _on_select_pdf, _on_select_files, _on_start, _on_stop


def build_panel_window(doc=None, floor_id=None, run_id=None, headless=False, initial_page="autorun", return_handles=False):
    """Build the dark-slate + emerald sidebar WPF window (supports headless screenshot tests)."""
    if not HAS_WPF:
        raise RuntimeError("WPF assemblies unavailable outside Windows .NET WPF host.")
    env = config.load_env() if not headless else {}

    ext_handler = None
    ext_event = None
    if (not headless) and HAS_REVIT:
        ext_handler = _PanelActionHandler()
        ext_event = ExternalEvent.Create(ext_handler)
        _ACTIVE_EVENT_REFS.append((ext_handler, ext_event))

    def _run_in_revit(fn):
        if ext_handler is not None and ext_event is not None:
            ext_handler.queue.put(fn)
            ext_event.Raise()
        elif doc is not None:
            fn(None)

    _B_BG_MAIN = _hex_brush(_HEX_BG_MAIN)
    _B_BG_SIDEBAR = _hex_brush(_HEX_BG_SIDEBAR)
    _B_BG_TOP = _hex_brush(_HEX_BG_TOP)
    _B_BG_CARD = _hex_brush(_HEX_BG_CARD)
    _B_BG_INPUT = _hex_brush(_HEX_BG_INPUT)
    _B_BG_BTN = _hex_brush(_HEX_BG_BTN)
    _B_BORDER = _hex_brush(_HEX_BORDER)
    _B_BORDER_SUB = _hex_brush(_HEX_BORDER_SUBTLE)
    _B_TXT_MAIN = _hex_brush(_HEX_TEXT_MAIN)
    _B_TXT_BODY = _hex_brush(_HEX_TEXT_BODY)
    _B_TXT_MUTED = _hex_brush(_HEX_TEXT_MUTED)
    _B_TXT_DIM = _hex_brush(_HEX_TEXT_DIM)

    _B_GREEN = _hex_brush(_HEX_GREEN)
    _B_GREEN_DK = _hex_brush(_HEX_GREEN_DK)
    _B_GREEN_BG = _hex_alpha_brush(_HEX_GREEN, 32)
    _B_BLUE = _hex_brush(_HEX_BLUE)
    _B_BLUE_BG = _hex_alpha_brush(_HEX_BLUE, 32)
    _B_AMBER = _hex_brush(_HEX_AMBER)
    _B_AMBER_BG = _hex_alpha_brush(_HEX_AMBER, 32)
    _B_RED = _hex_brush(_HEX_RED)
    _B_RED_BG = _hex_alpha_brush(_HEX_RED, 34)
    _B_SLATE = _hex_brush(_HEX_SLATE)
    _B_SLATE_BG = _hex_alpha_brush(_HEX_SLATE, 28)

    state = {
        "projectId": None,
        "projectName": "No project",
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
        "activePage": "autorun",
        "intakePath": None,
        "intakeFiles": [],
        "autoRunState": "idle",
        "providerRows": {},
    }

    def _label(text, bold=False, margin_right=6, fg=None, size=11.5):
        tb = TextBlock()
        tb.Text = text
        tb.Foreground = fg if fg is not None else _B_TXT_BODY
        tb.FontSize = size
        if bold:
            tb.FontWeight = FontWeights.SemiBold
        tb.VerticalAlignment = VerticalAlignment.Center
        tb.Margin = Thickness(0, 0, margin_right, 0)
        return tb

    def _btn(label, width=None, margin_right=6, primary=False, danger=False, height=None):
        b = Button()
        b.Content = label
        b.Margin = Thickness(0, 0, margin_right, 0)
        b.Padding = Thickness(10, 5, 10, 5)
        b.Foreground = _B_TXT_MAIN
        if primary:
            b.Background = _B_GREEN
            b.BorderBrush = _B_GREEN_DK
            b.FontWeight = FontWeights.SemiBold
        elif danger:
            b.Background = _hex_alpha_brush(_HEX_RED, 52)
            b.BorderBrush = _B_RED
        else:
            b.Background = _B_BG_BTN
            b.BorderBrush = _B_BORDER
        if width:
            b.Width = width
        if height:
            b.Height = height
        return b

    def _card(padding=(14, 10, 14, 10), margin=(0, 0, 0, 10)):
        c = Border()
        c.Background = _B_BG_CARD
        c.BorderBrush = _B_BORDER
        c.BorderThickness = Thickness(1)
        c.CornerRadius = CornerRadius(8)
        c.Padding = Thickness(padding[0], padding[1], padding[2], padding[3])
        c.Margin = Thickness(margin[0], margin[1], margin[2], margin[3])
        return c

    def _make_status_row(title_text, badge_text="QUEUED", status_kind="idle"):
        card = _card(padding=(14, 12, 14, 12), margin=(0, 0, 0, 8))
        dp = DockPanel()
        badge = TextBlock()
        badge.Text = badge_text
        badge.FontSize = 11.5
        badge.FontWeight = FontWeights.Bold
        badge.VerticalAlignment = VerticalAlignment.Center
        badge.Margin = Thickness(12, 0, 0, 0)
        DockPanel.SetDock(badge, Dock.Right)
        left = StackPanel()
        left.Orientation = Orientation.Horizontal
        dot = WpfEllipse()
        dot.Width = 14
        dot.Height = 14
        dot.VerticalAlignment = VerticalAlignment.Center
        dot.Margin = Thickness(0, 0, 12, 0)
        title = TextBlock()
        title.Text = title_text
        title.FontSize = 14.0
        title.FontWeight = FontWeights.SemiBold
        title.Foreground = _B_TXT_MAIN
        title.VerticalAlignment = VerticalAlignment.Center
        left.Children.Add(dot)
        left.Children.Add(title)
        dp.Children.Add(badge)
        dp.Children.Add(left)
        card.Child = dp
        row_obj = {"card": card, "dot": dot, "title": title, "badge": badge}
        _apply_row_status(row_obj, status_kind, badge_text)
        return row_obj

    def _apply_row_status(row_obj, status_kind, badge_text=None):
        if badge_text is not None:
            row_obj["badge"].Text = badge_text
        if status_kind == "done":
            row_obj["dot"].Fill = _B_GREEN
            row_obj["badge"].Foreground = _B_GREEN
            row_obj["card"].BorderBrush = _hex_alpha_brush(_HEX_GREEN, 120)
        elif status_kind == "working":
            row_obj["dot"].Fill = _B_BLUE
            row_obj["badge"].Foreground = _B_BLUE
            row_obj["card"].BorderBrush = _hex_alpha_brush(_HEX_BLUE, 130)
        elif status_kind == "amber":
            row_obj["dot"].Fill = _B_AMBER
            row_obj["badge"].Foreground = _B_AMBER
            row_obj["card"].BorderBrush = _hex_alpha_brush(_HEX_AMBER, 130)
        elif status_kind == "failed":
            row_obj["dot"].Fill = _B_RED
            row_obj["badge"].Foreground = _B_RED
            row_obj["card"].BorderBrush = _hex_alpha_brush(_HEX_RED, 130)
        else:
            row_obj["dot"].Fill = _B_SLATE
            row_obj["badge"].Foreground = _B_TXT_MUTED
            row_obj["card"].BorderBrush = _B_BORDER

    def _make_step_card(title_text):
        card = Border()
        card.CornerRadius = CornerRadius(7)
        card.BorderThickness = Thickness(1.2)
        card.BorderBrush = _B_BORDER
        card.Background = _B_BG_CARD
        card.Padding = Thickness(10, 7, 10, 7)
        card.Margin = Thickness(0, 0, 0, 6)
        inner = StackPanel()
        hdr_txt = TextBlock()
        hdr_txt.Text = title_text
        hdr_txt.FontWeight = FontWeights.SemiBold
        hdr_txt.FontSize = 11.5
        hdr_txt.Foreground = _B_TXT_MUTED
        hdr_txt.Margin = Thickness(0, 0, 0, 5)
        inner.Children.Add(hdr_txt)
        card.Child = inner
        return card, inner, hdr_txt

    win = Window()
    win.Title = "Beamforge — Revit 2024 Structure"
    win.Width = 1080
    win.Height = 800
    win.MinWidth = 900
    win.MinHeight = 640
    win.Background = _B_BG_MAIN
    try:
        win.Resources = XamlReader.Parse(_DARK_RESOURCE_XAML)
    except Exception:
        pass

    # Outer 2-column shell: [Sidebar 192px] | [Top Strip + Main Content]
    shell_grid = Grid()
    shell_grid.Background = _B_BG_MAIN
    col_sb = ColumnDefinition()
    col_sb.Width = GridLength(192, GridUnitType.Pixel)
    col_main = ColumnDefinition()
    col_main.Width = GridLength(1, GridUnitType.Star)
    shell_grid.ColumnDefinitions.Add(col_sb)
    shell_grid.ColumnDefinitions.Add(col_main)

    # ============================================================
    # LEFT SIDEBAR — 4 buttons ONLY: Auto Run, Manual Run, Settings, Exit
    # ============================================================
    sidebar_border = Border()
    sidebar_border.Background = _B_BG_SIDEBAR
    sidebar_border.BorderBrush = _B_BORDER_SUB
    sidebar_border.BorderThickness = Thickness(0, 0, 1, 0)
    sidebar_border.Padding = Thickness(16, 20, 16, 16)
    Grid.SetColumn(sidebar_border, 0)

    sb_dock = DockPanel()
    sb_dock.LastChildFill = True

    sb_footer = TextBlock()
    sb_footer.Text = "v2 · Local-First · Revit 2024"
    sb_footer.FontSize = 10.0
    sb_footer.Foreground = _B_TXT_DIM
    sb_footer.HorizontalAlignment = HorizontalAlignment.Left
    sb_footer.Margin = Thickness(4, 12, 0, 0)
    DockPanel.SetDock(sb_footer, Dock.Bottom)
    sb_dock.Children.Add(sb_footer)

    sb_top = StackPanel()
    brand_row = StackPanel()
    brand_row.Orientation = Orientation.Horizontal
    brand_row.Margin = Thickness(4, 0, 0, 4)
    brand_dot = WpfEllipse()
    brand_dot.Width = 10
    brand_dot.Height = 10
    brand_dot.Fill = _B_GREEN
    brand_dot.VerticalAlignment = VerticalAlignment.Center
    brand_dot.Margin = Thickness(0, 0, 8, 0)
    brand_lbl = TextBlock()
    brand_lbl.Text = "BEAMFORGE"
    brand_lbl.FontSize = 16.5
    brand_lbl.FontWeight = FontWeights.Bold
    brand_lbl.Foreground = _B_TXT_MAIN
    brand_row.Children.Add(brand_dot)
    brand_row.Children.Add(brand_lbl)
    sb_top.Children.Add(brand_row)

    brand_sub = TextBlock()
    brand_sub.Text = "Structure Phase 1"
    brand_sub.FontSize = 10.5
    brand_sub.Foreground = _B_TXT_MUTED
    brand_sub.Margin = Thickness(22, 0, 0, 22)
    sb_top.Children.Add(brand_sub)

    def _sb_btn(text):
        b = Button()
        b.Content = text
        b.Height = 42
        b.FontSize = 13.5
        b.FontWeight = FontWeights.SemiBold
        b.HorizontalContentAlignment = HorizontalAlignment.Left
        b.Padding = Thickness(14, 0, 12, 0)
        b.Margin = Thickness(0, 0, 0, 10)
        b.Background = _B_BG_BTN
        b.Foreground = _B_TXT_BODY
        b.BorderBrush = _B_BORDER
        b.BorderThickness = Thickness(1)
        return b

    btn_nav_auto = _sb_btn("Auto Run")
    btn_nav_manual = _sb_btn("Manual Run")
    btn_nav_settings = _sb_btn("Settings")
    btn_nav_exit = _sb_btn("Exit")
    for nav_b in (btn_nav_auto, btn_nav_manual, btn_nav_settings, btn_nav_exit):
        sb_top.Children.Add(nav_b)

    sb_dock.Children.Add(sb_top)
    sidebar_border.Child = sb_dock
    shell_grid.Children.Add(sidebar_border)

    # ============================================================
    # RIGHT MAIN COLUMN — [Top Status Strip] + [3 Switchable Pages]
    # ============================================================
    main_grid = Grid()
    main_grid.Background = _B_BG_MAIN
    row_top = RowDefinition()
    row_top.Height = GridLength.Auto
    row_body = RowDefinition()
    row_body.Height = GridLength(1, GridUnitType.Star)
    main_grid.RowDefinitions.Add(row_top)
    main_grid.RowDefinitions.Add(row_body)
    Grid.SetColumn(main_grid, 1)

    # Compact 2-row Top Status Strip (zero clipping even at 900px width)
    top_bar = Border()
    top_bar.Background = _B_BG_TOP
    top_bar.BorderBrush = _B_BORDER_SUB
    top_bar.BorderThickness = Thickness(0, 0, 0, 1)
    top_bar.Padding = Thickness(18, 8, 18, 8)
    Grid.SetRow(top_bar, 0)

    top_rows = StackPanel()
    top_dock = DockPanel()
    top_dock.Margin = Thickness(0, 0, 0, 6)
    top_right = StackPanel()
    top_right.Orientation = Orientation.Horizontal
    top_right.VerticalAlignment = VerticalAlignment.Center
    DockPanel.SetDock(top_right, Dock.Right)

    lbl_top_proj = TextBlock()
    lbl_top_proj.Text = "Project: —"
    lbl_top_proj.FontSize = 11.5
    lbl_top_proj.Foreground = _B_TXT_MUTED
    lbl_top_proj.VerticalAlignment = VerticalAlignment.Center
    lbl_top_proj.Margin = Thickness(0, 0, 12, 0)
    btn_start_backend = _btn("Start Backend", margin_right=6)
    btn_start_backend.Padding = Thickness(8, 3, 8, 3)
    btn_start_backend.FontSize = 11.0
    btn_refresh = _btn("Refresh", margin_right=0)
    btn_refresh.Padding = Thickness(8, 3, 8, 3)
    btn_refresh.FontSize = 11.0
    top_right.Children.Add(lbl_top_proj)
    top_right.Children.Add(btn_start_backend)
    top_right.Children.Add(btn_refresh)
    top_dock.Children.Add(top_right)

    top_left = StackPanel()
    top_left.Orientation = Orientation.Horizontal
    top_left.VerticalAlignment = VerticalAlignment.Center

    backend_dot = WpfEllipse()
    backend_dot.Width = 9
    backend_dot.Height = 9
    backend_dot.Fill = _B_SLATE
    backend_dot.VerticalAlignment = VerticalAlignment.Center
    backend_dot.Margin = Thickness(0, 0, 6, 0)
    health_lbl = TextBlock()
    health_lbl.Text = "Backend: checking"
    health_lbl.FontSize = 11.5
    health_lbl.FontWeight = FontWeights.SemiBold
    health_lbl.Foreground = _B_TXT_BODY
    health_lbl.VerticalAlignment = VerticalAlignment.Center
    top_left.Children.Add(backend_dot)
    top_left.Children.Add(health_lbl)
    top_dock.Children.Add(top_left)
    top_rows.Children.Add(top_dock)

    team_row = StackPanel()
    team_row.Orientation = Orientation.Horizontal
    team_row.VerticalAlignment = VerticalAlignment.Center

    team_title = TextBlock()
    team_title.Text = "AI Team:"
    team_title.FontSize = 11.0
    team_title.FontWeight = FontWeights.SemiBold
    team_title.Foreground = _B_TXT_DIM
    team_title.VerticalAlignment = VerticalAlignment.Center
    team_title.Margin = Thickness(0, 0, 8, 0)
    team_row.Children.Add(team_title)

    agent_chips = {}
    _PROVIDERS = (
        ("gemini", "Gemini"),
        ("groq", "Groq"),
        ("zai", "Z.ai"),
        ("openrouter", "OpenRouter"),
        ("cloudflare", "Cloudflare"),
        ("sambanova", "SambaNova"),
        ("laya", "Laya"),
    )
    for ag_key, ag_label in _PROVIDERS:
        cb = Border()
        cb.CornerRadius = CornerRadius(4)
        cb.BorderThickness = Thickness(1)
        cb.BorderBrush = _B_BORDER
        cb.Background = _B_SLATE_BG
        cb.Padding = Thickness(7, 2, 7, 2)
        cb.Margin = Thickness(0, 0, 6, 0)
        chip_sp = StackPanel()
        chip_sp.Orientation = Orientation.Horizontal
        cdot = WpfEllipse()
        cdot.Width = 7
        cdot.Height = 7
        cdot.Fill = _B_SLATE
        cdot.VerticalAlignment = VerticalAlignment.Center
        cdot.Margin = Thickness(0, 0, 5, 0)
        ct = TextBlock()
        ct.Text = ag_label
        ct.FontSize = 10.5
        ct.FontWeight = FontWeights.SemiBold
        ct.Foreground = _B_TXT_MUTED
        chip_sp.Children.Add(cdot)
        chip_sp.Children.Add(ct)
        cb.Child = chip_sp
        team_row.Children.Add(cb)
        agent_chips[ag_key] = (cb, ct, cdot, ag_label)

    top_rows.Children.Add(team_row)
    top_bar.Child = top_rows
    main_grid.Children.Add(top_bar)

    # Body container hosting the 3 pages switched via Visibility (NO Frame!)
    pages_host = Grid()
    Grid.SetRow(pages_host, 1)

    # ============================================================
    # PAGE 1 — AUTO RUN (Default clean main view matching 01-sidebar-autorun.png)
    # ============================================================
    page_autorun_scroll = ScrollViewer()
    page_autorun_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    page_autorun_scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    page_autorun = StackPanel()
    page_autorun.Margin = Thickness(24, 22, 24, 22)
    page_autorun_scroll.Content = page_autorun

    ar_title = TextBlock()
    ar_title.Text = "Auto Run - Whole Building"
    ar_title.FontSize = 24.0
    ar_title.FontWeight = FontWeights.Bold
    ar_title.Foreground = _B_TXT_MAIN
    ar_title.Margin = Thickness(0, 0, 0, 4)
    page_autorun.Children.Add(ar_title)

    ar_sub = TextBlock()
    ar_sub.Text = "Select a folder, multi-page PDF, or drawing files. Beamforge classifies, votes, builds, and verifies."
    ar_sub.FontSize = 12.5
    ar_sub.Foreground = _B_TXT_MUTED
    ar_sub.Margin = Thickness(0, 0, 0, 16)
    page_autorun.Children.Add(ar_sub)

    # Clean intake toolbar
    ar_actions = StackPanel()
    ar_actions.Orientation = Orientation.Horizontal
    ar_actions.Margin = Thickness(0, 0, 0, 14)
    btn_ar_folder = _btn("Select Folder", margin_right=8)
    btn_ar_pdf = _btn("Upload PDF", margin_right=8)
    btn_ar_files = _btn("Select Files", margin_right=14)
    btn_ar_start = _btn("Start Auto Run", primary=True, margin_right=8)
    btn_ar_start.IsEnabled = False
    btn_ar_stop = _btn("Stop", danger=True, margin_right=0)
    btn_ar_stop.IsEnabled = False
    for b in (btn_ar_folder, btn_ar_pdf, btn_ar_files, btn_ar_start, btn_ar_stop):
        ar_actions.Children.Add(b)
    page_autorun.Children.Add(ar_actions)

    lbl_ar_source = TextBlock()
    lbl_ar_source.Text = "No drawings selected yet."
    lbl_ar_source.FontSize = 11.5
    lbl_ar_source.Foreground = _B_TXT_DIM
    lbl_ar_source.Margin = Thickness(0, 0, 0, 14)
    page_autorun.Children.Add(lbl_ar_source)

    # Clean 5-row pipeline status cards (exact visual rhythm of mockup 01)
    ar_row_intake = _make_status_row("Folder / PDF intake", "READY", "idle")
    ar_row_gf = _make_status_row("Ground Floor build", "QUEUED", "idle")
    ar_row_upper = _make_status_row("Upper floors voting & build", "QUEUED", "idle")
    ar_row_verify = _make_status_row("Verification & gallery", "QUEUED", "idle")
    ar_row_sel = _make_status_row("Selector pauses (ambiguity only)", "NONE", "idle")
    for rr in (ar_row_intake, ar_row_gf, ar_row_upper, ar_row_verify, ar_row_sel):
        page_autorun.Children.Add(rr["card"])

    # Bottom weighted progress bar (exact mockup 01 style)
    ar_prog = ProgressBar()
    ar_prog.Height = 20
    ar_prog.Minimum = 0
    ar_prog.Maximum = 100
    ar_prog.Value = 0
    ar_prog.Foreground = _B_GREEN
    ar_prog.Margin = Thickness(0, 22, 0, 6)
    page_autorun.Children.Add(ar_prog)

    ar_prog_lbl = TextBlock()
    ar_prog_lbl.Text = "Progress 0%  ·  Idle  ·  Stop only enabled during run"
    ar_prog_lbl.FontSize = 12.0
    ar_prog_lbl.FontWeight = FontWeights.SemiBold
    ar_prog_lbl.Foreground = _B_TXT_MUTED
    page_autorun.Children.Add(ar_prog_lbl)

    # Gallery container (populated in Slice 5 with clickable 360px thumbnails)
    ar_gallery_slot = StackPanel()
    ar_gallery_slot.Margin = Thickness(0, 18, 0, 0)
    ar_gallery_slot.Visibility = Visibility.Collapsed
    page_autorun.Children.Add(ar_gallery_slot)

    pages_host.Children.Add(page_autorun_scroll)

    # ============================================================
    # PAGE 2 — MANUAL RUN (Full 4-step workflow preserved cleanly)
    # ============================================================
    page_manual_scroll = ScrollViewer()
    page_manual_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    page_manual_scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    page_manual_scroll.Visibility = Visibility.Collapsed
    page_manual = StackPanel()
    page_manual.Margin = Thickness(20, 16, 20, 18)
    page_manual_scroll.Content = page_manual

    mr_hdr = DockPanel()
    mr_hdr.Margin = Thickness(0, 0, 0, 10)
    btn_reset_flow = _btn("Start Over / Next Floor", margin_right=0)
    DockPanel.SetDock(btn_reset_flow, Dock.Right)
    mr_title = TextBlock()
    mr_title.Text = "Manual Run — 4-Step Guided Control"
    mr_title.FontSize = 20.0
    mr_title.FontWeight = FontWeights.Bold
    mr_title.Foreground = _B_TXT_MAIN
    mr_hdr.Children.Add(btn_reset_flow)
    mr_hdr.Children.Add(mr_title)
    page_manual.Children.Add(mr_hdr)

    # Visual 4-Step Progress Stepper Bar
    stepper_bar = Grid()
    stepper_bar.Margin = Thickness(0, 0, 0, 8)
    step_labels = ("1. Plan", "2. Align & Columns", "3. Approve Overlay", "4. Build in Revit")
    step_chips = []
    step_chip_txts = []
    for i, sl in enumerate(step_labels):
        stepper_bar.ColumnDefinitions.Add(ColumnDefinition())
        chip = Border()
        chip.CornerRadius = CornerRadius(5)
        chip.BorderThickness = Thickness(1.2)
        chip.Margin = Thickness(0 if i == 0 else 5, 0, 0, 0)
        chip.Padding = Thickness(6, 5, 6, 5)
        chip.Background = _B_BG_CARD
        chip.BorderBrush = _B_BORDER
        txt = TextBlock()
        txt.Text = sl
        txt.FontSize = 11.5
        txt.FontWeight = FontWeights.SemiBold
        txt.Foreground = _B_TXT_MUTED
        txt.HorizontalAlignment = HorizontalAlignment.Center
        chip.Child = txt
        Grid.SetColumn(chip, i)
        stepper_bar.Children.Add(chip)
        step_chips.append(chip)
        step_chip_txts.append(txt)
    page_manual.Children.Add(stepper_bar)

    # STEP 1 CARD — Select Floor & Load Plan (Load Demo moved to Settings -> Advanced!)
    step1_card, step1_inner, step1_hdr = _make_step_card("STEP 1 — Select Floor & Load Plan")
    pf_row = StackPanel()
    pf_row.Orientation = Orientation.Horizontal
    cmb_proj = ComboBox()
    cmb_proj.Width = 155
    cmb_proj.Margin = Thickness(0, 0, 8, 0)
    cmb_floor = ComboBox()
    cmb_floor.Width = 145
    cmb_floor.Margin = Thickness(0, 0, 8, 0)
    btn_new_proj = _btn("+ Project")
    btn_new_floor = _btn("+ Floor")
    btn_upload = _btn("Upload & Analyze Plan", primary=True)
    btn_auto_run = _btn("Auto-Run", margin_right=0)
    btn_auto_run.ToolTip = "Runs Upload/Analyze -> Align/Extend -> single confirm gate -> Think & Build in one click."
    pf_row.Children.Add(_label("Project:"))
    pf_row.Children.Add(cmb_proj)
    pf_row.Children.Add(_label("Floor:"))
    pf_row.Children.Add(cmb_floor)
    pf_row.Children.Add(btn_new_proj)
    pf_row.Children.Add(btn_new_floor)
    pf_row.Children.Add(btn_upload)
    pf_row.Children.Add(btn_auto_run)
    step1_inner.Children.Add(pf_row)
    page_manual.Children.Add(step1_card)

    # STEP 2 CARD — Align Origin & Extend Exterior Columns (raw px fields live in Settings -> Advanced!)
    step2_card, step2_inner, step2_hdr = _make_step_card("STEP 2 — Align Origin & Extend Exterior Columns (Level 2+)")
    cal_row = StackPanel()
    cal_row.Orientation = Orientation.Horizontal
    btn_auto_align = _btn("Align to L1")
    btn_ext_cols = _btn("Extend L1 Ext Cols")
    btn_open_cal = _btn("Edit Calibration (Advanced)")
    cal_status = _label("Waiting for Step 1 (Upload & Analyze a floor plan first).", fg=_B_TXT_MUTED, size=11.0)
    cal_row.Children.Add(btn_auto_align)
    cal_row.Children.Add(btn_ext_cols)
    cal_row.Children.Add(btn_open_cal)
    cal_row.Children.Add(cal_status)
    step2_inner.Children.Add(cal_row)
    page_manual.Children.Add(step2_card)

    # STEP 3 & 4 SIDE-BY-SIDE CARDS
    s34_grid = Grid()
    s34_grid.Margin = Thickness(0, 0, 0, 6)
    s34_grid.ColumnDefinitions.Add(ColumnDefinition())
    s34_grid.ColumnDefinitions.Add(ColumnDefinition())

    step3_card, step3_inner, step3_hdr = _make_step_card("STEP 3 — Inspect Overlay & Approve Once")
    step3_card.Margin = Thickness(0, 0, 4, 0)
    s3_row = StackPanel()
    s3_row.Orientation = Orientation.Horizontal
    btn_approve = _btn("Approve Overlay", primary=True)
    btn_approve.IsEnabled = False
    lbl_summary = _label("No plan loaded yet.", margin_right=0, fg=_B_TXT_MUTED, size=11.0)
    lbl_summary.Margin = Thickness(0, 5, 0, 0)
    s3_row.Children.Add(btn_approve)
    step3_inner.Children.Add(s3_row)
    step3_inner.Children.Add(lbl_summary)
    Grid.SetColumn(step3_card, 0)
    s34_grid.Children.Add(step3_card)

    step4_card, step4_inner, step4_hdr = _make_step_card("STEP 4 — Think & Build in Revit 2024")
    step4_card.Margin = Thickness(4, 0, 0, 0)
    s4_row = StackPanel()
    s4_row.Orientation = Orientation.Horizontal
    btn_build = _btn("Think & Build in Revit", primary=True)
    btn_build.IsEnabled = False
    btn_cancel = _btn("Cancel Active Run", danger=True, margin_right=0)
    btn_cancel.IsEnabled = False
    lbl_build_hint = _label("Locked until Step 3 approved.", margin_right=0, fg=_B_TXT_MUTED, size=11.0)
    lbl_build_hint.Margin = Thickness(0, 5, 0, 0)
    s4_row.Children.Add(btn_build)
    s4_row.Children.Add(btn_cancel)
    step4_inner.Children.Add(s4_row)
    step4_inner.Children.Add(lbl_build_hint)
    Grid.SetColumn(step4_card, 1)
    s34_grid.Children.Add(step4_card)
    page_manual.Children.Add(s34_grid)

    # Compact zoom bar + Native WPF Overlay Canvas
    zoom_row = StackPanel()
    zoom_row.Orientation = Orientation.Horizontal
    zoom_row.Margin = Thickness(0, 2, 0, 4)
    btn_zoom_out = _btn("-", width=30, margin_right=4)
    lbl_zoom = _label("100%", margin_right=6, fg=_B_TXT_MUTED, size=11.0)
    btn_zoom_in = _btn("+", width=30, margin_right=4)
    btn_zoom_fit = _btn("Fit", width=44, margin_right=0)
    for ctrl in (btn_zoom_out, lbl_zoom, btn_zoom_in, btn_zoom_fit):
        zoom_row.Children.Add(ctrl)
    page_manual.Children.Add(zoom_row)

    overlay_canvas = Canvas()
    overlay_canvas.Width = 820
    overlay_canvas.Height = 330
    overlay_canvas.Background = _hex_brush("#0F172A")
    overlay_canvas.ClipToBounds = True
    canvas_scroll = ScrollViewer()
    canvas_scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
    canvas_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    canvas_scroll.Content = overlay_canvas
    border = Border()
    border.BorderBrush = _B_BORDER
    border.BorderThickness = Thickness(1)
    border.CornerRadius = CornerRadius(6)
    border.Child = canvas_scroll
    page_manual.Children.Add(border)

    # 6-Phase Progress Card
    prog_card = _card(padding=(12, 8, 12, 8), margin=(0, 8, 0, 0))
    prog_stack = StackPanel()
    prog_hdr = DockPanel()
    prog_hdr.Margin = Thickness(0, 0, 0, 4)
    lbl_prog_pct = TextBlock()
    lbl_prog_pct.Text = "0%  ·  00:00"
    lbl_prog_pct.FontWeight = FontWeights.Bold
    lbl_prog_pct.FontSize = 11.5
    lbl_prog_pct.Foreground = _B_TXT_MUTED
    DockPanel.SetDock(lbl_prog_pct, Dock.Right)
    lbl_prog_stage = TextBlock()
    lbl_prog_stage.Text = "Idle — ready for Step 1."
    lbl_prog_stage.FontSize = 11.5
    lbl_prog_stage.FontWeight = FontWeights.SemiBold
    lbl_prog_stage.Foreground = _B_TXT_MUTED
    prog_hdr.Children.Add(lbl_prog_pct)
    prog_hdr.Children.Add(lbl_prog_stage)
    prog_stack.Children.Add(prog_hdr)

    prog = ProgressBar()
    prog.Height = 14
    prog.Minimum = 0
    prog.Maximum = 100
    prog.Foreground = _B_BLUE
    prog.Margin = Thickness(0, 0, 0, 6)
    prog_stack.Children.Add(prog)

    phase_names = ("Plan", "Align", "Think", "Shell W1+C1", "Interior+Openings", "Read-Back")
    phase_grid = Grid()
    phase_chips = []
    phase_txts = []
    for i, pname in enumerate(phase_names):
        phase_grid.ColumnDefinitions.Add(ColumnDefinition())
        pc = Border()
        pc.CornerRadius = CornerRadius(4)
        pc.BorderThickness = Thickness(1)
        pc.BorderBrush = _B_BORDER
        pc.Background = _B_BG_INPUT
        pc.Margin = Thickness(0 if i == 0 else 4, 0, 0, 0)
        pc.Padding = Thickness(4, 3, 4, 3)
        pt = TextBlock()
        pt.Text = pname
        pt.FontSize = 10.2
        pt.Foreground = _B_TXT_MUTED
        pt.HorizontalAlignment = HorizontalAlignment.Center
        pc.Child = pt
        Grid.SetColumn(pc, i)
        phase_grid.Children.Add(pc)
        phase_chips.append(pc)
        phase_txts.append(pt)
    prog_stack.Children.Add(phase_grid)
    prog_card.Child = prog_stack
    page_manual.Children.Add(prog_card)

    pages_host.Children.Add(page_manual_scroll)

    # ============================================================
    # PAGE 3 — SETTINGS (Parameters, Providers, Learning, Logs & Advanced collapsed)
    # ============================================================
    page_settings_scroll = ScrollViewer()
    page_settings_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    page_settings_scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    page_settings_scroll.Visibility = Visibility.Collapsed
    page_settings = StackPanel()
    page_settings.Margin = Thickness(24, 22, 24, 22)
    page_settings_scroll.Content = page_settings

    st_title = TextBlock()
    st_title.Text = "Settings & Diagnostics"
    st_title.FontSize = 22.0
    st_title.FontWeight = FontWeights.Bold
    st_title.Foreground = _B_TXT_MAIN
    st_title.Margin = Thickness(0, 0, 0, 14)
    page_settings.Children.Add(st_title)

    # Card 1: Parameters (Concrete exterior + Gypsum interior defaults, brick OFF)
    p_card = _card()
    p_stack = StackPanel()
    p_stack.Children.Add(_label("Parameters (Concrete Exterior · Gypsum Interior · Brick Off by Default)", bold=True, fg=_B_TXT_MAIN, size=13.0))
    inputs = StackPanel()
    inputs.Orientation = Orientation.Horizontal
    inputs.Margin = Thickness(0, 10, 0, 8)
    txt_w1 = TextBox(); txt_w1.Text = "10"; txt_w1.Width = 44; txt_w1.Margin = Thickness(0, 0, 10, 0)
    txt_c1 = TextBox(); txt_c1.Text = "10"; txt_c1.Width = 44; txt_c1.Margin = Thickness(0, 0, 10, 0)
    txt_w2 = TextBox(); txt_w2.Text = "5"; txt_w2.Width = 44; txt_w2.Margin = Thickness(0, 0, 10, 0)
    txt_ht = TextBox(); txt_ht.Text = "10"; txt_ht.Width = 44; txt_ht.Margin = Thickness(0, 0, 10, 0)
    txt_sill = TextBox(); txt_sill.Text = "48"; txt_sill.Width = 44; txt_sill.Margin = Thickness(0, 0, 10, 0)
    for lbl, ctrl in (("W1 ext (in):", txt_w1), ("C1 col (in):", txt_c1), ("W2 int (in):", txt_w2), ("H (ft):", txt_ht), ("Sill (in):", txt_sill)):
        inputs.Children.Add(_label(lbl, fg=_B_TXT_MUTED))
        inputs.Children.Add(ctrl)
    p_stack.Children.Add(inputs)

    chk_flags_row = StackPanel()
    chk_flags_row.Orientation = Orientation.Horizontal
    chk_flags_row.Margin = Thickness(0, 2, 0, 10)
    chk_plinth = CheckBox(); chk_plinth.Content = "Wall base to plinth"; chk_plinth.IsChecked = True; chk_plinth.Margin = Thickness(0, 0, 16, 0)
    chk_trim_cols = CheckBox(); chk_trim_cols.Content = "Trim top cols to beam top"; chk_trim_cols.IsChecked = True; chk_trim_cols.Margin = Thickness(0, 0, 16, 0)
    chk_roof_slab = CheckBox(); chk_roof_slab.Content = "Add roof slab"; chk_roof_slab.IsChecked = False; chk_roof_slab.Margin = Thickness(0, 0, 16, 0)
    chk_allow_brick = CheckBox(); chk_allow_brick.Content = "Allow brick (study only)"; chk_allow_brick.IsChecked = False
    for cf in (chk_plinth, chk_trim_cols, chk_roof_slab, chk_allow_brick):
        chk_flags_row.Children.Add(cf)
    p_stack.Children.Add(chk_flags_row)

    inst_row = StackPanel()
    inst_row.Orientation = Orientation.Horizontal
    prompt_box = TextBox(); prompt_box.Width = 480; prompt_box.Margin = Thickness(0, 0, 8, 0)
    prompt_btn = _btn("Apply Instruction Patch", margin_right=0)
    inst_row.Children.Add(_label("Override:", fg=_B_TXT_MUTED))
    inst_row.Children.Add(prompt_box)
    inst_row.Children.Add(prompt_btn)
    p_stack.Children.Add(inst_row)
    p_card.Child = p_stack
    page_settings.Children.Add(p_card)

    # Card 2: Providers Health + Live Probe
    pv_card = _card()
    pv_stack = StackPanel()
    pv_hdr = DockPanel()
    pv_hdr.Margin = Thickness(0, 0, 0, 8)
    btn_probe = _btn("Probe Providers", primary=True, margin_right=0)
    btn_probe.Padding = Thickness(10, 4, 10, 4)
    DockPanel.SetDock(btn_probe, Dock.Right)
    pv_hdr.Children.Add(btn_probe)
    pv_hdr.Children.Add(_label("Providers Health (Free · Online-Only · Keys From .env.local)", bold=True, fg=_B_TXT_MAIN, size=13.0))
    pv_stack.Children.Add(pv_hdr)
    pv_rows_panel = StackPanel()
    for ag_key, ag_label in _PROVIDERS:
        r_dp = DockPanel()
        r_dp.Margin = Thickness(0, 3, 0, 3)
        p_status = TextBlock()
        p_status.Text = "OFFLINE"
        p_status.FontSize = 11.0
        p_status.FontWeight = FontWeights.Bold
        p_status.Foreground = _B_TXT_MUTED
        p_status.Width = 76
        DockPanel.SetDock(p_status, Dock.Right)
        p_left = StackPanel()
        p_left.Orientation = Orientation.Horizontal
        p_dot = WpfEllipse()
        p_dot.Width = 9
        p_dot.Height = 9
        p_dot.Fill = _B_SLATE
        p_dot.VerticalAlignment = VerticalAlignment.Center
        p_dot.Margin = Thickness(0, 0, 8, 0)
        p_name = TextBlock()
        p_name.Text = ag_label
        p_name.FontSize = 12.0
        p_name.FontWeight = FontWeights.SemiBold
        p_name.Foreground = _B_TXT_BODY
        p_name.Width = 95
        p_meta = TextBlock()
        p_meta.Text = "not probed yet"
        p_meta.FontSize = 11.0
        p_meta.Foreground = _B_TXT_DIM
        p_left.Children.Add(p_dot)
        p_left.Children.Add(p_name)
        p_left.Children.Add(p_meta)
        r_dp.Children.Add(p_status)
        r_dp.Children.Add(p_left)
        pv_rows_panel.Children.Add(r_dp)
        state["providerRows"][ag_key] = (p_dot, p_status, p_meta)
    pv_stack.Children.Add(pv_rows_panel)
    pv_card.Child = pv_stack
    page_settings.Children.Add(pv_card)

    # Card 3: Learning Scoreboard + Learn Folder
    lrn_card = _card()
    lrn_stack = StackPanel()
    lrn_hdr = DockPanel()
    lrn_hdr.Margin = Thickness(0, 0, 0, 6)
    btn_learn_folder = _btn("Learn Folder", margin_right=0)
    btn_learn_folder.ToolTip = "Select a local study folder (PDFs, images, DXF/DWG, exported .rfa) to ingest read-only for self-learning."
    DockPanel.SetDock(btn_learn_folder, Dock.Right)
    lrn_hdr.Children.Add(btn_learn_folder)
    lrn_hdr.Children.Add(_label("Self-Learning Scoreboard & Study Folders", bold=True, fg=_B_TXT_MAIN, size=13.0))
    lrn_stack.Children.Add(lrn_hdr)
    lbl_scoreboard = TextBlock()
    lbl_scoreboard.Text = "Scoreboard loads when backend is online."
    lbl_scoreboard.FontSize = 11.5
    lbl_scoreboard.Foreground = _B_TXT_MUTED
    lbl_scoreboard.TextWrapping = TextWrapping.Wrap
    lrn_stack.Children.Add(lbl_scoreboard)
    lrn_card.Child = lrn_stack
    page_settings.Children.Add(lrn_card)

    # Collapsed Expander 1: Logs
    logs_card = _card(padding=(12, 8, 12, 8))
    exp_logs = Expander()
    exp_logs.Header = "Logs (collapsed by default)"
    exp_logs.IsExpanded = False
    exp_logs.Foreground = _B_TXT_BODY
    log_box = TextBox()
    log_box.Height = 160
    log_box.Margin = Thickness(0, 8, 0, 0)
    log_box.IsReadOnly = True
    log_box.TextWrapping = TextWrapping.Wrap
    log_box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    exp_logs.Content = log_box
    logs_card.Child = exp_logs
    page_settings.Children.Add(logs_card)

    # Collapsed Expander 2: Advanced (Load Demo, raw Origin/px-ft, 2-Pt Scale, Check Layer)
    adv_card = _card(padding=(12, 8, 12, 8))
    exp_adv = Expander()
    exp_adv.Header = "Advanced (Calibration, Demo Fixture, Check Layer)"
    exp_adv.IsExpanded = False
    exp_adv.Foreground = _B_TXT_BODY
    adv_stack = StackPanel()
    adv_stack.Margin = Thickness(0, 10, 0, 2)

    adv_cal_row = StackPanel()
    adv_cal_row.Orientation = Orientation.Horizontal
    adv_cal_row.Margin = Thickness(0, 0, 0, 8)
    txt_ox = TextBox(); txt_ox.Width = 60; txt_ox.Margin = Thickness(0, 0, 8, 0)
    txt_oy = TextBox(); txt_oy.Width = 60; txt_oy.Margin = Thickness(0, 0, 8, 0)
    txt_ppf = TextBox(); txt_ppf.Width = 60; txt_ppf.Margin = Thickness(0, 0, 10, 0)
    btn_save_cal = _btn("Save Origin")
    btn_two_pt = _btn("2-Pt Scale")
    adv_cal_row.Children.Add(_label("Origin X (px):", fg=_B_TXT_MUTED))
    adv_cal_row.Children.Add(txt_ox)
    adv_cal_row.Children.Add(_label("Y:", fg=_B_TXT_MUTED))
    adv_cal_row.Children.Add(txt_oy)
    adv_cal_row.Children.Add(_label("px/ft:", fg=_B_TXT_MUTED))
    adv_cal_row.Children.Add(txt_ppf)
    adv_cal_row.Children.Add(btn_save_cal)
    adv_cal_row.Children.Add(btn_two_pt)
    adv_stack.Children.Add(adv_cal_row)

    adv_misc_row = StackPanel()
    adv_misc_row.Orientation = Orientation.Horizontal
    btn_load_fix = _btn("Load Demo", margin_right=14)
    chk_refs = CheckBox()
    chk_refs.Content = "Check Layer (BF__REF)"
    chk_refs.IsChecked = True
    chk_refs.VerticalAlignment = VerticalAlignment.Center
    chk_refs.Margin = Thickness(0, 0, 10, 0)
    btn_del_refs = _btn("Delete Check Layer", danger=True, margin_right=0)
    adv_misc_row.Children.Add(btn_load_fix)
    adv_misc_row.Children.Add(chk_refs)
    adv_misc_row.Children.Add(btn_del_refs)
    adv_stack.Children.Add(adv_misc_row)

    exp_adv.Content = adv_stack
    adv_card.Child = exp_adv
    page_settings.Children.Add(adv_card)

    pages_host.Children.Add(page_settings_scroll)
    main_grid.Children.Add(pages_host)

    shell_grid.Children.Add(main_grid)
    win.Content = shell_grid

    # ============================================================
    # NAVIGATION & HELPERS
    # ============================================================
    def _log(msg):
        log_box.AppendText(msg + "\n")
        log_box.ScrollToEnd()

    def _switch_page(page_key):
        if state.get("busy") and page_key != state.get("activePage"):
            return
        state["activePage"] = page_key
        page_autorun_scroll.Visibility = Visibility.Visible if page_key == "autorun" else Visibility.Collapsed
        page_manual_scroll.Visibility = Visibility.Visible if page_key == "manual" else Visibility.Collapsed
        page_settings_scroll.Visibility = Visibility.Visible if page_key == "settings" else Visibility.Collapsed
        for key, nav_b in (("autorun", btn_nav_auto), ("manual", btn_nav_manual), ("settings", btn_nav_settings)):
            if key == page_key:
                nav_b.Background = _B_GREEN
                nav_b.BorderBrush = _B_GREEN_DK
                nav_b.Foreground = _B_TXT_MAIN
            else:
                nav_b.Background = _B_BG_BTN
                nav_b.BorderBrush = _B_BORDER
                nav_b.Foreground = _B_TXT_BODY

    def _on_exit(sender, args):
        if state.get("busy"):
            ans = MessageBox.Show(
                "A Beamforge run is currently active. Cancel and close the panel?",
                "Confirm Exit", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            if ans != MessageBoxResult.Yes:
                return
            state["cancelRequested"] = True
        win.Close()

    btn_nav_auto.Click += lambda s, a: _switch_page("autorun")
    btn_nav_manual.Click += lambda s, a: _switch_page("manual")
    btn_nav_settings.Click += lambda s, a: _switch_page("settings")
    btn_nav_exit.Click += _on_exit
    btn_open_cal.Click += lambda s, a: (_switch_page("settings"), setattr(exp_adv, "IsExpanded", True))

    def _style_chip(chip, txt, state_name, label_override=None):
        if label_override is not None:
            txt.Text = label_override
        if state_name == "done":
            chip.Background = _B_GREEN_BG; chip.BorderBrush = _B_GREEN; txt.Foreground = _B_GREEN
        elif state_name == "active":
            chip.Background = _B_BLUE_BG; chip.BorderBrush = _B_BLUE; txt.Foreground = _B_BLUE
        elif state_name == "error":
            chip.Background = _B_RED_BG; chip.BorderBrush = _B_RED; txt.Foreground = _B_RED
        elif state_name == "warn":
            chip.Background = _B_AMBER_BG; chip.BorderBrush = _B_AMBER; txt.Foreground = _B_AMBER
        else:
            chip.Background = _B_BG_INPUT; chip.BorderBrush = _B_BORDER; txt.Foreground = _B_TXT_MUTED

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
            prog.Foreground = _B_GREEN; lbl_prog_stage.Foreground = _B_GREEN; lbl_prog_pct.Foreground = _B_GREEN
        elif status == "error":
            prog.Foreground = _B_RED; lbl_prog_stage.Foreground = _B_RED; lbl_prog_pct.Foreground = _B_RED
        elif status == "cancelled":
            prog.Foreground = _B_AMBER; lbl_prog_stage.Foreground = _B_AMBER; lbl_prog_pct.Foreground = _B_AMBER
        else:
            prog.Foreground = _B_BLUE; lbl_prog_stage.Foreground = _B_BLUE; lbl_prog_pct.Foreground = _B_BLUE
        for i, pname in enumerate(phase_names):
            if status == "done" or i < active_phase:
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
        built_done = bool(state["builtDone"])
        is_upper = float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or ""))

        if built_done or approved:
            step = 4
        elif calibrated and has_ext:
            step = 3
        elif has_ext:
            step = 2
        else:
            step = 1
        state["currentStep"] = step

        for i, sl in enumerate(step_labels):
            snum = i + 1
            if built_done or snum < step:
                _style_chip(step_chips[i], step_chip_txts[i], "done", "✓ " + sl)
            elif snum == step:
                _style_chip(step_chips[i], step_chip_txts[i], "active", "● " + sl)
            else:
                _style_chip(step_chips[i], step_chip_txts[i], "idle", sl)

        cards = (
            (1, step1_card, step1_hdr),
            (2, step2_card, step2_hdr),
            (3, step3_card, step3_hdr),
            (4, step4_card, step4_hdr),
        )
        for snum, card, hdr_txt in cards:
            if built_done or snum < step:
                card.BorderBrush = _B_GREEN; hdr_txt.Foreground = _B_GREEN
            elif snum == step:
                card.BorderBrush = _B_BLUE; hdr_txt.Foreground = _B_BLUE
            else:
                card.BorderBrush = _B_BORDER; hdr_txt.Foreground = _B_TXT_MUTED

        # Lock sidebar switch & mutating buttons while running (Cancel/Stop stays enabled!)
        btn_nav_auto.IsEnabled = not busy
        btn_nav_manual.IsEnabled = not busy
        btn_nav_settings.IsEnabled = not busy
        btn_ar_folder.IsEnabled = not busy
        btn_ar_pdf.IsEnabled = not busy
        btn_ar_files.IsEnabled = not busy
        btn_ar_stop.IsEnabled = busy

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
            lbl_build_hint.Foreground = _B_BLUE
        elif built_done:
            lbl_build_hint.Text = "Built — use Start Over / Next Floor."
            lbl_build_hint.Foreground = _B_GREEN
        else:
            lbl_build_hint.Text = "Locked until Step 3 approved."
            lbl_build_hint.Foreground = _B_TXT_MUTED

        if calibrated:
            c = state["calibration"]
            cal_status.Text = "Origin locked: ({0:g}, {1:g}) px @ {2:g} px/ft{3}".format(
                c["originXPx"], c["originYPx"], c["pixelsPerFoot"],
                "  (locked)" if approved else "")
            cal_status.Foreground = _B_GREEN
        elif has_ext:
            cal_status.Text = "Step 2: Align to L1 or Edit Calibration (Advanced)."
            cal_status.Foreground = _B_AMBER
        else:
            cal_status.Text = "Waiting for Step 1."
            cal_status.Foreground = _B_TXT_MUTED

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
            new_w = max(560.0, float(win.ActualWidth) - 260.0)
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

    def _set_agent_chip(ag_key, status_txt, meta_txt=None):
        tup = agent_chips.get(ag_key)
        if not tup:
            return
        cb, ct, cdot, ag_label = tup
        if status_txt == "PASS":
            cb.Background = _B_GREEN_BG; cb.BorderBrush = _B_GREEN; cdot.Fill = _B_GREEN; ct.Foreground = _B_GREEN
        elif status_txt in ("DEGRADED", "READY"):
            cb.Background = _B_AMBER_BG; cb.BorderBrush = _B_AMBER; cdot.Fill = _B_AMBER; ct.Foreground = _B_AMBER
        elif status_txt in ("DISABLED", "ERROR"):
            cb.Background = _B_RED_BG; cb.BorderBrush = _B_RED; cdot.Fill = _B_RED; ct.Foreground = _B_RED
        else:
            cb.Background = _B_SLATE_BG; cb.BorderBrush = _B_BORDER; cdot.Fill = _B_SLATE; ct.Foreground = _B_TXT_MUTED
        try:
            cb.ToolTip = "{0}: {1}".format(ag_label, status_txt) + ("" if not meta_txt else " · " + meta_txt)
        except Exception:
            pass
        prow = state["providerRows"].get(ag_key)
        if prow:
            pdot, pstatus, pmeta = prow
            pstatus.Text = status_txt
            pdot.Fill = cdot.Fill
            pstatus.Foreground = ct.Foreground
            if meta_txt is not None:
                pmeta.Text = meta_txt

    def _refresh_scoreboard():
        if headless:
            return
        try:
            sb = _backend_request(env, "GET", "/api/learning/scoreboard", timeout_sec=4)
            rows = sb.get("scoreboard") or sb.get("providers") or []
            if rows:
                parts = []
                for r in rows[:6]:
                    pname = r.get("provider") or r.get("name") or "?"
                    acc = r.get("accuracy")
                    votes = r.get("totalVotes") or r.get("votes") or 0
                    acc_s = "{0:.1f}%".format(float(acc) * 100.0) if acc is not None else "—"
                    parts.append("{0}: {1} ({2}v)".format(pname, acc_s, votes))
                lbl_scoreboard.Text = " · ".join(parts)
            else:
                lbl_scoreboard.Text = "No scoreboard rows yet. Run extraction or Learn Folder to collect evidence."
        except Exception as ex:
            lbl_scoreboard.Text = "Scoreboard unavailable: " + str(ex)

    def _refresh_team_status():
        if headless:
            return
        try:
            info = _backend_request(env, "GET", "/api/ai/providers", timeout_sec=4)
            by_name = dict((p.get("name", "").lower(), p) for p in (info.get("providers") or []))
            blocked = set(x.lower() for x in (info.get("blockedProviders") or []))
            for ag_key in ("gemini", "groq", "zai", "openrouter", "cloudflare", "sambanova"):
                p = by_name.get(ag_key)
                if ag_key in blocked:
                    _set_agent_chip(ag_key, "DISABLED", "session-disabled")
                elif p:
                    hs = str(p.get("healthStatus") or "").upper()
                    if not hs:
                        hs = "READY" if p.get("configured") else "OFFLINE"
                    meta = "model={0} · last={1} · {2}ms".format(
                        p.get("model") or "—", p.get("lastStatus") or "—", p.get("lastLatencyMs") or 0)
                    if p.get("lastError"):
                        meta += " · " + str(p.get("lastError"))[:64]
                    _set_agent_chip(ag_key, hs, meta)
                else:
                    _set_agent_chip(ag_key, "OFFLINE", "not configured")
            laya_url = (info.get("layaBaseUrl") or "http://127.0.0.1:8791").rstrip("/")
            try:
                _resp_laya = urllib2.urlopen(laya_url + "/health", timeout=1.5)
                _resp_laya.read()
                _set_agent_chip("laya", "PASS", laya_url)
            except Exception:
                _set_agent_chip("laya", "OFFLINE", "optional local tie-breaker")
        except Exception:
            for ag_key, _ in _PROVIDERS:
                _set_agent_chip(ag_key, "OFFLINE", "backend unreachable")

    def _on_probe_providers(sender, args):
        if headless:
            return
        _log("Probing configured AI providers (single shot)...")
        try:
            res = _backend_request(env, "POST", "/api/ai/providers/probe", {}, timeout_sec=45)
            for p in (res.get("results") or res.get("providers") or []):
                k = str(p.get("provider") or p.get("name") or "").lower()
                st = str(p.get("status") or p.get("healthStatus") or "OFFLINE").upper()
                mdl = p.get("resolvedModel") or p.get("model") or "—"
                meta = "{0} · {1}ms".format(mdl, p.get("latencyMs") or p.get("lastLatencyMs") or 0)
                err_txt = p.get("message") or p.get("error")
                if err_txt and st != "PASS":
                    meta += " · " + str(err_txt)[:64]
                _set_agent_chip(k, st, meta)
            _log("Provider probe complete.")
        except Exception as ex:
            _log("Provider probe failed: " + str(ex))

    btn_probe.Click += _on_probe_providers

    def _load_calibration_from_backend():
        if headless or not state["floorId"]:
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
        if not project_id or headless:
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
        if headless:
            return
        try:
            projs = _backend_request(env, "GET", "/api/projects", timeout_sec=5)
            health_lbl.Text = "Backend OK"
            health_lbl.Foreground = _B_GREEN
            backend_dot.Fill = _B_GREEN
            state["projects"] = projs
            cmb_proj.Items.Clear()
            for p in projs:
                cmb_proj.Items.Add(p.get("name") or p.get("id"))
            if projs:
                cmb_proj.SelectedIndex = 0
                lbl_top_proj.Text = "Project: " + str(projs[0].get("name") or projs[0].get("id"))
            else:
                lbl_top_proj.Text = "Project: none"
                _log("No projects yet — click '+ Project' in Manual Run.")
            _refresh_team_status()
            _refresh_scoreboard()
        except Exception as ex:
            health_lbl.Text = "Backend OFFLINE"
            health_lbl.Foreground = _B_RED
            backend_dot.Fill = _B_RED
            for ag_key, _ in _PROVIDERS:
                _set_agent_chip(ag_key, "OFFLINE", "backend offline")
            _log("Backend offline (" + str(ex) + "). Click 'Start Backend'.")

    def _on_proj_changed(sender, args):
        idx = cmb_proj.SelectedIndex
        if 0 <= idx < len(state["projects"]):
            pname = state["projects"][idx].get("name") or state["projects"][idx]["id"]
            state["projectName"] = pname
            lbl_top_proj.Text = "Project: " + str(pname)
            _load_floors_for_project(state["projects"][idx]["id"])

    def _get_image_size(path):
        try:
            if path and os.path.isfile(path):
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
        ok, msg = _start_backend_process(env)
        _log(msg)
        if ok:
            for _ in range(10):
                try:
                    _backend_request(env, "GET", "/api/projects", timeout_sec=2)
                    break
                except Exception:
                    _time.sleep(0.4)
            _check_health_and_load()

    btn_start_backend.Click += _on_start_backend

    # Auto-Run intake + gallery wired via module-level helpers (keeps IronPython 2.7 closure cells well below 128!)
    _ar_ui = {
        "prog": ar_prog, "prog_lbl": ar_prog_lbl, "lbl_source": lbl_ar_source,
        "row_intake": ar_row_intake, "row_gf": ar_row_gf, "row_upper": ar_row_upper,
        "row_verify": ar_row_verify, "row_sel": ar_row_sel,
        "btn_start": btn_ar_start, "btn_stop": btn_ar_stop, "slot": ar_gallery_slot,
        "pal": {"green": _B_GREEN, "blue": _B_BLUE, "amber": _B_AMBER, "red": _B_RED,
                "border": _B_BORDER, "main": _B_TXT_MAIN, "muted": _B_TXT_MUTED},
        "timer": None,
    }

    _ar_dctx = {
        "env": env, "state": state, "ar_ui": _ar_ui, "log": _log,
        "doc": doc, "run_in_revit": _run_in_revit, "dispatcher": win.Dispatcher,
        "runId": None, "queue": [], "cancelled": False, "pausedPayload": None,
        "get_opts": lambda: {
            "floorHeightFt": float(txt_ht.Text or state.get("floorHeightFt") or 10.0),
            "allowBrick": bool(chk_allow_brick.IsChecked),
            "wallBaseToPlinth": bool(chk_plinth.IsChecked),
            "trimTopFloorColumnsToBeamTop": bool(chk_trim_cols.IsChecked),
            "addRoofSlab": bool(chk_roof_slab.IsChecked),
        },
    }

    def _do_ar_resume(rid, retry_only):
        if not rid:
            return
        try:
            res = _backend_request(env, "POST", "/api/autorun/runs/{0}/resume".format(rid), {"retryFailedOnly": bool(retry_only)})
            _apply_autorun_snapshot(res)
            _start_ar_poll()
            # Resume ONLY non-done floors sequentially (checkpoint-verified!)
            if not headless:
                rem = [i for i in (res.get("items") or []) if i.get("role") in ("ground_plan", "upper_plan") and i.get("itemState") not in ("done", "skipped")]
                rem.sort(key=lambda x: int(x.get("floorOrder") or 0))
                _ar_dctx["runId"] = rid
                _ar_dctx["cancelled"] = False
                _ar_dctx["pausedPayload"] = None
                _ar_dctx["queue"] = rem
                state["cancelRequested"] = False
                if rem:
                    _ar_dispatch_step(_ar_dctx)
        except Exception as ex_r:
            _log("Resume failed: " + str(ex_r))

    def _apply_autorun_snapshot(snap):
        _apply_autorun_snapshot_impl(
            snap, _ar_ui, state, _ar_ui["pal"], _apply_row_status, _update_gates,
            lambda rs: _render_step_gallery_panel(
                _ar_ui["slot"], rs, _ar_ui["pal"], _card, _btn, _do_ar_resume,
                on_resolve_sel_fn=lambda: _ar_resolve_selector_impl(_ar_dctx)))

    _ar_dctx["apply_snap"] = _apply_autorun_snapshot

    def _stop_ar_poll():
        try:
            if _ar_ui["timer"] is not None:
                _ar_ui["timer"].Stop()
                _ar_ui["timer"] = None
        except Exception:
            pass

    def _start_ar_poll():
        if headless:
            return
        _stop_ar_poll()
        try:
            from System import TimeSpan
            from System.Windows.Threading import DispatcherTimer
            tm = DispatcherTimer()
            tm.Interval = TimeSpan.FromMilliseconds(1500)
            def _on_tick(s, a):
                rid = state.get("autoRunId")
                if not rid:
                    _stop_ar_poll()
                    return
                try:
                    snap = _backend_request(env, "GET", "/api/autorun/runs/{0}".format(rid), timeout_sec=5)
                    _apply_autorun_snapshot(snap)
                    if str((snap.get("job") or {}).get("state") or "") in ("completed", "failed", "canceled"):
                        _stop_ar_poll()
                except Exception as ex_p:
                    _log("Auto-Run poll warning: " + str(ex_p))
            tm.Tick += _on_tick
            _ar_ui["timer"] = tm
            tm.Start()
        except Exception as ex_t:
            _log("Auto-Run timer warning: " + str(ex_t))

    _ar_h_folder, _ar_h_pdf, _ar_h_files, _ar_h_start, _ar_h_stop = _make_ar_handlers(
        _ar_ui, state, env, _log, _apply_row_status, _apply_autorun_snapshot,
        _start_ar_poll, _stop_ar_poll, lambda s, a: _on_cancel(s, a), txt_w1, txt_w2, chk_allow_brick, headless, dispatch_ctx=_ar_dctx)
    btn_ar_folder.Click += _ar_h_folder
    btn_ar_pdf.Click += _ar_h_pdf
    btn_ar_files.Click += _ar_h_files
    btn_ar_start.Click += _ar_h_start
    btn_ar_stop.Click += _ar_h_stop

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
                if float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or "")):
                    _set_progress(68, "Phase 2/6 — Aligning upper floor origin to Level 1...", active_phase=1, status="running")
                    _on_auto_align(None, None)
                _set_progress(100, "Step 1 complete — proceed to Step 2 / Step 3.", active_phase=1, status="done")
            except Exception as ex:
                _log("Upload & Analyze failed: " + str(ex))
                _set_progress(0, "Extraction failed — check Settings -> Logs.", active_phase=0, status="error")
            finally:
                state["busy"] = False
                _update_gates()
                _redraw_canvas()

    btn_upload.Click += _on_upload

    def _on_learn_folder(sender, args):
        try:
            clr.AddReference("System.Windows.Forms")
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
                _refresh_scoreboard()
        except Exception as ex:
            _log("Learn Folder failed: " + str(ex))

    btn_learn_folder.Click += _on_learn_folder

    def _on_auto_run(sender, args):
        if not state["floorId"]:
            _log("Select an active floor before running Auto-Run.")
            return
        if not state.get("elements"):
            _on_upload(None, None)
        if not state.get("elements"):
            _log("Auto-Run stopped: no extracted elements found.")
            return
        is_upper = float(state.get("levelElevationFt") or 0.0) > 0.1 or ("2" in str(state.get("floorName") or ""))
        if is_upper and not state.get("calibration"):
            try:
                _on_auto_align(None, None)
            except Exception:
                pass
        if not state.get("calibration"):
            _log("Auto-Run paused: set Origin X/Y & px/ft in Settings -> Advanced, then click Auto-Run again.")
            return
        if is_upper:
            try:
                _on_extend_cols(None, None)
            except Exception:
                pass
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
        _switch_page("manual")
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
                img_w = float(state.get("imageWPx") or 709.0)
                img_h = float(state.get("imageHPx") or 1050.0)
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
        if img_path:
            state["planPath"] = img_path
            iw, ih = _get_image_size(img_path)
            if iw > 0 and ih > 0:
                state["imageWPx"] = iw
                state["imageHPx"] = ih
            if state["floorId"] and not state.get("planId"):
                try:
                    up = _upload_plan_file(env, state["floorId"], img_path)
                    state["planId"] = (up.get("plan") or {}).get("id")
                except Exception:
                    pass
        state["elements"] = extraction_to_elements(
            ext, float(txt_w1.Text or 10), float(txt_w2.Text or 5), float(txt_c1.Text or 10), float(txt_ht.Text or 10), keep_fixture_widths=True
        )
        if state["floorId"]:
            _sync_elements_to_backend(state["floorId"], state["elements"])
        pre = builder.prepare_floor_elements_for_build(
            state["elements"], existing_grids=ext.get("grids") or [], is_upper_floor=is_l2,
            floor_prefix="L2" if is_l2 else "GF",
        )
        blockages = pre.get("blockages") or []
        state["flaggedWallIds"] = set(b["wallId"].split("__S")[0] for b in blockages if b.get("wallId"))
        state["approved"] = False
        _log("Loaded fixture '{0}': {1} elements (upper={2}).".format(fx_name, len(state["elements"]), is_l2))
        if not state["calibration"]:
            if is_l2:
                txt_ox.Text = "54"; txt_oy.Text = "129.5"; txt_ppf.Text = "16.5"
            else:
                txt_ox.Text = "14"; txt_oy.Text = "164"; txt_ppf.Text = "16.5"
        _switch_page("manual")
        _update_gates()
        _redraw_canvas()

    def _on_extend_cols(sender, args):
        if not state["floorId"]:
            _log("Select an upper floor (e.g. Level 2) before extending exterior columns.")
            return
        try:
            if state["elements"]:
                _sync_elements_to_backend(state["floorId"], state["elements"])
            res = _backend_request(env, "POST", "/api/floors/{0}/extend-columns-from-below".format(state["floorId"]), {})
            _log("EXTEND L1 EXTERIOR COLUMNS: extended={0}, alreadyPresent={1}, skippedInternalOrCanopy={2} ({3}), keptUpperInternal={4}".format(
                res.get("extendedExteriorCount", 0), res.get("alreadyPresentCount", 0),
                res.get("skippedInternalOrCanopyCount", 0), ", ".join(res.get("skippedLowerColumnIds") or []),
                res.get("keptUpperInternalCount", 0)))
            for w in (res.get("openingClearanceWarnings") or []):
                _log("  [CLEARANCE WARN] " + str(w))
            ext_cols = res.get("extendedColumns") or []
            if ext_cols:
                existing_ids = set(e.get("id") for e in (state["elements"] or []) if e.get("id"))
                for ec in ext_cols:
                    if ec.get("id") not in existing_ids:
                        state["elements"].append(ec)
                        existing_ids.add(ec.get("id"))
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
        allow_brick = bool(chk_allow_brick.IsChecked)
        ext_mat = "brick" if allow_brick else "concrete-smooth"
        wall_plinth = bool(chk_plinth.IsChecked)
        trim_top_cols = bool(chk_trim_cols.IsChecked)
        add_roof_slab = bool(chk_roof_slab.IsChecked)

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

        state["cancelRequested"] = False
        _set_progress(15, "Phase 3/6 — Queued build in Revit 2024 ExternalEvent...", active_phase=2, status="running")

        floor_meta = {
            "floorId": floor_id_val, "floorName": floor_name,
            "levelElevationFt": floor_elev_ft, "floorHeightFt": floor_ht,
            "isUpperFloor": is_upper_floor,
        }
        build_opts = {
            "allowBrick": allow_brick,
            "wallBaseToPlinth": wall_plinth,
            "trimTopFloorColumnsToBeamTop": trim_top_cols,
            "addRoofSlab": add_roof_slab,
            "captureThumb": False,
        }

        def _do_build(uiapp):
            try:
                uidoc = uiapp.ActiveUIDocument if uiapp is not None else None
                active_doc = uidoc.Document if uidoc is not None else doc
                res = _execute_floor_build_in_revit(
                    active_doc, env, floor_meta, elems, pre, raw_grids, build_opts,
                    progress_cb=_set_progress,
                    log_cb=_log,
                    cancel_check=lambda: bool(state.get("cancelRequested")),
                )
                if res.get("detailRefs"):
                    state["detailRefs"] = res["detailRefs"]
                if res.get("cancelled"):
                    return
                if not res.get("gateOk", True):
                    return
                if res.get("error") and not res.get("ok") and res.get("queriedCount") is None:
                    _log("BUILD ERROR: " + str(res["error"]))
                    _set_progress(prog.Value, "Build failed: " + str(res["error"]), active_phase=4, status="error")
                    return
                state["builtDone"] = True
                _set_progress(100, "Succeeded — new={0} updated={1} skipped={2} invalid={3} (read-back {4}/{5}, disconnected={6}).".format(
                    res.get("newCount", 0), res.get("updatedCount", 0), res.get("skippedCount", 0),
                    res.get("invalidCount", 0), res.get("queriedCount", 0), res.get("expectedCount", len(elems)),
                    res.get("disconnectedCount", 0)), active_phase=5, status="done")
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

    _switch_page(initial_page)
    _update_gates()

    # Expose handles cleanly for headless screenshot/verification harnesses & show_panel
    handles = {
        "switch_page": _switch_page,
        "set_agent_chip": _set_agent_chip,
        "apply_row_status": _apply_row_status,
        "check_health_and_load": _check_health_and_load,
        "health_lbl": health_lbl,
        "backend_dot": backend_dot,
        "lbl_top_proj": lbl_top_proj,
        "ar_rows": {
            "intake": ar_row_intake,
            "gf": ar_row_gf,
            "upper": ar_row_upper,
            "verify": ar_row_verify,
            "sel": ar_row_sel,
        },
        "ar_prog": ar_prog,
        "ar_prog_lbl": ar_prog_lbl,
        "apply_autorun_snapshot": _apply_autorun_snapshot,
    }
    if return_handles:
        return win, handles
    return win


def show_panel(doc=None, floor_id=None, run_id=None):
    """Open the complete modeless Beamforge WPF workflow panel inside Revit 2024."""
    win, handles = build_panel_window(doc=doc, floor_id=floor_id, run_id=run_id, headless=False, return_handles=True)
    win.Show()
    try:
        handles["check_health_and_load"]()
    except Exception:
        pass
    return win
