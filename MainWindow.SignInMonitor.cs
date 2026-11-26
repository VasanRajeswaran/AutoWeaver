using System.Windows.Threading;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Watches for unexpected failed Windows sign-ins while the Studio is open (WebView2 and every browser AutoWeaver
/// starts are seeded so Chromium never tries a blank password; see TemporaryBrowserProfile.SeedLocalState). The first
/// reading is taken when the window is created, before the Studio browser starts, so a failure caused by its start is
/// caught too. Only increases are reported, in the Run log and in signin-alerts.log. No password is involved.
/// </summary>
public partial class MainWindow
{
    private readonly WindowsSignInMonitor.Reading _signInAtStart = WindowsSignInMonitor.Read();
    private WindowsSignInMonitor.Reading? _signInLast;
    private readonly DispatcherTimer _signInTimer = new() { Interval = TimeSpan.FromMinutes(2) };

    private void StartSignInMonitor()
    {
        if (UiPreviewMode || RunSelfTestOnLoad) return;
        _signInLast = _signInAtStart;
        if (!_signInAtStart.Available) { Log("Windows sign-in monitor: " + _signInAtStart.Detail); return; }
        _signInTimer.Tick += (_, _) => CheckSignIns();
        _signInTimer.Start();
        Closed += (_, _) => _signInTimer.Stop();
        // The Studio browser has started by now; check once soon after, then every two minutes.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, CheckSignIns);
    }

    private void CheckSignIns()
    {
        if (_signInLast is not { } last) return;
        var now = WindowsSignInMonitor.Read();
        var during = _running ? $"the Studio run of '{_workflow.Name}'" : "the last few minutes while AutoWeaver was open";
        if (WindowsSignInMonitor.Compare(last, now, during) is { } warning) Log("WARNING: " + warning);
        _signInLast = now;
    }
}
