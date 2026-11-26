using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed partial class BrowserAutomation
{
    private void RestoreReplayWindow()
    {
        var window = System.Windows.Window.GetWindow(_browser);
        if (window == null) return;
        if (window.WindowState == System.Windows.WindowState.Minimized)
            window.WindowState = System.Windows.WindowState.Normal;
        window.Show();
        window.Activate();
        _browser.Focus();
    }
    private Workflow? _insertionWorkflow;
    private readonly HashSet<string> _completedIterationSteps = new();
    private Dictionary<string, string> _iterationNestChoices = new();
    /// <summary>The live run's steps still to run in this repetition (never a step deleted during the run).</summary>
    private WorkflowStep[] PendingSteps(Workflow workflow, IReadOnlyDictionary<string, string> choices) =>
        _liveRun is { } queue && ReferenceEquals(queue.Workflow, workflow) ? queue.Pending()
            : LiveRunQueue.PlanIn(workflow, choices, null).Where(s => !_completedIterationSteps.Contains(s.Id)).ToArray();
    public WorkflowStep? InsertionBefore { get; private set; }
    public bool PauseRequested { get; private set; }
    public bool IsInserting { get; private set; }
    /// <summary>
    /// Paused between two steps: recording a step here can start. From 0.20.6 also after the last step (the run waits
    /// at its end boundary before finishing), so a step can be recorded after the last one.
    /// </summary>
    public bool CanInsertRecording => IsRunning && IsPaused && (_atBoundary || _repair != null && InsertionBefore != null);
    private bool _atBoundary;
    /// <summary>
    /// "Record a step here" (0.20.6): the step new actions go in after, by stable identity: the step that ran last when
    /// the run paused at this boundary (or the step recorded last). Null before any step ran (then in front of the next).
    /// </summary>
    public WorkflowStep? InsertionAnchor { get; private set; }
    // The recording chain: each recorded action goes right after the previous one, so they keep their recording order.
    private string? _insertAfterId;
    private bool _anchoredInsertion;
    /// <summary>The step the action recorded last was placed after (null: in front of <see cref="InsertionBefore"/>).</summary>
    public string? RecordedAfterId { get; private set; }

    /// <summary>Where a recorded action goes in the run's list (BrowserAutomation.Record): after the anchor chain, else
    /// in front of the next step, else at the end. Then it is the anchor for the next action.</summary>
    private void PlaceRecordedStep(WorkflowStep step)
    {
        var steps = _insertionWorkflow!.Steps;
        RecordedAfterId = _anchoredInsertion ? _insertAfterId : null;
        steps.Insert(LiveRunQueue.InsertionIndex(steps, RecordedAfterId, InsertionBefore), step);
        if (_liveRun != null && ReferenceEquals(_liveRun.Workflow, _insertionWorkflow)) _liveRun.NoteRecorded(step);
        else _completedIterationSteps.Add(step.Id);
        if (_anchoredInsertion) { _insertAfterId = step.Id; InsertionAnchor = step; }
    }

    // Finish the current atomic action before handing the browser to the user.
    public void RequestPauseForInsertion()
    {
        if (!IsRunning) return;
        PauseRequested = true;
        Log?.Invoke("Pause requested. The current action will finish before browser recording is available.");
    }

    /// <param name="next">The step that runs next; null at the end of the repetition (0.20.6: a pause there is a boundary too).</param>
    private async Task WaitAtStepBoundaryAsync(Workflow workflow, WorkflowStep? next, CancellationToken token)
    {
        _insertionWorkflow = workflow;
        InsertionBefore = next;
        _atBoundary = true;
        try
        {
            if (PauseRequested) { PauseRequested = false; Pause(); }
            await WaitWhilePausedAsync(token);
        }
        finally { _atBoundary = false; InsertionBefore = null; _insertionWorkflow = null; _anchoredInsertion = false; _insertAfterId = null; InsertionAnchor = null; }
    }

    public async Task BeginInsertionAsync()
    {
        // A run paused for repair owns its recording: "Record here" acknowledges the warning.
        if (_repair != null) { if (_repair.Phase == RepairPhase.AwaitingAcknowledgement) AcknowledgeRepair(); return; }
        if (!CanInsertRecording || IsRecording) throw new InvalidOperationException("Wait for replay to pause between steps first.");
        InsertionBefore = _liveRun?.Peek() ?? PendingSteps(_insertionWorkflow!, _iterationNestChoices).FirstOrDefault();
        // 0.20.6: after the anchor (the step that ran last, or the step recorded last at this boundary), in recording
        // order; before, every action went in front of the next step, so it could land in the next step's group or,
        // after the last step, nowhere ("No upcoming steps remain").
        if (!_anchoredInsertion || _insertAfterId == null || !_insertionWorkflow!.Steps.Any(s => s.Id == _insertAfterId))
        {
            InsertionAnchor = _liveRun?.LastDone;
            _insertAfterId = InsertionAnchor?.Id;
        }
        _anchoredInsertion = true;
        IsInserting = true;
        try { await StartRecordingAsync(); }
        catch { IsInserting = false; throw; }
        Log?.Invoke(InsertionAnchor != null
            ? $"Recording a step here: each action goes in right after '{LiveRunQueue.Name(InsertionAnchor)}', in the order you perform it. These actions are not repeated in this run."
            : "Recording a step here: the actions go in before the next step. These actions are not repeated in this run.");
    }

    /// <summary>
    /// Stops recording a step here. From 0.20.6 the run stays paused at the same boundary, so the new steps can be reviewed
    /// (and edited) before Resume; before, it resumed at once. <paramref name="resume"/>: continue at once (older callers).
    /// </summary>
    public async Task FinishInsertionAsync(bool resume = false)
    {
        // The repair session stops the recording and resumes at the right step itself.
        if (_repair != null) { ResumeRepairNow(); return; }
        if (!IsInserting) return;
        await StopRecordingAsync();
        IsInserting = false;
        PauseChanged?.Invoke(IsPaused);   // the controls follow: paused, no longer recording
        if (resume) Resume();
    }
}
