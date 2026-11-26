using System.Windows;
using System.Windows.Threading;

namespace AutoWeaver;
public partial class MainWindow
{
    private readonly DispatcherTimer _runFocusTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _holdingRunFocus, _previousTopmost, _restoringRunFocus;
    private WindowState _lastVisibleWindowState = WindowState.Normal;

    private void InitializeRunFocus()
    {
        _runFocusTimer.Tick += (_, _) => UpdateRunFocus();
        _engine.RunStateChanged += _ => UpdateRunFocus();
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) _lastVisibleWindowState = WindowState;
            UpdateRunFocus();
        };
        Closed += (_, _) => _runFocusTimer.Stop();
    }

    private void UpdateRunFocus()
    {
        if (_restoringRunFocus) return;
        var active = _running && _engine.IsRunning && _engine.RequiresForeground && !_engine.IsPaused && !_engine.IsRecording
            && !_closing && _ready && !_sessionLocked && !_sessionUnavailable && !RunSelfTestOnLoad;
        if (!active)
        {
            _runFocusTimer.Stop();
            if (_holdingRunFocus) { Topmost = _previousTopmost; _holdingRunFocus = false; }
            return;
        }
        _restoringRunFocus = true;
        try
        {
            if (!_holdingRunFocus) { _previousTopmost = Topmost; _holdingRunFocus = true; }
            Topmost = true;
            if (WindowState == WindowState.Minimized) WindowState = _lastVisibleWindowState;
            if (!IsVisible) Show();
            if (!IsActive && Activate()) _studioBrowser?.Focus();
            if (!_runFocusTimer.IsEnabled) _runFocusTimer.Start();
        }
        finally { _restoringRunFocus = false; }
    }
}
