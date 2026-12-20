using System.Text.Json;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;

namespace Beamforge.Core.AI;

public sealed record ConfidenceGateResult(
    double ComputedScore,
    bool AutoProceed,
    string Decision,
    IReadOnlyList<string> Reasons);

public sealed record AutoRunJobRecord(
    string RunId,
    string? ProjectId,
    string State,
    string? SourceFolder,
    int TotalWeight,
    int CompletedWeight,
    double ProgressPct,
    string CurrentLabel,
    string? CurrentFloor,
    string InputHash,
    string? ErrorMessage,
    string? StartedAt,
    string? HeartbeatAt,
    string? FinishedAt,
    string CreatedAt);

public sealed record AutoRunItemRecord(
    string RunId,
    string ItemId,
    string SourcePath,
    string FileName,
    string Role,
    int FloorOrder,
    string FloorName,
    string Sha256Hex,
    string ItemState,
    string CheckpointStage,
    double? AgreementRate,
    bool? LoopClosed,
    int? UnhostedOpenings,
    int SelectorCount,
    double? ComputedConfidence,
    int RetryCount,
    string? LastError,
    string? ThumbPath,
    string UpdatedAt);

public sealed record AutoRunStepRecord(
    string StepId,
    string RunId,
    int FloorOrder,
    string StageKey,
    string Title,
    string Status,
    string Summary,
    string? ThumbPath,
    string DetailJson,
    string CreatedAt);

public sealed record AutoRunSnapshot(
    AutoRunJobRecord Job,
    IReadOnlyList<AutoRunItemRecord> Items,
    IReadOnlyList<AutoRunStepRecord> Steps);

public sealed record RegisterItemUpdate(
    string ItemId,
    string Role,
    int FloorOrder,
    string FloorName,
    bool Selected);

/// <summary>
/// Deterministic confidence gate computed strictly from measurable CV/voting signals.
/// Never trusts model self-reported confidence strings.
/// </summary>
public static class ConfidenceGateEvaluator
{
    public const double AutoProceedThreshold = 0.85;

    public static ConfidenceGateResult Evaluate(
        double agreementRate,
        bool loopClosed,
        int unhostedOpenings,
        int selectorCount)
    {
        var reasons = new List<string>();
        double clampedAgreement = Math.Clamp(agreementRate, 0.0, 1.0);
        double score = clampedAgreement * 0.55
            + (loopClosed ? 0.25 : 0.0)
            + (unhostedOpenings == 0 ? 0.12 : Math.Max(0.0, 0.12 - unhostedOpenings * 0.04))
            + (selectorCount == 0 ? 0.08 : Math.Max(0.0, 0.08 - selectorCount * 0.04));
        score = Math.Round(Math.Clamp(score, 0.0, 1.0), 3);

        if (selectorCount > 0)
            reasons.Add($"{selectorCount} unresolved selector item(s) require confirmation.");
        if (!loopClosed)
            reasons.Add("Exterior wall loop is not closed cleanly.");
        if (unhostedOpenings > 0)
            reasons.Add($"{unhostedOpenings} unhosted opening(s) need review.");
        if (clampedAgreement < AutoProceedThreshold)
            reasons.Add($"Multi-model agreement {clampedAgreement * 100:F1}% is below {AutoProceedThreshold * 100:F0}% threshold.");

        bool autoProceed = selectorCount == 0 && unhostedOpenings == 0 && loopClosed && clampedAgreement >= AutoProceedThreshold;
        return new ConfidenceGateResult(
            ComputedScore: score,
            AutoProceed: autoProceed,
            Decision: autoProceed ? "auto_proceed" : "paused_selector",
            Reasons: reasons);
    }
}

/// <summary>
/// SQLite-backed Auto-Run orchestrator state machine:
/// idle -> intake -> plan_preview -> waiting_approval -> running -> paused_selector
///      -> canceling -> completed | failed | canceled
/// Enforces single active run, weighted checkpoint progress, hash-verified resume,
/// heartbeat/watchdog checks, and step gallery persistence.
/// </summary>
public sealed class AutoRunOrchestrator
{
    public const int WeightPerFloor = 100;

    private static readonly Dictionary<string, int> StageWeights = new(StringComparer.OrdinalIgnoreCase)
    {
        ["queued"] = 0,
        ["reading"] = 10,
        ["extracting"] = 35,
        ["voting"] = 55,
        ["needs_you"] = 55,
        ["building"] = 85,
        ["verifying"] = 95,
        ["done"] = 100,
        ["failed"] = 0,
        ["canceled"] = 0,
    };

    private readonly SqliteDb _db;
    private readonly SelfLearningStore _learning;

    public AutoRunOrchestrator(SqliteDb db, SelfLearningStore learning)
    {
        _db = db;
        _learning = learning;
    }

    public AutoRunSnapshot CreateRunFromRegister(DrawingRegisterResult register, string? projectId = null)
    {
        var selectedPlans = register.Items
            .Where(i => i.Selected && DrawingIntakeClassifier.IsBuildableRole(i.Role))
            .OrderBy(i => i.FloorOrder)
            .ToList();
        int totalWeight = Math.Max(0, selectedPlans.Count * WeightPerFloor);
        var inputHash = string.Join("|", selectedPlans.Select(p => $"{p.ItemId}:{p.Sha256Hex}"));
        var now = DateTimeOffset.UtcNow.ToString("O");
        var lbl = selectedPlans.Count > 0
            ? $"Assign sheets & confirm ({selectedPlans.Count} floor plan(s) selected)"
            : $"Assign sheet types below ({register.Items.Count} sheet(s) ready)";

        _db.ExecuteNonQuery(
            """
            INSERT OR REPLACE INTO autorun_jobs
              (run_id, project_id, state, source_folder, total_weight, completed_weight, progress_pct, current_label, current_floor, input_hash, heartbeat_at)
            VALUES
              (@rid, @pid, 'waiting_approval', @src, @tw, 0, 0.0, @lbl, @flr, @hash, @now);
            """,
            ("rid", register.RunId),
            ("pid", projectId),
            ("src", register.SourceFolder),
            ("tw", totalWeight),
            ("lbl", lbl),
            ("flr", selectedPlans.FirstOrDefault()?.SuggestedFloorName),
            ("hash", inputHash),
            ("now", now));

        foreach (var it in register.Items)
        {
            _db.ExecuteNonQuery(
                """
                INSERT OR REPLACE INTO autorun_items
                  (run_id, item_id, source_path, file_name, role, floor_order, floor_name, sha256_hex, item_state, checkpoint_stage, thumb_path)
                VALUES
                  (@rid, @iid, @sp, @fn, @role, @fo, @fln, @sha, @ist, 'queued', @tp);
                """,
                ("rid", register.RunId),
                ("iid", it.ItemId),
                ("sp", it.SourcePath),
                ("fn", it.FileName),
                ("role", it.Role),
                ("fo", it.FloorOrder),
                ("fln", it.SuggestedFloorName),
                ("sha", it.Sha256Hex),
                ("ist", it.Selected && DrawingIntakeClassifier.IsBuildableRole(it.Role) ? "queued" : "skipped"),
                ("tp", it.ThumbnailPath));
        }

        RecordStep(register.RunId, -1, "intake", "Folder / PDF intake", "done",
            $"Indexed {register.Items.Count} sheet(s) ({selectedPlans.Count} buildable, {register.AmbiguousCount} suggested for manual assignment).",
            selectedPlans.FirstOrDefault()?.ThumbnailPath ?? register.Items.FirstOrDefault()?.ThumbnailPath,
            JsonSerializer.Serialize(new { planCount = selectedPlans.Count, skipped = register.SkippedCount, ambiguous = register.AmbiguousCount }, JsonDefaults.Options));

        return GetRun(register.RunId)!;
    }

    public (bool Ok, int StatusCode, string? Error, AutoRunSnapshot? Snapshot) UpdateRegister(string runId, IReadOnlyList<RegisterItemUpdate> updates)
    {
        var snap = GetRun(runId);
        if (snap is null) return (false, 404, "Auto-run not found.", null);
        if (snap.Job.State is "running" or "paused_selector")
            return (false, 409, "Cannot edit drawing register while Auto-Run is active.", snap);

        var now = DateTimeOffset.UtcNow.ToString("O");
        foreach (var u in updates)
        {
            var role = (u.Role ?? "reference").Trim().ToLowerInvariant();
            bool buildable = u.Selected && DrawingIntakeClassifier.IsBuildableRole(role);
            var itemState = role == "ignore" ? "skipped" : (buildable ? "queued" : "skipped");
            var fname = string.IsNullOrWhiteSpace(u.FloorName)
                ? (role == "ground_plan" ? "Ground Floor" : role == "first_floor_plan" ? "First Floor" : role == "second_floor_plan" ? "Second Floor" : role == "foundation" ? "Foundation" : "")
                : u.FloorName.Trim();
            _db.ExecuteNonQuery(
                """
                UPDATE autorun_items
                SET role=@role, floor_order=@fo, floor_name=@fln, item_state=@ist, updated_at=@now
                WHERE run_id=@rid AND item_id=@iid;
                """,
                ("role", role), ("fo", u.FloorOrder), ("fln", fname), ("ist", itemState), ("now", now),
                ("rid", runId), ("iid", u.ItemId));
        }

        var refreshed = GetRun(runId)!;
        var buildableItems = refreshed.Items.Where(i => i.ItemState != "skipped" && DrawingIntakeClassifier.IsBuildableRole(i.Role)).ToList();
        int totalWeight = buildableItems.Count * WeightPerFloor;
        var lbl = buildableItems.Count > 0
            ? $"Register saved: {buildableItems.Count} buildable sheet(s) ready"
            : "Assign at least one sheet as Ground / First / Second Floor Plan";

        _db.ExecuteNonQuery(
            "UPDATE autorun_jobs SET total_weight=@tw, current_label=@lbl, state='waiting_approval', heartbeat_at=@now, error_message=NULL, finished_at=NULL WHERE run_id=@rid;",
            ("tw", totalWeight), ("lbl", lbl), ("now", now), ("rid", runId));
        return (true, 200, null, GetRun(runId));
    }

    private static string? Str(Dictionary<string, object?> r, string k) =>
        r.TryGetValue(k, out var v) && v is not null ? Convert.ToString(v) : null;
    private static int IntVal(Dictionary<string, object?> r, string k) =>
        r.TryGetValue(k, out var v) && v is not null ? Convert.ToInt32(v) : 0;
    private static double? DblNull(Dictionary<string, object?> r, string k) =>
        r.TryGetValue(k, out var v) && v is not null ? Convert.ToDouble(v) : null;
    private static bool? BoolNull(Dictionary<string, object?> r, string k) =>
        r.TryGetValue(k, out var v) && v is not null ? Convert.ToInt32(v) != 0 : null;

    private static AutoRunJobRecord MapJob(Dictionary<string, object?> r) => new(
        Str(r, "run_id") ?? "", Str(r, "project_id"), Str(r, "state") ?? "idle",
        Str(r, "source_folder"), IntVal(r, "total_weight"), IntVal(r, "completed_weight"),
        DblNull(r, "progress_pct") ?? 0.0, Str(r, "current_label") ?? "", Str(r, "current_floor"),
        Str(r, "input_hash") ?? "", Str(r, "error_message"), Str(r, "started_at"),
        Str(r, "heartbeat_at"), Str(r, "finished_at"), Str(r, "created_at") ?? "");

    public AutoRunSnapshot? GetRun(string runId)
    {
        var jobs = _db.Query(
            """
            SELECT run_id, project_id, state, source_folder, total_weight, completed_weight, progress_pct,
                   current_label, current_floor, input_hash, error_message, started_at, heartbeat_at, finished_at, created_at
            FROM autorun_jobs WHERE run_id = @rid;
            """,
            ("rid", runId));
        if (jobs.Count == 0) return null;

        var itemRows = _db.Query(
            """
            SELECT run_id, item_id, source_path, file_name, role, floor_order, floor_name, sha256_hex,
                   item_state, checkpoint_stage, agreement_rate, loop_closed, unhosted_openings,
                   selector_count, computed_confidence, retry_count, last_error, thumb_path, updated_at
            FROM autorun_items WHERE run_id = @rid ORDER BY CASE WHEN floor_order < 0 THEN 999 ELSE floor_order END, item_id;
            """,
            ("rid", runId));
        var items = itemRows.Select(r => new AutoRunItemRecord(
            Str(r, "run_id") ?? "", Str(r, "item_id") ?? "", Str(r, "source_path") ?? "", Str(r, "file_name") ?? "",
            Str(r, "role") ?? "", IntVal(r, "floor_order"), Str(r, "floor_name") ?? "", Str(r, "sha256_hex") ?? "",
            Str(r, "item_state") ?? "queued", Str(r, "checkpoint_stage") ?? "queued",
            DblNull(r, "agreement_rate"), BoolNull(r, "loop_closed"),
            r.TryGetValue("unhosted_openings", out var uo) && uo is not null ? Convert.ToInt32(uo) : null,
            IntVal(r, "selector_count"), DblNull(r, "computed_confidence"),
            IntVal(r, "retry_count"), Str(r, "last_error"), Str(r, "thumb_path"), Str(r, "updated_at") ?? "")).ToList();

        var stepRows = _db.Query(
            """
            SELECT step_id, run_id, floor_order, stage_key, title, status, summary, thumb_path, detail_json, created_at
            FROM autorun_steps WHERE run_id = @rid ORDER BY rowid ASC;
            """,
            ("rid", runId));
        var steps = stepRows.Select(r => new AutoRunStepRecord(
            Str(r, "step_id") ?? "", Str(r, "run_id") ?? "", IntVal(r, "floor_order"),
            Str(r, "stage_key") ?? "", Str(r, "title") ?? "", Str(r, "status") ?? "",
            Str(r, "summary") ?? "", Str(r, "thumb_path"), Str(r, "detail_json") ?? "{}", Str(r, "created_at") ?? "")).ToList();

        return new AutoRunSnapshot(MapJob(jobs[0]), items, steps);
    }

    public IReadOnlyList<AutoRunJobRecord> ListRuns(int limit = 20)
    {
        var rows = _db.Query(
            """
            SELECT run_id, project_id, state, source_folder, total_weight, completed_weight, progress_pct,
                   current_label, current_floor, input_hash, error_message, started_at, heartbeat_at, finished_at, created_at
            FROM autorun_jobs ORDER BY created_at DESC LIMIT @lim;
            """,
            ("lim", Math.Clamp(limit, 1, 100)));
        return rows.Select(MapJob).ToList();
    }

    public bool HasActiveRun(string? excludingRunId = null)
    {
        var rows = _db.Query(
            "SELECT COUNT(*) AS cnt FROM autorun_jobs WHERE state IN ('running','paused_selector','canceling') AND (@ex IS NULL OR run_id <> @ex);",
            ("ex", excludingRunId));
        return rows.Count > 0 && IntVal(rows[0], "cnt") > 0;
    }

    public (bool Ok, int StatusCode, string? Error, AutoRunSnapshot? Snapshot) ApproveAndStartRun(string runId)
    {
        var snap = GetRun(runId);
        if (snap is null) return (false, 404, "Auto-run not found.", null);
        if (snap.Job.State != "waiting_approval")
            return (false, 409, $"Cannot approve run in state '{snap.Job.State}'.", snap);
        if (HasActiveRun(runId))
            return (false, 409, "Another Auto-Run is already active. Wait or cancel it first.", snap);

        var buildable = snap.Items.Where(i => i.ItemState != "skipped" && DrawingIntakeClassifier.IsBuildableRole(i.Role)).ToList();
        if (buildable.Count == 0)
            return (false, 400, "No buildable floor plans assigned. Use the Drawing Register dropdowns to assign at least one Ground / First / Second Floor Plan, then click Save Register.", snap);

        var now = DateTimeOffset.UtcNow.ToString("O");
        _db.ExecuteNonQuery(
            "UPDATE autorun_jobs SET state='running', started_at=@now, heartbeat_at=@now, total_weight=@tw, current_label=@lbl WHERE run_id=@rid;",
            ("now", now), ("tw", buildable.Count * WeightPerFloor), ("lbl", $"Approved — starting {buildable.OrderBy(b => b.FloorOrder).First().FloorName}"), ("rid", runId));
        return (true, 200, null, GetRun(runId));
    }

    public AutoRunSnapshot? Heartbeat(string runId, string? currentLabel = null)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        if (currentLabel is not null)
        {
            _db.ExecuteNonQuery(
                "UPDATE autorun_jobs SET heartbeat_at=@now, current_label=@lbl WHERE run_id=@rid;",
                ("now", now), ("lbl", currentLabel), ("rid", runId));
        }
        else
        {
            _db.ExecuteNonQuery(
                "UPDATE autorun_jobs SET heartbeat_at=@now WHERE run_id=@rid;",
                ("now", now), ("rid", runId));
        }
        return GetRun(runId);
    }

    public (AutoRunSnapshot? Snapshot, ConfidenceGateResult? Gate) AdvanceItemCheckpoint(
        string runId,
        string itemId,
        string stage,
        double? agreementRate = null,
        bool? loopClosed = null,
        int? unhostedOpenings = null,
        int? selectorCount = null,
        string? errorMessage = null)
    {
        var snap = GetRun(runId);
        if (snap is null) return (null, null);
        var item = snap.Items.FirstOrDefault(i => string.Equals(i.ItemId, itemId, StringComparison.OrdinalIgnoreCase));
        if (item is null) return (snap, null);

        var now = DateTimeOffset.UtcNow.ToString("O");
        ConfidenceGateResult? gate = null;
        var normStage = (stage ?? "queued").ToLowerInvariant();
        var itemState = normStage;

        double? compConf = item.ComputedConfidence;
        int selCnt = selectorCount ?? item.SelectorCount;
        double? agr = agreementRate ?? item.AgreementRate;
        bool? lc = loopClosed ?? item.LoopClosed;
        int? un = unhostedOpenings ?? item.UnhostedOpenings;

        if (normStage == "voting" && agr.HasValue && lc.HasValue && un.HasValue)
        {
            gate = ConfidenceGateEvaluator.Evaluate(agr.Value, lc.Value, un.Value, selCnt);
            compConf = gate.ComputedScore;
            if (!gate.AutoProceed)
            {
                itemState = "needs_you";
                normStage = "needs_you";
            }
        }

        _db.ExecuteNonQuery(
            """
            UPDATE autorun_items
            SET item_state=@ist, checkpoint_stage=@st, agreement_rate=@agr, loop_closed=@lc,
                unhosted_openings=@un, selector_count=@sel, computed_confidence=@cc,
                last_error=@err, updated_at=@now
            WHERE run_id=@rid AND item_id=@iid;
            """,
            ("ist", itemState), ("st", normStage), ("agr", agr),
            ("lc", lc.HasValue ? (lc.Value ? 1 : 0) : null), ("un", un),
            ("sel", selCnt), ("cc", compConf), ("err", errorMessage), ("now", now),
            ("rid", runId), ("iid", itemId));

        RecalculateJobProgress(runId, item.FloorName, normStage, errorMessage, now);
        return (GetRun(runId), gate);
    }

    public AutoRunSnapshot? AnswerSelector(
        string runId,
        string itemId,
        string elementId,
        string field,
        string userChoice,
        IReadOnlyList<string> options)
    {
        var snap = GetRun(runId);
        if (snap is null) return null;
        var item = snap.Items.FirstOrDefault(i => i.ItemId == itemId);
        if (item is null) return snap;

        _learning.RecordSelectorLabel(runId, item.FloorName, elementId, field, [.. options], userChoice, probability: 0.25);
        int remaining = Math.Max(0, item.SelectorCount - 1);
        var now = DateTimeOffset.UtcNow.ToString("O");
        var nextState = remaining == 0 ? "building" : "needs_you";
        _db.ExecuteNonQuery(
            "UPDATE autorun_items SET selector_count=@rem, item_state=@ist, checkpoint_stage=@ist, updated_at=@now WHERE run_id=@rid AND item_id=@iid;",
            ("rem", remaining), ("ist", nextState), ("now", now), ("rid", runId), ("iid", itemId));

        RecalculateJobProgress(runId, item.FloorName, nextState, null, now);
        return GetRun(runId);
    }

    public string RecordStep(
        string runId,
        int floorOrder,
        string stageKey,
        string title,
        string status,
        string summary,
        string? thumbPath = null,
        string detailJson = "{}")
    {
        var stepId = $"stp_{Guid.NewGuid():N}"[..16];
        _db.ExecuteNonQuery(
            """
            INSERT INTO autorun_steps (step_id, run_id, floor_order, stage_key, title, status, summary, thumb_path, detail_json)
            VALUES (@sid, @rid, @fo, @sk, @ttl, @st, @sum, @tp, @dj);
            """,
            ("sid", stepId), ("rid", runId), ("fo", floorOrder), ("sk", stageKey),
            ("ttl", title), ("st", status), ("sum", summary), ("tp", thumbPath), ("dj", detailJson));
        return stepId;
    }

    public AutoRunSnapshot? CancelRun(string runId)
    {
        var snap = GetRun(runId);
        if (snap is null) return null;
        if (snap.Job.State is "completed" or "failed" or "canceled") return snap;
        var now = DateTimeOffset.UtcNow.ToString("O");
        _db.ExecuteNonQuery(
            "UPDATE autorun_jobs SET state='canceled', current_label='Canceled by user', finished_at=@now, heartbeat_at=@now WHERE run_id=@rid;",
            ("now", now), ("rid", runId));
        return GetRun(runId);
    }

    public (bool Ok, int StatusCode, string? Error, AutoRunSnapshot? Snapshot) ResumeRun(
        string runId,
        bool retryFailedOnly = false,
        Func<string, string>? computeSha256 = null)
    {
        var snap = GetRun(runId);
        if (snap is null) return (false, 404, "Auto-run not found.", null);
        if (HasActiveRun(runId))
            return (false, 409, "Another Auto-Run is already active.", snap);

        // Verify SHA-256 of completed items so changed drawings are NEVER silently skipped!
        if (computeSha256 is not null)
        {
            foreach (var it in snap.Items.Where(i => i.ItemState == "done"))
            {
                if (!File.Exists(it.SourcePath))
                    return (false, 409, $"Cannot resume: source file missing for completed item '{it.FileName}'.", snap);
                var actual = computeSha256(it.SourcePath);
                if (!string.Equals(actual, it.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                    return (false, 409, $"Cannot resume: file hash changed for '{it.FileName}'. Re-run intake instead.", snap);
            }
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        foreach (var it in snap.Items.Where(i => DrawingIntakeClassifier.IsBuildableRole(i.Role) && i.ItemState != "skipped"))
        {
            if (it.ItemState == "done") continue;
            if (retryFailedOnly && it.ItemState != "failed") continue;
            _db.ExecuteNonQuery(
                "UPDATE autorun_items SET item_state='queued', checkpoint_stage='queued', last_error=NULL, retry_count=retry_count+1, updated_at=@now WHERE run_id=@rid AND item_id=@iid;",
                ("now", now), ("rid", runId), ("iid", it.ItemId));
        }

        _db.ExecuteNonQuery(
            "UPDATE autorun_jobs SET state='running', error_message=NULL, finished_at=NULL, heartbeat_at=@now, current_label='Resuming from last checkpoint' WHERE run_id=@rid;",
            ("now", now), ("rid", runId));
        return (true, 200, null, GetRun(runId));
    }

    public int FailStaleRuns(TimeSpan maxAge)
    {
        var cutoff = DateTimeOffset.UtcNow.Subtract(maxAge);
        var active = _db.Query(
            "SELECT run_id, heartbeat_at FROM autorun_jobs WHERE state = 'running';");
        int failed = 0;
        var now = DateTimeOffset.UtcNow.ToString("O");
        foreach (var row in active)
        {
            var rid = Str(row, "run_id") ?? "";
            var hbRaw = Str(row, "heartbeat_at");
            if (string.IsNullOrWhiteSpace(hbRaw) || (DateTimeOffset.TryParse(hbRaw, out var hb) && hb < cutoff))
            {
                _db.ExecuteNonQuery(
                    "UPDATE autorun_jobs SET state='failed', error_message='Stale watchdog timeout', current_label='Failed — stale heartbeat', finished_at=@now WHERE run_id=@rid;",
                    ("now", now), ("rid", rid));
                failed++;
            }
        }
        return failed;
    }

    private void RecalculateJobProgress(string runId, string floorName, string lastStage, string? errorMessage, string nowIso)
    {
        var snap = GetRun(runId);
        if (snap is null) return;
        var planItems = snap.Items.Where(i => DrawingIntakeClassifier.IsBuildableRole(i.Role) && i.ItemState != "skipped").ToList();
        int total = Math.Max(1, planItems.Count * WeightPerFloor);
        int doneWeight = planItems.Sum(i => StageWeights.TryGetValue(i.CheckpointStage, out var w) ? w : 0);
        double pct = Math.Round(Math.Clamp(doneWeight * 100.0 / total, 0.0, 100.0), 1);

        string nextJobState = snap.Job.State;
        string label = $"{floorName}: {lastStage}";
        string? finishedAt = null;

        if (planItems.Any(i => i.ItemState == "failed"))
        {
            nextJobState = "failed";
            label = $"{floorName}: failed ({errorMessage ?? "error"})";
            finishedAt = nowIso;
        }
        else if (planItems.Any(i => i.ItemState == "needs_you"))
        {
            nextJobState = "paused_selector";
            label = $"{floorName}: needs selector review (amber)";
        }
        else if (planItems.Count > 0 && planItems.All(i => i.ItemState == "done"))
        {
            nextJobState = "completed";
            pct = 100.0;
            label = $"Completed {planItems.Count} floor(s)";
            finishedAt = nowIso;
        }
        else if (snap.Job.State == "paused_selector")
        {
            nextJobState = "running";
        }

        _db.ExecuteNonQuery(
            """
            UPDATE autorun_jobs
            SET state=@st, total_weight=@tw, completed_weight=@cw, progress_pct=@pct,
                current_label=@lbl, current_floor=@flr, error_message=@err, heartbeat_at=@now, finished_at=@fin
            WHERE run_id=@rid;
            """,
            ("st", nextJobState), ("tw", total), ("cw", doneWeight), ("pct", pct),
            ("lbl", label), ("flr", floorName), ("err", errorMessage), ("now", nowIso),
            ("fin", finishedAt), ("rid", runId));
    }
}
