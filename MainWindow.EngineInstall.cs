using System.Diagnostics;
using System.Windows;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>Installing AutoWeaver's browsers from the Studio: the offer at start-up and the restart afterwards.</summary>
public partial class MainWindow
{
    private static bool _restartAfterExit;
    private BrowserInstallWindow? _browserInstall;
    private System.Windows.Threading.DispatcherTimer? _installRestartTimer;

    /// <summary>Called once the Studio is ready. Nothing is checked or downloaded until the person chooses Install.</summary>
    private void StartBrowserInstallOffer()
    {
        void OnFinished(bool ok) { if (!_closing && !Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => BrowsersInstalled(ok)); }
        EngineInstaller.Finished += OnFinished;
        Closed += (_, _) => { EngineInstaller.Finished -= OnFinished; _installRestartTimer?.Stop(); };
        if (TestIsolation.Active || !EngineInstaller.Needed(EngineStore.Load())) return;
        Log("AutoWeaver's browsers are not installed yet. Choose Install to download them.");
        Dispatcher.BeginInvoke(() =>
        {
            if (_closing || _browserInstall != null || EngineInstaller.Running) return;
            _browserInstall = new BrowserInstallWindow { Owner = this };
            _browserInstall.Closed += (_, _) => _browserInstall = null;
            _browserInstall.Show();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void BrowsersInstalled(bool ok)
    {
        if (_closing || !EngineInstaller.RestartNeeded) return;
        if (!ok) { Log("Not every browser could be installed: " + EngineInstaller.Error); return; }
        // Work in progress is never interrupted: the restart then waits for the person (Preferences shows Restart now).
        if (RestartBusyReason() is { } busy)
        {
            Log("Browsers installed. AutoWeaver will restart when " + busy + " ends.");
            _installRestartTimer?.Stop();
            _installRestartTimer = new() { Interval = TimeSpan.FromSeconds(1) };
            _installRestartTimer.Tick += (_, _) =>
            {
                if (_closing) { _installRestartTimer.Stop(); return; }
                if (RestartBusyReason() != null) return;
                _installRestartTimer.Stop(); RestartStudio();
            };
            _installRestartTimer.Start(); return;
        }
        Log("The browsers are installed. Restarting AutoWeaver.");
        RestartStudio();
    }

    /// <summary>Why AutoWeaver must not restart by itself now, or null.</summary>
    private string? RestartBusyReason()
    {
        if (_running || _engine.IsRecording) return "a run or recording is in progress";
        if (_aiMode?.AgentTaskRunning == true) return "an agent task is in progress";
        if (_inspecting || _debugSession) return "the page is being inspected or debugged";
        // An open editor may hold unsaved input. Preferences, where Install is, and the install window may close.
        return Application.Current.Windows.OfType<Window>().Any(w => w.IsVisible && w is not (MainWindow or SettingsWindow or BrowserInstallWindow or EngineUpdatesWindow)
            && w.GetType().Assembly == typeof(MainWindow).Assembly) ? "another window is open" : null;
    }

    /// <summary>Closes the Studio as usual (the open workflow is saved) and starts it again once this process has ended.</summary>
    internal void RestartStudio()
    {
        foreach (var window in Application.Current.Windows.OfType<Window>().Where(w => w is SettingsWindow or BrowserInstallWindow).ToList()) window.Close();
        // After the modal Preferences window has returned.
        Dispatcher.BeginInvoke(() =>
        {
            _restartAfterExit = true;
            Closed += (_, _) => StartAgain();
            Close();
            if (!_closing) _restartAfterExit = false;   // the person chose to stay
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private static void StartAgain()
    {
        if (!_restartAfterExit) return;
        _restartAfterExit = false;
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        start.ArgumentList.Add("--wait-for-exit"); start.ArgumentList.Add(Environment.ProcessId.ToString());
        Process.Start(start)?.Dispose();
    }
}
