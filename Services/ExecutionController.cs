namespace AutoWeaver.Services;

/// <summary>Where a run is (0.20.6). One authoritative value; every control, shortcut and menu reads it.</summary>
public enum ExecutionState
{
    /// <summary>No Studio run.</summary>
    Idle,
    Running,
    /// <summary>A pause was asked for; the run stops at its next safe point (never inside an atomic input action).</summary>
    Pausing,
    Paused,
    /// <summary>Alt (or Record here) asked for a recording: the run pauses at the next step boundary, then records.</summary>
    InsertionPending,
    /// <summary>The person records actions that go in after the anchor step; the run stays paused.</summary>
    RecordingInsertion,
    /// <summary>Resume was asked for and is being prepared (new variables, paused edits); further toggles are ignored.</summary>
    Resuming,
    Completed,
    Stopped
}

/// <summary>Who asked: every source calls the same command (<see cref="ExecutionController.Toggle"/>), so they behave alike.</summary>
public enum ExecutionCommandSource { Button, Menu, ControlKey, BrowserShortcut, AltKey, RecordButton, Check }

/// <summary>What a command did (for the log, the status bar and the checks).</summary>
public sealed record ExecutionCommandResult(bool Accepted, ExecutionState State, string Message)
{
    public static ExecutionCommandResult Ignored(ExecutionState state, string why) => new(false, state, why);
}

/// <summary>
/// The engine side the controller drives (BrowserAutomation in the Studio; a fake in the unit tests). Every member runs
/// on the UI thread. <see cref="PauseNow"/> pauses at the run's next safe point (the engine's pause checkpoints sit
/// between atomic input actions); <see cref="PauseAtBoundary"/> pauses only once the current step has finished.
/// </summary>
public interface IExecutionTarget
{
    bool IsRunning { get; }
    bool IsPaused { get; }
    /// <summary>Paused between two steps (nothing is in the middle of running): recording can start here.</summary>
    bool PausedAtBoundary { get; }
    bool IsRecordingInsertion { get; }
    /// <summary>A repair owns the pause (its own bar decides what Resume and Record mean).</summary>
    bool InRepair { get; }
    void PauseNow();
    void PauseAtBoundary();
    void CancelBoundaryPause();
    /// <summary>Prepares and resumes (asks for new variables, applies paused edits). False with the reason: still paused.</summary>
    bool TryResume(out string? refusal);
    /// <summary>Starts recording after the anchor (the step that ran last). False with the reason when it cannot.</summary>
    Task<(bool Started, string? Refusal)> BeginInsertionAsync();
    /// <summary>Stops recording; the run stays paused at the same boundary for review.</summary>
    Task FinishInsertionAsync();
    /// <summary>The repair bar's own Resume / Record behaviour while a repair owns the run.</summary>
    Task RepairCommandAsync(bool record);
}

/// <summary>
/// The Studio's single pause / resume / record-here controller (0.20.6). Before, Ctrl, the toolbar button, the Run menu,
/// Ctrl+Space in the page and Alt had separate paths with different rules: Ctrl paused at once from a timer inside the
/// run loop and could never resume, the button only asked for a pause at the next step boundary, and the shortcut path
/// had its own 300 ms debounce. Now every source calls <see cref="Toggle"/> or <see cref="RecordHereAsync"/>, which
/// follow one state machine; <see cref="Sync"/> keeps the state equal to the engine's after events the engine raises
/// itself (a Manual step, a repair, the end of the run).
/// <para>Rules: a toggle within <see cref="Debounce"/> of the previous accepted one is ignored (key bounce, a double press);
/// a toggle while a Resume is being prepared is ignored; Alt while running asks for a pause at the next step boundary and
/// then starts recording; Alt while paused in the middle of a step lets that step finish first; Ctrl while recording
/// finishes the recording and stays paused. Reentrant calls (a modal dialog during Resume pumps messages) are refused.</para>
/// </summary>
public sealed class ExecutionController
{
    private readonly IExecutionTarget _target;
    private readonly Func<long> _clock;
    private long _lastToggle = long.MinValue / 2;
    private bool _busy;

    public ExecutionController(IExecutionTarget target, Func<long>? clockMs = null)
    {
        _target = target;
        _clock = clockMs ?? (() => Environment.TickCount64);
    }

    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(250);
    public ExecutionState State { get; private set; } = ExecutionState.Idle;
    /// <summary>Raised after every state change (on the UI thread).</summary>
    public event Action<ExecutionState>? StateChanged;
    /// <summary>Every accepted command (sources and results), most recent last; bounded. For the checks and diagnostics.</summary>
    public IReadOnlyList<(ExecutionCommandSource Source, string Command, ExecutionState After)> Journal => _journal;
    private readonly List<(ExecutionCommandSource, string, ExecutionState)> _journal = new();

    public bool RunActive => State is not (ExecutionState.Idle or ExecutionState.Completed or ExecutionState.Stopped);
    /// <summary>Recording was asked for and starts when the run reaches the step boundary.</summary>
    public bool InsertionRequested => State == ExecutionState.InsertionPending;

    private void Set(ExecutionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    private void Note(ExecutionCommandSource source, string command)
    {
        _journal.Add((source, command, State));
        if (_journal.Count > 200) _journal.RemoveRange(0, _journal.Count - 200);
    }

    /// <summary>A run started (the engine's RunStateChanged).</summary>
    public void RunStarted() { _lastToggle = long.MinValue / 2; Set(ExecutionState.Running); }

    /// <summary>The run ended: Completed, or Stopped when it was cancelled or failed.</summary>
    public void RunEnded(bool completed) => Set(completed ? ExecutionState.Completed : ExecutionState.Stopped);

    /// <summary>
    /// Re-reads the engine after an event it raised itself (pause changes, a Manual step, a repair, the boundary). A
    /// recording asked for while running starts here once the run waits at the boundary (the caller then calls
    /// <see cref="BoundaryReachedAsync"/>).
    /// </summary>
    public void Sync()
    {
        if (!_target.IsRunning) { if (RunActive) Set(ExecutionState.Stopped); return; }
        if (_target.IsRecordingInsertion) { Set(ExecutionState.RecordingInsertion); return; }
        if (State == ExecutionState.Resuming) return;
        if (State == ExecutionState.InsertionPending) return;   // waits for the boundary, paused or not
        if (_target.IsPaused) Set(ExecutionState.Paused);
        else if (State != ExecutionState.Pausing) Set(ExecutionState.Running);
    }

    /// <summary>
    /// The single play / pause command: Ctrl, the Pause / Resume button, Run › Pause, the browser's shortcut. Running (or
    /// waiting for a recording to start) pauses at the next safe point; paused resumes; recording finishes the recording
    /// and stays paused for review.
    /// </summary>
    public async Task<ExecutionCommandResult> Toggle(ExecutionCommandSource source)
    {
        if (!_target.IsRunning) return ExecutionCommandResult.Ignored(State, "No workflow is running.");
        if (_busy || State == ExecutionState.Resuming) return ExecutionCommandResult.Ignored(State, "A pause or resume is already being prepared.");
        // Keys bounce and repeat; a key press within the debounce of the previous accepted key toggle is ignored. Buttons
        // and menus are discrete clicks (a double click is still guarded by the Resuming state).
        var now = _clock();
        var key = source is ExecutionCommandSource.ControlKey or ExecutionCommandSource.BrowserShortcut or ExecutionCommandSource.AltKey;
        if (key && now - _lastToggle < (long)Debounce.TotalMilliseconds) return ExecutionCommandResult.Ignored(State, "Pressed again too quickly; ignored.");
        if (key) _lastToggle = now;
        _busy = true;
        try
        {
            if (_target.InRepair)
            {
                await _target.RepairCommandAsync(record: false);
                Sync(); Note(source, "repair"); return new(true, State, "The repair bar decides how the run continues.");
            }
            if (_target.IsRecordingInsertion)
            {
                await _target.FinishInsertionAsync();
                Set(ExecutionState.Paused); Note(source, "finish recording");
                return new(true, State, "Recording finished. The run is paused: review the new steps, then press Control or Resume.");
            }
            if (State == ExecutionState.InsertionPending)
            {
                // Recording was asked for, but the person now wants a plain pause: pause here, record nothing.
                _target.CancelBoundaryPause();
                if (!_target.IsPaused) _target.PauseNow();
                Set(ExecutionState.Paused); Note(source, "pause (recording request cancelled)");
                return new(true, State, "Paused. The request to record a step was cancelled.");
            }
            if (_target.IsPaused)
            {
                Set(ExecutionState.Resuming);
                string? refusal;
                bool resumed;
                try { resumed = _target.TryResume(out refusal); }
                catch { Set(_target.IsPaused ? ExecutionState.Paused : ExecutionState.Running); throw; }
                Set(resumed && !_target.IsPaused ? ExecutionState.Running : ExecutionState.Paused);
                Note(source, resumed ? "resume" : "resume refused");
                return new(resumed, State, resumed ? "Resumed." : refusal ?? "Still paused.");
            }
            Set(ExecutionState.Pausing);
            _target.PauseNow();
            Set(_target.IsPaused ? ExecutionState.Paused : ExecutionState.Pausing);
            Note(source, "pause");
            return new(true, State, "Paused. Every step can be edited; press Control or Resume to continue.");
        }
        finally { _busy = false; }
    }

    /// <summary>
    /// Alt alone, or Record here: record actions that go in right after the step that ran last. Paused between steps,
    /// recording starts now. Running, or paused in the middle of a step, the current step finishes first (it is never
    /// interrupted or repeated) and recording starts at that boundary (<see cref="BoundaryReachedAsync"/>).
    /// </summary>
    public async Task<ExecutionCommandResult> RecordHereAsync(ExecutionCommandSource source)
    {
        if (!_target.IsRunning) return ExecutionCommandResult.Ignored(State, "No workflow is running.");
        if (_busy || State == ExecutionState.Resuming) return ExecutionCommandResult.Ignored(State, "A pause or resume is already being prepared.");
        if (_target.IsRecordingInsertion) return ExecutionCommandResult.Ignored(State, "Already recording. Press Control to finish.");
        if (State == ExecutionState.InsertionPending) return ExecutionCommandResult.Ignored(State, "Recording starts when the current step finishes.");
        _busy = true;
        try
        {
            if (_target.InRepair)
            {
                await _target.RepairCommandAsync(record: true);
                Sync(); Note(source, "repair record"); return new(true, State, "The repair records the fix.");
            }
            if (_target.IsPaused && _target.PausedAtBoundary) return await StartRecordingAsync(source);
            if (_target.IsPaused)
            {
                // Paused in the middle of a step: let it finish (Resume), then stop at the boundary and record.
                Set(ExecutionState.Resuming);
                if (!_target.TryResume(out var refusal)) { Set(ExecutionState.Paused); Note(source, "record refused"); return new(false, State, refusal ?? "Still paused."); }
            }
            _target.PauseAtBoundary();
            Set(ExecutionState.InsertionPending);
            Note(source, "record at boundary");
            return new(true, State, "Recording starts as soon as the current step has finished.");
        }
        finally { _busy = false; }
    }

    /// <summary>The run waits at a step boundary (the engine's PauseChanged). Starts a recording that was asked for.</summary>
    public async Task<ExecutionCommandResult?> BoundaryReachedAsync()
    {
        if (State != ExecutionState.InsertionPending || !_target.IsPaused || !_target.PausedAtBoundary || _busy) return null;
        _busy = true;
        try { return await StartRecordingAsync(ExecutionCommandSource.AltKey); }
        finally { _busy = false; }
    }

    private async Task<ExecutionCommandResult> StartRecordingAsync(ExecutionCommandSource source)
    {
        var (started, refusal) = await _target.BeginInsertionAsync();
        Set(started ? ExecutionState.RecordingInsertion : _target.IsPaused ? ExecutionState.Paused : ExecutionState.Running);
        Note(source, started ? "record" : "record refused");
        return new(started, State, started ? "Recording. Each action goes in right after the step that ran last. Press Control to finish." : refusal ?? "Recording could not start.");
    }
}

/// <summary>
/// Turns key-state samples into "Control alone" and "Alt alone" presses (0.20.6). A modifier counts only when it was
/// pressed while no other key or mouse button was down, and released before any other key or button went down, within
/// <see cref="MaximumHold"/>: Ctrl+C, Ctrl+V, Ctrl+click, Alt+Tab, AltGr and holding the key never count. Key repeat
/// produces no new press (the state stays down). Pure: the Studio feeds it from GetAsyncKeyState every 15 ms, the
/// unit tests feed it directly.
/// </summary>
public sealed class ModifierTapDetector
{
    public enum Tap { None, Control, Alt }
    private enum Phase { Up, Clean, Spoiled }
    private Phase _ctrl = Phase.Up, _alt = Phase.Up;
    private long _ctrlDownAt, _altDownAt;
    private bool _primed;

    public TimeSpan MaximumHold { get; init; } = TimeSpan.FromMilliseconds(900);

    /// <param name="control">A Ctrl key is down (or was pressed since the previous sample).</param>
    /// <param name="alt">An Alt key is down (or was pressed since the previous sample).</param>
    /// <param name="other">Any other key or mouse button is down, or was pressed since the previous sample.</param>
    /// <param name="atMs">The sample's time.</param>
    public Tap Sample(bool control, bool alt, bool other, long atMs)
    {
        // The first sample only learns what is already held (a Ctrl held when the run starts does not count).
        if (!_primed) { _primed = true; _ctrl = control ? Phase.Spoiled : Phase.Up; _alt = alt ? Phase.Spoiled : Phase.Up; return Tap.None; }
        var result = Tap.None;
        result = Step(ref _ctrl, ref _ctrlDownAt, control, other || alt, atMs, Tap.Control, result);
        result = Step(ref _alt, ref _altDownAt, alt, other || control, atMs, Tap.Alt, result);
        return result;
    }

    private Tap Step(ref Phase phase, ref long downAt, bool down, bool spoil, long at, Tap tap, Tap result)
    {
        switch (phase)
        {
            case Phase.Up when down: phase = spoil ? Phase.Spoiled : Phase.Clean; downAt = at; break;
            case Phase.Clean when spoil: phase = Phase.Spoiled; break;
            case Phase.Clean when !down:
                phase = Phase.Up;
                if (at - downAt <= (long)MaximumHold.TotalMilliseconds && result == Tap.None) return tap;
                break;
            case Phase.Spoiled when !down: phase = Phase.Up; break;
        }
        return result;
    }

    /// <summary>A modifier is down and may still count (the caller then also reports the other keys).</summary>
    public bool Pending => _ctrl == Phase.Clean || _alt == Phase.Clean;

    /// <summary>Forget everything (focus moved to another app, the run ended): the next sample starts fresh.</summary>
    public void Reset() { _primed = false; _ctrl = _alt = Phase.Up; }
}
