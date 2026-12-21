using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;

namespace Beamforge.Core.AI;

public static class SixAgentIds
{
    public const string Intake = "intake";
    public const string Structure = "structure";
    public const string Architecture = "architecture";
    public const string Mep = "mep";
    public const string Documentation = "documentation";
    public const string Validator = "validator";

    public static readonly string[] Ordered = [Intake, Structure, Architecture, Mep, Documentation, Validator];

    public static readonly string[] LockedBuildPhaseOrder =
    [
        "foundation", "columns", "beams", "walls", "slabs", "openings", "stairs", "roofs", "railings", "rooms", "furniture", "mep", "documentation"
    ];
}

public static class SixAgentStatuses
{
    public const string Waiting = "waiting";
    public const string Reading = "reading";
    public const string Planning = "planning";
    public const string NeedsUser = "needs_user";
    public const string Done = "done";
    public const string Failed = "failed";
}

public sealed class DocumentationSetupConfig
{
    public string TitleBlockName { get; set; } = "Generic Beamforge Title Block";
    public string SheetSize { get; set; } = "ANSI D (34x22 in)";
    public string NumberingScheme { get; set; } = "A-{seq:000}";
    public string NamingScheme { get; set; } = "{level} - {viewType}";
    public List<string> IncludedViewTypes { get; set; } = ["floor_plan", "elevation_n", "elevation_s", "elevation_e", "elevation_w", "section", "3d_iso"];
    public List<string> ScheduleDefinitions { get; set; } = ["door", "window", "aluminium_items", "wall_volume", "foundation", "column", "beam"];
    public List<string> AluminiumKeywords { get; set; } = ["WIN", "curtain", "mullion", "louver", "aluminium", "aluminum"];
    public bool UserConfirmed { get; set; }
    public bool Phase2Enabled { get; set; } = false; // Locked false until Ikio explicitly opens Phase 2
    public string UpdatedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
}

public sealed class SheetPlanPreviewItem
{
    public string SheetNumber { get; set; } = "";
    public string SheetName { get; set; } = "";
    public string ViewType { get; set; } = "";
    public string PhaseStatus { get; set; } = "deferred-phase-2";
    public string Notes { get; set; } = "";
}

public sealed class DocumentationPreviewPlan
{
    public string PhaseStatus { get; set; } = "deferred-phase-2";
    public bool RunEnabled { get; set; } = false;
    public DocumentationSetupConfig Setup { get; set; } = new();
    public List<SheetPlanPreviewItem> PlannedSheets { get; set; } = [];
    public List<string> SchedulePreviewNames { get; set; } = [];
    public int ElementCountCheckTotal { get; set; }
    public int VerifiedAluminiumItemCount { get; set; } // Read-back Revit elements ONLY (never planned-only)
}

public sealed class AgentPlanRecord
{
    public string AgentId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Status { get; set; } = SixAgentStatuses.Waiting;
    public bool ApprovalRequired { get; set; } = true;
    public bool Approved { get; set; }
    public string? ApprovedAtUtc { get; set; }
    /// <summary>Honest planned item count from CV/rules — NEVER mixed with VerifiedPlacedCount.</summary>
    public int PlannedCount { get; set; }
    /// <summary>Honest verified Revit BF_ID read-back count ONLY — 0 until Revit confirms placement.</summary>
    public int VerifiedPlacedCount { get; set; }
    public string Note { get; set; } = "";
    public string PhaseScope { get; set; } = "phase-1"; // "phase-1" | "deferred-phase-2"
    public string PlanSummaryJson { get; set; } = "{}";
    public List<string> Warnings { get; set; } = [];
    public List<string> Errors { get; set; } = [];
}

public sealed class SixAgentRunSnapshot
{
    public string RunId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string FloorId { get; set; } = "";
    public string FloorName { get; set; } = "";
    public bool IntakeConfirmed { get; set; }
    public string OverallState { get; set; } = SixAgentStatuses.Waiting;
    public bool CanApproveAll { get; set; }
    public bool CanBuildSerially { get; set; }
    public string BuildLockReason { get; set; } = "Run 6-agent plan first.";
    public int ValidatorErrorCount { get; set; }
    public int ValidatorWarningCount { get; set; }
    public int TotalPlannedCount { get; set; }
    public int TotalVerifiedPlacedCount { get; set; }
    public int DisconnectedCount { get; set; }
    public int NewElementsLastBuild { get; set; }
    public List<string> LockedBuildOrder { get; set; } = [.. SixAgentIds.LockedBuildPhaseOrder];
    public int MaxParallelProviderSlots { get; set; } = 2; // Free-tier guard: Gemini + Groq parallel, Cloudflare overflow
    public List<AgentPlanRecord> Agents { get; set; } = [];
    public DocumentationPreviewPlan? DocumentationPreview { get; set; }
    public string CreatedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string UpdatedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
}

/// <summary>
/// Six-Agent Parallel Planner (Intake, Structure, Architecture, MEP, Documentation, Validator).
/// - Agents 1-5 plan in parallel (typed JSON plans only; zero direct Revit writes; zero executable Python).
/// - Intake requires explicit page-assignment confirmation before planning proceeds.
/// - Provider concurrency stays capped at MaxParallelProviderSlots (default 2: Gemini + Groq, Cloudflare overflow).
/// - MEP with no source data reports status=done, "No MEP input, 0 elements planned", approval NOT required.
/// - Documentation stays deferred-phase-2 with read-only 01 Setup + sheet-plan preview only.
/// - plannedCount and verifiedPlacedCount are strictly separate everywhere.
/// </summary>
public sealed class SixAgentPlanner(AutonomousGuideLoader guides)
{
    public static readonly string[] MepKeywords =
        ["fire", "sprinkler", "lighting", "luminaire", "plumbing", "piping", "drain", "sanitary", "electrical", "conduit", "panelboard", "hvac", "duct"];

    public async Task<SixAgentRunSnapshot> PlanParallelAsync(
        ProjectRecord project,
        FloorRecord floor,
        IReadOnlyList<ElementRecord> floorElements,
        bool intakeConfirmed,
        DocumentationSetupConfig? docSetup = null,
        IReadOnlyList<string>? intakeTextHints = null,
        IReadOnlyList<string>? verifiedRevitBfIds = null,
        int maxParallelProviderSlots = 2,
        CancellationToken ct = default)
    {
        var runId = "sa_" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss") + "_" + Guid.NewGuid().ToString("N")[..6];
        var setup = docSetup ?? new DocumentationSetupConfig();
        var verifiedSet = new HashSet<string>(verifiedRevitBfIds ?? [], StringComparer.OrdinalIgnoreCase);

        // Hard Guard: Intake MUST have explicit page-assignment confirmation before planning proceeds
        if (!intakeConfirmed)
        {
            var waitingAgents = new List<AgentPlanRecord>
            {
                new() { AgentId = SixAgentIds.Intake, DisplayName = "1. Intake Agent", Status = SixAgentStatuses.NeedsUser, ApprovalRequired = true, Note = "Confirm Drawing Register page assignment before planning.", PhaseScope = "phase-1" },
                new() { AgentId = SixAgentIds.Structure, DisplayName = "2. Structure Agent", Status = SixAgentStatuses.Waiting, ApprovalRequired = true, Note = "Waiting for Intake page assignment confirmation.", PhaseScope = "phase-1" },
                new() { AgentId = SixAgentIds.Architecture, DisplayName = "3. Architecture Agent", Status = SixAgentStatuses.Waiting, ApprovalRequired = true, Note = "Waiting for Intake page assignment confirmation.", PhaseScope = "phase-1" },
                new() { AgentId = SixAgentIds.Mep, DisplayName = "4. MEP Agent", Status = SixAgentStatuses.Waiting, ApprovalRequired = false, Note = "Waiting for Intake page assignment confirmation.", PhaseScope = "phase-1" },
                new() { AgentId = SixAgentIds.Documentation, DisplayName = "5. Documentation Agent", Status = SixAgentStatuses.Waiting, ApprovalRequired = false, Note = "Read-only sheet-plan preview (deferred-phase-2).", PhaseScope = "deferred-phase-2" },
                new() { AgentId = SixAgentIds.Validator, DisplayName = "6. Validator Agent", Status = SixAgentStatuses.Waiting, ApprovalRequired = false, Note = "Waiting for parallel plans.", PhaseScope = "phase-1" },
            };
            var gated = new SixAgentRunSnapshot
            {
                RunId = runId,
                ProjectId = project.Id,
                FloorId = floor.Id,
                FloorName = floor.Name,
                IntakeConfirmed = false,
                OverallState = SixAgentStatuses.NeedsUser,
                MaxParallelProviderSlots = Math.Clamp(maxParallelProviderSlots, 1, 2),
                Agents = waitingAgents
            };
            RecomputeGatesAndTotals(gated);
            return gated;
        }

        // Parallel planning across Agents 1-5 (pure typed JSON plans, zero Revit API calls, concurrency guarded)
        var tIntake = Task.Run(() => BuildIntakePlan(floor, floorElements, intakeTextHints), ct);
        var tStruct = Task.Run(() => BuildStructurePlan(floor, floorElements, verifiedSet), ct);
        var tArch = Task.Run(() => BuildArchitecturePlan(floor, floorElements, verifiedSet, setup.Phase2Enabled), ct);
        var tMep = Task.Run(() => BuildMepPlan(floorElements, intakeTextHints, verifiedSet), ct);
        var tDoc = Task.Run(() => BuildDocumentationPlan(floor, floorElements, setup, verifiedSet), ct);

        await Task.WhenAll(tIntake, tStruct, tArch, tMep, tDoc);

        var intakeRec = await tIntake;
        var structRec = await tStruct;
        var archRec = await tArch;
        var mepRec = await tMep;
        var (docRec, docPreview) = await tDoc;

        // Agent 6: Validator gate runs AFTER parallel planning
        var valRec = BuildValidatorPlan(floor, floorElements, guides);

        var snap = new SixAgentRunSnapshot
        {
            RunId = runId,
            ProjectId = project.Id,
            FloorId = floor.Id,
            FloorName = floor.Name,
            IntakeConfirmed = true,
            MaxParallelProviderSlots = Math.Clamp(maxParallelProviderSlots, 1, 2),
            Agents = [intakeRec, structRec, archRec, mepRec, docRec, valRec],
            DocumentationPreview = docPreview
        };

        RecomputeGatesAndTotals(snap);
        return snap;
    }

    public static void RecomputeGatesAndTotals(SixAgentRunSnapshot snap)
    {
        var val = snap.Agents.FirstOrDefault(a => a.AgentId == SixAgentIds.Validator);
        var str = snap.Agents.FirstOrDefault(a => a.AgentId == SixAgentIds.Structure);
        var arc = snap.Agents.FirstOrDefault(a => a.AgentId == SixAgentIds.Architecture);
        var itk = snap.Agents.FirstOrDefault(a => a.AgentId == SixAgentIds.Intake);

        snap.ValidatorErrorCount = val?.Errors.Count ?? 0;
        snap.ValidatorWarningCount = val?.Warnings.Count ?? 0;

        // Strictly separate planned vs verified counters — Documentation preview counts NEVER inflate model totals
        snap.TotalPlannedCount = snap.Agents
            .Where(a => a.AgentId is SixAgentIds.Structure or SixAgentIds.Architecture or SixAgentIds.Mep)
            .Sum(a => a.PlannedCount);
        snap.TotalVerifiedPlacedCount = snap.Agents
            .Where(a => a.AgentId is SixAgentIds.Structure or SixAgentIds.Architecture or SixAgentIds.Mep)
            .Sum(a => a.VerifiedPlacedCount);

        bool intakeOk = snap.IntakeConfirmed && itk is not null;
        snap.CanApproveAll = intakeOk && snap.ValidatorErrorCount == 0 && snap.Agents.Any(a => a.Status is SixAgentStatuses.Done or SixAgentStatuses.NeedsUser);

        bool structApproved = str?.Approved == true;
        bool archApproved = arc?.Approved == true;
        // MEP approval is explicitly NOT required when there is no MEP input
        snap.CanBuildSerially = intakeOk && structApproved && archApproved && snap.ValidatorErrorCount == 0;

        if (!snap.IntakeConfirmed)
        {
            snap.OverallState = SixAgentStatuses.NeedsUser;
            snap.BuildLockReason = "Confirm Intake page assignment before planning.";
        }
        else if (snap.ValidatorErrorCount > 0)
        {
            snap.OverallState = SixAgentStatuses.Failed;
            snap.BuildLockReason = $"Validator blocked build: {snap.ValidatorErrorCount} error(s) must be resolved first. Approve All is disabled.";
        }
        else if (!structApproved || !archApproved)
        {
            snap.OverallState = SixAgentStatuses.NeedsUser;
            var missing = new List<string>();
            if (!structApproved) missing.Add("Structure");
            if (!archApproved) missing.Add("Architecture");
            snap.BuildLockReason = $"Approve {string.Join(" + ", missing)} (or Approve All) to unlock serial Revit build.";
        }
        else
        {
            snap.OverallState = SixAgentStatuses.Done;
            snap.BuildLockReason = "Unlocked — ready for serial single-threaded Revit build.";
        }
        snap.UpdatedUtc = DateTimeOffset.UtcNow.ToString("O");
    }

    private static AgentPlanRecord BuildIntakePlan(FloorRecord floor, IReadOnlyList<ElementRecord> elements, IReadOnlyList<string>? hints)
    {
        var summary = new JsonObject
        {
            ["floorId"] = floor.Id,
            ["floorName"] = floor.Name,
            ["levelElevationFt"] = floor.LevelElevationFt,
            ["floorHeightFt"] = floor.FloorHeightFt,
            ["elementCount"] = elements.Count,
            ["hintCount"] = hints?.Count ?? 0,
            ["providerRouting"] = "gemini+groq parallel (cap=2), cloudflare overflow"
        };
        return new AgentPlanRecord
        {
            AgentId = SixAgentIds.Intake,
            DisplayName = "1. Intake Agent",
            Status = SixAgentStatuses.Done,
            ApprovalRequired = true,
            Approved = true, // Already confirmed by Intake gate guard!
            ApprovedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            PlannedCount = 0, // Intake classifies sheets, does not draw structural elements
            VerifiedPlacedCount = 0,
            Note = $"Page assignment confirmed for '{floor.Name}' (elev={floor.LevelElevationFt:0.##} ft, {elements.Count} candidate element(s)).",
            PhaseScope = "phase-1",
            PlanSummaryJson = summary.ToJsonString()
        };
    }

    private static AgentPlanRecord BuildStructurePlan(FloorRecord floor, IReadOnlyList<ElementRecord> elements, HashSet<string> verifiedIds)
    {
        var elems = elements.Where(e => IsStructureCategory(e.Category)).ToList();
        int verified = elems.Count(e => verifiedIds.Contains(e.Id) || !string.IsNullOrWhiteSpace(e.RevitUniqueId));
        var byCat = elems.GroupBy(e => (e.Category ?? "").ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Count());
        var payload = new JsonObject
        {
            ["floorId"] = floor.Id,
            ["levelElevationFt"] = floor.LevelElevationFt,
            ["countsByCategory"] = JsonSerializer.SerializeToNode(byCat),
            ["bfIds"] = JsonSerializer.SerializeToNode(elems.Select(e => e.Id).Take(60).ToList()),
            ["ruleNote"] = floor.LevelElevationFt > 0.1
                ? "Upper floor: zero footings; extend W1 exterior columns only."
                : "Ground floor: F1 footings 1:1 under C1 columns; B1 beams at upper level zero offsets."
        };
        return new AgentPlanRecord
        {
            AgentId = SixAgentIds.Structure,
            DisplayName = "2. Structure Agent",
            Status = SixAgentStatuses.Done,
            ApprovalRequired = true,
            PlannedCount = elems.Count,
            VerifiedPlacedCount = verified,
            Note = $"Planned {elems.Count} structural element(s) ({string.Join(", ", byCat.Select(kv => $"{kv.Key}={kv.Value}"))}); verified in Revit: {verified}.",
            PhaseScope = "phase-1",
            PlanSummaryJson = payload.ToJsonString()
        };
    }

    private static AgentPlanRecord BuildArchitecturePlan(FloorRecord floor, IReadOnlyList<ElementRecord> elements, HashSet<string> verifiedIds, bool phase2Enabled = false)
    {
        var elems = elements.Where(e => IsArchitectureCategory(e.Category)).ToList();
        int verified = elems.Count(e => verifiedIds.Contains(e.Id) || !string.IsNullOrWhiteSpace(e.RevitUniqueId));
        var byCat = elems.GroupBy(e => (e.Category ?? "").ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.Count());
        var payload = new JsonObject
        {
            ["floorId"] = floor.Id,
            ["countsByCategory"] = JsonSerializer.SerializeToNode(byCat),
            ["bfIds"] = JsonSerializer.SerializeToNode(elems.Select(e => e.Id).Take(60).ToList()),
            ["roomTagsStatus"] = phase2Enabled ? "phase-2-active" : "deferred-phase-2"
        };
        return new AgentPlanRecord
        {
            AgentId = SixAgentIds.Architecture,
            DisplayName = "3. Architecture Agent",
            Status = SixAgentStatuses.Done,
            ApprovalRequired = true,
            PlannedCount = elems.Count,
            VerifiedPlacedCount = verified,
            Note = phase2Enabled
                ? $"Phase 2 active: planned {elems.Count} arch element(s) (walls, openings, stairs, rooms, furniture, roofs/railings); verified: {verified}."
                : $"Planned {elems.Count} wall/opening/stair element(s) (room tags deferred-phase-2); verified in Revit: {verified}.",
            PhaseScope = phase2Enabled ? "phase-2" : "phase-1",
            PlanSummaryJson = payload.ToJsonString()
        };
    }

    private static AgentPlanRecord BuildMepPlan(IReadOnlyList<ElementRecord> elements, IReadOnlyList<string>? textHints, HashSet<string> verifiedIds)
    {
        var mepElems = elements.Where(e =>
            (e.Category ?? "").ToLowerInvariant() is "mep" or "fire" or "lighting" or "plumbing" or "electrical").ToList();
        bool hasHint = (textHints ?? []).Any(h =>
        {
            var l = (h ?? "").ToLowerInvariant();
            return MepKeywords.Any(kw => l.Contains(kw));
        });

        if (mepElems.Count == 0 && !hasHint)
        {
            return new AgentPlanRecord
            {
                AgentId = SixAgentIds.Mep,
                DisplayName = "4. MEP Agent",
                Status = SixAgentStatuses.Done,
                ApprovalRequired = false, // Explicitly NOT required when no MEP input
                Approved = false,
                PlannedCount = 0,
                VerifiedPlacedCount = 0,
                Note = "No MEP input, 0 elements planned",
                PhaseScope = "phase-1",
                PlanSummaryJson = "{\"hasMepInput\":false,\"plannedCount\":0,\"note\":\"Never invents MEP runs.\"}"
            };
        }

        int verified = mepElems.Count(e => verifiedIds.Contains(e.Id) || !string.IsNullOrWhiteSpace(e.RevitUniqueId));
        return new AgentPlanRecord
        {
            AgentId = SixAgentIds.Mep,
            DisplayName = "4. MEP Agent",
            Status = mepElems.Count > 0 ? SixAgentStatuses.Done : SixAgentStatuses.NeedsUser,
            ApprovalRequired = mepElems.Count > 0,
            PlannedCount = mepElems.Count,
            VerifiedPlacedCount = verified,
            Note = mepElems.Count > 0
                ? $"Detected {mepElems.Count} MEP element(s) from input drawings; verified in Revit: {verified}."
                : "MEP keyword detected in sheet text, but 0 MEP geometry elements extracted — review required.",
            PhaseScope = "phase-1",
            PlanSummaryJson = JsonSerializer.Serialize(new { hasMepInput = true, plannedCount = mepElems.Count, verifiedPlacedCount = verified })
        };
    }

    private static (AgentPlanRecord Record, DocumentationPreviewPlan Preview) BuildDocumentationPlan(
        FloorRecord floor,
        IReadOnlyList<ElementRecord> elements,
        DocumentationSetupConfig setup,
        HashSet<string> verifiedIds)
    {
        var sheets = new List<SheetPlanPreviewItem>();
        int seq = 101;
        string pStatus = setup.Phase2Enabled ? "phase-2-active" : "deferred-phase-2";
        foreach (var vt in setup.IncludedViewTypes)
        {
            sheets.Add(new SheetPlanPreviewItem
            {
                SheetNumber = $"A-{seq++}",
                SheetName = $"{floor.Name} - {vt.Replace('_', ' ')}",
                ViewType = vt,
                PhaseStatus = pStatus,
                Notes = setup.Phase2Enabled
                    ? "Ready for 02 Run / 03 Update in Revit (ViewSheet + Viewport + ViewSchedule)."
                    : "Read-only sheet-plan preview (02 Run / 03 Update locked until Phase 2 opens)."
            });
        }

        // Aluminium items counter strictly uses verified Revit elements only (never planned-only!)
        int verifiedAlum = elements.Count(e =>
            (verifiedIds.Contains(e.Id) || !string.IsNullOrWhiteSpace(e.RevitUniqueId)) &&
            setup.AluminiumKeywords.Any(kw =>
                (e.BfCode ?? "").Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                (e.TypeName ?? "").Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                (e.Category ?? "").Contains("window", StringComparison.OrdinalIgnoreCase)));

        var preview = new DocumentationPreviewPlan
        {
            PhaseStatus = pStatus,
            RunEnabled = setup.Phase2Enabled,
            Setup = setup,
            PlannedSheets = sheets,
            SchedulePreviewNames = [.. setup.ScheduleDefinitions],
            ElementCountCheckTotal = elements.Count,
            VerifiedAluminiumItemCount = verifiedAlum
        };

        var rec = new AgentPlanRecord
        {
            AgentId = SixAgentIds.Documentation,
            DisplayName = "5. Documentation Agent",
            Status = SixAgentStatuses.Done,
            ApprovalRequired = false,
            PlannedCount = sheets.Count, // Sheet preview count ONLY — never added into TotalPlannedCount
            VerifiedPlacedCount = 0, // Populated by Revit documentation run
            Note = setup.Phase2Enabled
                ? $"Phase 2 unlocked: {sheets.Count} sheet(s), {setup.ScheduleDefinitions.Count} schedule(s) incl. aluminium ({verifiedAlum} verified in Revit). Ready for 02 Run / 03 Update."
                : $"Read-only preview: {sheets.Count} sheet(s), {setup.ScheduleDefinitions.Count} schedule def(s) incl. aluminium ({verifiedAlum} verified in Revit). 02 Run / 03 Update deferred-phase-2.",
            PhaseScope = setup.Phase2Enabled ? "phase-2" : "deferred-phase-2",
            PlanSummaryJson = JsonSerializer.Serialize(preview, JsonDefaults.Options)
        };
        return (rec, preview);
    }

    private static AgentPlanRecord BuildValidatorPlan(
        FloorRecord floor,
        IReadOnlyList<ElementRecord> elements,
        AutonomousGuideLoader guides)
    {
        var rep = guides.RunPhaseValidationGate(floor, elements);
        var errs = rep.Issues.Where(i => i.Severity == "error").Select(i => $"{i.Code}: {i.Message}").ToList();
        var warns = rep.Issues.Where(i => i.Severity == "warning").Select(i => $"{i.Code}: {i.Message}").ToList();

        // Duplicate BF_ID check
        var dupIds = elements.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        foreach (var d in dupIds)
            errs.Add($"DUPLICATE_BF_ID: Duplicate BF_ID '{d}' detected.");

        var summary = new JsonObject
        {
            ["ok"] = errs.Count == 0,
            ["errorCount"] = errs.Count,
            ["warningCount"] = warns.Count,
            ["duplicateBfIds"] = dupIds.Count,
            ["elementCount"] = elements.Count,
            ["rulesVersion"] = rep.RulesVersion
        };

        return new AgentPlanRecord
        {
            AgentId = SixAgentIds.Validator,
            DisplayName = "6. Validator Agent",
            Status = errs.Count > 0 ? SixAgentStatuses.Failed : SixAgentStatuses.Done,
            ApprovalRequired = false,
            PlannedCount = 0,
            VerifiedPlacedCount = 0,
            Note = errs.Count > 0
                ? $"BLOCKED: {errs.Count} error(s), {warns.Count} warning(s). Fix errors before approving/building."
                : $"PASS: 0 errors, {warns.Count} warning(s) across {elements.Count} element(s).",
            PhaseScope = "phase-1",
            PlanSummaryJson = summary.ToJsonString(),
            Errors = errs,
            Warnings = warns
        };
    }

    private static bool IsStructureCategory(string? cat) =>
        (cat ?? "").ToLowerInvariant() is "column" or "footing" or "foundation" or "beam" or "framing" or "slab" or "floor" or "grid" or "level";

    private static bool IsArchitectureCategory(string? cat) =>
        (cat ?? "").ToLowerInvariant() is "wall" or "door" or "window" or "opening" or "stair" or "room" or "furniture" or "fixture" or "roof" or "railing";
}
