using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>A failure caused by the website having changed (a missing or ambiguous target, another website, a different page
/// than recorded): the run is offered for repair instead of failing.</summary>
internal interface IWebsiteChange { bool ActionPerformed { get; } }

/// <summary>How the repair watcher decides that an upcoming step can run on the current page.</summary>
public enum RepairProbe
{
    /// <summary>The step's own element must be usable now: rendered, enabled and reachable (in view or scrollable into view).</summary>
    Actionable,
    /// <summary>The step's element is rendered on the page. The step still performs its own full checks when it runs.</summary>
    Present,
    /// <summary>A recorded page change: the recorded address, or the recorded site showing the next real action's element.</summary>
    Checkpoint
}

/// <summary>
/// One upcoming step the watcher looks for while the user repairs a run. <see cref="IsRepairPoint"/> marks the
/// step the run is paused at; <see cref="Anchor"/> is the next real action after a checkpoint.
/// </summary>
public sealed record RepairCandidate(WorkflowStep Step, RepairProbe Probe, bool IsRepairPoint, WorkflowStep? Anchor = null);

/// <summary>What the watcher sees at one moment. All times come from one monotonic clock.</summary>
public sealed record RepairObservation(TimeSpan Now, IReadOnlyList<bool> Ready, bool PageBusy, int RecordedActions, TimeSpan UserIdle);

/// <summary>Names the condition in alerts; it carries no page or workflow data.</summary>
public sealed class WebsiteChangedException() : Exception(RepairPlanner.WebsiteChangedMessage);

public enum RepairWatchPhase { Watching, Countdown, Resume }

/// <summary><see cref="Candidate"/> is the found step (or -1); <see cref="AlreadyOnPage"/> a later step that was visible before any fix (or -1).</summary>
public sealed record RepairWatchState(RepairWatchPhase Phase, int Candidate = -1, TimeSpan Remaining = default, int AlreadyOnPage = -1);

/// <summary>
/// Pure decisions for repairing a run after a website changed: which upcoming steps to watch for, and which
/// old steps a resume would leave behind. No browser or UI access, so every rule is unit tested.
/// </summary>
public static class RepairPlanner
{
    /// <summary>Shown to the user, written to run logs and schedule pause reasons, and used to recognise such failures later.</summary>
    public const string WebsiteChangedMessage = "Website has changed. Workflow update needed.";
    public const int MaximumCandidates = 8;

    private static readonly HashSet<string> TargetKinds = new(StringComparer.Ordinal)
    { "click", "doubleClick", "rightClick", "fill", "type", "select", "check", "uncheck", "key", "waitFor", "waitText", "assertText", "extract", "drag" };
    // After these the run is on a page the current one says nothing about.
    private static readonly HashSet<string> Barriers = new(StringComparer.Ordinal) { "navigate", "back", "reload", "manual", "waitUrl" };

    public static bool IsCheckpoint(WorkflowStep step) => step is { Kind: "navigate", Value: "checkpoint" };

    public static bool IsFlagged(string? reason) => reason?.Contains(WebsiteChangedMessage, StringComparison.Ordinal) == true;

    /// <summary>
    /// The steps to watch for, nearest first. <paramref name="pending"/> holds this run's steps that have not
    /// executed yet; its first step is where the run is paused.
    /// </summary>
    public static IReadOnlyList<RepairCandidate> Candidates(IReadOnlyList<WorkflowStep> pending)
    {
        var candidates = new List<RepairCandidate>();
        for (var index = 0; index < pending.Count && candidates.Count < MaximumCandidates; index++)
        {
            var step = pending[index];
            if (IsCheckpoint(step)) { candidates.Add(new(step, RepairProbe.Checkpoint, index == 0, AnchorAfter(pending, index))); continue; }
            if (index > 0 && Barriers.Contains(step.Kind)) break;
            var hasTarget = !string.IsNullOrWhiteSpace(step.Selector);
            if (index == 0)
            {
                // A hover that failed is repaired like any other target; later hovers are not reliable landmarks.
                if (hasTarget && (TargetKinds.Contains(step.Kind) || step.Kind == "move")) candidates.Add(new(step, RepairProbe.Actionable, true));
                if (Barriers.Contains(step.Kind)) break;
                continue;
            }
            if (hasTarget && TargetKinds.Contains(step.Kind)) candidates.Add(new(step, RepairProbe.Present, false));
        }
        return candidates;
    }

    /// <summary>
    /// The element that proves a recorded page change was reached: the next real action after the checkpoint,
    /// ignoring waits, pointer movement, scrolling and further checkpoints. Null when that step has no element.
    /// </summary>
    public static WorkflowStep? AnchorAfter(IReadOnlyList<WorkflowStep> pending, int checkpointIndex)
    {
        for (var index = checkpointIndex + 1; index < pending.Count; index++)
        {
            var step = pending[index];
            if (step.Kind is "wait" or "move" or "scroll" || IsCheckpoint(step)) continue;
            return step.Kind is "navigate" or "waitUrl" || string.IsNullOrWhiteSpace(step.Selector) ? null : step;
        }
        return null;
    }

    /// <summary>The not-yet-executed steps a resume at <paramref name="resumeAt"/> leaves behind, in order.</summary>
    internal static IReadOnlyList<WorkflowStep> ExpandSkippedNests(Workflow workflow, IReadOnlyList<WorkflowStep> skipped)
    {
        var ids = skipped.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = workflow.Nests.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nests = skipped.Where(s => known.Contains(s.NestId)).Select(s => s.NestId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A nest is one execution slot. Leaving alternatives enabled would resurrect a skipped question next run.
        return workflow.Steps.Where(s => s.Enabled && (ids.Contains(s.Id) || nests.Contains(s.NestId))).ToArray();
    }

    public static IReadOnlyList<WorkflowStep> Skipped(IReadOnlyList<WorkflowStep> pending, WorkflowStep resumeAt)
    {
        var index = -1;
        for (var i = 0; i < pending.Count; i++) if (ReferenceEquals(pending[i], resumeAt)) { index = i; break; }
        return index <= 0 ? [] : pending.Take(index).ToArray();
    }

    /// <summary>
    /// Whether a headless run's failure means the page no longer matches the recording. <paramref name="stage"/>
    /// is the runner's stage name at the time of the failure.
    /// </summary>
    public static bool IsWebsiteChange(string stage, Exception error) =>
        error is IWebsiteChange    // a navigation that led to a different page than recorded (0.20.1)
        || stage is "target lookup" or "navigation checkpoint" or "auto-submit navigation verification" or "pointer positioning"
        && (error is TimeoutException || error is InvalidOperationException && error.Message.Contains("ambiguous", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Decides when a repaired run may continue by itself. Rules, in order:
/// the step the run is paused at may resume as soon as it becomes usable; a later step only after the user
/// has recorded at least one action, and never if it was already on the page before the fix (that is offered
/// as a manual choice instead). The nearest eligible step wins. It must stay found while the user is idle,
/// then a countdown runs; any new input or recorded action restarts the wait. "Keep recording" sets the found
/// step aside until it disappears or the user acts again.
/// </summary>
public sealed class RepairWatch
{
    public static readonly TimeSpan DefaultStable = TimeSpan.FromSeconds(1), DefaultQuiet = TimeSpan.FromSeconds(1.5), DefaultCountdown = TimeSpan.FromSeconds(3);

    private readonly IReadOnlyList<RepairCandidate> _candidates;
    private readonly TimeSpan _stable, _quiet, _countdown;
    private readonly bool[] _ambient, _dismissed;
    private readonly TimeSpan[] _dismissedAt;
    private bool _baselined;
    private int _found = -1, _actionsAtCountdown;
    private TimeSpan _foundSince;
    private TimeSpan? _countdownStarted;

    public RepairWatch(IReadOnlyList<RepairCandidate> candidates, TimeSpan? stable = null, TimeSpan? quiet = null, TimeSpan? countdown = null)
    {
        _candidates = candidates;
        _stable = stable ?? DefaultStable; _quiet = quiet ?? DefaultQuiet; _countdown = countdown ?? DefaultCountdown;
        _ambient = new bool[candidates.Count]; _dismissed = new bool[candidates.Count]; _dismissedAt = new TimeSpan[candidates.Count];
    }

    public RepairWatchState Observe(RepairObservation observation)
    {
        if (observation.Ready.Count != _candidates.Count) throw new ArgumentException("One readiness flag is required per candidate.", nameof(observation));
        var now = observation.Now;
        if (observation.PageBusy) { Reset(); return new(RepairWatchPhase.Watching); }
        if (!_baselined)
        {
            // Later steps already on the page when the fix began say nothing about the fix.
            for (var i = 0; i < _candidates.Count; i++) _ambient[i] = observation.Ready[i] && !_candidates[i].IsRepairPoint;
            _baselined = true;
        }
        var lastInput = now - observation.UserIdle;
        int best = -1, alreadyOnPage = -1;
        for (var i = 0; i < _candidates.Count; i++)
        {
            var ready = observation.Ready[i];
            if (_dismissed[i] && (!ready || lastInput > _dismissedAt[i])) _dismissed[i] = false;
            if (!ready) continue;
            if (_ambient[i]) { if (alreadyOnPage < 0) alreadyOnPage = i; continue; }
            if (_dismissed[i] || best >= 0) continue;
            if (_candidates[i].IsRepairPoint || observation.RecordedActions > 0) best = i;
        }
        if (best < 0) { Reset(); return new(RepairWatchPhase.Watching, AlreadyOnPage: alreadyOnPage); }
        if (best != _found) { _found = best; _foundSince = now; _countdownStarted = null; }
        if (observation.UserIdle < _quiet) { _foundSince = now; _countdownStarted = null; return new(RepairWatchPhase.Watching, AlreadyOnPage: alreadyOnPage); }
        if (_countdownStarted == null)
        {
            if (now - _foundSince < _stable) return new(RepairWatchPhase.Watching, AlreadyOnPage: alreadyOnPage);
            _countdownStarted = now; _actionsAtCountdown = observation.RecordedActions;
        }
        else if (observation.RecordedActions != _actionsAtCountdown)
        { _foundSince = now; _countdownStarted = null; return new(RepairWatchPhase.Watching, AlreadyOnPage: alreadyOnPage); }
        var remaining = _countdown - (now - _countdownStarted.Value);
        return remaining <= TimeSpan.Zero ? new(RepairWatchPhase.Resume, best) : new(RepairWatchPhase.Countdown, best, remaining, alreadyOnPage);
    }

    /// <summary>The user chose to carry on fixing: set the found step aside until it disappears or they act again.</summary>
    public void KeepRecording(TimeSpan now)
    {
        if (_found >= 0) { _dismissed[_found] = true; _dismissedAt[_found] = now; }
        Reset();
    }

    /// <summary>For a manual resume: the nearest step that can run now, including ones that were already on the page; -1 if none.</summary>
    public static int NearestReady(IReadOnlyList<bool> ready)
    {
        for (var i = 0; i < ready.Count; i++) if (ready[i]) return i;
        return -1;
    }

    private void Reset() { _found = -1; _countdownStarted = null; }
}
