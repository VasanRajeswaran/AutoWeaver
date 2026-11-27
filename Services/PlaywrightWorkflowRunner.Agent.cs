using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// The runner's side of Project Autonomy on the Background engine (<see cref="Agent.BackgroundAgentBrowser"/>): the
/// shared browser launch, and an agent session in which AI Mode / Agent mode steps run through this runner's own
/// executor (<see cref="ExecuteAsync"/>: the same target lookup, pointer travel, guarded clicks and verified fills as a
/// workflow run). There is no second step implementation.
/// </summary>
public sealed partial class PlaywrightWorkflowRunner
{
    // ---- Background browser launch, shared by workflow runs and the agent's background browser (BackgroundAgentBrowser),
    // so both start the same browser the same way: allowed engine, firewall precheck, gateway proxy, same switches.

    /// <summary>Before any background browser starts: the engine must be allowed and its firewall rules in place.</summary>
    internal static void PrepareBackgroundLaunch(Action<string>? log)
    {
        log?.Invoke("Engine: " + EngineBootstrap.Describe() + ".");
        EngineBootstrap.RequireAllowedBackgroundBrowser();
        if (EngineBootstrap.BrowserExecutable != null) FirewallEnforcement.RequireBeforeStart(EngineBootstrap.BrowserExecutable);
        if (EngineBootstrap.BrowserExecutable == null) log?.Invoke("WARNING: the installed Microsoft Edge was chosen explicitly. Its own services connect to Microsoft outside the VPN; this browser is NOT network-isolated.");
    }

    /// <summary>The background browser's launch options: every request (loopback included) goes through <paramref name="proxyServer"/>.</summary>
    internal static BrowserTypeLaunchPersistentContextOptions BackgroundLaunchOptions(string proxyServer, bool headless, string? userAgent) => new()
    {
        // The verified private browser (Chrome for Testing, installed by the engine updater) when active;
        // otherwise the installed Microsoft Edge, as before.
        Channel = EngineBootstrap.BrowserExecutable == null ? "msedge" : null, ExecutablePath = EngineBootstrap.BrowserExecutable,
        Headless = headless,
        ViewportSize = ViewportSize.NoViewport, AcceptDownloads = true,
        JavaScriptEnabled = true,
        UserAgent = string.IsNullOrEmpty(userAgent) ? null : userAgent,
        Proxy = new() { Server = proxyServer, Bypass = "<-loopback>" },
        Args = BackgroundBrowserArgs,
        Timeout = 30000
    };

    /// <summary>Launches the background browser; a launch that completes after cancellation is closed, never abandoned.</summary>
    internal static async Task<IBrowserContext> LaunchBackgroundContextAsync(IPlaywright playwright, string browserDirectory, BrowserTypeLaunchPersistentContextOptions options, CancellationToken ct)
    {
        BrowserUserAgent.Prepare(options);
        IBrowserContext context;
        try
        {
            var launch = playwright.Chromium.LaunchPersistentContextAsync(browserDirectory, options);
            BrowserCrashGuard.Trace("bg: launching");
            try { context = await launch.WaitAsync(ct); BrowserCrashGuard.Trace("bg: launched"); }
            catch (OperationCanceledException)
            {
                try { await CloseQuietly(await launch); } catch { }
                throw;
            }
        }
        catch (PlaywrightException ex) when (ex.Message.Contains("closed", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("crash", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("exited", StringComparison.OrdinalIgnoreCase))
        { throw new InvalidOperationException("The background browser stopped while it was starting (it crashed or was closed). Nothing on the website was done; run the workflow again."); }
        catch (PlaywrightException) { throw new InvalidOperationException("The background browser could not start. Install Microsoft Edge and close other sessions using this background profile."); }
        return context;
    }

    /// <summary>The built-in practice website (served from Assets\Practice, also under its old name).</summary>
    internal static async Task RoutePracticeSiteAsync(IBrowserContext context)
    {
        Func<IRoute, Task> servePractice = async route =>
        {
            var name = Uri.UnescapeDataString(new Uri(route.Request.Url).AbsolutePath.TrimStart('/'));
            if (name == "") name = "index.html";
            var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "Practice")) + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(Path.Combine(root, name));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) { await route.FulfillAsync(new() { Status = 404, Body = "Not found" }); return; }
            await route.FulfillAsync(new() { Path = path, ContentType = path.EndsWith(".css") ? "text/css" : "text/html" });
        };
        BrowserCrashGuard.Trace("bg: routing");
        await context.RouteAsync("https://practice.autoweaver.local/**", servePractice);
        // Workflows recorded before the rename still open the practice site under its old name.
        await context.RouteAsync("https://practice.saturn.local/**", servePractice);
    }

    // ---- Agent session

    private ApiValueProvider? _agentApi;
    /// <summary>Clicks sent to the page by ClickGuardedAsync (counted before each), for <see cref="ControlNotPressedException"/>.</summary>
    private long _pressesDispatched;
    /// <summary>Pages whose handlers are registered (each exactly once, whatever aliases it has had).</summary>
    private readonly HashSet<IPage> _agentRegistered = new();
    private void RegisterAgentPage(IPage page) { if (_agentRegistered.Add(page)) RegisterPage(page); }

    /// <summary>The step kinds an agent session performs (AI Mode's tools, plus the adapter's own navigation and upload).</summary>
    internal static readonly IReadOnlySet<string> AgentStepKinds = new HashSet<string>(StringComparer.Ordinal)
    { "click", "fill", "key", "select", "check", "uncheck", "upload", "navigate", "back", "scroll" };

    /// <summary>Starts an agent session on an already launched browser: <paramref name="main"/> is page "main", the observer is attached.</summary>
    internal async Task BeginAgentSessionAsync(IBrowserContext context, IPage main, string artifacts, Uri gateway)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("This runner already owns a browser session.");
        _artifacts = artifacts; _privateRun = true;   // nothing an agent types is ever written into a trace or screenshot file
        _pages.Clear(); _agentRegistered.Clear(); _pages["main"] = main; RegisterAgentPage(main);
        _agentApi = new ApiValueProvider(gateway);   // validates the gateway again; also the route for API-style requests
        _rhythm = new InputRhythm();
        // Without the init script: Patchright would hold back every download until fetched completely (see AttachAsync).
        _observer = await Services.Observation.PlaywrightObserver.AttachAsync(context, Observations, AgentAlias, pageErrorInitScript: false);
    }

    private string AgentAlias(IPage page) => _pages.FirstOrDefault(kv => ReferenceEquals(kv.Value, page)).Key ?? "popup";

    /// <summary>A popup or new tab the page opened, under its own alias.</summary>
    internal void AddAgentPage(string alias, IPage page) { _pages[alias] = page; RegisterAgentPage(page); }

    internal void RemoveAgentPage(string alias) { if (alias != "main") _pages.Remove(alias); }

    /// <summary>After a crash: <paramref name="page"/> is the new "main" page; every other alias is forgotten.</summary>
    internal void ReplaceAgentMainPage(IPage page)
    {
        _pages.Clear(); _resolvedTargets.Clear(); _aims.Clear();
        _pages["main"] = page; RegisterAgentPage(page);
    }

    /// <summary>
    /// One AI Mode / Agent mode step on the page named by <c>step.Context.Page</c>, through the workflow executor.
    /// Values are literal: <c>{{name}}</c> typed by the model is typed as it is, never resolved as a variable.
    /// An unexpected browser dialog is dismissed and fails the step (as in the Studio).
    /// </summary>
    internal async Task ExecuteAgentStepAsync(WorkflowStep step, CancellationToken ct)
    {
        var api = _agentApi ?? throw new InvalidOperationException("The agent's browser session has ended.");
        if (!AgentStepKinds.Contains(step.Kind) || step.IsApiValue) throw new InvalidOperationException($"'{step.Kind}' is not an action the agent's browser performs.");
        var page = Page(step);
        _variables = LiteralTemplates(step);
        _unexpectedDialog = null; _followingCheckpoint = _checkpointAnchor = null; _stepInput = null;
        _navigationBaselines[page] = _navigationEpochs.GetValueOrDefault(page);
        _actionStarted = Observations.Now();
        Observations.BeginAction(step.Id, step.Sensitive ? "Sensitive field" : step.Label, step.Kind);
        if (_observer != null) { try { await _observer.EnsureErrorListenerAsync(page); } catch (Exception) { } }   // page errors from now on
        var pressesBefore = Interlocked.Read(ref _pressesDispatched);
        try
        {
            try { await ExecuteAsync(step, api, ct, speed: 2); }
            catch (Exception ex) when (step.Kind == "click" && Interlocked.Read(ref _pressesDispatched) == pressesBefore && NotPressed.Applies(ex, ct))
            { throw new ControlNotPressedException(ex); }   // provably no click reached the page
            CheckDialogs();
        }
        finally
        {
            try { if (_observer != null && !page.IsClosed) await _observer.CollectPageErrorsAsync(page); } catch (Exception) { }
            Observations.EndAction();
            _variables.Clear(); _unexpectedDialog = null; _stepInput = null; _resolvedTargets.Remove(step.Id);
        }
    }

    /// <summary>Every {{name}} in the step maps to itself, so the executor's template resolution leaves the text unchanged.</summary>
    private static Dictionary<string, string> LiteralTemplates(WorkflowStep step)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var text in new[] { step.Value, step.Selector, step.Url }.Concat(step.Context.Frames).Concat(step.Candidates))
            foreach (Match m in Variables.Matches(text ?? "")) map[m.Groups[1].Value] = m.Value;
        return map;
    }

    /// <summary>Ends the agent session: page handlers removed, observer detached. The caller closes the browser.</summary>
    internal async Task EndAgentSessionAsync()
    {
        foreach (var unsubscribe in _unsubscribe) { try { unsubscribe(); } catch (Exception) { } }
        _unsubscribe.Clear(); _pages.Clear(); _agentRegistered.Clear(); _dialogs.Clear(); _mousePositions.Clear(); _aims.Clear(); _resolvedTargets.Clear();
        _variables.Clear(); _navigationEpochs.Clear(); _navigationBaselines.Clear(); _stepInput = null;
        if (_observer != null) { try { await _observer.DisposeAsync(); } catch (Exception) { } _observer = null; }
        _agentApi?.Dispose(); _agentApi = null;
        Volatile.Write(ref _running, 0);
    }
}
