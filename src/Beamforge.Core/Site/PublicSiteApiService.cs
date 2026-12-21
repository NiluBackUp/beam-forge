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

    public PublicSiteApiService(string? configPath, HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _registry = LoadRegistry(configPath);
    }

    public PublicApiRegistryConfig Registry => _registry;

    public int GetQuotaUsedToday(string providerId)
    {
        var day = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");
        return _quota.TryGetValue(providerId, out var q) && q.DayUtc == day ? q.Count : 0;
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

        // Quota guard
        var day = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd");
        var used = GetQuotaUsedToday(provider.Id);
        if (used >= provider.DailyQuota)
        {
            return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                $"Daily quota reached ({used}/{provider.DailyQuota}) for '{provider.Id}'. Skipped with QA note.");
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Beamforge/1.0 (local-revit-assistant; opt-in-site-context)");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            _quota[provider.Id] = (day, used + 1);
            if (!resp.IsSuccessStatusCode)
            {
                return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                    $"HTTP {(int)resp.StatusCode} from '{provider.Id}'. Skipped with QA note.");
            }
            _cache[url] = (DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, provider.CacheTtlSeconds)), body);
            return new PublicApiQueryResult(true, provider.Id, false, false, provider.Attribution, provider.NonCommercialNotice, body, "OK");
        }
        catch (Exception ex)
        {
            return new PublicApiQueryResult(false, provider.Id, true, false, provider.Attribution, provider.NonCommercialNotice, null,
                $"External API unreachable ({ex.Message}). Skipped with QA note.");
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
