using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>The scheduler's windows with in-memory data: nothing here touches the saved schedules or Task Scheduler.</summary>
public static class ScheduleWindowChecks
{
    private sealed class MemoryHost : ISchedulerHost
    {
        public List<WorkflowSchedule> Items { get; } = new();
        public List<Workflow> Library { get; } = new();
        public List<string> Messages { get; } = new();
        public IReadOnlyList<WorkflowSchedule> Schedules => Items;
        public string? CurrentWorkflowId => Library.FirstOrDefault()?.Id;
        public IReadOnlyList<ScheduleWorkflow> Workflows() => Library.Select(flow => new ScheduleWorkflow(flow.Id, flow.Name)).ToList();
        public void Refresh() { }
        public void Save(WorkflowSchedule schedule) { ScheduleStore.Validate(schedule); Items.RemoveAll(s => s.Id == schedule.Id); Items.Add(schedule); ScheduleStore.Validate(Items); }
        public void Delete(WorkflowSchedule schedule) => Items.RemoveAll(s => s.Id == schedule.Id);
        public Workflow? LoadWorkflow(string workflowId) => Library.FirstOrDefault(flow => flow.Id == workflowId);
        public void ImportWorkflow(Workflow workflow) { Library.RemoveAll(flow => flow.Id == workflow.Id); Library.Add(workflow); }
        public void Log(string message) => Messages.Add(message);
        // 0.20.5: one Server Worker job, for the Pause, Resume and Stop controls.
        public BackgroundJob? Active { get; set; }
        public BackgroundJob? ActiveRun(WorkflowSchedule schedule) => Active?.ScheduleId == schedule.Id ? Active : null;
        public void PauseRun(BackgroundJob job) { Messages.Add("pause " + job.Id); job.PauseRequested = true; }
        public void ResumeRun(BackgroundJob job) { Messages.Add("resume " + job.Id); job.PauseRequested = false; job.Status = BackgroundJobStatus.Running; job.PausedAt = null; }
        public void StopRun(BackgroundJob job) { Messages.Add("stop " + job.Id); job.CancelRequested = true; }
        public TimeSpan? PauseLimit => TimeSpan.FromMinutes(30);
    }

    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Tree(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static System.Windows.Controls.Button? ButtonWith(DependencyObject root, string text) =>
        Tree(root).OfType<System.Windows.Controls.Button>().FirstOrDefault(button => Tree(button).OfType<System.Windows.Controls.TextBlock>().Any(block => block.Text == text));

    /// <summary>
    /// 0.20.5: saving changed settings in the editor during the day keeps today's started runs and counts them (it does not
    /// start today again), and the scheduler shows a paused Server Worker run truthfully with Resume, Pause and Stop.
    /// </summary>
    private static async Task ReconcileAndPauseAsync(Workflow flow, string output)
    {
        var planner = new RandomDailyScheduler();
        var zone = planner.TimeZone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, zone).DateTime);
        var morning = new DateTimeOffset(today.ToDateTime(new TimeOnly(6, 0)), zone.GetUtcOffset(today.ToDateTime(new TimeOnly(6, 0))));
        var schedule = Weekly(flow, 10, true, ScheduleText.WeekOrder.Select(day => Random(day, 4, 4, "09:00", "17:00")).ToArray());
        planner.EnsurePlan(schedule, morning);
        foreach (var slot in schedule.Slots.Take(2).ToList())
        {
            var claim = planner.ClaimDue(schedule, slot.DueAt) ?? throw new InvalidOperationException("SCHEDULER CHECK: fixture claim failed.");
            planner.Complete(schedule, claim.Id, ScheduledRunStatus.Succeeded, slot.DueAt.AddMinutes(1));
        }
        var done = schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Succeeded).Select(slot => slot.Id).ToList();
        var edited = schedule.Slots[1].DueAt.AddMinutes(5);
        var editor = new ScheduleEditorWindow([new ScheduleWorkflow(flow.Id, flow.Name)], schedule, [], () => null) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000 };
        editor.Show(); await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        var reserve = (System.Windows.Controls.TextBox)editor.GetType().GetField("_reserve", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(editor)!;
        reserve.Text = "20";   // a changed setting
        await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        var result = editor.BuildResult(edited);
        editor.Close();
        ScheduleStore.Validate(result);
        Check(result.PlanDate == today && done.All(id => result.Slots.Any(slot => slot.Id == id && slot.Status == ScheduledRunStatus.Succeeded)),
            "Saving changed settings mid-day lost today's finished runs.");
        var pending = result.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending).ToList();
        Check(pending.Count == 2 && pending.All(slot => slot.DueAt > edited) && result.Slots.Count == 4, $"4 runs with 2 done should leave 2 after the edit: {pending.Count} pending of {result.Slots.Count}.");
        Check(ScheduleEditorWindow.TodayNote(schedule, result, today)?.StartsWith("Today: 2 runs have already succeeded", StringComparison.Ordinal) == true, "The editor did not explain today's runs that count.");

        // 0.20.6: a schedule paused for review after a failure opens switched on, says why, and its result is on and cleared.
        var failed = Weekly(flow, 10, true, ScheduleText.WeekOrder.Select(day => Random(day, 3, 3, "09:00", "17:00")).ToArray());
        planner.EnsurePlan(failed, morning);
        var claimed = planner.ClaimDue(failed, failed.Slots[0].DueAt)!;
        planner.Complete(failed, claimed.Id, ScheduledRunStatus.Failed, failed.Slots[0].DueAt.AddMinutes(1), "Run failed; review the run log.");
        Check(failed.Enabled && !failed.NeedsReview, "A failed run blocked later scheduled runs.");
        planner.Pause(failed, "Explicit pause for review", failed.Slots[0].DueAt.AddMinutes(1));
        var reviewer = new ScheduleEditorWindow([new ScheduleWorkflow(flow.Id, flow.Name)], failed, [], () => null) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000 };
        reviewer.Show(); await reviewer.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        var enabledBox = (System.Windows.Controls.CheckBox)reviewer.GetType().GetField("_enabled", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(reviewer)!;
        var notesText = ((System.Windows.Controls.TextBlock)reviewer.GetType().GetField("_notes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(reviewer)!).Text;
        var reviewed = reviewer.BuildResult(failed.Slots[0].DueAt.AddMinutes(10));
        reviewer.Close();
        Check(enabledBox.IsChecked == true && notesText.Contains("Paused for review"), "Editing a schedule paused for review did not open switched on with the reason shown.");
        Check(reviewed.Enabled && !reviewed.NeedsReview && reviewed.PauseReason == null && reviewed.Slots.Count(slot => slot.Status == ScheduledRunStatus.Pending) == 3,
            "Saving the reviewed schedule did not clear the pause, or the failed run still counted toward today.");

        // 0.20.6: the status bar's Schedule menu lists today's runs in time order, marks the next, and ends with Open Schedules.
        var opened = new List<string?>();
        var menu = MainWindow.BuildTodayMenu(ScheduleDiagnostics.Today([schedule, failed], edited, zone), id => opened.Add(id));
        var headers = menu.Items.OfType<System.Windows.Controls.MenuItem>().Select(item => item.Header as string ?? "").ToList();
        Check(headers.Count > 2 && headers[^1] == "Open Schedules" && headers.Count(h => h.StartsWith("Next · ", StringComparison.Ordinal)) == 1, "The Schedule menu: " + string.Join(" | ", headers));
        menu.Items.OfType<System.Windows.Controls.MenuItem>().First().RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
        Check(opened.Count == 1 && opened[0] != null, "A row of the Schedule menu did not open its schedule.");
        var empty = MainWindow.BuildTodayMenu([], _ => { });
        Check(empty.Items[0] is System.Windows.Controls.MenuItem { IsEnabled: false, Header: "No runs scheduled today" }, "An empty day did not say so.");

        // A run of this schedule that the Server Worker has paused.
        var running = Weekly(flow, 10, true, ScheduleText.WeekOrder.Select(day => Random(day, 2, 2, "09:00", "17:00")).ToArray());
        planner.EnsurePlan(running, morning);
        planner.ClaimDue(running, running.Slots[0].DueAt);
        var host = new MemoryHost();
        host.Library.Add(flow); host.Items.Add(running);
        host.Active = new BackgroundJob { ScheduleId = running.Id, Status = BackgroundJobStatus.Paused, StartedAt = running.Slots[0].DueAt, PausedAt = DateTimeOffset.UtcNow, StepIndex = 2, StepTotal = 9, Message = "Paused after step 3 of 9. The browser keeps its page." };
        var hub = new SchedulerWindow(host) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000 };
        hub.Show(); await hub.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        try
        {
            Check(Tree(hub).OfType<System.Windows.Controls.TextBlock>().Any(block => block.Text == "Run Paused") && Tree(hub).OfType<System.Windows.Controls.TextBlock>().Any(block => block.Text == "Run paused"),
                "A paused run was not shown as paused on its card and as the next run.");
            Check(ButtonWith(hub, "Pause") == null && ButtonWith(hub, "Stop") != null, "A paused run should offer Resume and Stop, not Pause.");
            Capture(hub, Path.Combine(output, "scheduler-run-paused.png"));
            var resume = ButtonWith(hub, "Resume") ?? throw new InvalidOperationException("SCHEDULER CHECK: a paused run has no Resume button.");
            resume.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await hub.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(host.Messages.Contains("resume " + host.Active.Id) && ButtonWith(hub, "Pause") != null && ButtonWith(hub, "Resume") == null, "Resume did not reach the run, or the card did not show it running again.");
            host.Active.StepIndex=5;
            hub.Render(false);
            hub.UpdateLayout();
            Check(Tree(hub).OfType<System.Windows.Controls.TextBlock>().Any(t=>t.Text.Contains("step 6 of 9")), "A progress-only change was lost on refresh.");
            var pause=ButtonWith(hub,"Pause");
            var timer=System.Diagnostics.Stopwatch.StartNew();
            var before=GC.GetAllocatedBytesForCurrentThread();
            for (int i=0;i<100;i++) hub.Render(false);
            var allocated=GC.GetAllocatedBytesForCurrentThread()-before;
            timer.Stop();
            Check(pause!=null && pause==ButtonWith(hub,"Pause"),"Idle refresh replaced the active run buttons.");
            File.WriteAllText(Path.Combine(output,"scheduler-refresh.txt"),$"100 unchanged scheduler polls: {timer.Elapsed.TotalMilliseconds:F2} ms, {allocated/100} UI thread bytes per poll.");
            ButtonWith(hub, "Pause")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await hub.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(host.Messages.Contains("pause " + host.Active.Id) && Tree(hub).OfType<System.Windows.Controls.TextBlock>().Any(block => block.Text == "Pausing after the current step."),
                "Pause did not reach the run, or the card did not say it pauses after the current step.");
            host.Active=null;
            var target=running.Slots[0];
            target.Status=ScheduledRunStatus.Pending;
            target.StartedAt=null;
            hub.Render(true,target.DueAt.AddSeconds(-1));
            hub.UpdateLayout();
            int DueLabels()=>Tree(hub).OfType<System.Windows.Controls.TextBlock>().Count(t=>t.Text=="Due");
            int prior=DueLabels();
            hub.Render(false,target.DueAt);
            hub.UpdateLayout();
            Check(DueLabels()==prior+1,"A pending slot did not become due when its scheduled time passed.");
            var labels = Tree(hub).OfType<System.Windows.Controls.Button>().SelectMany(button => Tree(button).OfType<System.Windows.Controls.TextBlock>()).Select(block => block.Text).ToList();
            Check(labels.All(text => !text.EndsWith("…", StringComparison.Ordinal) && !text.EndsWith("...", StringComparison.Ordinal)), "A button ends in an ellipsis.");
        }
        finally { hub.Close(); }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("SCHEDULER CHECK: " + message); }
    private static ScheduleDayRule Random(DayOfWeek day, int min, int max, string start, string end) => new() { Day = day, Mode = "random", RunsMin = min, RunsMax = max, StartTime = start, EndTime = end };
    private static ScheduleDayRule Fixed(DayOfWeek day, params string[] times) => new() { Day = day, Mode = "fixed", FixedTimes = times.ToList(), RunsMin = times.Length, RunsMax = times.Length };

    private static WorkflowSchedule Weekly(Workflow flow, int reserve, bool enabled, params ScheduleDayRule[] rules)
    {
        var schedule = new WorkflowSchedule { WorkflowId = flow.Id, WorkflowName = flow.Name, Recurrence = "weekly", Weekdays = rules.Select(r => r.Day).ToList(), Days = rules.ToList(), ReserveMinutes = reserve, Enabled = enabled };
        ScheduleStore.ApplyRule(schedule, rules[0], rules[0].RunsMin);
        return schedule;
    }

    public static async Task RunAsync(string output)
    {
        Directory.CreateDirectory(output);
        var previous = SchedulerWindow.ReadWorkerState;
        SchedulerWindow.ReadWorkerState = () => new ServerWorkerState(true, true, true, true, true);
        try
        {
            static Workflow Flow(string name) => new() { Name = name, StartUrl = "https://example.test/", Steps = new() { new() { Kind = "wait", DelayMs = 10 } } };
            var host = new MemoryHost();
            var orders = Flow("Morning orders check"); var survey = Flow("Customer survey"); var report = Flow("Weekly report export"); var fresh = Flow("Stock update");
            host.Library.AddRange([orders, survey, report, fresh]);
            var planner = new RandomDailyScheduler(); var now = DateTimeOffset.Now;
            var today = DateTime.Today.DayOfWeek;
            var week = ScheduleText.WeekOrder;
            var a = Weekly(orders, 15, true, week.Select(day => Fixed(day, "07:30", "12:15", "21:00")).ToArray());
            planner.EnsurePlan(a, now);
            var b = Weekly(survey, 20, true, week.Take(5).Select(day => Random(day, 3, 6, "09:00", "20:00")).Concat([Random(DayOfWeek.Saturday, 1, 2, "11:00", "15:00")]).ToArray());
            b.AddVariableDelay = true; b.MinimumRuntimeMinutes = 3; b.MaximumRuntimeMinutes = 10; b.RuntimeGapMinutes = .5; b.ErrorTimeoutMinutes = 15;
            planner.EnsurePlan(b, now, date => ScheduleConflicts.Reserved([a], date, planner.TimeZone));
            var c = Weekly(report, 30, false, Fixed(DayOfWeek.Friday, "17:00"));
            c.PauseReason = RepairPlanner.WebsiteChangedMessage + " Repair the workflow here, then turn the schedule back on.";
            host.Items.AddRange([a, b, c]);

            // 1. Editing an existing schedule loads every day's plan and reads it back unchanged.
            var editor = new ScheduleEditorWindow([new ScheduleWorkflow(survey.Id, survey.Name)], b, [a, c], () => null) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000 };
            editor.Show(); await editor.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var result = editor.BuildResult(now);
            Check(result.AddVariableDelay && result.MinimumRuntimeMinutes == 3 && result.MaximumRuntimeMinutes == 10 && result.RuntimeGapMinutes == .5 && result.ErrorTimeoutMinutes == 15,
                "Runtime controls did not round-trip their saved settings.");
            Check(result.WorkflowId == survey.Id && result.Days.Count == 6 && result.ReserveMinutes == 20 && result.Recurrence == "weekly", "The editor lost settings on load.");
            Check(result.Days.Single(r => r.Day == DayOfWeek.Saturday) is { RunsMin: 1, RunsMax: 2, StartTime: "11:00", EndTime: "15:00" }, "Saturday's own plan was not kept.");
            Check(result.Days.Where(r => r.Day != DayOfWeek.Saturday).All(r => r is { RunsMin: 3, RunsMax: 6, StartTime: "09:00", EndTime: "20:00" }), "Weekday plans changed.");
            // Unchanged settings keep today's drawn times exactly.
            Check(result.PlanDate == b.PlanDate && result.Slots.Select(s => (s.Id, s.DueAt)).SequenceEqual(b.Slots.Select(s => (s.Id, s.DueAt))), "Saving without changes redrew today's times.");
            ScheduleStore.Validate(result);
            Capture(editor, Path.Combine(output, "scheduler-editor.png"));
            editor.Close();

            // 2. A new schedule gets its run times planned around the other workflows.
            var creator = new ScheduleEditorWindow([new ScheduleWorkflow(fresh.Id, fresh.Name)], null, host.Items, () => null) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000 };
            creator.Show(); await creator.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var created = creator.BuildResult(now);
            Check(created.Enabled && created.WorkflowId == fresh.Id && created.Days.Count == 7 && created.PlanDate != null && created.Slots.Count > 0, "A new schedule was not planned.");
            foreach (var slot in created.Slots)
                foreach (var other in a.Slots.Concat(b.Slots).Where(o => o.Status == ScheduledRunStatus.Pending && a.PlanDate == created.PlanDate))
                {
                    var reserve = TimeSpan.FromMinutes(a.Slots.Contains(other) ? 15 : 20);
                    Check(slot.DueAt >= other.DueAt + reserve || slot.DueAt.AddMinutes(created.ReserveMinutes) <= other.DueAt, "A new schedule's run overlaps another workflow.");
                }
            creator.Close();

            // 2b. Random days (0.20.2): tick "Randomize days" and choose 4: the result runs on 4 of the 7 days every week, the
            // preview lists them, and editing it again loads the same choice and the same sequence of weeks.
            var randomizer = new ScheduleEditorWindow([new ScheduleWorkflow(fresh.Id, fresh.Name)], null, host.Items, () => null) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000 };
            randomizer.Show(); await randomizer.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            T Private<T>(object owner, string name) => (T)owner.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(owner)!;
            var randomBox = Private<System.Windows.Controls.CheckBox>(randomizer, "_randomDays");
            var countBox = Private<System.Windows.Controls.ComboBox>(randomizer, "_randomCount");
            randomBox.IsChecked = true; await randomizer.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Check(countBox.IsEnabled && countBox.Items.Cast<int>().SequenceEqual([1, 2, 3, 4, 5, 6]), "The day-count choices are not 1 to 6 for seven ticked days.");
            countBox.SelectedItem = 4; await randomizer.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var preview = Private<System.Windows.Controls.TextBlock>(randomizer, "_randomPreview").Text;
            var weeks = preview.Split("·").Select(part => part.Split(':').Last().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToList();
            Check(weeks.Count == 3 && weeks.All(w => w.Length == 4) && weeks[0].SequenceEqual(weeks[1]) == false, "The preview does not show three weeks of four days: " + preview);
            var randomResult = randomizer.BuildResult(now);
            Check(randomResult.RandomDays == 4 && randomResult.RandomDaysSeed > 0 && randomResult.Days.Count == 7, "Random days was not saved with the schedule.");
            var thisMonday = DateOnly.FromDateTime(DateTime.Today).AddDays(-(((int)DateTime.Today.DayOfWeek + 6) % 7));
            var runningDays = Enumerable.Range(0, 7).Select(offset => thisMonday.AddDays(offset)).Where(date => randomResult.RuleFor(date) != null).Select(date => ScheduleText.Short(date.DayOfWeek)).ToArray();
            Check(runningDays.SequenceEqual(weeks[0]), $"The preview's days ({string.Join(",", weeks[0])}) are not the days that run ({string.Join(",", runningDays)}).");
            Check(ScheduleText.Summary(randomResult).StartsWith("4 random days of the week each week", StringComparison.Ordinal), "Summary: " + ScheduleText.Summary(randomResult));
            randomizer.Close();
            var reopened = new ScheduleEditorWindow([new ScheduleWorkflow(fresh.Id, fresh.Name)], randomResult, host.Items, () => null) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000 };
            reopened.Show(); await reopened.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var again = reopened.BuildResult(now);
            Check(Private<System.Windows.Controls.CheckBox>(reopened, "_randomDays").IsChecked == true && again.RandomDays == 4 && again.RandomDaysSeed == randomResult.RandomDaysSeed && again.Days.Count == 7,
                "Editing a random-days schedule did not load its choice (or the ticked days showed only this week's).");
            Capture(reopened, Path.Combine(output, "scheduler-random-days.png"));
            reopened.Close();

            // 3. The scheduler shows every schedule and plans imports correctly.
            var hub = new SchedulerWindow(host) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000 };
            hub.Show(); await Task.Delay(700); await hub.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Capture(hub, Path.Combine(output, "scheduler.png"));
            hub.Close();

            var package = WeaverFile.Unpack(WeaverFile.Pack([new WeaverItem { Schedule = a, Workflow = orders }, new WeaverItem { Schedule = b }, new WeaverItem { Schedule = Weekly(Flow("Unknown elsewhere"), 10, true, Fixed(DayOfWeek.Monday, "08:00")) }], "export-check"), "export-check");
            var plan = SchedulerWindow.PlanImport(package, host.Workflows(), id => host.LoadWorkflow(id) != null, host.Items);
            Check(plan.Count == 3 && plan[0].Target?.Id == orders.Id && plan[0].Description.Contains("replaces the saved workflow") && plan[0].Description.Contains("added beside its other schedules"), "Import with a workflow was planned wrongly: " + plan[0].Description);
            Check(plan[1].Target?.Id == survey.Id && plan[1].Description.Contains("settings only"), "Settings-only import did not match its workflow.");
            Check(plan[2].Target == null && plan[2].Description.Contains("not on this computer"), "A schedule without its workflow was not skipped.");
            // Settings only, on a computer where the workflow has a different identity: matched by its name.
            var elsewhere = Flow("Customer survey");
            var byName = SchedulerWindow.PlanImport(WeaverFile.Unpack(WeaverFile.Pack([new WeaverItem { Schedule = b }])), [new ScheduleWorkflow(elsewhere.Id, elsewhere.Name)], _ => false, []);
            Check(byName.Single().Target?.Id == elsewhere.Id && byName.Single().Description.Contains("same name"), "Import did not match a workflow by name.");

            var export = new WeaverExportWindow(3) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000 };
            export.Show(); await export.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Capture(export, Path.Combine(output, "scheduler-export.png"));
            export.Close();

            await ReconcileAndPauseAsync(Flow("Order status check"), output);
        }
        finally { SchedulerWindow.ReadWorkerState = previous; }
    }

    private static void Capture(Window window, string path)
    {
        window.UpdateLayout();
        var visual = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        // The window's background is not part of its content: paint it first so the capture matches the screen.
        var backdrop = new DrawingVisual();
        using (var dc = backdrop.RenderOpen()) dc.DrawRectangle((Brush)Application.Current.Resources["Bg"], null, new Rect(0, 0, visual.ActualWidth, visual.ActualHeight));
        bitmap.Render(backdrop); bitmap.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path); encoder.Save(file);
    }
}
