# -*- coding: utf-8 -*-
"""
Revit 2024 Model Builder executed inside Revit API ExternalEvent context.
Builds in named transactions per element group so one group failure never rolls back an entire floor.
"""
from beamforge import family_loader, shared_params

try:
    from Autodesk.Revit.DB import (
        BuiltInParameter,
        Ceiling,
        CurveArray,
        CurveLoop,
        ElementId,
        FamilyInstance,
        FilteredElementCollector,
        Floor,
        FloorType,
        Level,
        Line,
        LocationPoint,
        Room,
        Transaction,
        UV,
        Wall,
        WallType,
        XYZ,
    )
    from Autodesk.Revit.DB.Structure import StructuralType
    HAS_REVIT = True
except ImportError:
    HAS_REVIT = False


GROUP_CATEGORY_MAP = {
    "foundation": ("footing",),
    "columns": ("column",),
    "beams": ("beam",),
    "walls": ("wall",),
    "slabs": ("slab",),
    "openings": ("door", "window"),
    "stairs": ("stair",),
    "ceilings": ("ceiling",),
    "rooms": ("room",),
    "furniture": ("furniture", "fixture"),
}


def ensure_level(doc, name, elevation_ft):
    for lvl in FilteredElementCollector(doc).OfClass(Level):
        if lvl.Name == name:
            return lvl
    lvl = Level.Create(doc, float(elevation_ft))
    lvl.Name = name
    return lvl


def find_element_by_bf_id_or_unique_id(doc, bf_id, revit_unique_id=None):
    if revit_unique_id:
        el = doc.GetElement(revit_unique_id)
        if el is not None:
            return el
    for el in FilteredElementCollector(doc).WhereElementIsNotElementType():
        p = el.LookupParameter("BF_ID")
        if p and p.AsString() == bf_id:
            return el
    return None


def execute_job(doc, env, job):
    if not HAS_REVIT or doc is None:
        return {"ok": False, "jobId": job.get("jobId", ""), "outcomes": [], "errors": [{"group": "revit", "bfId": None, "message": "No active Revit document."}]}

    action = job.get("action", "build_floor")
    if action == "update_elements":
        return _update_elements(doc, env, job)
    if action == "delete_elements":
        return _delete_elements(doc, job)

    floor_name = job.get("floorName", "First Floor")
    level_elev = float(job.get("levelElevationFt", 0.0))
    floor_ht = float(job.get("floorHeightFt", 10.0))
    elements = job.get("elements", [])
    order = job.get("transactionOrder") or [
        "foundation", "columns", "beams", "walls", "slabs", "openings", "stairs", "ceilings", "rooms", "furniture"
    ]

    outcomes = []
    errors = []
    walls_by_bf_id = {}

    # Transaction 0: Shared parameters & Level
    t_init = Transaction(doc, "Beamforge Init: " + floor_name)
    t_init.Start()
    try:
        shared_params.ensure_shared_parameters(doc, env.get("BEAMFORGE_DATA_DIR"))
        level = ensure_level(doc, floor_name, level_elev)
        t_init.Commit()
    except Exception as ex:
        t_init.RollBack()
        return {"ok": False, "jobId": job.get("jobId", ""), "outcomes": [], "errors": [{"group": "init", "bfId": None, "message": str(ex)}]}

    for group_name in order:
        cats = GROUP_CATEGORY_MAP.get(group_name, ())
        group_elems = [e for e in elements if e.get("category") in cats]
        if not group_elems:
            continue

        tx = Transaction(doc, "Beamforge {0}: {1}".format(floor_name, group_name))
        tx.Start()
        try:
            for el in group_elems:
                bf_id = el.get("id")
                bf_code = el.get("bfCode", "")
                cat = el.get("category")
                geom = el.get("geometry") or {}
                parms = el.get("parameters") or {}
                try:
                    created = _create_single(doc, env, level, floor_name, floor_ht, el, geom, parms, walls_by_bf_id)
                    if created is not None:
                        shared_params.tag_element(created, bf_id, bf_code, floor_name)
                        if cat == "wall":
                            walls_by_bf_id[bf_id] = created
                        outcomes.append({
                            "bfId": bf_id,
                            "bfCode": bf_code,
                            "revitUniqueId": created.UniqueId,
                            "revitElementId": created.Id.IntegerValue,
                            "status": "built",
                            "message": None,
                        })
                    else:
                        errors.append({"group": group_name, "bfId": bf_id, "message": "Unsupported or missing family for " + bf_code})
                except Exception as el_ex:
                    errors.append({"group": group_name, "bfId": bf_id, "message": str(el_ex)})
            tx.Commit()
        except Exception as grp_ex:
            tx.RollBack()
            errors.append({"group": group_name, "bfId": None, "message": str(grp_ex)})

    return {
        "ok": len(errors) == 0,
        "jobId": job.get("jobId", ""),
        "outcomes": outcomes,
        "errors": errors,
    }


def _create_single(doc, env, level, floor_name, floor_ht, el, geom, parms, walls_by_bf_id):
    cat = el.get("category")
    bf_code = el.get("bfCode", "")
    fam_name = el.get("familyName", "")
    typ_name = el.get("typeName", "")
    z = float(level.Elevation)

    if cat == "wall":
        s = geom.get("startFt", {})
        e = geom.get("endFt", {})
        p1 = XYZ(float(s.get("x", 0)), float(s.get("y", 0)), z)
        p2 = XYZ(float(e.get("x", 0)), float(e.get("y", 0)), z)
        wt = _resolve_wall_type(doc, parms.get("wallType") or typ_name or bf_code)
        h = float(parms.get("heightFt", floor_ht))
        is_struct = bool(parms.get("isStructural", False))
        return Wall.Create(doc, Line.CreateBound(p1, p2), wt.Id, level.Id, h, 0.0, False, is_struct)

    if cat in ("door", "window"):
        host = walls_by_bf_id.get(geom.get("hostWallBfId")) or find_element_by_bf_id_or_unique_id(doc, geom.get("hostWallBfId"))
        if host is None:
            raise ValueError("Host wall '{0}' not found in Revit.".format(geom.get("hostWallBfId")))
        c = geom.get("centerFt", {})
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z)
        sym = family_loader.find_or_load_symbol(doc, env, bf_code, fam_name, typ_name, parms.get("widthIn"), parms.get("heightIn"))
        if sym is None:
            return None
        st = StructuralType.NonStructural
        inst = doc.Create.NewFamilyInstance(pt, sym, host, level, st)
        if cat == "window" and parms.get("sillIn") is not None:
            sill_p = inst.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)
            if sill_p and not sill_p.IsReadOnly:
                sill_p.Set(float(parms["sillIn"]) / 12.0)
        return inst

    if cat == "column":
        c = geom.get("centerFt", {})
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z)
        sym = family_loader.find_or_load_symbol(doc, env, bf_code, fam_name, typ_name, parms.get("widthIn"), parms.get("depthIn"))
        if sym is None:
            return None
        return doc.Create.NewFamilyInstance(pt, sym, level, StructuralType.Column)

    if cat == "beam":
        s = geom.get("startFt", {})
        e = geom.get("endFt", {})
        slab_in = float(parms.get("slabThicknessIn", 5.0))
        beam_z = z + floor_ht - (slab_in / 12.0)
        p1 = XYZ(float(s.get("x", 0)), float(s.get("y", 0)), beam_z)
        p2 = XYZ(float(e.get("x", 0)), float(e.get("y", 0)), beam_z)
        sym = family_loader.find_or_load_symbol(doc, env, bf_code, fam_name, typ_name, parms.get("widthIn"), parms.get("depthIn"))
        if sym is None:
            return None
        return doc.Create.NewFamilyInstance(Line.CreateBound(p1, p2), sym, level, StructuralType.Beam)

    if cat == "footing":
        c = geom.get("centerFt", {})
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z - 4.0)
        sym = family_loader.find_or_load_symbol(doc, env, bf_code, fam_name, typ_name)
        if sym is None:
            return None
        return doc.Create.NewFamilyInstance(pt, sym, level, StructuralType.Footing)

    if cat == "slab":
        pts = geom.get("polygonFt", [])
        if len(pts) < 3:
            return None
        loop = CurveLoop()
        for i in range(len(pts)):
            a = pts[i]
            b = pts[(i + 1) % len(pts)]
            loop.Append(Line.CreateBound(XYZ(float(a["x"]), float(a["y"]), z), XYZ(float(b["x"]), float(b["y"]), z)))
        ft = list(FilteredElementCollector(doc).OfClass(FloorType))[0]
        return Floor.Create(doc, [loop], ft.Id, level.Id)

    if cat == "room":
        c = geom.get("centerFt", {})
        rm = doc.Create.NewRoom(level, UV(float(c.get("x", 0)), float(c.get("y", 0))))
        if parms.get("name"):
            rm.Name = str(parms["name"])
        return rm

    if cat in ("furniture", "fixture"):
        c = geom.get("centerFt", {})
        pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z)
        sym = family_loader.find_or_load_symbol(doc, env, bf_code, fam_name, typ_name)
        if sym is None:
            return None
        return doc.Create.NewFamilyInstance(pt, sym, level, StructuralType.NonStructural)

    return None


def _resolve_wall_type(doc, target_name):
    wall_types = list(FilteredElementCollector(doc).OfClass(WallType))
    for wt in wall_types:
        if wt.Name == target_name:
            return wt
    return wall_types[0]


def _update_elements(doc, env, job):
    outcomes = []
    errors = []
    tx = Transaction(doc, "Beamforge Update Elements")
    tx.Start()
    try:
        for el in job.get("elements", []):
            bf_id = el.get("id")
            bf_code = el.get("bfCode", "")
            parms = el.get("parameters") or {}
            target = find_element_by_bf_id_or_unique_id(doc, bf_id, el.get("revitUniqueId"))
            if target is None:
                errors.append({"group": "update", "bfId": bf_id, "message": "Element not found in Revit model."})
                continue

            if parms.get("sillIn") is not None:
                sp = target.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)
                if sp and not sp.IsReadOnly:
                    sp.Set(float(parms["sillIn"]) / 12.0)

            if parms.get("widthIn") is not None or parms.get("heightIn") is not None:
                sym = family_loader.find_or_load_symbol(
                    doc, env, bf_code, el.get("familyName", ""), el.get("typeName", ""),
                    parms.get("widthIn"), parms.get("heightIn"))
                if sym is not None and hasattr(target, "Symbol"):
                    target.Symbol = sym

            outcomes.append({
                "bfId": bf_id,
                "bfCode": bf_code,
                "revitUniqueId": target.UniqueId,
                "revitElementId": target.Id.IntegerValue,
                "status": "built",
                "message": "Updated",
            })
        tx.Commit()
    except Exception as ex:
        tx.RollBack()
        errors.append({"group": "update", "bfId": None, "message": str(ex)})

    return {"ok": len(errors) == 0, "jobId": job.get("jobId", ""), "outcomes": outcomes, "errors": errors}


def _delete_elements(doc, job):
    outcomes = []
    errors = []
    tx = Transaction(doc, "Beamforge Delete Elements")
    tx.Start()
    try:
        for el in job.get("elements", []):
            bf_id = el.get("id")
            target = find_element_by_bf_id_or_unique_id(doc, bf_id, el.get("revitUniqueId"))
            if target is not None:
                doc.Delete(target.Id)
            outcomes.append({"bfId": bf_id, "bfCode": el.get("bfCode", ""), "revitUniqueId": el.get("revitUniqueId"), "revitElementId": None, "status": "deleted", "message": None})
        tx.Commit()
    except Exception as ex:
        tx.RollBack()
        errors.append({"group": "delete", "bfId": None, "message": str(ex)})
    return {"ok": len(errors) == 0, "jobId": job.get("jobId", ""), "outcomes": outcomes, "errors": errors}


def sync_elements(doc, expected_unique_ids):
    if not HAS_REVIT or doc is None:
        return {"ok": False, "found": [], "missingUniqueIds": expected_unique_ids, "error": "No active Revit document."}

    found = []
    missing = []
    for uid in expected_unique_ids:
        el = doc.GetElement(uid)
        if el is None:
            missing.append(uid)
        else:
            p_id = el.LookupParameter("BF_ID")
            p_code = el.LookupParameter("BF_Code")
            found.append({
                "bfId": p_id.AsString() if p_id else "",
                "bfCode": p_code.AsString() if p_code else "",
                "revitUniqueId": el.UniqueId,
                "revitElementId": el.Id.IntegerValue,
                "status": "built",
                "message": None,
            })
    return {"ok": True, "found": found, "missingUniqueIds": missing, "error": None}
