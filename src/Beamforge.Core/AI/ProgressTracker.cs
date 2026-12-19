using System.Collections.Concurrent;

namespace Beamforge.Core.AI;

public sealed record ProgressStep(string Label, string Status, string? Detail, string Timestamp);

public sealed class FloorProgressSnapshot
{
    public string FloorId { get; set; } = "";
    public string TaskName { get; set; } = "";
    public string Phase { get; set; } = "Idle";
    public int Percent { get; set; }
    public bool Running { get; set; }
    public string Verdict { get; set; } = "idle"; // idle | running | ready | warnings | error
    public string? Summary { get; set; }
    public List<ProgressStep> Steps { get; set; } = [];
    public string UpdatedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
}

/// <summary>
/// Thread-safe in-memory progress tracker powering the live AI loading bar and thinking log
/// during plan extraction, pre-build AI verification, and Revit builds.
/// </summary>
public sealed class ProgressTracker
{
    private readonly ConcurrentDictionary<string, FloorProgressSnapshot> _states = new(StringComparer.OrdinalIgnoreCase);

    public FloorProgressSnapshot Start(string floorId, string taskName, string initialPhase, int percent = 5)
    {
        var snap = new FloorProgressSnapshot
        {
            FloorId = floorId,
            TaskName = taskName,
            Phase = initialPhase,
            Percent = Math.Clamp(percent, 0, 100),
            Running = true,
            Verdict = "running",
            Steps = [new ProgressStep(initialPhase, "running", null, NowStamp())],
            UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
        };
        _states[floorId] = snap;
        return Clone(snap);
    }

    public void Advance(string floorId, string stepLabel, int percent, string? detail = null, string previousStatus = "done")
    {
        if (!_states.TryGetValue(floorId, out var snap))
            return;

        lock (snap)
        {
            if (snap.Steps.Count > 0 && snap.Steps[^1].Status == "running")
            {
                var last = snap.Steps[^1];
                snap.Steps[^1] = last with { Status = previousStatus };
            }
            snap.Phase = stepLabel;
            snap.Percent = Math.Clamp(percent, 0, 100);
            snap.Steps.Add(new ProgressStep(stepLabel, "running", detail, NowStamp()));
            snap.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
        }
    }

    public void Complete(string floorId, string summary, string verdict = "ready", string? finalStepDetail = null)
    {
        if (!_states.TryGetValue(floorId, out var snap))
            return;

        lock (snap)
        {
            if (snap.Steps.Count > 0 && snap.Steps[^1].Status == "running")
            {
                var last = snap.Steps[^1];
                snap.Steps[^1] = last with
                {
                    Status = verdict == "error" ? "error" : verdict == "warnings" ? "warn" : "done",
                    Detail = finalStepDetail ?? last.Detail
                };
            }
            snap.Running = false;
            snap.Percent = 100;
            snap.Phase = verdict == "error" ? "Failed" : verdict == "warnings" ? "Completed with warnings" : "Complete";
            snap.Verdict = verdict;
            snap.Summary = summary;
            snap.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
        }
    }

    public FloorProgressSnapshot Get(string floorId)
    {
        if (_states.TryGetValue(floorId, out var snap))
        {
            lock (snap) return Clone(snap);
        }
        return new FloorProgressSnapshot { FloorId = floorId };
    }

    private static string NowStamp() => DateTime.Now.ToString("HH:mm:ss");

    private static FloorProgressSnapshot Clone(FloorProgressSnapshot s) => new()
    {
        FloorId = s.FloorId,
        TaskName = s.TaskName,
        Phase = s.Phase,
        Percent = s.Percent,
        Running = s.Running,
        Verdict = s.Verdict,
        Summary = s.Summary,
        Steps = [.. s.Steps],
        UpdatedAt = s.UpdatedAt
    };
}
