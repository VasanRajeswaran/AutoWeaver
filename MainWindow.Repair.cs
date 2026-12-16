using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// The repair bar above the browser. It carries the "Website has changed" warning for a paused run, the
/// recording and countdown states while the user fixes it, and the notice for a schedule that failed on the
/// server. It is deliberately not a dialog: an unanswered dialog would block every other schedule.
/// </summary>
public partial class MainWindow
{
    private enum RepairBarMode { Hidden, Run, Flagged, Repaired }
    private RepairBarMode _repairBar;
    private RepairStatus _repairStatus = new(RepairPhase.None);
    private WorkflowSchedule? _repairSchedule;
    private readonly HashSet<string> _repairNoticesHandled = new(StringComparer.Ordinal);
    private int _repairsThisRun;
    private bool _lastRunSucceeded;

    private void InitializeRepair()
    {
        _engine.RepairChanged += OnRepairChanged;
        _engine.RepairCompleted += OnRepairCompleted;
        _engine.SideRecipeRecorded += OnSideRecipeRecorded;
    }

    private string StepName(WorkflowStep step)
    {
        var label = step.Sensitive ? "Sensitive field" : step.Label.Trim();
        if (label.Length > 60) label = label[..57] + "…";
        var number = _workflow.Steps.IndexOf(step) + 1;
        return number > 0 ? $"step {number} '{label}'" : $"'{label}'";
    }

    private void ShowRepairBar(RepairBarMode mode, string title, string detail, string primary, string? secondary, bool stop)
    {
        _repairBar = mode;
        RepairTitle.Text = title; RepairDetail.Text = detail;
        RepairPrimaryButton.Content = primary;
        RepairSecondaryButton.Content = secondary ?? "";
        RepairSecondaryButton.Visibility = secondary == null ? Visibility.Collapsed : Visibility.Visible;
        RepairStopButton.Visibility = stop ? Visibility.Visible : Visibility.Collapsed;
        RepairBar.Visibility = Visibility.Visible;
    }

    private void HideRepairBar()
    {
        _repairBar = RepairBarMode.Hidden; _repairSchedule = null;
        RepairBar.Visibility = Visibility.Collapsed;
    }

    private void OnRepairChanged(RepairStatus status)
    {
        if (_closing) return;
        RepairSideRecipeButton.Visibility = status.Phase == RepairPhase.AwaitingAcknowledgement && _workflow.FilePath != null ? Visibility.Visible : Visibility.Collapsed;
        var previous = _repairStatus.Phase;
        _repairStatus = status;
        switch (status.Phase)
        {
            case RepairPhase.None:
                if (_repairBar == RepairBarMode.Run) HideRepairBar();
                break;
            case RepairPhase.AwaitingAcknowledgement:
                ShowRepairBar(RepairBarMode.Run, RepairPlanner.WebsiteChangedMessage,
                    $"The run is paused at {StepName(status.Step!)}: {status.Reason} Fix it now turns recording on so you can click what the website needs. You can also edit the steps and try again.",
                    "Fix It Now", "Try Again", stop: true);
                if (previous != RepairPhase.AwaitingAcknowledgement)
                {
                    StepsList.SelectedItem = status.Step; StepsList.ScrollIntoView(status.Step);
                    BrowserHint.Text = RepairPlanner.WebsiteChangedMessage;
                    RequestAttention();
                    // Someone has to come to this machine: tell them, once, when nobody started the run by hand.
                    if (_activeSchedule != null) _ = WhatsAppAlerts.NotifyAsync(RepairPlanner.WebsiteChangedMessage + " A scheduled run is paused and waiting for a repair", new WebsiteChangedException(), Log);
                }
                break;
            case RepairPhase.Recording:
                if (_engine.RecordingSideRecipe)
                {
                    ShowRepairBar(RepairBarMode.Run, "Recording A Side Recipe", "Record the missing actions. Stop recording verifies an original continuation, saves this repair separately and resumes the original recipe.", "Stop Recording Side Recipe", null, stop: true);
                    break;
                }
                var watching = $"Click what the website needs now. The run continues by itself when it finds {StepName(status.Step!)} or one of the steps after it.";
                if (status.AlreadyOnPage != null) watching += $" {char.ToUpperInvariant(StepName(status.AlreadyOnPage)[0])}{StepName(status.AlreadyOnPage)[1..]} is already on this page: choose Resume now if nothing else is needed.";
                ShowRepairBar(RepairBarMode.Run, "Recording Your Fix", watching, "Resume Now", null, stop: true);
                if (previous != RepairPhase.Recording && previous != RepairPhase.Countdown) BrowserHint.Text = "Recording your fix. The run continues when an upcoming step appears on the page.";
                break;
            case RepairPhase.Countdown:
                ShowRepairBar(RepairBarMode.Run, $"Found {StepName(status.Found!)}. Continuing in {status.SecondsLeft} s",
                    "Your recorded actions are kept in front of it. Keep recording if the page still needs something first.",
                    "Keep Recording", "Resume Now", stop: true);
                break;
        }
        // Buttons depend on the phase, not on each countdown tick.
        if (previous != status.Phase) UpdateControls();
        if (status.Phase == RepairPhase.AwaitingAcknowledgement) ShowState("Ⅱ  Needs repair");
        else if (status.Phase is RepairPhase.Recording or RepairPhase.Countdown) ShowState("●  Recording a fix");
    }

    /// <summary>A repair changed the workflow: keep it, as the user asked, before the run continues.</summary>
    private void OnRepairCompleted(RepairOutcome outcome)
    {
        if (_closing) return;
        _repairsThisRun++;
        try
        {
            CaptureEditorState(); _store.Save(_workflow); _dirty = false; RefreshLibrary();
            Log($"Repair saved to '{_workflow.Name}'. Switched-off steps stay in the list and can be turned back on.");
        }
        catch (Exception ex) { Log("The repair is kept in this window but could not be saved: " + ex.Message + " Use Save after the run."); }
    }

    private async void RepairSideRecipe_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (_workflow.FilePath is not { } source || !System.IO.Path.GetExtension(source).Equals(".awflow", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Save this workflow as an .awflow file before recording a side recipe.");
        if (PrepareRepairResume()) await _engine.AcknowledgeSideRecipeAsync();
    });
    private void OnSideRecipeRecorded(Services.Recipes.RecipeRecording recording)
    {
        var path = _workflow.FilePath ?? throw new InvalidOperationException("Save the workflow before recording a side recipe.");
        var catalog = WorkflowDatabase.InitializeRecipes(path);
        var prior = catalog.Recipes.Select(r => r.Id).ToHashSet();
        catalog = WorkflowDatabase.AddRecipe(path, catalog.Revision, "Side recipe " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss"), recording);
        if (!catalog.MatchingEnabled) catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, true);
        var added = catalog.Recipes.Single(r => !prior.Contains(r.Id));
        _engine.IncludeRecordedSide(new() { RecipeId = added.Id, RevisionId = added.CurrentRevision, Name = added.Name, Number = added.Version, Latest = true, Recording = recording });
        if (_workflow.RecipeEdit is { } lease) _workflow.RecipeEdit = lease with { CatalogRevision = catalog.Revision };
        _repairsThisRun++;
        Log("Side recipe stored inside the workflow. Automatic recipe matching is enabled for future runs; the original recording is unchanged.");
    }
    private async void RepairPrimary_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        switch (_repairBar)
        {
            case RepairBarMode.Run when _repairStatus.Phase == RepairPhase.AwaitingAcknowledgement: if (PrepareRepairResume()) _engine.AcknowledgeRepair(); break;
            case RepairBarMode.Run when _repairStatus.Phase == RepairPhase.Recording: _engine.ResumeRepairNow(); break;
            case RepairBarMode.Run when _repairStatus.Phase == RepairPhase.Countdown: _engine.KeepRepairRecording(); break;
            case RepairBarMode.Flagged: await RepairFlaggedScheduleAsync(); break;
            case RepairBarMode.Repaired: HideRepairBar(); Schedule_Click(this, new RoutedEventArgs()); break;
        }
    });

    private async void RepairSecondary_Click(object sender, RoutedEventArgs e) => await Guard(() =>
    {
        switch (_repairBar)
        {
            case RepairBarMode.Run when _repairStatus.Phase == RepairPhase.AwaitingAcknowledgement: if (PrepareRepairResume()) _engine.RetryRepair(); break;
            case RepairBarMode.Run when _repairStatus.Phase == RepairPhase.Countdown: _engine.ResumeRepairNow(); break;
            case RepairBarMode.Flagged or RepairBarMode.Repaired:
                if (_repairSchedule != null) _repairNoticesHandled.Add(NoticeKey(_repairSchedule));
                HideRepairBar();
                break;
        }
        return Task.CompletedTask;
    });

    private static string NoticeKey(WorkflowSchedule schedule) => schedule.Id + "|" + schedule.PauseReason;

    /// <summary>Shows a notice for a schedule the server worker paused because the website changed. Called every few seconds.</summary>
    private void CheckRepairNotices()
    {
        if (_repairBar != RepairBarMode.Hidden || _running || _closing || RunSelfTestOnLoad || !_ready) return;
        var flagged = _schedules.FirstOrDefault(s => !s.Enabled && RepairPlanner.IsFlagged(s.PauseReason) && !_repairNoticesHandled.Contains(NoticeKey(s)));
        if (flagged == null) return;
        _repairSchedule = flagged;
        ShowRepairBar(RepairBarMode.Flagged, RepairPlanner.WebsiteChangedMessage,
            $"'{flagged.WorkflowName}' stopped during a scheduled run and its schedule is paused. Repair now replays it here from step 1, so earlier steps (including anything they submit) run again, then pauses at the broken step with recording on.",
            "Repair Now", "Dismiss", stop: false);
        Log($"{RepairPlanner.WebsiteChangedMessage} Scheduled workflow '{flagged.WorkflowName}': {flagged.PauseReason}");
        RequestAttention();
    }

    private async Task RepairFlaggedScheduleAsync()
    {
        var schedule = _repairSchedule;
        if (schedule == null) { HideRepairBar(); return; }
        if (!Editable || _inspecting || _debugSession) { Log("Finish the current recording, inspection or debug session, then choose Repair now again."); return; }
        if (!SaveBeforeSwitch()) return;
        var workflow = _store.LoadAll().SingleOrDefault(item => item.Id == schedule.WorkflowId);
        _repairNoticesHandled.Add(NoticeKey(schedule));
        HideRepairBar();
        if (workflow == null) { Log("The scheduled workflow is no longer in the library, so it cannot be repaired here."); return; }
        if (workflow.Id != _workflow.Id) SetWorkflow(workflow);
        Log($"Repair run for '{_workflow.Name}': replaying from step 1. It pauses with a warning at the step the website no longer matches.");
        _lastRunSucceeded = false;
        await RunAsync(_workflow.Steps.ToList(), repeatCount: 1);
        // A run that needed no fix leaves the schedule paused; offer the way back.
        if (_lastRunSucceeded && _repairBar == RepairBarMode.Hidden && !_closing)
            OfferSchedule(schedule, "The workflow ran successfully", $"'{_workflow.Name}' finished without needing a change. Its schedule is still paused.");
    }

    private void OfferSchedule(WorkflowSchedule schedule, string title, string detail)
    {
        _repairSchedule = schedule;
        ShowRepairBar(RepairBarMode.Repaired, title, detail + " Open the schedule to turn it back on.", "Open Schedule", "Dismiss", stop: false);
    }

    /// <summary>After a run that included a repair: give the server worker the repaired steps, and offer to resume a paused schedule.</summary>
    private void CompleteRepairRun(bool succeeded)
    {
        if (_repairsThisRun == 0 || _closing) return;
        _repairsThisRun = 0;
        // Every schedule of this workflow (a workflow may have several, 0.21) gets the repaired steps.
        var schedules = _schedules.Where(s => s.WorkflowId == _workflow.Id).ToList();
        if (schedules.Count == 0) { if (succeeded) Log("Workflow repaired and saved."); return; }
        foreach (var each in schedules)
        {
            _repairNoticesHandled.Add(NoticeKey(each));
            if (!each.Unattended) continue;
            // The worker runs its own saved copy of the workflow; without this it would keep the broken steps.
            try { SaveUnattendedSchedule(each); }
            catch (Exception ex) { Log("The schedule still holds the old steps (" + ex.Message + "). Open Schedule and save it again."); return; }
        }
        if (schedules.Any(s => s.Unattended)) Log("The scheduled copy of this workflow now uses the repaired steps.");
        var schedule = schedules.FirstOrDefault(s => !s.Enabled) ?? schedules[0];
        if (succeeded && !schedule.Enabled) OfferSchedule(schedule, "Workflow repaired and saved", $"'{_workflow.Name}' finished successfully with your fix. Its schedule is still paused.");
        else if (succeeded) Log("Workflow repaired and saved.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags; public uint Count; public uint Timeout; }
    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashInfo info);

    /// <summary>Flashes the taskbar button until the window is brought forward, and plays the warning sound. Never takes focus.</summary>
    private void RequestAttention()
    {
        try
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero && !IsActive)
            {
                var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = handle, Flags = 3 | 12, Count = uint.MaxValue }; // FLASHW_ALL | FLASHW_TIMERNOFG
                FlashWindowEx(ref info);
            }
            System.Media.SystemSounds.Exclamation.Play();
        }
        catch (Exception) { /* Attention is best effort. */ }
    }
}
