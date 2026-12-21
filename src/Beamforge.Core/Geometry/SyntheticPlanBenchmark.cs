using Beamforge.Core.Models;

namespace Beamforge.Core.Geometry;

public sealed record SyntheticStyleVariant(
    string Name,
    double PixelsPerFoot,
    double ExteriorThicknessIn,
    double InteriorThicknessIn,
    byte WallGrayLum,
    int NoiseAmplitude,
    int Seed);

public sealed record SyntheticBenchmarkCaseResult(
    string ArchetypeName,
    string VariantName,
    int ImageWidthPx,
    int ImageHeightPx,
    DetectionBenchmarkReport Report,
    bool Passed,
    List<string> Failures);

/// <summary>
/// Deterministic multi-project synthetic floor-plan generator and regression benchmark harness.
/// Renders normalized Beamforge FloorExtraction JSON across 13 distinct architectural archetypes
/// and varied wall thicknesses, poché gray levels, scales, and pixel noise with exact ground truth
/// (100% Beamforge-owned, commercial-safe, zero external libs, zero NC dataset shipping).
/// </summary>
public static class SyntheticPlanBenchmark
{
    public static IReadOnlyList<SyntheticStyleVariant> DefaultVariants { get; } =
    [
        new("clean-standard", 16.0, 15.0, 7.5, 148, 0, 101),
        new("thick-masonry-noisy", 16.0, 18.0, 9.0, 138, 6, 202),
        new("light-compact", 14.0, 12.0, 6.0, 158, 4, 303),
        new("highres-bold", 20.0, 16.0, 8.0, 126, 5, 404)
    ];

    public static IReadOnlyList<string> DefaultArchetypes { get; } =
    [
        "rect-3room",
        "l-shape-villa",
        "u-shape-courtyard",
        "corridor-apartment",
        "garage-porch-house",
        "commercial-frame-grid",
        "duplex-stepped-townhouse",
        "twin-wing-pavilion",
        "t-shape-offices",
        "warehouse-wide-bay",
        "dense-column-grid-hall",
        "h-shape-wing-building",
        "narrow-highrise"
    ];

    /// <summary>Maps each synthetic archetype to its isolated project domain.</summary>
    public static string DomainForArchetype(string archetype) => archetype switch
    {
        "rect-3room" or "l-shape-villa" or "u-shape-courtyard" or "corridor-apartment"
            or "garage-porch-house" or "duplex-stepped-townhouse" or "twin-wing-pavilion"
            => ProjectDomainClassifier.BuildingResidential,
        "commercial-frame-grid" or "t-shape-offices" or "dense-column-grid-hall"
            or "h-shape-wing-building" or "narrow-highrise"
            => ProjectDomainClassifier.BuildingCommercial,
        "warehouse-wide-bay" => ProjectDomainClassifier.IndustrialWarehouse,
        _ => throw new ArgumentException($"Unknown synthetic archetype '{archetype}'.", nameof(archetype))
    };

    /// <summary>Resolves the domain of a procedural/fixture projectId.</summary>
    public static string DomainForProjectId(string projectId)
    {
        foreach (var arch in DefaultArchetypes)
        {
            if (projectId.EndsWith("_" + arch, StringComparison.OrdinalIgnoreCase))
                return DomainForArchetype(arch);
        }
        return ProjectDomainClassifier.BuildingResidential;
    }

    /// <summary>Builds a canonical rectangular + T-partition reference plan with exact coordinates.</summary>
    public static FloorExtraction BuildCanonicalPlan(SyntheticStyleVariant v) =>
        BuildArchetypePlan("rect-3room", v);

    /// <summary>Builds one of 13 distinct architectural floor-plan project archetypes with exact coordinates.</summary>
    public static FloorExtraction BuildArchetypePlan(string archetype, SyntheticStyleVariant v)
    {
        double extT = v.ExteriorThicknessIn;
        double intT = v.InteriorThicknessIn;
        return archetype switch
        {
            "rect-3room" => BuildRect3Room(v, extT, intT),
            "l-shape-villa" => BuildLShapeVilla(v, extT, intT),
            "u-shape-courtyard" => BuildUShapeCourtyard(v, extT, intT),
            "corridor-apartment" => BuildCorridorApartment(v, extT, intT),
            "garage-porch-house" => BuildGaragePorchHouse(v, extT, intT),
            "commercial-frame-grid" => BuildCommercialFrameGrid(v, extT, intT),
            "duplex-stepped-townhouse" => BuildDuplexTownhouse(v, extT, intT),
            "twin-wing-pavilion" => BuildTwinWingPavilion(v, extT, intT),
            "t-shape-offices" => BuildTShapeOffices(v, extT, intT),
            "warehouse-wide-bay" => BuildWarehouseWideBay(v, extT, intT),
            "dense-column-grid-hall" => BuildDenseColumnGridHall(v, extT, intT),
            "h-shape-wing-building" => BuildHShapeWingBuilding(v, extT, intT),
            "narrow-highrise" => BuildNarrowHighrise(v, extT, intT),
            _ => throw new ArgumentException($"Unknown synthetic archetype '{archetype}'.", nameof(archetype))
        };
    }

    /// <summary>
    /// Generates a diverse procedural corpus of distinct building projects for local decision-model training.
    /// Each project uses a deterministic seed so train/validation splits are strictly by projectId (zero leakage).
    /// </summary>
    public static List<(string ProjectId, FloorExtraction Plan)> GenerateProceduralProjects(int projectCount = 60, int baseSeed = 2026)
    {
        var projects = new List<(string, FloorExtraction)>(projectCount);
        var rng = new Random(baseSeed);
        double[] extChoices = [9.0, 10.0, 12.0, 15.0, 16.0, 18.0, 20.0];
        double[] scaleChoices = [12.0, 14.0, 16.0, 18.0, 20.0];
        byte[] lumChoices = [120, 132, 142, 148, 156, 164];

        for (int i = 0; i < projectCount; i++)
        {
            string archetype = DefaultArchetypes[i % DefaultArchetypes.Count];
            double extT = extChoices[rng.Next(extChoices.Length)];
            double intT = Math.Round(extT * (rng.NextDouble() < 0.7 ? 0.5 : 0.45), 1);
            double ppf = scaleChoices[rng.Next(scaleChoices.Length)];
            byte lum = lumChoices[rng.Next(lumChoices.Length)];
            int noise = rng.Next(0, 7);
            var variant = new SyntheticStyleVariant($"proc-{i:D2}", ppf, extT, intT, lum, noise, baseSeed + i * 31);
            var plan = BuildArchetypePlan(archetype, variant);

            // Apply controlled geometry/size jitter per project so features span real architectural ranges
            double sx = 0.80 + rng.NextDouble() * 0.55; // 0.80x..1.35x
            double sy = 0.80 + rng.NextDouble() * 0.55;
            ScalePlan(plan, sx, sy, rng);

            string projId = $"synproj_{i + 1:D3}_{archetype}";
            plan.FloorName = projId;
            projects.Add((projId, plan));
        }
        return projects;
    }

    private static void ScalePlan(FloorExtraction plan, double sx, double sy, Random rng)
    {
        Point2D Sc(Point2D p) => new(Math.Round(p.X * sx, 2), Math.Round(p.Y * sy, 2));

        for (int i = 0; i < plan.Walls.Count; i++)
        {
            var w = plan.Walls[i];
            plan.Walls[i] = w with { StartFt = Sc(w.StartFt), EndFt = Sc(w.EndFt) };
        }
        for (int i = 0; i < plan.Columns.Count; i++)
        {
            var c = plan.Columns[i];
            plan.Columns[i] = c with { CenterFt = Sc(c.CenterFt) };
        }
        for (int i = 0; i < plan.Beams.Count; i++)
        {
            var b = plan.Beams[i];
            plan.Beams[i] = b with { StartFt = Sc(b.StartFt), EndFt = Sc(b.EndFt) };
        }
        for (int i = 0; i < plan.Footings.Count; i++)
        {
            var f = plan.Footings[i];
            plan.Footings[i] = f with { CenterFt = Sc(f.CenterFt) };
        }
        for (int i = 0; i < plan.Slabs.Count; i++)
        {
            var s = plan.Slabs[i];
            plan.Slabs[i] = s with { PolygonFt = s.PolygonFt.Select(Sc).ToList() };
        }
        for (int i = 0; i < plan.Openings.Count; i++)
        {
            var o = plan.Openings[i];
            double wJit = o.Kind == "window"
                ? Math.Round(o.WidthIn * (0.85 + rng.NextDouble() * 0.35), 1)
                : Math.Round(o.WidthIn * (0.90 + rng.NextDouble() * 0.25), 1);
            plan.Openings[i] = o with { CenterFt = Sc(o.CenterFt), WidthIn = wJit };
        }
    }

    private static FloorExtraction NewPlan(string archetype, SyntheticStyleVariant v, double wFt, double dFt) => new()
    {
        FloorName = $"Synthetic-{archetype}-{v.Name}",
        Scale = new ScaleInfo(
            $"Synthetic {v.PixelsPerFoot:0.#} px/ft", v.PixelsPerFoot, wFt, dFt, 1.0, "exact synthetic",
            new Point2D(32, 32), new ImageBoundsPx(1, 1)),
        ImageBoundsPx = new ImageBoundsPx(1, 1)
    };

    private static void AddWall(FloorExtraction p, string id, bool ext, double x1, double y1, double x2, double y2, double t) =>
        p.Walls.Add(new ExtractedWall(id, ext ? "W1" : "W2", ext ? "external" : "internal", new(x1, y1), new(x2, y2), t, 10, ext, ext ? "W1" : "W2", 1, "syn"));

    private static void AddCol(FloorExtraction p, string id, double x, double y, double w, double d = -1, bool withFooting = true)
    {
        double dd = d > 0 ? d : w;
        p.Columns.Add(new ExtractedColumn(id, "C1", new(x, y), w, dd, 10, 1, "syn"));
        if (withFooting)
        {
            double fw = Math.Max(48, Math.Round(w * 4.0));
            double fl = Math.Max(48, Math.Round(dd * 4.0));
            p.Footings.Add(new ExtractedFooting($"FTG-{id}", "F1", new(x, y), fl, fw, 18, id, 1, "syn"));
        }
    }

    private static void AddBeam(FloorExtraction p, string id, double x1, double y1, double x2, double y2, string c1, string c2, double w = 9.0, double d = 12.0) =>
        p.Beams.Add(new ExtractedBeam(id, "B1", new(x1, y1), new(x2, y2), w, d, c1, c2, 1, "syn"));

    private static void AddWin(FloorExtraction p, string id, string code, string host, double x, double y, double wIn) =>
        p.Openings.Add(new ExtractedOpening(id, code, "window", id, host, new(x, y), wIn, 48, 48, 96, null, 1, "syn"));

    private static void AddDoor(FloorExtraction p, string id, string code, string host, double x, double y, double wIn) =>
        p.Openings.Add(new ExtractedOpening(id, code, "door", id, host, new(x, y), wIn, 84, 0, 84, "inward", 1, "syn"));

    private static void AddSlab(FloorExtraction p, string id, string kind, params (double X, double Y)[] pts) =>
        p.Slabs.Add(new ExtractedSlab(id, "S1", kind, pts.Select(t => new Point2D(t.X, t.Y)).ToList(), 5.0, kind == "ground" ? 0.0 : -0.15, 1, "syn"));

    // Four exterior walls of a rectangle from the origin (E/W/S/N order matches the other archetypes).
    private static void AddRectEnvelope(FloorExtraction p, string prefix, double wFt, double dFt, double extT)
    {
        AddWall(p, $"{prefix}-WL-E01", true, 0, 0, wFt, 0, extT);
        AddWall(p, $"{prefix}-WL-E02", true, wFt, 0, wFt, dFt, extT);
        AddWall(p, $"{prefix}-WL-E03", true, wFt, dFt, 0, dFt, extT);
        AddWall(p, $"{prefix}-WL-E04", true, 0, dFt, 0, 0, extT);
    }

    private static FloorExtraction BuildRect3Room(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("rect-3room", v, 30, 22);
        AddWall(p, "R-WL-E01", true, 0, 0, 30, 0, e);
        AddWall(p, "R-WL-E02", true, 30, 0, 30, 22, e);
        AddWall(p, "R-WL-E03", true, 30, 22, 0, 22, e);
        AddWall(p, "R-WL-E04", true, 0, 22, 0, 0, e);
        AddWall(p, "R-WL-I01", false, 12, 0, 12, 22, i);
        AddWall(p, "R-WL-I02", false, 12, 11, 30, 11, i);

        AddCol(p, "R-COL-01", 0, 0, e);
        AddCol(p, "R-COL-02", 30, 0, e);
        AddCol(p, "R-COL-03", 30, 22, e);
        AddCol(p, "R-COL-04", 0, 22, e);
        AddCol(p, "R-COL-05", 12, 0, e);
        AddCol(p, "R-COL-06", 12, 22, e);
        AddCol(p, "R-COL-07", 30, 11, e);

        AddBeam(p, "R-BM-01", 0, 0, 12, 0, "R-COL-01", "R-COL-05", e, 12);
        AddBeam(p, "R-BM-02", 12, 0, 30, 0, "R-COL-05", "R-COL-02", e, 12);
        AddBeam(p, "R-BM-03", 12, 22, 30, 22, "R-COL-06", "R-COL-03", e, 12);
        AddSlab(p, "R-SLB-01", "ground", (0, 0), (30, 0), (30, 22), (0, 22));
        AddSlab(p, "R-SLB-02", "patio", (24, 14), (30, 14), (30, 22), (24, 22));

        AddWin(p, "R-WN-01", "WIN1", "R-WL-E01", 6, 0, 48);
        AddWin(p, "R-WN-02", "WIN1", "R-WL-E01", 21, 0, 60);
        AddWin(p, "R-WN-03", "WIN1", "R-WL-E02", 30, 5.5, 42);
        AddWin(p, "R-WN-04", "WIN1", "R-WL-E03", 21, 22, 54);
        AddDoor(p, "R-DR-01", "D1", "R-WL-E03", 6, 22, 36);
        AddDoor(p, "R-DR-02", "D2", "R-WL-I01", 12, 6, 32);
        return p;
    }

    private static FloorExtraction BuildLShapeVilla(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("l-shape-villa", v, 40, 28);
        // L-shape notch in NE (24..40, 0..12)
        AddWall(p, "L-WL-E01", true, 0, 0, 24, 0, e);
        AddWall(p, "L-WL-E02", true, 24, 0, 24, 12, e);
        AddWall(p, "L-WL-E03", true, 24, 12, 40, 12, e);
        AddWall(p, "L-WL-E04", true, 40, 12, 40, 28, e);
        AddWall(p, "L-WL-E05", true, 40, 28, 0, 28, e);
        AddWall(p, "L-WL-E06", true, 0, 28, 0, 0, e);
        AddWall(p, "L-WL-I01", false, 0, 12, 24, 12, i);
        AddWall(p, "L-WL-I02", false, 12, 0, 12, 12, i);
        AddWall(p, "L-WL-I03", false, 24, 12, 24, 28, i);

        AddCol(p, "L-COL-01", 0, 0, e);
        AddCol(p, "L-COL-02", 12, 0, e);
        AddCol(p, "L-COL-03", 24, 0, e);
        AddCol(p, "L-COL-04", 24, 12, e);
        AddCol(p, "L-COL-05", 40, 12, e);
        AddCol(p, "L-COL-06", 40, 28, e);
        AddCol(p, "L-COL-07", 24, 28, e);
        AddCol(p, "L-COL-08", 0, 28, e);
        AddCol(p, "L-COL-09", 0, 12, e);

        AddBeam(p, "L-BM-01", 0, 12, 24, 12, "L-COL-09", "L-COL-04", e, 12);
        AddBeam(p, "L-BM-02", 24, 12, 24, 28, "L-COL-04", "L-COL-07", e, 12);
        AddSlab(p, "L-SLB-01", "ground", (0, 0), (24, 0), (24, 12), (40, 12), (40, 28), (0, 28));
        AddSlab(p, "L-SLB-02", "terrace", (24, 0), (40, 0), (40, 12), (24, 12));

        AddWin(p, "L-WN-01", "WIN1", "L-WL-E01", 6, 0, 48);
        AddWin(p, "L-WN-02", "WIN1", "L-WL-E01", 18, 0, 48);
        AddWin(p, "L-WN-03", "WIN1", "L-WL-E03", 32, 12, 54);
        AddWin(p, "L-WN-04", "WIN1", "L-WL-E04", 40, 20, 48);
        AddWin(p, "L-WN-05", "WIN1", "L-WL-E05", 32, 28, 54);
        AddWin(p, "L-WN-06", "WIN2", "L-WL-E06", 0, 20, 42);
        AddDoor(p, "L-DR-01", "D1", "L-WL-E05", 12, 28, 36);
        AddDoor(p, "L-DR-02", "D2", "L-WL-I01", 6, 12, 32);
        AddDoor(p, "L-DR-03", "D2", "L-WL-I03", 24, 20, 32);
        return p;
    }

    private static FloorExtraction BuildUShapeCourtyard(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("u-shape-courtyard", v, 44, 28);
        // Central courtyard recessed 14..30, 0..14
        AddWall(p, "U-WL-E01", true, 0, 0, 14, 0, e);
        AddWall(p, "U-WL-E02", true, 14, 0, 14, 14, e);
        AddWall(p, "U-WL-E03", true, 14, 14, 30, 14, e);
        AddWall(p, "U-WL-E04", true, 30, 14, 30, 0, e);
        AddWall(p, "U-WL-E05", true, 30, 0, 44, 0, e);
        AddWall(p, "U-WL-E06", true, 44, 0, 44, 28, e);
        AddWall(p, "U-WL-E07", true, 44, 28, 0, 28, e);
        AddWall(p, "U-WL-E08", true, 0, 28, 0, 0, e);
        AddWall(p, "U-WL-I01", false, 0, 14, 14, 14, i);
        AddWall(p, "U-WL-I02", false, 30, 14, 44, 14, i);

        AddCol(p, "U-COL-01", 0, 0, e);
        AddCol(p, "U-COL-02", 14, 0, e);
        AddCol(p, "U-COL-03", 14, 14, e);
        AddCol(p, "U-COL-04", 30, 14, e);
        AddCol(p, "U-COL-05", 30, 0, e);
        AddCol(p, "U-COL-06", 44, 0, e);
        AddCol(p, "U-COL-07", 44, 28, e);
        AddCol(p, "U-COL-08", 0, 28, e);
        AddCol(p, "U-COL-09", 0, 14, e);
        AddCol(p, "U-COL-10", 44, 14, e);

        AddBeam(p, "U-BM-01", 14, 14, 30, 14, "U-COL-03", "U-COL-04", e, 12);
        AddBeam(p, "U-BM-02", 0, 14, 14, 14, "U-COL-09", "U-COL-03", e, 12);
        AddBeam(p, "U-BM-03", 30, 14, 44, 14, "U-COL-04", "U-COL-10", e, 12);
        AddSlab(p, "U-SLB-01", "ground", (0, 0), (14, 0), (14, 14), (30, 14), (30, 0), (44, 0), (44, 28), (0, 28));
        AddSlab(p, "U-SLB-02", "patio", (14, 0), (30, 0), (30, 14), (14, 14));

        AddWin(p, "U-WN-01", "WIN1", "U-WL-E01", 7, 0, 48);
        AddWin(p, "U-WN-02", "WIN1", "U-WL-E05", 37, 0, 48);
        AddWin(p, "U-WN-03", "WIN1", "U-WL-E03", 22, 14, 60);
        AddWin(p, "U-WN-04", "WIN1", "U-WL-E06", 44, 7, 42);
        AddWin(p, "U-WN-05", "WIN1", "U-WL-E08", 0, 21, 42);
        AddDoor(p, "U-DR-01", "D1", "U-WL-E07", 22, 28, 36);
        AddDoor(p, "U-DR-02", "D2", "U-WL-I01", 7, 14, 32);
        AddDoor(p, "U-DR-03", "D2", "U-WL-I02", 37, 14, 32);
        return p;
    }

    private static FloorExtraction BuildCorridorApartment(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("corridor-apartment", v, 44, 26);
        AddWall(p, "A-WL-E01", true, 0, 0, 44, 0, e);
        AddWall(p, "A-WL-E02", true, 44, 0, 44, 26, e);
        AddWall(p, "A-WL-E03", true, 44, 26, 0, 26, e);
        AddWall(p, "A-WL-E04", true, 0, 26, 0, 0, e);
        // Central corridor between y=10 and y=16
        AddWall(p, "A-WL-I01", false, 0, 10, 44, 10, i);
        AddWall(p, "A-WL-I02", false, 0, 16, 44, 16, i);
        AddWall(p, "A-WL-I03", false, 22, 0, 22, 10, i);
        AddWall(p, "A-WL-I04", false, 22, 16, 22, 26, i);

        AddCol(p, "A-COL-01", 0, 0, e);
        AddCol(p, "A-COL-02", 22, 0, e);
        AddCol(p, "A-COL-03", 44, 0, e);
        AddCol(p, "A-COL-04", 0, 10, e);
        AddCol(p, "A-COL-05", 44, 10, e);
        AddCol(p, "A-COL-06", 0, 16, e);
        AddCol(p, "A-COL-07", 44, 16, e);
        AddCol(p, "A-COL-08", 0, 26, e);
        AddCol(p, "A-COL-09", 22, 26, e);
        AddCol(p, "A-COL-10", 44, 26, e);

        AddBeam(p, "A-BM-01", 0, 10, 44, 10, "A-COL-04", "A-COL-05", e, 12);
        AddBeam(p, "A-BM-02", 0, 16, 44, 16, "A-COL-06", "A-COL-07", e, 12);
        AddSlab(p, "A-SLB-01", "ground", (0, 0), (44, 0), (44, 26), (0, 26));
        AddSlab(p, "A-SLB-02", "deck", (30, 0), (44, 0), (44, 8), (30, 8));

        AddWin(p, "A-WN-01", "WIN1", "A-WL-E01", 11, 0, 48);
        AddWin(p, "A-WN-02", "WIN1", "A-WL-E01", 33, 0, 48);
        AddWin(p, "A-WN-03", "WIN1", "A-WL-E03", 11, 26, 48);
        AddWin(p, "A-WN-04", "WIN1", "A-WL-E03", 33, 26, 48);
        AddDoor(p, "A-DR-01", "D1", "A-WL-E04", 0, 13, 36);
        AddDoor(p, "A-DR-02", "D2", "A-WL-I01", 11, 10, 32);
        AddDoor(p, "A-DR-03", "D2", "A-WL-I01", 33, 10, 32);
        AddDoor(p, "A-DR-04", "D2", "A-WL-I02", 11, 16, 32);
        AddDoor(p, "A-DR-05", "D2", "A-WL-I02", 33, 16, 32);
        return p;
    }

    private static FloorExtraction BuildGaragePorchHouse(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("garage-porch-house", v, 36, 34);
        // Main house + protruding garage bay on SW (0..14, 22..34)
        AddWall(p, "G-WL-E01", true, 0, 0, 36, 0, e);
        AddWall(p, "G-WL-E02", true, 36, 0, 36, 22, e);
        AddWall(p, "G-WL-E03", true, 36, 22, 14, 22, e);
        AddWall(p, "G-WL-E04", true, 14, 22, 14, 34, e);
        AddWall(p, "G-WL-E05", true, 14, 34, 0, 34, e);
        AddWall(p, "G-WL-E06", true, 0, 34, 0, 0, e);
        AddWall(p, "G-WL-I01", false, 0, 22, 14, 22, i);
        AddWall(p, "G-WL-I02", false, 16, 0, 16, 22, i);

        AddCol(p, "G-COL-01", 0, 0, e);
        AddCol(p, "G-COL-02", 16, 0, e);
        AddCol(p, "G-COL-03", 36, 0, e);
        AddCol(p, "G-COL-04", 36, 22, e);
        AddCol(p, "G-COL-05", 16, 22, e);
        AddCol(p, "G-COL-06", 14, 22, e);
        AddCol(p, "G-COL-07", 14, 34, e);
        AddCol(p, "G-COL-08", 0, 34, e);
        AddCol(p, "G-COL-09", 0, 22, e);

        AddBeam(p, "G-BM-01", 0, 22, 14, 22, "G-COL-09", "G-COL-06", e, 12);
        AddBeam(p, "G-BM-02", 16, 0, 16, 22, "G-COL-02", "G-COL-05", e, 12);
        AddSlab(p, "G-SLB-01", "ground", (0, 0), (36, 0), (36, 22), (14, 22), (14, 34), (0, 34));
        AddSlab(p, "G-SLB-02", "porch", (14, 22), (24, 22), (24, 28), (14, 28));

        AddWin(p, "G-WN-01", "WIN1", "G-WL-E01", 8, 0, 48);
        AddWin(p, "G-WN-02", "WIN1", "G-WL-E01", 26, 0, 54);
        AddWin(p, "G-WN-03", "WIN1", "G-WL-E02", 36, 11, 48);
        AddWin(p, "G-WN-04", "WIN1", "G-WL-E03", 28, 22, 48);
        AddDoor(p, "G-DR-01", "D1", "G-WL-E03", 20, 22, 36);
        AddDoor(p, "G-DR-02", "D2", "G-WL-I01", 7, 22, 32);
        AddDoor(p, "G-DR-03", "D2", "G-WL-I02", 16, 11, 32);
        return p;
    }

    private static FloorExtraction BuildCommercialFrameGrid(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("commercial-frame-grid", v, 48, 24);
        AddWall(p, "C-WL-E01", true, 0, 0, 48, 0, e);
        AddWall(p, "C-WL-E02", true, 48, 0, 48, 24, e);
        AddWall(p, "C-WL-E03", true, 48, 24, 0, 24, e);
        AddWall(p, "C-WL-E04", true, 0, 24, 0, 0, e);
        // Core partition room
        AddWall(p, "C-WL-I01", false, 16, 0, 16, 24, i);

        // 4x2 grid columns: exterior corners + T-junctions at x=16 + central isolated pier at (32,12)
        double[] xs = [0, 16, 48];
        int ci = 1;
        foreach (double x in xs)
        {
            AddCol(p, $"C-COL-{ci++:D2}", x, 0, e);
            AddCol(p, $"C-COL-{ci++:D2}", x, 24, e);
        }
        // Central interior structural pier (unconnected to partition -> tests pier detection)
        AddCol(p, "C-COL-07", 32, 12, Math.Max(18, e), Math.Max(18, e), withFooting: true);

        AddBeam(p, "C-BM-01", 0, 0, 16, 0, "C-COL-01", "C-COL-03", e, 14);
        AddBeam(p, "C-BM-02", 16, 0, 48, 0, "C-COL-03", "C-COL-05", e, 14);
        AddBeam(p, "C-BM-03", 0, 24, 16, 24, "C-COL-02", "C-COL-04", e, 14);
        AddBeam(p, "C-BM-04", 16, 24, 48, 24, "C-COL-04", "C-COL-06", e, 14);
        AddSlab(p, "C-SLB-01", "ground", (0, 0), (48, 0), (48, 24), (0, 24));

        AddWin(p, "C-WN-01", "WIN1", "C-WL-E01", 8, 0, 54);
        AddWin(p, "C-WN-02", "WIN1", "C-WL-E01", 24, 0, 54);
        AddWin(p, "C-WN-03", "WIN1", "C-WL-E01", 40, 0, 54);
        AddWin(p, "C-WN-04", "WIN1", "C-WL-E03", 24, 24, 54);
        AddWin(p, "C-WN-05", "WIN1", "C-WL-E03", 40, 24, 54);
        AddDoor(p, "C-DR-01", "D1", "C-WL-E03", 8, 24, 38);
        AddDoor(p, "C-DR-02", "D2", "C-WL-I01", 16, 12, 34);
        return p;
    }

    private static FloorExtraction BuildDuplexTownhouse(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("duplex-stepped-townhouse", v, 22, 42);
        AddWall(p, "T-WL-E01", true, 0, 0, 22, 0, e);
        AddWall(p, "T-WL-E02", true, 22, 0, 22, 42, e);
        AddWall(p, "T-WL-E03", true, 22, 42, 0, 42, e);
        AddWall(p, "T-WL-E04", true, 0, 42, 0, 0, e);
        AddWall(p, "T-WL-I01", false, 0, 14, 22, 14, i);
        AddWall(p, "T-WL-I02", false, 0, 28, 22, 28, i);
        AddWall(p, "T-WL-I03", false, 10, 14, 10, 28, i);

        AddCol(p, "T-COL-01", 0, 0, e);
        AddCol(p, "T-COL-02", 22, 0, e);
        AddCol(p, "T-COL-03", 0, 14, e);
        AddCol(p, "T-COL-04", 22, 14, e);
        AddCol(p, "T-COL-05", 0, 28, e);
        AddCol(p, "T-COL-06", 22, 28, e);
        AddCol(p, "T-COL-07", 0, 42, e);
        AddCol(p, "T-COL-08", 22, 42, e);

        AddBeam(p, "T-BM-01", 0, 14, 22, 14, "T-COL-03", "T-COL-04", e, 12);
        AddBeam(p, "T-BM-02", 0, 28, 22, 28, "T-COL-05", "T-COL-06", e, 12);
        AddSlab(p, "T-SLB-01", "ground", (0, 0), (22, 0), (22, 42), (0, 42));
        AddSlab(p, "T-SLB-02", "porch", (0, 0), (10, 0), (10, 6), (0, 6));

        AddWin(p, "T-WN-01", "WIN1", "T-WL-E01", 11, 0, 54);
        AddWin(p, "T-WN-02", "WIN2", "T-WL-E02", 22, 21, 42);
        AddWin(p, "T-WN-03", "WIN2", "T-WL-E04", 0, 21, 42);
        AddWin(p, "T-WN-04", "WIN1", "T-WL-E03", 14, 42, 48);
        AddDoor(p, "T-DR-01", "D1", "T-WL-E03", 6, 42, 36);
        AddDoor(p, "T-DR-02", "D2", "T-WL-I01", 16, 14, 32);
        AddDoor(p, "T-DR-03", "D2", "T-WL-I02", 16, 28, 32);
        return p;
    }

    private static FloorExtraction BuildTwinWingPavilion(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("twin-wing-pavilion", v, 46, 28);
        // West wing (0..16, 0..28), center hall (16..30, 8..20), east wing (30..46, 0..28)
        AddWall(p, "W-WL-E01", true, 0, 0, 16, 0, e);
        AddWall(p, "W-WL-E02", true, 16, 0, 16, 8, e);
        AddWall(p, "W-WL-E03", true, 16, 8, 30, 8, e);
        AddWall(p, "W-WL-E04", true, 30, 8, 30, 0, e);
        AddWall(p, "W-WL-E05", true, 30, 0, 46, 0, e);
        AddWall(p, "W-WL-E06", true, 46, 0, 46, 28, e);
        AddWall(p, "W-WL-E07", true, 46, 28, 30, 28, e);
        AddWall(p, "W-WL-E08", true, 30, 28, 30, 20, e);
        AddWall(p, "W-WL-E09", true, 30, 20, 16, 20, e);
        AddWall(p, "W-WL-E10", true, 16, 20, 16, 28, e);
        AddWall(p, "W-WL-E11", true, 16, 28, 0, 28, e);
        AddWall(p, "W-WL-E12", true, 0, 28, 0, 0, e);
        AddWall(p, "W-WL-I01", false, 16, 8, 16, 20, i);
        AddWall(p, "W-WL-I02", false, 30, 8, 30, 20, i);

        AddCol(p, "W-COL-01", 0, 0, e);
        AddCol(p, "W-COL-02", 16, 0, e);
        AddCol(p, "W-COL-03", 16, 8, e);
        AddCol(p, "W-COL-04", 30, 8, e);
        AddCol(p, "W-COL-05", 30, 0, e);
        AddCol(p, "W-COL-06", 46, 0, e);
        AddCol(p, "W-COL-07", 46, 28, e);
        AddCol(p, "W-COL-08", 30, 28, e);
        AddCol(p, "W-COL-09", 30, 20, e);
        AddCol(p, "W-COL-10", 16, 20, e);
        AddCol(p, "W-COL-11", 16, 28, e);
        AddCol(p, "W-COL-12", 0, 28, e);

        AddBeam(p, "W-BM-01", 16, 8, 30, 8, "W-COL-03", "W-COL-04", e, 12);
        AddBeam(p, "W-BM-02", 16, 20, 30, 20, "W-COL-10", "W-COL-09", e, 12);
        AddSlab(p, "W-SLB-01", "ground", (0, 0), (16, 0), (16, 8), (30, 8), (30, 0), (46, 0), (46, 28), (30, 28), (30, 20), (16, 20), (16, 28), (0, 28));
        AddSlab(p, "W-SLB-02", "deck", (16, 20), (30, 20), (30, 28), (16, 28));

        AddWin(p, "W-WN-01", "WIN1", "W-WL-E01", 8, 0, 48);
        AddWin(p, "W-WN-02", "WIN1", "W-WL-E05", 38, 0, 48);
        AddWin(p, "W-WN-03", "WIN1", "W-WL-E03", 23, 8, 54);
        AddWin(p, "W-WN-04", "WIN1", "W-WL-E07", 38, 28, 48);
        AddWin(p, "W-WN-05", "WIN1", "W-WL-E11", 8, 28, 48);
        AddDoor(p, "W-DR-01", "D1", "W-WL-E09", 23, 20, 36);
        AddDoor(p, "W-DR-02", "D2", "W-WL-I01", 16, 14, 32);
        AddDoor(p, "W-DR-03", "D2", "W-WL-I02", 30, 14, 32);
        return p;
    }

    private static FloorExtraction BuildTShapeOffices(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("t-shape-offices", v, 48, 36);
        // Top bar: 0..48 x 24..36; stem: 16..32 x 0..24
        AddWall(p, "O-WL-E01", true, 0, 24, 16, 24, e);
        AddWall(p, "O-WL-E02", true, 16, 24, 16, 0, e);
        AddWall(p, "O-WL-E03", true, 16, 0, 32, 0, e);
        AddWall(p, "O-WL-E04", true, 32, 0, 32, 24, e);
        AddWall(p, "O-WL-E05", true, 32, 24, 48, 24, e);
        AddWall(p, "O-WL-E06", true, 48, 24, 48, 36, e);
        AddWall(p, "O-WL-E07", true, 48, 36, 0, 36, e);
        AddWall(p, "O-WL-E08", true, 0, 36, 0, 24, e);
        AddWall(p, "O-WL-I01", false, 16, 24, 16, 36, i);
        AddWall(p, "O-WL-I02", false, 32, 24, 32, 36, i);

        AddCol(p, "O-COL-01", 0, 24, e);
        AddCol(p, "O-COL-02", 0, 36, e);
        AddCol(p, "O-COL-03", 16, 36, e);
        AddCol(p, "O-COL-04", 32, 36, e);
        AddCol(p, "O-COL-05", 48, 36, e);
        AddCol(p, "O-COL-06", 48, 24, e);
        AddCol(p, "O-COL-07", 16, 24, e);
        AddCol(p, "O-COL-08", 32, 24, e);
        AddCol(p, "O-COL-09", 16, 0, e);
        AddCol(p, "O-COL-10", 32, 0, e);
        AddCol(p, "O-COL-11", 24, 12, Math.Max(18, e), Math.Max(18, e), withFooting: true);

        AddBeam(p, "O-BM-01", 0, 24, 16, 24, "O-COL-01", "O-COL-07", e, 12);
        AddBeam(p, "O-BM-02", 16, 36, 48, 36, "O-COL-03", "O-COL-05", e, 14);
        AddSlab(p, "O-SLB-01", "ground", (16, 0), (32, 0), (32, 24), (48, 24), (48, 36), (0, 36), (0, 24), (16, 24));

        AddWin(p, "O-WN-01", "WIN1", "O-WL-E01", 8, 24, 54);
        AddWin(p, "O-WN-02", "WIN1", "O-WL-E02", 16, 12, 54);
        AddWin(p, "O-WN-03", "WIN1", "O-WL-E04", 32, 12, 54);
        AddWin(p, "O-WN-04", "WIN1", "O-WL-E05", 40, 24, 54);
        AddWin(p, "O-WN-05", "WIN2", "O-WL-E06", 48, 30, 42);
        AddWin(p, "O-WN-06", "WIN1", "O-WL-E07", 8, 36, 54);
        AddWin(p, "O-WN-07", "WIN1", "O-WL-E07", 24, 36, 60);
        AddWin(p, "O-WN-08", "WIN1", "O-WL-E07", 40, 36, 54);
        AddDoor(p, "O-DR-01", "D1", "O-WL-E03", 24, 0, 36);
        AddDoor(p, "O-DR-02", "D2", "O-WL-I01", 16, 30, 32);
        AddDoor(p, "O-DR-03", "D2", "O-WL-I02", 32, 30, 32);
        return p;
    }

    private static FloorExtraction BuildWarehouseWideBay(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("warehouse-wide-bay", v, 100, 50);
        AddRectEnvelope(p, "WH", 100, 50, e);
        AddWall(p, "WH-WL-I01", false, 0, 12, 100, 12, i);

        AddCol(p, "WH-COL-01", 0, 0, e);
        AddCol(p, "WH-COL-02", 100, 0, e);
        AddCol(p, "WH-COL-03", 100, 50, e);
        AddCol(p, "WH-COL-04", 0, 50, e);
        AddCol(p, "WH-COL-05", 0, 12, e);
        AddCol(p, "WH-COL-06", 100, 12, e);
        AddCol(p, "WH-COL-07", 25, 20, 20, 20);
        AddCol(p, "WH-COL-08", 75, 20, 20, 20);
        AddCol(p, "WH-COL-09", 25, 35, 20, 20);
        AddCol(p, "WH-COL-10", 75, 35, 20, 20);

        AddBeam(p, "WH-BM-01", 0, 0, 100, 0, "WH-COL-01", "WH-COL-02", e, 18);
        AddBeam(p, "WH-BM-02", 0, 50, 100, 50, "WH-COL-04", "WH-COL-03", e, 18);
        AddSlab(p, "WH-SLB-01", "ground", (0, 0), (100, 0), (100, 50), (0, 50));

        AddWin(p, "WH-WN-01", "WIN1", "WH-WL-E01", 12, 0, 54);
        AddWin(p, "WH-WN-02", "WIN1", "WH-WL-E01", 37, 0, 54);
        AddWin(p, "WH-WN-03", "WIN1", "WH-WL-E01", 63, 0, 54);
        AddWin(p, "WH-WN-04", "WIN1", "WH-WL-E01", 88, 0, 54);
        AddWin(p, "WH-WN-05", "WIN1", "WH-WL-E03", 20, 50, 60);
        AddWin(p, "WH-WN-06", "WIN1", "WH-WL-E03", 50, 50, 60);
        AddWin(p, "WH-WN-07", "WIN1", "WH-WL-E03", 80, 50, 60);
        AddDoor(p, "WH-DR-01", "D1", "WH-WL-E01", 50, 0, 36);
        AddDoor(p, "WH-DR-02", "D2", "WH-WL-I01", 25, 12, 36);
        AddDoor(p, "WH-DR-03", "D2", "WH-WL-I01", 75, 12, 36);
        return p;
    }

    private static FloorExtraction BuildDenseColumnGridHall(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("dense-column-grid-hall", v, 80, 65);
        AddRectEnvelope(p, "D", 80, 65, e);
        AddWall(p, "D-WL-I01", false, 0, 8, 80, 8, i);

        AddCol(p, "D-COL-C01", 0, 0, e);
        AddCol(p, "D-COL-C02", 80, 0, e);
        AddCol(p, "D-COL-C03", 80, 65, e);
        AddCol(p, "D-COL-C04", 0, 65, e);
        AddCol(p, "D-COL-W01", 0, 8, e);
        AddCol(p, "D-COL-W02", 80, 8, e);

        // 16 x 13 = 208 isolated interior piers (structural hall grid)
        int ci = 1;
        for (int ix = 0; ix < 16; ix++)
        {
            double x = Math.Round(5.0 + ix * (70.0 / 15.0), 3);
            for (int iy = 0; iy < 13; iy++)
            {
                double y = Math.Round(13.0 + iy * (47.0 / 12.0), 3);
                AddCol(p, $"D-COL-P{ci++:D3}", x, y, 18, 18);
            }
        }

        AddBeam(p, "D-BM-01", 0, 0, 80, 0, "D-COL-C01", "D-COL-C02", e, 16);
        AddBeam(p, "D-BM-02", 0, 65, 80, 65, "D-COL-C04", "D-COL-C03", e, 16);
        AddSlab(p, "D-SLB-01", "ground", (0, 0), (80, 0), (80, 65), (0, 65));

        AddWin(p, "D-WN-01", "WIN1", "D-WL-E01", 20, 0, 54);
        AddWin(p, "D-WN-02", "WIN1", "D-WL-E01", 40, 0, 54);
        AddWin(p, "D-WN-03", "WIN1", "D-WL-E01", 60, 0, 54);
        AddWin(p, "D-WN-04", "WIN1", "D-WL-E03", 20, 65, 54);
        AddWin(p, "D-WN-05", "WIN1", "D-WL-E03", 40, 65, 54);
        AddWin(p, "D-WN-06", "WIN1", "D-WL-E03", 60, 65, 54);
        AddWin(p, "D-WN-07", "WIN2", "D-WL-E02", 80, 32, 48);
        AddWin(p, "D-WN-08", "WIN2", "D-WL-E04", 0, 32, 48);
        AddDoor(p, "D-DR-01", "D1", "D-WL-E01", 10, 0, 36);
        AddDoor(p, "D-DR-02", "D2", "D-WL-E03", 10, 65, 36);
        return p;
    }

    private static FloorExtraction BuildHShapeWingBuilding(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("h-shape-wing-building", v, 60, 40);
        // West wing 0..20 x 0..40, center link 20..40 x 12..28, east wing 40..60 x 0..40
        AddWall(p, "H-WL-E01", true, 0, 0, 20, 0, e);
        AddWall(p, "H-WL-E02", true, 20, 0, 20, 12, e);
        AddWall(p, "H-WL-E03", true, 20, 12, 40, 12, e);
        AddWall(p, "H-WL-E04", true, 40, 12, 40, 0, e);
        AddWall(p, "H-WL-E05", true, 40, 0, 60, 0, e);
        AddWall(p, "H-WL-E06", true, 60, 0, 60, 40, e);
        AddWall(p, "H-WL-E07", true, 60, 40, 40, 40, e);
        AddWall(p, "H-WL-E08", true, 40, 40, 40, 28, e);
        AddWall(p, "H-WL-E09", true, 40, 28, 20, 28, e);
        AddWall(p, "H-WL-E10", true, 20, 28, 20, 40, e);
        AddWall(p, "H-WL-E11", true, 20, 40, 0, 40, e);
        AddWall(p, "H-WL-E12", true, 0, 40, 0, 0, e);
        AddWall(p, "H-WL-I01", false, 0, 10, 20, 10, i);
        AddWall(p, "H-WL-I02", false, 40, 30, 60, 30, i);

        AddCol(p, "H-COL-01", 0, 0, e);
        AddCol(p, "H-COL-02", 20, 0, e);
        AddCol(p, "H-COL-03", 20, 12, e);
        AddCol(p, "H-COL-04", 40, 12, e);
        AddCol(p, "H-COL-05", 40, 0, e);
        AddCol(p, "H-COL-06", 60, 0, e);
        AddCol(p, "H-COL-07", 60, 40, e);
        AddCol(p, "H-COL-08", 40, 40, e);
        AddCol(p, "H-COL-09", 40, 28, e);
        AddCol(p, "H-COL-10", 20, 28, e);
        AddCol(p, "H-COL-11", 20, 40, e);
        AddCol(p, "H-COL-12", 0, 40, e);
        AddCol(p, "H-COL-13", 0, 10, e);
        AddCol(p, "H-COL-14", 20, 10, e);
        AddCol(p, "H-COL-15", 40, 30, e);
        AddCol(p, "H-COL-16", 60, 30, e);
        AddCol(p, "H-COL-17", 30, 20, 20, 20);

        AddBeam(p, "H-BM-01", 0, 10, 20, 10, "H-COL-13", "H-COL-14", e, 12);
        AddBeam(p, "H-BM-02", 40, 30, 60, 30, "H-COL-15", "H-COL-16", e, 12);
        AddSlab(p, "H-SLB-01", "ground", (0, 0), (20, 0), (20, 12), (40, 12), (40, 0), (60, 0), (60, 40), (40, 40), (40, 28), (20, 28), (20, 40), (0, 40));

        AddWin(p, "H-WN-01", "WIN1", "H-WL-E01", 8, 0, 54);
        AddWin(p, "H-WN-02", "WIN1", "H-WL-E03", 30, 12, 60);
        AddWin(p, "H-WN-03", "WIN1", "H-WL-E05", 52, 0, 54);
        AddWin(p, "H-WN-04", "WIN1", "H-WL-E06", 60, 20, 48);
        AddWin(p, "H-WN-05", "WIN1", "H-WL-E07", 50, 40, 54);
        AddWin(p, "H-WN-06", "WIN1", "H-WL-E09", 30, 28, 60);
        AddWin(p, "H-WN-07", "WIN1", "H-WL-E11", 8, 40, 54);
        AddWin(p, "H-WN-08", "WIN2", "H-WL-E12", 0, 20, 42);
        AddDoor(p, "H-DR-01", "D1", "H-WL-E01", 14, 0, 36);
        AddDoor(p, "H-DR-02", "D2", "H-WL-I01", 10, 10, 32);
        AddDoor(p, "H-DR-03", "D2", "H-WL-I02", 50, 30, 32);
        return p;
    }

    private static FloorExtraction BuildNarrowHighrise(SyntheticStyleVariant v, double e, double i)
    {
        var p = NewPlan("narrow-highrise", v, 24, 60);
        AddRectEnvelope(p, "N", 24, 60, e);
        AddWall(p, "N-WL-I01", false, 0, 15, 24, 15, i);
        AddWall(p, "N-WL-I02", false, 0, 30, 24, 30, i);
        AddWall(p, "N-WL-I03", false, 0, 45, 24, 45, i);

        AddCol(p, "N-COL-01", 0, 0, e);
        AddCol(p, "N-COL-02", 24, 0, e);
        AddCol(p, "N-COL-03", 24, 60, e);
        AddCol(p, "N-COL-04", 0, 60, e);
        AddCol(p, "N-COL-05", 0, 15, e);
        AddCol(p, "N-COL-06", 24, 15, e);
        AddCol(p, "N-COL-07", 0, 30, e);
        AddCol(p, "N-COL-08", 24, 30, e);
        AddCol(p, "N-COL-09", 0, 45, e);
        AddCol(p, "N-COL-10", 24, 45, e);

        AddBeam(p, "N-BM-01", 0, 15, 24, 15, "N-COL-05", "N-COL-06", e, 12);
        AddBeam(p, "N-BM-02", 0, 30, 24, 30, "N-COL-07", "N-COL-08", e, 12);
        AddSlab(p, "N-SLB-01", "ground", (0, 0), (24, 0), (24, 60), (0, 60));

        AddWin(p, "N-WN-01", "WIN1", "N-WL-E04", 0, 7.5, 48);
        AddWin(p, "N-WN-02", "WIN1", "N-WL-E04", 0, 22.5, 48);
        AddWin(p, "N-WN-03", "WIN1", "N-WL-E04", 0, 37.5, 48);
        AddWin(p, "N-WN-04", "WIN1", "N-WL-E04", 0, 52.5, 48);
        AddWin(p, "N-WN-05", "WIN2", "N-WL-E02", 24, 7.5, 42);
        AddWin(p, "N-WN-06", "WIN2", "N-WL-E02", 24, 22.5, 42);
        AddWin(p, "N-WN-07", "WIN2", "N-WL-E02", 24, 37.5, 42);
        AddWin(p, "N-WN-08", "WIN2", "N-WL-E02", 24, 52.5, 42);
        AddDoor(p, "N-DR-01", "D1", "N-WL-E01", 12, 0, 36);
        AddDoor(p, "N-DR-02", "D2", "N-WL-I01", 12, 15, 32);
        AddDoor(p, "N-DR-03", "D2", "N-WL-I02", 12, 30, 32);
        AddDoor(p, "N-DR-04", "D2", "N-WL-I03", 12, 45, 32);
        return p;
    }

    public static (RgbImage Image, PlanTransform Transform) Render(FloorExtraction plan, SyntheticStyleVariant v, double padFt = 3.0)
    {
        double ppf = v.PixelsPerFoot;
        double minX = plan.Walls.Min(w => Math.Min(w.StartFt.X, w.EndFt.X)) - padFt;
        double minY = plan.Walls.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y)) - padFt;
        double maxX = plan.Walls.Max(w => Math.Max(w.StartFt.X, w.EndFt.X)) + padFt;
        double maxY = plan.Walls.Max(w => Math.Max(w.StartFt.Y, w.EndFt.Y)) + padFt;

        int imgW = (int)Math.Ceiling((maxX - minX) * ppf);
        int imgH = (int)Math.Ceiling((maxY - minY) * ppf);
        var tf = new PlanTransform(ppf, new Point2D(-minX * ppf, -minY * ppf), new ImageBoundsPx(imgW, imgH));

        var rgb = new byte[imgW * imgH * 3];
        Array.Fill(rgb, (byte)255);

        void FillRect(int x0, int y0, int x1, int y1, byte r, byte g, byte b)
        {
            x0 = Math.Clamp(x0, 0, imgW - 1); x1 = Math.Clamp(x1, 0, imgW - 1);
            y0 = Math.Clamp(y0, 0, imgH - 1); y1 = Math.Clamp(y1, 0, imgH - 1);
            for (int y = y0; y <= y1; y++)
            {
                int row = y * imgW * 3;
                for (int x = x0; x <= x1; x++)
                {
                    int i = row + x * 3;
                    rgb[i] = r; rgb[i + 1] = g; rgb[i + 2] = b;
                }
            }
        }

        // Draw walls as solid gray poché bands
        byte gVal = v.WallGrayLum;
        foreach (var wl in plan.Walls)
        {
            var s = tf.WorldToImage(wl.StartFt.X, wl.StartFt.Y);
            var e = tf.WorldToImage(wl.EndFt.X, wl.EndFt.Y);
            int halfT = Math.Max(2, (int)Math.Round((wl.ThicknessIn / 12.0) * ppf * 0.5));
            int x0 = (int)Math.Round(Math.Min(s.X, e.X));
            int x1 = (int)Math.Round(Math.Max(s.X, e.X));
            int y0 = (int)Math.Round(Math.Min(s.Y, e.Y));
            int y1 = (int)Math.Round(Math.Max(s.Y, e.Y));
            FillRect(x0 - halfT, y0 - halfT, x1 + halfT, y1 + halfT, gVal, gVal, gVal);
        }

        // Draw isolated structural columns (not covered by intersecting walls) as solid gray blocks
        foreach (var col in plan.Columns)
        {
            bool onWall = plan.Walls.Any(w =>
            {
                double dx = w.EndFt.X - w.StartFt.X, dy = w.EndFt.Y - w.StartFt.Y;
                double l2 = dx * dx + dy * dy;
                double t = l2 < 1e-9 ? 0 : Math.Clamp(((col.CenterFt.X - w.StartFt.X) * dx + (col.CenterFt.Y - w.StartFt.Y) * dy) / l2, 0, 1);
                double px = w.StartFt.X + t * dx, py = w.StartFt.Y + t * dy;
                return Math.Sqrt((col.CenterFt.X - px) * (col.CenterFt.X - px) + (col.CenterFt.Y - py) * (col.CenterFt.Y - py)) < 0.75;
            });
            if (!onWall)
            {
                var c = tf.WorldToImage(col.CenterFt.X, col.CenterFt.Y);
                int hw = Math.Max(4, (int)Math.Round((col.WidthIn / 12.0) * ppf * 0.5));
                int hh = Math.Max(4, (int)Math.Round((col.DepthIn / 12.0) * ppf * 0.5));
                FillRect((int)Math.Round(c.X) - hw, (int)Math.Round(c.Y) - hh, (int)Math.Round(c.X) + hw, (int)Math.Round(c.Y) + hh, gVal, gVal, gVal);
            }
        }

        // Draw openings: clear gap + blue glazing (windows) or door leaf + swing arc (doors)
        foreach (var op in plan.Openings)
        {
            var host = plan.Walls.FirstOrDefault(w => w.BfId == op.HostWallBfId);
            bool isH = host is null || Math.Abs(host.EndFt.Y - host.StartFt.Y) <= Math.Abs(host.EndFt.X - host.StartFt.X);
            var c = tf.WorldToImage(op.CenterFt.X, op.CenterFt.Y);
            int halfSpan = Math.Max(6, (int)Math.Round((op.WidthIn / 12.0) * ppf * 0.5));
            int halfT = Math.Max(4, (int)Math.Round(((host?.ThicknessIn ?? 12.0) / 12.0) * ppf * 0.5) + 1);
            int cx = (int)Math.Round(c.X), cy = (int)Math.Round(c.Y);

            if (isH) FillRect(cx - halfSpan, cy - halfT, cx + halfSpan, cy + halfT, 255, 255, 255);
            else FillRect(cx - halfT, cy - halfSpan, cx + halfT, cy + halfSpan, 255, 255, 255);

            if (op.Kind == "window")
            {
                if (isH) FillRect(cx - halfSpan, cy - 3, cx + halfSpan, cy + 3, 155, 175, 235);
                else FillRect(cx - 3, cy - halfSpan, cx + 3, cy + halfSpan, 155, 175, 235);
            }
            else if (op.Kind == "door")
            {
                int r = Math.Max(18, halfSpan * 2);
                int hx = isH ? cx - halfSpan : cx - halfT;
                int hy = isH ? cy - halfT : cy - halfSpan;
                for (int k = 0; k <= r; k++)
                {
                    int lx = isH ? hx : hx - k;
                    int ly = isH ? hy - k : hy;
                    FillRect(lx, ly, lx + 1, ly + 1, 20, 20, 20);
                }
                for (int deg = 0; deg <= 90; deg += 2)
                {
                    double rad = deg * Math.PI / 180.0;
                    int ax = isH ? hx + (int)Math.Round(r * Math.Cos(rad)) : hx - (int)Math.Round(r * Math.Sin(rad));
                    int ay = isH ? hy - (int)Math.Round(r * Math.Sin(rad)) : hy + (int)Math.Round(r * Math.Cos(rad));
                    FillRect(ax, ay, ax + 1, ay + 1, 20, 20, 20);
                }
            }
        }

        // Apply deterministic luminance noise when requested (tests noise robustness)
        if (v.NoiseAmplitude > 0)
        {
            var rng = new Random(v.Seed);
            for (int i = 0; i < rgb.Length; i += 3)
            {
                int d = rng.Next(-v.NoiseAmplitude, v.NoiseAmplitude + 1);
                rgb[i] = (byte)Math.Clamp(rgb[i] + d, 0, 255);
                rgb[i + 1] = (byte)Math.Clamp(rgb[i + 1] + d, 0, 255);
                rgb[i + 2] = (byte)Math.Clamp(rgb[i + 2] + d, 0, 255);
            }
        }

        return (new RgbImage(imgW, imgH, rgb), tf);
    }

    public static List<SyntheticBenchmarkCaseResult> RunSuite(
        IReadOnlyList<SyntheticStyleVariant>? variants = null,
        IReadOnlyList<string>? archetypes = null)
    {
        var varList = variants ?? DefaultVariants;
        var archList = archetypes ?? ["rect-3room"];
        var results = new List<SyntheticBenchmarkCaseResult>();
        foreach (var arch in archList)
        {
            foreach (var v in varList)
            {
                var plan = BuildArchetypePlan(arch, v);
                var (img, tf) = Render(plan, v);
                var detected = DeterministicPlanDetector.Detect(img, tf, plan.FloorName);
                var report = DeterministicPlanDetector.CompareAgainstFixture(detected, plan);

                var failures = new List<string>();
                if (report.Walls.Matched < report.Walls.ExpectedCount)
                    failures.Add($"walls {report.Walls.Matched}/{report.Walls.ExpectedCount}");
                if (report.Walls.Extra > 1)
                    failures.Add($"extraWalls={report.Walls.Extra}");
                if (report.Columns.Matched < report.Columns.ExpectedCount - 1)
                    failures.Add($"columns {report.Columns.Matched}/{report.Columns.ExpectedCount}");
                if (report.Windows.Matched < report.Windows.ExpectedCount || report.Windows.Extra > 0)
                    failures.Add($"windows {report.Windows.Matched}/{report.Windows.ExpectedCount} extra={report.Windows.Extra}");
                if (report.Doors.Matched < report.Doors.ExpectedCount)
                    failures.Add($"doors {report.Doors.Matched}/{report.Doors.ExpectedCount}");

                results.Add(new SyntheticBenchmarkCaseResult(arch, v.Name, img.Width, img.Height, report, failures.Count == 0, failures));
            }
        }
        return results;
    }

    public static List<SyntheticBenchmarkCaseResult> RunMultiProjectSuite() =>
        RunSuite(DefaultVariants, DefaultArchetypes);
}
