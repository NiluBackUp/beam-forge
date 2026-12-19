using System.Text.Json;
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
}
