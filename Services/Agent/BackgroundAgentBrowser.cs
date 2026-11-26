using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;
using AutoWeaver.Models;

namespace AutoWeaver.Services.Agent;

// ---------------------------------------------------------------- the task's website policy, enforced by the browser

/// <summary>What is about to be requested (see <see cref="IAgentNavigationGuard"/>).</summary>
public enum AgentRequestKind
{
    /// <summary>The document of a page the agent works on: a link, a form submission, a script or meta refresh, a server redirect, Back.</summary>
    TopLevel,
    /// <summary>A frame's document (iframe), its redirects included.</summary>
    Frame,
    /// <summary>A new window's or tab's first document.</summary>
    Popup,
    /// <summary>Anything a page loads or sends that is not a document: script, style, image, font, media, fetch/XHR, beacon, event stream, WebSocket (Studio).</summary>
    Subresource,
    /// <summary>A file the page offers for download (asked when the download starts: the server has answered by then).</summary>
    Download,
    /// <summary>
    /// A connection whose purpose cannot be seen where it is checked: Background, AutoWeaver's per-task proxy relay (for
    /// HTTPS it sees the website only), which also sees every hop of a server redirect, WebSockets and anything a worker or
    /// the browser itself requests; Studio, a document request outside the navigation events (a prerender). Only a blocked
    /// website is a reason to refuse it.
    /// </summary>
    Connection,
}

/// <summary>Who caused a request.</summary>
public enum AgentRequestInitiator
{
    /// <summary>The agent's own navigate or Back: the exact address it asked for (never a redirect from it).</summary>
    Agent,
    /// <summary>The page: its scripts, links and forms it follows by itself, redirects, frames, subresources, new windows.</summary>
    Page,
    /// <summary>Studio only: the person used the browser within the last 3 s (Windows input, see BrowserAutomation.PersonInputTick).</summary>
    Person,
}

/// <summary>One request put to the task's website policy.</summary>
/// <param name="Target">The address requested (for a Background Connection over HTTPS: https://host:port/ only).</param>
/// <param name="Redirect">A server redirect (3xx) hop of an earlier request.</param>
/// <param name="FromUrl">The address of the page the agent works on, "" when unknown.</param>
/// <param name="Engine">"studio" or "background".</param>
public sealed record AgentNavigationRequest(Uri Target, AgentRequestKind Kind, AgentRequestInitiator Initiator, bool Redirect, string FromUrl, string Engine)
{
    /// <summary>The target's registrable domain, as the policy compares websites.</summary>
    public string Site => AgentPolicyEngine.Site(Target.Host);
}

/// <summary>The policy's answer for one request.</summary>
public sealed record AgentNavigationVerdict(bool Allowed, string Reason)
{
    public static readonly AgentNavigationVerdict Allow = new(true, "");
    public static AgentNavigationVerdict Block(string reason) => new(false, string.IsNullOrWhiteSpace(reason) ? "not allowed by this task's website rules" : reason);
}

/// <summary>A request the browser stopped.</summary>
/// <param name="Layer">Where it was stopped (request filter, proxy relay, navigation event, download filter, after the page arrived).</param>
/// <param name="BeforeSending">True when nothing was sent to the address; false when the browser had already sent it (said so in <paramref name="Effect"/>).</param>
/// <param name="Effect">What happened, in words (also told to the agent).</param>
public sealed record AgentBlockedRequest(DateTimeOffset At, AgentNavigationRequest Request, string Reason, string Layer, bool BeforeSending, string Effect);

/// <summary>
/// Both agent browsers enforce the task's website policy themselves, before the request leaves wherever the engine
/// allows it. The runtime sets <see cref="NavigationPolicy"/> when the task starts and clears it when the task ends (null:
/// no browser-level enforcement beyond the popup rules). The callback must be fast, thread-safe and non-blocking: the
/// Studio calls it on its UI thread, the Background browser on thread-pool threads, for every request. An exception
/// (or a null answer) counts as Block: fail closed.
/// <para>Expected semantics (the runtime decides; the browser only gathers the facts and acts on the verdict):</para>
/// <list type="bullet">
/// <item>a blocked website: Block, for every kind;</item>
/// <item>TopLevel, Frame, Popup outside the allowed websites (when set): Block (an Agent navigation the runtime has
/// already approved: Allow);</item>
/// <item>Subresource and Connection: Block only for a blocked website (third-party scripts, images, fonts and APIs of
/// an allowed website keep working);</item>
/// <item>Download: the download policy (a blocked website: Block). Type and size are still checked by the download filter.</item>
/// </list>
/// A stopped request is recorded (<see cref="BlockedRequests"/>, <see cref="RequestBlocked"/>) and the agent is told at
/// its next observation; a page navigation that is stopped leaves the page where it was. Nothing is ever allowed to make
/// a task succeed: the browser never widens the policy.
/// </summary>
public interface IAgentNavigationGuard
{
    Func<AgentNavigationRequest, AgentNavigationVerdict>? NavigationPolicy { get; set; }
    /// <summary>The requests stopped so far (the last 200).</summary>
    IReadOnlyList<AgentBlockedRequest> BlockedRequests { get; }
    /// <summary>Raised for each stopped request, on the thread that stopped it.</summary>
    event Action<AgentBlockedRequest>? RequestBlocked;
}

/// <summary>
/// The default <see cref="IAgentNavigationGuard.NavigationPolicy"/> for a task: the browser's facts put to the task's
/// policy through <see cref="AgentPolicyEngine.Evaluate"/> (the one decision function; no rule of its own beyond choosing
/// the action kind). Until the permission engine offers its own mapping, the runtime sets it when the task starts:
/// <code>if (browser is IAgentNavigationGuard guard) guard.NavigationPolicy = AgentNavigationRules.For(() => policySnapshot, () => grantsSnapshot);</code>
/// and clears it (null) when the task ends. The two callbacks are called for every request, on the Studio's UI thread or
/// on thread-pool threads: they must return a snapshot at once (never wait on a lock the UI thread may need).
/// <list type="bullet">
/// <item>a blocked website: Block, for every kind;</item>
/// <item>Subresource, Connection, Download: otherwise Allow (third-party scripts, images, fonts and APIs keep working;
/// a download's type and size are still checked by the download filter);</item>
/// <item>the agent's own navigation or Back (Initiator Agent): Allow (the runtime decided it before acting); the person's
/// (Studio, Initiator Person): Allow;</item>
/// <item>a page navigation or new window: Navigate on the same website, LeaveSite to another; a frame: Navigate (the
/// allowed websites only, so a payment or sign-in frame of another website works while no website list is set).
/// Allow → Allow; anything else (Ask, Deny) → Block with the reason. Nothing is asked in the middle of a request: the
/// agent is told and can ask to open the address itself.</item>
/// </list>
/// </summary>
public static class AgentNavigationRules
{
    public static Func<AgentNavigationRequest, AgentNavigationVerdict> For(Func<AgentPolicy> policy, Func<IReadOnlyList<AgentGrant>> grants) => request =>
    {
        var p = policy(); var g = grants();
        var site = request.Site;
        if (site.Length == 0) return AgentNavigationVerdict.Allow;
        var blocked = AgentPolicyEngine.Evaluate(p, g, AgentActionKind.Read, site);
        if (blocked.Verdict == AgentVerdict.Deny) return AgentNavigationVerdict.Block(blocked.Reason.TrimEnd('.'));
        if (request.Kind is AgentRequestKind.Subresource or AgentRequestKind.Connection or AgentRequestKind.Download) return AgentNavigationVerdict.Allow;
        if (request.Initiator is AgentRequestInitiator.Agent or AgentRequestInitiator.Person) return AgentNavigationVerdict.Allow;
        var from = AgentPolicyEngine.Site(request.FromUrl);
        var kind = request.Kind == AgentRequestKind.Frame || from.Length > 0 && from == site ? AgentActionKind.Navigate : AgentActionKind.LeaveSite;
        var decision = AgentPolicyEngine.Evaluate(p, g, kind, site);
        return decision.Verdict == AgentVerdict.Allow ? AgentNavigationVerdict.Allow
            : AgentNavigationVerdict.Block(decision.Verdict == AgentVerdict.Deny ? decision.Reason.TrimEnd('.') : $"{site} needs your approval ({decision.Reason.TrimEnd('.')}); the agent can ask to open it");
    };
}

/// <summary>Shared by both engines: asking the policy (fail closed), recording a stopped request, the agent's notice.</summary>
internal sealed class AgentRequestGuard(string engine)
{
    private readonly object _gate = new();
    private readonly List<AgentBlockedRequest> _blocked = new();
    private readonly Dictionary<string, long> _told = new();
    private Func<AgentNavigationRequest, AgentNavigationVerdict>? _policy;
    public event Action<AgentBlockedRequest>? Blocked;
    public Func<AgentNavigationRequest, AgentNavigationVerdict>? Policy { get => Volatile.Read(ref _policy); set => Volatile.Write(ref _policy, value); }
    public bool Active => Policy != null;
    public IReadOnlyList<AgentBlockedRequest> List() { lock (_gate) return _blocked.ToArray(); }
    public int Count { get { lock (_gate) return _blocked.Count; } }

    /// <summary>The verdict for a request: Allow without a policy or for an address that is not on the network.</summary>
    public AgentNavigationVerdict Decide(Uri target, AgentRequestKind kind, AgentRequestInitiator initiator, bool redirect, string? from, out AgentNavigationRequest request)
    {
        request = new(target, kind, initiator, redirect, from ?? "", engine);
        var policy = Policy;
        if (policy == null || target.Scheme is not ("http" or "https" or "ws" or "wss")) return AgentNavigationVerdict.Allow;
        try { return policy(request) ?? AgentNavigationVerdict.Block("the task's website rules gave no answer"); }
        catch (Exception ex) { return AgentNavigationVerdict.Block("the task's website rules could not be checked (" + ex.GetType().Name + ")"); }
    }

    /// <summary>Records a stopped request; the notice for the agent, or null when the same was told within the last 5 s.</summary>
    public string? Record(AgentNavigationRequest request, string reason, string layer, bool beforeSending, string effect)
    {
        var entry = new AgentBlockedRequest(DateTimeOffset.Now, request, reason, layer, beforeSending, effect);
        string? notice = null;
        lock (_gate)
        {
            _blocked.Add(entry); if (_blocked.Count > 200) _blocked.RemoveAt(0);
            var key = request.Kind + "|" + request.Target.Host;
            var now = Environment.TickCount64;
            if (!_told.TryGetValue(key, out var at) || now - at > 5000) { _told[key] = now; notice = "AutoWeaver: " + Text(entry); }
        }
        try { Blocked?.Invoke(entry); } catch (Exception) { }
        return notice;
    }

    public const string SentNothing = "it was stopped before anything was sent there";
    public const string PageStayed = SentNothing + "; the page stayed where it was";

    public static string Text(AgentBlockedRequest b)
    {
        var host = b.Request.Target.Host.Length > 0 ? b.Request.Target.Host : b.Request.Target.ToString();
        var what = b.Request.Kind switch
        {
            AgentRequestKind.TopLevel when b.Request.Redirect => $"the website redirected the page to {host}",
            AgentRequestKind.TopLevel when b.Request.Initiator == AgentRequestInitiator.Agent => $"opening {host}",
            AgentRequestKind.TopLevel => $"the page tried to go to {host}",
            AgentRequestKind.Frame => $"the page tried to load {host} in a frame",
            AgentRequestKind.Popup => $"the page tried to open {host} in a new window",
            AgentRequestKind.Subresource => $"the page tried to contact {host}",
            AgentRequestKind.Download => $"a download from {host}",
            _ => $"a connection to {host}",
        };
        return $"{what} was blocked ({b.Reason.TrimEnd('.')}): {b.Effect}.";
    }
}

/// <summary>One page (tab or window) of the agent's browser.</summary>
/// <param name="Id">"main", or "popup1", "popup2"… in the order they were opened.</param>
/// <param name="OpenedBy">The id of the page that opened it ("" for main).</param>
public sealed record AgentTabInfo(string Id, string Url, string Title, bool Current, string OpenedBy);

/// <summary>
/// The pages of an agent browser that can hold several (Background): listed, switched to and closed by the agent. Every
/// page is under the same website policy; a page is never switched to when the policy now blocks its website. All pages
/// close with the browser at the end of the task.
/// </summary>
public interface IAgentTabs
{
    Task<IReadOnlyList<AgentTabInfo>> TabsAsync();
    /// <summary>Makes the page the current one (observations and actions go there). Throws with the reason when it cannot.</summary>
    Task SwitchTabAsync(string id, CancellationToken ct);
    /// <summary>Closes a page other than "main"; when it was current, the page that opened it becomes current.</summary>
    Task CloseTabAsync(string id, CancellationToken ct);
}

public sealed class BackgroundAgentBrowserOptions
{
    /// <summary>
    /// The AutoWeaver gateway of this process the browser (and only it) uses. Required: its route is watched, held on the
    /// protected route while the task runs (<see cref="BrowserProxyGateway.HoldProtectedRoute"/>) and checked before
    /// every action.
    /// </summary>
    public BrowserProxyGateway? Gateway { get; set; }
    /// <summary>Optional, older form: the gateway's address. When given with <see cref="Gateway"/> it must be that gateway's.</summary>
    public string ProxyServer { get; set; } = "";
    /// <summary>
    /// The route must be a VPN tunnel or a configured proxy at the start and before every action (default). Only test
    /// processes may turn this off (a loopback test website on the direct route); anywhere else it is refused.
    /// </summary>
    public bool RequireProtectedRoute { get; set; } = true;
    /// <summary>Where the runner may keep its working files; empty = inside the temporary profile (deleted with it).</summary>
    public string ArtifactsDirectory { get; set; } = "";
    public bool Headless { get; set; } = true;
    /// <summary>Optional: the browser's log lines (engine, followed and refused popups, recoveries, refused downloads, warnings).</summary>
    public Action<string>? Log { get; set; }
    /// <summary>Optional: told (once per loss, on the thread that changed the route) when the protected route is lost.</summary>
    public Action<string>? RouteLost { get; set; }
}

/// <summary>
/// Project Autonomy on the Background engine: <see cref="IAiModeBrowser"/> on the Patchright browser that Background
/// workflow runs use, with the same isolation. Each instance is one task's browser:
/// <list type="bullet">
/// <item>a fresh SEEDED temporary profile (no cookies, cache or history; no blank-password sign-in attempt), deleted on
/// <see cref="DisposeAsync"/>, which also closes the browser: no browser exists while no task runs;</item>
/// <item>only the verified private browser (never the installed Edge, which is not network-isolated), started like a
/// workflow run (allowed engine, firewall precheck, same launch options); every request through this process's
/// gateway, held on the protected route for the task (a VPN disconnect blocks traffic instead of going direct), and
/// every action refused while the route is not protected;</item>
/// <item>the driver and browser processes in a Windows job that ends them if AutoWeaver itself ends;</item>
/// <item>Network &amp; Console Intelligence attached; steps executed by the runner's own executor.</item>
/// </list>
/// A popup is followed only when the page the agent works on opened it within 3 s of an agent action and the task's
/// website rules allow its address; any other new window is closed and the agent is told. Back on a popup without
/// history closes it and returns to its opener. The page scripts are the Studio's (<see cref="AiModeScripts"/>).
/// <para>The task's website policy (<see cref="IAgentNavigationGuard"/>) is enforced in two layers, both before the
/// request leaves: the request filter (Playwright routing: page navigations, frames, new windows, subresources; a refused
/// page navigation is aborted as "aborted", which shows no error page, so the page stays where it was) and the proxy relay
/// (<see cref="AgentPolicyRelay"/>: every connection, so also redirect hops and WebSockets, refused for a blocked website;
/// a page that arrives at its refusal is taken back at once). The hops of a server redirect
/// (which Playwright routing never sees) are decided by each page's redirect filter before they are requested (a 3xx
/// document response is paused through DevTools; see OnDocumentResponseAsync); a page that still arrives somewhere the
/// policy refuses (a cross-site frame's redirect) is taken back, and the agent told.</para>
/// </summary>
public sealed class BackgroundAgentBrowser : IAiModeBrowser, IAgentPageText, IAgentObservedBrowser, IAgentNavigationGuard, IAgentTabs, IAsyncDisposable
{
    public const string RouteLostMessage = "The protected route (VPN tunnel or proxy) was lost, so nothing more is done in the browser until it is back.";
    public const string NotIsolatedMessage = "The agent's Background browser needs AutoWeaver's private browser; the installed Microsoft Edge is chosen, and its own services connect outside the VPN (not network-isolated). Nothing was started. Install the private browser (Engine updates), or use the Studio browser.";

    private sealed class Tab
    {
        public required string Alias { get; init; }
        public required IPage Page { get; init; }
        public Tab? Opener { get; set; }
    }

    private sealed class DownloadCapture(string folder, Func<AiModeDownload, string?> admit, Action<string> saved, Action<AiModeDownload, string> refused)
    {
        public string Folder { get; } = folder;
        public string? Admit(AiModeDownload offered) { try { return admit(offered); } catch (Exception ex) { return "the download filter failed (" + ex.Message + ")"; } }
        public void Saved(string path) { try { saved(path); } catch (Exception) { } }
        public void Refused(AiModeDownload offered, string reason) { try { refused(offered, reason); } catch (Exception) { } }
    }

    private readonly PlaywrightWorkflowRunner _runner = new();
    // The browser of the moment: replaced when the browser itself stopped and was started again (RecoverAsync).
    private PlaywrightSession _session;
    private IBrowserContext _context;
    private readonly BackgroundAgentBrowserOptions _options;
    private readonly string _artifacts;
    private int _relaunches;
    private readonly TemporaryBrowserProfile _profile;
    private readonly Uri _gatewayUri;
    private readonly BrowserProxyGateway? _gateway;
    private readonly bool _requireProtected;
    private readonly IDisposable? _routeHold;
    private readonly Action<string>? _log, _routeLost;
    private ProcessKillJob? _job;
    private readonly object _gate = new();
    private readonly List<Tab> _tabs = new();
    private readonly List<string> _notices = new();
    private readonly List<Task> _pendingPopups = new();
    private Tab? _current;
    private DownloadCapture? _capture;
    private int _popups, _disposed, _stepsRunning;
    private long _lastStepEnded = long.MinValue / 2;
    private volatile bool _contextClosed, _routeLostReported;
    private int? _driverPid;
    private readonly AgentPolicyRelay _relay;
    private readonly AgentRequestGuard _guard = new("background");
    // The agent's own navigation (its exact address, taken once) and Back: the only requests whose initiator is the agent.
    private string? _agentTarget;
    private bool _agentHistory;
    // The documents the request filter allowed, per frame: a frame showing another address got there by a redirect.
    private readonly ConcurrentDictionary<IFrame, string> _allowedDocuments = new();

    private BackgroundAgentBrowser(Launched launched, TemporaryBrowserProfile profile, Uri gatewayUri, BackgroundAgentBrowserOptions options, IDisposable? hold, AgentPolicyRelay relay, string artifacts)
    {
        _session = launched.Session; _context = launched.Context; _profile = profile; _gatewayUri = gatewayUri; _log = options.Log; _routeLost = options.RouteLost;
        _gateway = options.Gateway; _requireProtected = options.RequireProtectedRoute; _routeHold = hold; _job = launched.Job; _driverPid = launched.DriverPid; _relay = relay;
        _options = options; _artifacts = artifacts;
        var tab = new Tab { Alias = "main", Page = launched.Main };
        _tabs.Add(tab); _current = tab;
        Watch(tab);
        Attach(launched.Context);
        if (_gateway != null) _gateway.RouteChanged += OnRouteChanged;
    }

    /// <summary>The context's events (for the browser of the moment only: a replaced one's late events are ignored).</summary>
    private void Attach(IBrowserContext context)
    {
        context.Page += OnPage;
        context.Close += (_, _) => { if (ReferenceEquals(context, _context)) _contextClosed = true; };
    }

    /// <summary>A started browser: the driver session, its context (temporary profile, the relay as proxy), the job, the first page.</summary>
    private sealed record Launched(PlaywrightSession Session, IBrowserContext Context, ProcessKillJob? Job, int? DriverPid, IPage Main);

    /// <summary>
    /// Starts the private browser on the profile with the relay as its proxy, exactly as a workflow run starts it (allowed
    /// engine, firewall precheck, same switches), its driver in a kill-on-close job. On failure nothing it started is left.
    /// </summary>
    private static async Task<Launched> LaunchAsync(TemporaryBrowserProfile profile, AgentPolicyRelay relay, BackgroundAgentBrowserOptions options, CancellationToken ct)
    {
        PlaywrightSession? session = null; IBrowserContext? context = null; ProcessKillJob? job = null;
        try
        {
            TemporaryBrowserProfile.SeedLocalState(profile.DirectoryPath);   // no blank-password sign-in attempt (account lockout)
            PlaywrightWorkflowRunner.PrepareBackgroundLaunch(options.Log);
            session = await PlaywrightSession.StartAsync();
            int? driverPid = null;
            // The driver joins a kill-on-close job before it starts the browser, so the browser and all its helpers are in
            // it too: if AutoWeaver ends (even by a crash) Windows ends them with it.
            try
            {
                var driver = PlaywrightSession.DriverOf(session.Playwright);   // Playwright's own object: not disposed here
                driverPid = driver?.Id;
                if (driver != null) { job = new ProcessKillJob(); if (!job.Add(driver)) { job.Dispose(); job = null; options.Log?.Invoke("Agent browser: WARNING: the browser processes could not be tied to AutoWeaver's lifetime (job object)."); } }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { job?.Dispose(); job = null; options.Log?.Invoke("Agent browser: WARNING: no job object (" + ex.Message + ")."); }
            ct.ThrowIfCancellationRequested();
            var launch = PlaywrightWorkflowRunner.BackgroundLaunchOptions(relay.Server, options.Headless, null);
            // Agent sessions only: no service workers (their requests would not pass the window gate below).
            launch.ServiceWorkers = ServiceWorkerPolicy.Block;
            context = await PlaywrightWorkflowRunner.LaunchBackgroundContextAsync(session.Playwright, profile.DirectoryPath, launch, ct);
            var main = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
            return new(session, context, job, driverPid, main);
        }
        catch
        {
            if (context != null) { try { await context.CloseAsync().WaitAsync(TimeSpan.FromSeconds(15)); } catch (Exception) { } }
            if (session != null) await session.DisposeAsync();
            job?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// This task's network & console record (requests, responses, failures, page errors), as in workflow runs. Each step
    /// is one action in it (BeginAction/EndAction around the executor), so the runtime finds the requests a step caused.
    /// </summary>
    public Services.Observation.ObservationHub Observations => _runner.Observations;

    /// <summary>The current page's text (with open shadow roots), read now: the runtime's fresh total before a purchase.</summary>
    public async Task<string?> PageTextAsync(CancellationToken ct)
    {
        await SettlePopupsAsync();
        if (CurrentTab is not { } tab || tab.Page.IsClosed) return null;
        try { return await tab.Page.EvaluateAsync<string>(AiModeScripts.PageText).WaitAsync(ct); }
        catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException) { return null; }
    }

    /// <summary>
    /// Asked before a popup is followed: null when its address may be shown, else the reason it is not (the task's
    /// website rules). Without it, popups on the opener's own website only are followed.
    /// </summary>
    public Func<Uri, string?>? PopupPolicy { get; set; }

    /// <summary>The task's website policy, enforced by this browser (see <see cref="IAgentNavigationGuard"/>).</summary>
    public Func<AgentNavigationRequest, AgentNavigationVerdict>? NavigationPolicy { get => _guard.Policy; set => _guard.Policy = value; }
    public IReadOnlyList<AgentBlockedRequest> BlockedRequests => _guard.List();
    public event Action<AgentBlockedRequest>? RequestBlocked { add => _guard.Blocked += value; remove => _guard.Blocked -= value; }
    /// <summary>Checks: connections the proxy relay refused.</summary>
    internal int RelayRefusedForChecks => _relay.Refused;
    /// <summary>Checks: the task's proxy relay.</summary>
    internal AgentPolicyRelay RelayForChecks => _relay;
    public const string RelayFailedMessage = "The browser's connection relay stopped working, so nothing more is done in the browser (its requests would fail). Start the task again.";
    private volatile bool _relayFailed;

    /// <summary>Asks the policy; a refusal is recorded and the agent told. True when the request must not go on.</summary>
    private bool Refuse(Uri target, AgentRequestKind kind, AgentRequestInitiator who, bool redirect, string layer, bool beforeSending, string effect, out string reason, string? from = null)
    {
        var verdict = _guard.Decide(target, kind, who, redirect, from ?? SafeUrl(), out var request);
        reason = verdict.Reason;
        if (verdict.Allowed) return false;
        if (_guard.Record(request, verdict.Reason, layer, beforeSending, effect) is { } notice) Notice(notice[("AutoWeaver: ".Length)..]);
        return true;
    }

    private string SafeUrl() { try { return CurrentTab?.Page.Url ?? ""; } catch (Exception) { return ""; } }

    /// <summary>
    /// The proxy relay's question: a connection is refused only when the policy blocks its website. A refused page
    /// navigation (a redirect hop) shows the relay's refusal; the page is taken back as soon as it arrives there.
    /// </summary>
    private string? RelayRefusal(Uri target, bool navigate)
    {
        if (!Refuse(target, AgentRequestKind.Connection, AgentRequestInitiator.Page, false, "proxy relay", true, navigate ? TakenBack : AgentRequestGuard.SentNothing, out var reason)) return null;
        if (navigate) _relayRefusedPages[target.GetLeftPart(UriPartial.Query)] = Environment.TickCount64;
        return reason;
    }

    private const string TakenBack = AgentRequestGuard.SentNothing + "; the page was taken back";
    private readonly ConcurrentDictionary<string, long> _relayRefusedPages = new();

    /// <summary>True (once) when this request is the agent's own navigation or Back.</summary>
    private bool TakeAgentTarget(string url)
    {
        lock (_gate)
        {
            if (_agentHistory) return true;
            if (_agentTarget == null || !SameAddress(_agentTarget, url)) return false;
            _agentTarget = null; return true;
        }
    }

    /// <summary>Starts the task's browser. Throws (before any browser starts) when the route, the gateway or the engine is not acceptable.</summary>
    public static async Task<BackgroundAgentBrowser> StartAsync(BackgroundAgentBrowserOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        const string NotStarted = " No browser was started (fail closed).";
        var proxy = options.Gateway?.ProxyUri ?? options.ProxyServer;
        if (options.Gateway != null && options.ProxyServer.Length > 0 && !string.Equals(new Uri(options.Gateway.ProxyUri).Authority, Uri.TryCreate(options.ProxyServer, UriKind.Absolute, out var given) ? given.Authority : "", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The agent's gateway address does not belong to the gateway given." + NotStarted);
        var gatewayUri = RequireGateway(proxy);
        if (!options.RequireProtectedRoute && !TestIsolation.Active) throw new InvalidOperationException("The agent's Background browser always needs a protected route (VPN tunnel or proxy)." + NotStarted);
        if (options.RequireProtectedRoute && options.Gateway == null) throw new InvalidOperationException("The agent's Background browser needs the gateway itself, so that its route can be watched." + NotStarted);
        if (options.Gateway != null && options.RequireProtectedRoute && !BrowserProxyGateway.IsProtected(options.Gateway.Mode))
            throw new InvalidOperationException("The agent's Background browser needs a protected route (a VPN tunnel or a configured proxy), and the connection is not protected now." + NotStarted);
        if (EngineBootstrap.BrowserExecutable == null) throw new InvalidOperationException(NotIsolatedMessage);
        ct.ThrowIfCancellationRequested();
        IDisposable? hold = null;
        try { if (options.RequireProtectedRoute) hold = options.Gateway!.HoldProtectedRoute(); }
        catch (InvalidOperationException) { throw new InvalidOperationException("The agent's Background browser needs a protected route (a VPN tunnel or a configured proxy), and the connection is not protected now." + NotStarted); }
        var profile = new TemporaryBrowserProfile();
        Launched? launched = null;
        // The browser's proxy is the task's relay, which passes everything allowed to the gateway (and only there).
        BackgroundAgentBrowser? created = null;
        var relay = new AgentPolicyRelay(gatewayUri.Port, (target, navigate) => created?.RelayRefusal(target, navigate));
        relay.Log += line => options.Log?.Invoke("Agent browser: " + line);
        relay.Failed += _ => created?.OnRelayFailed();
        try
        {
            // The relay must reach the gateway before any browser starts on it (review R5).
            if (await relay.SelfTestAsync(TimeSpan.FromSeconds(5)) is { } relayProblem)
                throw new InvalidOperationException("The agent's browser connection relay did not reach AutoWeaver's gateway (" + relayProblem + ")." + NotStarted);
            options.Log?.Invoke("Agent browser: a new empty browser profile; previous cookies, cache and history are not loaded.");
            launched = await LaunchAsync(profile, relay, options, ct);
            var artifacts = options.ArtifactsDirectory.Length > 0 ? Path.GetFullPath(options.ArtifactsDirectory) : profile.DirectoryPath;
            Directory.CreateDirectory(artifacts);
            var browser = created = new BackgroundAgentBrowser(launched, profile, gatewayUri, options, hold, relay, artifacts);
            // New windows are decided at their first request. Note: routing "**/*" makes Playwright disable the browser's
            // HTTP cache for the context (every page is fetched fresh); agent sessions accept that.
            await launched.Context.RouteAsync("**/*", browser.GateAsync);
            await browser._runner.BeginAgentSessionAsync(launched.Context, launched.Main, artifacts, gatewayUri);
            await browser.EnsureRedirectFilterAsync(launched.Main);   // before the first navigation
            return browser;
        }
        catch
        {
            // 0.20.4: a browser object that was created but failed to start is retired too: the Studio's long-lived gateway
            // otherwise kept it (and its whole graph) subscribed, logging "route lost/available" into the panel for the session.
            if (created != null)
            {
                Interlocked.Exchange(ref created._disposed, 1);
                if (created._gateway != null) created._gateway.RouteChanged -= created.OnRouteChanged;
            }
            if (launched != null)
            {
                try { await launched.Context.CloseAsync().WaitAsync(TimeSpan.FromSeconds(15)); } catch (Exception) { }
                await launched.Session.DisposeAsync();
                launched.Job?.Dispose();
            }
            await relay.DisposeAsync();
            hold?.Dispose();
            if (!await DeleteProfileAsync(profile)) options.Log?.Invoke("Agent browser: WARNING: its temporary profile could not be deleted: " + profile.DirectoryPath);
            throw;
        }
    }

    /// <summary>
    /// Fail closed: the proxy must be an AutoWeaver gateway of THIS process (http://127.0.0.1:port, the shape API input
    /// requires, with a listener of this process on that port). Anything else is refused before a browser starts.
    /// The route itself is checked through the gateway object (<see cref="BackgroundAgentBrowserOptions.Gateway"/>).
    /// </summary>
    internal static Uri RequireGateway(string proxyServer)
    {
        const string NotStarted = " No browser was started (fail closed).";
        if (string.IsNullOrWhiteSpace(proxyServer)) throw new InvalidOperationException("The agent's background browser needs AutoWeaver's local network gateway, and none was given." + NotStarted);
        if (!Uri.TryCreate(proxyServer.Trim(), UriKind.Absolute, out var uri)) throw new InvalidOperationException("The agent's network gateway address is not valid." + NotStarted);
        var shown = uri.Scheme + "://" + uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port);   // never user info
        try { using var _ = new ApiValueProvider(uri); }
        catch (ArgumentException) { throw new InvalidOperationException($"The agent's background browser only uses AutoWeaver's own local gateway (http://127.0.0.1:port); {shown} was refused." + NotStarted); }
        if (!NetworkProbe.TcpConnections().Any(t => t.State == 2 /* LISTEN */ && t.Pid == Environment.ProcessId && t.Local.Port == uri.Port && IPAddress.IsLoopback(t.Local.Address)))
            throw new InvalidOperationException($"No AutoWeaver gateway of this process is listening at {shown}." + NotStarted);
        return uri;
    }

    // ---------------------------------------------------------------- the route

    /// <summary>True while the route is acceptable for actions (always, when the route requirement is off in a test).</summary>
    public bool RouteProtected => !_requireProtected || _gateway is { } g && BrowserProxyGateway.IsProtected(g.Mode);

    private void OnRouteChanged(BrowserProxyMode mode)
    {
        if (!_requireProtected || _disposed == 1) return;
        if (BrowserProxyGateway.IsProtected(mode)) { _routeLostReported = false; _log?.Invoke("Agent browser: the protected route is available again."); return; }
        if (_routeLostReported) return;
        _routeLostReported = true;
        _log?.Invoke("Agent browser: " + RouteLostMessage);
        try { _routeLost?.Invoke(RouteLostMessage); } catch (Exception) { }
    }

    private void RequireRoute()
    {
        if (_relayFailed) throw new InvalidOperationException(RelayFailedMessage);
        if (!RouteProtected) throw new InvalidOperationException(RouteLostMessage);
    }

    /// <summary>The relay could not listen again (its port was lost): every further action is refused, and the agent is told.</summary>
    private void OnRelayFailed()
    {
        if (_disposed == 1) return;
        _relayFailed = true;
        Notice(RelayFailedMessage);
    }

    // ---------------------------------------------------------------- pages

    private readonly HashSet<IPage> _watched = new();
    private int _adopting;

    private void Watch(Tab tab)
    {
        if (!WatchDownloads(tab.Page)) return;
        tab.Page.Close += (_, _) => OnClosed(tab);
        tab.Page.FrameNavigated += (_, frame) => OnCommitted(tab, frame);
        tab.Page.Crash += (_, _) => _log?.Invoke("Agent browser: the page stopped responding (its renderer ended).");
        _ = EnsureRedirectFilterAsync(tab.Page);
    }

    // ---------------------------------------------------------------- server redirects, decided before the hop is requested
    //
    // Playwright routing never sees the hops of a server redirect, and the relay sees only the website of an HTTPS
    // connection (it cannot tell a page from a script). So each page of the task has its own DevTools session that pauses
    // every DOCUMENT response (Fetch at the Response stage, documents only: Playwright's own routing pauses requests): a
    // 3xx with a Location is put to the task's policy as a redirect of the page (or of its frame) BEFORE the browser
    // requests the next address. Refused: the request is failed as "Aborted" (no error page; the page stays where it
    // was; nothing is sent to the new address). Allowed, or not a redirect: the response goes on untouched. A redirect
    // that cannot be checked is refused (fail closed). Frames in another process (cross-site frames) are their own
    // DevTools targets: their redirects are seen only when they arrive (the arrival check takes the frame back).

    private readonly ConcurrentDictionary<IPage, Task> _redirectFilters = new();

    /// <summary>The page's redirect filter, attached once (awaited, bounded, before the agent navigates or acts there).</summary>
    private async Task EnsureRedirectFilterAsync(IPage page)
    {
        var attach = _redirectFilters.GetOrAdd(page, AttachRedirectFilterAsync);
        try { await attach.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { /* logged by the attach itself */ }
    }

    private async Task AttachRedirectFilterAsync(IPage page)
    {
        try
        {
            var cdp = await _context.NewCDPSessionAsync(page);
            var mainFrame = "";
            try { if (await cdp.SendAsync("Page.getFrameTree") is { } tree) mainFrame = tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString() ?? ""; }
            catch (Exception ex) when (ex is PlaywrightException or KeyNotFoundException or InvalidOperationException) { }
            cdp.Event("Fetch.requestPaused").OnEvent += (_, paused) => { if (paused is { } e) _ = OnDocumentResponseAsync(cdp, page, mainFrame, e.Clone()); };
            await cdp.SendAsync("Fetch.enable", new Dictionary<string, object>
            {
                ["patterns"] = new object[] { new Dictionary<string, object> { ["urlPattern"] = "*", ["resourceType"] = "Document", ["requestStage"] = "Response" } },
            });
            Interlocked.Increment(ref _redirectFiltersAttached);
        }
        catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException or ObjectDisposedException)
        {
            if (!page.IsClosed) _log?.Invoke("Agent browser: WARNING: the redirect filter could not be attached to a page (" + ex.Message + "); its server redirects are checked when they arrive.");
        }
    }

    private int _redirectFiltersAttached;
    /// <summary>Checks: pages whose redirect filter is attached; redirects refused by it.</summary>
    internal int RedirectFiltersForChecks => Volatile.Read(ref _redirectFiltersAttached);
    internal int RedirectsRefusedForChecks => Volatile.Read(ref _redirectsRefused);
    private int _redirectsRefused;

    /// <summary>A paused document response: a redirect is decided now; everything else goes on untouched. Every pause is answered.</summary>
    private async Task OnDocumentResponseAsync(ICDPSession cdp, IPage page, string mainFrame, System.Text.Json.JsonElement e)
    {
        string? id = null;
        var refuse = false;
        try
        {
            id = e.GetProperty("requestId").GetString();
            var status = e.TryGetProperty("responseStatusCode", out var code) && code.ValueKind == JsonValueKind.Number ? code.GetInt32() : 0;
            if (status is 301 or 302 or 303 or 307 or 308 && _guard.Active && _disposed == 0)
            {
                try
                {
                    var location = e.TryGetProperty("responseHeaders", out var headers) && headers.ValueKind == JsonValueKind.Array
                        ? headers.EnumerateArray().Where(h => string.Equals(h.GetProperty("name").GetString(), "location", StringComparison.OrdinalIgnoreCase)).Select(h => h.GetProperty("value").GetString()).FirstOrDefault()
                        : null;
                    var from = e.GetProperty("request").GetProperty("url").GetString() ?? "";
                    if (location != null && Uri.TryCreate(from, UriKind.Absolute, out var origin) && Uri.TryCreate(origin, location, out var hop) && hop.Scheme is "http" or "https")
                    {
                        var main = mainFrame.Length == 0 || !e.TryGetProperty("frameId", out var frame) || frame.GetString() == mainFrame;
                        refuse = Refuse(hop, main ? AgentRequestKind.TopLevel : AgentRequestKind.Frame, AgentRequestInitiator.Page, true, "redirect filter", true,
                            AgentRequestGuard.SentNothing + (main ? "; the page stayed where it was" : "; the frame stayed as it was"), out _, origin.AbsoluteUri);
                        if (!refuse && main) { try { _allowedDocuments[page.MainFrame] = hop.AbsoluteUri; } catch (PlaywrightException) { } }
                    }
                }
                catch (Exception ex)
                {
                    refuse = true;   // a redirect that cannot be checked does not go on
                    _log?.Invoke("Agent browser: a server redirect could not be checked (" + ex.GetType().Name + "); it was stopped.");
                }
            }
        }
        catch (Exception ex) { _log?.Invoke("Agent browser: a document response could not be read (" + ex.GetType().Name + ")."); }
        if (id == null) return;
        if (refuse) Interlocked.Increment(ref _redirectsRefused);
        try
        {
            if (refuse) await cdp.SendAsync("Fetch.failRequest", new Dictionary<string, object> { ["requestId"] = id, ["errorReason"] = "Aborted" });
            else await cdp.SendAsync("Fetch.continueRequest", new Dictionary<string, object> { ["requestId"] = id });
        }
        catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException or ObjectDisposedException) { /* the page or its session is gone */ }
    }

    /// <summary>Download handling for a page (once per page, also for a popup not followed yet).</summary>
    private bool WatchDownloads(IPage page)
    {
        lock (_gate) if (!_watched.Add(page)) return false;
        page.Download += OnDownload;
        return true;
    }

    private void OnPage(object? sender, IPage page)
    {
        bool recent;
        lock (_gate)
        {
            if (_disposed == 1 || _adopting > 0 || _tabs.Any(t => ReferenceEquals(t.Page, page))) return;
            recent = _stepsRunning > 0 || Environment.TickCount64 - _lastStepEnded < 3000;
        }
        _popupRecent.TryAdd(page, recent);
        WatchDownloads(page);   // a popup that only downloads a file is handled by the download filter
        _ = EnsureRedirectFilterAsync(page);   // as early as possible: its own redirects are decided before they are followed
        var adoption = AdoptPopupAsync(page);
        lock (_gate) { _pendingPopups.RemoveAll(t => t.IsCompleted); _pendingPopups.Add(adoption); }
    }

    private readonly record struct PopupDecision(string? Refusal, string Url, bool Noticed = false);
    // A popup is decided once, at its first navigation request (before anything is sent), or after 3 s when it never navigates.
    private readonly ConcurrentDictionary<IPage, Task<PopupDecision>> _popupDecisions = new();
    private readonly ConcurrentDictionary<IPage, bool> _popupRecent = new();
    private readonly ConcurrentDictionary<IPage, bool> _popupClosed = new();
    // Decisions made at a new window's first request, before Playwright has a page for it (its frame does not exist yet).
    private readonly List<(long At, PopupDecision Decision)> _gateDecisions = new();

    /// <summary>The decision made at a window's first request for exactly this address (taken once); stale ones (over 10 s) are dropped.</summary>
    private PopupDecision? TakeGateDecision(string url)
    {
        lock (_gate)
        {
            _gateDecisions.RemoveAll(d => Environment.TickCount64 - d.At > 10000);
            var i = _gateDecisions.FindIndex(d => SameAddress(d.Decision.Url, url));
            if (i < 0) return null;
            var found = _gateDecisions[i].Decision; _gateDecisions.RemoveAt(i);
            return found;
        }
    }

    /// <summary>A refused decision no window has claimed yet (a window whose request was stopped never gets an address).</summary>
    private PopupDecision? TakeRefusedGateDecision()
    {
        lock (_gate)
        {
            _gateDecisions.RemoveAll(d => Environment.TickCount64 - d.At > 10000);
            var i = _gateDecisions.FindIndex(d => d.Decision.Refusal != null);
            if (i < 0) return null;
            var found = _gateDecisions[i].Decision; _gateDecisions.RemoveAt(i);
            return found;
        }
    }

    private static bool SameAddress(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y) ? x.AbsoluteUri == y.AbsoluteUri : a == b;

    private static string UrlOf(IPage page) { try { return page.Url; } catch (PlaywrightException) { return ""; } }

    /// <summary>
    /// Every navigation request of the context passes here. The task's own pages go on at once. A new window's FIRST
    /// request (its frame does not exist yet, so Playwright cannot name its page) waits for the decision: opened within
    /// 3 s of an agent action, and its address allowed by the task's website rules. A refused window's request is
    /// aborted, so nothing reaches its address; the agent is told, and the window is closed as soon as it appears.
    /// Which page opened it is checked once it exists (Playwright reports a popup only after its first navigation).
    /// </summary>
    private async Task GateAsync(IRoute route)
    {
        try
        {
            var request = route.Request;
            var guarded = _guard.Active && Uri.TryCreate(request.Url, UriKind.Absolute, out _);
            var target = guarded ? new Uri(request.Url) : null;
            if (!request.IsNavigationRequest)
            {
                // Scripts, styles, images, fetch/XHR, beacons: refused only when the policy says so (a blocked website).
                if (guarded && Refuse(target!, AgentRequestKind.Subresource, AgentRequestInitiator.Page, false, "request filter", true, AgentRequestGuard.SentNothing, out _))
                { await route.AbortAsync("blockedbyclient"); return; }
                await route.FallbackAsync(); return;
            }
            IPage? page = null; var firstOfNewWindow = false;
            try
            {
                var frame = request.Frame;
                if (frame.ParentFrame != null)
                {
                    // A frame's document. Refused: aborted ("aborted" shows no error page), nothing is sent.
                    if (guarded && _disposed == 0 && Refuse(target!, AgentRequestKind.Frame, AgentRequestInitiator.Page, false, "request filter", true, AgentRequestGuard.SentNothing + "; the frame stayed as it was", out _))
                    { await route.AbortAsync("aborted"); return; }
                    if (guarded) _allowedDocuments[frame] = request.Url;
                    await route.FallbackAsync(); return;
                }
                page = frame.Page;
            }
            catch (PlaywrightException) { firstOfNewWindow = true; }   // "the frame is not available yet": a new window's first request
            PopupDecision decision;
            if (firstOfNewWindow)
            {
                decision = DecidePopup(null, request.Url);
                if (decision.Refusal != null) { Notice(RefusalText(decision, aborted: true)); decision = decision with { Noticed = true }; }
                lock (_gate) { _gateDecisions.Add((Environment.TickCount64, decision)); if (_gateDecisions.Count > 20) _gateDecisions.RemoveAt(0); }
            }
            else
            {
                bool known;
                lock (_gate) known = page == null || _disposed == 1 || _adopting > 0 || _tabs.Any(t => ReferenceEquals(t.Page, page));
                if (known)
                {
                    // The task's own page. A navigation the policy refuses (a link, form, script or meta refresh of the
                    // page, or the agent's own) is aborted as "aborted": no error page, the page stays where it was, and
                    // nothing is sent. (A 204 answer also keeps the page, but Playwright then waits out the action's timeout.)
                    if (guarded && page != null && _disposed == 0)
                    {
                        var who = TakeAgentTarget(request.Url) ? AgentRequestInitiator.Agent : AgentRequestInitiator.Page;
                        if (Refuse(target!, AgentRequestKind.TopLevel, who, false, "request filter", true, AgentRequestGuard.PageStayed, out _))
                        { await route.AbortAsync("aborted"); return; }
                        try { _allowedDocuments[page.MainFrame] = request.Url; } catch (PlaywrightException) { }
                    }
                    await route.FallbackAsync(); return;
                }
                decision = await _popupDecisions.GetOrAdd(page!, p => Task.FromResult(DecidePopup(p, request.Url)));
            }
            if (decision.Refusal == null) await route.FallbackAsync();
            else await route.AbortAsync("blockedbyclient");
        }
        catch (Exception ex)
        {
            // Never leave a request waiting: anything unexpected lets it go on (a popup is still checked when it opens).
            _log?.Invoke("Agent browser: the window check could not run for a request (" + ex.GetType().Name + ").");
            try { await route.FallbackAsync(); } catch (Exception) { }
        }
    }

    private static string RefusalText(PopupDecision decision, bool aborted)
    {
        var host = Uri.TryCreate(decision.Url, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.Host : "an empty page";
        return $"The page opened a new window ({host}) that was not followed: {decision.Refusal}. " + (aborted ? "Its request was stopped before anything was sent, and the window is closed." : "It was closed.");
    }

    /// <summary>The decision for a new window's address: recent agent action, and the task's website rules.</summary>
    private PopupDecision DecidePopup(IPage? page, string url)
    {
        // The task's website policy first (its refusal is recorded; the agent is told with the window's notice).
        if (_guard.Active && Uri.TryCreate(url, UriKind.Absolute, out var wanted) && wanted.Scheme is "http" or "https")
        {
            var verdict = _guard.Decide(wanted, AgentRequestKind.Popup, AgentRequestInitiator.Page, false, SafeUrl(), out var request);
            if (!verdict.Allowed) { _guard.Record(request, verdict.Reason, "request filter", true, AgentRequestGuard.SentNothing + "; the window was not opened"); return new(verdict.Reason, url); }
        }
        var recent = false;
        if (page == null || !_popupRecent.TryGetValue(page, out recent)) lock (_gate) recent = _stepsRunning > 0 || Environment.TickCount64 - _lastStepEnded < 3000;
        if (!recent) return new("it was not opened in response to one of the agent's actions", url);
        if (Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https")
            return new(PopupPolicy != null ? PopupPolicy(address) : AgentPolicyEngine.Site(address.Host) == AgentPolicyEngine.Site(SafeHost(CurrentTab?.Page.Url ?? "")) ? null : "it opens another website", url);
        return new(url is "" or "about:blank" ? null : "its address is not a web page", url);
    }

    /// <summary>Closes a refused window (once) and tells the agent.</summary>
    private async Task ClosePopupAsync(IPage page, PopupDecision decision)
    {
        if (!_popupClosed.TryAdd(page, true)) return;
        try { await page.CloseAsync(new() { RunBeforeUnload = false }).WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
        if (!decision.Noticed) Notice(RefusalText(decision, aborted: false));
        _popupDecisions.TryRemove(page, out _); _popupRecent.TryRemove(page, out _);
    }

    /// <summary>
    /// A new window becomes the current page only when its first request was allowed (see <see cref="GateAsync"/>) and the
    /// page the agent works on opened it. Any other window is closed and the agent is told why.
    /// </summary>
    private async Task AdoptPopupAsync(IPage page)
    {
        // The decision for THIS window: one the gate made for its page, or the one made at its first request for the
        // address it now shows (matched by address, never by order: two windows may be reported in either order).
        PopupDecision? decision = null;
        var waited = Stopwatch.StartNew();
        while (waited.ElapsedMilliseconds < 5000 && !page.IsClosed)
        {
            if (_popupDecisions.TryGetValue(page, out var pending)) { decision = await pending; break; }
            var shown = UrlOf(page);
            if (shown is not ("" or "about:blank") && TakeGateDecision(shown) is { } matched) { decision = matched; break; }
            await Task.Delay(50);
        }
        if (decision == null)
        {
            var shown = UrlOf(page);
            // No decision for this address: a window whose request was stopped stays empty (or shows an error page) and
            // takes the refusal no window has claimed; any other window is decided again now, by the same rules.
            decision = Uri.TryCreate(shown, UriKind.Absolute, out var a) && a.Scheme is "http" or "https" ? DecidePopup(page, shown)
                : TakeRefusedGateDecision() ?? DecidePopup(page, shown);
        }
        var made = decision.Value;
        if (made.Refusal != null) { await ClosePopupAsync(page, made); return; }
        // Allowed: its page is followed once it has loaded (bounded), if the page the agent works on opened it.
        try { await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 10000 }); } catch (Exception ex) when (ex is System.TimeoutException or PlaywrightException) { }
        Tab? opener = null;
        try { if (await page.OpenerAsync().WaitAsync(TimeSpan.FromSeconds(5)) is { } o) lock (_gate) opener = _tabs.FirstOrDefault(t => ReferenceEquals(t.Page, o)); }
        catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException) { }
        if (opener == null || !ReferenceEquals(opener, CurrentTab)) { await ClosePopupAsync(page, made with { Refusal = "it was not opened by the page the agent is working on" }); return; }
        _popupDecisions.TryRemove(page, out _); _popupRecent.TryRemove(page, out _);
        var host = Uri.TryCreate(page.Url, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.Host : "an empty page";
        Tab tab;
        lock (_gate)
        {
            if (_disposed == 1 || page.IsClosed) return;
            tab = new Tab { Alias = "popup" + (++_popups), Page = page, Opener = opener };
            _tabs.Add(tab); _current = tab;
        }
        _runner.AddAgentPage(tab.Alias, page);
        Watch(tab);
        _log?.Invoke($"Agent browser: the page opened a new window ({host}); it is followed (Back closes it and returns to the page that opened it).");
    }

    private static string SafeHost(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "";

    /// <summary>
    /// A page (or frame) of the task arrived at an address the request filter did not allow itself: a server redirect
    /// (Playwright does not route redirect hops) or the browser's own history. When the policy refuses it, the browser had
    /// already requested it (a redirect to a BLOCKED website never gets this far: the relay refuses it), so the page is
    /// taken back at once and the agent told exactly that.
    /// </summary>
    private void OnCommitted(Tab tab, IFrame frame)
    {
        if (!_guard.Active || _disposed == 1) return;
        string url;
        try { url = frame.Url; } catch (PlaywrightException) { return; }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var arrived) || arrived.Scheme is not ("http" or "https")) return;
        var main = frame.ParentFrame == null;
        // The relay refused this address (nothing reached it; recorded then): the page shows the refusal, so it is left.
        if (_relayRefusedPages.TryRemove(arrived.GetLeftPart(UriPartial.Query), out var at) && Environment.TickCount64 - at < 30000) { _ = LeaveAsync(tab, frame, main); return; }
        if (_allowedDocuments.TryGetValue(frame, out var allowed) && Uri.TryCreate(allowed, UriKind.Absolute, out var a) && a.GetLeftPart(UriPartial.Query) == arrived.GetLeftPart(UriPartial.Query)) return;
        bool history; lock (_gate) history = _agentHistory;
        var effect = "the browser had already requested it (it followed the website's redirect by itself)" + (main ? "; the page was taken back" : "; the frame was emptied");
        // Asked from the address the page was allowed to load (the redirect's origin), not from where it arrived.
        if (!Refuse(arrived, main ? AgentRequestKind.TopLevel : AgentRequestKind.Frame, history ? AgentRequestInitiator.Agent : AgentRequestInitiator.Page, !history, "after the page arrived", false, effect, out _, allowed))
        { _allowedDocuments[frame] = url; return; }
        _ = LeaveAsync(tab, frame, main);
    }

    private async Task LeaveAsync(Tab tab, IFrame frame, bool main)
    {
        try
        {
            if (!main) { await frame.EvaluateAsync("() => location.replace('about:blank')").WaitAsync(TimeSpan.FromSeconds(5)); return; }
            if (await HistoryAsync(tab.Page) is { Index: > 0 }) await tab.Page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit, Timeout = 10000 });
            else await tab.Page.GotoAsync("about:blank", new() { Timeout = 10000 });
        }
        catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException) { _log?.Invoke("Agent browser: a refused page could not be left: " + ex.Message); }
    }

    /// <summary>Something the agent must know at its next observation (shown among the page's messages).</summary>
    private void Notice(string text)
    {
        lock (_gate) { if (_notices.Count < 10) _notices.Add("AutoWeaver: " + text); }
        _log?.Invoke("Agent browser: " + text);
    }

    /// <summary>A popup just opened is adopted (or closed) before the agent looks at or uses the page.</summary>
    private async Task SettlePopupsAsync()
    {
        Task[] pending;
        lock (_gate) pending = _pendingPopups.Where(t => !t.IsCompleted).ToArray();
        if (pending.Length == 0) return;
        try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(15)); } catch (Exception) { }
    }

    private void OnClosed(Tab tab)
    {
        lock (_gate)
        {
            if (!_tabs.Remove(tab)) return;
            if (ReferenceEquals(_current, tab)) _current = OpenOpener(tab) ?? _tabs.LastOrDefault(t => !t.Page.IsClosed);
        }
        _runner.RemoveAgentPage(tab.Alias);
    }

    private static Tab? OpenOpener(Tab tab) { var t = tab.Opener; while (t != null && t.Page.IsClosed) t = t.Opener; return t; }

    private Tab? CurrentTab
    {
        get
        {
            lock (_gate)
            {
                var t = _current;
                if (t != null && t.Page.IsClosed) t = OpenOpener(t);
                return t ?? _tabs.LastOrDefault(x => !x.Page.IsClosed);
            }
        }
    }

    private Tab RequireTab()
    {
        ObjectDisposedException.ThrowIf(_disposed == 1, this);
        if (_contextClosed) throw new InvalidOperationException("The agent's browser stopped (it crashed or was closed).");
        return CurrentTab ?? throw new InvalidOperationException("The agent's browser has no open page (it was closed or crashed).");
    }

    /// <summary>Runs one agent action: counted, so a popup it opens is recognised as the agent's.</summary>
    private async Task ActAsync(Func<Task> action)
    {
        RequireRoute();
        lock (_gate) _stepsRunning++;
        try { await action(); }
        finally { lock (_gate) { _stepsRunning--; _lastStepEnded = Environment.TickCount64; } }
    }

    // ---------------------------------------------------------------- IAiModeBrowser

    public string Engine => "background";
    public string CurrentUrl => CurrentTab?.Page.Url ?? "";
    public Uri? Gateway => RouteProtected ? _gatewayUri : null;
    public int OpenPages { get { lock (_gate) return _tabs.Count(t => !t.Page.IsClosed); } }

    public async Task<AiModeObservation> ObserveAsync(int version, IReadOnlyList<string> exclude, string screenshot, CancellationToken ct)
    {
        await SettlePopupsAsync();
        var tab = RequireTab(); var page = tab.Page;
        // A popup that was just followed may still show its initial empty document: wait for its own page first. Otherwise
        // the document only has to be parsed: Playwright's load events are not reliable after Back to a page restored
        // from the back-forward cache (waiting for them took the full timeout there).
        if (tab.Alias != "main" && page.Url == "about:blank")
            try { await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new() { Timeout = 10000 }).WaitAsync(ct); } catch (System.TimeoutException) { }
        await WaitForDocumentAsync(page, 10000, ct);
        var clock = Stopwatch.StartNew();
        var observe = "(a) => JSON.stringify((" + AiModeScripts.Observation + ")(a[0], a[1]))";
        var args = new object[] { "v" + version, exclude.ToArray() };
        string raw;
        try { raw = await page.EvaluateAsync<string>(observe, args).WaitAsync(ct); }
        catch (PlaywrightException ex) when (ex.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase))
        {
            // The page navigated while it was being read: read the new page once it has loaded.
            await WaitForDocumentAsync(page, 10000, ct);
            raw = await page.EvaluateAsync<string>(observe, args).WaitAsync(ct);
        }
        var observation = JsonSerializer.Deserialize<AiModeObservation>(raw) ?? new();
        observation.Version = version; observation.Url = page.Url; observation.Title = await page.TitleAsync();
        observation.ObserveMs = clock.Elapsed.TotalMilliseconds;
        lock (_gate) { observation.Messages.InsertRange(0, _notices); _notices.Clear(); _observed = AiModeScripts.Reresolvable(observation); }
        await page.EvaluateAsync(AiModeScripts.Watch);
        if (screenshot.Length > 0)
        {
            clock.Restart();
            observation.Screenshot = await ScreenshotAsync(screenshot, exclude, ct);
            observation.ScreenshotKind = screenshot; observation.ScreenshotMs = clock.Elapsed.TotalMilliseconds;
        }
        return observation;
    }

    /// <summary>A JPEG of the visible page ("view") or the whole page ("full", capped at 8,000 px), masked exactly as in the Studio.</summary>
    public async Task<byte[]?> ScreenshotAsync(string kind, IReadOnlyList<string> exclude, CancellationToken ct)
    {
        var page = RequireTab().Page;
        try
        {
            await page.EvaluateAsync(AiModeScripts.MaskOn, AiModeScripts.MaskRule(exclude));
            try
            {
                var options = new PageScreenshotOptions { Type = ScreenshotType.Jpeg, Quality = 70, Timeout = 10000, Scale = ScreenshotScale.Css };
                if (kind == "full")
                {
                    var size = await page.EvaluateAsync<double[]>("() => [document.documentElement.scrollWidth, document.documentElement.scrollHeight]");
                    options.FullPage = true;
                    if (size[1] > 8000) options.Clip = new Clip { X = 0, Y = 0, Width = (float)size[0], Height = 8000 };
                }
                ct.ThrowIfCancellationRequested();
                return await page.ScreenshotAsync(options).WaitAsync(ct);
            }
            finally { try { await page.EvaluateAsync(AiModeScripts.MaskOff); } catch (PlaywrightException) { } }
        }
        catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException) { return null; }
    }

    /// <summary>The last observation's page elements (key → role, name), for re-resolving a click on a re-rendered element.</summary>
    private Dictionary<string, (string Role, string Label)> _observed = new();

    public async Task RunStepAsync(WorkflowStep step, CancellationToken ct)
    {
        await SettlePopupsAsync();
        var tab = RequireTab();
        await EnsureRedirectFilterAsync(tab.Page);
        step.Context.Page = tab.Alias;
        Dictionary<string, (string Role, string Label)> observed; lock (_gate) observed = _observed;
        var key = AiModeScripts.KeyOf(step.Selector);
        // An approved or consequential click goes to the very control decided on, or nowhere (never a re-rendered copy).
        if (step.Kind == "click" && !AiModeScripts.MayReresolve(step) && key != null
            && !await tab.Page.EvaluateAsync<bool>("(s) => !!(" + AiModeScripts.Find + ")(s)", step.Selector))
            throw AiModeScripts.ApprovedControlReplaced();
        var seen = step.Kind == "click" && AiModeScripts.MayReresolve(step) && step.Context.Frames.Count == 0 && observed.TryGetValue(step.Selector, out var o) ? o : default((string Role, string Label)?);
        for (var attempt = 1; ; attempt++)
        {
            // The page re-rendered the element after it was observed: the click goes to the one element with the same role
            // and name, never to a guess (several, or one carrying another observed key: the click is not made).
            if (seen is { } s && key != null)
            {
                try
                {
                    var answer = await tab.Page.EvaluateAsync<JsonElement>(AiModeScripts.Spread(AiModeScripts.Reresolve), new object[] { step.Selector, s.Role, s.Label, key });
                    if (answer.TryGetProperty("status", out var status) && status.GetString() == "reresolved")
                    {
                        step.Selector = answer.GetProperty("selector").GetString()!;
                        Notice($"the page re-rendered “{s.Label}” before the click; the one element on the page with the same role and name was clicked instead.");
                    }
                }
                catch (PlaywrightException) { }
            }
            try { await ActAsync(() => _runner.ExecuteAgentStepAsync(step, ct)); return; }
            // Nothing at all was pressed and the element was re-rendered meanwhile: one more attempt is not a repeat.
            catch (ControlNotPressedException) when (attempt == 1 && seen != null && key != null && !ct.IsCancellationRequested) { }
        }
    }


    public async Task NavigateAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Only http(s) addresses can be opened in the agent's browser.");
        await SettlePopupsAsync();
        var tab = RequireTab();
        await EnsureRedirectFilterAsync(tab.Page);
        // The policy before anything else: a refused address is never requested.
        if (Refuse(uri, AgentRequestKind.TopLevel, AgentRequestInitiator.Agent, false, "before the navigation", true, AgentRequestGuard.SentNothing, out var refused))
            throw new InvalidOperationException($"{uri.Host} was not opened: {refused.TrimEnd('.')}. Nothing was sent to it.");
        var blockedBefore = _guard.Count;
        lock (_gate) _agentTarget = uri.AbsoluteUri;
        try { await ActAsync(() => _runner.ExecuteAgentStepAsync(Step("navigate", tab.Alias, url: uri.AbsoluteUri, timeout: 30000), ct)); }
        catch (Exception ex) when (ex is not OperationCanceledException && BlockedSince(blockedBefore) is { } blocked) { throw new InvalidOperationException(blocked, ex); }
        finally { lock (_gate) _agentTarget = null; }
        // As in the Studio (whose navigation completes at the load event): the page's frames have loaded too, bounded.
        try { await tab.Page.WaitForLoadStateAsync(LoadState.Load, new() { Timeout = 5000 }).WaitAsync(ct); } catch (System.TimeoutException) { }
        if (BlockedSince(blockedBefore) is { } stopped) throw new InvalidOperationException(stopped);
    }

    /// <summary>A page navigation stopped by the policy since <paramref name="count"/> blocked requests, in words (null: none).</summary>
    private string? BlockedSince(int count)
    {
        var page = _guard.List().Skip(count).LastOrDefault(b => b.Request.Kind == AgentRequestKind.TopLevel || b.Request.Kind == AgentRequestKind.Connection && b.Effect == TakenBack);
        if (page == null) return null;
        var text = AgentRequestGuard.Text(page);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    public async Task BackAsync(CancellationToken ct)
    {
        await SettlePopupsAsync();
        RequireRoute();
        var tab = RequireTab();
        if (await HistoryAsync(tab.Page) is { Index: <= 0 })
        {
            if (tab.Alias != "main" && OpenOpener(tab) is { } opener)
            {
                // A popup with no history of its own: Back closes it and the page that opened it is current again.
                await tab.Page.CloseAsync(new() { RunBeforeUnload = false });
                lock (_gate) { _tabs.Remove(tab); _current = opener; }
                _runner.RemoveAgentPage(tab.Alias);
                return;
            }
            throw new InvalidOperationException("There is no previous page in this browser session.");
        }
        // The browser's own history Back. Not the workflow executor's "back" step: after a Back to a page the browser
        // restores from its back-forward cache no load event fires, and that step then waits out its whole timeout
        // (15 s measured by --agent-browser-check). Here the new entry's commit is awaited, then its document.
        var before = tab.Page.Url;
        lock (_gate) _agentHistory = true;
        try
        {
            await ActAsync(async () =>
            {
                try { await tab.Page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit, Timeout = 15000 }).WaitAsync(ct); }
                catch (System.TimeoutException) { }
            });
        }
        finally { lock (_gate) _agentHistory = false; }
        if (tab.Page.Url == before) throw new InvalidOperationException("No previous page: the address did not change.");
        await WaitForDocumentAsync(tab.Page, 15000, ct);
    }

    /// <summary>Until the page's document has been parsed (readyState is not "loading"), bounded.</summary>
    private static async Task WaitForDocumentAsync(IPage page, int timeoutMs, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            try { if (await page.EvaluateAsync<string>("document.readyState") != "loading") return; }
            catch (PlaywrightException ex) when (!page.IsClosed && (ex.Message.Contains("context was destroyed", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("navigat", StringComparison.OrdinalIgnoreCase)))
            { /* the next document is being created; a crashed or closed page fails at once */ }
            await Task.Delay(50, ct);
        }
    }

    /// <summary>The previous history entry; for a popup without history, the page that opened it; "about:blank" when there is none.</summary>
    public async Task<string?> PreviousUrlAsync()
    {
        await SettlePopupsAsync();
        if (CurrentTab is not { } tab) return null;
        if (await HistoryAsync(tab.Page) is not { } history) return null;
        if (history.Index > 0 && history.Index - 1 < history.Urls.Length) return history.Urls[history.Index - 1];
        return tab.Alias != "main" && OpenOpener(tab) is { } opener ? opener.Page.Url : "about:blank";
    }

    private async Task<(int Index, string[] Urls)?> HistoryAsync(IPage page)
    {
        try
        {
            var cdp = await page.Context.NewCDPSessionAsync(page);
            try
            {
                if (await cdp.SendAsync("Page.getNavigationHistory") is not { } history) return null;
                return (history.GetProperty("currentIndex").GetInt32(), history.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("url").GetString() ?? "").ToArray());
            }
            finally { try { await cdp.DetachAsync(); } catch (PlaywrightException) { } }
        }
        catch (Exception ex) when (ex is PlaywrightException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    public async Task HighlightAsync(IReadOnlyList<string> keys, string label, int milliseconds) =>
        await RequireTab().Page.EvaluateAsync(AiModeScripts.Spread(AiModeScripts.HighlightScript), new object[] { keys.ToArray(), label, milliseconds });

    public async Task ScrollAsync(string? key, int direction)
    {
        var page = RequireTab().Page;
        if (key != null) await page.EvaluateAsync(AiModeScripts.ScrollTo, key);
        else await page.EvaluateAsync(AiModeScripts.ScrollBy, direction);
    }

    /// <summary>The key still names exactly the element observed, whose label (stored and computed now) is unchanged.</summary>
    public async Task<bool> ElementMatchesAsync(AiModeElement element)
    {
        var labels = await RequireTab().Page.EvaluateAsync<string[]?>(AiModeScripts.LabelOf, element.Key);
        return labels is [var stored, var live] && stored == element.Label && live == element.Label;
    }

    /// <summary>Nobody can use a headless background page: the person never takes over here.</summary>
    public Task<bool> UserActedAsync() => Task.FromResult(false);

    public Task SetActingAsync(bool acting) => Task.CompletedTask;

    /// <summary>Sets the file on the file input at (or inside / labelled by) the element, without a file dialog (SetInputFiles).</summary>
    public async Task<string?> SetFileAsync(AiModeElement element, string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return "The file does not exist.";
        await SettlePopupsAsync();
        if (!RouteProtected) return RouteLostMessage;
        var tab = RequireTab();
        var token = Guid.NewGuid().ToString("N")[..12];
        if (!await tab.Page.EvaluateAsync<bool>(AiModeScripts.Spread(AiModeScripts.MarkFileInputScript), new object[] { element.Key, token })) return "No file input was found at that control.";
        var step = Step("upload", tab.Alias, selector: $"[data-aw-ai-file=\"{token}\"]", value: Path.GetFullPath(path));
        step.Context.Frames = element.FrameChain.ToList();
        try { await ActAsync(() => _runner.ExecuteAgentStepAsync(step, ct)); return null; }
        catch (Exception ex) when (ex is InvalidOperationException or PlaywrightException or System.TimeoutException) { return "The file could not be set: " + ex.Message; }
    }

    private static WorkflowStep Step(string kind, string page, string selector = "", string value = "", string url = "", int timeout = 8000)
    {
        var step = new WorkflowStep { Kind = kind, Label = "AI Mode", Selector = selector, Value = value, Url = url, TimeoutMs = timeout, DelayMs = 0 };
        step.Context.Page = page;
        return step;
    }

    // ---------------------------------------------------------------- downloads

    public IDisposable CaptureDownloads(string folder, Action<string> saved) => CaptureDownloads(folder, _ => null, saved, (_, _) => { });

    /// <summary>
    /// Filtered downloads. The filter sees the name and address first: a refused download is cancelled and its temporary
    /// file deleted. While it streams, the filter is asked again with the size (the server's when it sent one, else the
    /// bytes received so far) and the download is cancelled as soon as it refuses. An admitted download finishes in the
    /// browser's own temporary folder (Playwright's, removed with the browser), is checked once more with its real size,
    /// and only then copied into <paramref name="folder"/>. Without a capture, every download is cancelled.
    /// </summary>
    public IDisposable CaptureDownloads(string folder, Func<AiModeDownload, string?> admit, Action<string> saved, Action<AiModeDownload, string> refused)
    {
        Directory.CreateDirectory(folder);
        var capture = new DownloadCapture(Path.GetFullPath(folder), admit, saved, refused);
        lock (_gate) _capture = capture;
        return new Unsubscribe(() => { lock (_gate) if (ReferenceEquals(_capture, capture)) _capture = null; });
    }

    // Downloads in progress (by url and name) and those refused while streaming.
    private readonly ConcurrentDictionary<string, IDownload> _liveDownloads = new();
    private readonly ConcurrentDictionary<string, string> _refusedWhileStreaming = new();
    private static string DownloadKey(string url, string name) => url + "|" + name;
    private int _partialPathWarned;

    /// <summary>
    /// Where the browser writes a download while it streams: Playwright's artifact file, read through INTERNAL members
    /// (reflection; not part of Playwright's public API).
    /// <para>Known limitations (review F6):</para>
    /// <list type="bullet">
    /// <item>a Playwright/Patchright update can rename those members: the streaming size check is then unavailable and
    /// the size is checked only when the download has completed (a WARNING is logged once per browser, never silent);</item>
    /// <item>Patchright fetches a navigation's whole response before announcing a download whenever init scripts are
    /// installed; agent sessions therefore attach the observer without its init script. Should an init script ever be
    /// added to an agent session, downloads started by a navigation could no longer be cancelled mid-stream (they would
    /// still be refused before anything reaches the task folder). --agent-browser-check fails if that happens.</item>
    /// </list>
    /// </summary>
    private static string? PartialPath(IDownload download)
    {
        try
        {
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            var artifact = download.GetType().GetField("_artifact", any)?.GetValue(download);
            if (artifact?.GetType().GetProperty("AbsolutePath", any)?.GetValue(artifact) is string direct && direct.Length > 0) return direct;
            for (var type = artifact?.GetType(); type != null; type = type.BaseType)
                foreach (var field in type.GetFields(any | System.Reflection.BindingFlags.DeclaredOnly))
                    if (field.GetValue(artifact) is { } value && value.GetType().GetProperty("AbsolutePath", any)?.GetValue(value) is string path && path.Length > 0) return path;
        }
        catch (Exception ex) when (ex is System.Reflection.TargetInvocationException or FieldAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }

    /// <summary>While a download streams: its size so far is put to the filter every 100 ms; refused = cancelled at once.</summary>
    private async Task WatchStreamingAsync(IDownload download, DownloadCapture capture, AiModeDownload offered, string key, CancellationToken ct)
    {
        if (PartialPath(download) is not { } path)
        {
            if (Interlocked.Exchange(ref _partialPathWarned, 1) == 0) _log?.Invoke("Agent browser: WARNING: the partial download file could not be located (internal Playwright members changed): download sizes are checked only when a download completes, not while it streams.");
            return;
        }
        try
        {
            while (!ct.IsCancellationRequested)
            {
                long size = 0;
                foreach (var candidate in new[] { path, path + ".crdownload" }) { try { var info = new FileInfo(candidate); if (info.Exists) size = Math.Max(size, info.Length); } catch (IOException) { } }
                if (size > 0 && capture.Admit(offered with { Bytes = size }) is { } reason && _refusedWhileStreaming.TryAdd(key, reason))
                {
                    capture.Refused(offered with { Bytes = size }, reason);
                    await DiscardAsync(download);
                    return;
                }
                await Task.Delay(100, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async void OnDownload(object? sender, IDownload download)
    {
        DownloadCapture? capture;
        lock (_gate) capture = _disposed == 1 ? null : _capture;
        var name = DataArchive.SafeFileName(download.SuggestedFilename).Trim();
        if (name.Length == 0) name = "download";
        var key = DownloadKey(download.Url, DataArchive.SafeFileName(download.SuggestedFilename).Trim());
        try
        {
            // The task's website policy (asked when the download starts: the server has answered by then; a download from a
            // blocked website is normally stopped before its request by the request filter or the relay).
            if (_guard.Active && Uri.TryCreate(download.Url, UriKind.Absolute, out var source)
                && Refuse(source, AgentRequestKind.Download, AgentRequestInitiator.Page, false, "download filter", false, "the website had already answered; the download was cancelled and nothing was saved", out var notAllowed))
            {
                await DiscardAsync(download);
                capture?.Refused(new AiModeDownload(name, download.Url, null), notAllowed);
                return;
            }
            if (capture == null)
            {
                await DiscardAsync(download);
                _log?.Invoke("Agent browser: a download was refused (downloads are not enabled for this task).");
                return;
            }
            var offered = new AiModeDownload(name, download.Url, null);
            if (capture.Admit(offered) is { } reason)
            {
                _refusedWhileStreaming.TryAdd(key, reason);
                await DiscardAsync(download);
                capture.Refused(offered, reason); return;
            }
            _liveDownloads[key] = download;
            string? temporary;
            using (var streaming = new CancellationTokenSource())
            {
                var watch = WatchStreamingAsync(download, capture, offered, key, streaming.Token);
                try { temporary = await download.PathAsync(); }   // waits until the browser has finished (or cancelled) the download
                finally { streaming.Cancel(); try { await watch; } catch (Exception) { } }
            }
            if (_refusedWhileStreaming.ContainsKey(key)) { await DiscardAsync(download); return; }   // cancelled while streaming: reported already
            if (await download.FailureAsync() is not null || !File.Exists(temporary))
            {
                await DiscardAsync(download);
                capture.Refused(offered, "the download did not complete"); return;
            }
            var sized = offered with { Bytes = new FileInfo(temporary).Length };
            if (capture.Admit(sized) is { } late)
            {
                await DiscardAsync(download);
                capture.Refused(sized, late); return;
            }
            var target = BrowserAutomation.AiModeBrowser.ReserveUniquePath(capture.Folder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{name}");
            await download.SaveAsAsync(target);
            await DiscardAsync(download);
            DataArchive.MarkFromInternet(target, download.Url);
            capture.Saved(target);
        }
        catch (Exception ex) when (_refusedWhileStreaming.ContainsKey(key)) { _ = ex; await DiscardAsync(download); }   // cancelled while streaming: reported already
        catch (Exception ex) { _log?.Invoke("Agent browser: a download could not be handled: " + ex.Message); await DiscardAsync(download); }
        finally { _liveDownloads.TryRemove(key, out _); }
    }

    /// <summary>Cancels a download and deletes whatever the browser wrote of it (a cancelled download reports "canceled": expected).</summary>
    private async Task DiscardAsync(IDownload download)
    {
        try { await download.CancelAsync(); } catch (PlaywrightException) { }
        try { await download.DeleteAsync(); }
        catch (PlaywrightException ex) when (ex.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase)) { /* cancelled before anything was kept */ }
        catch (Exception ex) when (ex is PlaywrightException or IOException) { _log?.Invoke($"Agent browser: WARNING: a refused download's temporary file could not be deleted ({download.SuggestedFilename}): {ex.Message}"); }
    }

    private sealed class Unsubscribe(Action action) : IDisposable { public void Dispose() => action(); }

    // ---------------------------------------------------------------- recovery and shutdown

    /// <summary>
    /// After a crashed or closed page: a new page in the same browser session (same profile, same gateway) becomes the
    /// main page, the others are closed, and <paramref name="url"/> is opened with a plain GET. False when the browser
    /// itself is gone, or while the protected route is lost.
    /// </summary>
    public async Task<bool> RecoverAsync(string url, CancellationToken ct)
    {
        if (_disposed == 1 || !RouteProtected || _relayFailed) return false;
        if (_contextClosed) return await RelaunchAsync(url, ct);
        IPage fresh;
        lock (_gate) _adopting++;   // this page is the task's own, not a popup of the page
        try { fresh = await _context.NewPageAsync().WaitAsync(TimeSpan.FromSeconds(20), ct); }
        catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException) { return false; }
        finally { lock (_gate) _adopting--; }
        var main = new Tab { Alias = "main", Page = fresh };
        Tab[] old;
        lock (_gate) { old = _tabs.Where(t => !ReferenceEquals(t.Page, fresh)).ToArray(); _tabs.Clear(); _tabs.Add(main); _current = main; }
        _runner.ReplaceAgentMainPage(fresh);
        Watch(main);
        // The crashed or stale pages are closed in the background (a crashed page can be slow to close); bounded.
        foreach (var tab in old) _ = tab.Page.CloseAsync(new() { RunBeforeUnload = false }).WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _log?.Invoke("Agent browser: a new page was opened in the same browser session after the page stopped responding.");
        try { if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") await NavigateAsync(url, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log?.Invoke("Agent browser: the page did not load after recovery: " + ex.Message); }
        try { await fresh.EvaluateAsync<string>("document.readyState"); return !fresh.IsClosed && !_contextClosed; }
        catch (PlaywrightException) { return false; }
    }

    /// <summary>
    /// The browser itself stopped (crashed, or its process was ended): it is started again, on the same temporary profile
    /// (the task's cookies and sign-ins stay), the same relay and the same held route, with the same checks as the first
    /// start; then <paramref name="url"/> is opened with a plain GET. The runtime decides what happens to the action that
    /// was in progress (an uncertain consequential action is never repeated by itself). At most 3 times per task; false
    /// when it cannot be started.
    /// </summary>
    private async Task<bool> RelaunchAsync(string url, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _relaunches) > 3) { _log?.Invoke("Agent browser: the browser stopped again; it was started again 3 times in this task, so it is not started again."); return false; }
        _log?.Invoke("Agent browser: the browser itself stopped; it is started again (same temporary profile, same protected route).");
        var oldSession = _session; var oldContext = _context; var oldJob = _job;
        lock (_gate) _adopting++;
        try
        {
            try { oldContext.Page -= OnPage; } catch (Exception) { }
            try { await _runner.EndAgentSessionAsync(); } catch (Exception) { }
            try { await oldContext.CloseAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
            try { await oldSession.DisposeAsync(); } catch (Exception) { }
            oldJob?.Dispose();   // whatever is left of the stopped browser ends with its job
            var launched = await LaunchAsync(_profile, _relay, _options, ct);
            Tab main;
            lock (_gate)
            {
                _session = launched.Session; _context = launched.Context; _job = launched.Job; _driverPid = launched.DriverPid;
                _tabs.Clear(); _watched.Clear(); _redirectFilters.Clear(); _allowedDocuments.Clear();
                main = new Tab { Alias = "main", Page = launched.Main };
                _tabs.Add(main); _current = main;
                _contextClosed = false;
            }
            Attach(launched.Context);
            Watch(main);
            await launched.Context.RouteAsync("**/*", GateAsync);
            await _runner.BeginAgentSessionAsync(launched.Context, launched.Main, _artifacts, _gatewayUri);
            await EnsureRedirectFilterAsync(launched.Main);
            RelaunchesForChecks++;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log?.Invoke("Agent browser: the browser could not be started again: " + ex.Message); return false; }
        finally { lock (_gate) _adopting--; }
        try { if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") await NavigateAsync(url, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log?.Invoke("Agent browser: the page did not load after the browser was started again: " + ex.Message); }
        try { await RequireTab().Page.EvaluateAsync<string>("document.readyState"); return !_contextClosed; }
        catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException) { return false; }
    }

    /// <summary>Checks: times the browser itself was started again in this task.</summary>
    internal int RelaunchesForChecks { get; private set; }

    /// <summary>Checks only: ends the browser's own process (as a crash would) and waits until Playwright reports it gone.</summary>
    internal async Task KillBrowserForChecksAsync()
    {
        var driver = _driverPid;
        foreach (var p in BrowserProcessesForChecks().Where(p => p.Parent == driver))
        {
            try { using var process = Process.GetProcessById(p.Id); process.Kill(entireProcessTree: true); } catch (Exception) { }
        }
        var clock = Stopwatch.StartNew();
        while (!_contextClosed && clock.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(100);
        if (!_contextClosed) throw new InvalidOperationException("The browser did not stop.");
    }

    // ---------------------------------------------------------------- pages (tabs)

    public async Task<IReadOnlyList<AgentTabInfo>> TabsAsync()
    {
        await SettlePopupsAsync();
        Tab[] tabs; Tab? current;
        lock (_gate) { tabs = _tabs.Where(t => !t.Page.IsClosed).ToArray(); }
        current = CurrentTab;
        var list = new List<AgentTabInfo>();
        foreach (var t in tabs)
        {
            string title; try { title = await t.Page.TitleAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { title = ""; }
            list.Add(new(t.Alias, UrlOf(t.Page), title, ReferenceEquals(t, current), t.Opener?.Alias ?? ""));
        }
        return list;
    }

    public async Task SwitchTabAsync(string id, CancellationToken ct)
    {
        await SettlePopupsAsync();
        RequireRoute();
        Tab? tab; lock (_gate) tab = _tabs.FirstOrDefault(t => t.Alias == id && !t.Page.IsClosed);
        if (tab == null) throw new InvalidOperationException($"There is no open page '{id}'.");
        // The page is already loaded (nothing is requested by switching), but it is never used when its website is now
        // refused (a hold, a narrowed website list or a block set after it was opened).
        if (Uri.TryCreate(UrlOf(tab.Page), UriKind.Absolute, out var shown) && shown.Scheme is "http" or "https"
            && _guard.Decide(shown, AgentRequestKind.TopLevel, AgentRequestInitiator.Page, false, SafeUrl(), out _) is { Allowed: false } verdict)
            throw new InvalidOperationException($"The page '{id}' ({shown.Host}) is not used: {verdict.Reason.TrimEnd('.')}.");
        lock (_gate) _current = tab;
        try { await tab.Page.BringToFrontAsync().WaitAsync(TimeSpan.FromSeconds(5), ct); } catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException) { }
    }

    public async Task CloseTabAsync(string id, CancellationToken ct)
    {
        await SettlePopupsAsync();
        if (id == "main") throw new InvalidOperationException("The task's first page stays open (close the other pages, or go Back).");
        Tab? tab; lock (_gate) tab = _tabs.FirstOrDefault(t => t.Alias == id && !t.Page.IsClosed);
        if (tab == null) throw new InvalidOperationException($"There is no open page '{id}'.");
        try { await tab.Page.CloseAsync(new() { RunBeforeUnload = false }).WaitAsync(TimeSpan.FromSeconds(10), ct); } catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException) { }
        OnClosed(tab);
    }

    /// <summary>Checks only: ends the current page's renderer (DevTools Page.crash) and waits until Playwright reports it.</summary>
    internal async Task CrashPageForChecksAsync()
    {
        var page = RequireTab().Page;
        var crashed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Crash += (_, _) => crashed.TrySetResult();
        var cdp = await _context.NewCDPSessionAsync(page);
        _ = cdp.SendAsync("Page.crash").ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        await crashed.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    /// <summary>Checks only: the Playwright driver this browser started (its process tree holds the browser's processes).</summary>
    internal int? DriverProcessIdForChecks => _driverPid;

    /// <summary>Checks only: the processes this browser started (driver descendants: the browser and its helpers).</summary>
    internal IReadOnlyList<NetworkProbe.Proc> BrowserProcessesForChecks() => _driverPid is { } driver ? NetworkProbe.Descendants(driver) : [];

    /// <summary>Checks only: the process is in this browser's kill-on-close job.</summary>
    internal bool InJobForChecks(int pid) => _job?.Contains(pid) == true;

    /// <summary>Checks only: what Windows does when AutoWeaver ends: the job handle closes, and every process in it ends.</summary>
    internal void CloseJobForChecks() => _job?.Dispose();

    /// <summary>Checks only: the temporary profile folder (deleted by <see cref="DisposeAsync"/>).</summary>
    internal string ProfileDirectoryForChecks => _profile.DirectoryPath;

    /// <summary>Closes every page and the browser, ends the driver and deletes the temporary profile.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        lock (_gate) _capture = null;
        if (_gateway != null) _gateway.RouteChanged -= OnRouteChanged;
        // This browser's own processes (the driver and its descendants, identified by PID and start time), noted now so
        // that none can outlive the task, even when one does not exit with the browser.
        var own = new List<(int Id, long? Created)>();
        try
        {
            if (_driverPid is { } driver) own.Add((driver, NetworkProbe.CreationTime(driver)));
            foreach (var p in BrowserProcessesForChecks()) own.Add((p.Id, NetworkProbe.CreationTime(p.Id)));
        }
        catch (Exception) { }
        try { _context.Page -= OnPage; } catch (Exception) { }
        try { await _runner.EndAgentSessionAsync(); } catch (Exception) { }
        try { await _context.CloseAsync().WaitAsync(TimeSpan.FromSeconds(20)); } catch (Exception) { }
        await _session.DisposeAsync();   // bounded; a driver that does not exit is ended with its own process tree
        await _relay.DisposeAsync();
        bool Alive((int Id, long? Created) p) => IsRunning(p.Id, p.Created);
        var clock = Stopwatch.StartNew();
        while (own.Any(Alive) && clock.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(100);
        ProcessesEndedForChecks = own.Count(Alive);
        _job?.Dispose();   // ends whatever is still in the job
        foreach (var p in own.Where(Alive))
        {
            try { using var process = Process.GetProcessById(p.Id); process.Kill(); }
            catch (Exception ex) { _log?.Invoke($"Agent browser: process {p.Id} could not be ended: {ex.GetType().Name} {ex.Message}"); }
        }
        if (ProcessesEndedForChecks > 0) _log?.Invoke($"Agent browser: {ProcessesEndedForChecks} of its processes had not exited 5 s after closing and were ended.");
        _routeHold?.Dispose();
        if (!await DeleteProfileAsync(_profile)) _log?.Invoke("Agent browser: WARNING: its temporary profile could not be deleted: " + _profile.DirectoryPath);
    }

    /// <summary>
    /// The process with this id is the one that started at <paramref name="created"/> and has not exited (an exited
    /// process whose handle someone still holds keeps its id and start time, so both are checked).
    /// </summary>
    internal static bool IsRunning(int id, long? created)
    {
        if (created == null) return false;
        try { using var process = Process.GetProcessById(id); return !process.HasExited && NetworkProbe.CreationTime(id) == created; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>Checks: processes of this browser that had to be ended after closing (0 when the browser exited by itself).</summary>
    internal int ProcessesEndedForChecks { get; private set; }

    /// <summary>The browser may hold profile files for a moment after it exits: retried for up to 10 s. False when it could not be deleted.</summary>
    private static async Task<bool> DeleteProfileAsync(TemporaryBrowserProfile profile)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            try { profile.Dispose(); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(250); }
        }
        return !Directory.Exists(profile.DirectoryPath);
    }
}

/// <summary>
/// The agent browsers' proxy (Background: one per task; Studio: one per Studio session, refusing only while an Agent task
/// has a website policy): a loopback relay in front of AutoWeaver's gateway that refuses a connection to a website the
/// task's policy blocks, before anything is sent there. It sees EVERY connection the browser makes (loopback included: the
/// browser has no proxy bypass), which the request filters cannot: each hop of a server redirect, WebSockets, and anything
/// a worker or the browser itself requests. For HTTPS it sees the website only (CONNECT host:port). Everything else goes to
/// the gateway, and only there: the gateway keeps the route (VPN tunnel or proxy, held for the task) and its fail-closed
/// rules.
/// <list type="bullet">
/// <item>One request per plain-HTTP connection (review R3): the request checked is the only one forwarded, sent with
/// "Connection: close", its body copied by its own framing (Content-Length or chunked) and nothing after it; the browser
/// sends any further request on a new connection, which is checked again. CONNECT tunnels and WebSocket upgrades stay
/// duplex (one website each).</item>
/// <item>It keeps accepting (review R1): an error of one connection never stops it; a listener that fails is opened again
/// on the same port, so the browser's proxy address stays valid; only when that is impossible is <see cref="Failed"/>
/// raised (the owner then replaces it).</item>
/// <item>Above <see cref="MaxConnections"/> it answers 503 (review R4); <see cref="SelfTestAsync"/> proves the path to
/// the gateway when it is created (review R5).</item>
/// </list>
/// </summary>
internal sealed class AgentPolicyRelay : IAsyncDisposable
{
    public const int MaxConnections = 512;
    private const int MaxHeader = 65536, MaxLine = 8192;
    private const string OwnAnswer = "X-AutoWeaver-Relay: 1";
    private readonly object _gate = new();
    private TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly int _gatewayPort, _port;
    private readonly Func<Uri, bool, string?> _refusal;
    private readonly string _testToken = Guid.NewGuid().ToString("N");
    private readonly Task _accept;
    private int _open, _refused, _restarts, _busy;
    /// <summary>The relay's own address (the browser's proxy).</summary>
    public string Server => "http://127.0.0.1:" + _port;
    public int Port => _port;
    /// <summary>Checks: connections refused by the policy so far; listener restarts on the same port; 503 answers when full.</summary>
    public int Refused => Volatile.Read(ref _refused);
    public int Restarts => Volatile.Read(ref _restarts);
    public int Busy => Volatile.Read(ref _busy);
    /// <summary>True until the listener has failed for good (then <see cref="Failed"/> was raised once).</summary>
    public bool Alive { get; private set; } = true;
    /// <summary>Raised once, on a thread-pool thread, when the listener failed and could not be opened again on its port.</summary>
    public event Action<string>? Failed;
    /// <summary>Raised (thread pool) for each recovery or failure, in words.</summary>
    public event Action<string>? Log;

    /// <param name="refusal">For a target (and whether it is a page navigation): the reason it is refused, or null.</param>
    public AgentPolicyRelay(int gatewayPort, Func<Uri, bool, string?> refusal)
    {
        _gatewayPort = gatewayPort; _refusal = refusal;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        var errors = 0;
        while (!_stop.IsCancellationRequested)
        {
            TcpListener listener; lock (_gate) listener = _listener;
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); errors = 0; }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // One connection that went away before it was accepted: keep accepting. Anything else (the listener closed
                // or broken, or errors that keep coming): the listener is opened again on the same port.
                if (ex is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.TimedOut or SocketError.NoBufferSpaceAvailable } && ++errors < 50)
                { try { await Task.Delay(Math.Min(errors * 20, 500), _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; } continue; }
                if (await ReopenAsync(ex).ConfigureAwait(false)) { errors = 0; continue; }
                Alive = false;
                var reason = $"its listener on 127.0.0.1:{_port} failed ({ex.GetType().Name}: {ex.Message}) and could not be opened again";
                try { Log?.Invoke("Browser connection relay: " + reason + "."); } catch (Exception) { }
                try { Failed?.Invoke(reason); } catch (Exception) { }
                return;
            }
            if (Interlocked.Increment(ref _open) > MaxConnections)
            {
                Interlocked.Decrement(ref _open); Interlocked.Increment(ref _busy);
                _ = BusyAsync(client);
                continue;
            }
            _ = HandleAsync(client);
        }
    }

    /// <summary>The listener again on the same port (the browser keeps its proxy address); tried for up to 3 s.</summary>
    private async Task<bool> ReopenAsync(Exception cause)
    {
        if (_noReopenForChecks) return false;
        for (var attempt = 0; attempt < 15 && !_stop.IsCancellationRequested; attempt++)
        {
            try
            {
                var fresh = new TcpListener(IPAddress.Loopback, _port);
                fresh.Start();
                TcpListener old; lock (_gate) { old = _listener; _listener = fresh; }
                try { old.Stop(); } catch (Exception) { }
                Interlocked.Increment(ref _restarts);
                try { Log?.Invoke($"Browser connection relay: its listener failed ({cause.GetType().Name}: {cause.Message}); it was opened again on the same address, so browsing goes on."); } catch (Exception) { }
                return true;
            }
            catch (SocketException) { try { await Task.Delay(200, _stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return false; } }
        }
        return false;
    }

    private async Task BusyAsync(TcpClient client)
    {
        using (client) { try { await RespondAsync(client.GetStream(), 503, "Too many connections through AutoWeaver's browser relay; try again."); } catch (Exception) { } }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                var down = client.GetStream();
                var buffer = new byte[MaxHeader];
                int used = 0, end = -1;
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    timeout.CancelAfter(15000);
                    while (end < 0 && used < buffer.Length)
                    {
                        var n = await down.ReadAsync(buffer.AsMemory(used), timeout.Token).ConfigureAwait(false);
                        if (n == 0) return;
                        var from = Math.Max(0, used - 3); used += n;
                        for (var i = from; i <= used - 4; i++)
                            if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10) { end = i; break; }
                    }
                }
                if (end < 0) { await RespondAsync(down, 431, "Request headers too large."); return; }
                var lines = Encoding.Latin1.GetString(buffer, 0, end).Split("\r\n");
                var start = lines[0].Split(' ');
                var connect = start.Length == 3 && start[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase);
                Uri? target = null;
                if (start.Length == 3)
                {
                    if (connect) Uri.TryCreate("https://" + start[1] + "/", UriKind.Absolute, out target);
                    else if (Uri.TryCreate(start[1], UriKind.Absolute, out var absolute) && absolute.Scheme == "http") target = absolute;
                }
                if (target == null || target.Host.Length == 0) { await RespondAsync(down, 400, "An absolute HTTP address or CONNECT is required."); return; }
                if (target.IsLoopback && target.Port == _port) { await RespondAsync(down, 400, "A proxy cannot target itself."); return; }
                List<string> Headers(string name) => lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p[1].Trim()).ToList();
                string Header(string name) => Headers(name).FirstOrDefault() ?? "";
                var selfTest = connect && Header("X-AutoWeaver-Relay-Test") == _testToken;
                // A page navigation (plain HTTP shows it: Sec-Fetch-Mode: navigate, or a request for an HTML document).
                var navigate = !connect && (Header("Sec-Fetch-Mode").Equals("navigate", StringComparison.OrdinalIgnoreCase) || Header("Sec-Fetch-Mode").Length == 0 && Header("Accept").StartsWith("text/html", StringComparison.OrdinalIgnoreCase));
                string? refusal = null;
                if (!selfTest)
                {
                    try { refusal = _refusal(target, navigate); }
                    catch (Exception ex) { refusal = "the task's website rules could not be checked (" + ex.GetType().Name + ")"; }
                }
                if (refusal != null)
                {
                    Interlocked.Increment(ref _refused);
                    await RespondAsync(down, 403, "Blocked by AutoWeaver: " + refusal);
                    return;
                }
                var upgrade = !connect && Headers("Upgrade").Any(v => v.Equals("websocket", StringComparison.OrdinalIgnoreCase));
                // Plain HTTP: exactly one request, by its own framing (anything after it is never forwarded).
                long length = 0; var chunked = false;
                if (!connect && !upgrade)
                {
                    var lengths = Headers("Content-Length"); var encodings = Headers("Transfer-Encoding");
                    if (lengths.Count > 1 || encodings.Count > 1 || lengths.Count == 1 && encodings.Count == 1
                        || lengths.Count == 1 && (!long.TryParse(lengths[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out length) || length < 0)
                        || encodings.Count == 1 && !encodings[0].Equals("chunked", StringComparison.OrdinalIgnoreCase))
                    { await RespondAsync(down, 400, "Ambiguous request framing."); return; }
                    chunked = encodings.Count == 1;
                }
                using var up = new TcpClient { NoDelay = true };
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                {
                    timeout.CancelAfter(10000);
                    await up.ConnectAsync(IPAddress.Loopback, _gatewayPort, timeout.Token).ConfigureAwait(false);
                }
                var upstream = up.GetStream();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                if (connect || upgrade)
                {
                    await upstream.WriteAsync(buffer.AsMemory(0, used), _stop.Token).ConfigureAwait(false);
                    var outward = down.CopyToAsync(upstream, stop.Token);
                    var inward = upstream.CopyToAsync(down, stop.Token);
                    await Task.WhenAny(outward, inward).ConfigureAwait(false);
                    stop.Cancel();
                    try { await Task.WhenAll(outward, inward).ConfigureAwait(false); } catch (Exception) { }
                    return;
                }
                var head = new StringBuilder(lines[0]).Append("\r\n");
                foreach (var line in lines.Skip(1))
                {
                    var name = line.Split(':', 2)[0].Trim();
                    if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)) continue;
                    head.Append(line).Append("\r\n");
                }
                head.Append("Connection: close\r\nProxy-Connection: close\r\n\r\n");
                await upstream.WriteAsync(Encoding.Latin1.GetBytes(head.ToString()), _stop.Token).ConfigureAwait(false);
                // The answer is copied back while the body goes out (a 100-continue arrives before the body); when the
                // gateway's side ends, the browser's ends too.
                var answer = upstream.CopyToAsync(down, stop.Token);
                var input = new RelayInput(down, buffer.AsMemory(end + 4, used - end - 4).ToArray());
                var body = chunked ? CopyChunkedAsync(input, upstream, stop.Token) : CopyExactAsync(input, upstream, length, stop.Token);
                try { await answer.ConfigureAwait(false); } catch (Exception) { }
                stop.Cancel();
                try { await body.ConfigureAwait(false); } catch (Exception) { }
            }
        }
        catch (Exception) { /* one connection's failure ends that connection only (review R1) */ }
        finally { Interlocked.Decrement(ref _open); }
    }

    private static async Task CopyExactAsync(RelayInput input, Stream output, long length, CancellationToken ct)
    {
        var buffer = new byte[16384];
        while (length > 0)
        {
            var n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("The request body ended early.");
            await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            length -= n;
        }
    }

    private static async Task CopyChunkedAsync(RelayInput input, Stream output, CancellationToken ct)
    {
        while (true)
        {
            var line = await input.ReadLineAsync(ct).ConfigureAwait(false);
            var sizeText = line.Split(';')[0].Trim();
            if (!long.TryParse(sizeText, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var size) || size < 0)
                throw new IOException("Invalid chunk size.");
            await output.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), ct).ConfigureAwait(false);
            if (size == 0)
            {
                // Trailers, up to the empty line that ends the request.
                while (true)
                {
                    var trailer = await input.ReadLineAsync(ct).ConfigureAwait(false);
                    await output.WriteAsync(Encoding.ASCII.GetBytes(trailer + "\r\n"), ct).ConfigureAwait(false);
                    if (trailer.Length == 0) return;
                }
            }
            await CopyExactAsync(input, output, size, ct).ConfigureAwait(false);
            if (await input.ReadLineAsync(ct).ConfigureAwait(false) is { Length: > 0 }) throw new IOException("Invalid chunk ending.");
            await output.WriteAsync("\r\n"u8.ToArray(), ct).ConfigureAwait(false);
        }
    }

    /// <summary>The browser's side after the request header: what was read already, then the stream.</summary>
    private sealed class RelayInput(Stream stream, byte[] already)
    {
        private int _offset;
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            if (_offset < already.Length)
            {
                var n = Math.Min(buffer.Length, already.Length - _offset);
                already.AsMemory(_offset, n).CopyTo(buffer); _offset += n;
                return n;
            }
            return await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        }

        public async Task<string> ReadLineAsync(CancellationToken ct)
        {
            var line = new StringBuilder(); var one = new byte[1];
            while (line.Length < MaxLine)
            {
                if (await ReadAsync(one, ct).ConfigureAwait(false) == 0) throw new IOException("The request ended early.");
                if (one[0] == '\n') return line.ToString().TrimEnd('\r');
                line.Append((char)one[0]);
            }
            throw new IOException("A request line is too long.");
        }
    }

    /// <summary>
    /// A round trip through this relay to the gateway (review R5): a CONNECT to the gateway's own address, which the gateway
    /// answers itself (it refuses to target itself, or says it is blocked). Null when the gateway answered; else the problem.
    /// </summary>
    public async Task<string?> SelfTestAsync(TimeSpan timeout)
    {
        try
        {
            using var limit = new CancellationTokenSource(timeout);
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(IPAddress.Loopback, _port, limit.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            var target = "127.0.0.1:" + _gatewayPort;
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\nX-AutoWeaver-Relay-Test: {_testToken}\r\n\r\n"), limit.Token).ConfigureAwait(false);
            var answer = new StringBuilder(); var buffer = new byte[1024];
            while (!answer.ToString().Contains("\r\n\r\n") && answer.Length < 8192)
            {
                var n = await stream.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
                if (n == 0) break;
                answer.Append(Encoding.Latin1.GetString(buffer, 0, n));
            }
            var text = answer.ToString();
            if (!text.StartsWith("HTTP/1.", StringComparison.Ordinal)) return text.Length == 0 ? "the gateway did not answer through the relay" : "the answer was not HTTP";
            if (text.Contains(OwnAnswer, StringComparison.OrdinalIgnoreCase)) return "the relay could not reach the gateway (" + text.Split("\r\n")[0] + ")";
            return null;
        }
        catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
    }

    private static async Task RespondAsync(Stream stream, int status, string text)
    {
        var body = Encoding.UTF8.GetBytes(text);
        var reason = status switch { 400 => "Bad Request", 403 => "Forbidden", 503 => "Service Unavailable", _ => "Request Header Fields Too Large" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\n{OwnAnswer}\r\nConnection: close\r\n\r\n";
        using var timeout = new CancellationTokenSource(5000);
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), timeout.Token).ConfigureAwait(false);
            await stream.WriteAsync(body, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    private volatile bool _noReopenForChecks;

    /// <summary>
    /// Checks only: closes the listener's socket under the relay, as a failure would. With <paramref name="portLost"/> the
    /// port counts as taken by someone else, so the relay cannot open it again (then <see cref="Failed"/> is raised).
    /// </summary>
    internal void KillListenerForChecks(bool portLost)
    {
        _noReopenForChecks = portLost;
        TcpListener listener; lock (_gate) listener = _listener;
        listener.Server.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        TcpListener listener; lock (_gate) listener = _listener;
        try { listener.Stop(); } catch (Exception) { }
        try { await _accept.ConfigureAwait(false); } catch (Exception) { }
    }
}

/// <summary>
/// A Windows job object that ends every process in it when its handle closes (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE):
/// closed explicitly, or by Windows when AutoWeaver ends, even by a crash. Processes started by a process in the job
/// are in it too.
/// </summary>
internal sealed class ProcessKillJob : IDisposable
{
    private IntPtr _handle;

    public ProcessKillJob()
    {
        _handle = CreateJobObject(IntPtr.Zero, null);
        if (_handle == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var info = new JobExtendedLimits { Basic = new JobBasicLimits { LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ } };
        var size = Marshal.SizeOf<JobExtendedLimits>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(_handle, 9 /* JobObjectExtendedLimitInformation */, buffer, (uint)size))
            { var error = Marshal.GetLastWin32Error(); Dispose(); throw new System.ComponentModel.Win32Exception(error); }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public bool Add(Process process) => _handle != IntPtr.Zero && AssignProcessToJobObject(_handle, process.Handle);

    public bool Contains(int pid)
    {
        if (_handle == IntPtr.Zero) return false;
        var process = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, (uint)pid);
        if (process == IntPtr.Zero) return false;
        try { return IsProcessInJob(process, _handle, out var inJob) && inJob; }
        finally { CloseHandle(process); }
    }

    public void Dispose() { var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero); if (handle != IntPtr.Zero) CloseHandle(handle); }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimits
    {
        public JobBasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
}
