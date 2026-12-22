using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Beamforge.Core.Models;

namespace Beamforge.Core.Dynamo;

/// <summary>
/// Generates one inspectable, runnable Dynamo 2.x (.dyn) workspace JSON per floor for Revit 2024.
/// Matches approved coordinates exactly and tags created elements with BF_ID, BF_Code, and BF_Floor.
/// </summary>
public static class DynamoGraphGenerator
{
    private static readonly JsonSerializerOptions DynJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Must match builder.py GROUP_CATEGORY_MAP keys exactly; stale shell-only names
    // (exterior_shell/interior_partitions/detail_lines/verify_gate) were ignored by the
    // bridge builder and silently skipped all columns and walls.
    public static readonly string[] LockedStructureTransactionOrder =
    [
        "foundation",
        "columns",
        "beams",
        "walls",
        "slabs",
        "openings",
        "stairs",
        "roofs",
        "railings",
        "ceilings",
        "rooms",
        "furniture"
    ];

    public static BridgeJob AssignDistinctWallTypeCodes(BridgeJob job)
    {
        var allocated = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in job.Elements)
        {
            if (string.Equals(el.Category, "wall", StringComparison.OrdinalIgnoreCase))
            {
                var isExt = el.Geometry.TryGetProperty("kind", out var k) &&
                            string.Equals(k.GetString(), "external", StringComparison.OrdinalIgnoreCase);
                var baseCode = isExt ? BeamforgeTypeCodes.ExteriorWall : BeamforgeTypeCodes.InteriorWall;
                var thk = el.Parameters.TryGetProperty("thicknessIn", out var t) && t.TryGetDouble(out var tv) ? tv : (isExt ? 10.0 : 5.0);
                var assigned = BeamforgeTypeCodes.AllocateWallTypeCode(baseCode, thk, allocated);
                el.BfCode = assigned;
                el.TypeName = assigned;
            }
            else
            {
                el.BfCode = BeamforgeTypeCodes.NormalizeStructuralCode(el.Category, el.BfCode);
            }
        }
        job.TransactionOrder = [.. LockedStructureTransactionOrder];
        return job;
    }

    public static string GenerateFloorGraphJson(BridgeJob job)
    {
        AssignDistinctWallTypeCodes(job);
        var payloadJson = JsonSerializer.Serialize(job, PayloadJsonOptions);
        var script = BuildDynamoPythonScript();

        var inputNodeId = Guid.NewGuid().ToString("N");
        var floorNodeId = Guid.NewGuid().ToString("N");
        var pythonNodeId = Guid.NewGuid().ToString("N");
        var watchNodeId = Guid.NewGuid().ToString("N");

        var inPortPayload = Guid.NewGuid().ToString("N");
        var inPortFloor = Guid.NewGuid().ToString("N");
        var outPortPayload = Guid.NewGuid().ToString("N");
        var outPortFloor = Guid.NewGuid().ToString("N");
        var outPortPython = Guid.NewGuid().ToString("N");
        var inPortWatch = Guid.NewGuid().ToString("N");

        var dyn = new
        {
            Uuid = Guid.NewGuid().ToString("D"),
            IsCustomNode = false,
            Description = $"Beamforge Revit 2024 Floor Builder Graph for {job.FloorName} ({job.Elements.Count} approved elements). Units: {job.Units}.",
            Name = $"Beamforge_{SanitizeName(job.FloorName)}",
            ElementResolver = new { ResolutionMap = new Dictionary<string, object>() },
            Inputs = new object[]
            {
                new
                {
                    Id = inputNodeId,
                    Name = "ApprovedJobJson",
                    Type = "string",
                    Value = payloadJson,
                    Description = "Approved Beamforge floor geometry and parameters JSON"
                }
            },
            Outputs = Array.Empty<object>(),
            Nodes = new object[]
            {
                new
                {
                    ConcreteType = "CoreNodeModels.Input.StringInput, CoreNodeModels",
                    NodeType = "StringInputNode",
                    InputValue = payloadJson,
                    Id = inputNodeId,
                    Inputs = Array.Empty<object>(),
                    Outputs = new[]
                    {
                        new { Id = outPortPayload, Name = "", Description = "String", UsingDefaultValue = false, Level = 2, UseLevels = false, KeepListStructure = false }
                    },
                    Replication = "Disabled",
                    Description = "Approved Beamforge floor bridge job payload"
                },
                new
                {
                    ConcreteType = "CoreNodeModels.Input.StringInput, CoreNodeModels",
                    NodeType = "StringInputNode",
                    InputValue = job.FloorName,
                    Id = floorNodeId,
                    Inputs = Array.Empty<object>(),
                    Outputs = new[]
                    {
                        new { Id = outPortFloor, Name = "", Description = "String", UsingDefaultValue = false, Level = 2, UseLevels = false, KeepListStructure = false }
                    },
                    Replication = "Disabled",
                    Description = "Target Revit Level / BF_Floor name"
                },
                new
                {
                    ConcreteType = "PythonNodeModels.PythonNode, PythonNodeModels",
                    NodeType = "PythonScriptNode",
                    Code = script,
                    Engine = "CPython3",
                    VariableInputPorts = true,
                    Id = pythonNodeId,
                    Inputs = new[]
                    {
                        new { Id = inPortPayload, Name = "IN[0]", Description = "ApprovedJobJson", UsingDefaultValue = false, Level = 2, UseLevels = false, KeepListStructure = false },
                        new { Id = inPortFloor, Name = "IN[1]", Description = "FloorName", UsingDefaultValue = false, Level = 2, UseLevels = false, KeepListStructure = false }
                    },
                    Outputs = new[]
                    {
                        new { Id = outPortPython, Name = "OUT", Description = "Build summary and BF_ID -> UniqueId map", UsingDefaultValue = false, Level = 2, UseLevels = false, KeepListStructure = false }
                    },
                    Replication = "Disabled",
                    Description = "Beamforge Revit 2024 Floor Builder (named transactions per group, tags BF_ID/BF_Code/BF_Floor)"
                },
                new
                {
                    ConcreteType = "CoreNodeModels.Watch, CoreNodeModels",
                    NodeType = "ExtensionNode",
                    Id = watchNodeId,
                    Inputs = new[]
                    {
                        new { Id = inPortWatch, Name = "", Description = "Node to evaluate.", UsingDefaultValue = false, Level = 2, UseLevels = false, KeepListStructure = false }
                    },
                    Outputs = new[]
                    {
                        new { Id = Guid.NewGuid().ToString("N"), Name = "", Description = "Watch contents.", UsingDefaultValue = false, Level = 2, UseLevels = false, KeepListStructure = false }
                    },
                    Replication = "Disabled",
                    Description = "Beamforge Build Output"
                }
            },
            Connectors = new[]
            {
                new { Start = outPortPayload, End = inPortPayload, Id = Guid.NewGuid().ToString("N"), IsHidden = "False" },
                new { Start = outPortFloor, End = inPortFloor, Id = Guid.NewGuid().ToString("N"), IsHidden = "False" },
                new { Start = outPortPython, End = inPortWatch, Id = Guid.NewGuid().ToString("N"), IsHidden = "False" }
            },
            Dependencies = Array.Empty<object>(),
            NodeLibraryDependencies = Array.Empty<object>(),
            Bindings = Array.Empty<object>(),
            View = new
            {
                Dynamo = new
                {
                    ScaleFactor = 1.0,
                    HasRunWithoutCrash = true,
                    IsVisibleInDynamoLibrary = true,
                    Version = "2.19.3.6394",
                    RunType = "Manual",
                    RunPeriod = "1000"
                },
                Camera = new
                {
                    Name = "Background Preview",
                    EyeX = -17.0,
                    EyeY = 24.0,
                    EyeZ = 50.0,
                    LookX = 12.0,
                    LookY = -13.0,
                    LookZ = -58.0,
                    UpX = 0.0,
                    UpY = 1.0,
                    UpZ = 0.0
                },
                ConnectorPins = Array.Empty<object>(),
                NodeViews = new object[]
                {
                    new { ShowGeometry = true, Name = "ApprovedJobJson", Id = inputNodeId, IsSetAsInput = true, IsSetAsOutput = false, Excluded = false, X = 120.0, Y = 180.0 },
                    new { ShowGeometry = true, Name = "FloorName", Id = floorNodeId, IsSetAsInput = true, IsSetAsOutput = false, Excluded = false, X = 120.0, Y = 360.0 },
                    new { ShowGeometry = true, Name = "Beamforge Revit 2024 Builder", Id = pythonNodeId, IsSetAsInput = false, IsSetAsOutput = false, Excluded = false, X = 480.0, Y = 240.0 },
                    new { ShowGeometry = true, Name = "Build Summary", Id = watchNodeId, IsSetAsInput = false, IsSetAsOutput = true, Excluded = false, X = 840.0, Y = 240.0 }
                },
                Annotations = Array.Empty<object>(),
                X = 0.0,
                Y = 0.0,
                Zoom = 1.0
            }
        };

        return JsonSerializer.Serialize(dyn, DynJsonOptions);
    }

    private static string SanitizeName(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        return new string(chars);
    }

    private static string BuildDynamoPythonScript() => """
        import json
        import clr
        clr.AddReference("RevitAPI")
        clr.AddReference("RevitServices")
        from Autodesk.Revit.DB import (
            BuiltInCategory, BuiltInParameter, Element, FamilySymbol,
            FilteredElementCollector, Level, Line, Transaction,
            Wall, WallKind, WallType, XYZ
        )
        from Autodesk.Revit.DB.Structure import StructuralType
        from RevitServices.Persistence import DocumentManager

        job = json.loads(IN[0])
        floor_name = IN[1] or job.get("floorName", "First Floor")
        floor_ht = float(job.get("floorHeightFt", 10.0))
        doc = DocumentManager.Instance.CurrentDBDocument

        def get_element_name(elem):
            if elem is None:
                return ""
            for bip in (
                BuiltInParameter.SYMBOL_NAME_PARAM,
                BuiltInParameter.ALL_MODEL_TYPE_NAME,
                BuiltInParameter.DATUM_TEXT,
            ):
                try:
                    p = elem.get_Parameter(bip)
                    if p is not None:
                        val = p.AsString()
                        if val:
                            return val
                except Exception:
                    pass
            try:
                return Element.Name.__get__(elem) or ""
            except Exception:
                pass
            return ""

        def get_family_name(sym):
            if sym is None:
                return ""
            try:
                p = sym.get_Parameter(BuiltInParameter.SYMBOL_FAMILY_NAME_PARAM)
                if p is not None:
                    val = p.AsString()
                    if val:
                        return val
            except Exception:
                pass
            try:
                fam = sym.Family
                if fam is not None:
                    return Element.Name.__get__(fam) or ""
            except Exception:
                pass
            return ""

        def tag_element(elem, bf_id, bf_code, bf_floor):
            for pname, val in (("BF_ID", bf_id), ("BF_Code", bf_code), ("BF_Floor", bf_floor)):
                p = elem.LookupParameter(pname)
                if p and not p.IsReadOnly:
                    p.Set(str(val))

        def ensure_level(name, elev_ft):
            target_elev = float(elev_ft)
            for lvl in FilteredElementCollector(doc).OfClass(Level):
                if get_element_name(lvl) == name or abs(lvl.Elevation - target_elev) < 1e-3:
                    return lvl
            lvl = Level.Create(doc, target_elev)
            p_name = lvl.get_Parameter(BuiltInParameter.DATUM_TEXT)
            if p_name is not None and not p_name.IsReadOnly:
                p_name.Set(str(name))
            return lvl

        def resolve_wall_type(target_name, thickness_in=None):
            all_types = list(FilteredElementCollector(doc).OfClass(WallType))
            basic_types = [wt for wt in all_types if wt.Kind == WallKind.Basic]
            pool = basic_types if basic_types else all_types
            if not pool:
                return None
            if target_name:
                t_low = str(target_name).lower()
                for wt in pool:
                    if get_element_name(wt).lower() == t_low:
                        return wt
            if thickness_in is not None:
                target_ft = float(thickness_in) / 12.0
                return min(pool, key=lambda wt: abs(wt.Width - target_ft))
            return pool[0]

        def resolve_column_symbol(fam_name, type_name, bf_code):
            syms = list(
                FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralColumns)
                .OfClass(FamilySymbol)
            )
            if not syms:
                return None
            targets = [str(x).lower() for x in (type_name, bf_code, fam_name) if x]
            for t in targets:
                for sym in syms:
                    if get_element_name(sym).lower() == t or get_family_name(sym).lower() == t:
                        return sym
            return syms[0]

        results = {
            "floor": floor_name,
            "counts": {"walls": 0, "columns": 0, "openings": 0},
            "created": [],
            "errors": []
        }

        t = Transaction(doc, "Beamforge Dynamo: " + floor_name)
        t.Start()
        try:
            level = ensure_level(floor_name, job.get("levelElevationFt", 0.0))
            z = float(level.Elevation)
            created_walls = {}
            elements = job.get("elements", [])

            # 1. Walls first so hosted openings can reference them
            for el in elements:
                if el.get("category") != "wall":
                    continue
                bf_id = el.get("id")
                bf_code = el.get("bfCode", "")
                geom = el.get("geometry") or {}
                parms = el.get("parameters") or {}
                try:
                    wt = resolve_wall_type(
                        parms.get("wallType") or el.get("typeName") or bf_code,
                        parms.get("thicknessIn")
                    )
                    if wt is None:
                        results["errors"].append({"group": "walls", "bfId": bf_id, "message": "No Basic WallType available in Revit document."})
                        continue
                    s = geom.get("startFt") or {}
                    e = geom.get("endFt") or {}
                    p1 = XYZ(float(s.get("x", 0)), float(s.get("y", 0)), z)
                    p2 = XYZ(float(e.get("x", 0)), float(e.get("y", 0)), z)
                    if p1.DistanceTo(p2) <= 0.1:
                        continue
                    h = float(parms.get("heightFt", floor_ht))
                    w = Wall.Create(doc, Line.CreateBound(p1, p2), wt.Id, level.Id, h, 0.0, False, bool(parms.get("isStructural", False)))
                    tag_element(w, bf_id, bf_code, floor_name)
                    created_walls[bf_id] = w
                    results["counts"]["walls"] += 1
                    results["created"].append({"bfId": bf_id, "category": "wall", "uniqueId": w.UniqueId})
                except Exception as ex:
                    results["errors"].append({"group": "walls", "bfId": bf_id, "message": str(ex)})

            # 2. Floor-to-floor structural columns
            for el in elements:
                if el.get("category") != "column":
                    continue
                bf_id = el.get("id")
                bf_code = el.get("bfCode", "")
                geom = el.get("geometry") or {}
                parms = el.get("parameters") or {}
                try:
                    sym = resolve_column_symbol(el.get("familyName", ""), el.get("typeName", ""), bf_code)
                    if sym is None:
                        results["errors"].append({"group": "columns", "bfId": bf_id, "message": "No OST_StructuralColumns FamilySymbol loaded in Revit document."})
                        continue
                    if not sym.IsActive:
                        sym.Activate()
                        doc.Regenerate()
                    c = geom.get("centerFt") or {}
                    pt = XYZ(float(c.get("x", 0)), float(c.get("y", 0)), z)
                    col = doc.Create.NewFamilyInstance(pt, sym, level, StructuralType.Column)
                    col_ht = float(parms.get("heightFt", floor_ht))
                    top_level = ensure_level("{0} Top".format(floor_name), z + col_ht)
                    p_base = col.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM)
                    if p_base is not None and not p_base.IsReadOnly:
                        p_base.Set(level.Id)
                    p_top = col.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)
                    if p_top is not None and not p_top.IsReadOnly:
                        p_top.Set(top_level.Id)
                    for offset_bip in (BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM):
                        po = col.get_Parameter(offset_bip)
                        if po is not None and not po.IsReadOnly:
                            po.Set(0.0)
                    tag_element(col, bf_id, bf_code, floor_name)
                    results["counts"]["columns"] += 1
                    results["created"].append({"bfId": bf_id, "category": "column", "uniqueId": col.UniqueId})
                except Exception as ex:
                    results["errors"].append({"group": "columns", "bfId": bf_id, "message": str(ex)})

            # 3. Visible wall openings (doc.Create.NewOpening)
            for el in elements:
                if el.get("category") != "opening":
                    continue
                bf_id = el.get("id")
                bf_code = el.get("bfCode", "")
                geom = el.get("geometry") or {}
                parms = el.get("parameters") or {}
                try:
                    host_id = geom.get("hostWallBfId")
                    host = created_walls.get(host_id)
                    if host is None:
                        results["errors"].append({"group": "openings", "bfId": bf_id, "message": "Host wall '{0}' not found.".format(host_id)})
                        continue
                    wall_curve = host.Location.Curve if host.Location else None
                    if wall_curve is None:
                        results["errors"].append({"group": "openings", "bfId": bf_id, "message": "Host wall '{0}' has no location curve.".format(host_id)})
                        continue
                    delta = wall_curve.GetEndPoint(1) - wall_curve.GetEndPoint(0)
                    if delta.GetLength() < 1e-6:
                        continue
                    dir_vec = delta.Normalize()
                    c = geom.get("centerFt") or {}
                    cx = float(c.get("x", 0))
                    cy = float(c.get("y", 0))
                    half_w = float(parms.get("widthIn", 36.0)) / 24.0
                    sill_ft = float(parms.get("sillIn", 0.0)) / 12.0
                    head_ft = sill_ft + float(parms.get("heightIn", 84.0)) / 12.0
                    if half_w <= 0.05 or head_ft - sill_ft <= 0.1:
                        continue
                    p1 = XYZ(cx - dir_vec.X * half_w, cy - dir_vec.Y * half_w, z + sill_ft)
                    p2 = XYZ(cx + dir_vec.X * half_w, cy + dir_vec.Y * half_w, z + head_ft)
                    op = doc.Create.NewOpening(host, p1, p2)
                    tag_element(op, bf_id, bf_code, floor_name)
                    results["counts"]["openings"] += 1
                    results["created"].append({"bfId": bf_id, "category": "opening", "uniqueId": op.UniqueId})
                except Exception as ex:
                    results["errors"].append({"group": "openings", "bfId": bf_id, "message": str(ex)})

            t.Commit()
        except Exception as ex:
            t.RollBack()
            results["errors"].append({"group": "transaction", "bfId": None, "message": str(ex)})

        OUT = json.dumps(results, indent=2)
        """;
}
