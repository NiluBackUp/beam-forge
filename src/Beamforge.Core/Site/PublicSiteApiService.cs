using System.Collections.Concurrent;
using System.Text.Json;

namespace Beamforge.Core.Site;

public sealed class PublicApiProviderConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = false;
    public string BaseUrl { get; set; } = "";
    public bool RequiresKey { get; set; } = false;
    public bool ServerSideOnly { get; set; } = true;
    public string License { get; set; } = "";
    public string Attribution { get; set; } = "";
    public string NonCommercialNotice { get; set; } = "";
    public string RateLimit { get; set; } = "";
    public int DailyQuota { get; set; } = 100;
    public int MinIntervalMs { get; set; } = 0;
    public int CacheTtlSeconds { get; set; } = 3600;
    public string Purpose { get; set; } = "";
    public string FallbackPolicy { get; set; } = "skip_with_qa_note";
}

public sealed class PublicApiRegistryConfig
{
    public string SchemaVersion { get; set; } = "1.0";
    public string DiscoveryIndexOnly { get; set; } = "";
    public bool DefaultEnabled { get; set; } = false;
    public bool RequiresUserConsentForAddressOrCoords { get; set; } = true;
    public int CoordinateRoundingDecimals { get; set; } = 2;
    public bool ModelBuildDependsOnExternalApis { get; set; } = false;
    public List<string> RejectedCategories { get; set; } = [];
    public List<PublicApiProviderConfig> Providers { get; set; } = [];
}

public sealed record PublicApiQueryResult(
    bool Ok,
    string ProviderId,
    bool SkippedWithQaNote,
    bool CacheHit,
    string? Attribution,
    string? NonCommercialNotice,
    string? PayloadJson,
    string? Message);

/// <summary>
/// Curated, feature-flagged public site-context API proxy (OFF by default).
/// Never blocks or breaks Revit model building. Enforces user consent, rounded coordinates,
/// per-provider daily quota, cache TTL, and identifying User-Agent (Nominatim rule).
/// </summary>
public sealed class PublicSiteApiService
{
    private readonly PublicApiRegistryConfig _registry;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresUtc, string Payload)> _cache = new();
    private readonly ConcurrentDictionary<string, (string DayUtc, int Count)> _quota = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _throttle = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastCallUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _quotaLock = new();

    public PublicSiteApiService(string? configPath, HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _registry = LoadRegistry(configPath);
    }

    public PublicApiRegistryConfig Registry => _registry;

    public int GetQuotaUsedToday(string providerId)
    {
        var day = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");
        lock (_quotaLock)
        {
            return _quota.TryGetValue(providerId, out var q) && q.DayUtc == day ? q.Count : 0;
        }
    }

    private bool TryConsumeQuota(string providerId, int dailyQuota)
    {
        var day = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");
        lock (_quotaLock)
        {
            int used = _quota.TryGetValue(providerId, out var q) && q.DayUtc == day ? q.Count : 0;
            if (used >= dailyQuota) return false;
            _quota[providerId] = (day, used + 1);
            return true;
        }
    }

    public async Task<PublicApiQueryResult> QueryAsync(
        string providerId,
        double? latitude,
        double? longitude,
        string? address,
        bool userConsent,
        bool overrideEnabledForTest = false,
        CancellationToken ct = default)
    {
        var provider = _registry.Providers.FirstOrDefault(p => p.Id.Equals(providerId, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
            return new PublicApiQueryResult(false, providerId, true, false, null, null, null, $"Unknown public API provider '{providerId}'.");

        if (!provider.Enabled && !overrideEnabledForTest)
            return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                $"Provider '{provider.Id}' is disabled by default (feature flag OFF). Skipped with QA note.");

        if (_registry.RequiresUserConsentForAddressOrCoords && !userConsent)
            return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                "Explicit userConsent=true is required before sending rounded coordinates or address to an external API.");

        double? rLat = latitude.HasValue ? Math.Round(latitude.Value, _registry.CoordinateRoundingDecimals) : null;
        double? rLon = longitude.HasValue ? Math.Round(longitude.Value, _registry.CoordinateRoundingDecimals) : null;
        var cleanAddr = (address ?? "").Trim();

        string url;
        switch (provider.Id.ToLowerInvariant())
        {
            case "nasa_power":
                if (rLat is null || rLon is null)
                    return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null, "latitude and longitude required.");
                url = $"{provider.BaseUrl.TrimEnd('/')}/api/temporal/climatology/point?parameters=T2M,ALLSKY_SFC_SW_DWN,WS10M,PRECTOTCORR&community=SB&longitude={rLon}&latitude={rLat}&format=JSON";
                break;
            case "open_meteo":
                if (rLat is null || rLon is null)
                    return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null, "latitude and longitude required.");
                url = $"{provider.BaseUrl.TrimEnd('/')}/v1/elevation?latitude={rLat}&longitude={rLon}";
                break;
            case "nominatim_osm":
                if (string.IsNullOrWhiteSpace(cleanAddr))
                    return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null, "address required.");
                url = $"{provider.BaseUrl.TrimEnd('/')}/search?format=json&limit=1&q={Uri.EscapeDataString(cleanAddr)}";
                break;
            case "open_topo_data":
                if (rLat is null || rLon is null)
                    return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null, "latitude and longitude required.");
                url = $"{provider.BaseUrl.TrimEnd('/')}/v1/srtm30m?locations={rLat},{rLon}";
                break;
            case "pvgis_solar":
                if (rLat is null || rLon is null)
                    return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null, "latitude and longitude required.");
                url = $"{provider.BaseUrl.TrimEnd('/')}/PVcalc?lat={rLat}&lon={rLon}&peakpower=1&loss=14&outputformat=json";
                break;
            default:
                return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null, "Unsupported provider.");
        }

        // Cache hit (0 external calls!)
        if (_cache.TryGetValue(url, out var cached) && cached.ExpiresUtc > DateTimeOffset.UtcNow)
        {
            return new PublicApiQueryResult(true, provider.Id, false, true, provider.Attribution, provider.NonCommercialNotice, cached.Payload, "Cache hit.");
        }

        // Cooldown guard: honor 429 Retry-After before making another outbound call
        if (_cooldownUntil.TryGetValue(provider.Id, out var cooldown) && DateTimeOffset.UtcNow < cooldown)
        {
            var remaining = Math.Max(1, (int)Math.Ceiling((cooldown - DateTimeOffset.UtcNow).TotalSeconds));
            return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                $"Provider '{provider.Id}' is cooling down after HTTP 429 ({remaining}s left). Skipped with QA note.");
        }

        // Quota guard (thread-safe atomic reserve so parallel requests cannot exceed daily quota)
        var usedNow = GetQuotaUsedToday(provider.Id);
        if (usedNow >= provider.DailyQuota || !TryConsumeQuota(provider.Id, provider.DailyQuota))
        {
            return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                $"Daily quota reached ({usedNow}/{provider.DailyQuota}) for '{provider.Id}'. Skipped with QA note.");
        }

        // Per-provider pacing (e.g. Nominatim / Open Topo Data: 1 request per second)
        var gate = _throttle.GetOrAdd(provider.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var minMs = Math.Max(0, provider.MinIntervalMs);
            if (minMs > 0 && _lastCallUtc.TryGetValue(provider.Id, out var last))
            {
                var wait = TimeSpan.FromMilliseconds(minMs) - (DateTimeOffset.UtcNow - last);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            }
            _lastCallUtc[provider.Id] = DateTimeOffset.UtcNow;

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Beamforge/1.0 (local-revit-assistant; opt-in-site-context)");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            {
                var delay = TimeSpan.FromSeconds(30);
                var ra = resp.Headers.RetryAfter;
                if (ra?.Delta is { } delta && delta > TimeSpan.Zero) delay = delta;
                else if (ra?.Date is { } date)
                {
                    var diff = date - DateTimeOffset.UtcNow;
                    if (diff > TimeSpan.Zero) delay = diff;
                }
                delay = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 300));
                _cooldownUntil[provider.Id] = DateTimeOffset.UtcNow.Add(delay);
                return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                    $"HTTP 429 from '{provider.Id}'; cooling down for {delay.TotalSeconds:0}s. Skipped with QA note.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                    $"HTTP {(int)resp.StatusCode} from '{provider.Id}'. Skipped with QA note.");
            }
            _cache[url] = (DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, provider.CacheTtlSeconds)), body);
            return new PublicApiQueryResult(true, provider.Id, false, false, provider.Attribution, provider.NonCommercialNotice, body, "OK");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                $"External API unreachable ({ex.Message}). Skipped with QA note.");
        }
        finally
        {
            gate.Release();
        }
    }

    private static PublicApiRegistryConfig LoadRegistry(string? configPath)
    {
        if (!string.IsNullOrWhiteSpace(configPath) && File.Exists(configPath))
        {
            try
            {
                var raw = File.ReadAllText(configPath);
                var parsed = JsonSerializer.Deserialize<PublicApiRegistryConfig>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (parsed is not null && parsed.Providers.Count > 0)
                    return parsed;
            }
            catch { }
        }
        return new PublicApiRegistryConfig();
    }
}
