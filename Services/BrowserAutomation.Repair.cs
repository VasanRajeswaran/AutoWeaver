using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public enum RepairPhase { None, AwaitingAcknowledgement, Recording, Countdown }

/// <summary>What the studio shows while a run is paused for repair. <see cref="Step"/> is where the run is paused.</summary>
public sealed record RepairStatus(RepairPhase Phase, WorkflowStep? Step = null, string Reason = "",
    WorkflowStep? Found = null, int SecondsLeft = 0, WorkflowStep? AlreadyOnPage = null);

/// <summary>A finished repair: what was recorded, where the run continued, and which old steps were switched off.</summary>
public sealed record RepairOutcome(WorkflowStep RepairedAt, WorkflowStep ResumedAt, IReadOnlyList<WorkflowStep> Recorded, IReadOnlyList<WorkflowStep> Disabled);

/// <summary>
/// A failure that means the page no longer matches the recording, as opposed to a network, API or input error.
/// <see cref="ActionPerformed"/> is true when the step already did its work and only the page it led to is wrong.
/// </summary>
internal sealed class TargetUnavailableException(string message) : TimeoutException(message), IWebsiteChange { public bool ActionPerformed => false; }
internal sealed class TargetAmbiguousException(string message) : InvalidOperationException(message), IWebsiteChange { public bool ActionPerformed => false; }
internal sealed class WrongWebsiteException(string message) : InvalidOperationException(message), IWebsiteChange { public bool ActionPerformed => false; }
internal sealed class DestinationUnverifiedException(string message, bool actionPerformed = false) : TimeoutException(message), IWebsiteChange { public bool ActionPerformed { get; } = actionPerformed; }

/// <summary>
/// Repairing a visible run in place. When a step cannot find its element or its recorded page, the run pauses
/// and warns instead of failing. Once the user acknowledges, their actions are recorded in front of the paused
/// step while the page is watched for that step and the ones after it (see <see cref="RepairWatch"/>). When
/// one is found the recording is kept, any old steps it replaces are switched off (never deleted), and the
/// run continues from there.
/// </summary>
public sealed partial class BrowserAutomation
{
    private readonly record struct RepairResult(bool Resumed, bool FailedStepCompleted);
    private enum RepairCommand { Acknowledge, Retry }

    private sealed class RepairSession(WorkflowStep position, string reason)
    {
        public bool SideRecipe { get; set; }
        public string? EntrySignature { get; set; }
        public string StartUrl { get; set; } = "about:blank";
        public WorkflowStep Position { get; set; } = position;
        public string Reason { get; } = reason;
        public RepairPhase Phase { get; set; } = RepairPhase.AwaitingAcknowledgement;
        public TaskCompletionSource<RepairCommand> Command { get; private set; } = NewCommand();
        public List<WorkflowStep> Recorded { get; } = new();
        /// <summary>Recorded steps the user performed; page changes that record themselves do not count.</summary>
        public int UserActions { get; private set; }
        public long LastActivity { get; private set; } = Stopwatch.GetTimestamp();
        public bool ResumeRequested { get; set; }
        public bool KeepRecordingRequested { get; set; }
        private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void NoteRecorded(WorkflowStep step)
        {
            if (Phase == RepairPhase.AwaitingAcknowledgement) return;
            Recorded.Add(step);
            if (step.Kind != "navigate") UserActions++;
            NoteActivity();
        }
        public void NoteActivity() => LastActivity = Stopwatch.GetTimestamp();
        public void ResetCommand() => Command = NewCommand();
        public void Wake() => _wake.TrySetResult();
        public async Task WaitAsync(int milliseconds, CancellationToken token)
        {
            var wake = _wake.Task;
            await Task.WhenAny(wake, Task.Delay(milliseconds, token));
            token.ThrowIfCancellationRequested();
            if (wake.IsCompleted) _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        private static TaskCompletionSource<RepairCommand> NewCommand() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class RepairProbeReply
    {
        public List<RepairProbeResult?>? Results { get; set; }
        public double IdleMs { get; set; }
    }
    private sealed class RepairProbeResult { public bool Ready { get; set; } }

    private RepairSession? _repair;
    private (string StepId, ApiInputValue Input)? _lastApiFetch, _repairApiValue;

    public RepairPhase RepairPhase => _repair?.Phase ?? RepairPhase.None;
    /// <summary>Raised on the UI thread whenever the repair state the user should see changes.</summary>
    public event Action<RepairStatus>? RepairChanged;
    /// <summary>Raised when a repair changed the workflow, before the run continues.</summary>
    public event Action<RepairOutcome>? RepairCompleted;

    public bool RecordingSideRecipe => _repair?.SideRecipe == true;
    internal event Action<Recipes.RecipeRecording>? SideRecipeRecorded;
    internal async Task AcknowledgeSideRecipeAsync()
    {
        if (_repair is not { Phase: RepairPhase.AwaitingAcknowledgement } session) return;
        var page = await CaptureRecipePageCoreAsync(_runCancellation?.Token ?? CancellationToken.None);
        if (!page.Ready) throw new InvalidOperationException("Wait until the page finishes loading before recording a side recipe.");
        session.SideRecipe = true; session.EntrySignature = Recipes.RecipeRecoveryCoordinator.Signature(page); session.StartUrl = CurrentUrl;
        session.Command.TrySetResult(RepairCommand.Acknowledge);
    }
    /// <summary>The user has seen the warning: turn recording on so they can show what the website needs now.</summary>
    public void AcknowledgeRepair() { if (_repair is { Phase: RepairPhase.AwaitingAcknowledgement } session) session.Command.TrySetResult(RepairCommand.Acknowledge); }
    /// <summary>Run the paused step again without recording, for example after editing it or once a slow page has loaded.</summary>
    public void RetryRepair() { if (_repair is { Phase: RepairPhase.AwaitingAcknowledgement } session) session.Command.TrySetResult(RepairCommand.Retry); }
    /// <summary>Stop recording and continue now, at the nearest upcoming step that is on the page.</summary>
    public void ResumeRepairNow() { if (_repair is { Phase: RepairPhase.Recording or RepairPhase.Countdown } session) { session.ResumeRequested = true; session.Wake(); } }
    /// <summary>Cancel the countdown: the found step is set aside until it disappears or the user acts again.</summary>
    public void KeepRepairRecording() { if (_repair is { Phase: RepairPhase.Countdown } session) { session.KeepRecordingRequested = true; session.Wake(); } }

    private void EndRepair()
    {
        if (_repair == null) return;
        _repair = null;
        RepairChanged?.Invoke(new RepairStatus(RepairPhase.None));
    }

    private async Task<RepairResult> RepairAsync(Workflow workflow, WorkflowStep failed, int index, int iteration, Exception cause, bool actionPerformed,
        Dictionary<string, string> nestChoices, Action<WorkflowStep, string, string?> report, CancellationToken ct)
    {
        // A step that already acted (its text was entered and the page moved on) is done. Only the page it
        // led to is wrong, so the repair starts at the step after it and never repeats its action.
        if (actionPerformed) _completedIterationSteps.Add(failed.Id);
        var pending = PendingSteps(workflow, nestChoices);
        if (pending.Length == 0) { _completedIterationSteps.Remove(failed.Id); return default; }
        if (actionPerformed) failed.Status = "Passed";
        else if (_lastApiFetch is { } fetched && fetched.StepId == failed.Id) _repairApiValue = fetched;

        // Diagnostics first: nothing may observe the repair until the run is actually paused.
        try { await SaveFailureDiagnosticAsync(failed, index, iteration, cause); } catch (Exception) { /* Diagnostics never block a repair. */ }
        ct.ThrowIfCancellationRequested();
        IsPaused = true;
        RememberPlanAtPause();
        var session = _repair = new RepairSession(pending[0], RedactRuntimeValues(cause.Message));
        _insertionWorkflow = workflow; InsertionBefore = session.Position;
        session.Position.Status = "Needs repair";
        Log?.Invoke($"{RepairPlanner.WebsiteChangedMessage} {DescribeStep(failed, workflow.Steps.IndexOf(failed))} could not continue: {session.Reason}");
        PauseChanged?.Invoke(true);
        Log?.Invoke("The run is paused. Choose Fix it now to record what the website needs, Try again to repeat the step, or Stop.");
        try
        {
            while (true)
            {
                session.Phase = RepairPhase.AwaitingAcknowledgement;
                RepairChanged?.Invoke(new RepairStatus(session.Phase, session.Position, session.Reason));
                RepairCommand command;
                try
                {
                    command = _options.RepairAcknowledgeTimeout == Timeout.InfiniteTimeSpan
                        ? await session.Command.Task.WaitAsync(ct)
                        : await session.Command.Task.WaitAsync(_options.RepairAcknowledgeTimeout, ct);
                }
                catch (TimeoutException)
                {
                    Log?.Invoke("Nobody responded to the repair warning in time. The run ends as failed; run the workflow here to repair it.");
                    return default;
                }
                session.ResetCommand();
                // The step list may have been edited while the run waited.
                try { ValidateInteractiveCapabilities(workflow); }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { Log?.Invoke(ex.Message); continue; }
                pending = PendingSteps(workflow, nestChoices);
                if (pending.Length == 0 || command == RepairCommand.Retry)
                {
                    Log?.Invoke("Trying the paused step again.");
                    return FinishRepair(session, workflow, actionPerformed, null, nestChoices, report);
                }
                session.Position = pending[0]; InsertionBefore = session.Position;
                // Set before recording starts, so an action that arrives during start-up is already counted.
                IsInserting = true;
                session.Phase = RepairPhase.Recording;
                try { await StartRecordingAsync(includeStartingPage: !session.SideRecipe); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    IsInserting = false;
                    Log?.Invoke("Recording could not start on this page: " + RedactRuntimeValues(ex.Message));
                    continue;
                }
                Log?.Invoke("Recording your fix. Click what the website needs now; the run continues by itself when an upcoming step is found on the page.");
                var target = await WatchRepairAsync(session, pending, ct);
                if (IsRecording) await StopRecordingAsync();
                IsInserting = false;
                return FinishRepair(session, workflow, actionPerformed, target, nestChoices, report);
            }
        }
        finally
        {
            InsertionBefore = null; _insertionWorkflow = null;
            if (ReferenceEquals(_repair, session)) EndRepair();
            if (IsPaused && !ct.IsCancellationRequested) { IsPaused = false; PauseChanged?.Invoke(false); }
        }
    }

    /// <summary>Polls the page until an upcoming step may run. Returns that step, or null to continue at the paused step.</summary>
    private async Task<WorkflowStep?> WatchRepairAsync(RepairSession session, IReadOnlyList<WorkflowStep> pending, CancellationToken ct)
    {
        var candidates = RepairPlanner.Candidates(pending);
        var watch = new RepairWatch(candidates);
        var clock = Stopwatch.StartNew();
        RepairStatus? shown = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var (ready, busy, idle) = await ProbeRepairAsync(candidates, session);
            if (session.ResumeRequested)
            {
                var nearest = RepairWatch.NearestReady(ready);
                if (nearest < 0 && session.SideRecipe)
                {
                    session.ResumeRequested = false;
                    Log?.Invoke("No original continuation is ready yet. Keep recording the side recipe until the original target or a later recorded target is available.");
                    await session.WaitAsync(400, ct); continue;
                }
                if (nearest < 0) Log?.Invoke("No upcoming step was found on this page. Continuing at the paused step.");
                return nearest >= 0 ? candidates[nearest].Step : null;
            }
            if (session.SideRecipe)
            {
                var sideStatus = new RepairStatus(RepairPhase.Recording, session.Position, session.Reason);
                if (sideStatus != shown) { shown = sideStatus; RepairChanged?.Invoke(sideStatus); }
                await session.WaitAsync(400, ct); continue;
            }
            if (session.KeepRecordingRequested) { session.KeepRecordingRequested = false; watch.KeepRecording(clock.Elapsed); }
            var state = watch.Observe(new RepairObservation(clock.Elapsed, ready, busy, session.UserActions, idle));
            if (state.Phase == RepairWatchPhase.Resume) return candidates[state.Candidate].Step;
            session.Phase = state.Phase == RepairWatchPhase.Countdown ? RepairPhase.Countdown : RepairPhase.Recording;
            var status = new RepairStatus(session.Phase, session.Position, session.Reason,
                state.Phase == RepairWatchPhase.Countdown ? candidates[state.Candidate].Step : null,
                state.Phase == RepairWatchPhase.Countdown ? (int)Math.Ceiling(state.Remaining.TotalSeconds) : 0,
                state.AlreadyOnPage >= 0 ? candidates[state.AlreadyOnPage].Step : null);
            if (status != shown) { shown = status; RepairChanged?.Invoke(status); }
            await session.WaitAsync(state.Phase == RepairWatchPhase.Countdown ? 200 : 400, ct);
        }
    }

    /// <summary>One side-effect-free look at the page: which candidates could run now, and how long the user has been idle.</summary>
    private async Task<(bool[] Ready, bool Busy, TimeSpan Idle)> ProbeRepairAsync(IReadOnlyList<RepairCandidate> candidates, RepairSession session)
    {
        var ready = new bool[candidates.Count];
        if (_navigating || !Uri.TryCreate(CurrentUrl, UriKind.Absolute, out var current)) return (ready, true, TimeSpan.Zero);
        var items = new List<object>();
        var owners = new List<int>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            try
            {
                var target = candidate.Step;
                if (candidate.Probe == RepairProbe.Checkpoint)
                {
                    var byAddress = CheckpointByAddress(ValidateUrl(ResolveVariables(candidate.Step.Url)), candidate.Anchor);
                    if (byAddress == true) { ready[i] = true; continue; }
                    if (byAddress != false) continue;
                    target = candidate.Anchor!;
                }
                else if (!OnExpectedSite(target.Url, current)) continue;
                if (target.Context.Page is not ("" or "main")) continue;
                items.Add(new
                {
                    primary = ResolveVariables(target.Selector),
                    alternatives = target.Candidates.Select(ResolveVariables).Distinct(StringComparer.Ordinal).ToArray(),
                    hints = JsonSerializer.Deserialize<JsonElement>(TargetMatch.HintsJson(target) ?? "null"),
                    frames = target.Context.Frames.Select(ResolveVariables).ToArray(),
                    mode = candidate.Probe == RepairProbe.Actionable ? "actionable" : "present"
                });
                owners.Add(i);
            }
            catch (InvalidOperationException) { /* A missing variable or unusable address: this step cannot be judged, so it is not found. */ }
        }
        RepairProbeReply? reply = null;
        try
        {
            var raw = await _browser.LiveCore().GuardedScriptAsync($"document.readyState === 'loading' ? null : (window.__autoweaver?.probe?.({Js(items)}) ?? null)");
            if (raw is not ("null" or "")) reply = JsonSerializer.Deserialize<RepairProbeReply>(raw, Json);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.Runtime.InteropServices.COMException) { /* The page is being replaced. */ }
        if (reply?.Results == null) { Array.Clear(ready); return (ready, true, TimeSpan.Zero); }
        for (var n = 0; n < owners.Count && n < reply.Results.Count; n++) ready[owners[n]] = reply.Results[n]?.Ready == true;
        var pageIdle = TimeSpan.FromMilliseconds(Math.Max(0, reply.IdleMs));
        var sinceRecorded = Stopwatch.GetElapsedTime(session.LastActivity);
        return (ready, false, pageIdle < sinceRecorded ? pageIdle : sinceRecorded);
    }

    private bool OnExpectedSite(string url, Uri current)
    {
        if (string.IsNullOrWhiteSpace(url)) return true;
        if (!Uri.TryCreate(ResolveVariables(url), UriKind.Absolute, out var expected)) return false;
        if (expected.IsFile || current.IsFile)
            return expected.IsFile && current.IsFile && string.Equals(expected.LocalPath, current.LocalPath, StringComparison.OrdinalIgnoreCase);
        return string.Equals(expected.GetLeftPart(UriPartial.Authority), current.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
    }

    private RepairResult FinishRepair(RepairSession session, Workflow workflow, bool actionPerformed, WorkflowStep? target,
        Dictionary<string, string> nestChoices, Action<WorkflowStep, string, string?> report)
    {
        // Recorded steps count as done for this run, so the pending list starts at the paused step again.
        var pending = PendingSteps(workflow, nestChoices);
        var resumeAt = target != null && pending.Contains(target) ? target : pending.FirstOrDefault();
        IReadOnlyList<WorkflowStep> skipped = resumeAt == null ? [] : RepairPlanner.ExpandSkippedNests(workflow, RepairPlanner.Skipped(pending, resumeAt));
        if (session.SideRecipe)
        {
            if (resumeAt == null || session.Recorded.Count == 0) throw new InvalidOperationException("Record a repair action and verify an original continuation before saving the side recipe.");
            var recording = new Recipes.RecipeRecording { SideRecipe = true, EntrySignature = session.EntrySignature, StartUrl = session.StartUrl,
                Steps = new(session.Recorded.Select(s => JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(s))!)) };
            foreach (var recorded in recording.Steps) { recorded.GroupId = ""; recorded.NestId = ""; }
            recording.Validate();
            if (SideRecipeRecorded == null) throw new InvalidOperationException("No workflow file is available to save the side recipe.");
            SideRecipeRecorded.Invoke(recording);
            foreach (var skippedStep in skipped) { _completedIterationSteps.Add(skippedStep.Id); report(skippedStep, "Skipped", "Replaced for this run by a recorded side recipe."); }
            foreach (var recorded in session.Recorded) report(recorded, "Passed", "Performed while recording a side recipe; not replayed in this run.");
            Log?.Invoke("Side recipe saved. Continuing the original recipe at its verified target.");
            return new RepairResult(true, actionPerformed);
        }
        foreach (var step in skipped)
        {
            step.Enabled = false; step.Status = "Disabled · website changed";
            _completedIterationSteps.Add(step.Id);
            report(step, "Skipped", "Switched off while repairing: the website no longer uses this step.");
        }
        foreach (var step in session.Recorded) { step.Status = "Recorded"; report(step, "Passed", "Recorded while repairing the workflow."); }
        if (session.Position.Status == "Needs repair") session.Position.Status = "";
        if (session.Recorded.Count > 0 || skipped.Count > 0)
        {
            var resumeLabel = resumeAt == null ? "the end of the workflow" : DescribeStep(resumeAt, workflow.Steps.IndexOf(resumeAt));
            Log?.Invoke($"Repair kept: {session.Recorded.Count} recorded step(s) added, {skipped.Count} old step(s) switched off. Continuing at {resumeLabel}.");
            RepairCompleted?.Invoke(new RepairOutcome(session.Position, resumeAt ?? session.Position, session.Recorded.ToArray(), skipped));
        }
        return new RepairResult(true, actionPerformed);
    }
}
