using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;

namespace Beamforge.Core.Parameters;

/// <summary>
/// Resolves parameters across the 5-level hierarchy (most specific wins):
/// global default -> project -> floor -> element type (bfCode) -> single element.
/// </summary>
public sealed class ParameterResolver
{
    private readonly string _defaultsPath;
    private JsonObject? _cachedDefaults;

    public ParameterResolver(string defaultsPath)
    {
        _defaultsPath = Path.GetFullPath(defaultsPath);
    }

    public JsonObject GetDefaults()
    {
        if (_cachedDefaults is not null)
            return (JsonObject)_cachedDefaults.DeepClone();

        var json = File.ReadAllText(_defaultsPath);
        _cachedDefaults = JsonNode.Parse(json)?.AsObject()
            ?? throw new InvalidOperationException($"Invalid parameters JSON in '{_defaultsPath}'");
        return (JsonObject)_cachedDefaults.DeepClone();
    }

    public JsonObject GetEffectiveGlobal(BeamforgeRepository repo)
    {
        var merged = GetDefaults();
        var overrideJson = repo.GetSettingJson("parameters.global");
        if (!string.IsNullOrWhiteSpace(overrideJson))
        {
            MergeInto(merged, ParseObject(overrideJson));
        }
        return merged;
    }

    public JsonObject ResolveForProject(BeamforgeRepository repo, ProjectRecord project)
    {
        var merged = GetEffectiveGlobal(repo);
        MergeInto(merged, ParseObject(project.ParametersJson));
        return merged;
    }

    public JsonObject ResolveForFloor(BeamforgeRepository repo, ProjectRecord project, FloorRecord floor)
    {
        var merged = ResolveForProject(repo, project);
        var floorJson = repo.GetSettingJson($"parameters.floor.{floor.Id}");
        if (!string.IsNullOrWhiteSpace(floorJson))
        {
            MergeInto(merged, ParseObject(floorJson));
        }
        merged["floorLevelElevationFt"] = floor.LevelElevationFt;
        merged["floorHeightFt"] = floor.FloorHeightFt;
        if (floor.CeilingHeightFt.HasValue)
            merged["ceilingHeightFt"] = floor.CeilingHeightFt.Value;
        return merged;
    }

    public JsonObject ResolveForElement(
        BeamforgeRepository repo,
        ProjectRecord project,
        FloorRecord? floor,
        ElementRecord element)
    {
        var baseScope = floor is not null
            ? ResolveForFloor(repo, project, floor)
            : ResolveForProject(repo, project);

        var result = new JsonObject();

        // Populate category/type defaults from hierarchy
        CopyDefaultsForElement(baseScope, element.Category, element.BfCode, result);

        // Apply project-level type override if present inside project parameters_json under typeOverrides.{bfCode}
        if (baseScope["typeOverrides"] is JsonObject projTypeMap &&
            projTypeMap[element.BfCode] is JsonObject projTypeOverride)
        {
            MergeInto(result, (JsonObject)projTypeOverride.DeepClone());
        }

        // Apply global/stored type-level override (scope = type, target = bfCode)
        var typeSetting = repo.GetSettingJson($"parameters.type.{project.Id}.{element.BfCode}");
        if (!string.IsNullOrWhiteSpace(typeSetting))
        {
            MergeInto(result, ParseObject(typeSetting));
        }

        // Apply single-element overrides (most specific wins)
        MergeInto(result, ParseObject(element.ParametersJson));

        return result;
    }

    public List<ElementRecord> ApplyScopeUpdate(
        BeamforgeRepository repo,
        string scope,
        string targetId,
        JsonObject overrides,
        string? projectId = null,
        string? floorId = null)
    {
        var affected = new List<ElementRecord>();
        switch (scope.ToLowerInvariant())
        {
            case "global":
            {
                var current = ParseObject(repo.GetSettingJson("parameters.global"));
                MergeInto(current, overrides);
                repo.SetSetting("parameters.global", current);
                break;
            }
            case "project":
            {
                var proj = repo.GetProject(targetId) ?? throw new KeyNotFoundException($"Project '{targetId}' not found");
                var current = ParseObject(proj.ParametersJson);
                MergeInto(current, overrides);
                repo.UpdateProjectParameters(proj.Id, current.ToJsonString(JsonDefaults.Options));
                affected.AddRange(repo.ListElementsForProject(proj.Id));
                break;
            }
            case "floor":
            {
                var flr = repo.GetFloor(targetId) ?? throw new KeyNotFoundException($"Floor '{targetId}' not found");
                var key = $"parameters.floor.{flr.Id}";
                var current = ParseObject(repo.GetSettingJson(key));
                MergeInto(current, overrides);
                repo.SetSetting(key, current);
                affected.AddRange(repo.ListElementsForFloor(flr.Id));
                break;
            }
            case "type":
            {
                if (string.IsNullOrWhiteSpace(projectId))
                    throw new ArgumentException("projectId is required for type-level parameter updates.");

                var key = $"parameters.type.{projectId}.{targetId}";
                var current = ParseObject(repo.GetSettingJson(key));
                MergeInto(current, overrides);
                repo.SetSetting(key, current);

                var candidates = string.IsNullOrWhiteSpace(floorId)
                    ? repo.ListElementsForProject(projectId)
                    : repo.ListElementsForFloor(floorId);

                foreach (var el in candidates.Where(e => string.Equals(e.BfCode, targetId, StringComparison.OrdinalIgnoreCase)))
                {
                    var elParams = ParseObject(el.ParametersJson);
                    var proj = repo.GetProject(projectId)!;
                    var flr = el.FloorId is null ? null : repo.GetFloor(el.FloorId);
                    var resolved = ResolveForElement(repo, proj, flr, el);
                    // Preserve explicit single-element overrides while syncing type changes into resolved view
                    MergeInto(resolved, elParams);
                    el.ParametersJson = resolved.ToJsonString(JsonDefaults.Options);
                    if (el.Status == "built") el.Status = "modified";
                    repo.UpsertElement(el);
                    affected.Add(el);
                }
                break;
            }
            case "element":
            {
                var el = repo.GetElement(targetId) ?? throw new KeyNotFoundException($"Element '{targetId}' not found");
                var current = ParseObject(el.ParametersJson);
                MergeInto(current, overrides);
                el.ParametersJson = current.ToJsonString(JsonDefaults.Options);
                if (el.Status == "built") el.Status = "modified";
                repo.UpsertElement(el);
                affected.Add(el);
                break;
            }
            default:
                throw new ArgumentException($"Unsupported parameter scope: '{scope}'");
        }

        return affected;
    }

    private static void CopyDefaultsForElement(JsonObject scope, string category, string bfCode, JsonObject target)
    {
        if ((category is "door" or "window") && scope["openings"] is JsonObject openings)
        {
            if (openings["lintelHeightIn"] is not null)
                target["lintelIn"] = openings["lintelHeightIn"]!.DeepClone();
            if (openings[bfCode] is JsonObject typeObj)
                MergeInto(target, (JsonObject)typeObj.DeepClone());
        }
        else if (category == "wall" && scope["walls"] is JsonObject walls)
        {
            if (bfCode.Contains("EXT", StringComparison.OrdinalIgnoreCase))
            {
                target["thicknessIn"] = walls["externalThicknessIn"]?.DeepClone();
                target["wallType"] = walls["externalType"]?.DeepClone();
            }
            else if (bfCode.Contains("STR", StringComparison.OrdinalIgnoreCase))
            {
                target["thicknessIn"] = walls["structuralThicknessIn"]?.DeepClone();
                target["wallType"] = walls["structuralType"]?.DeepClone();
            }
            else
            {
                target["thicknessIn"] = walls["internalThicknessIn"]?.DeepClone();
                target["wallType"] = walls["internalType"]?.DeepClone();
            }
        }
        else if (category == "stair" && scope["stairs"] is JsonObject stairs)
        {
            MergeInto(target, (JsonObject)stairs.DeepClone());
        }
        else if (scope["structure"] is JsonObject structure)
        {
            switch (category)
            {
                case "column":
                    target["widthIn"] = structure["columnWidthIn"]?.DeepClone();
                    target["depthIn"] = structure["columnDepthIn"]?.DeepClone();
                    break;
                case "beam":
                    target["widthIn"] = structure["beamWidthIn"]?.DeepClone();
                    target["depthIn"] = structure["beamDepthIn"]?.DeepClone();
                    target["beamPosition"] = structure["beamPosition"]?.DeepClone();
                    target["slabThicknessIn"] = structure["slabThicknessIn"]?.DeepClone();
                    break;
                case "footing":
                    target["lengthIn"] = structure["footingLengthIn"]?.DeepClone();
                    target["widthIn"] = structure["footingWidthIn"]?.DeepClone();
                    target["depthIn"] = structure["footingDepthIn"]?.DeepClone();
                    break;
                case "slab":
                    target["thicknessIn"] = bfCode.Contains("FND", StringComparison.OrdinalIgnoreCase)
                        ? structure["foundationSlabThicknessIn"]?.DeepClone()
                        : structure["slabThicknessIn"]?.DeepClone();
                    break;
            }
        }

        if (scope["levels"] is JsonObject levels)
        {
            if (category is "wall" or "column")
                target["heightFt"] = levels["floorHeightFt"]?.DeepClone();
            if (category == "ceiling")
                target["heightFt"] = levels["ceilingHeightFt"]?.DeepClone();
        }
    }

    public static JsonObject ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try
        {
            return JsonNode.Parse(json) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    public static void MergeInto(JsonObject target, JsonObject source)
    {
        foreach (var kv in source)
        {
            if (kv.Key == "$comment") continue;
            if (kv.Value is JsonObject srcChild && target[kv.Key] is JsonObject dstChild)
            {
                MergeInto(dstChild, srcChild);
            }
            else
            {
                target[kv.Key] = kv.Value?.DeepClone();
            }
        }
    }
}
