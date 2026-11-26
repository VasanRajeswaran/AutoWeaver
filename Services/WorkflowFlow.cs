using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed class FlowLimitException(string message) : InvalidOperationException(message);

/// <summary>
/// Decides which step runs next in a workflow with conditions. Both engines (Studio and Background) use it, so
/// branches behave identically. It walks the run's planned steps (enabled steps, one member per randomized nest):
/// <list type="bullet">
/// <item>Steps in a group marked "runs only when called" are passed over in the normal order; a condition runs the
/// group (its steps execute, then the run continues after the condition) or jumps into it.</item>
/// <item>Jumps and skips name stable step / group IDs. A backward jump is a loop and counts against the condition's
/// limit; nested group calls are limited in depth; the total number of step executions in a run is capped.</item>
/// <item>Exactly one branch action is applied per condition. Skipped steps are reported, never silently dropped.</item>
/// </list>
/// Workflows without conditions or called groups do not use this class: they run exactly as before.
/// </summary>
public sealed class WorkflowFlow
{
    public const int MaximumCallDepth = 16;
    private readonly Workflow _workflow;
    private readonly Func<IReadOnlyList<WorkflowStep>> _plan;
    private readonly HashSet<string> _onCall;
    private List<Frame> _frames = new() { new Frame() };
    private HashSet<string> _skip = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _loops = new(StringComparer.OrdinalIgnoreCase);
    // Steps of called-only groups that ran in this pass (0.20.5): when the walk later passes them in the normal order, they
    // are passed over silently instead of being reported as "not called" (which overwrote their result with Skipped).
    private readonly HashSet<string> _ranInCall = new(StringComparer.OrdinalIgnoreCase);
    private int _executions;
    private readonly int _maximumExecutions;
    private bool _stopped;

    /// <summary>A step passed over: reason is "condition" (skipped by a branch) or "not called" (a called-only group).</summary>
    public event Action<WorkflowStep, string>? Skipped;
    /// <summary>A backward jump: these steps will run again, so engines must forget that they completed.</summary>
    public event Action<IReadOnlyCollection<string>>? Reentered;
    public bool Stopped => _stopped;
    public string StopReason { get; private set; } = "";
    public int Executions => _executions;

    public WorkflowFlow(Workflow workflow, Func<IReadOnlyList<WorkflowStep>> plan, int? maximumExecutions = null)
    {
        _workflow = workflow; _plan = plan;
        _onCall = workflow.Groups.Where(g => g.RunsOnlyWhenCalled).Select(g => Key(g.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _maximumExecutions = maximumExecutions ?? Math.Clamp(plan().Count * 50, 1000, 100000);
    }

    private sealed class Frame
    {
        /// <summary>Null for the main sequence; otherwise the called group.</summary>
        public string? Group;
        public string? After;
        public int AfterIndex = -1;
        public string? Start;
        /// <summary>The called-only group the walk is currently inside (entered by a jump).</summary>
        public string? Inside;
        /// <summary>
        /// Steps this frame has already passed in this pass (0.20.4): set when a paused run resumes after its steps were
        /// moved, added or enabled, so the walk goes by identity, not position. A step in it is passed over silently (it
        /// ran, was skipped, or lies behind the point the run had reached); every other step still runs. A jump clears it.
        /// </summary>
        public HashSet<string> Passed = new(StringComparer.OrdinalIgnoreCase);
        public Frame Copy() => (Frame)MemberwiseClone();
    }

    private static string Key(string? id) => string.IsNullOrEmpty(id) ? "" : Guid.TryParse(id, out var g) ? g.ToString("N") : id;
    private bool IsOnCall(WorkflowStep step) => step.GroupId.Length > 0 && _onCall.Contains(Key(step.GroupId));
    private IReadOnlyList<WorkflowStep> Sequence(Frame frame)
    {
        var plan = _plan();
        return frame.Group == null ? plan : plan.Where(s => Key(s.GroupId) == frame.Group).ToList();
    }
    private static int IndexOf(IReadOnlyList<WorkflowStep> sequence, string? id)
    {
        if (id == null) return -1;
        for (var i = 0; i < sequence.Count; i++) if (string.Equals(sequence[i].Id, id, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>The next step to run, or null when the run is finished. Calling it again without Complete returns the same step.</summary>
    public WorkflowStep? Next() => _stopped ? null : Walk(_frames, _skip, commit: true);

    private WorkflowStep? Walk(List<Frame> frames, HashSet<string> skip, bool commit)
    {
        while (frames.Count > 0)
        {
            var frame = frames[^1];
            var sequence = Sequence(frame);
            int start;
            if (frame.Start != null)
            {
                start = IndexOf(sequence, frame.Start);
                // The step about to run left the sequence (disabled, moved to another group, switched off by a repair):
                // continue after the step that preceded it, found by identity first (0.20.5; before, only by its old index).
                if (start < 0) { frame.Start = null; var after = IndexOf(sequence, frame.After); start = Math.Max(0, (after >= 0 ? after : frame.AfterIndex) + 1); }
                else if (frame.Group == null && IsOnCall(sequence[start])) frame.Inside = Key(sequence[start].GroupId);
            }
            else if (frame.After != null) { var i = IndexOf(sequence, frame.After); start = (i >= 0 ? i : frame.AfterIndex) + 1; }
            else start = 0;
            for (var k = start; k < sequence.Count; k++)
            {
                var step = sequence[k];
                if (frame.Passed.Count > 0 && frame.Passed.Contains(step.Id))
                {
                    frame.After = step.Id; frame.AfterIndex = k; frame.Start = null;
                    continue;
                }
                if (frame.Group == null)
                {
                    if (frame.Inside != null && Key(step.GroupId) != frame.Inside) frame.Inside = null;
                    if (IsOnCall(step) && frame.Inside != Key(step.GroupId))
                    {
                        if (commit && !_ranInCall.Contains(step.Id)) Skipped?.Invoke(step, "not called");
                        frame.After = step.Id; frame.AfterIndex = k; frame.Start = null;
                        continue;
                    }
                }
                if (skip.Remove(step.Id))
                {
                    if (commit) Skipped?.Invoke(step, "condition");
                    frame.After = step.Id; frame.AfterIndex = k; frame.Start = null;
                    continue;
                }
                frame.Start = step.Id;
                return step;
            }
            // End of this sequence: a called group returns to the step after its condition.
            if (frames.Count == 1) { frame.After = sequence.Count > 0 ? sequence[^1].Id : null; frame.AfterIndex = sequence.Count - 1; frame.Start = null; return null; }
            frames.RemoveAt(frames.Count - 1);
        }
        return null;
    }

    /// <summary>Marks a step as executed: the walk continues after it.</summary>
    public void Complete(WorkflowStep step)
    {
        if (++_executions > _maximumExecutions)
            throw new FlowLimitException($"This run executed more than {_maximumExecutions:N0} steps. A condition loop may be unbounded; the run was stopped.");
        if (IsOnCall(step)) _ranInCall.Add(step.Id);
        Advance(step);
    }

    /// <summary>
    /// The walk continues after <paramref name="step"/> without running it and without reporting it (0.20.5): the Studio
    /// passes over steps recorded into this repetition (inserted while paused, or recorded by a repair), which count as done.
    /// </summary>
    public void PassOver(WorkflowStep step) => Advance(step);

    private void Advance(WorkflowStep step)
    {
        for (var depth = _frames.Count - 1; depth >= 0; depth--)
        {
            var frame = _frames[depth];
            var sequence = Sequence(frame);
            var index = IndexOf(sequence, step.Id);
            if (index < 0) continue;
            if (depth < _frames.Count - 1) _frames.RemoveRange(depth + 1, _frames.Count - depth - 1);
            // The step that was running when the run resumed after paused edits (see ResumeAfterEdits) is already behind
            // the walk, which goes by identity now: finishing it must not move the walk back to its (possibly new) position.
            if (frame.Passed.Contains(step.Id)) return;
            frame.After = step.Id; frame.AfterIndex = index; frame.Start = null;
            if (frame.Group == null) frame.Inside = IsOnCall(step) ? Key(step.GroupId) : null;
            return;
        }
    }

    /// <summary>Reads again which groups run only when called (a group may change while a run is paused).</summary>
    public void RefreshGroups()
    {
        _onCall.Clear();
        foreach (var group in _workflow.Groups.Where(g => g.RunsOnlyWhenCalled)) _onCall.Add(Key(group.Id));
    }

    /// <summary>
    /// A paused run resumes after its steps were edited (0.20.4). The walk continues by identity, not by position, so:
    /// <list type="bullet">
    /// <item>a step that ran, was skipped, or was behind the point the run had reached never runs again in this pass, even
    /// when it was moved after that point;</item>
    /// <item>a step that had not run yet always runs (unless a condition skips it), even when it was moved in front of
    /// that point;</item>
    /// <item>a step added (or enabled, or moved into a called group) runs when it was placed in front of a step that has
    /// not run yet or at the end, and is behind the run when it was placed in front of a step that has already run.</item>
    /// </list>
    /// <paramref name="planBefore"/> is the plan when the run paused; <paramref name="runningId"/> the step that was in the
    /// middle of running (a pause during a step), which finishes as it started and is then behind the run.
    /// Each frame (the main sequence, a called group) is re-anchored on its own sequence. From 0.20.5:
    /// <list type="bullet">
    /// <item><paramref name="groupsAtPause"/> holds each step's group when the run paused. The plan holds the step objects
    /// themselves, whose group the editor changes at once, so without it a step moved into the called group being run
    /// counted as having been in it at the pause: a pending step moved in front of the paused position never ran.</item>
    /// <item>A step new to a called group's sequence that existed at the pause was moved in: it runs when it had not run and
    /// had not been passed by the main sequence; <paramref name="done"/> (the steps that ran in this repetition, steps
    /// recorded into it included) and the main sequence's passed steps are behind.</item>
    /// </list>
    /// </summary>
    public void ResumeAfterEdits(IReadOnlyList<WorkflowStep> planBefore, string? runningId, IReadOnlySet<string>? done = null,
        IReadOnlyDictionary<string, string>? groupsAtPause = null)
    {
        string GroupAtPause(WorkflowStep step) => groupsAtPause != null && groupsAtPause.TryGetValue(step.Id, out var group) ? group : step.GroupId;
        var existed = planBefore.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? mainBehind = null;
        foreach (var frame in _frames)
        {
            var before = frame.Group == null ? planBefore : planBefore.Where(s => Key(GroupAtPause(s)) == frame.Group).ToList();
            var now = Sequence(frame);
            // Where the frame had got to: every step in front of its next step is behind it.
            int cursor;
            if (frame.Start != null && IndexOf(before, frame.Start) is var startAt and >= 0) cursor = startAt;
            else if (frame.After != null && IndexOf(before, frame.After) is var afterAt and >= 0) cursor = afterAt + 1;
            else if (frame.Start == null && frame.After == null) cursor = Math.Max(0, frame.AfterIndex + 1);
            else cursor = Math.Clamp(frame.AfterIndex + 1, 0, before.Count);
            var behind = new HashSet<string>(frame.Passed, StringComparer.OrdinalIgnoreCase);
            for (var k = 0; k < cursor && k < before.Count; k++) behind.Add(before[k].Id);
            if (runningId != null && ReferenceEquals(frame, _frames[^1])) behind.Add(runningId);
            // New in this sequence: behind when the next step that was already there is behind; otherwise it runs.
            var known = before.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var nextKnownBehind = false;
            for (var k = now.Count - 1; k >= 0; k--)
            {
                var id = now[k].Id;
                if (known.Contains(id)) nextKnownBehind = behind.Contains(id);
                else if (done?.Contains(id) == true) behind.Add(id);
                else if (frame.Group != null && existed.Contains(id)) { if (mainBehind?.Contains(id) == true) behind.Add(id); }
                else if (nextKnownBehind) behind.Add(id);
            }
            mainBehind ??= behind;
            // Walk the live order again from its start: what is behind is passed over silently.
            frame.Passed = behind;
            frame.Start = null; frame.After = null; frame.AfterIndex = -1;
        }
    }

    /// <summary>
    /// A flow made in the middle of a repetition (0.20.4: the first condition or called group was added while the run
    /// was paused): the steps in <paramref name="passed"/> (completed, or behind the run) are passed over; the walk
    /// starts at the first other step, so the new condition counts in this repetition.
    /// </summary>
    public void StartAfter(IEnumerable<string> passed)
    {
        var main = _frames[0];
        main.Passed = new HashSet<string>(passed, StringComparer.OrdinalIgnoreCase);
        main.Start = null; main.After = null; main.AfterIndex = -1;
    }

    /// <summary>
    /// Steps left the plan during the run (the Studio deletes steps while it runs). <paramref name="planBefore"/> is the
    /// plan just before. Every position that named a removed step moves to the nearest earlier step that is still planned
    /// (or to the start of its sequence when none is), so the walk continues right after where it was: never at a shifted
    /// index (which skipped or repeated steps), never again from the beginning.
    /// </summary>
    public void Rebase(IReadOnlyList<WorkflowStep> planBefore)
    {
        foreach (var frame in _frames)
        {
            var before = frame.Group == null ? planBefore : planBefore.Where(s => Key(s.GroupId) == frame.Group).ToList();
            var now = Sequence(frame);
            bool Removed(string? id) => id != null && IndexOf(now, id) < 0 && IndexOf(before, id) >= 0;
            string? Survivor(string id)
            {
                for (var k = IndexOf(before, id) - 1; k >= 0; k--) if (IndexOf(now, before[k].Id) >= 0) return before[k].Id;
                return null;
            }
            // The step about to run (or a jump's target) was removed: continue after the step that preceded it.
            if (Removed(frame.Start)) { frame.After = Survivor(frame.Start!); frame.Start = null; }
            else if (Removed(frame.After)) frame.After = Survivor(frame.After!);
            if (frame.After == null || IndexOf(now, frame.After) >= 0) frame.AfterIndex = IndexOf(now, frame.After);
        }
    }

    /// <summary>The steps that would run from here if no further condition changed the course (for previews and reports).</summary>
    public List<WorkflowStep> Upcoming()
    {
        var result = new List<WorkflowStep>();
        if (_stopped) return result;
        var frames = _frames.Select(f => f.Copy()).ToList();
        var skip = new HashSet<string>(_skip, StringComparer.OrdinalIgnoreCase);
        var limit = _plan().Count * 2 + 4;
        while (result.Count < limit && Walk(frames, skip, commit: false) is { } step)
        {
            result.Add(step);
            var frame = frames[^1];
            var sequence = Sequence(frame);
            frame.After = step.Id; frame.AfterIndex = IndexOf(sequence, step.Id); frame.Start = null;
            if (frame.Group == null) frame.Inside = IsOnCall(step) ? Key(step.GroupId) : null;
        }
        return result;
    }

    /// <summary>
    /// Applies a branch action chosen by <paramref name="source"/> (a condition or change step that has completed).
    /// Returns a short description for the run log.
    /// </summary>
    public string Apply(BranchAction action, WorkflowStep source)
    {
        switch (action.Type)
        {
            case "next" or "": return "continue with the next step";
            case "stop":
                _stopped = true; StopReason = action.Message;
                return "stop the workflow successfully" + (action.Message.Length > 0 ? ": " + action.Message : "");
            case "fail":
                throw new ConditionException(action.Message.Length > 0 ? "The workflow failed by a condition: " + action.Message : "The workflow failed by a condition.");
            case "skipNext":
            {
                var upcoming = Upcoming().Take(Math.Clamp(action.Count, 1, 1000)).ToList();
                foreach (var step in upcoming) _skip.Add(step.Id);
                return upcoming.Count == 0 ? "skip the next step (none remained)" : "skip " + string.Join(", ", upcoming.Select(Name));
            }
            case "skipSteps":
            {
                var plan = _plan();
                var names = new List<string>();
                foreach (var id in action.Targets)
                {
                    var step = plan.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
                    if (step == null) continue;   // disabled or not chosen this run: nothing to skip
                    _skip.Add(step.Id); names.Add(Name(step));
                }
                return names.Count == 0 ? "skip steps (none of them run this time)" : "skip " + string.Join(", ", names);
            }
            case "skipGroup":
            {
                var group = Group(action.Target);
                var members = _plan().Where(s => Key(s.GroupId) == Key(group.Id)).ToList();
                foreach (var step in members) _skip.Add(step.Id);
                return $"skip group '{group.Name}' ({members.Count} step{(members.Count == 1 ? "" : "s")})";
            }
            case "runGroup":
            {
                var group = Group(action.Target);
                if (_frames.Count > MaximumCallDepth)
                    throw new FlowLimitException($"Groups called each other more than {MaximumCallDepth} levels deep (from '{source.Label}'). The run was stopped to prevent an endless loop.");
                var members = _plan().Count(s => Key(s.GroupId) == Key(group.Id));
                if (members == 0) return $"run group '{group.Name}': it has no enabled steps in this run, so nothing ran";
                _frames.Add(new Frame { Group = Key(group.Id) });
                return $"run group '{group.Name}' ({members} step{(members == 1 ? "" : "s")}), then continue after '{source.Label}'";
            }
            case "goToGroup":
            {
                var group = Group(action.Target);
                var first = _plan().FirstOrDefault(s => Key(s.GroupId) == Key(group.Id))
                    ?? throw new ConditionException($"The condition '{source.Label}' jumps to group '{group.Name}', which has no enabled steps in this run.");
                return Jump(first, source, $"continue from group '{group.Name}'");
            }
            case "goToStep":
            {
                var target = _plan().FirstOrDefault(s => string.Equals(s.Id, action.Target, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ConditionException($"The condition '{source.Label}' jumps to a step that is disabled, deleted or not chosen in this run.");
                return Jump(target, source, $"go to step '{target.Label}'");
            }
            default: throw new ConditionException($"Unknown branch action '{action.Type}'.");
        }
    }

    private string Jump(WorkflowStep target, WorkflowStep source, string description)
    {
        var main = _frames[0];
        var plan = _plan();
        var targetIndex = IndexOf(plan, target.Id);
        // Where the run is in the main sequence: the source itself, or the call that led into the source's group.
        var currentIndex = Math.Max(IndexOf(plan, source.Id), main.After == null ? -1 : IndexOf(plan, main.After));
        if (targetIndex <= currentIndex)
        {
            var count = _loops[source.Id] = _loops.GetValueOrDefault(source.Id) + 1;
            var limit = source.Condition?.MaxIterations ?? 10;
            if (count > limit)
                throw new FlowLimitException($"The condition '{source.Label}' jumped back {limit} times (its loop limit). The run was stopped to prevent an endless loop.");
            description += $" (loop {count} of at most {limit})";
            var again = plan.Skip(targetIndex).Select(s => s.Id).ToArray();
            _ranInCall.ExceptWith(again);
            Reentered?.Invoke(again);
        }
        _frames = new() { main };
        // A backward jump (a loop) runs what follows its target again, by position. A forward jump keeps the steps passed by
        // identity after paused edits (0.20.5: before, a completed step moved below the target ran again), except its target.
        if (targetIndex <= currentIndex) main.Passed = new(StringComparer.OrdinalIgnoreCase);
        else main.Passed.Remove(target.Id);
        main.Start = target.Id; main.Inside = IsOnCall(target) ? Key(target.GroupId) : null;
        // A jump cancels pending skips of the steps it now runs again.
        foreach (var step in plan.Skip(targetIndex)) _skip.Remove(step.Id);
        return description;
    }

    private StepGroup Group(string id) => _workflow.Groups.FirstOrDefault(g => Key(g.Id) == Key(id))
        ?? throw new ConditionException("A condition names a step group that no longer exists. Edit the condition and choose another group.");
    private static string Name(WorkflowStep step) => "'" + step.Label + "'";
}
