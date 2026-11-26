using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Pause and Resume for a Background run, with the Studio's semantics (BrowserAutomation.RequestPauseForInsertion and
/// WaitAtStepBoundaryAsync): a pause asked for during a step lets that step finish (an action is never cut in half),
/// and the run then waits before the next step, browser and page kept as they are. Resume continues with that step.
/// Stop (cancellation) ends a paused run at once. A request that arrives after the last step is simply dropped.
/// Every method may be called from any thread.
/// </summary>
public sealed partial class PlaywrightWorkflowRunner : IPausableRun
{
    private readonly object _pauseGate = new();
    private bool _pauseRequested, _paused, _workflowRunActive;
    private TaskCompletionSource? _resumeSignal;

    /// <summary>True while the run waits at a step boundary.</summary>
    public bool IsPaused { get { lock (_pauseGate) return _paused; } }
    /// <summary>A pause was asked for and the current step is finishing first.</summary>
    public bool PauseRequested { get { lock (_pauseGate) return _pauseRequested; } }
    /// <summary>The step the paused run will continue with (null when not paused).</summary>
    public WorkflowStep? PausedBefore { get; private set; }
    /// <summary>Raised (on the run's thread) when the run pauses at a boundary (true) and when it continues (false).</summary>
    public event Action<bool>? PauseChanged;

    /// <summary>
    /// Asks the run to pause before its next step; the step in progress finishes first. False when no workflow run is
    /// in progress (an agent session or an idle runner has no step boundaries to pause at).
    /// </summary>
    public bool RequestPause()
    {
        lock (_pauseGate)
        {
            if (!_workflowRunActive) return false;
            if (_paused || _pauseRequested) return true;
            _pauseRequested = true;
        }
        Log?.Invoke("Pause requested. The current step will finish, then the run waits before the next one.");
        return true;
    }

    /// <summary>Continues a paused run, or withdraws a pause that has not taken effect yet.</summary>
    public void Resume()
    {
        TaskCompletionSource? signal;
        lock (_pauseGate)
        {
            _pauseRequested = false;
            if (!_paused) return;
            _paused = false;
            signal = _resumeSignal; _resumeSignal = null;
        }
        signal?.TrySetResult();   // the waiting run raises PauseChanged(false) and logs on its own thread
    }

    /// <summary>The step boundary: a requested pause takes effect here, and a paused run waits here until Resume or Stop.</summary>
    private async Task WaitAtStepBoundaryAsync(WorkflowStep next, int number, CancellationToken ct)
    {
        Task wait;
        lock (_pauseGate)
        {
            if (!_pauseRequested && !_paused) return;
            if (_pauseRequested) { _pauseRequested = false; _paused = true; }
            _resumeSignal ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = _resumeSignal.Task;
        }
        PausedBefore = next;
        BrowserCrashGuard.Trace("bg: paused");
        Log?.Invoke($"Run paused before step {number} '{(next.Sensitive ? "Sensitive field" : next.Label)}'. The browser keeps its page. Resume to continue; Stop ends the run.");
        PauseChanged?.Invoke(true);
        try { await wait.WaitAsync(ct); }
        finally { PausedBefore = null; }
        BrowserCrashGuard.Trace("bg: resumed");
        Log?.Invoke("Run resumed.");
        PauseChanged?.Invoke(false);
    }

    private void BeginPauseScope() { lock (_pauseGate) { _workflowRunActive = true; _pauseRequested = _paused = false; _resumeSignal = null; } }

    /// <summary>The run ended (finished, failed or stopped): no pause outlives it.</summary>
    private void EndPauseScope()
    {
        bool wasPaused;
        lock (_pauseGate)
        {
            wasPaused = _paused;
            _workflowRunActive = _pauseRequested = _paused = false;
            _resumeSignal?.TrySetCanceled(); _resumeSignal = null;
        }
        PausedBefore = null;
        if (wasPaused) PauseChanged?.Invoke(false);
    }
}
