# -*- coding: utf-8 -*-
"""Ensures Beamforge shared parameters (BF_ID, BF_Code, BF_Floor) exist and are bound in Revit 2024."""
import os
import tempfile

try:
    _STR_TYPES = (basestring,)
except NameError:
    _STR_TYPES = (str,)

try:
    from Autodesk.Revit.DB import (
        BuiltInCategory,
        BuiltInParameterGroup,
        CategorySet,
        ExternalDefinitionCreationOptions,
        SpecTypeId,
    )
    HAS_REVIT = True
except ImportError:
    HAS_REVIT = False

try:
    from Autodesk.Revit.DB import GroupTypeId
except ImportError:
    GroupTypeId = None


PARAM_NAMES = ("BF_ID", "BF_Code", "BF_Floor", "BF_FilterGroup")
PARAM_GUIDS = {
    "BF_ID": "8f5c7e11-4a9b-4a3e-9a4b-100000000001",
    "BF_Code": "8f5c7e11-4a9b-4a3e-9a4b-100000000002",
    "BF_Floor": "8f5c7e11-4a9b-4a3e-9a4b-100000000003",
    "BF_FilterGroup": "8f5c7e11-4a9b-4a3e-9a4b-100000000004",
}

_EMPTY_SP_HEADER = (
    "# This is a Revit shared parameter file.\r\n"
    "# Do not edit manually.\r\n"
    "*META\tVERSION\tMINVERSION\r\n"
    "META\t2\t1\r\n"
    "*GROUP\tID\tNAME\r\n"
    "*PARAM\tGUID\tNAME\tDATATYPE\tDATACATEGORY\tGROUP\tVISIBLE\tDESCRIPTION\tUSERMODIFIABLE\tHIDEWHENNOVALUE\r\n"
)


def _to_text(val):
    if val is None:
        return ""
    if isinstance(val, _STR_TYPES):
        return val
    try:
        return str(val)
    except Exception:
        return repr(val)


def _bound_param_names(doc):
    names = set()
    try:
        it = doc.ParameterBindings.ForwardIterator()
        it.Reset()
        while it.MoveNext():
            key = it.Key
            if key is not None:
                n = getattr(key, "Name", None)
                if n:
                    names.add(n)
    except Exception:
        pass
    return names


def _insert_binding(doc, defn, binding):
    if GroupTypeId is not None and hasattr(GroupTypeId, "IdentityData"):
        try:
            return doc.ParameterBindings.Insert(defn, binding, GroupTypeId.IdentityData)
        except Exception:
            pass
    return doc.ParameterBindings.Insert(defn, binding, BuiltInParameterGroup.PG_IDENTITY_DATA)


def ensure_shared_parameters(doc, data_dir=None):
    if not HAS_REVIT or doc is None:
        return False

    app = doc.Application
    sp_dir = data_dir or os.path.join(os.environ.get("LOCALAPPDATA", tempfile.gettempdir()), "Beamforge")
    if not os.path.isdir(sp_dir):
        os.makedirs(sp_dir)
    sp_path = os.path.join(sp_dir, "beamforge_shared_params.txt")
    if not os.path.isfile(sp_path):
        with open(sp_path, "wb") as f:
            f.write(_EMPTY_SP_HEADER.encode("utf-8"))

    prev_sp = ""
    try:
        prev_sp = app.SharedParametersFilename or ""
    except Exception:
        prev_sp = ""

    app.SharedParametersFilename = sp_path
    try:
        def_file = app.OpenSharedParameterFile()
        if def_file is None:
            return False

        group = def_file.Groups.get_Item("Beamforge")
        if group is None:
            group = def_file.Groups.Create("Beamforge")

        cat_set = CategorySet()
        target_cats = [
            BuiltInCategory.OST_Levels,
            BuiltInCategory.OST_Grids,
            BuiltInCategory.OST_Walls,
            BuiltInCategory.OST_Doors,
            BuiltInCategory.OST_Windows,
            BuiltInCategory.OST_StructuralColumns,
            BuiltInCategory.OST_StructuralFraming,
            BuiltInCategory.OST_StructuralFoundation,
            BuiltInCategory.OST_Floors,
            BuiltInCategory.OST_Roofs,
            BuiltInCategory.OST_Stairs,
            BuiltInCategory.OST_Ceilings,
            BuiltInCategory.OST_Rooms,
            BuiltInCategory.OST_Furniture,
            BuiltInCategory.OST_PlumbingFixtures,
            BuiltInCategory.OST_Casework,
            BuiltInCategory.OST_SpecialityEquipment,
        ]
        try:
            target_cats.append(BuiltInCategory.OST_StairsRailing)
        except Exception:
            pass
        try:
            target_cats.append(BuiltInCategory.OST_RevisionClouds)
        except Exception:
            pass
        try:
            target_cats.append(BuiltInCategory.OST_Toposolid)
        except Exception:
            pass
        for extra_cat_name in ("OST_Planting", "OST_Site", "OST_Entourage", "OST_GenericModel", "OST_LightingFixtures"):
            try:
                bic = getattr(BuiltInCategory, extra_cat_name, None)
                if bic is not None:
                    target_cats.append(bic)
            except Exception:
                pass
        for bic in target_cats:
            try:
                cat = doc.Settings.Categories.get_Item(bic)
                if cat is not None and cat.AllowsBoundParameters:
                    cat_set.Insert(cat)
            except Exception:
                pass

        existing_names = _bound_param_names(doc)
        binding = app.Create.NewInstanceBinding(cat_set)
        for name in PARAM_NAMES:
            if name in existing_names:
                continue
            defn = group.Definitions.get_Item(name)
            if defn is None:
                opts = ExternalDefinitionCreationOptions(name, SpecTypeId.String.Text)
                opts.Visible = True
                defn = group.Definitions.Create(opts)
            if not doc.ParameterBindings.Contains(defn):
                _insert_binding(doc, defn, binding)
        return True
    finally:
        try:
            if prev_sp:
                app.SharedParametersFilename = prev_sp
        except Exception:
            pass


def tag_element(elem, bf_id, bf_code, bf_floor, filter_group=None, mark=None):
    if elem is None:
        return
    pairs = [("BF_ID", bf_id), ("BF_Code", bf_code), ("BF_Floor", bf_floor)]
    if filter_group:
        pairs.append(("BF_FilterGroup", filter_group))
    for pname, val in pairs:
        try:
            p = elem.LookupParameter(pname)
            if p is not None and not p.IsReadOnly:
                p.Set(_to_text(val))
        except Exception:
            pass
    if mark:
        try:
            from Autodesk.Revit.DB import BuiltInParameter
            pm = elem.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)
            if pm is not None and not pm.IsReadOnly:
                pm.Set(_to_text(mark))
        except Exception:
            pass
