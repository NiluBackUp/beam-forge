using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Configuration;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;

namespace Beamforge.Core.AI;

/// <summary>
/// Single provider interface shared across Gemini and optional Meta Muse AI.
/// Pipeline, pass cache, heartbeat, watchdog, cancel, validation, and retry policy are shared.
/// </summary>
public interface IExtractionProvider
{
    string ProviderName { get; }
    string ConfiguredModel { get; }
    Task<ModelCheckResult> VerifyModelAsync(CancellationToken ct = default);
    Task<FloorExtraction> ExtractPlanAsync(
        byte[] imageBytes,
        string mimeType,
        string floorName,
        int passNumber,
        JsonObject defaults,
        CancellationToken ct);
    Task<string> InterpretInstructionAsync(string instruction, JsonObject currentDefaults, CancellationToken ct);
}

public static class SchemaTranslator
{
    /// <summary>Gemini native responseSchema (uppercase types).</summary>
    public static object ToGeminiSchema() => HttpGeminiClient.BuildExtractionResponseSchema();

    /// <summary>
    /// Translates the single Beamforge extraction schema into OpenAI/Muse strict JSON Schema format
    /// (lowercase JSON Schema types + additionalProperties: false on every object node).
    /// </summary>
    public static JsonObject ToOpenAiJsonSchema()
    {
        var raw = JsonSerializer.SerializeToNode(HttpGeminiClient.BuildExtractionResponseSchema(), JsonDefaults.Options);
        var normalized = NormalizeNodeForJsonSchema(raw) as JsonObject ?? new JsonObject();
        return new JsonObject
        {
            ["type"] = "json_schema",
            ["json_schema"] = new JsonObject
            {
                ["name"] = "beamforge_extraction",
                ["strict"] = true,
                ["schema"] = normalized
            }
        };
    }

    private static JsonNode? NormalizeNodeForJsonSchema(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var outObj = new JsonObject();
            bool isObjectType = false;
            foreach (var kv in obj)
            {
                if (kv.Key.Equals("type", StringComparison.OrdinalIgnoreCase) && kv.Value is JsonValue tv &&
                    tv.TryGetValue<string>(out var typeName))
                {
                    var lower = typeName.ToLowerInvariant();
                    outObj[kv.Key] = lower;
                    if (lower == "object") isObjectType = true;
                }
                else
                {
                    outObj[kv.Key] = NormalizeNodeForJsonSchema(kv.Value);
                }
            }
            if (isObjectType && !outObj.ContainsKey("additionalProperties"))
                outObj["additionalProperties"] = false;
            return outObj;
        }
        if (node is JsonArray arr)
        {
            var outArr = new JsonArray();
            foreach (var item in arr)
                outArr.Add(NormalizeNodeForJsonSchema(item));
            return outArr;
        }
        return node?.DeepClone();
    }
}

public static class AiSecretRedactor
{
    public static string Redact(string text, params string?[] secrets)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var res = text;
        foreach (var s in secrets)
        {
            if (!string.IsNullOrWhiteSpace(s) && s.Length >= 4)
                res = res.Replace(s, "[REDACTED]");
        }
        return res;
    }
}

public static class AiProviderFactory
{
    public static IGeminiClient Create(EnvConfig env, HttpClient? httpClient = null) =>
        CreateByName(env.AiProvider, env, httpClient);

    public static IGeminiClient CreateByName(string providerName, EnvConfig env, HttpClient? httpClient = null)
    {
        var p = (providerName ?? "gemini").Trim().ToLowerInvariant();
        if (!env.AiAllowNonFreeProviders && ProviderCapabilityRegistry.IsBlockedByFreeOnlyRule(p, out var blockReason))
            throw new InvalidOperationException(blockReason);

        return p switch
        {
            "" or "gemini" => new HttpGeminiClient(env, httpClient),
            "groq" => OpenAiCompatibleFreeProvider.CreateGroq(env, httpClient),
            "openrouter" => OpenAiCompatibleFreeProvider.CreateOpenRouter(env, httpClient),
            "zai" => OpenAiCompatibleFreeProvider.CreateZai(env, httpClient),
            "cloudflare" => OpenAiCompatibleFreeProvider.CreateCloudflare(env, httpClient),
            "sambanova" => OpenAiCompatibleFreeProvider.CreateSambaNova(env, httpClient),
            "ollama" => OpenAiCompatibleFreeProvider.CreateOllama(env, httpClient),
            "muse" => new HttpMuseClient(env, httpClient), // dormant unless explicitly selected
            _ => throw new InvalidOperationException(
                $"Unsupported AI_PROVIDER='{p}'. Expected one of: gemini, zai, groq, openrouter, cloudflare, sambanova, ollama, muse.")
        };
    }

    public static FallbackProviderChain CreateFallbackChain(
        EnvConfig env,
        HttpClient? httpClient = null,
        Action<FallbackEvent>? onFallback = null)
    {
        var ordered = new List<string>();
        var primary = string.IsNullOrWhiteSpace(env.AiProvider) ? "gemini" : env.AiProvider.Trim().ToLowerInvariant();
        ordered.Add(primary);
        foreach (var item in env.AiFallbackChain)
        {
            // Keep Muse dormant and block dead/non-free providers in automatic fallback
            if (item == "muse" && primary != "muse") continue;
            if (!env.AiAllowNonFreeProviders && ProviderCapabilityRegistry.IsBlockedByFreeOnlyRule(item, out _)) continue;
            if (!ordered.Contains(item, StringComparer.OrdinalIgnoreCase))
                ordered.Add(item);
        }
        var providers = ordered
            .Select(name => (IExtractionProvider)CreateByName(name, env, httpClient))
            .ToList();
        return new FallbackProviderChain(providers, onFallback);
    }

    public static bool IsProviderConfigured(string name, EnvConfig env) => name.ToLowerInvariant() switch
    {
        "gemini" => !string.IsNullOrWhiteSpace(env.GeminiApiKey),
        "groq" => !string.IsNullOrWhiteSpace(env.GroqApiKey),
        "openrouter" => !string.IsNullOrWhiteSpace(env.OpenRouterApiKey),
        "zai" => !string.IsNullOrWhiteSpace(env.ZaiApiKey),
        "cloudflare" => !string.IsNullOrWhiteSpace(env.CloudflareApiToken) && !string.IsNullOrWhiteSpace(env.CloudflareAccountId),
        "sambanova" => !string.IsNullOrWhiteSpace(env.SambaNovaApiKey),
        "ollama" => !string.IsNullOrWhiteSpace(env.OllamaBaseUrl),
        "muse" => !string.IsNullOrWhiteSpace(env.ModelApiKey),
        _ => false
    };
}

/// <summary>
/// Optional Meta Muse AI provider (OpenAI-compatible multimodal API at MUSE_API_BASE_URL).
/// Shares extraction prompt, validation, max-1 repair rule, and retry policy with Gemini.
/// </summary>
public sealed class HttpMuseClient(EnvConfig env, HttpClient? httpClient = null) : IGeminiClient, IExtractionProvider
{
    private readonly HttpClient _http = httpClient ?? new HttpClient();
    // Minimal 1x1 white PNG used to confirm vision capability on VerifyModelAsync
    private const string ProbePngDataUrl =
        "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC";

    public string ProviderName => "muse";
    public string ConfiguredModel => string.IsNullOrWhiteSpace(env.MuseModel) ? "muse-spark-1.3" : env.MuseModel.Trim();

    private string SafeBody(string body) =>
        AiSecretRedactor.Redact(HttpGeminiClient.Truncate(body ?? "", 300), env.ModelApiKey, env.GeminiApiKey);

    public async Task<ModelCheckResult> VerifyModelAsync(CancellationToken ct = default)
    {
        var model = ConfiguredModel;
        if (string.IsNullOrWhiteSpace(env.ModelApiKey))
            return new ModelCheckResult(false, 0, model, "MODEL_API_KEY is not configured in .env for AI_PROVIDER=muse.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(env.GeminiTimeoutSeconds, 10, 60)));

        // Step 1: metadata check
        var metaUrl = $"{env.MuseApiBaseUrl}/models/{Uri.EscapeDataString(model)}";
        using (var metaReq = new HttpRequestMessage(HttpMethod.Get, metaUrl))
        {
            metaReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", env.ModelApiKey);
            using var metaResp = await _http.SendAsync(metaReq, cts.Token);
            var metaBody = await metaResp.Content.ReadAsStringAsync(cts.Token);
            if (!metaResp.IsSuccessStatusCode)
            {
                var code = (int)metaResp.StatusCode;
                return new ModelCheckResult(false, code, model,
                    $"Muse model '{model}' failed verification (HTTP {code}): {SafeBody(metaBody)}. Check MUSE_MODEL and MODEL_API_KEY in .env.");
            }
        }

        // Step 2: real minimal vision probe (metadata-only 200 is NOT enough — catches deprecated/text-only models!)
        var chatUrl = $"{env.MuseApiBaseUrl}/chat/completions";
        var probePayload = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0,
            ["max_tokens"] = 16,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = "Reply OK." },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = ProbePngDataUrl }
                        }
                    }
                }
            }
        };
        using (var probeReq = new HttpRequestMessage(HttpMethod.Post, chatUrl))
        {
            probeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", env.ModelApiKey);
            probeReq.Content = new StringContent(probePayload.ToJsonString(JsonDefaults.Options), Encoding.UTF8, "application/json");
            using var probeResp = await _http.SendAsync(probeReq, cts.Token);
            var probeBody = await probeResp.Content.ReadAsStringAsync(cts.Token);
            if (!probeResp.IsSuccessStatusCode)
            {
                var code = (int)probeResp.StatusCode;
                return new ModelCheckResult(false, code, model,
                    $"Muse model '{model}' passed metadata check but failed vision probe (HTTP {code}): {SafeBody(probeBody)}. Check MUSE_MODEL in .env.");
            }
            return new ModelCheckResult(true, (int)probeResp.StatusCode, model, $"Muse model '{model}' verified with live vision probe.");
        }
    }

    public Task<FloorExtraction> ExtractPlanAsync(
        byte[] imageBytes, string mimeType, string floorName, int passNumber, JsonObject defaults, CancellationToken ct) =>
        ExtractFloorPlanAsync(imageBytes, mimeType, floorName, passNumber, defaults, ct);

    public async Task<FloorExtraction> ExtractFloorPlanAsync(
        byte[] imageBytes,
        string mimeType,
        string floorName,
        int passNumber,
        JsonObject defaults,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(env.ModelApiKey))
            throw new InvalidOperationException("MODEL_API_KEY is not configured in .env for AI_PROVIDER=muse.");

        var normMime = (mimeType ?? "image/jpeg").Trim().ToLowerInvariant();
        if (normMime == "application/pdf")
        {
            throw new NotSupportedException(
                "AI_PROVIDER=muse image extraction requires a rasterized PNG/JPEG image; convert PDF pages to PNG before calling Muse.");
        }

        var model = ConfiguredModel;
        var maxRetries = Math.Max(1, env.GeminiMaxRetries);
        var attemptTimeout = TimeSpan.FromSeconds(Math.Max(10, env.GeminiTimeoutSeconds));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(15, env.GeminiRunDeadlineSeconds));
        var systemPrompt = HttpGeminiClient.BuildExtractionPrompt(floorName, defaults, isSecondPass: passNumber != 1);
        var dataUrl = $"data:{normMime};base64,{Convert.ToBase64String(imageBytes)}";

        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = systemPrompt },
                    new JsonObject
                    {
                        ["type"] = "image_url",
                        ["image_url"] = new JsonObject { ["url"] = dataUrl }
                    }
                }
            }
        };

        var rawJson = await SendChatWithPolicyAsync(model, messages, includeStrictSchema: true, maxRetries, attemptTimeout, deadline, ct);
        var (parsed, errors) = HttpGeminiClient.TryValidateExtractionJson(rawJson);
        if (parsed is not null && errors.Count == 0)
            return parsed;

        // Exactly ONE schema repair call, identical to Gemini
        var repairPrompt =
            "Repair the JSON below to conform strictly to the Beamforge extraction schema. Return JSON only.\n\n" +
            "VALIDATION ERRORS:\n- " + string.Join("\n- ", errors) + "\n\nINVALID JSON:\n" + HttpGeminiClient.Truncate(rawJson, 20000);
        var repairMessages = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["content"] = repairPrompt }
        };
        var repairedJson = await SendChatWithPolicyAsync(model, repairMessages, includeStrictSchema: true, 1, attemptTimeout, deadline, ct);
        var (repairedParsed, repairErrors) = HttpGeminiClient.TryValidateExtractionJson(repairedJson);
        if (repairedParsed is not null && repairErrors.Count == 0)
            return repairedParsed;

        throw new InvalidOperationException(
            $"Muse ({model}) extraction schema invalid after 1 repair attempt: {string.Join("; ", repairErrors)}");
    }

    public async Task<string> InterpretInstructionAsync(string instruction, JsonObject currentDefaults, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(env.ModelApiKey))
            throw new InvalidOperationException("MODEL_API_KEY is not configured in .env for AI_PROVIDER=muse.");
        var prompt =
            "Translate this structural parameter instruction into a strict JSON array patch (never Python code). " +
            "Each item: {scope,target,parameter,oldValue,newValue}. Current defaults:\n" +
            currentDefaults.ToJsonString(JsonDefaults.Options) + "\n\nInstruction:\n" + instruction;
        var msgs = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = prompt } };
        return await SendChatWithPolicyAsync(
            ConfiguredModel, msgs, includeStrictSchema: false,
            Math.Max(1, env.GeminiMaxRetries),
            TimeSpan.FromSeconds(Math.Max(10, env.GeminiTimeoutSeconds)),
            DateTimeOffset.UtcNow.AddSeconds(Math.Max(15, env.GeminiRunDeadlineSeconds)), ct);
    }

    public async Task<string> ProposeRepairAsync(string dynJson, string buildErrorsJson, CancellationToken ct)
    {
        var prompt = "Propose strict JSON repair actions only (never Python code).\nERRORS:\n" + buildErrorsJson +
                     "\nDYN:\n" + HttpGeminiClient.Truncate(dynJson, 24000);
        var msgs = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = prompt } };
        return await SendChatWithPolicyAsync(
            ConfiguredModel, msgs, includeStrictSchema: false, 1,
            TimeSpan.FromSeconds(Math.Max(10, env.GeminiTimeoutSeconds)),
            DateTimeOffset.UtcNow.AddSeconds(Math.Max(15, env.GeminiRunDeadlineSeconds)), ct);
    }

    public async Task<string> ThinkAndVerifyBeforeBuildAsync(string floorSummaryJson, CancellationToken ct)
    {
        var prompt = "Return strict JSON {approvedForBuild,confidence,thinkingSteps,warnings,recommendations} verifying build order.\n" +
                     HttpGeminiClient.Truncate(floorSummaryJson, 20000);
        var msgs = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = prompt } };
        return await SendChatWithPolicyAsync(
            ConfiguredModel, msgs, includeStrictSchema: false, 1,
            TimeSpan.FromSeconds(Math.Max(10, env.GeminiTimeoutSeconds)),
            DateTimeOffset.UtcNow.AddSeconds(Math.Max(15, env.GeminiRunDeadlineSeconds)), ct);
    }

    private async Task<string> SendChatWithPolicyAsync(
        string model,
        JsonArray messages,
        bool includeStrictSchema,
        int maxRetries,
        TimeSpan attemptTimeout,
        DateTimeOffset deadline,
        CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["model"] = model,
            ["temperature"] = 0,
            ["messages"] = messages
        };
        if (includeStrictSchema)
            payload["response_format"] = SchemaTranslator.ToOpenAiJsonSchema();

        var url = $"{env.MuseApiBaseUrl}/chat/completions";
        Exception? lastError = null;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException($"Muse ({model}) run exceeded overall deadline ({env.GeminiRunDeadlineSeconds}s).");

            var effectiveTimeout = remaining < attemptTimeout ? remaining : attemptTimeout;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(effectiveTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", env.ModelApiKey);
            req.Content = new StringContent(payload.ToJsonString(JsonDefaults.Options), Encoding.UTF8, "application/json");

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
                lastError = new InvalidOperationException(AiSecretRedactor.Redact(ex.Message, env.ModelApiKey, env.GeminiApiKey));
                await Task.Delay(HttpGeminiClient.ComputeBackoffWithJitter(attempt, null), ct);
                continue;
            }

            using (resp)
            {
                if (resp.IsSuccessStatusCode)
                    return ExtractChoiceContent(body);

                var status = (int)resp.StatusCode;
                var envHint = status == 401 ? "MODEL_API_KEY" : "MUSE_MODEL";
                var msg = status == 429
                    ? $"Muse quota/rate limit ({model}) returned HTTP 429: {SafeBody(body)}"
                    : $"Muse API ({model}) returned HTTP {status}: {SafeBody(body)}. Check {envHint} in .env.";

                // Fail fast on 400/401/403/404; retry ONLY 429/5xx honoring Retry-After
                if (!HttpGeminiClient.IsRetryableStatus(resp.StatusCode))
                    throw new InvalidOperationException(msg);

                lastError = new HttpRequestException(msg);
                if (attempt < maxRetries)
                {
                    await Task.Delay(HttpGeminiClient.ComputeBackoffWithJitter(attempt, resp.Headers.RetryAfter), ct);
                    continue;
                }
            }
        }
        throw new InvalidOperationException($"Muse ({model}) failed after {maxRetries} attempt(s): {lastError?.Message}", lastError);
    }

    private static string ExtractChoiceContent(string responseBody)
    {
        var root = JsonNode.Parse(responseBody) as JsonObject;
        var choices = root?["choices"] as JsonArray;
        var content = choices?[0]?["message"]?["content"];
        if (content is JsonValue v && v.TryGetValue<string>(out var s))
            return s;
        if (content is JsonArray arr && arr.Count > 0)
            return arr[0]?["text"]?.GetValue<string>() ?? "";
        return "";
    }
}
