using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Short checks for several schedules per workflow, the conflict manager and runs held behind a longer run (0.21), plus the
/// scheduling behaviour they must not change. Pure scheduling logic on a fixed UTC clock in a temporary queue: no browser,
/// no worker process, no network. The person's own schedule files are only read, from copies.
/// Run with <c>AutoWeaver.exe --schedule-conflict-check</c>; results go to schedule-conflict-checks.json.
/// </summary>
public static class ScheduleConflictChecks
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    // Tuesday 1 December 2026, 09:00 UTC.
    private static readonly DateTimeOffset Morning = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static DateOnly Day => DateOnly.FromDateTime(Morning.UtcDateTime);

    public static async Task<IReadOnlyList<string>> RunAsync(string output)
    {
        Directory.CreateDirectory(output);
        var passed = new List<string>();
        void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException("Failed: " + what); passed.Add(what); }

        await ScheduleRuntimeChecks.RunAsync(passed);
        {
            var planner = new RandomDailyScheduler(Utc, new Random(11));
            var schedule = Fixed("Disk recovery", 10, "10:00", "14:00");
            planner.EnsurePlan(schedule, Morning);
            var first = schedule.Slots[0];
            var refused = false;
            try { planner.ClaimDueAndPersist(schedule, Morning.AddHours(1), () => throw new IOException("Injected disk write failure")); }
            catch (IOException) { refused = true; }
            Check(refused && first.Status == ScheduledRunStatus.Pending && first.StartedAt == null, "A failed claim save rolls back Running and allows retry.");
            var writes = 0;
            var claimed = planner.ClaimDueAndPersist(schedule, Morning.AddHours(1), () => writes++);
            Check(ReferenceEquals(claimed, first) && writes == 1 && first.Status == ScheduledRunStatus.Running, "Recovered storage persists the same slot before execution.");
            planner.Complete(schedule, first.Id, ScheduledRunStatus.Failed, Morning.AddHours(1).AddMinutes(5));
            Check(planner.ClaimDueAndPersist(schedule, Morning.AddHours(5), () => writes++) != null && schedule.Enabled, "A failed run does not prevent the next scheduled slot from being claimed.");
        }

        await JobReportingDeliveryChecks.RunAsync(passed);
        await ForceRunChecks.RunAsync(passed);

        // ---------------------------------------------------------------- unchanged behaviour (regression)
        {
            var planner = new RandomDailyScheduler(Utc, new Random(7));
            var random = Random("Orders", "09:00", "17:00", 5, reserve: 10, gap: 30);
            planner.EnsurePlan(random, Morning);
            Check(random.Slots.Count == 5 && random.Slots.All(s => s.DueAt >= Morning && s.DueAt < Morning.AddHours(8))
                && random.Slots.Zip(random.Slots.Skip(1)).All(p => p.Second.DueAt - p.First.DueAt >= TimeSpan.FromMinutes(30)),
                "A random day still plans its runs inside the window at the required spacing.");

            var fixedTimes = Fixed("Invoices", 10, "10:00", "14:00");
            planner.EnsurePlan(fixedTimes, Morning);
            Check(planner.ClaimDue(fixedTimes, Morning.AddHours(1).AddMinutes(31)) == null && fixedTimes.Slots[0].Status == ScheduledRunStatus.Missed,
                "A fixed time that is not held is still missed after its 30-minute grace.");

            var late = Random("Reports", "09:00", "10:00", 1, reserve: 10);
            planner.EnsurePlan(late, Morning);
            Check(planner.ClaimDue(late, Morning.AddHours(1).AddMinutes(1)) == null && late.Slots[0].Status == ScheduledRunStatus.Missed,
                "A random run that is not held is still missed when its window ends.");

            var busy = Fixed("Busy", 10, "10:00");
            var other = Random("Other", "09:00", "11:00", 3, reserve: 10);
            planner.EnsurePlan(busy, Morning);
            planner.EnsurePlan(other, Morning, date => ScheduleConflicts.Reserved([busy], date, Utc));
            var at = busy.Slots[0].DueAt;
            Check(other.Slots.All(s => s.DueAt >= at.AddMinutes(10) || s.DueAt.AddMinutes(10) <= at),
                "Random times are still drawn around another schedule's reserved time.");
        }

        // ---------------------------------------------------------------- several schedules per workflow
        {
            var workflow = Guid.NewGuid().ToString("N");
            var first = Fixed("Orders", 10, "10:00"); first.WorkflowId = workflow;
            var second = Fixed("Orders", 10, "15:00"); second.WorkflowId = workflow;
            ScheduleStore.Validate([first, second]);
            passed.Add("Two schedules of the same workflow are valid together.");
            var twin = Fixed("Orders", 10, "16:00"); twin.WorkflowId = workflow; twin.Id = first.Id;
            var refused = false;
            try { ScheduleStore.Validate([first, twin]); } catch (InvalidDataException) { refused = true; }
            Check(refused, "Two schedules with the same ID are still refused.");

            var store = new ScheduleStore(Path.Combine(output, "schedules.json"));
            store.Save([first, second]);
            var loaded = store.Load();
            Check(store.LastLoadWarning == null && loaded.Count == 2 && loaded.Select(s => s.Id).ToHashSet().SetEquals([first.Id, second.Id]),
                "Both schedules of one workflow save and load back.");

            var queue = new BackgroundJobStore(Path.Combine(output, "queue-several"));
            var flow = Flow(workflow, "Orders");
            first.Enabled = second.Enabled = false;
            queue.SaveSchedule(Request(flow), first, Morning); queue.SaveSchedule(Request(flow), second, Morning);
            Check(queue.GetSchedules().Count == 2 && queue.GetScheduleById(first.Id) != null && queue.GetScheduleById(second.Id) != null,
                "The worker's queue keeps both schedules of one workflow.");
            second.MinimumGapMinutes = 5;
            queue.SaveSchedule(Request(flow), second, Morning);
            Check(queue.GetSchedules().Count == 2 && queue.GetScheduleById(second.Id)!.MinimumGapMinutes == 5 && queue.GetScheduleById(first.Id)!.MinimumGapMinutes == 0,
                "Saving one schedule updates only that schedule.");
            queue.DeleteScheduleById(first.Id);
            Check(queue.GetSchedules().Count == 1 && queue.GetScheduleById(second.Id) != null, "Deleting one schedule keeps the workflow's other schedule.");
            queue.SaveSchedule(Request(flow), first, Morning);
            queue.DeleteSchedule(workflow);
            Check(queue.GetSchedules().Count == 0, "Deleting a workflow's schedules removes all of them.");
        }

        // ---------------------------------------------------------------- the conflict manager
        {
            var a = Fixed("A", 10, "10:00"); a.Enabled = true;
            var same = Fixed("B", 10, "10:00");
            Check(ScheduleConflictManager.Check(same, [a], Day).Count > 0, "Two fixed schedules at the same time clash.");
            var near = Fixed("B", 10, "10:05");
            Check(ScheduleConflictManager.Check(near, [a], Day).Count > 0, "A fixed time inside another's reserved time clashes.");
            var apart = Fixed("B", 10, "10:30");
            Check(ScheduleConflictManager.Check(apart, [a], Day).Count == 0, "Fixed times further apart than their reserved time do not clash.");
            var sameWorkflow = Fixed("A", 10, "10:00"); sameWorkflow.WorkflowId = a.WorkflowId;
            Check(ScheduleConflictManager.Check(sameWorkflow, [a], Day).Count > 0, "Two schedules of the same workflow at the same time clash.");
            var off = Fixed("C", 10, "10:00"); off.Enabled = false;
            Check(ScheduleConflictManager.Check(same, [off], Day).Count == 0, "A schedule that is off never clashes.");
            var roomy = Random("R", "09:00", "17:00", 3, reserve: 10);
            Check(ScheduleConflictManager.Check(roomy, [a], Day).Count == 0, "A random window with room around a fixed run does not clash.");
            var packed = Random("R", "09:58", "10:08", 1, reserve: 10);
            Check(ScheduleConflictManager.Check(packed, [a], Day).Count > 0, "A random window that a fixed run fills completely clashes.");
            var monday = Fixed("Mon", 10, "10:00"); monday.Recurrence = "weekly"; monday.Weekdays = [DayOfWeek.Monday]; monday.Days = [new() { Day = DayOfWeek.Monday, Mode = "fixed", FixedTimes = ["10:00"] }]; monday.Enabled = true;
            var tuesday = Fixed("Tue", 10, "10:00"); tuesday.Recurrence = "weekly"; tuesday.Weekdays = [DayOfWeek.Tuesday]; tuesday.Days = [new() { Day = DayOfWeek.Tuesday, Mode = "fixed", FixedTimes = ["10:00"] }];
            Check(ScheduleConflictManager.Check(tuesday, [monday], Day).Count == 0, "The same time on different weekdays does not clash.");
            var ended = Fixed("Old", 10, "10:00"); ended.EndDate = Day.AddDays(-1);
            Check(ScheduleConflictManager.Check(ended, [a], Day).Count == 0, "A schedule past its stop date does not clash.");
        }

        // ---------------------------------------------------------------- a run that takes longer than planned
        {
            var planner = new RandomDailyScheduler(Utc, new Random(7));
            var held = Fixed("Second", 10, "10:00");
            planner.EnsurePlan(held, Morning);
            RandomDailyScheduler.HoldBehindRun(held, Morning.AddHours(1).AddMinutes(1), "'First'");
            var claim = planner.ClaimDue(held, Morning.AddHours(1).AddMinutes(55));
            Check(claim != null && held.Slots[0].Status == ScheduledRunStatus.Running, "A fixed run held behind a longer run starts late instead of being missed.");

            var window = Random("Window", "09:00", "10:00", 1, reserve: 10);
            planner.EnsurePlan(window, Morning);
            var due = window.Slots[0].DueAt;
            RandomDailyScheduler.HoldBehindRun(window, due.AddSeconds(1), "'First'");
            Check(planner.EnsurePlan(window, Morning.AddHours(2)) == false && window.Slots[0].Status == ScheduledRunStatus.Pending,
                "A held random run keeps its day's plan after the window ends.");
            Check(planner.ClaimDue(window, Morning.AddHours(2)) != null, "A held random run starts after its window has ended.");

            var stale = Fixed("Stale", 10, "10:00");
            planner.EnsurePlan(stale, Morning);
            RandomDailyScheduler.HoldBehindRun(stale, Morning.AddHours(1).AddMinutes(1), "'First'");
            Check(planner.ClaimDue(stale, Morning.AddHours(13).AddMinutes(1)) == null && stale.Slots[0].Status == ScheduledRunStatus.Missed,
                "A run held for more than 12 hours is missed.");

            var notYet = Fixed("Later", 10, "12:00");
            planner.EnsurePlan(notYet, Morning);
            Check(!RandomDailyScheduler.HoldBehindRun(notYet, Morning.AddHours(1), "'First'") && !notYet.Slots[0].HeldBehindRun,
                "Runs that are not due yet are not held.");
            var tooLate = Fixed("TooLate", 10, "10:00");
            planner.EnsurePlan(tooLate, Morning);
            Check(!RandomDailyScheduler.HoldBehindRun(tooLate, Morning.AddHours(1).AddMinutes(45), "'First'"),
                "A fixed run already past its grace is not held afterwards (unless the caller was busy since before it was due).");
            Check(RandomDailyScheduler.HoldBehindRun(tooLate, Morning.AddHours(1).AddMinutes(45), "'First'", since: Morning.AddMinutes(50)),
                "A run that came due while the caller was busy running is held.");
        }

        // ---------------------------------------------------------------- the worker's queue: run straight after
        {
            var root = Path.Combine(output, "queue-hold");
            var queue = new BackgroundJobStore(root);
            var planner = new RandomDailyScheduler(Utc, new Random(7));
            var first = Fixed("First", 10, "09:30"); first.Enabled = true;
            var second = Fixed("Second", 10, "09:45"); second.Enabled = true;
            Check(ScheduleConflictManager.Check(second, [first], Day).Count == 0, "The two queued schedules do not clash on paper.");
            queue.SaveSchedule(Request(Flow(first.WorkflowId, "First")), first, Morning, planner);
            queue.SaveSchedule(Request(Flow(second.WorkflowId, "Second")), second, Morning, planner);
            var job = queue.ClaimNext(Morning.AddMinutes(30), planner);
            Check(job?.ScheduleId == first.Id, "The first schedule's run starts at its time.");
            queue.Heartbeat(job!.Id, Morning.AddMinutes(46));
            Check(queue.GetScheduleById(second.Id)!.Slots.Single().HeldBehindRun, "The second run, due while the first is still going, is held.");
            queue.Complete(job.Id, BackgroundJobStatus.Succeeded, Morning.AddMinutes(100), "Done.");
            var next = queue.ClaimNext(Morning.AddMinutes(100), planner);
            var slot = queue.GetScheduleById(second.Id)!.Slots.Single();
            Check(next?.ScheduleId == second.Id && next.Status == BackgroundJobStatus.Running && slot.Status == ScheduledRunStatus.Running,
                "When the first run finishes 55 minutes late, the held run starts straight after it.");

            var control = new BackgroundJobStore(Path.Combine(output, "queue-control"));
            var lone = Fixed("Lone", 10, "09:45"); lone.Enabled = true;
            control.SaveSchedule(Request(Flow(lone.WorkflowId, "Lone")), lone, Morning, planner);
            control.ClaimNext(Morning.AddMinutes(10), planner);
            var claimedLate = control.ClaimNext(Morning.AddMinutes(100), planner);
            var saved = control.GetScheduleById(lone.Id)!;
            var original = saved.Slots.Concat(saved.History.SelectMany(day => day.Slots)).Single(s => s.DueAt == Morning.AddMinutes(45));
            Check(claimedLate == null && original.Status == ScheduledRunStatus.Missed,
                "Without a run ahead of it, a fixed run found 55 minutes late is still missed (unchanged).");
        }

        // A failed scheduled claim releases the real persisted worker queue.
        {
            var queue = new BackgroundJobStore(Path.Combine(output, "queue-error"));
            var planner = new RandomDailyScheduler(Utc, new Random(19));
            var scheduled = Fixed("Paced", 10, "09:30", "10:00", "10:30", "11:00", "11:30");
            scheduled.Enabled = true; scheduled.AddVariableDelay = true; scheduled.ErrorTimeoutMinutes = 15;
            queue.SaveSchedule(Request(Flow(scheduled.WorkflowId, "Paced")), scheduled, Morning, planner);
            var first = queue.ClaimNext(Morning.AddMinutes(30), planner)!;
            Check(first.TargetRuntimeSeconds is >= 180 and <= 600 && first.ErrorTimeoutMinutes == 15, "The claimed worker job receives its saved duration and error timeout.");
            queue.Complete(first.Id, BackgroundJobStatus.Succeeded, Morning.AddMinutes(40), "Done");
            var second = queue.ClaimNext(Morning.AddHours(1), planner)!;
            queue.Complete(second.Id, BackgroundJobStatus.Failed, Morning.AddHours(1).AddMinutes(15), "Error timeout");
            var third = queue.ClaimNext(Morning.AddMinutes(90), planner);
            Check(third != null && third.Id != second.Id && queue.GetScheduleById(scheduled.Id)!.Enabled,
                "After run two fails, the persisted worker queue starts run three without intervention.");
        }


        // Real persisted queue, independent instances and seeded control interleavings.
        {
            var root=Path.Combine(output,"concurrent-claims");var queue=new BackgroundJobStore(root);
            for(var i=0;i<12;i++)queue.Enqueue(Request(Flow(Guid.NewGuid().ToString("N"),"Concurrent "+i)));
            var claimed=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Task.Run(()=>new BackgroundJobStore(root).ClaimNext(Morning,new RandomDailyScheduler(Utc)))));
            Check(claimed.Count(j=>j!=null)==1 && queue.GetJobs().Count(j=>j.Status==BackgroundJobStatus.Running)==1,"Eight independent queue clients can claim only one active job.");
            var random=new System.Random(20261209);
            var terminal=new HashSet<string>();
            for(var round=0;round<12;round++) {
                var current=queue.GetJobs().SingleOrDefault(j=>j.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused) ?? queue.ClaimNext(Morning.AddMinutes(round),new RandomDailyScheduler(Utc));
                if(current==null)break;
                var id=current.Id;
                Action[] operations=[()=>queue.PauseJob(id),()=>queue.ResumeJob(id),()=>queue.MarkPaused(id,true,Morning,TimeSpan.FromMinutes(15)),()=>queue.Cancel(id),()=>queue.Complete(id,BackgroundJobStatus.Failed,Morning.AddMinutes(round),"Fixture end")];
                await Task.WhenAll(operations.OrderBy(_=>random.Next()).Select(operation=>Task.Run(operation)));
                var done=queue.GetJob(id)!;
                Check(done.Status==BackgroundJobStatus.Failed && !done.PauseRequested && done.CompletedAt!=null,"Seed 20261209 round "+round+": completion wins over stale pause/resume callbacks.");
                Check(terminal.Add(id),"A terminal queue job is never dispatched twice (round "+round+").");
            }
        }

        {
            var london=TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time");
            var spring=RandomDailyScheduler.FixedInstants([new(1,30),new(1,45)],new(2026,3,29),london);
            Check(spring.Count==1 && spring[0].UtcDateTime.Hour==1 && spring[0].Minute==0,"Spring DST skipped times coalesce at the next valid instant.");
            var autumn=RandomDailyScheduler.FixedInstants([new(1,30)],new(2026,10,25),london);
            Check(autumn.Count==1 && autumn[0].UtcDateTime.Hour==0,"Autumn repeated local time selects exactly one instant.");
            var schedule=Fixed("Clock rollback",10,"01:30");var scheduler=new RandomDailyScheduler(london);
            var midnight=new DateTimeOffset(2026,10,25,0,0,0,TimeSpan.Zero);scheduler.EnsurePlan(schedule,midnight);
            var claimed=scheduler.ClaimDue(schedule,midnight.AddMinutes(30));
            Check(claimed!=null,"DST fixture actually claimed its due slot.");
            scheduler.Complete(schedule,claimed!.Id,ScheduledRunStatus.Succeeded,midnight.AddMinutes(35));
            Check(scheduler.ClaimDue(schedule,midnight.AddMinutes(10))==null && scheduler.ClaimDue(schedule,midnight.AddMinutes(90))==null,"Clock rollback and the repeated autumn hour cannot dispatch the completed slot again.");
        }

        // Retry state is independent of wall-clock jumps: cancellation is checked
        // before each attempt, including after a callback asks to retry.
        {
            using var stop=new CancellationTokenSource();stop.Cancel();var calls=0;var refused=false;
            try{await ScheduledRunRetry.RunAsync(3,(_,_)=>{calls++;return Task.FromResult(true);},stop.Token);}catch(OperationCanceledException){refused=true;}
            Check(refused&&calls==0,"A cancelled retry loop never starts its first attempt.");
        }
        {
            using var stop=new CancellationTokenSource();var calls=0;var refused=false;
            try{await ScheduledRunRetry.RunAsync(3,(_,_)=>{calls++;stop.Cancel();return Task.FromResult(true);},stop.Token);}catch(OperationCanceledException){refused=true;}
            Check(refused&&calls==1,"Cancellation between attempts prevents a second dispatch.");
        }
        {
            var calls=0;var exhausted=false;
            try{await ScheduledRunRetry.RunAsync(2,(_,_)=>{calls++;return Task.FromResult(true);},CancellationToken.None);}catch(InvalidOperationException){exhausted=true;}
            Check(exhausted&&calls==2,"An exhausted retry budget reports failure after exactly its allowed attempts.");
            calls=0;await ScheduledRunRetry.RunAsync(2,(_,_)=>{calls++;return Task.FromResult(calls<2);},CancellationToken.None);
            Check(calls==2,"A final successful attempt completes without another retry.");
            calls=0;var propagated=false;
            try{await ScheduledRunRetry.RunAsync(3,(_,_)=>{calls++;throw new IOException("Fixture failure");},CancellationToken.None);}catch(IOException){propagated=true;}
            Check(propagated&&calls==1,"An unexpected callback error is propagated without automatic redispatch.");
        }

        // ---------------------------------------------------------------- the person's own schedules (read-only copies)
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPaths.FolderName);
            var file = Path.Combine(data, "schedules.json");
            if (File.Exists(file))
            {
                var copy = Path.Combine(output, "own-schedules.json");
                File.Copy(file, copy, overwrite: true);
                var store = new ScheduleStore(copy);
                var own = store.Load();
                Check(store.LastLoadWarning == null, $"Your saved schedules ({own.Count}) still load without a warning.");
            }
            var queueFile = Path.Combine(data, "BackgroundRuns", "queue.json");
            if (File.Exists(queueFile))
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) } };
                using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(queueFile));
                var schedules = json.RootElement.EnumerateObject().FirstOrDefault(p => p.NameEquals("Schedules") || p.NameEquals("schedules")).Value;
                var list = schedules.ValueKind == JsonValueKind.Array
                    ? schedules.EnumerateArray().Select(entry => entry.EnumerateObject().First(p => p.Name.Equals("Schedule", StringComparison.OrdinalIgnoreCase)).Value.Deserialize<WorkflowSchedule>(options)!).ToList()
                    : new List<WorkflowSchedule>();
                ScheduleStore.Validate(list);
                passed.Add($"The Server Worker's saved schedules ({list.Count}) are still valid.");
            }
        }

        await File.WriteAllTextAsync(Path.Combine(output, "schedule-conflict-checks.json"),
            JsonSerializer.Serialize(new { passed = passed.Count, checks = passed }, new JsonSerializerOptions { WriteIndented = true }));
        return passed;
    }

    // ---------------------------------------------------------------- fixtures

    private static WorkflowSchedule Fixed(string name, int reserve, params string[] times)
    {
        var schedule = new WorkflowSchedule
        {
            WorkflowId = Guid.NewGuid().ToString("N"), WorkflowName = name, Enabled = true, Mode = "fixed", Recurrence = "daily",
            FixedTimes = times.ToList(), RunsPerDay = times.Length, ReserveMinutes = reserve, Retries = 0,
        };
        (schedule.StartTime, schedule.EndTime) = ScheduleStore.FixedWindow(ScheduleStore.ParseFixedTimes(times));
        return schedule;
    }

    private static WorkflowSchedule Random(string name, string start, string end, int runs, int reserve, int gap = 0) => new()
    {
        WorkflowId = Guid.NewGuid().ToString("N"), WorkflowName = name, Enabled = true, Mode = "random", Recurrence = "daily",
        StartTime = start, EndTime = end, RunsPerDay = runs, ReserveMinutes = reserve, MinimumGapMinutes = gap, Retries = 0,
    };

    private static Workflow Flow(string id, string name) => new()
    {
        Id = id, Name = name, ExecutionMode = "background", StartUrl = "https://practice.autoweaver.local/index.html",
        Steps = new() { new() { Kind = "wait", DelayMs = 100 } },
    };

    private static BackgroundExecutionRequest Request(Workflow workflow) => new()
    {
        Workflow = workflow, Options = new ReplayOptions { RepeatCount = 1, Speed = 1 }, UserAgent = "", AutoRotateIdentity = false, AllowDirectConnection = true,
    };
}
