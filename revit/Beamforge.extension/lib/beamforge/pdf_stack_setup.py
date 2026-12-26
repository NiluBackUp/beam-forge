# -*- coding: utf-8 -*-
"""Beamforge PDF-Sheet Stacking, Level Setup & Datum Grid module (IronPython 2.7 safe).

Implements the exact simple intake-to-datum workflow:
  1. Take exploded PDF sheet PNGs + locked calibration per floor
     (single transform: worldFt = (imagePx - originPx) / pixelsPerFoot).
  2. Create and properly name Revit Levels from the input study (plus FloorPlan views).
  3. Place each floor's PDF sheet PNG into its designated FloorPlan view so every floor's
     origin corner aligns vertically at the exact same (target_x_ft, target_y_ft) point.
  4. Lay down datum Grids (A..Z, 1..N) strictly from column-hosting axes only.

IronPython 2.7 safe: no f-strings, no nonlocal, no bare Element.Name access.
"""
import os

try:
    from Autodesk.Revit.DB import (
        BoxPlacement,
        FilteredElementCollector,
        Grid,
        ImageInstance,
        ImagePlacementOptions,
        ImageType,
        ImageTypeOptions,
        ImageTypeSource,
        Level,
        Line,
        Transaction,
        ViewFamily,
        ViewFamilyType,
        ViewPlan,
        ViewType,
        XYZ,
    )
    HAS_REVIT = True
except Exception:
    HAS_REVIT = False

try:
    from beamforge import family_loader
except Exception:
    family_loader = None


def _get_name(el):
    if el is None:
        return ""
    if family_loader is not None:
        return family_loader.get_element_name(el)
    try:
        from Autodesk.Revit.DB import Element
        return Element.Name.__get__(el) or ""
    except Exception:
        return ""


def _set_name(el, name):
    if el is None:
        return
    if family_loader is not None:
        family_loader.set_element_name(el, name)
        return
    try:
        from Autodesk.Revit.DB import Element
        Element.Name.__set__(el, str(name))
    except Exception:
        pass


def compute_origin_aligned_placement(
    image_w_px, image_h_px, origin_px, pixels_per_foot, target_origin_ft=(0.0, 0.0)
):
    """Return real-world size and center point (feet) so origin_px lands on target_origin_ft.

    Uses the locked Beamforge transform: worldFt = (imagePx - originPx) / pixelsPerFoot.
    In image space Y grows downward; in Revit plan space Y grows upward.
    """
    ppf = float(pixels_per_foot)
    if ppf <= 0.0:
        raise ValueError("Missing or invalid calibration: pixels_per_foot must be > 0.")

    w_px = float(image_w_px)
    h_px = float(image_h_px)
    ox_px = float(origin_px[0])
    oy_px = float(origin_px[1])
    tx_ft = float(target_origin_ft[0])
    ty_ft = float(target_origin_ft[1])

    width_ft = w_px / ppf
    height_ft = h_px / ppf

    # Center relative to origin corner (Y inverted from image top-left to Revit world +Y up)
    center_x_ft = tx_ft + (w_px * 0.5 - ox_px) / ppf
    center_y_ft = ty_ft + (oy_px - h_px * 0.5) / ppf

    return {
        "width_ft": width_ft,
        "height_ft": height_ft,
        "center_ft": (center_x_ft, center_y_ft),
        "origin_ft": (tx_ft, ty_ft),
    }


def ensure_named_levels(doc, level_specs):
    """Create or update named Revit Levels and ensure each has a FloorPlan view.

    level_specs: list of {"name": str, "elevation_ft": float, "create_plan": bool (optional)}
    Returns dict: {"levels": {name: Level}, "views": {name: ViewPlan}, "created": int, "updated": int}
    """
    existing = {}
    for lv in FilteredElementCollector(doc).OfClass(Level):
        existing[_get_name(lv).strip().lower()] = lv

    fp_vft = None
    sp_vft = None
    for vft in FilteredElementCollector(doc).OfClass(ViewFamilyType):
        if vft.ViewFamily == ViewFamily.FloorPlan and fp_vft is None:
            fp_vft = vft
        elif vft.ViewFamily == ViewFamily.StructuralPlan and sp_vft is None:
            sp_vft = vft

    existing_plans = {}
    existing_struct_plans = {}
    for vp in FilteredElementCollector(doc).OfClass(ViewPlan):
        if vp.IsTemplate:
            continue
        k = _get_name(vp).strip().lower()
        try:
            if vp.ViewType == ViewType.EngineeringPlan:
                existing_struct_plans[k] = vp
            else:
                existing_plans[k] = vp
        except Exception:
            existing_plans[k] = vp

    levels_out = {}
    views_out = {}
    created = 0
    updated = 0
    plan_views_created = 0

    # Re-use blank template levels ('Level 0', 'Level 1') instead of leaving stale unrenamed Floor Plans in Project Browser
    template_pool = [
        lv for lv in existing.values()
        if _get_name(lv).strip().lower() in ("level 0", "level 1")
    ]
    template_pool.sort(key=lambda lv: float(lv.Elevation))

    for spec in (level_specs or []):
        name = str(spec.get("name", "")).strip()
        if not name:
            continue
        elev = float(spec.get("elevation_ft", 0.0))
        create_plan = bool(spec.get("create_plan", True))
        create_struct = bool(spec.get("create_structural_plan", False))
        key = name.lower()

        if key in existing:
            lv = existing[key]
            if abs(lv.Elevation - elev) > 1e-4:
                lv.Elevation = elev
                updated += 1
        elif create_plan and template_pool:
            # Reuse closest blank template level and rename both Level and its FloorPlan view
            lv = template_pool.pop(0)
            old_key = _get_name(lv).strip().lower()
            existing.pop(old_key, None)
            _set_name(lv, name)
            lv.Elevation = elev
            existing[key] = lv
            # Rename any attached primary FloorPlan view (except Site)
            for vp in list(existing_plans.values()):
                try:
                    if vp.GenLevel is not None and vp.GenLevel.Id == lv.Id and _get_name(vp).strip().lower() != "site":
                        vp_old = _get_name(vp).strip().lower()
                        existing_plans.pop(vp_old, None)
                        _set_name(vp, name)
                        existing_plans[key] = vp
                except Exception:
                    pass
            updated += 1
        else:
            lv = Level.Create(doc, elev)
            _set_name(lv, name)
            existing[key] = lv
            created += 1

        # Set LEVEL_IS_BUILDING_STORY cleanly (1 for Floor/Roof plan levels, 0 for datum-only references)
        try:
            from Autodesk.Revit.DB import BuiltInParameter
            p_bs = lv.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY)
            if p_bs is not None and not p_bs.IsReadOnly:
                p_bs.Set(1 if create_plan else 0)
        except Exception:
            pass

        levels_out[name] = lv

        # Cleanly rename any leftover attached 'Level 0'/'Level 1' FloorPlan view matching this Level
        if create_plan:
            for vp in list(existing_plans.values()):
                try:
                    if vp.GenLevel is not None and vp.GenLevel.Id == lv.Id:
                        vnm = _get_name(vp).strip().lower()
                        if vnm in ("level 0", "level 1", "level 2") and vnm != "site":
                            existing_plans.pop(vnm, None)
                            _set_name(vp, name)
                            existing_plans[key] = vp
                except Exception:
                    pass

        # Prevent orphaned black level heads: attach FloorPlan view to Project Browser
        if create_plan and fp_vft is not None:
            matched_vp = existing_plans.get(key)
            if matched_vp is None:
                for vp in existing_plans.values():
                    try:
                        if vp.GenLevel is not None and vp.GenLevel.Id == lv.Id:
                            matched_vp = vp
                            break
                    except Exception:
                        pass
            if matched_vp is None:
                matched_vp = ViewPlan.Create(doc, fp_vft.Id, lv.Id)
                _set_name(matched_vp, name)
                existing_plans[key] = matched_vp
                plan_views_created += 1
            views_out[name] = matched_vp

        # Optional: attach StructuralPlan view if requested
        if create_struct and sp_vft is not None:
            has_sp = False
            for vp in existing_struct_plans.values():
                try:
                    if vp.GenLevel is not None and vp.GenLevel.Id == lv.Id:
                        has_sp = True
                        break
                except Exception:
                    pass
            if not has_sp:
                sp_vp = ViewPlan.Create(doc, sp_vft.Id, lv.Id)
                _set_name(sp_vp, name + " (Struct)")
                existing_struct_plans[key] = sp_vp
                plan_views_created += 1

    return {
        "levels": levels_out,
        "views": views_out,
        "created": created,
        "updated": updated,
        "plan_views_created": plan_views_created,
    }


def find_common_grid_pivot(x_grids, y_grids, preferred_x="7", preferred_y="F"):
    """Select a shared named grid intersection pivot (e.g. '7F') common to all floor plans.

    Returns dict: {"label": "7F", "x_name": str, "y_name": str, "pivot_ft": (x, y)}.
    """
    xs = list(x_grids or [])
    ys = list(y_grids or [])
    if not xs or not ys:
        return {"label": "0,0", "x_name": "", "y_name": "", "pivot_ft": (0.0, 0.0)}
    gx = next((g for g in xs if str(g.get("name") or "").strip().upper() == str(preferred_x).upper()), xs[0])
    gy = next((g for g in ys if str(g.get("name") or "").strip().upper() == str(preferred_y).upper()), ys[0])
    px = float(gx.get("posFt", gx.get("pos_ft", 0.0)))
    py = float(gy.get("posFt", gy.get("pos_ft", 0.0)))
    xn = str(gx.get("name") or "")
    yn = str(gy.get("name") or "")
    return {"label": xn + yn, "x_name": xn, "y_name": yn, "pivot_ft": (round(px, 4), round(py, 4))}


def place_sheet_in_floor_view(doc, view, image_path, placement, draw_layer_bg=True, halftone=True, transparency=60):
    """Place an exploded PDF sheet PNG into a FloorPlan view at exact scale & origin alignment.

    Sets DrawLayer.Background + Halftone + SurfaceTransparency so modeling on top is clear.
    """
    if view is None or not image_path or not os.path.isfile(image_path):
        raise ValueError("Invalid view or missing PDF sheet image: {0}".format(image_path))

    ito = ImageTypeOptions(image_path, False, ImageTypeSource.Import)
    img_type = ImageType.Create(doc, ito)

    cx, cy = placement["center_ft"]
    ipo = ImagePlacementOptions(XYZ(cx, cy, 0.0), BoxPlacement.Center)
    inst = ImageInstance.Create(doc, view, img_type.Id, ipo)
    try:
        inst.LockProportions = True
        inst.Width = float(placement["width_ft"])
        if draw_layer_bg:
            from Autodesk.Revit.DB import DrawLayer
            inst.DrawLayer = DrawLayer.Background
    except Exception:
        pass
    try:
        from Autodesk.Revit.DB import OverrideGraphicSettings
        ogs = OverrideGraphicSettings()
        if halftone:
            ogs.SetHalftone(True)
        if transparency is not None and int(transparency) > 0:
            ogs.SetSurfaceTransparency(max(0, min(100, int(transparency))))
        view.SetElementOverrides(inst.Id, ogs)
    except Exception:
        pass
    return inst


def _alpha_label(idx):
    """0 -> 'A', 1 -> 'B', ..., 25 -> 'Z', 26 -> 'AA'."""
    out = ""
    n = int(idx)
    while True:
        out = chr(ord("A") + (n % 26)) + out
        n = n // 26 - 1
        if n < 0:
            break
    return out


def create_datum_grids(doc, x_axes_ft, y_axes_ft, extent_margin_ft=4.0):
    """Create orthogonal datum Grids strictly along column-hosting axes only (idempotent).

    x_axes_ft: sorted vertical grid X coordinates (labeled A, B, C...)
    y_axes_ft: sorted horizontal grid Y coordinates (labeled 1, 2, 3...)
    """
    existing_names = set()
    for g in FilteredElementCollector(doc).OfClass(Grid):
        existing_names.add(_get_name(g).strip().lower())

    xs = sorted(float(x) for x in (x_axes_ft or []))
    ys = sorted(float(y) for y in (y_axes_ft or []))
    if not xs and not ys:
        return {"created": 0, "skipped": 0, "names": []}

    min_x = (xs[0] - extent_margin_ft) if xs else -10.0
    max_x = (xs[-1] + extent_margin_ft) if xs else 10.0
    min_y = (ys[0] - extent_margin_ft) if ys else -10.0
    max_y = (ys[-1] + extent_margin_ft) if ys else 10.0

    created = 0
    skipped = 0
    names = []

    # Vertical grids (A, B, C...) at X coordinates
    for i, x in enumerate(xs):
        lbl = _alpha_label(i)
        if lbl.lower() in existing_names:
            skipped += 1
            continue
        line = Line.CreateBound(XYZ(x, min_y, 0.0), XYZ(x, max_y, 0.0))
        g = Grid.Create(doc, line)
        _set_name(g, lbl)
        existing_names.add(lbl.lower())
        names.append(lbl)
        created += 1

    # Horizontal grids (1, 2, 3...) at Y coordinates
    for j, y in enumerate(ys):
        lbl = str(j + 1)
        if lbl.lower() in existing_names:
            skipped += 1
            continue
        line = Line.CreateBound(XYZ(min_x, y, 0.0), XYZ(max_x, y, 0.0))
        g = Grid.Create(doc, line)
        _set_name(g, lbl)
        existing_names.add(lbl.lower())
        names.append(lbl)
        created += 1

    return {"created": created, "skipped": skipped, "names": names}


def run_pdf_stack_and_datum_setup(
    doc, level_specs, floor_underlays, x_axes_ft, y_axes_ft, target_origin_ft=(0.0, 0.0)
):
    """Execute the complete intake-to-datum setup in ONE Revit Transaction:
       1. Create/name Levels & FloorPlan views from the input study.
       2. Place each floor's exploded PDF sheet PNG aligned at target_origin_ft.
       3. Create orthogonal datum Grids strictly along column-hosting axes only.
    """
    if not HAS_REVIT:
        raise RuntimeError("Revit API is not available outside Revit.")

    tx = Transaction(doc, "Beamforge: Stack PDF Sheets, Levels & Grids")
    tx.Start()
    placed = []
    errors = []
    try:
        lvl_res = ensure_named_levels(doc, level_specs)
        views = lvl_res["views"]

        for entry in (floor_underlays or []):
            lvl_name = str(entry.get("level_name", "")).strip()
            img_path = entry.get("image_path", "")
            view = views.get(lvl_name)
            if view is None:
                errors.append("Missing FloorPlan view for level: {0}".format(lvl_name))
                continue
            try:
                placement = compute_origin_aligned_placement(
                    entry["image_w_px"],
                    entry["image_h_px"],
                    entry["origin_px"],
                    entry["pixels_per_foot"],
                    target_origin_ft=target_origin_ft,
                )
                inst = place_sheet_in_floor_view(doc, view, img_path, placement)
                placed.append({
                    "level": lvl_name,
                    "image": os.path.basename(img_path),
                    "element_id": inst.Id.IntegerValue,
                    "width_ft": round(placement["width_ft"], 3),
                    "height_ft": round(placement["height_ft"], 3),
                })
            except Exception as ex:
                errors.append("Underlay failed ({0}): {1}".format(lvl_name, ex))

        grid_res = create_datum_grids(doc, x_axes_ft, y_axes_ft)
        tx.Commit()
    except Exception:
        if tx.HasStarted():
            tx.RollBack()
        raise

    return {
        "levels_created": lvl_res["created"],
        "levels_updated": lvl_res["updated"],
        "underlays_placed": placed,
        "grids": grid_res,
        "errors": errors,
    }


def unit_to_ft(value, unit_label="ft"):
    """Convert a numeric value from Revit's active length unit label to internal feet."""
    v = float(value or 0.0)
    u = str(unit_label or "ft").strip().lower()
    if u == "mm":
        return v / 304.8
    if u == "cm":
        return v / 30.48
    if u == "m":
        return v / 0.3048
    if u == "in":
        return v / 12.0
    return v


def build_input_study_summary(reg_rows, buildable_roles, unit_label="ft"):
    """Study ALL assigned PDF rows: separate buildable floor plans from background context sheets.

    Background sheets (Reference, Elevation, Section, Schedule, Notes, Site Plan) are NEVER
    imported as floor-plan underlays, but remain active in studyContext to inform Grids, Levels,
    and later modeling phases.
    """
    rows = reg_rows or []
    floor_plans = []
    background_context = []
    context_lines = []

    for idx, r in enumerate(rows):
        role = str(r.get("role") or "reference")
        fname = str(r.get("fileName") or "page_{0}".format(idx + 1))
        sheet = str(r.get("sheetNumber") or "").strip()
        scale_h = str(r.get("scaleHint") or "").strip()
        unit_h = str(r.get("unitHint") or "").strip()
        vname = str(r.get("suggestedFloorName") or r.get("floorName") or os.path.splitext(fname)[0]).strip()
        snippet = str(r.get("extractedTextSnippet") or "").strip()
        is_plan = bool(r.get("selected")) and (role in buildable_roles)

        if is_plan:
            try:
                elev_val = float(r.get("elevationFt") if r.get("elevationFt") is not None else len(floor_plans) * 10.0)
            except Exception:
                elev_val = float(len(floor_plans) * 10.0)
            floor_plans.append({
                "name": vname,
                "elevation": elev_val,
                "elevation_ft": unit_to_ft(elev_val, unit_label),
                "role": role,
                "fileName": fname,
                "sheetNumber": sheet,
                "scaleHint": scale_h,
                "unitHint": unit_h,
                "sourceRowIndex": idx,
            })
        elif role != "ignore":
            entry = {
                "fileName": fname,
                "role": role,
                "sheetNumber": sheet,
                "scaleHint": scale_h,
                "unitHint": unit_h,
                "snippet": snippet[:180],
            }
            background_context.append(entry)
            meta = []
            if sheet: meta.append(sheet)
            if scale_h: meta.append(scale_h)
            if unit_h: meta.append(unit_h)
            meta_s = (" | " + " ".join(meta)) if meta else ""
            context_lines.append("[{0}] {1}{2}".format(role.upper(), fname, meta_s))

    return {
        "unitLabel": str(unit_label or "ft"),
        "floorPlans": floor_plans,
        "backgroundContext": background_context,
        "backgroundCount": len(background_context),
        "contextLines": context_lines,
        "studyNote": (
            "{0} floor plan(s) queued for Levels & Overlay | "
            "{1} supporting sheet(s) kept active in background study context."
        ).format(len(floor_plans), len(background_context)),
    }


def load_annotation_family_symbol(doc, library_dir, filename_candidates):
    """Load an official annotation .rfa family symbol (e.g. Grid Head - Circle.rfa) in IronPython 2.7.

    Uses clr.Reference[Family]() per IronPython 2.7 safety rules. Returns FamilySymbol or None.
    """
    if not HAS_REVIT or not doc:
        return None
    if not library_dir:
        return None
    ann_dir = os.path.join(str(library_dir), "Annotations")
    if not os.path.isdir(ann_dir):
        ann_dir = str(library_dir)
    rfa_path = None
    for cand in (filename_candidates or []):
        p = os.path.join(ann_dir, cand)
        if os.path.isfile(p):
            rfa_path = p
            break
    if not rfa_path:
        return None

    target_stem = os.path.splitext(os.path.basename(rfa_path))[0].lower()
    try:
        from Autodesk.Revit.DB import Family, FamilySymbol
        # Reuse if already loaded
        for sym in FilteredElementCollector(doc).OfClass(FamilySymbol):
            try:
                fam_name = _get_name(sym.Family).strip().lower()
                if fam_name == target_stem:
                    return sym
            except Exception:
                pass
        import clr
        fam_ref = clr.Reference[Family]()
        loaded = doc.LoadFamily(rfa_path, fam_ref)
        if loaded and fam_ref.Value is not None:
            sym_ids = list(fam_ref.Value.GetFamilySymbolIds())
            if sym_ids:
                return doc.GetElement(sym_ids[0])
    except Exception:
        pass
    return None


def apply_grid_head_annotation(doc, library_dir, grid_head_file="Grid Head - Circle.rfa"):
    """Load and assign the official Grid Head annotation family to all GridTypes in doc."""
    if not HAS_REVIT or not doc:
        return None
    sym = load_annotation_family_symbol(doc, library_dir, [grid_head_file, "Grid Head - Circle.rfa"])
    if sym is None:
        return None
    try:
        from Autodesk.Revit.DB import BuiltInParameter, GridType
        for gt in FilteredElementCollector(doc).OfClass(GridType):
            try:
                p = gt.get_Parameter(BuiltInParameter.GRID_HEAD_TAG)
                if p is not None and not p.IsReadOnly:
                    p.Set(sym.Id)
            except Exception:
                pass
        return _get_name(sym.Family)
    except Exception:
        return None


def set_grid_vertical_extents(grids, min_z_ft, max_z_ft, margin_ft=3.0):
    """Stretch 3D vertical extents of Grids so they physically intersect ALL Levels (incl. below grade)."""
    bot = float(min_z_ft) - float(margin_ft)
    top = float(max_z_ft) + float(margin_ft)
    updated = 0
    for g in (grids or []):
        try:
            g.SetVerticalExtents(bot, top)
            updated += 1
        except Exception:
            pass
    return {"updated": updated, "min_z_ft": round(bot, 2), "max_z_ft": round(top, 2)}


def create_named_datum_grids(doc, x_grids, y_grids, extent_margin_ft=6.0, library_dir=None, min_z_ft=None, max_z_ft=None, plan_views=None):
    """Create orthogonal datum Grids with exact verbatim bubble names, Grid Head bubbles, and 3D vertical extents."""
    head_loaded = apply_grid_head_annotation(doc, library_dir) if library_dir else None
    existing_names = set()
    for g in FilteredElementCollector(doc).OfClass(Grid):
        existing_names.add(_get_name(g).strip().lower())

    x_list = sorted(list(x_grids or []), key=lambda item: float(item.get("posFt", 0.0)))
    y_list = list(y_grids or [])
    # Enforce canonical Revit plan orientation: first letter (e.g. 'A') at TOP (+Y), last letter (e.g. 'F'/'G') at BOTTOM (0)
    if len(y_list) >= 2:
        by_nm = dict((str(it.get("name") or "").strip().upper(), float(it.get("posFt", 0.0))) for it in y_list)
        alpha_keys = sorted([k for k in by_nm.keys() if k.isalpha()])
        if len(alpha_keys) >= 2 and by_nm[alpha_keys[0]] < by_nm[alpha_keys[-1]]:
            max_y = max(float(it.get("posFt", 0.0)) for it in y_list)
            y_list = [dict(it, posFt=round(max_y - float(it.get("posFt", 0.0)), 4)) for it in y_list]
    y_list = sorted(y_list, key=lambda item: float(item.get("posFt", 0.0)))
    if not x_list and not y_list:
        return {"created": 0, "skipped": 0, "names": [], "grid_head": head_loaded, "vertical_extent_ft": None, "close_bays": []}

    min_x = (float(x_list[0]["posFt"]) - extent_margin_ft) if x_list else -10.0
    max_x = (float(x_list[-1]["posFt"]) + extent_margin_ft) if x_list else 10.0
    min_y = (float(y_list[0]["posFt"]) - extent_margin_ft) if y_list else -10.0
    max_y = (float(y_list[-1]["posFt"]) + extent_margin_ft) if y_list else 10.0

    created = 0
    skipped = 0
    names = []
    created_objs = []
    close_bays = []

    for i, item in enumerate(x_list):
        if i > 0 and (float(item["posFt"]) - float(x_list[i - 1]["posFt"])) < 3.0:
            close_bays.append("X: {0}->{1}".format(x_list[i - 1]["name"], item["name"]))
        lbl = str(item.get("name", "")).strip()
        if not lbl or lbl.lower() in existing_names:
            skipped += 1
            continue
        x = float(item.get("posFt", 0.0))
        line = Line.CreateBound(XYZ(x, min_y, 0.0), XYZ(x, max_y, 0.0))
        g = Grid.Create(doc, line)
        _set_name(g, lbl)
        existing_names.add(lbl.lower())
        names.append(lbl)
        created_objs.append(g)
        created += 1

    for j, item in enumerate(y_list):
        if j > 0 and (float(item["posFt"]) - float(y_list[j - 1]["posFt"])) < 3.0:
            close_bays.append("Y: {0}->{1}".format(y_list[j - 1]["name"], item["name"]))
        lbl = str(item.get("name", "")).strip()
        if not lbl or lbl.lower() in existing_names:
            skipped += 1
            continue
        y = float(item.get("posFt", 0.0))
        line = Line.CreateBound(XYZ(min_x, y, 0.0), XYZ(max_x, y, 0.0))
        g = Grid.Create(doc, line)
        _set_name(g, lbl)
        existing_names.add(lbl.lower())
        names.append(lbl)
        created_objs.append(g)
        created += 1

    # Ensure 3D vertical extents intersect ALL Levels (including below grade!)
    v_ext = None
    if min_z_ft is not None and max_z_ft is not None and created_objs:
        v_ext = set_grid_vertical_extents(created_objs, min_z_ft, max_z_ft, margin_ft=3.0)

    # Ensure circular bubbles are shown on both ends in attached FloorPlan views
    if plan_views and created_objs:
        try:
            from Autodesk.Revit.DB import DatumEnds
            for vp in plan_views:
                for g in created_objs:
                    try:
                        if g.CanBeVisibleInView(vp):
                            g.ShowBubbleInView(DatumEnds.End0, vp)
                            g.ShowBubbleInView(DatumEnds.End1, vp)
                    except Exception:
                        pass
        except Exception:
            pass

    return {
        "created": created,
        "skipped": skipped,
        "names": names,
        "grid_head": head_loaded,
        "vertical_extent_ft": v_ext,
        "close_bays": close_bays,
    }


def run_grids_and_levels_only(doc, level_specs, x_axes_ft, y_axes_ft, named_x_grids=None, named_y_grids=None, library_dir=None):
    """Lay down named Levels and orthogonal datum Grids FIRST (before placing PDF underlays)."""
    if not HAS_REVIT:
        raise RuntimeError("Revit API is not available outside Revit.")
    tx = Transaction(doc, "Beamforge: Create Levels & Datum Grids")
    tx.Start()
    try:
        lvl_res = ensure_named_levels(doc, level_specs)
        elevs = [float(s.get("elevation_ft", 0.0)) for s in (level_specs or [])]
        min_z = min(elevs) if elevs else -20.0
        max_z = max(elevs) if elevs else 30.0
        pvs = list((lvl_res.get("views") or {}).values())
        if named_x_grids or named_y_grids:
            grid_res = create_named_datum_grids(
                doc, named_x_grids or [], named_y_grids or [],
                library_dir=library_dir, min_z_ft=min_z, max_z_ft=max_z, plan_views=pvs)
        else:
            grid_res = create_datum_grids(doc, x_axes_ft, y_axes_ft)
        tx.Commit()
    except Exception:
        if tx.HasStarted():
            tx.RollBack()
        raise
    return {
        "levels_created": lvl_res["created"],
        "levels_updated": lvl_res["updated"],
        "plan_views_created": lvl_res.get("plan_views_created", 0),
        "level_names": sorted(lvl_res["levels"].keys()),
        "grids": grid_res,
    }


def get_stack_workflow_summary():
    """One-line summary for the Beamforge pyRevit panel UI."""
    return "Workflow: Intake (PDF) -> Assign -> Grids & Levels Study -> Overlay at Corner Origin -> Validate -> Build"
