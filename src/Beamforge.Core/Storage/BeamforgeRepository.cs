using System.Text.Json;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;

namespace Beamforge.Core.Storage;

/// <summary>
/// Data access layer over SQLite tables defined in migrations/0001_init.sql.
/// </summary>
public sealed class BeamforgeRepository(SqliteDb db)
{
    public ProjectRecord CreateProject(string name, int revitVersion = 2024, string? templateName = "US Imperial", string? parametersJson = null)
    {
        var id = $"proj_{Guid.NewGuid():N}"[..16];
        db.ExecuteNonQuery(
            """
            INSERT INTO projects (id, name, revit_version, template_name, units, parameters_json)
            VALUES (@id, @name, @revitVersion, @templateName, 'feet-inches', @parametersJson);
            """,
            ("id", id),
            ("name", name),
            ("revitVersion", revitVersion),
            ("templateName", templateName),
            ("parametersJson", parametersJson ?? "{}"));
        return GetProject(id)!;
    }

    public ProjectRecord? GetProject(string projectId)
    {
        var rows = db.Query("SELECT * FROM projects WHERE id = @id;", ("id", projectId));
        return rows.Count == 0 ? null : MapProject(rows[0]);
    }

    public List<ProjectRecord> ListProjects() =>
        db.Query("SELECT * FROM projects ORDER BY updated_at DESC, created_at DESC;")
            .Select(MapProject).ToList();

    public void UpdateProjectParameters(string projectId, string parametersJson)
    {
        db.ExecuteNonQuery(
            "UPDATE projects SET parameters_json = @json, updated_at = datetime('now') WHERE id = @id;",
            ("json", parametersJson),
            ("id", projectId));
    }

    // --- Migration 0007: Per-project domain classification profile ---

    public void SaveProjectDomain(string projectId, ProjectDomainResult result)
    {
        db.ExecuteNonQuery(
            """
            INSERT INTO project_domains
                (project_id, domain, display_name, http_status, is_supported_building_domain, is_marine_domain,
                 signal_count, matched_signals_json, message, qa_report, revision_cloud_note, settings_json, classified_at, updated_at)
            VALUES
                (@pid, @domain, @display, @status, @supported, @marine,
                 @signals, @matched, @msg, @qa, @cloud, @settings, datetime('now'), datetime('now'))
            ON CONFLICT(project_id) DO UPDATE SET
                domain = excluded.domain,
                display_name = excluded.display_name,
                http_status = excluded.http_status,
                is_supported_building_domain = excluded.is_supported_building_domain,
                is_marine_domain = excluded.is_marine_domain,
                signal_count = excluded.signal_count,
                matched_signals_json = excluded.matched_signals_json,
                message = excluded.message,
                qa_report = excluded.qa_report,
                revision_cloud_note = excluded.revision_cloud_note,
                settings_json = excluded.settings_json,
                classified_at = excluded.classified_at,
                updated_at = datetime('now');
            """,
            ("pid", projectId),
            ("domain", result.Domain),
            ("display", result.DisplayName),
            ("status", result.HttpStatus),
            ("supported", result.IsSupportedBuildingDomain ? 1 : 0),
            ("marine", result.IsMarineDomain ? 1 : 0),
            ("signals", result.SignalCount),
            ("matched", JsonSerializer.Serialize(result.MatchedSignals ?? [], JsonDefaults.Options)),
            ("msg", result.Message),
            ("qa", result.QaReport),
            ("cloud", result.RevisionCloudNote),
            ("settings", JsonSerializer.Serialize(result.Settings, JsonDefaults.Options)));
    }

    public ProjectDomainRecord? GetProjectDomain(string projectId)
    {
        var rows = db.Query("SELECT * FROM project_domains WHERE project_id = @pid;", ("pid", projectId));
        if (rows.Count == 0) return null;
        var r = rows[0];
        var domain = Convert.ToString(r["domain"]) ?? ProjectDomainClassifier.UnknownUnsupported;
        List<string> signals;
        try
        {
            signals = JsonSerializer.Deserialize<List<string>>(Convert.ToString(r["matched_signals_json"]) ?? "[]", JsonDefaults.Options) ?? [];
        }
        catch { signals = []; }
        DomainSettings settings;
        try
        {
            settings = JsonSerializer.Deserialize<DomainSettings>(Convert.ToString(r["settings_json"]) ?? "{}", JsonDefaults.Options)
                ?? ProjectDomainClassifier.GetSettings(domain);
        }
        catch { settings = ProjectDomainClassifier.GetSettings(domain); }
        return new ProjectDomainRecord
        {
            ProjectId = Convert.ToString(r["project_id"]) ?? "",
            Domain = domain,
            DisplayName = Convert.ToString(r["display_name"]) ?? "",
            HttpStatus = Convert.ToInt32(r["http_status"]),
            IsSupportedBuildingDomain = Convert.ToInt32(r["is_supported_building_domain"]) != 0,
            IsMarineDomain = Convert.ToInt32(r["is_marine_domain"]) != 0,
            SignalCount = Convert.ToInt32(r["signal_count"]),
            MatchedSignals = signals,
            Message = Convert.ToString(r["message"]) ?? "",
            QaReport = Convert.ToString(r["qa_report"]) ?? "",
            RevisionCloudNote = Convert.ToString(r["revision_cloud_note"]) ?? "",
            Settings = settings,
            ClassifiedAt = Convert.ToString(r["classified_at"]) ?? "",
            UpdatedAt = Convert.ToString(r["updated_at"]) ?? ""
        };
    }

    public FloorRecord CreateFloor(string projectId, string name, double levelElevationFt, double floorHeightFt = 10.0, double? ceilingHeightFt = 9.0, int sortOrder = 0)
    {
        var id = $"flr_{Guid.NewGuid():N}"[..16];
        db.ExecuteNonQuery(
            """
            INSERT INTO floors (id, project_id, name, level_elevation_ft, floor_height_ft, ceiling_height_ft, sort_order)
            VALUES (@id, @projectId, @name, @elev, @fh, @ch, @sort);
            """,
            ("id", id),
            ("projectId", projectId),
            ("name", name),
            ("elev", levelElevationFt),
            ("fh", floorHeightFt),
            ("ch", ceilingHeightFt),
            ("sort", sortOrder));
        return GetFloor(id)!;
    }

    public FloorRecord? GetFloor(string floorId)
    {
        var rows = db.Query("SELECT * FROM floors WHERE id = @id;", ("id", floorId));
        return rows.Count == 0 ? null : MapFloor(rows[0]);
    }

    public List<FloorRecord> ListFloors(string projectId) =>
        db.Query("SELECT * FROM floors WHERE project_id = @pid ORDER BY sort_order ASC, level_elevation_ft ASC;", ("pid", projectId))
            .Select(MapFloor).ToList();

    public PlanFileRecord CreatePlanFile(string projectId, string? floorId, string originalName, StoredBlob blob, string mimeType, int pageCount = 1)
    {
        var id = $"pln_{Guid.NewGuid():N}"[..16];
        db.ExecuteNonQuery(
            """
            INSERT INTO plan_files (id, project_id, floor_id, original_name, blob_sha256, blob_path, mime_type, size_bytes, page_count)
            VALUES (@id, @projectId, @floorId, @name, @sha, @path, @mime, @size, @pages);
            """,
            ("id", id),
            ("projectId", projectId),
            ("floorId", floorId),
            ("name", originalName),
            ("sha", blob.Sha256),
            ("path", blob.RelativePath),
            ("mime", mimeType),
            ("size", blob.SizeBytes),
            ("pages", pageCount));
        return GetPlanFile(id)!;
    }

    public PlanFileRecord? GetPlanFile(string planId)
    {
        var rows = db.Query("SELECT * FROM plan_files WHERE id = @id;", ("id", planId));
        return rows.Count == 0 ? null : MapPlanFile(rows[0]);
    }

    public List<PlanFileRecord> ListPlanFilesForFloor(string floorId) =>
        db.Query("SELECT * FROM plan_files WHERE floor_id = @fid ORDER BY created_at DESC;", ("fid", floorId))
            .Select(MapPlanFile).ToList();

    public ExtractionRecord SaveExtraction(string planFileId, int passNumber, string? model, string resultJson, double? confidence, string status = "draft")
    {
        var id = $"ext_{Guid.NewGuid():N}"[..16];
        db.ExecuteNonQuery(
            """
            INSERT INTO extractions (id, plan_file_id, pass_number, model, result_json, confidence, status)
            VALUES (@id, @planId, @pass, @model, @json, @conf, @status);
            """,
            ("id", id),
            ("planId", planFileId),
            ("pass", passNumber),
            ("model", model),
            ("json", resultJson),
            ("conf", confidence),
            ("status", status));
        var rows = db.Query("SELECT * FROM extractions WHERE id = @id;", ("id", id));
        return MapExtraction(rows[0]);
    }

    public List<ExtractionRecord> ListExtractions(string planFileId) =>
        db.Query("SELECT * FROM extractions WHERE plan_file_id = @pid ORDER BY pass_number ASC, created_at DESC;", ("pid", planFileId))
            .Select(MapExtraction).ToList();

    public void UpdateExtractionStatus(string planFileId, string status)
    {
        db.ExecuteNonQuery(
            "UPDATE extractions SET status = @status WHERE plan_file_id = @pid;",
            ("status", status),
            ("pid", planFileId));
    }

    public ElementRecord UpsertElement(ElementRecord element)
    {
        var existing = GetElement(element.Id);
        if (existing is null)
        {
            db.ExecuteNonQuery(
                """
                INSERT INTO elements (id, project_id, floor_id, bf_code, category, family_name, type_name, geometry_json, parameters_json, revit_unique_id, revit_element_id, status)
                VALUES (@id, @pid, @fid, @code, @cat, @fam, @typ, @geom, @parms, @ruid, @reid, @status);
                """,
                ("id", element.Id),
                ("pid", element.ProjectId),
                ("fid", element.FloorId),
                ("code", element.BfCode),
                ("cat", element.Category),
                ("fam", element.FamilyName),
                ("typ", element.TypeName),
                ("geom", element.GeometryJson),
                ("parms", element.ParametersJson),
                ("ruid", element.RevitUniqueId),
                ("reid", element.RevitElementId),
                ("status", element.Status));
        }
        else
        {
            db.ExecuteNonQuery(
                """
                UPDATE elements
                SET bf_code = @code,
                    category = @cat,
                    family_name = @fam,
                    type_name = @typ,
                    geometry_json = @geom,
                    parameters_json = @parms,
                    revit_unique_id = COALESCE(@ruid, revit_unique_id),
                    revit_element_id = COALESCE(@reid, revit_element_id),
                    status = @status,
                    updated_at = datetime('now')
                WHERE id = @id;
                """,
                ("id", element.Id),
                ("code", element.BfCode),
                ("cat", element.Category),
                ("fam", element.FamilyName),
                ("typ", element.TypeName),
                ("geom", element.GeometryJson),
                ("parms", element.ParametersJson),
                ("ruid", element.RevitUniqueId),
                ("reid", element.RevitElementId),
                ("status", element.Status));
        }
        return GetElement(element.Id)!;
    }

    public void ReplaceFloorElementsFromDraft(string projectId, string floorId, IEnumerable<ElementRecord> elements)
    {
        db.RunInTransaction(() =>
        {
            db.ExecuteNonQuery(
                "DELETE FROM elements WHERE floor_id = @fid AND revit_unique_id IS NULL;",
                ("fid", floorId));

            var otherFloorIds = db.Query(
                    "SELECT id FROM elements WHERE floor_id <> @fid;",
                    ("fid", floorId))
                .Select(r => r.TryGetValue("id", out var v) ? v?.ToString() ?? "" : "")
                .Where(id => !string.IsNullOrEmpty(id))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var elemList = elements.ToList();
            var renameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var shortTag = floorId.Length >= 6 ? floorId[^6..].ToUpperInvariant() : floorId.ToUpperInvariant();
            foreach (var el in elemList)
            {
                if (otherFloorIds.Contains(el.Id))
                {
                    var candidate = $"{shortTag}-{el.Id}";
                    int bump = 2;
                    while (otherFloorIds.Contains(candidate) || renameMap.ContainsValue(candidate))
                    {
                        candidate = $"{shortTag}-{el.Id}-{bump++}";
                    }
                    renameMap[el.Id] = candidate;
                }
            }

            foreach (var el in elemList)
            {
                if (renameMap.TryGetValue(el.Id, out var newId))
                    el.Id = newId;
                if (renameMap.Count > 0 && !string.IsNullOrWhiteSpace(el.GeometryJson))
                {
                    var updatedGeom = el.GeometryJson;
                    foreach (var kv in renameMap)
                    {
                        updatedGeom = updatedGeom
                            .Replace($"\"hostWallBfId\": \"{kv.Key}\"", $"\"hostWallBfId\": \"{kv.Value}\"")
                            .Replace($"\"hostWallBfId\":\"{kv.Key}\"", $"\"hostWallBfId\":\"{kv.Value}\"")
                            .Replace($"\"columnBfId\": \"{kv.Key}\"", $"\"columnBfId\": \"{kv.Value}\"")
                            .Replace($"\"roomBfId\": \"{kv.Key}\"", $"\"roomBfId\": \"{kv.Value}\"");
                    }
                    el.GeometryJson = updatedGeom;
                }
                el.ProjectId = projectId;
                el.FloorId = floorId;
                UpsertElement(el);
            }
        });
    }

    public ElementRecord? GetElement(string bfId)
    {
        var rows = db.Query("SELECT * FROM elements WHERE id = @id;", ("id", bfId));
        return rows.Count == 0 ? null : MapElement(rows[0]);
    }

    public List<ElementRecord> ListElementsForFloor(string floorId) =>
        db.Query("SELECT * FROM elements WHERE floor_id = @fid ORDER BY category ASC, bf_code ASC, id ASC;", ("fid", floorId))
            .Select(MapElement).ToList();

    public List<ElementRecord> ListElementsForProject(string projectId) =>
        db.Query("SELECT * FROM elements WHERE project_id = @pid ORDER BY floor_id ASC, category ASC, bf_code ASC;", ("pid", projectId))
            .Select(MapElement).ToList();

    public int ApproveFloorElements(string floorId) =>
        db.ExecuteNonQuery(
            "UPDATE elements SET status = 'approved', updated_at = datetime('now') WHERE floor_id = @fid AND status IN ('planned', 'modified', 'error');",
            ("fid", floorId));

    public void MarkElementBuilt(string bfId, string? revitUniqueId, long? revitElementId, string status = "built")
    {
        db.ExecuteNonQuery(
            """
            UPDATE elements
            SET revit_unique_id = COALESCE(@ruid, revit_unique_id),
                revit_element_id = COALESCE(@reid, revit_element_id),
                status = @status,
                updated_at = datetime('now')
            WHERE id = @id;
            """,
            ("ruid", revitUniqueId),
            ("reid", revitElementId),
            ("status", status),
            ("id", bfId));
    }

    public bool DeleteElement(string bfId) =>
        db.ExecuteNonQuery("DELETE FROM elements WHERE id = @id;", ("id", bfId)) > 0;

    public BuildRunRecord CreateBuildRun(string projectId, string? floorId, string? dynBlobPath)
    {
        var id = $"bld_{Guid.NewGuid():N}"[..16];
        db.ExecuteNonQuery(
            """
            INSERT INTO build_runs (id, project_id, floor_id, dyn_blob_path, status, started_at)
            VALUES (@id, @pid, @fid, @dyn, 'running', datetime('now'));
            """,
            ("id", id),
            ("pid", projectId),
            ("fid", floorId),
            ("dyn", dynBlobPath));
        return GetBuildRun(id)!;
    }

    public BuildRunRecord? GetBuildRun(string runId)
    {
        var rows = db.Query("SELECT * FROM build_runs WHERE id = @id;", ("id", runId));
        return rows.Count == 0 ? null : MapBuildRun(rows[0]);
    }

    public List<BuildRunRecord> ListBuildRuns(string floorId) =>
        db.Query("SELECT * FROM build_runs WHERE floor_id = @fid ORDER BY started_at DESC;", ("fid", floorId))
            .Select(MapBuildRun).ToList();

    public void CompleteBuildRun(string runId, string status, string summaryJson)
    {
        db.ExecuteNonQuery(
            """
            UPDATE build_runs
            SET status = @status,
                finished_at = datetime('now'),
                summary_json = @summary
            WHERE id = @id;
            """,
            ("status", status),
            ("summary", summaryJson),
            ("id", runId));
    }

    public void AddBuildError(string buildRunId, string? elementId, string severity, string message, string detailJson = "{}")
    {
        var id = $"err_{Guid.NewGuid():N}"[..16];
        db.ExecuteNonQuery(
            """
            INSERT INTO build_errors (id, build_run_id, element_id, severity, message, detail_json)
            VALUES (@id, @runId, @eid, @sev, @msg, @det);
            """,
            ("id", id),
            ("runId", buildRunId),
            ("eid", elementId),
            ("sev", severity),
            ("msg", message),
            ("det", detailJson));
    }

    public List<BuildErrorRecord> ListBuildErrors(string buildRunId) =>
        db.Query("SELECT * FROM build_errors WHERE build_run_id = @rid ORDER BY created_at ASC;", ("rid", buildRunId))
            .Select(MapBuildError).ToList();

    public void SetSetting(string key, object value)
    {
        if (key.Contains("key", StringComparison.OrdinalIgnoreCase) &&
            key.Contains("gemini", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Gemini API key must never be stored in SQLite.");
        }
        if (key.Contains("token", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Bridge tokens must never be stored in SQLite.");
        }

        var json = JsonSerializer.Serialize(value, JsonDefaults.Options);
        db.ExecuteNonQuery(
            """
            INSERT INTO settings (key, value_json, updated_at)
            VALUES (@k, @v, datetime('now'))
            ON CONFLICT(key) DO UPDATE SET value_json = excluded.value_json, updated_at = datetime('now');
            """,
            ("k", key),
            ("v", json));
    }

    public string? GetSettingJson(string key) =>
        db.Scalar<string>("SELECT value_json FROM settings WHERE key = @k;", ("k", key));

    private static ProjectRecord MapProject(Dictionary<string, object?> r) => new()
    {
        Id = Convert.ToString(r["id"]) ?? "",
        Name = Convert.ToString(r["name"]) ?? "",
        RevitVersion = Convert.ToInt32(r["revit_version"]),
        TemplateName = r["template_name"] as string,
        Units = Convert.ToString(r["units"]) ?? "feet-inches",
        ParametersJson = Convert.ToString(r["parameters_json"]) ?? "{}",
        CreatedAt = Convert.ToString(r["created_at"]) ?? "",
        UpdatedAt = Convert.ToString(r["updated_at"]) ?? ""
    };

    private static FloorRecord MapFloor(Dictionary<string, object?> r) => new()
    {
        Id = Convert.ToString(r["id"]) ?? "",
        ProjectId = Convert.ToString(r["project_id"]) ?? "",
        Name = Convert.ToString(r["name"]) ?? "",
        LevelElevationFt = Convert.ToDouble(r["level_elevation_ft"]),
        FloorHeightFt = Convert.ToDouble(r["floor_height_ft"]),
        CeilingHeightFt = r["ceiling_height_ft"] is null ? null : Convert.ToDouble(r["ceiling_height_ft"]),
        SortOrder = Convert.ToInt32(r["sort_order"])
    };

    private static PlanFileRecord MapPlanFile(Dictionary<string, object?> r) => new()
    {
        Id = Convert.ToString(r["id"]) ?? "",
        ProjectId = Convert.ToString(r["project_id"]) ?? "",
        FloorId = r["floor_id"] as string,
        OriginalName = Convert.ToString(r["original_name"]) ?? "",
        BlobSha256 = Convert.ToString(r["blob_sha256"]) ?? "",
        BlobPath = Convert.ToString(r["blob_path"]) ?? "",
        MimeType = Convert.ToString(r["mime_type"]) ?? "",
        SizeBytes = Convert.ToInt64(r["size_bytes"]),
        PageCount = Convert.ToInt32(r["page_count"]),
        CreatedAt = Convert.ToString(r["created_at"]) ?? ""
    };

    private static ExtractionRecord MapExtraction(Dictionary<string, object?> r) => new()
    {
        Id = Convert.ToString(r["id"]) ?? "",
        PlanFileId = Convert.ToString(r["plan_file_id"]) ?? "",
        PassNumber = Convert.ToInt32(r["pass_number"]),
        Model = r["model"] as string,
        ResultJson = Convert.ToString(r["result_json"]) ?? "{}",
        Confidence = r["confidence"] is null ? null : Convert.ToDouble(r["confidence"]),
        Status = Convert.ToString(r["status"]) ?? "draft",
        CreatedAt = Convert.ToString(r["created_at"]) ?? ""
    };

    private static ElementRecord MapElement(Dictionary<string, object?> r) => new()
    {
        Id = Convert.ToString(r["id"]) ?? "",
        ProjectId = Convert.ToString(r["project_id"]) ?? "",
        FloorId = r["floor_id"] as string,
        BfCode = Convert.ToString(r["bf_code"]) ?? "",
        Category = Convert.ToString(r["category"]) ?? "",
        FamilyName = r["family_name"] as string,
        TypeName = r["type_name"] as string,
        GeometryJson = Convert.ToString(r["geometry_json"]) ?? "{}",
        ParametersJson = Convert.ToString(r["parameters_json"]) ?? "{}",
        RevitUniqueId = r["revit_unique_id"] as string,
        RevitElementId = r["revit_element_id"] is null ? null : Convert.ToInt64(r["revit_element_id"]),
        Status = Convert.ToString(r["status"]) ?? "planned",
        CreatedAt = Convert.ToString(r["created_at"]) ?? "",
        UpdatedAt = Convert.ToString(r["updated_at"]) ?? ""
    };

    private static BuildRunRecord MapBuildRun(Dictionary<string, object?> r) => new()
    {
        Id = Convert.ToString(r["id"]) ?? "",
        ProjectId = Convert.ToString(r["project_id"]) ?? "",
        FloorId = r["floor_id"] as string,
        DynBlobPath = r["dyn_blob_path"] as string,
        Status = Convert.ToString(r["status"]) ?? "queued",
        StartedAt = r["started_at"] as string,
        FinishedAt = r["finished_at"] as string,
        SummaryJson = Convert.ToString(r["summary_json"]) ?? "{}"
    };

    private static BuildErrorRecord MapBuildError(Dictionary<string, object?> r) => new()
    {
        Id = Convert.ToString(r["id"]) ?? "",
        BuildRunId = Convert.ToString(r["build_run_id"]) ?? "",
        ElementId = r["element_id"] as string,
        Severity = Convert.ToString(r["severity"]) ?? "error",
        Message = Convert.ToString(r["message"]) ?? "",
        DetailJson = Convert.ToString(r["detail_json"]) ?? "{}",
        CreatedAt = Convert.ToString(r["created_at"]) ?? ""
    };

    // --- Migration 0002: Floor Calibrations, Extraction Runs/Heartbeats, Pass Cache, Mappings, Lessons ---

    public void SaveFloorCalibration(FloorCalibrationRecord cal)
    {
        db.ExecuteNonQuery(
            """
            INSERT INTO floor_calibrations
                (floor_id, pixels_per_foot, origin_x_px, origin_y_px, image_w_px, image_h_px, rotation_deg, calibration_points_json, source, confirmed, updated_at)
            VALUES
                (@fid, @ppf, @ox, @oy, @w, @h, @rot, @pts, @src, @conf, datetime('now'))
            ON CONFLICT(floor_id) DO UPDATE SET
                pixels_per_foot = excluded.pixels_per_foot,
                origin_x_px = excluded.origin_x_px,
                origin_y_px = excluded.origin_y_px,
                image_w_px = excluded.image_w_px,
                image_h_px = excluded.image_h_px,
                rotation_deg = excluded.rotation_deg,
                calibration_points_json = excluded.calibration_points_json,
                source = excluded.source,
                confirmed = excluded.confirmed,
                updated_at = datetime('now');
            """,
            ("fid", cal.FloorId),
            ("ppf", cal.PixelsPerFoot),
            ("ox", cal.OriginXPx),
            ("oy", cal.OriginYPx),
            ("w", cal.ImageWPx),
            ("h", cal.ImageHPx),
            ("rot", cal.RotationDeg),
            ("pts", string.IsNullOrWhiteSpace(cal.CalibrationPointsJson) ? "[]" : cal.CalibrationPointsJson),
            ("src", string.IsNullOrWhiteSpace(cal.Source) ? "user" : cal.Source),
            ("conf", cal.Confirmed ? 1 : 0));
    }

    public FloorCalibrationRecord? GetFloorCalibration(string floorId)
    {
        var rows = db.Query("SELECT * FROM floor_calibrations WHERE floor_id = @fid;", ("fid", floorId));
        if (rows.Count == 0) return null;
        var r = rows[0];
        return new FloorCalibrationRecord
        {
            FloorId = Convert.ToString(r["floor_id"]) ?? "",
            PixelsPerFoot = Convert.ToDouble(r["pixels_per_foot"]),
            OriginXPx = Convert.ToDouble(r["origin_x_px"]),
            OriginYPx = Convert.ToDouble(r["origin_y_px"]),
            ImageWPx = Convert.ToInt32(r["image_w_px"]),
            ImageHPx = Convert.ToInt32(r["image_h_px"]),
            RotationDeg = Convert.ToDouble(r["rotation_deg"]),
            CalibrationPointsJson = Convert.ToString(r["calibration_points_json"]) ?? "[]",
            Source = Convert.ToString(r["source"]) ?? "user",
            Confirmed = Convert.ToInt32(r["confirmed"]) != 0,
            UpdatedAt = Convert.ToString(r["updated_at"]) ?? ""
        };
    }

    public ExtractionRunRecord CreateExtractionRun(string planFileId, string? floorId, string phase = "Starting", int deadlineSeconds = 300)
    {
        var id = $"run_{Guid.NewGuid():N}"[..16];
        var nowIso = DateTimeOffset.UtcNow.ToString("O");
        var deadlineIso = DateTimeOffset.UtcNow.AddSeconds(Math.Max(10, deadlineSeconds)).ToString("O");
        db.ExecuteNonQuery(
            """
            INSERT INTO extraction_runs (id, plan_file_id, floor_id, status, phase, current_pass, started_at, heartbeat_at, deadline_at, cancel_requested)
            VALUES (@id, @pid, @fid, 'running', @phase, 0, @now, @now, @dl, 0);
            """,
            ("id", id), ("pid", planFileId), ("fid", floorId), ("phase", phase), ("now", nowIso), ("dl", deadlineIso));
        return GetExtractionRun(id)!;
    }

    public ExtractionRunRecord? GetExtractionRun(string runId)
    {
        var rows = db.Query("SELECT * FROM extraction_runs WHERE id = @id;", ("id", runId));
        return rows.Count == 0 ? null : MapExtractionRun(rows[0]);
    }

    public List<ExtractionRunRecord> ListExtractionRuns(string? floorId = null, int limit = 30)
    {
        var rows = string.IsNullOrWhiteSpace(floorId)
            ? db.Query($"SELECT * FROM extraction_runs ORDER BY started_at DESC LIMIT {Math.Clamp(limit, 1, 200)};")
            : db.Query($"SELECT * FROM extraction_runs WHERE floor_id = @fid ORDER BY started_at DESC LIMIT {Math.Clamp(limit, 1, 200)};", ("fid", floorId));
        return rows.Select(MapExtractionRun).ToList();
    }

    public void TouchExtractionRunHeartbeat(string runId, string phase, int? currentPass = null)
    {
        var nowIso = DateTimeOffset.UtcNow.ToString("O");
        if (currentPass.HasValue)
        {
            db.ExecuteNonQuery(
                "UPDATE extraction_runs SET phase = @phase, current_pass = @pass, heartbeat_at = @now WHERE id = @id;",
                ("phase", phase), ("pass", currentPass.Value), ("now", nowIso), ("id", runId));
        }
        else
        {
            db.ExecuteNonQuery(
                "UPDATE extraction_runs SET phase = @phase, heartbeat_at = @now WHERE id = @id;",
                ("phase", phase), ("now", nowIso), ("id", runId));
        }
    }

    public void CompleteExtractionRun(string runId, string status, string phase, string? errorMessage = null)
    {
        var nowIso = DateTimeOffset.UtcNow.ToString("O");
        db.ExecuteNonQuery(
            "UPDATE extraction_runs SET status = @status, phase = @phase, finished_at = @now, heartbeat_at = @now, error_message = @err WHERE id = @id;",
            ("status", status), ("phase", phase), ("now", nowIso), ("err", errorMessage), ("id", runId));
    }

    public void RequestCancelExtractionRun(string runId)
    {
        db.ExecuteNonQuery(
            "UPDATE extraction_runs SET cancel_requested = 1 WHERE id = @id;",
            ("id", runId));
    }

    public int FailStaleExtractionRuns(TimeSpan maxHeartbeatAge, DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? DateTimeOffset.UtcNow;
        var running = db.Query("SELECT * FROM extraction_runs WHERE status = 'running';").Select(MapExtractionRun).ToList();
        var count = 0;
        foreach (var run in running)
        {
            var hbOk = DateTimeOffset.TryParse(run.HeartbeatAt, out var hb);
            var dlOk = DateTimeOffset.TryParse(run.DeadlineAt, out var dl);
            var staleHb = hbOk && (now - hb) > maxHeartbeatAge;
            var pastDeadline = dlOk && now > dl;
            if (staleHb || pastDeadline)
            {
                var reason = pastDeadline
                    ? $"Watchdog failed run: exceeded deadline ({run.DeadlineAt})."
                    : $"Watchdog failed run: heartbeat stale for >{(int)maxHeartbeatAge.TotalSeconds}s (last phase: {run.Phase}).";
                CompleteExtractionRun(run.Id, "failed", "Stale (watchdog)", reason);
                count++;
            }
        }
        return count;
    }

    public void SaveRunPassCache(string runId, int passNumber, string? model, string inputHash, string resultJson)
    {
        db.ExecuteNonQuery(
            """
            INSERT INTO extraction_pass_cache (run_id, pass_number, model, input_hash, result_json, created_at)
            VALUES (@rid, @pass, @model, @hash, @json, datetime('now'))
            ON CONFLICT(run_id, pass_number) DO UPDATE SET
                model = excluded.model,
                input_hash = excluded.input_hash,
                result_json = excluded.result_json,
                created_at = datetime('now');
            """,
            ("rid", runId), ("pass", passNumber), ("model", model), ("hash", inputHash), ("json", resultJson));
    }

    public Dictionary<int, string> GetRunPassCache(string runId, string expectedInputHash)
    {
        var rows = db.Query(
            "SELECT pass_number, result_json FROM extraction_pass_cache WHERE run_id = @rid AND input_hash = @hash ORDER BY pass_number ASC;",
            ("rid", runId), ("hash", expectedInputHash));
        var map = new Dictionary<int, string>();
        foreach (var r in rows)
            map[Convert.ToInt32(r["pass_number"])] = Convert.ToString(r["result_json"]) ?? "{}";
        return map;
    }

    public void SaveDetailLineRefs(string floorId, IEnumerable<(long ElementId, string BfRef, string LineStyle)> refs)
    {
        foreach (var (elId, bfRef, style) in refs)
        {
            db.ExecuteNonQuery(
                """
                INSERT INTO detail_line_refs (floor_id, revit_element_id, bf_ref, line_style)
                VALUES (@fid, @eid, @ref, @style)
                ON CONFLICT(floor_id, revit_element_id) DO UPDATE SET
                    bf_ref = excluded.bf_ref,
                    line_style = excluded.line_style;
                """,
                ("fid", floorId), ("eid", elId), ("ref", bfRef), ("style", style));
        }
    }

    public List<(long ElementId, string BfRef, string LineStyle)> ListDetailLineRefs(string floorId)
    {
        var rows = db.Query("SELECT revit_element_id, bf_ref, line_style FROM detail_line_refs WHERE floor_id = @fid ORDER BY revit_element_id ASC;", ("fid", floorId));
        return rows.Select(r => (
            Convert.ToInt64(r["revit_element_id"]),
            Convert.ToString(r["bf_ref"]) ?? "",
            Convert.ToString(r["line_style"]) ?? "Beamforge-CheckLine"
        )).ToList();
    }

    public void DeleteDetailLineRefs(string floorId)
    {
        db.ExecuteNonQuery("DELETE FROM detail_line_refs WHERE floor_id = @fid;", ("fid", floorId));
    }

    public int CountBuildRunsForFloor(string floorId)
    {
        var rows = db.Query("SELECT COUNT(*) AS cnt FROM build_runs WHERE floor_id = @fid;", ("fid", floorId));
        return rows.Count == 0 ? 0 : Convert.ToInt32(rows[0]["cnt"]);
    }

    /// <summary>
    /// Deletes build run history for a floor ONLY after explicit user confirmation matching the exact count.
    /// </summary>
    public int DeleteBuildRunsForFloorConfirmed(string floorId, int expectedCount, bool confirmed)
    {
        if (!confirmed)
            throw new InvalidOperationException("Deleting build run history requires explicit user confirmation.");
        var actual = CountBuildRunsForFloor(floorId);
        if (actual != expectedCount)
            throw new InvalidOperationException($"Confirmation count mismatch: expected {expectedCount} run(s), found {actual}. Refresh and confirm again.");
        db.ExecuteNonQuery("DELETE FROM build_runs WHERE floor_id = @fid;", ("fid", floorId));
        return actual;
    }

    public void UpsertFamilyTypeMapping(FamilyTypeMappingRecord mapping)
    {
        db.ExecuteNonQuery(
            """
            INSERT INTO family_type_mappings (unit_standard, bf_code, revit_category, family_name, type_name, updated_at)
            VALUES (@u, @code, @cat, @fam, @typ, datetime('now'))
            ON CONFLICT(unit_standard, bf_code) DO UPDATE SET
                revit_category = excluded.revit_category,
                family_name = excluded.family_name,
                type_name = excluded.type_name,
                updated_at = datetime('now');
            """,
            ("u", mapping.UnitStandard), ("code", mapping.BfCode), ("cat", mapping.RevitCategory), ("fam", mapping.FamilyName), ("typ", mapping.TypeName));
    }

    public List<FamilyTypeMappingRecord> ListFamilyTypeMappings(string? unitStandard = null)
    {
        var rows = string.IsNullOrWhiteSpace(unitStandard)
            ? db.Query("SELECT * FROM family_type_mappings ORDER BY unit_standard ASC, bf_code ASC;")
            : db.Query("SELECT * FROM family_type_mappings WHERE unit_standard = @u ORDER BY bf_code ASC;", ("u", unitStandard));
        return rows.Select(r => new FamilyTypeMappingRecord
        {
            UnitStandard = Convert.ToString(r["unit_standard"]) ?? "imperial",
            BfCode = Convert.ToString(r["bf_code"]) ?? "",
            RevitCategory = Convert.ToString(r["revit_category"]) ?? "",
            FamilyName = Convert.ToString(r["family_name"]) ?? "",
            TypeName = Convert.ToString(r["type_name"]) ?? "",
            UpdatedAt = Convert.ToString(r["updated_at"]) ?? ""
        }).ToList();
    }

    public LessonLearnedRecord AddLessonLearned(string floorPlanRef, string mistake, string rootCause, string ruleAdded, string? verifiedAt = null)
    {
        var id = $"lsn_{Guid.NewGuid():N}"[..16];
        db.ExecuteNonQuery(
            """
            INSERT INTO lessons_learned (id, floor_plan_ref, mistake, root_cause, rule_added, verified_at)
            VALUES (@id, @ref, @m, @rc, @rule, @ver);
            """,
            ("id", id), ("ref", floorPlanRef), ("m", mistake), ("rc", rootCause), ("rule", ruleAdded), ("ver", verifiedAt));
        var rows = db.Query("SELECT * FROM lessons_learned WHERE id = @id;", ("id", id));
        return MapLesson(rows[0]);
    }

    public List<LessonLearnedRecord> ListLessonsLearned() =>
        db.Query("SELECT * FROM lessons_learned ORDER BY created_at DESC;").Select(MapLesson).ToList();

    private static ExtractionRunRecord MapExtractionRun(Dictionary<string, object?> r) => new()
    {
        Id = Convert.ToString(r["id"]) ?? "",
        PlanFileId = Convert.ToString(r["plan_file_id"]) ?? "",
        FloorId = r["floor_id"] as string,
        Status = Convert.ToString(r["status"]) ?? "running",
        Phase = Convert.ToString(r["phase"]) ?? "",
        CurrentPass = Convert.ToInt32(r["current_pass"]),
        StartedAt = Convert.ToString(r["started_at"]) ?? "",
        HeartbeatAt = Convert.ToString(r["heartbeat_at"]) ?? "",
        FinishedAt = r["finished_at"] as string,
        DeadlineAt = r["deadline_at"] as string,
        ErrorMessage = r["error_message"] as string,
        CancelRequested = Convert.ToInt32(r["cancel_requested"]) != 0
    };

    private static LessonLearnedRecord MapLesson(Dictionary<string, object?> r) => new()
    {
        Id = Convert.ToString(r["id"]) ?? "",
        FloorPlanRef = Convert.ToString(r["floor_plan_ref"]) ?? "",
        Mistake = Convert.ToString(r["mistake"]) ?? "",
        RootCause = Convert.ToString(r["root_cause"]) ?? "",
        RuleAdded = Convert.ToString(r["rule_added"]) ?? "",
        VerifiedAt = r["verified_at"] as string,
        CreatedAt = Convert.ToString(r["created_at"]) ?? ""
    };
}
