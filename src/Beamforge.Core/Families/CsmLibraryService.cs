using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;

namespace Beamforge.Core.Families;

public sealed record CsmFamilyRecord(
    string FamilyId,
    string FamilyName,
    string FileName,
    string RevitCategory,
    string Phase,
    string HostType,
    string RevitVersion,
    int TypeCount,
    IReadOnlyList<string> Types,
    string ParametersJson,
    string? ThumbnailPath,
    string? SourcePath,
    long Bytes,
    string Sha256Hex,
    string Version,
    string SourceKind,
    bool RoomCalculationPoint,
    string UpdatedAt);

public sealed record CsmImportResult(
    int ScannedFiles,
    int AddedCount,
    int DeduplicatedCount,
    IReadOnlyList<string> Errors,
    int TotalLibraryCount);

public sealed record CsmLibrarySummary(
    int TotalFamilies,
    int Phase1Count,
    int Phase2Count,
    IReadOnlyDictionary<string, int> CountsByCategory,
    int MappingRuleCount);

/// <summary>
/// SQLite-backed Content Manager (CSM) Library storing searchable family metadata,
/// SHA-256 deduplication, versioned records, mapping rules, and missing-family reports.
/// Seeds read-only from docs/context/sample-family-catalogue.json (metadata/hashes only).
/// </summary>
public sealed class CsmLibraryService
{
    private readonly SqliteDb _db;
    private readonly string _rootDir;

    public CsmLibraryService(SqliteDb db, string rootDir)
    {
        _db = db;
        _rootDir = rootDir;
        SeedFromSampleCatalogueIfEmpty();
        SeedDefaultMappingRulesIfEmpty();
    }

    private void SeedFromSampleCatalogueIfEmpty()
    {
        var cntRows = _db.Query("SELECT COUNT(*) AS cnt FROM csm_families;");
        if (cntRows.Count > 0 && Convert.ToInt32(cntRows[0]["cnt"]) > 0)
            return;

        var catPath = Path.Combine(_rootDir, "docs", "context", "sample-family-catalogue.json");
        if (!File.Exists(catPath))
            return;

        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(catPath)) as JsonObject;
            var arr = doc?["families"]?.AsArray();
            if (arr is null) return;
            foreach (var n in arr)
            {
                if (n is not JsonObject fo) continue;
                var sha = fo["sha256"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(sha)) continue;
                var famName = fo["familyName"]?.GetValue<string>() ?? "";
                var fileName = fo["fileName"]?.GetValue<string>() ?? $"{famName}.rfa";
                var cat = fo["revitCategory"]?.GetValue<string>() ?? "Generic Models";
                var phase = fo["phase"]?.GetValue<string>() ?? "phase2-architecture";
                var host = fo["hostType"]?.GetValue<string>() ?? "";
                var rvtVer = fo["revitVersion"]?.GetValue<string>() ?? "2024";
                var typesJson = fo["types"]?.ToJsonString() ?? "[]";
                int typeCnt = (fo["typeCount"] is JsonValue tv && tv.TryGetValue<int>(out var tc)) ? tc : 1;
                long bytes = (fo["bytes"] is JsonValue bv && bv.TryGetValue<long>(out var bl)) ? bl : 0L;
                int rcp = (fo["roomCalculationPoint"] is JsonValue rv && rv.TryGetValue<bool>(out var rb) && rb) ? 1 : 0;
                var id = $"csm_{sha[..Math.Min(12, sha.Length)].ToLowerInvariant()}";

                _db.ExecuteNonQuery(
                    """
                    INSERT OR IGNORE INTO csm_families
                      (family_id, family_name, file_name, revit_category, phase, host_type, revit_version,
                       type_count, types_json, parameters_json, bytes, sha256_hex, version, source_kind, room_calculation_point)
                    VALUES
                      (@id, @fn, @fl, @cat, @ph, @ht, @rv, @tc, @tj, '{}', @b, @sha, '1.0', 'sample-catalogue', @rcp);
                    """,
                    ("id", id), ("fn", famName), ("fl", fileName), ("cat", cat), ("ph", phase),
                    ("ht", host), ("rv", rvtVer), ("tc", typeCnt), ("tj", typesJson), ("b", bytes),
                    ("sha", sha.ToLowerInvariant()), ("rcp", rcp));
            }
        }
        catch
        {
            // Keep startup resilient if catalogue JSON is absent or malformed
        }
    }

    private void SeedDefaultMappingRulesIfEmpty()
    {
        var defaults = new (string Key, string Cat, string Notes)[]
        {
            ("room_tag", "Room Tags", "Architectural room label tag for rooms"),
            ("door", "Doors", "Interior/exterior hosted door families"),
            ("window", "Windows", "Exterior hosted window families"),
            ("dining", "Furniture", "Dining table & chair set mapping"),
            ("kitchen", "Casework", "Kitchen island / cabinet mapping"),
            ("cabinet", "Casework", "Wall/base cabinet mapping"),
            ("bathtub", "Plumbing Fixtures", "Bathtub / shower plumbing fixture mapping"),
            ("toilet", "Plumbing Fixtures", "WC / water closet mapping"),
            ("sink", "Plumbing Fixtures", "Lavatory / kitchen sink mapping"),
            ("column", "Structural Columns", "Square concrete structural column"),
            ("beam", "Structural Framing", "Rectangular concrete beam"),
            ("footing", "Structural Foundations", "Isolated rectangular footing"),
        };
        foreach (var (key, cat, notes) in defaults)
        {
            _db.ExecuteNonQuery(
                """
                INSERT OR IGNORE INTO csm_mapping_rules (rule_id, symbol_key, category_hint, family_name, notes)
                VALUES (@rid, @sk, @cat, @fn, @n);
                """,
                ("rid", $"map_{key}"), ("sk", key), ("cat", cat), ("fn", ""), ("n", notes));
        }
    }

    public CsmImportResult ImportFolder(string folderPath)
    {
        var full = Path.GetFullPath(folderPath);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException($"CSM import folder not found: {full}");

        int scanned = 0, added = 0, deduped = 0;
        var errors = new List<string>();
        foreach (var file in Directory.EnumerateFiles(full, "*.rfa", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            scanned++;
            try
            {
                var fi = new FileInfo(file);
                string sha;
                using (var fs = File.OpenRead(file))
                    sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();

                var existing = _db.Query("SELECT family_id FROM csm_families WHERE sha256_hex = @sha;", ("sha", sha));
                if (existing.Count > 0)
                {
                    deduped++;
                    continue;
                }

                var famName = Path.GetFileNameWithoutExtension(file);
                var (cat, phase) = InferCategoryAndPhase(famName, fi.DirectoryName ?? "");
                var id = $"csm_{sha[..12]}";
                _db.ExecuteNonQuery(
                    """
                    INSERT INTO csm_families
                      (family_id, family_name, file_name, revit_category, phase, host_type, revit_version,
                       type_count, types_json, parameters_json, source_path, bytes, sha256_hex, version, source_kind)
                    VALUES
                      (@id, @fn, @fl, @cat, @ph, '', '2024', 1, @tj, '{}', @sp, @b, @sha, '1.0', 'user-folder');
                    """,
                    ("id", id), ("fn", famName), ("fl", fi.Name), ("cat", cat), ("ph", phase),
                    ("tj", JsonSerializer.Serialize(new[] { famName }, JsonDefaults.Options)),
                    ("sp", file), ("b", fi.Length), ("sha", sha));
                added++;
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        int total = Convert.ToInt32(_db.Query("SELECT COUNT(*) AS cnt FROM csm_families;")[0]["cnt"]);
        return new CsmImportResult(scanned, added, deduped, errors, total);
    }

    public IReadOnlyList<CsmFamilyRecord> Search(string? query = null, string? category = null, string? phase = null, int limit = 200)
    {
        var where = new List<string>();
        var ps = new List<(string Name, object? Value)>();
        if (!string.IsNullOrWhiteSpace(query))
        {
            where.Add("(LOWER(family_name) LIKE @q OR LOWER(file_name) LIKE @q OR LOWER(revit_category) LIKE @q)");
            ps.Add(("q", $"%{query.Trim().ToLowerInvariant()}%"));
        }
        if (!string.IsNullOrWhiteSpace(category) && !category.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            where.Add("LOWER(revit_category) = @cat");
            ps.Add(("cat", category.Trim().ToLowerInvariant()));
        }
        if (!string.IsNullOrWhiteSpace(phase) && !phase.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            where.Add("LOWER(phase) LIKE @ph");
            ps.Add(("ph", $"%{phase.Trim().ToLowerInvariant()}%"));
        }
        var sql = "SELECT * FROM csm_families"
            + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
            + " ORDER BY revit_category, family_name LIMIT @lim;";
        ps.Add(("lim", Math.Clamp(limit, 1, 500)));
        return _db.Query(sql, [.. ps]).Select(MapFamily).ToList();
    }

    public CsmFamilyRecord? GetById(string familyId)
    {
        var rows = _db.Query("SELECT * FROM csm_families WHERE family_id = @id;", ("id", familyId));
        return rows.Count == 0 ? null : MapFamily(rows[0]);
    }

    public CsmLibrarySummary GetSummary()
    {
        var all = _db.Query("SELECT revit_category, phase FROM csm_families;");
        var byCat = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int p1 = 0, p2 = 0;
        foreach (var r in all)
        {
            var cat = Convert.ToString(r["revit_category"]) ?? "Other";
            byCat[cat] = byCat.TryGetValue(cat, out var c) ? c + 1 : 1;
            var ph = Convert.ToString(r["phase"]) ?? "";
            if (ph.StartsWith("phase1", StringComparison.OrdinalIgnoreCase)) p1++; else p2++;
        }
        int rules = Convert.ToInt32(_db.Query("SELECT COUNT(*) AS cnt FROM csm_mapping_rules;")[0]["cnt"]);
        return new CsmLibrarySummary(all.Count, p1, p2, byCat, rules);
    }

    public object GetMissingReport(IReadOnlyList<string> requiredNames)
    {
        var all = Search(limit: 500);
        var found = new List<string>();
        var missing = new List<string>();
        foreach (var req in requiredNames.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var hit = all.Any(f =>
                f.FamilyName.Contains(req, StringComparison.OrdinalIgnoreCase) ||
                f.FileName.Contains(req, StringComparison.OrdinalIgnoreCase) ||
                f.RevitCategory.Contains(req, StringComparison.OrdinalIgnoreCase));
            if (hit) found.Add(req); else missing.Add(req);
        }
        return new { requiredCount = found.Count + missing.Count, found, missing };
    }

    public void UpsertMappingRule(string symbolKey, string categoryHint, string familyName, string? preferredType = null, string notes = "")
    {
        _db.ExecuteNonQuery(
            """
            INSERT INTO csm_mapping_rules (rule_id, symbol_key, category_hint, family_name, preferred_type, notes, updated_at)
            VALUES (@rid, @sk, @cat, @fn, @pt, @n, datetime('now'))
            ON CONFLICT(symbol_key) DO UPDATE SET
              category_hint=excluded.category_hint, family_name=excluded.family_name,
              preferred_type=excluded.preferred_type, notes=excluded.notes, updated_at=datetime('now');
            """,
            ("rid", $"map_{symbolKey.Trim().ToLowerInvariant()}"),
            ("sk", symbolKey.Trim().ToLowerInvariant()),
            ("cat", categoryHint.Trim()),
            ("fn", familyName.Trim()),
            ("pt", preferredType),
            ("n", notes));
    }

    public List<Dictionary<string, object?>> ListMappingRules() =>
        _db.Query("SELECT * FROM csm_mapping_rules ORDER BY symbol_key;");

    private static (string Category, string Phase) InferCategoryAndPhase(string name, string dir)
    {
        var s = $"{name} {dir}".ToLowerInvariant();
        if (s.Contains("column")) return ("Structural Columns", "phase1-structure");
        if (s.Contains("beam") || s.Contains("framing")) return ("Structural Framing", "phase1-structure");
        if (s.Contains("footing") || s.Contains("foundation")) return ("Structural Foundations", "phase1-structure");
        if (s.Contains("room tag") || s.Contains("tag")) return ("Room Tags", "phase2-annotation-tag");
        if (s.Contains("door")) return ("Doors", "phase1-structure");
        if (s.Contains("window")) return ("Windows", "phase1-structure");
        if (s.Contains("kitchen") || s.Contains("cabinet") || s.Contains("counter")) return ("Casework", "phase2-furniture-casework");
        if (s.Contains("bath") || s.Contains("tub") || s.Contains("sink") || s.Contains("toilet") || s.Contains("wc")) return ("Plumbing Fixtures", "phase2-plumbing");
        if (s.Contains("dining") || s.Contains("bed") || s.Contains("sofa") || s.Contains("chair") || s.Contains("table")) return ("Furniture", "phase2-furniture-casework");
        return ("Generic Models", "phase2-architecture");
    }

    private static CsmFamilyRecord MapFamily(Dictionary<string, object?> r)
    {
        string Str(string k) => r.TryGetValue(k, out var v) && v is not null ? Convert.ToString(v) ?? "" : "";
        var typesRaw = Str("types_json");
        List<string> types;
        try { types = JsonSerializer.Deserialize<List<string>>(typesRaw) ?? []; } catch { types = []; }
        int safeInt(string k, int defVal) => r.TryGetValue(k, out var v) && v is not null && int.TryParse(Convert.ToString(v), out var i) ? i : defVal;
        long safeLong(string k) => r.TryGetValue(k, out var v) && v is not null && long.TryParse(Convert.ToString(v), out var l) ? l : 0L;
        return new CsmFamilyRecord(
            Str("family_id"), Str("family_name"), Str("file_name"), Str("revit_category"),
            Str("phase"), Str("host_type"), Str("revit_version"),
            safeInt("type_count", 1), types, Str("parameters_json"),
            r.TryGetValue("thumbnail_path", out var tp) ? tp as string : null,
            r.TryGetValue("source_path", out var sp) ? sp as string : null,
            safeLong("bytes"), Str("sha256_hex"), Str("version"), Str("source_kind"),
            safeInt("room_calculation_point", 0) != 0, Str("updated_at"));
    }
}
