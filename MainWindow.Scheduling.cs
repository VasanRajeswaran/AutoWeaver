using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

public partial class MainWindow
{
    private readonly ScheduleStore _scheduleStore = new();
    private readonly RandomDailyScheduler _scheduler = new();
    private readonly DispatcherTimer _scheduleTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private List<WorkflowSchedule> _schedules = new();
    private bool _scheduleTicking, _sessionLocked, _sessionUnavailable, _schedulingStarted;
    private WorkflowSchedule? _activeSchedule;

    private void InitializeScheduling()
    {
        _scheduleTimer.Tick += async (_, _) => await ScheduleTickAsync();
        InitializeControlTimer();   // the schedule resend and force runs keep their own timer (MainWindow.ForceRuns.cs)
        Closed += (_, _) =>
        {
            _scheduleTimer.Stop();
            if (_schedulingStarted) SystemEvents.SessionSwitch -= ScheduleSessionSwitch;
        };
    }
    private void StartScheduling()
    {
        _schedules = _scheduleStore.Load();
        if (_scheduleStore.LastLoadWarning != null) Log(_scheduleStore.LastLoadWarning);
        var changed = false;
        foreach (var schedule in _schedules.Where(s => !s.Unattended)) changed |= _scheduler.RecoverOnStartup(schedule, DateTimeOffset.Now);
        if (changed) _scheduleStore.Save(_schedules);
        InitializeUnattendedSchedules(); RefreshUnattendedSchedules();
        SystemEvents.SessionSwitch += ScheduleSessionSwitch; _schedulingStarted = true;
        _scheduleTimer.Start(); UpdateScheduleStatus();
        StartControlTimer();
    }
    private void ScheduleSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (e.Reason == SessionSwitchReason.SessionLock) { _sessionLocked = true; if (_running && _engine.RequiresForeground) _engine.Pause(); }
            if (e.Reason == SessionSwitchReason.SessionUnlock) _sessionLocked = false;
            if (e.Reason is SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.SessionLogoff)
            { _sessionUnavailable = true; if (_running && _engine.RequiresForeground) _engine.Pause(); }
            if (e.Reason is SessionSwitchReason.RemoteConnect or SessionSwitchReason.ConsoleConnect) _sessionUnavailable = false;
            _engine.DesktopAvailable = !_sessionLocked && !_sessionUnavailable;
            UpdateRunFocus();
        });
    }
    private DateTimeOffset _lastSchedulePublish, _scheduleRetryAfter;

    /// <summary>
    /// Keeps AW Jobs' week ahead current from the studio, every 5 seconds, but only while the server worker is
    /// not running: when it is, the worker publishes (it owns the run states), so the page never flips between two copies.
    /// Called from the control timer (MainWindow.ForceRuns.cs), so it goes on during runs and between them alike.
    /// </summary>
    private void PublishSchedulesIfIdle(DateTimeOffset now)
    {
        if (now - _lastSchedulePublish < TimeSpan.FromSeconds(5) || JobReporting.Suppressed) return;
        _lastSchedulePublish = now;
        // Reading the worker's queue and uploading both happen off the UI thread.
        var snapshot = _schedules.ToList();
        var worker = _unattendedWorker;
        _ = Task.Run(async () =>
        {
            try { if (worker.GetStatus().IsRunning) return; } catch (Exception) { /* Unreadable queue: publish what the studio has. */ }
            await SchedulePublisher.PublishAsync(snapshot, "studio");
        });
    }

    private async Task ScheduleTickAsync()
    {
        if (_scheduleTicking || !_ready || RunSelfTestOnLoad || DateTimeOffset.Now < _scheduleRetryAfter) return;
        _scheduleTicking = true;
        try
        {
            var now = DateTimeOffset.Now; var changed = false;
            RandomDailyScheduler.ObserveSleep(now);   // every tick, so a sleep is placed when the PC wakes, not when a run is next due
            RefreshUnattendedSchedules();
            foreach (var schedule in _schedules.Where(schedule => schedule.Enabled && !schedule.Unattended))
                changed |= _scheduler.EnsurePlan(schedule, now, date => ScheduleConflicts.Reserved(_schedules.Where(other => !ReferenceEquals(other, schedule)), date, _scheduler.TimeZone));
            if (changed) _scheduleStore.Save(_schedules);
            UpdateScheduleStatus();
            if (ScheduledRunsDeferred || _running || _debugSession || _engine.IsRecording || _inspecting || _sessionLocked || _sessionUnavailable || !IsEnabled) return;
            if (MouseMode == MouseModes.RealOnly && _schedules.Any(s => s.Enabled && !s.Unattended && s.Slots.Any(slot => slot.Status == ScheduledRunStatus.Pending && slot.DueAt <= now)))
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Show(); Activate();
                if (!StudioIsForeground) return;
            }
            var candidate = _schedules.Where(schedule => schedule.Enabled && !schedule.Unattended)
                .OrderBy(schedule => schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending).Select(slot => slot.DueAt).DefaultIfEmpty(DateTimeOffset.MaxValue).Min()).ToArray();
            if (!candidate.Any(schedule => schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Pending && slot.DueAt <= now))) return;
            // One workflow at a time on this machine: wait while the background worker is running a job.
            using var runLease = _unattendedWorker.TryAcquireRunLease();
            if (runLease == null)
            {
                // 0.21: the run ahead is taking longer than planned; due runs wait for it and start straight after it.
                if (HoldStudioSchedules("A background run", null, now)) _scheduleStore.Save(_schedules);
                return;
            }
            foreach (var schedule in candidate)
            {
                var run = _scheduler.ClaimDueAndPersist(schedule, now, () => _scheduleStore.Save(_schedules));
                if (run == null) continue;
                if (run.Message?.StartsWith("Daylight saving", StringComparison.Ordinal) == true) Log(run.Message);
                // ClaimDueAndPersist saved this claim before navigation, fetching or input.
                await RunScheduledAsync(schedule, run);
                // 0.21: runs that came due while this one ran (ticks rest during a run) start straight after it.
                if (HoldStudioSchedules($"'{schedule.WorkflowName}'", run.StartedAt, DateTimeOffset.Now)) _scheduleStore.Save(_schedules);
                break;
            }
        }
        catch (Exception ex)
        {
            _scheduleRetryAfter = DateTimeOffset.Now.AddSeconds(30);
            Log("Scheduler could not continue; retrying in 30 seconds: " + ex.Message); UpdateScheduleStatus();
            _ = WhatsAppAlerts.NotifyAsync("Scheduler error; retry pending", ex, Log);
        }
        finally { _scheduleTicking = false; }
    }
    private bool HoldStudioSchedules(string what, DateTimeOffset? since, DateTimeOffset now)
    {
        var changed = false;
        foreach (var schedule in _schedules.Where(schedule => schedule.Enabled && !schedule.Unattended)) changed |= RandomDailyScheduler.HoldBehindRun(schedule, now, what, since);
        return changed;
    }

    private async Task RunScheduledAsync(WorkflowSchedule schedule, ScheduledRun run)
    {
        ReplayOptions? options = null;
        var stopKeys = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        stopKeys.Tick += (_, _) => { if (WindowsCursor.EmergencyStopPressed) _runCancellation?.Cancel(); };
        _activeSchedule = schedule;
        var connectionBegan = false;
        var succeeded = false;
        try
        {
            if (!SaveBeforeSwitch()) throw new InvalidOperationException("The current workflow has unsaved changes that could not be saved.");
            using var keyScope=WorkflowKeys.Unattended(schedule.Id);
            var workflow = _store.LoadAll().SingleOrDefault(item => item.Id == schedule.WorkflowId)
                ?? throw new InvalidOperationException("The scheduled workflow is missing or cannot be loaded.");
            if(workflow.IsLocked) throw new InvalidOperationException("Encrypted workflow needs a saved local or schedule key.");
            if (workflow.FilePath is { } source && WorkflowDatabase.RecipeCatalogFor(source) is { } recipeCatalog)
                workflow = WorkflowDatabase.OpenRecipeEditor(source, recipeCatalog.DefaultRecipe);
            var recipeOptions = new ReplayOptions { IncludePreviousRecipeVersions = schedule.IncludePreviousRecipeVersions };
            Services.Recipes.RecipeRunPreparation.Prepare(workflow, recipeOptions);
            WorkflowStore.Validate(workflow);
            options = ScheduledOptions(workflow);
            options.RecipeManifest = recipeOptions.RecipeManifest;
            options.TargetRuntimeSeconds = ScheduleRuntime.TargetSeconds(schedule, run.DueAt);
            options.IncludePreviousRecipeVersions = schedule.IncludePreviousRecipeVersions;
            SetWorkflow(workflow);
            _engine.RecipeChanged += OnRecipeChanged;
            // A due schedule starts the Studio browser; it is held until the run ends.
            using var lease = await StudioLeaseAsync("scheduled run");
            _running = true; _runCancellation = new CancellationTokenSource(); UpdateControls(); UpdateScheduleStatus();
            stopKeys.Start();
            BrowserHint.Text = "Scheduled run · " + MouseModeHint;
            Log("Scheduled run started: " + workflow.Name);
            await _engine.SetInspectingAsync(false);
            workflow.UseAiRecovery = false; // AI recovery was removed from the studio; old files may still set it.
            BeginRunConnection(); connectionBegan = true;
            await ReplayWithVpnRecoveryAsync(workflow, options, async (iteration, token, arm) =>
            {
                await PrepareRunConnectionAsync(iteration, token);
                    arm();
                var first = StepNests.Slots(workflow, workflow.Steps).FirstOrDefault();
                if (first is not { Nest: null } || first.Steps[0] is not { Kind: "navigate", Value: not "checkpoint" })
                    await _engine.NavigateAsync(workflow.StartUrl, token);
            }, scheduled: true, scheduledAttempts: ScheduledRunRetry.AttemptsOf(schedule), beforeAttempt: number =>
            {
                run.Message = $"Attempt {number}/{ScheduledRunRetry.AttemptsOf(schedule)}";
                _scheduleStore.Save(_schedules);
                Log("Scheduled run · " + run.Message);
            });
            succeeded = true;
            _scheduler.Complete(schedule, run.Id, ScheduledRunStatus.Succeeded, DateTimeOffset.Now);
            Log("Scheduled run completed: " + workflow.Name);
        }
        catch (OperationCanceledException)
        {
            _scheduler.Complete(schedule, run.Id, ScheduledRunStatus.Cancelled, DateTimeOffset.Now, "Stopped by the user.");
            _scheduler.Pause(schedule, "Stopped by the user. Enable the schedule to continue.", DateTimeOffset.Now);
            Log("Scheduled run stopped. Its daily schedule is now paused.");
        }
        catch (Exception ex)
        {
            // Failure details remain in the run log; API response values are redacted by the engine.
            var websiteChanged = RepairPlanner.IsFlagged(ex.Message);
            _scheduler.Complete(schedule, run.Id, ScheduledRunStatus.Failed, DateTimeOffset.Now, websiteChanged ? RepairPlanner.WebsiteChangedMessage : "Run failed; review the run log.");
            // An ordinary failure ends this slot only; later scheduled slots remain enabled.
            Log("Scheduled run failed: " + ex.Message);
            _ = WhatsAppAlerts.NotifyAsync(websiteChanged ? RepairPlanner.WebsiteChangedMessage + " Scheduled workflow stopped" : "Scheduled workflow failed", ex, Log);
        }
        finally
        {
            stopKeys.Stop();
            _engine.RecipeChanged -= OnRecipeChanged;
            _engine.LiveEdits = null; _editingRun = null;
            try { if (connectionBegan) await EndRunConnectionAsync(succeeded); }
            catch (Exception ex) { Log("Scheduled run connection cleanup failed: " + ex.Message); }
            _running = false; _runCancellation?.Dispose(); _runCancellation = null; options?.Variables.Clear(); _activeSchedule = null;
            _scheduleStore.Save(_schedules); UpdateControls(); UpdateScheduleStatus();
            CompleteRepairRun(succeeded);
        }
    }
    private void RemoveWorkflowSchedule(string workflowId)
    {
        var remaining = _schedules.Where(schedule => schedule.WorkflowId != workflowId).ToList();
        if (remaining.Count == _schedules.Count) return;
        _scheduleStore.Save(remaining); _schedules = remaining; UpdateScheduleStatus();
    }
    private ReplayOptions ScheduledOptions(Workflow workflow)
    {
        var options = new ReplayOptions { RepeatCount = 1, Speed = 1 };
        ApplyMouseMode(options);
        foreach (var line in VariablesBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = line.Trim().Split('=', 2);
            if (pair.Length != 2 || !Regex.IsMatch(pair[0].Trim(), "^[A-Za-z_][A-Za-z0-9_]*$")) throw new InvalidOperationException("Session variables must use name=value, one per line.");
            options.Variables[pair[0].Trim()] = pair[1];
        }
        var defined = new HashSet<string>(options.Variables.Keys, StringComparer.Ordinal);
        // Variables the workflow sets itself (Set variable steps, condition branches, Data Fetch fields) need no input.
        foreach (var own in workflow.Steps) foreach (var name in WorkflowLogic.DefinedVariables(own)) defined.Add(name);
        foreach (var step in workflow.Steps.Where(step => step.Enabled))
        {
            foreach (Match match in Regex.Matches(RuntimeBindings(step), @"\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}"))
                if (!defined.Contains(match.Groups[1].Value)) throw new InvalidOperationException("A scheduled run needs missing session variable: " + match.Groups[1].Value);
            if (step.Kind == "extract") defined.Add(WorkflowVariables.ExtractName(step.Value));   // the engines' own rule (review 0.20.5)
        }
        return options;
    }

    private static string RuntimeBindings(WorkflowStep step) =>
        (step.IsApiValue || step.Kind == "extract" ? "" : step.Value) + " " + step.Url + " " + step.Selector + " " +
        string.Join(" ", step.Context.Frames) + " " + string.Join(" ", step.Candidates) + " " + step.Outcome?.Selector + " " + step.Outcome?.Expected.Replace("{{input}}", "", StringComparison.Ordinal);
}
