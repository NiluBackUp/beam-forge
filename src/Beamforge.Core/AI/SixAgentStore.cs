using System.Text.Json;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;

namespace Beamforge.Core.AI;

/// <summary>
/// SQLite persistence for 6-agent parallel planning snapshots and project-level
/// Documentation 01 Setup config (Phase 2 locked false until explicitly opened).
/// </summary>
public sealed class SixAgentStore(SqliteDb db)
{
    public void SaveRun(SixAgentRunSnapshot snap)
    {
        var json = JsonSerializer.Serialize(snap, JsonDefaults.Options);
        db.ExecuteNonQuery("""
            INSERT INTO six_agent_runs (
                run_id, project_id, floor_id, overall_state, intake_confirmed,
                can_build_serially, validator_error_count, total_planned_count,
                total_verified_placed_count, snapshot_json, created_utc, updated_utc
            ) VALUES (
                @rid, @pid, @fid, @st, @ic, @cb, @ve, @tp, @tv, @json, @cu, @uu
            )
            ON CONFLICT(run_id) DO UPDATE SET
                overall_state = excluded.overall_state,
                intake_confirmed = excluded.intake_confirmed,
                can_build_serially = excluded.can_build_serially,
                validator_error_count = excluded.validator_error_count,
                total_planned_count = excluded.total_planned_count,
                total_verified_placed_count = excluded.total_verified_placed_count,
                snapshot_json = excluded.snapshot_json,
                updated_utc = excluded.updated_utc;
            """,
            ("rid", snap.RunId),
            ("pid", snap.ProjectId),
            ("fid", snap.FloorId),
            ("st", snap.OverallState),
            ("ic", snap.IntakeConfirmed ? 1 : 0),
            ("cb", snap.CanBuildSerially ? 1 : 0),
            ("ve", snap.ValidatorErrorCount),
            ("tp", snap.TotalPlannedCount),
            ("tv", snap.TotalVerifiedPlacedCount),
            ("json", json),
            ("cu", snap.CreatedUtc),
            ("uu", snap.UpdatedUtc));
    }

    public SixAgentRunSnapshot? GetLatestForFloor(string floorId)
    {
        var rows = db.Query(
            "SELECT snapshot_json FROM six_agent_runs WHERE floor_id = @fid ORDER BY updated_utc DESC LIMIT 1;",
            ("fid", floorId));
        if (rows.Count == 0) return null;
        var json = Convert.ToString(rows[0]["snapshot_json"]) ?? "";
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<SixAgentRunSnapshot>(json, JsonDefaults.Options);
    }

    public DocumentationSetupConfig GetDocumentationSetup(string projectId)
    {
        var rows = db.Query("SELECT config_json, phase2_enabled FROM documentation_setup WHERE project_id = @pid LIMIT 1;", ("pid", projectId));
        if (rows.Count == 0) return new DocumentationSetupConfig();
        var json = Convert.ToString(rows[0]["config_json"]) ?? "";
        if (string.IsNullOrWhiteSpace(json)) return new DocumentationSetupConfig();
        var cfg = JsonSerializer.Deserialize<DocumentationSetupConfig>(json, JsonDefaults.Options) ?? new DocumentationSetupConfig();
        var dbFlag = rows[0].TryGetValue("phase2_enabled", out var p2o) && Convert.ToInt32(p2o ?? 0) != 0;
        cfg.Phase2Enabled = cfg.Phase2Enabled || dbFlag;
        return cfg;
    }

    public DocumentationSetupConfig SaveDocumentationSetup(string projectId, DocumentationSetupConfig setup)
    {
        setup.UpdatedUtc = DateTimeOffset.UtcNow.ToString("O");
        var json = JsonSerializer.Serialize(setup, JsonDefaults.Options);
        db.ExecuteNonQuery("""
            INSERT INTO documentation_setup (project_id, config_json, user_confirmed, phase2_enabled, updated_utc)
            VALUES (@pid, @json, @uc, @p2, @uu)
            ON CONFLICT(project_id) DO UPDATE SET
                config_json = excluded.config_json,
                user_confirmed = excluded.user_confirmed,
                phase2_enabled = excluded.phase2_enabled,
                updated_utc = excluded.updated_utc;
            """,
            ("pid", projectId),
            ("json", json),
            ("uc", setup.UserConfirmed ? 1 : 0),
            ("p2", setup.Phase2Enabled ? 1 : 0),
            ("uu", setup.UpdatedUtc));
        return setup;
    }
}
