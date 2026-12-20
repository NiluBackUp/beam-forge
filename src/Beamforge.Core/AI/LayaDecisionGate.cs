using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Configuration;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;

namespace Beamforge.Core.AI;

public sealed record LayaHealthResult(bool Available, bool Skipped, string BaseUrl, string Reason);

public sealed record LayaDecisionResult(
    bool Available,
    bool Skipped,
    string Task,
    string? Choice,
    double Probability,
    bool NeedsUserSelection,
    string Reason);

public sealed record SelectorPromptItem(
    string ElementId,
    string Field,
    string Source, // "laya_low_confidence" | "provider_disagreement"
    List<string> Options,
    double? Probability,
    string Reason);

public sealed record LayaGateReport(
    bool LayaAvailable,
    bool LayaSkipped,
    string StatusMessage,
    List<LayaDecisionResult> Decisions,
    List<SelectorPromptItem> SelectorItems,
    List<string> Logs)
{
    public bool CanAutoApprove => SelectorItems.Count == 0;
}

/// <summary>
/// Offline Laya decision gate client matching model-training/laya_checker.py (/health + /decide).
/// Below probability threshold OR on provider disagreement, emits a user selector item — never silently guesses.
/// Degrades gracefully with an explicit log entry when Laya is not running.
/// </summary>
public sealed class LayaDecisionGate
{
    private readonly string _baseUrl;
    private readonly double _threshold;
    private readonly HttpClient _http;

    public LayaDecisionGate(EnvConfig env, HttpClient? httpClient = null)
    {
        _baseUrl = env.LayaBaseUrl.TrimEnd('/');
        _threshold = env.LayaProbabilityThreshold;
        _http = httpClient ?? new HttpClient();
    }

    public LayaDecisionGate(string baseUrl, double probabilityThreshold = 0.70, HttpClient? httpClient = null)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        _threshold = Math.Clamp(probabilityThreshold, 0.05, 0.99);
        _http = httpClient ?? new HttpClient();
    }

    public async Task<LayaHealthResult> CheckHealthAsync(CancellationToken ct = default)
    {
        var url = $"{_baseUrl}/health";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var resp = await _http.GetAsync(url, cts.Token);
            if (resp.IsSuccessStatusCode)
                return new LayaHealthResult(true, false, _baseUrl, "Laya sidecar online.");
            return new LayaHealthResult(false, true, _baseUrl, $"Laya sidecar returned HTTP {(int)resp.StatusCode}; skipping gracefully.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new LayaHealthResult(false, true, _baseUrl, $"Laya sidecar offline ({ex.Message}); skipping gracefully.");
        }
    }

    public async Task<LayaDecisionResult> DecideAsync(
        string task,
        JsonObject features,
        IReadOnlyList<string>? options = null,
        CancellationToken ct = default)
    {
        var url = $"{_baseUrl}/decide";
        var payload = new JsonObject
        {
            ["task"] = task,
            ["features"] = features.DeepClone()
        };
        if (options is { Count: > 0 })
            payload["options"] = new JsonArray(options.Select(o => (JsonNode)JsonValue.Create(o)!).ToArray());

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload.ToJsonString(JsonDefaults.Options), Encoding.UTF8, "application/json")
            };
            using var resp = await _http.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return new LayaDecisionResult(false, true, task, null, 0.0, false,
                    $"Laya returned HTTP {(int)resp.StatusCode}; decision gate skipped.");
            }
            var node = JsonNode.Parse(body) as JsonObject;
            var choice = node?["choice"]?.GetValue<string>() ?? node?["label"]?.GetValue<string>();
            var prob = node?["probability"]?.GetValue<double>() ?? node?["score"]?.GetValue<double>() ?? 0.0;
            bool needsUser = string.IsNullOrWhiteSpace(choice) || prob < _threshold;
            string reason = needsUser
                ? $"Laya confidence {prob:0.00} < threshold {_threshold:0.00} for '{task}' — user selector required."
                : $"Laya chose '{choice}' ({prob:0.00} >= {_threshold:0.00}) for '{task}'.";
            return new LayaDecisionResult(true, false, task, choice, prob, needsUser, reason);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new LayaDecisionResult(false, true, task, null, 0.0, false,
                $"Laya unreachable ({ex.Message}); decision gate skipped.");
        }
    }

    /// <summary>
    /// Compares semantic classifications from 2+ providers and flags any disagreement
    /// directly as a user selector item (never silently picks one provider over another).
    /// </summary>
    public static List<SelectorPromptItem> DetectProviderDisagreements(IReadOnlyList<SemanticClassificationResult> results)
    {
        var items = new List<SelectorPromptItem>();
        if (results.Count < 2) return items;

        // Wall kind / bfCode disagreements
        var wallIds = results.SelectMany(r => r.Walls.Select(w => w.CandidateId)).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var id in wallIds)
        {
            var votes = results
                .Select(r => (r.Provider, Wall: r.Walls.FirstOrDefault(w => w.CandidateId.Equals(id, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.Wall is not null)
                .Select(x => (x.Provider, Label: $"{x.Wall!.BfCode}({x.Wall.Kind})"))
                .ToList();
            var distinct = votes.Select(v => v.Label).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinct.Count > 1)
            {
                items.Add(new SelectorPromptItem(
                    id, "wallClass", "provider_disagreement", distinct, null,
                    "Providers disagree: " + string.Join(", ", votes.Select(v => $"{v.Provider}={v.Label}"))));
            }
        }

        // Opening code / room disagreements
        var opIds = results.SelectMany(r => r.Openings.Select(o => o.CandidateId)).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var id in opIds)
        {
            var votes = results
                .Select(r => (r.Provider, Op: r.Openings.FirstOrDefault(o => o.CandidateId.Equals(id, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.Op is not null)
                .Select(x => (x.Provider, Label: x.Op!.BfCode.ToUpperInvariant()))
                .ToList();
            var distinct = votes.Select(v => v.Label).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinct.Count > 1)
            {
                items.Add(new SelectorPromptItem(
                    id, "openingCode", "provider_disagreement", distinct, null,
                    "Providers disagree: " + string.Join(", ", votes.Select(v => $"{v.Provider}={v.Label}"))));
            }
        }

        return items;
    }

    public async Task<LayaGateReport> EvaluateAsync(
        IReadOnlyList<SemanticClassificationResult> providerResults,
        CancellationToken ct = default)
    {
        var logs = new List<string>();
        var decisions = new List<LayaDecisionResult>();
        var selectors = DetectProviderDisagreements(providerResults);
        if (selectors.Count > 0)
            logs.Add($"Flagged {selectors.Count} provider disagreement(s) for user selector.");

        var health = await CheckHealthAsync(ct);
        if (!health.Available)
        {
            logs.Add(health.Reason);
            return new LayaGateReport(false, true, health.Reason, decisions, selectors, logs);
        }

        // Run typed approve-readiness score question via Laya
        var primary = providerResults.FirstOrDefault();
        var readinessFeatures = new JsonObject
        {
            ["wallCount"] = primary?.Walls.Count ?? 0,
            ["openingCount"] = primary?.Openings.Count ?? 0,
            ["roomCount"] = primary?.Rooms.Count ?? 0,
            ["disagreementCount"] = selectors.Count
        };
        var approveDecision = await DecideAsync("approve_readiness", readinessFeatures, ["approve", "review"], ct);
        decisions.Add(approveDecision);
        logs.Add(approveDecision.Reason);
        if (approveDecision.NeedsUserSelection)
        {
            selectors.Add(new SelectorPromptItem(
                "FLOOR", "approve_readiness", "laya_low_confidence", ["approve", "review"],
                approveDecision.Probability, approveDecision.Reason));
        }

        return new LayaGateReport(true, false, "Laya decision gate evaluated.", decisions, selectors, logs);
    }

    /// <summary>
    /// Evaluates Laya readiness & cross-provider disagreements and automatically logs every
    /// flagged SelectorPromptItem into DataDir/training/active-learning-queue.jsonl.
    /// </summary>
    public async Task<(LayaGateReport Report, int QueuedCount)> EvaluateAndQueueAsync(
        string dataDir,
        string floorId,
        IReadOnlyList<SemanticClassificationResult> providerResults,
        CancellationToken ct = default)
    {
        var report = await EvaluateAsync(providerResults, ct);
        int queued = LearningLoopExporter.LogActiveLearningFromGateReport(dataDir, floorId, report);
        if (queued > 0)
            report.Logs.Add($"Queued {queued} ambiguity item(s) to active-learning-queue.jsonl.");
        return (report, queued);
    }
}
