using System.Windows;
using System.Windows.Media;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>AI Mode beside the Studio browser (the button next to Run). Independent of workflows and schedules.</summary>
public partial class MainWindow
{
    private AiModePanel? _aiMode;

    /// <summary>The panel, created on first use (checks open it directly).</summary>
    internal AiModePanel AiMode
    {
        get
        {
            if (_aiMode != null) return _aiMode;
            _aiMode = new AiModePanel(() => _ready && _engine.IsStarted ? _engine.CreateAiModeBrowser() : null, () => _engine.IsRunning,
                () => new AiCompletionAgentsWindow(StudioAiRoute, "Agents") { Owner = this }.ShowDialog());
            _aiMode.StateChanged += AiModeStateChanged;
            // Opening the panel never starts a browser; a request does, and holds it while the AI works.
            _aiMode.AcquireBrowser = purpose => StudioLeaseAsync(purpose);
            // Agent mode (both engines): the Studio's own gateway. A task starts only while it routes through the VPN tunnel
            // or a configured proxy, holds that route while it runs, and is paused if the route stops being protected.
            _aiMode.ProtectedGateway = () => _engine.Proxy;
            // A window the page asked for and AI Mode refused: the person sees it in the panel, not only in the log.
            _engine.AiWindowRefused += text => _aiMode?.BrowserNote(text);
            AiModeHost.Child = _aiMode;
            if (_studioBrowser.SafeCore() is { } core) AiModeBrowserStarted(core);
            return _aiMode;
        }
    }

    /// <summary>AI Mode button: opens or closes the panel. Opening never sends anything or changes the page.</summary>
    private void AiMode_Click(object sender, RoutedEventArgs e)
    {
        var panel = AiMode;
        var open = AiModeHost.Visibility != Visibility.Visible;
        AiModeHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        panel.Visibility = Visibility.Visible;
        if (open) panel.PageChanged(_studioBrowser.SafeCore()?.DocumentTitle ?? "", _engine.CurrentUrl);
        AiModeStateChanged(panel.State);
    }

    /// <summary>Each fresh Studio browser: AI Mode follows its page.</summary>
    private void AiModeBrowserStarted(Microsoft.Web.WebView2.Core.CoreWebView2 core)
    {
        if (_aiMode == null) return;
        EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2SourceChangedEventArgs> source = (_, _) => _aiMode?.PageChanged(core.DocumentTitle, _engine.CurrentUrl);
        EventHandler<object> title = (_, _) => _aiMode?.PageChanged(core.DocumentTitle, _engine.CurrentUrl);
        core.SourceChanged += source; core.DocumentTitleChanged += title;
        _engine.OnRelease(() => { core.SourceChanged -= source; core.DocumentTitleChanged -= title; });
        _aiMode.PageChanged(core.DocumentTitle, _engine.CurrentUrl);
    }

    /// <summary>The Studio browser was released: AI Mode shows that no page is open.</summary>
    private void AiModeBrowserReleased() => _aiMode?.PageChanged("", "");

    private System.Windows.Threading.DispatcherTimer? _approvalWatch;
    private int _approvalsShown;

    /// <summary>Scheduled runs waiting for the owner's approval are announced in the status bar (checked every 30 s).</summary>
    private void WatchApprovals()
    {
        if (_approvalWatch != null || UiPreviewMode) return;
        _approvalWatch = new() { Interval = TimeSpan.FromSeconds(30) };
        _approvalWatch.Tick += (_, _) =>
        {
            int waiting;
            try { waiting = AiApprovals.Pending().Count; } catch (Exception) { return; }
            if (waiting == _approvalsShown) return;
            _approvalsShown = waiting;
            if (waiting > 0) ShowState($"●  {waiting} AI approval{(waiting == 1 ? "" : "s")} waiting for you · Agents › Approvals");
        };
        _approvalWatch.Start();
    }

    // ------------------------------------------------------------------ closing while an agent task runs

    private bool _agentCloseInProgress, _agentCloseForced;
    /// <summary>Checks only: the answer to "stop the agent task and close?" (null shows the question).</summary>
    internal static MessageBoxResult? AgentCloseAnswerForChecks;
    /// <summary>Checks only: whether the task ended (and its browser closed) before the window closed.</summary>
    internal bool? AgentCloseEndedForChecks { get; private set; }

    /// <summary>
    /// Window_Closing, first: while an agent task runs the close waits. The person is asked; on Yes the task is stopped,
    /// its browser closed (bounded), and the window then closes. Returns true when this close was cancelled.
    /// </summary>
    private bool DeferCloseForAgentTask(System.ComponentModel.CancelEventArgs e)
    {
        if (_agentCloseForced || _aiMode?.AgentTaskRunning != true) return false;
        e.Cancel = true;
        if (_agentCloseInProgress) return true;
        // A check window never shows the question (a modal dialog would hang the check): its answer is Yes unless set.
        var answer = TestIsolation.Active && (AgentCloseAnswerForChecks != null || RunSelfTestOnLoad) ? AgentCloseAnswerForChecks ?? MessageBoxResult.Yes
            : UiDialog.Show(this, "An agent task is running. Stop it, close its browser and close AutoWeaver?", "Agent task in progress", MessageBoxButton.YesNo);
        if (answer != MessageBoxResult.Yes) return true;
        _agentCloseInProgress = true;
        _ = CloseAfterAgentTaskAsync();
        return true;
    }

    private async Task CloseAfterAgentTaskAsync()
    {
        ShutdownLog.Write("Close requested while an agent task runs: stopping it");
        var ended = await _aiMode!.StopAgentAndWaitAsync(TimeSpan.FromSeconds(45));
        if (!ended) ShutdownLog.Write("The agent task did not end within 45 s; closing anyway (its browser processes end with AutoWeaver)");
        AgentCloseEndedForChecks = ended;
        _agentCloseForced = true;
        Close();
    }

    /// <summary>Layout check only.</summary>
    internal void PreviewAiMode() { AiMode_Click(this, new RoutedEventArgs()); AiMode.Preview(); }

    private void AiModeStateChanged(string state)
    {
        var visible = AiModeHost.Visibility == Visibility.Visible && _aiMode?.Visibility == Visibility.Visible;
        if (_aiMode?.Visibility != Visibility.Visible) AiModeHost.Visibility = Visibility.Collapsed;
        AiModeLabel.Text = state switch { "busy" => "AI working", "waiting" => "AI needs you", "paused" => "AI paused", _ => "AI Mode" };
        AiModeIcon.Foreground = new SolidColorBrush(state switch
        {
            "busy" => UiTheme.C("AccentText"), "waiting" or "paused" => UiTheme.C("Warning"), "error" => UiTheme.C("Error"),
            _ => visible ? UiTheme.C("Success") : UiTheme.C("AccentText"),
        });
    }
}
