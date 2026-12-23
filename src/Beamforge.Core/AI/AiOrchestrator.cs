using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Configuration;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;

namespace Beamforge.Core.AI;

/// <summary>
/// Capability metadata for every provider in Beamforge's online-only 3-model orchestrator team.
/// Prevents dead/trial/paid providers from sneaking into the free voting chain.
/// </summary>
public sealed record ProviderCaps(
    string Name,
    string Role,               // "primary" | "second-opinion" | "tie-breaker" | "substitute" | "overflow" | "emergency" | "optional-local" | "dormant" | "blocked"
    bool Vision,
    bool StrictJsonSchema,
    bool JsonMode,
    int MaxConcurrent,
    int ApproxDailyRequests,
    string PrivacyLabel,       // "may-train" | "terms-unclear" | "local-private" | "blocked"
    bool FreeTierVerified,
    string Note);

public static class ProviderCapabilityRegistry
{
    public static readonly IReadOnlyDictionary<string, string> BlockedProviders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["cerebras"] = "Blocked: Cerebras has no permanent free tier (30-day $5 card trial only). Set AI_ALLOW_NON_FREE_PROVIDERS=true only for manual trials.",
            ["mistral"] = "Blocked: Mistral free API access was withdrawn in Dec 2026 (requires billing activation).",
            ["github"] = "Blocked: GitHub Models inference API is retired."
        };

    public static bool IsBlockedByFreeOnlyRule(string name, out string reason)
    {
        if (BlockedProviders.TryGetValue((name ?? "").Trim(), out var msg))
        {
            reason = msg;
            return true;
        }
        reason = "";
        return false;
    }

    public static ProviderCaps Get(string name, EnvConfig env) => (name ?? "").Trim().ToLowerInvariant() switch
    {
        "gemini" => new("gemini", "primary", true, true, true,
            env.GeminiMaxConcurrent, env.GetDailyBudget("gemini"),
            "may-train", true, "Google AI Studio free tier (~20 RPD newest Flash); cache & budget strictly."),
        "zai" => new("zai", "second-opinion", true, false, true,
            env.ZaiMaxConcurrent, env.GetDailyBudget("zai"),
            "terms-unclear", true, "Z.ai GLM-4.6V-Flash ($0 permanently, ~1 concurrent, keep payloads <8K tokens, JSON mode + 1 repair)."),
        "groq" => new("groq", "tie-breaker", true, true, true,
            env.GroqMaxConcurrent, env.GetDailyBudget("groq"),
            "terms-unclear", true, "Groq Qwen3.8-27B (Dec 2026 cap: 10 RPM / 100 RPD / 8K TPM / 200K TPD; serialize)."),
        "openrouter" => new("openrouter", "substitute", true, true, true,
            env.OpenRouterMaxConcurrent, env.GetDailyBudget("openrouter"),
            "may-train", true, "OpenRouter :free pool (20 RPM / 50 RPD shared; runtime /models pick)."),
        "cloudflare" => new("cloudflare", "overflow", true, false, true,
            env.CloudflareMaxConcurrent, env.GetDailyBudget("cloudflare"),
            "terms-unclear", true, "Cloudflare Workers AI (10,000 Neurons/day free ≈ 130 vision calls)."),
        "sambanova" => new("sambanova", "emergency", true, false, true,
            env.SambaNovaMaxConcurrent, env.GetDailyBudget("sambanova"),
            "terms-unclear", true, "SambaNova preview free tier (20 RPM / 20 RPD / 200K TPD)."),
        "ollama" => new("ollama", "optional-local", true, true, true,
            env.OllamaMaxConcurrent, int.MaxValue,
            "local-private", true, "Optional offline model (off by default on Arc 130V 16GB laptop; use API team online)."),
        "muse" => new("muse", "dormant", true, true, true,
            1, 0,
            "terms-unclear", false, "Dormant unless explicitly selected with AI_PROVIDER=muse."),
        var blocked when BlockedProviders.TryGetValue(blocked, out var reason) =>
            new(blocked, "blocked", false, false, false, 0, 0, "blocked", false, reason),
        var other =>
            new(other, "unknown", false, false, false, 1, 0, "terms-unclear", false, $"Unknown provider '{other}'.")
    };
}

public sealed class ProviderUsageEntry
{
    public string Provider { get; set; } = "";
    public string DateUtc { get; set; } = "";
    public int Requests { get; set; }
    public int Successes { get; set; }
    public int RateLimited429 { get; set; }
    public int SchemaVoids { get; set; }
    public int Errors { get; set; }
    public long TotalLatencyMs { get; set; }
    public string LastStatus { get; set; } = "unknown"; // "ok" | "429" | "timeout" | "error" | "disabled" | "unknown"
    public string LastCheckedUtc { get; set; } = "";
    public string LastError { get; set; } = "";
    public long LastLatencyMs { get; set; }
}

/// <summary>
/// Thread-safe daily UTC quota/budget tracker persisted to DataDir/training/provider-usage.json.
/// Protects scarce free-tier budgets (especially Gemini newest Flash ~20 RPD & Groq 100 RPD).
/// </summary>
public sealed class ProviderUsageTracker
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private Dictionary<string, ProviderUsageEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ThrottleState> _throttle = new(StringComparer.OrdinalIgnoreCase);

    private sealed class ThrottleState
    {
        public int InFlight;
        public List<DateTimeOffset> Starts { get; } = [];
    }

    public ProviderUsageTracker(string dataDir)
    {
        var dir = Path.Combine(dataDir, "training");
        Directory.CreateDirectory(dir);
        _filePath = Path.Combine(dir, "provider-usage.json");
        Load();
    }

    private static string TodayUtc() => DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");

    public bool HasBudget(string provider, int dailyLimit)
    {
        if (dailyLimit <= 0) return false;
        if (dailyLimit == int.MaxValue) return true;
        return GetUsedToday(provider) < dailyLimit;
    }

    /// <summary>
    /// Atomically reserves one request slot for a provider: enforces the daily UTC budget
    /// (counting in-flight calls so parallel teams cannot overshoot) and a rolling 60-second
    /// request-per-minute cap. Call <see cref="Record"/> after the call completes.
    /// </summary>
    public bool TryReserve(string provider, int dailyLimit, int perMinuteLimit, out string reason)
    {
        reason = "";
        lock (_lock)
        {
            var today = TodayUtc();
            if (!_entries.TryGetValue(provider, out var e) || e.DateUtc != today)
            {
                e = new ProviderUsageEntry { Provider = provider, DateUtc = today };
                _entries[provider] = e;
            }
            if (!_throttle.TryGetValue(provider, out var st))
            {
                st = new ThrottleState();
                _throttle[provider] = st;
            }

            var now = DateTimeOffset.UtcNow;
            var cutoff = now.AddSeconds(-60);
            st.Starts.RemoveAll(t => t < cutoff);

            if (dailyLimit <= 0)
            {
                reason = "Daily budget is 0 (provider disabled).";
                return false;
            }
            if (dailyLimit != int.MaxValue && e.Requests + st.InFlight >= dailyLimit)
            {
                reason = $"Daily budget reached ({dailyLimit}/day).";
                return false;
            }
            if (perMinuteLimit > 0 && perMinuteLimit != int.MaxValue && st.Starts.Count >= perMinuteLimit)
            {
                var waitSec = Math.Max(1, (int)Math.Ceiling((st.Starts[0].AddSeconds(60) - now).TotalSeconds));
                reason = $"Rate limit reached ({perMinuteLimit}/min); retry in {waitSec}s.";
                return false;
            }

            st.Starts.Add(now);
            st.InFlight++;
            return true;
        }
    }

    public int GetUsedToday(string provider)
    {
        lock (_lock)
        {
            var today = TodayUtc();
            return _entries.TryGetValue(provider, out var e) && e.DateUtc == today ? e.Requests : 0;
        }
    }

    public ProviderUsageEntry? GetEntry(string provider)
    {
        lock (_lock)
        {
            var today = TodayUtc();
            return _entries.TryGetValue(provider, out var e) && e.DateUtc == today ? e : null;
        }
    }

    public void Record(string provider, bool ok, long latencyMs, bool is429 = false, bool isSchemaVoid = false, bool isTimeout = false, string? lastError = null, bool isDisabled = false)
    {
        lock (_lock)
        {
            var today = TodayUtc();
            if (!_entries.TryGetValue(provider, out var e) || e.DateUtc != today)
            {
                e = new ProviderUsageEntry { Provider = provider, DateUtc = today };
                _entries[provider] = e;
            }
            if (_throttle.TryGetValue(provider, out var st) && st.InFlight > 0)
                st.InFlight--;
            e.Requests++;
            if (ok) e.Successes++;
            else e.Errors++;
            if (is429) e.RateLimited429++;
            if (isSchemaVoid) e.SchemaVoids++;
            e.TotalLatencyMs += Math.Max(0, latencyMs);
            e.LastLatencyMs = Math.Max(0, latencyMs);
            e.LastCheckedUtc = DateTimeOffset.UtcNow.ToString("O");
            e.LastStatus = ok ? "ok" : (isDisabled ? "disabled" : (is429 ? "429" : (isTimeout ? "timeout" : "error")));
            e.LastError = ok ? "" : HttpGeminiClient.Truncate(lastError ?? "", 180);
            Save();
        }
    }

    public List<ProviderUsageEntry> SnapshotToday()
    {
        lock (_lock)
        {
            var today = TodayUtc();
            return _entries.Values
                .Where(e => e.DateUtc == today)
                .OrderBy(e => e.Provider, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var list = JsonSerializer.Deserialize<List<ProviderUsageEntry>>(File.ReadAllText(_filePath), JsonDefaults.Options);
            if (list is null) return;
            var today = TodayUtc();
            _entries = list
                .Where(e => !string.IsNullOrWhiteSpace(e.Provider) && e.DateUtc == today)
                .ToDictionary(e => e.Provider, StringComparer.OrdinalIgnoreCase);
        }
        catch { /* corrupt usage file resets cleanly for the day */ }
    }

    private void Save()
    {
        try
        {
            var list = _entries.Values.ToList();
            File.WriteAllText(_filePath, JsonSerializer.Serialize(list, JsonDefaults.Options));
        }
        catch { /* non-fatal */ }
    }
}

/// <summary>
/// Runtime catalogue selector for OpenRouter :free vision models (catalogue rotates weekly).
/// Checks GET /models once per hour and picks a :free vision model preferring structured_outputs.
/// </summary>
public sealed class OpenRouterCataloguePicker
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly IReadOnlyList<string> _fallbacks;
    private string? _cachedModel;
    private DateTimeOffset _expiresUtc = DateTimeOffset.MinValue;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failedCooldown = new(StringComparer.OrdinalIgnoreCase);

    public OpenRouterCataloguePicker(EnvConfig env, HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
        _baseUrl = env.OpenRouterApiBaseUrl.TrimEnd('/');
        _fallbacks = env.OpenRouterFallbackModels;
    }

    public void MarkFailed(string modelId, TimeSpan? cooldown = null)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return;
        _failedCooldown[modelId] = DateTimeOffset.UtcNow.Add(cooldown ?? TimeSpan.FromMinutes(30));
        if (string.Equals(_cachedModel, modelId, StringComparison.OrdinalIgnoreCase))
        {
            _cachedModel = null;
            _expiresUtc = DateTimeOffset.MinValue;
        }
    }

    private bool IsCoolingDown(string modelId) =>
        _failedCooldown.TryGetValue(modelId, out var until) && DateTimeOffset.UtcNow < until;

    public async Task<string> ResolveModelAsync(string configuredModel, CancellationToken ct = default)
    {
        if (!string.Equals(configuredModel, "auto-free-vision-structured", StringComparison.OrdinalIgnoreCase))
            return configuredModel;

        if (!string.IsNullOrWhiteSpace(_cachedModel) && DateTimeOffset.UtcNow < _expiresUtc && !IsCoolingDown(_cachedModel))
            return _cachedModel;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var resp = await _http.GetAsync($"{_baseUrl}/models", cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                var data = (JsonNode.Parse(body) as JsonObject)?["data"] as JsonArray;
                string? bestStructured = null;
                string? bestVision = null;
                if (data is not null)
                {
                    foreach (var item in data.OfType<JsonObject>())
                    {
                        var id = item["id"]?.GetValue<string>() ?? "";
                        if (!id.EndsWith(":free", StringComparison.OrdinalIgnoreCase)) continue;
                        if (IsCoolingDown(id)) continue;
                        var inputMods = (item["architecture"]?["input_modalities"] as JsonArray)?
                            .Select(m => m?.GetValue<string>()?.ToLowerInvariant() ?? "").ToList() ?? [];
                        var modality = item["architecture"]?["modality"]?.GetValue<string>()?.ToLowerInvariant() ?? "";
                        bool hasVision = inputMods.Contains("image") || modality.Contains("image");
                        if (!hasVision) continue;

                        var supported = (item["supported_parameters"] as JsonArray)?
                            .Select(p => p?.GetValue<string>()?.ToLowerInvariant() ?? "").ToList() ?? [];
                        if (supported.Contains("structured_outputs"))
                        {
                            bestStructured ??= id;
                            if (id.Contains("nemotron", StringComparison.OrdinalIgnoreCase) ||
                                id.Contains("qwen", StringComparison.OrdinalIgnoreCase) ||
                                id.Contains("gemma", StringComparison.OrdinalIgnoreCase))
                            {
                                bestStructured = id;
                                break;
                            }
                        }
                        bestVision ??= id;
                    }
                }
                var picked = bestStructured ?? bestVision;
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    _cachedModel = picked;
                    _expiresUtc = DateTimeOffset.UtcNow.AddHours(1);
                    return picked;
                }
            }
        }
        catch { /* fall back to curated list */ }

        return _fallbacks.FirstOrDefault(m => !IsCoolingDown(m))
            ?? _fallbacks.FirstOrDefault()
            ?? "google/gemma-4-26b-a4b-it:free";
    }
}

public sealed record OrchestratorSlotEvent(
    DateTimeOffset TimestampUtc,
    string SlotProvider,
    string ActualProvider,
    string Status,     // "ok" | "substituted" | "skipped-unconfigured" | "skipped-budget" | "disabled-session" | "failed"
    string Reason,
    long LatencyMs);

public sealed record ElementVoteProvenance(
    string ElementId,
    string Category,   // "wall" | "opening"
    string WinningCode,
    string Resolution, // "majority-3" | "majority-2" | "unanimous-2" | "single-vote" | "laya-tiebreak" | "selector-required"
    Dictionary<string, string> VotesByProvider,
    double? LayaProbability,
    int Margin = 0,
    string WinningProvider = "",
    long WinningLatencyMs = 0,
    bool CacheHit = false);

public sealed record OrchestratorVoteReport(
    string OrchestratorMode,
    bool CacheHit,
    string CacheKey,
    List<SemanticClassificationResult> ProviderResults,
    List<SemanticWallClassification> SettledWalls,
    List<SemanticOpeningClassification> SettledOpenings,
    List<ElementVoteProvenance> Provenance,
    List<SelectorPromptItem> SelectorItems,
    List<OrchestratorSlotEvent> SlotEvents,
    int LayaCallsMade,
    int LayaCallsSavedByMajority,
    List<string> PrivacyNotices,
    List<string> Logs,
    List<string>? HallucinatedIdsDropped = null,
    string? ReportPath = null,
    double AgreementRate = 0.0,
    long TotalLatencyMs = 0,
    Dictionary<string, string>? ProviderVoteTypes = null)
{
    public bool CanAutoApprove => SelectorItems.Count == 0;
}

public sealed record OrchestratorPlanSummary(
    string Mode,
    bool OnlineOnlyDefault,
    bool LayaOnlyOnTie,
    double LayaThreshold,
    bool ClassifyCacheEnabled,
    int MaxClassifyTokens,
    string PrivacyMode,
    List<object> VotingSlots,
    List<object> SubstituteSlots,
    List<object> BlockedProviders,
    List<string> PrivacyNotices);

/// <summary>
/// Online-only 3-model AI Orchestrator Team (Gemini Flash + Z.ai GLM-4.6V-Flash + Groq Qwen3.8-27B,
/// with OpenRouter / Cloudflare / SambaNova automatic substitution and Laya demoted to tie-breaker only).
/// Deterministic CV owns ALL coordinates — voters classify locked candidate IDs only.
/// </summary>
public sealed class AiOrchestratorTeam
{
    public delegate Task<SemanticClassificationResult> ClassifyFn(
        string providerName,
        byte[] imageBytes,
        string mimeType,
        CandidatePlanGeometry cv,
        string floorName,
        JsonObject defaults,
        CancellationToken ct);

    private readonly EnvConfig _env;
    private readonly ProviderUsageTracker _usage;
    private readonly LayaDecisionGate _laya;
    private readonly HttpClient _http;
    private readonly ClassifyFn? _customClassifier;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _semaphores = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _sessionDisabled = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _cacheDir;
    private readonly OpenRouterCataloguePicker _openRouterPicker;

    public AiOrchestratorTeam(
        EnvConfig env,
        ProviderUsageTracker? usage = null,
        LayaDecisionGate? laya = null,
        HttpClient? httpClient = null,
        ClassifyFn? customClassifier = null)
    {
        _env = env;
        _http = httpClient ?? new HttpClient();
        _usage = usage ?? new ProviderUsageTracker(env.DataDir);
        _laya = laya ?? new LayaDecisionGate(env, _http);
        _customClassifier = customClassifier;
        _openRouterPicker = new OpenRouterCataloguePicker(env, _http);
        _cacheDir = Path.Combine(env.DataDir, "cache", "classify-cache");
        Directory.CreateDirectory(_cacheDir);
    }

    public ProviderUsageTracker Usage => _usage;

    public Task<string> ResolveOpenRouterModelAsync(CancellationToken ct = default) =>
        _openRouterPicker.ResolveModelAsync(_env.OpenRouterModel, ct);

    public void MarkOpenRouterModelFailed(string modelId) =>
        _openRouterPicker.MarkFailed(modelId);

    /// <summary>Dry-run inspection of team roster, budgets, concurrency, and privacy labels (zero API cost).</summary>
    public OrchestratorPlanSummary BuildPlanSummary()
    {
        var voting = _env.AiVoteProviders.Select(p => FormatSlot(p)).ToList();
        var subs = _env.AiSubstituteChain.Select(p => FormatSlot(p)).ToList();
        var blocked = ProviderCapabilityRegistry.BlockedProviders
            .Select(kv => (object)new { name = kv.Key, blocked = !_env.AiAllowNonFreeProviders, reason = kv.Value })
            .ToList();
        var notices = _env.AiVoteProviders
            .Concat(_env.AiSubstituteChain)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => AiProviderFactory.IsProviderConfigured(p, _env))
            .Select(p => ProviderCapabilityRegistry.Get(p, _env))
            .Where(c => c.PrivacyLabel != "local-private")
            .Select(c => $"{c.Name}: {c.PrivacyLabel} ({c.Note})")
            .ToList();

        if (_env.GeminiModel.Contains("flash-lite", StringComparison.OrdinalIgnoreCase))
        {
            notices.Insert(0,
                $"WARNING: GEMINI_MODEL='{_env.GeminiModel}' is Flash-Lite; prefer full Flash 'gemini-3-flash-preview' with AI_DAILY_BUDGET_GEMINI=20 for better accuracy.");
        }

        return new OrchestratorPlanSummary(
            _env.AiOrchestratorMode,
            OnlineOnlyDefault: !_env.AiVoteProviders.Contains("ollama", StringComparer.OrdinalIgnoreCase),
            _env.LayaOnlyOnTie,
            _env.LayaProbabilityThreshold,
            _env.AiClassifyCacheEnabled,
            _env.AiClassifyMaxTokens,
            _env.AiPrivacyMode,
            voting,
            subs,
            blocked,
            notices);
    }

    private object FormatSlot(string name)
    {
        var caps = ProviderCapabilityRegistry.Get(name, _env);
        var used = _usage.GetUsedToday(name);
        var configured = AiProviderFactory.IsProviderConfigured(name, _env);
        var disabled = _sessionDisabled.TryGetValue(name, out var dReason);
        return new
        {
            name = caps.Name,
            role = caps.Role,
            configured,
            disabledThisSession = disabled,
            disabledReason = disabled ? dReason : null,
            vision = caps.Vision,
            strictJsonSchema = caps.StrictJsonSchema,
            maxConcurrent = caps.MaxConcurrent,
            dailyBudget = caps.ApproxDailyRequests == int.MaxValue ? -1 : caps.ApproxDailyRequests,
            usedToday = used,
            remainingToday = caps.ApproxDailyRequests == int.MaxValue ? -1 : Math.Max(0, caps.ApproxDailyRequests - used),
            privacyLabel = caps.PrivacyLabel,
            freeTierVerified = caps.FreeTierVerified
        };
    }

    public async Task<OrchestratorVoteReport> ClassifyWithTeamAsync(
        byte[] imageBytes,
        string mimeType,
        CandidatePlanGeometry cv,
        string floorName,
        JsonObject defaults,
        CancellationToken ct = default)
    {
        var runSw = System.Diagnostics.Stopwatch.StartNew();
        var logs = new List<string>();
        var slotEvents = new List<OrchestratorSlotEvent>();
        if (_env.GeminiModel.Contains("flash-lite", StringComparison.OrdinalIgnoreCase))
            logs.Add($"WARNING: GEMINI_MODEL='{_env.GeminiModel}' is Flash-Lite; recommend GEMINI_MODEL=gemini-3-flash-preview + AI_DAILY_BUDGET_GEMINI=20.");

        var cacheKey = ComputeCacheKey(imageBytes, cv, floorName);
        var cacheFile = Path.Combine(_cacheDir, cacheKey + ".json");

        // Standalone client-workflow rule: no external AI provider call and no external-AI cache reuse.
        // Offline deterministic geometry rules and local models remain available to the caller.
        if (_env.StandaloneMode)
        {
            logs.Add("Standalone mode (BEAMFORGE_STANDALONE=true): external AI providers blocked; offline rules and local models only.");
            return new OrchestratorVoteReport(
                _env.AiOrchestratorMode, false, cacheKey, [], [], [], [], [], slotEvents, 0, 0, [], logs);
        }

        if (_env.AiClassifyCacheEnabled && File.Exists(cacheFile))
        {
            try
            {
                var cached = JsonSerializer.Deserialize<OrchestratorVoteReport>(File.ReadAllText(cacheFile), JsonDefaults.Options);
                if (cached is not null)
                {
                    logs.Add($"Cache HIT ({cacheKey[..12]}): 0 API calls spent (protects Gemini ~20 RPD).");
                    var cachedProv = cached.Provenance.Select(p => p with { CacheHit = true }).ToList();
                    return cached with { CacheHit = true, Provenance = cachedProv, TotalLatencyMs = 0, Logs = logs.Concat(cached.Logs).ToList() };
                }
            }
            catch { /* ignore corrupt cache */ }
        }

        // Determine active voter list based on orchestrator mode
        var configuredVoters = (_env.AiOrchestratorMode == "single"
                ? [_env.AiProvider]
                : _env.AiVoteProviders)
            .Where(p => _customClassifier is not null || AiProviderFactory.IsProviderConfigured(p, _env))
            .Where(p => _env.AiAllowNonFreeProviders || !ProviderCapabilityRegistry.IsBlockedByFreeOnlyRule(p, out _))
            .ToList();

        var reservedSubs = new ConcurrentQueue<string>(
            _env.AiSubstituteChain
                .Where(s => !configuredVoters.Contains(s, StringComparer.OrdinalIgnoreCase))
                .Where(s => _customClassifier is not null || AiProviderFactory.IsProviderConfigured(s, _env))
                .Where(s => _env.AiAllowNonFreeProviders || !ProviderCapabilityRegistry.IsBlockedByFreeOnlyRule(s, out _)));

        if (configuredVoters.Count == 0)
        {
            logs.Add("No configured online AI voters found. Add GEMINI_API_KEY / ZAI_API_KEY / GROQ_API_KEY in .env or .env.local.");
            return new OrchestratorVoteReport(
                _env.AiOrchestratorMode, false, cacheKey, [], [], [], [], [], slotEvents, 0, 0, [], logs);
        }

        // Routing policy:
        // 1. Gemini + Groq run in parallel first (fast primary pair).
        // 2. Z.ai runs ONLY as a serial tie-breaker (hard deadline 45s, late/429 void).
        // 3. Substitutes run strictly in order: OpenRouter -> Cloudflare -> SambaNova.
        var rawResults = new List<SemanticClassificationResult>();
        bool useTieBreakRouting =
            _env.AiOrchestratorMode != "single" &&
            configuredVoters.Contains("zai", StringComparer.OrdinalIgnoreCase) &&
            configuredVoters.Any(p => p.Equals("gemini", StringComparison.OrdinalIgnoreCase)) &&
            configuredVoters.Any(p => p.Equals("groq", StringComparison.OrdinalIgnoreCase));

        if (useTieBreakRouting)
        {
            var fastPrimaries = configuredVoters
                .Where(p => !p.Equals("zai", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var fastTasks = fastPrimaries.Select(voter =>
                RunSlotWithSubstitutionAsync(voter, reservedSubs, imageBytes, mimeType, cv, floorName, defaults, slotEvents, ct, deadlineOverrideSec: null)).ToArray();
            rawResults.AddRange((await Task.WhenAll(fastTasks)).Where(r => r is not null).Select(r => r!));

            bool needZaiTieBreak = rawResults.Count < 2 || HasAnyDisagreement(cv, rawResults);
            if (!needZaiTieBreak)
            {
                lock (slotEvents)
                    slotEvents.Add(new(DateTimeOffset.UtcNow, "zai", "zai", "skipped-unanimous",
                        "Primary pair agreed 100%; Z.ai tie-break skipped.", 0));
            }
            else
            {
                // Run Z.ai serially with hard deadline (default 45s); on late/429/void substitute OpenRouter -> Cloudflare -> SambaNova
                var tbRes = await RunSlotWithSubstitutionAsync(
                    "zai", reservedSubs, imageBytes, mimeType, cv, floorName, defaults, slotEvents, ct,
                    deadlineOverrideSec: _env.ZaiVoteDeadlineSeconds);
                if (tbRes is not null) rawResults.Add(tbRes);
            }
        }
        else
        {
            var slotTasks = configuredVoters.Select(voter =>
                RunSlotWithSubstitutionAsync(voter, reservedSubs, imageBytes, mimeType, cv, floorName, defaults, slotEvents, ct,
                    deadlineOverrideSec: voter.Equals("zai", StringComparison.OrdinalIgnoreCase) ? _env.ZaiVoteDeadlineSeconds : null)).ToArray();
            rawResults.AddRange((await Task.WhenAll(slotTasks)).Where(r => r is not null).Select(r => r!));
        }

        // Hard anti-hallucination guard: drop & log ANY candidate ID not in the locked CV set!
        var validWallIds = cv.Walls.Select(w => w.CandidateId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var validOpIds = cv.Openings.Select(o => o.CandidateId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hallucinatedDropped = new List<string>();
        var results = new List<SemanticClassificationResult>();
        foreach (var rr in rawResults)
        {
            var badWalls = rr.Walls.Where(w => !validWallIds.Contains(w.CandidateId)).Select(w => $"{rr.Provider}:wall:{w.CandidateId}").ToList();
            var badOps = rr.Openings.Where(o => !validOpIds.Contains(o.CandidateId)).Select(o => $"{rr.Provider}:opening:{o.CandidateId}").ToList();
            hallucinatedDropped.AddRange(badWalls);
            hallucinatedDropped.AddRange(badOps);
            results.Add(rr with
            {
                Walls = rr.Walls.Where(w => validWallIds.Contains(w.CandidateId)).ToList(),
                Openings = rr.Openings.Where(o => validOpIds.Contains(o.CandidateId)).ToList()
            });
        }
        if (hallucinatedDropped.Count > 0)
            logs.Add($"Dropped {hallucinatedDropped.Count} hallucinated ID(s): {string.Join(", ", hallucinatedDropped.Take(12))}");

        var latencyByProvider = slotEvents
            .Where(e => e.Status is "ok" or "substituted")
            .GroupBy(e => e.ActualProvider, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().LatencyMs, StringComparer.OrdinalIgnoreCase);

        // Majority-3 tally for walls & openings (Laya ONLY called on ties / single-vote / low-confidence!)
        var settledWalls = new List<SemanticWallClassification>();
        var settledOpenings = new List<SemanticOpeningClassification>();
        var provenance = new List<ElementVoteProvenance>();
        var selectorItems = new List<SelectorPromptItem>();
        int layaCalls = 0;
        int layaSaved = 0;

        foreach (var cw in cv.Walls)
        {
            static string CanonicalWallVote(SemanticWallClassification w)
            {
                var code = (w.BfCode ?? "").Trim().ToUpperInvariant();
                if (code == "W1") return "W1(external)";
                if (code == "W2") return "W2(internal)";
                var kind = (w.Kind ?? "").Trim().ToLowerInvariant();
                return kind == "external" ? "W1(external)" : "W2(internal)";
            }

            var votes = results
                .Select(r => (r.Provider, W: r.Walls.FirstOrDefault(x => x.CandidateId.Equals(cw.CandidateId, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.W is not null)
                .ToList();
            var voteMap = votes.ToDictionary(v => v.Provider, v => CanonicalWallVote(v.W!), StringComparer.OrdinalIgnoreCase);
            var groups = votes
                .GroupBy(v => CanonicalWallVote(v.W!), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Average(x => x.W!.Confidence))
                .ToList();

            if (groups.Count == 0) continue;
            var top = groups[0];
            int secondCnt = groups.Count > 1 ? groups[1].Count() : 0;
            int margin = top.Count() - secondCnt;
            bool clearMajority = top.Count() >= 2 && (groups.Count == 1 || top.Count() > secondCnt);

            if (clearMajority && _env.LayaOnlyOnTie)
            {
                var winEntry = top.OrderByDescending(x => x.W!.Confidence).First();
                var winLat = latencyByProvider.GetValueOrDefault(winEntry.Provider, 0);
                settledWalls.Add(winEntry.W!);
                provenance.Add(new(cw.CandidateId, "wall", top.Key,
                    top.Count() >= 3 ? "majority-3" : (votes.Count == 2 ? "unanimous-2" : "majority-2"),
                    voteMap, null, margin, winEntry.Provider, winLat, false));
                layaSaved++;
                continue;
            }

            // Tie or single-vote -> consult Laya tie-breaker (graceful skip if offline)
            var options = groups.Select(g => g.Key).ToList();
            var layaFeat = new JsonObject
            {
                ["elementId"] = cw.CandidateId,
                ["category"] = "wall",
                ["thicknessIn"] = cw.ThicknessIn,
                ["cvSuggest"] = cw.SuggestedKind,
                ["voteCount"] = votes.Count
            };
            layaCalls++;
            var layaDec = await _laya.DecideAsync($"wallClass:{cw.CandidateId}", layaFeat, options, ct);
            if (layaDec.Available && !layaDec.NeedsUserSelection && !string.IsNullOrWhiteSpace(layaDec.Choice))
            {
                var chosenEntry = votes.FirstOrDefault(v => $"{v.W!.BfCode}({v.W.Kind})".Equals(layaDec.Choice, StringComparison.OrdinalIgnoreCase));
                var chosen = chosenEntry.W ?? top.First().W!;
                settledWalls.Add(chosen);
                provenance.Add(new(cw.CandidateId, "wall", layaDec.Choice!, "laya-tiebreak", voteMap, layaDec.Probability, margin, "laya", 0, false));
            }
            else if (clearMajority)
            {
                var winEntry = top.OrderByDescending(x => x.W!.Confidence).First();
                settledWalls.Add(winEntry.W!);
                provenance.Add(new(cw.CandidateId, "wall", top.Key, "majority-2", voteMap, layaDec.Available ? layaDec.Probability : null, margin, winEntry.Provider, latencyByProvider.GetValueOrDefault(winEntry.Provider, 0), false));
            }
            else
            {
                var reason = layaDec.Available
                    ? $"Tie/low Laya confidence ({layaDec.Probability:0.00} < {_env.LayaProbabilityThreshold:0.00}): " +
                      string.Join(", ", voteMap.Select(kv => $"{kv.Key}={kv.Value}"))
                    : $"Tie across online team (Laya offline): " +
                      string.Join(", ", voteMap.Select(kv => $"{kv.Key}={kv.Value}"));
                selectorItems.Add(new SelectorPromptItem(cw.CandidateId, "wallClass",
                    layaDec.Available ? "laya_low_confidence" : "provider_disagreement",
                    options, layaDec.Available ? layaDec.Probability : null, reason));
                provenance.Add(new(cw.CandidateId, "wall", top.Key, "selector-required", voteMap, layaDec.Available ? layaDec.Probability : null, margin, "", 0, false));
            }
        }

        foreach (var co in cv.Openings)
        {
            var votes = results
                .Select(r => (r.Provider, O: r.Openings.FirstOrDefault(x => x.CandidateId.Equals(co.CandidateId, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.O is not null)
                .ToList();
            var voteMap = votes.ToDictionary(v => v.Provider, v => v.O!.BfCode.ToUpperInvariant(), StringComparer.OrdinalIgnoreCase);
            var groups = votes
                .GroupBy(v => v.O!.BfCode.ToUpperInvariant(), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Average(x => x.O!.Confidence))
                .ToList();

            if (groups.Count == 0) continue;
            var top = groups[0];
            int secondCnt = groups.Count > 1 ? groups[1].Count() : 0;
            int margin = top.Count() - secondCnt;
            bool clearMajority = top.Count() >= 2 && (groups.Count == 1 || top.Count() > secondCnt);

            if (clearMajority && _env.LayaOnlyOnTie)
            {
                var winEntry = top.OrderByDescending(x => x.O!.Confidence).First();
                var winLat = latencyByProvider.GetValueOrDefault(winEntry.Provider, 0);
                settledOpenings.Add(winEntry.O!);
                provenance.Add(new(co.CandidateId, "opening", top.Key,
                    top.Count() >= 3 ? "majority-3" : (votes.Count == 2 ? "unanimous-2" : "majority-2"),
                    voteMap, null, margin, winEntry.Provider, winLat, false));
                layaSaved++;
                continue;
            }

            var options = groups.Select(g => g.Key).ToList();
            var layaFeat = new JsonObject
            {
                ["elementId"] = co.CandidateId,
                ["category"] = "opening",
                ["kind"] = co.Kind,
                ["widthIn"] = co.WidthIn,
                ["voteCount"] = votes.Count
            };
            layaCalls++;
            var layaDec = await _laya.DecideAsync($"openingCode:{co.CandidateId}", layaFeat, options, ct);
            if (layaDec.Available && !layaDec.NeedsUserSelection && !string.IsNullOrWhiteSpace(layaDec.Choice))
            {
                var chosen = votes.FirstOrDefault(v => v.O!.BfCode.Equals(layaDec.Choice, StringComparison.OrdinalIgnoreCase)).O
                             ?? top.First().O!;
                settledOpenings.Add(chosen);
                provenance.Add(new(co.CandidateId, "opening", layaDec.Choice!, "laya-tiebreak", voteMap, layaDec.Probability, margin, "laya", 0, false));
            }
            else if (clearMajority)
            {
                var winEntry = top.OrderByDescending(x => x.O!.Confidence).First();
                settledOpenings.Add(winEntry.O!);
                provenance.Add(new(co.CandidateId, "opening", top.Key, "majority-2", voteMap, layaDec.Available ? layaDec.Probability : null, margin, winEntry.Provider, latencyByProvider.GetValueOrDefault(winEntry.Provider, 0), false));
            }
            else
            {
                var reason = layaDec.Available
                    ? $"Tie/low Laya confidence ({layaDec.Probability:0.00} < {_env.LayaProbabilityThreshold:0.00}): " +
                      string.Join(", ", voteMap.Select(kv => $"{kv.Key}={kv.Value}"))
                    : $"Tie across online team (Laya offline): " +
                      string.Join(", ", voteMap.Select(kv => $"{kv.Key}={kv.Value}"));
                selectorItems.Add(new SelectorPromptItem(co.CandidateId, "openingCode",
                    layaDec.Available ? "laya_low_confidence" : "provider_disagreement",
                    options, layaDec.Available ? layaDec.Probability : null, reason));
                provenance.Add(new(co.CandidateId, "opening", top.Key, "selector-required", voteMap, layaDec.Available ? layaDec.Probability : null, margin, "", 0, false));
            }
        }

        // Log selector ambiguities straight into active-learning queue
        if (selectorItems.Count > 0)
        {
            var gateReport = new LayaGateReport(false, true, "Orchestrator voting report", [], selectorItems, logs);
            int queued = LearningLoopExporter.LogActiveLearningFromGateReport(_env.DataDir, floorName, gateReport);
            if (queued > 0) logs.Add($"Queued {queued} tie/disagreement item(s) into active-learning-queue.jsonl.");
        }

        var privacy = results
            .Select(r => ProviderCapabilityRegistry.Get(r.Provider, _env))
            .DistinctBy(c => c.Name)
            .Select(c => $"{c.Name}: {c.PrivacyLabel}")
            .ToList();

        runSw.Stop();
        double agreementRate = provenance.Count > 0
            ? Math.Round(provenance.Count(p => p.Resolution is "majority-3" or "majority-2" or "unanimous-2") / (double)provenance.Count, 4)
            : 0.0;

        logs.Add($"Team voted with [{string.Join(", ", results.Select(r => r.Provider))}]; " +
                 $"settled={settledWalls.Count} walls / {settledOpenings.Count} openings; " +
                 $"agreement={agreementRate:P0}; layaSaved={layaSaved}, layaCalls={layaCalls}, selectors={selectorItems.Count}, droppedHallucinated={hallucinatedDropped.Count}.");

        // Persist structured vote report JSON per run under DataDir/logs/
        var reportDir = Path.Combine(_env.DataDir, "logs");
        Directory.CreateDirectory(reportDir);
        var safeFloor = new string(floorName.Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-').ToArray()).Trim('-');
        if (string.IsNullOrEmpty(safeFloor)) safeFloor = "floor";
        var reportPath = Path.Combine(reportDir, $"vote-report-{safeFloor}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json");

        var providerVoteTypes = results
            .GroupBy(r => r.Provider, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().VoteType ?? "vision", StringComparer.OrdinalIgnoreCase);

        var report = new OrchestratorVoteReport(
            _env.AiOrchestratorMode, false, cacheKey, results, settledWalls, settledOpenings,
            provenance, selectorItems, slotEvents, layaCalls, layaSaved, privacy, logs,
            hallucinatedDropped, reportPath, agreementRate, runSw.ElapsedMilliseconds, providerVoteTypes);

        try { File.WriteAllText(reportPath, JsonSerializer.Serialize(report, JsonDefaults.Options)); } catch { }

        if (_env.AiClassifyCacheEnabled && results.Count > 0)
        {
            try
            {
                File.WriteAllText(cacheFile, JsonSerializer.Serialize(report, JsonDefaults.Options));
            }
            catch { /* non-fatal cache write */ }
        }
        return report;
    }

    public static FloorExtraction ApplyTeamReportToLockedGeometry(
        CandidatePlanGeometry cv,
        OrchestratorVoteReport report,
        double wallHeightFt = 10.0)
    {
        var first = report.ProviderResults.FirstOrDefault();
        var merged = new SemanticClassificationResult(
            Provider: "orchestrator-" + report.OrchestratorMode,
            Model: string.Join("+", report.ProviderResults.Select(r => $"{r.Provider}:{r.Model}")),
            ConstructionSystem: first?.ConstructionSystem ?? "masonry-concrete",
            WallNotes: first?.WallNotes ?? [],
            Walls: report.SettledWalls,
            Openings: report.SettledOpenings,
            Rooms: first?.Rooms ?? [],
            InferredBeams: first?.InferredBeams ?? [],
            Warnings: report.Logs);
        return SemanticClassificationLayer.ApplyToLockedGeometry(cv, merged, wallHeightFt);
    }

    public static List<string> ListLatestVoteReports(string dataDir, int limit = 10)
    {
        var dir = Path.Combine(dataDir, "logs");
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "vote-report-*.json")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(Math.Max(1, limit))
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .ToList();
    }

    private static bool HasAnyDisagreement(CandidatePlanGeometry cv, IReadOnlyList<SemanticClassificationResult> results)
    {
        if (results.Count < 2) return true;
        foreach (var cw in cv.Walls)
        {
            var labels = results
                .Select(r => r.Walls.FirstOrDefault(w => w.CandidateId.Equals(cw.CandidateId, StringComparison.OrdinalIgnoreCase)))
                .Where(w => w is not null)
                .Select(w =>
                {
                    var code = (w!.BfCode ?? "").Trim().ToUpperInvariant();
                    if (code == "W1") return "W1(external)";
                    if (code == "W2") return "W2(internal)";
                    return (w.Kind ?? "").Trim().ToLowerInvariant() == "external" ? "W1(external)" : "W2(internal)";
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (labels.Count != 1) return true;
        }
        foreach (var co in cv.Openings)
        {
            var labels = results
                .Select(r => r.Openings.FirstOrDefault(o => o.CandidateId.Equals(co.CandidateId, StringComparison.OrdinalIgnoreCase)))
                .Where(o => o is not null)
                .Select(o => (o!.BfCode ?? "").Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (labels.Count != 1) return true;
        }
        return false;
    }

    private async Task<SemanticClassificationResult?> RunSlotWithSubstitutionAsync(
        string primaryName,
        ConcurrentQueue<string> subs,
        byte[] imageBytes,
        string mimeType,
        CandidatePlanGeometry cv,
        string floorName,
        JsonObject defaults,
        List<OrchestratorSlotEvent> slotEvents,
        CancellationToken ct,
        int? deadlineOverrideSec = null)
    {
        var candidate = primaryName;
        while (true)
        {
            if (_sessionDisabled.TryGetValue(candidate, out var disabledReason))
            {
                lock (slotEvents)
                    slotEvents.Add(new(DateTimeOffset.UtcNow, primaryName, candidate, "disabled-session", disabledReason, 0));
                if (!subs.TryDequeue(out var nextAfterDisable)) return null;
                candidate = nextAfterDisable;
                continue;
            }

            if (_cooldownUntil.TryGetValue(candidate, out var cooldownUntil) && DateTimeOffset.UtcNow < cooldownUntil)
            {
                var remainSec = Math.Max(1, (int)Math.Ceiling((cooldownUntil - DateTimeOffset.UtcNow).TotalSeconds));
                lock (slotEvents)
                    slotEvents.Add(new(DateTimeOffset.UtcNow, primaryName, candidate, "skipped-cooldown",
                        $"Cooling down after HTTP 429 for {remainSec}s.", 0));
                if (!subs.TryDequeue(out var nextAfterCooldown)) return null;
                candidate = nextAfterCooldown;
                continue;
            }

            var caps = ProviderCapabilityRegistry.Get(candidate, _env);
            var sem = _semaphores.GetOrAdd(candidate, _ => new SemaphoreSlim(Math.Max(1, caps.MaxConcurrent)));
            await sem.WaitAsync(ct);
            if (!_usage.TryReserve(candidate, caps.ApproxDailyRequests, _env.GetPerMinuteRate(candidate), out var reserveReason))
            {
                sem.Release();
                var status = reserveReason.Contains("budget", StringComparison.OrdinalIgnoreCase)
                    ? "skipped-budget" : "skipped-throttle";
                lock (slotEvents)
                    slotEvents.Add(new(DateTimeOffset.UtcNow, primaryName, candidate, status, reserveReason, 0));
                if (!subs.TryDequeue(out var nextAfterReserve)) return null;
                candidate = nextAfterReserve;
                continue;
            }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int? callDeadlineSec = candidate.Equals(primaryName, StringComparison.OrdinalIgnoreCase)
                ? deadlineOverrideSec
                : _env.AiSubstituteDeadlineSeconds;
            using var callCts = callDeadlineSec.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : null;
            if (callCts is not null)
                callCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, callDeadlineSec!.Value)));
            var effectiveCt = callCts?.Token ?? ct;
            try
            {
                var res = await InvokeSingleProviderAsync(candidate, imageBytes, mimeType, cv, floorName, defaults, effectiveCt);
                sw.Stop();
                _usage.Record(candidate, ok: true, sw.ElapsedMilliseconds);
                lock (slotEvents)
                    slotEvents.Add(new(DateTimeOffset.UtcNow, primaryName, candidate,
                        string.Equals(primaryName, candidate, StringComparison.OrdinalIgnoreCase) ? "ok" : "substituted",
                        $"[{res.VoteType}] {res.Walls.Count} walls / {res.Openings.Count} openings", sw.ElapsedMilliseconds));
                return res;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            {
                sw.Stop();
                var dMsg = $"{candidate} exceeded {callDeadlineSec}s hard deadline; vote voided & substituting.";
                _usage.Record(candidate, ok: false, sw.ElapsedMilliseconds, is429: false, isSchemaVoid: true, isTimeout: true, lastError: dMsg);
                lock (slotEvents)
                    slotEvents.Add(new(DateTimeOffset.UtcNow, primaryName, candidate, "timeout-void", dMsg, sw.ElapsedMilliseconds));
                if (!subs.TryDequeue(out var nextAfterTimeout)) return null;
                candidate = nextAfterTimeout;
            }
            catch (Exception ex)
            {
                sw.Stop();
                var msg = ex.Message ?? "";
                bool is429 = msg.Contains("429", StringComparison.OrdinalIgnoreCase) || msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
                bool isSchemaVoid = msg.Contains("invalid", StringComparison.OrdinalIgnoreCase) || msg.Contains("schema", StringComparison.OrdinalIgnoreCase) || msg.Contains("empty response", StringComparison.OrdinalIgnoreCase);
                bool isSessionFatal = msg.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase) ||
                                      msg.Contains("HTTP 402", StringComparison.OrdinalIgnoreCase) ||
                                      msg.Contains("HTTP 404", StringComparison.OrdinalIgnoreCase) ||
                                      msg.Contains("PAYMENT_METHOD_REQUIRED", StringComparison.OrdinalIgnoreCase) ||
                                      msg.Contains("ZDR", StringComparison.OrdinalIgnoreCase) ||
                                      msg.Contains("not configured", StringComparison.OrdinalIgnoreCase);
                bool isTimeout = msg.Contains("timeout", StringComparison.OrdinalIgnoreCase) || msg.Contains("canceled", StringComparison.OrdinalIgnoreCase);
                _usage.Record(candidate, ok: false, sw.ElapsedMilliseconds, is429, isSchemaVoid, isTimeout, msg, isSessionFatal);
                if (is429)
                    _cooldownUntil[candidate] = DateTimeOffset.UtcNow.AddSeconds(_env.Get429CooldownSeconds);
                if (isSessionFatal)
                    _sessionDisabled[candidate] = HttpGeminiClient.Truncate(msg, 180);

                lock (slotEvents)
                    slotEvents.Add(new(DateTimeOffset.UtcNow, primaryName, candidate,
                        isSessionFatal ? "disabled-session" : (is429 ? "429-void" : "failed"),
                        HttpGeminiClient.Truncate(msg, 180), sw.ElapsedMilliseconds));

                if (!subs.TryDequeue(out var nextSub)) return null;
                candidate = nextSub;
            }
            finally
            {
                sem.Release();
            }
        }
    }

    private async Task<SemanticClassificationResult> InvokeSingleProviderAsync(
        string name,
        byte[] imageBytes,
        string mimeType,
        CandidatePlanGeometry cv,
        string floorName,
        JsonObject defaults,
        CancellationToken ct)
    {
        if (_customClassifier is not null)
            return await _customClassifier(name, imageBytes, mimeType, cv, floorName, defaults, ct);

        if (name.Equals("openrouter", StringComparison.OrdinalIgnoreCase))
        {
            var resolvedModel = await _openRouterPicker.ResolveModelAsync(_env.OpenRouterModel, ct);
            var orClient = new OpenAiCompatibleFreeProvider(
                _env, "openrouter", _env.OpenRouterApiBaseUrl, resolvedModel, _env.OpenRouterApiKey,
                "OPENROUTER_API_KEY", "OPENROUTER_MODEL", requiresApiKey: true, supportsStrictJsonSchema: true, httpClient: _http);
            return await orClient.ClassifyCandidatesAsync(imageBytes, mimeType, cv, floorName, defaults, ct);
        }

        if (name.Equals("gemini", StringComparison.OrdinalIgnoreCase))
        {
            // Call Gemini's OpenAI-compatible or native endpoint cleanly via SemanticClassificationLayer prompt
            var geminiCompat = new OpenAiCompatibleFreeProvider(
                _env, "gemini", $"{_env.GeminiApiBaseUrl}/v1beta/openai", _env.GeminiModel, _env.GeminiApiKey,
                "GEMINI_API_KEY", "GEMINI_MODEL", requiresApiKey: true, supportsStrictJsonSchema: true, httpClient: _http);
            return await geminiCompat.ClassifyCandidatesAsync(imageBytes, mimeType, cv, floorName, defaults, ct);
        }

        var provider = AiProviderFactory.CreateByName(name, _env, _http);
        if (provider is OpenAiCompatibleFreeProvider compat)
            return await compat.ClassifyCandidatesAsync(imageBytes, mimeType, cv, floorName, defaults, ct);

        throw new NotSupportedException($"Provider '{name}' does not support semantic candidate classification.");
    }

    public static string ComputeCacheKey(byte[] imageBytes, CandidatePlanGeometry cv, string floorName)
    {
        var sb = new StringBuilder();
        sb.Append("v5|").Append(floorName).Append('|');
        sb.Append(cv.OriginXPx.ToString("0.##")).Append(',').Append(cv.OriginYPx.ToString("0.##")).Append(',').Append(cv.PixelsPerFoot.ToString("0.###")).Append('|');
        foreach (var w in cv.Walls) sb.Append(w.CandidateId).Append(',');
        sb.Append('|');
        foreach (var o in cv.Openings) sb.Append(o.CandidateId).Append(',');
        using var sha = SHA256.Create();
        var metaHash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
        var imgHash = sha.ComputeHash(imageBytes ?? []);
        var combined = sha.ComputeHash(metaHash.Concat(imgHash).ToArray());
        return Convert.ToHexString(combined).ToLowerInvariant();
    }
}
