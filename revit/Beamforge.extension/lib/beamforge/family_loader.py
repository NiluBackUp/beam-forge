# -*- coding: utf-8 -*-
"""Loads curated SHA-256 verified families from config/families.json into Revit 2024."""
import hashlib
import json
import os
import re

try:
    _STR_TYPES = (basestring,)
except NameError:
    _STR_TYPES = (str,)

try:
    import clr
    from Autodesk.Revit.DB import (
        BuiltInCategory,
        BuiltInParameter,
        Element,
        Family,
        FamilySource,
        FamilySymbol,
        FilteredElementCollector,
        IFamilyLoadOptions,
        StorageType,
    )
    HAS_REVIT = True
except ImportError:
    clr = None
    HAS_REVIT = False


_INVALID_REVIT_NAME_RE = re.compile(r'[\\:\{\}\[\]\|;<>?\`~]')
_MANIFEST_CACHE = {}

CATEGORY_TO_BIC = {
    "column": ("OST_StructuralColumns",),
    "beam": ("OST_StructuralFraming",),
    "door": ("OST_Doors",),
    "window": ("OST_Windows",),
    "footing": ("OST_StructuralFoundation",),
    "furniture": ("OST_Furniture", "OST_FurnitureSystems", "OST_Casework", "OST_GenericModel"),
    "fixture": ("OST_PlumbingFixtures", "OST_SpecialityEquipment", "OST_Casework", "OST_GenericModel"),
    "tag_door": ("OST_DoorTags",),
    "tag_window": ("OST_WindowTags",),
    "tag_wall": ("OST_WallTags",),
    "tag_column": ("OST_StructuralColumnTags",),
    "tag_room": ("OST_RoomTags",),
}

CODE_TO_CATEGORY = {
    "COL": "column",
    "COL-WOOD": "column",
    "BM": "beam",
    "BM-WOOD": "beam",
    "D1": "door",
    "D2": "door",
    "D3": "door",
    "D-GAR": "door",
    "W1": "window",
    "W2": "window",
    "W3": "window",
    "FTG": "footing",
    "TAG-DOOR": "tag_door",
    "TAG-WINDOW": "tag_window",
    "TAG-WALL": "tag_wall",
    "TAG-COL": "tag_column",
    "ROOM-TAG": "tag_room",
    "TAG-ROOM": "tag_room",
}

DIMENSION_SPECS = {
    "column": {
        "width": (("STRUCTURAL_SECTION_COMMON_WIDTH", "FAMILY_WIDTH_PARAM"), ("b", "Width", "Nominal Width", "BF_Width")),
        "depth": (("STRUCTURAL_SECTION_COMMON_HEIGHT", "FAMILY_HEIGHT_PARAM"), ("h", "d", "Depth", "Nominal Depth", "BF_Depth")),
    },
    "beam": {
        "width": (("STRUCTURAL_SECTION_COMMON_WIDTH", "FAMILY_WIDTH_PARAM"), ("b", "Width", "Nominal Width")),
        "depth": (("STRUCTURAL_SECTION_COMMON_HEIGHT", "FAMILY_HEIGHT_PARAM"), ("h", "d", "Depth", "Height", "Nominal Depth")),
    },
    "door": {
        "width": (("DOOR_WIDTH", "FAMILY_WIDTH_PARAM"), ("Width", "Rough Width", "Nominal Width")),
        "height": (("DOOR_HEIGHT", "FAMILY_HEIGHT_PARAM"), ("Height", "Rough Height", "Nominal Height")),
    },
    "window": {
        "width": (("WINDOW_WIDTH", "FAMILY_WIDTH_PARAM"), ("Width", "Rough Width", "Nominal Width")),
        "height": (("WINDOW_HEIGHT", "FAMILY_HEIGHT_PARAM"), ("Height", "Rough Height", "Nominal Height")),
    },
    "footing": {
        "width": (("STRUCTURAL_FOUNDATION_WIDTH", "FAMILY_WIDTH_PARAM"), ("Width", "b")),
        "depth": (("STRUCTURAL_FOUNDATION_LENGTH", "FAMILY_HEIGHT_PARAM"), ("Length", "h", "Depth")),
    },
}


if HAS_REVIT:
    class BeamforgeFamilyLoadOptions(IFamilyLoadOptions):
        def OnFamilyFound(self, familyInUse, overwriteParameterValues):
            try:
                overwriteParameterValues.Value = False
            except Exception:
                pass
            return True

        def OnSharedFamilyFound(self, sharedFamily, familyInUse, source, overwriteParameterValues):
            try:
                source.Value = FamilySource.Family
            except Exception:
                pass
            try:
                overwriteParameterValues.Value = False
            except Exception:
                pass
            return True


def to_text(val):
    if val is None:
        return ""
    if isinstance(val, _STR_TYPES):
        return val
    try:
        return str(val)
    except Exception:
        return repr(val)


def get_element_id_int(elem_id):
    if elem_id is None:
        return None
    if hasattr(elem_id, "Value"):
        return int(elem_id.Value)
    return int(elem_id.IntegerValue)


def get_element_name(elem):
    """IronPython 2.7 + Revit 2024 safe Element/ElementType/Category name reader."""
    if elem is None:
        return ""
    if HAS_REVIT and hasattr(elem, "get_Parameter"):
        for bip_name in ("SYMBOL_NAME_PARAM", "ALL_MODEL_TYPE_NAME", "DATUM_TEXT", "ROOM_NAME"):
            bip = getattr(BuiltInParameter, bip_name, None)
            if bip is None:
                continue
            try:
                p = elem.get_Parameter(bip)
                if p is not None and p.HasValue:
                    val = p.AsString()
                    if val:
                        return val
            except Exception:
                pass
    if HAS_REVIT and isinstance(elem, Element):
        try:
            val = Element.Name.__get__(elem)
            if val:
                return val
        except Exception:
            pass
    try:
        val = getattr(elem, "Name", None)
        if val:
            return val
    except Exception:
        pass
    return ""


def set_element_name(elem, name):
    """IronPython 2.7 + Revit 2024 safe Element name writer."""
    if elem is None or name is None:
        return False
    text = sanitize_revit_name(to_text(name))
    if not text:
        return False
    if HAS_REVIT and isinstance(elem, Element):
        try:
            Element.Name.__set__(elem, text)
            return True
        except Exception:
            pass
    if HAS_REVIT and hasattr(elem, "get_Parameter"):
        for bip_name in ("DATUM_TEXT", "ROOM_NAME", "SYMBOL_NAME_PARAM", "ALL_MODEL_TYPE_NAME"):
            bip = getattr(BuiltInParameter, bip_name, None)
            if bip is None:
                continue
            try:
                p = elem.get_Parameter(bip)
                if p is not None and not p.IsReadOnly:
                    p.Set(text)
                    return True
            except Exception:
                pass
    try:
        elem.Name = text
        return True
    except Exception:
        pass
    return False


def get_family_name(sym):
    """IronPython 2.7 + Revit 2024 safe FamilySymbol family name reader."""
    if sym is None:
        return ""
    if HAS_REVIT and hasattr(sym, "get_Parameter"):
        bip = getattr(BuiltInParameter, "SYMBOL_FAMILY_NAME_PARAM", None)
        if bip is not None:
            try:
                p = sym.get_Parameter(bip)
                if p is not None and p.HasValue:
                    val = p.AsString()
                    if val:
                        return val
            except Exception:
                pass
    try:
        val = getattr(sym, "FamilyName", None)
        if val:
            return val
    except Exception:
        pass
    try:
        fam = getattr(sym, "Family", None)
        if fam is not None:
            val = get_element_name(fam)
            if val:
                return val
    except Exception:
        pass
    return ""


def sanitize_revit_name(name):
    if not name:
        return ""
    return _INVALID_REVIT_NAME_RE.sub("-", to_text(name)).strip()


def verify_sha256(path, expected):
    if not path or not os.path.isfile(path) or not expected:
        return False
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while True:
            chunk = f.read(65536)
            if not chunk:
                break
            h.update(chunk)
    return h.hexdigest().lower() == expected.lower()


def _candidate_base_dirs(env):
    env = env or {}
    dirs = []
    seen = set()

    def _add(p):
        if not p:
            return
        norm = os.path.normcase(os.path.abspath(p))
        if norm not in seen:
            seen.add(norm)
            dirs.append(p)

    _add(env.get("REVIT_LIBRARY_DIR"))
    if env.get("REVIT_LIBRARY_DIR"):
        lib_parent = os.path.dirname(os.path.abspath(env["REVIT_LIBRARY_DIR"]))
        if lib_parent:
            _add(lib_parent)
    _add(env.get("BEAMFORGE_ROOT"))
    _add(env.get("BEAMFORGE_DATA_DIR"))
    local_app = os.environ.get("LOCALAPPDATA", "")
    if local_app:
        _add(os.path.join(local_app, "Beamforge"))
    cur = os.path.dirname(os.path.abspath(__file__))
    for _ in range(8):
        if os.path.isfile(os.path.join(cur, "config", "families.json")):
            _add(cur)
            break
        parent = os.path.dirname(cur)
        if parent == cur:
            break
        cur = parent
    return dirs


def load_manifest(env):
    env = env or {}
    manifest_rel = env.get("FAMILY_MANIFEST_PATH", "config/families.json")
    candidates = []
    if os.path.isabs(manifest_rel):
        candidates.append(manifest_rel)
    else:
        rel_norm = manifest_rel.replace("/", os.sep)
        for base in _candidate_base_dirs(env):
            candidates.append(os.path.join(base, rel_norm))

    for path in candidates:
        if os.path.isfile(path):
            mtime = os.path.getmtime(path)
            cached = _MANIFEST_CACHE.get(path)
            if cached and cached[0] == mtime:
                return cached[1]
            with open(path, "r") as f:
                data = json.load(f)
            _MANIFEST_CACHE[path] = (mtime, data)
            return data
    return {}


def resolve_cached_rfa(env, family_entry, diag_out=None):
    env = env or {}
    rel = family_entry["rfaPath"].replace("/", os.sep)
    expected_sha = family_entry.get("rfaSha256", "")

    cache_dirs = []
    seen = set()

    def _add(p):
        if not p:
            return
        norm = os.path.normcase(os.path.abspath(p))
        if norm not in seen:
            seen.add(norm)
            cache_dirs.append(p)

    _add(env.get("FAMILY_CACHE_DIR"))
    if env.get("REVIT_LIBRARY_DIR"):
        _add(env["REVIT_LIBRARY_DIR"])
        lib_parent = os.path.dirname(os.path.abspath(env["REVIT_LIBRARY_DIR"]))
        if lib_parent:
            _add(lib_parent)
    if env.get("BEAMFORGE_DATA_DIR"):
        _add(os.path.join(env["BEAMFORGE_DATA_DIR"], "family-cache"))
    local_app = os.environ.get("LOCALAPPDATA", "")
    if local_app:
        _add(os.path.join(local_app, "Beamforge", "family-cache"))
    if env.get("BEAMFORGE_ROOT"):
        _add(os.path.join(env["BEAMFORGE_ROOT"], "family-cache"))
        _add(env["BEAMFORGE_ROOT"])
    for base in _candidate_base_dirs(env):
        _add(os.path.join(base, "family-cache"))
        _add(base)

    checked = []
    mismatches = []
    for base in cache_dirs:
        candidate = os.path.join(base, rel)
        checked.append(candidate)
        if os.path.isfile(candidate):
            if verify_sha256(candidate, expected_sha):
                return candidate
            mismatches.append(candidate)

    if diag_out is not None:
        if mismatches:
            diag_out.append("SHA-256 verification failed for RFA: {0}".format(mismatches[0]))
        else:
            diag_out.append("RFA not found in cache for '{0}' (checked {1} locations; expected relative path '{2}').".format(
                family_entry.get("familyName", family_entry.get("code", "")), len(checked), rel))
    return None


def _activate_symbol(doc, sym):
    if sym is None:
        return None
    if not sym.IsActive:
        sym.Activate()
        doc.Regenerate()
    return sym


def _infer_category(bf_code, category=None):
    if category:
        return category.lower()
    code_up = (bf_code or "").upper()
    if code_up in CODE_TO_CATEGORY:
        return CODE_TO_CATEGORY[code_up]
    if code_up.startswith("COL"):
        return "column"
    if code_up.startswith("BM"):
        return "beam"
    if code_up.startswith("D"):
        return "door"
    if code_up.startswith("W"):
        return "window"
    if code_up.startswith("FTG"):
        return "footing"
    return None


def _set_param_inches(sym, bip_names, param_names, value_in):
    if sym is None or value_in is None:
        return False
    try:
        ft_val = float(value_in) / 12.0
    except Exception:
        return False
    if ft_val <= 0.0:
        return False

    for bip_name in bip_names:
        bip = getattr(BuiltInParameter, bip_name, None)
        if bip is None:
            continue
        try:
            p = sym.get_Parameter(bip)
            if p is not None and not p.IsReadOnly and p.StorageType == StorageType.Double:
                p.Set(ft_val)
                return True
        except Exception:
            pass

    for pname in param_names:
        try:
            p = sym.LookupParameter(pname)
            if p is not None and not p.IsReadOnly and p.StorageType == StorageType.Double:
                p.Set(ft_val)
                return True
        except Exception:
            pass
    return False


def _apply_dimensions(sym, cat, width_in=None, height_in=None, depth_in=None):
    spec = DIMENSION_SPECS.get(cat or "")
    if not spec:
        if width_in is not None:
            _set_param_inches(sym, ("FAMILY_WIDTH_PARAM", "DOOR_WIDTH", "WINDOW_WIDTH"), ("b", "Width"), width_in)
        if height_in is not None:
            _set_param_inches(sym, ("FAMILY_HEIGHT_PARAM", "DOOR_HEIGHT", "WINDOW_HEIGHT"), ("Height", "h", "Depth"), height_in)
        if depth_in is not None:
            _set_param_inches(sym, ("FAMILY_HEIGHT_PARAM",), ("h", "d", "Depth", "Length"), depth_in)
        return

    if width_in is not None and "width" in spec:
        bips, names = spec["width"]
        _set_param_inches(sym, bips, names, width_in)

    if "depth" in spec:
        d_val = depth_in if depth_in is not None else height_in
        if d_val is not None:
            bips, names = spec["depth"]
            _set_param_inches(sym, bips, names, d_val)
    elif height_in is not None and "height" in spec:
        bips, names = spec["height"]
        _set_param_inches(sym, bips, names, height_in)


def _find_symbols_for_family(doc, family_obj, family_name):
    result = []
    if family_obj is not None:
        try:
            for sid in family_obj.GetFamilySymbolIds():
                s = doc.GetElement(sid)
                if s is not None:
                    result.append(s)
        except Exception:
            pass
    if result:
        return result
    target_low = (family_name or "").lower()
    if not target_low:
        return result
    for sym in FilteredElementCollector(doc).OfClass(FamilySymbol):
        if get_family_name(sym).lower() == target_low:
            result.append(sym)
    return result


def _duplicate_or_reuse_symbol(doc, symbols, target_type, cat, width_in, height_in, depth_in, diag_out):
    if not symbols:
        return None
    target_clean = sanitize_revit_name(target_type) if target_type else ""
    target_low = target_clean.lower()

    if target_low:
        for sym in symbols:
            if get_element_name(sym).lower() == target_low:
                return _activate_symbol(doc, sym)

    base_sym = symbols[0]
    has_dims = (width_in is not None) or (height_in is not None) or (depth_in is not None)
    if target_clean or has_dims:
        if target_clean:
            dup_name = target_clean
        else:
            d1 = width_in if width_in is not None else 0
            d2 = depth_in if depth_in is not None else (height_in if height_in is not None else 0)
            dup_name = "BF-{0}-{1:g}x{2:g}".format((cat or "EL").upper(), float(d1), float(d2))

        dup_low = dup_name.lower()
        for sym in symbols:
            if get_element_name(sym).lower() == dup_low:
                return _activate_symbol(doc, sym)

        try:
            dup = base_sym.Duplicate(dup_name)
            _apply_dimensions(dup, cat, width_in=width_in, height_in=height_in, depth_in=depth_in)
            try:
                p_tm = dup.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)
                if p_tm is not None and not p_tm.IsReadOnly:
                    p_tm.Set(str(dup_name))
            except Exception:
                pass
            return _activate_symbol(doc, dup)
        except Exception as ex:
            if diag_out is not None:
                diag_out.append("Duplicate('{0}') failed: {1}".format(dup_name, to_text(ex)))

    return _activate_symbol(doc, base_sym)


def _find_category_fallback_symbols(doc, cat):
    bic_names = CATEGORY_TO_BIC.get(cat or "", ())
    for bic_name in bic_names:
        bic = getattr(BuiltInCategory, bic_name, None)
        if bic is None:
            continue
        try:
            syms = list(FilteredElementCollector(doc).OfClass(FamilySymbol).OfCategory(bic))
            if syms:
                return syms
        except Exception:
            pass
    return []


def _find_loaded_match(doc, family_name, type_name):
    fam_low = (family_name or "").lower()
    typ_low = (type_name or "").lower()
    if not fam_low and not typ_low:
        return None
    symbols = list(FilteredElementCollector(doc).OfClass(FamilySymbol))
    if fam_low:
        fam_matches = [s for s in symbols if get_family_name(s).lower() == fam_low]
        if fam_matches:
            if typ_low:
                for s in fam_matches:
                    if get_element_name(s).lower() == typ_low:
                        return s
                return None
            return fam_matches[0]
    return None


def _load_rfa_symbols(doc, rfa_path, target_type, fam_name_hint, diag_out):
    opts = BeamforgeFamilyLoadOptions()

    # If a specific type is requested, try LoadFamilySymbol with explicit clr.Reference[FamilySymbol]
    if target_type:
        try:
            sym_ref = clr.Reference[FamilySymbol]()
            ok = doc.LoadFamilySymbol(rfa_path, target_type, opts, sym_ref)
            if ok and sym_ref.Value is not None:
                return None, [sym_ref.Value]
        except Exception as ex:
            if diag_out is not None:
                diag_out.append("LoadFamilySymbol('{0}', '{1}') failed: {2}".format(
                    os.path.basename(rfa_path), target_type, to_text(ex)))

    # Otherwise load the full family with explicit clr.Reference[Family]
    loaded_fam = None
    load_ok = False
    try:
        fam_ref = clr.Reference[Family]()
        load_ok = bool(doc.LoadFamily(rfa_path, opts, fam_ref))
        loaded_fam = fam_ref.Value
    except Exception as ex:
        if diag_out is not None:
            diag_out.append("LoadFamily with options failed for '{0}': {1}".format(
                os.path.basename(rfa_path), to_text(ex)))
        try:
            fam_ref = clr.Reference[Family]()
            load_ok = bool(doc.LoadFamily(rfa_path, fam_ref))
            loaded_fam = fam_ref.Value
        except Exception as ex2:
            if diag_out is not None:
                diag_out.append("LoadFamily('{0}') failed: {1}".format(
                    os.path.basename(rfa_path), to_text(ex2)))

    syms = _find_symbols_for_family(doc, loaded_fam, fam_name_hint)
    if not syms and not load_ok and diag_out is not None:
        diag_out.append("Revit returned False loading '{0}'.".format(rfa_path))
    return loaded_fam, syms


def resolve_sample_family_rfa(env, family_name, bf_code=None, category=None):
    """Search SAMPLE_FAMILY_DIR (or curated cache subdirs) for an exported Phase 2 .rfa matching family_name."""
    env = env or {}
    sdir = env.get("SAMPLE_FAMILY_DIR") or os.environ.get("SAMPLE_FAMILY_DIR") or ""
    if not sdir or not os.path.isdir(sdir):
        return None
    queries = []
    for raw in (family_name, bf_code):
        if raw:
            toks = [t for t in re.split(r'[^a-z0-9]+', raw.lower()) if len(t) >= 3 and t not in ("fur", "fix", "tag", "commercial", "standard")]
            if toks:
                queries.append(toks)
    if not queries:
        return None
    rfa_files = []
    try:
        for fn in os.listdir(sdir):
            if fn.lower().endswith(".rfa"):
                rfa_files.append((fn, fn.lower(), os.path.join(sdir, fn)))
    except Exception:
        return None
    best_path = None
    best_score = 0
    fam_low = (family_name or "").lower()
    for fn, fn_low, fullp in rfa_files:
        score = 0
        if fam_low and fam_low in fn_low:
            score += 100
        for toks in queries:
            hits = sum(1 for t in toks if t in fn_low)
            score += hits * 15
        if score > best_score:
            best_score = score
            best_path = fullp
    return best_path if best_score >= 15 else None


def find_or_load_symbol(doc, env, bf_code, family_name, type_name, width_in=None, height_in=None,
                        depth_in=None, category=None, diag_out=None):
    if not HAS_REVIT:
        if diag_out is not None:
            diag_out.append("Revit API imports unavailable in family_loader.")
        return None
    if doc is None:
        if diag_out is not None:
            diag_out.append("No active Revit document.")
        return None

    cat = _infer_category(bf_code, category)
    code_up = (bf_code or "").upper()
    manifest = {}
    entry = None
    try:
        manifest = load_manifest(env)
        for fam in manifest.get("families", []):
            if fam.get("code", "").upper() == code_up:
                entry = fam
                break
        if entry is None and family_name:
            fam_low = family_name.lower()
            for fam in manifest.get("families", []):
                if (fam.get("familyName") or "").lower() == fam_low:
                    entry = fam
                    break
    except Exception as ex:
        if diag_out is not None:
            diag_out.append("Failed to read family manifest: {0}".format(to_text(ex)))

    effective_fam_name = family_name or (entry.get("familyName") if entry else "")
    effective_type = type_name or (entry.get("defaultTypeName") if entry else "")

    # 1. Exact check of already-loaded symbols matching requested family + type
    exact = _find_loaded_match(doc, effective_fam_name, effective_type)
    if exact is not None:
        return _activate_symbol(doc, exact)

    # 1b. If the family is already loaded in the document, duplicate/reuse its symbols without disk I/O
    if effective_fam_name:
        existing_fam_syms = _find_symbols_for_family(doc, None, effective_fam_name)
        if existing_fam_syms:
            sym = _duplicate_or_reuse_symbol(
                doc, existing_fam_syms, effective_type, cat, width_in, height_in, depth_in, diag_out)
            if sym is not None:
                return sym

    # 2. Load from curated SHA-256 verified family cache
    if entry:
        rfa_path = resolve_cached_rfa(env, entry, diag_out=diag_out)
        if rfa_path:
            _, loaded_syms = _load_rfa_symbols(doc, rfa_path, effective_type, entry.get("familyName") or effective_fam_name, diag_out)
            if loaded_syms:
                sym = _duplicate_or_reuse_symbol(
                    doc, loaded_syms, effective_type, cat, width_in, height_in, depth_in, diag_out)
                if sym is not None:
                    return sym
    elif diag_out is not None:
        diag_out.append("No manifest entry for bfCode='{0}', family='{1}'.".format(bf_code or "", family_name or ""))

    # 2b. Search SAMPLE_FAMILY_DIR for user-exported Phase 2 architectural/fixture/tag .rfa files
    if cat in ("furniture", "fixture", "tag_room", "tag_door", "tag_window", "tag_wall", "tag_column", "door", "window"):
        sample_rfa = resolve_sample_family_rfa(env, effective_fam_name, bf_code=bf_code, category=cat)
        if sample_rfa:
            _, loaded_syms = _load_rfa_symbols(doc, sample_rfa, effective_type, os.path.splitext(os.path.basename(sample_rfa))[0], diag_out)
            if loaded_syms:
                sym = _duplicate_or_reuse_symbol(
                    doc, loaded_syms, effective_type, cat, width_in, height_in, depth_in, diag_out)
                if sym is not None:
                    return sym

    # 3. Clean fallback to any already-loaded Revit FamilySymbol in the matching BuiltInCategory
    fallback_syms = _find_category_fallback_symbols(doc, cat)
    if fallback_syms:
        sym = _duplicate_or_reuse_symbol(
            doc, fallback_syms, effective_type, cat, width_in, height_in, depth_in, diag_out)
        if sym is not None:
            return sym

    if diag_out is not None and not diag_out:
        diag_out.append("No family symbol found or loaded for bfCode='{0}' (category='{1}', family='{2}', type='{3}').".format(
            bf_code or "", cat or "", effective_fam_name or "", effective_type or ""))
    return None
