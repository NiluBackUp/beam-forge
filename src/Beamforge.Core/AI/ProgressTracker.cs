using System.Collections.Concurrent;

namespace Beamforge.Core.AI;

public sealed record ProgressStep(string Label, string Status, string? Detail, string Timestamp);

public sealed class FloorProgressSnapshot
{
    public string FloorId { get; set; } = "";
    public string? RunId { get; set; }
    public string TaskName { get; set; } = "";
    public string Phase { get; set; } = "Idle";
    public int Percent { get; set; }
    public bool Running { get; set; }
    public string Verdict { get; set; } = "idle"; // idle | running | ready | warnings | succeeded | failed | cancelled | error
    public string? Summary { get; set; }
    public List<ProgressStep> Steps { get; set; } = [];
    public string StartedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string UpdatedAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
    public string HeartbeatAt { get; set; } = DateTimeOffset.UtcNow.ToString("O");
}

/// <summary>
/// Thread-safe progress tracker with independent heartbeat timer, cancellation tokens,
/// and strict terminal states (succeeded | failed | cancelled).
/// </summary>
public sealed class ProgressTracker
{
    private readonly ConcurrentDictionary<string, FloorProgressSnapshot> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _runCancels = new(StringComparer.OrdinalIgnoreCase);

    public FloorProgressSnapshot Start(string floorId, string taskName, string initialPhase, int percent = 5, string? runId = null)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var snap = new FloorProgressSnapshot
        {
            FloorId = floorId,
            RunId = runId,
            TaskName = taskName,
            Phase = initialPhase,
            Percent = Math.Clamp(percent, 0, 100),
            Running = true,
            Verdict = "running",
            Steps = [new ProgressStep(initialPhase, "running", null, NowStamp())],
            StartedAt = now,
            UpdatedAt = now,
            HeartbeatAt = now
        };
        _states[floorId] = snap;
        return Clone(snap);
    }

    public CancellationTokenSource RegisterRunCancellation(string runId, CancellationToken parent = default)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
        _runCancels[runId] = cts;
        return cts;
    }

    public bool RequestCancel(string runId)
    {
        if (_runCancels.TryGetValue(runId, out var cts))
        {
            cts.Cancel();
            return true;
        }
        return false;
    }

    public void UnregisterRunCancellation(string runId)
    {
        if (_runCancels.TryRemove(runId, out var cts))
            cts.Dispose();
    }

    /// <summary>
    /// Starts an independent PeriodicTimer heartbeat that ticks independently of long-awaited
    /// Gemini HTTP calls so the 30s watchdog distinguishes live slow runs from genuinely stuck runs.
    /// </summary>
    public IDisposable StartHeartbeatLoop(string floorId, TimeSpan interval, Action<string>? onTick = null)
    {
        var effInterval = interval < TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : interval;
        var cts = new CancellationTokenSource();
        var task = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(effInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token))
                {
                    if (!_states.TryGetValue(floorId, out var snap))
                        continue;
                    string phase;
                    lock (snap)
                    {
                        if (!snap.Running) break;
                        var now = DateTimeOffset.UtcNow.ToString("O");
                        snap.HeartbeatAt = now;
                        snap.UpdatedAt = now;
                        phase = snap.Phase;
                    }
                    try { onTick?.Invoke(phase); } catch { /* never kill heartbeat loop on transient tick failure */ }
                }
            }
            catch (OperationCanceledException) { }
        });
        return new HeartbeatHandle(cts, task);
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
            var now = DateTimeOffset.UtcNow.ToString("O");
            snap.Phase = stepLabel;
            snap.Percent = Math.Clamp(percent, 0, 100);
            snap.Steps.Add(new ProgressStep(stepLabel, "running", detail, NowStamp()));
            snap.UpdatedAt = now;
            snap.HeartbeatAt = now;
        }
    }

    public void Complete(string floorId, string summary, string verdict = "ready", string? finalStepDetail = null)
    {
        if (!_states.TryGetValue(floorId, out var snap))
            return;

        lock (snap)
        {
            var stepStatus = verdict is "error" or "failed" ? "error" : verdict is "warnings" or "cancelled" ? "warn" : "done";
            if (snap.Steps.Count > 0 && snap.Steps[^1].Status == "running")
            {
                var last = snap.Steps[^1];
                snap.Steps[^1] = last with
                {
                    Status = stepStatus,
                    Detail = finalStepDetail ?? last.Detail
                };
            }
            var now = DateTimeOffset.UtcNow.ToString("O");
            snap.Running = false;
            snap.Percent = verdict == "cancelled" ? snap.Percent : 100;
            snap.Phase = verdict switch
            {
                "error" or "failed" => "Failed",
                "cancelled" => "Cancelled",
                "warnings" => "Completed with warnings",
                _ => "Complete"
            };
            snap.Verdict = verdict;
            snap.Summary = summary;
            snap.UpdatedAt = now;
            snap.HeartbeatAt = now;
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

    private sealed class HeartbeatHandle(CancellationTokenSource cts, Task loop) : IDisposable
    {
        public void Dispose()
        {
            cts.Cancel();
            try { loop.Wait(TimeSpan.FromSeconds(1)); } catch { }
            cts.Dispose();
        }
    }

    private static string NowStamp() => DateTime.Now.ToString("HH:mm:ss");

    private static FloorProgressSnapshot Clone(FloorProgressSnapshot s) => new()
    {
        FloorId = s.FloorId,
        RunId = s.RunId,
        TaskName = s.TaskName,
        Phase = s.Phase,
        Percent = s.Percent,
        Running = s.Running,
        Verdict = s.Verdict,
        Summary = s.Summary,
        Steps = [.. s.Steps],
        StartedAt = s.StartedAt,
        UpdatedAt = s.UpdatedAt,
        HeartbeatAt = s.HeartbeatAt
    };
}
