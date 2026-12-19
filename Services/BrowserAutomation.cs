using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Visible, cancellable browser recording and replay. All calls use the WebView dispatcher.</summary>
public sealed partial class BrowserAutomation : IDisposable
{
    // The Studio's WebView2 is created when an operation needs it and disposed when the Studio is empty again
    // (StudioBrowserHost / BrowserLifecycle); the engine itself (gateway, VPN, settings) lives for the window.
    private WebView2 _browser = null!;
    private WindowsCursor _cursor = null!;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly Regex Variable = new(@"\{\{([A-Za-z_][A-Za-z0-9_]*)\}\}", RegexOptions.Compiled);
    private static readonly HashSet<string> _kinds = new(StringComparer.Ordinal) { "navigate", "click", "fill", "type", "select", "scroll", "key", "move", "wait", "manual", "waitFor", "assertText", "extract", "screenshot", "doubleClick", "rightClick", "check", "uncheck", "back", "reload", "waitHidden", "waitText", "waitUrl", "drag",
        // Schema 3: logic, monitoring, data, download and API steps (shared executor; see BrowserAutomation.Logic.cs).
        "condition", "setVariable", "changeDetect", "dataFetch", "downloadFile", "apiRequest", "aiAgent" };
    private string _recorderScript = "", _bootstrapId = "";
    private bool _routeInitialised, _emptying;
    private string? _pendingTracking, _pendingUserAgent;
    private readonly List<Action> _browserSubscriptions = new();

    /// <summary>Adds a handler to the running browser and records how to remove it when the browser is released.</summary>
    private void Subscribe<T>(Action<EventHandler<T>> add, Action<EventHandler<T>> remove, EventHandler<T> handler)
    {
        add(handler);
        _browserSubscriptions.Add(() => remove(handler));
    }

    /// <summary>For the host (address bar, AI Mode): a removal to run when this browser is released.</summary>
    internal void OnRelease(Action remove) => _browserSubscriptions.Add(remove);

    private void ReleaseBrowserReferences()
    {
        _popupDownloadSink = null;
        ClosePopups();
        // A crashed WebView can lose its Core before the release callback.
        // The observer still owns a response reader and event subscriptions.
        foreach (var remove in _browserSubscriptions)
            try { remove(); } catch (Exception) { /* the browser may already be closed */ }
        _browserSubscriptions.Clear();
        Observations.EndBrowserSession();
        PrepareQuestionRecording();
        _lastRecorded = null;
        _lastRecordedUrl = "";
    }

    /// <summary>The browser process (true) or the page's renderer (false) ended unexpectedly. Raised on the UI thread.</summary>
    public event Action<bool>? BrowserLost;
    /// <summary>The running browser's process has ended: it must be released before anything else uses it.</summary>
    public bool BrowserGone => _browser.HasCrashed() || _browser.SafeCore() is { } core && BrowserCrashGuard.IsLost(core) && PageIsAppBlank;

    /// <summary>
    /// Network &amp; Console Intelligence for the Studio: requests, responses, failures and page errors of the running
    /// browser, linked to workflow steps. Lives for the window (history survives a browser release); observing starts
    /// with the browser and stops when it is released, so it never keeps a browser alive.
    /// </summary>
    public Services.Observation.ObservationHub Observations { get; } = new();
    /// <summary>Also observe the page's own console (the DevTools Runtime domain). Off by default: websites can detect it.</summary>
    public bool FullPageConsole { get; set; }
    private DateTimeOffset _actionStarted;
    private bool _localPageMode;
    internal bool WorkflowTrafficBlocked { get; private set; }
    internal void BlockWorkflowTraffic()
    {
        WorkflowTrafficBlocked = true;
        Proxy.Block();
        _browser.SafeCore()?.Stop();
    }
    internal void ReleaseWorkflowTraffic() => WorkflowTrafficBlocked = false;
    /// <summary>Returns the Studio to its empty state; the page is then blank because AutoWeaver made it so (see <see cref="PageIsAppBlank"/>).</summary>
    internal async Task CloseWorkflowPageAsync()
    {
        if (_browser.SafeCore() == null) { PageIsAppBlank = true; return; }
        _emptying = true;
        try { await NavigateOperationAsync(() => _browser.LiveCore().Navigate("about:blank"), CancellationToken.None); }
        finally { _emptying = false; }
        PageIsAppBlank = true;
    }

    /// <summary>
    /// True when no browser is running, or the page is about:blank because AutoWeaver emptied it (start-up, the end of a
    /// run with its own connection, "Close page"). Any other navigation clears it: a page the user opened, including an
    /// about:blank they typed, is a session to keep.
    /// </summary>
    public bool PageIsAppBlank { get; private set; } = true;

    /// <summary>True while a WebView2 is attached and initialised.</summary>
    public bool IsStarted => _browser.SafeCore() != null;

    /// <summary>The control the next <see cref="InitializeAsync"/> starts (a fresh one after every release).</summary>
    public void Attach(WebView2 control)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsStarted) throw new InvalidOperationException("Release the running browser before attaching another.");
        _browser = control; _cursor = new WindowsCursor(control); _bootstrapId = "";
    }

    /// <summary>
    /// Releases the Studio browser: detaches every handler, lets the host dispose the control, and waits (up to the
    /// timeout) for the browser process to exit, so the profile folder is free before the next start. Never while a
    /// recording or run is in progress. Returns false if the process did not exit in time (reported, not ignored).
    /// </summary>
    public async Task<bool> ReleaseAsync(Action disposeControl, TimeSpan timeout)
    {
        if (IsRecording || IsRunning) throw new InvalidOperationException("The browser is in use by a recording or a run.");
        var core = _browser.SafeCore();
        ReleaseBrowserReferences();
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (core != null)
        {
            core.WebMessageReceived -= OnWebMessage;
            core.NavigationStarting -= OnNavigationStarting;
            core.FrameNavigationStarting -= OnAiFrameNavigationStarting;
            core.NavigationCompleted -= OnNavigationCompleted;
            core.SourceChanged -= OnSourceChanged;
            core.NewWindowRequested -= OnNewWindowRequested;
            core.ContextMenuRequested -= OnContextMenuRequested;
            try
            {
                var environment = core.Environment;
                EventHandler<CoreWebView2BrowserProcessExitedEventArgs>? onExit = null;
                onExit = (_, _) => { exited.TrySetResult(); try { environment.BrowserProcessExited -= onExit; } catch (Exception) { } };
                environment.BrowserProcessExited += onExit;
            }
            catch (Exception) { exited.TrySetResult(); }
        }
        else exited.TrySetResult();
        disposeControl();
        _browser = null!; _cursor = null!; _bootstrapId = "";
        PageIsAppBlank = true;
        try { await exited.Task.WaitAsync(timeout); return true; }
        catch (TimeoutException) { Log?.Invoke("The Studio browser was released, but its process had not exited after " + timeout.TotalSeconds + " s."); return false; }
    }

    private string _defaultUserAgent = "";
    private bool _userAgentOverridden;
    private CancellationTokenSource? _runCancellation;
    private bool _navigating, _disposed, _preparingIteration;
    private long _navigationEpoch, _actionNavigationBaseline;
    private WorkflowStep? _followingCheckpoint, _checkpointAnchor;
    /// <summary>The workflow being replayed (for failure hints such as a misplaced navigation wait).</summary>
    private Workflow? _replayWorkflow;
    private static readonly Stopwatch SessionClock = Stopwatch.StartNew();
    /// <summary>Start-up timeline (first 30 s of the app session): environment, processes and every navigation event.</summary>
    internal static readonly List<string> StartupTimeline = new();
    internal static void Timeline(string what) { if (SessionClock.ElapsedMilliseconds < 30000 && StartupTimeline.Count < 300) lock (StartupTimeline) StartupTimeline.Add($"{SessionClock.ElapsedMilliseconds,6} ms {what}"); }
    private static string Shorten(string uri) => uri.Length > 80 ? uri[..80] + "…" : uri;
    /// <summary>Every WebView2 process failure seen in this app session (for diagnostics and the checks).</summary>
    internal static readonly List<string> ProcessFailures = new();
    private double _pointerX = 40, _pointerY = 40;
    private string _lastRecordedUrl = "";
    private ReplayOptions _options = new();
    /// <summary>This run's input style (pointer, typing, scrolling); replaced at the start of every run.</summary>
    private InputRhythm _rhythm = new();
    /// <summary>Where Screenshot steps and failure diagnostics are saved. Self-tests point this at their own temporary folder.</summary>
    public string CapturesDirectory { get; set; } = SessionCleanup.DefaultCapturesDirectory;
    private readonly HashSet<string> _apiRuntimeValues = new(StringComparer.Ordinal);
    private string? _stepInputValue;
    public event Action<WorkflowStep>? StepRecorded;
    /// <summary>Raised when continued typing revises the fill step that was recorded last.</summary>
    public event Action<WorkflowStep>? StepAmended;
    private WorkflowStep? _lastRecorded;
    private void Record(WorkflowStep step)
    {
        if (_recordingNest.Length > 0 && step.Kind is not ("click" or "doubleClick" or "fill" or "type" or "check" or "uncheck" or "select")) return;
        if (!_recordingNestIds.Contains(step.NestId)) step.NestId = "";
        ApplyRecordedQuestion(step);
        if (IsRecording) _questionRecordingSteps.Add(step);
        // After the anchor, in recording order (0.20.6; a repair: in front of the next step). See PlaceRecordedStep.
        if (IsInserting && _insertionWorkflow != null && !RecordingSideRecipe) PlaceRecordedStep(step);
        _lastRecorded = step;
        NoteRecordingSignals(step);   // recording signals: the requests this action starts (BrowserAutomation.Signals.cs)
        _repair?.NoteRecorded(step);
        if (!RecordingSideRecipe) StepRecorded?.Invoke(step);
        if (DebugTrace != null) _ = CaptureDebugAsync(step, "Recorded");
    }
    public event Action<string>? Log;
    public event Action<RunProgress>? Progress;
    public event Action<bool>? PauseChanged;
    public event Action<bool>? RunStateChanged;
    public event Action<string>? ElementInspected;
    public event Action<string>? ApiElementRequested;
    public event Action? InspectionCancelled;
    public event Action? PauseShortcutRequested;
    public bool IsRecording { get; private set; }
    public bool IsRunning { get; private set; }
    public bool IsPaused { get; private set; }
    /// <summary>Real-mouse-only runs keep AutoWeaver in front; automatic and browser-input runs never take focus.</summary>
    public bool RequiresForeground => IsRunning && RealMouseOnly;
    private bool RealMouseOnly => _options.UseWindowsCursor && !_options.AdaptiveInput;
    /// <summary>
    /// Whether the next pointer action uses the real Windows mouse. Real-mouse-only runs always do.
    /// Automatic runs do while AutoWeaver is the active window and switch to browser input otherwise,
    /// so a run never pauses or steals focus because the user is working in another app.
    /// </summary>
    public bool DesktopAvailable { get; set; } = true;
    private bool UseRealInput => DesktopAvailable && _options.UseWindowsCursor && (!_options.AdaptiveInput || _cursor.IsForeground);
    public string CurrentUrl => _browser.SafeCore()?.Source ?? "";
    /// <summary>The actual default captured before any UA override; empty settings do not reset WebView2.</summary>
    public string DefaultUserAgent => _defaultUserAgent;
    /// <summary>The runtime's default user agent from the last session, until a browser runs and reports its own.</summary>
    public void RememberDefaultUserAgent(string userAgent) { if (_defaultUserAgent.Length == 0) _defaultUserAgent = userAgent; }
    public string CurrentUserAgent => _browser.SafeCore()?.Settings.UserAgent ?? _defaultUserAgent;
    public string BrowserVersion => _browser.SafeCore()?.Environment.BrowserVersionString ?? "";
    public string TrackingProtectionLevel => _browser.SafeCore()?.Profile.PreferredTrackingPreventionLevel switch
    {
        CoreWebView2TrackingPreventionLevel.Strict => "strict",
        CoreWebView2TrackingPreventionLevel.Balanced => "balanced",
        _ => "unavailable"
    };
    public bool IsJavaScriptEnabled => _browser.SafeCore()?.Settings.IsScriptEnabled == true;
    public BrowserProxyGateway Proxy { get; } = new();
    public BrowserVpnSession Vpn { get; }
    private bool _reportRuns;
    private readonly List<string> _trackedApiComments = new();
    /// <summary>The reported iteration's run log; AutoWeaver's Run log lines are copied into it while it is set.</summary>
    private JobRunLog? _reportLog;
    /// <summary>Copies one Run log line into the current job report (runtime values are redacted).</summary>
    public void CaptureRunLog(string message) => _reportLog?.Add(RedactRuntimeValues(message));
    public JobRunMetadata ReportMetadata { get; set; } = new();
    public DebugTraceSession? DebugTrace { get; set; }
    private readonly SemaphoreSlim _debugCaptureGate = new(1, 1);
    private async Task CaptureDebugAsync(WorkflowStep step, string stage)
    {
        if (DebugTrace == null) return;
        if (DebugTrace.LimitReached && !DebugTrace.LimitWarningIssued)
        {
            DebugTrace.LimitWarningIssued = true;
            Log?.Invoke("Debug capture limit reached (500 frames / 250 MB). Earlier captures remain available; the live run continues without further captures.");
        }
        await _debugCaptureGate.WaitAsync();
        try { if (DebugTrace is { } trace) await WithoutRunHintAsync(() => trace.CaptureAsync(_browser, step, stage)); }
        catch (Exception) { Log?.Invoke("A debug frame could not be captured; live workflow execution is unchanged."); }
        finally { _debugCaptureGate.Release(); }
    }

    public BrowserAutomation(WebView2? browser = null) { Vpn = new BrowserVpnSession(Proxy); if (browser != null) Attach(browser); }

    public async Task InitializeAsync(string? profileDirectory = null)
    {
        _reportRuns = profileDirectory == null;
        if (_browser == null) throw new InvalidOperationException("No browser control is attached.");
        if (_browser.SafeCore() != null) return;
        var profile = profileDirectory ?? Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "BrowserProfile");
        Directory.CreateDirectory(profile);
        // WebView2 keeps its Chromium data in EBWebView: seed it like every other profile (no blank-password sign-in try).
        TemporaryBrowserProfile.SeedLocalState(Path.Combine(profile, "EBWebView"));
        // With firewall enforcement required there is no normal-connection browsing: the studio starts blocked until a VPN is on.
        // The gateway and its route belong to the window, not to one browser: set once. A browser started again later
        // keeps the route in force (a browsing VPN stays a VPN; never a silent switch to Direct).
        if (!_routeInitialised)
        {
            Proxy.Start();
            if (FirewallEnforcement.Required()) Proxy.Block(); else Proxy.UseDirect();
            _routeInitialised = true;
        }
        var relayServer = await EnsureAiRelayAsync();   // the Agent-mode policy relay, proved to reach the gateway
        var environmentOptions = new CoreWebView2EnvironmentOptions
        {
            ExclusiveUserDataFolderAccess = true,
            EnableTrackingPrevention = true,
            // The proxy is the Agent-mode policy relay in front of the gateway (it passes everything to the gateway, and only
            // there; it refuses a blocked website's connections only while an Agent task's website policy is set).
            AdditionalBrowserArguments = $"--proxy-server={relayServer} --proxy-bypass-list=\"<-loopback>\" --disable-quic --force-webrtc-ip-handling-policy=disable_non_proxied_udp --dns-prefetch-disable --host-resolver-rules=\"MAP * ~NOTFOUND, EXCLUDE 127.0.0.1\""
                // An engine-gate check runs in an off-screen window: the page must keep rendering and animating as if seen.
                + (EngineGateRun.Active ? " --disable-features=CalculateNativeWinOcclusion --disable-backgrounding-occluded-windows --disable-renderer-backgrounding" : "")
        };
        try
        {
            // AutoWeaver's private fixed-version WebView2 runtime when verified (so its processes can be isolated by path);
            // otherwise the shared Evergreen runtime, as before.
            if (EngineBootstrap.WebView2Folder != null) FirewallEnforcement.RequireBeforeStart(Path.Combine(EngineBootstrap.WebView2Folder, "msedgewebview2.exe"));
            else if (FirewallEnforcement.Required()) throw new InvalidOperationException("Firewall enforcement is required, but the studio's private WebView2 runtime is not installed and verified yet; the shared runtime cannot be isolated.");
            Timeline("creating the WebView2 environment");
            var environment = await CoreWebView2Environment.CreateAsync(EngineBootstrap.WebView2Folder, profile, environmentOptions);
            Timeline("environment created");
            EngineBootstrap.WebView2InUse = environment.BrowserVersionString + " from " + (EngineBootstrap.WebView2Folder ?? "the shared Evergreen runtime");
            await _browser.EnsureCoreWebView2Async(environment);
            Timeline("CoreWebView2 ready (browser process " + _browser.LiveCore().BrowserProcessId + ")");
        }
        catch (Exception ex) when (profileDirectory == null && ex.HResult == unchecked((int)0x8000FFFF))
        {
            // E_UNEXPECTED: another process (for example an older AutoWeaver build) has the browser profile open.
            throw new InvalidOperationException("The browser profile is already open in another AutoWeaver window, possibly an older AutoWeaver build. Close that window, then start AutoWeaver again.", ex);
        }
        var core = _browser.LiveCore() ?? throw new InvalidOperationException("WebView2 initialization did not return a browser.");
        BrowserCrashGuard.Track(core);
        _defaultUserAgent = core.Settings.UserAgent;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.IsPasswordAutosaveEnabled = false;
        // Website dialogs (alert, confirm, prompt, leave-page) are handled by AutoWeaver: the browser's own modal
        // dialog blocked a running workflow with no time limit (found by the step fault matrix).
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsReputationCheckingRequired = true;
        // Block classified trackers through the browser's maintained lists. Do not disable
        // website scripts, workers, graphics APIs or erase the user's signed-in sessions.
        ApplyTrackingProtection(_pendingTracking ?? "strict");
        var practice = Path.Combine(AppContext.BaseDirectory, "Assets", "Practice");
        Directory.CreateDirectory(practice);
        core.SetVirtualHostNameToFolderMapping("practice.autoweaver.local", practice, CoreWebView2HostResourceAccessKind.DenyCors);
            // Workflows recorded before the rename still open the practice site under its old name.
            core.SetVirtualHostNameToFolderMapping("practice.saturn.local", practice, CoreWebView2HostResourceAccessKind.DenyCors);
        var accessibility = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Vendor", "accessibility.js"));
        var recorder = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "recorder.js"));
        // Messages are accepted only on this session's random channel: a script on the recorded website cannot forge steps.
        const string placeholder = "const channel = 'autoweaver-recorder';";
        if (!recorder.Contains(placeholder, StringComparison.Ordinal)) throw new InvalidDataException("The recorder script is not the expected version.");
        _recorderScript = accessibility + "\n" + recorder.Replace(placeholder, $"const channel = '{RecorderChannel}';", StringComparison.Ordinal)
            .Replace(SmoothScroll.Placeholder, "(" + SmoothScroll.Engine + ")", StringComparison.Ordinal)   // replay glides (SmoothScroll.cs)
            .Replace(TargetMatch.Placeholder, "(" + TargetMatch.Engine + ")", StringComparison.Ordinal);   // element identity (TargetMatch.cs)
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        // Requests of service and shared workers too (the two-argument filter covers documents only).
        try { core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All); }
        catch (Exception ex) when (ex is NotImplementedException or System.Runtime.InteropServices.COMException or ArgumentException) { /* an older runtime: documents only */ }
        Subscribe<CoreWebView2WebResourceRequestedEventArgs>(h => core.WebResourceRequested += h, h => core.WebResourceRequested -= h, (_, e) =>
        {
            if ((WorkflowTrafficBlocked || _localPageMode) && Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var resource) && resource.Scheme is "http" or "https")
                e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(), 403, "Browser traffic blocked", "Content-Type: text/plain");
            else AiResourceRefused(e);   // Agent mode: the task's website policy (BrowserAutomation.AiMode.cs)
        });
        core.WebMessageReceived += OnWebMessage;
        core.NavigationStarting += OnNavigationStarting;
        core.FrameNavigationStarting += OnAiFrameNavigationStarting;   // Agent mode: frames under the task's website policy
        core.NavigationCompleted += OnNavigationCompleted;
        // Start-up diagnostics: every navigation event and process change in the first 30 s of the session.
        Subscribe<CoreWebView2NavigationStartingEventArgs>(h => core.NavigationStarting += h, h => core.NavigationStarting -= h, (_, e) => Timeline($"navigation {e.NavigationId} starting: {Shorten(e.Uri)}"));
        Subscribe<CoreWebView2ContentLoadingEventArgs>(h => core.ContentLoading += h, h => core.ContentLoading -= h, (_, e) => Timeline($"navigation {e.NavigationId} content loading"));
        Subscribe<CoreWebView2NavigationCompletedEventArgs>(h => core.NavigationCompleted += h, h => core.NavigationCompleted -= h, (_, e) => Timeline($"navigation {e.NavigationId} completed: {(e.IsSuccess ? "ok" : e.WebErrorStatus.ToString())} (HTTP {e.HttpStatusCode})"));
        Subscribe<CoreWebView2ProcessFailedEventArgs>(h => core.ProcessFailed += h, h => core.ProcessFailed -= h, (_, e) => Timeline($"process failed: {e.ProcessFailedKind}"));
        try { var environment = core.Environment; Subscribe<object>(h => environment.ProcessInfosChanged += h, h => environment.ProcessInfosChanged -= h, (_, _) => Timeline("processes: " + string.Join(", ", environment.GetProcessInfos().Select(p => p.Kind.ToString()).GroupBy(k => k).Select(g => g.Key + (g.Count() > 1 ? "×" + g.Count() : ""))))); } catch (Exception) { /* older runtimes */ }
        core.SourceChanged += OnSourceChanged;
        core.NewWindowRequested += OnNewWindowRequested;
        core.ContextMenuRequested += OnContextMenuRequested;
        Subscribe<CoreWebView2ScriptDialogOpeningEventArgs>(h => core.ScriptDialogOpening += h, h => core.ScriptDialogOpening -= h, OnScriptDialogOpening);
        Subscribe<CoreWebView2ProcessFailedEventArgs>(h => core.ProcessFailed += h, h => core.ProcessFailed -= h, (_, e) => { BrowserCrashGuard.MarkLost(core, e.ProcessFailedKind); if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) PageIsAppBlank = true; BrowserLost?.Invoke(e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited); lock (ProcessFailures) { if (ProcessFailures.Count >= 200) ProcessFailures.RemoveAt(0); ProcessFailures.Add($"{DateTime.Now:HH:mm:ss.fff} {e.ProcessFailedKind} ({e.Reason}, exit {e.ExitCode}, {e.ProcessDescription})"); } if (e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.FrameRenderProcessExited)) Stop();   /* an ended process makes every browser call fail at once with the reason (BrowserCrashGuard); an unresponsive one stops the run here */ Log?.Invoke(e.ProcessFailedKind == CoreWebView2ProcessFailedKind.FrameRenderProcessExited ? "A frame's renderer in the page ended (the page itself keeps working)." : $"Browser process ended ({e.ProcessFailedKind}). Restart the app to reconnect."); });
        if (_pendingUserAgent != null) { var wanted = _pendingUserAgent; _pendingUserAgent = null; await ApplyUserAgentAsync(wanted); }
        await InstallBootstrapAsync();
        await core.GuardedScriptAsync(_recorderScript);
        try
        {
            var observer = await Services.Observation.WebView2Observer.AttachAsync(core, Observations, FullPageConsole);
            // Handlers come off synchronously with the browser's other subscriptions on release.
            OnRelease(() => _ = observer.DisposeAsync().AsTask());
        }
        catch (Exception ex) { Log?.Invoke("Network & Console Intelligence is unavailable in this browser session: " + ex.Message); }
        Log?.Invoke("Browser ready. Browser-only VPN is available; Windows networking is unchanged.");
    }

    public void ApplyTrackingProtection(string level)
    {
        // No browser running: remembered, and applied when it starts.
        if (!IsStarted) { BrowserSettingsStore.ValidateTrackingProtection(level); _pendingTracking = level; return; }
        EnsureInitialized();
        if (IsRecording || IsRunning) throw new InvalidOperationException("Stop recording or replay before changing tracking protection.");
        BrowserSettingsStore.ValidateTrackingProtection(level);
        var core = _browser.LiveCore();
        core.Settings.IsScriptEnabled = true;
        core.Profile.PreferredTrackingPreventionLevel = level == "strict"
            ? CoreWebView2TrackingPreventionLevel.Strict : CoreWebView2TrackingPreventionLevel.Balanced;
        if (TrackingProtectionLevel != level || !IsJavaScriptEnabled)
            throw new InvalidOperationException("The browser could not apply tracking protection. Check the installed WebView2 runtime.");
        Log?.Invoke($"Tracking protection: {level}. Website JavaScript remains enabled; known trackers are restricted by the browser.");
    }

    /// <summary>Applies only the UA string. Device size, browser engine, cookies and network route are unchanged.</summary>
    public async Task ApplyUserAgentAsync(string? userAgent, bool reload = false, CancellationToken token = default)
    {
        // No browser running: remembered, and applied when it starts (the user agent a run or a VPN identity chose).
        if (!IsStarted) { BrowserSettingsStore.ValidateUserAgent(userAgent ?? ""); _pendingUserAgent = userAgent ?? ""; return; }
        EnsureInitialized();
        if (IsRecording || IsRunning && !_preparingIteration) throw new InvalidOperationException("Stop recording or replay before changing the user agent.");
        var requested = userAgent ?? "";
        BrowserSettingsStore.ValidateUserAgent(requested);
        token.ThrowIfCancellationRequested();
        // Microsoft documents that assigning an empty string leaves the previous value unchanged.
        // Restoring the runtime default therefore requires assigning the value captured at initialization.
        var effective = BrowserUserAgent.Normalize(requested.Length == 0 ? _defaultUserAgent : requested);
        if (string.IsNullOrWhiteSpace(effective)) throw new InvalidOperationException("The browser's default user agent is not available yet.");
        var native = effective == _defaultUserAgent;
        // Assigning even the default string can erase UA client hints. Leave a native session untouched.
        if (!native || _userAgentOverridden)
        {
            _browser.LiveCore().Settings.UserAgent = effective;
            // An empty CDP override restores Chromium's own identity instead of spoofing its UA string.
            await CdpAsync("Emulation.setUserAgentOverride", new { userAgent = native ? "" : effective }, token);
            _userAgentOverridden = !native;
        }
        Log?.Invoke(requested.Length == 0 ? "Runtime default user agent selected. It applies on the next page navigation." : "Custom user agent selected. It applies on the next page navigation.");
        if (reload && Uri.TryCreate(CurrentUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            await ReloadAsync(token);
    }

    private async Task InstallBootstrapAsync()
    {
        if (_bootstrapId.Length > 0) _browser.LiveCore().RemoveScriptToExecuteOnDocumentCreated(_bootstrapId);
        _bootstrapId = await _browser.LiveCore().AddScriptToExecuteOnDocumentCreatedAsync(_recorderScript + $"\nwindow.__autoweaver?.setRecording({(IsRecording ? "true" : "false")});" + RunHintBootstrap);
    }

    public async Task NavigateAsync(string url, CancellationToken token = default, int timeoutMs = 45000)
    {
        EnsureInitialized();
        var destination = ValidateUrl(url);
        _localPageMode = LocalPage.IsSupported(destination);
        if (_localPageMode && !File.Exists(destination.LocalPath)) throw new FileNotFoundException("Local page is missing. Open it again from its current folder.");
        if (IsRecording)
        {
            await FlushRecordingAsync();
            _lastRecordedUrl = destination.AbsoluteUri;
            Record(new WorkflowStep { Kind = "navigate", Label = "Open page", Url = destination.AbsoluteUri, DelayMs = 0, TimeoutMs = 30000 });
        }
        await NavigateOperationAsync(() => _browser.LiveCore().Navigate(destination.AbsoluteUri), token, timeoutMs, destination);
    }

    /// <summary>True when a navigation's address is the one requested (ignoring the fragment, which never starts a load).</summary>
    internal static bool SameAddress(string? started, Uri expected)
        => Uri.TryCreate(started, UriKind.Absolute, out var uri)
           && string.Equals(uri.GetLeftPart(UriPartial.Query), expected.GetLeftPart(UriPartial.Query), StringComparison.OrdinalIgnoreCase);

    private async Task NavigateOperationAsync(Action navigate, CancellationToken token, int timeoutMs = 45000, Uri? expected = null)
    {
        token.ThrowIfCancellationRequested();
        var timer = Stopwatch.StartNew();
        var completed = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>();
        // Only OUR navigation's completion counts. Starting a navigation aborts one still in flight (the browser's first
        // page, a page that redirects itself); that older navigation then completes with "ConnectionAborted", which
        // must not be taken as this navigation failing. With an address, ours is the navigation that starts for that
        // address: a self-redirect the page queued just before navigate() also starts after it, and must not be taken
        // for ours (it is the one our navigation aborts). Without an address (Back, Reload), ours is the first to start.
        ulong? ours = null, first = null; var requested = false;
        void Starting(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (!requested) return;
            first ??= args.NavigationId;
            if (ours == null && (expected == null || SameAddress(args.Uri, expected))) ours = args.NavigationId;
        }
        void Handler(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (ours != null && args.NavigationId == ours) completed.TrySetResult(args);
            // The browser rewrote the address (e.g. an internationalised name) so no start matched: the first navigation
            // after ours was requested counts, but only once it succeeds (an aborted older navigation never does).
            else if (ours == null && args.NavigationId == first && args.IsSuccess) completed.TrySetResult(args);
        }
        _browser.LiveCore().NavigationStarting += Starting;
        _browser.LiveCore().NavigationCompleted += Handler;
        try
        {
            requested = true;
            navigate();
            var result = await completed.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), token);
            if (!result.IsSuccess && result.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                throw new InvalidOperationException(NavigationFailure(result));
            if (!result.IsSuccess) throw new InvalidOperationException("Navigation was cancelled before the page loaded.");
            await WaitForDocumentAsync(token, Math.Max(100, timeoutMs - (int)timer.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) { _browser.LiveCore().Stop(); throw; }
        catch (TimeoutException) { _browser.LiveCore().Stop(); throw new TimeoutException("The page navigation exceeded this step's timeout."); }
        finally { _browser.LiveCore().NavigationCompleted -= Handler; _browser.LiveCore().NavigationStarting -= Starting; }
    }

    /// <summary>
    /// "Navigation failed: {status}." (kept as the start, as before) followed by what it means in plain words: a website
    /// that never answered (AutoWeaver's connection gives up after 12 s and answers 502), one that closed the connection
    /// without sending anything, a name that does not exist, or an HTTP error page.
    /// </summary>
    internal static string NavigationFailure(CoreWebView2NavigationCompletedEventArgs result)
    {
        var status = result.WebErrorStatus;
        var code = result.HttpStatusCode;
        var meaning = status switch
        {
            CoreWebView2WebErrorStatus.ErrorHttpInvalidServerResponse => "The website accepted the connection but sent nothing back. It may be down, overloaded or refusing this connection; try again in a moment.",
            CoreWebView2WebErrorStatus.HostNameNotResolved => "This website's name could not be found. Check the address.",
            CoreWebView2WebErrorStatus.CannotConnect or CoreWebView2WebErrorStatus.Timeout => "The website could not be reached.",
            CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.ConnectionReset or CoreWebView2WebErrorStatus.Disconnected => "The connection to the website was cut off before the page arrived; try again.",
            CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect or CoreWebView2WebErrorStatus.CertificateExpired or CoreWebView2WebErrorStatus.ClientCertificateContainsErrors
                or CoreWebView2WebErrorStatus.CertificateRevoked or CoreWebView2WebErrorStatus.CertificateIsInvalid => "The website's security certificate is not valid, so the page was not opened.",
            CoreWebView2WebErrorStatus.Unknown when code == 502 => "The website did not answer within 12 seconds (it may be down, or not reachable from this network).",
            CoreWebView2WebErrorStatus.Unknown when code >= 400 => $"The website answered with an error (HTTP {code}).",
            _ => null,
        };
        return $"Navigation failed: {status}." + (meaning == null ? "" : " " + meaning);
    }

    public async Task BackAsync(CancellationToken token = default)
    {
        if (!IsStarted) return;   // no page: nothing to go back to
        EnsureInitialized();
        if (!_browser.LiveCore().CanGoBack) throw new InvalidOperationException("There is no previous page in this browser session.");
        if (IsRecording)
        {
            await FlushRecordingAsync();
            Record(new WorkflowStep { Kind = "back", Label = "Go back", DelayMs = 0 });
        }
        await NavigateOperationAsync(() => _browser.LiveCore().GoBack(), token);
    }

    public async Task ReloadAsync(CancellationToken token = default)
    {
        if (!IsStarted) return;   // no page: nothing to reload
        EnsureInitialized();
        if (IsRecording)
        {
            await FlushRecordingAsync();
            Record(new WorkflowStep { Kind = "reload", Label = "Refresh page", DelayMs = 0 });
        }
        await NavigateOperationAsync(() => _browser.LiveCore().Reload(), token);
    }

    public async Task StartRecordingAsync(bool includeStartingPage = true)
    {
        EnsureInitialized();
        if (IsRunning && !CanInsertRecording) throw new InvalidOperationException("Pause at a step boundary before inserting actions.");
        if (IsRecording) return;
        ValidateUrl(CurrentUrl);
        _recordingNest = ""; _recordingNestIds.Clear();
        IsRecording = true;
        await SetRunHintAsync(true);
        PrepareQuestionRecording();
        _lastRecorded = null;
        _lastRecordedUrl = CurrentUrl;
        RecordingDiagnostics.Clear();
        try
        {
            await InstallBootstrapAsync();
            await _browser.LiveCore().GuardedScriptAsync("window.__autoweaver?.setInspecting(false); window.__autoweaver?.setRecording(true);");
            if (!IsInserting && includeStartingPage) Record(new WorkflowStep { Kind = "navigate", Label = "Open starting page", Url = CurrentUrl, DelayMs = 0, TimeoutMs = 30000 });
            // WebView2 may accept input before a newly created renderer can hit-test it.
            // Listen during this wait. Never send a test click or replay a press.
            var ready = Stopwatch.StartNew();
            while (IsRecording && !_disposed)
            {
                if (await _browser.LiveCore().GuardedScriptAsync("window.__autoweaver?.state().recordingFrameReady === true") == "true") break;
                if (ready.ElapsedMilliseconds >= 1000)
                {
                    Log?.Invoke("Recording is active. Wait for the page to become visible before interacting.");
                    return;
                }
                await Task.Delay(16);
            }
            if (!IsRecording || _disposed) return;
            Log?.Invoke("Recording clicks, typed values, scrolling, navigation and pointer paths.");
        }
        catch { IsRecording = false; throw; }
    }

    public async Task FlushRecordingAsync()
    {
        if (_browser.SafeCore() == null) return;
        // The flush covers the page and its same-origin frames, and returns the number of its last message.
        var mark = await _browser.LiveCore().GuardedScriptAsync("window.__autoweaver?.flush() ?? null");
        // Web messages are queued independently of the script result; yield to the UI dispatcher.
        await _browser.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        // Then wait for that message: a step the host records next (Open page, Go back, Stop) must come after it.
        if (IsRecording && RecorderSequence.TryReadMark(mark, out var doc, out var seq) && !await RecorderMessages.WaitForAsync(doc, seq, TimeSpan.FromSeconds(3)))
            DiagnoseRecording("lost", "flush", "Actions the page had buffered did not arrive within 3 seconds: the recording may be missing an action before this point.");
    }

    /// <summary>Recording integrity (0.20.0): message numbering per page document, and what could not be recorded.</summary>
    internal RecorderSequence RecorderMessages { get; } = new();
    /// <summary>What the recorder could not record (or recorded with a caveat) since the recording started. Bounded.</summary>
    internal List<RecordingDiagnostic> RecordingDiagnostics { get; } = new();
    public event Action<RecordingDiagnostic>? RecordingProblem;
    private void DiagnoseRecording(string level, string eventName, string message)
    {
        var diagnostic = new RecordingDiagnostic(DateTimeOffset.Now, level, eventName, message);
        if (RecordingDiagnostics.Count < 500) RecordingDiagnostics.Add(diagnostic);
        RecordingProblem?.Invoke(diagnostic);
        Log?.Invoke("Recording: " + message);
    }

    public async Task StopRecordingAsync()
    {
        if (!IsRecording) return;
        await FlushRecordingAsync();
        await _browser.LiveCore().GuardedScriptAsync("window.__autoweaver?.setRecording(false);");
        IsRecording = false;
        _recordingNest = "";
        await SetRunHintAsync(IsRunning);
        await FlushRecordingSignalsAsync();
        await InstallBootstrapAsync();
        Log?.Invoke("Recording stopped. Review the steps before replay.");
    }

    public async Task SetInspectingAsync(bool enabled)
    {
        EnsureInitialized();
        // While a run is paused the person may inspect or pick a new target (0.20.1); Resume turns the inspector off first.
        if ((IsRunning && !IsPaused) || IsRecording) throw new InvalidOperationException("Stop recording, or pause the run, before inspecting.");
        await _browser.LiveCore().GuardedScriptAsync($"window.__autoweaver?.setInspecting({(enabled ? "true" : "false")});");
    }

    public Task<string> ExecuteScriptAsync(string script) { EnsureInitialized(); return _browser.LiveCore().GuardedScriptAsync(FrameScoped(script, _frameScope)); }

    /// <summary>The frame chain of the step being executed (null: the top document). Set only while a step runs.</summary>
    private List<string>? _frameScope;

    /// <summary>
    /// Runs a page script inside a SAME-ORIGIN frame (the chain of frame selectors, outermost first): inside the
    /// script, window and document are the frame's, so the frame's own recorder answers. A target's x/y are turned into
    /// top-level coordinates (frame offsets, borders and padding added), so mouse input and wheel scrolling land on the
    /// element. A frame from another website cannot be entered by the Studio; the result says so.
    /// </summary>
    internal static string FrameScoped(string script, IReadOnlyList<string>? chain)
    {
        if (chain == null || chain.Count == 0) return script;
        var body = script.Trim().TrimEnd(';').Trim();
        return "(() => { let w = window, dx = 0, dy = 0;\n"
            + "  for (const sel of " + JsonSerializer.Serialize(chain) + ") {\n"
            + "    let f; try { f = w.document.querySelector(sel); } catch (_) { return { count: 0, error: 'The frame selector is not valid: ' + sel }; }\n"
            + "    if (!f || !f.contentWindow) return { count: 0, frameMissing: true };\n"
            + "    try { void f.contentWindow.document; } catch (_) { return { count: 0, error: 'This element is inside a frame from another website. The Studio can only work inside frames from the same website; run this workflow in the Background (Patchright) engine, which supports every frame.' }; }\n"
            + "    if (!f.contentWindow.__autoweaver) return { count: 0, frameMissing: true };\n"
            + "    const r = f.getBoundingClientRect(), cs = w.getComputedStyle(f);\n"
            + "    dx += r.left + (parseFloat(cs.borderLeftWidth) || 0) + (parseFloat(cs.paddingLeft) || 0);\n"
            + "    dy += r.top + (parseFloat(cs.borderTopWidth) || 0) + (parseFloat(cs.paddingTop) || 0);\n"
            + "    w = f.contentWindow;\n"
            + "  }\n"
            + "  const result = (function (window, document) { return (" + body + "); }).call(w, w, w.document);\n"
            + "  if (result && typeof result === 'object' && typeof result.count === 'number' && typeof result.x === 'number' && typeof result.y === 'number') { result.x += dx; result.y += dy; }\n"
            + "  return result; })()";
    }

    public async Task CaptureScreenshotAsync(string path)
    {
        EnsureInitialized();
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await using var output = File.Create(fullPath);
        await CapturePreviewWithoutHintAsync(output);
    }

    public void Pause()
    {
        if (!IsRunning || IsPaused) return;
        IsPaused = true;
        RememberPlanAtPause();
        PauseChanged?.Invoke(true);
        Log?.Invoke("Replay paused. You can complete a manual sign-in or verification, then resume.");
    }

    public void Resume()
    {
        // While a run waits for a repair decision, Resume means "try the step again".
        // A pause asked for just before a repair began is answered by that repair: "Try again" must not pause once more.
        if (_repair != null) { PauseRequested = false; if (_repair.Phase == RepairPhase.AwaitingAcknowledgement) { ApplyPausedEdits(); RetryRepair(); } return; }
        if (IsRecording) return;
        if (_insertionWorkflow != null) ValidateInteractiveCapabilities(_insertionWorkflow);
        else if (IsPaused && _replayWorkflow != null) ValidateInteractiveCapabilities(_replayWorkflow);   // paused mid-step (0.20.1)
        PauseRequested = false;
        if (!IsPaused) return;
        ApplyPausedEdits();
        IsPaused = false;
        PauseChanged?.Invoke(false);
        Log?.Invoke("Replay resumed.");
    }

    public void Stop() => _runCancellation?.Cancel();

    /// <summary>Reject unsupported browser contexts for the entire run before the first side effect.</summary>
    public static void ValidateInteractiveCapabilities(Workflow workflow)
    {
        WorkflowStore.Validate(workflow);
        if (workflow.UseAiRecovery) throw new InvalidOperationException("AI target recovery uses Background browser mode. Turn it off in Background runs to use Windows cursor replay.");
        foreach (var step in workflow.Steps.Where(step => step.Enabled))
        {
            if (!_kinds.Contains(step.Kind) || step.Context.Page != "main")
                throw new InvalidOperationException("This workflow uses background-only actions or contexts. Choose Background browser mode for tabs, file handling, browser dialogs or autonomous tasks.");
            if (step.Context.Frames.Count > 5) throw new InvalidOperationException($"'{step.Label}' is inside more than five nested frames, which is not supported.");
        }
        WorkflowLogic.RequireValidReferences(workflow);
    }

    public async Task ReplayAsync(Workflow workflow, ReplayOptions options, CancellationToken token,
        Func<int, CancellationToken, Task>? beforeIteration = null)
    {
        EnsureInitialized();
        if (IsRunning || IsRecording) throw new InvalidOperationException("Finish the current recording or replay first.");
        Recipes.RecipeRunPreparation.Prepare(workflow, options);
        ValidateInteractiveCapabilities(workflow);
        var steps = workflow.Steps.Where(s => s.Enabled).ToArray();
        if (steps.Length == 0) throw new InvalidOperationException("Add or record some steps first.");
        if (options.RepeatCount is < 1 or > 100) throw new InvalidOperationException("Repeat count must be between 1 and 100.");
        if (!double.IsFinite(options.Speed) || options.Speed is < .1 or > 10) throw new InvalidOperationException("Speed must be between 0.1 and 10.");
        foreach (var step in steps)
        {
            if (!_kinds.Contains(step.Kind)) throw new InvalidOperationException($"Unsupported step kind: {step.Kind}");
            if (step.DelayMs is < 0 or > 3600000 || step.TimeoutMs is < 100 or > 3600000)
                throw new InvalidOperationException("Step timing must be non-negative and no longer than one hour; timeout must be at least 100 ms.");
            if (step.IsApiValue && !step.SupportsApiValue) throw new InvalidOperationException("API values are supported only for text, keyboard, selection and text-check steps.");
        }
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ct = runCancellation.Token;
        var emergencyStop = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        try
        {
            _replayWorkflow = workflow;
            _naturalScrolling = workflow.NaturalScrolling;
            _options = options;
            // This run's own sensitive values (sensitive inputs, runtime variables) are masked wherever observations show them.
            foreach (var secret in options.Variables.Values.Concat(steps.Where(s => s.Sensitive).Select(s => s.Value))) Observations.AddRunSecret(secret);
            PrepareStudioLogic(workflow);
            _apiRuntimeValues.Clear(); _lastRecordedSideVersion = null;
            _runCancellation = runCancellation;
            _unexpectedDialog = null;
            Ledger.Clear();
            // The live execution queue: every next step comes from the live list by its ID (LiveRunQueue.cs).
            var queue = _liveRun = new LiveRunQueue(workflow, _completedIterationSteps);
            LastRunQueue = queue;
            IsRunning = true;
            IsPaused = false;
            RunStateChanged?.Invoke(true);
            // With the real mouse, F8 and Ctrl work anywhere (the run owns the screen). With browser input the
            // user may be working in other apps, so the keys only count while AutoWeaver is the active window.
            var ownerWindow = _cursor.Handle;
            bool HotkeysActive() => RealMouseOnly || WindowsCursor.IsForegroundWindow(ownerWindow);
            emergencyStop.Tick += (_, _) => { if (HotkeysActive() && WindowsCursor.EmergencyStopPressed) runCancellation.Cancel(); };
            // 0.20.6: Ctrl (play / pause) and Alt (record a step here) are no longer watched here. Before, this timer paused
            // on every Ctrl key-down (Ctrl+C, Ctrl+click included), never resumed, and bypassed the Pause button's path. The
            // Studio's ExecutionController owns both keys (MainWindow.ExecutionControl.cs) with the same HotkeysActive rule.
            emergencyStop.Start();
            foreach (var step in workflow.Steps) step.Status = "";
            await _browser.LiveCore().GuardedScriptAsync("window.__autoweaver?.setInspecting(false); window.__autoweaver?.setRecording(false);");
            if (RealMouseOnly)
            {
                RestoreReplayWindow();
                Log?.Invoke("Windows cursor replay active. Keep AutoWeaver in front. Press Ctrl to pause, F8 to stop.");
            }
            else if (_options.AdaptiveInput)
                Log?.Invoke("Automatic input: the real mouse is used while AutoWeaver is in front, browser input otherwise. Ctrl pauses and F8 stops while AutoWeaver is active.");
            var executed = 0;
            for (var iteration = 1; iteration <= options.RepeatCount; iteration++)
            {
                if (iteration > 1 && options.RecipeManifest is { } repeatManifest)
                {
                    Recipes.RecipeRunPreparation.Prepare(workflow, options);
                    RecipeChanged?.Invoke(workflow, repeatManifest.Versions.Single(v => v.Latest && v.RecipeId == repeatManifest.DefaultRecipeId));
                    NoteLiveEditsApplied(workflow);
                }
                _trackedApiComments.Clear();
                // Every run (and every retry) moves, scrolls and types in its own style.
                _rhythm = new InputRhythm();
                Log?.Invoke(_rhythm.Describe());
                var reportSettings = _reportRuns ? JobReporting.Begin(ReportMetadata.RunMode) : null;
                var reportStarted = DateTimeOffset.UtcNow;
                var reportId = await JobReporting.StartAsync(reportSettings, workflow.Name, iteration, reportStarted);
                using var remoteRun = reportId == null ? null : new RemoteRunControl(new BackgroundJobStore().RootDirectory, reportId, workflow.Name, studioCancellation: runCancellation);
                var reportSucceeded = false;
                var reportPrepared = false;
                LiveJobScreenshots? liveScreenshots = null;
                int? failedStep = null;
                string? failedAction = null;
                string? runError = null;
                var stepResults = new List<JobStepResult>();
                var reportingRecipe = options.RecipeManifest?.Versions.Single(v => v.Latest && v.RecipeId == options.RecipeManifest.DefaultRecipeId);
                // A recipe switch recreates the step objects. Revisions namespace
                // IDs shared by duplicates, imports and historical recordings.
                var reportedSteps = new HashSet<(string? Revision, string Step)>();
                var reportLog = _reportLog = reportSettings != null ? new JobRunLog() : null;
                void Record(WorkflowStep step, string status, DateTimeOffset? started = null, string? error = null, int? number = null,
                    Recipes.RecipeRunVersion? deletedFrom = null)
                {
                    if (status != "Not run") Observations.StepEnded("studio", step.Id, step.Sensitive ? "Sensitive field" : RedactRuntimeValues(step.Label), step.Kind, status, error ?? "");
                    var sourceRecipe = deletedFrom ?? (_lastRecordedSideVersion?.Recording.Steps.Any(s => s.Id == step.Id) == true ? _lastRecordedSideVersion : reportingRecipe);
                    reportedSteps.Add((sourceRecipe?.RevisionId, step.Id));
                    var ordinal = workflow.Steps.IndexOf(step) + 1;
                    if (ordinal == 0 && sourceRecipe != null) ordinal = sourceRecipe.Recording.Steps.ToList().FindIndex(s => s.Id == step.Id) + 1;
                    stepResults.Add(new(iteration, number ?? ordinal, step.Sensitive ? "Sensitive field" : RedactRuntimeValues(step.Label),
                        step.Kind, status, started is { } at ? JobStepResult.Elapsed(at) : null, JobStepResult.Trim(error))
                    { RecipeId = sourceRecipe?.RecipeId, RecipeRevision = sourceRecipe?.RevisionId, RecipeName = sourceRecipe?.Name, StepId = sourceRecipe == null ? null : step.Id });
                }
                Task CaptureStep(WorkflowStep step, string phase) => JobReporting.CaptureStepAsync(reportSettings, reportId, workflow.Name,
                    iteration, reportStarted, workflow.Steps.IndexOf(step) + 1, step.Sensitive ? "Sensitive field" : RedactRuntimeValues(step.Label), step.Kind, phase, async () =>
                    {
                        using var image = new MemoryStream();
                        await CapturePreviewWithoutHintAsync(image);
                        return image.ToArray();
                    }, ct, reportingRecipe, step.Id);
                try
                {
                if (beforeIteration != null)
                {
                    await WaitWhilePausedAsync(ct);
                    _preparingIteration = true;
                    try { await beforeIteration(iteration, ct); }
                    finally { _preparingIteration = false; }
                    ct.ThrowIfCancellationRequested();
                }
                _actionNavigationBaseline = _navigationEpoch;
                if (RealMouseOnly) RestoreReplayWindow();
                reportPrepared = true;
                liveScreenshots = JobReporting.StartLive(reportSettings, reportId, workflow.Name, reportStarted, async () =>
                {
                    using var image = new MemoryStream();
                    await CapturePreviewWithoutHintAsync(image);
                    return image.ToArray();
                }, ct);
                // Randomized nests choose one member for each repetition; the other members sit this run out.
                var recipes = _activeRecipeCoordinator = options.RecipeManifest is { MatchingEnabled: true } manifest ? new Recipes.RecipeRecoveryCoordinator(manifest) : null;
                var nestChoices = _iterationNestChoices = queue.BeginIteration(iteration, recipes);
                var availableNests = recipes?.CurrentPlan.Available ?? new AvailableNestSelection();
                using var recipeStatistics = new Recipes.RecipeRunStatistics(workflow, options.RecipeManifest, recipes, m => Log?.Invoke(m));
                var pacer = new WorkflowPacer(options.TargetRuntimeSeconds);
                StepNests.Plan(workflow, workflow.Steps.Where(s => s.Enabled).ToArray(), chosen: (nest, pick, members) =>
                {
                    nestChoices[nest.Id] = pick.Id;
                    if (nest.ChooseAvailable) { Log?.Invoke($"Run {iteration} · {nest.Name}: will choose from available options when its question is reached."); return; }
                    foreach (var member in members) if (!ReferenceEquals(member, pick)) { member.Status = "Not chosen this run"; queue.Mark(member, StepRunState.Skipped, "Not chosen this run."); }
                    Log?.Invoke($"Run {iteration} · {nest.Name} ({StepNests.ModeName(nest.Mode)}): chose '{pick.Label}' ({members.ToList().IndexOf(pick) + 1} of {members.Count}).");
                });
                // Workflows with conditions or called groups follow the shared flow controller (as in the Background
                // engine); all others keep the pending-step loop. Both choose every next step from the LIVE step list by
                // its stable ID, so steps deleted, added or moved during the run take effect at the next step boundary.
                // A flow started later in this repetition (a condition added while paused) records what it skips the same way.
                _recordSkipped = (skippedStep, note) => Record(skippedStep, "Skipped", null, note);
                var flow = WorkflowLogic.UsesFlow(workflow) ? queue.UseFlow() : null;
                if (flow != null) flow.Skipped += (skipped, why) =>
                {
                    skipped.Status = why == "condition" ? "Skipped by a condition" : "Not called";
                    queue.Mark(skipped, StepRunState.Skipped, why == "condition" ? "Skipped by a condition." : "Group runs only when called.");
                    Record(skipped, "Skipped", null, why == "condition" ? "Skipped by a condition." : "Group runs only when called.");
                    if (why == "condition") Log?.Invoke($"  Skipped '{skipped.Label}' (condition).");
                };
                for (var index = 0; ; index++)
                {
                    // Edits made while the step before ran count now, before the next step is chosen (0.20.6).
                    ApplyLiveEditsAtBoundary();
                    // Paused during the step that just finished (Ctrl), or a pause asked for at the boundary (Alt): wait
                    // before choosing, so the edits made meanwhile count first. Before (0.20.5), a pause during the last
                    // step let the run end while still paused; from 0.20.6 the end is a boundary too (record after the last step).
                    if (IsPaused || PauseRequested) await WaitAtStepBoundaryAsync(workflow, queue.Peek(), ct);
                    if (queue.Next() is not { } step)
                    {
                        if (recipes?.HasReturn == true && await recipes.ReturnAsync(CaptureRecipePageAsync, ProbeRecipeTargetAsync, ResolveVariables, m => Log?.Invoke(m), ct, probeBatch: ProbeRecipeTargetsAsync) is { } returning)
                        {
                            reportingRecipe = returning.Version; queue.ContinueRecipe(returning, recipes.CurrentPlan);
                            RecipeChanged?.Invoke(workflow, returning.Version); NoteLiveEditsApplied(workflow);
                            _iterationNestChoices = nestChoices = queue.ChoicesForRecipe; availableNests = recipes.CurrentPlan.Available;
                            continue;
                        }
                        break;
                    }
                    if (TestIsolation.Active) BeforeRecipeStepForTests?.Invoke(step);
                    await WaitAtStepBoundaryAsync(workflow, step, ct);
                    await WaitWhilePausedAsync(ct);
                    // Chosen again after the boundary: steps deleted or edited meanwhile (paused or not) count now.
                    if (ApplyLiveEditsAtBoundary()) { index--; continue; }   // an edit the run cannot use: paused here
                    if (queue.Next() is not { } current)
                    {
                        // A paused edit may have removed the last side step since
                        // the first check. Re-enter the normal parent-return path.
                        if (recipes?.HasReturn == true) { index--; continue; }
                        break;
                    }
                    step = current;
                    var after = queue.AfterNext();
                    var following = after.Where(s => s.Kind != "wait");
                    _followingCheckpoint = following.FirstOrDefault() is { Kind: "navigate", Value: "checkpoint" } next ? next : null;
                    _checkpointAnchor = following.Skip(_followingCheckpoint == null ? 0 : 1)
                        .FirstOrDefault(s => s.Kind is not ("move" or "scroll"));
                    if (step is not { Kind: "navigate", Value: "checkpoint" } && step.Kind != "wait")
                        _actionNavigationBaseline = _navigationEpoch;
                    // The last check before the step acts (no await since it was chosen): a deleted step never starts.
                    if (!queue.TryStart(step)) { index--; continue; }
                    step.Status = "Running";
                    Progress?.Invoke(new RunProgress(index, index + 1 + after.Count, iteration, step.Label));
                    var stepStarted = DateTimeOffset.UtcNow;
                    var finished = StepRunState.Completed;
                    try
                    {
                        var selected = await availableNests.ResolveAsync(workflow, step, ProbeAvailableNestAsync, StepNests.DefaultChooser, m => Log?.Invoke(m), ct);
                        if (AvailableNestSelection.Applies(workflow, step))
                        { queue.SelectAvailableMember(step, selected); step = selected; }
                        var actionIdentity = reportingRecipe?.RevisionId + ":" + step.Id;
                        await pacer.BeforeAsync(step, after, m => Log?.Invoke(m), ct, options.Speed);
                        await CaptureDebugAsync(step, "Before");
                        if (step.Kind != "wait") await DelayAsync(_rhythm.BeforeAction(step.DelayMs), ct);
                        await CaptureStep(step, "Before");
                        if (recipes != null) await recipes.VerifyContinuationAsync(CaptureRecipePageAsync, ProbeRecipeTargetAsync, ct);
                        if (recipes != null) await recipes.VerifyStagedActionAsync(step,CaptureRecipePageAsync,ProbeRecipeTargetAsync,ct);
                            if (recipes != null) await recipes.ObserveBeforeAsync(CaptureRecipeObservationAsync, ct);
                        _actionStarted = Observations.Now();
                        var consoleSince = Observations.LastSeq;
                        Observations.BeginAction(step.Id, step.Sensitive ? "Sensitive field" : step.Label, step.Kind);
                        Exception? stepError = null;   // action safety: a step that failed before acting committed nothing
                        try
                        {
                            ThrowIfUnexpectedDialog(); await ExecuteVerifiedStepAsync(step, ct); ThrowIfUnexpectedDialog();
                            if (workflow.ConsolePolicy is { } consolePolicy)
                            {
                                await Task.Delay(100, ct);   // errors are reported asynchronously by the page listener
                                var (stop, warnings) = consolePolicy.Evaluate(Observations.ConsoleEntries(), consoleSince);
                                foreach (var warning in warnings.Take(5)) Log?.Invoke("Warning: the page reported an error during this step: " + warning.Text.Split('\n')[0]);
                                if (stop != null) throw new InvalidOperationException(Services.Observation.ConsolePolicy.Explain(stop));
                            }
                        }
                        catch (Exception error) when ((stepError = error) is null) { throw; }   // never entered: only notes the error
                        finally
                        {
                            Observations.EndAction();
                            var number = workflow.Steps.IndexOf(step) + 1;
                            if (Ledger.Assess(step, number, Observations, started: stepError is not IWebsiteChange { ActionPerformed: false }, identity: actionIdentity) is { } committed)
                                Log?.Invoke($"  Step {number} {committed.Evidence}: if this run fails later it is not repeated automatically.");
                        }
                        step.Status = "Passed"; _options.ErrorRecovered?.Invoke(step.Id);
                        if (recipes != null)
                        {
                            Recipes.RecipeTargetState? state = null;
                            if (step.Kind is "fill" or "type" or "check" or "uncheck" or "select")
                                try { state = await ProbeRecipeTargetAsync(step, ct); } catch (Exception) when (!ct.IsCancellationRequested) { /* A verified redirect may have removed the field. Do not invent retained state. */ }
                            recipes.Completed(step, state);
                        }
                        Record(step, "Passed", stepStarted);
                        await CaptureDebugAsync(step, "After");
                        await CaptureStep(step, "After");
                    }
                    catch (OperationCanceledException) { step.Status = "Stopped"; Record(step, "Stopped", stepStarted); queue.Finish(step, StepRunState.Cancelled); throw; }
                    catch (Exception ex) when (step.Kind == "move" && step.Optional && ex is TimeoutException)
                    {
                        finished = StepRunState.Skipped;
                        step.Status = "Skipped optional hover";
                        Record(step, "Skipped", stepStarted, "Optional hover was unavailable.");
                        Log?.Invoke($"Step {workflow.Steps.IndexOf(step) + 1}: optional hover was unavailable; continuing. {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        // No longer executing: from here on the failed step can be deleted (a repair or retry then never runs it).
                        queue.Finish(step, StepRunState.Failed, RedactRuntimeValues(ex.Message));
                        if (recipes != null && flow == null && Recipes.RecipeRecoveryCoordinator.IsMismatch(ex))
                        {
                            var continuation = await recipes.FindAsync(CaptureRecipePageAsync, ProbeRecipeTargetAsync, ResolveVariables, m => Log?.Invoke(m), ct, failedIndex: workflow.Steps.IndexOf(step), executing: workflow, probeBatch: ProbeRecipeTargetsAsync);
                            if (continuation != null)
                            {
                                Record(step, "Replaced by recipe", stepStarted, continuation.Description);
                                    if (TestIsolation.Active && RecipeBoundaryForTests != null) await RecipeBoundaryForTests();
                                reportingRecipe = continuation.Version;
                                queue.ContinueRecipe(continuation, recipes.CurrentPlan);
                                foreach (var field in workflow.Steps.Where(s => s.Sensitive)) Observations.AddRunSecret(field.Value);
                                if (_executor == null) PrepareStudioLogic(workflow);
                                RecipeChanged?.Invoke(workflow, continuation.Version);
                                NoteLiveEditsApplied(workflow);
                                _iterationNestChoices = nestChoices = queue.ChoicesForRecipe;
                                availableNests = recipes.CurrentPlan.Available;
                                _options.ErrorRecovered?.Invoke(step.Id);
                                continue;
                            }
                        }
                        // The page no longer matches the recording: hand the browser to the user instead of failing.
                        _options.ErrorObserved?.Invoke(step.Id);
                        if (ex is IWebsiteChange change && _options.PauseForRepair && !ct.IsCancellationRequested)
                        {
                            RepairResult repair;
                            try
                            {
                                repair = await RepairAsync(workflow, step, workflow.Steps.IndexOf(step), iteration, ex, change.ActionPerformed, nestChoices,
                                    (reported, status, note) => Record(reported, status, null, note), ct);
                            }
                            catch (OperationCanceledException) { step.Status = "Stopped"; Record(step, "Stopped", stepStarted); queue.Mark(step, StepRunState.Cancelled); throw; }
                            if (repair.Resumed)
                            {
                                if (repair.FailedStepCompleted) { step.Status = "Passed"; _options.ErrorRecovered?.Invoke(step.Id); Record(step, "Passed", stepStarted); executed++; queue.Finish(step, StepRunState.Completed, "Its action was done; the repair continued after it."); }
                                continue;
                            }
                        }
                        failedStep = workflow.Steps.IndexOf(step) + 1; failedAction = step.Kind;
                        step.Status = "Failed";
                        await CaptureDebugAsync(step, "Failed");
                        await CaptureStep(step, "Failed");
                        var description = DescribeStep(step, workflow.Steps.IndexOf(step));
                        var failure = (ex is IWebsiteChange ? RepairPlanner.WebsiteChangedMessage + " " : "") + $"{description} failed: {RedactRuntimeValues(ex.Message)}";
                        // Network & Console Intelligence: what the page and the server did in response (observed evidence only).
                        try
                        {
                            await Observations.EnrichAsync(step.Id, CancellationToken.None);
                            var performed = ex is IWebsiteChange change2 ? change2.ActionPerformed : ex is not (TargetUnavailableException or TargetAmbiguousException);
                            if (Services.Observation.FailureDiagnosis.Explain(step, Observations, performed) is { } diagnosis)
                            {
                                failure += " " + RedactRuntimeValues(diagnosis.Summary);
                                foreach (var line in diagnosis.Evidence) Log?.Invoke("  evidence: " + RedactRuntimeValues(line));
                            }
                        }
                        catch (Exception) { /* the diagnosis is additional; the failure stands without it */ }
                        Record(step, "Failed", stepStarted, RedactRuntimeValues(ex.Message));
                        runError = failure;
                        ex.Data["WorkflowStep"] = workflow.Steps.IndexOf(step) + 1;
                        ex.Data["WorkflowAction"] = step.Kind;
                        ex.Data["WorkflowStage"] = ex.Message.StartsWith("API", StringComparison.Ordinal) ? "API request" : "Browser interaction or verification";
                        Log?.Invoke(failure);
                        try
                        {
                            await SaveFailureDiagnosticAsync(step, workflow.Steps.IndexOf(step), iteration, ex);
                        }
                        catch (Exception) { /* Preserve the original step failure. */ }
                        if (ex is TimeoutException) throw new TimeoutException(failure, ex);
                        throw new InvalidOperationException(failure, ex);
                    }
                    queue.Finish(step, finished);   // done: the walk continues after it, and it can be deleted now
                    executed++;
                    if (flow != null)
                    {
                        if (_executor?.TakeBranch() is { } branch) Log?.Invoke("  → " + _executor.ApplyBranch(flow, branch, step));
                        if (flow.Stopped) { Log?.Invoke("Workflow stopped successfully by a condition" + (flow.StopReason.Length > 0 ? ": " + flow.StopReason : ".")); break; }
                    }
                }
                reportSucceeded = true; recipeStatistics.Succeeded = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    runError ??= RedactRuntimeValues(ex.Message); // e.g. the VPN or API preparation before step 1
                    throw;
                }
                finally
                {
                    _reportLog = null;
                    // The rest of the workflow, so the report shows what never ran after a failure or stop.
                    foreach (var step in workflow.Steps.Where(s => s.Enabled && !reportedSteps.Contains((reportingRecipe?.RevisionId, s.Id))))
                        Record(step, step.Status == "Not chosen this run" ? "Not chosen" : "Not run");
                    // Steps deleted in this repetition before they ran: listed at their former place, never run.
                    foreach (var deleted in queue.DeletedDuringRun.Where(d => d.Iteration == iteration && d.LastState == StepRunState.Pending && d.Step.Enabled))
                    {
                        var source = deleted.RecipeRevision == null ? reportingRecipe :
                            options.RecipeManifest?.Versions.FirstOrDefault(v => v.RevisionId == deleted.RecipeRevision);
                        if (!reportedSteps.Contains((source?.RevisionId, deleted.Step.Id)))
                            Record(deleted.Step, "Not run", null, "Deleted from the workflow during the run.", deleted.Number, source);
                    }
                    if (TestIsolation.Active) RecipeReportForTests?.Invoke(stepResults);
                    if (liveScreenshots != null) await liveScreenshots.DisposeAsync();
                    await JobReporting.CompleteAsync(reportSettings, workflow.Name, iteration, reportStarted,
                        reportSucceeded ? "success" : ct.IsCancellationRequested ? "cancelled" : "failed", async () =>
                        {
                            if (!reportPrepared) throw new InvalidOperationException();
                            using var memory = new MemoryStream();
                            await CapturePreviewWithoutHintAsync(memory);
                            return memory.ToArray();
                        }, Log, ReportMetadata with { Comments = string.Join("\n", _trackedApiComments), UserAgent = reportPrepared ? CurrentUserAgent : "", BrowserVersion = BrowserVersion,
                            CompletedSteps = reportPrepared ? stepResults.Count(s => s.Status == "Passed") : 0, FailedStep = failedStep, FailedAction = failedAction,
                            Steps = stepResults, RunLog = reportLog?.Text ?? "", Error = runError }, reportId);
                    _trackedApiComments.Clear();
                }
            }
            var perRun = Math.Max(1, executed / options.RepeatCount);
            Progress?.Invoke(new RunProgress(perRun - 1, perRun, options.RepeatCount, "Workflow completed"));
            Log?.Invoke($"Workflow completed: {executed} step executions over {options.RepeatCount} run(s).");
            if (queue.Summary() is { } edits) Log?.Invoke(edits);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Log?.Invoke("Replay stopped."); throw; }
        finally
        {
            emergencyStop.Stop();
            try { EndRepair(); } catch (Exception ex) { Debug.WriteLine(ex.GetType().Name); }
            try { if (IsRecording) await StopRecordingAsync(); }
            catch (Exception) { /* Closing/cancelled browser must still release replay state. */ }
            finally { IsRecording = false; IsInserting = false; PauseRequested = false; InsertionBefore = null; _insertionWorkflow = null; }
            // Finish asynchronous teardown while this run still owns the engine.
            // A state callback can synchronously start another run.
            try { await _browser.LiveCore().GuardedScriptAsync("window.__autoweaver?.hidePointer();"); } catch (Exception) { /* Browser may be closing. */ }
            var finishedExecutor = _executor;
            var notify = IsRunning;
            IsRunning = false;
            _liveRun?.EndExecution();
            _recordSkipped = null;
            _planAtPause = null; _groupsAtPause = null; _runningAtPause = null;
            _deletionHooked = null; _syncedStructure = null;
            _liveRun = null; _activeRecipeCoordinator = null;
            _replayWorkflow = null; _lastRecordedSideVersion = null;
            _iterationNestChoices = new();
            _vars = null; _executor = null;
            _preparingIteration = false;
            IsPaused = false;
            _runCancellation = null;
            _reportLog = null;
            _trackedApiComments.Clear();
            // Runtime secrets are owned by the caller and are never copied into saved workflow steps.
            _options = new ReplayOptions();
            _apiRuntimeValues.Clear();
            _apiInputValues.Clear();
            _stepInputValue = null;
            _lastApiFetch = _repairApiValue = null;
            _followingCheckpoint = _checkpointAnchor = null;
            if (notify)
            {
                try { RunStateChanged?.Invoke(false); }
                finally { if (!IsRunning) PauseChanged?.Invoke(false); }
            }
            if (finishedExecutor?.ConditionSummary() is { Count: > 0 } conditionSummary)
                foreach (var line in conditionSummary) Log?.Invoke(line);
        }
    }

    /// <summary>This run's actions that may not be repeated automatically (see <see cref="ActionSafety"/>).</summary>
    public ActionLedger Ledger { get; } = new();

    /// <summary>A website dialog that appeared while a workflow (or an AI Mode action) was running; the run fails with it.</summary>
    private string? _unexpectedDialog;
    private bool _interactiveStep;

    /// <summary>
    /// During a run or an AI Mode action, a website dialog that no step expected is dismissed (never accepted) and the run
    /// fails with the reason: the same rule as the Background engine. Otherwise the person answers it in AutoWeaver's window.
    /// </summary>
    private void OnScriptDialogOpening(object? sender, CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        if (IsRunning || _interactiveStep)
        {
            var text = Observations.MaskText(e.Message.Length > 160 ? e.Message[..160] + "…" : e.Message);
            var kind = e.Kind switch { CoreWebView2ScriptDialogKind.Alert => "alert", CoreWebView2ScriptDialogKind.Confirm => "confirmation", CoreWebView2ScriptDialogKind.Prompt => "prompt", _ => "leave-page" };
            _unexpectedDialog ??= $"Unexpected browser dialog was dismissed ({kind}{(text.Length > 0 ? ": \"" + text + "\"" : "")}). Nothing was confirmed. Use a Background run with a dialog step for pages that ask this, or check why the page asked.";
            Log?.Invoke("A website " + kind + " dialog appeared during the run and was dismissed.");
            Observations.Mark("studio", "dialog", kind + " (unexpected)", "dismissed");
            return;   // not accepted: dismissed when the handler returns
        }
        var deferral = e.GetDeferral();
        _browser.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                var (accepted, entered) = AutoWeaver.StudioScriptDialog.Show(System.Windows.Window.GetWindow(_browser), e.Kind, e.Uri, e.Message, e.DefaultText);
                if (accepted) { if (e.Kind == CoreWebView2ScriptDialogKind.Prompt) e.ResultText = entered; e.Accept(); }
            }
            catch (Exception) { /* the browser went away while the dialog was open */ }
            finally { try { deferral.Complete(); } catch (Exception) { } }
        });
    }

    private void ThrowIfUnexpectedDialog()
    {
        if (_unexpectedDialog is { } reason) { _unexpectedDialog = null; throw new InvalidOperationException(reason); }
    }

    private async Task ExecuteVerifiedStepAsync(WorkflowStep original, CancellationToken ct)
    {
        _stepInputValue = null;
        _lastApiFetch = null;
        if (_repairApiValue is { } kept && kept.StepId != original.Id) _repairApiValue = null;
        _frameScope = original.Context.Frames.Count > 0 ? original.Context.Frames.ToList() : null;
        try { await ExecuteVerifiedStepInScopeAsync(original, ct); }
        finally { _frameScope = null; }
    }

    private async Task ExecuteVerifiedStepInScopeAsync(WorkflowStep original, CancellationToken ct)
    {
        if (WorkflowStepExecutor.Handles(original))
        {
            await (_executor ?? throw new InvalidOperationException("Logic steps were not prepared for this run.")).ExecuteAsync(original, ct);
            return;
        }
        try
        {
            var effective = await SelectTargetCandidateAsync(original, ct);
            await ExecuteStepAsync(effective, ct);
            _repairApiValue = null; // The step acted with its value; a later execution fetches a fresh one.
            if (effective.Outcome is { } outcome)
            {
                var expected = Variable.Replace(outcome.Expected, match => match.Groups[1].Value == "input"
                    ? _stepInputValue ?? throw new InvalidOperationException("This step did not produce an input value for its outcome check.")
                    : _options.Variables.TryGetValue(match.Groups[1].Value, out var value) ? value
                    : throw new InvalidOperationException($"Provide a value for variable '{match.Groups[1].Value}'."));
                if (outcome.Kind == "url") await WaitForUrlAsync(expected, outcome.TimeoutMs, ct, substring: true);
                else if (outcome.Kind == "response")
                    await Services.Observation.NetworkExpectations.VerifyAsync(Observations, outcome.Network ?? new NetworkExpectation(), _actionStarted, outcome.TimeoutMs, ct);
                else
                {
                    await WaitForDocumentAsync(ct, outcome.TimeoutMs);
                    await VerifyElementAsync(string.IsNullOrWhiteSpace(outcome.Selector) ? effective.Selector : outcome.Selector,
                        outcome.Kind, expected, outcome.TimeoutMs, ct, apiValue: effective.IsApiValue);
                }
            }
            await VerifyRecordingSignalsAsync(effective, ct);   // recording signals: wait for the request it sent when recorded
        }
        finally { _stepInputValue = null; }
    }

    private async Task VerifyElementAsync(string selector, string kind, string expected, int timeout, CancellationToken ct, bool stableValue = false, bool allowNavigation = true, bool apiValue = false)
    {
        if (string.IsNullOrWhiteSpace(selector)) throw new InvalidOperationException("Outcome verification requires a target selector.");
        var timer = Stopwatch.StartNew();
        long? matchedAt = null;
        OutcomeObservation? lastObservation = null;
        while (timer.ElapsedMilliseconds < timeout)
        {
            timer.Stop(); await WaitWhilePausedAsync(ct); timer.Start();
            // Auto-submit fields may disappear immediately after the final character. Only
            // the recorded destination (or its observed next target) can verify that transition.
            if (allowNavigation && stableValue && _followingCheckpoint != null && _navigationEpoch > _actionNavigationBaseline)
            {
                // The text was entered and the page moved on: this step has acted, whatever page it reached.
                try { await WaitForRecordedNavigationAsync(_followingCheckpoint.Url, Math.Max(100, timeout - (int)timer.ElapsedMilliseconds), ct, _followingCheckpoint.Intent); }
                catch (DestinationUnverifiedException ex) { throw new DestinationUnverifiedException(ex.Message, actionPerformed: true); }
                Log?.Invoke("Input completed and its recorded page transition was verified. The field was not filled again.");
                return;
            }
            // The page compares the value and returns only flags, including for passwords and API text.
            OutcomeObservation? result;
            if (apiValue && kind == "value")
            {
                var field = await ReadApiFieldAsync(selector, "read", null, ct);
                result = new() { Count = field.Available ? 1 : 0, Matches = field.Available && field.Actual == expected,
                    ActualLength = field.Actual.Length, Focused = field.Focused, Reason = "different" };
            }
            else
            {
                var raw = await ExecuteScriptAsync($"window.__autoweaver?.verify({Js(ResolveVariables(selector))},{Js(kind)},{Js(expected)}) ?? null");
                result = JsonSerializer.Deserialize<OutcomeObservation>(raw, Json);
            }
            lastObservation = result;
            if (!string.IsNullOrWhiteSpace(result?.Error)) throw new InvalidOperationException(result.Error);
            if (result?.Count > 1) throw new InvalidOperationException("Outcome verification matched multiple elements. Inspect or edit its selector.");
            if (result?.Matches == true)
            {
                matchedAt ??= timer.ElapsedMilliseconds;
                if (!stableValue || timer.ElapsedMilliseconds - matchedAt >= Math.Min(100, timeout / 4)) return;
            }
            else matchedAt = null;
            await Task.Delay(Math.Min(50, Math.Max(10, timeout / 10)), ct);
        }
        if (kind == "value")
        {
            var detail = lastObservation?.Count == 0 ? "The field is no longer present." : lastObservation?.Reason switch
            {
                "empty" => "The field is empty after input.",
                "line-breaks" => "The field differs only by removed line breaks; check the endpoint response format.",
                "whitespace" => "The field differs only in leading or trailing whitespace.",
                "different" => "The field contains different text after input.",
                "matched" => "The value matched briefly but did not remain stable.",
                _ => "The field could not be inspected."
            };
            var lengths = lastObservation?.ActualLength is int length
                ? $" Expected length: {expected.Length}; observed length: {length}; focused: {lastObservation.Focused}." : "";
            throw new ValueNotRetainedException("Input verification failed: " + detail + lengths);
        }
        throw new TimeoutException("Outcome verification failed: the expected state was not observed. The action was not repeated.");
    }

    private async Task ExecuteStepAsync(WorkflowStep step, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (step.Kind == "navigate")
        {
            var url = ResolveVariables(step.Url);
            ValidateUrl(url);
            if (step.Value == "checkpoint") await WaitForRecordedNavigationAsync(url, step.TimeoutMs, ct, step.Intent);
            else await NavigateAsync(url, ct, step.TimeoutMs);
            return;
        }
        if (step.Kind == "wait") { await DelayAsync(step.DelayMs, ct); return; }
        if (step.Kind == "manual") { Pause(); await WaitWhilePausedAsync(ct); return; }
        if (step.Kind == "waitUrl")
        {
            var useSubstring = !string.IsNullOrWhiteSpace(step.Value);
            await WaitForUrlAsync(ResolveVariables(useSubstring ? step.Value : step.Url), step.TimeoutMs, ct, useSubstring);
            return;
        }
        if (step.Kind == "back")
        {
            if (!_browser.LiveCore().CanGoBack) throw new InvalidOperationException("There is no previous page in this browser session.");
            await NavigateOperationAsync(() => _browser.LiveCore().GoBack(), ct, step.TimeoutMs);
            return;
        }
        if (step.Kind == "reload") { await NavigateOperationAsync(() => _browser.LiveCore().Reload(), ct, step.TimeoutMs); return; }
        if (step.Kind == "screenshot")
        {
            var path = Path.Combine(CapturesDirectory, $"capture-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
            await CaptureScreenshotAsync(path);
            Log?.Invoke($"Screenshot saved: {path}");
            return;
        }
        await WaitForDocumentAsync(ct, step.TimeoutMs);
        EnsureExpectedOrigin(step.Url);
        if (step.Kind == "waitHidden") { await WaitForHiddenAsync(step.Selector, step.TimeoutMs, ct); return; }
        if (step.Kind == "waitText")
        {
            await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct, readOnly: true);
            await WaitForTextAsync(step.Selector, await ResolveStepValueAsync(step, ct), step.TimeoutMs, ct); return;
        }
        if (step.Kind == "scroll") { await ScrollAsync(step, ct); return; }
        if (step.Kind == "key")
        {
            if (!string.IsNullOrWhiteSpace(step.Selector)) await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
            var keyValue = await ResolveStepValueAsync(step, ct);
            if (!string.IsNullOrWhiteSpace(step.Selector))
            {
                await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
                var focused = await ExecuteScriptAsync($"window.__autoweaver?.focus({Js(ResolveVariables(step.Selector))}) ?? false");
                if (focused != "true") throw new InvalidOperationException("The keyboard target could not receive focus.");
            }
            await SendKeyAsync(keyValue, ct);
            return;
        }
        if (step.Kind == "move" && string.IsNullOrWhiteSpace(step.Selector))
        {
            await MoveAsync(step.X, step.Y, step.Path, step.X, step.Y, ct);
            return;
        }
        var resolved = await ResolveTargetAsync(step.Selector, step.Kind == "move" && step.Optional ? Math.Min(step.TimeoutMs, 1500) : step.TimeoutMs, ct, step.Kind is "assertText" or "extract");
        switch (step.Kind)
        {
            case "waitFor": return;
            case "move": await MoveAsync(resolved.X, resolved.Y, step.Path, step.X, step.Y, ct); return;
            case "click": await ClickAsync(resolved, step, ct); return;
            case "doubleClick": await ClickAsync(resolved, step, ct, "left", 2); return;
            case "rightClick": await ClickAsync(resolved, step, ct, "right"); return;
            case "drag": await DragAsync(step, resolved, ct); return;
            case "check":
            case "uncheck":
                if (resolved.Checked == null) throw new InvalidOperationException("Check and uncheck need a checkbox or radio button.");
                var desired = step.Kind == "check";
                if (resolved.Checked != desired) await ClickAsync(resolved, step, ct);
                await VerifyElementAsync(step.Selector, desired ? "checked" : "unchecked", "", step.TimeoutMs, ct);
                return;
            case "fill":
            case "type":
                if (resolved.InputType is "file") throw new InvalidOperationException("File upload needs a manual step; file paths are not recorded.");
                if (!resolved.Editable) throw new InvalidOperationException("Text input steps need an editable text field. Choose a text input, textarea, or editable content.");
                var text = await ResolveStepValueAsync(step, ct);
                var compatibleText = step.IsApiValue ? text : TextInputValue.ForTarget(text, resolved.Tag, resolved.InputType);
                if (compatibleText != text) Log?.Invoke("Single-line input: removed response line breaks before typing and verification; other characters are unchanged.");
                text = compatibleText;
                _stepInputValue = text;
                // A missing API value must never count as a successful empty-field fill.
                // A deliberately blank literal fill is still allowed.
                if (step.IsApiValue && text.Length == 0)
                    throw new InvalidOperationException($"API returned an empty value for '{step.Label}'. The workflow stopped before the next action.");
                if (text.Length > 100000) throw new InvalidOperationException("A fill value is too large (maximum 100,000 characters).");
                if (step.IsApiValue)
                {
                    var input = _lastApiFetch?.Input ?? _repairApiValue?.Input ?? throw new InvalidOperationException("API input state is unavailable.");
                    await PopulateApiAsync(step, resolved, input, ct);
                    if (step.Kind == "fill") _stepInputValue = input.Expected;
                    return;
                }
                if (step.Kind == "fill") { await FillAsync(step, resolved, text, ct); return; }
                await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
                var focused = await ExecuteScriptAsync($"window.__autoweaver?.focus({Js(ResolveVariables(step.Selector))}) ?? false");
                if (focused != "true") throw new InvalidOperationException("The text target could not receive focus.");
                await InsertTextAsync(text, step.Selector, ct);
                return;
            case "select":
                if (!string.Equals(resolved.Tag, "select", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Select steps require a native HTML select element.");
                if (resolved.Multiple) throw new InvalidOperationException("Multiple-selection lists require manual steps in this version.");
                var selectedValue = await ResolveStepValueAsync(step, ct);
                if (step.IsApiValue) resolved = await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
                await SelectAsync(step, resolved, selectedValue, ct); return;
            case "assertText":
                var expected = await ResolveStepValueAsync(step, ct);
                if (step.IsApiValue) resolved = await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct, readOnly: true);
                if (!resolved.Text.Contains(expected, StringComparison.Ordinal))
                    throw new InvalidOperationException("Text assertion failed: the element did not contain the expected text.");
                return;
            case "extract":
                var name = WorkflowVariables.ExtractName(step.Value);   // one rule for both engines and the input prompt (0.20.5)
                if (!Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_]*$")) throw new InvalidOperationException("Extract value must be a variable name, such as order_number.");
                if (resolved.InputType is "password") throw new InvalidOperationException("Password fields cannot be extracted.");
                _options.Variables[name] = resolved.Text;
                Log?.Invoke($"Extracted text into variable '{name}'.");
                return;
            default: throw new InvalidOperationException($"Unsupported step kind: {step.Kind}");
        }
    }

    private const int InputAttempts = 3;

    /// <summary>
    /// Fill replaces the whole value, so it can safely start over when a stray click or keypress
    /// steals focus or changes the text mid-way. It never refills after the page has navigated.
    /// </summary>
    private async Task FillAsync(WorkflowStep step, ResolvedTarget resolved, string text, CancellationToken ct)
    {
        var epoch = _navigationEpoch;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // The recorded click or Tab may already have focused this field.
                // A second click can reopen menus or run a site handler twice.
                if (!await IsTextTargetFocusedAsync(step.Selector)) await ClickAsync(resolved, step, ct);
                await RequireTextTargetFocusAsync(step.Selector, ct);
                await SendKeyAsync("Control+A", ct);
                await RequireTextTargetFocusAsync(step.Selector, ct);
                if (text.Length == 0) await SendKeyAsync("Backspace", ct);
                await InsertTextAsync(text, step.Selector, ct);
                await VerifyElementAsync(step.Selector, "value", text, step.TimeoutMs, ct, stableValue: true, allowNavigation: !step.IsApiValue);
                if (step.IsApiValue) Log?.Invoke("API fill verified against the field value. Continuing to the next step.");
                return;
            }
            catch (Exception ex) when (ex is InputInterruptedException or ValueNotRetainedException
                && attempt < InputAttempts && !ct.IsCancellationRequested && _navigationEpoch == epoch)
            {
                Log?.Invoke($"Typing was interrupted ({(ex is InputInterruptedException ? "the field lost focus" : "the field's text changed")}). Filling the field again: attempt {attempt + 1} of {InputAttempts}.");
                await WaitForStillPointerAsync(ct);
                resolved = await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
            }
        }
    }

    private sealed class InputInterruptedException(string message) : InvalidOperationException(message);
    private sealed class ValueNotRetainedException(string message) : TimeoutException(message);

    private async Task<string> ResolveStepValueAsync(WorkflowStep step, CancellationToken ct)
    {
        if (!step.IsApiValue) return _stepInputValue = ResolveVariables(step.Value);
        // A step that is retried after a repair keeps the value it already fetched: one request per execution.
        if (_repairApiValue is { } kept && kept.StepId == step.Id)
        {
            Log?.Invoke($"Using the value already fetched for '{step.Label}'; the endpoint is not called again.");
            _lastApiFetch = kept;
            return _stepInputValue = kept.Input.Normalized;
        }
        // A fresh request belongs to this execution of this step. Returned text stays literal,
        // in memory, and is never assigned back to the saved step or expanded as {{variables}}.
        using var provider = new ApiValueProvider(new Uri(Proxy.ProxyUri));
        var field = await ReadApiFieldAsync(step.Selector, "read", null, ct);
        var input = await provider.FetchInputAsync(step.ApiEndpoint, step.TimeoutMs, field, ct);
        var value = input.Normalized;
        _lastApiFetch = (step.Id, input);
        _apiInputValues.Add(input);
        input.Log(message => Log?.Invoke(message));
        if (input.Response.Value.Length > 0) _apiRuntimeValues.Add(input.Response.Value);
        if (input.Response.OriginalResponse.Length > 0) _apiRuntimeValues.Add(input.Response.OriginalResponse);
        // Log only the response length, never the API's personal data.
        Log?.Invoke($"API response for '{step.Label}': {(string.IsNullOrWhiteSpace(value) ? "empty" : $"{value.Length} characters")}");
        if (value.Length > 0) _apiRuntimeValues.Add(value);
        if (step.TrackApiValueOnJobs) _trackedApiComments.Add(step.Label + ": " + value);
        await WaitWhilePausedAsync(ct);
        EnsureExpectedOrigin(step.Url);
        return _stepInputValue = value;
    }

    private async Task<bool> IsTextTargetFocusedAsync(string selector) =>
        await ExecuteScriptAsync($"window.__autoweaver?.isFocused({Js(ResolveVariables(selector))}) ?? false") == "true";

    private async Task RequireTextTargetFocusAsync(string selector, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!await IsTextTargetFocusedAsync(selector))
            throw new InputInterruptedException("The text field lost focus while typing. Replay stopped before sending more text.");
    }

    private async Task InsertTextAsync(string text, string selector, CancellationToken ct, Func<bool>? permitted = null, Func<CancellationToken, Task<bool>>? targetCurrent = null)
    {
        if (permitted?.Invoke() == false) throw new InvalidOperationException("The page navigated during API input; typing stopped.");
        if (targetCurrent != null && !await targetCurrent(ct)) throw new InvalidOperationException("The target frame navigated during API input; typing stopped.");
        await RequireTextTargetFocusAsync(selector, ct);
        if (text.Length > 500) await CdpAsync("Input.insertText", new { text }, ct);
        else
        {
            string? previous = null;
            foreach (var rune in text.EnumerateRunes())
            {
                var next = rune.ToString();
                await DelayAsync(_rhythm.KeyDelay(previous, next), ct); // DelayAsync applies the replay speed.
                await WaitWhilePausedAsync(ct);
                if (permitted?.Invoke() == false) throw new InvalidOperationException("The page navigated during API input; typing stopped.");
                if (targetCurrent != null && !await targetCurrent(ct)) throw new InvalidOperationException("The target frame navigated during API input; typing stopped.");
                await RequireTextTargetFocusAsync(selector, ct);
                await CdpAsync("Input.insertText", new { text = next }, ct);
                previous = next;
            }
        }
    }

    private async Task SelectAsync(WorkflowStep step, ResolvedTarget target, string value, CancellationToken ct)
    {
        if (!string.Equals(target.Tag, "select", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Select steps require a native HTML select element.");
        var index = target.Options.FindIndex(x => x.Value == value);
        if (index < 0)
        {
            var labels = target.Options.Select((option, optionIndex) => (option, optionIndex)).Where(item => item.option.Text == value).ToArray();
            if (labels.Length > 1) throw new InvalidOperationException("More than one option has that label. Use the option value instead.");
            if (labels.Length == 1) index = labels[0].optionIndex;
        }
        if (index < 0) throw new InvalidOperationException("The recorded option is no longer available.");
        if (target.Options[index].Disabled) throw new InvalidOperationException("The selected option is disabled.");
        if (target.Multiple) throw new InvalidOperationException("Multiple-selection lists require manual steps in this version.");
        var wanted = target.Options[index].Value;
        var arrows = target.Options.Take(index).Count(x => !x.Disabled);
        var epoch = _navigationEpoch;
        for (var attempt = 1; ; attempt++)
        {
            await ClickAsync(target, step, ct);
            await SendKeyAsync("Home", ct);
            for (var i = 0; i < arrows; i++) { await SendKeyAsync("ArrowDown", ct); await DelayAsync(25, ct); }
            await SendKeyAsync("Enter", ct);
            var actual = await ReadResolvedAsync(step.Selector);
            if (actual?.Value == wanted) return;
            // A hand on the mouse over the open list changes the highlighted option. Choosing
            // again is safe: it only sets this list's value, and never after the page navigated.
            if (attempt >= InputAttempts || _navigationEpoch != epoch) throw new InvalidOperationException("The browser did not select the expected option.");
            Log?.Invoke($"The list did not keep the recorded option (the pointer may have moved over it). Choosing again: attempt {attempt + 1} of {InputAttempts}.");
            await WaitForStillPointerAsync(ct);
            target = await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
        }
    }

    private const int ClickAttempts = 8;

    /// <summary>
    /// Clicks until the page confirms the target received it. A retry happens only when the
    /// receipt proves the target was not clicked (the press landed elsewhere, or the pointer
    /// was dragged off before release), so a delivered click is never repeated.
    /// </summary>
    private object? _clickAim;
    private async Task ClickAsync(ResolvedTarget target, WorkflowStep step, CancellationToken ct, string button = "left", int count = 1)
    {
        var previousAim = _clickAim;
        var aim = _rhythm.Aim(1, 1);
        _clickAim = new { x = aim.X, y = aim.Y };
        try
        {
            target = await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
            await ClickWithAimAsync(target, step, ct, button, count);
        }
        finally { _clickAim = previousAim; }
    }

    private async Task ClickWithAimAsync(ResolvedTarget target, WorkflowStep step, CancellationToken ct, string button, int count)
    {
        var browserInput = false; // Automatic mode: set once the real mouse could not deliver this click.
        for (var attempt = 1; ; attempt++)
        {
            var (miss, usedReal) = await ClickOnceAsync(target, step, ct, button, count, attempt, browserInput);
            if (miss == null) return;
            if (attempt >= ClickAttempts)
                throw new InvalidOperationException($"The click never reached its target in {ClickAttempts} attempts ({miss}). Something kept moving the mouse or covering the element.");
            if (usedReal && _options.AdaptiveInput)
            {
                browserInput = true;
                Log?.Invoke($"The real mouse could not deliver the click ({miss}); the target was not clicked. Retrying with browser input: attempt {attempt + 1} of {ClickAttempts}.");
            }
            else
            {
                // Never a second press after the page sent an order-like request for this step: the first may have counted.
                if (Observations.RequestsFor(step.Id).FirstOrDefault(ActionSafety.IsStateChanging) is { } sent)
                    throw new InvalidOperationException($"The click was not confirmed ({miss}), but the page had already sent {sent.Method} {sent.Url}: it may have counted, so it was not repeated.");
                Log?.Invoke($"Click missed its target ({miss}). The target was not clicked, so it is safe to retry: attempt {attempt + 1} of {ClickAttempts}.");
                if (usedReal) await WaitForStillPointerAsync(ct);
            }
            target = await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
        }
    }

    /// <summary>One verified click. Miss is null when it landed; UsedReal says whether the real mouse delivered (or tried to deliver) it.</summary>
    private async Task<(string? Miss, bool UsedReal)> ClickOnceAsync(ResolvedTarget target, WorkflowStep step, CancellationToken ct, string button, int count, int attempt, bool browserInput)
    {
        // The input is chosen per attempt, so the move and the press use the same kind.
        var real = !browserInput && UseRealInput;
        // The recorded hand movement is replayed once; retries move straight back to the target.
        real = await MoveAsync(target.X, target.Y, attempt == 1 ? step.Path : null, step.X, step.Y, ct, real);
        // Resolve once more after movement: layout changes must not turn a click into a different action.
        var check = await ResolveTargetAsync(step.Selector, step.TimeoutMs, ct);
        if (Math.Abs(check.X - target.X) > 2 || Math.Abs(check.Y - target.Y) > 2)
            real = await MoveAsync(check.X, check.Y, null, 0, 0, ct, real);
        // Automatic mode: focus may have moved to another app during the movement.
        if (real && _options.AdaptiveInput && (!DesktopAvailable || !_cursor.IsForeground)) real = false;
        await WaitWhilePausedAsync(ct);
        var receipt = new ClickReceipt(Guid.NewGuid().ToString("N"));
        var armed = await ExecuteScriptAsync($"window.__autoweaver?.armClick({Js(ResolveVariables(step.Selector))},{Js(button)},{Js(receipt.Id)}) ?? false") == "true";
        _clickReceipt = armed ? receipt : null;
        var epoch = _navigationEpoch;
        var stayed = true;
        try
        {
            for (var clickCount = 1; clickCount <= count; clickCount++)
            {
                await WaitForInputAsync(ct);
                if (real && _options.AdaptiveInput && !UseRealInput) real = false;
                if (real)
                {
                    // Never press blind: the user's hand can move the mouse at any moment.
                    if (!await SettleCursorAsync(check.X, check.Y, ct)) return (clickCount == 1 ? "the mouse was moving" : "the mouse moved between clicks", true);
                    Interlocked.Increment(ref _inputsDispatched);   // counted before the press (AI Mode's "not pressed" signal)
                    try { if (!_cursor.TryPress(button)) return ("the pointer left the browser", true); }
                    catch (InvalidOperationException) when (_options.AdaptiveInput) { return ("another window covers the browser", true); }
                }
                else await CdpAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x = check.X, y = check.Y, button, buttons = button == "left" ? 1 : 2, clickCount }, ct);
                try { await Task.Delay(_rhythm.PressHold(), ct); }
                finally
                {
                    // Never leave a mouse button down when replay is stopped or paused.
                    if (real)
                    {
                        try { stayed &= _cursor.IsAt(check.X, check.Y); } catch (Exception) { stayed = false; }
                        _cursor.Release(button);
                    }
                    else await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = check.X, y = check.Y, button, buttons = 0, clickCount }, CancellationToken.None);
                }
                // Native input is queued to Chromium; yield before a dependent DOM read or keystroke.
                await Task.Delay(Random.Shared.Next(35, 96), ct);
                if (clickCount < count) await Task.Delay(Random.Shared.Next(45, 111), ct);
            }
            // Without a probe (no page script) keep the previous, unverified behaviour.
            if (!armed) return (null, real);
            return (await AwaitClickReceiptAsync(receipt, check, button, count, epoch, stayed, ct), real);
        }
        finally
        {
            _clickReceipt = null;
            if (armed)
            {
                try { _ = _browser.LiveCore().GuardedScriptAsync($"window.__autoweaver?.disarmClick({Js(receipt.Id)})"); }
                catch (Exception) { /* The page may be navigating; a new click re-arms anyway. */ }
            }
        }
    }

    /// <summary>Places the cursor on the point and confirms it stayed there. A moving hand makes this fail without pressing.</summary>
    private async Task<bool> SettleCursorAsync(double x, double y, CancellationToken ct)
    {
        for (var i = 0; i < 4; i++)
        {
            _cursor.Move(x, y);
            await Task.Delay(i == 0 ? 8 : 30, ct);
            if (_cursor.IsAt(x, y)) return true;
        }
        return false;
    }

    /// <summary>Before a retry, waits until the user has stopped moving the mouse (up to a few seconds).</summary>
    private async Task WaitForStillPointerAsync(CancellationToken ct)
    {
        if (!UseRealInput) return;
        var last = _cursor.Position;
        var still = Stopwatch.StartNew();
        var total = Stopwatch.StartNew();
        var logged = false;
        while (still.ElapsedMilliseconds < 300 && total.ElapsedMilliseconds < 8000)
        {
            await WaitForInputAsync(ct);
            await Task.Delay(40, ct);
            var now = _cursor.Position;
            if (Math.Abs(now.X - last.X) <= .5 && Math.Abs(now.Y - last.Y) <= .5) continue;
            last = now;
            still.Restart();
            if (!logged && total.ElapsedMilliseconds > 400) { Log?.Invoke("Waiting for the mouse to stop moving before retrying the click."); logged = true; }
        }
    }

    private async Task<string?> AwaitClickReceiptAsync(ClickReceipt receipt, ResolvedTarget target, string button, int count, long epoch, bool stayed, CancellationToken ct)
    {
        var select = string.Equals(target.Tag, "select", StringComparison.OrdinalIgnoreCase);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            // Messages survive a navigation; the direct read covers a page that intercepts messaging.
            var raw = await ExecuteScriptAsync($"window.__autoweaver?.clickState({Js(receipt.Id)}) ?? null");
            var state = raw is "null" or "" ? null : JsonSerializer.Deserialize<ClickProbeState>(raw, Json);
            if (state != null) receipt.Merge(state);
            // A press and release both on the target is a click even if the page swallowed the
            // click event or re-rendered; a press that stayed put is too (menus that act on press).
            var pressed = receipt.Down && (receipt.Up || stayed || select);
            // Pressed on the element and released on its replacement: the browser sent the click to their common parent,
            // so the page never received it (a re-render during the press; found by the step fault matrix). A miss: the
            // target was not clicked, and the click is made again on the current element.
            // Chromium then sends the click to their common parent, or no click at all when the pressed element left the page.
            if (button != "right" && count == 1 && receipt.Down && receipt.Up && receipt.Clicks == 0 && receipt.Swapped && (receipt.StrayClick || timer.ElapsedMilliseconds > 120))
                return "the page replaced the element while it was pressed, so the click never reached it";
            var landed = button == "right" ? receipt.Context || pressed
                : count >= 2 ? receipt.Double || receipt.Clicks >= 2 || pressed
                : receipt.Clicks > 0 || pressed;
            // Pressed on the target, released elsewhere (the page moved it during the press), no click delivered.
            var movedAway = button != "right" && count == 1 && receipt.Down && !receipt.Up && receipt.StrayUp && receipt.Clicks == 0;
            if (movedAway && timer.ElapsedMilliseconds > 120) return "the page moved the element while it was pressed, so the click never reached it";
            var lostToSwap = button != "right" && count == 1 && (receipt.Swapped || movedAway) && receipt.Clicks == 0;
            if (landed && !lostToSwap) return null;
            if (_navigationEpoch != epoch || _navigating || state == null && raw is "null")
            {
                if (receipt.Down || receipt.Clicks > 0 || receipt.Context) return null;
                if (receipt.Stray)
                    throw new InvalidOperationException("The click landed outside its target and the page navigated somewhere else. Replay stopped so nothing else is clicked on an unexpected page.");
                return null; // The page left before reporting anything: keep the previous behaviour.
            }
            if (timer.ElapsedMilliseconds > 600)
                return receipt.Down ? "the pointer was dragged off the target before release"
                    : receipt.Stray ? "the press landed on a different element"
                    : "the press never reached the page";
            await Task.Delay(20, ct);
        }
    }

    /// <summary>Moves the pointer. Returns whether the real mouse is still in use (automatic mode may switch mid-move).</summary>
    private async Task<bool> MoveAsync(double targetX, double targetY, List<PointerPoint>? path, double recordedX, double recordedY, CancellationToken ct, bool? useReal = null)
    {
        if (!double.IsFinite(targetX) || !double.IsFinite(targetY)) throw new InvalidOperationException("Invalid pointer coordinates.");
        await WaitForInputAsync(ct);
        var real = useReal ?? UseRealInput;
        var start = real ? _cursor.Position : new System.Windows.Point(_pointerX, _pointerY);
        var samples = _rhythm.Path(start.X, start.Y, targetX, targetY, _options.Speed);
        var timer = Stopwatch.StartNew();
        foreach (var sample in samples)
        {
            timer.Stop();
            await WaitForInputAsync(ct);
            timer.Start();
            var remaining = sample.TimeMs - (int)timer.ElapsedMilliseconds;
            if (remaining > 0) await Task.Delay(remaining, ct);
            real = await MovePointAsync(sample.X, sample.Y, ct, real);
        }
        return real;
    }

    private async Task<bool> MovePointAsync(double x, double y, CancellationToken ct, bool real)
    {
        await WaitForInputAsync(ct);
        if (real && _options.AdaptiveInput && (!DesktopAvailable || !_cursor.IsForeground)) real = false;
        if (real)
        {
            try { _cursor.Move(x, y); }
            // Automatic mode: AutoWeaver lost focus mid-move; continue with browser input.
            catch (InvalidOperationException) when (_options.AdaptiveInput) { real = false; }
        }
        if (!real) await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, button = "none", buttons = 0 }, ct);
        _pointerX = x; _pointerY = y;
        return real;
    }

    /// <param name="paceToY">When set, the wheel pace eases towards this vertical offset (for example the page's end)
    /// instead of this step's own stopping point: used while looking for a target whose position is unknown.</param>
    /// <summary>The replayed workflow's "natural mouse-wheel scrolling" choice; off means fast, direct scrolling.</summary>
    private bool _naturalScrolling;

    private async Task ScrollAsync(WorkflowStep step, CancellationToken ct, double? paceToY = null)
    {
        if (!_naturalScrolling)
        {
            // Fast: set the position directly, then confirm. A page that resists (scroll hijacking, snapping)
            // falls through to wheel input below.
            await WaitWhilePausedAsync(ct);
            var info = await ReadScrollInfoAsync(step.Selector);
            if (info?.Count > 1) throw new InvalidOperationException("The scroll selector matches multiple containers. Choose a unique target.");
            // Same safety rule as wheel scrolling: never move a scroller that is hidden, disabled or covered (for
            // example by a dialog); those cases fall through to the checks below, which stop with the cause.
            if (info?.Count == 1 && info.Visible && info.Enabled && !info.Obscured)
            {
                // A visible glide (eased, distance-based); paused or taken over by the person, it carries on from where
                // the page is. Only a page without the engine jumps directly.
                var glide = GlideOutcome.Moved;
                for (var pass = 0; pass < 4 && glide == GlideOutcome.Moved; pass++) glide = await GlideToAsync(step.Selector, step.X, step.Y, ct);
                if (glide == GlideOutcome.Unavailable)
                    await ExecuteScriptAsync($"window.__autoweaver?.setScroll({Js(ResolveVariables(step.Selector))},{JsonSerializer.Serialize(step.X)},{JsonSerializer.Serialize(step.Y)}) ?? false");
                var after = await ReadScrollInfoAsync(step.Selector);
                if (after?.Count == 1
                    && Math.Abs(Math.Clamp(step.X, 0, Math.Max(0, after.ScrollWidth - after.ClientWidth)) - after.ScrollX) < 3
                    && Math.Abs(Math.Clamp(step.Y, 0, Math.Max(0, after.ScrollHeight - after.ClientHeight)) - after.ScrollY) < 3)
                    return;
            }
        }
        // Read offsets before asking for an exposed hit point. Modal focus and browser scroll
        // restoration can reproduce the recorded offset while the background is covered.
        // An already satisfied step must not move the pointer or scroll that background.
        var timer = Stopwatch.StartNew();
        var moved = false;
        var boundaryLogged = false;
        double lastX = 0, lastY = 0;
        while (timer.ElapsedMilliseconds < step.TimeoutMs)
        {
            timer.Stop();
            await WaitWhilePausedAsync(ct);
            timer.Start();
            var target = await ReadScrollInfoAsync(step.Selector);
            if (target?.Count > 1) throw new InvalidOperationException("The scroll selector matches multiple containers. Choose a unique target.");
            if (target?.Count != 1) { await Task.Delay(100, ct); continue; }
            var desiredX = Math.Clamp(step.X, 0, Math.Max(0, target.ScrollWidth - target.ClientWidth));
            var desiredY = Math.Clamp(step.Y, 0, Math.Max(0, target.ScrollHeight - target.ClientHeight));
            if (!boundaryLogged && (Math.Abs(desiredX - step.X) > 3 || Math.Abs(desiredY - step.Y) > 3))
            {
                Log?.Invoke("Scroll adjusted to the current page boundary (the viewport or page size changed).");
                boundaryLogged = true;
            }
            var dx = desiredX - target.ScrollX; var dy = desiredY - target.ScrollY;
            if (Math.Abs(dx) < 3 && Math.Abs(dy) < 3) return;
            if (!target.Visible || target.Obscured)
                throw new InvalidOperationException("The scroll container needs to move but is hidden or covered by another element. Close the covering dialog or bring the container into view before this step.");
            if (!target.Enabled) throw new InvalidOperationException("The scroll container needs to move but is disabled.");
            if (!moved || Math.Abs(target.X - lastX) > 2 || Math.Abs(target.Y - lastY) > 2)
            {
                await MoveAsync(target.X, target.Y, null, 0, 0, ct);
                moved = true; lastX = target.X; lastY = target.Y;
                // Movement may open a menu or otherwise alter hit testing. Recheck before the wheel.
                continue;
            }
            await WaitForInputAsync(ct);
            // Small feedback-controlled wheel increments avoid the old 450px jumps.
            // Ease toward the destination; read actual offsets again before more input.
            // Notch size, pace and the odd reading pause follow this run's style.
            await CdpAsync("Input.dispatchMouseEvent", new { type = "mouseWheel", x = target.X, y = target.Y, deltaX = _rhythm.WheelDelta(dx), deltaY = _rhythm.WheelDelta(dy) }, ct);
            await Task.Delay(_rhythm.WheelPause(_options.Speed, paceToY is { } end ? Math.Abs(end - target.ScrollY) : Math.Max(Math.Abs(dx), Math.Abs(dy))), ct);
        }
        throw new TimeoutException("The scroll container was not found or the recorded position could not be reached before the step timeout.");
    }

    private async Task<ResolvedTarget?> ReadScrollInfoAsync(string selector)
    {
        var raw = await ExecuteScriptAsync($"window.__autoweaver?.scrollInfo({Js(ResolveVariables(selector))}) ?? null");
        var target = JsonSerializer.Deserialize<ResolvedTarget>(raw, Json);
        if (!string.IsNullOrWhiteSpace(target?.Error)) throw new InvalidOperationException(target.Error);
        return target;
    }

    private string DescribeStep(WorkflowStep step, int index)
    {
        var label = step.Sensitive ? "Sensitive field" : RedactRuntimeValues(step.Label);
        var selector = string.IsNullOrWhiteSpace(step.Selector) ? "" : $" [selector: {RedactRuntimeValues(step.Selector)}]";
        return $"Step {index + 1} '{label}' ({step.Kind}){selector}";
    }

    internal string RedactRuntimeValues(string value)
    {
        foreach (var runtimeValue in _options.Variables.Values.Concat(_apiRuntimeValues).Where(v => !string.IsNullOrEmpty(v)).OrderByDescending(v => v.Length))
            value = value.Replace(runtimeValue, "[runtime value]", StringComparison.Ordinal);
        return value;
    }

    private async Task SaveFailureDiagnosticAsync(WorkflowStep step, int index, int iteration, Exception exception)
    {
        var directory = CapturesDirectory;
        Directory.CreateDirectory(directory);
        var basename = Path.Combine(directory, $"failure-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
        ResolvedTarget? target = null;
        JsonElement? structure = null;
        try { structure = JsonSerializer.Deserialize<JsonElement>(await ExecuteScriptAsync($"window.__autoweaver?.targetStructure({Js(ResolveVariables(step.Selector))}) ?? null")); } catch (Exception) { }
        try { target = await ReadScrollInfoAsync(step.Selector); } catch (Exception) { /* The page may have navigated away. */ }
        static string PageLocation(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path) : "";
        var diagnostic = new
        {
            timestamp = DateTimeOffset.Now,
            stepNumber = index + 1,
            stepId = step.Id,
            iteration,
            kind = step.Kind,
            label = step.Sensitive ? "Sensitive field" : RedactRuntimeValues(step.Label),
            selector = RedactRuntimeValues(step.Selector),
            expectedPage = RedactRuntimeValues(PageLocation(step.Url)),
            actualPage = RedactRuntimeValues(PageLocation(CurrentUrl)),
            timeoutMs = step.TimeoutMs,
            errorType = exception.GetType().Name,
            structure,
            error = RedactRuntimeValues(exception.Message),
            target = target == null ? null : new
            {
                target.Count, target.Visible, target.Enabled, target.Obscured, target.X, target.Y,
                target.ScrollX, target.ScrollY, target.ScrollWidth, target.ScrollHeight, target.ClientWidth, target.ClientHeight
            }
        };
        // Do not serialize the WorkflowStep, DOM text/value, runtime variables, URL query, or fragment.
        await File.WriteAllTextAsync(basename + ".json", JsonSerializer.Serialize(diagnostic, new JsonSerializerOptions(Json) { WriteIndented = true }));
        Log?.Invoke($"Failure details saved: {basename}.json");
        try { await CaptureScreenshotAsync(basename + ".png"); Log?.Invoke($"Failure screenshot saved: {basename}.png"); }
        catch (Exception) { /* The diagnostic JSON remains useful when capture is unavailable. */ }
    }

    private async Task SendKeyAsync(string keyCombination, CancellationToken ct)
    {
        await WaitWhilePausedAsync(ct);
        var parts = keyCombination.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) throw new InvalidOperationException("A key name is required.");
        var modifiers = 0;
        foreach (var part in parts[..^1]) modifiers |= part.ToLowerInvariant() switch { "alt" => 1, "control" or "ctrl" => 2, "meta" or "win" => 4, "shift" => 8, _ => throw new InvalidOperationException("Unsupported keyboard modifier. Use Control, Alt, Shift or Meta.") };
        var key = parts[^1];
        var (code, virtualKey) = key switch
        {
            "Enter" => ("Enter", 13), "Tab" => ("Tab", 9), "Escape" or "Esc" => ("Escape", 27),
            "Backspace" => ("Backspace", 8), "Delete" => ("Delete", 46), "Home" => ("Home", 36), "End" => ("End", 35),
            "ArrowLeft" => ("ArrowLeft", 37), "ArrowUp" => ("ArrowUp", 38), "ArrowRight" => ("ArrowRight", 39), "ArrowDown" => ("ArrowDown", 40),
            "PageUp" => ("PageUp", 33), "PageDown" => ("PageDown", 34), "Space" or " " => ("Space", 32),
            _ when key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]) => ($"{(char.IsLetter(key[0]) ? "Key" : "Digit")}{key.ToUpperInvariant()}", (int)char.ToUpperInvariant(key[0])),
            _ => throw new InvalidOperationException("Unsupported key name. Use a supported key or choose Insert text for arbitrary text.")
        };
        if (key is "Space") key = " ";
        if (key is "Esc") key = "Escape";
        await CdpAsync("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code, windowsVirtualKeyCode = virtualKey, nativeVirtualKeyCode = virtualKey, modifiers }, ct);
        try
        {
            if (modifiers == 0 && (key == "Enter" || key.Length == 1))
                await CdpAsync("Input.dispatchKeyEvent", new { type = "char", key, code, text = key == "Enter" ? "\r" : key, unmodifiedText = key == "Enter" ? "\r" : key, windowsVirtualKeyCode = virtualKey, modifiers }, ct);
        }
        finally
        {
            await CdpAsync("Input.dispatchKeyEvent", new { type = "keyUp", key, code, windowsVirtualKeyCode = virtualKey, nativeVirtualKeyCode = virtualKey, modifiers }, CancellationToken.None);
        }
    }

    private async Task<ResolvedTarget> ResolveTargetAsync(string selector, int timeout, CancellationToken ct, bool readOnly = false)
    {
        if (string.IsNullOrWhiteSpace(selector)) throw new InvalidOperationException("This step needs a target selector. Use Inspect to choose an element.");
        var timer = Stopwatch.StartNew();
        string reason = "Element was not found.";
        var autoScrollLogged = false;
        var automaticScrollMs = 0L;
        var glides = 0;
        var duplicatesLogged = false;
        // A target not on the page yet is looked for by scrolling down (content loaded on scroll, a deleted scroll
        // step). It starts after a short wait; that scrolling is not taken from this step's timeout, up to 30 s.
        var discoverAt = Math.Clamp(timeout / 4, 750, 2500);
        var discovery = new DiscoveryState();
        while (timer.ElapsedMilliseconds < timeout)
        {
            timer.Stop();
            await WaitWhilePausedAsync(ct);
            timer.Start();
            var target = await ReadResolvedAsync(selector);
            if (target?.Count > 1) throw new TargetAmbiguousException("The selector matches multiple elements. Inspect or edit it to select exactly one.");
            if (target?.Count == 0 && !discovery.Done && timer.ElapsedMilliseconds >= discoverAt)
            {
                timer.Stop();
                try { await DiscoverOnceAsync(discovery, ct); }
                finally { timer.Start(); }
                continue;
            }
            if (target?.Count == 1)
            {
                if (target.HiddenDuplicates && !duplicatesLogged) { Log?.Invoke("The selector also matched hidden elements; the only visible one is used."); duplicatesLogged = true; }
                // Fast scrolling: the target's scroll areas glide (eased, distance-based, nested ones together) until it
                // sits clear in view, then it is measured again. A target already well placed does not move the page.
                if (!readOnly && !_naturalScrolling && glides < 6)
                {
                    timer.Stop();
                    var glideTimer = Stopwatch.StartNew();
                    GlideOutcome glide;
                    try { glide = await GlideIntoViewAsync(selector, ct); }
                    finally { automaticScrollMs += glideTimer.ElapsedMilliseconds; timer.Start(); }
                    if (glide == GlideOutcome.Moved)
                    {
                        if (!autoScrollLogged) { Log?.Invoke("Automatic scroll: bringing the next target into view."); autoScrollLogged = true; }
                        glides++;
                        continue;
                    }
                    if (glide == GlideOutcome.Unavailable) glides = 6;   // the page resisted: the wheel and direct paths below
                }
                if (target.Visible && (readOnly || (target.Enabled && !target.Obscured))) return target;
                var plan = JsonSerializer.Deserialize<WorkflowStep>(await ExecuteScriptAsync($"window.__autoweaver?.targetScroll({Js(ResolveVariables(selector))}) ?? null"), Json);
                if (plan != null)
                {
                    if (!autoScrollLogged) { Log?.Invoke("Automatic scroll: bringing the next target into view with mouse-wheel input."); autoScrollLogged = true; }
                    var offsets = await ReadScrollInfoAsync(plan.Selector);
                    var distance = Math.Abs(plan.X - (offsets?.ScrollX ?? 0)) + Math.Abs(plan.Y - (offsets?.ScrollY ?? 0));
                    plan.TimeoutMs = (int)Math.Min(120000 - automaticScrollMs, Math.Clamp(distance * 3 + 5000, 5000, 120000));
                    if (plan.TimeoutMs <= 0) throw new TargetUnavailableException("Automatic scrolling could not expose the next target within two minutes.");
                    // A missing recorded scroll must not consume the next control's readiness timeout.
                    timer.Stop();
                    var scrollTimer = Stopwatch.StartNew();
                    try { await ScrollAsync(plan, ct); }
                    finally { automaticScrollMs += scrollTimer.ElapsedMilliseconds; timer.Start(); }
                    continue;
                }
                reason = !target.Visible ? "Element is hidden." : !target.Enabled ? "Element is disabled." : "Element is covered by another element.";
            }
            await Task.Delay(100, ct);
        }
        throw new TargetUnavailableException($"Target timeout. {reason}");
    }

    private async Task WaitForHiddenAsync(string selector, int timeout, CancellationToken ct)
    {
        await VerifyElementAsync(selector, "hidden", "", timeout, ct);
    }

    private async Task WaitForTextAsync(string selector, string text, int timeout, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(selector)) throw new InvalidOperationException("Wait for text needs a target selector.");
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeout)
        {
            timer.Stop(); await WaitWhilePausedAsync(ct); timer.Start();
            var target = await ReadResolvedAsync(selector);
            if (target?.Count > 1) throw new InvalidOperationException("The selector matches multiple elements.");
            if (target?.Count == 1 && target.Visible && target.Text.Contains(text, StringComparison.Ordinal)) return;
            await Task.Delay(100, ct);
        }
        throw new TimeoutException("The element did not contain the expected text before the timeout.");
    }

    private async Task<ResolvedTarget?> ReadResolvedAsync(string selector)
    {
        var raw = await _browser.LiveCore().GuardedScriptAsync(FrameScoped($"window.__autoweaver?.resolve({Js(ResolveVariables(selector))}, true, false, {JsonSerializer.Serialize(_clickAim)}) ?? null", _frameScope));
        var target = JsonSerializer.Deserialize<ResolvedTarget>(raw, Json);
        if (!string.IsNullOrWhiteSpace(target?.Error)) throw new InvalidOperationException(target.Error);
        return target;
    }

    private async Task WaitForDocumentAsync(CancellationToken ct, int timeout)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeout)
        {
            timer.Stop();
            await WaitWhilePausedAsync(ct);
            timer.Start();
            var ready = await _browser.LiveCore().GuardedScriptAsync("!!window.__autoweaver && document.readyState !== 'loading'");
            if (!_navigating && ready == "true") return;
            await Task.Delay(100, ct);
        }
        throw new TimeoutException("The page did not finish loading in time.");
    }

    private async Task WaitForUrlAsync(string url, int timeout, CancellationToken ct, bool substring = false)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("Wait for URL needs a URL or a substring in Value.");
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeout)
        {
            timer.Stop();
            await WaitWhilePausedAsync(ct);
            timer.Start();
            if (substring ? CurrentUrl.Contains(url, StringComparison.Ordinal) : UrlsEqual(CurrentUrl, url)) { await WaitForDocumentAsync(ct, Math.Max(100, timeout - (int)timer.ElapsedMilliseconds)); return; }
            await Task.Delay(100, ct);
        }
        throw new TimeoutException("Navigation checkpoint failed: the browser did not reach the recorded page.");
    }

    private void EnsureExpectedOrigin(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        var expected = ValidateUrl(ResolveVariables(url));
        var current = ValidateUrl(CurrentUrl);
        if (expected.IsFile || current.IsFile)
        {
            if (!expected.IsFile || !current.IsFile || !string.Equals(expected.LocalPath, current.LocalPath, StringComparison.OrdinalIgnoreCase))
                throw new WrongWebsiteException("This action belongs to a different local page. Open the recorded file before replaying it.");
            return;
        }
        if (!string.Equals(expected.GetLeftPart(UriPartial.Authority), current.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            throw new WrongWebsiteException("This action belongs to a different website. Navigate there before replaying it.");
    }

    private static Uri ValidateUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (!LocalPage.IsSupported(uri) && uri.Scheme is not ("http" or "https")) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("Enter an HTTP(S) address or open a local HTML/MHTML page.");
        return uri;
    }

    private static bool UrlsEqual(string a, string b) => Uri.TryCreate(a, UriKind.Absolute, out var left) && Uri.TryCreate(b, UriKind.Absolute, out var right) && left.Equals(right);

    // With schema-3 steps, {{dotted.names}} (change.currentValue, download.filePath …) resolve too.
    private string ResolveVariables(string input) => _vars != null ? _vars.Resolve(input) : Variable.Replace(input, match =>
        _options.Variables.TryGetValue(match.Groups[1].Value, out var value) ? value : throw new InvalidOperationException($"Provide a value for variable '{match.Groups[1].Value}'."));

    private async Task CdpAsync(string method, object parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CountInput(method, parameters);   // before sending: a press that reached the page always counts (AI Mode's "not pressed" signal)
        await _browser.LiveCore().GuardedDevToolsAsync(method, JsonSerializer.Serialize(parameters, Json));
        ct.ThrowIfCancellationRequested();
    }

    private async Task WaitWhilePausedAsync(CancellationToken ct)
    {
        if (IsRunning && (RealMouseOnly || _options.AdaptiveInput && _cursor.IsForeground) && WindowsCursor.EmergencyStopPressed) _runCancellation?.Cancel();
        ct.ThrowIfCancellationRequested();
        while (IsPaused)
        {
            if ((RealMouseOnly || _options.AdaptiveInput && _cursor.IsForeground) && WindowsCursor.EmergencyStopPressed) _runCancellation?.Cancel();
            await Task.Delay(80, ct);
        }
        ct.ThrowIfCancellationRequested();
    }

    private async Task WaitForInputAsync(CancellationToken ct)
    {
        await WaitWhilePausedAsync(ct);
        while (RealMouseOnly && !_cursor.IsForeground)
        {
            RestoreReplayWindow();
            await Task.Delay(200, ct);
            if (_cursor.IsForeground) break;
            Pause();
            Log?.Invoke("Windows did not grant browser focus. Input is paused safely; bring AutoWeaver forward and choose Resume.");
            await WaitWhilePausedAsync(ct);
        }
    }

    private async Task DelayAsync(int milliseconds, CancellationToken ct, bool scale = true)
    {
        var remaining = (int)(milliseconds / (scale ? _options.Speed : 1));
        while (remaining > 0)
        {
            await WaitWhilePausedAsync(ct);
            var chunk = Math.Min(remaining, 60);
            await Task.Delay(chunk, ct);
            remaining -= chunk;
        }
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>A recorder message's frame chain (same-origin frames), validated: at most five selectors of sane length.</summary>
    private static List<string> FramesFrom(JsonElement root)
    {
        if (!root.TryGetProperty("frames", out var frames) || frames.ValueKind != JsonValueKind.Array) return new();
        var list = frames.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()!).ToList();
        return list.Count <= 5 && list.All(f => f.Length is > 0 and <= 2000) ? list : new();
    }

    /// <summary>This session's recorder channel (random, 128 bits). Checks use it to simulate the recorder's messages.</summary>
    internal string RecorderChannel { get; } = "autoweaver-recorder:" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            var raw = args.WebMessageAsJson;
            if (raw.Length > 512000)
            {
                if (IsRecording && raw.Contains(RecorderChannel, StringComparison.Ordinal)) DiagnoseRecording("dropped", "message", "A recorded action was too large to keep (over 500 KB) and was not recorded.");
                return;
            }
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (!root.TryGetProperty("channel", out var channel) || channel.GetString() != RecorderChannel) return;
            if (!root.TryGetProperty("type", out var type)) return;
            // Numbered messages (0.20.0): a gap means the page sent something that never arrived; a repeat is not counted twice.
            if (RecorderSequence.TryReadStamp(root, out var stampDoc, out var stampSeq))
            {
                var (verdict, missing) = RecorderMessages.Accept(stampDoc, stampSeq);
                if (verdict == RecorderSequence.Verdict.Repeated) { if (IsRecording) DiagnoseRecording("repeated", type.GetString() ?? "", "A recorder message arrived twice; the copy was ignored."); return; }
                if (verdict == RecorderSequence.Verdict.Gap && IsRecording) DiagnoseRecording("lost", type.GetString() ?? "", $"{missing} recorder message(s) from this page did not arrive: the recording may be missing an action here.");
            }
            switch (type.GetString())
            {
                case "pauseShortcut": PauseShortcutRequested?.Invoke(); break;
                case "pageError":
                    Observations.Console(Services.Observation.WebView2Observer.Engine, "error", root.TryGetProperty("kind", out var errorKind) && errorKind.GetString() == "rejection" ? "rejection" : "exception",
                        root.TryGetProperty("text", out var errorText) ? errorText.GetString() ?? "" : "", root.TryGetProperty("where", out var errorWhere) ? errorWhere.GetString() ?? "" : "");
                    break;
                case "step" when IsRecording:
                    if (!root.TryGetProperty("step", out var payload)) { DiagnoseRecording("dropped", "step", "The page sent an action without its details; it was not recorded."); return; }
                    var step = DeserializeRecordedStep(payload);
                    // A page change the page reported itself (pushState, history, anchor), in order with its actions: the
                    // checkpoint is recorded now; the browser's address-change event then finds it already recorded.
                    if (step is { Kind: "navigate" })
                    {
                        if (step.Value == "checkpoint" && FramesFrom(root).Count == 0) RecordNavigationCheckpoint(RecordedStepRules.CheckpointUrl(CurrentUrl, step.Url));
                        break;
                    }
                    if (RecordedStepRules.Rejection(step, _kinds) is { } rejection) { DiagnoseRecording("dropped", step?.Kind ?? "step", rejection + " The action was not recorded."); return; }
                    if (step == null) return;
                    if (!_recordingNestIds.Contains(step.NestId)) step.NestId = "";
                    RecordedStepRules.ClearEditorSettings(step);
                    step.Context = new BrowserStepContext { Frames = FramesFrom(root) };
                    // Page grouping (0.20.6): the top document this action happened in (frames send through it), so a
                    // same-address POST or reload is still seen as a new document. Never what the page sent as "page".
                    step.Page = new StepPageInfo { Doc = stampDoc };
                    step.Candidates = (step.Candidates ?? new()).Where(candidate => !string.IsNullOrWhiteSpace(candidate) && candidate.Length <= 10000)
                        .Distinct(StringComparer.Ordinal).Take(8).ToList();
                    RecordedStepRules.CleanHints(step);
                    // Keep the full recorded movement (~10 s at 60 samples per second) for faithful replay.
                    step.Path = step.Path.Where(point => point != null && double.IsFinite(point.X) && double.IsFinite(point.Y)).TakeLast(600).ToList();
                    step.DelayMs = Math.Clamp(step.DelayMs, 0, 3600000);
                    step.TimeoutMs = 10000;
                    // Typing that resumed after a pause revises the same step; it is not a second overwrite.
                    if (payload.TryGetProperty("amend", out var amend) && amend.ValueKind == JsonValueKind.True && step.Kind == "fill"
                        && _lastRecorded is { Kind: "fill" } previous && previous.NestId == step.NestId && previous.Selector == step.Selector
                        && previous.Sensitive == step.Sensitive && previous.Url == step.Url
                        && previous.Context.Page == step.Context.Page
                        && previous.Context.Frames.SequenceEqual(step.Context.Frames, StringComparer.Ordinal))
                    {
                        previous.Value = step.Value; previous.Label = step.Label; previous.Candidates = step.Candidates;
                        previous.DelayMs = (int)Math.Min(3600000L, (long)previous.DelayMs + step.DelayMs);
                        _repair?.NoteActivity();
                        StepAmended?.Invoke(previous);
                        if (DebugTrace != null) _ = CaptureDebugAsync(previous, "Amended");
                        break;
                    }
                    // The second click of a double-click: the click recorded just before becomes one double-click step.
                    if (step.Kind == "doubleClick" && payload.TryGetProperty("amend", out var amendClick) && amendClick.ValueKind == JsonValueKind.True)
                    {
                        if (RecordedStepRules.CanBecomeDoubleClick(_lastRecorded, step))
                        {
                            var first = _lastRecorded!;
                            first.Kind = "doubleClick"; first.Label = step.Label; first.X = step.X; first.Y = step.Y;
                            first.DelayMs = (int)Math.Min(3600000L, (long)first.DelayMs + step.DelayMs);
                            _repair?.NoteActivity();
                            StepAmended?.Invoke(first);
                            if (DebugTrace != null) _ = CaptureDebugAsync(first, "Amended");
                            break;
                        }
                        // The first click is not the step before this one: this stays one more click (never a third).
                        step.Kind = "click"; step.Label = RecordedStepRules.SingleClickLabel(step.Label);
                    }
                    if (RecordedStepRules.IdentifiedOnlyByPosition(step))
                        DiagnoseRecording("fragile", step.Kind, $"\"{(step.Sensitive ? "Sensitive field" : step.Label)}\" is identified only by its position on the page. Check it, or pick the element again with Inspect, before relying on it.");
                    Record(step);
                    break;
                case "diagnostic" when IsRecording:
                    var level = root.TryGetProperty("level", out var levelValue) && levelValue.ValueKind == JsonValueKind.String ? levelValue.GetString() ?? "" : "";
                    var detail = root.TryGetProperty("message", out var detailValue) && detailValue.ValueKind == JsonValueKind.String ? detailValue.GetString() ?? "" : "";
                    var eventName = root.TryGetProperty("event", out var eventValue) && eventValue.ValueKind == JsonValueKind.String ? eventValue.GetString() ?? "" : "";
                    if (level is "error" or "dropped" or "unsupported" && detail.Length > 0)
                        DiagnoseRecording(level, eventName.Length <= 40 ? eventName : eventName[..40], detail.Length <= 300 ? detail : detail[..300]);
                    break;
                case "inspect":
                    if (!IsRunning && !IsRecording && root.TryGetProperty("target", out var target)) ElementInspected?.Invoke(target.GetRawText());
                    break;
                case "inspectCancelled": InspectionCancelled?.Invoke(); Log?.Invoke("Element inspection cancelled."); break;
                case "clickProbe" when IsRunning: OnClickProbeMessage(root); break;
                case "warning":
                    if (root.TryGetProperty("message", out var message)) Log?.Invoke(message.GetString() ?? "Some page content cannot be recorded.");
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        { if (IsRecording) DiagnoseRecording("error", "message", "A recorder message could not be read; an action may be missing here."); else Log?.Invoke("Ignored an invalid recorder message."); }
    }

    /// <summary>
    /// A recorded step as the page sent it. Its recovery hints and page outline are extras: when either cannot be read
    /// the step itself is still kept, without them (a malformed extra never costs the action).
    /// </summary>
    private WorkflowStep? DeserializeRecordedStep(JsonElement payload)
    {
        try { return JsonSerializer.Deserialize<WorkflowStep>(payload.GetRawText(), Json); }
        catch (JsonException)
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(payload.GetRawText()) is not System.Text.Json.Nodes.JsonObject node) throw;
            node.Remove("hints"); node.Remove("fingerprint");
            var step = JsonSerializer.Deserialize<WorkflowStep>(node.ToJsonString(), Json);
            DiagnoseRecording("error", step?.Kind ?? "step", "Part of an action's description could not be read; the action was recorded without its recovery hints.");
            return step;
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (args.Uri != "about:blank" && (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) || (!LocalPage.IsSupported(uri) && uri.Scheme is not ("http" or "https"))))
        {
            args.Cancel = true;
            Log?.Invoke("This browser supports HTTP and HTTPS pages. External-app links need manual handling.");
            return;
        }
        if ((WorkflowTrafficBlocked || _localPageMode) && Uri.TryCreate(args.Uri, UriKind.Absolute, out var remote) && remote.Scheme is "http" or "https")
        { args.Cancel = true; Log?.Invoke(WorkflowTrafficBlocked ? "Navigation blocked until the workflow VPN is verified." : "Local test: external navigation or form submission blocked. Use the address bar to leave local testing."); return; }
        if (AiNavigationRefused(args, frame: false)) return;   // Agent mode: the task's website policy (BrowserAutomation.AiMode.cs)
        _navigationEpoch++;
        _navigating = true;
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        _navigating = false;
        if (_disposed || !args.IsSuccess) return;
        if (sender is CoreWebView2 navigated) { BrowserCrashGuard.PageRecovered(navigated); try { Observations.Mark("studio", "navigation", navigated.Source, args.HttpStatusCode is > 0 and var code ? "HTTP " + code : ""); } catch (Exception) { } }
        try
        {
            await _browser.LiveCore().GuardedScriptAsync($"window.__autoweaver?.setRecording({(IsRecording ? "true" : "false")});");
            RecordNavigationCheckpoint();
        }
        catch (Exception ex) { Log?.Invoke($"Recorder could not attach to this page: {ex.GetType().Name}."); }
    }

    private async void OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs args)
    {
        if (!_emptying) PageIsAppBlank = false;
        if (!args.IsNewDocument) _navigationEpoch++;
        if (args.IsNewDocument || !IsRecording || _navigating) return;
        try { await FlushRecordingAsync(); RecordNavigationCheckpoint(); }
        catch (Exception) { /* A full navigation may have replaced this same-document update. */ }
    }

    /// <param name="reportedUrl">The address the page itself reported with its page change (0.20.0), in order with its
    /// actions; the browser's own address can still be the previous one at that moment.</param>
    private void RecordNavigationCheckpoint(string? reportedUrl = null)
    {
        var address = reportedUrl ?? CurrentUrl;
        if (!IsRecording || string.IsNullOrWhiteSpace(address) || address == _lastRecordedUrl || address == "about:blank") return;
        _lastRecordedUrl = address;
        var leadingClick = _lastRecorded is { Kind: "click" or "doubleClick", Sensitive: false } click ? click.Label : "";
        var checkpoint = new WorkflowStep { Kind = "navigate", Label = "Wait for page navigation", Url = address, Value = "checkpoint", DelayMs = 0, TimeoutMs = 30000 };
        Record(checkpoint);
        // Dynamic navigation: what this page change reached (title, main heading), so a later visit whose address
        // differs can be recognised as the same destination, or refused as a different one.
        _ = CaptureNavigationIntentAsync(checkpoint, leadingClick);
    }

    /// <summary>Set while a Download File step is armed: downloads from a popup it opens go here (silently, no dialog).</summary>
    private Action<CoreWebView2DownloadStartingEventArgs>? _popupDownloadSink;
    private readonly List<CoreWebView2Controller> _popupControllers = new();
    /// <summary>Network &amp; Console Intelligence for the hidden download windows (disposed with them).</summary>
    private readonly List<Services.Observation.WebView2Observer> _popupObservers = new();
    private int _popupsObserved;
    private int _popupsOpening;
    internal Func<Task>? PopupCreatedForChecks;
    internal bool DownloadArmedForChecks => _popupDownloadSink != null;
    internal int DownloadPopupCount => _popupControllers.Count + _popupObservers.Count + _popupsOpening;

    /// <summary>
    /// Set for scheduled (unattended) Studio runs: a website popup then fails the step with a clear reason instead of
    /// pausing the run, which would wait for a person who is not there. Interactive runs still pause.
    /// </summary>
    internal bool UnattendedRun { get; set; }
    internal const string UnattendedPopupReason = "The website opened a popup window. An unattended run cannot follow popups, so this step was stopped; nothing more was done on the website. Open the popup's address with a step, or run the workflow interactively.";

    /// <summary>Closes the hidden popups opened for a download, and stops observing them.</summary>
    private void ClosePopups()
    {
        foreach (var observer in _popupObservers) _ = observer.DisposeAsync().AsTask().ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _popupObservers.Clear();
        foreach (var controller in _popupControllers) try { controller.Close(); } catch (Exception) { /* already closed */ }
        _popupControllers.Clear();
    }

    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        if (FollowAiPopup(args)) return;   // AI Mode / Agent mode acting: followed in this tab (BrowserAutomation.AiMode.cs)
        if (_popupDownloadSink is { } sink && IsRunning && _popupControllers.Count + _popupsOpening < 3)
        {
            // A download that opens a new window: the window is created hidden, in the same browser session and network
            // route (the run's gateway), its download is saved like any other, and it is closed afterwards.
            using var deferral = args.GetDeferral();
            CoreWebView2Controller? controller = null;
            Observation.WebView2Observer? observer = null;
            bool StillArmed() => !_disposed && IsRunning && ReferenceEquals(_popupDownloadSink, sink)
                && _runCancellation is { IsCancellationRequested: false };
            _popupsOpening++;
            try
            {
                args.Handled = true;
                var handle = new System.Windows.Interop.WindowInteropHelper(System.Windows.Window.GetWindow(_browser)).Handle;
                controller = await _browser.LiveCore().Environment.CreateCoreWebView2ControllerAsync(handle);
                controller.IsVisible = false;
                if (TestIsolation.Active && PopupCreatedForChecks is { } hook) await hook();
                if (!StillArmed()) return;
                controller.CoreWebView2.DownloadStarting += (_, e) => { if (StillArmed()) sink(e); else e.Cancel = true; };
                controller.CoreWebView2.NewWindowRequested += (_, nested) => nested.Handled = true;   // no further windows
                // Its requests (the download's above all) are observed like the main page's, linked to the step.
                try { observer = await Observation.WebView2Observer.AttachPopupAsync(controller.CoreWebView2, Observations, "download-popup-" + (++_popupsObserved)); }
                catch (Exception ex) { Log?.Invoke("The download window's network activity is not observed: " + ex.Message); }
                if (!StillArmed()) return;
                args.NewWindow = controller.CoreWebView2;
                _popupControllers.Add(controller);
                if (observer != null) _popupObservers.Add(observer);
                controller = null;
                observer = null;
                Log?.Invoke("The download opened a new window; it is kept hidden and closed after the download.");
            }
            catch (Exception ex) { if (StillArmed()) Log?.Invoke("The download's new window could not be opened: " + ex.Message); }
            finally
            {
                _popupsOpening--;
                if (observer != null) await observer.DisposeAsync();
                try { controller?.Close(); } catch (Exception) { /* browser already closed */ }
            }
            return;
        }
        args.Handled = true;
        if (IsRunning && UnattendedRun)
        {
            // Nobody is there to resume a pause: the step fails now, with the reason (checked when the step ends).
            _unexpectedDialog = UnattendedPopupReason;
            Log?.Invoke(UnattendedPopupReason);
            return;
        }
        // While recording, the refused popup is a recording diagnostic too (the recording does not contain it).
        if (IsRecording) DiagnoseRecording("unsupported", "popup", "The page opened a new window, which this recording does not contain: open that destination in the address bar or add a manual step.");
        else Log?.Invoke("A website requested a popup. This version records one browser tab; open that destination in the address bar or add a manual step. Popup-based sign-in is not yet supported.");
        if (IsRunning) Pause();
    }

    private async void OnContextMenuRequested(object? sender, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        if (_disposed) return;
        if (IsRecording) { await AddQuestionContextMenuAsync(args); return; }
        if (IsRunning) return;
        // Some WebView2 runtimes report IsRequestedForMainFrame=false for top-document fields.
        // Match the native frame URL and consume a fresh trusted top-document DOM event instead.
        if (args.ContextMenuTarget.FrameUri != CurrentUrl) return;
        using var deferral = args.GetDeferral();
        try
        {
            var raw = await ExecuteScriptAsync("window.__autoweaver?.takeApiContextTarget() ?? null").WaitAsync(TimeSpan.FromSeconds(3));
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("contextId", out var id) || !id.TryGetInt32(out var contextId)) return;
            if (_disposed || IsRunning || IsRecording) return;
            var page = CurrentUrl;
            var item = _browser.LiveCore().Environment.CreateContextMenuItem("Use API Value", null, CoreWebView2ContextMenuItemKind.Command);
            item.IsEnabled = true;
            item.CustomItemSelected += async (_, _) =>
            {
                if (_disposed || IsRunning || IsRecording || CurrentUrl != page) return;
                try
                {
                    // Revalidate the captured DOM element after the menu closes. A new context
                    // request, detached field or navigation must not target a different input.
                    var current = await ExecuteScriptAsync($"window.__autoweaver?.apiContextTarget({contextId}) ?? null").WaitAsync(TimeSpan.FromSeconds(3));
                    using var target = JsonDocument.Parse(current);
                    if (target.RootElement.ValueKind != JsonValueKind.Object) return;
                    _ = _browser.Dispatcher.BeginInvoke(() =>
                    {
                        if (!_disposed && !IsRunning && !IsRecording && CurrentUrl == page) ApiElementRequested?.Invoke(current);
                    });
                }
                catch (Exception ex) when (ex is InvalidOperationException or JsonException or TimeoutException or System.Runtime.InteropServices.COMException)
                { if (!_disposed) Log?.Invoke("That input is no longer available. Right-click it again or use the step editor."); }
            };
            if (args.MenuItems.Count > 0)
                args.MenuItems.Insert(0, _browser.LiveCore().Environment.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator));
            args.MenuItems.Insert(0, item);
            // Keep Handled=false: WebView2 shows its normal menu with this additional command.
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or TimeoutException or System.Runtime.InteropServices.COMException)
        { if (!_disposed) Log?.Invoke("The API input menu is unavailable here. Use the step editor to attach an endpoint."); }
    }

    private static string Js<T>(T value) => JsonSerializer.Serialize(value, Json);
    private void EnsureInitialized()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_browser.SafeCore() == null) throw new InvalidOperationException("The Studio browser is not running.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        ReleaseBrowserReferences();
        Vpn.Dispose(); Proxy.Dispose(); DisposeAiRelay();
        if (_browser.SafeCore() != null)
        {
            _browser.LiveCore().WebMessageReceived -= OnWebMessage;
            _browser.LiveCore().NavigationStarting -= OnNavigationStarting;
            _browser.LiveCore().FrameNavigationStarting -= OnAiFrameNavigationStarting;
            _browser.LiveCore().NavigationCompleted -= OnNavigationCompleted;
            _browser.LiveCore().SourceChanged -= OnSourceChanged;
            _browser.LiveCore().NewWindowRequested -= OnNewWindowRequested;
            _browser.LiveCore().ContextMenuRequested -= OnContextMenuRequested;
        }
    }

    /// <summary>What the page observed for one armed click: facts only ever become true.</summary>
    private sealed class ClickReceipt(string id)
    {
        public string Id { get; } = id;
        public bool Down, Up, Double, Context, Stray, StrayClick, StrayUp, Swapped;
        public int Clicks;
        public void Merge(ClickProbeState state)
        {
            Down |= state.Down; Up |= state.Up; Double |= state.Dbl; Context |= state.Context; Stray |= state.Stray; StrayClick |= state.StrayClick; StrayUp |= state.StrayUp; Swapped |= state.Swapped;
            Clicks = Math.Max(Clicks, state.Clicks);
        }
    }

    private sealed class ClickProbeState
    {
        public bool Down { get; set; }
        public bool Up { get; set; }
        public int Clicks { get; set; }
        public bool Dbl { get; set; }
        public bool Context { get; set; }
        public bool Stray { get; set; }
        public bool StrayClick { get; set; }
        public bool Swapped { get; set; }
        public bool StrayUp { get; set; }
    }

    private ClickReceipt? _clickReceipt;

    private void OnClickProbeMessage(JsonElement root)
    {
        if (_clickReceipt is not { } receipt || !root.TryGetProperty("id", out var id) || id.GetString() != receipt.Id) return;
        var hit = root.TryGetProperty("hit", out var hitValue) && hitValue.ValueKind == JsonValueKind.True;
        var phaseName = root.TryGetProperty("phase", out var phase) ? phase.GetString() : null;
        if (!hit) { receipt.Stray = true; if (phaseName == "click") receipt.StrayClick = true; if (phaseName == "up") receipt.StrayUp = true; return; }
        switch (phaseName)
        {
            case "down": receipt.Down = true; break;
            case "up": receipt.Up = true; break;
            case "click": receipt.Clicks++; break;
            case "dblclick": receipt.Double = true; break;
            case "contextmenu": receipt.Context = true; break;
        }
    }

    private sealed class ResolvedTarget
    {
        public int Count { get; set; }
        /// <summary>The selector also matched hidden elements; the single rendered one was chosen.</summary>
        public bool HiddenDuplicates { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public bool Visible { get; set; }
        public bool Enabled { get; set; }
        public bool Obscured { get; set; }
        public string Tag { get; set; } = "";
        public string InputType { get; set; } = "";
        public string Text { get; set; } = "";
        public string Value { get; set; } = "";
        public double ScrollX { get; set; }
        public double ScrollY { get; set; }
        public double ScrollWidth { get; set; }
        public double ScrollHeight { get; set; }
        public double ClientWidth { get; set; }
        public double ClientHeight { get; set; }
        public int SelectedIndex { get; set; }
        public bool Multiple { get; set; }
        public bool Editable { get; set; }
        public string Error { get; set; } = "";
        public bool? Checked { get; set; }
        public List<SelectOption> Options { get; set; } = new();
    }
    private sealed class TargetChoice
    {
        public int Count { get; set; }
        public string Selector { get; set; } = "";
        public string Error { get; set; } = "";
        /// <summary>selector (the saved selector or an alternative), scored (multi-signal match) or contradicted.</summary>
        public string Via { get; set; } = "";
        public List<string> Reasons { get; set; } = new();
    }
    private sealed class OutcomeObservation
    {
        public string Reason { get; set; } = "";
        public int? ActualLength { get; set; }
        public int? ExpectedLength { get; set; }
        public bool Focused { get; set; }
        public int Count { get; set; }
        public bool Matches { get; set; }
        public string Error { get; set; } = "";
    }
    private sealed class SelectOption
    {
        public string Value { get; set; } = "";
        public string Text { get; set; } = "";
        public bool Disabled { get; set; }
    }
}
