using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

internal static class ScheduleRuntimeChecks
{
    internal static async Task RunAsync(List<string> passed)
    {
        void Check(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); passed.Add(text); }
        var schedule = new WorkflowSchedule { AddVariableDelay = true, MinimumRuntimeMinutes = 3, MaximumRuntimeMinutes = 10 };
        var due = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var targets = Enumerable.Range(0, 5).Select(i => ScheduleRuntime.TargetSeconds(schedule, due.AddHours(i))).ToArray();
        Check(targets.All(t => t >= 180 && t <= 600) && targets.Distinct().Count() == 5, "Each scheduled run receives its own bounded duration target.");
        var spread = new WorkflowSchedule { AddVariableDelay = true, MinimumRuntimeMinutes = 12, MaximumRuntimeMinutes = 15, RunsPerDay = 5 };
        spread.Slots = Enumerable.Range(0, 5).Select(i => new ScheduledRun { DueAt = due.AddHours(i) }).ToList();
        var varied = spread.Slots.Select(slot => ScheduleRuntime.TargetSeconds(spread, slot.DueAt)).Order().ToArray();
        Check(varied.First() < 12.6 * 60 && varied.Last() >= 14.4 * 60 && varied.Select(t => (int)((t - 720) / 36)).Distinct().Count() == 5,
            "Five planned runs cover all five parts of the 12–15 minute range instead of clustering near its minimum.");
        spread.MinimumRuntimeMinutes = 10; spread.MaximumRuntimeMinutes = 20; spread.RuntimeGapMinutes = 2;
        ScheduleRuntime.ValidateGap(spread);
        var spaced = spread.Slots.Select(slot => ScheduleRuntime.TargetSeconds(spread, slot.DueAt)).ToArray();
        Check(spaced.First() >= 600 && spaced.Last() <= 1200 && spaced.Zip(spaced.Skip(1)).All(p => p.Second - p.First >= 120),
            "The duration difference is at least two minutes, within the configured 10–20 minute range.");
        Check(spaced.Any(t => Math.Abs(t % 60) > .01), "Spaced targets retain randomized seconds.");
        var spreadReload = JsonSerializer.Deserialize<WorkflowSchedule>(JsonSerializer.Serialize(spread))!;
        Check(spaced.SequenceEqual(spreadReload.Slots.Select(slot => ScheduleRuntime.TargetSeconds(spreadReload, slot.DueAt))), "The per-day duration spread survives save and restart.");
        spread.MaximumRuntimeMinutes = 13;
        try { ScheduleRuntime.ValidateGap(spread); throw new Exception("Impossible duration gap was accepted"); }
        catch (System.IO.InvalidDataException) { passed.Add("Impossible run-count/duration-gap combinations are rejected clearly."); }
        var reload = JsonSerializer.Deserialize<WorkflowSchedule>(JsonSerializer.Serialize(schedule))!;
        Check(ScheduleRuntime.TargetSeconds(reload, due) == targets[0] && reload.ErrorTimeoutMinutes == 15, "Duration targets survive save/reload; the error timeout defaults to 15 minutes.");
        Check(ScheduleRuntime.EstimatedFinish(schedule, due, due.AddMinutes(4)) == due.AddMinutes(4).AddSeconds(targets[0]), "A delayed start moves its estimated finish.");
        Check(ScheduleStore.EffectiveGapMinutes(schedule) >= 10 && ScheduleConflicts.ReserveOf(schedule) >= 10, "Scheduling reserves enough time for the maximum target.");
        double elapsed = 0, added = 0; var waits = new List<double>();
        for (var i = 0; i < 100; i++)
        {
            var wait = WorkflowPacer.DelaySeconds(600, elapsed, 100 - i, i % 2 == 0 ? .7 : 1.3, 1.8);
            waits.Add(wait); added += wait; elapsed += wait + 1.8;
        }
        Check(elapsed >= 600 && elapsed < 603 && added > 400 && waits.Count(w => w > 0) > 90,
            "A three-minute workflow spreads extra waits across its actions to reach ten minutes.");
        Check(WorkflowPacer.DelaySeconds(600, 700, 10, 1) == 0 && WorkflowPacer.DelaySeconds(0, 0, 10, 1) == 0,
            "Overrunning and unpaced workflows get no extra delay.");
        Check(WorkflowPacer.DelaySeconds(600, 0, 1, 1, recordedWaitSeconds: 180) == 420,
            "A final three-minute recorded wait is included in a ten-minute target, not added on top.");
        Check(WorkflowPacer.DelaySeconds(600, 500, 1, 1, recordedWaitSeconds: 180) == 0,
            "Upcoming recorded waits that already exceed the target get no extra pacing.");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { await new WorkflowPacer(600).BeforeAsync(new WorkflowStep(), [], null, cancelled.Token); throw new Exception("Pacing ignored Stop"); }
        catch (OperationCanceledException) { passed.Add("Pacing responds to cancellation."); }
        try { await new WorkflowPacer(600).BeforeAsync(new WorkflowStep { Kind = "extract" }, [], null, cancelled.Token); throw new Exception("Read-only workflow did not pace its final step"); }
        catch (OperationCanceledException) { passed.Add("Read-only workflows also pace their final step."); }
        var pending = new List<TaskCompletionSource>();
        Task Delay(TimeSpan _, CancellationToken token) { var t = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); pending.Add(t); token.Register(() => t.TrySetCanceled(token)); return t.Task; }
        using var stop = new CancellationTokenSource();
        using var deadline = new ErrorRecoveryDeadline(stop, 15, Delay);
        Check(pending.Count == 0 && !stop.IsCancellationRequested, "A healthy run never starts the error clock.");
        deadline.Observe("field"); deadline.Observe("field"); deadline.Recovered("other");
        Check(pending.Count == 1, "Retries and unrelated completed steps do not reset an unresolved error deadline.");
        deadline.Recovered("field");
        Check(!stop.IsCancellationRequested && pending[0].Task.IsCanceled, "Verified recovery removes the deadline so healthy pacing can continue.");
        using (var prepStop = new CancellationTokenSource())
        using (var prepDeadline = new ErrorRecoveryDeadline(prepStop, 15, Delay))
        {
            prepDeadline.Observe();
            var preparationTimer = pending.Last();
            prepDeadline.Recovered("");
            Check(preparationTimer.Task.IsCanceled && !prepStop.IsCancellationRequested,
                "Successful browser preparation clears the prior setup-error deadline.");
            prepDeadline.Observe("field");
            var fieldTimer = pending.Last();
            prepDeadline.Recovered("");
            Check(!fieldTimer.Task.IsCompleted, "Successful preparation never clears an unresolved workflow-step error.");
        }
        deadline.Observe("next"); pending.Last().SetResult();
        for (var i = 0; i < 100 && !stop.IsCancellationRequested; i++) await Task.Delay(5);
        Check(deadline.Expired && stop.IsCancellationRequested, "An unresolved error cancels the run when its deadline expires.");
        schedule.Enabled = true;
        schedule.Slots = Enumerable.Range(0, 5).Select(i => new ScheduledRun { DueAt = due.AddHours(i), Status = i == 1 ? ScheduledRunStatus.Running : i == 0 ? ScheduledRunStatus.Succeeded : ScheduledRunStatus.Pending, StartedAt = i <= 1 ? due.AddHours(i) : null }).ToList();
        new RandomDailyScheduler(TimeZoneInfo.Utc).Complete(schedule, schedule.Slots[1].Id, ScheduledRunStatus.Failed, due.AddHours(1).AddMinutes(15), "Error timeout");
        Check(schedule.Enabled && !schedule.NeedsReview && schedule.Slots.Skip(2).All(s => s.Status == ScheduledRunStatus.Pending), "Failure of run two leaves runs three, four and five enabled and pending.");
    }
}
