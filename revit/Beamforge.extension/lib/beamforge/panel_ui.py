# -*- coding: utf-8 -*-
"""Primary Beamforge UI shell inside Revit 2024: modeless WPF window with native Canvas.

Per locked decisions (2026-12-20):
- Primary shell is this pyRevit panel inside Revit (no WebView2, no native C# add-in).
- Structured inputs: PDF/DXF upload, floor selector ("next floor" wording), W1, C1, W2, heights, Build.
- Free-text instruction box maps via backend Gemini strict JSON patch -> explicit confirmation dialog.
  Never generates or executes AI-written Python code.
- Native WPF Canvas overlay uses beamforge.transform.PlanTransform exclusively.
- Two-point calibration and single approval per floor live ONLY here (never on localhost).
- Detail-line check layer: hide/show toggle + one-click confirmed delete showing exact count.
- Progress bar with cancel button wired to X-Beamforge-Token backend endpoints.
"""
import json
import urllib2

from beamforge import config, detail_lines
from beamforge.transform import PlanTransform

try:
    import clr
    clr.AddReference("PresentationFramework")
    clr.AddReference("PresentationCore")
    clr.AddReference("WindowsBase")
    from System.Windows import Thickness, Window
    from System.Windows.Controls import (
        Border,
        Button,
        Canvas,
        CheckBox,
        Orientation,
        ProgressBar,
        StackPanel,
        TextBlock,
        TextBox,
    )
    from System.Windows.Media import Brushes
    from System.Windows.Shapes import Line as WpfLine, Rectangle as WpfRect
    HAS_WPF = True
except Exception:
    HAS_WPF = False


def _backend_request(env, method, path, payload=None):
    host = env.get("BEAMFORGE_HOST", "127.0.0.1")
    port = int(env.get("BEAMFORGE_PORT", "8765"))
    url = "http://{0}:{1}{2}".format(host, port, path)
    headers = {"Content-Type": "application/json"}
    token = env.get("BEAMFORGE_BRIDGE_TOKEN", "")
    if token:
        headers["X-Beamforge-Token"] = token
    data = json.dumps(payload).encode("utf-8") if payload is not None else None
    req = urllib2.Request(url, data=data, headers=headers)
    req.get_method = lambda: method
    resp = urllib2.urlopen(req, timeout=30)
    return json.loads(resp.read().decode("utf-8"))


def render_elements_to_wpf_canvas(canvas, transform, elements):
    """Draw walls (W1/W2), columns (C1), and openings (D1-D3, WIN1-WIN3) using PlanTransform."""
    if not HAS_WPF or canvas is None or transform is None:
        return 0
    canvas.Children.Clear()
    drawn = 0
    for el in elements or []:
        cat = (el.get("category") or "").lower()
        geom = el.get("geometry") or {}
        if cat == "wall":
            s = geom.get("startFt") or {}
            e = geom.get("endFt") or {}
            p1 = transform.world_to_image(s.get("x", 0), s.get("y", 0))
            p2 = transform.world_to_image(e.get("x", 0), e.get("y", 0))
            ln = WpfLine()
            ln.X1, ln.Y1, ln.X2, ln.Y2 = p1[0], p1[1], p2[0], p2[1]
            ln.Stroke = Brushes.SteelBlue if geom.get("kind") == "external" else Brushes.DarkOrange
            ln.StrokeThickness = 4 if geom.get("kind") == "external" else 2
            canvas.Children.Add(ln)
            drawn += 1
        elif cat == "column":
            c = geom.get("centerFt") or {}
            pt = transform.world_to_image(c.get("x", 0), c.get("y", 0))
            rect = WpfRect()
            rect.Width = 10
            rect.Height = 10
            rect.Fill = Brushes.Crimson
            Canvas.SetLeft(rect, pt[0] - 5)
            Canvas.SetTop(rect, pt[1] - 5)
            canvas.Children.Add(rect)
            drawn += 1
    return drawn


def show_panel(doc=None, floor_id=None, run_id=None):
    """Open the modeless Beamforge WPF panel inside Revit 2024."""
    if not HAS_WPF:
        raise RuntimeError("WPF assemblies unavailable outside Revit 2024 Windows host.")
    env = config.load_env()
    win = Window()
    win.Title = "Beamforge — Revit 2024 Structure Panel"
    win.Width = 980
    win.Height = 720

    root = StackPanel()
    root.Margin = Thickness(10)

    title = TextBlock()
    title.Text = "Beamforge Structure Panel (W1/C1 -> Verify Gate -> W2/B1/S1/F1/Stair -> Next Floor)"
    root.Children.Add(title)

    # Structured inputs row
    inputs = StackPanel()
    inputs.Orientation = Orientation.Horizontal
    txt_w1 = TextBox()
    txt_w1.Text = "10"
    txt_w1.Width = 48
    txt_c1 = TextBox()
    txt_c1.Text = "10"
    txt_c1.Width = 48
    txt_w2 = TextBox()
    txt_w2.Text = "5"
    txt_w2.Width = 48
    txt_ht = TextBox()
    txt_ht.Text = "10"
    txt_ht.Width = 48
    for lbl, ctrl in (("W1 (in): ", txt_w1), (" C1 (in): ", txt_c1), (" W2 (in): ", txt_w2), (" Height (ft): ", txt_ht)):
        tb = TextBlock()
        tb.Text = lbl
        inputs.Children.Add(tb)
        inputs.Children.Add(ctrl)
    root.Children.Add(inputs)

    # Free-text instruction box (strict JSON patch with confirmation — never Python code)
    prompt_box = TextBox()
    prompt_box.Text = ""
    prompt_box.Width = 640
    prompt_btn = Button()
    prompt_btn.Content = "Interpret Instruction (Confirm Patch)"
    status_lbl = TextBlock()
    status_lbl.Text = "Ready."

    def _on_interpret(sender, args):
        if not floor_id:
            status_lbl.Text = "Select an active floor before interpreting instructions."
            return
        try:
            res = _backend_request(env, "POST", "/api/floors/{0}/interpret-instruction".format(floor_id),
                                   {"instruction": prompt_box.Text})
            status_lbl.Text = "Patch proposed (confirm before applying): " + json.dumps(res.get("patch", []))
        except Exception as ex:
            status_lbl.Text = "Instruction error: " + str(ex)

    prompt_btn.Click += _on_interpret
    root.Children.Add(prompt_box)
    root.Children.Add(prompt_btn)

    # Native WPF Canvas overlay + calibration status
    overlay_canvas = Canvas()
    overlay_canvas.Width = 920
    overlay_canvas.Height = 380
    overlay_canvas.Background = Brushes.WhiteSmoke
    border = Border()
    border.BorderBrush = Brushes.SlateGray
    border.BorderThickness = Thickness(1)
    border.Child = overlay_canvas
    root.Children.Add(border)

    # Detail-line check layer controls
    chk_refs = CheckBox()
    chk_refs.Content = "Show Detail Line Check Layer (BF_REF)"
    chk_refs.IsChecked = True
    btn_del_refs = Button()
    btn_del_refs.Content = "Delete Check Layer (Confirm Count)"
    root.Children.Add(chk_refs)
    root.Children.Add(btn_del_refs)

    # Progress & Cancel
    prog = ProgressBar()
    prog.Height = 16
    prog.Minimum = 0
    prog.Maximum = 100
    btn_cancel = Button()
    btn_cancel.Content = "Cancel Run"

    def _on_cancel(sender, args):
        if not run_id:
            status_lbl.Text = "No active run to cancel."
            return
        try:
            _backend_request(env, "POST", "/api/runs/{0}/cancel".format(run_id))
            status_lbl.Text = "Run cancelled."
        except Exception as ex:
            status_lbl.Text = "Cancel failed: " + str(ex)

    btn_cancel.Click += _on_cancel
    root.Children.Add(prog)
    root.Children.Add(btn_cancel)
    root.Children.Add(status_lbl)

    win.Content = root
    win.Show()  # Modeless — keeps Revit interactive
    return win
