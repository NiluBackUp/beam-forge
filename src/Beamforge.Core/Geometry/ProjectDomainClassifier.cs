using System.Text.RegularExpressions;

namespace Beamforge.Core.Geometry;

/// <summary>
/// Per-domain isolated settings profile. Each classified project gets exactly one profile so
/// residential, commercial, industrial, site/civil, marine GA and unknown inputs never share rules.
/// </summary>
public sealed record DomainSettings(
    string PipelineAction,
    bool AllowedToBuildStructure,
    bool FootingsOnlyAtGround,
    double MinBayFt,
    string FramingProfile,
    int MaxColumnsPerFloor,
    int BatchTransactionSize,
    bool AllowCurtainWallPanels,
    bool AllowFurnitureRules,
    bool DetectStairVoids,
    bool IsolatedPadFootings,
    bool RequiresPhase2Unlock,
    bool RequiresQaReview);

public sealed record ProjectDomainResult(
    string Domain,
    string DisplayName,
    bool IsSupportedBuildingDomain,
    bool IsMarineDomain,
    int HttpStatus,
    int SignalCount,
    List<string> MatchedSignals,
    string Message,
    string QaReport,
    string RevisionCloudNote,
    int FakeWallsColumnsFootings,
    DomainSettings Settings);

/// <summary>
/// Persisted per-project domain profile (SQLite table project_domains, migration 0007).
/// Holds the rules-only verdict and isolated settings: zero raw OCR text, zero coordinates.
/// </summary>
public sealed class ProjectDomainRecord
{
    public string ProjectId { get; set; } = "";
    public string Domain { get; set; } = ProjectDomainClassifier.UnknownUnsupported;
    public string DisplayName { get; set; } = "";
    public int HttpStatus { get; set; } = 200;
    public bool IsSupportedBuildingDomain { get; set; }
    public bool IsMarineDomain { get; set; }
    public int SignalCount { get; set; }
    public List<string> MatchedSignals { get; set; } = [];
    public string Message { get; set; } = "";
    public string QaReport { get; set; } = "";
    public string RevisionCloudNote { get; set; } = "";
    public DomainSettings Settings { get; set; } = ProjectDomainClassifier.GetSettings(ProjectDomainClassifier.UnknownUnsupported);
    public string ClassifiedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";

    public ProjectDomainResult ToResult() => new(
        Domain, DisplayName, IsSupportedBuildingDomain, IsMarineDomain, HttpStatus,
        SignalCount, MatchedSignals, Message, QaReport, RevisionCloudNote, 0, Settings);
}

/// <summary>
/// Six-domain project classifier (zero stored coordinates, zero client data, rules only).
/// Marine vessel GA delegates to <see cref="MarineDomainGuard"/> (>= 3 signals) and is the
/// only domain that refuses with HTTP 422 and zero fake building elements.
/// </summary>
public static class ProjectDomainClassifier
{
    public const string BuildingResidential = "building_residential";
    public const string BuildingCommercial = "building_commercial";
    public const string IndustrialWarehouse = "industrial_warehouse";
    public const string MarineVesselGa = "marine_vessel_ga";
    public const string CivilSite = "civil_site";
    public const string UnknownUnsupported = "unknown_unsupported";

    public const int DomainSignalThreshold = 2;

    // Deterministic tie-break: building domains win over site/civil when counts are equal.
    private static readonly string[] TieBreakOrder =
    [
        IndustrialWarehouse,
        BuildingCommercial,
        BuildingResidential,
        CivilSite
    ];

    private static readonly Dictionary<string, (string Display, DomainSettings Settings, (string Key, Regex Pattern)[] Signals)> Profiles =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [BuildingResidential] = (
                "Building — Residential",
                new DomainSettings(
                    PipelineAction: "build_phase1_then_phase2",
                    AllowedToBuildStructure: true,
                    FootingsOnlyAtGround: true,
                    MinBayFt: 10.0,
                    FramingProfile: "residential_wood_or_rc_uniform",
                    MaxColumnsPerFloor: 120,
                    BatchTransactionSize: 100,
                    AllowCurtainWallPanels: false,
                    AllowFurnitureRules: true,
                    DetectStairVoids: true,
                    IsolatedPadFootings: false,
                    RequiresPhase2Unlock: false,
                    RequiresQaReview: false),
                [
                    ("LEVEL_OR_FLOOR", new Regex(@"\b(LEVEL\s*[1-3]|FIRST\s+FLOOR|SECOND\s+FLOOR|GROUND\s+FLOOR|UPPER\s+FLOOR)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("BEDROOM", new Regex(@"\b(BEDROOM|BED\s*ROOM|MASTER\s+BED|ENSUITE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("KITCHEN", new Regex(@"\bKITCHEN\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("BATH", new Regex(@"\b(BATH(?:ROOM)?|LIVING\s+ROOM|DINING\s+ROOM|LAUNDRY)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("FOUNDATION", new Regex(@"\b(FOUNDATION|FOOTING)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("HOUSE_TYPE", new Regex(@"\b(RESIDENCE|DWELLING|VILLA|TOWNHOUSE|APARTMENT|BUNGALOW)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled))
                ]),
            [BuildingCommercial] = (
                "Building — Commercial",
                new DomainSettings(
                    PipelineAction: "build_large_project_mode",
                    AllowedToBuildStructure: true,
                    FootingsOnlyAtGround: true,
                    MinBayFt: 20.0,
                    FramingProfile: "commercial_rc_or_steel_frame",
                    MaxColumnsPerFloor: 400,
                    BatchTransactionSize: 250,
                    AllowCurtainWallPanels: true,
                    AllowFurnitureRules: true,
                    DetectStairVoids: true,
                    IsolatedPadFootings: false,
                    RequiresPhase2Unlock: false,
                    RequiresQaReview: false),
                [
                    ("CORE", new Regex(@"\b(CORE|CORE\s+WALL|ELEVATOR|PODIUM)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("LOBBY", new Regex(@"\b(LOBBY|LIFT\s+LOBBY|RECEPTION)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("CORRIDOR", new Regex(@"\bCORRIDOR\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("MEP_SHAFT", new Regex(@"\bMEP\s+SHAFT\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("FIRE_EXIT", new Regex(@"\b(FIRE\s+EXIT|FIRE\s+STAIR)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("CURTAIN_WALL", new Regex(@"\b(CURTAIN\s+WALL|STORE\s*FRONT)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("GRID_LABEL", new Regex(@"\bGRID\s+[A-Z]{1,2}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("OFFICE", new Regex(@"\b(OFFICE|OPEN\s+OFFICE|MEETING\s+ROOM|CONFERENCE|WORKSTATION)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("PARKING", new Regex(@"\bPARKING\b", RegexOptions.IgnoreCase | RegexOptions.Compiled))
                ]),
            [IndustrialWarehouse] = (
                "Industrial — Warehouse / Portal Frame",
                new DomainSettings(
                    PipelineAction: "plan_and_validate_steel_profile",
                    AllowedToBuildStructure: true,
                    FootingsOnlyAtGround: true,
                    MinBayFt: 25.0,
                    FramingProfile: "steel_portal_frame_clear_span",
                    MaxColumnsPerFloor: 300,
                    BatchTransactionSize: 150,
                    AllowCurtainWallPanels: false,
                    AllowFurnitureRules: false,
                    DetectStairVoids: false,
                    IsolatedPadFootings: true,
                    RequiresPhase2Unlock: false,
                    RequiresQaReview: false),
                [
                    ("CLEAR_SPAN", new Regex(@"\bCLEAR\s+SPAN\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("PORTAL_FRAME", new Regex(@"\b(PORTAL\s+FRAME|STEEL\s+PORTAL)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("STEEL_TRUSS", new Regex(@"\bSTEEL\s+TRUSS\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("LOADING_DOCK", new Regex(@"\bLOADING\s+DOCK\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("GRADE_SLAB", new Regex(@"\bGRADE\s+SLAB\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("WAREHOUSE", new Regex(@"\b(WAREHOUSE|DISTRIBUTION\s+CENTER|LOGISTICS)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("INDUSTRIAL", new Regex(@"\b(INDUSTRIAL|FACTORY|MANUFACTURING)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("CRANE", new Regex(@"\b(OVERHEAD\s+CRANE|TRUCK\s+APRON|WIDE\s+BAY)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("RACKING", new Regex(@"\b(RACKING|MEZZANINE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled))
                ]),
            [MarineVesselGa] = (
                "Marine — Vessel General Arrangement (unsupported)",
                new DomainSettings(
                    PipelineAction: "refuse_http_422",
                    AllowedToBuildStructure: false,
                    FootingsOnlyAtGround: false,
                    MinBayFt: 0.0,
                    FramingProfile: "none",
                    MaxColumnsPerFloor: 0,
                    BatchTransactionSize: 0,
                    AllowCurtainWallPanels: false,
                    AllowFurnitureRules: false,
                    DetectStairVoids: false,
                    IsolatedPadFootings: false,
                    RequiresPhase2Unlock: false,
                    RequiresQaReview: true),
                []),
            [CivilSite] = (
                "Civil — Site / Topography (Phase 2 environment only)",
                new DomainSettings(
                    PipelineAction: "phase2_site_environment_only",
                    AllowedToBuildStructure: false,
                    FootingsOnlyAtGround: false,
                    MinBayFt: 0.0,
                    FramingProfile: "none",
                    MaxColumnsPerFloor: 0,
                    BatchTransactionSize: 0,
                    AllowCurtainWallPanels: false,
                    AllowFurnitureRules: false,
                    DetectStairVoids: false,
                    IsolatedPadFootings: false,
                    RequiresPhase2Unlock: true,
                    RequiresQaReview: true),
                [
                    ("TOPOGRAPHY", new Regex(@"\bTOPOGRAPH\w*\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("CONTOUR", new Regex(@"\bCONTOUR\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("PROPERTY_LINE", new Regex(@"\bPROPERTY\s+LINE\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("BEARING", new Regex(@"\bBEARING\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("PLANTING_SCHEDULE", new Regex(@"\b(PLANTING|TREE|PAVING)\s+SCHEDULE\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("DRAINAGE", new Regex(@"\b(DRAINAGE|STORM\s+WATER)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("SITE_PLAN", new Regex(@"\bSITE\s+PLAN\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("GRADING", new Regex(@"\b(GRADING|EXISTING\s+GRADE|FINISHED\s+GRADE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("SETBACK", new Regex(@"\b(SETBACK|EASEMENT)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
                    ("SURVEY", new Regex(@"\b(TOPO\s+SURVEY|SPOT\s+LEVEL|BOUNDARY\s+LINE)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled))
                ])
        };

    public static DomainSettings GetSettings(string domain)
    {
        if (domain == UnknownUnsupported)
            return UnknownSettings;
        return Profiles.TryGetValue(domain, out var profile) ? profile.Settings : UnknownSettings;
    }

    private static readonly DomainSettings UnknownSettings = new(
        PipelineAction: "pause_for_review",
        AllowedToBuildStructure: false,
        FootingsOnlyAtGround: false,
        MinBayFt: 0.0,
        FramingProfile: "none",
        MaxColumnsPerFloor: 0,
        BatchTransactionSize: 0,
        AllowCurtainWallPanels: false,
        AllowFurnitureRules: false,
        DetectStairVoids: false,
        IsolatedPadFootings: false,
        RequiresPhase2Unlock: true,
        RequiresQaReview: true);

    /// <summary>
    /// Classifies OCR text (and optional file name) into one of the six isolated domains.
    /// Threshold-based, deterministic, and safe for empty input (returns unknown_unsupported).
    /// </summary>
    public static ProjectDomainResult Analyze(IEnumerable<string>? ocrLines, string? fileNameHint = null)
    {
        var lines = (ocrLines ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        var textParts = new List<string>(lines);
        if (!string.IsNullOrWhiteSpace(fileNameHint))
            textParts.Add(fileNameHint!);
        var text = string.Join("\n", textParts);

        // 1. Marine GA guard runs first and is the only 422 refusal path.
        var marine = MarineDomainGuard.Inspect(lines, fileNameHint);
        if (marine.IsMarineDomain)
        {
            return new ProjectDomainResult(
                Domain: MarineVesselGa,
                DisplayName: Profiles[MarineVesselGa].Display,
                IsSupportedBuildingDomain: false,
                IsMarineDomain: true,
                HttpStatus: 422,
                SignalCount: marine.SignalCount,
                MatchedSignals: marine.MatchedSignals,
                Message: marine.Message,
                QaReport: marine.Message,
                RevisionCloudNote: marine.RevisionCloudNote,
                FakeWallsColumnsFootings: 0,
                Settings: GetSettings(MarineVesselGa));
        }

        // 2. Empty OCR or no domain signal => never guess.
        if (lines.Count == 0 || text.Trim().Length == 0)
            return UnknownResult("Unsupported domain: empty OCR text (0 characters). Pause for Drawing Register review; do not guess scale, origin, or domain.");

        // 3. Score each candidate domain by matched signal count; tie-break order decides equal counts.
        // TieBreakOrder is already in priority order; OrderByDescending is stable, so equal scores keep it.
        var best = TieBreakOrder
            .Select(d => (Domain: d, Matched: Profiles[d].Signals.Where(s => s.Pattern.IsMatch(text)).Select(s => s.Key).ToList()))
            .OrderByDescending(x => x.Matched.Count)
            .First();

        if (best.Matched.Count < DomainSignalThreshold)
        {
            var why = best.Matched.Count == 1
                ? $"Only 1 weak signal ({string.Join(", ", best.Matched)}); ambiguous domain."
                : "No building, industrial, or site/civil domain signals matched.";
            return UnknownResult($"Unsupported domain: {why} Pause for review; never guess origin/scale/domain.");
        }

        var settings = GetSettings(best.Domain);
        var signalSummary = string.Join(", ", best.Matched);
        bool isBuilding = best.Domain is BuildingResidential or BuildingCommercial or IndustrialWarehouse;
        string message = best.Domain == CivilSite
            ? $"Domain: {best.Domain} ({best.Matched.Count} signals: {signalSummary}). Site/civil profile only; Phase 2 Site & Environment runs; structure build stays locked."
            : $"Domain: {best.Domain} ({best.Matched.Count} signals: {signalSummary}). {(isBuilding ? "Build pipeline enabled with isolated domain settings." : "Paused.")}";
        string qaNote = best.Domain == CivilSite
            ? $"BF QA: Site/civil domain ({signalSummary}). Phase 2 Site & Environment only; no building walls/columns/footings invented. QA cloud if contours/bearings are weak."
            : "";
        return new ProjectDomainResult(
            Domain: best.Domain,
            DisplayName: Profiles[best.Domain].Display,
            IsSupportedBuildingDomain: isBuilding,
            IsMarineDomain: false,
            HttpStatus: 200,
            SignalCount: best.Matched.Count,
            MatchedSignals: best.Matched,
            Message: message,
            QaReport: message,
            RevisionCloudNote: qaNote,
            FakeWallsColumnsFootings: 0,
            Settings: settings);
    }

    private static ProjectDomainResult UnknownResult(string message) => new(
        Domain: UnknownUnsupported,
        DisplayName: "Unknown / Unsupported (needs review)",
        IsSupportedBuildingDomain: false,
        IsMarineDomain: false,
        HttpStatus: 200,
        SignalCount: 0,
        MatchedSignals: [],
        Message: message,
        QaReport: message,
        RevisionCloudNote: $"BF QA: {message}",
        FakeWallsColumnsFootings: 0,
        Settings: UnknownSettings);
}
