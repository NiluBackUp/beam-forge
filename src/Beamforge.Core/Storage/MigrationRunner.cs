namespace Beamforge.Core.Storage;

/// <summary>
/// Applies numbered SQL migrations from migrations/ in ascending filename order.
/// </summary>
public static class MigrationRunner
{
    public static IReadOnlyList<string> ApplyMigrations(SqliteDb db, string migrationsDir)
    {
        if (!Directory.Exists(migrationsDir))
            throw new DirectoryNotFoundException($"Migrations directory not found: {migrationsDir}");

        db.ExecuteNonQuery("""
            CREATE TABLE IF NOT EXISTS schema_migrations (
                version INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                applied_at TEXT NOT NULL DEFAULT (datetime('now'))
            );
            """);

        var appliedRows = db.Query("SELECT version, name FROM schema_migrations ORDER BY version;");
        var appliedVersions = appliedRows
            .Select(r => Convert.ToInt32(r["version"]))
            .ToHashSet();

        var newlyApplied = new List<string>();
        var files = Directory.GetFiles(migrationsDir, "*.sql")
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var file in files)
        {
            var fileName = Path.GetFileNameWithoutExtension(file);
            var prefix = fileName.Split('_')[0];
            if (!int.TryParse(prefix, out var version))
                throw new InvalidOperationException($"Migration filename '{fileName}.sql' must start with a numeric version prefix.");

            if (appliedVersions.Contains(version))
                continue;

            var sql = File.ReadAllText(file);
            db.RunInTransaction(() =>
            {
                db.ExecuteNonQuery(sql);
                db.ExecuteNonQuery(
                    "INSERT OR IGNORE INTO schema_migrations (version, name) VALUES (@version, @name);",
                    ("version", version),
                    ("name", fileName));
            });
            newlyApplied.Add(fileName);
        }

        return newlyApplied;
    }
}
