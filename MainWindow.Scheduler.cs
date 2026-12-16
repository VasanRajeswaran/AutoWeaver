using System.Globalization;
using System.Windows;
using System.Windows.Input;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>Opens the scheduler and gives it the studio's schedules, workflow library and persistence.</summary>
public partial class MainWindow
{
    private sealed class SchedulerHost(MainWindow window) : ISchedulerHost
    {
        public IReadOnlyList<WorkflowSchedule> Schedules => window._schedules;
        public string? CurrentWorkflowId => window._workflow.Id;
        public IReadOnlyList<ScheduleWorkflow> Workflows() => window._store.LoadAll().Where(flow => flow.IsLocked || flow.Steps.Any(step => step.Enabled))
            .OrderBy(flow => flow.Name, StringComparer.CurrentCultureIgnoreCase).Select(flow => new ScheduleWorkflow(flow.Id, flow.Name)).ToList();
        public void Refresh() { window._lastWorkerRefresh = default; window.RefreshUnattendedSchedules(); window.UpdateScheduleStatus(); ReadJobs(); }
        // The Server Worker's running or paused jobs, read with each refresh (0.20.5: Pause, Resume and Stop for a scheduled run).
        private IReadOnlyList<BackgroundJob>? _activeJobs;
        private void ReadJobs()
        {
            try
            {
                _activeJobs = window._unattendedWorker.GetJobs().Where(job => job.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused).ToList();
                // 0.20.6 diagnostics: the worker's heartbeat and which schedules its queue holds.
                _workerStatus = window._unattendedWorker.GetStatus();
                _queued = window._unattendedWorker.GetSchedules().Select(schedule => schedule.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { /* A busy queue: the next refresh reads it. */ }
        }
        private BackgroundWorkerStatus? _workerStatus;
        private HashSet<string>? _queued;
        public BackgroundWorkerStatus? WorkerStatus { get { if (_workerStatus == null) ReadJobs(); return _workerStatus; } }
        public bool? InWorkerQueue(WorkflowSchedule schedule) { if (_queued == null) ReadJobs(); return _queued?.Contains(schedule.Id); }
        public BackgroundJob? ActiveRun(WorkflowSchedule schedule)
        {
            if (_activeJobs == null) ReadJobs();
            return _activeJobs?.FirstOrDefault(job => job.ScheduleId == schedule.Id);
        }
        public void PauseRun(BackgroundJob job)
        {
            if (!window._unattendedWorker.Pause(job.Id)) throw new InvalidOperationException("This run has already finished, so it cannot be paused.");
            window.Log($"Pause requested for the run of {job.WorkflowName}; it pauses after its current step.");
        }
        public void ResumeRun(BackgroundJob job)
        {
            if (!window._unattendedWorker.Resume(job.Id)) throw new InvalidOperationException("This run has already finished.");
            window.Log($"Resume requested for the run of {job.WorkflowName}.");
        }
        public void StopRun(BackgroundJob job) { window._unattendedWorker.Cancel(job.Id); window.Log($"Stop requested for the run of {job.WorkflowName}."); }
        public TimeSpan? PauseLimit
        {
            get
            {
                try { return window._unattendedWorker.GetPauseLimit(); }
                catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
            }
        }
        public void SetPauseLimit(TimeSpan limit) => window._unattendedWorker.SetPauseLimit(limit);
        public void Save(WorkflowSchedule schedule) => window.SaveSchedule(schedule);
        public void Delete(WorkflowSchedule schedule) => window.DeleteOneSchedule(schedule.Id);
        public Workflow? LoadWorkflow(string workflowId) => Guid.TryParse(workflowId, out var id)
            ? window._store.LoadAll().FirstOrDefault(flow => Guid.TryParse(flow.Id, out var other) && other == id) : null;
        public void ImportWorkflow(Workflow workflow)
        {
            window._store.Save(workflow);
            window.RefreshLibrary();
            // The open workflow was replaced by the imported one: show what is now saved.
            if (Guid.TryParse(workflow.Id, out var id) && Guid.TryParse(window._workflow.Id, out var open) && id == open && LoadWorkflow(workflow.Id) is { } reloaded)
                window.SetWorkflow(reloaded);
        }
        public void Log(string message) => window.Log(message);
    }

    private void Schedule_Click(object sender, RoutedEventArgs e) => OpenScheduler(null);

    /// <param name="focusScheduleId">Opens with this schedule's details shown (a row of the status bar's Schedule menu).</param>
    private void OpenScheduler(string? focusScheduleId)
    {
        if (!Editable || _inspecting) return;
        try
        {
            Keyboard.ClearFocus();
            // Save the open workflow so it can be chosen; any saved workflow with an enabled step can be scheduled.
            if (_workflow.Steps.Any(step => step.Enabled)) { WorkflowStore.Validate(_workflow); CaptureEditorState(); _store.Save(_workflow); _dirty = false; RefreshLibrary(); }
            // The studio's own schedule timer rests while the scheduler is open; the scheduler refreshes itself,
            // and the server worker keeps running schedules regardless.
            _scheduleTimer.Stop();
            try { new SchedulerWindow(new SchedulerHost(this), focusScheduleId) { Owner = this }.ShowDialog(); }
            finally { _scheduleTimer.Start(); }
            UpdateScheduleStatus();
        }
        catch (Exception ex) { Log("The scheduler could not open: " + ex.Message); UiDialog.Show(this, ex.Message, "Schedule needs attention"); }
    }

    /// <summary>Saves one schedule to the server worker and to the studio's list (a workflow may have several, 0.21).</summary>
    private void SaveSchedule(WorkflowSchedule result)
    {
        result.Unattended = true;
        // The worker's copy first, so a failure there cannot leave the studio showing a schedule that will not run.
        SaveUnattendedSchedule(result);
        // The worker's queue reconciles the saved settings with its own plan (runs it has started today are kept and
        // count), so the studio keeps the worker's copy, not the one the editor drew from a copy that may be out of date.
        try { if (_unattendedWorker.GetScheduleById(result.Id) is { } saved) result = saved; }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { /* the next refresh reads it */ }
        var replacement = _schedules.Where(schedule => schedule.Id != result.Id).Append(result).ToList();
        _scheduleStore.Save(replacement); _schedules = replacement;
        UpdateScheduleStatus();
        SchedulePublisher.Publish(_schedules, "studio", force: true); // AW Jobs shows the change straight away.
        Log(result.Enabled ? $"Scheduled {result.WorkflowName}: {ScheduleText.Summary(result)}." : $"Schedule for {result.WorkflowName} saved switched off.");
    }

    /// <summary>Removes one schedule; the workflow's other schedules stay.</summary>
    private void DeleteOneSchedule(string scheduleId)
    {
        _unattendedWorker.DeleteScheduleById(scheduleId);
        var remaining = _schedules.Where(schedule => !string.Equals(schedule.Id, scheduleId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (remaining.Count != _schedules.Count) { _scheduleStore.Save(remaining); _schedules = remaining; UpdateScheduleStatus(); }
        SchedulePublisher.Publish(_schedules, "studio", force: true);
    }

    /// <summary>Removes every schedule of a workflow (the workflow was deleted).</summary>
    private void DeleteSchedule(string workflowId)
    {
        _unattendedWorker.DeleteSchedule(workflowId);
        RemoveWorkflowSchedule(workflowId);
        SchedulePublisher.Publish(_schedules, "studio", force: true);
    }

    // ------------------------------------------------------------------ the status bar's Schedule menu (0.20.6)
    private bool _todayMenuHooked;

    /// <summary>
    /// Clicking "Schedule" on the status bar lists every run today across all schedules, from the Server Worker's plan (the
    /// same source as the Schedules window's details): time, workflow, state and, for runs not done, why. A row opens that
    /// schedule in the Schedules window. Hooked here (a preview handler that takes the click), so the XAML is unchanged.
    /// </summary>
    private void HookTodayMenu()
    {
        if (_todayMenuHooked || ScheduleStatus == null) return;
        _todayMenuHooked = true;
        ScheduleStatus.PreviewMouseLeftButtonUp += (_, e) => { e.Handled = true; ShowTodayMenu(); };
    }

    private void ShowTodayMenu()
    {
        // Always available (it only reads); opening a schedule from it goes through OpenScheduler's own checks.
        _lastWorkerRefresh = default; RefreshUnattendedSchedules();   // the worker's plan as it is now
        List<BackgroundJob> active = new(), jobs = new();
        try { jobs = _unattendedWorker.GetJobs().ToList(); active = jobs.Where(job => job.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused).ToList(); }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        var rows = ScheduleDiagnostics.Today(_schedules, DateTimeOffset.Now, TimeZoneInfo.Local, schedule => active.FirstOrDefault(job => job.ScheduleId == schedule.Id));
        var menu = BuildTodayMenu(rows, OpenScheduler, ForceRunRows(jobs, ForceRunStore.LoadStatus(), DateTimeOffset.Now, TimeZoneInfo.Local));
        menu.PlacementTarget = ScheduleStatus; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.IsOpen = true;
    }

    /// <summary>The menu itself (also built by the settings self-test): rows in time order, the next one marked, then Open Schedules.</summary>
    /// <summary>Today's force runs from the jobs website (and one on hold that is not queued yet), newest last: time, workflow and state.</summary>
    internal static IReadOnlyList<(string Text, string? ScheduleId)> ForceRunRows(IEnumerable<BackgroundJob> jobs, ForceRunStatus status, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        string Time(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var forced = jobs.Where(job => job.IsForceRun && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(job.CreatedAt, zone).DateTime) == today).OrderBy(job => job.CreatedAt).ToList();
        var rows = forced.Select(job => ($"{Time(job.StartedAt ?? job.CreatedAt)}   Force · {job.WorkflowName} · " + job.Status switch
        {
            BackgroundJobStatus.Pending => "Waiting",
            BackgroundJobStatus.Running => job.AttemptCount > 1 ? $"Running (attempt {job.AttemptCount})" : "Running",
            BackgroundJobStatus.Paused => "Paused",
            BackgroundJobStatus.Succeeded => "Done",
            BackgroundJobStatus.Cancelled when job.AttemptCount == 0 => "Not run",
            BackgroundJobStatus.Cancelled => "Cancelled",
            BackgroundJobStatus.Interrupted => "Failed · AutoWeaver closed during the run",
            _ => "Failed"
        }, job.ForceScheduleId)).ToList();
        // On hold before it was queued: only the saved status knows about it.
        if (status.State is "Awaiting" or "Waiting" && status.RequestId != null && forced.All(job => job.ForceRequestId != status.RequestId) && status.StateAt is { } at)
            rows.Add(($"{Time(at)}   Force · {status.Workflow ?? "Workflow"} · " + (status.State == "Awaiting" ? "Awaiting: " + status.Detail : "Waiting"), (string?)null));
        return rows;
    }

    internal static System.Windows.Controls.ContextMenu BuildTodayMenu(IReadOnlyList<TodayRun> rows, Action<string?> open, IReadOnlyList<(string Text, string? ScheduleId)>? forceRuns = null)
    {
        var menu = new System.Windows.Controls.ContextMenu();
        if (rows.Count == 0 && forceRuns is not { Count: > 0 }) menu.Items.Add(new System.Windows.Controls.MenuItem { Header = "No runs scheduled today", IsEnabled = false });
        foreach (var row in rows)
        {
            var text = $"{row.Time}   {row.WorkflowName} · {row.State}" + (row.Reason != null && row.State != ScheduleDiagnostics.Succeeded ? " · " + row.Reason : "");
            var item = new System.Windows.Controls.MenuItem
            {
                Header = row.IsNext ? "Next · " + text : text, FontWeight = row.IsNext ? FontWeights.SemiBold : FontWeights.Normal,
                ToolTip = row.Reason
            };
            System.Windows.Automation.AutomationProperties.SetName(item, text);
            var id = row.ScheduleId;
            item.Click += (_, _) => open(id);
            menu.Items.Add(item);
        }
        foreach (var (text, scheduleId) in forceRuns ?? [])
        {
            var item = new System.Windows.Controls.MenuItem { Header = text, ToolTip = "A force run requested from the jobs website. It does not use or move a planned run." };
            System.Windows.Automation.AutomationProperties.SetName(item, text);
            item.Click += (_, _) => open(scheduleId);
            menu.Items.Add(item);
        }
        menu.Items.Add(new System.Windows.Controls.Separator());
        var all = new System.Windows.Controls.MenuItem { Header = "Open Schedules" };
        MenuIcon.SetName(all, "calendar_clock_20_regular");
        all.Click += (_, _) => open(null);
        menu.Items.Add(all);
        return menu;
    }

    private void UpdateScheduleStatus()
    {
        if (ScheduleStatus == null) return;
        HookTodayMenu();
        ScheduleStatus.ToolTip = ScheduleTooltip();
        var enabled = _schedules.Where(schedule => schedule.Enabled).ToArray();
        if (_activeSchedule != null) { ScheduleStatus.Text = "Scheduled run in progress · " + _activeSchedule.WorkflowName; return; }
        if (enabled.FirstOrDefault(schedule => schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Running)) is { } running)
        { ScheduleStatus.Text = "Running · " + running.WorkflowName; return; }
        if (enabled.Length == 0)
        {
            var selected = _schedules.FirstOrDefault(schedule => schedule.WorkflowId == _workflow.Id);
            ScheduleStatus.Text = _schedules.Count == 0 ? "No schedule" : selected == null ? "Schedules off"
                : "Schedule off" + (string.IsNullOrEmpty(selected.PauseReason) || selected.PauseReason == "Turned off." ? "" : " · " + selected.PauseReason);
            return;
        }
        var next = ScheduleForecast.Next(enabled);
        ScheduleStatus.Text = next is not { } upcoming ? $"{enabled.Length} schedule{(enabled.Length == 1 ? "" : "s")} on"
            : upcoming.Run.DueAt <= DateTimeOffset.Now ? "Scheduled run due · " + upcoming.Schedule.WorkflowName
            : $"Next run {upcoming.Run.DueAt.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture)} · {upcoming.Schedule.WorkflowName}";
    }

    /// <summary>The next few runs across every workflow, for the status bar's tooltip.</summary>
    private string ScheduleTooltip()
    {
        var upcoming = _schedules.Where(schedule => schedule.Enabled)
            .SelectMany(schedule => schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending).Select(slot => (schedule, slot)))
            .OrderBy(item => item.slot.DueAt).Take(6).ToArray();
        if (upcoming.Length == 0) return "Click to see today's runs.";
        return "Upcoming runs\n" + string.Join("\n", upcoming.Select(item =>
            $"{item.slot.DueAt.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture)}   {item.schedule.WorkflowName}")) + "\n\nClick to see today's runs.";
    }
}
