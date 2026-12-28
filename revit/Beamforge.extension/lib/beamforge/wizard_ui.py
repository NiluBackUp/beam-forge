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
from beamforge.architecture_phase import get_architecture_status_line, get_sheet_set_workflow_summary
from beamforge.pdf_stack_setup import get_stack_workflow_summary
from beamforge import engineering_knowledge
from beamforge import structural_bridge
from beamforge import structure_type_catalog

try:
    import clr
    clr.AddReference("PresentationFramework")
    clr.AddReference("PresentationCore")
    clr.AddReference("WindowsBase")
    from System import Uri, UriKind
    from System.Windows import FontWeights, GridLength, GridUnitType, HorizontalAlignment, TextWrapping, Thickness, VerticalAlignment, Visibility
    from System.Windows.Controls import (
        Border, Button, Canvas, CheckBox, ColumnDefinition, ComboBox, Grid, GroupBox, Orientation, ProgressBar, ScrollBarVisibility,
        ScrollViewer, Slider, StackPanel, TextBlock, TextBox, WrapPanel,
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
    # PAGE 1 — INTAKE (PDF, DWG, DXF; Project Name & Units auto-read from Revit)
    # ---------------------------------------------------------------
    pg_intake, sp_intake = _new_page()
    sp_intake.Children.Add(_lbl("Step 1 — Intake: upload a PDF or DWG / DXF drawing set.", bold=True, size=13.0))
    hint = _lbl("Project name and input units are read automatically from your open Revit project. Supports PDF, DWG, and DXF (IFC coming later).",
                fg=_hex_brush(_HEX_MUTED), size=11.0)
    hint.TextWrapping = TextWrapping.Wrap; hint.Margin = Thickness(0, 2, 0, 8); sp_intake.Children.Add(hint)
    gb_i, sp_i = _group("1 — Revit context & PDF / DWG intake")
    init_pname = str(state.get("projectName") or "Open a Revit project")
    init_units = str(state.get("revitUnitsLabel") or "ft")
    init_usys = str(state.get("revitUnitSystem") or "imperial")
    lbl_i_revit_ctx = _lbl("Revit Project: {0}   |   Input Units: {1} ({2})".format(init_pname, init_units, init_usys),
                           bold=True, fg=_hex_brush(_HEX_GREEN), size=11.2)
    lbl_i_revit_ctx.TextWrapping = TextWrapping.Wrap; lbl_i_revit_ctx.Margin = Thickness(0, 0, 0, 4)
    sp_i.Children.Add(lbl_i_revit_ctx)
    # 1-click Revit Project Length Unit Switcher (directly inside Beamforge!)
    row_i_units = WrapPanel(); row_i_units.Margin = Thickness(0, 0, 0, 6)
    cmb_i_units = ComboBox(); cmb_i_units.Width = 88; cmb_i_units.Height = 24; cmb_i_units.Margin = Thickness(0, 0, 6, 2)
    cmb_i_units.ToolTip = "Switch Revit's live Length display unit directly from Beamforge to match your PDF."
    _unit_choices = ("mm", "cm", "m", "ft-in", "ft", "in")
    for _ui, _ul in enumerate(_unit_choices):
        cmb_i_units.Items.Add(_ul)
    cmb_i_units.SelectedIndex = _unit_choices.index(init_units) if init_units in _unit_choices else 0
    btn_i_apply_unit = _small("Apply Revit Units", "Change the open Revit project's length units immediately and re-convert elevations.")
    for _uw in (_lbl("Set Revit Units:", mr=4), cmb_i_units, btn_i_apply_unit):
        row_i_units.Children.Add(_uw)
    sp_i.Children.Add(row_i_units)
    row_i = WrapPanel(); sp_i.Children.Add(row_i)
    btn_pdf = _big("Upload PDF / DWG", "Open PDF, DWG, or DXF files. Beamforge detects every page/sheet, runs OCR or CAD layer mapping, and auto-assigns roles & view names.")
    btn_domain = _big("Domain Guard Check", "Check the drawing domain. A marine vessel plan stops with HTTP 422 and zero fake elements.")
    btn_load_draft = _big("Load Draft", "Load the saved wizard draft from local data.")
    btn_i_next = _big("Next: 2 Assign  >", "Go to page assignment.")
    for b in (btn_pdf, btn_domain, btn_load_draft, btn_i_next):
        row_i.Children.Add(b)
    lbl_i_status = _lbl("No PDF or DWG loaded yet. Click Upload PDF / DWG to start.", fg=_hex_brush(_HEX_MUTED))
    lbl_i_status.TextWrapping = TextWrapping.Wrap; lbl_i_status.Margin = Thickness(0, 4, 0, 4); sp_i.Children.Add(lbl_i_status)
    lbl_i_domain = _lbl("Domain guard: not checked.", fg=_hex_brush(_HEX_MUTED))
    lbl_i_domain.TextWrapping = TextWrapping.Wrap; sp_i.Children.Add(lbl_i_domain)
    lbl_i_stack = _lbl(get_stack_workflow_summary(), fg=_hex_brush(_HEX_GREEN), size=10.5)
    lbl_i_stack.TextWrapping = TextWrapping.Wrap; lbl_i_stack.Margin = Thickness(0, 4, 0, 2); sp_i.Children.Add(lbl_i_stack)
    lbl_i_s2b = _lbl(build_pipeline_summary(env), fg=_hex_brush(_HEX_MUTED), size=10.2)
    lbl_i_s2b.TextWrapping = TextWrapping.Wrap; lbl_i_s2b.Margin = Thickness(0, 0, 0, 2); sp_i.Children.Add(lbl_i_s2b)
    lbl_i_arch = _lbl(get_architecture_status_line(), fg=_hex_brush(_HEX_MUTED), size=10.2)
    lbl_i_arch.TextWrapping = TextWrapping.Wrap; lbl_i_arch.Margin = Thickness(0, 0, 0, 2); sp_i.Children.Add(lbl_i_arch)
    lbl_i_sheets = _lbl(get_sheet_set_workflow_summary(), fg=_hex_brush(_HEX_MUTED), size=9.8)
    lbl_i_sheets.TextWrapping = TextWrapping.Wrap; lbl_i_sheets.Margin = Thickness(0, 0, 0, 2); sp_i.Children.Add(lbl_i_sheets)
    sp_intake.Children.Add(gb_i)
    page_map["w_intake"] = pg_intake

    # ---------------------------------------------------------------
    # PAGE 2 — ASSIGN (Clutter-free PDF/DWG/DXF view, preview click, editable Revit view name, Upload More)
    # ---------------------------------------------------------------
    pg_assign, sp_assign = _new_page()
    sp_assign.Children.Add(_lbl("Step 2 — Assign PDF / DWG sheets & Revit view names.", bold=True, size=13.0))
    hint2 = _lbl("All PDF, DWG, and DXF sheets are included automatically (Floor Plans → FloorPlan views; Notes/Cover/Elevations → Drafting Views). Click any sheet preview to inspect.",
                 fg=_hex_brush(_HEX_MUTED)); hint2.TextWrapping = TextWrapping.Wrap; hint2.Margin = Thickness(0, 2, 0, 8)
    sp_assign.Children.Add(hint2)
    gb_a, sp_a = _group("2 — PDF / DWG assignment & view names")
    row_a = WrapPanel(); sp_a.Children.Add(row_a)
    btn_a_pdf = _big("Upload More PDF / DWG", "Add one or more extra PDF, DWG, or DXF files to this assignment list without clearing existing sheets."); row_a.Children.Add(btn_a_pdf)
    btn_a_split = _big("Split Multi-View Sheets", "Detect sheets containing 2+ drawings (e.g., Floor Plan 1 + 2 on one sheet, or Elevation + Section), auto-crop each viewport, and assign individual roles & view names."); row_a.Children.Add(btn_a_split)
    btn_a_save = _big("Save Register", "Save the assigned levels, roles, and Revit view names to the backend."); row_a.Children.Add(btn_a_save)
    btn_a_next = _big("Next: 3 Grids & Levels  >", "Study Grids, Levels & background PDF context before Overlay."); row_a.Children.Add(btn_a_next)
    lbl_a_count = _lbl("0 page(s) loaded.", fg=_hex_brush(_HEX_MUTED)); lbl_a_count.Margin = Thickness(0, 2, 0, 4); sp_a.Children.Add(lbl_a_count)
    # Clean header row aligned 1:1 with _render_register_rows_panel (Elev moved exclusively to Step 3 Grids & Levels!)
    a_hdr = Border(); a_hdr.Background = _hex_brush("#EAEAEA")
    a_hdr.BorderBrush = _hex_brush(_HEX_BORDER); a_hdr.BorderThickness = Thickness(1, 1, 1, 0)
    a_hdr.Padding = Thickness(6, 4, 6, 4)
    ahg = Grid()
    for w in (32, 76, 155, 145, 190, 180):
        cd = ColumnDefinition()
        cd.Width = GridLength(w, GridUnitType.Pixel) if w != 180 else GridLength(1, GridUnitType.Star)
        ahg.ColumnDefinitions.Add(cd)
    for ci, hl in enumerate(("#", "Preview", "PDF / DWG Sheet", "Assigned Level / Role", "Revit View Name", "Description / Parameters")):
        ht = TextBlock(); ht.Text = hl; ht.FontWeight = FontWeights.SemiBold; ht.FontSize = 10.6
        ht.Foreground = _hex_brush(_HEX_TEXT); ht.Margin = Thickness(2, 0, 4, 0)
        Grid.SetColumn(ht, ci); ahg.Children.Add(ht)
    a_hdr.Child = ahg; sp_a.Children.Add(a_hdr)
    wiz_reg_rows_panel = StackPanel(); wiz_reg_rows_panel.Background = Brushes.White
    wiz_reg_scroll = ScrollViewer(); wiz_reg_scroll.MaxHeight = 250
    wiz_reg_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; wiz_reg_scroll.Content = wiz_reg_rows_panel
    reg_border = Border(); reg_border.BorderBrush = _hex_brush(_HEX_BORDER); reg_border.BorderThickness = Thickness(1, 0, 1, 1)
    reg_border.Child = wiz_reg_scroll
    sp_a.Children.Add(reg_border)
    # Project Study, Descriptions & Derived Elevations Info Box (drives Level elevations automatically)
    lbl_a_study_hdr = _lbl("Project Study, Descriptions & Derived Elevations (from Cover, Notes & Elevation Sheets):", bold=True, size=10.8)
    lbl_a_study_hdr.Margin = Thickness(0, 8, 0, 3); sp_a.Children.Add(lbl_a_study_hdr)
    txt_a_study_box = TextBox(); txt_a_study_box.IsReadOnly = True; txt_a_study_box.TextWrapping = TextWrapping.Wrap
    txt_a_study_box.Height = 82; txt_a_study_box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    txt_a_study_box.Background = _hex_brush("#F8F8F8"); txt_a_study_box.BorderBrush = _hex_brush(_HEX_BORDER)
    txt_a_study_box.FontSize = 10.3; txt_a_study_box.Text = "Upload a PDF to run Title-Block-First classification and extract real level elevations."
    sp_a.Children.Add(txt_a_study_box)
    sp_assign.Children.Add(gb_a)
    page_map["w_assign"] = pg_assign

    # ---------------------------------------------------------------
    # PAGE 2b — GRIDS & LEVELS STUDY (Before Overlay; keeps background PDF context active)
    # ---------------------------------------------------------------
    pg_grids, sp_grids = _new_page()
    sp_grids.Children.Add(_lbl("Step 3 — Grids & Levels Study: lay out datum before Overlay.", bold=True, size=13.0))
    hint_g = _lbl(
        "Beamforge studies EVERY assigned PDF sheet: floor plans define Levels, while Elevations, Sections, Notes, and Site sheets stay active in the background study context. Lay out Grids & Levels first, then overlay PDFs over them.",
        fg=_hex_brush(_HEX_MUTED))
    hint_g.TextWrapping = TextWrapping.Wrap; hint_g.Margin = Thickness(0, 2, 0, 8)
    sp_grids.Children.Add(hint_g)

    gb_g, sp_g = _group("3 — PDF input study, levels, and datum grids")
    row_g_act = WrapPanel(); sp_g.Children.Add(row_g_act)
    btn_g_analyze = _big("Analyze PDF Study", "Study all assigned floor plans and background reference sheets to prepare Levels & Grids.")
    btn_g_vision = _big("Read Sheets via Vision", "Send actual Floor Plan & Elevation sheet images to Gemini Vision (strict schema, temp=0) to extract real Levels & Grids from ANY PDF.")
    btn_g_create = _big("Create Grids & Levels in Revit", "Create/rename Levels and orthogonal datum Grids FIRST inside Revit before placing PDF underlays.")
    btn_g_next = _big("Next: 4 Structure  >", "Proceed to grid-anchored Walls, Columns, Beams & Foundations.")
    btn_g_back = _big("< Back: 2 Assign", "Return to Step 2 Assign.")
    for w in (btn_g_analyze, btn_g_vision, btn_g_create, btn_g_next, btn_g_back):
        row_g_act.Children.Add(w)
    lbl_g_status = _lbl("Click 'Analyze PDF Study' to inspect Levels, Grids, and background supporting sheets.", fg=_hex_brush(_HEX_MUTED))
    lbl_g_status.TextWrapping = TextWrapping.Wrap; lbl_g_status.Margin = Thickness(0, 2, 0, 6)
    sp_g.Children.Add(lbl_g_status)

    # Levels engineering table (populated from Elevation datum study / live Revit Levels)
    sp_g.Children.Add(_lbl("Levels Datum Stack (Building Story vs Reference Datum · Blue/Black Marker · 3D Grid Check):", bold=True, size=11.0))
    gl_lvl_hdr = Border(); gl_lvl_hdr.Background = _hex_brush("#EAEAEA")
    gl_lvl_hdr.BorderBrush = _hex_brush(_HEX_BORDER); gl_lvl_hdr.BorderThickness = Thickness(1, 1, 1, 0)
    gl_lvl_hdr.Padding = Thickness(6, 3, 6, 3)
    glhg = Grid()
    for _lw in (28, 220, 82, 76, 86, 62, 70):
        _lcd = ColumnDefinition()
        _lcd.Width = GridLength(_lw, GridUnitType.Pixel) if _lw != 220 else GridLength(1, GridUnitType.Star)
        glhg.ColumnDefinitions.Add(_lcd)
    for _lci, _lhl in enumerate(("#", "Level Name", "Elev", "Story Δ", "Type", "Marker", "3D Grid")):
        _lht = TextBlock(); _lht.Text = _lhl; _lht.FontWeight = FontWeights.SemiBold; _lht.FontSize = 10.2
        Grid.SetColumn(_lht, _lci); glhg.Children.Add(_lht)
    gl_lvl_hdr.Child = glhg; sp_g.Children.Add(gl_lvl_hdr)
    gl_levels_panel = StackPanel(); gl_levels_panel.Background = Brushes.White
    gl_levels_scroll = ScrollViewer(); gl_levels_scroll.MaxHeight = 148; gl_levels_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    gl_levels_scroll.Content = gl_levels_panel
    gl_lvl_br = Border(); gl_lvl_br.BorderBrush = _hex_brush(_HEX_BORDER); gl_lvl_br.BorderThickness = Thickness(1, 0, 1, 1)
    gl_lvl_br.Margin = Thickness(0, 0, 0, 6); gl_lvl_br.Child = gl_levels_scroll
    sp_g.Children.Add(gl_lvl_br)

    # Auto-detected Datum Grids bay-by-bay engineering table (NO manual typing!)
    sp_g.Children.Add(_lbl("Datum Grids — Bay-by-Bay Study (Circular Bubbles 1..N & A..Z · Checksum · Elbow Flag):", bold=True, size=11.0))
    gl_grd_hdr = Border(); gl_grd_hdr.Background = _hex_brush("#EAEAEA")
    gl_grd_hdr.BorderBrush = _hex_brush(_HEX_BORDER); gl_grd_hdr.BorderThickness = Thickness(1, 1, 1, 0)
    gl_grd_hdr.Padding = Thickness(6, 3, 6, 3)
    glghg = Grid()
    for _gw in (62, 62, 108, 108, 140):
        _gcd = ColumnDefinition()
        _gcd.Width = GridLength(_gw, GridUnitType.Pixel) if _gw != 140 else GridLength(1, GridUnitType.Star)
        glghg.ColumnDefinitions.Add(_gcd)
    for _gci, _ghl in enumerate(("Axis", "Bubble", "Bay", "Cumulative", "Bubble / Elbow")):
        _ght = TextBlock(); _ght.Text = _ghl; _ght.FontWeight = FontWeights.SemiBold; _ght.FontSize = 10.2
        Grid.SetColumn(_ght, _gci); glghg.Children.Add(_ght)
    gl_grd_hdr.Child = glghg; sp_g.Children.Add(gl_grd_hdr)
    gl_grids_panel = StackPanel(); gl_grids_panel.Background = Brushes.White
    gl_grids_scroll = ScrollViewer(); gl_grids_scroll.MaxHeight = 136; gl_grids_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    gl_grids_scroll.Content = gl_grids_panel
    gl_grd_br = Border(); gl_grd_br.BorderBrush = _hex_brush(_HEX_BORDER); gl_grd_br.BorderThickness = Thickness(1, 0, 1, 1)
    gl_grd_br.Margin = Thickness(0, 0, 0, 4); gl_grd_br.Child = gl_grids_scroll
    sp_g.Children.Add(gl_grd_br)
    txt_g_bubbles = _lbl("Click 'Analyze PDF Study' to run checksum & 3D intersection audit.", fg=_hex_brush(_HEX_MUTED), size=10.2)
    txt_g_bubbles.TextWrapping = TextWrapping.Wrap; txt_g_bubbles.Margin = Thickness(0, 0, 0, 4); sp_g.Children.Add(txt_g_bubbles)
    lbl_g_unit = _lbl("Units: " + str(state.get("revitUnitsLabel") or "ft"), bold=True, fg=_hex_brush(_HEX_GREEN), size=10.2)
    lbl_g_unit.Margin = Thickness(0, 0, 0, 6); sp_g.Children.Add(lbl_g_unit)

    # Background Input Study Context (supporting non-plan PDFs running in background)
    sp_g.Children.Add(_lbl("Background Input Study Context (NOT imported as underlays — kept active to guide modeling):", bold=True, size=11.0))
    gl_ctx_box = TextBox(); gl_ctx_box.IsReadOnly = True; gl_ctx_box.TextWrapping = TextWrapping.Wrap
    gl_ctx_box.Height = 110; gl_ctx_box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    gl_ctx_box.Background = _hex_brush("#F8F8F8"); gl_ctx_box.BorderBrush = _hex_brush(_HEX_BORDER)
    gl_ctx_box.FontSize = 10.4; gl_ctx_box.Margin = Thickness(0, 3, 0, 0)
    gl_ctx_box.Text = "No background study sheets analyzed yet."
    sp_g.Children.Add(gl_ctx_box)

    sp_grids.Children.Add(gb_g)
    page_map["w_grids"] = pg_grids

    # ---------------------------------------------------------------
    # PAGE 4 — STRUCTURE (NEW! Grid-Anchored W1/W2 Walls, Columns, Beams, Foundations & Auto-Tags)
    # ---------------------------------------------------------------
    pg_struct, sp_struct = _new_page()
    sp_struct.Children.Add(_lbl("Step 4 — Structure: build Walls, Columns, Beams & Foundations on locked Grids.", bold=True, size=13.0))
    hint_st = _lbl(
        "Reads floor-plan PNGs relative to locked Grids (1..N, A..Z) and Levels into an in-memory CSV bus. "
        "Exterior walls (W1) use Core Face: Exterior; interior partitions (W2) use Core Face: Interior.",
        fg=_hex_brush(_HEX_MUTED))
    hint_st.TextWrapping = TextWrapping.Wrap; hint_st.Margin = Thickness(0, 2, 0, 6)
    sp_struct.Children.Add(hint_st)

    # ---------------------------------------------------------------
    # Section 1 — Define types (mm) (per docs/specs/bim-for-structure-tab.md)
    # ---------------------------------------------------------------
    if "stTypeCatalog" not in state or not isinstance(state.get("stTypeCatalog"), dict):
        state["stTypeCatalog"] = structure_type_catalog.load_catalog()
    state.setdefault("stSelectedKeys", set())

    gb_types, sp_types = _group("1. Define types (mm)")
    sp_types_body = StackPanel(); sp_types.Children.Add(sp_types_body)
    lbl_types_msg = _lbl(
        "User-defined mm types are inherited automatically by extracted elements and applied via tap-to-apply chips below.",
        fg=_hex_brush(_HEX_MUTED), size=10.3)
    lbl_types_msg.TextWrapping = TextWrapping.Wrap; lbl_types_msg.Margin = Thickness(0, 2, 0, 2)
    sp_types.Children.Add(lbl_types_msg)
    sp_struct.Children.Add(gb_types)

    # ---------------------------------------------------------------
    # Section 2 — Extract and verify (Tap rows to select, tap a type mark to apply)
    # ---------------------------------------------------------------
    gb_st, sp_stg = _group("2. Extract and verify")
    row_st_act = WrapPanel(); row_st_act.Margin = Thickness(0, 0, 0, 4); sp_stg.Children.Add(row_st_act)
    btn_st_extract = _big("Extract Elements (Vision)", "Read W1 exterior walls, W2 interior partitions, and structural framing relative to locked Grids via Gemini Vision.")
    btn_st_build = _big("Build Structure in Revit", "Create structural elements inheriting defined mm types in Revit via ExternalEvent.")
    chk_st_tags = CheckBox(); chk_st_tags.Content = "Auto-tag created elements"; chk_st_tags.IsChecked = True
    chk_st_tags.VerticalAlignment = VerticalAlignment.Center; chk_st_tags.Margin = Thickness(6, 0, 10, 4); chk_st_tags.FontSize = 11.0
    btn_st_back = _big("< Back: 3 Grids", "Return to Step 3 Grids & Levels.")
    for w in (btn_st_extract, btn_st_build, chk_st_tags, btn_st_back):
        row_st_act.Children.Add(w)

    # 0-100% Progress Loader Bar (locks controls while running so users cannot double-click!)
    row_st_prog = StackPanel(); row_st_prog.Orientation = Orientation.Horizontal; row_st_prog.Margin = Thickness(0, 0, 0, 6)
    st_prog = ProgressBar(); st_prog.Width = 320; st_prog.Height = 14; st_prog.Minimum = 0; st_prog.Maximum = 100; st_prog.Value = 0
    lbl_st_pct = _lbl("0% — Ready", fg=_hex_brush(_HEX_MUTED), size=10.4)
    lbl_st_pct.Margin = Thickness(8, 0, 0, 0)
    row_st_prog.Children.Add(st_prog); row_st_prog.Children.Add(lbl_st_pct)
    sp_stg.Children.Add(row_st_prog)

    lbl_st_status = _lbl(
        "GLRS/LLRS/FD Concept (Dual Path): S1 Slab → B1 Beams (col-to-col) → C1 Columns (-15% Z ext) → F1 Footings (top-center). "
        "Define types above in mm, then click 'Extract Elements (Vision)'.",
        fg=_hex_brush(_HEX_MUTED))
    lbl_st_status.TextWrapping = TextWrapping.Wrap; lbl_st_status.Margin = Thickness(0, 0, 0, 6)
    sp_stg.Children.Add(lbl_st_status)

    _st_col_widths = (42, 92, 68, 72, 72, 108, 96, 120, 64)
    st_row_combos = []

    st_rows_panel = StackPanel(); st_rows_panel.Background = Brushes.White
    st_scroll = ScrollViewer(); st_scroll.MaxHeight = 360; st_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    st_scroll.Content = st_rows_panel
    st_br = Border(); st_br.BorderBrush = _hex_brush(_HEX_BORDER); st_br.BorderThickness = Thickness(1)
    st_br.Child = st_scroll; sp_stg.Children.Add(st_br)
    sp_struct.Children.Add(gb_st)
    page_map["w_structure"] = pg_struct

    # ---------------------------------------------------------------
    # PAGE 5 — QC (Pure Structural Clash Check: Walls/Cols, Beams/Cols, Beams/Slabs, Footings/Footings)
    # ---------------------------------------------------------------
    # PAGE 5 — QC (Full StructClashCheck port: Set A/B, Colors, Tolerance Slider, 3D View, Markers, Auto-Resolve, Review)
    # ---------------------------------------------------------------
    pg_qc, sp_qc = _new_page()
    sp_qc.Children.Add(_lbl("Step 5 — Structural Clash & Tolerance QC (In-Revit 3D).", bold=True, size=13.0))
    hint_qc = _lbl(
        "Select Set A / Set B categories, override colors & tolerance (mm). Creates a colored isometric 3D clash view "
        "with magenta clash overrides & deletable 3D clash markers, auto-resolves via JoinGeometry/soffit offsets, "
        "then lets you inspect & mark remaining clashes as reviewed.",
        fg=_hex_brush(_HEX_MUTED))
    hint_qc.TextWrapping = TextWrapping.Wrap; hint_qc.Margin = Thickness(0, 2, 0, 8)
    sp_qc.Children.Add(hint_qc)

    gb_qc, sp_qcb = _group("5 — Clash settings, colored 3D view & auto-resolve")
    # Set A / Set B category checkboxes + color combos (matching StructClashCheck script.xaml)
    qc_grid_cfg = Grid(); qc_grid_cfg.Margin = Thickness(0, 0, 0, 6)
    for _ci in range(2):
        _ccd = ColumnDefinition(); _ccd.Width = GridLength(1, GridUnitType.Star)
        qc_grid_cfg.ColumnDefinitions.Add(_ccd)

    qc_cat_names = ("Beams", "Columns", "Foundations", "Walls", "Floors")
    qc_set_a_chks = {}
    qc_set_b_chks = {}

    pnl_qca = StackPanel(); pnl_qca.Margin = Thickness(0, 0, 8, 0)
    pnl_qca.Children.Add(_lbl("Set A Categories (e.g., Beams / Walls):", bold=True, size=10.3))
    wp_qca = WrapPanel(); wp_qca.Margin = Thickness(0, 2, 0, 3)
    for _cn in qc_cat_names:
        _cb = CheckBox(); _cb.Content = _cn; _cb.FontSize = 10.0; _cb.Margin = Thickness(0, 0, 8, 2)
        _cb.IsChecked = (_cn in ("Beams", "Walls"))
        qc_set_a_chks[_cn] = _cb; wp_qca.Children.Add(_cb)
    pnl_qca.Children.Add(wp_qca)
    row_qca_c = WrapPanel()
    row_qca_c.Children.Add(_lbl("Set A Color:", mr=4, size=10.0))
    cmb_qc_col_a = ComboBox(); cmb_qc_col_a.Width = 96; cmb_qc_col_a.Height = 22; cmb_qc_col_a.FontSize = 10.0
    for _clr in ("Red", "Orange", "Blue", "Magenta", "Yellow"):
        cmb_qc_col_a.Items.Add(_clr)
    cmb_qc_col_a.SelectedIndex = 0
    row_qca_c.Children.Add(cmb_qc_col_a); pnl_qca.Children.Add(row_qca_c)
    Grid.SetColumn(pnl_qca, 0); qc_grid_cfg.Children.Add(pnl_qca)

    pnl_qcb = StackPanel()
    pnl_qcb.Children.Add(_lbl("Set B Categories (e.g., Columns / Floors):", bold=True, size=10.3))
    wp_qcb = WrapPanel(); wp_qcb.Margin = Thickness(0, 2, 0, 3)
    for _cn in qc_cat_names:
        _cb = CheckBox(); _cb.Content = _cn; _cb.FontSize = 10.0; _cb.Margin = Thickness(0, 0, 8, 2)
        _cb.IsChecked = (_cn in ("Columns", "Floors", "Foundations"))
        qc_set_b_chks[_cn] = _cb; wp_qcb.Children.Add(_cb)
    pnl_qcb.Children.Add(wp_qcb)
    row_qcb_c = WrapPanel()
    row_qcb_c.Children.Add(_lbl("Set B Color:", mr=4, size=10.0))
    cmb_qc_col_b = ComboBox(); cmb_qc_col_b.Width = 96; cmb_qc_col_b.Height = 22; cmb_qc_col_b.FontSize = 10.0
    for _clr in ("Green", "Cyan", "Blue", "Teal", "Orange"):
        cmb_qc_col_b.Items.Add(_clr)
    cmb_qc_col_b.SelectedIndex = 0
    row_qcb_c.Children.Add(cmb_qc_col_b); pnl_qcb.Children.Add(row_qcb_c)
    Grid.SetColumn(pnl_qcb, 1); qc_grid_cfg.Children.Add(pnl_qcb)
    sp_qcb.Children.Add(qc_grid_cfg)

    # Tolerance slider (0-250 mm, default 20 mm, tick 5 mm) + only-beyond-tolerance checkbox
    row_qc_tol = StackPanel(); row_qc_tol.Orientation = Orientation.Horizontal; row_qc_tol.Margin = Thickness(0, 2, 0, 2)
    row_qc_tol.Children.Add(_lbl("Tolerance / Clearance (mm):", bold=True, size=10.2, mr=8))
    lbl_qc_tol_val = _lbl("20.0 mm", bold=True, fg=_hex_brush("#1E5AA8"), size=10.4)
    row_qc_tol.Children.Add(lbl_qc_tol_val)
    sp_qcb.Children.Add(row_qc_tol)

    sld_qc_tol = Slider(); sld_qc_tol.Minimum = 0; sld_qc_tol.Maximum = 250; sld_qc_tol.Value = 20
    sld_qc_tol.TickFrequency = 5; sld_qc_tol.IsSnapToTickEnabled = True; sld_qc_tol.Margin = Thickness(0, 0, 0, 4)
    sld_qc_tol.ValueChanged += lambda s, a: setattr(lbl_qc_tol_val, "Text", "{0:.1f} mm".format(float(sld_qc_tol.Value)))
    sp_qcb.Children.Add(sld_qc_tol)

    chk_qc_beyond = CheckBox()
    chk_qc_beyond.Content = "Flag clashes where overlap / distance violates tolerance threshold"
    chk_qc_beyond.IsChecked = True; chk_qc_beyond.FontSize = 10.1; chk_qc_beyond.Margin = Thickness(0, 0, 0, 6)
    sp_qcb.Children.Add(chk_qc_beyond)

    row_qc_act = WrapPanel(); row_qc_act.Margin = Thickness(0, 0, 0, 6); sp_qcb.Children.Add(row_qc_act)
    btn_qc_audit = _big("Run QC & 3D View", "Check Set A vs Set B clashes, create colored isometric 3D clash view & place deletable clash markers.")
    btn_qc_resolve = _big("Auto-Resolve Clashes", "Auto-fix via JoinGeometry (Column cuts Wall/Beam) & beam/wall soffit offsets, then re-run QC.")
    btn_qc_clear_mk = _small("Clear Markers", "One-click delete all tagged BF_CLASH_MARKER 3D clash point markers.")
    btn_qc_back = _small("< Back: 4 Structure", "Return to Step 4 Structure.")
    for _wb_qc in (btn_qc_audit, btn_qc_resolve, btn_qc_clear_mk, btn_qc_back):
        row_qc_act.Children.Add(_wb_qc)

    lbl_qc_status = _lbl("Click 'Run QC & 3D View' to check clashes, generate the colored 3D view & mark clash points.", fg=_hex_brush(_HEX_MUTED))
    lbl_qc_status.TextWrapping = TextWrapping.Wrap; lbl_qc_status.Margin = Thickness(0, 0, 0, 6)
    sp_qcb.Children.Add(lbl_qc_status)

    _qc_cols = (30, 58, 76, 118, 122, 58, 76, 76, 50, 74)
    qc_hdr = Border(); qc_hdr.Background = _hex_brush("#EAEAEA")
    qc_hdr.BorderBrush = _hex_brush(_HEX_BORDER); qc_hdr.BorderThickness = Thickness(1, 1, 1, 0)
    qc_hdr.Padding = Thickness(6, 3, 6, 3)
    qchg = Grid()
    for _qw in _qc_cols:
        _qcd = ColumnDefinition()
        _qcd.Width = GridLength(1, GridUnitType.Star) if _qw == 122 else GridLength(_qw, GridUnitType.Pixel)
        qchg.ColumnDefinitions.Add(_qcd)
    for _qci, _qhl in enumerate(("#", "Elem A", "Cat A", "XYZ (m)", "Status (mm)", "Elem B", "Cat B", "QC", "View", "Review")):
        _qht = TextBlock(); _qht.Text = _qhl; _qht.FontWeight = FontWeights.SemiBold; _qht.FontSize = 9.9
        Grid.SetColumn(_qht, _qci); qchg.Children.Add(_qht)
    qc_hdr.Child = qchg; sp_qcb.Children.Add(qc_hdr)

    qc_rows_panel = StackPanel(); qc_rows_panel.Background = Brushes.White
    qc_scroll = ScrollViewer(); qc_scroll.MaxHeight = 260; qc_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    qc_scroll.Content = qc_rows_panel
    qc_br = Border(); qc_br.BorderBrush = _hex_brush(_HEX_BORDER); qc_br.BorderThickness = Thickness(1, 0, 1, 1)
    qc_br.Child = qc_scroll; sp_qcb.Children.Add(qc_br)
    sp_qc.Children.Add(gb_qc)
    page_map["w_qc"] = pg_qc

    # ---------------------------------------------------------------
    # PAGE 4 — OVERLAY (Simple 1-Click Direct PDF Placement in Revit Views)
    # ---------------------------------------------------------------
    pg_overlay, sp_overlay = _new_page()
    sp_overlay.Children.Add(_lbl("Step 4 — Overlay: place each floor plan PDF directly into its Revit view.", bold=True, size=13.0))
    hint3 = _lbl("Pivot comes from the in-memory CSV bus. Click 'Place PDFs in Views' to place every floor-plan PDF as a faint halftone underlay in its matching Revit view.",
                 fg=_hex_brush(_HEX_MUTED)); hint3.TextWrapping = TextWrapping.Wrap; hint3.Margin = Thickness(0, 2, 0, 6)
    sp_overlay.Children.Add(hint3)
    gb_o, sp_o = _group("4 — Floor plan PDF placement (pivot from CSV, halftone underlay)")

    # Single compact control bar (zero OX / OY / px/ft / 2-point scale clutter!)
    row_o_act = WrapPanel(); row_o_act.Margin = Thickness(0, 0, 0, 6); sp_o.Children.Add(row_o_act)
    cmb_o_pivot = ComboBox(); cmb_o_pivot.Width = 68; cmb_o_pivot.Height = 26; cmb_o_pivot.Margin = Thickness(0, 0, 10, 4)
    cmb_o_pivot.Items.Add("7F"); cmb_o_pivot.Items.Add("1F"); cmb_o_pivot.Items.Add("0,0")
    cmb_o_pivot.SelectedIndex = 0
    cmb_o_pivot.ToolTip = "Shared grid intersection pivot read from the in-memory CSV bus."
    txt_o_trans = TextBox(); txt_o_trans.Text = "60"; txt_o_trans.Width = 38; txt_o_trans.Height = 26; txt_o_trans.Margin = Thickness(0, 0, 8, 4)
    txt_o_trans.ToolTip = "Underlay transparency in Revit VG (0–100%). Default 60%."
    chk_o_half = CheckBox(); chk_o_half.Content = "Halftone"; chk_o_half.IsChecked = True
    chk_o_half.VerticalAlignment = VerticalAlignment.Center; chk_o_half.Margin = Thickness(0, 0, 12, 4); chk_o_half.FontSize = 11.0
    btn_o_push_stack = _big("Place PDFs in Views", "Rename Level 0/1 to PDF names, align at the CSV pivot, and place each PDF into its matching Revit Floor Plan view.")
    btn_o_approve = _big("Approve & Next: 5 Validate  >", "Approve this overlay once and continue to constructability validation.")
    btn_o_back = _big("< Back: 3 Grids", "Go back to Grids & Levels study.")
    for w in (_lbl("Pivot:", mr=4), cmb_o_pivot, _lbl("Transp %:", mr=4), txt_o_trans, chk_o_half,
              btn_o_push_stack, btn_o_approve, btn_o_back):
        row_o_act.Children.Add(w)

    lbl_o_status = _lbl("Ready — review floor-plan PDF mapping below and click 'Place PDFs in Views'.", fg=_hex_brush(_HEX_MUTED))
    lbl_o_status.TextWrapping = TextWrapping.Wrap; lbl_o_status.Margin = Thickness(0, 0, 0, 6); sp_o.Children.Add(lbl_o_status)

    # Simple Floor Plan <-> PDF Mapping Table (clickable preview thumbnails!)
    ov_hdr = Border(); ov_hdr.Background = _hex_brush("#EAEAEA")
    ov_hdr.BorderBrush = _hex_brush(_HEX_BORDER); ov_hdr.BorderThickness = Thickness(1, 1, 1, 0)
    ov_hdr.Padding = Thickness(6, 4, 6, 4)
    ovhg = Grid()
    for _ow in (32, 76, 220, 170, 68, 120):
        _ocd = ColumnDefinition()
        _ocd.Width = GridLength(_ow, GridUnitType.Pixel) if _ow != 120 else GridLength(1, GridUnitType.Star)
        ovhg.ColumnDefinitions.Add(_ocd)
    for _oci, _ohl in enumerate(("#", "Preview", "Revit Floor Plan View", "PDF Sheet", "Pivot", "Status")):
        _oht = TextBlock(); _oht.Text = _ohl; _oht.FontWeight = FontWeights.SemiBold; _oht.FontSize = 10.6
        Grid.SetColumn(_oht, _oci); ovhg.Children.Add(_oht)
    ov_hdr.Child = ovhg; sp_o.Children.Add(ov_hdr)
    ov_map_panel = StackPanel(); ov_map_panel.Background = Brushes.White
    ov_map_scroll = ScrollViewer(); ov_map_scroll.MaxHeight = 290; ov_map_scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    ov_map_scroll.Content = ov_map_panel
    ov_br = Border(); ov_br.BorderBrush = _hex_brush(_HEX_BORDER); ov_br.BorderThickness = Thickness(1, 0, 1, 1)
    ov_br.Child = ov_map_scroll; sp_o.Children.Add(ov_br)

    # Hidden compatibility stubs so legacy shared helpers never throw AttributeError
    txt_o_ox = TextBox(); txt_o_ox.Text = "0"
    txt_o_oy = TextBox(); txt_o_oy.Text = "0"
    txt_o_ppf = TextBox(); txt_o_ppf.Text = "1"
    chk_o_heat = CheckBox(); chk_o_heat.IsChecked = False
    lbl_o_zoom = TextBlock()
    wiz_canvas = Canvas(); wiz_canvas.Width = 10; wiz_canvas.Height = 10

    sp_overlay.Children.Add(gb_o)
    page_map["w_overlay"] = pg_overlay

    # ---------------------------------------------------------------
    # PAGE 4 — VALIDATE
    # ---------------------------------------------------------------
    pg_validate, sp_validate = _new_page()
    sp_validate.Children.Add(_lbl("Step 5 — Validate: constructability check, clashes, and revision clouds.", bold=True, size=13.0))
    hint4 = _lbl("Offline rules check column jamb clearance (>= 0.90 ft), joined-wall clearance (>= 0.35 ft), window sills, host walls, opening fit, MEP clearance, and equipment access. Missing data is reported and never invented.",
                 fg=_hex_brush(_HEX_MUTED)); hint4.TextWrapping = TextWrapping.Wrap; hint4.Margin = Thickness(0, 2, 0, 8)
    sp_validate.Children.Add(hint4)
    gb_v, sp_v = _group("4 — Constructability and clash check")
    v_cnt_row, v_cnt = _counter_row(); sp_v.Children.Add(v_cnt_row)
    row_v = WrapPanel(); sp_v.Children.Add(row_v)
    btn_v_run = _big("Run Constructability Check", "Run the offline constructability and clash rules for the selected floor.")
    btn_v_clouds = _big("Create Revision Clouds in Revit", "Create red revision clouds, text notes, and RFI entries for the selected issue list.")
    btn_v_next = _big("Next: 6 Build  >", "Go to the serial build step.")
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
    sp_build.Children.Add(_lbl("Step 6 — Build: serial build in Revit, structure first, BF_ID read-back.", bold=True, size=13.0))
    hint5 = _lbl("Build one floor at a time in a fixed order: footings, columns, walls, slabs, openings. Read back every BF_ID and require zero disconnected elements.",
                 fg=_hex_brush(_HEX_MUTED)); hint5.TextWrapping = TextWrapping.Wrap; hint5.Margin = Thickness(0, 2, 0, 8)
    sp_build.Children.Add(hint5)
    gb_b, sp_b = _group("5 — Serial build (structure first) and BF__ID read-back")
    row_b = WrapPanel(); sp_b.Children.Add(row_b)
    btn_b_build = _big("Build Serially — Structure First", "Plan agents if needed, approve all, and run the serial single-threaded Revit build.")
    btn_b_auto = _big("Auto-Run All Floors", "Use the existing Auto-Run flow with one plan preview confirmation.")
    btn_b_next = _big("Next: 7 QA  >", "Go to the QA, counters, and save step.")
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
    sp_qa.Children.Add(_lbl("Step 7 — QA: filters, views, sheets, revision clouds; save and rerun.", bold=True, size=13.0))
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
        def _del(idx):
            rows = state.get("regRows") or []
            if 0 <= idx < len(rows):
                _push_undo("register", json.loads(json.dumps(rows)))
                removed = rows.pop(idx)
                lbl_a_count.Text = "Removed page: {0}".format(removed.get("fileName") or removed.get("displayName") or idx + 1)
                refresh_reg_ui()
        def _chg():
            b_cnt = len([r for r in (state.get("regRows") or [])
                         if r.get("selected") and r.get("role") in ctx["buildable_roles"]])
            lbl_a_count.Text = "{0} page(s) loaded  |  {1} buildable floor plan(s) assigned.".format(
                len(state.get("regRows") or []), b_cnt)
        render_register_rows(wiz_reg_rows_panel, state.get("regRows") or [], _chg, _mv, _del)
        _chg()
        try:
            rep = state.get("pdfStudyReport") or {}
            if rep.get("summaryText"):
                txt_a_study_box.Text = rep["summaryText"]
        except Exception:
            pass
        # Automatically split multi-view sheets (e.g., Basement + Ground on p1, 1st + 2nd on p2) ONCE per new upload!
        try:
            cur_rows = state.get("regRows") or []
            if cur_rows and not any(r.get("parentItemId") for r in cur_rows):
                run_sig = "|".join(str(r.get("itemId") or "") for r in cur_rows)
                if run_sig and state.get("_autoSplitSig") != run_sig and env.get("GEMINI_API_KEY") and env.get("GEMINI_MODEL"):
                    state["_autoSplitSig"] = run_sig
                    _split_multi_view_sheets()
        except Exception:
            pass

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
        raw_ppf = str(txt_o_ppf.Text or "").strip()
        raw_ox = str(txt_o_ox.Text or "").strip()
        raw_oy = str(txt_o_oy.Text or "").strip()
        if not raw_ppf:
            lbl_o_status.Text = "Enter px/ft scale (or use 2-Point Scale) before clicking Save Scale."
            log("Calibration: missing px/ft value."); return
        try:
            ppf = float(raw_ppf)
            ox = float(raw_ox) if raw_ox else 0.0
            oy = float(raw_oy) if raw_oy else 0.0
            if ppf <= 0:
                raise ValueError("px/ft must be greater than zero.")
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

    def _sync_revit_ctx(proj_name, unit_label, unit_sys):
        try:
            lbl_i_revit_ctx.Text = "Revit Project: {0}   |   Input Units: {1} ({2})".format(
                proj_name or "—", unit_label or "ft", unit_sys or "imperial")
            lbl_g_unit.Text = "Units: " + str(unit_label or "ft")
        except Exception:
            pass

    def _parse_axis_list(text_val, unit_label):
        from beamforge import pdf_stack_setup
        out = []
        raw = str(text_val or "").strip()
        if not raw:
            return out
        for part in raw.replace(";", ",").split(","):
            s = part.strip()
            if not s:
                continue
            out.append(pdf_stack_setup.unit_to_ft(float(s), unit_label))
        return out

    def _analyze_grids_levels():
        try:
            from beamforge import pdf_stack_setup
            u_lbl = str(state.get("revitUnitsLabel") or "ft")
            study = pdf_stack_setup.build_input_study_summary(
                state.get("regRows") or [], ctx["buildable_roles"], unit_label=u_lbl)
            wiz["studyContext"] = study
            state["studyContext"] = study

            from beamforge import datum_csv_bus, pdf_input_study
            gl_levels_panel.Children.Clear()
            study_rep = state.get("pdfStudyReport") or {}
            # Single source of truth: unpack from in-memory CSV bus if present
            csv_levels, csv_xg, csv_yg = datum_csv_bus.unpack_csv_bus(state.get("datumCsv"))
            if csv_levels:
                study_rep["datumLevels"] = csv_levels
                z_r = (round(min(d["elevationFt"] for d in csv_levels) - 3.0, 2), round(max(d["elevationFt"] for d in csv_levels) + 3.0, 2))
                study_rep["gridZRangeFt"] = z_r
                study_rep["levelAudit"] = pdf_input_study.compute_level_audit(csv_levels, grid_z_range=z_r)
            level_audit = study_rep.get("levelAudit") or []
            datum_levels = study_rep.get("datumLevels") or []
            fps = study.get("floorPlans") or []
            if level_audit:
                for i, la in enumerate(level_audit):
                    br = Border()
                    br.Background = Brushes.White if i % 2 == 0 else _hex_brush("#F8F8F8")
                    br.BorderBrush = _hex_brush("#E0E0E0"); br.BorderThickness = Thickness(0, 0, 0, 1)
                    br.Padding = Thickness(6, 3, 6, 3)
                    rg = Grid()
                    for _lw in (28, 220, 82, 76, 86, 62, 70):
                        _lcd = ColumnDefinition()
                        _lcd.Width = GridLength(_lw, GridUnitType.Pixel) if _lw != 220 else GridLength(1, GridUnitType.Star)
                        rg.ColumnDefinitions.Add(_lcd)
                    ev_u = pdf_input_study.ft_to_unit(la["elevationFt"], u_lbl)
                    d_u = pdf_input_study.ft_to_unit(la["storyHeightFt"], u_lbl)
                    vals = (
                        str(la["index"]),
                        la["name"],
                        "{0:+.1f} {1}".format(ev_u, u_lbl),
                        "-" if i == 0 else "{0:+.1f} {1}".format(d_u, u_lbl),
                        "Story" if la["isBuildingStory"] else "Datum",
                        "BLUE" if la["markerColor"] == "blue" else "BLACK",
                        "OK" if la["gridIntersectsAllLevels"] else "MISS",
                    )
                    for ci, v in enumerate(vals):
                        tb = TextBlock(); tb.Text = v; tb.FontSize = 10.2
                        tb.Foreground = _hex_brush(_HEX_GREEN if v in ("OK", "BLUE") else (_HEX_RED if v == "MISS" else _HEX_TEXT))
                        if v in ("BLUE", "OK", "MISS"):
                            tb.FontWeight = FontWeights.SemiBold
                        Grid.SetColumn(tb, ci); rg.Children.Add(tb)
                    br.Child = rg; gl_levels_panel.Children.Add(br)
            elif not datum_levels and not fps:
                tb = TextBlock(); tb.Text = "No buildable floor plans checked yet. Upload a PDF in Step 1 and review Step 2."
                tb.Foreground = _hex_brush(_HEX_MUTED); tb.Margin = Thickness(6); gl_levels_panel.Children.Add(tb)
            else:
                for i, fp in enumerate(fps):
                    br = Border()
                    br.Background = Brushes.White if i % 2 == 0 else _hex_brush("#F8F8F8")
                    br.BorderBrush = _hex_brush("#E0E0E0"); br.BorderThickness = Thickness(0, 0, 0, 1)
                    br.Padding = Thickness(6, 3, 6, 3)
                    t = TextBlock()
                    t.Text = "{0}.  {1}   |   Elev: {2:g} {3} ({4:.2f} ft)".format(
                        i + 1, fp.get("name"), fp.get("elevation"), u_lbl, fp.get("elevation_ft"))
                    t.FontSize = 10.4; t.Foreground = _hex_brush(_HEX_TEXT)
                    br.Child = t; gl_levels_panel.Children.Add(br)

            ctx_lines = study.get("contextLines") or []
            if ctx_lines:
                gl_ctx_box.Text = "\n".join(ctx_lines)
            else:
                gl_ctx_box.Text = "No supporting background sheets found (all pages are either assigned as floor plans or ignored)."

            gl_grids_panel.Children.Clear()
            gs = (state.get("pdfStudyReport") or {}).get("gridStudy") or {}
            if csv_xg or csv_yg:
                ga = pdf_input_study.compute_grid_audit(csv_xg, csv_yg)
                gs["xGrids"] = csv_xg; gs["yGrids"] = csv_yg; gs["audit"] = ga
            ga = gs.get("audit") or {}
            x_rows = ga.get("xRows") or []
            y_rows = list(reversed(ga.get("yRows") or []))
            # Auto-pull live Revit grids whenever OCR snippet didn't contain a full bubble chain
            if (not x_rows and not y_rows) and ctx.get("read_revit_grids"):
                try:
                    rvt_g = ctx["read_revit_grids"]() or []
                    xs_live = [g for g in rvt_g if g.get("orientation") == "vertical"]
                    ys_live = [g for g in rvt_g if g.get("orientation") == "horizontal"]
                    if xs_live or ys_live:
                        ga = pdf_input_study.compute_grid_audit(xs_live, ys_live)
                        x_rows = ga.get("xRows") or []
                        y_rows = list(reversed(ga.get("yRows") or []))
                        xs_lbl = ", ".join(r["name"] for r in x_rows)
                        ys_lbl = ", ".join(r["name"] for r in y_rows)
                        gs = {
                            "xGrids": [{"name": r["name"], "posFt": r["posFt"]} for r in x_rows],
                            "yGrids": [{"name": r["name"], "posFt": r["posFt"]} for r in (ga.get("yRows") or [])],
                            "audit": ga,
                            "summary": (
                                "Live Revit Grids — X=[{0}] ({1} lines, span={2:.2f} ft, checksum={3}) | "
                                "Y=[{4}] ({5} lines, span={6:.2f} ft, checksum={7}) | "
                                "Close-bay elbows (<3ft): {8}"
                            ).format(
                                xs_lbl, len(x_rows), ga["xTotalFt"], "OK" if ga["xChecksumOk"] else "FAIL",
                                ys_lbl, len(y_rows), ga["yTotalFt"], "OK" if ga["yChecksumOk"] else "FAIL",
                                len(ga["closeBayWarnings"]),
                            ),
                        }
                        state.setdefault("pdfStudyReport", {})["gridStudy"] = gs
                except Exception:
                    pass
            all_g = [("X (Vert)", r) for r in x_rows] + [("Y (Horiz)", r) for r in y_rows]
            if not all_g:
                tb = TextBlock(); tb.Text = "No grid bubbles detected yet in OCR snippet."
                tb.Foreground = _hex_brush(_HEX_MUTED); tb.Margin = Thickness(6); gl_grids_panel.Children.Add(tb)
            else:
                for i, (ax, gr) in enumerate(all_g):
                    br = Border()
                    br.Background = Brushes.White if i % 2 == 0 else _hex_brush("#F8F8F8")
                    br.BorderBrush = _hex_brush("#E0E0E0"); br.BorderThickness = Thickness(0, 0, 0, 1)
                    br.Padding = Thickness(6, 2, 6, 2)
                    gg = Grid()
                    for _gw in (62, 62, 108, 108, 140):
                        _gcd = ColumnDefinition()
                        _gcd.Width = GridLength(_gw, GridUnitType.Pixel) if _gw != 140 else GridLength(1, GridUnitType.Star)
                        gg.ColumnDefinitions.Add(_gcd)
                    bay_s = gr["bayLabel"] if gr.get("bayLabel") else "{0:.2f} {1}".format(pdf_input_study.ft_to_unit(gr["bayFt"], u_lbl), u_lbl)
                    cum_s = "{0:.2f} {1}".format(pdf_input_study.ft_to_unit(gr["cumOffsetFt"], u_lbl), u_lbl)
                    elb_s = "Elbow (<3ft)!" if gr.get("elbowFlag") else "Circle Bubble"
                    vals = (ax, gr["name"], bay_s if gr["bayFt"] > 0 or gr["name"] in ("1", "F") else "-", cum_s, elb_s)
                    for ci, v in enumerate(vals):
                        tb = TextBlock(); tb.Text = v; tb.FontSize = 10.1
                        if v == "Elbow (<3ft)!":
                            tb.Foreground = _hex_brush(_HEX_AMBER); tb.FontWeight = FontWeights.SemiBold
                        else:
                            tb.Foreground = _hex_brush(_HEX_TEXT)
                        Grid.SetColumn(tb, ci); gg.Children.Add(tb)
                    br.Child = gg; gl_grids_panel.Children.Add(br)

            z_rng = study_rep.get("gridZRangeFt")
            z_txt = "  |  3D Grid Z: [{0:+.1f} ft, {1:+.1f} ft]".format(z_rng[0], z_rng[1]) if z_rng else ""
            d_notes = "  |  ".join(study_rep.get("datumNotes") or [])
            d_txt = ("  |  " + d_notes) if d_notes else ""
            txt_g_bubbles.Text = str(gs.get("summary") or "No grid bubbles detected yet.") + z_txt + d_txt
            lbl_g_unit.Text = "Units: " + u_lbl
            lbl_g_status.Text = study.get("studyNote") or "Study complete."
            log("PDF Study: " + lbl_g_status.Text)
        except Exception as ex:
            msg = plain_error(ex); lbl_g_status.Text = msg; log("PDF Study error: " + msg)

    def _create_grids_and_levels():
        try:
            from beamforge import datum_csv_bus, pdf_stack_setup
            u_lbl = str(state.get("revitUnitsLabel") or "ft")
            # Primary source of truth: read straight from in-memory CSV bus (zero lost data between layers!)
            csv_levels, csv_xg, csv_yg = datum_csv_bus.unpack_csv_bus(state.get("datumCsv"))
            study_rep = state.get("pdfStudyReport") or {}
            study = wiz.get("studyContext") or pdf_stack_setup.build_input_study_summary(
                state.get("regRows") or [], ctx["buildable_roles"], unit_label=u_lbl)
            fps = study.get("floorPlans") or []

            if csv_levels:
                level_specs = [{"name": dl["name"], "elevation_ft": dl["elevationFt"], "create_plan": bool(dl.get("createPlan", True))} for dl in csv_levels]
            else:
                datum_levels = study_rep.get("datumLevels") or []
                if datum_levels:
                    level_specs = [{"name": dl["name"], "elevation_ft": dl["elevationFt"], "create_plan": bool(dl.get("createPlan", True))} for dl in datum_levels]
                elif fps:
                    level_specs = [{"name": fp["name"], "elevation_ft": fp["elevation_ft"], "create_plan": True} for fp in fps]
                else:
                    msg = "No Levels loaded yet. Click 'Read Sheets via Vision' first."
                    lbl_g_status.Text = msg; log("GRIDS & LEVELS: " + msg); return

            gs = study_rep.get("gridStudy") or {}
            named_x = csv_xg if csv_xg else (gs.get("xGrids") or [])
            named_y = csv_yg if csv_yg else (gs.get("yGrids") or [])
            lib_dir = env.get("REVIT_LIBRARY_DIR") or ""
            log("GRIDS & LEVELS queued: {0} level(s), {1} X-grid(s), {2} Y-grid(s) (CSV bus={3}).".format(
                len(level_specs), len(named_x), len(named_y), "YES" if (csv_levels or csv_xg or csv_yg) else "fallback"))

            def _job_gl(uiapp):
                try:
                    ad = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else ctx.get("doc")
                    if ad is None:
                        _ui_invoke(lambda: (setattr(lbl_g_status, "Text", "Open a Revit 2024 project before creating Grids & Levels."), log("GRIDS & LEVELS: no active doc.")))
                        return
                    res = pdf_stack_setup.run_grids_and_levels_only(
                        ad, level_specs, [], [], named_x_grids=named_x, named_y_grids=named_y, library_dir=lib_dir)
                    g = res.get("grids") or {}
                    gh = (" | Grid Head: " + str(g.get("grid_head"))) if g.get("grid_head") else ""
                    msg = "Created {0} level(s) (updated {1}, plans +{2}) and {3} grid(s) ({4} already existed){5}.".format(
                        res.get("levels_created", 0), res.get("levels_updated", 0),
                        res.get("plan_views_created", 0), g.get("created", 0), g.get("skipped", 0), gh)
                    _ui_invoke(lambda: (setattr(lbl_g_status, "Text", msg), log("GRIDS & LEVELS OK: " + msg)))
                except Exception as ex_j:
                    import traceback as _tb
                    em = plain_error(ex_j)
                    det = _tb.format_exc()
                    _ui_invoke(lambda: (setattr(lbl_g_status, "Text", em), log("GRIDS & LEVELS FAILED: " + em + "\n" + det[:400])))
            runner = ctx.get("run_in_revit")
            if runner is not None and not headless:
                lbl_g_status.Text = "Creating {0} Level(s) & {1} Grid(s) in Revit...".format(len(level_specs), len(named_x) + len(named_y))
                runner(_job_gl)
            else:
                _job_gl(None)
        except Exception as ex:
            msg = plain_error(ex); lbl_g_status.Text = msg; log("Grids & Levels error: " + msg)

    def _ui_invoke(fn):
        disp = ctx.get("dispatcher")
        if disp is not None:
            try:
                from System import Action
                disp.BeginInvoke(Action(fn))
                return
            except Exception:
                pass
        fn()

    def _on_apply_revit_unit(s, a):
        new_u = str(cmb_i_units.SelectedItem or "ft")
        def _finish(ok, msg):
            lbl_i_status.Text = msg
            log(msg)
            if ok:
                state["revitUnitsLabel"] = new_u
                state["revitUnitSystem"] = "metric" if new_u in ("mm", "cm", "m") else "imperial"
                _sync_revit_ctx(state.get("projectName") or "—", new_u, state["revitUnitSystem"])
                try:
                    from beamforge import pdf_input_study
                    rvt_lvs = ctx["read_revit_levels"]() if ctx.get("read_revit_levels") else []
                    state["pdfStudyReport"] = pdf_input_study.study_and_normalize_register_rows(
                        state.get("regRows") or [], unit_label=new_u, revit_levels=rvt_lvs)
                    refresh_reg_ui()
                    _analyze_grids_levels()
                except Exception:
                    pass
                try:
                    ctx["refresh_health"]()
                except Exception:
                    pass

        async_fn = ctx.get("set_revit_unit_async")
        if async_fn is not None and not headless:
            lbl_i_status.Text = "Updating Revit Length units to {0}...".format(new_u)
            async_fn(new_u, _finish)
            return
        fn = ctx.get("set_revit_unit")
        if fn is None:
            lbl_i_status.Text = "Unit switcher unavailable outside Revit."
            return
        ok, msg = fn(new_u)
        _finish(ok, msg)

    btn_i_apply_unit.Click += _on_apply_revit_unit

    # ---------------------------------------------------------------
    # WIRING
    # ---------------------------------------------------------------
    btn_pdf.Click += lambda s, a: ctx["open_pdf"]()
    btn_pdf.ToolTip = "Pick PDF, DWG, or DXF files. Beamforge extracts sheets/pages, renders previews, reads text or CAD layers, and auto-assigns roles & view names."
    btn_a_pdf.Click += lambda s, a: (ctx["open_pdf_append"]() if ctx.get("open_pdf_append") else ctx["open_pdf"]())
    def _split_multi_view_sheets():
        rows = state.get("regRows") or []
        if not rows:
            lbl_a_count.Text = "No PDF / DWG sheets loaded yet. Upload a PDF or DWG first."
            return
        btn_a_split.IsEnabled = False
        lbl_a_count.Text = "Scanning {0} sheet(s) for multiple floor plans / elevations / sections via Vision...".format(len(rows))
        log("MULTI-VIEW SPLIT: scanning {0} sheet(s)...".format(len(rows)))

        def _bg_split():
            try:
                from beamforge import pdf_sheet_splitter
                new_rows, stats = pdf_sheet_splitter.split_multi_view_register_rows(
                    rows, env, log_fn=lambda m: _ui_invoke(lambda _m=m: log(_m)))
                def _done():
                    state["regRows"] = new_rows
                    refresh_reg_ui()
                    btn_a_split.IsEnabled = True
                    msg = "Multi-view split done: split {0} sheet(s) into {1} cropped sub-view(s) (total {2} row(s)).".format(
                        stats["splitSheets"], stats["createdSubviews"], stats["totalRows"])
                    lbl_a_count.Text = msg
                    log("MULTI-VIEW SPLIT OK: " + msg)
                    if stats.get("errors"):
                        log("Multi-view warnings: " + "; ".join(stats["errors"][:5]))
                _ui_invoke(_done)
            except Exception as ex_sp:
                em = plain_error(ex_sp)
                _ui_invoke(lambda: (
                    setattr(btn_a_split, "IsEnabled", True),
                    setattr(lbl_a_count, "Text", "Multi-view split failed: " + em),
                    log("MULTI-VIEW SPLIT ERR: " + em),
                ))

        import threading as _thsp
        tsp = _thsp.Thread(target=_bg_split); tsp.daemon = True; tsp.start()

    btn_a_split.Click += lambda s, a: _split_multi_view_sheets()
    btn_a_save.Click += lambda s, a: save_register(env, state, log, apply_ar_snap)
    btn_a_next.Click += lambda s, a: (_analyze_grids_levels(), switch_page("w_grids"))
    def _run_vision_datum_study():
        rows = state.get("regRows") or []
        if not rows:
            lbl_g_status.Text = "No PDF / DWG sheets loaded yet. Upload a PDF or DWG in Step 1 first."
            return
        u_lbl = str(state.get("revitUnitsLabel") or "ft")
        lbl_g_status.Text = "Reading Floor Plan & Elevation sheet images via Gemini Vision (TLS 1.2 strict JSON schema)..."
        log("Vision Datum Study started on {0} sheet(s)...".format(len(rows)))
        def _bg_vis():
            try:
                from beamforge import pdf_datum_extractor
                rep = pdf_datum_extractor.extract_datums_with_gemini_vision(rows, env, unit_label=u_lbl, timeout_sec=60)
                def _done_vis():
                    if rep and (rep.get("datumLevels") or (rep.get("gridStudy") or {}).get("xGrids")):
                        state["pdfStudyReport"] = rep
                        if rep.get("datumCsv"):
                            state["datumCsv"] = rep["datumCsv"]
                        _analyze_grids_levels()
                        refresh_reg_ui()
                        lbl_g_status.Text = rep.get("summaryText") or "Vision Datum Study complete."
                        log("VISION STUDY OK (CSV bus packed in memory): " + lbl_g_status.Text)
                    else:
                        lbl_g_status.Text = "Vision returned no datums (check GEMINI_API_KEY / GEMINI_MODEL / sheet PNGs). Using offline study."
                        log(lbl_g_status.Text)
                        _analyze_grids_levels()
                _ui_invoke(_done_vis)
            except Exception as ex_v:
                em = plain_error(ex_v)
                _ui_invoke(lambda: (setattr(lbl_g_status, "Text", "Vision error: " + em), log("Vision error: " + em)))
        import threading as _thv
        tv = _thv.Thread(target=_bg_vis)
        tv.daemon = True
        tv.start()

    btn_g_analyze.Click += lambda s, a: _analyze_grids_levels()
    btn_g_vision.Click += lambda s, a: _run_vision_datum_study()
    btn_g_create.Click += lambda s, a: _create_grids_and_levels()
    def _set_st_busy(is_busy, pct=None, label=None):
        def _upd():
            ctrls = [btn_st_extract, btn_st_build, btn_st_back, chk_st_tags] + list(st_row_combos)
            for ctrl in ctrls:
                try:
                    ctrl.IsEnabled = not is_busy
                except Exception:
                    pass
            if pct is not None:
                p = max(0, min(100, int(pct)))
                st_prog.Value = p
                lbl_st_pct.Text = "{0}% — {1}".format(p, label or ("Working..." if is_busy else "Done"))
        _ui_invoke(_upd)

    def _get_st_library_options():
        opts = {"wall": ["Auto (Concrete)"], "door": ["Auto (Doors)"], "window": ["Auto (Windows)"]}
        try:
            ad = ctx.get("doc")
            if ad is not None:
                try:
                    from Autodesk.Revit.DB import Element as _El, FilteredElementCollector as _FEC, WallKind as _WK, WallType as _WT
                    conc = []; other = []
                    for wt in _FEC(ad).OfClass(_WT):
                        try:
                            if wt.Kind != _WK.Basic:
                                continue
                            nm = str(_El.Name.__get__(wt) or "").strip()
                            if not nm:
                                continue
                            if "concrete" in nm.lower():
                                conc.append(nm)
                            else:
                                other.append(nm)
                        except Exception:
                            pass
                    opts["wall"].extend(sorted(set(conc)))
                    opts["wall"].extend(sorted(set(other)))
                except Exception:
                    pass
            from beamforge import grid_anchored_builder as _gab
            u_lbl = str(state.get("revitUnitsLabel") or "ft")
            lib_dir = _gab.resolve_unit_library_dir(
                env_lib_dir=str(env.get("REVIT_LIBRARY_DIR") or "").strip(),
                unit_label=u_lbl,
                libraries_root=str(env.get("REVIT_LIBRARIES_ROOT") or "").strip(),
            )
            cat_specs = (
                ("door", "Doors", "OST_Doors"),
                ("window", "Windows", "OST_Windows"),
                ("col", "Structural Columns", "OST_StructuralColumns"),
                ("beam", "Structural Framing", "OST_StructuralFraming"),
                ("footing", "Structural Foundations", "OST_StructuralFoundation"),
            )
            for key, sub, bic_name in cat_specs:
                found = []
                # 1. Include already-loaded FamilySymbols from the active Revit document
                if ad is not None:
                    try:
                        from Autodesk.Revit.DB import BuiltInCategory as _BIC, Element as _El, FamilySymbol as _FS, FilteredElementCollector as _FEC
                        bic_val = getattr(_BIC, bic_name)
                        for sym in _FEC(ad).OfCategory(bic_val).OfClass(_FS):
                            try:
                                fn = str(_El.Name.__get__(sym.Family) or "").strip()
                                tn = str(_El.Name.__get__(sym) or "").strip()
                                if fn and tn:
                                    found.append("{0} : {1}".format(fn, tn))
                            except Exception:
                                pass
                    except Exception:
                        pass
                # 2. Scan unit-matched official Revit Libraries (English\US for metric, English-Imperial\US for imperial)
                sub_dir = os.path.join(lib_dir, sub) if lib_dir else ""
                if sub_dir and os.path.isdir(sub_dir):
                    for root, _, files in os.walk(sub_dir):
                        for fn in files:
                            if fn.lower().endswith(".rfa"):
                                found.append(fn)
                uniq = sorted(set(found))
                if key == "footing":
                    # Prioritize Footing-Rectangular.rfa right after Auto
                    rect = [x for x in uniq if "footing-rectangular" in x.lower()]
                    rest = [x for x in uniq if "footing-rectangular" not in x.lower()]
                    uniq = rect + rest
                opts[key] = ["Auto ({0})".format(sub.split()[-1])] + uniq[:80]
        except Exception as ex_dd:
            log("Dropdown options warning: " + str(ex_dd))
        return opts

    _st_refresh_ref = [None]

    def _resolve_active_lib_and_label():
        u_lbl_cur = str(state.get("revitUnitsLabel") or "ft").strip()
        is_met = u_lbl_cur.lower() in ("mm", "cm", "m", "metric", "metric-mm")
        ld = structure_type_catalog.resolve_library_dir_for_units(
            env_lib_dir=str(env.get("REVIT_LIBRARY_DIR") or "").strip(),
            unit_label=u_lbl_cur,
            libraries_root=str(env.get("REVIT_LIBRARIES_ROOT") or "").strip(),
        )
        mode_lbl = "US Metric (English\\US)" if is_met else "US Imperial (English-Imperial\\US)"
        return ld, mode_lbl

    def _collect_doc_types_for_cat(ck):
        out_t = []
        ad = ctx.get("doc")
        if ad is None:
            return out_t
        try:
            from Autodesk.Revit.DB import BuiltInCategory as _BIC, Element as _El, FamilySymbol as _FS, FilteredElementCollector as _FEC, FloorType as _FT
            if ck == "slab":
                for ft in _FEC(ad).OfCategory(_BIC.OST_Floors).OfClass(_FT):
                    nm = str(_El.Name.__get__(ft) or "").strip()
                    if nm and "standard" not in nm.lower():
                        out_t.append(nm)
            else:
                bic_map = {
                    "column": _BIC.OST_StructuralColumns,
                    "beam": _BIC.OST_StructuralFraming,
                    "foundation": _BIC.OST_StructuralFoundation,
                }
                if ck in bic_map:
                    for sym in _FEC(ad).OfCategory(bic_map[ck]).OfClass(_FS):
                        try:
                            fn = str(_El.Name.__get__(sym.Family) or "").strip()
                            tn = str(_El.Name.__get__(sym) or "").strip()
                            if fn and tn:
                                out_t.append("{0} : {1}".format(fn, tn))
                        except Exception:
                            pass
        except Exception:
            pass
        return out_t

    def _refresh_type_catalog_ui():
        sp_types_body.Children.Clear()
        cat = state.setdefault("stTypeCatalog", structure_type_catalog.default_catalog())
        active_lib_dir, lib_mode_lbl = _resolve_active_lib_and_label()
        # Show resolved library banner right inside Section 1!
        lib_banner = TextBlock()
        lib_banner.Text = "Active library: {0}  —  {1}".format(
            lib_mode_lbl, active_lib_dir if active_lib_dir else "not found (set REVIT_LIBRARY_DIR in .env)"
        )
        lib_banner.FontSize = 9.8
        lib_banner.Foreground = _hex_brush("#1B5E20" if active_lib_dir else "#C62828")
        lib_banner.Margin = Thickness(2, 0, 0, 4)
        lib_banner.TextWrapping = TextWrapping.Wrap
        sp_types_body.Children.Add(lib_banner)

        for ck in structure_type_catalog.CATEGORIES:
            meta = structure_type_catalog.CATEGORY_META[ck]
            entries = cat.get(ck) or []
            fam_choices = structure_type_catalog.scan_library_families(
                active_lib_dir, ck, extra_doc_types=_collect_doc_types_for_cat(ck)
            )
            box = Border(); box.Background = _hex_brush("#FAFAFA")
            box.BorderBrush = _hex_brush("#DCDCDC"); box.BorderThickness = Thickness(1)
            box.Padding = Thickness(6, 4, 6, 4); box.Margin = Thickness(0, 0, 0, 4)
            inner = StackPanel()
            # Header row with category count + clean '+' / '-' buttons (Edit Types: add/remove type marks)
            hdr_row = WrapPanel()
            hdr_row.Margin = Thickness(0, 0, 0, 3)
            hdr_t = TextBlock(); hdr_t.Text = "{0} ({1})".format(meta["title"], len(entries))
            hdr_t.FontWeight = FontWeights.SemiBold; hdr_t.FontSize = 10.6
            hdr_t.VerticalAlignment = VerticalAlignment.Center; hdr_t.Margin = Thickness(0, 0, 10, 0)
            hdr_row.Children.Add(hdr_t)
            btn_add = _small("+", "Add a new {0} type mark with its own library dropdown.".format(ck))
            btn_add.Width = 26; btn_add.FontWeight = FontWeights.Bold
            def _on_add(s, a, _ck=ck, _meta=meta, _entries=entries):
                try:
                    existing_marks = set(str(e.get("mark") or "").upper() for e in _entries)
                    n = len(_entries) + 1
                    new_mk = "{0}{1}".format(_meta["default_mark_prefix"], n)
                    while new_mk in existing_marks:
                        n += 1
                        new_mk = "{0}{1}".format(_meta["default_mark_prefix"], n)
                    ref_entry = _entries[-1] if _entries else {}
                    dims = dict((fk, float(ref_entry.get(fk) or 300.0)) for fk, _ in _meta["fields"])
                    fc = str(ref_entry.get("family_choice") or "")
                    ent = structure_type_catalog.add_or_update_type(cat, _ck, new_mk, dims, family_choice=fc)
                    structure_type_catalog.save_catalog(cat)
                    lbl_types_msg.Text = "Added {0} type '{1}' ({2}). Pick family & click Save.".format(
                        _ck, ent["mark"], structure_type_catalog.format_type_dims_mm(ent, _ck)
                    )
                    _refresh_type_catalog_ui()
                except Exception as ex_a:
                    lbl_types_msg.Text = "Could not add type: " + plain_error(ex_a)
            btn_add.Click += _on_add
            hdr_row.Children.Add(btn_add)

            btn_sub = _small("-", "Remove the last added {0} type mark.".format(ck))
            btn_sub.Width = 26; btn_sub.FontWeight = FontWeights.Bold
            btn_sub.IsEnabled = (len(entries) > 1)
            def _on_sub(s, a, _ck=ck, _entries=entries):
                if len(_entries) <= 1:
                    return
                rm_mk = str(_entries[-1].get("mark") or "")
                structure_type_catalog.remove_type(cat, _ck, rm_mk)
                structure_type_catalog.save_catalog(cat)
                lbl_types_msg.Text = "Removed {0} type '{1}'.".format(_ck, rm_mk)
                _refresh_type_catalog_ui()
            btn_sub.Click += _on_sub
            hdr_row.Children.Add(btn_sub)
            inner.Children.Add(hdr_row)

            # Existing defined types (default: 1 per category — C1, B1, S1, F1) with S.No. + Library Family Dropdown!
            for ei, entry in enumerate(entries):
                row_e = WrapPanel(); row_e.Margin = Thickness(0, 0, 0, 3)
                lbl_sno = TextBlock(); lbl_sno.Text = "{0}.".format(ei + 1); lbl_sno.Width = 20
                lbl_sno.FontSize = 10.0; lbl_sno.FontWeight = FontWeights.SemiBold
                lbl_sno.Foreground = _hex_brush(_HEX_MUTED); lbl_sno.Margin = Thickness(0, 3, 2, 0)
                row_e.Children.Add(lbl_sno)
                lbl_mk = TextBlock(); lbl_mk.Text = "Type mark"; lbl_mk.FontSize = 10.0; lbl_mk.Margin = Thickness(0, 3, 4, 0)
                tb_mk = TextBox(); tb_mk.Text = str(entry["mark"]); tb_mk.Width = 48; tb_mk.Height = 22; tb_mk.FontSize = 10.0
                tb_mk.FontWeight = FontWeights.SemiBold; tb_mk.Margin = Thickness(0, 0, 8, 0)
                row_e.Children.Add(lbl_mk); row_e.Children.Add(tb_mk)
                field_boxes = {}
                for fkey, flbl in meta["fields"]:
                    lf = TextBlock(); lf.Text = flbl; lf.FontSize = 10.0; lf.Margin = Thickness(0, 3, 4, 0)
                    tf = TextBox(); tf.Text = "{0:g}".format(float(entry[fkey])); tf.Width = 56; tf.Height = 22; tf.FontSize = 10.0
                    tf.Margin = Thickness(0, 0, 8, 0)
                    row_e.Children.Add(lf); row_e.Children.Add(tf)
                    field_boxes[fkey] = tf

                # Per-type-mark Revit Content Library dropdown (US Metric / US Imperial!)
                lbl_fam = TextBlock(); lbl_fam.Text = "Family"; lbl_fam.FontSize = 10.0; lbl_fam.Margin = Thickness(0, 3, 4, 0)
                cmb_fam = ComboBox(); cmb_fam.Width = 235; cmb_fam.Height = 22; cmb_fam.FontSize = 9.8
                cmb_fam.Margin = Thickness(0, 0, 8, 0)
                cmb_fam.ToolTip = "Select Revit family/type from {0}.".format(lib_mode_lbl)
                cur_fc = str(entry.get("family_choice") or "").strip()
                sel_fi = 0
                for fi_i, fc_opt in enumerate(fam_choices):
                    cmb_fam.Items.Add(fc_opt)
                    if cur_fc and fc_opt.lower() == cur_fc.lower():
                        sel_fi = fi_i
                cmb_fam.SelectedIndex = sel_fi

                def _on_fam_sel(s, a, _ck=ck, _mk=entry["mark"], _cmb=cmb_fam):
                    try:
                        picked = str(_cmb.SelectedItem or "").strip()
                        ent_cur = structure_type_catalog.get_type(cat, _ck, _mk)
                        if ent_cur is not None:
                            ent_cur["family_choice"] = picked
                            structure_type_catalog.save_catalog(cat)
                            lbl_types_msg.Text = "Assigned '{0}' to {1} type '{2}'.".format(picked, _ck, _mk)
                    except Exception:
                        pass
                cmb_fam.SelectionChanged += _on_fam_sel
                row_e.Children.Add(lbl_fam); row_e.Children.Add(cmb_fam)

                btn_upd = _small("Save", "Update this type mark's dimensions & library family and persist.")
                def _on_upd(s, a, _ck=ck, _old_mk=entry["mark"], _tbmk=tb_mk, _fboxes=field_boxes, _cmb=cmb_fam):
                    try:
                        dims = dict((fk, fb.Text) for fk, fb in _fboxes.items())
                        fc_sel = str(_cmb.SelectedItem or "").strip()
                        new_mk = str(_tbmk.Text or "").strip().upper()
                        if new_mk != str(_old_mk).upper():
                            structure_type_catalog.remove_type(cat, _ck, _old_mk)
                        structure_type_catalog.add_or_update_type(cat, _ck, new_mk, dims, family_choice=fc_sel)
                        structure_type_catalog.save_catalog(cat)
                        lbl_types_msg.Text = "Saved {0} type '{1}' ({2} | {3}).".format(
                            _ck, new_mk,
                            structure_type_catalog.format_type_dims_mm(structure_type_catalog.get_type(cat, _ck, new_mk), _ck),
                            fc_sel or "Auto",
                        )
                        _refresh_type_catalog_ui()
                    except Exception as ex_u:
                        lbl_types_msg.Text = "Invalid type value: " + plain_error(ex_u)
                btn_upd.Click += _on_upd
                row_e.Children.Add(btn_upd)

                if len(entries) > 1:
                    btn_rm = _small("×", "Remove this type mark.")
                    btn_rm.Width = 24
                    def _on_rm(s, a, _ck=ck, _mk=entry["mark"]):
                        structure_type_catalog.remove_type(cat, _ck, _mk)
                        structure_type_catalog.save_catalog(cat)
                        lbl_types_msg.Text = "Removed {0} type '{1}'.".format(_ck, _mk)
                        _refresh_type_catalog_ui()
                    btn_rm.Click += _on_rm
                    row_e.Children.Add(btn_rm)

                inner.Children.Add(row_e)

            box.Child = inner
            sp_types_body.Children.Add(box)
        if _st_refresh_ref[0] is not None:
            try:
                _st_refresh_ref[0]()
            except Exception:
                pass

    _refresh_type_catalog_ui()

    def _make_section_header(title_text):
        sec_bar = Border(); sec_bar.Background = _hex_brush("#DCE7F3")
        sec_bar.BorderBrush = _hex_brush("#B4C6DA"); sec_bar.BorderThickness = Thickness(0, 1, 0, 1)
        sec_bar.Padding = Thickness(8, 4, 8, 4); sec_bar.Margin = Thickness(0, 4, 0, 0)
        tb_sec = TextBlock(); tb_sec.Text = title_text
        tb_sec.FontWeight = FontWeights.Bold; tb_sec.FontSize = 10.8; tb_sec.Foreground = _hex_brush(_HEX_TEXT)
        sec_bar.Child = tb_sec
        st_rows_panel.Children.Add(sec_bar)

        hdr = Border(); hdr.Background = _hex_brush("#EFEFEF")
        hdr.BorderBrush = _hex_brush("#D0D0D0"); hdr.BorderThickness = Thickness(0, 0, 0, 1)
        hdr.Padding = Thickness(6, 2, 6, 2)
        hg = Grid()
        for _sw in _st_col_widths:
            _scd = ColumnDefinition()
            _scd.Width = GridLength(1, GridUnitType.Star) if _sw == 120 else GridLength(_sw, GridUnitType.Pixel)
            hg.ColumnDefinitions.Add(_scd)
        for _sci, _shl in enumerate(("S.No.", "BF_ID", "Mark", "Start / Grid", "End", "Size (mm)", "Location Line", "Levels", "Inspect")):
            _sht = TextBlock(); _sht.Text = _shl; _sht.FontWeight = FontWeights.SemiBold; _sht.FontSize = 10.0
            Grid.SetColumn(_sht, _sci); hg.Children.Add(_sht)
        hdr.Child = hg
        st_rows_panel.Children.Add(hdr)

    def _refresh_structure_table():
        try:
            from beamforge import elements_csv_bus
            walls, cols, ops, beams, slabs, footings = elements_csv_bus.unpack_elements_csv_full(state.get("elementsCsv"))
            st_rows_panel.Children.Clear()
            del st_row_combos[:]
            marks_map = state.setdefault("stRowMarks", {})
            built_ids_map = state.setdefault("stBuiltIds", {})
            active_cat = state.get("stTypeCatalog") or structure_type_catalog.default_catalog()

            def _inspect_element(bf_id_key):
                eid_val = built_ids_map.get(bf_id_key)
                if not eid_val:
                    lbl_st_status.Text = "'{0}' is not built in Revit yet. Click 'Build Structure in Revit' first.".format(bf_id_key)
                    return
                def _job_insp(uiapp):
                    try:
                        if uiapp is None or uiapp.ActiveUIDocument is None:
                            return
                        from Autodesk.Revit.DB import ElementId as _Eid, XYZ as _XYZ
                        from System import Int64 as _Int64
                        from System.Collections.Generic import List as _NetList
                        uidoc = uiapp.ActiveUIDocument
                        doc_cur = uidoc.Document
                        try:
                            eid = _Eid(_Int64(int(eid_val)))
                        except Exception:
                            eid = _Eid(int(eid_val))
                        el_obj = doc_cur.GetElement(eid)
                        if el_obj is None:
                            _ui_invoke(lambda: setattr(lbl_st_status, "Text", "'{0}' (ID {1}) no longer exists in Revit. Rebuild structure first.".format(bf_id_key, eid_val)))
                            return
                        id_list = _NetList[_Eid]()
                        id_list.Add(eid)
                        # 1. Reveal element first (switches view if needed without clearing selection)
                        try:
                            uidoc.ShowElements(id_list)
                        except Exception:
                            pass
                        # 2. Explicitly zoom & center active UIView on element bounding box (+4 ft padding)
                        try:
                            av = uidoc.ActiveView
                            bb = el_obj.get_BoundingBox(av)
                            if bb is None:
                                bb = el_obj.get_BoundingBox(None)
                            if bb is not None and av is not None:
                                pad = 4.0
                                p_min = _XYZ(bb.Min.X - pad, bb.Min.Y - pad, bb.Min.Z - pad)
                                p_max = _XYZ(bb.Max.X + pad, bb.Max.Y + pad, bb.Max.Z + pad)
                                for uv in uidoc.GetOpenUIViews():
                                    if uv.ViewId == av.Id:
                                        uv.ZoomAndCenterRectangle(p_min, p_max)
                                        break
                        except Exception:
                            pass
                        # 3. Select AFTER view switch/zoom so blue highlight sticks & never clears!
                        uidoc.Selection.SetElementIds(id_list)
                        # 4. Force immediate canvas repaint + focus Revit window so selection highlight is visible right away
                        try:
                            uidoc.RefreshActiveView()
                        except Exception:
                            pass
                        try:
                            import ctypes as _ct
                            hwnd = uiapp.MainWindowHandle
                            if hwnd is not None and int(hwnd.ToInt64()) != 0:
                                _ct.windll.user32.SetForegroundWindow(hwnd.ToInt64())
                        except Exception:
                            pass
                        _ui_invoke(lambda: setattr(lbl_st_status, "Text", "Selected & zoomed to {0} (Element ID {1}).".format(bf_id_key, eid_val)))
                    except Exception as ex_ins:
                        _ui_invoke(lambda: setattr(lbl_st_status, "Text", "Inspect failed: " + plain_error(ex_ins)))
                runner = ctx.get("run_in_revit")
                if runner is not None and not headless:
                    runner(_job_insp)
                else:
                    _job_insp(None)

            # Build grouped sections (separate section per category, S.No. restarts at 1 per section!)
            sections = []
            if footings:
                f_rows = []
                for f in footings:
                    mk_k = "footing:{0}".format(f["bf_id"])
                    mk_v = str(marks_map.get(mk_k) or f["code"] or "").strip().upper()
                    marks_map[mk_k] = mk_v
                    f_eff = structure_type_catalog.inherit_type_into_element(f, "foundation", active_cat, preferred_mark=mk_v)
                    f_rows.append((
                        (f["bf_id"], f_eff["code"], f["grid"], "Col Bot (-15%)",
                         structure_type_catalog.format_element_dims_mm(f_eff, "foundation"),
                         "Top-Center @ Col End", f["level"]),
                        f["bf_id"], "footing", "foundation",
                    ))
                sections.append(("Foundations ({0})".format(len(f_rows)), f_rows))

            if cols:
                c_rows = []
                for c in cols:
                    mk_k = "col:{0}".format(c["bf_id"])
                    mk_v = str(marks_map.get(mk_k) or c["code"] or "").strip().upper()
                    marks_map[mk_k] = mk_v
                    c_eff = structure_type_catalog.inherit_type_into_element(c, "column", active_cat, preferred_mark=mk_v)
                    c_rows.append((
                        (c["bf_id"], c_eff["code"], c["grid"], "-",
                         structure_type_catalog.format_element_dims_mm(c_eff, "column"),
                         "Grid Center", "{0} -> {1}".format(c["base_level"], c["top_level"])),
                        c["bf_id"], "col", "column",
                    ))
                sections.append(("Columns ({0})".format(len(c_rows)), c_rows))

            if walls:
                w_rows = []
                for w in walls:
                    mk_k = "wall:{0}".format(w["bf_id"])
                    mk_v = str(marks_map.get(mk_k) or w["code"] or "").strip().upper()
                    marks_map[mk_k] = mk_v
                    w_rows.append((
                        (w["bf_id"], mk_v, w["start_grid"], w["end_grid"],
                         structure_type_catalog.format_element_dims_mm(w, "wall"),
                         w["location_line"], "{0} -> {1}".format(w["base_level"], w["top_level"])),
                        w["bf_id"], "wall", None,
                    ))
                sections.append(("Walls ({0})".format(len(w_rows)), w_rows))

            if beams:
                b_rows = []
                for b in beams:
                    mk_k = "beam:{0}".format(b["bf_id"])
                    mk_v = str(marks_map.get(mk_k) or b["code"] or "").strip().upper()
                    marks_map[mk_k] = mk_v
                    b_eff = structure_type_catalog.inherit_type_into_element(b, "beam", active_cat, preferred_mark=mk_v)
                    b_rows.append((
                        (b["bf_id"], b_eff["code"], b["start_grid"], b["end_grid"],
                         structure_type_catalog.format_element_dims_mm(b_eff, "beam"),
                         "Top Level 0/0", b["level"]),
                        b["bf_id"], "beam", "beam",
                    ))
                sections.append(("Beams ({0})".format(len(b_rows)), b_rows))

            if slabs:
                s_rows = []
                for sl in slabs:
                    mk_k = "slab:{0}".format(sl["bf_id"])
                    mk_v = str(marks_map.get(mk_k) or sl["code"] or "").strip().upper()
                    marks_map[mk_k] = mk_v
                    s_eff = structure_type_catalog.inherit_type_into_element(sl, "slab", active_cat, preferred_mark=mk_v)
                    s_rows.append((
                        (sl["bf_id"], s_eff["code"], sl["min_grid"], sl["max_grid"],
                         structure_type_catalog.format_element_dims_mm(s_eff, "slab"),
                         "Perimeter", sl["level"]),
                        sl["bf_id"], "slab", "slab",
                    ))
                sections.append(("Slabs ({0})".format(len(s_rows)), s_rows))

            if not sections:
                tb = TextBlock(); tb.Text = "No structural elements extracted yet. Click 'Extract Elements (Vision)' above."
                tb.Foreground = _hex_brush(_HEX_MUTED); tb.Margin = Thickness(8); st_rows_panel.Children.Add(tb)
                return

            for sec_title, sec_rows in sections:
                _make_section_header(sec_title)
                for idx_in_sec, (vals, bf_id, kind, cat_key) in enumerate(sec_rows):
                    mark_key = "{0}:{1}".format(kind, bf_id)
                    br = Border()
                    br.Background = Brushes.White if idx_in_sec % 2 == 0 else _hex_brush("#F8F8F8")
                    br.BorderBrush = _hex_brush("#E0E0E0"); br.BorderThickness = Thickness(0, 0, 0, 1)
                    br.Padding = Thickness(6, 2, 6, 2)
                    rg = Grid()
                    for _sw in _st_col_widths:
                        _scd = ColumnDefinition()
                        _scd.Width = GridLength(1, GridUnitType.Star) if _sw == 120 else GridLength(_sw, GridUnitType.Pixel)
                        rg.ColumnDefinitions.Add(_scd)

                    # Column 0: Serial Number (restarts at 1 per section!)
                    tb_sno = TextBlock(); tb_sno.Text = str(idx_in_sec + 1)
                    tb_sno.FontSize = 10.0; tb_sno.FontWeight = FontWeights.SemiBold
                    tb_sno.Foreground = _hex_brush(_HEX_MUTED); tb_sno.VerticalAlignment = VerticalAlignment.Center
                    Grid.SetColumn(tb_sno, 0); rg.Children.Add(tb_sno)

                    cur_mark = str(marks_map.get(mark_key) or vals[1] or "").strip().upper()
                    marks_map[mark_key] = cur_mark
                    tb_size_ref = [None]
                    for ci, v in enumerate(vals):
                        col_i = ci + 1
                        if ci == 1:
                            # Mark column: dropdown from Section 1 Define types (mm) for Foundations/Columns/Beams/Slabs
                            if cat_key and (active_cat.get(cat_key) or []):
                                cb_mk = ComboBox(); cb_mk.Height = 22; cb_mk.FontSize = 10.0
                                cb_mk.Margin = Thickness(1, 0, 3, 0); cb_mk.VerticalAlignment = VerticalAlignment.Center
                                defined_marks = [str(e["mark"]) for e in (active_cat.get(cat_key) or [])]
                                sel_m = 0
                                for mi, dm in enumerate(defined_marks):
                                    cb_mk.Items.Add(dm)
                                    if dm.upper() == cur_mark:
                                        sel_m = mi
                                cb_mk.SelectedIndex = sel_m
                                marks_map[mark_key] = defined_marks[sel_m]
                                def _on_mk_pick(s, a, _mkey=mark_key, _cbm=cb_mk, _ck=cat_key, _sref=tb_size_ref):
                                    if _cbm.SelectedItem is None:
                                        return
                                    picked = str(_cbm.SelectedItem).upper()
                                    marks_map[_mkey] = picked
                                    ent = structure_type_catalog.get_type(active_cat, _ck, picked)
                                    if ent is not None and _sref[0] is not None:
                                        _sref[0].Text = structure_type_catalog.format_type_dims_mm(ent, _ck)
                                cb_mk.SelectionChanged += _on_mk_pick
                                Grid.SetColumn(cb_mk, col_i); rg.Children.Add(cb_mk)
                            else:
                                tb_m = TextBox(); tb_m.Text = cur_mark; tb_m.Height = 22; tb_m.FontSize = 10.0
                                tb_m.FontWeight = FontWeights.SemiBold; tb_m.VerticalAlignment = VerticalAlignment.Center
                                tb_m.Margin = Thickness(1, 0, 3, 0)
                                def _on_mark_chg(s, a, _mkey=mark_key, _tbm=tb_m):
                                    marks_map[_mkey] = str(_tbm.Text or "").strip().upper()
                                tb_m.TextChanged += _on_mark_chg
                                Grid.SetColumn(tb_m, col_i); rg.Children.Add(tb_m)
                            continue
                        tb = TextBlock(); tb.Text = str(v); tb.FontSize = 10.0
                        tb.VerticalAlignment = VerticalAlignment.Center
                        tb.Foreground = _hex_brush(_HEX_GREEN if v in ("CoreExterior", "W1") else _HEX_TEXT)
                        if v in ("CoreExterior", "CoreInterior", "W1", "W2", "C1"):
                            tb.FontWeight = FontWeights.SemiBold
                        tb.TextWrapping = TextWrapping.Wrap
                        if ci == 4:
                            tb_size_ref[0] = tb
                        Grid.SetColumn(tb, col_i); rg.Children.Add(tb)

                    btn_ins = Button(); btn_ins.Content = "Inspect"; btn_ins.Height = 22; btn_ins.FontSize = 9.5
                    btn_ins.Margin = Thickness(2, 0, 1, 0); btn_ins.VerticalAlignment = VerticalAlignment.Center
                    btn_ins.IsEnabled = bool(built_ids_map.get(bf_id))
                    btn_ins.ToolTip = "Select & zoom directly to this element in Revit" if btn_ins.IsEnabled else "Build structure in Revit first"
                    btn_ins.Click += lambda s, a, _bid=bf_id: _inspect_element(_bid)
                    Grid.SetColumn(btn_ins, 8); rg.Children.Add(btn_ins)

                    br.Child = rg; st_rows_panel.Children.Add(br)
        except Exception as ex_st:
            log("Structure table warning: " + str(ex_st))

    _st_refresh_ref[0] = _refresh_structure_table

    def _extract_structure_elements():
        import base64 as _b64
        from beamforge import datum_csv_bus, elements_csv_bus, pdf_datum_extractor
        csv_lv, csv_xg, csv_yg = datum_csv_bus.unpack_csv_bus(state.get("datumCsv"))
        if not csv_xg or not csv_yg:
            lbl_st_status.Text = "Run Step 3 Grids & Levels ('Read Sheets via Vision') first so locked Grids are in memory."
            return
        fp_rows = [r for r in (state.get("regRows") or []) if r.get("role") in ctx["buildable_roles"]]
        if not fp_rows:
            lbl_st_status.Text = "No floor plan sheets assigned in Step 2."
            return
        api_key = str(env.get("GEMINI_API_KEY") or "").strip()
        model = str(env.get("GEMINI_MODEL") or "").strip()
        if not api_key or not model:
            lbl_st_status.Text = "Missing GEMINI_API_KEY or GEMINI_MODEL in .env."
            return

        # Deduplicate & match floor plans to ACTUAL Revit Levels BY NAME/ROLE (NEVER blind array index!)
        # Filters out zoomed stair/section/callout detail crops that previously shifted upper floors into MUMTY!
        story_lvs = [d for d in csv_lv if d.get("createPlan", True)]
        if not story_lvs:
            story_lvs = list(csv_lv)
        story_lvs.sort(key=lambda d: float(d.get("elevationFt", 0.0)))
        revit_lvs = []
        ad_now = ctx.get("doc")
        if ad_now is not None:
            try:
                from Autodesk.Revit.DB import Element as _ElLv, FilteredElementCollector as _FECLv, Level as _RvLv
                for _lv in _FECLv(ad_now).OfClass(_RvLv):
                    _nm = str(_ElLv.Name.__get__(_lv) or "").strip()
                    if _nm:
                        revit_lvs.append({"name": _nm, "elevationFt": float(_lv.Elevation)})
                revit_lvs.sort(key=lambda d: d["elevationFt"])
            except Exception:
                revit_lvs = []
        all_target_lvs = revit_lvs if revit_lvs else story_lvs

        def _match_row_to_level_idx(r):
            import re as _re_lv
            txt = (str(r.get("suggestedFloorName") or "") + " " + str(r.get("fileName") or "")).lower()
            role = str(r.get("role") or "").lower()
            if not all_target_lvs:
                return 0

            ord_words = {
                "first": 1, "1st": 1, "second": 2, "2nd": 2, "third": 3, "3rd": 3,
                "fourth": 4, "4th": 4, "fifth": 5, "5th": 5, "sixth": 6, "6th": 6,
                "seventh": 7, "7th": 7, "eighth": 8, "8th": 8, "ninth": 9, "9th": 9,
                "tenth": 10, "10th": 10,
            }
            def _extract_num(s, is_bsmt=False):
                if is_bsmt:
                    m = _re_lv.search(r"\b(1st|2nd|3rd|4th|first|second|third|fourth|1|2|3|4)\s*(?:sub[\s\-]?)?basement\b|\bbasement\s*(1|2|3|4)\b", s)
                    if m:
                        tok = (m.group(1) or m.group(2) or "").lower()
                        return ord_words.get(tok, int(tok) if tok.isdigit() else 1)
                    return 1
                m = _re_lv.search(r"\b(1st|2nd|3rd|4th|5th|6th|7th|8th|9th|10th|first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth)\b", s)
                if m:
                    return ord_words.get(m.group(1).lower())
                m2 = _re_lv.search(r"\b(?:level|floor)\s*(\d+)\b", s)
                if m2:
                    return int(m2.group(1))
                return None

            # 1. Explicit Basement ordinal matching FIRST (3rd/2nd/1st basement NEVER collapse together!)
            if "basement" in txt or "sub-level" in txt or "sub level" in txt or role == "basement_plan":
                bn = _extract_num(txt, is_bsmt=True)
                for i, l in enumerate(all_target_lvs):
                    ln = l["name"].lower()
                    if "basement" in ln and _extract_num(ln, is_bsmt=True) == bn:
                        return i
                for i, l in enumerate(all_target_lvs):
                    if "basement" in l["name"].lower():
                        return i
                return 0

            # 2. Explicit Mumty / Terrace / Roof Plan matching
            if "mumty" in txt:
                for i, l in enumerate(all_target_lvs):
                    if "mumty" in l["name"].lower():
                        return i
            if "terrace" in txt or "roof" in txt or role == "roof_plan":
                for i, l in enumerate(all_target_lvs):
                    if "terrace" in l["name"].lower() or "roof" in l["name"].lower():
                        return i
                return len(all_target_lvs) - 1

            # 3. Explicit numbered upper floor matching (1st..10th NEVER collapse onto 2nd FLOOR!)
            fn_num = _extract_num(txt, is_bsmt=False)
            if fn_num is not None and "ground" not in txt and "f.f.l" not in txt:
                for i, l in enumerate(all_target_lvs):
                    ln = l["name"].lower()
                    if "basement" in ln or "ground" in ln or "f.f.l" in ln:
                        continue
                    if _extract_num(ln, is_bsmt=False) == fn_num:
                        return i

            # 4. Ground / F.F.L / Plinth matching
            if "ground" in txt or "f.f.l" in txt or "ffl" in txt or "plinth" in txt or role == "ground_plan":
                for i, l in enumerate(all_target_lvs):
                    if "f.f.l" in l["name"].lower() or "ffl" in l["name"].lower():
                        return i
                for i, l in enumerate(all_target_lvs):
                    if "ground" in l["name"].lower():
                        return i

            # 5. Generic role fallback only if no explicit floor ordinal was printed
            if role == "second_floor_plan":
                for i, l in enumerate(all_target_lvs):
                    if "2nd" in l["name"].lower() or "second" in l["name"].lower():
                        return i
            if role == "first_floor_plan":
                for i, l in enumerate(all_target_lvs):
                    if "1st" in l["name"].lower() or "first" in l["name"].lower():
                        return i
            return 0

        # Filter out zoomed detail/staircase/callout crops and keep 1 best (largest) PNG per target Level
        best_by_lv = {}
        for r in fp_rows:
            nm_low = (str(r.get("suggestedFloorName") or "") + " " + str(r.get("fileName") or "")).lower()
            if any(tok in nm_low for tok in ("staircase", "step detail", "callout", "pipe detail", "section-")):
                continue
            img_c = str(r.get("fullImagePath") or r.get("imagePath") or r.get("renderedPath") or r.get("thumbnailPath") or "")
            fsize = os.path.getsize(img_c) if (img_c and os.path.isfile(img_c)) else 0
            li = _match_row_to_level_idx(r)
            if li not in best_by_lv or fsize > best_by_lv[li][0]:
                best_by_lv[li] = (fsize, r)
        matched_pairs = [(li, best_by_lv[li][1]) for li in sorted(best_by_lv.keys())]
        if not matched_pairs:
            matched_pairs = [(min(i, max(len(all_target_lvs) - 1, 0)), r) for i, r in enumerate(fp_rows)]
        fp_rows = [r for _, r in matched_pairs]
        fp_lv_indices = [li for li, _ in matched_pairs]
        story_lvs = all_target_lvs

        lbl_st_status.Text = "Extracting concrete W1/W2 walls & openings across ALL {0} floor plan(s) ({1})...".format(
            len(fp_rows), model)
        _set_st_busy(True, 5, "Starting extraction...")
        log("STRUCTURE: Multi-floor Vision extraction started across {0} floor plan(s)...".format(len(fp_rows)))

        def _bg():
            try:
                all_walls = []
                all_cols = []
                all_beams = []
                all_slabs = []
                all_footings = []
                all_ops = []
                skipped_bad_grids = []
                skipped_wall_ids = set()
                x_names = ", ".join(g["name"] for g in csv_xg)
                y_names = ", ".join(g["name"] for g in reversed(csv_yg))
                valid_x = set(str(g.get("name") or "").strip().upper() for g in csv_xg)
                valid_y = set(str(g.get("name") or "").strip().upper() for g in csv_yg)

                def _grid_pt_ok(lbl):
                    import re as _re_g
                    s = str(lbl or "").strip().upper()
                    if not s:
                        return False
                    m_sep = _re_g.match(r"^([A-Z0-9]+)\s*[\-_/]\s*([A-Z0-9]+)$", s)
                    if m_sep:
                        p1, p2 = m_sep.group(1), m_sep.group(2)
                        if (p1 in valid_x and p2 in valid_y) or (p2 in valid_x and p1 in valid_y):
                            return True
                    sc = _re_g.sub(r"[\s\-_/]+", "", s)
                    for xn in sorted(valid_x, key=lambda k: -len(k)):
                        if sc.startswith(xn) and sc[len(xn):] in valid_y:
                            return True
                    for yn in sorted(valid_y, key=lambda k: -len(k)):
                        if sc.startswith(yn) and sc[len(yn):] in valid_x:
                            return True
                    return False
                schema = {
                    "type": "OBJECT",
                    "properties": {
                        "walls": {
                            "type": "ARRAY",
                            "items": {
                                "type": "OBJECT",
                                "properties": {
                                    "bf_id": {"type": "STRING"},
                                    "code": {"type": "STRING"},
                                    "start_grid": {"type": "STRING"},
                                    "end_grid": {"type": "STRING"},
                                    "start_frac_x": {"type": "NUMBER"},
                                    "start_frac_y": {"type": "NUMBER"},
                                    "end_frac_x": {"type": "NUMBER"},
                                    "end_frac_y": {"type": "NUMBER"},
                                    "thickness_in": {"type": "NUMBER"},
                                },
                                "required": ["bf_id", "code", "start_grid", "end_grid", "thickness_in"],
                            },
                        },
                        "columns": {
                            "type": "ARRAY",
                            "items": {
                                "type": "OBJECT",
                                "properties": {
                                    "bf_id": {"type": "STRING"},
                                    "code": {"type": "STRING"},
                                    "grid": {"type": "STRING"},
                                    "width_in": {"type": "NUMBER"},
                                    "depth_in": {"type": "NUMBER"},
                                },
                                "required": ["bf_id", "code", "grid", "width_in", "depth_in"],
                            },
                        },
                        "beams": {
                            "type": "ARRAY",
                            "items": {
                                "type": "OBJECT",
                                "properties": {
                                    "bf_id": {"type": "STRING"},
                                    "code": {"type": "STRING"},
                                    "start_grid": {"type": "STRING"},
                                    "end_grid": {"type": "STRING"},
                                    "width_in": {"type": "NUMBER"},
                                    "depth_in": {"type": "NUMBER"},
                                },
                                "required": ["bf_id", "code", "start_grid", "end_grid", "width_in", "depth_in"],
                            },
                        },
                        "slab": {
                            "type": "OBJECT",
                            "properties": {
                                "min_grid": {"type": "STRING"},
                                "max_grid": {"type": "STRING"},
                                "boundary_grids": {"type": "ARRAY", "items": {"type": "STRING"}},
                                "openings": {
                                    "type": "ARRAY",
                                    "items": {
                                        "type": "OBJECT",
                                        "properties": {
                                            "label": {"type": "STRING"},
                                            "min_grid": {"type": "STRING"},
                                            "max_grid": {"type": "STRING"},
                                        },
                                        "required": ["min_grid", "max_grid"],
                                    },
                                },
                                "thickness_in": {"type": "NUMBER"},
                            },
                            "required": ["min_grid", "max_grid", "thickness_in"],
                        },
                        "openings": {
                            "type": "ARRAY",
                            "items": {
                                "type": "OBJECT",
                                "properties": {
                                    "bf_id": {"type": "STRING"},
                                    "code": {"type": "STRING"},
                                    "host_wall_bf_id": {"type": "STRING"},
                                    "offset_ft": {"type": "NUMBER"},
                                    "width_in": {"type": "NUMBER"},
                                    "height_in": {"type": "NUMBER"},
                                    "sill_in": {"type": "NUMBER"},
                                },
                                "required": ["bf_id", "code", "host_wall_bf_id", "offset_ft", "width_in", "height_in", "sill_in"],
                            },
                        },
                    },
                    "required": ["walls", "columns", "beams", "slab", "openings"],
                }

                for fi, fp_row in enumerate(fp_rows):
                    pct_now = 10 + int((float(fi) / max(len(fp_rows), 1)) * 80.0)
                    _set_st_busy(True, pct_now, "Reading floor {0}/{1}...".format(fi + 1, len(fp_rows)))
                    img_p = str(fp_row.get("fullImagePath") or fp_row.get("imagePath") or fp_row.get("renderedPath") or fp_row.get("thumbnailPath") or "")
                    if not img_p or not os.path.isfile(img_p):
                        continue
                    lv_idx = fp_lv_indices[fi] if fi < len(fp_lv_indices) else min(fi, max(len(story_lvs) - 1, 0))
                    base_nm = story_lvs[lv_idx]["name"] if story_lvs else "GROUND LVL"
                    base_elev_ft = float(story_lvs[lv_idx].get("elevationFt", 0.0)) if story_lvs else 0.0
                    top_nm = story_lvs[lv_idx + 1]["name"] if (lv_idx + 1) < len(story_lvs) else base_nm
                    prefix = "L{0}".format(lv_idx + 1)

                    with open(img_p, "rb") as f:
                        b64 = _b64.b64encode(f.read()).decode("ascii")
                    type_hint_block = structure_type_catalog.build_prompt_type_hint(
                        state.get("stTypeCatalog") or structure_type_catalog.default_catalog()
                    )
                    prompt_body = (
                        type_hint_block + "\n\n"
                        "Analyze this floor plan ({0}) using AIA/NCS architectural & structural drawing symbols (Structure Phase 1 ONLY — NO doors or windows) and extract:\n"
                        "1. ALL structural concrete exterior walls (code='W1', 8-12 in, S-WALL / CoreExterior) tracing the EXACT outer perimeter (including 45-deg diagonal/chamfered walls, L/T/U steps, and angled corners).\n"
                        "2. ALL interior partition walls (code='W2', 5-8 in, A-WALL / CoreInterior) dividing EVERY room, bedroom, bathroom, kitchen, lobby, corridor, balcony edge, and staircase core — DO NOT skip interior partitions! "
                        "For mid-bay W2 partitions NOT lying exactly on a grid line, ALWAYS provide start_frac_x, start_frac_y, end_frac_x, end_frac_y in 0.0..1.0 across the grid envelope (0.0=leftmost X/bottommost Y grid, 1.0=rightmost X/topmost Y grid) so each partition lands EXACTLY where drawn.\n"
                        "3. ALL structural columns/piers (code='C1', S-COLS): emit a column ONLY where a solid or double-lined SQUARE/RECTANGULAR column box is physically drawn at a grid intersection — NEVER invent columns at empty T-junctions or missing corners (e.g. open balcony edges with no square box).\n"
                        "4. Structural framing beams (code='B1', S-BEAM, connecting supporting columns along grid lines and angled exterior edges with no abrupt stub ends, width matching column width, depth 12-18 in).\n"
                        "5. EXACT floor slab polygon (NEVER blindly assume a rectangle!): trace the ENTIRE occupied floor outline — INCLUDING 45-deg diagonal chamfered corners, L/T/U setbacks, AND balconies/porches — as ordered CCW grid intersections in slab.boundary_grids, PLUS slab.openings for EVERY staircase shaft, lift core, or lightwell void cutout (thickness_in=5-8 in). NEVER extend the slab into PROPERTY LINE setbacks outside the building walls. Also fill min_grid/max_grid as fallback.\n"
                        "6. Do NOT invent missing concrete grade, steel grade, rebar, stirrups, cover, or anchorage (emit RFI note in evidence instead).\n"
                        "STRICT GRID RULE: Verify axis orientation directly from the bubbles printed on this sheet! "
                        "Combine one X label from [{1}] and one Y label from [{2}] (e.g., if X='E' and Y='4', label is 'E4'). "
                        "NEVER swap X and Y axes and NEVER invent new grid labels. "
                        "Prefix every bf_id with '{3}-'. Return strict JSON matching the schema."
                    ).format(str(fp_row.get("suggestedFloorName") or fp_row.get("fileName") or prefix), x_names, y_names, prefix)
                    try:
                        parsed, used_prov, fb_errs = structural_bridge.call_vision_json_with_fallback(
                            prompt_body, b64, "image/png", schema, env,
                            task="structure", timeout_sec=60,
                            log_fn=lambda m: _ui_invoke(lambda mm=m: log(mm)),
                        )
                    except Exception as _floor_ex:
                        if all_walls or all_cols or all_beams or all_slabs:
                            _ui_invoke(lambda lv=base_nm, er=str(_floor_ex)[:140]: log(
                                "VISION RATE-LIMIT FALLBACK [{0}]: {1} — preserving extracted floors & carrying typical framing for review.".format(lv, er)
                            ))
                            continue
                        raise
                    _ui_invoke(lambda lv=base_nm, pr=used_prov: log("VISION [{0}] via {1}".format(lv, pr)))
                    is_roof_row = (
                        str(fp_row.get("role") or "").lower() == "roof_plan"
                        or (lv_idx == len(story_lvs) - 1 and ("roof" in base_nm.lower() or "terrace" in base_nm.lower() or len(story_lvs) >= 2))
                    )
                    for w in (parsed.get("walls") or []):
                        cd = str(w.get("code") or "W1").upper()
                        # Roof level holds perimeter parapet (W1) only — never interior W2 room partitions above the roof!
                        if is_roof_row and cd != "W1":
                            continue
                        wid = str(w.get("bf_id") or "")
                        if not wid.startswith(prefix + "-"):
                            wid = prefix + "-" + wid
                        sg = str(w.get("start_grid") or "").strip()
                        eg = str(w.get("end_grid") or "").strip()
                        if sg.upper() == eg.upper() and w.get("start_frac_x") is None:
                            continue
                        w_rec = {
                            "bf_id": wid, "code": cd,
                            "start_grid": sg, "end_grid": eg,
                            "thickness_in": float(w.get("thickness_in") or (10.0 if cd == "W1" else 6.0)),
                            "base_level": base_nm, "top_level": top_nm,
                            "location_line": "CoreExterior" if cd == "W1" else "CoreInterior",
                        }
                        # For mid-bay W2 partitions, map normalized 0..1 fractions onto locked grid coordinates!
                        if cd == "W2" and all(w.get(k) is not None for k in ("start_frac_x", "start_frac_y", "end_frac_x", "end_frac_y")) and csv_xg and csv_yg:
                            xs_env = [float(g.get("posFt", 0.0)) for g in csv_xg]
                            ys_env = [float(g.get("posFt", 0.0)) for g in csv_yg]
                            gx0, gx1 = min(xs_env), max(xs_env)
                            gy0, gy1 = min(ys_env), max(ys_env)
                            sfx = max(0.0, min(1.0, float(w["start_frac_x"])))
                            sfy = max(0.0, min(1.0, float(w["start_frac_y"])))
                            efx = max(0.0, min(1.0, float(w["end_frac_x"])))
                            efy = max(0.0, min(1.0, float(w["end_frac_y"])))
                            sx_ft, sy_ft = gx0 + sfx * (gx1 - gx0), gy0 + sfy * (gy1 - gy0)
                            ex_ft, ey_ft = gx0 + efx * (gx1 - gx0), gy0 + efy * (gy1 - gy0)
                            if abs(ex_ft - sx_ft) + abs(ey_ft - sy_ft) >= 0.5:
                                w_rec["start_xy_ft"] = [round(sx_ft, 3), round(sy_ft, 3)]
                                w_rec["end_xy_ft"] = [round(ex_ft, 3), round(ey_ft, 3)]
                        if not w_rec.get("start_xy_ft") and (not _grid_pt_ok(sg) or not _grid_pt_ok(eg)):
                            skipped_bad_grids.append("{0} ({1}->{2})".format(wid, sg, eg))
                            skipped_wall_ids.add(wid)
                            continue
                        all_walls.append(w_rec)
                    for c in (parsed.get("columns") or []):
                        # Never spawn full-height upper columns sticking out above the topmost roof slab!
                        if is_roof_row and lv_idx == len(story_lvs) - 1:
                            continue
                        cid = str(c.get("bf_id") or "")
                        if not cid.startswith(prefix + "-"):
                            cid = prefix + "-" + cid
                        gl = str(c.get("grid") or "").strip()
                        if not _grid_pt_ok(gl):
                            skipped_bad_grids.append("{0} ({1})".format(cid, gl))
                            continue
                        cw = float(c.get("width_in") or 10.0)
                        cd_in = float(c.get("depth_in") or cw)
                        all_cols.append({
                            "bf_id": cid, "code": "C1", "grid": gl,
                            "width_in": cw, "depth_in": cd_in,
                            "base_level": base_nm, "top_level": top_nm,
                        })
                        # Hard structural guideline: 1:1 F1 footing strictly on TRUE LOWEST building level (lv_idx == 0)!
                        # NEVER use base_elev_ft <= 0.1 because GROUND FLOOR (0.0) sits ABOVE basements (-2.8/-5.6/-8.4 m)!
                        if lv_idx == 0:
                            import re as _re_fid
                            fid_val = _re_fid.sub(r"-C\d*-", "-F1-", cid)
                            if fid_val == cid:
                                fid_val = "{0}-F1-{1}".format(prefix, gl)
                            all_footings.append({
                                "bf_id": fid_val, "code": "F1", "grid": gl,
                                "width_in": 60.0, "depth_in": 60.0, "thickness_in": 18.0,
                                "level": base_nm,
                            })
                    for b in (parsed.get("beams") or []):
                        bid = str(b.get("bf_id") or "")
                        if not bid.startswith(prefix + "-"):
                            bid = prefix + "-" + bid
                        sg = str(b.get("start_grid") or "").strip()
                        eg = str(b.get("end_grid") or "").strip()
                        if not _grid_pt_ok(sg) or not _grid_pt_ok(eg):
                            skipped_bad_grids.append("{0} ({1}->{2})".format(bid, sg, eg))
                            continue
                        all_beams.append({
                            "bf_id": bid, "code": "B1",
                            "start_grid": sg, "end_grid": eg,
                            "width_in": float(b.get("width_in") or 10.0),
                            "depth_in": float(b.get("depth_in") or 12.0),
                            "level": top_nm,
                        })
                    sl = parsed.get("slab") or {}
                    s_min = str(sl.get("min_grid") or "").strip()
                    s_max = str(sl.get("max_grid") or "").strip()
                    s_poly = [str(g).strip() for g in (sl.get("boundary_grids") or []) if _grid_pt_ok(g)]
                    s_ops = []
                    for sop in (sl.get("openings") or []):
                        omin = str(sop.get("min_grid") or "").strip()
                        omax = str(sop.get("max_grid") or "").strip()
                        if _grid_pt_ok(omin) and _grid_pt_ok(omax):
                            s_ops.append({"label": str(sop.get("label") or "Void"), "min_grid": omin, "max_grid": omax})
                    if len(s_poly) >= 3 or (_grid_pt_ok(s_min) and _grid_pt_ok(s_max)):
                        sl_rec = {
                            "bf_id": "{0}-S1-01".format(prefix), "code": "S1",
                            "min_grid": s_min, "max_grid": s_max,
                            "thickness_in": float(sl.get("thickness_in") or 6.0),
                            "level": base_nm,
                        }
                        if len(s_poly) >= 3:
                            sl_rec["boundary_grids"] = s_poly
                        if s_ops:
                            sl_rec["openings"] = s_ops
                        all_slabs.append(sl_rec)
                    for op in (parsed.get("openings") or []):
                        oid = str(op.get("bf_id") or "")
                        if not oid.startswith(prefix + "-"):
                            oid = prefix + "-" + oid
                        hid = str(op.get("host_wall_bf_id") or "")
                        if hid and not hid.startswith(prefix + "-"):
                            hid = prefix + "-" + hid
                        if hid in skipped_wall_ids:
                            continue
                        all_ops.append({
                            "bf_id": oid,
                            "code": str(op.get("code") or "WIN1").upper(),
                            "host_wall_bf_id": hid,
                            "offset_ft": float(op.get("offset_ft") or 4.0),
                            "width_in": float(op.get("width_in") or 36.0),
                            "height_in": float(op.get("height_in") or 48.0),
                            "sill_in": float(op.get("sill_in") or 0.0),
                        })

                # Pure Structure Phase 1: keep openings empty (Doors & Windows handled in Architecture Phase later!)
                all_ops = []
                # Structural Continuity Bridge: carry typical structural frame vertically across blank intermediate
                # stories (e.g. 3rd..8th FLOOR between 2nd FLOOR and 9th ROOF PLAN) so NO floor ever floats!
                all_walls, all_cols, all_beams, all_slabs, all_footings, carried_lvls = structural_bridge.propagate_typical_floors(
                    all_walls, all_cols, all_beams, all_slabs, all_footings, story_lvs,
                    log_fn=lambda m: _ui_invoke(lambda mm=m: log(mm)),
                )
                # Inherit exact user-defined mm type parameters from Section 1 (Define types) onto extracted elements!
                _active_cat = state.get("stTypeCatalog") or structure_type_catalog.default_catalog()
                all_cols, all_beams, all_slabs, all_footings = structure_type_catalog.apply_catalog_to_collections(
                    all_cols, all_beams, all_slabs, all_footings, _active_cat
                )
                # Clear stale marks/choices/selections from any previous extraction so marks match fresh elements 1:1
                state["stRowMarks"] = {}
                state["stRowChoices"] = {}
                state["stSelectedKeys"] = set()
                state["stBuiltIds"] = {}
                state["elementsCsv"] = elements_csv_bus.pack_elements_csv(
                    all_walls, all_cols, all_ops, beams=all_beams, slabs=all_slabs, footings=all_footings)
                def _done():
                    _refresh_structure_table()
                    msg = (
                        "Extracted {0} F1 footing(s), {1} C1 column(s), {2} W1/W2 wall(s), "
                        "{3} B1 beam(s), {4} S1 slab(s) across {5} floor plan(s)! (Structure Phase 1 — no doors/windows)"
                    ).format(len(all_footings), len(all_cols), len(all_walls), len(all_beams), len(all_slabs), len(fp_rows))
                    if carried_lvls:
                        msg += " | Carried forward {0} typical blank level(s) (zero floating floors!).".format(len(carried_lvls))
                    if skipped_bad_grids:
                        msg += " (Skipped {0} out-of-grid item(s): {1})".format(
                            len(skipped_bad_grids), ", ".join(skipped_bad_grids[:5]))
                    lbl_st_status.Text = msg; log("STRUCTURE OK: " + msg)
                    _set_st_busy(False, 100, "Extraction complete")
                _ui_invoke(_done)
            except Exception as ex_e:
                em = plain_error(ex_e)
                _ui_invoke(lambda: (setattr(lbl_st_status, "Text", "Extract failed: " + em), log("STRUCTURE ERR: " + em)))
                _set_st_busy(False, 0, "Failed")

        import threading as _ths
        ts = _ths.Thread(target=_bg); ts.daemon = True; ts.start()

    def _build_structure_in_revit():
        from beamforge import datum_csv_bus, elements_csv_bus, grid_anchored_builder
        walls, cols, ops, beams, slabs, footings = elements_csv_bus.unpack_elements_csv_full(state.get("elementsCsv"))
        _, csv_xg, csv_yg = datum_csv_bus.unpack_csv_bus(state.get("datumCsv"))
        if not walls and not cols and not beams and not slabs:
            lbl_st_status.Text = "No structural elements in CSV bus yet. Click 'Extract Elements (Vision)' first."
            return
        do_tag = bool(chk_st_tags.IsChecked)
        u_lbl = str(state.get("revitUnitsLabel") or "ft")
        lib_dir = grid_anchored_builder.resolve_unit_library_dir(
            env_lib_dir=str(env.get("REVIT_LIBRARY_DIR") or "").strip(),
            unit_label=u_lbl,
            libraries_root=str(env.get("REVIT_LIBRARIES_ROOT") or "").strip(),
        )
        # Re-inherit active Section 1 user-defined mm type parameters right before build!
        _active_cat = state.get("stTypeCatalog") or structure_type_catalog.default_catalog()
        cols, beams, slabs, footings = structure_type_catalog.apply_catalog_to_collections(
            cols, beams, slabs, footings, _active_cat, marks_map=state.get("stRowMarks") or {}
        )
        choices_map = state.get("stRowChoices") or {}
        ftgs_to_build = [dict(f, family_choice=str(choices_map.get(f["bf_id"]) or f.get("family_choice") or "Auto (Foundations)")) for f in footings]
        cols_to_build = [dict(c, family_choice=str(choices_map.get(c["bf_id"]) or c.get("family_choice") or "Auto (Columns)")) for c in cols]
        walls_to_build = [dict(w, type_name=str(choices_map.get(w["bf_id"]) or w.get("type_name") or "Auto (Concrete)")) for w in walls]
        beams_to_build = [dict(b, family_choice=str(choices_map.get(b["bf_id"]) or b.get("family_choice") or "Auto (Beams)")) for b in beams]
        slabs_to_build = [dict(sl, family_choice=str(choices_map.get(sl["bf_id"]) or sl.get("family_choice") or "Auto (Concrete Slab)")) for sl in slabs]
        ops_to_build = [
            dict(o, family_choice=str(choices_map.get(o["bf_id"]) or ("Auto (Doors)" if str(o.get("code") or "").upper().startswith("D") else "Auto (Windows)")))
            for o in ops
        ]
        _set_st_busy(True, 15, "Building in Revit...")

        def _job(uiapp):
            try:
                ad = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else ctx.get("doc")
                if ad is None:
                    _ui_invoke(lambda: setattr(lbl_st_status, "Text", "Open a Revit 2024 project first."))
                    _set_st_busy(False, 0, "No active document")
                    return
                # MANDATORY PRE-BUILD ENGINEERING BRIDGE GATE (runs BEFORE Transaction.Start!)
                target_lvs = []
                try:
                    from Autodesk.Revit.DB import Element as _ElLvB, FilteredElementCollector as _FECLvB, Level as _RvLvB
                    for _lvb in _FECLvB(ad).OfClass(_RvLvB):
                        _nmb = str(_ElLvB.Name.__get__(_lvb) or "").strip()
                        if _nmb:
                            target_lvs.append({"name": _nmb, "elevationFt": float(_lvb.Elevation)})
                    target_lvs.sort(key=lambda d: d["elevationFt"])
                except Exception:
                    target_lvs = []
                gate = structural_bridge.validate_and_bridge_before_build(
                    walls_to_build, cols_to_build, beams_to_build, slabs_to_build, ftgs_to_build,
                    target_lvs, csv_xg, csv_yg, auto_fill_typical=True,
                    log_fn=lambda m: _ui_invoke(lambda mm=m: log(mm)),
                )
                for gw in (gate.get("warnings") or []):
                    _ui_invoke(lambda wmsg=gw: log("BRIDGE WARN: " + wmsg))
                if not gate.get("ok"):
                    reason = "; ".join(gate.get("blocked") or ["Pre-build engineering gate failed."])
                    _ui_invoke(lambda rr=reason: (setattr(lbl_st_status, "Text", "BUILD BLOCKED (Engineering Gate): " + rr), log("BUILD BLOCKED: " + rr)))
                    _set_st_busy(False, 0, "Blocked by engineering gate")
                    return
                g_walls = gate["walls"]
                g_cols = gate["cols"]
                g_beams = gate["beams"]
                g_slabs = gate["slabs"]
                g_ftgs = gate["footings"]
                _ui_invoke(lambda mf=gate["manifestFiles"], ms=gate["manifestSha"]: log(
                    "BRIDGE GATE PASS: guides={0} (sha={1}) | continuous load path verified!".format(mf, ms)
                ))

                from Autodesk.Revit.DB import Transaction as _Tx
                tx = _Tx(ad, "Beamforge: Build Full Structure (F1/C1/W1/W2/B1/S1)")
                tx.Start()
                all_errs = []
                try:
                    # Permanent rule: build C1 columns FIRST (extended -15% underground) so F1 rectangular footings
                    # snap flush top-center at each ground column's exact bottom center Z!
                    _set_st_busy(True, 30, "Placing C1 columns (-15% ext) & F1 footings...")
                    # Derive exact slab thickness & beam depth from active user-defined Structure Type Catalog!
                    _act_slab_thk_ft = max(
                        [float(s.get("thickness_in") or 6.0) / 12.0 for s in (g_slabs or [])] or [0.5]
                    )
                    _act_beam_depth_ft = max(
                        [float(b.get("depth_in") or 12.0) / 12.0 for b in (g_beams or [])] or [1.0]
                    )
                    _act_col_half_w_ft = max(
                        [float(c.get("width_in") or 12.0) / 24.0 for c in (g_cols or [])] or [0.5]
                    )
                    c_res = grid_anchored_builder.build_columns_on_grids(
                        ad, g_cols, csv_xg, csv_yg, library_dir=lib_dir,
                        extend_below_pct=0.15, slab_thk_ft=_act_slab_thk_ft, beam_depth_ft=_act_beam_depth_ft)
                    f_res = grid_anchored_builder.build_footings_on_grids(
                        ad, g_ftgs, csv_xg, csv_yg, library_dir=lib_dir,
                        col_bottom_z_map=c_res.get("col_bottom_z_map"), extend_below_pct=0.15)
                    _set_st_busy(True, 55, "Placing W1/W2 infill walls (column-face to column-face, under beam soffit)...")
                    # Pure Structure Phase 1: pass opening_specs=None; slice strictly around columns & stop under beams!
                    w_res = grid_anchored_builder.build_walls_on_grids(
                        ad, g_walls, csv_xg, csv_yg, beam_depth_ft=_act_beam_depth_ft,
                        opening_specs=None, library_dir=lib_dir, slab_thk_ft=_act_slab_thk_ft,
                        base_offset_ft=0.0, top_offset_ft=0.0,
                        level_cols=g_cols, level_beams=g_beams, stop_at_beam_soffit=True)
                    _set_st_busy(True, 75, "Placing B1 beams (under slab) & S1 slabs...")
                    b_res = grid_anchored_builder.build_beams_on_grids(
                        ad, g_beams, csv_xg, csv_yg, library_dir=lib_dir,
                        col_half_w_ft=_act_col_half_w_ft, slab_thk_ft=_act_slab_thk_ft)
                    s_res = grid_anchored_builder.build_slabs_on_levels(ad, g_slabs, csv_xg, csv_yg, level_walls=g_walls, level_cols=g_cols)
                    for rr in (f_res, c_res, w_res, b_res, s_res):
                        all_errs.extend(rr.get("errors") or [])
                    tagged = 0
                    if do_tag and uiapp is not None and uiapp.ActiveUIDocument is not None:
                        _set_st_busy(True, 90, "Loading library tags & auto-tagging elements...")
                        av = uiapp.ActiveUIDocument.ActiveView
                        el_objs = []
                        from Autodesk.Revit.DB import ElementId as _Eid
                        for item in ((f_res.get("created") or []) + (c_res.get("created") or []) + (w_res.get("created") or []) + (b_res.get("created") or []) + (s_res.get("created") or [])):
                            try:
                                el_objs.append(ad.GetElement(_Eid(int(item["element_id"]))))
                            except Exception:
                                pass
                        t_res = grid_anchored_builder.auto_tag_elements_in_view(ad, av, el_objs, library_dir=lib_dir)
                        tagged = t_res.get("tagged", 0)
                        if t_res.get("loaded_tags"):
                            _ui_invoke(lambda lt=t_res["loaded_tags"]: log("AUTO-TAG LIB: loaded {0}".format(", ".join(lt))))
                        if t_res.get("errors"):
                            all_errs.extend(t_res["errors"][:5])
                    tx.Commit()
                except Exception:
                    if tx.HasStarted() and not tx.HasEnded():
                        tx.RollBack()
                    raise
                # Record built ElementIds per bf_id so the 'Inspect' button selects & zooms straight to any element!
                built_ids = state.setdefault("stBuiltIds", {})
                for rr in (f_res, c_res, w_res, b_res, s_res):
                    for item in (rr.get("created") or []):
                        if item.get("bf_id") and item.get("element_id"):
                            built_ids[str(item["bf_id"])] = int(item["element_id"])
                for item in (w_res.get("openings_created") or []):
                    if item.get("bf_id") and item.get("element_id"):
                        built_ids[str(item["bf_id"])] = int(item["element_id"])
                msg = (
                    "Built {0} F1 footing(s), {1} C1 column(s), {2} wall(s), {3} cutout(s), "
                    "{4} B1 beam(s), {5} S1 slab(s), tagged {6}."
                ).format(
                    len(f_res.get("created") or []), len(c_res.get("created") or []),
                    len(w_res.get("created") or []), len(w_res.get("openings_created") or []),
                    len(b_res.get("created") or []), len(s_res.get("created") or []), tagged,
                )
                _ui_invoke(lambda: (
                    _refresh_structure_table(),
                    setattr(lbl_st_status, "Text", msg),
                    log("BUILD STRUCTURE OK: " + msg),
                    log("Warnings: " + "; ".join(all_errs[:8])) if all_errs else None,
                ))
                _set_st_busy(False, 100, "Build complete")
            except Exception as ex_b:
                em = plain_error(ex_b)
                _ui_invoke(lambda: (setattr(lbl_st_status, "Text", em), log("BUILD STRUCTURE ERR: " + em)))
                _set_st_busy(False, 0, "Build failed")

        runner = ctx.get("run_in_revit")
        if runner is not None and not headless:
            lbl_st_status.Text = "Building {0} concrete wall(s) & {1} opening(s) in Revit...".format(len(walls), len(ops))
            runner(_job)
        else:
            _job(None)

    btn_st_extract.Click += lambda s, a: _extract_structure_elements()
    btn_st_build.Click += lambda s, a: _build_structure_in_revit()
    btn_st_back.Click += lambda s, a: (_analyze_grids_levels(), switch_page("w_grids"))
    _refresh_structure_table()

    btn_g_next.Click += lambda s, a: (_refresh_structure_table(), switch_page("w_structure"))
    btn_g_back.Click += lambda s, a: switch_page("w_assign")
    btn_domain.Click += lambda s, a: _domain_check()
    btn_load_draft.Click += lambda s, a: _load_draft()
    btn_i_next.Click += lambda s, a: (update_gates(), switch_page("w_assign"))
    # Removed complex zoom/heatmap/save-scale button wiring — Step 4 Overlay is now 1-click Place PDFs in Views
    wiz_canvas.MouseLeftButtonDown += _two_pt_click
    def _refresh_overlay_map(status_override=None):
        try:
            ov_map_panel.Children.Clear()
            pv_lbl = str(cmb_o_pivot.SelectedItem or "7F")
            rows = [r for r in (state.get("regRows") or []) if r.get("role") in ctx["buildable_roles"]]
            if not rows:
                tb = TextBlock(); tb.Text = "No floor plan sheets assigned yet. Go back to Step 2 Assign."
                tb.Foreground = _hex_brush(_HEX_MUTED); tb.Margin = Thickness(8); ov_map_panel.Children.Add(tb)
                return
            for i, r in enumerate(rows):
                br = Border()
                br.Background = Brushes.White if i % 2 == 0 else _hex_brush("#F8F8F8")
                br.BorderBrush = _hex_brush("#E0E0E0"); br.BorderThickness = Thickness(0, 0, 0, 1)
                br.Padding = Thickness(6, 4, 6, 4)
                rg = Grid()
                for _ow in (32, 76, 220, 170, 68, 120):
                    _ocd = ColumnDefinition()
                    _ocd.Width = GridLength(_ow, GridUnitType.Pixel) if _ow != 120 else GridLength(1, GridUnitType.Star)
                    rg.ColumnDefinitions.Add(_ocd)
                sno = TextBlock(); sno.Text = str(i + 1); sno.FontSize = 11.0; sno.Foreground = _hex_brush(_HEX_MUTED)
                sno.HorizontalAlignment = HorizontalAlignment.Center; sno.VerticalAlignment = VerticalAlignment.Center
                Grid.SetColumn(sno, 0); rg.Children.Add(sno)

                # Clickable PDF thumbnail preview
                bp = Button(); bp.Width = 66; bp.Height = 46; bp.Padding = Thickness(1); bp.Margin = Thickness(0, 0, 6, 0)
                bp.Background = Brushes.White; bp.BorderBrush = _hex_brush("#C8C8C8"); bp.BorderThickness = Thickness(1)
                _ext = os.path.splitext(str(r.get("fileName") or r.get("sourcePath") or ""))[1].strip().lower()
                _ov_badge = "DWG" if _ext == ".dwg" else ("DXF" if _ext == ".dxf" else "PDF")
                bp.ToolTip = "Click to preview this floor plan " + _ov_badge + "."
                tp = r.get("thumbnailPath") or r.get("imagePath") or r.get("renderedPath") or ""
                if tp and os.path.isfile(str(tp)):
                    try:
                        from System.Windows.Controls import Image as _WpImg
                        bi = BitmapImage()
                        bi.BeginInit(); bi.UriSource = Uri(str(tp), UriKind.Absolute)
                        bi.DecodePixelWidth = 128; bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit(); bi.Freeze()
                        im = _WpImg(); im.Source = bi; im.MaxWidth = 62; im.MaxHeight = 42
                        bp.Content = im
                    except Exception:
                        bp.Content = _lbl(_ov_badge, size=10.0)
                else:
                    bp.Content = _lbl(_ov_badge, size=10.0)
                def _mk_ov_prev(row_ref):
                    return lambda s, a: ctx["preview_pdf"](row_ref) if ctx.get("preview_pdf") else None
                bp.Click += _mk_ov_prev(r)
                Grid.SetColumn(bp, 1); rg.Children.Add(bp)

                vn = TextBlock(); vn.Text = str(r.get("suggestedFloorName") or r.get("floorName") or "Floor {0}".format(i + 1))
                vn.FontSize = 11.0; vn.FontWeight = FontWeights.SemiBold; vn.VerticalAlignment = VerticalAlignment.Center
                vn.TextWrapping = TextWrapping.Wrap; Grid.SetColumn(vn, 2); rg.Children.Add(vn)

                fn = TextBlock(); fn.Text = str(r.get("fileName") or ""); fn.FontSize = 10.6; fn.VerticalAlignment = VerticalAlignment.Center
                fn.Foreground = _hex_brush(_HEX_MUTED); Grid.SetColumn(fn, 3); rg.Children.Add(fn)

                pv = TextBlock(); pv.Text = pv_lbl; pv.FontSize = 10.8; pv.FontWeight = FontWeights.SemiBold
                pv.Foreground = _hex_brush(_HEX_GREEN); pv.VerticalAlignment = VerticalAlignment.Center
                Grid.SetColumn(pv, 4); rg.Children.Add(pv)

                st = TextBlock(); st.Text = status_override or str(r.get("overlayStatus") or "Ready to place")
                st.FontSize = 10.4; st.VerticalAlignment = VerticalAlignment.Center
                st.Foreground = _hex_brush(_HEX_GREEN if "Placed" in st.Text else _HEX_MUTED)
                Grid.SetColumn(st, 5); rg.Children.Add(st)

                br.Child = rg; ov_map_panel.Children.Add(br)
        except Exception as ex_m:
            log("Overlay map warning: " + str(ex_m))

    def _on_push_stacked_pdfs(s, a):
        rows = [r for r in (state.get("regRows") or []) if r.get("role") in ctx["buildable_roles"]]
        if not rows:
            lbl_o_status.Text = "No floor plan sheets assigned. Assign floor plans in Step 2 first."
            return
        from beamforge import datum_csv_bus, pdf_stack_setup
        csv_lv, csv_xg, csv_yg = datum_csv_bus.unpack_csv_bus(state.get("datumCsv"))
        pv_lbl = str(cmb_o_pivot.SelectedItem or "7F").strip().upper()
        px_nm = pv_lbl[:-1] if len(pv_lbl) >= 2 and pv_lbl[-1].isalpha() else "7"
        py_nm = pv_lbl[-1] if len(pv_lbl) >= 2 and pv_lbl[-1].isalpha() else "F"
        pv_info = pdf_stack_setup.find_common_grid_pivot(csv_xg, csv_yg, preferred_x=px_nm, preferred_y=py_nm)
        target_origin = pv_info["pivot_ft"]
        try:
            transp_pct = max(0, min(100, int(float(txt_o_trans.Text or 60))))
        except Exception:
            transp_pct = 60
        use_half = bool(chk_o_half.IsChecked)

        # Estimate display width cleanly from X-grid span (no manual px/ft needed!)
        x_span_ft = 120.0
        if csv_xg:
            xs_p = [float(g["posFt"]) for g in csv_xg]
            sp = max(xs_p) - min(xs_p)
            if sp > 10.0:
                x_span_ft = sp + 40.0

        level_specs = []
        raw_entries = []
        for idx, r in enumerate(rows):
            lname = str(r.get("suggestedFloorName") or r.get("floorName") or ("Level {0}".format(idx + 1))).strip()
            matched_lv = next((d for d in csv_lv if d["name"].strip().lower() == lname.lower()), None)
            elev = float(matched_lv["elevationFt"]) if matched_lv else float(idx * 10.0)
            level_specs.append({"name": lname, "elevation_ft": elev, "create_plan": True})
            img_p = str(r.get("fullImagePath") or r.get("imagePath") or r.get("renderedPath") or r.get("thumbnailPath") or "")
            if not img_p or not os.path.isfile(img_p):
                continue
            iw = 2200.0; ih = 1467.0
            try:
                from System.Drawing import Bitmap as _NetBmp
                bmp = _NetBmp(img_p)
                iw = float(bmp.Width); ih = float(bmp.Height)
                bmp.Dispose()
            except Exception:
                pass
            raw_entries.append({
                "level_name": lname,
                "image_path": img_p,
                "image_w_px": iw,
                "image_h_px": ih,
                "row_ref": r,
            })

        if not raw_entries:
            lbl_o_status.Text = "No rendered PNG images found on assigned floor plans. Upload PDF in Step 1 first."
            return

        lbl_o_status.Text = "Auto-aligning {0} floor plan PDF(s) to Revit Grids (1..10, A..F)...".format(len(raw_entries))
        log("OVERLAY: auto-aligning {0} floor plan PDF(s) to native Revit Grids via Vision anchors...".format(len(raw_entries)))

        def _bg_align_and_place():
            from beamforge import pdf_datum_extractor
            underlays = []
            for entry in raw_entries:
                anc = pdf_datum_extractor.detect_sheet_grid_alignment(
                    entry["image_path"], entry["image_w_px"], entry["image_h_px"],
                    csv_xg, csv_yg, env, timeout_sec=35,
                )
                underlays.append({
                    "level_name": entry["level_name"],
                    "image_path": entry["image_path"],
                    "image_w_px": entry["image_w_px"],
                    "image_h_px": entry["image_h_px"],
                    "origin_px": anc["origin_px"],
                    "pixels_per_foot": anc["pixels_per_foot"],
                    "target_ft": anc.get("target_ft") or (0.0, 0.0),
                    "align_src": anc.get("source") or "fallback",
                    "row_ref": entry["row_ref"],
                })

            def _job_stack(uiapp):
                try:
                    ad = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else ctx.get("doc")
                    if ad is None:
                        _ui_invoke(lambda: setattr(lbl_o_status, "Text", "Open a Revit 2024 project before placing PDFs."))
                        return
                    from Autodesk.Revit.DB import Transaction as _Tx
                    tx = _Tx(ad, "Beamforge: Place Grid-Aligned PDF Underlays")
                    tx.Start()
                    placed_ok = []
                    errs = []
                    first_view = None
                    try:
                        lvl_res = pdf_stack_setup.ensure_named_levels(ad, level_specs)
                        views = lvl_res["views"]
                        for entry in underlays:
                            v = views.get(entry["level_name"])
                            if v is None:
                                errs.append("Missing view: " + entry["level_name"]); continue
                            if first_view is None:
                                first_view = v
                            pl = pdf_stack_setup.compute_origin_aligned_placement(
                                entry["image_w_px"], entry["image_h_px"],
                                entry["origin_px"], entry["pixels_per_foot"],
                                target_origin_ft=entry["target_ft"],
                            )
                            pdf_stack_setup.place_sheet_in_floor_view(
                                ad, v, entry["image_path"], pl,
                                draw_layer_bg=True, halftone=use_half, transparency=transp_pct,
                            )
                            entry["row_ref"]["overlayStatus"] = "Aligned ({0:.2f} px/ft)".format(entry["pixels_per_foot"])
                            placed_ok.append("{0} [{1}]".format(entry["level_name"], entry["align_src"]))
                        tx.Commit()
                    except Exception:
                        if tx.HasStarted() and not tx.HasEnded():
                            tx.RollBack()
                        raise
                    if first_view is not None and uiapp is not None and uiapp.ActiveUIDocument is not None:
                        try:
                            uiapp.ActiveUIDocument.ActiveView = first_view
                        except Exception:
                            pass
                    msg = "Placed {0} grid-aligned PDF underlay(s) (Halftone={1}, Transp={2}%).".format(
                        len(placed_ok), use_half, transp_pct)
                    _ui_invoke(lambda: (
                        setattr(lbl_o_status, "Text", msg),
                        _refresh_overlay_map(),
                        log("OVERLAY OK: " + msg + " | " + ", ".join(placed_ok)),
                        log("Overlay warnings: " + "; ".join(errs)) if errs else None,
                    ))
                except Exception as ex_s:
                    em = plain_error(ex_s)
                    _ui_invoke(lambda: (setattr(lbl_o_status, "Text", em), log("Place PDFs failed: " + em)))

            runner = ctx.get("run_in_revit")
            if runner is not None and not headless:
                runner(_job_stack)
            else:
                _job_stack(None)

        import threading as _tha
        ta = _tha.Thread(target=_bg_align_and_place)
        ta.daemon = True
        ta.start()

    btn_o_push_stack.Click += _on_push_stacked_pdfs
    cmb_o_pivot.SelectionChanged += lambda s, a: _refresh_overlay_map()
    _refresh_overlay_map()
    def _on_approve_click(s, a):
        _approve_once()
        if state.get("approved"):
            switch_page("w_validate")
    def _render_qc_clash_rows(rows_cl, title_prefix):
        qc_rows_panel.Children.Clear()
        state["qcClashRows"] = list(rows_cl or [])
        solved_map = state.setdefault("qcSolvedMap", {})
        if not rows_cl:
            msg = "{0}: 0 structural clashes! All checked elements are CLEAN.".format(title_prefix)
            lbl_qc_status.Text = msg; log("STRUCTURE QC OK: " + msg)
            return

        def _view_pair(ida, idb):
            def _job_vp(uiapp):
                try:
                    if uiapp is None or uiapp.ActiveUIDocument is None:
                        return
                    from Autodesk.Revit.DB import Transaction as _Tx
                    from beamforge import clash_checker
                    uidoc = uiapp.ActiveUIDocument
                    ad = uidoc.Document
                    tx = _Tx(ad, "Beamforge QC: Highlight Clash Pair (Blue/Red)")
                    tx.Start()
                    try:
                        clash_checker.highlight_clash_pair(ad, uidoc, ida, idb, uiapp=uiapp)
                        tx.Commit()
                    except Exception:
                        if tx.HasStarted() and not tx.HasEnded():
                            tx.RollBack()
                        raise
                    _ui_invoke(lambda: setattr(lbl_qc_status, "Text",
                        "Highlighted Elem A [{0}] = BLUE  |  Elem B [{1}] = RED. Inspect in Revit, then click 'Reviewed' when resolved.".format(ida, idb)))
                except Exception as ex_vp:
                    _ui_invoke(lambda: setattr(lbl_qc_status, "Text", "Highlight error: " + plain_error(ex_vp)))
            runner = ctx.get("run_in_revit")
            if runner is not None and not headless:
                runner(_job_vp)
            else:
                _job_vp(None)

        def _mark_user_solved(pk, ida, idb):
            solved_map[pk] = "USER"
            def _job_clr(uiapp):
                try:
                    if uiapp is not None and uiapp.ActiveUIDocument is not None:
                        from Autodesk.Revit.DB import Transaction as _Tx
                        from beamforge import clash_checker
                        ad = uiapp.ActiveUIDocument.Document
                        tx = _Tx(ad, "Beamforge QC: Clear Resolved Override")
                        tx.Start()
                        try:
                            clash_checker.clear_clash_pair_override(ad, uiapp.ActiveUIDocument.ActiveView, ida, idb)
                            tx.Commit()
                        except Exception:
                            if tx.HasStarted() and not tx.HasEnded():
                                tx.RollBack()
                except Exception:
                    pass
                _ui_invoke(lambda: _render_qc_clash_rows(state.get("qcClashRows") or [], title_prefix))
            runner = ctx.get("run_in_revit")
            if runner is not None and not headless:
                runner(_job_clr)
            else:
                _job_clr(None)

        n_clash = 0; n_auto = 0; n_user = 0
        for i, cl in enumerate(rows_cl):
            pk = tuple(sorted((int(cl["id_a"]), int(cl["id_b"]))))
            st_tag = solved_map.get(pk) or cl.get("qc_state") or "CLASH"
            if st_tag == "AUTO":
                n_auto += 1; st_txt = "SOLVED"; st_hex = "#1B7A3A"       # GREEN
            elif st_tag == "USER":
                n_user += 1; st_txt = "USER OK"; st_hex = "#B8860B"      # YELLOW
            else:
                n_clash += 1; st_txt = "CLASH"; st_hex = "#C62828"       # RED

            br = Border()
            br.Background = Brushes.White if i % 2 == 0 else _hex_brush("#F8F8F8")
            br.BorderBrush = _hex_brush("#E0E0E0"); br.BorderThickness = Thickness(0, 0, 0, 1)
            br.Padding = Thickness(6, 2, 6, 2)
            rg = Grid()
            for _qw in _qc_cols:
                _qcd = ColumnDefinition()
                _qcd.Width = GridLength(1, GridUnitType.Star) if _qw == 122 else GridLength(_qw, GridUnitType.Pixel)
                rg.ColumnDefinitions.Add(_qcd)
            xm = cl.get("xyz_m") or (cl["xyz_ft"][0] * 0.3048, cl["xyz_ft"][1] * 0.3048, cl["xyz_ft"][2] * 0.3048)
            vals = (
                str(i + 1),
                str(cl["id_a"]), cl["cat_a"],
                "({0:.2f},{1:.2f},{2:.2f})".format(*xm),
                "{0} ({1:.1f} mm)".format(cl["status"], cl["metric_mm"]),
                str(cl["id_b"]), cl["cat_b"], st_txt,
            )
            for ci, v in enumerate(vals):
                tb = TextBlock(); tb.Text = v; tb.FontSize = 9.8; tb.TextWrapping = TextWrapping.Wrap
                tb.VerticalAlignment = VerticalAlignment.Center
                if ci == 7:
                    tb.FontWeight = FontWeights.Bold; tb.Foreground = _hex_brush(st_hex)
                else:
                    tb.Foreground = _hex_brush(_HEX_TEXT)
                Grid.SetColumn(tb, ci); rg.Children.Add(tb)

            b_view = Button(); b_view.Content = "View"; b_view.Height = 22; b_view.FontSize = 9.3
            b_view.Margin = Thickness(2, 0, 1, 0); b_view.ToolTip = "Zoom & highlight Elem A (BLUE) vs Elem B (RED)"
            b_view.Click += lambda s, a, _ia=cl["id_a"], _ib=cl["id_b"]: _view_pair(_ia, _ib)
            Grid.SetColumn(b_view, 8); rg.Children.Add(b_view)

            b_ok = Button(); b_ok.Content = "Reviewed"; b_ok.Height = 22; b_ok.FontSize = 9.1
            b_ok.Margin = Thickness(1, 0, 1, 0); b_ok.IsEnabled = (st_tag == "CLASH")
            b_ok.ToolTip = "Mark this clash manually reviewed (YELLOW USER OK)"
            b_ok.Click += lambda s, a, _pk=pk, _ia=cl["id_a"], _ib=cl["id_b"]: _mark_user_solved(_pk, _ia, _ib)
            Grid.SetColumn(b_ok, 9); rg.Children.Add(b_ok)

            br.Child = rg; qc_rows_panel.Children.Add(br)

        msg = "{0}: {1} CLASH (Red)  |  {2} SOLVED (Green)  |  {3} USER OK (Yellow).".format(
            title_prefix, n_clash, n_auto, n_user)
        lbl_qc_status.Text = msg; log("STRUCTURE QC: " + msg)

    def _audit_qc_doors_windows():
        set_a = [n for n, cb in qc_set_a_chks.items() if bool(cb.IsChecked)]
        set_b = [n for n, cb in qc_set_b_chks.items() if bool(cb.IsChecked)]
        if not set_a or not set_b:
            lbl_qc_status.Text = "Select at least one category in both Set A and Set B."
            return
        tol_mm = float(sld_qc_tol.Value)
        only_beyond = bool(chk_qc_beyond.IsChecked)
        col_a_nm = str(cmb_qc_col_a.SelectedItem or "Red")
        col_b_nm = str(cmb_qc_col_b.SelectedItem or "Green")

        def _job_qc(uiapp):
            try:
                uidoc = uiapp.ActiveUIDocument if uiapp is not None else None
                ad = uidoc.Document if uidoc is not None else ctx.get("doc")
                if ad is None:
                    _ui_invoke(lambda: setattr(lbl_qc_status, "Text", "Open a Revit 2024 project first."))
                    return
                from Autodesk.Revit.DB import Transaction as _Tx
                from beamforge import clash_checker
                rows_cl = clash_checker.run_category_pair_clash_check(
                    ad, set_a, set_b, tol_mm=tol_mm, only_beyond_tol=only_beyond, max_results=120
                )
                view_name = ""
                n_mk = 0
                if uidoc is not None:
                    tx = _Tx(ad, "Beamforge QC: Colored 3D Clash View & Markers")
                    tx.Start()
                    try:
                        clash_checker.clear_clash_point_markers(ad)
                        v3d = clash_checker.create_colored_clash_3d_view(
                            ad, uidoc, set_a, set_b, rows_cl, tol_mm=tol_mm,
                            color_a_name=col_a_nm, color_b_name=col_b_nm,
                        )
                        if rows_cl:
                            n_mk = clash_checker.place_clash_point_markers(ad, rows_cl)
                        tx.Commit()
                        if v3d is not None:
                            view_name = str(clash_checker._get_name(v3d))
                            uidoc.ActiveView = v3d
                            if rows_cl:
                                from Autodesk.Revit.DB import ElementId as _Eid
                                from System.Collections.Generic import List as _NetList
                                ids = _NetList[_Eid]()
                                seen_i = set()
                                for r_c in rows_cl:
                                    for iv in (r_c["id_a"], r_c["id_b"]):
                                        if iv not in seen_i:
                                            seen_i.add(iv)
                                            ids.Add(clash_checker._eid(iv))
                                clash_checker.focus_revit_view_and_select(uidoc, uiapp, ids, pad_ft=4.0)
                    except Exception:
                        if tx.HasStarted() and not tx.HasEnded():
                            tx.RollBack()
                        raise
                lbl_t = "Structure QC [{0} | {1} markers | {2:.0f}mm]".format(view_name or "Active", n_mk, tol_mm)
                _ui_invoke(lambda: _render_qc_clash_rows(rows_cl, lbl_t))
            except Exception as ex_qc:
                em = plain_error(ex_qc)
                _ui_invoke(lambda: (setattr(lbl_qc_status, "Text", "Structure QC error: " + em), log("STRUCTURE QC ERR: " + em)))

        runner = ctx.get("run_in_revit")
        if runner is not None and not headless:
            lbl_qc_status.Text = "Checking clashes ({0:.0f} mm) & creating colored 3D view...".format(tol_mm)
            runner(_job_qc)
        else:
            _job_qc(None)

    def _qc_clear_markers():
        def _job_cm(uiapp):
            try:
                ad = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else ctx.get("doc")
                if ad is None:
                    return
                from Autodesk.Revit.DB import Transaction as _Tx
                from beamforge import clash_checker
                tx = _Tx(ad, "Beamforge QC: Clear Clash Markers")
                tx.Start()
                try:
                    cnt = clash_checker.clear_clash_point_markers(ad)
                    tx.Commit()
                except Exception:
                    if tx.HasStarted() and not tx.HasEnded():
                        tx.RollBack()
                    raise
                _ui_invoke(lambda: (setattr(lbl_qc_status, "Text", "Removed {0} clash marker(s).".format(cnt)), log("QC: cleared {0} clash marker(s).".format(cnt))))
            except Exception as ex_cm:
                _ui_invoke(lambda: setattr(lbl_qc_status, "Text", "Clear markers failed: " + plain_error(ex_cm)))
        runner = ctx.get("run_in_revit")
        if runner is not None and not headless:
            runner(_job_cm)
        else:
            _job_cm(None)

    def _qc_resolve_clashes():
        rows_cl = list(state.get("qcClashRows") or [])
        if not rows_cl:
            lbl_qc_status.Text = "No clashes loaded yet. Click 'Run QC & 3D View' first."
            return
        set_a = [n for n, cb in qc_set_a_chks.items() if bool(cb.IsChecked)]
        set_b = [n for n, cb in qc_set_b_chks.items() if bool(cb.IsChecked)]
        tol_mm = float(sld_qc_tol.Value)
        only_beyond = bool(chk_qc_beyond.IsChecked)
        def _job_res(uiapp):
            try:
                ad = uiapp.ActiveUIDocument.Document if (uiapp is not None and uiapp.ActiveUIDocument is not None) else ctx.get("doc")
                if ad is None:
                    return
                from Autodesk.Revit.DB import Transaction as _Tx
                from beamforge import clash_checker
                tx = _Tx(ad, "Beamforge QC: Auto-Resolve Structural Clashes")
                tx.Start()
                try:
                    res = clash_checker.auto_resolve_structural_clashes(ad, rows_cl)
                    tx.Commit()
                except Exception:
                    if tx.HasStarted() and not tx.HasEnded():
                        tx.RollBack()
                    raise
                solved_map = state.setdefault("qcSolvedMap", {})
                for pk in res.get("resolved_pairs") or []:
                    solved_map[pk] = "AUTO"
                # Re-run QC automatically and refresh 3D clash markers to show only remaining clashes!
                remaining = clash_checker.run_category_pair_clash_check(
                    ad, set_a, set_b, tol_mm=tol_mm, only_beyond_tol=only_beyond, max_results=120
                )
                if uiapp is not None and uiapp.ActiveUIDocument is not None:
                    tx_m = _Tx(ad, "Beamforge QC: Update Clash Markers")
                    tx_m.Start()
                    try:
                        clash_checker.clear_clash_point_markers(ad)
                        if remaining:
                            clash_checker.place_clash_point_markers(ad, remaining)
                        tx_m.Commit()
                    except Exception:
                        if tx_m.HasStarted() and not tx_m.HasEnded():
                            tx_m.RollBack()
                n_fix = int(res.get("resolved_count", 0))
                n_man = int(res.get("skipped_manual", 0))
                errs_ar = list(res.get("errors") or [])
                def _after():
                    _render_qc_clash_rows(remaining, "After Auto-Resolve ({0} fixed, {1} manual)".format(n_fix, n_man))
                    log("AUTO-RESOLVE: fixed {0} pair(s); {1} clash(es) remain ({2} foundation manual review).".format(
                        n_fix, len(remaining), n_man))
                    if errs_ar:
                        log("AUTO-RESOLVE WARN: " + "; ".join(errs_ar[:5]))
                _ui_invoke(_after)
            except Exception as ex_rr:
                em = plain_error(ex_rr)
                _ui_invoke(lambda: (setattr(lbl_qc_status, "Text", "Resolve error: " + em), log("RESOLVE ERR: " + em)))
        runner = ctx.get("run_in_revit")
        if runner is not None and not headless:
            lbl_qc_status.Text = "Auto-resolving clashes (JoinGeometry & soffit offsets) & re-checking..."
            runner(_job_res)
        else:
            _job_res(None)

    btn_qc_audit.Click += lambda s, a: _audit_qc_doors_windows()
    btn_qc_resolve.Click += lambda s, a: _qc_resolve_clashes()
    btn_qc_clear_mk.Click += lambda s, a: _qc_clear_markers()
    btn_qc_back.Click += lambda s, a: switch_page("w_structure")

    btn_o_approve.Click += _on_approve_click
    btn_o_back.Click += lambda s, a: (_analyze_grids_levels(), switch_page("w_grids"))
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
        "refresh_structure": _refresh_structure_table,
        "audit_qc": _audit_qc_doors_windows,
        "refresh_overlay_map": _refresh_overlay_map,
        "sync_revit_ctx": _sync_revit_ctx,
        "analyze_grids": _analyze_grids_levels,
        "on_key": _on_key,
        "sync_floor": _refresh_overlay_map,
        "redraw_overlay": _redraw_overlay,
    }
