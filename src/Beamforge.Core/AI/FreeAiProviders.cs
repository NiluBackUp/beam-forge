using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Configuration;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;

namespace Beamforge.Core.AI;

// --- Semantic classification contract (AI classifies CV geometry; NEVER invents coordinates) ---

public sealed record SemanticWallClassification(
    string CandidateId,
    string Kind, // "external" | "internal"
    string BfCode, // "W1" | "W2"
    bool IsStructural,
    double Confidence,
    string Reason);

public sealed record SemanticOpeningClassification(
    string CandidateId,
    string BfCode, // "D1" | "D2" | "D3" | "D-GAR" | "WIN1" | "WIN2" | "WIN3"
    string RoomAssignment,
    double Confidence,
    string Reason);

public sealed record SemanticRoomClassification(
    string RoomId,
    string Name,
    string RoomType,
    double Confidence,
    string Evidence);

public sealed record SemanticBeamInference(
    string Id,
    string FromColumnId,
    string ToColumnId,
    string Reason);

public sealed record SemanticClassificationResult(
    string Provider,
    string Model,
    string ConstructionSystem,
    List<string> WallNotes,
    List<SemanticWallClassification> Walls,
    List<SemanticOpeningClassification> Openings,
    List<SemanticRoomClassification> Rooms,
    List<SemanticBeamInference> InferredBeams,
    List<string> Warnings,
    string VoteType = "vision");

public sealed record FallbackEvent(
    DateTimeOffset TimestampUtc,
    string FailedProvider,
    string FailedModel,
    string Reason,
    string? NextProvider);

/// <summary>
/// Semantic-only helper: builds strict classification prompts from calibrated deterministic CV candidates
/// and merges classifications back onto locked CV coordinates (coordinates can never be invented or shifted).
/// </summary>
public static class SemanticClassificationLayer
{
    public static string BuildPrompt(CandidatePlanGeometry cv, string floorName, JsonObject defaults)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"You are a structural engineer classifying pre-detected CAD/CV geometry for '{floorName}'.");
        sb.AppendLine("CRITICAL RULE: DO NOT invent, delete, or move any coordinates. Classify ONLY the provided candidate IDs.");
        sb.AppendLine("Return strict JSON with keys: constructionSystem, wallNotes, walls[], openings[], rooms[], inferredBeams[].");
        sb.AppendLine("Short codes: W1=exterior wall, W2=interior partition, D1=main entry door, D2=interior door, D3=bath/utility door, D-GAR=garage overhead door, WIN1=primary window, WIN2=secondary window, WIN3=high/bath window.");
        sb.AppendLine($"Locked calibration: origin=({cv.OriginXPx:0.##},{cv.OriginYPx:0.##}) px, scale={cv.PixelsPerFoot:0.###} px/ft.");
        sb.AppendLine("Defaults: " + defaults.ToJsonString(JsonDefaults.Options));
        sb.AppendLine("\nCANDIDATE WALLS:");
        foreach (var w in cv.Walls)
            sb.AppendLine($"- {w.CandidateId}: {w.Orientation} ({w.StartFt.X:0.00},{w.StartFt.Y:0.00})->({w.EndFt.X:0.00},{w.EndFt.Y:0.00}) ft, thick={w.ThicknessIn:0.0}in, cvSuggest={w.SuggestedKind}, evidence={w.PixelEvidence}");
        sb.AppendLine("\nCANDIDATE COLUMNS:");
        foreach (var c in cv.Columns)
            sb.AppendLine($"- {c.CandidateId}: ({c.CenterFt.X:0.00},{c.CenterFt.Y:0.00}) ft, {c.WidthIn:0.0}x{c.DepthIn:0.0}in, src={c.Source}");
        sb.AppendLine("\nCANDIDATE OPENINGS:");
        foreach (var o in cv.Openings)
            sb.AppendLine($"- {o.CandidateId}: {o.Kind}, host={o.HostWallId}, ({o.CenterFt.X:0.00},{o.CenterFt.Y:0.00}) ft, width={o.WidthIn:0.0}in, swingArc={o.HasSwingArc}");
        sb.AppendLine("\nOCR TOKENS:");
        foreach (var t in cv.OcrTokens)
            sb.AppendLine($"- '{t.Text}' ({t.Category}) at ({t.CenterFt.X:0.00},{t.CenterFt.Y:0.00}) ft");
        return sb.ToString();
    }

    /// <summary>
    /// Ultra-compact classification prompt (&lt;1.5K text tokens) for tight free-tier TPM providers
    /// like Groq (8K TPM incl. 2K image tokens) and Z.ai (&lt;8K preferred). Drops verbose defaults/evidence.
    /// </summary>
    public static string BuildCompactPrompt(CandidatePlanGeometry cv, string floorName)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Classify locked CV IDs for '{floorName}'. Return JSON ONLY: {{constructionSystem,wallNotes[],walls:[{{candidateId,kind,bfCode,isStructural,confidence,reason}}],openings:[{{candidateId,bfCode,roomAssignment,confidence,reason}}],rooms:[],inferredBeams:[]}}.");
        sb.AppendLine("Wall kind MUST be 'external' (with bfCode 'W1') or 'internal' (with bfCode 'W2'). Openings: D1=entry, D2=int door, D3=bath/util, D-GAR=garage; WIN1/WIN2/WIN3=windows. NEVER invent IDs or coords.");
        sb.AppendLine("WALLS (id,orient,lenFt,thickIn,cvKind):");
        foreach (var w in cv.Walls)
        {
            double len = Math.Sqrt(Math.Pow(w.EndFt.X - w.StartFt.X, 2) + Math.Pow(w.EndFt.Y - w.StartFt.Y, 2));
            sb.AppendLine($"{w.CandidateId},{w.Orientation},{len:0.0},{w.ThicknessIn:0.0},{w.SuggestedKind}");
        }
        sb.AppendLine("OPENINGS (id,kind,host,wIn,arc):");
        foreach (var o in cv.Openings)
            sb.AppendLine($"{o.CandidateId},{o.Kind},{o.HostWallId},{o.WidthIn:0.0},{(o.HasSwingArc ? 1 : 0)}");
        return sb.ToString();
    }

    public static JsonObject BuildOpenAiSchema() => new()
    {
        ["type"] = "json_schema",
        ["json_schema"] = new JsonObject
        {
            ["name"] = "beamforge_semantic_classification",
            ["strict"] = true,
            ["schema"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray("constructionSystem", "wallNotes", "walls", "openings", "rooms", "inferredBeams"),
                ["properties"] = new JsonObject
                {
                    ["constructionSystem"] = new JsonObject { ["type"] = "string" },
                    ["wallNotes"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                    ["walls"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["additionalProperties"] = false,
                            ["required"] = new JsonArray("candidateId", "kind", "bfCode", "isStructural", "confidence", "reason"),
                            ["properties"] = new JsonObject
                            {
                                ["candidateId"] = new JsonObject { ["type"] = "string" },
                                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("external", "internal") },
                                ["bfCode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("W1", "W2") },
                                ["isStructural"] = new JsonObject { ["type"] = "boolean" },
                                ["confidence"] = new JsonObject { ["type"] = "number" },
                                ["reason"] = new JsonObject { ["type"] = "string" }
                            }
                        }
                    },
                    ["openings"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["additionalProperties"] = false,
                            ["required"] = new JsonArray("candidateId", "bfCode", "roomAssignment", "confidence", "reason"),
                            ["properties"] = new JsonObject
                            {
                                ["candidateId"] = new JsonObject { ["type"] = "string" },
                                ["bfCode"] = new JsonObject { ["type"] = "string" },
                                ["roomAssignment"] = new JsonObject { ["type"] = "string" },
                                ["confidence"] = new JsonObject { ["type"] = "number" },
                                ["reason"] = new JsonObject { ["type"] = "string" }
                            }
                        }
                    },
                    ["rooms"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["additionalProperties"] = false,
                            ["required"] = new JsonArray("roomId", "name", "roomType", "confidence", "evidence"),
                            ["properties"] = new JsonObject
                            {
                                ["roomId"] = new JsonObject { ["type"] = "string" },
                                ["name"] = new JsonObject { ["type"] = "string" },
                                ["roomType"] = new JsonObject { ["type"] = "string" },
                                ["confidence"] = new JsonObject { ["type"] = "number" },
                                ["evidence"] = new JsonObject { ["type"] = "string" }
                            }
                        }
                    },
                    ["inferredBeams"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["additionalProperties"] = false,
                            ["required"] = new JsonArray("id", "fromColumnId", "toColumnId", "reason"),
                            ["properties"] = new JsonObject
                            {
                                ["id"] = new JsonObject { ["type"] = "string" },
                                ["fromColumnId"] = new JsonObject { ["type"] = "string" },
                                ["toColumnId"] = new JsonObject { ["type"] = "string" },
                                ["reason"] = new JsonObject { ["type"] = "string" }
                            }
                        }
                    }
                }
            }
        }
    };

    /// <summary>
    /// Applies AI semantic labels ONLY onto the locked deterministic CV geometry.
    /// Every coordinate remains 100% pixel-derived via PlanTransform; unknown hallucinated IDs are dropped!
    /// </summary>
    public static FloorExtraction ApplyToLockedGeometry(
        CandidatePlanGeometry cv,
        SemanticClassificationResult sem,
        double wallHeightFt = 10.0)
    {
        var ext = cv.ToPreliminaryExtraction(wallHeightFt);
        ext.ConstructionSystem = new ConstructionSystemInfo(
            string.IsNullOrWhiteSpace(sem.ConstructionSystem) ? "masonry-concrete" : sem.ConstructionSystem,
            sem.WallNotes ?? [],
            0.85,
            $"Semantic classification by {sem.Provider}/{sem.Model} over locked CV geometry.");

        var wallMap = sem.Walls.ToDictionary(w => w.CandidateId, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ext.Walls.Count; i++)
        {
            var w = ext.Walls[i];
            if (wallMap.TryGetValue(w.BfId, out var cls))
            {
                bool isExt = cls.Kind.Equals("external", StringComparison.OrdinalIgnoreCase) || cls.BfCode.Equals("W1", StringComparison.OrdinalIgnoreCase);
                ext.Walls[i] = w with
                {
                    Kind = isExt ? "external" : "internal",
                    BfCode = isExt ? "W1" : "W2",
                    WallType = isExt ? "W1" : "W2",
                    IsStructural = cls.IsStructural || isExt,
                    Confidence = Math.Clamp(cls.Confidence, 0.1, 0.99),
                    Evidence = $"{w.Evidence} | {sem.Provider}: {cls.Reason}"
                };
            }
        }

        var opMap = sem.Openings.ToDictionary(o => o.CandidateId, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ext.Openings.Count; i++)
        {
            var o = ext.Openings[i];
            if (opMap.TryGetValue(o.BfId, out var cls))
            {
                ext.Openings[i] = o with
                {
                    BfCode = string.IsNullOrWhiteSpace(cls.BfCode) ? o.BfCode : cls.BfCode.ToUpperInvariant(),
                    Confidence = Math.Clamp(cls.Confidence, 0.1, 0.99),
                    Evidence = $"{o.Evidence} | {sem.Provider}: room={cls.RoomAssignment} {cls.Reason}"
                };
            }
        }

        // Only infer beams between REAL detected column IDs (never invent ghost columns!)
        var colById = cv.Columns.ToDictionary(c => c.CandidateId, StringComparer.OrdinalIgnoreCase);
        int bIdx = 1;
        foreach (var bm in sem.InferredBeams)
        {
            if (colById.TryGetValue(bm.FromColumnId, out var c1) && colById.TryGetValue(bm.ToColumnId, out var c2))
            {
                ext.Beams.Add(new ExtractedBeam(
                    $"SEM-BM-{bIdx++:00}", "B1", c1.CenterFt, c2.CenterFt,
                    10.0, 12.0, c1.CandidateId, c2.CandidateId, 0.80,
                    $"Inferred by {sem.Provider}: {bm.Reason}"));
            }
        }
        return ext;
    }

    public static (SemanticClassificationResult? Result, List<string> Errors) TryParseClassification(
        string json, string provider, string model)
    {
        var errs = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) { errs.Add("Empty semantic classification JSON."); return (null, errs); }
        try
        {
            var root = JsonNode.Parse(json) as JsonObject;
            if (root is null) { errs.Add("Semantic classification payload is not a JSON object."); return (null, errs); }

            var sys = root["constructionSystem"]?.GetValue<string>() ?? "masonry-concrete";
            var notes = (root["wallNotes"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() ?? [];
            var walls = new List<SemanticWallClassification>();
            if (root["walls"] is JsonArray wArr)
            {
                foreach (var item in wArr.OfType<JsonObject>())
                {
                    var id = item["candidateId"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    walls.Add(new SemanticWallClassification(
                        id,
                        item["kind"]?.GetValue<string>() ?? "internal",
                        item["bfCode"]?.GetValue<string>() ?? "W2",
                        item["isStructural"]?.GetValue<bool>() ?? false,
                        item["confidence"]?.GetValue<double>() ?? 0.5,
                        item["reason"]?.GetValue<string>() ?? ""));
                }
            }
            var ops = new List<SemanticOpeningClassification>();
            if (root["openings"] is JsonArray oArr)
            {
                foreach (var item in oArr.OfType<JsonObject>())
                {
                    var id = item["candidateId"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    ops.Add(new SemanticOpeningClassification(
                        id,
                        item["bfCode"]?.GetValue<string>() ?? "",
                        item["roomAssignment"]?.GetValue<string>() ?? "",
                        item["confidence"]?.GetValue<double>() ?? 0.5,
                        item["reason"]?.GetValue<string>() ?? ""));
                }
            }
            var rooms = new List<SemanticRoomClassification>();
            if (root["rooms"] is JsonArray rArr)
            {
                foreach (var item in rArr.OfType<JsonObject>())
                {
                    rooms.Add(new SemanticRoomClassification(
                        item["roomId"]?.GetValue<string>() ?? "",
                        item["name"]?.GetValue<string>() ?? "",
                        item["roomType"]?.GetValue<string>() ?? "",
                        item["confidence"]?.GetValue<double>() ?? 0.5,
                        item["evidence"]?.GetValue<string>() ?? ""));
                }
            }
            var beams = new List<SemanticBeamInference>();
            if (root["inferredBeams"] is JsonArray bArr)
            {
                foreach (var item in bArr.OfType<JsonObject>())
                {
                    var f = item["fromColumnId"]?.GetValue<string>() ?? "";
                    var t = item["toColumnId"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrWhiteSpace(f) || string.IsNullOrWhiteSpace(t)) continue;
                    beams.Add(new SemanticBeamInference(
                        item["id"]?.GetValue<string>() ?? "", f, t, item["reason"]?.GetValue<string>() ?? ""));
                }
            }
            return (new SemanticClassificationResult(provider, model, sys, notes, walls, ops, rooms, beams, []), errs);
        }
        catch (Exception ex)
        {
            errs.Add($"Invalid JSON: {ex.Message}");
            return (null, errs);
        }
    }
}

/// <summary>
/// Reusable OpenAI-compatible vision adapter for free-tier providers:
/// Groq (Qwen vision), OpenRouter (free vision), Z.ai (GLM-4.6V-Flash), and local Ollama (Qwen2.5-VL 7B).
/// </summary>
public sealed class OpenAiCompatibleFreeProvider : IGeminiClient, IExtractionProvider
{
    private readonly EnvConfig _env;
    private readonly HttpClient _http;
    private readonly string _provider;
    private readonly string _baseUrl;
    private readonly string _model;
    private readonly string _apiKey;
    private readonly string _keyEnvName;
    private readonly string _modelEnvName;
    private readonly bool _requiresApiKey;
    private readonly bool _supportsStrictJsonSchema;

    // 32x32 PNG probe (Groq qwen3.8-27b rejects 1x1 PNGs with HTTP 400; 32x32 passes live in ~574ms!)
    private const string ProbePngDataUrl =
        "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAYAAABzenr0AAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAA5SURBVFhH7c4hEgAwCANBns7Pi6e6ULE3ExO1cZaLfkwHcAEy8+l6AAD/AaYDAAAAAAAAAAAAWAcUuL8akhvDnvUAAAAASUVORK5CYII=";

    public OpenAiCompatibleFreeProvider(
        EnvConfig env,
        string providerName,
        string baseUrl,
        string model,
        string apiKey,
        string keyEnvName,
        string modelEnvName,
        bool requiresApiKey,
        bool supportsStrictJsonSchema = true,
        HttpClient? httpClient = null)
    {
        _env = env;
        _provider = providerName;
        _baseUrl = baseUrl.TrimEnd('/');
        _model = model.Trim();
        _apiKey = apiKey ?? "";
        _keyEnvName = keyEnvName;
        _modelEnvName = modelEnvName;
        _requiresApiKey = requiresApiKey;
        _supportsStrictJsonSchema = supportsStrictJsonSchema;
        _http = httpClient ?? new HttpClient();
    }

    public static OpenAiCompatibleFreeProvider CreateGroq(EnvConfig env, HttpClient? http = null) =>
        new(env, "groq", env.GroqApiBaseUrl, env.GroqModel, env.GroqApiKey,
            "GROQ_API_KEY", "GROQ_MODEL", requiresApiKey: true, supportsStrictJsonSchema: true, httpClient: http);

    public static OpenAiCompatibleFreeProvider CreateOpenRouter(EnvConfig env, HttpClient? http = null) =>
        new(env, "openrouter", env.OpenRouterApiBaseUrl, env.OpenRouterModel, env.OpenRouterApiKey,
            "OPENROUTER_API_KEY", "OPENROUTER_MODEL", requiresApiKey: true, supportsStrictJsonSchema: true, httpClient: http);

    public static OpenAiCompatibleFreeProvider CreateZai(EnvConfig env, HttpClient? http = null) =>
        new(env, "zai", env.ZaiApiBaseUrl, env.ZaiModel, env.ZaiApiKey,
            "ZAI_API_KEY", "ZAI_MODEL", requiresApiKey: true, supportsStrictJsonSchema: false, httpClient: http);

    public static OpenAiCompatibleFreeProvider CreateOllama(EnvConfig env, HttpClient? http = null) =>
        new(env, "ollama", $"{env.OllamaBaseUrl}/v1", env.OllamaModel, "",
            "OLLAMA_BASE_URL", "OLLAMA_MODEL", requiresApiKey: false, supportsStrictJsonSchema: true, httpClient: http);

    public static OpenAiCompatibleFreeProvider CreateCloudflare(EnvConfig env, HttpClient? http = null) =>
        new(env, "cloudflare", env.CloudflareApiBaseUrl, env.CloudflareModel, env.CloudflareApiToken,
            "CLOUDFLARE_API_TOKEN", "CLOUDFLARE_MODEL", requiresApiKey: true, supportsStrictJsonSchema: false, httpClient: http);

    public static OpenAiCompatibleFreeProvider CreateSambaNova(EnvConfig env, HttpClient? http = null) =>
        new(env, "sambanova", env.SambaNovaApiBaseUrl, env.SambaNovaModel, env.SambaNovaApiKey,
            "SAMBANOVA_API_KEY", "SAMBANOVA_MODEL", requiresApiKey: true, supportsStrictJsonSchema: false, httpClient: http);

    public string ProviderName => _provider;
    public string ConfiguredModel => _model;

    private string SafeBody(string body) =>
        AiSecretRedactor.Redact(HttpGeminiClient.Truncate(body ?? "", 300),
            _apiKey, _env.GeminiApiKey, _env.GroqApiKey, _env.OpenRouterApiKey, _env.ZaiApiKey,
            _env.CloudflareApiToken, _env.SambaNovaApiKey, _env.ModelApiKey);

    public static bool IsTextOnlyModel(string provider, string model)
    {
        var m = (model ?? "").Trim().ToLowerInvariant();
        if (m.Contains("vision") || m.Contains("-vl") || m.Contains("vl-") || m.Contains("gemma-4") ||
            m.Contains("mistral-small-3.1") || m.Contains("qwen3.8") || m.Contains("glm-4.6v") ||
            m.Contains("gemini-3") || m.Contains("gemini-2.5") || m.Contains("moondream"))
            return false;
        if (m.Contains("gpt-oss") || m.Contains("glm-5.3") || m.Contains("glm-4.7") || m.Contains("minimax"))
            return true;
        return provider.Equals("sambanova", StringComparison.OrdinalIgnoreCase) && !m.Contains("gemma-4") && !m.Contains("vision");
    }

    public async Task<ModelCheckResult> VerifyModelAsync(CancellationToken ct = default)
    {
        if (_requiresApiKey && string.IsNullOrWhiteSpace(_apiKey))
            return new ModelCheckResult(false, 0, _model, $"{_keyEnvName} is not configured in .env for AI_PROVIDER={_provider}.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_env.GeminiTimeoutSeconds, 10, 45)));

        // Minimal 32x32 PNG vision probe catches missing/deprecated/text-only models (max_tokens=64 handles reasoning models like glm-4.6v-flash)
        var payload = new JsonObject
        {
            ["model"] = _model,
            ["temperature"] = 0,
            ["max_tokens"] = 64,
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

        try
        {
            using var req = BuildRequest(payload);
            using var resp = await _http.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                var code = (int)resp.StatusCode;
                return new ModelCheckResult(false, code, _model,
                    $"{_provider} model '{_model}' failed vision verification (HTTP {code}): {SafeBody(body)}. Check {_modelEnvName}/{_keyEnvName} in .env.");
            }
            return new ModelCheckResult(true, (int)resp.StatusCode, _model, $"{_provider} model '{_model}' verified with live vision probe.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new ModelCheckResult(false, 0, _model,
                $"{_provider} unreachable: {SafeBody(ex.Message)}. Check {_keyEnvName} / base URL.");
        }
    }

    public async Task<SemanticClassificationResult> ClassifyCandidatesAsync(
        byte[] imageBytes,
        string mimeType,
        CandidatePlanGeometry cv,
        string floorName,
        JsonObject defaults,
        CancellationToken ct)
    {
        if (_requiresApiKey && string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException($"{_keyEnvName} is not configured for provider '{_provider}'.");
        var normMime = (mimeType ?? "image/jpeg").Trim().ToLowerInvariant();
        if (normMime == "application/pdf")
            throw new NotSupportedException($"Provider '{_provider}' requires rasterized PNG/JPEG image; convert PDF pages first.");

        bool textOnly = IsTextOnlyModel(_provider, _model);
        string voteType = textOnly ? "text-features" : "vision";
        bool useCompact = textOnly ||
                          _provider.Equals("groq", StringComparison.OrdinalIgnoreCase) ||
                          _provider.Equals("zai", StringComparison.OrdinalIgnoreCase) ||
                          _provider.Equals("cloudflare", StringComparison.OrdinalIgnoreCase) ||
                          _provider.Equals("sambanova", StringComparison.OrdinalIgnoreCase);
        var prompt = useCompact
            ? SemanticClassificationLayer.BuildCompactPrompt(cv, floorName)
            : SemanticClassificationLayer.BuildPrompt(cv, floorName, defaults);
        if (textOnly)
            prompt += "\nNOTE: TEXT-ONLY MODEL — no image attached. Classify strictly from locked CV geometry features above; do not claim image seen.";

        JsonNode userContent = textOnly
            ? JsonValue.Create(prompt)!
            : new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = prompt },
                new JsonObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JsonObject { ["url"] = $"data:{normMime};base64,{Convert.ToBase64String(imageBytes)}" }
                }
            };
        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = userContent
            }
        };

        int classifyMaxTokens = _provider.Equals("gemini", StringComparison.OrdinalIgnoreCase) ? 8192 : 4096;
        var raw = await SendWithRetryAsync(messages, SemanticClassificationLayer.BuildOpenAiSchema(), ct, maxTokens: classifyMaxTokens);
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException($"{_provider} ({_model}) schema-void: empty response body (reasoning tokens or filter consumed output).");
        var (parsed, errs) = SemanticClassificationLayer.TryParseClassification(raw, _provider, _model);
        if (parsed is not null && errs.Count == 0)
            return parsed with { VoteType = voteType };

        // Max 1 JSON schema repair call (critical for JSON-mode-only providers like Z.ai GLM-4.6V-Flash)
        var repairMessages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] =
                    "Fix this JSON to strictly match the required Beamforge semantic classification schema " +
                    "(keys: constructionSystem, wallNotes, walls[], openings[], rooms[], inferredBeams[]). " +
                    "Errors: " + string.Join("; ", errs.Take(8)) +
                    "\nReturn JSON only, no markdown fences:\n" +
                    HttpGeminiClient.Truncate(raw, 12000)
            }
        };
        var repairedRaw = await SendWithRetryAsync(repairMessages, SemanticClassificationLayer.BuildOpenAiSchema(), ct, maxTokens: classifyMaxTokens);
        if (string.IsNullOrWhiteSpace(repairedRaw))
            throw new InvalidOperationException($"{_provider} ({_model}) schema-void: empty response after 1 repair attempt.");
        var (repairedParsed, repairErrs) = SemanticClassificationLayer.TryParseClassification(repairedRaw, _provider, _model);
        if (repairedParsed is not null && repairErrs.Count == 0)
            return repairedParsed with { VoteType = voteType };

        throw new InvalidOperationException($"{_provider} ({_model}) semantic classification invalid after 1 repair: {string.Join("; ", repairErrs)}");
    }

    public Task<FloorExtraction> ExtractPlanAsync(
        byte[] imageBytes, string mimeType, string floorName, int passNumber, JsonObject defaults, CancellationToken ct) =>
        ExtractFloorPlanAsync(imageBytes, mimeType, floorName, passNumber, defaults, ct);

    public async Task<FloorExtraction> ExtractFloorPlanAsync(
        byte[] imageBytes, string mimeType, string floorName, int passNumber, JsonObject defaults, CancellationToken ct)
    {
        if (_requiresApiKey && string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException($"{_keyEnvName} is not configured for provider '{_provider}'.");
        var normMime = (mimeType ?? "image/jpeg").Trim().ToLowerInvariant();
        if (normMime == "application/pdf")
            throw new NotSupportedException($"Provider '{_provider}' requires rasterized PNG/JPEG image; convert PDF pages first.");

        var prompt = HttpGeminiClient.BuildExtractionPrompt(floorName, defaults, isSecondPass: passNumber != 1);
        var dataUrl = $"data:{normMime};base64,{Convert.ToBase64String(imageBytes)}";
        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = prompt },
                    new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = dataUrl } }
                }
            }
        };

        var raw = await SendWithRetryAsync(messages, SchemaTranslator.ToOpenAiJsonSchema(), ct);
        var (parsed, errors) = HttpGeminiClient.TryValidateExtractionJson(raw);
        if (parsed is not null && errors.Count == 0) return parsed;

        // Max 1 repair call
        var repairMsgs = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = "Repair JSON strictly to Beamforge extraction schema. Return JSON only.\nERRORS:\n- " +
                    string.Join("\n- ", errors) + "\n\nINVALID JSON:\n" + HttpGeminiClient.Truncate(raw, 20000)
            }
        };
        var repaired = await SendWithRetryAsync(repairMsgs, SchemaTranslator.ToOpenAiJsonSchema(), ct);
        var (repParsed, repErrors) = HttpGeminiClient.TryValidateExtractionJson(repaired);
        if (repParsed is not null && repErrors.Count == 0) return repParsed;

        throw new InvalidOperationException($"{_provider} ({_model}) schema invalid after 1 repair attempt: {string.Join("; ", repErrors)}");
    }

    public async Task<string> InterpretInstructionAsync(string instruction, JsonObject currentDefaults, CancellationToken ct)
    {
        var prompt = "Translate this structural parameter instruction into a strict JSON array patch (never Python code). " +
                     "Each item: {scope,target,parameter,oldValue,newValue}. Current defaults:\n" +
                     currentDefaults.ToJsonString(JsonDefaults.Options) + "\n\nInstruction:\n" + instruction;
        return await SendWithRetryAsync(new JsonArray { new JsonObject { ["role"] = "user", ["content"] = prompt } }, null, ct);
    }

    public async Task<string> ProposeRepairAsync(string dynJson, string buildErrorsJson, CancellationToken ct)
    {
        var prompt = "Propose strict JSON repair actions only (never Python code).\nERRORS:\n" + buildErrorsJson +
                     "\nDYN:\n" + HttpGeminiClient.Truncate(dynJson, 24000);
        return await SendWithRetryAsync(new JsonArray { new JsonObject { ["role"] = "user", ["content"] = prompt } }, null, ct);
    }

    public async Task<string> ThinkAndVerifyBeforeBuildAsync(string floorSummaryJson, CancellationToken ct)
    {
        var prompt = "Return strict JSON {approvedForBuild,confidence,thinkingSteps,warnings,recommendations}.\n" +
                     HttpGeminiClient.Truncate(floorSummaryJson, 20000);
        return await SendWithRetryAsync(new JsonArray { new JsonObject { ["role"] = "user", ["content"] = prompt } }, null, ct);
    }

    private HttpRequestMessage BuildRequest(JsonObject payload)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/chat/completions");
        if (!string.IsNullOrWhiteSpace(_apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        req.Content = new StringContent(payload.ToJsonString(JsonDefaults.Options), Encoding.UTF8, "application/json");
        return req;
    }

    private async Task<string> SendWithRetryAsync(JsonArray messages, JsonObject? responseFormat, CancellationToken ct, int maxTokens = 4096)
    {
        var payload = new JsonObject
        {
            ["model"] = _model,
            ["temperature"] = 0,
            ["max_tokens"] = Math.Max(256, maxTokens),
            ["messages"] = messages
        };
        // Disable hidden reasoning on Z.ai GLM-4.6V-Flash for fast, non-empty JSON classification
        if (_provider.Equals("zai", StringComparison.OrdinalIgnoreCase))
            payload["thinking"] = new JsonObject { ["type"] = "disabled" };
        // On Groq tight 8K TPM, prefer json_object + compact schema prompt over massive json_schema wrapper
        if (responseFormat is not null)
            payload["response_format"] = (_supportsStrictJsonSchema && !_provider.Equals("groq", StringComparison.OrdinalIgnoreCase))
                ? responseFormat.DeepClone()
                : new JsonObject { ["type"] = "json_object" };

        // Strictly 1 backoff retry max (2 total attempts) — prevents retry storms on free-tier 429/5xx!
        int maxRetries = Math.Min(2, Math.Max(1, _env.GeminiMaxRetries));
        var attemptTimeout = TimeSpan.FromSeconds(Math.Max(10, _env.GeminiTimeoutSeconds));
        Exception? lastErr = null;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(attemptTimeout);
            try
            {
                using var req = BuildRequest(payload);
                using var resp = await _http.SendAsync(req, cts.Token);
                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                if (resp.IsSuccessStatusCode)
                    return ExtractContent(body);

                var status = (int)resp.StatusCode;
                var safe = SafeBody(body);
                // Detect OpenRouter ZDR/data-policy 404 immediately — never retry loop!
                if (_provider.Equals("openrouter", StringComparison.OrdinalIgnoreCase) && status == 404 &&
                    (safe.Contains("ZDR", StringComparison.OrdinalIgnoreCase) ||
                     safe.Contains("data policy", StringComparison.OrdinalIgnoreCase) ||
                     safe.Contains("guardrail restrictions", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"openrouter ZDR HTTP 404 ({_model}): OpenRouter Settings -> Privacy -> relax strict Zero Data Retention (ZDR) to allow :free vision endpoints. Session-disabled (no retry loop).");
                }

                var msg = status == 429
                    ? $"{_provider} quota/rate limit ({_model}) HTTP 429: {safe}"
                    : $"{_provider} API ({_model}) HTTP {status}: {safe}. Check {_keyEnvName}/{_modelEnvName} in .env.";

                if (!HttpGeminiClient.IsRetryableStatus(resp.StatusCode))
                    throw new InvalidOperationException(msg);

                lastErr = new HttpRequestException(msg);
                if (attempt < maxRetries)
                    await Task.Delay(HttpGeminiClient.ComputeBackoffWithJitter(attempt, resp.Headers.RetryAfter), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (HttpRequestException ex) { lastErr = ex; if (attempt >= maxRetries) throw; }
        }
        throw new InvalidOperationException($"{_provider} ({_model}) failed after {maxRetries} attempt(s): {SafeBody(lastErr?.Message ?? "")}", lastErr);
    }

    private static string ExtractContent(string body)
    {
        var root = JsonNode.Parse(body) as JsonObject;
        var content = (root?["choices"] as JsonArray)?[0]?["message"]?["content"];
        if (content is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (content is JsonArray arr && arr.Count > 0) return arr[0]?["text"]?.GetValue<string>() ?? "";
        return "";
    }
}

/// <summary>
/// Free-provider fallback chain: walks configured providers in order on 429/quota/5xx/unavailable,
/// logs every transition cleanly (zero secrets), and exposes the fallback trace for UI/audit.
/// </summary>
public sealed class FallbackProviderChain : IGeminiClient, IExtractionProvider
{
    private readonly IReadOnlyList<IExtractionProvider> _providers;
    private readonly Action<FallbackEvent>? _onFallback;
    public List<FallbackEvent> FallbackLog { get; } = [];

    public FallbackProviderChain(IReadOnlyList<IExtractionProvider> providers, Action<FallbackEvent>? onFallback = null)
    {
        if (providers is null || providers.Count == 0)
            throw new ArgumentException("FallbackProviderChain requires at least one provider.", nameof(providers));
        _providers = providers;
        _onFallback = onFallback;
    }

    public string ProviderName => _providers[0].ProviderName;
    public string ConfiguredModel => _providers[0].ConfiguredModel;
    public string ActiveProvider { get; private set; } = "";
    public string ActiveModel { get; private set; } = "";

    public IReadOnlyList<string> OrderedProviderNames => _providers.Select(p => p.ProviderName).ToList();

    public async Task<ModelCheckResult> VerifyModelAsync(CancellationToken ct = default)
    {
        ModelCheckResult? last = null;
        for (int i = 0; i < _providers.Count; i++)
        {
            var p = _providers[i];
            var res = await p.VerifyModelAsync(ct);
            if (res.Ok)
            {
                ActiveProvider = p.ProviderName;
                ActiveModel = p.ConfiguredModel;
                return res;
            }
            last = res;
            var next = i + 1 < _providers.Count ? _providers[i + 1].ProviderName : null;
            RecordFallback(p.ProviderName, p.ConfiguredModel, res.Message, next);
        }
        return last ?? new ModelCheckResult(false, 0, "", "No providers available in fallback chain.");
    }

    public Task<FloorExtraction> ExtractFloorPlanAsync(
        byte[] imageBytes, string mimeType, string floorName, int passNumber, JsonObject defaults, CancellationToken ct) =>
        ExtractPlanAsync(imageBytes, mimeType, floorName, passNumber, defaults, ct);

    public async Task<FloorExtraction> ExtractPlanAsync(
        byte[] imageBytes, string mimeType, string floorName, int passNumber, JsonObject defaults, CancellationToken ct)
    {
        Exception? lastEx = null;
        for (int i = 0; i < _providers.Count; i++)
        {
            var p = _providers[i];
            try
            {
                var res = await p.ExtractPlanAsync(imageBytes, mimeType, floorName, passNumber, defaults, ct);
                ActiveProvider = p.ProviderName;
                ActiveModel = p.ConfiguredModel;
                return res;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (IsFallbackTrigger(ex))
            {
                lastEx = ex;
                var next = i + 1 < _providers.Count ? _providers[i + 1].ProviderName : null;
                RecordFallback(p.ProviderName, p.ConfiguredModel, ex.Message, next);
            }
        }
        throw new InvalidOperationException(
            $"All providers in AI_FALLBACK_CHAIN [{string.Join(", ", OrderedProviderNames)}] failed: {lastEx?.Message}", lastEx);
    }

    public async Task<string> InterpretInstructionAsync(string instruction, JsonObject currentDefaults, CancellationToken ct)
    {
        Exception? lastEx = null;
        for (int i = 0; i < _providers.Count; i++)
        {
            var p = _providers[i];
            try
            {
                var res = await p.InterpretInstructionAsync(instruction, currentDefaults, ct);
                ActiveProvider = p.ProviderName;
                ActiveModel = p.ConfiguredModel;
                return res;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (IsFallbackTrigger(ex))
            {
                lastEx = ex;
                var next = i + 1 < _providers.Count ? _providers[i + 1].ProviderName : null;
                RecordFallback(p.ProviderName, p.ConfiguredModel, ex.Message, next);
            }
        }
        throw new InvalidOperationException($"All fallback providers failed InterpretInstruction: {lastEx?.Message}", lastEx);
    }

    public Task<string> ProposeRepairAsync(string dynJson, string buildErrorsJson, CancellationToken ct) =>
        (_providers[0] as IGeminiClient)?.ProposeRepairAsync(dynJson, buildErrorsJson, ct)
        ?? Task.FromResult("""{"actions":[]}""");

    public Task<string> ThinkAndVerifyBeforeBuildAsync(string floorSummaryJson, CancellationToken ct) =>
        (_providers[0] as IGeminiClient)?.ThinkAndVerifyBeforeBuildAsync(floorSummaryJson, ct)
        ?? Task.FromResult("""{"approvedForBuild":true,"confidence":0.8,"thinkingSteps":["Fallback chain ready."],"warnings":[],"recommendations":[]}""");

    private static bool IsFallbackTrigger(Exception ex)
    {
        var m = ex.Message ?? "";
        return ex is HttpRequestException ||
               ex is TimeoutException ||
               m.Contains("429", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("quota", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("not configured", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("unreachable", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("HTTP 50", StringComparison.OrdinalIgnoreCase) ||
               m.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase);
    }

    private void RecordFallback(string failedProvider, string failedModel, string reason, string? nextProvider)
    {
        var ev = new FallbackEvent(DateTimeOffset.UtcNow, failedProvider, failedModel, HttpGeminiClient.Truncate(reason, 200), nextProvider);
        FallbackLog.Add(ev);
        _onFallback?.Invoke(ev);
    }
}

/// <summary>
/// Overlapping crop planner & candidate merger/deduplicator for dense floor plans.
/// </summary>
public sealed record CropTile(int Index, int X, int Y, int Width, int Height);

public static class CropTilePlanner
{
    public static List<CropTile> PlanOverlappingTiles(int imageW, int imageH, int rows = 2, int cols = 2, double overlapFraction = 0.20)
    {
        rows = Math.Max(1, rows);
        cols = Math.Max(1, cols);
        overlapFraction = Math.Clamp(overlapFraction, 0.0, 0.45);
        int baseW = (int)Math.Ceiling((double)imageW / cols);
        int baseH = (int)Math.Ceiling((double)imageH / rows);
        int ovX = (int)Math.Round(baseW * overlapFraction);
        int ovY = (int)Math.Round(baseH * overlapFraction);

        var tiles = new List<CropTile>();
        int idx = 0;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int x0 = Math.Max(0, c * baseW - ovX);
                int y0 = Math.Max(0, r * baseH - ovY);
                int x1 = Math.Min(imageW, (c + 1) * baseW + ovX);
                int y1 = Math.Min(imageH, (r + 1) * baseH + ovY);
                tiles.Add(new CropTile(idx++, x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0)));
            }
        }
        return tiles;
    }

    public static CandidatePlanGeometry MergeAndDeduplicate(
        IReadOnlyList<CandidatePlanGeometry> tiles,
        string floorName,
        int fullW,
        int fullH,
        PlanTransform transform)
    {
        var walls = new List<CandidateWall>();
        foreach (var w in tiles.SelectMany(t => t.Walls).OrderByDescending(w => Dist(w.StartFt, w.EndFt)))
        {
            double wMin = w.Orientation == "H" ? Math.Min(w.StartFt.X, w.EndFt.X) : Math.Min(w.StartFt.Y, w.EndFt.Y);
            double wMax = w.Orientation == "H" ? Math.Max(w.StartFt.X, w.EndFt.X) : Math.Max(w.StartFt.Y, w.EndFt.Y);
            double wC = w.Orientation == "H" ? (w.StartFt.Y + w.EndFt.Y) * 0.5 : (w.StartFt.X + w.EndFt.X) * 0.5;
            var matchIdx = walls.FindIndex(ex =>
            {
                if (ex.Orientation != w.Orientation) return false;
                double eC = ex.Orientation == "H" ? (ex.StartFt.Y + ex.EndFt.Y) * 0.5 : (ex.StartFt.X + ex.EndFt.X) * 0.5;
                if (Math.Abs(eC - wC) > 0.75) return false;
                double eMin = ex.Orientation == "H" ? Math.Min(ex.StartFt.X, ex.EndFt.X) : Math.Min(ex.StartFt.Y, ex.EndFt.Y);
                double eMax = ex.Orientation == "H" ? Math.Max(ex.StartFt.X, ex.EndFt.X) : Math.Max(ex.StartFt.Y, ex.EndFt.Y);
                return wMin <= eMax + 0.5 && wMax >= eMin - 0.5;
            });
            if (matchIdx >= 0)
            {
                var ex = walls[matchIdx];
                double eMin = ex.Orientation == "H" ? Math.Min(ex.StartFt.X, ex.EndFt.X) : Math.Min(ex.StartFt.Y, ex.EndFt.Y);
                double eMax = ex.Orientation == "H" ? Math.Max(ex.StartFt.X, ex.EndFt.X) : Math.Max(ex.StartFt.Y, ex.EndFt.Y);
                double eC = ex.Orientation == "H" ? (ex.StartFt.Y + ex.EndFt.Y) * 0.5 : (ex.StartFt.X + ex.EndFt.X) * 0.5;
                double nMin = Math.Min(eMin, wMin), nMax = Math.Max(eMax, wMax);
                walls[matchIdx] = ex with
                {
                    StartFt = ex.Orientation == "H" ? new Point2D(nMin, eC) : new Point2D(eC, nMin),
                    EndFt = ex.Orientation == "H" ? new Point2D(nMax, eC) : new Point2D(eC, nMax)
                };
            }
            else walls.Add(w);
        }

        var cols = new List<CandidateColumn>();
        foreach (var c in tiles.SelectMany(t => t.Columns))
            if (!cols.Any(ex => Dist(ex.CenterFt, c.CenterFt) < 1.5)) cols.Add(c);

        var ops = new List<CandidateOpening>();
        foreach (var o in tiles.SelectMany(t => t.Openings))
            if (!ops.Any(ex => ex.Kind == o.Kind && Dist(ex.CenterFt, o.CenterFt) < 1.2)) ops.Add(o);

        var stairs = new List<CandidateStair>();
        foreach (var s in tiles.SelectMany(t => t.Stairs))
            if (!stairs.Any(ex => Dist(ex.StartFt, s.StartFt) < 3.0)) stairs.Add(s);

        var ocr = tiles.SelectMany(t => t.OcrTokens)
            .GroupBy(t => $"{t.Text.ToLowerInvariant()}@{(int)t.CenterFt.X},{(int)t.CenterFt.Y}")
            .Select(g => g.First()).ToList();

        return new CandidatePlanGeometry(
            floorName, fullW, fullH,
            transform.OriginPx.X, transform.OriginPx.Y, transform.PixelsPerFoot,
            walls, cols, ops, stairs, ocr,
            [$"Merged {tiles.Count} overlapping crop tile(s) -> walls={walls.Count}, cols={cols.Count}, openings={ops.Count}"]);
    }

    private static double Dist(Point2D a, Point2D b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}

/// <summary>
/// Validator count sanity check: flags suspiciously low-count extractions (like 8/26 walls)
/// so the pipeline triggers its single repair pass instead of accepting weak output silently.
/// </summary>
public sealed record CountSanityResult(bool Ok, List<string> Errors);

public static class CountSanityValidator
{
    public static CountSanityResult Check(FloorExtraction ext, CandidatePlanGeometry? cvBaseline = null, int minWalls = 10, int minColumns = 4, int minOpenings = 2)
    {
        var errs = new List<string>();
        int reqWalls = cvBaseline is not null ? Math.Max(minWalls, (int)Math.Floor(cvBaseline.Walls.Count * 0.70)) : minWalls;
        int reqCols = cvBaseline is not null ? Math.Max(minColumns, (int)Math.Floor(cvBaseline.Columns.Count * 0.70)) : minColumns;
        int reqOps = cvBaseline is not null ? Math.Max(minOpenings, (int)Math.Floor(cvBaseline.Openings.Count * 0.60)) : minOpenings;

        if (ext.Walls.Count < reqWalls)
            errs.Add($"LOW_WALL_COUNT: Got {ext.Walls.Count} wall(s), expected at least {reqWalls} — trigger repair pass.");
        if (ext.Columns.Count < reqCols)
            errs.Add($"LOW_COLUMN_COUNT: Got {ext.Columns.Count} column(s), expected at least {reqCols} — trigger repair pass.");
        if (ext.Openings.Count < reqOps)
            errs.Add($"LOW_OPENING_COUNT: Got {ext.Openings.Count} opening(s), expected at least {reqOps} — trigger repair pass.");
        return new CountSanityResult(errs.Count == 0, errs);
    }
}
