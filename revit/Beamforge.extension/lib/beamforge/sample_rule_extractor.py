# -*- coding: utf-8 -*-
"""
Read-only rule extractor for studying a reference Revit document.
STRICT SAFETY:
  - Opens NO Transactions and mutates NOTHING.
  - Captures NO XY coordinates, NO world positions, NO element IDs, NO UniqueIds.
  - Extracts ONLY general schema knowledge: category -> familyName -> typeNames,
    host category rule, relative elevation offset summary (above host level),
    and material names.
"""
import json
import os
import time

from beamforge import family_loader

try:
    from Autodesk.Revit.DB import (
        BuiltInCategory,
        BuiltInParameter,
        ElementId,
        FamilyInstance,
        FilteredElementCollector,
        Material,
        Toposolid,
    )
    HAS_REVIT = True
except Exception:
    try:
        from Autodesk.Revit.DB import (
            BuiltInCategory,
            BuiltInParameter,
            ElementId,
            FamilyInstance,
            FilteredElementCollector,
            Material,
        )
        Toposolid = None
        HAS_REVIT = True
    except Exception:
        HAS_REVIT = False


TARGET_CATEGORIES = [
    ("Planting", "OST_Planting"),
    ("Site", "OST_Site"),
    ("Entourage", "OST_Entourage"),
    ("SpecialityEquipment", "OST_SpecialityEquipment"),
    ("LightingFixtures", "OST_LightingFixtures"),
    ("CurtainPanels", "OST_CurtainWallPanels"),
    ("CurtainWalls", "OST_Walls"),
    ("Railings", "OST_StairsRailing"),
    ("Roofs", "OST_Roofs"),
    ("Floors", "OST_Floors"),
    ("Windows", "OST_Windows"),
    ("Doors", "OST_Doors"),
    ("Furniture", "OST_Furniture"),
    ("PlumbingFixtures", "OST_PlumbingFixtures"),
    ("Casework", "OST_Casework"),
    ("GenericModel", "OST_GenericModel"),
]


def _host_rule_for(el):
    try:
        host = getattr(el, "Host", None)
        if host is not None and host.Category is not None:
            return family_loader.get_element_name(host.Category)
        if getattr(el, "HostFace", None) is not None:
            return "FaceHosted"
    except Exception:
        pass
    try:
        lvl_p = el.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM)
        if lvl_p is not None and lvl_p.HasValue:
            return "LevelHosted"
    except Exception:
        pass
    try:
        sched_lvl = el.get_Parameter(BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM)
        if sched_lvl is not None and sched_lvl.HasValue:
            return "LevelHosted"
    except Exception:
        pass
    return "UnHostedOrDatum"


def _relative_offset_ft(el):
    for bip in (
        BuiltInParameter.INSTANCE_ELEVATION_PARAM,
        BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM,
        BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM,
        BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM,
    ):
        try:
            p = el.get_Parameter(bip)
            if p is not None and p.HasValue:
                return round(float(p.AsDouble()), 2)
        except Exception:
            pass
    return None


def _clean_text(val):
    if val is None:
        return ""
    try:
        return u"{0}".format(val).encode("ascii", "ignore").decode("ascii").strip()
    except Exception:
        try:
            return str(val).decode("latin-1", "ignore").encode("ascii", "ignore").decode("ascii").strip()
        except Exception:
            return ""


def _material_names(doc, el):
    names = set()
    try:
        mat_ids = el.GetMaterialIds(False)
        for mid in mat_ids:
            m = doc.GetElement(mid)
            if m is not None:
                nm = _clean_text(family_loader.get_element_name(m))
                if nm:
                    names.add(nm)
    except Exception:
        pass
    return sorted(names)[:8]


def extract_general_rules(doc, output_path=None):
    """Extract strictly general family/type/host/offset/material rules (NO coordinates!)."""
    if not HAS_REVIT or doc is None:
        return {"ok": False, "error": "No active Revit document."}

    catalog = {}
    has_toposolid = False
    has_property_lines = False
    try:
        if Toposolid is not None:
            has_toposolid = len(list(FilteredElementCollector(doc).OfClass(Toposolid))) > 0
    except Exception:
        pass
    try:
        prop_cnt = len(list(FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_SiteProperty).WhereElementIsNotElementType()))
        has_property_lines = prop_cnt > 0
    except Exception:
        pass

    for label, bic_name in TARGET_CATEGORIES:
        bic = getattr(BuiltInCategory, bic_name, None)
        if bic is None:
            continue
        cat_map = {}
        try:
            elems = list(FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType())
        except Exception:
            continue

        for el in elems:
            try:
                fam_name = ""
                type_name = ""
                tid = el.GetTypeId()
                if tid is not None and tid != ElementId.InvalidElementId:
                    sym = doc.GetElement(tid)
                    if sym is not None:
                        type_name = _clean_text(family_loader.get_element_name(sym))
                        fam_p = sym.get_Parameter(BuiltInParameter.ALL_MODEL_FAMILY_NAME)
                        if fam_p is not None and fam_p.HasValue:
                            fam_name = _clean_text(fam_p.AsString())
                if not fam_name:
                    fam_name = label
                if not type_name:
                    continue

                entry = cat_map.get(fam_name)
                if entry is None:
                    entry = {
                        "typeNames": set(),
                        "hostRules": set(),
                        "relativeOffsetsFt": [],
                        "materials": set(),
                        "sampleCount": 0,
                    }
                    cat_map[fam_name] = entry
                entry["typeNames"].add(type_name)
                entry["hostRules"].add(_host_rule_for(el))
                off = _relative_offset_ft(el)
                if off is not None:
                    entry["relativeOffsetsFt"].append(off)
                for mn in _material_names(doc, el):
                    entry["materials"].add(mn)
                entry["sampleCount"] += 1
            except Exception:
                pass

        if cat_map:
            clean_cat = {}
            for fk in sorted(cat_map.keys()):
                ev = cat_map[fk]
                offs = sorted(ev["relativeOffsetsFt"])
                off_summary = None
                if offs:
                    off_summary = {
                        "minFt": offs[0],
                        "medianFt": offs[len(offs) // 2],
                        "maxFt": offs[-1],
                    }
                clean_cat[fk] = {
                    "typeNames": sorted(ev["typeNames"]),
                    "hostRules": sorted(ev["hostRules"]),
                    "relativeOffsetSummaryFt": off_summary,
                    "materials": sorted(ev["materials"])[:12],
                    "countInReference": ev["sampleCount"],
                }
            catalog[label] = clean_cat

    result = {
        "ok": True,
        "schemaVersion": "1.0-general-rules-only",
        "extractedUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
        "safetyGuarantee": "Read-only extraction. Zero XY coordinates, zero world positions, zero references to specific instances.",
        "capabilities": {
            "hasToposolid": has_toposolid,
            "hasPropertyLines": has_property_lines,
        },
        "categories": catalog,
    }

    if output_path:
        try:
            parent = os.path.dirname(output_path)
            if parent and not os.path.isdir(parent):
                os.makedirs(parent)
            with open(output_path, "w") as f:
                json.dump(result, f, indent=2)
        except Exception as ex:
            result["writeWarning"] = str(ex)

    return result
