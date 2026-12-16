using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// One pause / resume architecture for Studio runs (0.20.6). Control pressed alone, the Pause / Resume button, Run ›
/// Pause, Ctrl+Space in the page and the repair bar's Resume all call <see cref="ExecutionController.Toggle"/>; Alt
/// pressed alone and Record a Step Here call <see cref="ExecutionController.RecordHereAsync"/>. The controller follows
/// one state machine and the engine is its only target (<see cref="StudioExecutionTarget"/>), so every control shows
/// the same state. Before 0.20.6 the engine's own timer paused on any Ctrl key-down (Ctrl+C, Ctrl+click too) and could
/// not resume, while the button only asked for a pause at the next step boundary.
/// <para>Keys are read from Windows every 15 ms while a Studio run goes (also while the browser has the focus, which
/// keeps its keys to itself), with the same rule as F8: always with the real mouse, otherwise only while AutoWeaver is
/// the active window. <see cref="ModifierTapDetector"/> decides what counts as Control or Alt alone.</para>
/// </summary>
public partial class MainWindow
{
    private ExecutionController? _executionController;
    /// <summary>The Studio's execution controller (created with the window).</summary>
    internal ExecutionController Execution => _executionController ??= CreateExecutionController();
    private readonly ModifierTapDetector _tapDetector = new();
    private System.Threading.Timer? _hotkeyTimer;
    private volatile bool _hotkeysArmed;
    private nint _windowHandle;
    /// <summary>The last command's result (checks and the status bar).</summary>
    internal ExecutionCommandResult? LastExecutionResult { get; private set; }

    private ExecutionController CreateExecutionController()
    {
        var controller = new ExecutionController(new StudioExecutionTarget(this));
        controller.StateChanged += state =>
        {
            if (_closing) return;
            _ = _engine.SetRunHintAsync(controller.RunActive || _engine.IsRecording);
            UpdateControls();
        };
        return controller;
    }

    private void InitializeExecutionControl()
    {
        InitializeNestShortcut();
        var hint = new RunShortcutHint(this, BrowserHost, () => _browserSettings.ShowRunShortcutHint);
        _engine.RunHintChanged += hint.SetVisible;
        Closed += (_, _) => { _engine.RunHintChanged -= hint.SetVisible; hint.Dispose(); };
        _ = Execution;
        _engine.RunStateChanged += running =>
        {
            if (running) { Execution.RunStarted(); StartHotkeys(); }
            else { StopHotkeys(); Execution.Sync(); _ = _engine.SetRunHintAsync(false); }
        };
        _engine.PauseChanged += paused =>
        {
            Execution.Sync();
            ReconcileRunningDraft();
            if (paused) Dispatcher.BeginInvoke(async () => { if (await Execution.BoundaryReachedAsync() is { } started) Report(started); });
        };
        _engine.LiveEditRefused += message => Dispatcher.BeginInvoke(() =>
        {
            if (_closing) return;
            BrowserHint.Text = message;
            StatusText.Text = message;
        });
        _engine.RunningStepDeletionDue += step => Dispatcher.BeginInvoke(() => DeleteFinishedStep(step));
        // The next step started: an edit of the step before (made through its draft) is applied now.
        _engine.Progress += _ => ApplyRunningDraftIfDone();
        SourceInitialized += (_, _) => _windowHandle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        Closed += (_, _) =>
        {
            StopHotkeys();
            _hotkeyTimer?.Dispose();
            _hotkeyTimer = null;
            DetachWorkflowObservers();
        };
    }

    /// <summary>Every pause and resume source: the same command, the same state machine.</summary>
    internal async Task<ExecutionCommandResult> TogglePauseAsync(ExecutionCommandSource source)
    {
        var result = await Execution.Toggle(source);
        Report(result);
        return result;
    }

    /// <summary>Alt alone, Record a Step Here, and Record here on the toolbar while a run is paused or going.</summary>
    internal async Task<ExecutionCommandResult> RecordHereAsync(ExecutionCommandSource source)
    {
        var result = await Execution.RecordHereAsync(source);
        Report(result);
        return result;
    }

    /// <summary>
    /// Pick (a new target, or a step from the page) while the run goes: the page cannot be clicked by the run and by the
    /// person at the same time, so the run pauses at its next safe point first (the same command as Control) and stays
    /// paused until the person resumes. False when it could not pause.
    /// </summary>
    private async Task<bool> PauseForPickingAsync()
    {
        if (!_running || _engine.IsPaused) return true;
        await TogglePauseAsync(ExecutionCommandSource.Button);
        if (!_engine.IsPaused) return false;
        Log("Paused so you can pick on the page. Press Control or Resume to continue the run.");
        return true;
    }

    private void Report(ExecutionCommandResult result)
    {
        LastExecutionResult = result;
        if (_closing) return;
        if (result.Accepted || result.State is ExecutionState.Paused or ExecutionState.RecordingInsertion) BrowserHint.Text = result.Message;
        if (result.Accepted) Log(result.Message);
        UpdateControls();
    }

    // ---------------------------------------------------------------- Control and Alt, read from Windows

    private void StartHotkeys()
    {
        if (RunSelfTestOnLoad && !TestPauseKey && !HotkeysForChecks) return;   // checks press keys only when they test them
        _tapDetector.Reset();
        _hotkeysRealMouse = _engine.RequiresForeground;
        _hotkeysArmed = true;
        _hotkeyTimer ??= new System.Threading.Timer(_ => PollHotkeys(), null, Timeout.Infinite, Timeout.Infinite);
        _hotkeyTimer.Change(15, Timeout.Infinite);
    }

    private void StopHotkeys()
    {
        _hotkeysArmed = false;
        try { _hotkeyTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    /// <summary>Checks only: read the real keyboard during check runs (the pause key check presses physical keys).</summary>
    internal bool HotkeysForChecks { get; set; }
    private volatile bool _hotkeysRealMouse;

    private void PollHotkeys()
    {
        if (!_hotkeysArmed) return;
        try
        {
            // The same rule as F8: always with the real mouse; otherwise only while AutoWeaver is the active window, so
            // Ctrl or Alt typed in another app never pause or record.
            var handle = _windowHandle;
            if (!_hotkeysRealMouse && (handle == 0 || !WindowsCursor.IsForegroundWindow(handle))) _tapDetector.Reset();
            else
            {
                var control = KeyIsDown(0x11); var alt = KeyIsDown(0x12);
                // The other keys are only scanned while Ctrl or Alt is involved (two calls per beat otherwise).
                var tap = _tapDetector.Sample(control, alt, (control || alt || _tapDetector.Pending) && OtherKeyDown(), Environment.TickCount64);
                if (tap != ModifierTapDetector.Tap.None) Dispatcher.BeginInvoke(() => OnModifierTap(tap));
            }
        }
        catch (Exception) { /* closing */ }
        finally { if (_hotkeysArmed) try { _hotkeyTimer?.Change(15, Timeout.Infinite); } catch (ObjectDisposedException) { } }
    }

    private async void OnModifierTap(ModifierTapDetector.Tap tap)
    {
        if (_closing || !_running) return;
        try
        {
            if (tap == ModifierTapDetector.Tap.Control) await TogglePauseAsync(ExecutionCommandSource.ControlKey);
            else if (tap == ModifierTapDetector.Tap.Alt) await RecordHereAsync(ExecutionCommandSource.AltKey);
        }
        catch (Exception ex) { Log(ex.Message); }
    }

    /// <summary>While a Studio run goes, Alt pressed alone records a step here; it must not open the menu bar.</summary>
    private bool SuppressAltMenu(KeyEventArgs e) =>
        _running && e.Key == Key.System && e.SystemKey is Key.LeftAlt or Key.RightAlt && Keyboard.Modifiers is ModifierKeys.Alt or ModifierKeys.None;

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (SuppressAltMenu(e)) e.Handled = true;
    }

    private static bool KeyIsDown(int key) => (GetAsyncKeyState(key) & 0x8001) != 0;

    /// <summary>Any key or mouse button other than Ctrl and Alt is held down now.</summary>
    private static bool OtherKeyDown()
    {
        for (var key = 0x01; key <= 0xFE; key++)
        {
            if (key is 0x11 or 0x12 or >= 0xA2 and <= 0xA5 or 0x07 or 0x0A or 0x0B or 0x0E or 0x0F or 0xFF) continue;
            if ((GetAsyncKeyState(key) & 0x8000) != 0) return true;
        }
        return false;
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);

    // ---------------------------------------------------------------- the engine, as the controller's target

    private sealed class StudioExecutionTarget(MainWindow w) : IExecutionTarget
    {
        public bool IsRunning => w._running && w._engine.IsRunning;
        public bool IsPaused => w._engine.IsPaused;
        public bool PausedAtBoundary => w._engine.CanInsertRecording && w._engine.RepairPhase == RepairPhase.None;
        public bool IsRecordingInsertion => w._engine.IsInserting && w._engine.IsRecording && w._engine.RepairPhase == RepairPhase.None;
        public bool InRepair => w._engine.RepairPhase != RepairPhase.None;

        public void PauseNow()
        {
            w._engine.Pause();
            w.ShowState("Ⅱ  Paused");
        }

        public void PauseAtBoundary() => w._engine.RequestPauseForInsertion();
        public void CancelBoundaryPause() => w._engine.CancelPauseRequest();

        public bool TryResume(out string? refusal)
        {
            refusal = null;
            if (w._inspecting) { w._retargetStep = null; w._inspecting = false; _ = w._engine.SetInspectingAsync(false); }
            if (!w.PrepareResume()) { refusal = "Still paused: a new {{variable}} needs a value."; return false; }   // Cancel keeps it paused
            // A paused edit the run cannot use (an unsupported step, a condition naming a deleted step) keeps the run
            // paused with the reason; it is not a run failure, so no failure alert is sent (0.20.1).
            try { w._engine.Resume(); }
            catch (InvalidOperationException refused)
            {
                refusal = "Still paused: " + refused.Message;
                w.Log(refusal); w.ShowState("Ⅱ  Paused");
                UiDialog.Show(w, refused.Message + "\n\nFix it, then press Resume.", "The run is still paused", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            w.ApplyRunningDraftIfDone();
            return true;
        }

        public async Task<(bool Started, string? Refusal)> BeginInsertionAsync()
        {
            if (w._inspecting) { w._retargetStep = null; w._inspecting = false; await w._engine.SetInspectingAsync(false); }
            w.SyncPausedEdits();
            try { await w._engine.BeginInsertionAsync(); }
            catch (InvalidOperationException ex) { return (false, ex.Message); }
            w.BrowserHint.Text = w._engine.InsertionAnchor is { } anchor
                ? $"Recording a step here, after '{LiveRunQueue.Name(anchor)}'. Press Control (or Finish recording) when done; the run stays paused for review."
                : "Recording a step here, before the next step. Press Control (or Finish recording) when done; the run stays paused for review.";
            return (true, null);
        }

        public async Task FinishInsertionAsync()
        {
            await w._engine.FinishInsertionAsync();
            w.BrowserHint.Text = "Recording finished. The new steps are in place; review them, then press Control or Resume to continue.";
        }

        public async Task RepairCommandAsync(bool record)
        {
            if (record || w._engine.RepairPhase is RepairPhase.Recording or RepairPhase.Countdown) { await w.RepairRecordCommandAsync(); return; }
            // Resume during a repair: "Try again" (the engine retries the step), after paused edits and new variables.
            if (!w.PrepareResume()) return;
            try { w._engine.Resume(); }
            catch (InvalidOperationException refused) { w.Log("Still paused: " + refused.Message); }
        }
    }

    /// <summary>The repair bar's Record behaviour (Fix it now; Resume now while its recording runs).</summary>
    private Task RepairRecordCommandAsync()
    {
        if (_engine.RepairPhase == RepairPhase.AwaitingAcknowledgement) { if (PrepareRepairResume()) _engine.AcknowledgeRepair(); }
        else _engine.ResumeRepairNow();
        return Task.CompletedTask;
    }
}
