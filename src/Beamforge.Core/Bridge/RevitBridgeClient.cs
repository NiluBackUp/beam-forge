using System.Text;
using System.Text.Json;
using Beamforge.Core.Configuration;
using Beamforge.Core.Models;
using Beamforge.Core.Revit;

namespace Beamforge.Core.Bridge;

public sealed record BridgeHealthResult(
    bool Reachable,
    int? RevitVersion,
    bool DocumentOpen,
    string? ActiveDocumentTitle,
    string? Error);

public sealed record BridgeBuildResponse(
    bool Ok,
    string JobId,
    List<BridgeElementOutcome> Outcomes,
    List<BridgeGroupError> Errors,
    string? RawResponse);

public sealed record BridgeElementOutcome(
    string BfId,
    string BfCode,
    string? RevitUniqueId,
    long? RevitElementId,
    string Status,
    string? Message);

public sealed record BridgeGroupError(
    string Group,
    string? BfId,
    string Message);

public sealed record BridgeSyncResponse(
    bool Ok,
    List<BridgeElementOutcome> Found,
    List<string> MissingUniqueIds,
    string? Error);

/// <summary>
/// HTTP client for the localhost pyRevit Routes bridge (127.0.0.1 only) authenticated via BEAMFORGE_BRIDGE_TOKEN.
/// </summary>
public sealed class RevitBridgeClient(EnvConfig env, HttpClient? httpClient = null)
{
    private readonly HttpClient _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };

    public string BaseUrl => $"http://{env.PyRevitRoutesHost}:{env.PyRevitRoutesPort}";

    public async Task<BridgeHealthResult> CheckHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = CreateRequest(HttpMethod.Get, "/beamforge/health");
            using var resp = await _http.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
                return new BridgeHealthResult(false, null, false, null, $"Bridge returned HTTP {(int)resp.StatusCode}: {body}");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var revitVer = root.TryGetProperty("revitVersion", out var rv) ? rv.GetInt32() : (int?)null;
            var docOpen = root.TryGetProperty("documentOpen", out var doEl) && doEl.GetBoolean();
            var docTitle = root.TryGetProperty("activeDocumentTitle", out var dtEl) ? dtEl.GetString() : null;
            return new BridgeHealthResult(true, revitVer, docOpen, docTitle, null);
        }
        catch (Exception ex)
        {
            return new BridgeHealthResult(false, null, false, null, ex.Message);
        }
    }

    public async Task<BridgeBuildResponse> SendJobAsync(BridgeJob job, CancellationToken ct = default)
    {
        var route = job.Action switch
        {
            "build_floor" => "/beamforge/build",
            "update_elements" => "/beamforge/elements/update",
            "delete_elements" => "/beamforge/elements/delete",
            _ => "/beamforge/build"
        };

        using var req = CreateRequest(HttpMethod.Post, route);
        req.Content = new StringContent(JsonSerializer.Serialize(job, JsonDefaults.Options), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            try
            {
                var parsedErr = JsonSerializer.Deserialize<BridgeBuildResponse>(body, JsonDefaults.Options);
                if (parsedErr is not null && parsedErr.Errors.Count > 0)
                {
                    return new BridgeBuildResponse(
                        false,
                        string.IsNullOrWhiteSpace(parsedErr.JobId) ? job.JobId : parsedErr.JobId,
                        parsedErr.Outcomes ?? [],
                        parsedErr.Errors,
                        body);
                }
            }
            catch { }
            return new BridgeBuildResponse(
                false,
                job.JobId,
                [],
                [new BridgeGroupError("bridge", null, $"Bridge HTTP {(int)resp.StatusCode}: {body}")],
                body);
        }

        var parsed = JsonSerializer.Deserialize<BridgeBuildResponse>(body, JsonDefaults.Options);
        return parsed ?? new BridgeBuildResponse(false, job.JobId, [], [new BridgeGroupError("bridge", null, "Empty bridge response")], body);
    }

    public async Task<BridgeSyncResponse> SyncFloorAsync(string floorId, IEnumerable<string> expectedUniqueIds, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Post, "/beamforge/sync");
        var payload = new { floorId, expectedUniqueIds = expectedUniqueIds.ToList() };
        req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Options), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            return new BridgeSyncResponse(false, [], [], $"Bridge HTTP {(int)resp.StatusCode}: {body}");
        }
        return JsonSerializer.Deserialize<BridgeSyncResponse>(body, JsonDefaults.Options)
            ?? new BridgeSyncResponse(false, [], [], "Empty sync response");
    }

    public async Task<(bool Ok, string? Json, string? Error)> ExtractCadEntitiesAsync(string filePath, CancellationToken ct = default)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, "/beamforge/cad/extract");
            req.Content = new StringContent(JsonSerializer.Serialize(new { filePath }, JsonDefaults.Options), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, null, $"Bridge HTTP {(int)resp.StatusCode}: {body}");
            return (true, body, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    public async Task<BridgeVgApplyResponse> ApplyVisibilityPatchAsync(VisibilityActionPatch patch, CancellationToken ct = default)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, "/beamforge/vg/apply");
            req.Content = new StringContent(JsonSerializer.Serialize(patch, JsonDefaults.Options), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new BridgeVgApplyResponse { Ok = false, Error = $"Bridge HTTP {(int)resp.StatusCode}: {body}" };
            return JsonSerializer.Deserialize<BridgeVgApplyResponse>(body, JsonDefaults.Options)
                ?? new BridgeVgApplyResponse { Ok = false, Error = "Empty VG apply response." };
        }
        catch (Exception ex)
        {
            return new BridgeVgApplyResponse { Ok = false, Error = ex.Message };
        }
    }

    public async Task<BridgeLiveFamiliesResponse> GetLiveFamiliesAsync(string? categoryFilter = null, CancellationToken ct = default)
    {
        try
        {
            var route = string.IsNullOrWhiteSpace(categoryFilter)
                ? "/beamforge/revit/families"
                : $"/beamforge/revit/families?category={Uri.EscapeDataString(categoryFilter)}";
            using var req = CreateRequest(HttpMethod.Get, route);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new BridgeLiveFamiliesResponse { Ok = false, Error = $"Bridge HTTP {(int)resp.StatusCode}: {body}" };
            return JsonSerializer.Deserialize<BridgeLiveFamiliesResponse>(body, JsonDefaults.Options)
                ?? new BridgeLiveFamiliesResponse { Ok = false, Error = "Empty live families response." };
        }
        catch (Exception ex)
        {
            return new BridgeLiveFamiliesResponse { Ok = false, Error = ex.Message };
        }
    }

    public async Task<BridgeLiveModelSyncResponse> SyncModelFromRevitAsync(string? floorId = null, CancellationToken ct = default)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, "/beamforge/revit/model-sync");
            req.Content = new StringContent(JsonSerializer.Serialize(new { floorId = floorId ?? "" }, JsonDefaults.Options), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new BridgeLiveModelSyncResponse { Ok = false, Error = $"Bridge HTTP {(int)resp.StatusCode}: {body}" };
            return JsonSerializer.Deserialize<BridgeLiveModelSyncResponse>(body, JsonDefaults.Options)
                ?? new BridgeLiveModelSyncResponse { Ok = false, Error = "Empty model sync response." };
        }
        catch (Exception ex)
        {
            return new BridgeLiveModelSyncResponse { Ok = false, Error = ex.Message };
        }
    }

    public async Task<(bool Ok, string Json, string? Error)> RunDocumentationAsync(object payload, CancellationToken ct = default)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, "/beamforge/documentation/run");
            req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Options), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, body, $"Bridge HTTP {(int)resp.StatusCode}: {body}");
            return (true, body, null);
        }
        catch (Exception ex)
        {
            return (false, "{}", ex.Message);
        }
    }

    public async Task<(bool Ok, string Json, string? Error)> PostQaAsync(string subRoute, object payload, CancellationToken ct = default)
    {
        try
        {
            var route = $"/beamforge/qa/{subRoute.TrimStart('/')}";
            using var req = CreateRequest(HttpMethod.Post, route);
            req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Options), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, body, $"Bridge HTTP {(int)resp.StatusCode}: {body}");
            return (true, body, null);
        }
        catch (Exception ex)
        {
            return (false, "{}", ex.Message);
        }
    }

    public async Task<(bool Ok, string Json, string? Error)> RunEnvironmentAsync(object payload, CancellationToken ct = default)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Post, "/beamforge/environment/run");
            req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Options), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return (false, body, $"Bridge HTTP {(int)resp.StatusCode}: {body}");
            return (true, body, null);
        }
        catch (Exception ex)
        {
            return (false, "{}", ex.Message);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, BaseUrl + path);
        var token = env.EnsureBridgeToken();
        req.Headers.Add("X-Beamforge-Token", token);
        return req;
    }
}
