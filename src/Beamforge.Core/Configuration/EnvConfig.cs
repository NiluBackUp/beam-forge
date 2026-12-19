using System.Security.Cryptography;

namespace Beamforge.Core.Configuration;

/// <summary>
/// Loads and persists Beamforge configuration strictly from .env and environment variables.
/// Secrets (Gemini API key, bridge token) are never written to SQLite or log output.
/// </summary>
public sealed class EnvConfig
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public string RootDirectory { get; }
    public string EnvFilePath { get; }

    public EnvConfig(string rootDirectory, string? envFilePath = null)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        if (envFilePath is not null)
        {
            EnvFilePath = Path.GetFullPath(envFilePath);
        }
        else
        {
            var rootEnv = Path.Combine(RootDirectory, ".env");
            var appDataEnv = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Beamforge",
                ".env");
            EnvFilePath = (!File.Exists(rootEnv) && File.Exists(appDataEnv)) ? appDataEnv : rootEnv;
        }
        Reload();
    }

    public void Reload()
    {
        _values.Clear();

        var examplePath = Path.Combine(RootDirectory, ".env.example");
        if (File.Exists(examplePath))
        {
            ParseEnvFile(examplePath, overwriteExisting: true);
        }

        if (File.Exists(EnvFilePath))
        {
            ParseEnvFile(EnvFilePath, overwriteExisting: true);
        }

        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string val && !string.IsNullOrEmpty(val))
            {
                _values[key] = val;
            }
        }
    }

    private void ParseEnvFile(string path, bool overwriteExisting)
    {
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                continue;

            var idx = line.IndexOf('=');
            if (idx <= 0)
                continue;

            var key = line[..idx].Trim();
            var val = line[(idx + 1)..].Trim();
            if ((val.StartsWith('"') && val.EndsWith('"') && val.Length >= 2) ||
                (val.StartsWith('\'') && val.EndsWith('\'') && val.Length >= 2))
            {
                val = val[1..^1];
            }

            if (overwriteExisting || !_values.ContainsKey(key))
            {
                _values[key] = val;
            }
        }
    }

    public string Get(string key, string fallback = "")
    {
        return _values.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : fallback;
    }

    public int GetInt(string key, int fallback)
    {
        return int.TryParse(Get(key), out var parsed) ? parsed : fallback;
    }

    public bool GetBool(string key, bool fallback = false)
    {
        var raw = Get(key);
        if (bool.TryParse(raw, out var parsed)) return parsed;
        return fallback;
    }

    public string AppEnv => Get("BEAMFORGE_ENV", "development");
    public string Host => Get("BEAMFORGE_HOST", "127.0.0.1");
    public int Port => GetInt("BEAMFORGE_PORT", 8765);
    public string LogLevel => Get("BEAMFORGE_LOG_LEVEL", "info");

    public string DataDir => ResolveDir(
        Get("BEAMFORGE_DATA_DIR"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Beamforge"));

    public string DbPath => ResolveFile(
        Get("BEAMFORGE_DB_PATH"),
        Path.Combine(DataDir, "beamforge.db"));

    public string BlobDir => ResolveDir(
        Get("BEAMFORGE_BLOB_DIR"),
        Path.Combine(DataDir, "blobs"));

    public string BackupDir => ResolveDir(
        Get("BEAMFORGE_BACKUP_DIR"),
        Path.Combine(DataDir, "backups"));

    public string AiProvider => Get("AI_PROVIDER", "gemini").Trim().ToLowerInvariant();
    public IReadOnlyList<string> AiFallbackChain =>
        Get("AI_FALLBACK_CHAIN", "gemini,groq,openrouter,zai,ollama")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public string GeminiApiKey => Get("GEMINI_API_KEY");
    public string GeminiModel => Get("GEMINI_MODEL", "gemini-2.5-flash");
    public string GeminiApiBaseUrl => Get("GEMINI_API_BASE_URL", "https://generativelanguage.googleapis.com").TrimEnd('/');
    public int GeminiTimeoutSeconds => GetInt("GEMINI_TIMEOUT_SECONDS", 120);
    public int GeminiMaxRetries => GetInt("GEMINI_MAX_RETRIES", 3);
    public int GeminiRunDeadlineSeconds => GetInt("GEMINI_RUN_DEADLINE_SECONDS", 300);
    public int GeminiHeartbeatSeconds => GetInt("GEMINI_HEARTBEAT_SECONDS", 2);
    public int GeminiWatchdogTimeoutSeconds => GetInt("GEMINI_WATCHDOG_TIMEOUT_SECONDS", 30);

    public string GroqApiKey => Get("GROQ_API_KEY");
    public string GroqApiBaseUrl => Get("GROQ_API_BASE_URL", "https://api.groq.com/openai/v1").TrimEnd('/');
    public string GroqModel => Get("GROQ_MODEL", "qwen-2.5-vl-72b-instruct");

    public string OpenRouterApiKey => Get("OPENROUTER_API_KEY");
    public string OpenRouterApiBaseUrl => Get("OPENROUTER_API_BASE_URL", "https://openrouter.ai/api/v1").TrimEnd('/');
    public string OpenRouterModel => Get("OPENROUTER_MODEL", "qwen/qwen2.5-vl-32b-instruct:free");

    public string ZaiApiKey => Get("ZAI_API_KEY");
    public string ZaiApiBaseUrl => Get("ZAI_API_BASE_URL", "https://api.z.ai/api/paas/v4").TrimEnd('/');
    public string ZaiModel => Get("ZAI_MODEL", "glm-4.6v-flash");

    public string OllamaBaseUrl => Get("OLLAMA_BASE_URL", "http://127.0.0.1:11434").TrimEnd('/');
    public string OllamaModel => Get("OLLAMA_MODEL", "qwen2.5vl:7b");

    public string LayaBaseUrl => Get("LAYA_BASE_URL", Get("LAYA_SERVE_URL", "http://127.0.0.1:8791")).TrimEnd('/');
    public double LayaProbabilityThreshold => double.TryParse(Get("LAYA_PROBABILITY_THRESHOLD", "0.70"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var th)
        ? Math.Clamp(th, 0.05, 0.99) : 0.70;

    public string ModelApiKey => Get("MODEL_API_KEY");
    public string MuseApiBaseUrl => Get("MUSE_API_BASE_URL", "https://api.meta.ai/v1").TrimEnd('/');
    public string MuseModel => Get("MUSE_MODEL", "muse-spark-1.3");

    public int RevitVersion => GetInt("REVIT_VERSION", 2024);
    public string PyRevitRoutesHost => Get("PYREVIT_ROUTES_HOST", "127.0.0.1");
    public int PyRevitRoutesPort => GetInt("PYREVIT_ROUTES_PORT", 48884);
    public string BridgeToken => Get("BEAMFORGE_BRIDGE_TOKEN");
    public string PyRevitDownloadUrl => Get("PYREVIT_DOWNLOAD_URL");
    public string PyRevitPinnedVersion => Get("PYREVIT_PINNED_VERSION");
    public string PyRevitInstallerSha256 => Get("PYREVIT_INSTALLER_SHA256");

    public string FamilyLibraryRepoUrl => Get("FAMILY_LIBRARY_REPO_URL", "https://github.com/NiluBackUp/beam-forge").TrimEnd('/');
    public string FamilyLibraryBranch => Get("FAMILY_LIBRARY_BRANCH", "main");
    public string FamilyManifestPath => ResolveFile(Get("FAMILY_MANIFEST_PATH"), Path.Combine(RootDirectory, "config", "families.json"));
    public string FamilyCacheDir => ResolveDir(Get("FAMILY_CACHE_DIR"), Path.Combine(DataDir, "family-cache"));
    public string RevitLibraryDir => Get("REVIT_LIBRARY_DIR");

    public string UpdateRepoUrl => Get("UPDATE_REPO_URL", "https://github.com/NiluBackUp/beam-forge").TrimEnd('/');
    public string UpdateChannel => Get("UPDATE_CHANNEL", "stable");
    public bool UpdateCheckOnStart => GetBool("UPDATE_CHECK_ON_START", false);

    public string MigrationsDir => Path.Combine(RootDirectory, "migrations");
    public string StructureParametersPath => Path.Combine(RootDirectory, "config", "parameters.structure.json");
    public string LegacyParametersPath => Path.Combine(RootDirectory, "config", "parameters.default.json");
    /// <summary>
    /// Phase 1 Structure source of truth wins at runtime; falls back to legacy parameters.default.json only if absent.
    /// </summary>
    public string DefaultParametersPath => File.Exists(StructureParametersPath) ? StructureParametersPath : LegacyParametersPath;

    public string EnsureBridgeToken()
    {
        var token = BridgeToken;
        if (!string.IsNullOrWhiteSpace(token))
            return token;

        token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        SetValues(new Dictionary<string, string?> { ["BEAMFORGE_BRIDGE_TOKEN"] = token });
        return token;
    }

    public void SetValues(IDictionary<string, string?> updates)
    {
        var existingLines = File.Exists(EnvFilePath)
            ? File.ReadAllLines(EnvFilePath).ToList()
            : File.Exists(Path.Combine(RootDirectory, ".env.example"))
                ? File.ReadAllLines(Path.Combine(RootDirectory, ".env.example")).ToList()
                : [];

        var remaining = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in updates)
        {
            if (kv.Value is not null)
            {
                remaining[kv.Key] = kv.Value;
                _values[kv.Key] = kv.Value;
            }
        }

        for (int i = 0; i < existingLines.Count; i++)
        {
            var trimmed = existingLines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            var eq = trimmed.IndexOf('=');
            if (eq <= 0) continue;

            var key = trimmed[..eq].Trim();
            if (remaining.TryGetValue(key, out var newValue))
            {
                existingLines[i] = $"{key}={FormatEnvValue(newValue)}";
                remaining.Remove(key);
            }
        }

        foreach (var kv in remaining)
        {
            existingLines.Add($"{kv.Key}={FormatEnvValue(kv.Value)}");
        }

        var parent = Path.GetDirectoryName(EnvFilePath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        File.WriteAllLines(EnvFilePath, existingLines);
    }

    public Dictionary<string, object?> GetSafeSettingsSummary() => new()
    {
        ["appEnv"] = AppEnv,
        ["host"] = Host,
        ["port"] = Port,
        ["dataDir"] = DataDir,
        ["dbPath"] = DbPath,
        ["blobDir"] = BlobDir,
        ["hasGeminiApiKey"] = !string.IsNullOrWhiteSpace(GeminiApiKey),
        ["geminiKeyMasked"] = MaskSecret(GeminiApiKey),
        ["geminiModel"] = GeminiModel,
        ["geminiApiBaseUrl"] = GeminiApiBaseUrl,
        ["geminiTimeoutSeconds"] = GeminiTimeoutSeconds,
        ["geminiMaxRetries"] = GeminiMaxRetries,
        ["revitVersion"] = RevitVersion,
        ["pyRevitRoutesHost"] = PyRevitRoutesHost,
        ["pyRevitRoutesPort"] = PyRevitRoutesPort,
        ["hasBridgeToken"] = !string.IsNullOrWhiteSpace(BridgeToken),
        ["familyLibraryRepoUrl"] = FamilyLibraryRepoUrl,
        ["familyLibraryBranch"] = FamilyLibraryBranch,
        ["familyManifestPath"] = FamilyManifestPath,
        ["familyCacheDir"] = FamilyCacheDir,
        ["revitLibraryDir"] = RevitLibraryDir,
        ["updateRepoUrl"] = UpdateRepoUrl,
        ["updateChannel"] = UpdateChannel,
        ["updateCheckOnStart"] = UpdateCheckOnStart
    };

    private static string MaskSecret(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return "";
        if (secret.Length <= 8) return "****";
        return $"{secret[..4]}...{secret[^4..]}";
    }

    private static string FormatEnvValue(string value)
    {
        if (value.Contains(' ') || value.Contains('#'))
            return $"\"{value.Replace("\"", "\\\"")}\"";
        return value;
    }

    private string ResolveDir(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(Path.Combine(RootDirectory, raw));
    }

    private string ResolveFile(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        return Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(Path.Combine(RootDirectory, raw));
    }
}
