using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.Models;

namespace Beamforge.Core.AI;

/// <summary>
/// Learning loop exporter: every approved floor appends typed decision training pairs
/// into DataDir/training/approved-decisions.jsonl (matching model-training/export_training_pairs.py schema).
/// Never modifies fixtures and never writes API keys or absolute secrets.
/// </summary>
public static class LearningLoopExporter
{
    private static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public static int ExportApprovedFloor(
        string dataDir,
        string floorId,
        string floorName,
        IReadOnlyList<ElementRecord> approvedElements,
        string? planSha256 = null)
    {
        var outDir = Path.Combine(dataDir, "training");
        Directory.CreateDirectory(outDir);
        var outPath = Path.Combine(outDir, "approved-decisions.jsonl");

        var cols = approvedElements.Where(e => e.Category.Equals("columns", StringComparison.OrdinalIgnoreCase)).ToList();
        var ftgs = approvedElements.Where(e => e.Category.Equals("footings", StringComparison.OrdinalIgnoreCase)).ToList();
        var ftgColIds = ftgs
            .Select(f => TryGetStringProp(f.GeometryJson, "columnBfId"))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var lines = new List<string>();
        var stamp = DateTimeOffset.UtcNow.ToString("o");
        foreach (var el in approvedElements)
        {
            var cat = (el.Category ?? "").ToLowerInvariant();
            if (cat == "walls")
            {
                bool isExt = (el.BfCode ?? "").Equals("W1", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(TryGetStringProp(el.GeometryJson, "kind"), "external", StringComparison.OrdinalIgnoreCase);
                lines.Add(JsonSerializer.Serialize(new
                {
                    task = "is_exterior_wall",
                    source = $"approved:{floorId}",
                    floorName,
                    planSha256,
                    id = el.Id,
                    approvedAtUtc = stamp,
                    features = new { bfCode = el.BfCode, typeName = el.TypeName, isStructural = isExt },
                    label = isExt ? "yes" : "no"
                }, CompactJson));
            }
            else if (cat == "columns")
            {
                lines.Add(JsonSerializer.Serialize(new
                {
                    task = "column_has_footing",
                    source = $"approved:{floorId}",
                    floorName,
                    planSha256,
                    id = el.Id,
                    approvedAtUtc = stamp,
                    features = new { bfCode = el.BfCode, typeName = el.TypeName },
                    label = ftgColIds.Contains(el.Id) ? "yes" : "no"
                }, CompactJson));
            }
            else if (cat == "openings")
            {
                lines.Add(JsonSerializer.Serialize(new
                {
                    task = "opening_kind",
                    source = $"approved:{floorId}",
                    floorName,
                    planSha256,
                    id = el.Id,
                    approvedAtUtc = stamp,
                    features = new { bfCode = el.BfCode, typeName = el.TypeName },
                    label = (el.BfCode ?? "").ToUpperInvariant()
                }, CompactJson));
            }
        }

        // Floor-level approve readiness example
        lines.Add(JsonSerializer.Serialize(new
        {
            task = "approve_readiness",
            source = $"approved:{floorId}",
            floorName,
            planSha256,
            id = floorId,
            approvedAtUtc = stamp,
            features = new
            {
                totalElements = approvedElements.Count,
                wallCount = approvedElements.Count(e => e.Category.Equals("walls", StringComparison.OrdinalIgnoreCase)),
                columnCount = cols.Count,
                footingCount = ftgs.Count
            },
            label = "approve"
        }, CompactJson));

        File.AppendAllLines(outPath, lines, Encoding.UTF8);
        return lines.Count;
    }

    /// <summary>
    /// Exports a user's selector answer for an ambiguous element (Laya low-confidence or provider disagreement)
    /// to both selector-answers.jsonl and approved-decisions.jsonl so active learning compounds automatically.
    /// </summary>
    public static void ExportSelectorAnswer(
        string dataDir,
        string floorId,
        string elementId,
        string field,
        string chosenValue,
        string source,
        IReadOnlyList<string>? options = null,
        double? priorProbability = null)
    {
        var outDir = Path.Combine(dataDir, "training");
        Directory.CreateDirectory(outDir);
        var record = JsonSerializer.Serialize(new
        {
            task = $"selector:{field}",
            source = $"selector:{floorId}",
            origin = source,
            id = elementId,
            answeredAtUtc = DateTimeOffset.UtcNow.ToString("o"),
            options = options ?? [],
            priorProbability,
            label = chosenValue
        }, CompactJson);
        File.AppendAllLines(Path.Combine(outDir, "selector-answers.jsonl"), [record], Encoding.UTF8);
        File.AppendAllLines(Path.Combine(outDir, "approved-decisions.jsonl"), [record], Encoding.UTF8);
    }

    /// <summary>
    /// Logs Laya low-confidence decisions and provider disagreements into active-learning-queue.jsonl
    /// so every unresolved ambiguity is queued for human selection and future fine-tuning.
    /// </summary>
    public static int LogActiveLearningFromGateReport(
        string dataDir,
        string floorId,
        LayaGateReport report)
    {
        if (report.SelectorItems.Count == 0) return 0;
        var outDir = Path.Combine(dataDir, "training");
        Directory.CreateDirectory(outDir);
        var queuePath = Path.Combine(outDir, "active-learning-queue.jsonl");
        var stamp = DateTimeOffset.UtcNow.ToString("o");
        var lines = report.SelectorItems.Select(item => JsonSerializer.Serialize(new
        {
            queuedAtUtc = stamp,
            floorId,
            elementId = item.ElementId,
            field = item.Field,
            source = item.Source,
            options = item.Options,
            probability = item.Probability,
            reason = item.Reason,
            status = "pending"
        }, CompactJson)).ToList();
        File.AppendAllLines(queuePath, lines, Encoding.UTF8);
        return lines.Count;
    }

    public static List<JsonObject> ReadActiveLearningQueue(string dataDir, int maxItems = 100)
    {
        var queuePath = Path.Combine(dataDir, "training", "active-learning-queue.jsonl");
        if (!File.Exists(queuePath)) return [];
        var items = new List<JsonObject>();
        foreach (var line in File.ReadLines(queuePath).Reverse())
        {
            if (items.Count >= maxItems) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonNode.Parse(line) is JsonObject obj)
                    items.Add(obj);
            }
            catch { }
        }
        return items;
    }

    private static string? TryGetStringProp(string? json, string prop)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var obj = JsonNode.Parse(json) as JsonObject;
            return obj?[prop]?.GetValue<string>();
        }
        catch { return null; }
    }
}
