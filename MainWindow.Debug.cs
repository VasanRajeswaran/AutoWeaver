using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;
public partial class MainWindow
{
    private DebugTraceSession? _debugTrace;
    private bool _debugSession;
    private string? _debugWorkflowId;
    private readonly Dictionary<string, string> _debugFrameInsertionTails = new();
    private long _lastPauseShortcut;
    internal int PauseShortcutCount { get; private set; }
    private void InitializeDebugShortcuts()
    {
        _engine.PauseShortcutRequested += PauseShortcut;
        Closed += (_, _) => { _engine.DebugTrace = null; _debugTrace?.Dispose(); };
    }
    private void PauseShortcut()
    {
        var now = Environment.TickCount64;
        if (now - _lastPauseShortcut < 300) return;
        _lastPauseShortcut = now;
        PauseShortcutCount++;
        // Ctrl+Space (in the page or the window): the same play / pause command as Control and the button (0.20.6).
        if (_running) _ = Guard(async () => await TogglePauseAsync(Services.ExecutionCommandSource.BrowserShortcut));
    }
    private void StartDebugTrace()
    {
        _debugTrace?.Dispose();
        _debugTrace = new(); _debugWorkflowId = _workflow.Id;
        _debugFrameInsertionTails.Clear();
        _debugTrace.Frames.CollectionChanged += (_, _) => UpdateControls();
    }
    private async void RunDebug_Click(object sender, RoutedEventArgs e) => await RunAsync(_workflow.Steps.ToList(), debug: true);
    private async Task ToggleDebugRecordingAsync()
    {
        if (_engine.IsRecording)
        {
            await _engine.StopRecordingAsync(); _recordInsertIndex = null;
            Log("Debug actions inserted. Record again, continue from a step, or review offline captures.");
        }
        else
        {
            _recordInsertIndex = StepsList.SelectedIndex >= 0 ? StepsList.SelectedIndex + 1 : _workflow.Steps.Count;
            try { await _engine.StartRecordingAsync(includeStartingPage: false); }
            catch { _recordInsertIndex = null; throw; }
            BrowserHint.Text = "Live debug recording: actions affect the website. Finish recording to edit or review offline.";
        }
        UpdateControls();
    }
    private void ReviewDebug_Click(object sender, RoutedEventArgs e)
    {
        if (_debugTrace == null || _debugTrace.Frames.Count == 0 || _debugWorkflowId != _workflow.Id || (_running && !PausedEditing)) return;
        var positions = _debugFrameInsertionTails;
        new DebugReviewWindow(_debugTrace, Selected?.Id, (frame, step) =>
        {
            var anchorId = positions.GetValueOrDefault(frame.PagePath, frame.StepId);
            var anchor = _workflow.Steps.FirstOrDefault(s => s.Id == anchorId);
            var index = anchor == null ? _workflow.Steps.Count : _workflow.Steps.IndexOf(anchor) + 1;
            if (!positions.ContainsKey(frame.PagePath) && frame.Stage == "Before" && anchor != null) index--;
            _workflow.Steps.Insert(index, step); positions[frame.PagePath] = step.Id;
            StepsList.SelectedItem = step; _dirty = true;
        }) { Owner = this }.ShowDialog();
    }
}

