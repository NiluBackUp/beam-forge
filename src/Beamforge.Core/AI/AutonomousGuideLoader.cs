using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;

namespace Beamforge.Core.AI;

public sealed record PhaseValidationIssue(
    string Code,
    string Severity, // "error" | "warning" | "info"
    string? ElementId,
    string Message);

public sealed record PhaseValidationReport(
    bool Ok,
    string FloorId,
    string FloorName,
    double LevelElevationFt,
    int ElementCount,
    int ErrorCount,
    int WarningCount,
    List<PhaseValidationIssue> Issues,
    string RulesVersion);

public sealed class AutonomousGuideSummary
{
    public bool Loaded { get; set; }
    public string SchemaVersion { get; set; } = "1.0";
    public string Scope { get; set; } = "structure-phase-1";
    public bool PortableBrandNewDevice { get; set; } = true;
    public string? GuidePath { get; set; }
    public string? RulesPath { get; set; }
    public int GuideCharCount { get; set; }
    public List<string> BuildSequence { get; set; } = [];
    public List<string> IntakePrecedence { get; set; } = [];
    public List<string> Phase2Deferred { get; set; } = [];
    public double DefaultExteriorWallIn { get; set; } = 10.0;
    public double DefaultInteriorWallIn { get; set; } = 5.0;
    public double MinOpeningJambClearanceFt { get; set; } = 0.90;
    public double UpperFloorZeroFootingsElevationFt { get; set; } = 0.10;
    public double WetAreaSlabOffsetIn { get; set; } = -5.0;
    public List<string> WetAreaKeywords { get; set; } = ["bath", "bathroom", "toilet", "wc", "washroom", "shower"];
}

/// <summary>
/// Loads portable, generalized Beamforge modeling rules (config/phase-rules.json + docs/guides/guide.md)
/// so any brand-new installation can operate autonomously with zero prior knowledge of any specific PDF.
/// </summary>
public sealed class AutonomousGuideLoader
{
    public AutonomousGuideSummary Summary { get; }
    public string GuideMarkdown { get; }
    public JsonObject? RulesJson { get; }

    public AutonomousGuideLoader(string rootDirectory)
    {
        var rulesPath = ResolveAsset(rootDirectory, Path.Combine("config", "phase-rules.json"));
        var guidePath = ResolveAsset(rootDirectory, Path.Combine("docs", "guides", "guide.md"));

        GuideMarkdown = guidePath is not null && File.Exists(guidePath)
            ? File.ReadAllText(guidePath)
            : "";

        JsonObject? parsed = null;
        if (rulesPath is not null && File.Exists(rulesPath))
        {
            try { parsed = JsonNode.Parse(File.ReadAllText(rulesPath)) as JsonObject; }
            catch { parsed = null; }
        }
        RulesJson = parsed;

        var defs = parsed?["defaults"] as JsonObject;
        var inv = parsed?["invariants"] as JsonObject;

        Summary = new AutonomousGuideSummary
        {
            Loaded = parsed is not null && GuideMarkdown.Length > 0,
            SchemaVersion = parsed?["schemaVersion"]?.GetValue<string>() ?? "1.0",
            Scope = parsed?["scope"]?.GetValue<string>() ?? "structure-phase-1",
            PortableBrandNewDevice = parsed?["portableBrandNewDevice"]?.GetValue<bool>() ?? true,
            GuidePath = guidePath is not null ? Path.GetFileName(guidePath) : null,
            RulesPath = rulesPath is not null ? Path.GetFileName(rulesPath) : null,
            GuideCharCount = GuideMarkdown.Length,
            BuildSequence = ReadStringArray(parsed?["buildSequence"]),
            IntakePrecedence = ReadStringArray(parsed?["intakePrecedence"]),
            Phase2Deferred = ReadStringArray(parsed?["phase2Deferred"]),
            DefaultExteriorWallIn = ReadDouble(defs, "exteriorWallThicknessIn", 10.0),
            DefaultInteriorWallIn = ReadDouble(defs, "interiorWallThicknessIn", 5.0),
            MinOpeningJambClearanceFt = ReadDouble(defs, "minOpeningJambClearanceFt", 0.90),
            UpperFloorZeroFootingsElevationFt = ReadDouble(inv, "upperFloorZeroFootingsElevationFt", 0.10),
            WetAreaSlabOffsetIn = ReadDouble(defs, "wetAreaSlabOffsetIn", -5.0),
            WetAreaKeywords = ReadStringArray(defs?["wetAreaKeywords"], ["bath", "bathroom", "toilet", "wc", "washroom", "shower"])
        };
    }

    public string BuildPromptDigest()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Beamforge Autonomous Rules (schema={Summary.SchemaVersion}, scope={Summary.Scope}, portable={Summary.PortableBrandNewDevice}):");
        sb.AppendLine($"- Defaults: W1={Summary.DefaultExteriorWallIn:0.##}in, W2={Summary.DefaultInteriorWallIn:0.##}in, C1 matches W1, wet-area slab offset={Summary.WetAreaSlabOffsetIn:0.##}in, min opening-to-column jamb={Summary.MinOpeningJambClearanceFt:0.00}ft.");
        sb.AppendLine($"- Upper floor footing cutoff: levelElevationFt > {Summary.UpperFloorZeroFootingsElevationFt:0.00} => ZERO footings.");
        if (Summary.BuildSequence.Count > 0)
            sb.AppendLine("- Build sequence: " + string.Join(" -> ", Summary.BuildSequence));
        if (Summary.IntakePrecedence.Count > 0)
            sb.AppendLine("- Intake precedence: " + string.Join(" > ", Summary.IntakePrecedence));
        sb.AppendLine("- Safety: never invent silent scale defaults; require explicit confirmation for destructive/model mutations; never execute arbitrary AI Python.");
        return sb.ToString().Trim();
    }

    public PhaseValidationReport RunPhaseValidationGate(FloorRecord floor, IReadOnlyList<ElementRecord> elements)
    {
        var issues = new List<PhaseValidationIssue>();
        if (elements.Count == 0)
        {
            issues.Add(new PhaseValidationIssue("EMPTY_FLOOR", "warning", null, "Floor has zero extracted/built elements to validate."));
        }

        bool isUpper = floor.LevelElevationFt > Summary.UpperFloorZeroFootingsElevationFt;
        var extThicknesses = new List<double>();
        var intThicknesses = new List<double>();
        var wallIds = new HashSet<string>(
            elements.Where(e => string.Equals(e.Category, "wall", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(e.Id))
                    .Select(e => e.Id!),
            StringComparer.OrdinalIgnoreCase);
        var colCenters = new List<(string Id, Point2D Center, double HalfFt)>();
        var openings = new List<(string Id, Point2D Center, double WidthFt)>();

        foreach (var el in elements)
        {
            var cat = (el.Category ?? "").ToLowerInvariant();
            var code = (el.BfCode ?? "").ToUpperInvariant();
            var geom = TryParseObj(el.GeometryJson);
            var parms = TryParseObj(el.ParametersJson);

            // 1. Upper-floor zero footing invariant
            if (isUpper && (cat is "footing" or "foundation" || code.StartsWith("F1") || code.StartsWith("F2")))
            {
                issues.Add(new PhaseValidationIssue(
                    "UPPER_FLOOR_FOOTING",
                    "error",
                    el.Id,
                    $"Upper floor '{floor.Name}' (elev={floor.LevelElevationFt:0.##} ft) must never contain footing '{el.Id}'."));
            }

            // 2. Collect wall thicknesses (W1 vs W2)
            if (cat == "wall")
            {
                var thk = ReadDouble(parms, "thicknessIn", 0);
                if (thk > 0)
                {
                    if (code.StartsWith("W1") || (parms?["isExterior"]?.GetValue<bool>() ?? false))
                        extThicknesses.Add(thk);
                    else
                        intThicknesses.Add(thk);
                }
            }

            // 3. Collect column footprints for jamb clearance check
            if (cat == "column")
            {
                var c = ReadPt(geom?["centerFt"]);
                if (c is not null)
                {
                    var wIn = ReadDouble(parms, "widthIn", Summary.DefaultExteriorWallIn);
                    colCenters.Add((el.Id ?? "", c, (wIn / 12.0) * 0.5));
                }
            }

            // 4. Collect openings for jamb clearance & host-wall existence check
            if (cat is "door" or "window" or "opening")
            {
                var hostId = geom?["hostWallBfId"]?.GetValue<string>()?.Trim();
                if (wallIds.Count > 0 && (string.IsNullOrWhiteSpace(hostId) || !wallIds.Contains(hostId)))
                {
                    issues.Add(new PhaseValidationIssue(
                        "UNHOSTED_OPENING",
                        "error",
                        el.Id,
                        string.IsNullOrWhiteSpace(hostId)
                            ? $"Opening '{el.Id}' ({cat}) is missing hostWallBfId."
                            : $"Opening '{el.Id}' ({cat}) references missing host wall '{hostId}'."));
                }
                var c = ReadPt(geom?["centerFt"]);
                if (c is not null)
                {
                    var wFt = ReadDouble(parms, "widthIn", 36.0) / 12.0;
                    openings.Add((el.Id ?? "", c, wFt));
                }
            }

            // 5. Wet-area sunken slab offset check (e.g. bath/toilet slab should sit below main slab)
            if (cat is "slab" or "floor")
            {
                var roomName = (parms?["roomName"]?.GetValue<string>() ?? el.Id ?? "").ToLowerInvariant();
                bool isWet = Summary.WetAreaKeywords.Any(kw => roomName.Contains(kw));
                if (isWet)
                {
                    var offIn = ReadDouble(parms, "elevationOffsetIn", 0.0);
                    if (offIn >= 0.0)
                    {
                        issues.Add(new PhaseValidationIssue(
                            "WET_SLAB_NOT_SUNKEN",
                            "warning",
                            el.Id,
                            $"Wet-area slab '{el.Id}' has elevationOffsetIn={offIn:0.##} in; consider depressing to {Summary.WetAreaSlabOffsetIn:0.##} in below adjacent room slab."));
                    }
                }
            }
        }

        // Check W2 < W1 hierarchy
        if (extThicknesses.Count > 0 && intThicknesses.Count > 0)
        {
            double minExt = extThicknesses.Min();
            double maxInt = intThicknesses.Max();
            if (maxInt >= minExt)
            {
                issues.Add(new PhaseValidationIssue(
                    "WALL_THICKNESS_HIERARCHY",
                    "warning",
                    null,
                    $"Interior partition thickness ({maxInt:0.##} in) should be thinner than exterior wall ({minExt:0.##} in)."));
            }
        }

        // Check opening jamb clearance from columns
        foreach (var op in openings)
        {
            double halfOp = op.WidthFt * 0.5;
            foreach (var col in colCenters)
            {
                double dist = Math.Sqrt(Math.Pow(op.Center.X - col.Center.X, 2) + Math.Pow(op.Center.Y - col.Center.Y, 2));
                double jamb = dist - halfOp - col.HalfFt;
                if (jamb >= -0.25 && jamb < Summary.MinOpeningJambClearanceFt)
                {
                    issues.Add(new PhaseValidationIssue(
                        "OPENING_JAMB_TOO_CLOSE",
                        "warning",
                        op.Id,
                        $"Opening '{op.Id}' jamb is {jamb:0.00} ft from column '{col.Id}' (< {Summary.MinOpeningJambClearanceFt:0.00} ft minimum)."));
                }
            }
        }

        int errs = issues.Count(i => i.Severity == "error");
        int warns = issues.Count(i => i.Severity == "warning");
        return new PhaseValidationReport(errs == 0, floor.Id, floor.Name, floor.LevelElevationFt, elements.Count, errs, warns, issues, Summary.SchemaVersion);
    }

    /// <summary>Explicit calibration formula helper — never invents silent scale defaults.</summary>
    public static (bool Ok, double PixelsPerFoot, string? Error) ComputeExplicitCalibration(double measuredPx, double knownFeet)
    {
        if (measuredPx <= 0 || knownFeet <= 0)
            return (false, 0, "Both measuredPx and knownFeet must be positive values.");
        return (true, Math.Round(measuredPx / knownFeet, 4), null);
    }

    private static string? ResolveAsset(string rootDir, string relPath)
    {
        var candidates = new[]
        {
            Path.Combine(rootDir, relPath),
            Path.Combine(AppContext.BaseDirectory, relPath),
            Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)) ?? rootDir, relPath)
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static JsonObject? TryParseObj(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json) as JsonObject; }
        catch { return null; }
    }

    private static Point2D? ReadPt(JsonNode? node)
    {
        if (node is not JsonObject obj) return null;
        if (obj["x"] is JsonValue xv && xv.TryGetValue<double>(out var x) &&
            obj["y"] is JsonValue yv && yv.TryGetValue<double>(out var y))
            return new Point2D(x, y);
        return null;
    }

    private static double ReadDouble(JsonObject? obj, string key, double fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return fallback;
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<double>(out var d)) return d;
            if (jv.TryGetValue<int>(out var i)) return i;
            if (jv.TryGetValue<string>(out var s) && double.TryParse(s, out var sd)) return sd;
        }
        return fallback;
    }

    private static List<string> ReadStringArray(JsonNode? node, IEnumerable<string>? fallback = null)
    {
        if (node is JsonArray arr)
            return arr.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList();
        return fallback?.ToList() ?? [];
    }
}
