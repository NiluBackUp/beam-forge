# -*- coding: utf-8 -*-
"""Beamforge 6-step wizard UI: 1 Intake, 2 Assign, 3 Overlay, 4 Validate, 5 Build, 6 QA.

Classic Revit legacy light look only (no dark sidebar). Big clear buttons, plain English errors,
underlay scale calibration, overlay diff heatmap, clickable revision cloud list, separate counters,
standalone offline badge / serial status (in the top bar), undo, save draft, and keyboard shortcuts.
IronPython 2.7 safe: no f-strings, no nonlocal, no keyword-only arguments.
"""
import json
import math
import os
import time as _time
try:
    import urllib
    import urllib2
except ImportError:
    import urllib.parse as urllib
    import urllib.request as urllib2
import uuid

from beamforge.transform import PlanTransform
from beamforge.sketch2bim_pipeline import build_pipeline_summary
from beamforge.architecture_phase import get_architecture_status_line

try:
    import clr
    clr.AddReference("PresentationFramework")
    clr.AddReference("PresentationCore")
    clr.AddReference("WindowsBase")
    from System import Uri, UriKind
    from System.Windows import FontWeights, HorizontalAlignment, TextWrapping, Thickness, VerticalAlignment, Visibility
    from System.Windows.Controls import (
        Border, Button, Canvas, CheckBox, GroupBox, Orientation, ProgressBar, ScrollBarVisibility,
        ScrollViewer, StackPanel, TextBlock, TextBox, WrapPanel,
    )
    from System.Windows.Media import Brushes, Color, SolidColorBrush
    from System.Windows.Media.Imaging import BitmapCacheOption, BitmapImage
    from System.Windows.Shapes import Rectangle as WpfRect
    from System.Windows.Input import Key, Keyboard, ModifierKeys
    HAS_WPF = True
except Exception:
    HAS_WPF = False

_HEX_BORDER = "#ABADB3"
_HEX_TEXT = "#1A1A1A"
_HEX_MUTED = "#555555"
_HEX_GREEN = "#107C10"
_HEX_RED = "#A80000"
_HEX_AMBER = "#9A5B00"


def _hex_brush(hex_str):
    h = hex_str.lstrip("#")
    return SolidColorBrush(Color.FromRgb(int(h[0:2], 16), int(h[2:4], 16), int(h[4:6], 16)))


def build_wizard(ctx):
    """Build the 6 wizard pages inside the existing panel window. Returns handles dict."""
    if not HAS_WPF:
        return {}
    env = ctx["env"]; state = ctx["state"]; log = ctx["log"]
    pal = ctx["pal"]
    page_map = ctx["wiz_page_map"]
    backend = ctx["backend_request"]
    plain_error = ctx["plain_error"]
    switch_page = ctx["switch_page"]
    update_gates = ctx["update_gates"]
    refresh_reg_ui = ctx["refresh_reg_ui"]
    render_register_rows = ctx["render_register_rows"]
    save_register = ctx["save_register_to_backend"]
    apply_ar_snap = ctx["apply_ar_snap"]
    headless = bool(ctx.get("headless"))

    wiz = state.setdefault("wiz", {})
    for key, default in (("issues", []), ("heatmap", None), ("selectedIssue", None), ("undo", []),
                         ("twoPtActive", False), ("twoPtFirstPx", None),
                         ("counters", {"planned": 0, "verified": 0, "derived": 0, "new": 0})):
        wiz.setdefault(key, default)
    wiz["draftPath"] = os.path.join(
        env.get("BEAMFORGE_DATA_DIR") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "Beamforge"),
        "wizard_draft.json")

    def _lbl(text, bold=False, fg=None, size=11.0, mr=0):
        t = TextBlock(); t.Text = text; t.FontSize = size
        t.Foreground = fg if fg is not None else _hex_brush(_HEX_TEXT)
        if bold: t.FontWeight = FontWeights.SemiBold
        t.Margin = Thickness(0, 0, mr, 0); t.VerticalAlignment = VerticalAlignment.Center
        return t

    def _group(title):
        gb = GroupBox(); gb.Header = title; gb.Margin = Thickness(0, 0, 0, 6); gb.Padding = Thickness(6)
        gb.Background = Brushes.White; gb.BorderBrush = _hex_brush(_HEX_BORDER); gb.BorderThickness = Thickness(1)
        sp = StackPanel(); sp.Margin = Thickness(3); gb.Content = sp
        return gb, sp

    def _big(txt, tip=None, width=None):
        b = Button(); b.Content = txt; b.Height = 30; b.MinWidth = 120
        b.Padding = Thickness(10, 0, 10, 0); b.Margin = Thickness(0, 0, 6, 5); b.FontSize = 11.5
        b.FontWeight = FontWeights.SemiBold
        if width: b.Width = width
        if tip: b.ToolTip = tip
        return b

    def _small(txt, tip=None):
        b = Button(); b.Content = txt; b.Height = 24; b.Padding = Thickness(8, 0, 8, 0)
        b.Margin = Thickness(0, 0, 6, 4); b.FontSize = 11.0
        if tip: b.ToolTip = tip
        return b

    def _new_page():
        s = ScrollViewer(); s.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        s.Visibility = Visibility.Collapsed
        p = StackPanel(); p.Margin = Thickness(0, 0, 4, 4); s.Content = p
        return s, p

    def _counter_row():
        row = StackPanel(); row.Orientation = Orientation.Horizontal
        vals = {}
        for key, label in (("planned", "Planned"), ("verified", "Verified (BF_ID)"),
                           ("derived", "Derived checks"), ("new", "New last build")):
            card = Border(); card.Background = _hex_brush("#F7F7F7"); card.BorderBrush = _hex_brush(_HEX_BORDER)
            card.BorderThickness = Thickness(1); card.Padding = Thickness(8, 4, 8, 4); card.Margin = Thickness(0, 0, 6, 4)
            sp = StackPanel()
            cap = TextBlock(); cap.Text = label; cap.FontSize = 9.8; cap.Foreground = _hex_brush(_HEX_MUTED)
            val = TextBlock(); val.Text = "0"; val.FontSize = 13.0; val.FontWeight = FontWeights.Bold
            val.Foreground = _hex_brush(_HEX_TEXT)
            sp.Children.Add(cap); sp.Children.Add(val); card.Child = sp; row.Children.Add(card)
            vals[key] = val
        return row, vals

    # ---------------------------------------------------------------
    # PAGE 1 — INTAKE
    # ---------------------------------------------------------------
    pg_intake, sp_intake = _new_page()
    sp_intake.Children.Add(_lbl("Step 1 — Intake: load a drawing set and let Beamforge read every page.", bold=True, size=13.0))
    hint = _lbl("Pick a PDF, folder, or drawing files. Beamforge reads page roles, scale, and the domain guard before anything is built.",
                fg=_hex_brush(_HEX_MUTED), size=11.0)
    hint.TextWrapping = TextWrapping.Wrap; hint.Margin = Thickness(0, 2, 0, 8); sp_intake.Children.Add(hint)
    gb_i, sp_i = _group("1 — Start a project and load drawings")
    row_i = WrapPanel(); sp_i.Children.Add(row_i)
    btn_new_proj = _big("New Project", "Create a project record (Revit 2024, Default-Multi-discipline template).")
    btn_pdf = _big("Upload PDF", "Open a PDF. Beamforge detects every page, runs OCR, and classifies roles.")
    btn_folder = _big("Select Folder", "Read every drawing in a folder.")
    btn_files = _big("Select Files", "Choose PDF, DWG, DXF, or image files.")
    btn_domain = _big("Domain Guard Check", "Check the drawing domain. A marine vessel plan stops with HTTP 422 and zero fake elements.")
    btn_load_draft = _big("Load Draft", "Load the saved wizard draft from local data.")
    for b in (btn_new_proj, btn_pdf, btn_folder, btn_files, btn_domain, btn_load_draft):
        row_i.Children.Add(b)
    lbl_i_status = _lbl("No drawing set loaded yet. Click Upload PDF to start.", fg=_hex_brush(_HEX_MUTED))
    lbl_i_status.TextWrapping = TextWrapping.Wrap; lbl_i_status.Margin = Thickness(0, 4, 0, 4); sp_i.Children.Add(lbl_i_status)
    lbl_i_domain = _lbl("Domain guard: not checked.", fg=_hex_brush(_HEX_MUTED))
    lbl_i_domain.TextWrapping = TextWrapping.Wrap; sp_i.Children.Add(lbl_i_domain)
    lbl_i_s2b = _lbl(build_pipeline_summary(env), fg=_hex_brush(_HEX_GREEN), size=10.5)
    lbl_i_s2b.TextWrapping = TextWrapping.Wrap; lbl_i_s2b.Margin = Thickness(0, 4, 0, 2); sp_i.Children.Add(lbl_i_s2b)
    lbl_i_arch = _lbl(get_architecture_status_line(), fg=_hex_brush(_HEX_MUTED), size=10.2)
    lbl_i_arch.TextWrapping = TextWrapping.Wrap; lbl_i_arch.Margin = Thickness(0, 0, 0, 4); sp_i.Children.Add(lbl_i_arch)
    row_i_next = StackPanel(); row_i_next.Orientation = Orientation.Horizontal; row_i_next.Margin = Thickness(0, 6, 0, 0)
    btn_i_next = _big("Next: 2 Assign  >", "Go to page assignment."); row_i_next.Children.Add(btn_i_next)
    sp_i.Children.Add(row_i_next)
    sp_intake.Children.Add(gb_i)
    page_map["w_intake"] = pg_intake

    # ---------------------------------------------------------------
    # PAGE 2 — ASSIGN
    # ---------------------------------------------------------------
    pg_assign, sp_assign = _new_page()
    sp_assign.Children.Add(_lbl("Step 2 — Assign every page a role.", bold=True, size=13.0))
    hint2 = _lbl("Assign each page Ground / First / Upper / Foundation / Section / Elevation / Schedule / Reference / Ignore. Only floor plans are buildable.",
                 fg=_hex_brush(_HEX_MUTED)); hint2.TextWrapping = TextWrapping.Wrap; hint2.Margin = Thickness(0, 2, 0, 8)
    sp_assign.Children.Add(hint2)
    gb_a, sp_a = _group("2 — Page assignment register")
    row_a = WrapPanel(); sp_a.Children.Add(row_a)
    btn_a_pdf = _big("Upload PDF", "Load a PDF and split it into pages."); row_a.Children.Add(btn_a_pdf)
    btn_a_folder = _big("Select Folder", "Load all drawings in a folder."); row_a.Children.Add(btn_a_folder)
    btn_a_files = _big("Select Files", "Load drawing files."); row_a.Children.Add(btn_a_files)
    btn_a_save = _big("Save Register", "Save the page roles and floor order to the backend."); row_a.Children.Add(btn_a_save)
    btn_a_next = _big("Next: 3 Overlay  >", "Go to the overlay and calibration step."); row_a.Children.Add(btn_a_next)
    lbl_a_count = _lbl("0 page(s) loaded.", fg=_hex_brush(_HEX_MUTED)); sp_a.Children.Add(lbl_a_count)
    wiz_reg_rows_panel = StackPanel(); wiz_reg_rows_panel.Background = Brushes.White
    wiz_reg_scroll = ScrollViewer(); wiz_reg_scroll.MaxHeight = 340
    wiz_reg_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; wiz_reg_scroll.Content = wiz_reg_rows_panel
    reg_border = Border(); reg_border.BorderBrush = _hex_brush(_HEX_BORDER); reg_border.BorderThickness = Thickness(1)
    reg_border.Margin = Thickness(0, 4, 0, 0); reg_border.Child = wiz_reg_scroll
    sp_a.Children.Add(reg_border)
    sp_assign.Children.Add(gb_a)
    page_map["w_assign"] = pg_assign

    # ---------------------------------------------------------------
    # PAGE 3 — OVERLAY
    # ---------------------------------------------------------------
    pg_overlay, sp_overlay = _new_page()
    sp_overlay.Children.Add(_lbl("Step 3 — Overlay: calibrate the underlay, check the plan overlay, approve once.", bold=True, size=13.0))
    hint3 = _lbl("Set the scale on the underlay image. Check the overlay diff heatmap. Click Approve Once when the overlay looks right.",
                 fg=_hex_brush(_HEX_MUTED)); hint3.TextWrapping = TextWrapping.Wrap; hint3.Margin = Thickness(0, 2, 0, 8)
    sp_overlay.Children.Add(hint3)
    gb_o, sp_o = _group("3 — Underlay overlay, scale calibration, and diff heatmap")
    row_o_top = WrapPanel(); sp_o.Children.Add(row_o_top)
    btn_o_zoom_out = _small("-", "Zoom out"); btn_o_zoom_in = _small("+", "Zoom in"); btn_o_zoom_fit = _small("Fit", "Fit to view")
    lbl_o_zoom = _lbl("100%", fg=_hex_brush(_HEX_MUTED), mr=8)
    chk_o_heat = CheckBox(); chk_o_heat.Content = "Show diff heatmap (planned vs verified vs QA)"
    chk_o_heat.VerticalAlignment = VerticalAlignment.Center; chk_o_heat.Margin = Thickness(0, 0, 10, 4); chk_o_heat.FontSize = 11.0
    chk_o_heat.ToolTip = "Red = QA issue cell, green = BF_ID verified cell, amber = planned only cell."
    btn_o_heat = _big("Refresh Heatmap", "Load the overlay diff heatmap from the backend.")
    for w in (btn_o_zoom_out, lbl_o_zoom, btn_o_zoom_in, btn_o_zoom_fit, chk_o_heat, btn_o_heat):
        row_o_top.Children.Add(w)
    wiz_canvas = Canvas(); wiz_canvas.Width = 840; wiz_canvas.Height = 300
    wiz_canvas.Background = Brushes.WhiteSmoke; wiz_canvas.ClipToBounds = True
    wiz_canvas.ToolTip = "Underlay overlay. Use 2-Point Scale, then click two points and type the real distance."
    cscroll = ScrollViewer(); cscroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
    cscroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; cscroll.Content = wiz_canvas
    cborder = Border(); cborder.BorderBrush = _hex_brush(_HEX_BORDER); cborder.BorderThickness = Thickness(1)
    cborder.Child = cscroll; sp_o.Children.Add(cborder)
    lbl_o_status = _lbl("Overlay not calibrated yet.", fg=_hex_brush(_HEX_MUTED))
    lbl_o_status.TextWrapping = TextWrapping.Wrap; lbl_o_status.Margin = Thickness(0, 6, 0, 4); sp_o.Children.Add(lbl_o_status)
    row_o_cal = WrapPanel(); sp_o.Children.Add(row_o_cal)
    txt_o_ox = TextBox(); txt_o_ox.Width = 60; txt_o_ox.Height = 24; txt_o_ox.Margin = Thickness(0, 0, 8, 4)
    txt_o_ox.ToolTip = "Origin X on the image in pixels."
    txt_o_oy = TextBox(); txt_o_oy.Width = 60; txt_o_oy.Height = 24; txt_o_oy.Margin = Thickness(0, 0, 8, 4)
    txt_o_oy.ToolTip = "Origin Y on the image in pixels."
    txt_o_ppf = TextBox(); txt_o_ppf.Width = 60; txt_o_ppf.Height = 24; txt_o_ppf.Margin = Thickness(0, 0, 8, 4)
    txt_o_ppf.ToolTip = "Scale in pixels per foot."
    btn_o_save = _big("Save Scale Calibration", "Save the origin and pixels-per-foot scale for this floor.")
    btn_o_two_pt = _big("2-Point Scale", "Click two points on the underlay and type the real distance in feet.")
    btn_o_sync = _big("Reload Floor Data", "Reload calibration, elements, and heatmap for the selected floor.")
    for w in (_lbl("Origin X:", mr=4), txt_o_ox, _lbl("Y:", mr=4), txt_o_oy, _lbl("px/ft:", mr=4), txt_o_ppf,
              btn_o_save, btn_o_two_pt, btn_o_sync):
        row_o_cal.Children.Add(w)
    row_o_act = WrapPanel(); sp_o.Children.Add(row_o_act)
    btn_o_approve = _big("Approve Once & Go to Validate  >", "Approve this overlay one time and continue to the validate step.")
    btn_o_next = _big("Next: 4 Validate  >", "Go to the constructability check.")
    btn_o_back = _big("< Back: 2 Assign", "Go back to page assignment.")
    for w in (btn_o_approve, btn_o_next, btn_o_back):
        row_o_act.Children.Add(w)
    sp_overlay.Children.Add(gb_o)
    page_map["w_overlay"] = pg_overlay

    # ---------------------------------------------------------------
    # PAGE 4 — VALIDATE
    # ---------------------------------------------------------------
    pg_validate, sp_validate = _new_page()
    sp_validate.Children.Add(_lbl("Step 4 — Validate: constructability check, clashes, and revision clouds.", bold=True, size=13.0))
    hint4 = _lbl("Offline rules check column jamb clearance (>= 0.90 ft), joined-wall clearance (>= 0.35 ft), window sills, host walls, opening fit, MEP clearance, and equipment access. Missing data is reported and never invented.",
                 fg=_hex_brush(_HEX_MUTED)); hint4.TextWrapping = TextWrapping.Wrap; hint4.Margin = Thickness(0, 2, 0, 8)
    sp_validate.Children.Add(hint4)
    gb_v, sp_v = _group("4 — Constructability and clash check")
    v_cnt_row, v_cnt = _counter_row(); sp_v.Children.Add(v_cnt_row)
    row_v = WrapPanel(); sp_v.Children.Add(row_v)
    btn_v_run = _big("Run Constructability Check", "Run the offline constructability and clash rules for the selected floor.")
    btn_v_clouds = _big("Create Revision Clouds in Revit", "Create red revision clouds, text notes, and RFI entries for the selected issue list.")
    btn_v_next = _big("Next: 5 Build  >", "Go to the serial build step.")
    for w in (btn_v_run, btn_v_clouds, btn_v_next):
        row_v.Children.Add(w)
    lbl_v_status = _lbl("No check run yet. Click Run Constructability Check.", fg=_hex_brush(_HEX_MUTED))
    lbl_v_status.TextWrapping = TextWrapping.Wrap; lbl_v_status.Margin = Thickness(0, 2, 0, 4); sp_v.Children.Add(lbl_v_status)
    sp_v.Children.Add(_lbl("Revision clouds (click a row to show its problem text and section):", bold=True, size=11.0))
    val_issue_list = StackPanel(); val_issue_list.Margin = Thickness(0, 4, 0, 0)
    v_scroll = ScrollViewer(); v_scroll.MaxHeight = 220; v_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    v_scroll.Content = val_issue_list; sp_v.Children.Add(v_scroll)
    sp_validate.Children.Add(gb_v)
    page_map["w_validate"] = pg_validate

    # ---------------------------------------------------------------
    # PAGE 5 — BUILD
    # ---------------------------------------------------------------
    pg_build, sp_build = _new_page()
    sp_build.Children.Add(_lbl("Step 5 — Build: serial build in Revit, structure first, BF_ID read-back.", bold=True, size=13.0))
    hint5 = _lbl("Build one floor at a time in a fixed order: footings, columns, walls, slabs, openings. Read back every BF_ID and require zero disconnected elements.",
                 fg=_hex_brush(_HEX_MUTED)); hint5.TextWrapping = TextWrapping.Wrap; hint5.Margin = Thickness(0, 2, 0, 8)
    sp_build.Children.Add(hint5)
    gb_b, sp_b = _group("5 — Serial build (structure first) and BF__ID read-back")
    row_b = WrapPanel(); sp_b.Children.Add(row_b)
    btn_b_build = _big("Build Serially — Structure First", "Plan agents if needed, approve all, and run the serial single-threaded Revit build.")
    btn_b_auto = _big("Auto-Run All Floors", "Use the existing Auto-Run flow with one plan preview confirmation.")
    btn_b_next = _big("Next: 6 QA  >", "Go to the QA, counters, and save step.")
    for w in (btn_b_build, btn_b_auto, btn_b_next):
        row_b.Children.Add(w)
    lbl_b_status = _lbl("Ready for serial build after Overlay is approved and Validate has no blocking errors.", fg=_hex_brush(_HEX_MUTED))
    lbl_b_status.TextWrapping = TextWrapping.Wrap; lbl_b_status.Margin = Thickness(0, 2, 0, 4); sp_b.Children.Add(lbl_b_status)
    lbl_b_readback = _lbl("BF_ID read-back: not run yet.", bold=True, size=11.5)
    lbl_b_readback.TextWrapping = TextWrapping.Wrap; sp_b.Children.Add(lbl_b_readback)
    sp_build.Children.Add(gb_b)
    page_map["w_build"] = pg_build

    # ---------------------------------------------------------------
    # PAGE 6 — QA
    # ---------------------------------------------------------------
    pg_qa, sp_qa = _new_page()
    sp_qa.Children.Add(_lbl("Step 6 — QA: filters, views, sheets, revision clouds; save and rerun.", bold=True, size=13.0))
    hint6 = _lbl("Apply QA filters, views, and sheets. Save the draft. Rerun the build to prove idempotency: new elements must be 0.",
                 fg=_hex_brush(_HEX_MUTED)); hint6.TextWrapping = TextWrapping.Wrap; hint6.Margin = Thickness(0, 2, 0, 8)
    sp_qa.Children.Add(hint6)
    gb_q, sp_q = _group("6 — QA filters, views, sheets, counters, save and rerun")
    q_cnt_row, q_cnt = _counter_row(); sp_q.Children.Add(q_cnt_row)
    row_q = WrapPanel(); sp_q.Children.Add(row_q)
    btn_q_filters = _big("Apply QA Filters & Views", "Create rule-based filters and saved views in Revit.")
    btn_q_clouds = _big("Create Revision Clouds", "Send the constructability issues to Revit as red revision clouds and RFI entries.")
    btn_q_docs = _big("Run Documentation & Sheets", "Run the documentation builder for sheets and schedules.")
    btn_q_rerun = _big("Rerun Idempotent Build (expect new=0)", "Rerun the serial build. New elements must be 0 with zero disconnected.")
    btn_q_save = _big("Save Draft", "Save the wizard draft to local data (Ctrl+S).")
    for w in (btn_q_filters, btn_q_clouds, btn_q_docs, btn_q_rerun, btn_q_save):
        row_q.Children.Add(w)
    lbl_q_status = _lbl("QA not run yet.", fg=_hex_brush(_HEX_MUTED))
    lbl_q_status.TextWrapping = TextWrapping.Wrap; lbl_q_status.Margin = Thickness(0, 2, 0, 4); sp_q.Children.Add(lbl_q_status)
    sp_q.Children.Add(_lbl("Revision cloud list (click a row to show its problem text and section):", bold=True, size=11.0))
    qa_issue_list = StackPanel(); qa_issue_list.Margin = Thickness(0, 4, 0, 0)
    q_scroll = ScrollViewer(); q_scroll.MaxHeight = 200; q_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    q_scroll.Content = qa_issue_list; sp_q.Children.Add(q_scroll)
    sp_qa.Children.Add(gb_q)
    page_map["w_qa"] = pg_qa

    # ---------------------------------------------------------------
    # SHARED WIZARD HANDLERS
    # ---------------------------------------------------------------
    def _set_counters(c):
        merged = dict(wiz.get("counters") or {})
        if c:
            for k in ("planned", "verified", "derived", "new"):
                if k in c:
                    try:
                        merged[k] = int(c.get(k) or 0)
                    except Exception:
                        pass
        wiz["counters"] = merged
        for k, controls in (("planned", (v_cnt.get("planned"), q_cnt.get("planned"))),
                            ("verified", (v_cnt.get("verified"), q_cnt.get("verified"))),
                            ("derived", (v_cnt.get("derived"), q_cnt.get("derived"))),
                            ("new", (v_cnt.get("new"), q_cnt.get("new")))):
            for ctrl in controls:
                try:
                    ctrl.Text = str(merged.get(k, 0))
                except Exception:
                    pass

    def _set_undo_enabled(enabled):
        try:
            ctx["btn_undo"].IsEnabled = bool(enabled)
        except Exception:
            pass

    def _push_undo(kind, payload):
        stack = wiz.setdefault("undo", [])
        stack.append({"kind": kind, "payload": payload})
        if len(stack) > 15:
            stack.pop(0)
        _set_undo_enabled(len(stack) > 0)

    def _refresh_assign():
        def _mv(idx, delta):
            rows = state.get("regRows") or []
            ni = idx + delta
            if 0 <= ni < len(rows):
                _push_undo("register", json.loads(json.dumps(rows)))
                rows[idx], rows[ni] = rows[ni], rows[idx]
                refresh_reg_ui()
        def _chg():
            b_cnt = len([r for r in (state.get("regRows") or [])
                         if r.get("selected") and r.get("role") in ctx["buildable_roles"]])
            lbl_a_count.Text = "{0} page(s) loaded  |  {1} buildable floor plan(s) assigned.".format(
                len(state.get("regRows") or []), b_cnt)
        render_register_rows(wiz_reg_rows_panel, state.get("regRows") or [], _chg, _mv)
        _chg()

    def _render_issues(panel, issues, status_lbl):
        panel.Children.Clear()
        if not issues:
            tb = TextBlock(); tb.Text = "No revision clouds yet. Run the constructability check first."
            tb.Foreground = _hex_brush(_HEX_MUTED); tb.Margin = Thickness(6); panel.Children.Add(tb)
            return
        for i, iss in enumerate(issues):
            b = Button(); b.Margin = Thickness(0, 0, 0, 3); b.HorizontalContentAlignment = HorizontalAlignment.Left
            b.Padding = Thickness(6, 3, 6, 3); b.FontSize = 10.8
            b.Background = Brushes.White if i % 2 == 0 else _hex_brush("#F8F8F8")
            b.BorderBrush = _hex_brush("#D0D0D0"); b.BorderThickness = Thickness(1)
            sev = str(iss.get("severity") or "warning").upper()
            b.Content = "{0}: {1}   [{2}]".format(
                sev, str(iss.get("problemText") or iss.get("message") or "Review issue"),
                str(iss.get("sectionRef") or "Section"))
            b.ToolTip = "Click to show this revision cloud note. " + str(iss.get("revisionCloudNote") or "")
            def _mk(rec):
                def _h(s, a):
                    wiz["selectedIssue"] = rec
                    key = str(rec.get("key") or "issue")
                    msg = "Selected cloud [{0}]: {1} | {2}".format(
                        key, str(rec.get("problemText") or ""), str(rec.get("sectionRef") or ""))
                    log("Revision cloud RFI " + msg)
                    try:
                        status_lbl.Text = msg
                    except Exception:
                        pass
                return _h
            b.Click += _mk(iss)
            panel.Children.Add(b)

    def _save_draft():
        try:
            path = wiz["draftPath"]
            folder = os.path.dirname(path)
            if folder and not os.path.isdir(folder):
                os.makedirs(folder)
            draft = {
                "savedAt": _time.strftime("%Y-%m-%d %H:%M:%S"),
                "projectId": state.get("projectId"), "floorId": state.get("floorId"),
                "autoRunId": state.get("autoRunId"), "activePage": state.get("activePage"),
                "regRows": state.get("regRows") or [], "calibration": state.get("calibration"),
                "issues": wiz.get("issues") or [], "counters": wiz.get("counters") or {}
            }
            with open(path, "w") as f:
                json.dump(draft, f)
            lbl_q_status.Text = "Draft saved to " + path
            log("Draft saved: " + path)
        except Exception as ex:
            msg = plain_error(ex); lbl_q_status.Text = msg; log("Save draft failed: " + msg)

    def _load_draft():
        try:
            path = wiz["draftPath"]
            if not os.path.isfile(path):
                lbl_i_status.Text = "No saved draft found."; return
            with open(path, "r") as f:
                d = json.load(f)
            state["projectId"] = d.get("projectId") or state.get("projectId")
            state["floorId"] = d.get("floorId") or state.get("floorId")
            state["autoRunId"] = d.get("autoRunId") or state.get("autoRunId")
            state["regRows"] = list(d.get("regRows") or [])
            state["calibration"] = d.get("calibration")
            wiz["issues"] = list(d.get("issues") or [])
            c = state.get("calibration")
            if c:
                txt_o_ox.Text = str(c.get("originXPx", ""))
                txt_o_oy.Text = str(c.get("originYPx", ""))
                txt_o_ppf.Text = str(c.get("pixelsPerFoot", ""))
                try:
                    lbl_o_status.Text = "Scale calibrated: {0:g} px/ft at origin ({1:g}, {2:g}).".format(
                        float(c.get("pixelsPerFoot")), float(c.get("originXPx")), float(c.get("originYPx")))
                except Exception:
                    pass
            refresh_reg_ui(); update_gates(); _redraw_overlay()
            _render_issues(val_issue_list, wiz.get("issues") or [], lbl_v_status)
            _render_issues(qa_issue_list, wiz.get("issues") or [], lbl_q_status)
            _set_counters(d.get("counters") or {})
            lbl_i_status.Text = "Draft loaded from " + path
            log("Draft loaded from " + path)
        except Exception as ex:
            msg = plain_error(ex); lbl_i_status.Text = msg; log("Load draft failed: " + msg)

    def _undo_last():
        stack = wiz.get("undo") or []
        if not stack:
            log("Nothing to undo."); return
        item = stack.pop()
        kind = item.get("kind"); payload = item.get("payload")
        try:
            if kind == "calibration":
                state["calibration"] = payload
                if payload:
                    txt_o_ox.Text = str(payload.get("originXPx", ""))
                    txt_o_oy.Text = str(payload.get("originYPx", ""))
                    txt_o_ppf.Text = str(payload.get("pixelsPerFoot", ""))
                if state.get("floorId") and payload and not headless:
                    backend(env, "PUT", "/api/floors/{0}/calibration".format(state["floorId"]), {
                        "pixelsPerFoot": float(payload.get("pixelsPerFoot") or 15.0),
                        "originXPx": float(payload.get("originXPx") or 0.0),
                        "originYPx": float(payload.get("originYPx") or 0.0),
                        "imageWPx": int(payload.get("imageWPx") or state.get("imageWPx") or 709),
                        "imageHPx": int(payload.get("imageHPx") or state.get("imageHPx") or 1050),
                        "rotationDeg": float(payload.get("rotationDeg") or 0.0),
                        "source": "undo", "confirmed": False})
                state["approved"] = False
                update_gates(); _redraw_overlay(); lbl_o_status.Text = "Undo: calibration restored."
                log("Undo: calibration restored.")
            elif kind == "register":
                state["regRows"] = payload or []
                refresh_reg_ui(); log("Undo: register restored.")
            elif kind == "page":
                switch_page(payload or "w_intake"); log("Undo: back to step " + str(payload))
        except Exception as ex:
            log("Undo failed: " + plain_error(ex))
        _set_undo_enabled(len(stack) > 0)

    def _draw_heatmap(tr):
        hm = wiz.get("heatmap") or {}
        img_w = float(hm.get("imageWPx") or tr.image_w_px or 709)
        img_h = float(hm.get("imageHPx") or tr.image_h_px or 1050)
        cols = int(hm.get("cols") or 16); rows = int(hm.get("rows") or 20)
        cw = float(wiz_canvas.Width or 840.0); ch = float(wiz_canvas.Height or 300.0)
        zoom = max(0.25, min(6.0, float(state.get("zoom") or 1.0)))
        fit = min((cw - 16.0) / max(img_w, 1.0), (ch - 16.0) / max(img_h, 1.0)) * zoom
        off_x = (cw - img_w * fit) * 0.5; off_y = (ch - img_h * fit) * 0.5
        cell_w = (img_w / cols) * fit; cell_h = (img_h / rows) * fit
        colors = {
            "issue": Color.FromArgb(125, 220, 38, 38),
            "verified": Color.FromArgb(95, 16, 124, 16),
            "planned": Color.FromArgb(95, 245, 158, 11),
        }
        for cell in (hm.get("cells") or []):
            st = str(cell.get("state") or "none")
            col = colors.get(st)
            if col is None:
                continue
            rect = WpfRect(); rect.Width = max(cell_w, 1.0); rect.Height = max(cell_h, 1.0)
            rect.Fill = SolidColorBrush(col)
            Canvas.SetLeft(rect, off_x + int(cell.get("col") or 0) * cell_w)
            Canvas.SetTop(rect, off_y + int(cell.get("row") or 0) * cell_h)
            wiz_canvas.Children.Add(rect)

    def _redraw_overlay():
        try:
            wiz_canvas.Children.Clear()
            cal = state.get("calibration")
            if not cal:
                lbl_o_zoom.Text = "{0}%".format(int(round(float(state.get("zoom") or 1.0) * 100)))
                return
            tr = PlanTransform(cal.get("pixelsPerFoot") or 15.0, cal.get("originXPx") or 0.0,
                               cal.get("originYPx") or 0.0,
                               cal.get("imageWPx") or state.get("imageWPx") or 709,
                               cal.get("imageHPx") or state.get("imageHPx") or 1050)
            lbl_o_zoom.Text = "{0}%".format(int(round(float(state.get("zoom") or 1.0) * 100)))
            ctx["render_overlay"](wiz_canvas, tr, state.get("elements") or [], state.get("planPath"),
                                  True, state.get("flaggedWallIds") or set(), float(state.get("zoom") or 1.0))
            if bool(chk_o_heat.IsChecked) and wiz.get("heatmap"):
                _draw_heatmap(tr)
        except Exception as ex:
            log("Overlay redraw warning: " + plain_error(ex))

    def _load_heatmap(show_msg=True):
        flr_id = state.get("floorId")
        if not flr_id or headless:
            if show_msg:
                lbl_o_status.Text = "No floor selected yet. Finish Intake and Assign first."
            return
        try:
            hm = backend(env, "GET", "/api/floors/{0}/overlay-diff".format(flr_id), None, timeout_sec=10)
            wiz["heatmap"] = hm
            cnt = hm.get("counts") or {}
            lbl_o_status.Text = ("Diff heatmap: issue cells={0}, verified cells={1}, planned-only cells={2}. "
                                 "Legend: red=issue, green=verified, amber=planned-only.").format(
                cnt.get("issues", 0), cnt.get("verified", 0), cnt.get("planned", 0))
            _redraw_overlay()
        except Exception as ex:
            lbl_o_status.Text = "Heatmap: " + plain_error(ex)

    def _sync_floor():
        flr_id = state.get("floorId")
        if not flr_id or headless:
            return
        try:
            cres = backend(env, "GET", "/api/floors/{0}/calibration".format(flr_id), None, timeout_sec=5)
            if cres.get("calibrated") and cres.get("calibration"):
                c = cres["calibration"]; state["calibration"] = c
                txt_o_ox.Text = str(c.get("originXPx", ""))
                txt_o_oy.Text = str(c.get("originYPx", ""))
                txt_o_ppf.Text = str(c.get("pixelsPerFoot", ""))
                try:
                    lbl_o_status.Text = "Scale calibrated: {0:g} px/ft at origin ({1:g}, {2:g}).".format(
                        float(c.get("pixelsPerFoot")), float(c.get("originXPx")), float(c.get("originYPx")))
                except Exception:
                    pass
            else:
                try:
                    ac = backend(env, "POST", "/api/floors/{0}/auto-calibrate".format(flr_id), {"ocrHint": ""}, timeout_sec=30)
                    if ac.get("calibrated"):
                        c = {"originXPx": ac.get("originXPx"), "originYPx": ac.get("originYPx"),
                             "pixelsPerFoot": ac.get("pixelsPerFoot"),
                             "imageWPx": state.get("imageWPx") or 709, "imageHPx": state.get("imageHPx") or 1050}
                        state["calibration"] = c
                        txt_o_ox.Text = str(c["originXPx"]); txt_o_oy.Text = str(c["originYPx"]); txt_o_ppf.Text = str(c["pixelsPerFoot"])
                        try:
                            lbl_o_status.Text = "Scale calibrated: {0:g} px/ft at origin ({1:g}, {2:g}).".format(
                                float(c["pixelsPerFoot"]), float(c["originXPx"]), float(c["originYPx"]))
                        except Exception:
                            pass
                except Exception:
                    pass
            try:
                raw_els = backend(env, "GET", "/api/floors/{0}/elements".format(flr_id), None, timeout_sec=10)
                elems = []
                for item in (raw_els if isinstance(raw_els, list) else []):
                    el = item.get("element") if isinstance(item, dict) else None
                    if not el:
                        continue
                    try:
                        geom = json.loads(el.get("geometryJson") or "{}")
                    except Exception:
                        geom = {}
                    try:
                        params = json.loads(el.get("parametersJson") or "{}")
                    except Exception:
                        params = {}
                    elems.append({"id": el.get("id"), "bfCode": el.get("bfCode"), "category": el.get("category"),
                                  "geometry": geom, "parameters": params})
                if elems or not state.get("elements"):
                    state["elements"] = elems
            except Exception:
                pass
            try:
                plans = backend(env, "GET", "/api/floors/{0}/plans".format(flr_id), None, timeout_sec=10)
                if plans and isinstance(plans, list):
                    pid = plans[0].get("id")
                    if pid:
                        tmp_dir = os.environ.get("TEMP") or os.environ.get("TMP") or "."
                        img_path = os.path.join(tmp_dir, "bf_underlay_" + str(pid) + ".png")
                        if not os.path.isfile(img_path):
                            url = ctx["backend_base_url"](env) + "/api/plans/{0}/image".format(pid)
                            resp = urllib2.urlopen(url, timeout=20)
                            with open(img_path, "wb") as f:
                                f.write(resp.read())
                        state["planPath"] = img_path
            except Exception:
                pass
            if state.get("calibration"):
                _redraw_overlay()
            try:
                image_w = backend(env, "GET", "/api/floors/{0}/overlay-diff".format(flr_id), None, timeout_sec=10)
                if image_w.get("ok"):
                    wiz["heatmap"] = image_w
                    state["imageWPx"] = image_w.get("imageWPx")
                    state["imageHPx"] = image_w.get("imageHPx")
                    _redraw_overlay()
            except Exception:
                pass
            update_gates()
        except Exception as ex:
            lbl_o_status.Text = "Reload floor data: " + plain_error(ex)

    def _save_calibration():
        flr_id = state.get("floorId")
        if not flr_id:
            lbl_o_status.Text = "No floor selected yet. Finish Intake and Assign first."; return
        try:
            ppf = float(str(txt_o_ppf.Text).strip())
            ox = float(str(txt_o_ox.Text).strip()); oy = float(str(txt_o_oy.Text).strip())
            if ppf <= 0:
                raise ValueError("pixels per foot must be greater than zero")
            _push_undo("calibration", state.get("calibration"))
            pl = {"pixelsPerFoot": ppf, "originXPx": ox, "originYPx": oy,
                  "imageWPx": state.get("imageWPx") or 709, "imageHPx": state.get("imageHPx") or 1050,
                  "rotationDeg": 0.0, "source": "wizard", "confirmed": True}
            res = backend(env, "PUT", "/api/floors/{0}/calibration".format(flr_id), pl)
            state["calibration"] = res.get("calibration") or pl
            state["approved"] = False
            lbl_o_status.Text = "Scale calibrated: {0:g} px/ft at origin ({1:g}, {2:g}).".format(ppf, ox, oy)
            update_gates(); _redraw_overlay(); log(lbl_o_status.Text)
        except Exception as ex:
            msg = plain_error(ex); lbl_o_status.Text = msg; log("Calibration error: " + msg)

    def _two_pt_click(s, a):
        if not wiz.get("twoPtActive"):
            return
        pt = a.GetPosition(wiz_canvas)
        if wiz.get("twoPtFirstPx") is None:
            wiz["twoPtFirstPx"] = (pt.X, pt.Y)
            lbl_o_status.Text = "Point 1 captured. Click Point 2 on the underlay."; return
        p1 = wiz["twoPtFirstPx"]; p2 = (pt.X, pt.Y)
        wiz["twoPtActive"] = False; wiz["twoPtFirstPx"] = None
        dist_px = math.hypot(p2[0] - p1[0], p2[1] - p1[1])
        try:
            from pyrevit import forms
            real_str = forms.ask_for_string(default="10", prompt="Enter real distance between the 2 clicked points (feet):")
            if real_str:
                iw = float(state.get("imageWPx") or 709.0); ih = float(state.get("imageHPx") or 1050.0)
                fit = min((float(wiz_canvas.Width) - 16.0) / iw, (float(wiz_canvas.Height) - 16.0) / ih)
                txt_o_ppf.Text = "{0:.2f}".format((dist_px / max(fit, 1e-6)) / float(real_str))
                _save_calibration()
        except Exception as ex:
            lbl_o_status.Text = "2-point scale: " + plain_error(ex)

    def _approve_once():
        try:
            rid = state.get("autoRunId")
            if state.get("regRows"):
                _push_undo("register", json.loads(json.dumps(state.get("regRows") or [])))
            if rid and state.get("regRows"):
                save_register(env, state, log, apply_ar_snap)
                backend(env, "POST", "/api/autorun/runs/{0}/approve".format(rid), {})
            if state.get("floorId"):
                try:
                    backend(env, "POST", "/api/floors/{0}/approve".format(state["floorId"]), {})
                except Exception:
                    pass
            state["approved"] = True
            update_gates()
            lbl_o_status.Text = "Overlay approved once. Continue to 4 Validate."
            log("Overlay approved once for floor " + str(state.get("floorId") or "(none)"))
        except Exception as ex:
            msg = plain_error(ex); lbl_o_status.Text = msg; log("Approve failed: " + msg)

    def _domain_check():
        lines = []
        for r in (state.get("regRows") or []):
            for k in ("fileName", "sheetNumber", "extractedTextSnippet", "suggestedFloorName"):
                v = r.get(k)
                if v:
                    lines.append(str(v))
        rows = state.get("regRows") or []
        fn = str(rows[0].get("fileName") or "") if rows else ""
        try:
            res = backend(env, "POST", "/api/domain/check", {"ocrLines": lines, "fileName": fn}, timeout_sec=15)
            dom = res.get("domain") or "unknown"
            lbl_i_domain.Text = "Domain guard: {0} (HTTP {1}) — {2}".format(
                dom, res.get("httpStatus") or 200, res.get("message") or "")
            lbl_i_domain.Foreground = _hex_brush(_HEX_GREEN if res.get("isSupportedBuildingDomain") else _HEX_AMBER)
            log("Domain guard: " + lbl_i_domain.Text)
        except Exception as ex:
            s = str(ex)
            if "422" in s or "marine" in s.lower():
                lbl_i_domain.Text = ("Domain guard: MARINE VESSEL PLAN (HTTP 422). "
                                     "Beamforge stops it. 0 walls, 0 columns, 0 footings.")
                lbl_i_domain.Foreground = _hex_brush(_HEX_RED)
                log("Domain guard: marine vessel plan stopped with 422. No elements planned.")
            else:
                lbl_i_domain.Text = "Domain guard check: " + plain_error(ex)

    def _run_constructability():
        flr_id = state.get("floorId")
        if not flr_id:
            lbl_v_status.Text = "No floor selected yet. Load drawings in Intake and assign one floor plan in Assign."
            return
        try:
            lbl_v_status.Text = "Running constructability check..."
            res = backend(env, "POST", "/api/floors/{0}/constructability".format(flr_id), {
                "requireMepData": True, "requireEquipmentData": True,
                "floorHeightFt": float(state.get("floorHeightFt") or 10.0)}, timeout_sec=30)
            issues = res.get("issues") or []
            wiz["issues"] = issues
            _set_counters(res.get("counters") or {})
            _render_issues(val_issue_list, issues, lbl_v_status)
            _render_issues(qa_issue_list, issues, lbl_q_status)
            if res.get("passed"):
                lbl_v_status.Text = "Constructability passed. No clashes or missing-info warnings."
            else:
                lbl_v_status.Text = "{0} issue(s) found. Create revision clouds and fix before build.".format(len(issues))
            log("Constructability: passed={0}, issues={1}, missing={2}".format(
                res.get("passed"), len(issues), len(res.get("missingInfo") or [])))
            _load_heatmap(False)
        except Exception as ex:
            msg = plain_error(ex); lbl_v_status.Text = msg; log("Constructability error: " + msg)

    def _create_clouds():
        proj_id = state.get("projectId")
        issues = wiz.get("issues") or []
        if not proj_id or not issues:
            lbl_v_status.Text = "Run the constructability check first. No issues to place."
            return
        payload = {"issues": [{
            "key": i.get("key"), "problemText": i.get("problemText") or i.get("message"),
            "sectionRef": i.get("sectionRef"), "x": i.get("x", i.get("xFt", 0.0)),
            "y": i.get("y", i.get("yFt", 0.0)), "padFt": i.get("padFt", 2.5)
        } for i in issues]}
        try:
            res = backend(env, "POST", "/api/projects/{0}/qa/revision-clouds".format(proj_id), payload, timeout_sec=60)
            lbl_v_status.Text = "Revision clouds in Revit: created {0}, RFI entries {1}.".format(
                res.get("cloudsCreated"), res.get("rfiCount"))
            log("Revision clouds: " + lbl_v_status.Text)
        except Exception as ex:
            msg = plain_error(ex); lbl_v_status.Text = msg; log("Revision clouds error: " + msg)

    def _build_serial():
        flr_id = state.get("floorId")
        if not flr_id:
            lbl_b_status.Text = "No floor selected yet. Finish Intake and Assign first."; return
        try:
            lbl_b_status.Text = "Planning agents (serial build lock)..."
            try:
                snap = backend(env, "GET", "/api/floors/{0}/agents/latest".format(flr_id), None, timeout_sec=10)
            except Exception:
                snap = backend(env, "POST", "/api/floors/{0}/agents/plan".format(flr_id),
                               {"intakeConfirmed": True}, timeout_sec=60)
            if snap and not snap.get("canBuildSerially"):
                try:
                    backend(env, "POST", "/api/floors/{0}/agents/approve-all".format(flr_id), {}, timeout_sec=30)
                except Exception as ex_a:
                    msg = plain_error(ex_a); lbl_b_status.Text = msg; log("Agent approve failed: " + msg); return
            lbl_b_status.Text = "Building serially in Revit: structure first (footings, columns, walls, slabs, openings)..."
            res = backend(env, "POST", "/api/floors/{0}/agents/apply-serial".format(flr_id), {}, timeout_sec=240)
            run = res.get("run") or {}
            planned = res.get("plannedCount") if res.get("plannedCount") is not None else run.get("totalPlannedCount")
            verified = res.get("verifiedPlacedCount") if res.get("verifiedPlacedCount") is not None else run.get("totalVerifiedPlacedCount")
            new_el = res.get("newElements") if res.get("newElements") is not None else run.get("newElementsLastBuild")
            disc = res.get("disconnectedCount") if res.get("disconnectedCount") is not None else run.get("disconnectedCount")
            lbl_b_status.Text = ("Serial build done. Planned={0}, verified in Revit by BF_ID={1}, new={2}, disconnected={3}."
                                 ).format(planned, verified, new_el, disc)
            lbl_b_readback.Text = "BF_ID read-back: verified {0} / planned {1}   |   Disconnected: {2}   |   New: {3}".format(
                verified, planned, disc, new_el)
            _set_counters({"planned": planned, "verified": verified, "new": new_el})
            log("SERIAL BUILD: " + lbl_b_status.Text)
        except Exception as ex:
            msg = plain_error(ex); lbl_b_status.Text = msg; log("Serial build error: " + msg)

    def _qa_filters():
        proj_id = state.get("projectId")
        if not proj_id:
            lbl_q_status.Text = "No project selected yet."; return
        try:
            res = backend(env, "POST", "/api/projects/{0}/qa/filters-and-views".format(proj_id),
                          {"projectId": proj_id}, timeout_sec=120)
            lbl_q_status.Text = "QA filters and views: filters={0}, views={1}.".format(
                res.get("filtersCreated"), res.get("viewsCreated"))
            log(lbl_q_status.Text)
        except Exception as ex:
            msg = plain_error(ex); lbl_q_status.Text = msg; log("QA filters error: " + msg)

    def _qa_docs():
        proj_id = state.get("projectId")
        if not proj_id:
            lbl_q_status.Text = "No project selected yet."; return
        try:
            res = backend(env, "POST", "/api/projects/{0}/documentation/run".format(proj_id), {}, timeout_sec=180)
            doc_r = res.get("documentation") or {}
            lbl_q_status.Text = "Sheets and schedules: sheetsCreated={0}, totalSheets={1}, schedules={2}.".format(
                doc_r.get("sheetsCreated"), doc_r.get("totalSheets"), doc_r.get("totalSchedules"))
            log(lbl_q_status.Text)
        except Exception as ex:
            msg = plain_error(ex); lbl_q_status.Text = msg; log("Documentation error: " + msg)

    def _qa_rerun():
        flr_id = state.get("floorId")
        if not flr_id:
            lbl_q_status.Text = "No floor selected yet."; return
        try:
            res = backend(env, "POST", "/api/floors/{0}/agents/apply-serial".format(flr_id), {}, timeout_sec=240)
            new_el = res.get("newElements") if res.get("newElements") is not None else 0
            disc = res.get("disconnectedCount") if res.get("disconnectedCount") is not None else 0
            verdict = "PASS" if int(new_el or 0) == 0 else "CHECK"
            lbl_q_status.Text = "Idempotent rerun: new={0} (must be 0), disconnected={1} — {2}.".format(new_el, disc, verdict)
            _set_counters({"new": new_el})
            log(lbl_q_status.Text)
        except Exception as ex:
            msg = plain_error(ex); lbl_q_status.Text = msg; log("Rerun error: " + msg)

    def _qa_clouds():
        _create_clouds()
        try:
            lbl_q_status.Text = lbl_v_status.Text
        except Exception:
            pass

    def _on_key(s, a):
        try:
            key = a.Key
            mods = Keyboard.Modifiers
            ctrl = (mods & ModifierKeys.Control) == ModifierKeys.Control
            if ctrl and key in (Key.D1, Key.NumPad1):
                switch_page("w_intake"); a.Handled = True
            elif ctrl and key in (Key.D2, Key.NumPad2):
                switch_page("w_assign"); a.Handled = True
            elif ctrl and key in (Key.D3, Key.NumPad3):
                switch_page("w_overlay"); _sync_floor(); a.Handled = True
            elif ctrl and key in (Key.D4, Key.NumPad4):
                switch_page("w_validate"); a.Handled = True
            elif ctrl and key in (Key.D5, Key.NumPad5):
                switch_page("w_build"); a.Handled = True
            elif ctrl and key in (Key.D6, Key.NumPad6):
                switch_page("w_qa"); a.Handled = True
            elif ctrl and key == Key.S:
                _save_draft(); a.Handled = True
            elif ctrl and key == Key.Z:
                _undo_last(); a.Handled = True
            elif key == Key.F5:
                ctx["refresh_health"](); a.Handled = True
        except Exception:
            pass

    # ---------------------------------------------------------------
    # WIRING
    # ---------------------------------------------------------------
    btn_new_proj.Click += lambda s, a: ctx["new_project"]()
    btn_pdf.Click += lambda s, a: ctx["open_pdf"]()
    btn_folder.Click += lambda s, a: ctx["open_folder"]()
    btn_files.Click += lambda s, a: ctx["open_files"]()
    btn_pdf.ToolTip = "Pick a PDF. It is split into pages, OCR text is read, and roles are suggested."
    btn_a_pdf.Click += lambda s, a: ctx["open_pdf"]()
    btn_a_folder.Click += lambda s, a: ctx["open_folder"]()
    btn_a_files.Click += lambda s, a: ctx["open_files"]()
    btn_a_save.Click += lambda s, a: save_register(env, state, log, apply_ar_snap)
    btn_a_next.Click += lambda s, a: (_sync_floor(), switch_page("w_overlay"))
    btn_domain.Click += lambda s, a: _domain_check()
    btn_load_draft.Click += lambda s, a: _load_draft()
    btn_i_next.Click += lambda s, a: (update_gates(), switch_page("w_assign"))
    btn_o_zoom_out.Click += lambda s, a: (state.__setitem__("zoom", max(0.5, float(state.get("zoom") or 1.0) - 0.25)), _redraw_overlay())
    btn_o_zoom_in.Click += lambda s, a: (state.__setitem__("zoom", min(4.0, float(state.get("zoom") or 1.0) + 0.25)), _redraw_overlay())
    btn_o_zoom_fit.Click += lambda s, a: (state.__setitem__("zoom", 1.0), _redraw_overlay())
    chk_o_heat.Click += lambda s, a: _redraw_overlay()
    btn_o_heat.Click += lambda s, a: _load_heatmap(True)
    btn_o_sync.Click += lambda s, a: _sync_floor()
    btn_o_save.Click += lambda s, a: _save_calibration()
    def _on_two_pt(s, a):
        wiz["twoPtActive"] = True
        wiz["twoPtFirstPx"] = None
        lbl_o_status.Text = "2-Point Scale active: click Point 1, then Point 2 on the underlay."
    btn_o_two_pt.Click += _on_two_pt
    wiz_canvas.MouseLeftButtonDown += _two_pt_click
    def _on_approve_click(s, a):
        _approve_once()
        if state.get("approved"):
            switch_page("w_validate")
    btn_o_approve.Click += _on_approve_click
    btn_o_next.Click += lambda s, a: (update_gates(), switch_page("w_validate"))
    btn_o_back.Click += lambda s, a: switch_page("w_assign")
    btn_v_run.Click += lambda s, a: _run_constructability()
    btn_v_clouds.Click += lambda s, a: _create_clouds()
    btn_v_next.Click += lambda s, a: switch_page("w_build")
    btn_b_build.Click += lambda s, a: _build_serial()
    btn_b_auto.Click += lambda s, a: ctx["start_autorun"]()
    btn_b_next.Click += lambda s, a: switch_page("w_qa")
    btn_q_filters.Click += lambda s, a: _qa_filters()
    btn_q_clouds.Click += lambda s, a: _qa_clouds()
    btn_q_docs.Click += lambda s, a: _qa_docs()
    btn_q_rerun.Click += lambda s, a: _qa_rerun()
    btn_q_save.Click += lambda s, a: _save_draft()

    _render_issues(val_issue_list, [], lbl_v_status)
    _render_issues(qa_issue_list, [], lbl_q_status)
    _refresh_assign()
    _set_counters(wiz.get("counters") or {})
    _set_undo_enabled(False)

    return {
        "undo": _undo_last,
        "save_draft": _save_draft,
        "refresh_assign": _refresh_assign,
        "on_key": _on_key,
        "sync_floor": _sync_floor,
        "redraw_overlay": _redraw_overlay,
    }
