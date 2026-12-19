using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>What one step of a run has really done (runtime only: never saved in the workflow file).</summary>
public enum StepRunState { Pending, Running, Completed, Failed, Skipped, Cancelled }

/// <summary>One entry of a run's execution record. It outlives the step: a step deleted later keeps its entries.</summary>
public sealed record StepRunEvent(int Iteration, string StepId, int Number, string Label, string Kind, StepRunState State, DateTimeOffset At, string Note = "");

/// <summary>A step deleted while the run was going: where it was, and what it had done in that repetition.</summary>
public sealed record DeletedRunStep(WorkflowStep Step, int Number, StepRunState LastState, int Iteration)
{
    internal string? RecipeRevision { get; init; }
}

/// <summary>The result of deleting steps while a workflow runs.</summary>
public sealed record StepDeletion(IReadOnlyList<WorkflowStep> Deleted, WorkflowStep? KeptRunning, string? Refusal, bool DeferredRunning = false)
{
    public static readonly StepDeletion None = new([], null, null);
    public string Message
    {
        get
        {
            if (Refusal != null) return Refusal;
            var kept = KeptRunning == null ? "" : DeferredRunning
                ? $"'{LiveRunQueue.Name(KeptRunning)}' is running now: it is deleted as soon as it has finished (its action is never interrupted or repeated)."
                : $"'{LiveRunQueue.Name(KeptRunning)}' is running now, so it was not deleted. It can be deleted as soon as it has finished.";
            if (Deleted.Count == 0) return kept.Length > 0 ? kept : "Nothing was deleted.";
            var what = Deleted.Count == 1 ? $"Deleted '{LiveRunQueue.Name(Deleted[0])}'" : $"Deleted {Deleted.Count} steps";
            return what + " during the run: " + (Deleted.Count == 1 ? "it does" : "they do") + " not run again in this run." + (kept.Length > 0 ? " " + kept : "");
        }
    }
}

/// <summary>
/// The Studio's execution queue for one run (live step editing, 0.20.0). The run never works from a copy of the step
/// list: every next step is chosen from the LIVE list at the step boundary, by stable step ID, so steps deleted, added or
/// moved while the run goes take effect at once. Rules:
/// <list type="bullet">
/// <item>Only the step that is executing now (<see cref="Running"/>) is protected; any other step can be deleted, alone or
/// several at a time: completed ones, future ones, one that failed, in any repetition.</item>
/// <item>A deleted step never starts again in this run: not later in this repetition, not in a later repetition, not after
/// a retry, a repair or a condition loop. <see cref="TryStart"/> checks this again right before a chosen step acts, so a
/// step deleted after it was chosen (while the run waited at the boundary) is never started.</item>
/// <item>Deletions that would leave a condition pointing at nothing (it jumps to the step, skips it, or uses a group that
/// would be left empty) are refused as a whole with a clear message: the run never meets a dangling branch.</item>
/// <item>Positions in the condition flow that named a deleted step move to the nearest earlier step that remains
/// (<see cref="WorkflowFlow.Rebase"/>): the walk continues where it was, never at a shifted index.</item>
/// <item>What ran stays in <see cref="History"/> and <see cref="DeletedDuringRun"/> after its step is deleted.</item>
/// </list>
/// Every member takes one lock, so an edit is applied atomically between the runner's steps. In the Studio both run on
/// the UI thread; the lock keeps that true for any caller on another thread.
/// </summary>
public sealed class LiveRunQueue
{
    public const int HistoryLimit = 5000;
    private readonly object _gate = new();
    private HashSet<string> _deleted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _recipeDeletions = new(StringComparer.Ordinal);

    private string? _recipeRevision;
    private void SelectDeletionHistory(string revision)
    {
        _recipeRevision = revision;
        if (!_recipeDeletions.TryGetValue(revision, out var deleted))
            _recipeDeletions.Add(revision, deleted = _recipeDeletions.Count == 0 ? _deleted : new(StringComparer.OrdinalIgnoreCase));
        _deleted = deleted;
    }
    private readonly Dictionary<string, StepRunState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<StepRunEvent> _history = new();
    private readonly List<DeletedRunStep> _deletedSteps = new();
    private Dictionary<string, string> _choices = new();
    // Steps behind the run in this repetition without having run in it (0.20.4): added, enabled or moved in front of a
    // step that had already run, while the run was paused. Never run in this repetition, like completed steps.
    private readonly HashSet<string> _behind = new(StringComparer.OrdinalIgnoreCase);
    // Steps this queue finished (Completed or Skipped) in this repetition (0.20.5). A step in Completed that is not here was
    // recorded into the repetition by the runner (Insert recording, a repair): it counts as done and the flow passes over it.
    private readonly HashSet<string> _finished = new(StringComparer.OrdinalIgnoreCase);
    // The running step the person deleted (0.20.6): it finishes as it started, then leaves the run (DeletionDue).
    private readonly HashSet<string> _deleteWhenFinished = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="workflow">The run's own step list (the live one the runner reads).</param>
    /// <param name="completed">This repetition's completed step IDs (shared with the runner's insertion and repair code).</param>
    public LiveRunQueue(Workflow workflow, HashSet<string>? completed = null) { Workflow = workflow; Completed = completed ?? new(); }

    public Workflow Workflow { get; }
    /// <summary>Steps finished in this repetition (completed, or skipped as done).</summary>
    public HashSet<string> Completed { get; }
    /// <summary>The condition flow of this repetition, when the workflow uses conditions or called groups.</summary>
    public WorkflowFlow? Flow { get; private set; }
    /// <summary>The step that is executing now: the only one that cannot be deleted.</summary>
    public WorkflowStep? Running { get { lock (_gate) return _running; } }
    private WorkflowStep? _running;
    public int Iteration { get; private set; }
    public int HistoryCount { get; private set; }

    public IReadOnlyList<StepRunEvent> History { get { lock (_gate) return _history.ToArray(); } }
    public IReadOnlyList<DeletedRunStep> DeletedDuringRun { get { lock (_gate) return _deletedSteps.ToArray(); } }
    public bool IsDeleted(string id) { lock (_gate) return _deleted.Contains(id); }
    public StepRunState StateOf(WorkflowStep step) { lock (_gate) return _states.GetValueOrDefault(step.Id, StepRunState.Pending); }

    internal static string Name(WorkflowStep step) => step.Sensitive ? "Sensitive field" : step.Label.Length > 60 ? step.Label[..57] + "…" : step.Label;

    /// <summary>A new repetition: nothing completed yet. Returns its (empty) nest choices, which the runner fills.</summary>
    public Dictionary<string, string> BeginIteration(int iteration) => BeginIteration(iteration, null);

    internal Dictionary<string, string> BeginIteration(int iteration, Recipes.RecipeRecoveryCoordinator? recipes)
    {
        lock (_gate)
        {
            Iteration = iteration; Completed.Clear(); _states.Clear(); _behind.Clear(); _finished.Clear(); Flow = null; _running = null; _afterLateFlowStep = null; _lastDone = null;
            if (recipes != null) SelectDeletionHistory(recipes.Current.RevisionId);
            return _choices = recipes?.CurrentPlan.Choices ?? new Dictionary<string, string>();
        }
    }

    /// <summary>This repetition follows the condition flow (made once the nest choices are known).</summary>
    public WorkflowFlow UseFlow() { lock (_gate) { _afterLateFlowStep = null; return Flow = Track(new WorkflowFlow(Workflow, Plan)); } }

    /// <summary>
    /// A backward jump runs steps again (0.20.5): they no longer count as done in this repetition. Before, nothing in the
    /// Studio listened, so after a loop the repetition's completed steps still held the steps about to run again: a repair
    /// in the loop's next pass found "no upcoming steps" and the run failed instead of pausing, and the repair's position
    /// and the steps it switched off were wrong.
    /// </summary>
    private WorkflowFlow Track(WorkflowFlow flow)
    {
        flow.Reentered += ids =>
        {
            lock (_gate) foreach (var id in ids) { Completed.Remove(id); _finished.Remove(id); _behind.Remove(id); }
        };
        return flow;
    }

    /// <summary>Recorded into this repetition by the runner (inserted while paused, recorded by a repair): done, never run by the walk.</summary>
    private bool Recorded(WorkflowStep step) => Completed.Contains(step.Id) && !_finished.Contains(step.Id) && !ReferenceEquals(step, _running);

    /// <summary>What the flow would run from here, without the steps recorded into this repetition.</summary>
    private List<WorkflowStep> FlowUpcoming() => Flow!.Upcoming().Where(s => !Recorded(s)).ToList();

    private Action<WorkflowStep>? _afterLateFlowStep;

    // The editor keeps the execution history after replay. Its flow and
    // callbacks still reference the run's options, reports and recipe catalog.
    internal void EndExecution()
    {
        lock (_gate)
        {
            Flow = null;
            _afterLateFlowStep = null;
            DeletionDue = null;
            _running = null;
            _lastDone = null;
        }
    }

    /// <summary>
    /// The first condition or called group was added while the run was paused (0.20.4). Before, it took effect only from
    /// the next repetition. Now the flow is made at once, positioned after this repetition's progress: the completed
    /// steps, the steps behind the run and the step in the middle of running are passed over, everything else is walked
    /// in the live order, so the new condition counts in this repetition and nothing is repeated or skipped.
    /// The runner set up its own flow handling when the repetition began (it had none), so this flow carries its own:
    /// <paramref name="skipped"/> for steps it passes over, and <paramref name="afterStep"/> after every step that finished
    /// (Completed or Skipped), where the runner applies the step's branch. Both are called outside the queue's lock.
    /// </summary>
    public WorkflowFlow StartFlowNow(Action<WorkflowStep, string>? skipped = null, Action<WorkflowStep>? afterStep = null)
    {
        lock (_gate)
        {
            if (Flow != null) return Flow;
            var flow = Track(new WorkflowFlow(Workflow, Plan));
            if (skipped != null) flow.Skipped += skipped;
            flow.StartAfter(Completed.Concat(_behind).Concat(_running == null ? [] : [_running.Id]));
            _afterLateFlowStep = afterStep;
            return Flow = flow;
        }
    }

    /// <summary>A randomized nest made while paused (0.20.1) has no member chosen for this repetition, so all of its steps
    /// would sit it out silently: its member is chosen now (the nests already chosen keep their choice and their counters).</summary>
    public List<(StepNest Nest, WorkflowStep Pick, IReadOnlyList<WorkflowStep> Members)> ChooseNestsMadeWhilePaused(StepNests.Chooser? choose = null)
    {
        var made = new List<(StepNest, WorkflowStep, IReadOnlyList<WorkflowStep>)>();
        lock (_gate)
        {
            var choices = _choices;
            StepNests.Plan(Workflow, Workflow.Steps.Where(s => s.Enabled).ToArray(),
                choose: (w, nest, count) => choices.ContainsKey(nest.Id) ? 0 : (choose ?? StepNests.DefaultChooser)(w, nest, count),
                chosen: (nest, pick, members) =>
                {
                    if (choices.ContainsKey(nest.Id)) return;
                    choices[nest.Id] = pick.Id;
                    foreach (var member in members) if (!ReferenceEquals(member, pick)) Set(member, StepRunState.Skipped, "Not chosen this run.");
                    made.Add((nest, pick, members));
                });
        }
        return made;
    }

    /// <summary>
    /// On resume after paused edits (0.20.1; by identity from 0.20.4). <paramref name="planAtPause"/> is the plan when the
    /// run paused. Steps disabled, deleted, added, enabled or moved meanwhile count from now on, by these rules:
    /// <list type="bullet">
    /// <item>a step that ran in this repetition never runs again in it, wherever it was moved;</item>
    /// <item>a step that had not run yet always runs, wherever it was moved (unless a condition skips it);</item>
    /// <item>a new step (added or enabled) runs when it was placed in front of a step that has not run yet, or at the end;
    /// placed in front of a step that already ran, it is behind the run and waits for the next repetition.</item>
    /// </list>
    /// Groups that run only when called are read again. The same rules hold with and without conditions.
    /// </summary>
    /// <param name="groupsAtPause">Each planned step's group when the run paused (0.20.5; see <see cref="GroupsOf"/>).</param>
    public void ApplyPausedEdits(IReadOnlyList<WorkflowStep>? planAtPause, IReadOnlyDictionary<string, string>? groupsAtPause = null)
    {
        lock (_gate)
        {
            if (Flow != null)
            {
                Flow.RefreshGroups();
                if (planAtPause != null) Flow.ResumeAfterEdits(planAtPause, _running?.Id, Completed, groupsAtPause ?? GroupsOf(planAtPause));
                return;
            }
            if (planAtPause == null) return;
            var known = planAtPause.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var now = Plan();
            var nextKnownDone = false;
            for (var k = now.Count - 1; k >= 0; k--)
            {
                var step = now[k];
                if (known.Contains(step.Id)) nextKnownDone = Completed.Contains(step.Id) || _behind.Contains(step.Id) || ReferenceEquals(step, _running);
                else if (nextKnownDone && !Completed.Contains(step.Id)) _behind.Add(step.Id);
            }
        }
    }

    /// <summary>Each step's group now: taken with the plan when the run pauses, because the editor changes a step's group on
    /// the run's own step object at once, while the step order counts only from Resume.</summary>
    public static Dictionary<string, string> GroupsOf(IEnumerable<WorkflowStep> steps)
    {
        var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in steps) groups[step.Id] = step.GroupId;
        return groups;
    }

    /// <summary>Behind the run in this repetition without having run in it (placed in front of a step that already ran).</summary>
    public bool IsBehind(WorkflowStep step) { lock (_gate) return _behind.Contains(step.Id); }
    internal Dictionary<string, string> ChoicesForRecipe => _choices;

    internal void ContinueRecipe(Recipes.RecipeContinuation continuation, Recipes.RecipeRecoveryCoordinator.NestPlan plan)
    {
        lock (_gate)
        {
            if (_running != null) throw new InvalidOperationException("A recipe switch requires a completed action boundary.");
            continuation.Version.Recording.ApplyTo(Workflow);
            SelectDeletionHistory(continuation.Version.RevisionId);
            _choices = plan.Choices;
            _states.Clear(); Completed.Clear(); _finished.Clear(); _behind.Clear();
            _lastDone = null; Flow = null; _afterLateFlowStep = null;
            var resume = Workflow.Steps[continuation.Index];
            // A nest is a single plan slot. Its selected member may precede the
            // interrupted member in raw order and must not be marked behind.
            foreach (var step in Workflow.Steps.Take(continuation.Index))
                if (resume.NestId.Length == 0 || step.NestId != resume.NestId) _behind.Add(step.Id);
            StepNests.Plan(Workflow, Workflow.Steps, retained: _choices, chosen: (nest, pick, members) =>
            {
                if (nest.ChooseAvailable) return;
                foreach (var other in members)
                    if (other != pick) other.Status = "Not chosen this run";
            });
        }
    }

    /// <summary>The steps this repetition runs, in their live order: enabled, the chosen member of each nest, never a deleted step.</summary>
    public IReadOnlyList<WorkflowStep> Plan()
    {
        lock (_gate) return PlanIn(Workflow, _choices, _deleted);
    }

    /// <summary>The steps still to run in this repetition, in order. Without conditions: the planned steps not finished yet
    /// (the pending-step loop); steps behind the run (see <see cref="ApplyPausedEdits"/>) wait for the next repetition.
    /// With conditions (0.20.5): what the flow runs from here, so a repair watches for and switches off the steps the run
    /// would really reach, never a step of a group that is not called or one a condition skips.</summary>
    public WorkflowStep[] Pending()
    {
        lock (_gate)
            return Flow != null ? FlowUpcoming().ToArray() : Plan().Where(s => !Completed.Contains(s.Id) && !_behind.Contains(s.Id)).ToArray();
    }

    internal static List<WorkflowStep> PlanIn(Workflow workflow, IReadOnlyDictionary<string, string> choices, ISet<string>? deleted) =>
        StepNests.Slots(workflow, workflow.Steps).SelectMany(slot => slot.Nest == null ? slot.Steps
                : slot.Steps.Where(s => choices.TryGetValue(slot.Nest.Id, out var id) && s.Id == id))
            .Where(s => deleted == null || !deleted.Contains(s.Id)).ToList();

    /// <summary>The step to run next, chosen from the live list now. Null when nothing is left: the repetition is complete.</summary>
    public WorkflowStep? Next()
    {
        lock (_gate)
        {
            if (Flow == null) return Pending().FirstOrDefault();
            for (var passed = 0; ; passed++)
            {
                var step = Flow.Next();
                // The flow walks Plan(), which never contains a deleted step; this only fails closed should that change.
                if (step != null && _deleted.Contains(step.Id)) throw new InvalidOperationException($"A deleted step ('{Name(step)}') was scheduled. The run was stopped.");
                if (step == null || !Recorded(step)) return step;
                // Recorded into this repetition (0.20.5): before, the flow ran it again after "Finish insertion" (it was
                // new to the walk) and after a repair of a step whose action was done (the walk continued after that step).
                if (passed > Workflow.Steps.Count) throw new InvalidOperationException("The run could not find its next step. The run was stopped.");
                Flow.PassOver(step);
            }
        }
    }

    /// <summary>The step that would run next, without moving the flow (for anchors such as "insert before").</summary>
    public WorkflowStep? Peek() { lock (_gate) return Pending().FirstOrDefault(); }

    /// <summary>The steps after the next one, as far as known now (look-ahead hints and progress only; never executed from here).</summary>
    public List<WorkflowStep> AfterNext() { lock (_gate) return Pending().Skip(1).ToList(); }

    /// <summary>
    /// The last check before a chosen step acts. False when it was deleted (or left this repetition's plan) after it was
    /// chosen: the runner chooses again. Otherwise the step is Running and protected from deletion until <see cref="Finish"/>.
    /// </summary>
    public bool TryStart(WorkflowStep step)
    {
        lock (_gate)
        {
            if (_running != null && !ReferenceEquals(_running, step))
                throw new InvalidOperationException($"'{Name(step)}' cannot start while '{Name(_running)}' is still running.");
            if (_deleted.Contains(step.Id) || !Plan().Contains(step)) return false;
            _running = step;
            Set(step, StepRunState.Running);
            return true;
        }
    }

    internal void SelectAvailableMember(WorkflowStep placeholder, WorkflowStep selected)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_running, placeholder) || !Workflow.Steps.Contains(selected) || !selected.Enabled || _deleted.Contains(selected.Id)
                || !string.Equals(placeholder.NestId, selected.NestId, StringComparison.OrdinalIgnoreCase))
                throw new TargetUnavailableException("The available nest changed while its options were being checked. No action was performed.");
            _choices[placeholder.NestId] = selected.Id;
            foreach (var other in Workflow.Steps.Where(s => s.Enabled && s != selected && string.Equals(s.NestId, selected.NestId, StringComparison.OrdinalIgnoreCase)))
                Set(other, StepRunState.Skipped, "Not chosen by available-option selection.");
            _running = selected; Set(selected, StepRunState.Running);
        }
    }

    /// <summary>
    /// The step has finished. Completed and Skipped count as done (the walk continues after it); Failed and Cancelled do
    /// not. The step can be deleted from now on. A flow limit reached here propagates (the run stops, as before).
    /// </summary>
    public void Finish(WorkflowStep step, StepRunState state, string note = "")
    {
        Action<WorkflowStep>? after = null;
        var due = false;
        try
        {
            lock (_gate)
            {
                if (ReferenceEquals(_running, step)) _running = null;
                due = _deleteWhenFinished.Remove(step.Id);
                Set(step, state, note);
                if (state is not (StepRunState.Completed or StepRunState.Skipped)) return;
                Completed.Add(step.Id);
                _finished.Add(step.Id);
                _lastDone = step;
                Flow?.Complete(step);
                after = _afterLateFlowStep;
            }
            after?.Invoke(step);
        }
        finally { if (due) DeletionDue?.Invoke(step); }
    }

    /// <summary>
    /// A running step the person deleted has finished (0.20.6; any result). Raised outside the lock; the Studio deletes it
    /// now through its normal delete path (the same checks, and the repair's position moves on when it failed).
    /// </summary>
    public event Action<WorkflowStep>? DeletionDue;

    /// <summary>The running step is deleted as soon as it finishes (see <see cref="Delete(IEnumerable{WorkflowStep}, bool)"/>).</summary>
    public bool DeletesWhenFinished(WorkflowStep step) { lock (_gate) return _deleteWhenFinished.Contains(step.Id); }

    private WorkflowStep? _lastDone;
    /// <summary>
    /// The anchor for "record a step here" (0.20.6): the step that finished last in this repetition, or the step recorded
    /// last into it (<see cref="NoteRecorded"/>). Null before anything finished. New actions go in right after it.
    /// </summary>
    public WorkflowStep? LastDone { get { lock (_gate) return _lastDone != null && Workflow.Steps.Contains(_lastDone) ? _lastDone : null; } }

    /// <summary>A step recorded into this repetition at the anchor (Insert recording): done, and the anchor for the next one.</summary>
    public void NoteRecorded(WorkflowStep step) { lock (_gate) { Completed.Add(step.Id); _lastDone = step; } }

    /// <summary>
    /// Where a recorded step goes (0.20.6): right after <paramref name="afterId"/> (the anchor, then each step recorded
    /// after it, so actions keep their recording order), found by identity in <paramref name="steps"/>. When the anchor
    /// is gone (deleted while recording), in front of <paramref name="before"/>; else at the end.
    /// </summary>
    public static int InsertionIndex(IList<WorkflowStep> steps, string? afterId, WorkflowStep? before)
    {
        if (afterId != null)
            for (var i = 0; i < steps.Count; i++)
                if (string.Equals(steps[i].Id, afterId, StringComparison.OrdinalIgnoreCase)) return i + 1;
        var at = before == null ? -1 : steps.ToList().FindIndex(s => string.Equals(s.Id, before.Id, StringComparison.OrdinalIgnoreCase));
        // A selected nest member executes at the first enabled member's position, not at its own row.
        // Repairs must precede that execution slot so the next run performs the fix before the choice.
        // Resolve by ID as the editor and runner may hold different instances of the same step.
        if (at >= 0 && before!.NestId.Length > 0)
            for (var i = 0; i < at; i++)
                if (steps[i].Enabled && string.Equals(steps[i].NestId, before.NestId, StringComparison.OrdinalIgnoreCase)) { at = i; break; }
        return at >= 0 ? at : steps.Count;
    }

    /// <summary>Records a state the runner decided without running the step (a condition skipped it, not chosen in a nest).</summary>
    public void Mark(WorkflowStep step, StepRunState state, string note = "") { lock (_gate) Set(step, state, note); }

    private void Set(WorkflowStep step, StepRunState state, string note = "")
    {
        _states[step.Id] = state;
        Append(step, state, note);
    }

    private void Append(WorkflowStep step, StepRunState state, string note)
    {
        HistoryCount++;
        if (_history.Count < HistoryLimit)
            _history.Add(new(Iteration, step.Id, Workflow.Steps.IndexOf(step) + 1, Name(step), step.Kind, state, DateTimeOffset.UtcNow, note));
    }

    /// <summary>
    /// Deletes steps from the run now (the editor removes them from its own list with the result). The running step is
    /// kept; the others go, unless that would leave a condition pointing at nothing, in which case nothing is deleted.
    /// </summary>
    public StepDeletion Delete(IEnumerable<WorkflowStep> steps) => Delete(steps, deferRunning: false);

    /// <param name="deferRunning">0.20.6 (the Studio): the running step is not refused but deleted as soon as it has
    /// finished (<see cref="DeletionDue"/>); its action is never interrupted and never repeated. A deletion that would break a
    /// condition is still refused as a whole, the running step included.</param>
    public StepDeletion Delete(IEnumerable<WorkflowStep> steps, bool deferRunning)
    {
        lock (_gate)
        {
            var chosen = steps.Distinct().ToList();
            var kept = _running != null && chosen.Contains(_running) ? _running : null;
            var doomed = chosen.Where(s => !ReferenceEquals(s, kept)).ToList();
            if (deferRunning && kept != null && ReferenceConflict(Workflow, chosen) is { } keptRefusal) return new([], kept, keptRefusal);
            if (deferRunning && kept != null) _deleteWhenFinished.Add(kept.Id);
            if (doomed.Count == 0) return new([], kept, null, deferRunning && kept != null);
            if (ReferenceConflict(Workflow, doomed) is { } refusal) { if (kept != null) _deleteWhenFinished.Remove(kept.Id); return new([], kept, refusal); }
            var before = Flow != null ? Plan() : null;
            foreach (var step in doomed)
            {
                // Only steps of this run's list are recorded (and only once): a step outside a "Run from here" run, or
                // one deleted before, is still reported as deleted so the editor removes it, but changes nothing here.
                var number = Workflow.Steps.IndexOf(step) + 1;
                if (number == 0 || _deleted.Contains(step.Id)) continue;
                var last = _states.GetValueOrDefault(step.Id, StepRunState.Pending);
                _deleted.Add(step.Id);
                _deletedSteps.Add(new(step, number, last, Iteration) { RecipeRevision = _recipeRevision });
                // A step deleted before it ran is cancelled. One that already ran keeps its result entries in History
                // untouched (no second entry: History lists what happened, once); DeletedDuringRun notes the deletion.
                if (last == StepRunState.Pending) Set(step, StepRunState.Cancelled, "Deleted from the workflow during the run.");
                Workflow.Steps.Remove(step);
            }
            if (before != null) Flow!.Rebase(before);
            return new(doomed, kept, null, deferRunning && kept != null);
        }
    }

    /// <summary>
    /// Why deleting these steps would break a condition that can still run in this workflow, or null. A condition that is
    /// deleted with them does not count. <paramref name="paused"/>: the run is paused, so the advice is only to change it.
    /// </summary>
    public static string? ReferenceConflict(Workflow workflow, IReadOnlyCollection<WorkflowStep> doomed, bool paused = false)
    {
        var advice = paused ? "Change that condition first." : "Change that condition first (it can be edited while the run goes), or stop the run.";
        static string Key(string? id) => Guid.TryParse(id, out var g) ? g.ToString("N") : id ?? "";
        var gone = doomed.Select(s => Key(s.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var remaining = workflow.Steps.Where(s => !gone.Contains(Key(s.Id))).ToList();
        foreach (var source in remaining.Where(s => s.Enabled))
            foreach (var action in WorkflowLogic.Actions(source))
            {
                var why = action.Type switch
                {
                    "goToStep" when gone.Contains(Key(action.Target)) => (Step: doomed.First(s => Key(s.Id) == Key(action.Target)), Text: "jumps to it"),
                    "skipSteps" when action.Targets.FirstOrDefault(t => gone.Contains(Key(t))) is { } skipped => (Step: doomed.First(s => Key(s.Id) == Key(skipped)), Text: "skips it"),
                    _ => default
                };
                if (why.Step != null)
                    return $"'{Name(why.Step)}' was not deleted: the condition '{Name(source)}' {why.Text}. {advice} Nothing was deleted.";
                if (action.Type is "runGroup" or "skipGroup" or "goToGroup"
                    && workflow.Groups.FirstOrDefault(g => Key(g.Id) == Key(action.Target)) is { } group
                    && workflow.Steps.Any(s => Key(s.GroupId) == Key(group.Id)) && !remaining.Any(s => Key(s.GroupId) == Key(group.Id)))
                    return $"These steps were not deleted: they are all the steps of group '{group.Name}', which the condition '{Name(source)}' uses. {advice} Nothing was deleted.";
            }
        return null;
    }

    /// <summary>One line for the run log: what this run's live edits did.</summary>
    public string? Summary()
    {
        lock (_gate)
        {
            if (_deletedSteps.Count == 0) return null;
            var ran = _deletedSteps.Where(d => d.LastState != StepRunState.Pending).Select(d => "'" + Name(d.Step) + "'").ToList();
            var never = _deletedSteps.Where(d => d.LastState == StepRunState.Pending).Select(d => "'" + Name(d.Step) + "'").ToList();
            return $"Steps deleted during this run: {_deletedSteps.Count}." + (never.Count > 0 ? " Never run after deletion: " + string.Join(", ", never.Take(10)) + (never.Count > 10 ? " …" : "") + "." : "")
                + (ran.Count > 0 ? " Deleted after running (their results stay in this run's record): " + string.Join(", ", ran.Take(10)) + (ran.Count > 10 ? " …" : "") + "." : "");
        }
    }
}
