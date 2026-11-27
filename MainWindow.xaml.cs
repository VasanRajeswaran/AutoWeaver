using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

public partial class MainWindow : Window
{
    /// <summary>The workflow library. Self-tests replace it with a temporary one, so their recordings never reach the real library.</summary>
    private WorkflowStore _store = new();
    private readonly ObservableCollection<Workflow> _library = new();
    private readonly BrowserAutomation _engine;
    private readonly BrowserSettingsStore _browserSettingsStore = new();
    private BrowserSettings _browserSettings = new();
    private Workflow _workflow = new();
    private bool _ready, _inspecting, _switching, _running;   // _dirty: MainWindow.LiveEdits.cs (it also versions live edits)
    private bool _closing;
    private readonly CancellationTokenSource _windowLifetime = new();
    private CancellationTokenSource? _runCancellation;
    private WorkflowStep? _retargetStep;
    public bool RunSelfTestOnLoad { get; set; }
    public bool UiPreviewMode { get; set; }
    public bool TestWindowsCursor { get; set; }
    public bool TestEmergencyStop { get; set; }
    public bool TestPauseKey { get; set; }
    public bool TestInputMode { get; set; }
    public string? LiveVpnCheckProfileId { get; set; }
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private static readonly (string Kind, string Name, string Help)[] Actions =
    [
        ("changeDetect", "Change Detection", "Page Monitoring: compare an element or the whole page with its baseline or the previous run; keeps Version History and can alert an API. Choose Configure"),
        ("dataFetch", "Data Fetch", "Page Archiving and Information Mapping: save the page or chosen fields (text, HTML, JSON, CSV, screenshot, MHTML, PDF), across pages with Content Discovery. Choose Configure"),
        ("downloadFile", "Download File", "Report Automation: find the download control by its meaning, save the file with no dialog, optionally upload it. Choose Configure"),
        ("condition", "Condition", "Workflow Conditions: IF / ELSE IF / ELSE with AND, OR, NOT; run, skip or jump to steps and groups. Choose Configure"),
        ("setVariable", "Set variable", "Store values for later steps and conditions. Choose Configure"),
        ("apiRequest", "API Request", "API Integration: call an endpoint you configure; its status and response become variables. Choose Configure"),
        ("aiAgent", "AI Agent", "AI Completion Agents: generate text or an image, rewrite, summarise, return JSON, classify, decide or analyse the page; fill a field or upload the result. Choose Configure"),
        ("click", "Click", "Move the browser pointer to the target, then press and release the left mouse button."),
        ("doubleClick", "Double click", "Send a double click to the target."),
        ("rightClick", "Right click", "Open the target's context menu. Browser menus themselves are not recordable."),
        ("fill", "Fill text", "Replace the target's text. Use {{name}} for a reusable runtime value."),
        ("type", "Type text", "Insert text at the current caret without selecting or clearing the field. A fixed value or API endpoint can supply the text."),
        ("select", "Select option", "Choose an option in a native dropdown. Value is the option value or label."),
        ("check", "Check", "Ensure a checkbox or radio input is checked."),
        ("uncheck", "Uncheck", "Ensure a checkbox is unchecked."),
        ("key", "Press key", "Enter a key such as Enter, Tab, Escape, ArrowDown, or Control+A."),
        ("move", "Hover", "Move the pointer onto the target to reveal hover content."),
        ("scroll", "Scroll", "Scroll the page to absolute X / Y coordinates. Set a selector to scroll an element."),
        ("navigate", "Navigate", "Navigate to the page URL. Leave Value empty for a manual navigation."),
        ("back", "Go back", "Return to the previous page in browser history."),
        ("reload", "Refresh", "Reload the current page."),
        ("wait", "Wait", "Wait for Delay / Wait milliseconds. 1000 ms equals one second."),
        ("waitFor", "Wait visible", "Wait until one matching element is visible and ready, up to Timeout."),
        ("waitHidden", "Wait hidden", "Wait until the element is absent or hidden."),
        ("waitText", "Wait for text", "Wait until the target's text includes Value."),
        ("waitUrl", "Wait for URL", "Wait until the current URL includes Value."),
        ("assertText", "Assert text", "Verify the target contains Value. A failed assertion stops the run."),
        ("extract", "Extract text", "Store the target's text in a variable named by Value, for example result."),
        ("screenshot", "Screenshot", "Save the visible browser viewport in your local Captures folder."),
        ("manual", "Manual pause", "Pause for an action such as completing MFA. Click Resume to continue."),
        ("newTab", "Open tab", "Background: Value is a unique page alias; URL is the destination. Set Page in Target context for later actions."),
        ("switchTab", "Focus tab", "Background: Value is an existing page alias. Later actions use their own Target context page."),
        ("closeTab", "Close tab", "Background: Value is the page alias to close. The main page remains open."),
        ("expectPopup", "Expect popup", "Background: arm BEFORE clicking a popup link. Value names the new page alias."),
        ("waitPopup", "Wait popup", "Background: wait AFTER clicking. Value must match Expect popup. Set later actions' Page to that alias."),
        ("upload", "Upload file", "Background: target a file input. Value is an absolute file path or {{variable}}."),
        ("download", "Expect download", "Background: arm BEFORE clicking the download. Value is an absolute output path."),
        ("waitDownload", "Save download", "Background: wait AFTER clicking the download; use the same output path. Existing files are not overwritten."),
        ("dialog", "Handle dialog", "Background: arm before a JavaScript alert/confirm/prompt. Value: accept or dismiss. Selector optionally supplies prompt text."),
        ("agent", "Autonomous task", "Background + hosted AI (set it up in Settings → AI connection): describe the goal in Value and set a required outcome. Actions stay on this origin and stop at the action/time/call limits. Put secrets in separate input steps.")
    ];

    public MainWindow()
    {
        InitializeComponent();
        var reportTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        reportTimer.Tick += async (_, _) => await JobReporting.FlushAsync();
        Loaded += (_, _) => { if (!RunSelfTestOnLoad) { reportTimer.Start(); _ = JobReporting.FlushAsync(); } };
        Closed += (_, _) => reportTimer.Stop();
        WindowChrome.UseDarkTitleBar(this);
        // While minimized and idle, ask WebView2 to release memory it can rebuild (caches, decoded images).
        StateChanged += (_, _) =>
        {
            if (_studioBrowser.SafeCore() is not { } core) return;
            core.MemoryUsageTargetLevel = WindowState == WindowState.Minimized && !_running && _engine?.IsRecording != true
                ? Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Low
                : Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Normal;
        };
        foreach (var action in Actions) KindBox.Items.Add(new ComboBoxItem { Content = action.Name, Tag = action.Kind });
        AddActionItems(AddStepMenu.Items);
        LibraryList.ItemsSource = _library;
        SetSpeed(1);
        // No browser yet: the Studio creates one when an operation needs a page (MainWindow.StudioBrowser.cs).
        _engine = new BrowserAutomation();
        InitializeStudioBrowser();
        InitializeNetworkPanel();
        InitializeRunFocus();
        InitializeExecutionControl();   // one pause / resume / record-here controller: MainWindow.ExecutionControl.cs
        InitializeRepair();
        InitializeVpnMenu();
        InitializeUserAgentMenu();
        InitializeStudioTools();   // Paste and go, Step tools (auto grouping, clean-up), group rename: MainWindow.StudioTools.cs
        InitializeSideTabsLayout();   // tab headers give way (icon, then label) so the step count is never cut off
        // Job reports, the schedule and alerts go out only through this window's tunnel while it is running and
        // verified (a run or the browsing VPN); otherwise they wait. See ReportRoute.
        ReportRoute.Use(_engine.Vpn, _engine.Proxy);
        // Engine updates when due (every 24 h), a minute after start-up; the Server Worker does the same while it runs.
        if (!RunSelfTestOnLoad && !UiPreviewMode)
            _ = Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(_ =>
            {
                // Say what is happening (0.20.1): a found update is tested out of sight before it is used.
                if (EngineMaintenance.StartUpdateIfDue(_schedules.ToList()))
                    Dispatcher.BeginInvoke(() => Log("Browser engines: checking for updates in the background. A new engine is tested out of sight before AutoWeaver uses it (up to about 30 minutes); you can keep working. Details: Settings › Browser & engine updates."));
            }, TaskScheduler.Default);
        var networkTimer = new System.Windows.Threading.DispatcherTimer { Interval = NetworkPollingPolicy.StatusRefreshInterval };   // 0.20.4: was 3 s; it only ages the "verified" label
        networkTimer.Tick += (_, _) => UpdateNetworkStatus();
        Loaded += (_, _) => networkTimer.Start();
        _engine.Vpn.StateChanged += () => { if (!_closing && !Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => { if (_closing) return; UpdateNetworkStatus(); RunVpnStateChanged(); }); };
        Closed += (_, _) =>
        {
            _closing = true; _ready = false; _windowLifetime.Cancel(); _ipTimer.Stop(); _scheduleTimer.Stop(); networkTimer.Stop(); StopPublicIpMonitor();
            if (!RunSelfTestOnLoad) ShutdownLog.Write("Window closed; releasing the VPN, proxy and browser");
            _engine.Dispose(); _studioBrowser?.Dispose(); _studioBrowser = null;
            if (!RunSelfTestOnLoad) ShutdownLog.Write("Browser released");
        };
        _engine.Log += Log;
        _engine.StepRecorded += OnRecordedStep;
        _engine.StepAmended += step =>
        {
            // A delayed typing amendment must not recreate a step deleted during live editing.
            if (!_workflow.Steps.Contains(step)) { Log("Ignored a late recording amendment for a deleted step; the deletion was kept."); return; }
            StepsList.SelectedItem = step; StepsList.ScrollIntoView(step); _dirty = true; UpdateCounts();
        };
        _engine.Progress += p =>
        {
            StatusText.Text = $"Run {p.Iteration} · Step {p.Index + 1}/{p.Total} · {p.Message}";
            ShowState($"▶  Step {p.Index + 1} / {p.Total}");
            FollowRunningStep(_workflow.Steps.FirstOrDefault(step => step.Status == "Running"));
        };
        _engine.PauseChanged += paused => { ShowPaused(paused); ShowState(paused ? "Ⅱ  Paused" : "▶  Running"); UpdateControls(); };
        _engine.ElementInspected += OnInspected;
        _engine.ApiElementRequested += OnApiElementRequested;
        _engine.InspectionCancelled += () => { _inspecting = false; _retargetStep = null; BrowserHint.Text = "Inspector off. Browse normally or record your actions."; UpdateControls(); };
        // A blank, unlisted workflow until the library loads; the most recent saved workflow then opens.
        SetWorkflow(BlankWorkflow());
        InitializeScheduling();
    }

    private void UpdateNetworkStatus()
    {
        if (_closing) return;
        var vpn = _engine.Vpn;
        var verified = vpn.Verification is { IsNordVerified: true } result && DateTimeOffset.UtcNow - result.CheckedAt < TimeSpan.FromMinutes(2);
        NetworkStatus.Text = vpn.State switch
        {
            BrowserVpnState.Starting => "Browser VPN connecting",
            BrowserVpnState.Running when verified => "Browser VPN · NordVPN verified",
            BrowserVpnState.Running => "Browser VPN · verification needed",
            BrowserVpnState.Blocked when vpn.HeldByAgent => "Blocked (an agent task holds the protected route)",
            BrowserVpnState.Blocked => "Browser VPN failed · traffic blocked",
            _ => "Browser VPN off"
        };
        NetworkStatus.ToolTip = vpn.ProfileName == null ? "Normal browser connection" : vpn.ProfileName + "\n" + (vpn.Verification?.UserMessage ?? "Not verified") + "\n" + vpn.Verification?.PublicIp;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            // The saved-workflow list is not needed to paint the window; load it once the UI is idle.
            if (!RunSelfTestOnLoad) _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(RefreshLibrary));
            // Remove leftover temporary browser profiles, self-test and debug folders from earlier sessions.
            if (!RunSelfTestOnLoad && AppPaths.MigrationNote is { } moved) Log(moved);
            if (!RunSelfTestOnLoad) _ = Task.Run(() => SessionCleanup.AtStudioStart()).ContinueWith(t =>
            { if (t.Status == TaskStatus.RanToCompletion && !_closing) Log(t.Result.Describe()); }, TaskScheduler.FromCurrentSynchronizationContext());
            // A first-run check follows the normal launch path exactly (profile and settings in the isolated data folder).
            var normalStart = !RunSelfTestOnLoad || FirstRunForChecks;
            var isolatedProfile = !normalStart ? Path.Combine(Path.GetTempPath(), "AutoWeaver-browser-check-" + Guid.NewGuid().ToString("N")) : null;
            // Self-tests fail fixture steps on purpose: their diagnostics stay in their own temporary folder.
            if (isolatedProfile != null) _engine.CapturesDirectory = Path.Combine(isolatedProfile, "Captures");
            if (isolatedProfile != null) _store = new WorkflowStore(Path.Combine(isolatedProfile, "Workflows"));
            _studioProfile = isolatedProfile;
            HookEarlierFormatBackups();
            InitializeDebugShortcuts();
            // Browser presets are created from the browser's own user agent: only a first-ever start (no settings file yet)
            // or a check starts the browser here; every later start shows the Studio with no browser running.
            IDisposable? startupLease = null;
            var eager = !normalStart && !LazyBrowserForChecks;
            if (eager || normalStart && !File.Exists(_browserSettingsStore.FilePath)) startupLease = await StudioLeaseAsync(eager ? "checks" : "first start: browser presets");
            // The lifecycle check starts like a normal launch (no browser): its presets use a known default user agent.
            if (LazyBrowserForChecks && !_engine.IsStarted) _engine.RememberDefaultUserAgent(CheckDefaultUserAgent);
            _browserSettings = !normalStart ? BrowserSettingsStore.CreateDefaults(_engine.DefaultUserAgent) : _browserSettingsStore.Load(_engine.DefaultUserAgent);
            if (!_engine.IsStarted && _browserSettings.RuntimeDefaultUserAgent is { Length: > 0 } knownDefault) _engine.RememberDefaultUserAgent(knownDefault);
            _browserSettings.RuntimeDefaultUserAgent = _engine.DefaultUserAgent;
            if (normalStart && _browserSettingsStore.LastLoadWarning == null)
                BundledProfiles.Import(Path.Combine(AppContext.BaseDirectory, "Profiles"), _browserSettings, _browserSettingsStore, new VpnProfileStore());
            if (_browserSettingsStore.LastLoadWarning != null) Log(_browserSettingsStore.LastLoadWarning);
            _browserSettings.RuntimeDefaultUserAgent = _engine.DefaultUserAgent;
            if (normalStart && _browserSettingsStore.LastLoadWarning == null) _browserSettingsStore.Save(_browserSettings);
            _engine.ApplyTrackingProtection(_browserSettings.TrackingProtectionLevel);
            await _engine.ApplyUserAgentAsync(UserAgentVersions.Resolve(_browserSettings.SelectedProfile!, _engine.DefaultUserAgent));
            PopulateRunVpn();
            SyncMouseModeMenu(); ReleaseBrowserMenuItem.IsChecked = _browserSettings.ReleaseUnusedBrowser;
            if (RunSelfTestOnLoad) _workflow.StartUrl = "https://practice.autoweaver.local/index.html"; // Offline fixture site.
            if (eager)
            {
                // Checks only: on the very first start of a fresh browser profile the first navigation to the offline
                // practice site can be aborted while the profile is being created; one retry follows.
                try { await _engine.NavigateAsync(_workflow.StartUrl); }
                catch (InvalidOperationException ex) when (ex.Message.Contains("ConnectionAborted", StringComparison.Ordinal)) { FirstLoadRetries++; RetryDetails.Add("start-up load of the practice page"); Log("(check) the first page load was aborted; retried once."); await Task.Delay(1500); await _engine.NavigateAsync(_workflow.StartUrl); }
            }
            else { await _engine.CloseWorkflowPageAsync(); AddressBox.Text = _workflow.StartUrl; }
            // Checks keep the browser for the whole session; a normal start lets the first-start browser go now (the Studio is empty).
            if (!eager) startupLease?.Dispose(); else _checksLease = startupLease;
            // Ready only now: anything that navigates (a check, the user) must not start while the start-up page loads,
            // or the two navigations interrupt each other ("ConnectionAborted"; the start-up timeline showed it).
            _ready = true;
            WatchApprovals();
            Log(_engine.IsStarted ? "Browser ready. Record a flow or inspect an element to add a step." : "Studio ready. The browser starts when you open a page, record, inspect or run a workflow.");
            if (!RunSelfTestOnLoad) { StartScheduling(); StartPublicIpMonitor(); StartEngineUpdateChecks(); StartSignInMonitor(); }
            // "Randomize VPN for privacy": connect the browser through a freshly rotated VPN identity, as a run would.
            if (!RunSelfTestOnLoad && _browserSettings.RandomizeVpnOnStart) _ = Dispatcher.BeginInvoke(async () => await TurnOnBrowsingVpnAsync(rotate: false), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (RunSelfTestOnLoad && !UiPreviewMode) await RunSelfTestAsync();
        }
        catch (Exception ex)
        {
            // Closing AutoWeaver while the first browser is still starting cancels that start: not a failure (no alert,
            // no dialog over a closed window, and a check window never ends its host process).
            if (_closing) { Log("Start-up stopped: AutoWeaver is closing."); return; }
            Log("Startup failed: " + ex.Message);
            if (RunSelfTestOnLoad && UiPreviewMode) return;   // a check's window: its check reports the failure
            if (RunSelfTestOnLoad)
            {
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "self-test-result.json"), JsonSerializer.Serialize(new { passed = false, error = ex.ToString() }));
                _dirty = false; Application.Current.Shutdown(1); return;
            }
            _ = WhatsAppAlerts.NotifyAsync("Browser startup failed", ex, Log);
            UiDialog.Show(this, ex.Message, "Browser could not start");
        }
        UpdateControls();
    }

    /// <summary>The empty editor: no name, no steps, not in the library and never saved until it gets a step.</summary>
    private static Workflow BlankWorkflow() => new() { Name = "" };

    private void SetWorkflow(Workflow workflow)
    {
        if (!ReferenceEquals(_workflow, workflow)) PersistViewState();   // the workflow being left keeps its folding and selection
        _workflow = workflow;
        DataContext = workflow;
        NaturalScrollMenuItem.IsChecked = workflow.NaturalScrolling;
        StepsList.SelectedIndex = workflow.Steps.Count > 0 ? 0 : -1;
        workflow.PropertyChanged += (_, args) => { if (args.PropertyName != nameof(Workflow.LastRunText)) _dirty = true; };   // run history is not an edit
        workflow.Steps.CollectionChanged += (_, _) => { _dirty = true; UpdateCounts(); };
        foreach (var step in workflow.Steps) Observe(step);
        workflow.Steps.CollectionChanged += (_, args) => { if (args.NewItems != null) foreach (WorkflowStep step in args.NewItems) Observe(step); RefreshNests(); RefreshGroups(); };
        ObserveNests(workflow);
        ObserveGroups(workflow);
        RefreshNests();
        StepGrouping.Layout(workflow);
        _dirty = false;
        UpdateCounts();
        SyncLibrarySelection();
        RememberOpenWorkflow(workflow);
        RestoreEditorState(workflow);
    }

    private void Observe(WorkflowStep step) => step.PropertyChanged += (_, args) =>
    {
        // Display-only properties (status, nest caption, group header and folding) never make the workflow unsaved.
        if (args.PropertyName is not (nameof(WorkflowStep.Status) or nameof(WorkflowStep.NestCaption) or nameof(WorkflowStep.GroupColor) or nameof(WorkflowStep.GroupTint) or nameof(WorkflowStep.GroupHeaderTop) or nameof(WorkflowStep.GroupHeaderBottom) or nameof(WorkflowStep.GroupHeader)
            or nameof(WorkflowStep.HasGroupHeader) or nameof(WorkflowStep.GroupHidden) or nameof(WorkflowStep.GroupHeaderOnly) or nameof(WorkflowStep.GroupCollapsed)
            or nameof(WorkflowStep.LogicSummary) or nameof(WorkflowStep.Summary))) _dirty = true;   // 0.20.6: summaries are display-only too (an edit advances the live-edit version)
        if (args.PropertyName is nameof(WorkflowStep.NestId) or nameof(WorkflowStep.Enabled)) RefreshNests();
        if (args.PropertyName is nameof(WorkflowStep.GroupId)) RefreshGroups();
        if (args.PropertyName is nameof(WorkflowStep.Status)) OnStepStatusChanged(step);   // the running step's draft (MainWindow.LiveEdits.cs)
        if (ReferenceEquals(step, Selected) && args.PropertyName is nameof(WorkflowStep.Kind) or nameof(WorkflowStep.ApiEndpoint)) UpdateHelp();
    };
    private WorkflowStep? Selected => StepsList.SelectedItem as WorkflowStep;
    private bool Editable => _ready && !_running && !_engine.IsRecording;

    private void UpdateCounts()
    {
        var total = _workflow.Steps.Count;
        StepCount.Text = total.ToString(CultureInfo.InvariantCulture);
        // A blank workflow joins the workflow list when its first step arrives (recording or Add step).
        if (total > 0 && _unsavedEntry == null && !_switching && !_library.Any(flow => flow.Id == _workflow.Id)) SyncLibrarySelection();
    }

    private void UpdateControls()
    {
        UpdateRunFocus();
        if (_closing) return;
        UpdateRunAccent();
        SyncLifecyclePause();
        var recording = _engine.IsRecording;
        var settingsOpen = Editable && !_inspecting && !_debugSession;
        RecordButton.IsEnabled = RecordMenuItem.IsEnabled = _ready && !_running;
        AppendButton.IsEnabled = AppendMenuItem.IsEnabled = Editable && _workflow.Steps.Count > 0;
        RecordLabel.Text = recording ? "Finish recording" : "Record";
        RecordMenuItem.Header = recording ? "_Finish Recording" : "_Record New Workflow";
        // Record a Step Here (Alt) works whenever a Studio run goes: running, it records once the current step finishes.
        var recordHere = _ready && _running && _engine.IsRunning;
        InsertRecordingMenuItem.IsEnabled = recordHere;
        InsertRecordingMenuItem.Header = _engine.IsInserting && _engine.RepairPhase == RepairPhase.None ? "_Finish Recording" : "Record A Step _Here";
        if (recordHere)
        {
            RecordButton.IsEnabled = true;
            RecordLabel.Text = _engine.RepairPhase switch
            {
                RepairPhase.AwaitingAcknowledgement => "Fix it now",
                RepairPhase.Recording or RepairPhase.Countdown => "Resume now",
                _ => _engine.IsInserting ? "Finish recording" : Execution.InsertionRequested ? "Recording next" : "Record here"
            };
        }
        InspectButton.IsEnabled = InspectMenuItem.IsEnabled = Editable;
        InspectMenuItem.IsChecked = _inspecting;
        BrowserSettingsMenuItem.IsEnabled = ScheduleMenuItem.IsEnabled = RunConnectionMenu.IsEnabled = settingsOpen;
        RunButton.IsEnabled = RunMenuItem.IsEnabled = Editable;
        RunDebugButton.IsEnabled = Editable;
        ReviewDebugButton.IsEnabled = _debugTrace?.Frames.Count > 0 && _debugWorkflowId == _workflow.Id && (!_running || PausedEditing) && !recording;
        if (_debugSession && !_running) RecordLabel.Text = recording ? "Finish recording" : "Record here";
        PauseButton.IsEnabled = PauseMenuItem.IsEnabled = _running;   // one command in every state (it finishes a recording too)
        StopButton.IsEnabled = StopMenuItem.IsEnabled = _running || recording || _debugSession;
        AddButton.IsEnabled = AddStepMenu.IsEnabled = StepsEditable;
        EditorPanel.IsEnabled = StepsEditable;
        UpdateLiveEditControls();   // the step list stays usable during a run: select and delete steps (MainWindow.LiveEdits.cs)
        LibraryList.IsEnabled = OpenMenuItem.IsEnabled = !_running && !recording;
        DeleteWorkflowButton.IsEnabled = DeleteWorkflowMenuItem.IsEnabled = Editable;
        AddressBox.IsEnabled = !_running;
        GoButton.IsEnabled = !_running;
        if (!_running) StatusText.Text = "";
        var activeUa = _engine.CurrentUserAgent;
        var agentVersion = Regex.Match(activeUa, @"(?:Edg|Chrome)/([0-9]+)");
        ActiveUserAgentStatus.Text = (activeUa.Contains("Edg/") ? "Edge " : activeUa.Contains("Chrome/") ? "Chrome " : "User agent") + (agentVersion.Success ? agentVersion.Groups[1].Value : "");
        ActiveUserAgentStatus.ToolTip = activeUa;
        LocalPageButton.IsEnabled = !_running && !recording;
        WorkflowName.IsEnabled = !_running;
        if (!_running) { ShowState(recording ? "●  Recording" : _debugSession ? "◉  Debug session open" : _inspecting ? "⌖  Inspecting" : "●  Ready"); ShowPaused(false); }
        SyncStudioTools(recording);
    }

    private void ShowPaused(bool paused)
    {
        PauseIcon.Data = (System.Windows.Media.Geometry)FindResource(paused ? "Fi.play_20_filled" : "Fi.pause_20_filled");
        PauseButton.ToolTip = paused ? "Resume (Ctrl)" : "Pause (Ctrl)";
        PauseMenuItem.Header = paused ? "_Resume" : "_Pause";
        UpdateRunAccent();
    }

    private static System.Windows.Media.SolidColorBrush StateBrush(uint rgb)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }
    private static readonly System.Windows.Media.Brush StateReady = StateBrush(0x22C55E), StateRecording = StateBrush(0xFF7A88),
        StateRunning = StateBrush(0x55D98A), StatePaused = StateBrush(0xF5C96B), StateAccent = StateBrush(0x8CC8FF);

    /// <summary>
    /// Shows the run state as a Fluent icon plus text. Callers keep their original wording, including the
    /// leading symbol, which now only selects the icon: ◌ is a working state and its sync icon spins.
    /// </summary>
    private void ShowState(string text)
    {
        var mark = text.Length > 0 ? text[0] : ' ';
        var label = text.TrimStart('●', '▶', 'Ⅱ', '⌖', '◌', '◉', ' ');
        var (icon, brush, spin) = mark switch
        {
            '●' when label.StartsWith("Recording", StringComparison.Ordinal) => ("record_20_filled", StateRecording, false),
            '▶' => ("play_circle_20_filled", StateRunning, false),
            'Ⅱ' => ("pause_circle_20_regular", StatePaused, false),
            '⌖' => ("target_20_regular", StateAccent, false),
            '◌' => ("arrow_sync_20_regular", StateAccent, true),
            '◉' => ("bug_20_regular", StateAccent, false),
            _ => ("checkmark_circle_20_filled", StateReady, false),
        };
        StateIcon.Data = (System.Windows.Media.Geometry)FindResource("Fi." + icon);
        StateIcon.Foreground = brush;
        StateIcon.IsSpinning = spin;
        StateBadge.Text = label;
        ShowRunSpinner(mark == '▶');
    }

    /// <summary>The status bar's running indicator (0.20.1): a ring spinner turning smoothly while a workflow runs; a still
    /// arc when Windows animations are off.</summary>
    private void ShowRunSpinner(bool running)
    {
        StateIcon.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        RunSpinner.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (running && SystemParameters.ClientAreaAnimation)
        {
            if (_spinnerTurning) return;
            _spinnerTurning = true;
            RunSpinnerAngle.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850)) { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever });
        }
        else if (!running && _spinnerTurning)
        {
            _spinnerTurning = false;
            RunSpinnerAngle.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
        }
    }
    private bool _spinnerTurning;

    /// <summary>While a workflow runs (not paused), the selected step is green instead of blue (0.20.1). Paused, the
    /// editor looks as it does when nothing runs.</summary>
    private void UpdateRunAccent()
    {
        var green = _running && !_engine.IsPaused;
        if (green == StepsList.Resources.Contains("Face.ItemSelected")) return;
        if (green)
        {
            StepsList.Resources["Face.ItemSelected"] = FindResource("Face.ItemRunning");
            StepsList.Resources["Line.ItemSelected"] = FindResource("Line.ItemRunning");
        }
        else { StepsList.Resources.Remove("Face.ItemSelected"); StepsList.Resources.Remove("Line.ItemSelected"); }
    }

    // The run log is buffered and only rendered while its tab is visible. Appending to a large wrapped
    // TextBox and scrolling it on every engine message was the most expensive UI work during replay.
    private const int LogLimit = 60000, LogKeep = 40000;
    private readonly System.Text.StringBuilder _pendingLog = new();
    private int _logLength;
    private bool _logFlushQueued;

    private void Log(string text)
    {
        // Queue rather than block: a background thread must never wait for the UI thread to write a log line.
        if (!Dispatcher.CheckAccess()) { if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => Log(text)); return; }
        _engine?.CaptureRunLog(text); // A reported run sends its Run log lines to AW Jobs.
        _pendingLog.Append(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("  ").Append(text).Append('\n');
        if (_pendingLog.Length > LogLimit) _pendingLog.Remove(0, _pendingLog.Length - LogKeep);
        // Detailed messages belong in the run log, not the compact status bar.
        QueueLogFlush();
    }

    private bool LogVisible => SideTabs.SelectedItem == LogTab && SidePanel.Visibility == Visibility.Visible;

    private void QueueLogFlush()
    {
        if (_logFlushQueued || _pendingLog.Length == 0 || !LogVisible) return;
        _logFlushQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(FlushLog));
    }

    private const int LogMaxLines = 1500, LogSlice = 50;
    private int _logLines;
    private static readonly Dictionary<LogTokenKind, System.Windows.Media.Brush> LogColors = new()
    {
        // The editor palette (dark theme): comments, keywords, strings, numbers, variables, types, control words.
        [LogTokenKind.Time] = LogBrush(0x6A9955), [LogTokenKind.Category] = LogBrush(0x569CD6), [LogTokenKind.Separator] = LogBrush(0x6E7681),
        [LogTokenKind.String] = LogBrush(0xCE9178), [LogTokenKind.Number] = LogBrush(0xB5CEA8), [LogTokenKind.Name] = LogBrush(0x9CDCFE),
        [LogTokenKind.Url] = LogBrush(0x4EC9B0), [LogTokenKind.Step] = LogBrush(0xC586C0), [LogTokenKind.Good] = LogBrush(0x4EC9B0),
        [LogTokenKind.Bad] = LogBrush(0xF48771), [LogTokenKind.Warn] = LogBrush(0xDCDCAA),
    };
    private static System.Windows.Media.Brush LogBrush(int rgb)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze(); return brush;
    }

    /// <summary>Adds the waiting lines as coloured paragraphs (one batch per flush) and keeps the most recent lines.</summary>
    private void FlushLog()
    {
        _logFlushQueued = false;
        if (_closing || _pendingLog.Length == 0 || !LogVisible) return;
        var lines = _pendingLog.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        _pendingLog.Clear();
        // A burst is shown in slices of 50 lines, one per dispatcher pass, so the window keeps responding (0.13 built up
        // to 1,500 highlighted paragraphs in one go: a 0.7 s freeze). Only the newest lines are kept either way.
        if (lines.Length > LogMaxLines) lines = lines[^LogMaxLines..];
        if (lines.Length > LogSlice)
        {
            foreach (var later in lines[LogSlice..]) _pendingLog.Append(later).Append('\n');
            lines = lines[..LogSlice];
            QueueLogFlush();
        }
        var blocks = LogBox.Document.Blocks;
        foreach (var line in lines)
        {
            var paragraph = new System.Windows.Documents.Paragraph { Margin = new Thickness(0) };
            foreach (var (text, kind) in LogHighlighter.Split(line))
            {
                var run = new System.Windows.Documents.Run(text);
                if (LogColors.TryGetValue(kind, out var brush)) run.Foreground = brush;
                paragraph.Inlines.Add(run);
            }
            blocks.Add(paragraph);
            _logLines++;
        }
        while (_logLines > LogMaxLines && blocks.FirstBlock != null) { blocks.Remove(blocks.FirstBlock); _logLines--; }
        _logLength = _logLines;
        LogBox.ScrollToEnd();
    }
    private async Task Guard(Func<Task> action)
    {
        if (_closing) return;
        try { await action(); }
        catch (Exception) when (_closing) { /* Shutdown owns cancellation and resource cleanup. */ }
        catch (OperationCanceledException) { Log("Run stopped."); }
        catch (Exception ex) { _ = WhatsAppAlerts.NotifyAsync("Workflow or browser action", ex, Log); Log(ex.Message); UiDialog.Show(this, ex.Message, "AutoWeaver · Needs attention", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { UpdateControls(); }
    }

    private async void Record_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (_running && _engine.IsRunning) { await ToggleInsertionAsync(); return; }   // Record a step here (0.20.6: also while running)
        if (_debugSession && !_running) { await ToggleDebugRecordingAsync(); return; }
        if (_engine.IsRecording) { await _engine.StopRecordingAsync(); _recordInsertIndex = null; Log("Recording finished. Select any step to edit it, then save or replay."); }
        else await BeginRecordingAsync(append: false);
    });

    private async void Append_Click(object sender, RoutedEventArgs e) => await Guard(() => BeginRecordingAsync(append: true));

    private async Task BeginRecordingAsync(bool append)
    {
        if (!Editable) return;
        using var lease = await StudioLeaseAsync("recording");   // recording itself keeps the session afterwards
        var currentUrl = _engine.CurrentUrl;
        if (!append && _workflow.Steps.Count > 0)
        {
            CaptureEditorState(); _store.Save(_workflow); RefreshLibrary();
            SetWorkflow(new Workflow { Name = $"{new Uri(currentUrl).Host} · {DateTime.Now:HH:mm}", StartUrl = currentUrl });
            Log("Previous workflow saved. Starting a separate recording.");
        }
        _inspecting = false; await _engine.SetInspectingAsync(false);
        if (_workflow.Steps.Count == 0) _workflow.StartUrl = currentUrl;
        // Recording is what creates a workflow: a blank one is named after the page it starts on.
        if (!append && _workflow.Steps.Count == 0 && WorkflowStore.HasDefaultName(_workflow)
            && Uri.TryCreate(currentUrl, UriKind.Absolute, out var start) && start.Host.Length > 0)
            _workflow.Name = $"{start.Host} · {DateTime.Now:HH:mm}";
        _recordInsertIndex = append ? (StepsList.SelectedIndex >= 0 ? StepsList.SelectedIndex + 1 : _workflow.Steps.Count) : null;
        try { await _engine.StartRecordingAsync(includeStartingPage: !append || _workflow.Steps.Count == 0); }
        catch { _recordInsertIndex = null; throw; }
        BrowserHint.Text = "Recording clicks, typing, scrolling and navigation. Finish recording before editing.";
        Log(append ? "Recording immediately after the selected step. Existing later steps stay in place." : "Recording a new workflow.");
    }

    private async void Inspect_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!StepsEditable) return;   // in every execution state (0.20.6)
        if (!await PauseForPickingAsync()) return;
        using var lease = await StudioLeaseAsync("inspect");
        _retargetStep = null;
        _inspecting = !_inspecting;
        await _engine.SetInspectingAsync(_inspecting);
        BrowserHint.Text = _inspecting ? "Hover to inspect. Click an element to add a step; the click will not activate it. Escape cancels." : "Inspector off. Browse normally or record your actions.";
    });

    private async void Retarget_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!StepsEditable || CurrentEditStep == null) return;   // in every execution state (0.20.6)
        if (!await PauseForPickingAsync()) return;
        using var lease = await StudioLeaseAsync("retarget");
        _retargetStep = CurrentEditStep;   // the running step's draft while it executes (applied when it finishes)
        _inspecting = true;
        await _engine.SetInspectingAsync(true);
        BrowserHint.Text = "Click the correct element to replace this step's target. Its action and value will be kept.";
    });

    /// <summary>The frame chain of a picked element (same-origin frames only; at most five).</summary>
    private static List<string> Frames(JsonElement target) =>
        target.TryGetProperty("frames", out var frames) && frames.ValueKind == JsonValueKind.Array && frames.GetArrayLength() <= 5
            ? frames.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String && f.GetString()!.Length is > 0 and <= 2000).Select(f => f.GetString()!).ToList() : new();

    private void OnInspected(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var t = doc.RootElement;
            string Read(string key) => t.TryGetProperty(key, out var value) ? value.GetString() ?? "" : "";
            var type = Read("inputType"); var tag = Read("tag").ToLowerInvariant();
            var pickedHints = t.TryGetProperty("hints", out var hintsJson) ? hintsJson.Deserialize<TargetHints>(Json) : null;
            var pickedCandidates = t.TryGetProperty("candidates", out var candidatesJson) ? candidatesJson.Deserialize<List<string>>(Json) ?? [] : [];
            if (_retargetStep != null)
            {
                _retargetStep.Selector = _retargetStep.Kind == "scroll" ? Read("scrollSelector") : Read("selector");
                _retargetStep.Url = Read("url");
                _retargetStep.Context.Frames = Frames(t);
                _retargetStep.Hints = pickedHints;
                _retargetStep.Candidates = pickedCandidates;
                _retargetStep.Question = null; // A newly picked target supplies new question evidence.
                _retargetStep.Refresh();
                Log("Updated the selected step's target.");
                // "Select from page" in the step editor: reopen it (and capture a Change Detection baseline if none exists).
                if (ReferenceEquals(_reopenEditorFor, _retargetStep)) { var reopen = _retargetStep; _reopenEditorFor = null; Dispatcher.BeginInvoke(() => OpenStepEditor(reopen, captureBaseline: true)); }
                _retargetStep = null; _inspecting = false;
                BrowserHint.Text = "Target updated. Use Test to check it, or Step to run just this action.";
                UpdateControls(); return;
            }
            var kind = tag == "select" ? "select" : type is "checkbox" or "radio" ? "check" : tag is "input" or "textarea" ? "fill" : "click";
            var secret = type == "password" || t.TryGetProperty("sensitive", out var sensitive) && sensitive.ValueKind == JsonValueKind.True;
            var step = new WorkflowStep { Kind = kind, Label = Read("label"), Selector = Read("selector"), Url = Read("url"), Sensitive = secret, Value = "" };
            step.Context.Frames = Frames(t);
            step.Hints = pickedHints; step.Candidates = pickedCandidates;
            if (step.Context.Frames.Count > 0) Log($"The element is inside a frame ({string.Join(" > ", step.Context.Frames)}); the step remembers it.");
            if (string.IsNullOrWhiteSpace(step.Label)) step.Label = "Picked " + tag;
            AddStep(step);
            _inspecting = false;
            BrowserHint.Text = "Element added. Choose the action, value, delay and timeout in the step editor.";
            Log("Picked element: " + step.Selector);
            UpdateControls();
        }
        catch (Exception ex) { Log("Could not inspect element: " + ex.Message); }
    }

    private void AddStep(WorkflowStep step)
    {
        var index = StepsList.SelectedIndex;
        if (index >= 0) _workflow.Steps.Insert(index + 1, step); else _workflow.Steps.Add(step);
        // The new step joins the group of the step before it unless a new page starts (the grouping service, 0.20.6).
        if (LiveEditGrouping.AfterStepsInserted(_workflow, [step]) is { } kept) Log("Groups: " + kept);
        StepsList.SelectedItem = step; StepsList.ScrollIntoView(step); SideTabs.SelectedIndex = 0;
    }

    private ContextMenu? _addStepMenu;
    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!StepsEditable) return;
        if (_addStepMenu == null) { _addStepMenu = new ContextMenu { PlacementTarget = AddButton }; AddActionItems(_addStepMenu.Items); }
        _addStepMenu.IsOpen = true;
    }
    // The Add step menu in categories (the new monitoring, data, logic and integration steps open their editor at once).
    private static readonly (string Category, string[] Kinds)[] ActionCategories =
    [
        ("Browser Actions", ["click", "doubleClick", "rightClick", "fill", "type", "select", "check", "uncheck", "key", "move", "scroll", "navigate", "back", "reload"]),
        ("Waits and checks", ["wait", "waitFor", "waitHidden", "waitText", "waitUrl", "assertText", "extract", "screenshot", "manual"]),
        ("Monitoring", ["changeDetect"]),
        ("Data", ["dataFetch", "downloadFile", "download", "waitDownload", "upload"]),
        ("Logic", ["condition", "setVariable"]),
        ("Integrations", ["apiRequest"]),
        ("Tabs and dialogs", ["newTab", "switchTab", "closeTab", "expectPopup", "waitPopup", "dialog"]),
        ("AI Completion Agents", ["aiAgent", "agent"]),
    ];
    private void AddActionItems(ItemCollection items)
    {
        foreach (var (category, kinds) in ActionCategories)
        {
            var group = new MenuItem { Header = category };
            foreach (var action in kinds.Select(k => Actions.First(a => a.Kind == k)))
            {
                var item = new MenuItem { Header = new TextBlock { Text = action.Name }, ToolTip = action.Help };
                item.Click += (_, _) =>
                {
                    if (!StepsEditable) return;
                    var step = new WorkflowStep { Kind = action.Kind, Label = action.Name, Url = _engine.CurrentUrl, DelayMs = action.Kind == "wait" ? 1000 : WorkflowLogic.IsNewKind(action.Kind) ? 0 : 350 };
                    if (WorkflowLogic.IsNewKind(action.Kind)) MonitoringStepWindow.EnsureDefaults(step);
                    AddStep(step);
                    if (WorkflowLogic.IsNewKind(action.Kind)) OpenStepEditor(step);
                };
                group.Items.Add(item);
            }
            items.Add(group);
        }
    }
    private void StepsList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None) { DeleteStep_Click(sender, e); e.Handled = true; }
    }

    private void Steps_SelectionChanged(object sender, SelectionChangedEventArgs e) { NoteSelectionDuringRun(); RevealStep(Selected); BindStepEditor(); UpdateHelp(); RefreshNests(); RefreshLogicSummaries(); }
    private void Kind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CurrentEditStep is { Kind: "agent", TimeoutMs: 10000 } step) step.TimeoutMs = 300000;
        UpdateHelp();
    }
    private void UpdateHelp()
    {
        if (ActionHelp == null) return;
        var kind = (KindBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? CurrentEditStep?.Kind;
        ActionHelp.Text = Actions.FirstOrDefault(a => a.Kind == kind).Help ?? "Select a step to edit it.";
        if (LogicPanel != null) { LogicPanel.Visibility = kind != null && WorkflowLogic.IsNewKind(kind) ? Visibility.Visible : Visibility.Collapsed; HistoryButton.Visibility = kind == "changeDetect" ? Visibility.Visible : Visibility.Collapsed; }
        UpdateApiValueEditor();
    }

    private async void TestSelector_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (Selected == null || string.IsNullOrWhiteSpace(Selected.Selector)) return;
        if (!StudioBrowserRunning) { Log("Open the step's page first, then test its target."); return; }
        using var lease = await StudioLeaseAsync("test a target");
        var result = await _engine.ExecuteScriptAsync($"window.__autoweaver.resolve({JsonSerializer.Serialize(Selected.Selector)})");
        using var parsed = JsonDocument.Parse(result);
        var t = parsed.RootElement;
        if (t.ValueKind == JsonValueKind.String) { Log("Selector result: " + t.GetString()); return; }
        int count = t.TryGetProperty("count", out var countValue) ? countValue.GetInt32() : 0;
        var readiness = count == 1 ? t.TryGetProperty("obscured", out var blocked) && blocked.GetBoolean() ? "Target is covered by another element." : t.TryGetProperty("visible", out var visible) && !visible.GetBoolean() ? "Target is hidden." : "Target is exposed." : "Use a selector matching exactly one element.";
        Log($"Selector test: {count} matching element(s). " + readiness);
        // The inspector owns highlighting; selector tests never draw a substitute cursor.
    });

    private void Up_Click(object sender, RoutedEventArgs e) { if (StepsEditable && StepsList.SelectedIndex > 0) _workflow.Steps.Move(StepsList.SelectedIndex, StepsList.SelectedIndex - 1); }
    private void Down_Click(object sender, RoutedEventArgs e) { if (StepsEditable && StepsList.SelectedIndex >= 0 && StepsList.SelectedIndex < _workflow.Steps.Count - 1) _workflow.Steps.Move(StepsList.SelectedIndex, StepsList.SelectedIndex + 1); }
    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (!StepsEditable || Selected == null) return;
        var copy = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(Selected, Json), Json)!;
        copy.Id = Guid.NewGuid().ToString("N"); copy.Label += " (copy)"; AddStep(copy);
    }
    private void DeleteStep_Click(object sender, RoutedEventArgs e)
    {
        // During a run any step but the one executing now can be deleted, at once (MainWindow.LiveEdits.cs).
        if (_running && Selected != null) { DeleteStepsDuringRun(SelectedSteps()); return; }
        if (!StepsEditable || Selected == null) return;
        if (LiveEditGrouping.RemoveSteps(_workflow, SelectedSteps()) is { } kept) Log("Groups: " + kept);   // the grouping service's transaction
        PruneNests(); RefreshNests(); RefreshGroups();
    }

    private async void Run_Click(object sender, RoutedEventArgs e) => await RunAsync(_workflow.Steps.ToList());

    private void TargetContext_Click(object sender, RoutedEventArgs e)
    {
        if (!StepsEditable || CurrentEditStep is not { } step) return;
        var related = !_running ? QuestionMatching.RelatedSteps(step, _workflow.Steps) : [];
        var editor = new StepTargetWindow(step, _engine.OpenPageIdentityAsync, related.Count) { Owner = this };
        if (editor.ShowDialog() == true)
        {
            if (editor.ApplyQuestionToRelated)
            {
                foreach (var other in related) other.Question = step.Question is { } rule ? new() { Pattern = rule.Pattern, Prefix = rule.Prefix } : null;
                Log($"Updated the question rule on {related.Count} related step(s); their answers and selectors were kept.");
            }
            _dirty = true;
        }
    }
    private async void RunStep_Click(object sender, RoutedEventArgs e) { if (Selected != null) await RunAsync([Selected], _debugSession, _debugSession); }
    private async void RunFrom_Click(object sender, RoutedEventArgs e) { if (Selected != null) await RunAsync(_workflow.Steps.Skip(StepsList.SelectedIndex).ToList(), _debugSession, _debugSession); }

    private async Task RunAsync(List<WorkflowStep> steps, bool debug = false, bool reuseDebugSession = false, int? repeatCount = null)
    {
        if (!Editable) return;
        await Guard(async () =>
        {
            Keyboard.ClearFocus();
            if (steps.Count(s => s.Enabled) == 0) { Log("Add or enable at least one step to run."); return; }
            // The run holds the browser from start to end, pauses included (a paused run keeps its page).
            using var lease = await StudioLeaseAsync(debug ? "debug run" : "workflow run");
            WorkflowStore.Validate(_workflow);
            if (steps.Count == _workflow.Steps.Count && !RunSelfTestOnLoad)
                foreach (var problem in WorkflowLogic.MisplacedNavigationWaits(_workflow.Steps).AsEnumerable().Reverse())
                {
                    var answer = UiDialog.Show(this, problem.Message + "\n\nYes: move it and run.   No: run as it is.   Cancel: do not run.", "AutoWeaver · Wait for page navigation is in the wrong place", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                    if (answer == MessageBoxResult.Cancel) { Log("Replay cancelled before starting."); return; }
                    if (answer != MessageBoxResult.Yes) { Log("Running with the navigation wait where it is: " + problem.Message); continue; }
                    _workflow.Steps.Move(problem.StepIndex, problem.MoveAfterIndex);
                    _dirty = true;
                    Log($"Moved '{_workflow.Steps[problem.MoveAfterIndex].Label}' below '{_workflow.Steps[problem.MoveAfterIndex - 1].Label}'.");
                    steps = _workflow.Steps.ToList();
                }
            if (!int.TryParse(RepeatBox.Text, out var repeats) || repeats is < 1 or > 100) throw new InvalidOperationException("Repeat count must be between 1 and 100.");
            if (reuseDebugSession) repeats = 1;
            if (repeatCount is int requested) repeats = requested;
            // Someone started this run by hand, so a changed website pauses for a repair instead of failing.
            var options = new ReplayOptions { RepeatCount = repeats, Speed = _speed, PauseForRepair = !RunSelfTestOnLoad };
            ApplyMouseMode(options);
            foreach (var line in VariablesBox.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Trim().Split('=', 2);
                if (parts.Length != 2 || !Regex.IsMatch(parts[0].Trim(), "^[A-Za-z_][A-Za-z0-9_]*$")) throw new InvalidOperationException("Variables use one name=value per line.");
                options.Variables[parts[0].Trim()] = parts[1];
            }
            // Variables the workflow sets itself (Set variable steps, condition branches, Data Fetch fields) need no input.
            // The same check runs again on Resume, for variables added while paused (MainWindow.ResumeEdits.cs).
            var missing = WorkflowVariables.MissingInputs(steps, options.Variables.Keys, RuntimeBindings);
            if (missing.Count > 0)
            {
                var dialog = new VariableDialog(missing) { Owner = this };
                if (dialog.ShowDialog() != true) { Log("Replay cancelled before starting."); return; }
                foreach (var pair in dialog.Values) options.Variables[pair.Key] = pair.Value;
                RememberPromptedValues(dialog.Values);
            }
            await _engine.SetInspectingAsync(false); _inspecting = false;
            if (_debugSession && !reuseDebugSession) { await EndRunConnectionAsync(true); _debugSession = false; }
            if (debug && !reuseDebugSession) StartDebugTrace();
            _engine.DebugTrace = debug ? _debugTrace : null;
            _running = true; _runCancellation = new CancellationTokenSource(); UpdateControls();
            BrowserHint.Text = MouseModeHint;
            if (!reuseDebugSession) BeginRunConnection();
            var succeeded = false;
            var runStarted = DateTimeOffset.UtcNow; Exception? runFailure = null;
            var runScope = debug ? "debug" : steps.Count == _workflow.Steps.Count ? "all" : "partial";
            try
            {
                foreach (var step in _workflow.Steps) step.Status = "";
                var run = new Workflow { Id = _workflow.Id, Name = _workflow.Name, StartUrl = _workflow.StartUrl, Nests = _workflow.Nests.ToList(), Groups = _workflow.Groups.ToList(), NaturalScrolling = _workflow.NaturalScrolling, ConsolePolicy = _workflow.ConsolePolicy, Steps = new ObservableCollection<WorkflowStep>(steps) };
                _editingRun = run;
                _runExcludedIds = _workflow.Steps.Where(s => !steps.Contains(s)).Select(s => s.Id).ToHashSet();
                _engine.LiveEdits = new StudioLiveEdits(this, run);   // edits made during the run reach it at step boundaries
                Log($"Running {steps.Count(s => s.Enabled)} steps, {repeats} repetition(s).");
                await ReplayWithVpnRecoveryAsync(run, options, async (iteration, token, arm) =>
                {
                    if (reuseDebugSession) { arm(); token.ThrowIfCancellationRequested(); return; }
                    await PrepareRunConnectionAsync(iteration, token);
                    arm();
                    if (debug) _engine.ReportMetadata = _engine.ReportMetadata with { RunMode = "debug" };
                    var first = StepNests.Slots(run, run.Steps).FirstOrDefault();
                    if (first is not { Nest: null } || first.Steps[0] is not { Kind: "navigate", Value: not "checkpoint" })
                        await _engine.NavigateAsync(run.StartUrl, token);
                }, () => reuseDebugSession = false);
                succeeded = true;
                Log("Workflow completed successfully.");
            }
            catch (Exception ex) { runFailure = ex; throw; }
            finally
            {
                RecordLastRun(runStarted, runScope, repeats, succeeded, _runCancellation.IsCancellationRequested || runFailure is OperationCanceledException, runFailure);
                _debugSession = debug && !_runCancellation.IsCancellationRequested && !_runConnectionLost;
                if (!_debugSession) await EndRunConnectionAsync(succeeded);
                else
                {
                    BrowserHint.Text = "Debug session open · Record here adds live actions · Review is offline · Stop ends this session.";
                    Log("Debug session stays open. Record here to add actions, Run from this step to continue live, or Review to replay captures offline. Stop releases the VPN session.");
                }
                _engine.LiveEdits = null;
                _editingRun = null;
                _running = false; _runCancellation.Dispose(); _runCancellation = null; options.Variables.Clear();
                ApplyRunningDraftIfDone();   // an edit of the last running step is kept
                Execution.RunEnded(succeeded);
                UpdateControls();
                _lastRunSucceeded = succeeded;
                CompleteRepairRun(succeeded);
            }
        });
    }

    /// <summary>
    /// Older recordings stored passwords as {{name}} placeholders. Whatever is typed into the prompt is written
    /// into those steps and saved, so the same workflow never asks again.
    /// </summary>
    private void RememberPromptedValues(IReadOnlyDictionary<string, string> values)
    {
        var changed = 0;
        foreach (var step in _workflow.Steps)
        {
            if (step.IsApiValue || step.Kind == "extract") continue;
            var match = Regex.Match(step.Value, @"^\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}$");
            if (match.Success && values.TryGetValue(match.Groups[1].Value, out var value)) { step.Value = value; changed++; }
        }
        if (changed == 0) return;
        try { CaptureEditorState(); _store.Save(_workflow); _dirty = false; RefreshLibrary(); Log($"Saved the entered value(s) into {changed} step(s); this workflow won't ask again."); }
        catch (Exception ex) { Log("Values were used for this run but could not be saved: " + ex.Message); }
    }

    /// <summary>The Pause / Resume button and Run › Pause: the same command as Control (MainWindow.ExecutionControl.cs).</summary>
    private async void Pause_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!_running) return;
        await TogglePauseAsync(ReferenceEquals(sender, PauseMenuItem) ? ExecutionCommandSource.Menu : ExecutionCommandSource.Button);
    });
    private async void Stop_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!_running && !_engine.IsRecording && !_debugSession) return;
        if (_engine.IsRecording) await _engine.StopRecordingAsync();
        _recordInsertIndex = null;
        if (!_running && _debugSession) { _debugSession = false; await EndRunConnectionAsync(true); UpdateControls(); return; }
        _runCancellation?.Cancel(); _engine.Stop();
        Log("Stopped.");
    });

    private async void Go_Click(object sender, RoutedEventArgs e) => await NavigateFromAddress();
    private async void Address_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        // Ctrl+Enter completes a single word to www.word.com, as in other browsers.
        await NavigateFromAddress(completeDotCom: Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }
    /// <summary>Opens what was typed: a local file path, a full address, a domain (over HTTPS) or else a Google search.</summary>
    private async Task NavigateFromAddress(bool completeDotCom = false) => await Guard(async () =>
    {
        if (_running) return;
        var typed = AddressBox.Text.Trim();
        var url = System.IO.Path.IsPathFullyQualified(typed) && !typed.Contains("://") ? LocalPage.FromPath(typed) : AddressInput.Resolve(typed, completeDotCom);
        if (url == null) return;
        AddressBox.Text = url;
        using var lease = await StudioLeaseAsync("open " + (Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "a page"));
        await _engine.NavigateAsync(url);
    });
    private async void Back_Click(object sender, RoutedEventArgs e) => await Guard(async () => { if (!_running && _ready && StudioBrowserRunning && Browser.LiveCore().CanGoBack) await _engine.BackAsync(); });
    private async void Reload_Click(object sender, RoutedEventArgs e) => await Guard(async () => { if (!_running && _ready) await _engine.ReloadAsync(); });

    private bool SaveBeforeSwitch()
    {
        if (_debugSession) { Log("Stop the open debug session before switching workflows. You can still save or edit this workflow."); return false; }
        if (_running || _engine.IsRecording) { Log("Finish recording or stop the run before switching workflows."); return false; }
        if (!_dirty || _workflow.Steps.Count == 0) return true; // A blank workflow has nothing to keep.
        try { CaptureEditorState(); _store.Save(_workflow); Log("Saved current workflow."); RefreshLibrary(); return true; }
        catch (Exception ex) { Log("Could not save current workflow: " + ex.Message); return false; }
    }

    /// <summary>Clears the editor for a new recording. Nothing is created or listed until the first step is recorded or added.</summary>
    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveBeforeSwitch()) return;
        if (_workflow.Steps.Count == 0) { Log("Press Record to start a new workflow."); return; }
        SetWorkflow(BlankWorkflow());
        Log("Press Record to start a new workflow. It is created when its first step is recorded.");
    }
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_workflow.Steps.Count == 0) { Log("Nothing to save yet: record or add a step first."); return; }
        try { Keyboard.ClearFocus(); CaptureEditorState(); _store.Save(_workflow); _dirty = false; RefreshLibrary(); Log("Workflow saved locally."); }
        catch (Exception ex) { _ = WhatsAppAlerts.NotifyAsync("Cannot save workflow", ex, Log); UiDialog.Show(this, ex.Message, "Cannot save workflow"); }
    }
    private void RefreshLibrary()
    {
        if (_closing) return;
        var first = !_libraryLoaded; _libraryLoaded = true;
        var removed = 0;
        if (first)
        {
            // Empty "Untitled workflow" files left by earlier versions are removed once per session.
            try
            {
                // The schedule list may not be loaded yet this early: read the saved schedules too.
                var scheduled = _schedules.Concat(_scheduleStore.Load()).Select(schedule => schedule.WorkflowId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                removed = _store.DeleteEmptyUntitled(scheduled.Contains);
            }
            catch (Exception ex) { Log("Empty workflows could not be cleaned up: " + ex.Message); }
            var warnings = _store.Warnings.ToList();
            foreach (var warning in warnings) Log(warning);
        }
        _switching = true;
        try { _library.Clear(); _unsavedEntry = null; foreach (var flow in _store.LoadAll()) _library.Add(flow); }
        finally { _switching = false; }
        foreach (var warning in _store.Warnings) Log(warning);
        if (removed > 0) Log($"Removed {removed} empty untitled workflow{(removed == 1 ? "" : "s")}.");
        // On start, reopen the workflow that was open last time (else the most recently saved one), never an empty
        // "Untitled workflow". The empty editor has no steps, so there is nothing to lose by replacing it.
        if (first && _workflow.Steps.Count == 0 && !_running && !_engine.IsRecording && _library.Count > 0)
        {
            var last = LastOpenWorkflowId();
            SetWorkflow(_library.FirstOrDefault(flow => flow.Id == last) ?? _library[0]);
            return;
        }
        SyncLibrarySelection();
    }

    private static string LastWorkflowFile => System.IO.Path.Combine(AppPaths.DataRoot, "last-workflow.txt");
    private static string? LastOpenWorkflowId()
    {
        try { return File.Exists(LastWorkflowFile) ? File.ReadAllText(LastWorkflowFile).Trim() : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
    /// <summary>Remembers which saved workflow is open, so the next start reopens it.</summary>
    private void RememberOpenWorkflow(Workflow workflow)
    {
        if (RunSelfTestOnLoad || workflow.Steps.Count == 0 || !Guid.TryParse(workflow.Id, out _)) return;
        try { Directory.CreateDirectory(AppPaths.DataRoot); File.WriteAllText(LastWorkflowFile, workflow.Id); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Only a convenience. */ }
    }
    private bool _libraryLoaded;
    private Workflow? _unsavedEntry;
    /// <summary>
    /// Keeps the open workflow in the dropdown (as the live instance, so renames and step counts update)
    /// and selected. A new, not yet saved workflow is listed until another one is opened.
    /// </summary>
    private void SyncLibrarySelection()
    {
        if (LibraryList == null) return;
        _switching = true;
        try
        {
            if (_unsavedEntry != null && !ReferenceEquals(_unsavedEntry, _workflow)) { _library.Remove(_unsavedEntry); _unsavedEntry = null; }
            var index = -1;
            for (var i = 0; i < _library.Count; i++) if (_library[i].Id == _workflow.Id) { index = i; break; }
            // A blank workflow is not a workflow yet: it is not listed until its first step.
            if (index < 0 && _workflow.Steps.Count == 0) { LibraryList.SelectedItem = null; return; }
            if (index < 0) { _library.Insert(0, _workflow); _unsavedEntry = _workflow; }
            else if (!ReferenceEquals(_library[index], _workflow)) _library[index] = _workflow;
            LibraryList.SelectedItem = _workflow;
        }
        finally { _switching = false; }
    }
    private void Library_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_switching || LibraryList.SelectedItem is not Workflow flow || ReferenceEquals(flow, _workflow)) return;
        if (flow.Id != _workflow.Id && SaveBeforeSwitch()) SetWorkflow(flow);
        else SyncLibrarySelection();
    }
    private void OpenLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (!LibraryList.IsEnabled) return;
        if (SidePanel.Visibility != Visibility.Visible) SetSidePanel(true);
        LibraryList.IsDropDownOpen = true;
    }
    private void Import_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveBeforeSwitch()) return;
        var dialog = new OpenFileDialog { Filter = "AutoWeaver workflow (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        try { SetWorkflow(_store.Import(dialog.FileName)); RefreshLibrary(); Log("Workflow imported. Review its steps before running."); }
        catch (Exception ex) { _ = WhatsAppAlerts.NotifyAsync("Cannot import workflow", ex, Log); UiDialog.Show(this, ex.Message, "Cannot import workflow"); }
    }
    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "AutoWeaver workflow (*.json)|*.json|Playwright script (*.mjs)|*.mjs", FileName = string.Concat(_workflow.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)), AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            Keyboard.ClearFocus();
            if (dialog.FilterIndex == 2) File.WriteAllText(dialog.FileName, ScriptExporter.ToPlaywright(_workflow, _browserSettings.SelectedProfile?.UserAgent)); else _store.Export(_workflow, dialog.FileName);
            Log("Exported: " + dialog.FileName);
        }
        catch (Exception ex) { _ = WhatsAppAlerts.NotifyAsync("Cannot export workflow", ex, Log); UiDialog.Show(this, ex.Message, "Cannot export workflow"); }
    }
    private void DeleteWorkflow_Click(object sender, RoutedEventArgs e)
    {
        if (!Editable) return;
        var doomed = _workflow;
        var name = string.IsNullOrWhiteSpace(doomed.Name) ? "this workflow" : $"‘{doomed.Name}’";
        if (UiDialog.Show(this, $"Delete the saved workflow {name}?", "Delete workflow", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { DeleteCurrentWorkflow(); }
        catch (Exception ex)
        {
            Log("Could not delete the workflow: " + ex.Message);
            UiDialog.Show(this, ex.Message, "Cannot delete workflow", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Deletes the open workflow and its schedule, confirms the file is gone, and leaves the editor empty. Throws on failure.</summary>
    private void DeleteCurrentWorkflow()
    {
        var doomed = _workflow;
        var name = string.IsNullOrWhiteSpace(doomed.Name) ? "the workflow" : $"‘{doomed.Name}’";
        {
            DeleteSchedule(doomed.Id);
            _store.Delete(doomed);
            // Confirm it is really gone (an open file or a permission problem must not pass silently).
            if (_store.LoadAll().Any(flow => flow.Id == doomed.Id)) throw new IOException("The workflow file is still there. Close anything that has it open, then try again.");
            // Nothing else is opened in its place: another workflow with a similar name would look as if the delete failed.
            SetWorkflow(BlankWorkflow()); RefreshLibrary();
            BrowserHint.Text = $"Deleted {name}. Open another workflow from the list, or press Record to start a new one.";
            ShowState($"●  Deleted {name}");
            Log($"Deleted {name}, together with its schedule.");
        }
    }
    /// <summary>Settings → AI connection: the hosted model (endpoint, model, API key) that Autonomous task steps use.</summary>
    private void AiConnection_Click(object sender, RoutedEventArgs e)
    {
        if (!Editable) return;
        Keyboard.ClearFocus();
        new HostedModelWindow { Owner = this }.ShowDialog();
    }
    /// <summary>Run → Natural mouse-wheel scrolling, for the open workflow (saved with it, used by scheduled runs too).</summary>
    private void NaturalScroll_Click(object sender, RoutedEventArgs e)
    {
        if (!Editable) { NaturalScrollMenuItem.IsChecked = _workflow.NaturalScrolling; return; }
        _workflow.NaturalScrolling = NaturalScrollMenuItem.IsChecked;
        _dirty = true;
        Log(_workflow.NaturalScrolling ? "Natural mouse-wheel scrolling on for this workflow: slower, human-like scrolling." : "Fast scrolling for this workflow (the default).");
    }
    /// <summary>Run › Page errors during runs, for the open workflow (saved with it; both engines apply it).</summary>
    private void ConsolePolicy_Click(object sender, RoutedEventArgs e)
    {
        if (!Editable) { Log("Stop the run or recording before changing this workflow's settings."); return; }
        var window = new ConsolePolicyWindow(_workflow.ConsolePolicy) { Owner = this };
        if (window.ShowDialog() != true) return;
        _workflow.ConsolePolicy = window.Result;
        _dirty = true;
        Log(window.Result == null ? "Page errors during runs: ignored (the default); they are still listed in the Network panel."
            : $"Page errors during runs: {window.Result.Default switch { "fail" => "fail the step", "warn" => "warn in the run log", _ => "ignored" }}{(window.Result.Rules.Count > 0 ? $", with {window.Result.Rules.Count} exception(s)" : "")}.");
    }
    /// <summary>Agents menu: one window, opened at the chosen section.</summary>
    private void LocalAi_Click(object sender, RoutedEventArgs e) { Keyboard.ClearFocus(); new LocalAiWindow { Owner = this }.ShowDialog(); }
    private void AiAgents_Click(object sender, RoutedEventArgs e)
    {
        Keyboard.ClearFocus();
        new AiCompletionAgentsWindow(StudioAiRoute, (sender as MenuItem)?.Tag as string ?? "Overview") { Owner = this }.ShowDialog();
    }
    /// <summary>The Studio's own protected connection for AI requests from the window (none while the gateway is blocked).</summary>
    private (Uri? Gateway, string Description) StudioAiRoute()
    {
        var mode = _engine.Proxy.Mode;
        var description = mode switch
        {
            BrowserProxyMode.Socks5 => "the VPN tunnel",
            BrowserProxyMode.Upstream => _engine.Proxy.Upstream?.ToString() ?? "a proxy",
            BrowserProxyMode.Direct => "Direct Internet (no VPN)",
            _ => "not connected (blocked)",
        };
        return (mode == BrowserProxyMode.Blocked || !Uri.TryCreate(_engine.Proxy.ProxyUri, UriKind.Absolute, out var uri) ? null : uri, description);
    }
    /// <summary>Settings → Browser & engine updates.</summary>
    private void EngineUpdates_Click(object sender, RoutedEventArgs e) => new EngineUpdatesWindow { Owner = this }.ShowDialog();
    /// <summary>Settings → Jobs server: run reports, which runs send screenshots, and schedule sharing with the website.</summary>
    private void JobsServer_Click(object sender, RoutedEventArgs e)
    {
        Keyboard.ClearFocus();
        if (new JobsServerWindow { Owner = this }.ShowDialog() != true) return;
        Log("Jobs server settings saved. They apply from the next run.");
        // Show (or clear) the schedule on the website straight away.
        SchedulePublisher.Publish(_schedules, "studio", force: true);
    }
    private void Folder_Click(object sender, RoutedEventArgs e) { Directory.CreateDirectory(_store.DirectoryPath); Process.Start(new ProcessStartInfo("explorer.exe", _store.DirectoryPath) { UseShellExecute = true }); }
    private void BrowserSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!Editable || _inspecting) return;
        new BrowserSettingsWindow(_engine, _browserSettingsStore, _browserSettings, settings =>
        {
            _browserSettings = settings;
            Log("Browser settings saved. User agent: " + settings.SelectedProfile!.Name + "; tracking protection: " + settings.TrackingProtectionLevel + ".");
        }) { Owner = this, ProxyBrowse = UseBrowsingProxyAsync, AcquireBrowser = purpose => StudioLeaseAsync(purpose) }.ShowDialog();
        _ = _studioLifecycle.ReleaseIfUnusedAsync("browser settings closed");
        PopulateRunVpn(); // Servers may have been imported, renamed or removed.
        SyncMouseModeMenu();
    }
    private async void Screenshot_Click(object sender, RoutedEventArgs e) => await Guard(async () =>
    {
        if (!_ready) return;
        if (!StudioBrowserRunning) { Log("No page is open to capture."); return; }
        using var lease = await StudioLeaseAsync("screenshot");
        var dialog = new SaveFileDialog { Filter = "PNG screenshot (*.png)|*.png", FileName = $"AutoWeaver-{DateTime.Now:yyyyMMdd-HHmmss}.png" };
        if (dialog.ShowDialog(this) == true) { await _engine.CaptureScreenshotAsync(dialog.FileName); Log("Screenshot saved: " + dialog.FileName); }
    });
    private void ClearLog_Click(object sender, RoutedEventArgs e) { LogBox.Document.Blocks.Clear(); _pendingLog.Clear(); _logLength = _logLines = 0; }

    // ── Menu, toolbar and keyboard ────────────────────────────────────────────
    private static readonly double[] Speeds = [0.5, 1, 2, 4];
    private double _speed = 1;
    private void SetSpeed(double speed)
    {
        _speed = speed;
        var label = speed.ToString("0.#", CultureInfo.InvariantCulture) + "×";
        SpeedButton.Content = label;
        foreach (MenuItem item in SpeedMenu.Items) item.IsChecked = Equals(item.Header, label);
    }
    private string MouseMode => MouseModes.Normalize(_browserSettings.MouseMode);

    private void ApplyMouseMode(ReplayOptions options)
    {
        options.UseWindowsCursor = MouseMode != MouseModes.BrowserOnly;
        options.AdaptiveInput = MouseMode == MouseModes.Automatic;
    }

    private string MouseModeHint => MouseMode switch
    {
        MouseModes.RealOnly => "Real mouse · keep this window in front · Control plays or pauses · Alt records a step here · F8 stops immediately.",
        MouseModes.BrowserOnly => "Browser input · you can use other apps · Control plays or pauses, Alt records a step here and F8 stops while AutoWeaver is active.",
        _ => "Automatic input · real mouse while AutoWeaver is in front, browser input otherwise · Control plays or pauses · Alt records a step here · F8 stops.",
    };

    private void SyncMouseModeMenu()
    {
        MouseAutoMenuItem.IsChecked = MouseMode == MouseModes.Automatic;
        MouseRealMenuItem.IsChecked = MouseMode == MouseModes.RealOnly;
        MouseBrowserMenuItem.IsChecked = MouseMode == MouseModes.BrowserOnly;
    }

    private void MouseMode_Click(object sender, RoutedEventArgs e)
    {
        if (_running) { Log("Change the mouse input after this run finishes."); SyncMouseModeMenu(); return; }
        var previous = _browserSettings.MouseMode;
        _browserSettings.MouseMode = MouseModes.Normalize(((MenuItem)sender).Tag?.ToString());
        try { if (!RunSelfTestOnLoad) _browserSettingsStore.Save(_browserSettings); }
        catch (Exception ex) { _browserSettings.MouseMode = previous; Log("Could not save the mouse input: " + ex.Message); }
        SyncMouseModeMenu();
        Log("Mouse input: " + MouseModeHint);
    }

    private void Speed_Click(object sender, RoutedEventArgs e) => SetSpeed(double.Parse(((MenuItem)sender).Tag.ToString()!, CultureInfo.InvariantCulture));
    private void SpeedCycle_Click(object sender, RoutedEventArgs e) => SetSpeed(Speeds[(Array.IndexOf(Speeds, _speed) + 1) % Speeds.Length]);

    private GridLength _sideWidth = new(360);
    private void SetSidePanel(bool visible)
    {
        if (visible == (SidePanel.Visibility == Visibility.Visible)) return;
        if (!visible) _sideWidth = SideColumn.Width;
        SidePanel.Visibility = SideSplitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SideColumn.MinWidth = visible ? 280 : 0;
        SideColumn.Width = visible ? _sideWidth : new GridLength(0);
        SidePanelMenuItem.IsChecked = visible;
        QueueLogFlush();
    }
    private void ToggleSidePanel_Click(object sender, RoutedEventArgs e) => SetSidePanel(SidePanel.Visibility != Visibility.Visible);
    private void ShowTab(int index) { SetSidePanel(true); SideTabs.SelectedIndex = index; }
    private void ShowTab_Click(object sender, RoutedEventArgs e) => ShowTab(int.Parse(((MenuItem)sender).Tag.ToString()!, CultureInfo.InvariantCulture));
    private void SideTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, SideTabs)) return;
        QueueLogFlush();
        if (SideTabs.SelectedItem == NetworkTab) RefreshNetworkPanel();
    }

    private void FocusAddress_Click(object sender, RoutedEventArgs e) { if (!AddressBox.IsEnabled) return; AddressBox.Focus(); AddressBox.SelectAll(); }
    private async void CheckIp_Click(object sender, RoutedEventArgs e) => await RefreshPublicIpAsync();
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();
    private void ScheduleStatus_Click(object sender, MouseButtonEventArgs e) => Schedule_Click(sender, e);
    private void About_Click(object sender, RoutedEventArgs e) => new AboutWindow(_store.DirectoryPath) { Owner = this }.ShowDialog();

    private void EngineStatus_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => About_Click(sender, e);

    private System.Windows.Threading.DispatcherTimer? _engineUpdateTimer;

    /// <summary>Shows the engine update state in the status bar, checks now and then twice a day.</summary>
    private void StartEngineUpdateChecks()
    {
        void OnChanged(EngineUpdateResult result) { if (!_closing && !Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => { if (!_closing) ShowEngineStatus(result); }); }
        EngineUpdateService.Changed += OnChanged;
        _engineUpdateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(12) };
        _engineUpdateTimer.Tick += (_, _) => _ = EngineUpdateService.CheckAsync(_windowLifetime.Token);
        Closed += (_, _) => { EngineUpdateService.Changed -= OnChanged; _engineUpdateTimer.Stop(); };
        ShowEngineStatus(EngineUpdateService.Current);
        EngineStatus.Visibility = Visibility.Visible;
        _engineUpdateTimer.Start();
        _ = EngineUpdateService.CheckAsync(_windowLifetime.Token);
    }

    private static readonly System.Windows.Media.Brush EngineUpToDate = StateBrush(0x55D98A), EngineUpdateAvailable = StateBrush(0xF5C96B);

    private void ShowEngineStatus(EngineUpdateResult result)
    {
        var engine = EngineUpdateService.EngineName;
        var installed = EngineUpdateService.InstalledVersion?.ToString(3) ?? "unknown version";
        var latest = result.Latest?.ToString(3);
        var muted = (System.Windows.Media.Brush)FindResource("Muted");
        (EngineStatus.Text, EngineStatus.Foreground, EngineStatusIcon.Data) = result.State switch
        {
            EngineUpdateState.UpToDate => ("Up to date", EngineUpToDate, (System.Windows.Media.Geometry)FindResource("Fi.checkmark_circle_20_regular")),
            EngineUpdateState.UpdateAvailable => ("Update available", EngineUpdateAvailable, (System.Windows.Media.Geometry)FindResource("Fi.arrow_download_20_regular")),
            EngineUpdateState.Failed => ("Update check failed", muted, (System.Windows.Media.Geometry)FindResource("Fi.info_20_regular")),
            _ => ("Checking for updates", muted, (System.Windows.Media.Geometry)FindResource("Fi.arrow_sync_20_regular"))
        };
        var checkedAt = result.CheckedAt is { } at ? $"\nChecked {at:g}" : "";
        EngineStatus.ToolTip = result.State switch
        {
            EngineUpdateState.UpToDate => $"Automation engine: {engine} {installed}. This is the latest release.{checkedAt}\nClick for details.",
            EngineUpdateState.UpdateAvailable => $"Automation engine: {engine} {installed}. {engine} {latest} is available.{checkedAt}\nClick for details.",
            EngineUpdateState.Failed => $"Automation engine: {engine} {installed}. Could not check for updates: {result.Error}{checkedAt}\nClick to try again from About.",
            _ => $"Automation engine: {engine} {installed}. Checking for updates…"
        };
    }

    /// <summary>Window-wide shortcuts. Also receives accelerator keys forwarded by the browser control.</summary>
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // While a Studio run goes, Alt alone records a step here (read from Windows): it must not open the menu bar.
        if (SuppressAltMenu(e)) { e.Handled = true; return; }
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        RoutedEventArgs args = new();
        Action? action = (mods, key) switch
        {
            (ModifierKeys.Control, Key.Space) => PauseShortcut,
            (ModifierKeys.Control, Key.N) => () => New_Click(this, args),
            (ModifierKeys.Control, Key.O) => () => OpenLibrary_Click(this, args),
            (ModifierKeys.Control, Key.S) => () => Save_Click(this, args),
            (ModifierKeys.Control, Key.B) => () => ToggleSidePanel_Click(this, args),
            (ModifierKeys.Control, Key.L) => () => FocusAddress_Click(this, args),
            (ModifierKeys.Control, Key.D1) => () => ShowTab(0),
            (ModifierKeys.Control, Key.D2) => () => ShowTab(1),
            (ModifierKeys.Control, Key.D3) => () => ShowTab(2),
            (ModifierKeys.Control, Key.D) when StepsList.IsKeyboardFocusWithin || !IsTextInputFocused() => () => Duplicate_Click(this, args),
            (ModifierKeys.Alt, Key.Up) => () => Up_Click(this, args),
            (ModifierKeys.Alt, Key.Down) => () => Down_Click(this, args),
            (ModifierKeys.Alt, Key.Left) => () => Back_Click(this, args),
            (ModifierKeys.None, Key.F5) => () => Run_Click(this, args),
            (ModifierKeys.None, Key.F8) => () => Stop_Click(this, args),
            _ => null
        };
        if (action == null) return;
        e.Handled = true;
        action();
    }
    private static bool IsTextInputFocused() => Keyboard.FocusedElement is TextBox;

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (DeferCloseForAgentTask(e)) return;   // an agent task runs: stopped and its browser closed first (MainWindow.AiMode.cs)
        if (RunSelfTestOnLoad) return; // Fixture recordings must never enter the user's workflow library.
        ShutdownLog.Begin("Close requested");
        if (_running || _engine.IsRecording)
        {
            if (UiDialog.Show(this, "Stop the current session and close AutoWeaver?", "Session in progress", MessageBoxButton.YesNo) != MessageBoxResult.Yes) { e.Cancel = true; return; }
        }
        _runCancellation?.Cancel(); _engine.Stop();
        PersistViewState();
        if (_dirty && _workflow.Steps.Count > 0)
        {
            try { CaptureEditorState(); _store.Save(_workflow); }
            catch (Exception ex) { if (UiDialog.Show(this, "Your workflow could not be saved: " + ex.Message + "\nClose without saving?", "Unsaved workflow", MessageBoxButton.YesNo) != MessageBoxResult.Yes) e.Cancel = true; }
        }
        if (!e.Cancel) {
            if (!System.IO.File.Exists(System.IO.Path.Combine(_unattendedWorker.RootDirectory, "server-task.txt")))
            {
                try { _unattendedWorker.StopWorker(); ShutdownLog.Write("Asked the background worker to stop"); }
                catch (Exception ex) { Log("Worker shutdown request failed: " + ex.GetType().Name); ShutdownLog.Write("Worker stop request failed: " + ex.GetType().Name); }
            }
            else ShutdownLog.Write("Server Worker is installed: it keeps running (by design) so schedules run after sign-out");
            _closing = true; _ready = false; _windowLifetime.Cancel(); _ipTimer.Stop(); _scheduleTimer.Stop(); }
    }

    private async Task RunSelfTestAsync()
    {
        var output = Path.Combine(AppContext.BaseDirectory, "self-test-result.json");
        var passed = false;
        try
        {
            _running = true;
            UpdateControls();
            if (Environment.GetCommandLineArgs().Contains("--scheduled-retry-only")) await RunScheduledRetryChecksAsync();
            else if (LiveVpnCheckProfileId != null) await IntegrationChecks.RunBrowserVpnAsync(_engine, LiveVpnCheckProfileId);
            else if (TestEmergencyStop)
            {
                var stopped = false;
                try
                {
                    await _engine.ReplayAsync(new Workflow { Steps = new ObservableCollection<WorkflowStep> { new() { Kind = "wait", Label = "Press F8 to verify emergency stop", DelayMs = 60000 } } }, new ReplayOptions(), CancellationToken.None);
                }
                catch (OperationCanceledException) { stopped = true; }
                if (!stopped) throw new InvalidOperationException("F8 emergency stop was not received.");
            }
            else if (TestPauseKey) await PauseKeyChecks.RunAsync(_engine);
            else if (TestInputMode) await InputModeChecks.RunAsync(_engine, Browser);
            else if (TestWindowsCursor) await IntegrationChecks.RunWindowsCursorAsync(_engine, Browser);
            else await IntegrationChecks.RunAsync(_engine, Browser);
            File.WriteAllText(output, JsonSerializer.Serialize(new { passed = true, timestamp = DateTimeOffset.Now }));
            Log("Integration self-test passed.");
            passed = true;
        }
        catch (Exception ex) { File.WriteAllText(output, JsonSerializer.Serialize(new { passed = false, error = ex.ToString() })); Log("Integration self-test failed: " + ex.Message); }
        // The exit code says what the result file says: a failed self-test must never look like a success to a script.
        finally { _running = false; _dirty = false; Application.Current.Shutdown(passed ? 0 : 1); }
    }
}



