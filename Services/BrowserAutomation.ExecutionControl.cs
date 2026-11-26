using System.IO;
using AutoWeaver.Models;
using Microsoft.Web.WebView2.Core;

namespace AutoWeaver.Services;

/// <summary>
/// The editor's side of live editing (0.20.6). The Studio edits its own step list at any time (running, paused, while
/// recording a step here); every edit advances <see cref="Version"/>. The run picks the edits up at its next step
/// boundary (or on Resume): it validates <see cref="Candidate"/>, then copies the editor's list into its own
/// (<see cref="CopyInto"/>) and continues by identity (<see cref="LiveRunQueue.ApplyPausedEdits"/>).
/// </summary>
public interface ILiveEditSource
{
    /// <summary>Advances with every edit of the editor's steps, groups, nests or settings.</summary>
    long Version { get; }
    /// <summary>The version the run's own list was made from (edits after it are applied at the first boundary).</summary>
    long BaseVersion { get; }
    /// <summary>What the run would continue with (validated before anything is copied).</summary>
    Workflow Candidate();
    /// <summary>Copies the editor's steps, groups, nests and run settings into the run's own list.</summary>
    void CopyInto(Workflow run);
}

/// <summary>
/// Execution control in the Studio engine (0.20.6): live edits applied at step boundaries, a pause asked for at the next
/// boundary (Alt, Record here), the running step deleted once it has finished, and the run's instruction overlay.
/// </summary>
public sealed partial class BrowserAutomation
{
    /// <summary>The editor of the workflow this run replays (set by the Studio for its own runs; null for engine-only runs).</summary>
    public ILiveEditSource? LiveEdits
    {
        get => _liveEdits;
        set { _liveEdits = value; _appliedEditVersion = value?.BaseVersion ?? -1; _refusedEditVersion = -1; _syncedStructure = null; }
    }
    private ILiveEditSource? _liveEdits;
    private long _appliedEditVersion = -1, _refusedEditVersion = -1;
    // The run's structure at its last sync point: when nothing structural changed, edits only need validating.
    private string? _syncedStructure;
    /// <summary>Live edits were applied at a step boundary (checks and the run log).</summary>
    public int LiveEditSyncs { get; private set; }
    /// <summary>An edit made during the run cannot be used (an unsupported step, a broken condition): the run paused before the next step.</summary>
    public event Action<string>? LiveEditRefused;
    /// <summary>The running step the person deleted has finished: the Studio deletes it now (its normal delete path).</summary>
    public event Action<WorkflowStep>? RunningStepDeletionDue;
    private LiveRunQueue? _deletionHooked;

    private bool LiveEditsPending => IsRunning && LiveEdits is { } source && source.Version != _appliedEditVersion;

    private void NoteLiveEditsApplied(Workflow? workflow)
    {
        if (LiveEdits is { } source) _appliedEditVersion = source.Version;
        _refusedEditVersion = -1;
        _syncedStructure = workflow == null ? null : Structure(workflow);
    }

    /// <summary>The parts of a run's list that decide which steps run and in what order.</summary>
    internal static string Structure(Workflow workflow)
    {
        var text = new System.Text.StringBuilder();
        foreach (var step in workflow.Steps) text.Append(step.Id).Append('|').Append(step.Enabled ? '1' : '0').Append('|').Append(step.GroupId).Append('|').Append(step.NestId).Append('|').Append(step.Kind).Append(';');
        foreach (var group in workflow.Groups) text.Append("g:").Append(group.Id).Append(group.RunsOnlyWhenCalled ? '1' : '0').Append(';');
        foreach (var nest in workflow.Nests) text.Append("n:").Append(nest.Id).Append(nest.Mode).Append(';');
        return text.ToString();
    }

    /// <summary>
    /// The run loop, between two steps (not paused): edits the person made since the last boundary count now, before the
    /// next step is chosen. Steps that ran stay done, steps that have not run still run, new steps run where they were
    /// placed (or wait for the next repetition when placed behind the run). An edit the run cannot use pauses the run here
    /// with the reason (true). Nothing is applied in the middle of a step.
    /// </summary>
    internal bool ApplyLiveEditsAtBoundary()
    {
        if (!IsRunning || IsPaused || _liveRun == null || _replayWorkflow is not { } workflow || LiveEdits is not { } source) return false;
        var version = source.Version;
        if (version == _appliedEditVersion) { _syncedStructure ??= Structure(workflow); RememberPlanAtPause(); return false; }
        if (version == _refusedEditVersion) { Pause(); return true; }
        var candidate = source.Candidate();
        try { ValidateInteractiveCapabilities(candidate); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            _refusedEditVersion = version;
            var message = "An edit made during the run cannot be used yet: " + RedactRuntimeValues(ex.Message) + " The run paused before its next step; change it, then resume.";
            Log?.Invoke(message);
            Pause();
            LiveEditRefused?.Invoke(message);
            return true;
        }
        if (Structure(candidate) == _syncedStructure)
        {
            // Values, targets and settings only: they are on the shared step objects already.
            _appliedEditVersion = version;
            RememberPlanAtPause();
            return false;
        }
        if (_planAtPause == null) RememberPlanAtPause();
        ApplyPausedEdits();   // copies the editor's list, then continues by identity; takes the next sync point
        LiveEditSyncs++;
        return false;
    }

    /// <summary>A pause asked for at the next step boundary (Alt, Record here) is no longer wanted.</summary>
    public void CancelPauseRequest() => PauseRequested = false;

    private void HookDeferredDeletion(LiveRunQueue queue)
    {
        if (ReferenceEquals(_deletionHooked, queue)) return;
        _deletionHooked = queue;
        queue.DeletionDue += step => RunningStepDeletionDue?.Invoke(step);
    }

    // ---------------------------------------------------------------- the run's instruction overlay

    /// <summary>The text of the overlay shown in the page's bottom-right corner while a Studio run is running or paused.</summary>
    public const string RunHintText = "Press Control to play or pause, or press Alt to record a step here.";
    private bool _runHint;
    public bool RunHintVisible => _runHint;

    /// <summary>
    /// Shows or hides the run's instruction overlay. It is part of the recorder's own overlay (click-through, ignored by
    /// target matching, page outlines and recording), set again on every new document, and hidden for screenshots.
    /// </summary>
    public async Task SetRunHintAsync(bool visible)
    {
        if (_runHint == visible) return;
        _runHint = visible;
        if (_browser.SafeCore() is not { } core || _recorderScript.Length == 0) return;
        try
        {
            await core.GuardedScriptAsync(HintScript(visible));
            await InstallBootstrapAsync();
        }
        catch (Exception) { /* The page or browser is closing; the next document gets the state from the bootstrap. */ }
    }

    // The recorder holds the same text (recorder.js runHintText): a page can never put its own words in the overlay.
    private static string HintScript(bool visible) => $"window.__autoweaverHint?.({(visible ? "true" : "false")});";
    /// <summary>Added to the recorder bootstrap, so a new document shows the overlay while the run goes.</summary>
    private string RunHintBootstrap => _runHint ? "\n" + HintScript(true) : "";

    /// <summary>Runs a screenshot without the run's overlay in it.</summary>
    private async Task WithoutRunHintAsync(Func<Task> capture)
    {
        var hide = _runHint && _browser.SafeCore() != null;
        if (hide)
        {
            try { await _browser.LiveCore().GuardedScriptAsync(HintScript(false)); await Task.Delay(40); }
            catch (Exception) { hide = false; }
        }
        try { await capture(); }
        finally
        {
            if (hide && _runHint) { try { await _browser.LiveCore().GuardedScriptAsync(HintScript(true)); } catch (Exception) { /* closing */ } }
        }
    }

    private Task CapturePreviewWithoutHintAsync(Stream output) =>
        WithoutRunHintAsync(() => _browser.LiveCore().CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, output));
}
