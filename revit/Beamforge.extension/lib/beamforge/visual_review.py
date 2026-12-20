# -*- coding: utf-8 -*-
"""Revit 2024 3D Orbit Capture & Visual Review Helper (IronPython 2.7 safe).

Exports isometric orbit angles (NE, SE, SW, NW) + top plan view as PNGs under
%LOCALAPPDATA%\\Beamforge\\captures\\ so the online AI orchestrator team (Groq,
Z.ai, Gemini) can inspect built 3D geometry for beam/slab overlap, overhanging
beams, floating walls, and missing openings.

IronPython 2.7 rules honored:
- Never access bare .Name on Element / ElementType; use family_loader helpers.
- Never silently delete user views; reuse a single tagged BF_ORBIT_TMP view
  or ask before deleting.
"""
import os
import time

try:
    from System.Collections.Generic import List as NetList
    from Autodesk.Revit.DB import (
        ElementId,
        ExportImageOptions,
        ExportRange,
        FilteredElementCollector,
        FitDirectionType,
        ImageExportOptions,
        ImageFileType,
        ImageResolution,
        Transaction,
        View3D,
        ViewFamily,
        ViewFamilyType,
        ViewOrientation3D,
        XYZ,
        ZoomFitType,
    )
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False

from beamforge import family_loader


def get_capture_dir(floor_name="model"):
    local_app = os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")
    safe = "".join(ch if ch.isalnum() else "-" for ch in str(floor_name)).strip("-").lower() or "model"
    ts = time.strftime("%Y%m%d-%H%M%S")
    out_dir = os.path.join(local_app, "Beamforge", "captures", "{0}-{1}".format(safe, ts))
    if not os.path.isdir(out_dir):
        os.makedirs(out_dir)
    return out_dir


def _orbit_vectors():
    """Four isometric corner viewpoints + high overview for full 360-degree critique."""
    return [
        ("orbit-ne", XYZ(1.0, 1.0, 0.75)),
        ("orbit-se", XYZ(1.0, -1.0, 0.75)),
        ("orbit-sw", XYZ(-1.0, -1.0, 0.75)),
        ("orbit-nw", XYZ(-1.0, 1.0, 0.75)),
        ("orbit-top", XYZ(0.0, -0.05, 1.0)),
    ]


def _get_or_create_orbit_view(doc, view_name="Beamforge_Orbit_Check"):
    for v in FilteredElementCollector(doc).OfClass(View3D):
        try:
            if (not v.IsTemplate) and family_loader.get_element_name(v) == view_name:
                return v
        except Exception:
            continue
    vft = None
    for t in FilteredElementCollector(doc).OfClass(ViewFamilyType):
        try:
            if t.ViewFamily == ViewFamily.ThreeDimensional:
                vft = t
                break
        except Exception:
            continue
    if vft is None:
        return None
    view = View3D.CreateIsometric(doc, vft.Id)
    family_loader.set_element_name(view, view_name)
    return view


def _compute_scene_center(doc):
    """Find approximate XY/Z center from walls/columns bounding boxes."""
    min_x = min_y = min_z = 1e9
    max_x = max_y = max_z = -1e9
    found = False
    for el in FilteredElementCollector(doc).WhereElementIsNotElementType():
        try:
            p = el.LookupParameter("BF_ID")
            if p is None or not p.HasValue:
                continue
            bb = el.get_BoundingBox(None)
            if bb is None:
                continue
            found = True
            if bb.Min.X < min_x: min_x = bb.Min.X
            if bb.Min.Y < min_y: min_y = bb.Min.Y
            if bb.Min.Z < min_z: min_z = bb.Min.Z
            if bb.Max.X > max_x: max_x = bb.Max.X
            if bb.Max.Y > max_y: max_y = bb.Max.Y
            if bb.Max.Z > max_z: max_z = bb.Max.Z
        except Exception:
            continue
    if not found:
        return XYZ(0.0, 0.0, 5.0), 40.0
    cx = 0.5 * (min_x + max_x)
    cy = 0.5 * (min_y + max_y)
    cz = 0.5 * (min_z + max_z)
    span = max(max_x - min_x, max_y - min_y, max_z - min_z, 20.0)
    return XYZ(cx, cy, cz), span * 1.45


def capture_orbit_screenshots(doc, floor_name="model", pixel_size=1024):
    """Rotate a dedicated 3D view through NE/SE/SW/NW/Top and export PNG images for AI critique."""
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "Revit API unavailable or no active document.", "files": []}

    out_dir = get_capture_dir(floor_name)
    center, dist = _compute_scene_center(doc)
    exported = []

    tx = Transaction(doc, "Beamforge: Prepare 3D Orbit View")
    tx.Start()
    try:
        view = _get_or_create_orbit_view(doc)
        if view is None:
            tx.RollBack()
            return {"ok": False, "error": "No 3D ViewFamilyType found in active document.", "files": []}
        tx.Commit()
    except Exception as ex:
        try:
            if tx.HasStarted() and not tx.HasEnded():
                tx.RollBack()
        except Exception:
            pass
        return {"ok": False, "error": family_loader.to_text(ex), "files": []}

    for label, dir_vec in _orbit_vectors():
        unit = dir_vec.Normalize()
        eye = XYZ(center.X + unit.X * dist, center.Y + unit.Y * dist, center.Z + unit.Z * dist)
        fwd = XYZ(-unit.X, -unit.Y, -unit.Z).Normalize()
        up_ref = XYZ(0.0, 1.0, 0.0) if abs(fwd.Z) > 0.95 else XYZ(0.0, 0.0, 1.0)
        right = fwd.CrossProduct(up_ref).Normalize()
        up = right.CrossProduct(fwd).Normalize()

        tx_rot = Transaction(doc, "Beamforge: Orbit " + label)
        tx_rot.Start()
        try:
            view.SetOrientation(ViewOrientation3D(eye, up, fwd))
            tx_rot.Commit()
        except Exception:
            try:
                if tx_rot.HasStarted() and not tx_rot.HasEnded():
                    tx_rot.RollBack()
            except Exception:
                pass
            continue

        try:
            opts = ImageExportOptions()
            opts.ExportRange = opts.ExportRange.CurrentView
            opts.FilePath = os.path.join(out_dir, label)
            opts.HLRandWFViewsFileType = ImageFileType.PNG
            opts.ShadowViewsFileType = ImageFileType.PNG
            opts.ImageResolution = ImageResolution.DPI_150
            opts.ZoomType = ZoomFitType.FitToPage
            opts.FitDirection = FitDirectionType.Horizontal
            opts.PixelSize = int(pixel_size)
            doc.ExportImage(opts)
            # Revit appends ".png" (or " - 3D View - ...png")
            for fn in os.listdir(out_dir):
                full = os.path.join(out_dir, fn)
                if fn.lower().startswith(label.lower()) and fn.lower().endswith(".png") and full not in exported:
                    exported.append(full)
        except Exception:
            continue

    return {"ok": len(exported) > 0, "captureDir": out_dir, "files": sorted(exported)}


def capture_single_3d_thumbnail(doc, floor_name="floor", pixel_size=640):
    """Export one fast NE isometric PNG of Beamforge_Orbit_Check for the Auto-Run Step Gallery."""
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "Revit API unavailable or no active document.", "path": None}
    out_dir = get_capture_dir(floor_name)
    center, dist = _compute_scene_center(doc)
    tx = Transaction(doc, "Beamforge: Gallery 3D Snapshot")
    tx.Start()
    try:
        view = _get_or_create_orbit_view(doc)
        if view is None:
            tx.RollBack()
            return {"ok": False, "error": "No 3D ViewFamilyType found.", "path": None}
        unit = XYZ(1.0, 1.0, 0.75).Normalize()
        eye = XYZ(center.X + unit.X * dist, center.Y + unit.Y * dist, center.Z + unit.Z * dist)
        fwd = XYZ(-unit.X, -unit.Y, -unit.Z).Normalize()
        up_ref = XYZ(0.0, 0.0, 1.0)
        right = fwd.CrossProduct(up_ref).Normalize()
        up = right.CrossProduct(fwd).Normalize()
        view.SetOrientation(ViewOrientation3D(eye, up, fwd))
        tx.Commit()
    except Exception as ex:
        try:
            if tx.HasStarted() and not tx.HasEnded():
                tx.RollBack()
        except Exception:
            pass
        return {"ok": False, "error": family_loader.to_text(ex), "path": None}

    try:
        label = "gallery-ne"
        opts = ImageExportOptions()
        opts.ExportRange = ExportRange.SetOfViews
        view_ids = NetList[ElementId]()
        view_ids.Add(view.Id)
        opts.SetViewsAndSheets(view_ids)
        opts.FilePath = os.path.join(out_dir, label)
        opts.HLRandWFViewsFileType = ImageFileType.PNG
        opts.ShadowViewsFileType = ImageFileType.PNG
        opts.ImageResolution = ImageResolution.DPI_150
        opts.ZoomType = ZoomFitType.FitToPage
        opts.FitDirection = FitDirectionType.Horizontal
        opts.PixelSize = int(pixel_size)
        doc.ExportImage(opts)
        for fn in sorted(os.listdir(out_dir)):
            if fn.lower().startswith(label) and fn.lower().endswith(".png"):
                return {"ok": True, "path": os.path.join(out_dir, fn), "captureDir": out_dir}
        return {"ok": False, "error": "ExportImage produced no PNG.", "path": None}
    except Exception as ex2:
        return {"ok": False, "error": family_loader.to_text(ex2), "path": None}
