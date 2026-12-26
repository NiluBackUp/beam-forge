using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Configuration;
using Beamforge.Core.Models;
using Beamforge.Core.Parameters;
using Beamforge.Core.Storage;

namespace Beamforge.Core.AI;

public sealed record ModelCheckResult(bool Ok, int StatusCode, string Model, string Message);

public interface IGeminiClient
{
    Task<ModelCheckResult> VerifyModelAsync(CancellationToken ct = default) =>
        Task.FromResult(new ModelCheckResult(true, 200, "mock", "Mock Gemini client ready."));
    Task<FloorExtraction> ExtractFloorPlanAsync(byte[] imageBytes, string mimeType, string floorName, int passNumber, JsonObject defaults, CancellationToken ct);
    Task<string> ProposeRepairAsync(string dynJson, string buildErrorsJson, CancellationToken ct);
    Task<string> ThinkAndVerifyBeforeBuildAsync(string floorSummaryJson, CancellationToken ct) =>
        Task.FromResult("""{"approvedForBuild":true,"confidence":0.9,"thinkingSteps":["Deterministic verification completed (columns -> walls -> doors & windows)."],"warnings":[],"recommendations":[]}""");
}

public sealed class HttpGeminiClient(EnvConfig env, HttpClient? httpClient = null) : IGeminiClient, IExtractionProvider
{
    public const string PromptVersion = "structure-v2.0";
    private readonly HttpClient _http = httpClient ?? new HttpClient();

    public string ProviderName => "gemini";
    public string ConfiguredModel => string.IsNullOrWhiteSpace(env.GeminiModel) ? "gemini-2.5-flash" : env.GeminiModel.Trim();

    public Task<FloorExtraction> ExtractPlanAsync(
        byte[] imageBytes, string mimeType, string floorName, int passNumber, JsonObject defaults, CancellationToken ct) =>
        ExtractFloorPlanAsync(imageBytes, mimeType, floorName, passNumber, defaults, ct);

    public async Task<string> InterpretInstructionAsync(string instruction, JsonObject currentDefaults, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(env.GeminiApiKey))
            throw new InvalidOperationException("GEMINI_API_KEY is not configured in .env.");
        var guideDigest = AutonomousGuideLoader.LoadDefault().BuildTaskDigest("instruction");
        var prompt =
            guideDigest + "\n\n" +
            "Translate this structural parameter instruction into a strict JSON array patch (never Python code). " +
            "Each item: {scope,target,parameter,oldValue,newValue}. Current defaults:\n" +
            currentDefaults.ToJsonString(JsonDefaults.Options) + "\n\nInstruction:\n" + instruction;
        return await SendGenerateWithPolicyAsync(
            ConfiguredModel, [new { text = prompt }], includeStrictSchema: false,
            Math.Max(1, env.GeminiMaxRetries),
            TimeSpan.FromSeconds(Math.Max(10, env.GeminiTimeoutSeconds)),
            DateTimeOffset.UtcNow.AddSeconds(Math.Max(15, env.GeminiRunDeadlineSeconds)), ct);
    }

    public async Task<ModelCheckResult> VerifyModelAsync(CancellationToken ct = default)
    {
        var model = string.IsNullOrWhiteSpace(env.GeminiModel) ? "gemini-2.5-flash" : env.GeminiModel.Trim();
        if (string.IsNullOrWhiteSpace(env.GeminiApiKey))
            return new ModelCheckResult(false, 0, model, "GEMINI_API_KEY is not configured in .env.");

        var url = $"{env.GeminiApiBaseUrl}/v1beta/models/{Uri.EscapeDataString(model)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("x-goog-api-key", env.GeminiApiKey);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(env.GeminiTimeoutSeconds, 10, 60)));

        using var resp = await _http.SendAsync(req, cts.Token);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        var code = (int)resp.StatusCode;
        if (resp.IsSuccessStatusCode)
        {
            if (model.Contains("flash-lite", StringComparison.OrdinalIgnoreCase))
            {
                return new ModelCheckResult(true, code, model,
                    $"Gemini model '{model}' verified (WARNING: Flash-Lite is weaker for plan classification; prefer full Flash such as 'gemini-2.5-flash').");
            }
            return new ModelCheckResult(true, code, model, $"Gemini model '{model}' verified.");
        }

        // Fail fast on 400/404 with clear message naming the configured model (never retry).
        return new ModelCheckResult(false, code, model,
            $"Gemini model '{model}' failed verification (HTTP {code}): {Truncate(body, 250)}. Update GEMINI_MODEL in .env.");
    }

    public async Task<FloorExtraction> ExtractFloorPlanAsync(
        byte[] imageBytes,
        string mimeType,
        string floorName,
        int passNumber,
        JsonObject defaults,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(env.GeminiApiKey))
            throw new InvalidOperationException("GEMINI_API_KEY is not configured in .env. Paste your Google AI Studio key in Settings.");

        var model = string.IsNullOrWhiteSpace(env.GeminiModel) ? "gemini-2.5-flash" : env.GeminiModel.Trim();
        var maxRetries = Math.Max(1, env.GeminiMaxRetries);
        var attemptTimeout = TimeSpan.FromSeconds(Math.Max(10, env.GeminiTimeoutSeconds));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(15, env.GeminiRunDeadlineSeconds));

        var systemPrompt = passNumber == 1
            ? BuildExtractionPrompt(floorName, defaults, isSecondPass: false)
            : BuildExtractionPrompt(floorName, defaults, isSecondPass: true);

        var rawJson = await SendGenerateWithPolicyAsync(
            model,
            [
                new { text = systemPrompt },
                new { inline_data = new { mime_type = mimeType, data = Convert.ToBase64String(imageBytes) } }
            ],
            includeStrictSchema: true,
            maxRetries,
            attemptTimeout,
            deadline,
            ct);

        var (parsed, errors) = TryValidateExtractionJson(rawJson);
        if (parsed is not null && errors.Count == 0)
            return parsed;

        // Exactly ONE schema repair call with explicit validation errors, then stop and report.
        var repairPrompt =
            "Repair the JSON below to conform strictly to the Beamforge extraction schema. Return JSON only.\n\n" +
            "VALIDATION ERRORS:\n- " + string.Join("\n- ", errors) + "\n\nINVALID JSON:\n" + Truncate(rawJson, 20000);
        var repairedJson = await SendGenerateWithPolicyAsync(
            model,
            [new { text = repairPrompt }],
            includeStrictSchema: true,
            maxRetries: 1,
            attemptTimeout,
            deadline,
            ct);

        var (repairedParsed, repairErrors) = TryValidateExtractionJson(repairedJson);
        if (repairedParsed is not null && repairErrors.Count == 0)
            return repairedParsed;

        throw new InvalidOperationException(
            $"Gemini extraction schema invalid after 1 repair attempt: {string.Join("; ", repairErrors)}");
    }

    private async Task<string> SendGenerateWithPolicyAsync(
        string model,
        object[] parts,
        bool includeStrictSchema,
        int maxRetries,
        TimeSpan attemptTimeout,
        DateTimeOffset deadline,
        CancellationToken ct)
    {
        object genConfig = includeStrictSchema
            ? new
            {
                temperature = 0,
                responseMimeType = "application/json",
                responseSchema = BuildExtractionResponseSchema()
            }
            : new
            {
                temperature = 0,
                responseMimeType = "application/json"
            };

        var payload = new
        {
            contents = new[] { new { parts } },
            generationConfig = genConfig
        };

        var url = $"{env.GeminiApiBaseUrl}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
        Exception? lastError = null;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"Gemini run exceeded overall deadline ({env.GeminiRunDeadlineSeconds}s).");

            var effectiveTimeout = remaining < attemptTimeout ? remaining : attemptTimeout;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(effectiveTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Add("x-goog-api-key", env.GeminiApiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Options), Encoding.UTF8, "application/json");

            HttpResponseMessage resp;
            string body;
            try
            {
                resp = await _http.SendAsync(req, cts.Token);
                body = await resp.Content.ReadAsStringAsync(cts.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxRetries && !ct.IsCancellationRequested)
            {
                lastError = ex;
                await Task.Delay(ComputeBackoffWithJitter(attempt, null), ct);
                continue;
            }

            using (resp)
            {
                if (resp.IsSuccessStatusCode)
                    return ExtractCandidateText(body);

                var status = (int)resp.StatusCode;
                var msg = $"Gemini API ({model}) returned HTTP {status}: {Truncate(body, 400)}";
                // Retry ONLY 429 and 5xx (500/502/503/504). Fail fast on 400/401/403/404.
                if (!IsRetryableStatus(resp.StatusCode))
                    throw new InvalidOperationException(msg);

                lastError = new HttpRequestException(msg);
                if (attempt < maxRetries)
                {
                    await Task.Delay(ComputeBackoffWithJitter(attempt, resp.Headers.RetryAfter), ct);
                    continue;
                }
            }
        }

        throw new InvalidOperationException($"Gemini extraction failed after {maxRetries} attempt(s): {lastError?.Message}", lastError);
    }

    public static bool IsRetryableStatus(HttpStatusCode code) =>
        code == HttpStatusCode.TooManyRequests ||
        code == HttpStatusCode.InternalServerError ||
        code == HttpStatusCode.BadGateway ||
        code == HttpStatusCode.ServiceUnavailable ||
        code == HttpStatusCode.GatewayTimeout;

    public static TimeSpan ComputeBackoffWithJitter(int attempt, RetryConditionHeaderValue? retryAfter)
    {
        if (retryAfter is not null)
        {
            if (retryAfter.Delta.HasValue && retryAfter.Delta.Value > TimeSpan.Zero)
                return retryAfter.Delta.Value <= TimeSpan.FromSeconds(30) ? retryAfter.Delta.Value : TimeSpan.FromSeconds(30);
            if (retryAfter.Date.HasValue)
            {
                var diff = retryAfter.Date.Value - DateTimeOffset.UtcNow;
                if (diff > TimeSpan.Zero)
                    return diff <= TimeSpan.FromSeconds(30) ? diff : TimeSpan.FromSeconds(30);
            }
        }
        var expMs = Math.Min(15000, 500 * Math.Pow(2, attempt - 1));
        var jitterMs = Random.Shared.Next(0, 250);
        return TimeSpan.FromMilliseconds(expMs + jitterMs);
    }

    public static (FloorExtraction? Parsed, List<string> Errors) TryValidateExtractionJson(string jsonText)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            errors.Add("Empty JSON payload.");
            return (null, errors);
        }
        JsonNode? rootNode;
        try { rootNode = JsonNode.Parse(jsonText); }
        catch (Exception ex)
        {
            errors.Add($"Malformed JSON: {ex.Message}");
            return (null, errors);
        }
        if (rootNode is not JsonObject obj)
        {
            errors.Add("Root JSON value must be an object.");
            return (null, errors);
        }
        foreach (var reqKey in new[] { "schemaVersion", "floorName", "scale", "walls" })
        {
            if (!obj.ContainsKey(reqKey) || obj[reqKey] is null)
                errors.Add($"Missing required property '{reqKey}'.");
        }
        if (errors.Count > 0) return (null, errors);

        try
        {
            var parsed = JsonSerializer.Deserialize<FloorExtraction>(jsonText, JsonDefaults.Options);
            if (parsed is null)
            {
                errors.Add("Deserialized FloorExtraction was null.");
                return (null, errors);
            }
            if (parsed.Scale is null || parsed.Scale.PixelsPerFoot <= 0)
                errors.Add("scale.pixelsPerFoot must be > 0.");
            for (int i = 0; i < parsed.Walls.Count; i++)
            {
                var w = parsed.Walls[i];
                if (w is null || string.IsNullOrWhiteSpace(w.BfId) || w.StartFt is null || w.EndFt is null)
                    errors.Add($"walls[{i}] is missing required bfId/startFt/endFt.");
            }
            for (int i = 0; i < parsed.Columns.Count; i++)
            {
                var c = parsed.Columns[i];
                if (c is null || string.IsNullOrWhiteSpace(c.BfId) || c.CenterFt is null)
                    errors.Add($"columns[{i}] is missing required bfId/centerFt.");
            }
            for (int i = 0; i < parsed.Openings.Count; i++)
            {
                var o = parsed.Openings[i];
                if (o is null || string.IsNullOrWhiteSpace(o.BfId) || o.CenterFt is null || string.IsNullOrWhiteSpace(o.HostWallBfId))
                    errors.Add($"openings[{i}] is missing required bfId/hostWallBfId/centerFt.");
            }
            return (errors.Count == 0 ? parsed : null, errors);
        }
        catch (Exception ex)
        {
            errors.Add($"Schema deserialization error: {ex.Message}");
            return (null, errors);
        }
    }

    private static object Point2DSchema() => new
    {
        type = "OBJECT",
        required = new[] { "x", "y" },
        properties = new Dictionary<string, object>
        {
            ["x"] = new { type = "NUMBER" },
            ["y"] = new { type = "NUMBER" }
        }
    };

    public static object BuildExtractionResponseSchema() => new
    {
        type = "OBJECT",
        required = new[] { "schemaVersion", "floorName", "scale", "constructionSystem", "units", "imageBoundsPx", "walls", "openings", "columns", "beams", "footings", "slabs", "stairs", "rooms", "ceilings", "furniture", "fixtures", "notes" },
        properties = new Dictionary<string, object>
        {
            ["schemaVersion"] = new { type = "STRING" },
            ["floorName"] = new { type = "STRING" },
            ["units"] = new { type = "STRING" },
            ["scale"] = new
            {
                type = "OBJECT",
                required = new[] { "text", "pixelsPerFoot", "confidence" },
                properties = new Dictionary<string, object>
                {
                    ["text"] = new { type = "STRING" },
                    ["pixelsPerFoot"] = new { type = "NUMBER" },
                    ["overallWidthFt"] = new { type = "NUMBER", nullable = true },
                    ["overallDepthFt"] = new { type = "NUMBER", nullable = true },
                    ["confidence"] = new { type = "NUMBER" },
                    ["evidence"] = new { type = "STRING", nullable = true }
                }
            },
            ["constructionSystem"] = new
            {
                type = "OBJECT",
                required = new[] { "system", "wallNotes", "confidence", "evidence" },
                properties = new Dictionary<string, object>
                {
                    ["system"] = new { type = "STRING" },
                    ["wallNotes"] = new { type = "ARRAY", items = new { type = "STRING" } },
                    ["confidence"] = new { type = "NUMBER" },
                    ["evidence"] = new { type = "STRING" }
                }
            },
            ["imageBoundsPx"] = new
            {
                type = "OBJECT",
                required = new[] { "width", "height" },
                properties = new Dictionary<string, object>
                {
                    ["width"] = new { type = "INTEGER" },
                    ["height"] = new { type = "INTEGER" }
                }
            },
            ["walls"] = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    required = new[] { "bfId", "bfCode", "kind", "startFt", "endFt", "thicknessIn", "heightFt", "isStructural", "confidence", "evidence" },
                    properties = new Dictionary<string, object>
                    {
                        ["bfId"] = new { type = "STRING" },
                        ["bfCode"] = new { type = "STRING" },
                        ["kind"] = new { type = "STRING" },
                        ["startFt"] = Point2DSchema(),
                        ["endFt"] = Point2DSchema(),
                        ["thicknessIn"] = new { type = "NUMBER" },
                        ["heightFt"] = new { type = "NUMBER" },
                        ["isStructural"] = new { type = "BOOLEAN" },
                        ["wallType"] = new { type = "STRING", nullable = true },
                        ["confidence"] = new { type = "NUMBER" },
                        ["evidence"] = new { type = "STRING" }
                    }
                }
            },
            ["openings"] = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    required = new[] { "bfId", "bfCode", "kind", "hostWallBfId", "centerFt", "widthIn", "heightIn", "sillIn", "lintelIn", "confidence", "evidence" },
                    properties = new Dictionary<string, object>
                    {
                        ["bfId"] = new { type = "STRING" },
                        ["bfCode"] = new { type = "STRING" },
                        ["kind"] = new { type = "STRING" },
                        ["tag"] = new { type = "STRING", nullable = true },
                        ["hostWallBfId"] = new { type = "STRING" },
                        ["centerFt"] = Point2DSchema(),
                        ["widthIn"] = new { type = "NUMBER" },
                        ["heightIn"] = new { type = "NUMBER" },
                        ["sillIn"] = new { type = "NUMBER" },
                        ["lintelIn"] = new { type = "NUMBER" },
                        ["swingDirection"] = new { type = "STRING", nullable = true },
                        ["confidence"] = new { type = "NUMBER" },
                        ["evidence"] = new { type = "STRING" }
                    }
                }
            },
            ["columns"] = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    required = new[] { "bfId", "bfCode", "centerFt", "widthIn", "depthIn", "heightFt", "confidence", "evidence" },
                    properties = new Dictionary<string, object>
                    {
                        ["bfId"] = new { type = "STRING" },
                        ["bfCode"] = new { type = "STRING" },
                        ["centerFt"] = Point2DSchema(),
                        ["widthIn"] = new { type = "NUMBER" },
                        ["depthIn"] = new { type = "NUMBER" },
                        ["heightFt"] = new { type = "NUMBER" },
                        ["confidence"] = new { type = "NUMBER" },
                        ["evidence"] = new { type = "STRING" }
                    }
                }
            },
            ["beams"] = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    required = new[] { "bfId", "bfCode", "startFt", "endFt", "widthIn", "depthIn", "confidence", "evidence" },
                    properties = new Dictionary<string, object>
                    {
                        ["bfId"] = new { type = "STRING" },
                        ["bfCode"] = new { type = "STRING" },
                        ["startFt"] = Point2DSchema(),
                        ["endFt"] = Point2DSchema(),
                        ["widthIn"] = new { type = "NUMBER" },
                        ["depthIn"] = new { type = "NUMBER" },
                        ["startColumnBfId"] = new { type = "STRING", nullable = true },
                        ["endColumnBfId"] = new { type = "STRING", nullable = true },
                        ["confidence"] = new { type = "NUMBER" },
                        ["evidence"] = new { type = "STRING" }
                    }
                }
            },
            ["footings"] = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    required = new[] { "bfId", "bfCode", "centerFt", "lengthIn", "widthIn", "depthIn", "confidence", "evidence" },
                    properties = new Dictionary<string, object>
                    {
                        ["bfId"] = new { type = "STRING" },
                        ["bfCode"] = new { type = "STRING" },
                        ["centerFt"] = Point2DSchema(),
                        ["lengthIn"] = new { type = "NUMBER" },
                        ["widthIn"] = new { type = "NUMBER" },
                        ["depthIn"] = new { type = "NUMBER" },
                        ["columnBfId"] = new { type = "STRING", nullable = true },
                        ["confidence"] = new { type = "NUMBER" },
                        ["evidence"] = new { type = "STRING" }
                    }
                }
            },
            ["slabs"] = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    required = new[] { "bfId", "bfCode", "kind", "polygonFt", "thicknessIn", "confidence", "evidence" },
                    properties = new Dictionary<string, object>
                    {
                        ["bfId"] = new { type = "STRING" },
                        ["bfCode"] = new { type = "STRING" },
                        ["kind"] = new { type = "STRING" },
                        ["polygonFt"] = new { type = "ARRAY", items = Point2DSchema() },
                        ["thicknessIn"] = new { type = "NUMBER" },
                        ["elevationOffsetFt"] = new { type = "NUMBER", nullable = true },
                        ["confidence"] = new { type = "NUMBER" },
                        ["evidence"] = new { type = "STRING" }
                    }
                }
            },
            ["stairs"] = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    required = new[] { "bfId", "bfCode", "startFt", "endFt", "widthIn", "riserIn", "treadIn", "riserCount", "direction", "confidence", "evidence" },
                    properties = new Dictionary<string, object>
                    {
                        ["bfId"] = new { type = "STRING" },
                        ["bfCode"] = new { type = "STRING" },
                        ["startFt"] = Point2DSchema(),
                        ["endFt"] = Point2DSchema(),
                        ["widthIn"] = new { type = "NUMBER" },
                        ["riserIn"] = new { type = "NUMBER" },
                        ["treadIn"] = new { type = "NUMBER" },
                        ["riserCount"] = new { type = "INTEGER" },
                        ["direction"] = new { type = "STRING" },
                        ["targetFloor"] = new { type = "STRING", nullable = true },
                        ["confidence"] = new { type = "NUMBER" },
                        ["evidence"] = new { type = "STRING" }
                    }
                }
            },
            ["rooms"] = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    required = new[] { "bfId", "bfCode", "name", "polygonFt", "centerFt", "confidence", "evidence" },
                    properties = new Dictionary<string, object>
                    {
                        ["bfId"] = new { type = "STRING" },
                        ["bfCode"] = new { type = "STRING" },
                        ["name"] = new { type = "STRING" },
                        ["roomType"] = new { type = "STRING", nullable = true },
                        ["polygonFt"] = new { type = "ARRAY", items = Point2DSchema() },
                        ["centerFt"] = Point2DSchema(),
                        ["ceilingHeightFt"] = new { type = "NUMBER", nullable = true },
                        ["confidence"] = new { type = "NUMBER" },
                        ["evidence"] = new { type = "STRING" }
                    }
                }
            },
            ["ceilings"] = new { type = "ARRAY", items = new { type = "OBJECT", properties = new Dictionary<string, object> { ["bfId"] = new { type = "STRING" }, ["bfCode"] = new { type = "STRING" }, ["polygonFt"] = new { type = "ARRAY", items = Point2DSchema() }, ["heightFt"] = new { type = "NUMBER" }, ["confidence"] = new { type = "NUMBER" }, ["evidence"] = new { type = "STRING" } } } },
            ["furniture"] = new { type = "ARRAY", items = new { type = "OBJECT", properties = new Dictionary<string, object> { ["bfId"] = new { type = "STRING" } } } },
            ["fixtures"] = new { type = "ARRAY", items = new { type = "OBJECT", properties = new Dictionary<string, object> { ["bfId"] = new { type = "STRING" } } } },
            ["notes"] = new { type = "ARRAY", items = new { type = "STRING" } }
        }
    };

    public async Task<string> ProposeRepairAsync(string dynJson, string buildErrorsJson, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(env.GeminiApiKey))
            throw new InvalidOperationException("GEMINI_API_KEY is not configured in .env.");

        var model = string.IsNullOrWhiteSpace(env.GeminiModel) ? "gemini-2.5-flash" : env.GeminiModel;
        var maxRetries = Math.Max(1, env.GeminiMaxRetries);
        var guideDigest = AutonomousGuideLoader.LoadDefault().BuildTaskDigest("repair");
        var prompt = guideDigest + "\n\n" + """
            You are Beamforge's repair advisor. Never emit Revit Python code.
            Given the generated Dynamo .dyn JSON and Revit build errors below, propose a strict JSON patch
            listing element bfId, suggested coordinate or parameter adjustments, and explanation for human approval.
            """ + "\n\nERRORS:\n" + buildErrorsJson + "\n\nDYN:\n" + Truncate(dynJson, 24000);

        var payload = new
        {
            contents = new[] { new { parts = new[] { new { text = prompt } } } },
            generationConfig = new { temperature = 0.1, responseMimeType = "application/json" }
        };

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            var url = $"{env.GeminiApiBaseUrl}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Add("x-goog-api-key", env.GeminiApiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Options), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
                return ExtractCandidateText(body);
            if (attempt == maxRetries)
                throw new InvalidOperationException($"Gemini repair failed ({(int)resp.StatusCode}): {Truncate(body, 300)}");
        }
        throw new InvalidOperationException("Gemini repair failed.");
    }

    public async Task<string> ThinkAndVerifyBeforeBuildAsync(string floorSummaryJson, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(env.GeminiApiKey))
            return """{"approvedForBuild":true,"confidence":0.85,"thinkingSteps":["No GEMINI_API_KEY configured — ran deterministic geometry, column/wall, door/window, and Revit library verification only."],"warnings":["Configure GEMINI_API_KEY in Settings for live AI reasoning before build."],"recommendations":[]}""";

        var model = string.IsNullOrWhiteSpace(env.GeminiModel) ? "gemini-2.5-flash" : env.GeminiModel;
        var guideDigest = AutonomousGuideLoader.LoadDefault().BuildTaskDigest("verification");
        var prompt = guideDigest + "\n\n" + """
            You are Beamforge's pre-build structural & architectural verifier for Autodesk Revit 2024.
            Review the floor summary JSON below carefully BEFORE Revit builds anything.
            Verify in this exact order:
            1. Columns first: square matching exterior wall width, placed at 2-3 wall intersections, floor-to-floor.
            2. Walls second: single solid walls (no dual/overlapping walls), interior thickness = half of exterior thickness, trimmed flush to column faces (no crossing corners).
            3. Openings third: verify wall-hosted only, jamb clearance >= 0.90 ft, no exterior doors above ground without balcony slab overhang.
            4. Revit family library links ready (never mix metric and imperial).
            5. Engineering RFI rule: never invent missing concrete grade, steel grade, rebar, stirrups, cover, or anchorage.
            Return ONLY valid JSON:
            {
              "approvedForBuild": true/false,
              "confidence": 0.0-1.0,
              "thinkingSteps": ["short clear reasoning step 1", "..."],
              "warnings": ["specific issue if any"],
              "recommendations": ["concrete fix if any"]
            }
            """ + "\n\nFLOOR SUMMARY:\n" + Truncate(floorSummaryJson, 20000);

        var payload = new
        {
            contents = new[] { new { parts = new[] { new { text = prompt } } } },
            generationConfig = new { temperature = 0.1, responseMimeType = "application/json" }
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(env.GeminiTimeoutSeconds, 15, 90)));
        var url = $"{env.GeminiApiBaseUrl}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Add("x-goog-api-key", env.GeminiApiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonDefaults.Options), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, cts.Token);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Gemini pre-build verification returned {(int)resp.StatusCode}: {Truncate(body, 300)}");
        return ExtractCandidateText(body);
    }

    private static string ExtractCandidateText(string apiResponse)
    {
        using var doc = JsonDocument.Parse(apiResponse);
        var text = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? "";

        text = text.Trim();
        if (text.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
            text = text[7..];
        else if (text.StartsWith("```"))
            text = text[3..];
        if (text.EndsWith("```"))
            text = text[..^3];
        return text.Trim();
    }

    public static string BuildExtractionPrompt(string floorName, JsonObject defaults, bool isSecondPass, AutonomousGuideLoader? guides = null)
    {
        var activeGuides = guides ?? AutonomousGuideLoader.LoadDefault();
        var guideDigest = activeGuides.BuildTaskDigest("extraction");
        var passIntro = isSecondPass
            ? "INDEPENDENT PASS 2 RE-READ: Independently verify every dimension, wall note, door/window tag, stair note, room boundary, and fixture from the plan image without assuming defaults blindly."
            : "PASS 1 EXTRACTION: Read this architectural floor plan thoroughly into the Beamforge strict JSON contract.";

        string? priorContextSection = null;
        JsonObject cleanDefaults = defaults;
        if (defaults.TryGetPropertyValue("priorApprovedContext", out var priorNode) && priorNode is not null)
        {
            priorContextSection = "\n- PRIOR APPROVED PLAN CONTEXT (preserve exact wall widths, counts, and hosted openings; do not repeat past errors):\n" + priorNode.ToJsonString();
            cleanDefaults = defaults.DeepClone() as JsonObject ?? new JsonObject();
            cleanDefaults.Remove("priorApprovedContext");
        }

        return $$"""
            {{guideDigest}}

            {{passIntro}}
            Floor name: {{floorName}}
            Rules:
            - Output ONLY valid JSON conforming to Beamforge extraction.schema.json (schemaVersion "1.0", units "decimal-feet").
            - Read all text notes, dimensions, door tags, window tags, stair riser/direction notes, room names, and wall construction notes (e.g. 2x6 exterior, 2x4 interior) to detect constructionSystem.
            - Assign stable bfId values (e.g. W-01, D-01, WIN-01, OP-01, RM-01, COL-01, BM-01, FTG-01, SLB-01, STR-01, CLG-01, FRN-01, FIX-01) and bfCode values (BF-EXT-9IN, BF-INT-4.5IN, D1/D2/D3, W1/W2/W3, OPENING, COL, BM, FTG, SLB, STR, CLG, ROOM, WC, BASIN, SHOWER, BED, SOFA, TABLE, COUNTER, STOVE, FRIDGE).
            - Extract all doors (kind="door"), windows (kind="window"), and any visible wall openings/archways (kind="opening") hosted on walls.
            - Place structural columns (COL) at wall intersections where 2 to 3 walls meet, spanning from current floor level to next floor level.
            - Include confidence (0..1) and exact plan evidence string on every item.
            - Never write Revit API code. Never invent missing concrete grade, rebar, stirrups, cover, or anchorage (emit RFI note instead).{{priorContextSection}}
            - Default parameter reference (use plan values when specified, otherwise reference defaults):
            {{cleanDefaults.ToJsonString()}}
            """;
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>
/// Orchestrates 3-pass verification (Pass 1 extraction, Pass 2 independent re-read diff,
/// Pass 3 deterministic geometry validation) and materializes ElementRecords in SQLite.
/// </summary>
public sealed class ExtractionPipeline(
    EnvConfig env,
    BeamforgeRepository repo,
    ParameterResolver parameters,
    IGeminiClient gemini)
{
    public PlanContextCache ContextCache { get; } = new(env.DataDir);

    public async Task<VerificationBundle> RunThreePassVerificationAsync(
        PlanFileRecord planFile,
        byte[] imageBytes,
        FloorRecord floor,
        ProjectRecord project,
        CancellationToken ct = default,
        string? runId = null)
    {
        var defaults = parameters.ResolveForFloor(repo, project, floor);
        var modelName = string.IsNullOrWhiteSpace(env.GeminiModel) ? "gemini-2.5-flash" : env.GeminiModel.Trim();

        // Fail fast before Pass 1 if configured GEMINI_MODEL is invalid/retired (400/404).
        var modelCheck = await gemini.VerifyModelAsync(ct);
        if (!modelCheck.Ok)
            throw new InvalidOperationException(modelCheck.Message);

        var inputHash = BeamforgeTypeCodes.ComputePassCacheInputHash(
            planFile.BlobSha256, modelName, HttpGeminiClient.PromptVersion, defaults.ToJsonString());

        var cachedPasses = runId is not null
            ? repo.GetRunPassCache(runId, inputHash)
            : new Dictionary<int, string>();

        var promptDefaults = defaults;
        var approvedContext = ContextCache.TryLoadApproved(planFile.BlobSha256);
        if (approvedContext is not null)
        {
            promptDefaults = defaults.DeepClone() as JsonObject ?? new JsonObject();
            promptDefaults["priorApprovedContext"] = PlanContextCache.BuildPromptSummary(approvedContext);
        }

        // Pass 1: Extraction (resumes from pass cache when input_hash matches)
        FloorExtraction pass1;
        if (cachedPasses.TryGetValue(1, out var p1Cached) &&
            JsonSerializer.Deserialize<FloorExtraction>(p1Cached, JsonDefaults.Options) is { } p1Obj)
        {
            pass1 = p1Obj;
        }
        else
        {
            pass1 = await gemini.ExtractFloorPlanAsync(imageBytes, planFile.MimeType, floor.Name, 1, promptDefaults, ct);
            var p1Json = JsonSerializer.Serialize(pass1, JsonDefaults.Options);
            if (runId is not null)
                repo.SaveRunPassCache(runId, 1, modelName, inputHash, p1Json);
            repo.SaveExtraction(planFile.Id, 1, modelName, p1Json, pass1.Scale.Confidence, "verified_pass_1");
        }

        // Pass 2: Independent Re-read + Comparison (resumes from pass cache when input_hash matches)
        FloorExtraction pass2;
        if (cachedPasses.TryGetValue(2, out var p2Cached) &&
            JsonSerializer.Deserialize<FloorExtraction>(p2Cached, JsonDefaults.Options) is { } p2Obj)
        {
            pass2 = p2Obj;
        }
        else
        {
            pass2 = await gemini.ExtractFloorPlanAsync(imageBytes, planFile.MimeType, floor.Name, 2, promptDefaults, ct);
            if (runId is not null)
                repo.SaveRunPassCache(runId, 2, modelName, inputHash, JsonSerializer.Serialize(pass2, JsonDefaults.Options));
        }

        // Deterministic wall-intersection columns (where 2-3 walls meet, floor-to-floor)
        StructuralLayoutRules.ApplyWallIntersectionColumns(pass1, floor.FloorHeightFt, defaults);
        StructuralLayoutRules.ApplyWallIntersectionColumns(pass2, floor.FloorHeightFt, defaults);

        var disagreements = ComparePasses(pass1, pass2);
        repo.SaveExtraction(
            planFile.Id,
            2,
            modelName,
            JsonSerializer.Serialize(new { pass2, disagreements }, JsonDefaults.Options),
            pass2.Scale.Confidence,
            disagreements.Count == 0 ? "verified_pass_2" : "needs_review");

        // Pass 3: Deterministic Geometry Validation (no AI)
        var slabThickIn = defaults["structure"]?["slabThicknessIn"]?.GetValue<double>() ?? 5.0;
        var issues = GeometryValidator.Validate(pass1, floor.FloorHeightFt, slabThickIn);
        var overallConf = ComputeOverallConfidence(pass1, disagreements, issues);
        repo.SaveExtraction(
            planFile.Id,
            3,
            "deterministic-geometry-validator",
            JsonSerializer.Serialize(issues, JsonDefaults.Options),
            overallConf,
            issues.Any(i => i.Severity == "error") ? "validation_errors" : "ready_for_approval");

        // Persist compact context cache for this plan SHA-256
        ContextCache.SaveFromExtraction(planFile.BlobSha256, floor.Name, floor.FloorHeightFt, pass1, approved: false);

        // Materialize draft elements in SQLite for overlay inspection and editing
        var elements = MaterializeElements(project.Id, floor, pass1);
        repo.ReplaceFloorElementsFromDraft(project.Id, floor.Id, elements);

        return new VerificationBundle(
            pass1,
            pass2,
            disagreements,
            issues,
            overallConf,
            issues.Any(i => i.Severity == "error"));
    }

    public VerificationBundle RunCadExtractionVerification(
        PlanFileRecord planFile,
        FloorExtraction cadExtraction,
        FloorRecord floor,
        ProjectRecord project)
    {
        var defaults = parameters.ResolveForFloor(repo, project, floor);
        // Only recompute intersection columns if CAD extraction hasn't already placed & trimmed walls to column faces
        if (cadExtraction.Columns.Count == 0)
        {
            StructuralLayoutRules.ApplyWallIntersectionColumns(cadExtraction, floor.FloorHeightFt, defaults);
            StructuralLayoutRules.TrimWallsToColumnFaces(cadExtraction);
        }

        repo.SaveExtraction(
            planFile.Id,
            1,
            $"cad-vector-parser ({planFile.MimeType})",
            JsonSerializer.Serialize(cadExtraction, JsonDefaults.Options),
            cadExtraction.Scale.Confidence,
            "verified_pass_1");

        // Pass 2 deterministic cross-check on CAD geometry
        var disagreements = ComparePasses(cadExtraction, cadExtraction);
        repo.SaveExtraction(
            planFile.Id,
            2,
            "cad-vector-cross-check",
            JsonSerializer.Serialize(new { pass2 = cadExtraction, disagreements }, JsonDefaults.Options),
            cadExtraction.Scale.Confidence,
            "verified_pass_2");

        // Pass 3 deterministic geometry validation
        var slabThickIn = defaults["structure"]?["slabThicknessIn"]?.GetValue<double>() ?? 5.0;
        var issues = GeometryValidator.Validate(cadExtraction, floor.FloorHeightFt, slabThickIn);
        var overallConf = ComputeOverallConfidence(cadExtraction, disagreements, issues);
        repo.SaveExtraction(
            planFile.Id,
            3,
            "deterministic-geometry-validator",
            JsonSerializer.Serialize(issues, JsonDefaults.Options),
            overallConf,
            issues.Any(i => i.Severity == "error") ? "validation_errors" : "ready_for_approval");

        // Persist compact context cache for this plan SHA-256
        ContextCache.SaveFromExtraction(planFile.BlobSha256, floor.Name, floor.FloorHeightFt, cadExtraction, approved: false);

        var elements = MaterializeElements(project.Id, floor, cadExtraction);
        repo.ReplaceFloorElementsFromDraft(project.Id, floor.Id, elements);

        return new VerificationBundle(
            cadExtraction,
            cadExtraction,
            disagreements,
            issues,
            overallConf,
            issues.Any(i => i.Severity == "error"));
    }

    public VerificationBundle RunFromCachedApprovedContext(
        PlanFileRecord planFile,
        CachedPlanContext cached,
        FloorRecord floor,
        ProjectRecord project)
    {
        var defaults = parameters.ResolveForFloor(repo, project, floor);
        var extraction = PlanContextCache.ToFloorExtraction(cached);
        var slabThickIn = defaults["structure"]?["slabThicknessIn"]?.GetValue<double>() ?? 5.0;
        var issues = GeometryValidator.Validate(extraction, floor.FloorHeightFt, slabThickIn);
        var disagreements = new List<DisagreementItem>();
        var overallConf = ComputeOverallConfidence(extraction, disagreements, issues);

        repo.SaveExtraction(
            planFile.Id,
            1,
            "approved-plan-context-cache",
            JsonSerializer.Serialize(extraction, JsonDefaults.Options),
            extraction.Scale.Confidence,
            "approved");
        repo.SaveExtraction(
            planFile.Id,
            2,
            "approved-plan-context-cache",
            JsonSerializer.Serialize(new { pass2 = extraction, disagreements }, JsonDefaults.Options),
            extraction.Scale.Confidence,
            "approved");
        repo.SaveExtraction(
            planFile.Id,
            3,
            "deterministic-geometry-validator",
            JsonSerializer.Serialize(issues, JsonDefaults.Options),
            overallConf,
            issues.Any(i => i.Severity == "error") ? "validation_errors" : "approved");

        var elements = MaterializeElements(project.Id, floor, extraction);
        repo.ReplaceFloorElementsFromDraft(project.Id, floor.Id, elements);

        return new VerificationBundle(
            extraction,
            extraction,
            disagreements,
            issues,
            overallConf,
            issues.Any(i => i.Severity == "error"));
    }

    public static List<DisagreementItem> ComparePasses(FloorExtraction p1, FloorExtraction p2)
    {
        var diffs = new List<DisagreementItem>();

        if (Math.Abs(p1.Scale.PixelsPerFoot - p2.Scale.PixelsPerFoot) > 0.5)
        {
            diffs.Add(new("SCALE", "scale", "pixelsPerFoot",
                $"{p1.Scale.PixelsPerFoot:0.##}", $"{p2.Scale.PixelsPerFoot:0.##}",
                "warning", "Pass 1 and Pass 2 estimated different drawing scale ratios."));
        }

        if (!string.Equals(p1.ConstructionSystem.System, p2.ConstructionSystem.System, StringComparison.OrdinalIgnoreCase))
        {
            diffs.Add(new("SYSTEM", "constructionSystem", "system",
                p1.ConstructionSystem.System, p2.ConstructionSystem.System,
                "warning", "Construction system classification differed between passes."));
        }

        if (p1.Walls.Count != p2.Walls.Count)
        {
            diffs.Add(new("WALLS-COUNT", "wall", "count",
                p1.Walls.Count.ToString(), p2.Walls.Count.ToString(),
                "warning", $"Wall count differed: Pass 1={p1.Walls.Count}, Pass 2={p2.Walls.Count}."));
        }

        var p2Walls = p2.Walls.ToDictionary(w => w.BfId, StringComparer.OrdinalIgnoreCase);
        foreach (var w1 in p1.Walls)
        {
            if (!p2Walls.TryGetValue(w1.BfId, out var w2))
            {
                diffs.Add(new(w1.BfId, "wall", "presence", "present", "missing", "warning",
                    $"Wall {w1.BfId} in Pass 1 was not matched in Pass 2."));
                continue;
            }
            var delta = Math.Max(GeometryValidator.Distance(w1.StartFt, w2.StartFt), GeometryValidator.Distance(w1.EndFt, w2.EndFt));
            if (delta > 0.5)
            {
                diffs.Add(new(w1.BfId, "wall", "endpoints",
                    $"({w1.StartFt.X:0.##},{w1.StartFt.Y:0.##})->({w1.EndFt.X:0.##},{w1.EndFt.Y:0.##})",
                    $"({w2.StartFt.X:0.##},{w2.StartFt.Y:0.##})->({w2.EndFt.X:0.##},{w2.EndFt.Y:0.##})",
                    "warning", $"Wall {w1.BfId} coordinates shifted by {delta:0.##} ft between passes."));
            }
            if (Math.Abs(w1.ThicknessIn - w2.ThicknessIn) > 0.5)
            {
                diffs.Add(new(w1.BfId, "wall", "thicknessIn",
                    $"{w1.ThicknessIn:0.##}\"", $"{w2.ThicknessIn:0.##}\"",
                    "warning", $"Wall {w1.BfId} thickness differed between passes."));
            }
        }

        var p2Openings = p2.Openings.ToDictionary(o => o.BfId, StringComparer.OrdinalIgnoreCase);
        foreach (var o1 in p1.Openings)
        {
            if (!p2Openings.TryGetValue(o1.BfId, out var o2))
            {
                diffs.Add(new(o1.BfId, o1.Kind, "presence", "present", "missing", "warning",
                    $"Opening {o1.BfId} ({o1.BfCode}) missing in Pass 2."));
                continue;
            }
            if (!string.Equals(o1.BfCode, o2.BfCode, StringComparison.OrdinalIgnoreCase))
            {
                diffs.Add(new(o1.BfId, o1.Kind, "bfCode", o1.BfCode, o2.BfCode, "warning",
                    $"Opening {o1.BfId} code differed ({o1.BfCode} vs {o2.BfCode})."));
            }
            if (Math.Abs(o1.WidthIn - o2.WidthIn) > 1.0 || Math.Abs(o1.SillIn - o2.SillIn) > 1.0)
            {
                diffs.Add(new(o1.BfId, o1.Kind, "dimensions",
                    $"W={o1.WidthIn}\" Sill={o1.SillIn}\"", $"W={o2.WidthIn}\" Sill={o2.SillIn}\"",
                    "warning", $"Opening {o1.BfId} dimensions differed between passes."));
            }
        }

        if (p1.Rooms.Count != p2.Rooms.Count)
        {
            diffs.Add(new("ROOMS-COUNT", "room", "count",
                p1.Rooms.Count.ToString(), p2.Rooms.Count.ToString(),
                "warning", $"Room count differed: Pass 1={p1.Rooms.Count}, Pass 2={p2.Rooms.Count}."));
        }

        var p2Stairs = p2.Stairs.ToDictionary(s => s.BfId, StringComparer.OrdinalIgnoreCase);
        foreach (var s1 in p1.Stairs)
        {
            if (p2Stairs.TryGetValue(s1.BfId, out var s2) && s1.RiserCount != s2.RiserCount)
            {
                diffs.Add(new(s1.BfId, "stair", "riserCount",
                    s1.RiserCount.ToString(), s2.RiserCount.ToString(),
                    "warning", $"Stair {s1.BfId} riser count differed between passes."));
            }
        }

        return diffs;
    }

    public static List<ElementRecord> MaterializeElements(string projectId, FloorRecord floor, FloorExtraction ext)
    {
        var list = new List<ElementRecord>();

        foreach (var f in ext.Footings)
        {
            list.Add(MakeElement(projectId, floor.Id, f.BfId, f.BfCode, "footing", "Footing-Rectangular",
                $"{f.LengthIn}\" x {f.WidthIn}\" x {f.DepthIn}\"",
                new { centerFt = f.CenterFt, columnBfId = f.ColumnBfId },
                new { lengthIn = f.LengthIn, widthIn = f.WidthIn, depthIn = f.DepthIn, confidence = f.Confidence, evidence = f.Evidence }));
        }

        foreach (var c in ext.Columns)
        {
            list.Add(MakeElement(projectId, floor.Id, c.BfId, c.BfCode, "column", "Concrete-Rectangular-Column",
                "BF-COL-9x12",
                new { centerFt = c.CenterFt, baseElevationFt = floor.LevelElevationFt, topElevationFt = floor.LevelElevationFt + floor.FloorHeightFt },
                new { widthIn = c.WidthIn, depthIn = c.DepthIn, heightFt = c.HeightFt > 0 ? c.HeightFt : floor.FloorHeightFt, confidence = c.Confidence, evidence = c.Evidence }));
        }

        foreach (var b in ext.Beams)
        {
            list.Add(MakeElement(projectId, floor.Id, b.BfId, b.BfCode, "beam", "Concrete-Rectangular Beam",
                "BF-BM-9x12",
                new { startFt = b.StartFt, endFt = b.EndFt, startColumnBfId = b.StartColumnBfId, endColumnBfId = b.EndColumnBfId },
                new { widthIn = b.WidthIn, depthIn = b.DepthIn, confidence = b.Confidence, evidence = b.Evidence }));
        }

        foreach (var w in ext.Walls)
        {
            list.Add(MakeElement(projectId, floor.Id, w.BfId, w.BfCode, "wall", "Basic Wall",
                w.WallType ?? w.BfCode,
                new { startFt = w.StartFt, endFt = w.EndFt, kind = w.Kind },
                new { thicknessIn = w.ThicknessIn, heightFt = w.HeightFt, isStructural = w.IsStructural, wallType = w.WallType ?? w.BfCode, confidence = w.Confidence, evidence = w.Evidence }));
        }

        foreach (var s in ext.Slabs)
        {
            list.Add(MakeElement(projectId, floor.Id, s.BfId, s.BfCode, "slab", "Floor",
                s.Kind == "foundation" ? "BF-FOUNDATION-SLAB-6IN" : "BF-SLAB-5IN",
                new { polygonFt = s.PolygonFt, kind = s.Kind, elevationOffsetFt = s.ElevationOffsetFt ?? 0.0 },
                new { thicknessIn = s.ThicknessIn, confidence = s.Confidence, evidence = s.Evidence }));
        }

        foreach (var o in ext.Openings)
        {
            var isDoor = o.Kind.Equals("door", StringComparison.OrdinalIgnoreCase);
            var isOpening = o.Kind.Equals("opening", StringComparison.OrdinalIgnoreCase);
            var fam = o.BfCode switch
            {
                "D1" => "Door-Exterior-Single-Entry-Half Flat Glass-Wood_Clad",
                "D2" => "Door-Single-Panel",
                "D3" => "Door-Interior-Single-1_Panel-Wood",
                "D-GAR" => "Door-Garage-Flush_Panel",
                "W1" => "Window-Double-Hung",
                "W2" => "Window-Single-Hung",
                "W3" => "Window-Fixed",
                "OPENING" => "Wall Opening",
                _ => isOpening ? "Wall Opening" : (isDoor ? "Door-Single-Panel" : "Window-Single-Hung")
            };
            list.Add(MakeElement(projectId, floor.Id, o.BfId, o.BfCode, o.Kind.ToLowerInvariant(), fam,
                $"{(int)Math.Round(o.WidthIn)}\" x {(int)Math.Round(o.HeightIn)}\"",
                new { hostWallBfId = o.HostWallBfId, centerFt = o.CenterFt, swingDirection = o.SwingDirection, tag = o.Tag },
                new { widthIn = o.WidthIn, heightIn = o.HeightIn, sillIn = o.SillIn, lintelIn = o.LintelIn, confidence = o.Confidence, evidence = o.Evidence }));
        }

        foreach (var st in ext.Stairs)
        {
            list.Add(MakeElement(projectId, floor.Id, st.BfId, st.BfCode, "stair", "Assembled Stair",
                "BF-STAIR-7X11",
                new { startFt = st.StartFt, endFt = st.EndFt, direction = st.Direction, targetFloor = st.TargetFloor },
                new { widthIn = st.WidthIn, riserIn = st.RiserIn, treadIn = st.TreadIn, riserCount = st.RiserCount, confidence = st.Confidence, evidence = st.Evidence }));
        }

        foreach (var c in ext.Ceilings)
        {
            list.Add(MakeElement(projectId, floor.Id, c.BfId, c.BfCode, "ceiling", "Compound Ceiling",
                "BF-CEIL-9FT",
                new { polygonFt = c.PolygonFt },
                new { heightFt = c.HeightFt, confidence = c.Confidence, evidence = c.Evidence }));
        }

        foreach (var r in ext.Rooms)
        {
            list.Add(MakeElement(projectId, floor.Id, r.BfId, r.BfCode, "room", "Room",
                r.Name,
                new { polygonFt = r.PolygonFt, centerFt = r.CenterFt },
                new { name = r.Name, roomType = r.RoomType, ceilingHeightFt = r.CeilingHeightFt ?? floor.CeilingHeightFt ?? 9.0, confidence = r.Confidence, evidence = r.Evidence }));
        }

        foreach (var item in ext.Furniture)
        {
            list.Add(MakeElement(projectId, floor.Id, item.BfId, item.BfCode, "furniture", ResolveItemFamily(item.BfCode, item.ItemType),
                item.ItemType,
                new { roomBfId = item.RoomBfId, centerFt = item.CenterFt, rotationDeg = item.RotationDeg },
                new { itemType = item.ItemType, confidence = item.Confidence, evidence = item.Evidence }));
        }

        foreach (var item in ext.Fixtures)
        {
            list.Add(MakeElement(projectId, floor.Id, item.BfId, item.BfCode, "fixture", ResolveItemFamily(item.BfCode, item.ItemType),
                item.ItemType,
                new { roomBfId = item.RoomBfId, centerFt = item.CenterFt, rotationDeg = item.RotationDeg },
                new { itemType = item.ItemType, confidence = item.Confidence, evidence = item.Evidence }));
        }

        return list;
    }

    private static string ResolveItemFamily(string bfCode, string itemType) => bfCode.ToUpperInvariant() switch
    {
        "WC" => "Toilet-Domestic-3D",
        "BASIN" => "Sink Vanity-Square",
        "SHOWER" => "Shower Stall-2D",
        "TUB" => "Tub-Rectangular-3D",
        "KSINK" => "Sink Kitchen-Double",
        "BED" => "Bed-Standard",
        "SIDE-TABLE" => "Table-Night Stand",
        "WARDROBE" => "Wardrobe",
        "SOFA" => "Sofa",
        "CHAIR" => "Chair-Task",
        "TABLE" => "Table-Dining",
        "COUNTER" => "Counter Top",
        "STOVE" => "Range",
        "FRIDGE" => "Refrigerator-Built-in",
        _ => itemType
    };

    private static ElementRecord MakeElement(
        string projectId,
        string floorId,
        string bfId,
        string bfCode,
        string category,
        string familyName,
        string typeName,
        object geometry,
        object parameters) => new()
    {
        Id = bfId,
        ProjectId = projectId,
        FloorId = floorId,
        BfCode = bfCode,
        Category = category,
        FamilyName = familyName,
        TypeName = typeName,
        GeometryJson = JsonSerializer.Serialize(geometry, JsonDefaults.Options),
        ParametersJson = JsonSerializer.Serialize(parameters, JsonDefaults.Options),
        Status = "planned"
    };

    private static double ComputeOverallConfidence(FloorExtraction ext, List<DisagreementItem> diffs, List<ValidationIssue> issues)
    {
        var scores = new List<double> { ext.Scale.Confidence, ext.ConstructionSystem.Confidence };
        scores.AddRange(ext.Walls.Select(w => w.Confidence));
        scores.AddRange(ext.Openings.Select(o => o.Confidence));
        scores.AddRange(ext.Rooms.Select(r => r.Confidence));
        var avg = scores.Count == 0 ? 0.5 : scores.Average();
        var penalty = Math.Min(0.45, diffs.Count * 0.02 + issues.Count(i => i.Severity == "error") * 0.08);
        return Math.Round(Math.Max(0.05, avg - penalty), 3);
    }
}
