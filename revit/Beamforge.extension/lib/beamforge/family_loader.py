# -*- coding: utf-8 -*-
"""Loads curated SHA-256 verified families from config/families.json into Revit 2024."""
import hashlib
import json
import os

try:
    from Autodesk.Revit.DB import BuiltInParameter, Family, FamilySymbol, FilteredElementCollector, IFamilyLoadOptions
    HAS_REVIT = True
except ImportError:
    HAS_REVIT = False


if HAS_REVIT:
    class BeamforgeFamilyLoadOptions(IFamilyLoadOptions):
        def OnFamilyFound(self, familyInUse, overwriteParameterValues):
            overwriteParameterValues = False
            return True

        def OnSharedFamilyFound(self, sharedFamily, familyInUse, source, overwriteParameterValues):
            overwriteParameterValues = False
            return True


def verify_sha256(path, expected):
    if not os.path.isfile(path) or not expected:
        return False
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(65536)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest().lower() == expected.lower()


def load_manifest(env):
    manifest_path = env.get("FAMILY_MANIFEST_PATH", "config/families.json")
    if not os.path.isabs(manifest_path):
        manifest_path = os.path.join(env["BEAMFORGE_ROOT"], manifest_path)
    with open(manifest_path, "r") as f:
        return json.load(f)


def resolve_cached_rfa(env, family_entry):
    rel = family_entry["rfaPath"].replace("/", os.sep)
    cache_dir = env.get("FAMILY_CACHE_DIR") or os.path.join(
        env.get("BEAMFORGE_DATA_DIR") or os.path.join(os.environ.get("LOCALAPPDATA", ""), "Beamforge"),
        "family-cache",
    )
    cached = os.path.join(cache_dir, rel)
    if os.path.isfile(cached) and verify_sha256(cached, family_entry.get("rfaSha256", "")):
        return cached

    local_repo = os.path.join(env["BEAMFORGE_ROOT"], rel)
    if os.path.isfile(local_repo) and verify_sha256(local_repo, family_entry.get("rfaSha256", "")):
        return local_repo
    return None


def find_or_load_symbol(doc, env, bf_code, family_name, type_name, width_in=None, height_in=None):
    if not HAS_REVIT:
        return None

    # 1. Check already loaded symbols in document
    symbols = list(FilteredElementCollector(doc).OfClass(FamilySymbol))
    for sym in symbols:
        if sym.FamilyName == family_name and (not type_name or sym.Name == type_name):
            if not sym.IsActive:
                sym.Activate()
                doc.Regenerate()
            return sym

    # 2. Try loading from curated family manifest cache
    manifest = load_manifest(env)
    entry = None
    for fam in manifest.get("families", []):
        if fam.get("code", "").upper() == (bf_code or "").upper() or fam.get("familyName") == family_name:
            entry = fam
            break

    if entry:
        rfa_path = resolve_cached_rfa(env, entry)
        if rfa_path:
            loaded_fam = None
            target_type = type_name or entry.get("defaultTypeName")
            ok = False
            if target_type:
                try:
                    sym_ref = doc.LoadFamilySymbol(rfa_path, target_type, BeamforgeFamilyLoadOptions())
                    ok = bool(sym_ref)
                except Exception:
                    ok = False
            if not ok:
                doc.LoadFamily(rfa_path, BeamforgeFamilyLoadOptions())

            symbols = list(FilteredElementCollector(doc).OfClass(FamilySymbol))
            for sym in symbols:
                if sym.FamilyName == entry["familyName"]:
                    if target_type and sym.Name == target_type:
                        if not sym.IsActive:
                            sym.Activate()
                            doc.Regenerate()
                        return sym
                    loaded_fam = sym
            if loaded_fam is not None:
                if width_in or height_in:
                    dup_name = type_name or "{0}x{1}".format(int(width_in or 36), int(height_in or 84))
                    dup = loaded_fam.Duplicate(dup_name)
                    if width_in:
                        p = dup.get_Parameter(BuiltInParameter.DOOR_WIDTH) or dup.LookupParameter("Width")
                        if p and not p.IsReadOnly:
                            p.Set(float(width_in) / 12.0)
                    if height_in:
                        p = dup.get_Parameter(BuiltInParameter.DOOR_HEIGHT) or dup.LookupParameter("Height")
                        if p and not p.IsReadOnly:
                            p.Set(float(height_in) / 12.0)
                    if not dup.IsActive:
                        dup.Activate()
                        doc.Regenerate()
                    return dup
                if not loaded_fam.IsActive:
                    loaded_fam.Activate()
                    doc.Regenerate()
                return loaded_fam

    return None
