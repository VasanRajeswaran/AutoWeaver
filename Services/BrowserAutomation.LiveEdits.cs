using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Deleting steps while a Studio run is going (0.20.0). The queue itself is <see cref="LiveRunQueue"/>.</summary>
public sealed partial class BrowserAutomation
{
    private LiveRunQueue? _liveRun;
    /// <summary>The running workflow's execution queue; null when no run is going.</summary>
    public LiveRunQueue? LiveRun => _liveRun;
    /// <summary>The most recent run's queue, kept after the run for its execution record (checks and diagnostics).</summary>
    public LiveRunQueue? LastRunQueue { get; private set; }

    /// <summary>
    /// Deletes steps from the running workflow now, on the UI thread, between or during steps. The step that is executing
    /// is kept (and named in the result); every other one leaves the run at once and never starts. With no run going yet
    /// (the run is preparing its connection), the steps leave <paramref name="runWorkflow"/> before the first step.
    /// </summary>
    public StepDeletion DeleteStepsDuringRun(IReadOnlyCollection<WorkflowStep> steps, Workflow? runWorkflow)
    {
        if (!IsRunning || _liveRun is not { } queue || runWorkflow != null && !ReferenceEquals(queue.Workflow, runWorkflow))
            return runWorkflow == null ? StepDeletion.None : new LiveRunQueue(runWorkflow).Delete(steps);
        // 0.20.6: the running step is no longer refused: it finishes as it started (never interrupted, never repeated)
        // and is deleted then (RunningStepDeletionDue; the Studio removes it through this same path).
        var result = queue.Delete(steps, deferRunning: true);
        if (result.DeferredRunning) HookDeferredDeletion(queue);
        if (result.Deleted.Count == 0) return result;
        var gone = result.Deleted.ToHashSet();
        // Anchors that named a deleted step move to the step that now runs next (recording is inserted in front of it).
        if (InsertionBefore != null && gone.Contains(InsertionBefore)) InsertionBefore = queue.Peek();
        if (_repair is { } session && gone.Contains(session.Position) && queue.Peek() is { } next)
        {
            session.Position = next;
            if (InsertionBefore == null || gone.Contains(InsertionBefore)) InsertionBefore = next;
            if (session.Phase == RepairPhase.AwaitingAcknowledgement) RepairChanged?.Invoke(new RepairStatus(session.Phase, session.Position, session.Reason));
        }
        return result;
    }
}
