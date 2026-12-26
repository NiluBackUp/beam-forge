using System.Security.Cryptography;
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

public sealed record LoadedGuideAsset(string Key, int CharCount);

public sealed record MemberRfiValidation(
    bool Ok,
    string Mark,
    string Type,
    string Validation, // "approved" | "revision_cloud_rfi"
    List<string> MissingFields,
    string RfiNote);

public sealed class AutonomousGuideSummary
{
    public bool Loaded { get; set; }
    public string SchemaVersion { get; set; } = "1.0";
    public string Scope { get; set; } = "structure-phase-1";
    public bool PortableBrandNewDevice { get; set; } = true;
    public string? GuidePath { get; set; }
    public string? RulesPath { get; set; }
    public int GuideCharCount { get; set; }
    public int LoadedAssetCount { get; set; }
    public string KnowledgeSha256 { get; set; } = "";
    public List<LoadedGuideAsset> LoadedAssets { get; set; } = [];
    public List<string> Standards { get; set; } = [];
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
/// Loads portable, generalized Beamforge engineering guidelines, civil-engineering glossary,
/// and structural training rules from disk so every AI prompt and validator is genuinely grounded
/// in live repo docs rather than stale hardcoded prose.
/// </summary>
public sealed class AutonomousGuideLoader
{
    private static readonly (string Key, string RelPath)[] CoreAssets =
    [
        ("config/phase-rules.json", Path.Combine("config", "phase-rules.json")),
        ("config/civil-engineering-glossary.json", Path.Combine("config", "civil-engineering-glossary.json")),
        ("config/structural-training/structural_knowledge.json", Path.Combine("config", "structural-training", "structural_knowledge.json")),
        ("config/structural-training/structural_validation_rules.json", Path.Combine("config", "structural-training", "structural_validation_rules.json")),
        ("config/structural-training/revit_family_mapping.json", Path.Combine("config", "structural-training", "revit_family_mapping.json")),
        ("config/structural-training/rfi_rules.md", Path.Combine("config", "structural-training", "rfi_rules.md")),
        ("config/structural-training/examples.jsonl", Path.Combine("config", "structural-training", "examples.jsonl")),
        ("docs/guides/guide.md", Path.Combine("docs", "guides", "guide.md")),
        ("docs/guides/structural-modeling-concepts-guide.md", Path.Combine("docs", "guides", "structural-modeling-concepts-guide.md")),
        ("docs/guides/structural-intelligence-architecture.md", Path.Combine("docs", "guides", "structural-intelligence-architecture.md")),
        ("docs/guides/autocad-symbols-and-standards-guide.md", Path.Combine("docs", "guides", "autocad-symbols-and-standards-guide.md")),
        ("docs/guides/pdf-input-study-guide.md", Path.Combine("docs", "guides", "pdf-input-study-guide.md")),
        ("docs/guides/BEAMFORGE-MASTER-GUIDE.md", Path.Combine("docs", "guides", "BEAMFORGE-MASTER-GUIDE.md")),
        ("docs/guides/domain-classification-matrix.json", Path.Combine("docs", "guides", "domain-classification-matrix.json"))
    ];

    private static readonly object DefaultLock = new();
    private static AutonomousGuideLoader? _defaultInstance;

    public AutonomousGuideSummary Summary { get; }
    public string GuideMarkdown { get; }
    public JsonObject? RulesJson { get; }
    public JsonObject? GlossaryJson { get; }
    public JsonObject? StructuralKnowledgeJson { get; }
    public JsonObject? StructuralValidationJson { get; }
    public IReadOnlyDictionary<string, string> RawAssets { get; }

    public AutonomousGuideLoader(string rootDirectory)
    {
        var rawAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var loadedList = new List<LoadedGuideAsset>();
        using var sha = SHA256.Create();

        foreach (var (key, relPath) in CoreAssets)
        {
            var resolved = ResolveAsset(rootDirectory, relPath);
            if (resolved is null || !File.Exists(resolved)) continue;
            var txt = File.ReadAllText(resolved);
            rawAssets[key] = txt;
            loadedList.Add(new LoadedGuideAsset(key, txt.Length));
            var keyBytes = Encoding.UTF8.GetBytes(key + "\n");
            sha.TransformBlock(keyBytes, 0, keyBytes.Length, null, 0);
            var bodyBytes = Encoding.UTF8.GetBytes(txt);
            sha.TransformBlock(bodyBytes, 0, bodyBytes.Length, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        var digestHex = Convert.ToHexString(sha.Hash ?? []).ToLowerInvariant();
        if (digestHex.Length > 16) digestHex = digestHex[..16];

        RawAssets = rawAssets;
        GuideMarkdown = rawAssets.TryGetValue("docs/guides/guide.md", out var gm) ? gm : "";

        RulesJson = TryParseObj(rawAssets.GetValueOrDefault("config/phase-rules.json"));
        GlossaryJson = TryParseObj(rawAssets.GetValueOrDefault("config/civil-engineering-glossary.json"));
        StructuralKnowledgeJson = TryParseObj(rawAssets.GetValueOrDefault("config/structural-training/structural_knowledge.json"));
        StructuralValidationJson = TryParseObj(rawAssets.GetValueOrDefault("config/structural-training/structural_validation_rules.json"));

        var defs = RulesJson?["defaults"] as JsonObject;
        var inv = RulesJson?["invariants"] as JsonObject;
        var guidePath = ResolveAsset(rootDirectory, Path.Combine("docs", "guides", "guide.md"));
        var rulesPath = ResolveAsset(rootDirectory, Path.Combine("config", "phase-rules.json"));

        Summary = new AutonomousGuideSummary
        {
            Loaded = RulesJson is not null && GuideMarkdown.Length > 0,
            SchemaVersion = RulesJson?["schemaVersion"]?.GetValue<string>() ?? "1.0",
            Scope = RulesJson?["scope"]?.GetValue<string>() ?? "structure-phase-1",
            PortableBrandNewDevice = RulesJson?["portableBrandNewDevice"]?.GetValue<bool>() ?? true,
            GuidePath = guidePath is not null ? Path.GetFileName(guidePath) : null,
            RulesPath = rulesPath is not null ? Path.GetFileName(rulesPath) : null,
            GuideCharCount = GuideMarkdown.Length,
            LoadedAssetCount = loadedList.Count,
            KnowledgeSha256 = digestHex,
            LoadedAssets = loadedList,
            Standards = ReadStringArray(StructuralKnowledgeJson?["standards"]),
            BuildSequence = ReadStringArray(RulesJson?["buildSequence"]),
            IntakePrecedence = ReadStringArray(RulesJson?["intakePrecedence"]),
            Phase2Deferred = ReadStringArray(RulesJson?["phase2Deferred"]),
            DefaultExteriorWallIn = ReadDouble(defs, "exteriorWallThicknessIn", 10.0),
            DefaultInteriorWallIn = ReadDouble(defs, "interiorWallThicknessIn", 5.0),
            MinOpeningJambClearanceFt = ReadDouble(defs, "minOpeningJambClearanceFt", 0.90),
            UpperFloorZeroFootingsElevationFt = ReadDouble(inv, "upperFloorZeroFootingsElevationFt", 0.10),
            WetAreaSlabOffsetIn = ReadDouble(defs, "wetAreaSlabOffsetIn", -5.0),
            WetAreaKeywords = ReadStringArray(defs?["wetAreaKeywords"], ["bath", "bathroom", "toilet", "wc", "washroom", "shower"])
        };
    }

    public static AutonomousGuideLoader LoadDefault()
    {
        lock (DefaultLock)
        {
            if (_defaultInstance is not null && _defaultInstance.Summary.Loaded)
                return _defaultInstance;

            var dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8; i++)
            {
                if (Directory.Exists(Path.Combine(dir, "docs", "guides")) || Directory.Exists(Path.Combine(dir, "config")))
                {
                    var cand = new AutonomousGuideLoader(dir);
                    if (cand.Summary.LoadedAssetCount > 0)
                    {
                        _defaultInstance = cand;
                        return cand;
                    }
                }
                var parent = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
                if (string.IsNullOrEmpty(parent) || parent == dir) break;
                dir = parent;
            }
            _defaultInstance = new AutonomousGuideLoader(AppContext.BaseDirectory);
            return _defaultInstance;
        }
    }

    public string BuildPromptDigest() => BuildTaskDigest("extraction");

    public string BuildTaskDigest(string task)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Beamforge Autonomous Rules (schema={Summary.SchemaVersion}, scope={Summary.Scope}, portable={Summary.PortableBrandNewDevice}, assets={Summary.LoadedAssetCount}, sha={Summary.KnowledgeSha256}):");
        sb.AppendLine($"- Defaults: W1={Summary.DefaultExteriorWallIn:0.##}in, W2={Summary.DefaultInteriorWallIn:0.##}in, C1 matches W1, wet-area slab offset={Summary.WetAreaSlabOffsetIn:0.##}in, min opening-to-column jamb={Summary.MinOpeningJambClearanceFt:0.00}ft.");
        sb.AppendLine($"- Upper floor footing cutoff: levelElevationFt > {Summary.UpperFloorZeroFootingsElevationFt:0.00} => ZERO footings.");
        if (Summary.Standards.Count > 0)
            sb.AppendLine("- Standards (verify_edition=true): " + string.Join(", ", Summary.Standards));

        var elevObj = GlossaryJson?["elevationAbbreviations"] as JsonObject;
        if (elevObj is not null)
        {
            var elevTerms = elevObj
                .Take(10)
                .Select(kv => $"{kv.Key}={kv.Value?.GetValue<string>()?.Split('(')[0].Trim()}");
            sb.AppendLine("- Elevation terms: " + string.Join(", ", elevTerms));
        }

        var layerObj = GlossaryJson?["aiaNcsLayerMap"] as JsonObject;
        if (layerObj is not null)
        {
            var layers = layerObj
                .Select(kv => $"{kv.Key}->{(kv.Value as JsonObject)?["beamforgeCode"]?.GetValue<string>() ?? ""}")
                .Where(s => !s.EndsWith("->"));
            sb.AppendLine("- AIA/NCS layer map: " + string.Join(", ", layers));
        }

        var sysObj = GlossaryJson?["structuralSystemConcepts"] as JsonObject;
        var systems = sysObj?["systems"] as JsonObject;
        if (systems is not null)
            sb.AppendLine("- Structural systems: GLRS (gravity), LLRS (lateral 75/25 dual), FD (rigid floor diaphragm at shared Level elevations).");

        var rfiRule = StructuralKnowledgeJson?["rule"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(rfiRule))
            sb.AppendLine("- RFI rule: " + rfiRule);

        if (task == "verification" && sysObj?["exactZStackEnvelope"] is JsonObject zEnv)
            sb.AppendLine($"- Exact Z-Stack: slab={zEnv["slab"]?.GetValue<string>()}; beam={zEnv["beam"]?.GetValue<string>()}; column={zEnv["column"]?.GetValue<string>()}; wall={zEnv["wall"]?.GetValue<string>()}.");

        if (Summary.BuildSequence.Count > 0)
            sb.AppendLine("- Build sequence: " + string.Join(" -> ", Summary.BuildSequence));
        if (Summary.IntakePrecedence.Count > 0)
            sb.AppendLine("- Intake precedence: " + string.Join(" > ", Summary.IntakePrecedence));
        if (GuideMarkdown.Length > 0)
        {
            var headings = GuideMarkdown
                .Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.StartsWith("## "))
                .Select(l => l[3..].Trim())
                .TakeLast(4)
                .ToList();
            if (headings.Count > 0)
                sb.AppendLine("- Latest Guide headings: " + string.Join(" | ", headings));
        }
        sb.AppendLine("- Safety: never invent silent scale defaults; require explicit confirmation for destructive/model mutations; never execute arbitrary AI Python.");
        return sb.ToString().Trim();
    }

    public MemberRfiValidation ValidateMemberRecord(JsonObject record)
    {
        var type = (record["type"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
        var mark = (record["mark"]?.GetValue<string>() ?? "UNKNOWN").Trim();
        var source = (record["source"]?.GetValue<string>() ?? "").Trim();
        var reqMap = StructuralKnowledgeJson?["requiredForDetailing"] as JsonObject;
        var required = ReadStringArray(reqMap?[type]);

        var missing = new List<string>();
        foreach (var fld in required)
        {
            if (!record.TryGetPropertyValue(fld, out var node) || node is null ||
                (node is JsonValue jv && jv.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s)))
                missing.Add(fld);
        }
        if (string.IsNullOrWhiteSpace(source))
            missing.Add("source");

        if (missing.Count > 0)
        {
            return new MemberRfiValidation(
                false, mark, type, "revision_cloud_rfi", missing,
                $"RFI: Member '{mark}' ({type}) missing {string.Join(", ", missing)}. Stop detailing this member; do not invent values.");
        }
        return new MemberRfiValidation(true, mark, type, "approved", [], "");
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
