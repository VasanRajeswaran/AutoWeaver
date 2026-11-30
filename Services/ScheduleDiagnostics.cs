using System.Globalization;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>One run on today's list (the status bar's Schedule menu): from the Server Worker's plan, not the saved settings.</summary>
public sealed record TodayRun(string ScheduleId, string WorkflowId, string WorkflowName, DateTimeOffset At, string Time, string State, string? Reason, bool IsNext);

/// <summary>
/// 0.20.6: what the Schedules window and the status bar show about each schedule, worked out from the worker's actual plan
/// (its queue copy): configuration and revision, next run, pending runs, last result, worker sync, and why runs were
/// skipped or failed. Pure functions with an explicit clock, so they are unit-tested.
/// </summary>
public static class ScheduleDiagnostics
{
    public const string Planned = "planned", Running = "running", Paused = "paused", Succeeded = "succeeded", Failed = "failed",
        Missed = "missed", Skipped = "skipped", WaitingForBrowser = "waiting for the browser", Waiting = "waiting";

    private static string Local(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
    private static string Short(string? text, int most = 90)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = text.Trim();
        return text.Length <= most ? text : text[..(most - 1)].TrimEnd() + "…";
    }

    /// <summary>Today's runs of one schedule: today's plan, or today's archived day once the worker moved on.</summary>
    private static IEnumerable<ScheduledRun> TodaySlots(WorkflowSchedule schedule, DateOnly today) =>
        schedule.PlanDate == today ? schedule.Slots : schedule.History.FirstOrDefault(day => day.PlanDate == today)?.Slots ?? [];

    /// <summary>The state word and short reason of one run, as the status bar's menu shows them.</summary>
    public static (string State, string? Reason) StateOf(WorkflowSchedule schedule, ScheduledRun slot, DateTimeOffset now, BackgroundJob? activeRun = null)
    {
        switch (slot.Status)
        {
            case ScheduledRunStatus.Running:
                return activeRun?.Status == BackgroundJobStatus.Paused ? (Paused, Short(activeRun.Message)) : (Running, null);
            case ScheduledRunStatus.Succeeded: return (Succeeded, null);
            case ScheduledRunStatus.Failed: return (Failed, Short(slot.Message));
            case ScheduledRunStatus.Interrupted: return (Failed, Short("Interrupted. " + slot.Message));
            case ScheduledRunStatus.Missed: return (Missed, Short(slot.Message));
            case ScheduledRunStatus.Cancelled: return (Skipped, Short(slot.Message));
        }
        if (!schedule.Enabled) return (Skipped, Short("Schedule off: " + (string.IsNullOrEmpty(schedule.PauseReason) ? "Turned off." : schedule.PauseReason)));
        if (slot.Revision != schedule.Revision) return (Skipped, "Replaced by a newer revision of the settings.");
        if (slot.Message?.StartsWith("Waiting: ", StringComparison.Ordinal) == true)
            return (slot.Message.Contains("browser", StringComparison.OrdinalIgnoreCase) ? WaitingForBrowser : Waiting, Short(slot.Message["Waiting: ".Length..]));
        if (slot.DueAt <= now) return (Planned, "Due now; waiting for the Server Worker.");
        return (Planned, string.IsNullOrEmpty(slot.Message) ? null : Short(slot.Message));
    }

    /// <summary>Every run today across all schedules, in time order, with the next one to start marked.</summary>
    public static IReadOnlyList<TodayRun> Today(IEnumerable<WorkflowSchedule> schedules, DateTimeOffset now, TimeZoneInfo zone, Func<WorkflowSchedule, BackgroundJob?>? activeRun = null)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var rows = new List<TodayRun>();
        foreach (var schedule in schedules)
        {
            var active = activeRun?.Invoke(schedule);
            foreach (var slot in TodaySlots(schedule, today))
            {
                var (state, reason) = StateOf(schedule, slot, now, active);
                rows.Add(new TodayRun(schedule.Id, schedule.WorkflowId, schedule.WorkflowName, slot.DueAt, Local(slot.DueAt, zone), state, string.IsNullOrEmpty(reason) ? null : reason, false));
            }
        }
        rows = rows.OrderBy(row => row.At).ThenBy(row => row.WorkflowName, StringComparer.CurrentCultureIgnoreCase).ToList();
        // The next run: the one running now, else the earliest that will still start.
        var next = rows.FindIndex(row => row.State is Running or Paused);
        if (next < 0) next = rows.FindIndex(row => row.State is Planned or Waiting or WaitingForBrowser);
        if (next >= 0) rows[next] = rows[next] with { IsNext = true };
        return rows;
    }

    /// <summary>The diagnostics lines of one schedule's card: label and text.</summary>
    public static IReadOnlyList<(string Label, string Text)> Describe(WorkflowSchedule schedule, BackgroundWorkerStatus? worker, bool? inWorkerQueue, DateTimeOffset now, TimeZoneInfo zone)
    {
        var lines = new List<(string, string)>();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        string When(DateTimeOffset at)
        {
            var local = TimeZoneInfo.ConvertTime(at, zone);
            var date = DateOnly.FromDateTime(local.DateTime);
            return (date == today ? "today" : date == today.AddDays(1) ? "tomorrow" : local.ToString("ddd d MMM", CultureInfo.InvariantCulture)) + " " + local.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        lines.Add(("Settings", ScheduleText.Summary(schedule) + $" · retries {ScheduledRunRetry.RetriesOf(schedule)}"));
        if (schedule.AddVariableDelay) lines.Add(("Runtime target", $"{schedule.MinimumRuntimeMinutes}–{schedule.MaximumRuntimeMinutes} minutes, randomized per run; finish times are approximate"));
        lines.Add(("Error recovery limit", $"{schedule.ErrorTimeoutMinutes} minutes; later runs remain enabled after a failure"));
        lines.Add(("Revision", schedule.Revision == 0 ? "not yet saved by the Server Worker" : $"{schedule.Revision}" + (schedule.RevisedAt is { } saved ? $", saved {When(saved)}" : "")));
        var pending = schedule.Enabled ? schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending && slot.Revision == schedule.Revision).OrderBy(slot => slot.DueAt).ToList() : [];
        lines.Add(("Next run", !schedule.Enabled ? "none: the schedule is off" + (schedule.NeedsReview ? " (paused for review)" : "")
            : schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Running) ? "running now"
            : pending.FirstOrDefault() is { } first ? When(first.DueAt) + (first.DueAt <= now ? " (due; waiting to start)" : "")
            : schedule.PlanDate == today ? "none left today; the next active day is planned when it starts"
            : "planned when the next active day starts"));
        lines.Add(("Pending", pending.Count == 0 ? "none" : string.Join(", ", pending.Take(8).Select(slot => Local(slot.DueAt, zone))) + (pending.Count > 8 ? $" +{pending.Count - 8} more" : "")));
        var finished = schedule.Slots.Concat(schedule.History.SelectMany(day => day.Slots))
            .Where(slot => slot.Status is not (ScheduledRunStatus.Pending or ScheduledRunStatus.Running) && slot.CompletedAt != null).OrderByDescending(slot => slot.CompletedAt).ToList();
        lines.Add(("Last result", finished.FirstOrDefault() is { } last
            ? $"{StateOf(schedule, last, now).State} ({When(last.DueAt)})" + (last.Status == ScheduledRunStatus.Succeeded || string.IsNullOrEmpty(last.Message) ? "" : ": " + Short(last.Message, 160))
            : "no run yet"));
        if (!schedule.Enabled && !string.IsNullOrEmpty(schedule.PauseReason))
            lines.Add((schedule.NeedsReview ? "Paused for review" : "Off", Short(schedule.PauseReason, 200) + (schedule.NeedsReview ? " Edit or turn it on to resume; that clears this." : "")));
        lines.Add(("Server Worker", worker == null ? "status unknown"
            : (worker.IsRunning ? "connected" : "not running") + (worker.HeartbeatAt is { } beat ? $", last heartbeat {TimeZoneInfo.ConvertTime(beat, zone):HH:mm:ss}" : "")
              + (inWorkerQueue == false ? "; this schedule is not in its queue (save it again)"
                 : schedule.Revision == 0 ? "" : schedule.WorkerRevision == schedule.Revision ? $"; holds revision {schedule.WorkerRevision}" : $"; holds revision {schedule.WorkerRevision}, revision {schedule.Revision} not picked up yet")
              + (worker.IsRunning && worker.ActiveJobId == null && !string.IsNullOrEmpty(worker.Message) ? " · " + Short(worker.Message, 160) : "")));
        var problems = TodaySlots(schedule, today).Where(slot => slot.Status is ScheduledRunStatus.Failed or ScheduledRunStatus.Missed or ScheduledRunStatus.Interrupted or ScheduledRunStatus.Cancelled)
            .OrderByDescending(slot => slot.DueAt).Take(4).ToList();
        foreach (var slot in problems)
        {
            var (state, reason) = StateOf(schedule, slot, now);
            lines.Add(($"{Local(slot.DueAt, zone)} {state}", string.IsNullOrEmpty(reason) ? "no reason recorded" : Short(slot.Message, 220)));
        }
        return lines;
    }
}
