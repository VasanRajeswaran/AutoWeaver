using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using AutoWeaver.Services;
using Microsoft.Web.WebView2.Wpf;

namespace AutoWeaver;

/// <summary>
/// The Studio's browser on demand. The window, editor, scheduler and settings run without it; a WebView2 is created when
/// an operation needs a page (an address, recording, inspection, a run, an AI task, a capture) and released when the
/// Studio is empty again: no page the user opened, nothing recording, inspecting, running, paused or asking. Releasing
/// disposes the control and waits for its browser process to exit; the next request creates a fresh one. A paused run
/// holds its lease, so its page, cookies, form values and scripts are kept until it ends. The browser profile on disk,
/// the gateway and any browsing VPN belong to the window and stay as they are.
/// </summary>
public partial class MainWindow
{
    private WebView2? _studioBrowser;
    /// <summary>0.20.5: the running Studio browser's own process (provably AutoWeaver's), ended if a release does not finish.</summary>
    private OwnedProcess? _studioBrowserProcess;
    private BrowserLifecycle _studioLifecycle = null!;
    private string? _studioProfile;
    /// <summary>Checks drive pages from the moment the Studio is ready: they hold the browser for the whole session.</summary>
    private IDisposable? _checksLease;
    /// <summary>The lifecycle check: the window starts without a browser, exactly as a normal launch does.</summary>
    internal bool LazyBrowserForChecks { get; init; }
    /// <summary>The fresh-installation check: a normal first launch (no settings file, no browser profile yet), in isolated data.</summary>
    internal bool FirstRunForChecks { get; init; }
    private const string CheckDefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/157.0.0.0 Safari/537.36 Edg/157.0.0.0";

    /// <summary>The running Studio browser (operations hold a lease first; see <see cref="StudioLeaseAsync"/>).</summary>
    internal WebView2 Browser => _studioBrowser ?? throw new InvalidOperationException("The Studio browser is not running.");
    internal BrowserLifecycle StudioLifecycle => _studioLifecycle;
    internal bool StudioBrowserRunning => _studioBrowser.SafeCore() != null;

    private void InitializeStudioBrowser()
    {
        // A browser that ends unexpectedly is released as soon as nothing uses it; the next operation starts a new one.
        _engine.BrowserLost += browserGone =>
        {
            BrowserCrashGuard.Trace("BrowserLost handler gone=" + browserGone);
            if (!browserGone) { Log("The page stopped responding (its renderer ended). Reload or open the page again."); return; }
            Log("The Studio browser stopped unexpectedly. Any run in progress was stopped; the browser starts again when it is next needed.");
            _ = _studioLifecycle.ReleaseIfUnusedAsync("the browser stopped unexpectedly", immediately: true);
        };
        // The Studio's connection relay could not listen on its address again (review R1): the browser cannot reach anything
        // through it, so it is replaced at once by a fresh one on a new relay, even while an operation holds it.
        _engine.AiRelayLost += () => Dispatcher.BeginInvoke(async () =>
        {
            if (_closing || _studioBrowser == null) return;
            try
            {
                if (_engine.IsRunning) { _engine.Stop(); var wait = System.Diagnostics.Stopwatch.StartNew(); while (_engine.IsRunning && wait.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(100); }
                await StopStudioBrowserAsync();
                await StartStudioBrowserAsync(CancellationToken.None);
                Log("The Studio browser was restarted on a new connection relay.");
            }
            catch (Exception ex) { Log("The Studio browser could not be restarted after its connection relay failed: " + ex.Message + ". If pages do not load, close and reopen AutoWeaver."); }
        });
        _studioLifecycle = new BrowserLifecycle("Studio", (purpose,token) => StartStudioBrowserAsync(token,purpose), StopStudioBrowserAsync, StudioSessionNeeded, TimeSpan.FromSeconds(2),
            enabled: () => _browserSettings?.ReleaseUnusedBrowser != false);
        _studioLifecycle.Log += line => Dispatcher.BeginInvoke(() => Log(line));
        _studioLifecycle.StateChanged += state => Dispatcher.BeginInvoke(() => ShowStudioBrowserState(state));
        ShowStudioBrowserState(BrowserLifecycleState.NotStarted);
    }

    /// <summary>Starts the Studio browser if needed and holds it for one operation. Dispose when the operation ends.</summary>
    internal Task<IDisposable> StudioLeaseAsync(string purpose, CancellationToken ct = default) =>
        AiModePanel.EvaluationRunning && purpose != QualificationLeasePurpose ? Task.FromException<IDisposable>(new InvalidOperationException(EvaluationUsesStudioMessage)) : _studioLifecycle.AcquireAsync(purpose, ct);

    /// <summary>
    /// The Studio's session is needed while the page is one the user opened (anything but the blank page AutoWeaver set),
    /// or while recording, inspecting, running, debugging, inserting or an AI Mode task is in progress.
    /// </summary>
    private bool StudioSessionNeeded() => Dispatcher.Invoke(() => !_engine.BrowserGone && (
        !_engine.PageIsAppBlank || _engine.IsRecording || _engine.IsRunning || _engine.IsInserting || _engine.CanInsertRecording
        || _inspecting || _running || _debugSession || _aiMode?.Busy == true || _closing));

    private async Task StartStudioBrowserAsync(CancellationToken ct, string? purpose=null) => await await Dispatcher.InvokeAsync(async () =>
    {
        ObjectDisposedException.ThrowIf(_closing, this);
        var background = ((SolidColorBrush)FindResource("Bg")).Color;
        var control = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(background.A, background.R, background.G, background.B), Visibility = Visibility.Hidden };
        // WebView2 is an HWND: WPF opacity cannot cover it. Keep its native surface hidden while
        // initialization runs, with the real placeholder still drawn above the startup host.
        BrowserHost.Child = null;
        var startingHost = new Grid();
        startingHost.Children.Add(control);
        startingHost.Children.Add(BrowserPlaceholder);
        BrowserHost.Child = startingHost;
        _logoDrawn = false;
        var erase = LogoAnimation.EraseAsync(PlaceholderLogo, waitForBrowser:true,
            rainbow:purpose is "workflow run" or "debug run" or "scheduled run");
        System.Windows.Automation.AutomationProperties.SetName(control, "Web page");
        _studioBrowser = control;
        var asked = DateTime.Now;
        try
        {
            _engine.Attach(control);
            await _engine.InitializeAsync(_studioProfile);
            // 0.20.5: the browser process is captured while the live control vouches for it (see OwnedProcess).
            if (control.SafeCore() is { } core) _studioBrowserProcess = OwnedProcess.Capture((int)core.BrowserProcessId, asked, "msedgewebview2");
            await OnStudioBrowserStartedAsync();
            await LogoAnimation.FinishExitAsync(PlaceholderLogo, erase, ct);
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_closing, this);
            startingHost.Children.Remove(BrowserPlaceholder);
            startingHost.Children.Remove(control);
            BrowserHost.Child = control;
            control.Visibility = Visibility.Visible;
        }
        catch
        {
            // A failed start leaves nothing behind: the control is disposed, the placeholder comes back, and a browser
            // process that does not exit is ended (only the one this start created).
            startingHost.Children.Remove(BrowserPlaceholder);
            startingHost.Children.Remove(control);
            RestoreBrowserPlaceholder();
            _studioBrowser = null;
            var owned = _studioBrowserProcess; _studioBrowserProcess = null;
            await ReleaseControlAsync(control, owned, TimeSpan.FromSeconds(10));
            throw;
        }
    });

    /// <summary>
    /// 0.20.5: releases deterministically. Before, the control was forgotten first and anything that then threw (the
    /// engine refusing because a run or recording had started meanwhile, AI Mode's notification, the control's own
    /// Dispose) left a live WebView2 in the window with nobody owning it, and a browser process that did not exit in 15 s
    /// was only reported: it kept running (and held the profile, so the next start failed) until AutoWeaver closed.
    /// Now nothing changes unless the release can proceed, the control is always disposed, and a browser process that
    /// does not exit is ended (only AutoWeaver's own, see OwnedProcess). Every wait is awaited, never blocking the window.
    /// </summary>
    private async Task StopStudioBrowserAsync() => await await Dispatcher.InvokeAsync(async () =>
    {
        var control = _studioBrowser;
        if (control == null) return;
        if (_engine.IsRecording || _engine.IsRunning) throw new InvalidOperationException("The browser is in use by a recording or a run.");   // nothing changed
        _studioBrowser = null;
        var owned = _studioBrowserProcess; _studioBrowserProcess = null;
        try { AiModeBrowserReleased(); }
        catch (Exception ex) { Log("AI Mode could not be told that the browser was released: " + ex.Message); }
        if (!await ReleaseControlAsync(control, owned, TimeSpan.FromSeconds(15)))
            throw new TimeoutException("The Studio browser could not be released completely: its process did not exit within 15 s and could not be ended.");
    });

    /// <summary>Disposes the control (through the engine), waits for its browser process, and ends that process if it stays. True once it has gone.</summary>
    private async Task<bool> ReleaseControlAsync(WebView2 control, OwnedProcess? owned, TimeSpan wait)
    {
        try
        {
            bool exited;
            try { exited = await _engine.ReleaseAsync(() => { RestoreBrowserPlaceholder(); control.Dispose(); }, wait); }
            catch (Exception ex)
            {
                // The engine or the control threw part-way: the control is still disposed here, and the process checked below.
                Log("The Studio browser's release did not complete normally (" + ex.Message + "); finishing it.");
                try { if (ReferenceEquals(BrowserHost.Child, control)) { RestoreBrowserPlaceholder(); } control.Dispose(); } catch (Exception) { /* already disposed */ }
                exited = owned != null && await owned.WaitForExitAsync(TimeSpan.FromSeconds(2));   // unknown without its process: not claimed
            }
            if (exited || owned == null) return exited;
            if (await owned.EndAsync(TimeSpan.FromSeconds(5)))
            {
                Log($"The Studio browser did not exit within {wait.TotalSeconds:0} s; AutoWeaver ended its own browser process ({owned.Id}).");
                return true;
            }
            return false;
        }
        finally { owned?.Dispose(); }
    }

    /// <summary>What every fresh Studio browser needs: the address bar follows it, AI Mode sees its page, its settings apply.</summary>
    private async Task OnStudioBrowserStartedAsync()
    {
        var core = Browser.LiveCore();
        // Removed again when this browser is released (no handler may keep a released browser alive).
        EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2SourceChangedEventArgs> source = (_, _) => { AddressBox.Text = _engine.CurrentUrl; ShowSiteSecurity(); };
        EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs> completed = (_, e) => { AddressBox.Text = _engine.CurrentUrl; NoteNavigationSecurity(e); };
        core.SourceChanged += source; core.NavigationCompleted += completed;
        _engine.OnRelease(() => { core.SourceChanged -= source; core.NavigationCompleted -= completed; });
        await WatchSiteSecurityAsync(core);
        AiModeBrowserStarted(core);
        if (_browserSettings != null) _browserSettings.RuntimeDefaultUserAgent = _engine.DefaultUserAgent;
        if (WindowState == WindowState.Minimized) core.MemoryUsageTargetLevel = Microsoft.Web.WebView2.Core.CoreWebView2MemoryUsageTargetLevel.Low;
    }

    /// <summary>Preferences › General › Browser memory: on by default; off keeps the Studio browser once it has started.</summary>
    private void SetReleaseBrowserSetting(bool on)
    {
        if (_browserSettings == null) return;
        _browserSettings.ReleaseUnusedBrowser = on;
        try { _browserSettingsStore.Save(_browserSettings); } catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { Log("The setting could not be saved: " + ex.Message); }
        Log(_browserSettings.ReleaseUnusedBrowser ? "Intelligent browser memory management is on: the Studio browser is released when the Studio is empty." : "Intelligent browser memory management is off: the Studio browser stays running once started.");
        if (_browserSettings.ReleaseUnusedBrowser) _ = _studioLifecycle.ReleaseIfUnusedAsync("memory management turned on");
    }

    private bool _lifecyclePaused;
    /// <summary>Shows a paused run as "Browser paused" (the run's lease already keeps the browser).</summary>
    private void SyncLifecyclePause()
    {
        if (_studioLifecycle == null) return;
        var paused = _running && _engine.IsPaused;
        if (paused == _lifecyclePaused) return;
        _lifecyclePaused = paused;
        if (paused) _studioLifecycle.Pause(); else _studioLifecycle.Resume();
    }

    /// <summary>"Close page": the Studio becomes empty and its browser is released (unless something still needs it).</summary>
    private async void ClosePage_Click(object sender, RoutedEventArgs e) => await ClosePageAsync();

    internal async Task ClosePageAsync() => await Guard(async () =>
    {
        if (_running || _engine.IsRecording) { Log("Stop the run or recording before closing the page."); return; }
        if (_inspecting) { _inspecting = false; if (StudioBrowserRunning) await _engine.SetInspectingAsync(false); }
        if (StudioBrowserRunning && !_engine.BrowserGone)
        {
            try { await _engine.CloseWorkflowPageAsync(); }
            catch (BrowserLostException) { /* the browser ended meanwhile: it is released below */ }
        }
        AddressBox.Text = "";
        await _studioLifecycle.ReleaseIfUnusedAsync("the page was closed", immediately: true);
    });

    private void RestoreBrowserPlaceholder()
    {
        BrowserHost.Child=BrowserPlaceholder;
        // Process shutdown can take seconds. Start drawing when the browser surface
        // leaves the window instead of showing a blank panel until the process exits.
        if (_closing || _logoDrawn) return;
        _logoDrawn=true;
        LogoAnimation.Play(PlaceholderLogo);
    }

    private bool _logoDrawn;
    private void ShowStudioBrowserState(BrowserLifecycleState state)
    {
        var (text, detail) = state switch
        {
            BrowserLifecycleState.Starting => ("Starting the browser", "Your page opens in a moment."),
            BrowserLifecycleState.Stopping => ("", ""),
            BrowserLifecycleState.Faulted => ("The browser could not start", _studioLifecycle.LastFault ?? ""),
            _ => ("", ""),
        };
        if (PlaceholderLogo.Source == null)
        {
            try
            {
                var logo = new System.Windows.Media.Imaging.BitmapImage();
                logo.BeginInit(); logo.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad; logo.DecodePixelWidth = 256;
                logo.UriSource = new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "AutoWeaver.png")); logo.EndInit(); logo.Freeze();
                PlaceholderLogo.Source = logo;
            }
            catch (Exception ex) when (ex is IOException or UriFormatException or NotSupportedException or UnauthorizedAccessException) { PlaceholderLogo.Visibility = Visibility.Collapsed; }
        }
        // The logo draws itself on each time it comes back: at start-up, and when the browser is released (a run ended,
        // the page was closed). It is not replayed while it stays on screen.
        if (state is BrowserLifecycleState.NotStarted or BrowserLifecycleState.Stopped or BrowserLifecycleState.Faulted)
        {
            if (!_logoDrawn) { _logoDrawn = true; LogoAnimation.Play(PlaceholderLogo); }
        }
        else if (state is not (BrowserLifecycleState.Starting or BrowserLifecycleState.Stopping)) { _logoDrawn = false; PlaceholderLogo.Opacity = 0; }   // hidden until the next draw-on
        PlaceholderTitle.Text = text; PlaceholderDetail.Text = detail;
        PlaceholderDetail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BrowserStateText.Text = state switch
        {
            BrowserLifecycleState.NotStarted or BrowserLifecycleState.Stopped => "Browser stopped",
            BrowserLifecycleState.Starting => "Starting browser",
            BrowserLifecycleState.Ready or BrowserLifecycleState.Idle => "Browser ready",
            BrowserLifecycleState.Active => "Browser active",
            BrowserLifecycleState.Paused => "Browser paused",
            BrowserLifecycleState.Stopping => "Releasing browser",
            _ => "Browser error",
        };
        BrowserStateText.Foreground = state == BrowserLifecycleState.Faulted ? UiTheme.Error : UiTheme.Muted;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    /// <summary>Whether the Studio window is in the foreground (does not need a browser).</summary>
    private bool StudioIsForeground => GetAncestor(GetForegroundWindow(), 2) == new WindowInteropHelper(this).Handle;

    /// <summary>
    /// The end of a run (finished, failed or stopped): once the run has let go of the Studio browser, it is released and
    /// the Studio shows its logo again, which draws itself on. The run already emptied its page, so nothing is lost; this
    /// happens even when the browser is otherwise kept running between uses. A page the person opens meanwhile keeps it.
    /// </summary>
    private void ReturnToLogoAfterRun()
    {
        if (_closing || _studioLifecycle == null) return;
        _ = Dispatcher.BeginInvoke(async () =>
        {
            // The run finishes tidying up and ends its lease just after this; wait for both (bounded).
            for (var i = 0; i < 150 && !_closing && (_running || _runConnectionPreparing || _studioLifecycle.Leases > 0); i++) await Task.Delay(100);
            if (_closing || _running || _debugSession || _studioLifecycle.Leases > 0 || !_engine.PageIsAppBlank) return;
            await _studioLifecycle.ReleaseIfUnusedAsync("the run ended", immediately: true, evenIfKeptRunning: true);
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }
}
