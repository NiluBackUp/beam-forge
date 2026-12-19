# -*- coding: utf-8 -*-
"""Ensures Beamforge shared parameters (BF_ID, BF_Code, BF_Floor) exist and are bound in Revit 2024."""
import os
import tempfile

try:
    from Autodesk.Revit.DB import (
        BuiltInCategory,
        BuiltInParameterGroup,
        CategorySet,
        ExternalDefinitionCreationOptions,
        InstanceBinding,
        SpecTypeId,
    )
    HAS_REVIT = True
except ImportError:
    HAS_REVIT = False


PARAM_NAMES = ("BF_ID", "BF_Code", "BF_Floor")
PARAM_GUIDS = {
    "BF_ID": "8f5c7e11-4a9b-4a3e-9a4b-100000000001",
    "BF_Code": "8f5c7e11-4a9b-4a3e-9a4b-100000000002",
    "BF_Floor": "8f5c7e11-4a9b-4a3e-9a4b-100000000003",
}


def ensure_shared_parameters(doc, data_dir=None):
    if not HAS_REVIT or doc is None:
        return False

    app = doc.Application
    sp_dir = data_dir or os.path.join(os.environ.get("LOCALAPPDATA", tempfile.gettempdir()), "Beamforge")
    if not os.path.isdir(sp_dir):
        os.makedirs(sp_dir)
    sp_path = os.path.join(sp_dir, "beamforge_shared_params.txt")
    if not os.path.isfile(sp_path):
        with open(sp_path, "w") as f:
            f.write("# Beamforge Shared Parameters\n")

    prev_sp = app.SharedParametersFilename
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
            BuiltInCategory.OST_Walls,
            BuiltInCategory.OST_Doors,
            BuiltInCategory.OST_Windows,
            BuiltInCategory.OST_StructuralColumns,
            BuiltInCategory.OST_StructuralFraming,
            BuiltInCategory.OST_StructuralFoundation,
            BuiltInCategory.OST_Floors,
            BuiltInCategory.OST_Stairs,
            BuiltInCategory.OST_Ceilings,
            BuiltInCategory.OST_Rooms,
            BuiltInCategory.OST_Furniture,
            BuiltInCategory.OST_PlumbingFixtures,
            BuiltInCategory.OST_Casework,
            BuiltInCategory.OST_SpecialityEquipment,
        ]
        for bic in target_cats:
            cat = doc.Settings.Categories.get_Item(bic)
            if cat is not None and cat.AllowsBoundParameters:
                cat_set.Insert(cat)

        binding = app.Create.NewInstanceBinding(cat_set)
        for name in PARAM_NAMES:
            defn = group.Definitions.get_Item(name)
            if defn is None:
                opts = ExternalDefinitionCreationOptions(name, SpecTypeId.String.Text)
                opts.Visible = True
                defn = group.Definitions.Create(opts)
            if not doc.ParameterBindings.Contains(defn):
                doc.ParameterBindings.Insert(defn, binding, BuiltInParameterGroup.PG_IDENTITY_DATA)
        return True
    finally:
        if prev_sp:
            app.SharedParametersFilename = prev_sp


def tag_element(elem, bf_id, bf_code, bf_floor):
    if elem is None:
        return
    for pname, val in (("BF_ID", bf_id), ("BF_Code", bf_code), ("BF_Floor", bf_floor)):
        p = elem.LookupParameter(pname)
        if p and not p.IsReadOnly:
            p.Set(str(val or ""))
