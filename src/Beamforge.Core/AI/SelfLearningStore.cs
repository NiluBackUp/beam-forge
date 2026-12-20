using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;

namespace Beamforge.Core.AI;

public sealed record ProviderScoreboardRow(
    string Provider,
    int RunsSeen,
    int TotalVotes,
    int MatchesFinal,
    double AccuracyVsFinal,
    double AvgLatencyMs,
    int Rate429Count,
    int VoidCount,
    int QuotaUsedToday,
    double RoutingWeight);

public sealed record ReplayFixtureMetrics(
    string FixtureName,
    int WallCount,
    int ColumnCount,
    int OpeningCount,
    int ErrorCount,
    int WarningCount,
    int FootingsCount,
    bool IsUpperFloor,
    bool Passed);

public sealed record ReplayEvalReport(
    string EvaluatedUtc,
    double CompositeScore,
    List<ReplayFixtureMetrics> Fixtures,
    bool Passed,
    List<string> Notes);

public sealed record RegressionGateDecision(
    bool Allowed,
    double BaselineScore,
    double CandidateScore,
    double Delta,
    string Reason);

public sealed record StudyFolderIngestResult(
    string StudyId,
    string FolderLabel,
    string ManifestPath,
    int TotalFiles,
    Dictionary<string, int> CountsByExtension,
    List<string> SampleFamilies,
    List<string> SamplePlans);

/// <summary>
/// Self-Learning Loop Slice 1: SQLite-backed immutable experience store, provider scoreboard,
/// structured lesson retrieval by error signature, selector label capture, offline replay
/// evaluator, versioned rule registry with regression gate + rollback, and read-only study
/// folder ingestion. No weight training and no automatic self-edits to production code.
/// </summary>
public sealed class SelfLearningStore
{
    private readonly SqliteDb _db;
    private readonly string _dataDir;

    public SelfLearningStore(SqliteDb db, string dataDir)
    {
        _db = db;
        _dataDir = dataDir;
        SeedCoreLessonsIfEmpty();
    }

    public string RecordRun(
        string? floorId,
        string floorName,
        string planHash,
        object? calibration,
        object? cvCounts,
        double agreementRate,
        int selectorCount,
        string status = "recorded")
    {
        var runId = $"run_{Guid.NewGuid():N}"[..16];
        _db.ExecuteNonQuery(
            """
            INSERT INTO sl_runs (run_id, floor_id, floor_name, plan_hash, calibration_json, cv_count_json, agreement_rate, selector_count, status)
            VALUES (@run_id, @floor_id, @floor_name, @plan_hash, @cal, @cv, @agr, @sel, @st);
            """,
            ("run_id", runId),
            ("floor_id", floorId),
            ("floor_name", floorName),
            ("plan_hash", planHash),
            ("cal", JsonSerializer.Serialize(calibration ?? new { }, JsonDefaults.Options)),
            ("cv", JsonSerializer.Serialize(cvCounts ?? new { }, JsonDefaults.Options)),
            ("agr", agreementRate),
            ("sel", selectorCount),
            ("st", status));
        return runId;
    }

    public void RecordVote(
        string runId,
        string elementId,
        string category,
        string provider,
        string model,
        string voteType,
        string predictedCode,
        string? finalCode,
        double confidence,
        long latencyMs,
        bool is429 = false,
        bool isVoid = false)
    {
        int? matched = string.IsNullOrWhiteSpace(finalCode)
            ? null
            : (string.Equals(predictedCode.Trim(), finalCode.Trim(), StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        _db.ExecuteNonQuery(
            """
            INSERT INTO sl_votes (vote_id, run_id, element_id, category, provider, model, vote_type, predicted_code, final_code, matched_final, confidence, latency_ms, is_429, is_void)
            VALUES (@id, @run, @el, @cat, @prov, @mod, @vt, @pred, @fin, @mat, @conf, @lat, @r429, @void);
            """,
            ("id", $"vt_{Guid.NewGuid():N}"[..16]),
            ("run", runId),
            ("el", elementId),
            ("cat", category),
            ("prov", provider.ToLowerInvariant()),
            ("mod", model),
            ("vt", voteType),
            ("pred", predictedCode),
            ("fin", finalCode),
            ("mat", matched),
            ("conf", confidence),
            ("lat", latencyMs),
            ("r429", is429 ? 1 : 0),
            ("void", isVoid ? 1 : 0));
    }

    public (string LabelId, double PriorityScore) RecordSelectorLabel(
        string? runId,
        string floorName,
        string elementId,
        string field,
        IReadOnlyList<string> options,
        string userChoice,
        double? probability = null,
        string source = "user_selector")
    {
        var labelId = $"lbl_{Guid.NewGuid():N}"[..16];
        var existingRows = _db.Query(
            "SELECT COUNT(*) AS cnt FROM sl_selector_labels WHERE element_id = @el AND field = @fld;",
            ("el", elementId), ("fld", field));
        int freq = existingRows.Count > 0 ? Convert.ToInt32(existingRows[0]["cnt"]) + 1 : 1;
        double uncertainty = probability.HasValue ? Math.Clamp(1.0 - probability.Value, 0.05, 1.0) : 0.75;
        double priority = Math.Round(uncertainty * freq, 4);

        _db.ExecuteNonQuery(
            """
            INSERT INTO sl_selector_labels (label_id, run_id, floor_name, element_id, field, options_json, user_choice, source, uncertainty, frequency, priority_score)
            VALUES (@id, @run, @flr, @el, @fld, @opts, @choice, @src, @unc, @freq, @prio);
            """,
            ("id", labelId),
            ("run", runId),
            ("flr", floorName),
            ("el", elementId),
            ("fld", field),
            ("opts", JsonSerializer.Serialize(options, JsonDefaults.Options)),
            ("choice", userChoice),
            ("src", source),
            ("unc", uncertainty),
            ("freq", freq),
            ("prio", priority));
        return (labelId, priority);
    }

    public List<Dictionary<string, object?>> ListSelectorLabels(int limit = 50) =>
        _db.Query(
            "SELECT * FROM sl_selector_labels ORDER BY priority_score DESC, labeled_utc DESC LIMIT @lim;",
            ("lim", Math.Clamp(limit, 1, 500)));

    public void RecordReadback(
        string? runId,
        string? floorId,
        string floorName,
        bool ok,
        int queried,
        int expected,
        int mismatches,
        int disconnected,
        int? secondRunNew,
        string verdict)
    {
        _db.ExecuteNonQuery(
            """
            INSERT INTO sl_readback (readback_id, run_id, floor_id, floor_name, ok, queried_count, expected_count, mismatch_count, disconnected_count, second_run_new_count, verdict)
            VALUES (@id, @run, @fid, @fname, @ok, @q, @e, @m, @d, @s2, @v);
            """,
            ("id", $"rb_{Guid.NewGuid():N}"[..16]),
            ("run", runId),
            ("fid", floorId),
            ("fname", floorName),
            ("ok", ok ? 1 : 0),
            ("q", queried),
            ("e", expected),
            ("m", mismatches),
            ("d", disconnected),
            ("s2", secondRunNew),
            ("v", verdict));
    }

    public List<ProviderScoreboardRow> BuildProviderScoreboard(string? logsDir = null, ProviderUsageTracker? usage = null)
    {
        var stats = new Dictionary<string, (HashSet<string> Runs, int Votes, int Matches, int Labeled, long LatSum, int LatCnt, int R429, int Voids)>(StringComparer.OrdinalIgnoreCase);

        void Touch(string p)
        {
            if (!stats.ContainsKey(p))
                stats[p] = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0, 0, 0, 0, 0, 0, 0);
        }

        // 1. Pull recorded SQLite votes
        var dbRows = _db.Query("SELECT run_id, provider, matched_final, latency_ms, is_429, is_void FROM sl_votes;");
        foreach (var row in dbRows)
        {
            var prov = Convert.ToString(row["provider"]) ?? "";
            if (string.IsNullOrWhiteSpace(prov)) continue;
            Touch(prov);
            var s = stats[prov];
            s.Runs.Add(Convert.ToString(row["run_id"]) ?? "");
            s.Votes++;
            if (row["matched_final"] is not null && row["matched_final"] != DBNull.Value)
            {
                s.Labeled++;
                if (Convert.ToInt32(row["matched_final"]) == 1) s.Matches++;
            }
            var lat = Convert.ToInt64(row["latency_ms"] ?? 0);
            if (lat > 0) { s.LatSum += lat; s.LatCnt++; }
            if (Convert.ToInt32(row["is_429"] ?? 0) == 1) s.R429++;
            if (Convert.ToInt32(row["is_void"] ?? 0) == 1) s.Voids++;
            stats[prov] = s;
        }

        // 2. Also ingest real vote-report-*.json logs from disk (read-only) so scoreboard reflects history immediately
        var dir = logsDir ?? Path.Combine(_dataDir, "logs");
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.GetFiles(dir, "vote-report-*.json"))
            {
                try
                {
                    var report = JsonSerializer.Deserialize<OrchestratorVoteReport>(File.ReadAllText(file), JsonDefaults.Options);
                    if (report is null) continue;
                    var runTag = Path.GetFileNameWithoutExtension(file);
                    foreach (var ev in report.SlotEvents ?? [])
                    {
                        var prov = ev.ActualProvider;
                        if (string.IsNullOrWhiteSpace(prov)) continue;
                        Touch(prov);
                        var s = stats[prov];
                        s.Runs.Add(runTag);
                        if (ev.LatencyMs > 0) { s.LatSum += ev.LatencyMs; s.LatCnt++; }
                        if (ev.Status.Contains("429", StringComparison.OrdinalIgnoreCase) || ev.Reason.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase)) s.R429++;
                        if (ev.Status.Contains("void", StringComparison.OrdinalIgnoreCase)) s.Voids++;
                        stats[prov] = s;
                    }
                    foreach (var pr in report.Provenance ?? [])
                    {
                        var winCode = (pr.WinningCode ?? "").Trim();
                        foreach (var kv in pr.VotesByProvider ?? [])
                        {
                            var prov = kv.Key;
                            Touch(prov);
                            var s = stats[prov];
                            s.Runs.Add(runTag);
                            s.Votes++;
                            if (!string.IsNullOrWhiteSpace(winCode))
                            {
                                s.Labeled++;
                                if (string.Equals((kv.Value ?? "").Trim(), winCode, StringComparison.OrdinalIgnoreCase))
                                    s.Matches++;
                            }
                            stats[prov] = s;
                        }
                    }
                }
                catch { /* skip corrupt log file cleanly */ }
            }
        }

        var quotaMap = (usage?.SnapshotToday() ?? []).ToDictionary(u => u.Provider, u => u.Requests, StringComparer.OrdinalIgnoreCase);

        var outRows = new List<ProviderScoreboardRow>();
        foreach (var kv in stats.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            var s = kv.Value;
            double acc = s.Labeled > 0 ? Math.Round(s.Matches / (double)s.Labeled, 4) : 0.0;
            double avgLat = s.LatCnt > 0 ? Math.Round(s.LatSum / (double)s.LatCnt, 1) : 0.0;
            // Bounded weekly routing weight [0.10 .. 1.00]: rewards accuracy, penalizes 429/voids gently
            double penalty = Math.Min(0.45, s.R429 * 0.05 + s.Voids * 0.05);
            double weight = Math.Round(Math.Clamp((acc > 0 ? acc : 0.5) - penalty, 0.10, 1.00), 3);
            outRows.Add(new ProviderScoreboardRow(
                kv.Key, s.Runs.Count, s.Votes, s.Matches, acc, avgLat, s.R429, s.Voids,
                quotaMap.GetValueOrDefault(kv.Key, 0), weight));
        }
        return outRows;
    }

    public void AddLesson(string errorSignature, string elementType, string drawingStyle, string provider, string mistake, string rootCause, string ruleText, string? verifiedRunId = null)
    {
        var id = $"lsn_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(errorSignature + "|" + ruleText)))[..12].ToLowerInvariant()}";
        _db.ExecuteNonQuery(
            """
            INSERT OR REPLACE INTO sl_lessons (lesson_id, error_signature, element_type, drawing_style, provider, mistake, root_cause, rule_text, verified_run_id)
            VALUES (@id, @sig, @et, @ds, @pr, @mis, @rc, @rule, @vrun);
            """,
            ("id", id), ("sig", errorSignature), ("et", elementType), ("ds", drawingStyle),
            ("pr", provider), ("mis", mistake), ("rc", rootCause), ("rule", ruleText), ("vrun", verifiedRunId));
    }

    public List<Dictionary<string, object?>> RetrieveLessons(string? signature = null, string? elementType = null, string? provider = null, int limit = 20)
    {
        var all = _db.Query("SELECT * FROM sl_lessons ORDER BY created_utc DESC;");
        return all.Where(row =>
        {
            var sig = (Convert.ToString(row["error_signature"]) ?? "") + " " + (Convert.ToString(row["mistake"]) ?? "") + " " + (Convert.ToString(row["root_cause"]) ?? "");
            var et = Convert.ToString(row["element_type"]) ?? "general";
            var pr = Convert.ToString(row["provider"]) ?? "any";
            if (!string.IsNullOrWhiteSpace(signature) && !sig.Contains(signature, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(elementType) && !et.Equals("general", StringComparison.OrdinalIgnoreCase) && !et.Equals(elementType, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrWhiteSpace(provider) && !pr.Equals("any", StringComparison.OrdinalIgnoreCase) && !pr.Equals(provider, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }).Take(Math.Clamp(limit, 1, 100)).ToList();
    }

    private void SeedCoreLessonsIfEmpty()
    {
        var cnt = _db.Query("SELECT COUNT(*) AS cnt FROM sl_lessons;");
        if (cnt.Count > 0 && Convert.ToInt32(cnt[0]["cnt"]) > 0) return;

        AddLesson("beam_double_drop_5in_gap", "beam", "any", "any",
            "5-inch horizontal daylight gap under Level 2 slab and 5-inch top column stubs",
            "Set both STRUCTURAL_BEAM_END0/END1_ELEVATION and Z_OFFSET_VALUE to -slab_thk_ft (-10in total)",
            "Set END0=END1=0.0 and apply -slab_thk_ft via Z_OFFSET_VALUE only.");
        AddLesson("live_l2_cols_14_to_1_dedup", "column", "any", "any",
            "Live Level 2 extraction collapsed 14+ columns to 1 and flagged 48 fake ambiguities",
            "panel_ui passed raw ElementRecord JSON strings (geometryJson/parametersJson) instead of parsed dicts",
            "Normalize ElementRecord strings to dicts at both panel_ui and builder.py entry points; never collapse missing centerFt onto (0,0).");
        AddLesson("stair_readback_missing_bf_id", "stair", "any", "any",
            "GF-STR-01 built visually but failed read-back compare (100/101)",
            "tag_element() ran after StairsEditScope.Commit() outside any Revit Transaction",
            "Wrap stair BF_ID tagging in an explicit Transaction after scope.Commit().");
        AddLesson("openrouter_zdr_404", "provider", "any", "openrouter",
            "OpenRouter :free vision routes returned HTTP 404 ZDR violation",
            "Account privacy enforced strict Zero Data Retention blocking :free endpoints",
            "Detect ZDR 404 immediately, session-disable OpenRouter, zero retry loop, show exact Settings -> Privacy path.");
        AddLesson("zai_429_timeout_void", "provider", "any", "zai",
            "Z.ai GLM-4.6V-Flash took 93-100s or returned HTTP 429 code 1305",
            "Free-tier overload and hidden thinking tokens",
            "Disable thinking, run Z.ai tie-break only with 45s hard deadline, void late/429 votes and substitute OpenRouter -> Cloudflare.");
        AddLesson("installer_missing_scripts_500", "installer", "any", "any",
            "Installed Upload & Analyze and Auto-Align returned HTTP 500",
            "build-release.ps1 and InstallerEngine.cs omitted scripts/plan_pixels_ocr.ps1",
            "Always copy scripts/ in both build-release.ps1 and InstallerEngine.cs and verify SHA-256 parity.");
    }

    public string RegisterCandidate(string scope, string description, string paramsJson, double baselineScore, double candidateScore)
    {
        var versionId = $"reg_{scope}_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..4]}";
        _db.ExecuteNonQuery(
            """
            INSERT INTO sl_rule_registry (version_id, scope, description, params_json, status, baseline_score, candidate_score, regression_blocked, gate_reason)
            VALUES (@id, @sc, @desc, @prm, 'candidate', @base, @cand, 0, 'Pending offline eval gate & user approval');
            """,
            ("id", versionId), ("sc", scope), ("desc", description), ("prm", paramsJson),
            ("base", baselineScore), ("cand", candidateScore));
        return versionId;
    }

    public static RegressionGateDecision CheckRegressionGate(double baselineScore, double candidateScore, double maxAllowedDrop = 0.001)
    {
        double delta = Math.Round(candidateScore - baselineScore, 4);
        if (delta < -maxAllowedDrop)
            return new RegressionGateDecision(false, baselineScore, candidateScore, delta,
                $"BLOCKED: candidate score {candidateScore:0.000} regressed below baseline {baselineScore:0.000} (delta={delta:0.000}).");
        return new RegressionGateDecision(true, baselineScore, candidateScore, delta,
            $"PASS: candidate score {candidateScore:0.000} >= baseline {baselineScore:0.000} (delta={delta:+0.000;-0.000;0.000}). Ready for user promotion.");
    }

    public RegressionGateDecision PromoteVersion(string versionId, string approvedBy, bool userApproved)
    {
        var rows = _db.Query("SELECT * FROM sl_rule_registry WHERE version_id = @id;", ("id", versionId));
        if (rows.Count == 0)
            return new RegressionGateDecision(false, 0, 0, 0, $"Rule version '{versionId}' not found.");
        var r = rows[0];
        double baseScore = Convert.ToDouble(r["baseline_score"]);
        double candScore = Convert.ToDouble(r["candidate_score"]);
        var gate = CheckRegressionGate(baseScore, candScore);

        if (!gate.Allowed)
        {
            _db.ExecuteNonQuery(
                "UPDATE sl_rule_registry SET status = 'rejected', regression_blocked = 1, gate_reason = @reason WHERE version_id = @id;",
                ("id", versionId), ("reason", gate.Reason));
            return gate;
        }
        if (!userApproved)
        {
            var msg = "BLOCKED: explicit user approval required to promote rule version.";
            _db.ExecuteNonQuery("UPDATE sl_rule_registry SET gate_reason = @reason WHERE version_id = @id;", ("id", versionId), ("reason", msg));
            return new RegressionGateDecision(false, baseScore, candScore, gate.Delta, msg);
        }
        _db.ExecuteNonQuery(
            "UPDATE sl_rule_registry SET status = 'promoted', regression_blocked = 0, gate_reason = @reason, approved_by = @by, promoted_utc = datetime('now') WHERE version_id = @id;",
            ("id", versionId), ("reason", gate.Reason), ("by", approvedBy));
        return gate;
    }

    public bool RollbackVersion(string versionId, string reason = "Rolled back by user")
    {
        var changed = _db.ExecuteNonQuery(
            "UPDATE sl_rule_registry SET status = 'rolled_back', gate_reason = @reason WHERE version_id = @id;",
            ("id", versionId), ("reason", reason));
        return changed > 0;
    }

    public List<Dictionary<string, object?>> ListRegistry() =>
        _db.Query("SELECT * FROM sl_rule_registry ORDER BY created_utc DESC;");

    public ReplayEvalReport RunFixtureReplayEval(string repoRoot)
    {
        var fixtures = new[]
        {
            (File: "ground-floor-plan.expected.json", IsUpper: false, MinW: 20, MinC: 15, MinO: 12),
            (File: "level-2-plan.expected.json", IsUpper: true, MinW: 20, MinC: 12, MinO: 12)
        };
        var metrics = new List<ReplayFixtureMetrics>();
        var notes = new List<string>();
        foreach (var fx in fixtures)
        {
            var path = Path.Combine(repoRoot, "tests", "fixtures", fx.File);
            if (!File.Exists(path))
            {
                notes.Add($"Missing fixture: {fx.File}");
                metrics.Add(new(fx.File, 0, 0, 0, 1, 0, 0, fx.IsUpper, false));
                continue;
            }
            var ext = JsonSerializer.Deserialize<FloorExtraction>(File.ReadAllText(path), JsonDefaults.Options)!;
            var issues = GeometryValidator.Validate(ext, floorHeightFt: 10.0, slabThicknessIn: 5.0);
            int errs = issues.Count(i => i.Severity == "error");
            int warns = issues.Count(i => i.Severity == "warning");
            bool ftgOk = !fx.IsUpper || ext.Footings.Count == 0;
            bool ok = errs == 0 && ftgOk && ext.Walls.Count >= fx.MinW && ext.Columns.Count >= fx.MinC && ext.Openings.Count >= fx.MinO;
            if (!ftgOk) notes.Add($"{fx.File}: upper floor must have 0 footings (got {ext.Footings.Count}).");
            metrics.Add(new(fx.File, ext.Walls.Count, ext.Columns.Count, ext.Openings.Count, errs, warns, ext.Footings.Count, fx.IsUpper, ok));
        }

        double passRatio = metrics.Count > 0 ? metrics.Count(m => m.Passed) / (double)metrics.Count : 0.0;
        double errPenalty = Math.Min(0.5, metrics.Sum(m => m.ErrorCount) * 0.1);
        double composite = Math.Round(Math.Clamp(passRatio - errPenalty, 0.0, 1.0), 4);
        return new ReplayEvalReport(DateTimeOffset.UtcNow.ToString("O"), composite, metrics, metrics.All(m => m.Passed), notes);
    }

    /// <summary>
    /// Read-only study folder scanner (PDFs, raster plans, DXF/DWG, exported .rfa/.rvt).
    /// Stores hashes &amp; counts only under DataDir/study-folders/ — never commits personal paths
    /// and never trains commercial weights on client documents without explicit consent.
    /// </summary>
    public StudyFolderIngestResult IngestStudyFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            throw new DirectoryNotFoundException("Study folder not found.");

        string[] allowed = [".pdf", ".jpg", ".jpeg", ".png", ".webp", ".dxf", ".dwg", ".rfa", ".rvt"];
        var files = Directory.GetFiles(folderPath, "*.*", SearchOption.AllDirectories)
            .Where(f => allowed.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var manifestItems = new List<object>();
        var sampleFams = new List<string>();
        var samplePlans = new List<string>();
        var rootFull = Path.GetFullPath(folderPath);

        foreach (var file in files)
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            counts[ext] = counts.GetValueOrDefault(ext, 0) + 1;
            var rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
            var info = new FileInfo(file);
            string sha = "";
            if (info.Length <= 50 * 1024 * 1024)
            {
                using var fs = File.OpenRead(file);
                sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            }
            if (ext == ".rfa" && sampleFams.Count < 15) sampleFams.Add(Path.GetFileName(file));
            if (ext is ".pdf" or ".jpg" or ".jpeg" or ".png" or ".dxf" or ".dwg" && samplePlans.Count < 15) samplePlans.Add(rel);
            manifestItems.Add(new { relativePath = rel, extension = ext, bytes = info.Length, sha256 = sha });
        }

        var studyId = $"stdy_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..4]}";
        var label = Path.GetFileName(rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(label)) label = "study-folder";
        var outDir = Path.Combine(_dataDir, "study-folders");
        Directory.CreateDirectory(outDir);
        var manifestPath = Path.Combine(outDir, $"{studyId}.json");
        var manifestObj = new
        {
            studyId,
            folderLabel = label,
            sourceEnvVar = "USER_SELECTED_STUDY_FOLDER",
            policy = "Read-only training study manifest; never copy elements or train commercial weights without explicit consent.",
            totalFiles = files.Count,
            countsByExtension = counts,
            files = manifestItems
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifestObj, JsonDefaults.Options));

        _db.ExecuteNonQuery(
            """
            INSERT INTO sl_study_folders (study_id, folder_label, manifest_path, total_files, counts_json)
            VALUES (@id, @lbl, @mp, @cnt, @cj);
            """,
            ("id", studyId), ("lbl", label), ("mp", manifestPath), ("cnt", files.Count),
            ("cj", JsonSerializer.Serialize(counts, JsonDefaults.Options)));

        return new StudyFolderIngestResult(studyId, label, manifestPath, files.Count, counts, sampleFams, samplePlans);
    }

    public List<Dictionary<string, object?>> ListStudyFolders() =>
        _db.Query("SELECT * FROM sl_study_folders ORDER BY ingested_utc DESC;");
}
