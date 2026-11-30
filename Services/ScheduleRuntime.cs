using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public static class ScheduleRuntime
{
    private static double Draw(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(hash) / ((double)uint.MaxValue + 1);
    }

    // Stratify the planned day's runs: one target from each part of the range, rather than independent draws
    // that can cluster. With a gap, keep chronological targets ascending and reserve the gap before adding jitter.
    public static double TargetSeconds(WorkflowSchedule schedule, DateTimeOffset due)
    {
        if (!schedule.AddVariableDelay) return 0;
        var key = $"{schedule.Id}|{schedule.Revision}|{due.UtcTicks}";
        var min = schedule.MinimumRuntimeMinutes * 60d;
        var range = (schedule.MaximumRuntimeMinutes - schedule.MinimumRuntimeMinutes) * 60d;
        var slots = schedule.Slots.Where(s => s.Revision == schedule.Revision).Select(s => s.DueAt).Distinct().Order().ToArray();
        var index = Array.IndexOf(slots, due);
        if (index < 0 || slots.Length < 2) return min + range * Draw(key);
        var gap = schedule.RuntimeGapMinutes * 60d;
        if (gap * (slots.Length - 1) > range + .001)
            throw new System.IO.InvalidDataException("The runtime range cannot fit this many runs with the selected duration gap. Widen the range or reduce the gap.");
        if (gap > 0)
        {
            var slack = range - gap * (slots.Length - 1);
            return min + index * gap + slack * (index + Draw(key)) / slots.Length;
        }
        // Shuffle the strata while retaining the same targets in the preview, worker and after restart.
        var order = slots.OrderBy(at => Draw($"{schedule.Id}|{schedule.Revision}|order|{at.UtcTicks}")).ThenBy(at => at).ToArray();
        var stratum = Array.IndexOf(order, due);
        return min + range * (stratum + Draw(key)) / slots.Length;
    }

    public static void ValidateGap(WorkflowSchedule schedule)
    {
        if (!double.IsFinite(schedule.RuntimeGapMinutes) || schedule.RuntimeGapMinutes < 0 || schedule.RuntimeGapMinutes > 720)
            throw new System.IO.InvalidDataException("The runtime difference must be between 0 and 720 minutes.");
        if (!schedule.AddVariableDelay || schedule.RuntimeGapMinutes == 0) return;
        var count = schedule.Days.Count > 0 ? schedule.Days.Max(d => d.Mode == "fixed" ? d.FixedTimes.Count : d.RunsMax)
            : schedule.Mode == "fixed" ? schedule.FixedTimes.Count : schedule.RunsPerDay;
        if (schedule.RuntimeGapMinutes * Math.Max(0, count - 1) > schedule.MaximumRuntimeMinutes - schedule.MinimumRuntimeMinutes + .000001)
            throw new System.IO.InvalidDataException($"{count} runs with a {schedule.RuntimeGapMinutes:g}-minute duration difference need at least {schedule.RuntimeGapMinutes * Math.Max(0, count - 1):g} minutes between the minimum and maximum runtime. Widen the range or reduce the difference/run count.");
    }

    public static DateTimeOffset? EstimatedFinish(WorkflowSchedule schedule, DateTimeOffset due, DateTimeOffset? started = null) =>
        schedule.AddVariableDelay ? (started ?? due).AddSeconds(TargetSeconds(schedule, due)) : null;
}

/// <summary>Spreads spare time before interactions, recalculating after real page/API work and live edits.</summary>
internal sealed class WorkflowPacer(double targetSeconds)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _waitedSeconds;
    private int _actions;
    internal static bool IsInteraction(WorkflowStep step) => step.Enabled && step.Kind is
        "click" or "doubleClick" or "rightClick" or "check" or "uncheck" or "fill" or "type" or "key" or "select" or "scroll" or "move" or "drag";

    internal static double DelaySeconds(double target, double elapsed, int remaining, double variation, double expectedActionSeconds = 0, double recordedWaitSeconds = 0)
    {
        if (target <= 0 || remaining <= 0) return 0;
        var spare = Math.Max(0, target - elapsed - Math.Max(0, recordedWaitSeconds));
        // The last interaction reaches the target before acting. Actual work is never shortened or skipped.
        var waitingBudget = Math.Max(0, spare - Math.Max(0, expectedActionSeconds) * (remaining - 1));
        return remaining == 1 ? spare : Math.Min(spare, waitingBudget / remaining * Math.Clamp(variation, .6, 1.4));
    }

    public async Task BeforeAsync(WorkflowStep step, IEnumerable<WorkflowStep> following, Action<string>? log, CancellationToken ct, double speed = 1)
    {
        // Workflows with only reads/navigation still reach their target before their final step.
        if (targetSeconds <= 0 || (!IsInteraction(step) && following.Any(s => s.Enabled))) return;
        var remainingSteps = following.Where(s => s.Enabled).ToArray();
        var recordedWait = remainingSteps.Prepend(step).Where(s => s.Kind == "wait").Sum(s => Math.Max(0, s.DelayMs) / (1000 * speed));
        var elapsed = _clock.Elapsed.TotalSeconds;
        var averageAction = _actions > 0 ? Math.Max(0, elapsed - _waitedSeconds) / _actions : 0;
        var seconds = DelaySeconds(targetSeconds, elapsed, 1 + remainingSteps.Count(IsInteraction), .6 + Random.Shared.NextDouble() * .8, averageAction, recordedWait);
        _actions++;
        if (seconds < .05) return;
        log?.Invoke($"Scheduled pacing: waiting {seconds:F1}s before this action (target {targetSeconds / 60:F1} min).");
        await Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        _waitedSeconds += _clock.Elapsed.TotalSeconds - elapsed;
    }
}

/// <summary>The clock starts on the first error, never on a healthy run or a deliberate pause.</summary>
internal sealed class ErrorRecoveryDeadline(CancellationTokenSource stop, int minutes, Func<TimeSpan, CancellationToken, Task>? delay = null) : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _timer;
    private string? _failedStep;
    private bool _disposed;
    public bool Expired { get; private set; }
    public string Message => $"Error recovery exceeded {minutes} minutes. This run ended; later scheduled runs remain enabled.";
    public void Observe() => Observe("");
    public void Observe(string stepId)
    {
        lock (_gate)
        {
            if (_timer != null || _disposed) return;
            _failedStep = stepId;
            _timer = new CancellationTokenSource();
            _ = WatchAsync(_timer);
        }
    }
    public void Recovered(string stepId)
    {
        lock (_gate)
        {
            if (Expired || _timer == null || _failedStep != stepId) return;
            _timer.Cancel(); _timer.Dispose(); _timer = null; _failedStep = null;
        }
    }
    private async Task WatchAsync(CancellationTokenSource timer)
    {
        try
        {
            await (delay ?? Task.Delay)(TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 120)), timer.Token);
            lock (_gate) { if (_disposed || _timer != timer || timer.IsCancellationRequested) return; Expired = true; }
            stop.Cancel();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }
    public void Dispose() { lock (_gate) { _disposed = true; _timer?.Cancel(); _timer?.Dispose(); _timer = null; } }
}
