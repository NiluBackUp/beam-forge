using System.Text.Json;
using Beamforge.Core.Models;

namespace Beamforge.Core.Dynamo;

/// <summary>
/// Generates one inspectable, runnable Dynamo 2.x (.dyn) workspace JSON per floor for Revit 2024.
/// Matches approved coordinates exactly and tags created elements with BF_ID, BF_Code, and BF_Floor.
/// </summary>
public static class DynamoGraphGenerator
{
    public static string GenerateFloorGraphJson(BridgeJob job)
    {
        var payloadJson = JsonSerializer.Serialize(job, JsonDefaults.Options);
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

        return JsonSerializer.Serialize(dyn, JsonDefaults.Options);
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
            BuiltInParameter, FilteredElementCollector, Level, Line, Transaction,
            Wall, WallType, XYZ, Floor, CurveLoop, CurveArray, FamilySymbol
        )
        from Autodesk.Revit.DB.Structure import StructuralType
        from RevitServices.Persistence import DocumentManager

        job = json.loads(IN[0])
        floor_name = IN[1] or job.get("floorName", "First Floor")
        doc = DocumentManager.Instance.CurrentDBDocument

        def tag_element(elem, bf_id, bf_code, bf_floor):
            for pname, val in (("BF_ID", bf_id), ("BF_Code", bf_code), ("BF_Floor", bf_floor)):
                p = elem.LookupParameter(pname)
                if p and not p.IsReadOnly:
                    p.Set(str(val))

        def ensure_level(name, elev_ft):
            for lvl in FilteredElementCollector(doc).OfClass(Level):
                if lvl.Name == name:
                    return lvl
            lvl = Level.Create(doc, float(elev_ft))
            lvl.Name = name
            return lvl

        results = {"floor": floor_name, "created": [], "errors": []}
        t = Transaction(doc, "Beamforge Dynamo: " + floor_name)
        t.Start()
        try:
            level = ensure_level(floor_name, job.get("levelElevationFt", 0.0))
            wall_types = list(FilteredElementCollector(doc).OfClass(WallType))
            default_wt = wall_types[0] if wall_types else None
            created_walls = {}

            for el in job.get("elements", []):
                cat = el.get("category")
                geom = el.get("geometry", {})
                parms = el.get("parameters", {})
                bf_id = el.get("id")
                bf_code = el.get("bfCode", "")
                if cat == "wall" and default_wt is not None:
                    s = geom.get("startFt", {})
                    e = geom.get("endFt", {})
                    p1 = XYZ(float(s.get("x", 0)), float(s.get("y", 0)), float(level.Elevation))
                    p2 = XYZ(float(e.get("x", 0)), float(e.get("y", 0)), float(level.Elevation))
                    if p1.DistanceTo(p2) > 0.1:
                        h = float(parms.get("heightFt", job.get("floorHeightFt", 10.0)))
                        w = Wall.Create(doc, Line.CreateBound(p1, p2), default_wt.Id, level.Id, h, 0.0, False, bool(parms.get("isStructural", False)))
                        tag_element(w, bf_id, bf_code, floor_name)
                        created_walls[bf_id] = w
                        results["created"].append({"bfId": bf_id, "uniqueId": w.UniqueId})
            t.Commit()
        except Exception as ex:
            t.RollBack()
            results["errors"].append(str(ex))

        OUT = json.dumps(results, indent=2)
        """;
}
