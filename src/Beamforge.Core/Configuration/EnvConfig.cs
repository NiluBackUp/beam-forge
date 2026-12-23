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

        // Layer .env.local on top of .env (machine/user overrides, always gitignored)
        var localEnvPath = Path.Combine(Path.GetDirectoryName(EnvFilePath) ?? RootDirectory, ".env.local");
        if (!string.Equals(localEnvPath, EnvFilePath, StringComparison.OrdinalIgnoreCase) && File.Exists(localEnvPath))
        {
            ParseEnvFile(localEnvPath, overwriteExisting: true);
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
    /// <summary>Client workflow rule: true blocks every external AI provider call. Offline rules and local models only.</summary>
    public bool StandaloneMode => GetBool("BEAMFORGE_STANDALONE", false);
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
    public string AiSecondOpinion => Get("AI_SECOND_OPINION", "zai").Trim().ToLowerInvariant();
    public string AiOrchestratorMode => Get("AI_ORCHESTRATOR_MODE", "majority3").Trim().ToLowerInvariant();
    public bool AiAllowNonFreeProviders => GetBool("AI_ALLOW_NON_FREE_PROVIDERS", false);
    public string AiPrivacyMode => Get("AI_PRIVACY_MODE", "standard").Trim().ToLowerInvariant();
    public int AiClassifyMaxTokens => Math.Max(1024, GetInt("AI_CLASSIFY_MAX_TOKENS", 8000));
    public bool AiClassifyCacheEnabled => GetBool("AI_CLASSIFY_CACHE_ENABLED", true);

    public IReadOnlyList<string> AiVoteProviders => ParseList(Get("AI_VOTE_PROVIDERS", "gemini,zai,groq"));
    public IReadOnlyList<string> AiSubstituteChain => ParseList(Get("AI_SUBSTITUTE_CHAIN", "openrouter,cloudflare,sambanova"));
    public IReadOnlyList<string> AiFallbackChain =>
        ParseList(Get("AI_FALLBACK_CHAIN", "gemini,zai,groq,openrouter,cloudflare,sambanova"));

    public string GeminiApiKey => Get("GEMINI_API_KEY");
    public string GeminiModel => Get("GEMINI_MODEL", "gemini-3-flash-preview");
    public string GeminiApiBaseUrl => Get("GEMINI_API_BASE_URL", "https://generativelanguage.googleapis.com").TrimEnd('/');
    public int GeminiTimeoutSeconds => GetInt("GEMINI_TIMEOUT_SECONDS", 120);
    public int GeminiMaxRetries => GetInt("GEMINI_MAX_RETRIES", 3);
    public int GeminiMaxConcurrent => Math.Max(1, GetInt("GEMINI_MAX_CONCURRENT", 2));
    public int GeminiRunDeadlineSeconds => GetInt("GEMINI_RUN_DEADLINE_SECONDS", 300);
    public int GeminiHeartbeatSeconds => GetInt("GEMINI_HEARTBEAT_SECONDS", 2);
    public int GeminiWatchdogTimeoutSeconds => GetInt("GEMINI_WATCHDOG_TIMEOUT_SECONDS", 30);

    public string GroqApiKey => Get("GROQ_API_KEY");
    public string GroqApiBaseUrl => Get("GROQ_API_BASE_URL", "https://api.groq.com/openai/v1").TrimEnd('/');
    public string GroqModel => Get("GROQ_MODEL", "qwen/qwen3.8-27b");
    public string GroqTextModel => Get("GROQ_TEXT_MODEL", "openai/gpt-oss-120b");
    public int GroqMaxConcurrent => Math.Max(1, GetInt("GROQ_MAX_CONCURRENT", 1));

    public string OpenRouterApiKey => Get("OPENROUTER_API_KEY");
    public string OpenRouterApiBaseUrl => Get("OPENROUTER_API_BASE_URL", "https://openrouter.ai/api/v1").TrimEnd('/');
    public string OpenRouterModel => Get("OPENROUTER_MODEL", "auto-free-vision-structured");
    public IReadOnlyList<string> OpenRouterFallbackModels =>
        ParseList(Get("OPENROUTER_FALLBACK_MODELS", "nvidia/nemotron-3.5-super-vl:free,google/gemma-4-26b-a4b-it:free"));
    public int OpenRouterMaxConcurrent => Math.Max(1, GetInt("OPENROUTER_MAX_CONCURRENT", 1));

    public string ZaiApiKey => Get("ZAI_API_KEY");
    public string ZaiApiBaseUrl => Get("ZAI_API_BASE_URL", "https://api.z.ai/api/paas/v4").TrimEnd('/');
    public string ZaiModel => Get("ZAI_MODEL", "glm-4.6v-flash");
    public string ZaiTextModel => Get("ZAI_TEXT_MODEL", "glm-4.7-flash");
    public int ZaiMaxConcurrent => Math.Max(1, GetInt("ZAI_MAX_CONCURRENT", 1));
    public int ZaiVoteDeadlineSeconds => Math.Clamp(GetInt("ZAI_VOTE_DEADLINE_SECONDS", 45), 1, 120);
    public int AiSubstituteDeadlineSeconds => Math.Clamp(GetInt("AI_SUBSTITUTE_DEADLINE_SECONDS", 25), 1, 90);

    public string CloudflareAccountId => Get("CLOUDFLARE_ACCOUNT_ID");
    public string CloudflareApiToken => Get("CLOUDFLARE_API_TOKEN");
    public string CloudflareApiBaseUrl =>
        !string.IsNullOrWhiteSpace(Get("CLOUDFLARE_API_BASE_URL"))
            ? Get("CLOUDFLARE_API_BASE_URL").TrimEnd('/')
            : (!string.IsNullOrWhiteSpace(CloudflareAccountId)
                ? $"https://api.cloudflare.com/client/v4/accounts/{CloudflareAccountId}/ai/v1"
                : "");
    public string CloudflareModel => Get("CLOUDFLARE_MODEL", "@cf/mistralai/mistral-small-3.1-24b-instruct");
    public int CloudflareMaxConcurrent => Math.Max(1, GetInt("CLOUDFLARE_MAX_CONCURRENT", 1));

    public string SambaNovaApiKey => Get("SAMBANOVA_API_KEY");
    public string SambaNovaApiBaseUrl => Get("SAMBANOVA_API_BASE_URL", "https://api.sambanova.ai/v1").TrimEnd('/');
    public string SambaNovaModel => Get("SAMBANOVA_MODEL", "gemma-4-31B-it");
    public int SambaNovaMaxConcurrent => Math.Max(1, GetInt("SAMBANOVA_MAX_CONCURRENT", 1));

    public string OllamaBaseUrl => Get("OLLAMA_BASE_URL", "").TrimEnd('/');
    public string OllamaModel => Get("OLLAMA_MODEL", "qwen3.5:9b");
    public int OllamaMaxConcurrent => Math.Max(1, GetInt("OLLAMA_MAX_CONCURRENT", 1));
    public string LmStudioBaseUrl => Get("LMSTUDIO_BASE_URL", "").TrimEnd('/');
    public string LmStudioModel => Get("LMSTUDIO_MODEL", "qwen3.5:9b");

    public string LayaBaseUrl => Get("LAYA_BASE_URL", Get("LAYA_SERVE_URL", "http://127.0.0.1:8791")).TrimEnd('/');
    public bool LayaOnlyOnTie => GetBool("LAYA_ONLY_ON_TIE", true);
    public double LayaProbabilityThreshold => double.TryParse(Get("LAYA_PROBABILITY_THRESHOLD", "0.75"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var th)
        ? Math.Clamp(th, 0.05, 0.99) : 0.75;

    public int GetDailyBudget(string providerName) => (providerName ?? "").Trim().ToLowerInvariant() switch
    {
        "gemini" => Math.Max(1, GetInt("AI_DAILY_BUDGET_GEMINI", 20)),
        "zai" => Math.Max(1, GetInt("AI_DAILY_BUDGET_ZAI", 1000)),
        "groq" => Math.Max(1, GetInt("AI_DAILY_BUDGET_GROQ", 100)),
        "openrouter" => Math.Max(1, GetInt("AI_DAILY_BUDGET_OPENROUTER", 50)),
        "cloudflare" => Math.Max(1, GetInt("AI_DAILY_BUDGET_CLOUDFLARE", 130)),
        "sambanova" => Math.Max(1, GetInt("AI_DAILY_BUDGET_SAMBANOVA", 20)),
        "ollama" or "lmstudio" => int.MaxValue,
        _ => 20
    };

    /// <summary>Per-provider rolling 60-second request cap. 0 means unlimited.</summary>
    public int GetPerMinuteRate(string providerName)
    {
        var name = (providerName ?? "").Trim().ToLowerInvariant();
        int fallback = name switch
        {
            "gemini" => 10,
            "zai" => 10,
            "groq" => 10,
            "openrouter" => 20,
            "cloudflare" => 30,
            "sambanova" => 20,
            "ollama" or "lmstudio" => 0,
            _ => 10
        };
        return Math.Max(0, GetInt("AI_RPM_" + name.ToUpperInvariant(), fallback));
    }

    public int Get429CooldownSeconds => Math.Clamp(GetInt("AI_429_COOLDOWN_SECONDS", 60), 5, 600);

    public int GetMaxConcurrent(string providerName) => (providerName ?? "").Trim().ToLowerInvariant() switch
    {
        "gemini" => GeminiMaxConcurrent,
        "zai" => ZaiMaxConcurrent,
        "groq" => GroqMaxConcurrent,
        "openrouter" => OpenRouterMaxConcurrent,
        "cloudflare" => CloudflareMaxConcurrent,
        "sambanova" => SambaNovaMaxConcurrent,
        "ollama" => OllamaMaxConcurrent,
        _ => 1
    };

    private static IReadOnlyList<string> ParseList(string raw) =>
        (raw ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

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
    public string SampleFamilyDir => Get("SAMPLE_FAMILY_DIR");
    public string RevitLibraryDir => Get("REVIT_LIBRARY_DIR");
    public bool Phase2Enabled => GetBool("BEAMFORGE_PHASE2_ENABLED", false);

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
        ["aiProvider"] = AiProvider,
        ["aiSecondOpinion"] = AiSecondOpinion,
        ["aiOrchestratorMode"] = AiOrchestratorMode,
        ["aiVoteProviders"] = AiVoteProviders,
        ["aiSubstituteChain"] = AiSubstituteChain,
        ["layaOnlyOnTie"] = LayaOnlyOnTie,
        ["hasZaiApiKey"] = !string.IsNullOrWhiteSpace(ZaiApiKey),
        ["hasGroqApiKey"] = !string.IsNullOrWhiteSpace(GroqApiKey),
        ["hasOpenRouterApiKey"] = !string.IsNullOrWhiteSpace(OpenRouterApiKey),
        ["hasCloudflareToken"] = !string.IsNullOrWhiteSpace(CloudflareApiToken) && !string.IsNullOrWhiteSpace(CloudflareAccountId),
        ["hasSambaNovaApiKey"] = !string.IsNullOrWhiteSpace(SambaNovaApiKey),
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
        ["sampleFamilyDir"] = SampleFamilyDir,
        ["revitLibraryDir"] = RevitLibraryDir,
        ["phase2Enabled"] = Phase2Enabled,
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
