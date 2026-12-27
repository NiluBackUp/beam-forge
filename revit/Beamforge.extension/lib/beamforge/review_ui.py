# -*- coding: utf-8 -*-
"""Beamforge User Review UI for Building Model v2.0.

Displays provenance (sourceSheet, confidence, assumption), flagged/blocked reviewIssues,
and verbatim Revit warnings (never suppressed). Supports explicit user confirmation
before allowing blocked/flagged elements to be built.

Works in two modes:
  - Pure data helpers (collect_review_rows, confirm_elements, confirm_issue) — zero UI/Revit dep.
  - Native WinForms review dialog (show_review_dialog) for pyRevit / IronPython 2.7.
"""
from beamforge import building_model_schema as bms


def collect_review_rows(model):
    """Flatten every non-confirmed element and unresolved reviewIssue into review table rows."""
    rows = []
    for sec in bms.ELEMENT_SECTIONS:
        for el in (model.get(sec) or []):
            status = el.get("reviewStatus", "blocked")
            if status in ("flagged", "blocked"):
                rows.append({
                    "rowType": "element",
                    "section": sec,
                    "id": str(el.get("id") or el.get("label") or "?"),
                    "mark": str(el.get("mark") or el.get("name") or el.get("label") or ""),
                    "status": status,
                    "sourceSheet": str(el.get("sourceSheet") or ""),
                    "confidence": float(el.get("confidence") or 0.0),
                    "assumption": str(el.get("assumption") or ""),
                    "flags": ", ".join(el.get("flags") or []),
                })
    for iss in (model.get("reviewIssues") or []):
        if not iss.get("resolved"):
            rows.append({
                "rowType": "issue",
                "section": "reviewIssues",
                "id": str(iss.get("issueId") or "?"),
                "mark": str(iss.get("code") or ""),
                "status": str(iss.get("severity") or "flagged"),
                "sourceSheet": str(iss.get("sourceSheet") or ""),
                "confidence": 0.0,
                "assumption": str(iss.get("message") or ""),
                "flags": ", ".join(iss.get("elementIds") or []),
            })
    return rows


def confirm_item(model, row_type, section, item_id, note="User confirmed"):
    """Explicitly confirm a flagged/blocked element or resolve a reviewIssue."""
    if row_type == "issue":
        for iss in (model.get("reviewIssues") or []):
            if str(iss.get("issueId")) == str(item_id):
                iss["resolved"] = True
                iss["resolutionNote"] = str(note)
                return True
        return False
    for el in (model.get(section) or []):
        if str(el.get("id") or el.get("label")) == str(item_id):
            el["reviewStatus"] = "confirmed"
            if section == "levels" and el.get("elevationSourceKind") == "missing":
                el["elevationSourceKind"] = "user_confirmed"
            if section == "footings":
                el["assumption"] = "USER_CONFIRMED_FOUNDATION"
                el["sourceIsFoundationDoc"] = True
            elif note:
                el["assumption"] = str(note)
            return True
    return False


def format_warnings_report(revit_warnings):
    """Format verbatim Revit warnings for display inside the Review UI (never suppressed)."""
    warns = revit_warnings or []
    if not warns:
        return "0 Revit warnings."
    lines = ["%d Revit warning(s) logged verbatim:" % len(warns)]
    for idx, w in enumerate(warns, 1):
        lines.append("%d. [%s/%s] %s (elements=%s)" % (
            idx,
            str(w.get("category") or "build"),
            str(w.get("severity") or "warning"),
            str(w.get("description") or ""),
            str(w.get("elementIds") or []),
        ))
    return "\n".join(lines)


def show_review_dialog(model, title="Beamforge Review — Provenance, Blocks & Warnings"):
    """Open a WinForms review dialog in Revit/pyRevit listing all flagged/blocked items and warnings."""
    import clr
    clr.AddReference("System.Windows.Forms")
    clr.AddReference("System.Drawing")
    from System.Drawing import Color, Size
    from System.Windows.Forms import (
        Button, DataGridView, DataGridViewAutoSizeColumnsMode,
        DockStyle, Form, Label, Panel, TextBox,
    )

    form = Form()
    form.Text = title
    form.Size = Size(980, 620)

    hdr = Label()
    hdr.Dock = DockStyle.Top
    hdr.Height = 32
    val = bms.validate_model(model)
    hdr.Text = "Blocked: %d | Flagged: %d | Can Build: %s | Revit Warnings: %d" % (
        val["blockedCount"], val["flaggedCount"], str(val["canBuild"]), len(model.get("revitWarnings") or [])
    )

    grid = DataGridView()
    grid.Dock = DockStyle.Fill
    grid.ReadOnly = True
    grid.AllowUserToAddRows = False
    grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
    for col_name in ("Type", "Section", "ID", "Mark/Code", "Status", "Source Sheet", "Conf", "Assumption / Message"):
        grid.Columns.Add(col_name, col_name)

    def _populate():
        grid.Rows.Clear()
        for r in collect_review_rows(model):
            idx = grid.Rows.Add(
                r["rowType"], r["section"], r["id"], r["mark"], r["status"],
                r["sourceSheet"], "%.2f" % r["confidence"], r["assumption"]
            )
            if r["status"] == "blocked":
                grid.Rows[idx].DefaultCellStyle.BackColor = Color.FromArgb(255, 224, 224)
            elif r["status"] == "flagged":
                grid.Rows[idx].DefaultCellStyle.BackColor = Color.FromArgb(255, 248, 210)

    _populate()

    warn_box = TextBox()
    warn_box.Multiline = True
    warn_box.ReadOnly = True
    warn_box.Dock = DockStyle.Bottom
    warn_box.Height = 140
    warn_box.Text = format_warnings_report(model.get("revitWarnings"))

    btn_panel = Panel()
    btn_panel.Dock = DockStyle.Bottom
    btn_panel.Height = 40

    btn_confirm = Button()
    btn_confirm.Text = "Confirm Selected"
    btn_confirm.Width = 150
    btn_confirm.Left = 10
    btn_confirm.Top = 6

    def _on_confirm(sender, args):
        for row in grid.SelectedRows:
            confirm_item(model, str(row.Cells[0].Value), str(row.Cells[1].Value), str(row.Cells[2].Value))
        _populate()
        v2 = bms.validate_model(model)
        hdr.Text = "Blocked: %d | Flagged: %d | Can Build: %s | Revit Warnings: %d" % (
            v2["blockedCount"], v2["flaggedCount"], str(v2["canBuild"]), len(model.get("revitWarnings") or [])
        )

    btn_confirm.Click += _on_confirm
    btn_panel.Controls.Add(btn_confirm)

    btn_close = Button()
    btn_close.Text = "Close"
    btn_close.Width = 100
    btn_close.Left = 175
    btn_close.Top = 6
    btn_close.Click += lambda s, a: form.Close()
    btn_panel.Controls.Add(btn_close)

    form.Controls.Add(grid)
    form.Controls.Add(btn_panel)
    form.Controls.Add(warn_box)
    form.Controls.Add(hdr)
    form.ShowDialog()
    return bms.validate_model(model)
