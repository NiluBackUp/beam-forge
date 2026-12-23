using System.Text;
using System.Text.Json;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;

namespace Beamforge.Core.AI;

public sealed record DecisionTrainingExample(
    string Task,
    string ProjectId,
    string ElementId,
    double[] Features,
    int Label, // 1 = yes/enforce/keep, 0 = no/reject
    string Source,
    string Domain = ProjectDomainClassifier.BuildingResidential);

public sealed record TaskEvalMetrics(
    int Count,
    int Positives,
    double Accuracy,
    double Precision,
    double Recall,
    double F1,
    double BrierScore);

public sealed record TrainedBinaryTaskModel(
    string Task,
    string[] FeatureNames,
    double[] Means,
    double[] Stds,
    double[] Weights,
    double Bias,
    TaskEvalMetrics TrainMetrics,
    TaskEvalMetrics ValidationMetrics)
{
    public double PredictProbability(double[] features)
    {
        if (features.Length != Weights.Length)
            throw new ArgumentException($"Task '{Task}' expects {Weights.Length} features, got {features.Length}.");
        double z = Bias;
        for (int i = 0; i < Weights.Length; i++)
        {
            double std = Stds[i] > 1e-9 ? Stds[i] : 1.0;
            double x = (features[i] - Means[i]) / std;
            z += Weights[i] * x;
        }
        return LocalDecisionTrainer.Sigmoid(z);
    }

    public (string Label, double Confidence, bool NeedsUserSelection) Predict(double[] features, double threshold = 0.70)
    {
        double pYes = PredictProbability(features);
        string label = pYes >= 0.5 ? "yes" : "no";
        double conf = pYes >= 0.5 ? pYes : 1.0 - pYes;
        return (label, conf, conf < threshold);
    }
}

public sealed record DomainDecisionModel(
    string Domain,
    int ProjectCount,
    int TrainProjectCount,
    int ValidationProjectCount,
    Dictionary<string, TrainedBinaryTaskModel> Tasks);

public sealed record LocalDecisionModelArtifact(
    string SchemaVersion,
    string TrainedAtUtc,
    int ProjectCount,
    int TotalExamples,
    int TrainProjectCount,
    int ValidationProjectCount,
    string LicenceNote,
    Dictionary<string, TrainedBinaryTaskModel> Tasks,
    Dictionary<string, DomainDecisionModel>? Domains = null)
{
    /// <summary>
    /// Predicts with the domain-isolated bucket when <paramref name="domain"/> is given.
    /// A requested domain never falls back to the residential legacy <see cref="Tasks"/> bucket:
    /// a missing domain bucket or missing task in that domain throws instead of guessing.
    /// Only legacy no-domain callers (residential data / old tests) use <see cref="Tasks"/>.
    /// </summary>
    public (string Label, double Confidence, bool NeedsUserSelection) Predict(
        string task, double[] features, double threshold = 0.70, string? domain = null)
    {
        static TrainedBinaryTaskModel? Find(Dictionary<string, TrainedBinaryTaskModel>? tasks, string key) =>
            tasks is null
                ? null
                : tasks.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;

        if (!string.IsNullOrWhiteSpace(domain))
        {
            var bucket = Domains?.FirstOrDefault(kv => kv.Key.Equals(domain, StringComparison.OrdinalIgnoreCase)).Value;
            if (bucket is null)
                throw new KeyNotFoundException($"No trained local model bucket for domain '{domain}'.");
            var scoped = Find(bucket.Tasks, task)
                ?? throw new KeyNotFoundException($"No trained local model for task '{task}' in domain '{domain}'.");
            return scoped.Predict(features, threshold);
        }

        var legacy = Find(Tasks, task)
            ?? throw new KeyNotFoundException($"No trained local model for task '{task}'.");
        return legacy.Predict(features, threshold);
    }
}

/// <summary>
/// Pure-C# multi-project training corpus builder and offline L2-regularized logistic regression trainer.
/// Uses 100% Beamforge-owned procedural projects + read-only approved fixtures (zero NC datasets,
/// zero Python/GPU dependency). Splits strictly by projectId to avoid data leakage.
/// </summary>
public static class LocalDecisionTrainer
{
    private static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private static readonly JsonSerializerOptions PrettyJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static readonly Dictionary<string, string[]> TaskFeatureNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["is_exterior_wall"] = ["thicknessRatioToMax", "isOnPerimeterX", "isOnPerimeterY", "lengthFt", "isStructuralFlag"],
        ["column_has_footing"] = ["widthIn", "areaSqIn", "isExteriorPerimeter", "connectedWallCount", "connectedBeamCount", "isUpperFloor"],
        ["opening_clashes_column"] = ["widthFt", "nearestColDistFt", "clearanceFt", "hostWallLengthFt", "isDoor"],
        ["keep_slab"] = ["areaSqFt", "isOutdoorKind", "hasAccessDoor", "thicknessIn"],
        ["needs_overhead_beam"] = ["spanFt", "connectsTwoColumns", "isPerimeter", "wallThicknessIn"],
        // Constructability / clash corpus (synthetic Beamforge projects only; no external dataset rows).
        ["window_sill_valid"] = ["sillIn", "heightIn", "lintelIn", "floorHeightFt", "isExterior"],
        ["opening_host_wall_valid"] = ["hostExists", "hostWallLengthFt", "openingWidthFt", "edgeClearanceFt", "openingHeightFt"],
        ["opening_fits_host_wall"] = ["openingWidthFt", "openingHeightFt", "sillFt", "hostWallHeightFt", "hostWallLengthFt"],
        ["mep_clearance_ok"] = ["ductWidthFt", "ductHeightFt", "clearanceToColumnFt", "clearanceToBeamFt", "clearanceToWallFt"],
        ["equipment_access_ok"] = ["equipmentWidthFt", "equipmentDepthFt", "clearanceToWallFt", "clearanceToDoorFt", "accessAisleFt"]
    };

    public const double MinWindowSillIn = 36.0;
    public const double MinOpeningEdgeClearanceFt = 0.25;
    public const double MinMepClearanceFt = 0.5;
    public const double MinEquipmentWallClearanceFt = 0.5;
    public const double MinEquipmentDoorClearanceFt = 3.0;
    public const double MinEquipmentAisleFt = 3.0;

    public static double Sigmoid(double z)
    {
        if (z >= 35.0) return 1.0;
        if (z <= -35.0) return 0.0;
        return 1.0 / (1.0 + Math.Exp(-z));
    }

    /// <summary>
    /// Extracts typed, balanced decision training examples from procedural projects plus read-only fixtures.
    /// </summary>
    public static (List<DecisionTrainingExample> Examples, int ProjectCount) BuildMultiProjectCorpus(
        string? repoRoot = null,
        int proceduralProjectCount = 60,
        int seed = 2026)
    {
        var allProjects = new List<(string ProjectId, FloorExtraction Plan, string Source, string Domain)>();
        foreach (var (projId, plan) in SyntheticPlanBenchmark.GenerateProceduralProjects(proceduralProjectCount, seed))
        {
            allProjects.Add((projId, plan, $"synthetic:{projId}", SyntheticPlanBenchmark.DomainForProjectId(projId)));
        }

        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            var fixturesDir = Path.Combine(repoRoot, "tests", "fixtures");
            if (Directory.Exists(fixturesDir))
            {
                foreach (var path in Directory.GetFiles(fixturesDir, "*.expected.json").OrderBy(p => p))
                {
                    var json = File.ReadAllText(path);
                    var fx = JsonSerializer.Deserialize<FloorExtraction>(json, JsonDefaults.Options);
                    if (fx is null || fx.Walls.Count == 0) continue;
                    string fname = Path.GetFileName(path);
                    allProjects.Add(($"fixture:{fname}", fx, $"fixture:{fname}", ProjectDomainClassifier.BuildingResidential));
                }
            }
        }

        var examples = new List<DecisionTrainingExample>();
        var rng = new Random(seed + 77);
        foreach (var (projId, plan, source, domain) in allProjects)
        {
            examples.AddRange(ExtractExamplesFromPlan(projId, plan, source, domain, rng));
        }

        return (examples, allProjects.Count);
    }

    private static List<DecisionTrainingExample> ExtractExamplesFromPlan(
        string projId, FloorExtraction plan, string source, string domain, Random rng)
    {
        var list = new List<DecisionTrainingExample>();
        if (plan.Walls.Count == 0) return list;

        double minX = plan.Walls.Min(w => Math.Min(w.StartFt.X, w.EndFt.X));
        double maxX = plan.Walls.Max(w => Math.Max(w.StartFt.X, w.EndFt.X));
        double minY = plan.Walls.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y));
        double maxY = plan.Walls.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y));
        double maxThk = Math.Max(1.0, plan.Walls.Max(w => w.ThicknessIn));

        // 1. is_exterior_wall
        foreach (var w in plan.Walls)
        {
            bool isExt = string.Equals(w.Kind, "external", StringComparison.OrdinalIgnoreCase);
            bool onPerimX = Math.Abs(w.StartFt.X - minX) < 0.75 || Math.Abs(w.StartFt.X - maxX) < 0.75 ||
                            Math.Abs(w.EndFt.X - minX) < 0.75 || Math.Abs(w.EndFt.X - maxX) < 0.75;
            bool onPerimY = Math.Abs(w.StartFt.Y - minY) < 0.75 || Math.Abs(w.StartFt.Y - maxY) < 0.75 ||
                            Math.Abs(w.EndFt.Y - minY) < 0.75 || Math.Abs(w.EndFt.Y - maxY) < 0.75;
            double len = Dist(w.StartFt, w.EndFt);
            list.Add(new DecisionTrainingExample(
                "is_exterior_wall", projId, w.BfId,
                [w.ThicknessIn / maxThk, onPerimX ? 1.0 : 0.0, onPerimY ? 1.0 : 0.0, len, w.IsStructural ? 1.0 : 0.0],
                isExt ? 1 : 0, source, domain));
        }

        // 2. column_has_footing (real positives + explicit unfooted interior non-structural post negatives + upper-floor no-footing rule)
        bool isUpperFloor = plan.FloorName.Contains("Level 2", StringComparison.OrdinalIgnoreCase) ||
                            plan.FloorName.Contains("Level 3", StringComparison.OrdinalIgnoreCase) ||
                            plan.FloorName.Contains("Second Floor", StringComparison.OrdinalIgnoreCase) ||
                            plan.FloorName.Contains("Upper", StringComparison.OrdinalIgnoreCase) ||
                            (plan.Columns.Count > 0 && plan.Footings.Count == 0);
        var ftgCols = plan.Footings
            .Where(f => !string.IsNullOrWhiteSpace(f.ColumnBfId))
            .Select(f => f.ColumnBfId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var c in plan.Columns)
        {
            int wallHits = plan.Walls.Count(w => PointToSegmentDist(c.CenterFt, w.StartFt, w.EndFt) < 1.0);
            int beamHits = plan.Beams.Count(b =>
                string.Equals(b.StartColumnBfId, c.BfId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(b.EndColumnBfId, c.BfId, StringComparison.OrdinalIgnoreCase));
            bool onPerim = Math.Abs(c.CenterFt.X - minX) < 1.0 || Math.Abs(c.CenterFt.X - maxX) < 1.0 ||
                           Math.Abs(c.CenterFt.Y - minY) < 1.0 || Math.Abs(c.CenterFt.Y - maxY) < 1.0;
            bool hasFtg = !isUpperFloor && ftgCols.Contains(c.BfId);
            list.Add(new DecisionTrainingExample(
                "column_has_footing", projId, c.BfId,
                [c.WidthIn, c.WidthIn * c.DepthIn, onPerim ? 1.0 : 0.0, wallHits, beamHits, isUpperFloor ? 1.0 : 0.0],
                hasFtg ? 1 : 0, source, domain));
            // Paired upper-floor negative example on every procedural ground floor column so model learns the real stacking rule
            if (!isUpperFloor && source.StartsWith("synthetic:", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new DecisionTrainingExample(
                    "column_has_footing", projId, $"{c.BfId}-L2",
                    [c.WidthIn, c.WidthIn * c.DepthIn, onPerim ? 1.0 : 0.0, wallHits, beamHits, 1.0],
                    0, source + ":upper", domain));
            }
        }
        // Add synthetic interior non-bearing post (negative) so classifier learns real structural footing boundary
        double postW = 4.0 + rng.NextDouble() * 2.5;
        list.Add(new DecisionTrainingExample(
            "column_has_footing", projId, $"{projId}-NEG-POST",
            [postW, postW * postW, 0.0, rng.Next(0, 2), 0.0, 0.0],
            0, source + ":neg", domain));

        // 3. opening_clashes_column (real openings + hard-negative jamb-clash pair)
        var wallsById = plan.Walls.ToDictionary(w => w.BfId, StringComparer.OrdinalIgnoreCase);
        foreach (var op in plan.Openings)
        {
            wallsById.TryGetValue(op.HostWallBfId, out var host);
            double hostLen = host is null ? 10.0 : Dist(host.StartFt, host.EndFt);
            double wFt = op.WidthIn / 12.0;
            double nearest = double.MaxValue;
            double minClear = double.MaxValue;
            foreach (var c in plan.Columns)
            {
                double d = Dist(op.CenterFt, c.CenterFt);
                double colHalf = Math.Max(c.WidthIn, c.DepthIn) / 24.0;
                double clear = d - (wFt * 0.5 + colHalf);
                if (d < nearest) nearest = d;
                if (clear < minClear) minClear = clear;
            }
            if (plan.Columns.Count == 0) { nearest = 20.0; minClear = 15.0; }
            bool clashes = minClear < 0.75;
            list.Add(new DecisionTrainingExample(
                "opening_clashes_column", projId, op.BfId,
                [wFt, nearest, minClear, hostLen, op.Kind == "door" ? 1.0 : 0.0],
                clashes ? 1 : 0, source, domain));
        }
        // Deliberate tight jamb clash example per project (< 0.5 ft clearance)
        double tightW = 2.5 + rng.NextDouble() * 1.5;
        double tightClear = -0.3 + rng.NextDouble() * 0.75;
        double tightDist = tightW * 0.5 + 0.6 + tightClear;
        list.Add(new DecisionTrainingExample(
            "opening_clashes_column", projId, $"{projId}-POS-CLASH",
            [tightW, tightDist, tightClear, 8.0 + rng.NextDouble() * 6.0, rng.Next(0, 2)],
            1, source + ":clash", domain));

        // 4. keep_slab (ground slab keep=1, unenclosed outdoor terrace/patio/deck/porch keep=0)
        foreach (var sl in plan.Slabs)
        {
            string k = (sl.Kind ?? "").ToLowerInvariant();
            bool isOutdoor = k is "terrace" or "balcony" or "patio" or "deck" or "porch";
            double area = PolygonArea(sl.PolygonFt);
            list.Add(new DecisionTrainingExample(
                "keep_slab", projId, sl.BfId,
                [area, isOutdoor ? 1.0 : 0.0, isOutdoor ? 0.0 : 1.0, sl.ThicknessIn],
                isOutdoor ? 0 : 1, source, domain));
        }

        // 5. needs_overhead_beam (real beams=1, short un-beamed interior stub walls=0)
        foreach (var b in plan.Beams)
        {
            double span = Dist(b.StartFt, b.EndFt);
            bool twoCols = !string.IsNullOrWhiteSpace(b.StartColumnBfId) && !string.IsNullOrWhiteSpace(b.EndColumnBfId);
            bool onPerim = Math.Abs(b.StartFt.X - minX) < 1.0 || Math.Abs(b.StartFt.X - maxX) < 1.0 ||
                           Math.Abs(b.StartFt.Y - minY) < 1.0 || Math.Abs(b.StartFt.Y - maxY) < 1.0;
            list.Add(new DecisionTrainingExample(
                "needs_overhead_beam", projId, b.BfId,
                [span, twoCols ? 1.0 : 0.0, onPerim ? 1.0 : 0.0, b.WidthIn],
                1, source, domain));
        }
        // Negative example: short interior non-bearing partition without column endpoints
        list.Add(new DecisionTrainingExample(
            "needs_overhead_beam", projId, $"{projId}-NEG-STUB",
            [2.0 + rng.NextDouble() * 3.0, 0.0, 0.0, 4.5 + rng.NextDouble() * 3.0],
            0, source + ":neg", domain));

        // 6. Constructability / clash corpus: window sill, host wall, opening fit, MEP clearance.
        // All labels are computed from explicit Beamforge rules on Beamforge-owned synthetic geometry.
        foreach (var op in plan.Openings)
        {
            bool hostExists = wallsById.TryGetValue(op.HostWallBfId, out var hostWall);
            double hostLen = hostWall is null ? 0.0 : Dist(hostWall.StartFt, hostWall.EndFt);
            double hostHeightFt = hostWall?.HeightFt ?? 10.0;
            double wFt = op.WidthIn / 12.0;
            double hFt = op.HeightIn / 12.0;
            double sillFt = op.SillIn / 12.0;
            double edgeClearanceFt = -1.0;
            if (hostWall is not null)
            {
                double vx = hostWall.EndFt.X - hostWall.StartFt.X, vy = hostWall.EndFt.Y - hostWall.StartFt.Y;
                double l2 = vx * vx + vy * vy;
                double t = l2 < 1e-9 ? 0.0 : Math.Clamp(((op.CenterFt.X - hostWall.StartFt.X) * vx + (op.CenterFt.Y - hostWall.StartFt.Y) * vy) / l2, 0.0, 1.0);
                double along = t * hostLen;
                edgeClearanceFt = Math.Min(along, hostLen - along) - wFt * 0.5;
            }
            bool isExterior = hostWall is not null && string.Equals(hostWall.Kind, "external", StringComparison.OrdinalIgnoreCase);

            if (string.Equals(op.Kind, "window", StringComparison.OrdinalIgnoreCase))
            {
                bool sillValid = op.SillIn >= MinWindowSillIn &&
                                 op.SillIn + op.HeightIn <= op.LintelIn + 0.5 &&
                                 op.LintelIn <= hostHeightFt * 12.0 + 0.5;
                list.Add(new DecisionTrainingExample(
                    "window_sill_valid", projId, op.BfId,
                    [op.SillIn, op.HeightIn, op.LintelIn, hostHeightFt, isExterior ? 1.0 : 0.0],
                    sillValid ? 1 : 0, source + ":constructability", domain));
            }

            bool hostValid = hostExists && wFt > 0 && edgeClearanceFt >= MinOpeningEdgeClearanceFt;
            list.Add(new DecisionTrainingExample(
                "opening_host_wall_valid", projId, op.BfId,
                [hostExists ? 1.0 : 0.0, hostLen, wFt, edgeClearanceFt, hFt],
                hostValid ? 1 : 0, source + ":constructability", domain));

            bool fits = hostExists && wFt > 0 && hFt > 0 && sillFt >= 0 &&
                        wFt <= hostLen + 0.01 && sillFt + hFt <= hostHeightFt + 0.01;
            list.Add(new DecisionTrainingExample(
                "opening_fits_host_wall", projId, op.BfId,
                [wFt, hFt, sillFt, hostHeightFt, hostLen],
                fits ? 1 : 0, source + ":constructability", domain));
        }

        // Paired constructability negatives so every project teaches the rule boundary.
        double lowSill = 10.0 + rng.NextDouble() * 20.0;
        list.Add(new DecisionTrainingExample(
            "window_sill_valid", projId, $"{projId}-NEG-LOWSILL",
            [lowSill, 48.0, lowSill + 48.0, 10.0, 1.0],
            0, source + ":constructability", domain));
        double badLintel = 70.0 + rng.NextDouble() * 15.0;
        list.Add(new DecisionTrainingExample(
            "window_sill_valid", projId, $"{projId}-NEG-HEAD",
            [48.0, 48.0, badLintel, 10.0, 1.0],
            0, source + ":constructability", domain));
        list.Add(new DecisionTrainingExample(
            "opening_host_wall_valid", projId, $"{projId}-NEG-ORPHAN",
            [0.0, 12.0, 3.0, -1.0, 4.0],
            0, source + ":constructability", domain));
        list.Add(new DecisionTrainingExample(
            "opening_host_wall_valid", projId, $"{projId}-NEG-EDGE",
            [1.0, 10.0 + rng.NextDouble() * 4.0, 4.0, 0.05 + rng.NextDouble() * 0.1, 4.0],
            0, source + ":constructability", domain));
        list.Add(new DecisionTrainingExample(
            "opening_fits_host_wall", projId, $"{projId}-NEG-WIDE",
            [14.0 + rng.NextDouble() * 4.0, 4.0, 4.0, 10.0, 12.0],
            0, source + ":constructability", domain));
        list.Add(new DecisionTrainingExample(
            "opening_fits_host_wall", projId, $"{projId}-NEG-TALL",
            [3.0, 6.5 + rng.NextDouble() * 1.5, 4.0, 8.0 + rng.NextDouble() * 1.0, 12.0],
            0, source + ":constructability", domain));

        // MEP clearance corpus. Real plans in this repo carry no MEP runs (the MEP agent never invents
        // elements), so these are rule-generated constructability examples under the same projectId.
        for (int k = 0; k < 4; k++)
        {
            double ductW = Math.Round(0.8 + rng.NextDouble() * 1.8, 2);
            double ductH = Math.Round(0.6 + rng.NextDouble() * 1.4, 2);
            bool valid = k < 2;
            double colClear, beamClear, wallClear;
            if (valid)
            {
                colClear = Math.Round(MinMepClearanceFt + 0.35 + rng.NextDouble() * 2.2, 2);
                beamClear = Math.Round(MinMepClearanceFt + 0.35 + rng.NextDouble() * 1.9, 2);
                wallClear = Math.Round(MinMepClearanceFt + 0.3 + rng.NextDouble() * 1.4, 2);
            }
            else if (k == 2)
            {
                colClear = Math.Round(-0.5 + rng.NextDouble() * 0.85, 2); // -0.50..0.35 ft column clash
                beamClear = Math.Round(MinMepClearanceFt + 0.35 + rng.NextDouble() * 1.5, 2);
                wallClear = Math.Round(MinMepClearanceFt + 0.3 + rng.NextDouble() * 1.0, 2);
            }
            else
            {
                colClear = Math.Round(MinMepClearanceFt + 0.35 + rng.NextDouble() * 1.5, 2);
                beamClear = Math.Round(-0.5 + rng.NextDouble() * 0.85, 2); // -0.50..0.35 ft beam clash
                wallClear = Math.Round(MinMepClearanceFt + 0.3 + rng.NextDouble() * 1.0, 2);
            }
            bool mepOk = colClear >= MinMepClearanceFt && beamClear >= MinMepClearanceFt && wallClear >= MinMepClearanceFt;
            list.Add(new DecisionTrainingExample(
                "mep_clearance_ok", projId, $"{projId}-MEP-{k + 1}",
                [ductW, ductH, colClear, beamClear, wallClear],
                mepOk ? 1 : 0, source + ":mep-clearance", domain));
        }

        // Equipment access corpus (mechanical equipment service space and access aisle).
        // Rule-generated under the same projectId because extracted plans carry no equipment schedule.
        for (int k = 0; k < 4; k++)
        {
            double eqW = Math.Round(1.5 + rng.NextDouble() * 4.0, 2);
            double eqD = Math.Round(1.5 + rng.NextDouble() * 3.0, 2);
            bool valid = k < 2;
            double wallClear, doorClear, aisle;
            if (valid)
            {
                wallClear = Math.Round(MinEquipmentWallClearanceFt + 0.15 + rng.NextDouble() * 2.0, 2);
                doorClear = Math.Round(MinEquipmentDoorClearanceFt + 0.2 + rng.NextDouble() * 3.0, 2);
                aisle = Math.Round(MinEquipmentAisleFt + 0.2 + rng.NextDouble() * 2.5, 2);
            }
            else if (k == 2)
            {
                wallClear = Math.Round(0.05 + rng.NextDouble() * 0.35, 2); // 0.05..0.40 ft tight wall gap
                doorClear = Math.Round(MinEquipmentDoorClearanceFt + 0.2 + rng.NextDouble() * 2.0, 2);
                aisle = Math.Round(MinEquipmentAisleFt + 0.2 + rng.NextDouble() * 1.5, 2);
            }
            else
            {
                wallClear = Math.Round(MinEquipmentWallClearanceFt + 0.15 + rng.NextDouble() * 1.5, 2);
                doorClear = Math.Round(MinEquipmentDoorClearanceFt + 0.2 + rng.NextDouble() * 2.0, 2);
                aisle = Math.Round(0.5 + rng.NextDouble() * 2.0, 2); // 0.5..2.5 ft blocked aisle
            }
            bool accessOk = wallClear >= MinEquipmentWallClearanceFt && doorClear >= MinEquipmentDoorClearanceFt && aisle >= MinEquipmentAisleFt;
            list.Add(new DecisionTrainingExample(
                "equipment_access_ok", projId, $"{projId}-EQ-{k + 1}",
                [eqW, eqD, wallClear, doorClear, aisle],
                accessOk ? 1 : 0, source + ":equipment-access", domain));
        }

        return list;
    }

    public static LocalDecisionModelArtifact TrainAndEvaluate(
        IReadOnlyList<DecisionTrainingExample> examples,
        double validationFraction = 0.20,
        int epochs = 350,
        double learningRate = 0.25,
        double l2 = 0.01)
    {
        var allProjects = examples.Select(e => e.ProjectId).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p).ToList();
        int valProjCount = Math.Max(1, (int)Math.Round(allProjects.Count * validationFraction));

        // Per-domain isolated training buckets with their own projectId split (zero cross-domain mixing).
        var domains = new Dictionary<string, DomainDecisionModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in examples.GroupBy(e => string.IsNullOrWhiteSpace(e.Domain)
                     ? ProjectDomainClassifier.BuildingResidential
                     : e.Domain))
        {
            string domain = grp.Key;
            var domProjects = grp.Select(e => e.ProjectId).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p).ToList();
            var drng = new Random(42);
            var domShuffled = domProjects.OrderBy(_ => drng.Next()).ToList();
            int dValCount = Math.Max(1, (int)Math.Round(domProjects.Count * validationFraction));
            if (domProjects.Count > 1 && dValCount >= domProjects.Count) dValCount = domProjects.Count - 1;
            var dValProjects = domShuffled.Take(dValCount).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var dTasks = new Dictionary<string, TrainedBinaryTaskModel>(StringComparer.OrdinalIgnoreCase);
            foreach (var (task, featNames) in TaskFeatureNames)
            {
                var taskRows = grp.Where(e => e.Task.Equals(task, StringComparison.OrdinalIgnoreCase)).ToList();
                if (taskRows.Count < 10) continue;
                var trainRows = taskRows.Where(e => !dValProjects.Contains(e.ProjectId)).ToList();
                var valRows = taskRows.Where(e => dValProjects.Contains(e.ProjectId)).ToList();
                if (trainRows.Count < 5 || valRows.Count < 2) continue;
                dTasks[task] = TrainSingleBinaryTask(task, featNames, trainRows, valRows, epochs, learningRate, l2);
            }
            domains[domain] = new DomainDecisionModel(
                domain, domProjects.Count, domProjects.Count - dValCount, dValCount, dTasks);
        }

        // Legacy `Tasks` stays the residential bucket for existing callers; domain callers pass `domain`.
        // DecisionTrainingExample defaults Domain to building_residential, so legacy data lands there too.
        var legacyTasks = domains.TryGetValue(ProjectDomainClassifier.BuildingResidential, out var resBucket)
            ? resBucket.Tasks
            : new Dictionary<string, TrainedBinaryTaskModel>(StringComparer.OrdinalIgnoreCase);

        return new LocalDecisionModelArtifact(
            "1.2.0",
            DateTimeOffset.UtcNow.ToString("o"),
            allProjects.Count,
            examples.Count,
            allProjects.Count - valProjCount,
            valProjCount,
            "100% Beamforge-owned synthetic procedural projects + read-only repo fixtures, split strictly by projectId and isolated per domain. Constructability/MEP/equipment examples are rule-generated under the same projectId. Zero external dataset rows: CubiCasa5K (CC BY-NC 4.0) and ResPlan (CC BY 4.0 data / MIT code) were licence-audited only, no code or data copied; unlicensed repos are reference only.",
            legacyTasks,
            domains);
    }

    private static TrainedBinaryTaskModel TrainSingleBinaryTask(
        string task,
        string[] featNames,
        List<DecisionTrainingExample> trainRows,
        List<DecisionTrainingExample> valRows,
        int epochs,
        double lr,
        double l2)
    {
        int d = featNames.Length;
        int n = trainRows.Count;
        var means = new double[d];
        var stds = new double[d];

        for (int j = 0; j < d; j++)
        {
            double sum = 0;
            for (int i = 0; i < n; i++) sum += trainRows[i].Features[j];
            means[j] = sum / n;
            double v = 0;
            for (int i = 0; i < n; i++)
            {
                double diff = trainRows[i].Features[j] - means[j];
                v += diff * diff;
            }
            stds[j] = Math.Sqrt(v / n);
            if (stds[j] < 1e-6) stds[j] = 1.0;
        }

        var w = new double[d];
        double b = 0.0;
        var gw = new double[d];

        for (int ep = 0; ep < epochs; ep++)
        {
            Array.Clear(gw);
            double gb = 0.0;
            for (int i = 0; i < n; i++)
            {
                double z = b;
                var fx = trainRows[i].Features;
                for (int j = 0; j < d; j++) z += w[j] * ((fx[j] - means[j]) / stds[j]);
                double err = Sigmoid(z) - trainRows[i].Label;
                for (int j = 0; j < d; j++) gw[j] += err * ((fx[j] - means[j]) / stds[j]);
                gb += err;
            }
            double step = lr / n;
            for (int j = 0; j < d; j++) w[j] -= step * (gw[j] + l2 * w[j]);
            b -= step * gb;
        }

        var temp = new TrainedBinaryTaskModel(task, featNames, means, stds, w, b,
            new TaskEvalMetrics(0, 0, 0, 0, 0, 0, 0), new TaskEvalMetrics(0, 0, 0, 0, 0, 0, 0));
        var trM = Evaluate(temp, trainRows);
        var vaM = Evaluate(temp, valRows);
        return temp with { TrainMetrics = trM, ValidationMetrics = vaM };
    }

    private static TaskEvalMetrics Evaluate(TrainedBinaryTaskModel model, List<DecisionTrainingExample> rows)
    {
        int tp = 0, tn = 0, fp = 0, fn = 0, pos = 0;
        double brier = 0;
        foreach (var r in rows)
        {
            double p = model.PredictProbability(r.Features);
            int pred = p >= 0.5 ? 1 : 0;
            if (r.Label == 1) pos++;
            if (pred == 1 && r.Label == 1) tp++;
            else if (pred == 0 && r.Label == 0) tn++;
            else if (pred == 1 && r.Label == 0) fp++;
            else fn++;
            double diff = p - r.Label;
            brier += diff * diff;
        }
        double acc = rows.Count == 0 ? 0 : (double)(tp + tn) / rows.Count;
        double prec = (tp + fp) == 0 ? 1.0 : (double)tp / (tp + fp);
        double rec = (tp + fn) == 0 ? 1.0 : (double)tp / (tp + fn);
        double f1 = (prec + rec) == 0 ? 0.0 : 2.0 * prec * rec / (prec + rec);
        return new TaskEvalMetrics(
            rows.Count, pos,
            Math.Round(acc, 4), Math.Round(prec, 4), Math.Round(rec, 4), Math.Round(f1, 4),
            Math.Round(rows.Count == 0 ? 0 : brier / rows.Count, 5));
    }

    public static void ExportCorpusJsonl(IReadOnlyList<DecisionTrainingExample> examples, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var lines = new List<string>(examples.Count);
        foreach (var ex in examples)
        {
            var names = TaskFeatureNames[ex.Task];
            var featObj = new Dictionary<string, double>(names.Length);
            for (int i = 0; i < names.Length; i++) featObj[names[i]] = Math.Round(ex.Features[i], 4);
            lines.Add(JsonSerializer.Serialize(new
            {
                task = ex.Task,
                domain = string.IsNullOrWhiteSpace(ex.Domain) ? ProjectDomainClassifier.BuildingResidential : ex.Domain,
                projectId = ex.ProjectId,
                id = ex.ElementId,
                source = ex.Source,
                features = featObj,
                label = ex.Label == 1 ? "yes" : "no"
            }, CompactJson));
        }
        File.WriteAllLines(outputPath, lines, Encoding.UTF8);
    }

    public static void SaveModelArtifact(LocalDecisionModelArtifact artifact, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, JsonSerializer.Serialize(artifact, PrettyJson), Encoding.UTF8);
    }

    public static LocalDecisionModelArtifact LoadModelArtifact(string path) =>
        JsonSerializer.Deserialize<LocalDecisionModelArtifact>(File.ReadAllText(path), PrettyJson)
        ?? throw new InvalidDataException($"Invalid local decision model artifact: {path}");

    private static double Dist(Point2D a, Point2D b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double PointToSegmentDist(Point2D p, Point2D a, Point2D b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y;
        double l2 = vx * vx + vy * vy;
        if (l2 <= 1e-9) return Dist(p, a);
        double t = Math.Clamp(((p.X - a.X) * vx + (p.Y - a.Y) * vy) / l2, 0, 1);
        return Dist(p, new Point2D(a.X + t * vx, a.Y + t * vy));
    }

    private static double PolygonArea(IReadOnlyList<Point2D> pts)
    {
        if (pts.Count < 3) return 0;
        double s = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % pts.Count];
            s += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(s) * 0.5;
    }
}
