using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoWeaver.Models;
using Microsoft.Web.WebView2.Core;

namespace AutoWeaver.Services;

/// <summary>
/// The Studio side of AI Mode: page observation (DOM, accessibility names, positions, same-origin frames, open shadow
/// roots), CDP screenshots with sensitive fields masked, the purple highlight overlay, user-takeover detection,
/// filtered downloads into a known folder and file inputs set through the DevTools protocol (no file dialog). Actions go
/// through the Studio's own step executor with browser input (never the real Windows mouse). The page scripts are the
/// ones the Background engine runs too (<see cref="AiModeScripts"/>).
/// </summary>
public sealed partial class BrowserAutomation
{
    /// <summary>Runs one step outside a workflow run (AI Mode): browser input only; refused while a workflow runs.</summary>
    public async Task RunInteractiveStepAsync(WorkflowStep step, CancellationToken ct)
    {
        EnsureInitialized();
        if (IsRunning) throw new InvalidOperationException("A workflow is running in the Studio; AI Mode waits until it ends.");
        var previous = _options;
        // Values are literal: {{name}} typed by the model is typed as it is (each name maps to itself), never resolved.
        var literal = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var text in new[] { step.Value, step.Selector, step.Url }.Concat(step.Context.Frames).Concat(step.Candidates))
            foreach (System.Text.RegularExpressions.Match m in Variable.Matches(text ?? "")) literal[m.Groups[1].Value] = m.Value;
        _options = new ReplayOptions { UseWindowsCursor = false, Speed = 2, Variables = literal };
        _frameScope = step.Context.Frames.Count > 0 ? step.Context.Frames.ToList() : null;
        _unexpectedDialog = null; _interactiveStep = true;
        // One action in the network record: the agent runtime finds the requests this step caused.
        Observations.BeginAction(step.Id, step.Sensitive ? "Sensitive field" : step.Label, step.Kind);
        var inputsBefore = Interlocked.Read(ref _inputsDispatched);
        try
        {
            try { await ExecuteStepAsync(step, ct); }
            catch (Exception ex) when (step.Kind == "click" && Interlocked.Read(ref _inputsDispatched) == inputsBefore && NotPressed.Applies(ex, ct))
            { throw new ControlNotPressedException(ex); }   // provably nothing reached the page
            ThrowIfUnexpectedDialog();
        }
        finally { Observations.EndAction(); _options = previous; _frameScope = null; _interactiveStep = false; _unexpectedDialog = null; }
    }

    /// <summary>A JPEG of the visible page ("view") or the whole page ("full", capped), with sensitive fields and excluded regions blurred.</summary>
    public async Task<byte[]?> CaptureJpegAsync(string kind, IReadOnlyList<string> exclude, CancellationToken ct)
    {
        EnsureInitialized();
        var core = _browser.LiveCore();
        await core.GuardedScriptAsync(AiModeScripts.Call(AiModeScripts.MaskOn, AiModeScripts.MaskRule(exclude)));
        try
        {
            var args = new JsonObject { ["format"] = "jpeg", ["quality"] = 70, ["fromSurface"] = true };
            using (var metrics = JsonDocument.Parse(await core.GuardedDevToolsAsync("Page.getLayoutMetrics", "{}")))
            {
                var root = metrics.RootElement;
                var viewport = root.GetProperty(root.TryGetProperty("cssVisualViewport", out _) ? "cssVisualViewport" : "visualViewport");
                double width = viewport.GetProperty("clientWidth").GetDouble(), height = viewport.GetProperty("clientHeight").GetDouble();
                double x = viewport.TryGetProperty("pageX", out var px) ? px.GetDouble() : 0, y = viewport.TryGetProperty("pageY", out var py) ? py.GetDouble() : 0;
                if (kind == "full" && root.TryGetProperty(root.TryGetProperty("cssContentSize", out _) ? "cssContentSize" : "contentSize", out var content))
                {
                    x = 0; y = 0; width = content.GetProperty("width").GetDouble(); height = Math.Min(content.GetProperty("height").GetDouble(), 8000);
                    args["captureBeyondViewport"] = true;
                }
                var scale = Math.Min(1, 1280 / Math.Max(1, width));   // enough detail for technical pages, small enough to send
                args["clip"] = new JsonObject { ["x"] = x, ["y"] = y, ["width"] = width, ["height"] = height, ["scale"] = scale };
            }
            ct.ThrowIfCancellationRequested();
            using var shot = JsonDocument.Parse(await core.GuardedDevToolsAsync("Page.captureScreenshot", args.ToJsonString()));
            return Convert.FromBase64String(shot.RootElement.GetProperty("data").GetString()!);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
        finally { await core.GuardedScriptAsync(AiModeScripts.Call(AiModeScripts.MaskOff)); }
    }

    /// <summary>
    /// Sets a file on a file input through DevTools (DOM.setFileInputFiles), so no file dialog opens. The input is found
    /// by its AI key in the page, its same-origin frames or an open shadow root (the key names exactly one element).
    /// </summary>
    public async Task<string?> SetFileInputAsync(string selector, IReadOnlyList<string> frames, string path)
    {
        EnsureInitialized();
        if (!File.Exists(path)) return "The file does not exist.";
        var core = _browser.LiveCore();
        // The input itself, or a file input inside / labelled by the chosen control.
        var expression = $"(() => {{ const f = ({AiModeScripts.Find})({JsonSerializer.Serialize(selector)}); if (!f) return null; const e = f[0]; const i = e.matches('input[type=file]') ? e : e.querySelector('input[type=file]') || (e.htmlFor && e.getRootNode().getElementById?.(e.htmlFor)) || e.closest('label')?.querySelector('input[type=file]') || null; return i && i.matches('input[type=file]') ? i : null; }})()";
        using var evaluated = JsonDocument.Parse(await core.GuardedDevToolsAsync("Runtime.evaluate", new JsonObject { ["expression"] = expression }.ToJsonString()));
        if (!evaluated.RootElement.GetProperty("result").TryGetProperty("objectId", out var objectId)) return "No file input was found at that control.";
        await core.GuardedDevToolsAsync("DOM.setFileInputFiles", new JsonObject { ["files"] = new JsonArray(Path.GetFullPath(path)), ["objectId"] = objectId.GetString() }.ToJsonString());
        return null;
    }

    /// <summary>Presses, keystrokes and text sent to the page (DevTools input or the real mouse), for <see cref="ControlNotPressedException"/>.</summary>
    private long _inputsDispatched;

    private void CountInput(string method, object parameters)
    {
        if (method is "Input.dispatchKeyEvent" or "Input.insertText"
            || method == "Input.dispatchMouseEvent" && parameters.GetType().GetProperty("type")?.GetValue(parameters) is "mousePressed" or "mouseReleased")
            Interlocked.Increment(ref _inputsDispatched);
    }

    // ---- popups opened by the page while AI acts: followed in this tab (the Studio has one visible browser view)

    private bool _aiActing;
    private long _aiActingEndedAt;
    private Task? _aiPopupFollow;
    private Uri? _aiClickedLink;
    private long _aiClickedAt;
    private readonly List<string> _aiNotices = new();
    /// <summary>The last AI observation's page elements (key → role, name), for re-resolving a click on a re-rendered element.</summary>
    private Dictionary<string, (string Role, string Label)> _aiObserved = new();
    /// <summary>Popups AI Mode followed in this Studio session (checks).</summary>
    internal int AiPopupsFollowed { get; private set; }
    /// <summary>Popups AI Mode refused (not the link the agent clicked, a form, or not allowed by the task's rules) (checks).</summary>
    internal int AiPopupsRefused { get; private set; }
    // ---- the person's own input, from the HOST side only (review P3)
    //
    // Whether the person used the page is decided from Windows itself, never from anything the page can send: the last
    // real keyboard or mouse input of this Windows session (GetLastInputInfo), counted only while AutoWeaver's window is
    // in front and the keyboard focus is inside the Studio browser. Page scripts cannot produce Windows input, and the
    // agent's own actions are browser input (DevTools), which Windows never sees. (WPF mouse/keyboard events are not
    // used: input inside the browser goes to its own child window and never reaches WPF; an isolated-world token
    // would still rely on page events that a page can provoke.)

    [StructLayout(LayoutKind.Sequential)] private struct LastInputInfo { public uint Size; public uint Time; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo { public uint Size, Flags; public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret; public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);

    /// <summary>Checks only: replaces the Windows input reading (true = the person just used the browser).</summary>
    internal static Func<bool>? PersonInputForChecks;

    /// <summary>The time (Windows tick) of the person's last input aimed at the Studio browser, or null when the last input was not.</summary>
    internal uint? PersonInputTick()
    {
        if (TestIsolation.Active && PersonInputForChecks is { } fake) return fake() ? unchecked((uint)Environment.TickCount) : null;
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return null;
        bool aimed;
        try { aimed = _browser.Dispatcher.CheckAccess() ? AimedAtBrowser() : _browser.Dispatcher.Invoke(AimedAtBrowser); }
        catch (Exception) { aimed = false; }
        return aimed ? info.Time : null;
    }

    /// <summary>AutoWeaver's window is in front and the keyboard focus is inside the Studio browser.</summary>
    private bool AimedAtBrowser()
    {
        if (System.Windows.Window.GetWindow(_browser) is not { } window) return false;
        var root = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (root == IntPtr.Zero || GetForegroundWindow() != root) return false;
        var host = _browser.Handle;
        var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (host == IntPtr.Zero || !GetGUIThreadInfo(0, ref gui)) return false;
        return gui.Focus == host || IsChild(host, gui.Focus);
    }

    /// <summary>The person used the browser within the last <paramref name="milliseconds"/>.</summary>
    private bool PersonUsedBrowserWithin(uint milliseconds) =>
        PersonInputTick() is { } at && unchecked((uint)Environment.TickCount - at) < milliseconds;


    /// <summary>A window the page asked for was refused by AI Mode: the person is told (the AI Mode panel shows it).</summary>
    internal event Action<string>? AiWindowRefused;
    /// <summary>Set by Agent mode: null when an address may be shown, else why not (the task's website rules).</summary>
    internal Func<Uri, string?>? AiPopupPolicy { get; set; }

    // ---- the task's website policy, enforced by the Studio browser (IAgentNavigationGuard; set by the runtime per task)
    //
    // Before the request leaves:
    // * WebResourceRequested HOLDS each request until it is answered: a refused document (a page navigation, a frame, every
    //   server redirect hop) or subresource (script, image, fetch/XHR, beacon; service and shared worker requests too) is
    //   answered there with 403 and never sent. NavigationStarting / FrameNavigationStarting do NOT hold the request
    //   (measured: a navigation cancelled there still reached the website), so they only cancel the navigation (the page
    //   stays where it was) and share the decision with the request filter, per address.
    // * The proxy relay in front of the Studio's gateway (AgentPolicyRelay) refuses every connection to a blocked website,
    //   which also covers WebSockets (WebResourceRequested does not see them).
    // * A refused new window is never opened. A download is checked when it starts (the server has answered by then) and
    //   cancelled before anything is written.

    internal readonly AutoWeaver.Services.Agent.AgentRequestGuard AiGuard = new("studio");
    private string? _aiAgentTarget;
    private bool _aiAgentHistory;
    private AutoWeaver.Services.Agent.AgentPolicyRelay? _aiRelay;
    // Documents decided per address (the navigation events and the request filter share one decision; 3 s).
    private readonly Dictionary<string, (bool Refused, long At)> _aiDocuments = new();

    private bool? AiDocumentDecided(string uri)
    {
        var key = DocumentKey(uri);
        lock (_aiDocuments)
        {
            foreach (var old in _aiDocuments.Where(d => Environment.TickCount64 - d.Value.At > 3000).Select(d => d.Key).ToList()) _aiDocuments.Remove(old);
            return _aiDocuments.TryGetValue(key, out var d) ? d.Refused : null;
        }
    }

    private void AiDocumentDecide(string uri, bool refused) { lock (_aiDocuments) _aiDocuments[DocumentKey(uri)] = (refused, Environment.TickCount64); }

    private static string DocumentKey(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Query) : uri;

    /// <summary>
    /// Raised (UI thread) when the Studio's relay could not listen on its address again: the running browser cannot reach
    /// anything through it, so the window replaces the browser at once (it starts on a new relay).
    /// </summary>
    internal event Action? AiRelayLost;

    /// <summary>
    /// The Studio's proxy: the relay in front of its gateway (the browser's --proxy-server), created with the browser and
    /// kept while it works. It is proved to reach the gateway first (review R5): if it does not, the browser is not started
    /// and the reason is given, never a browser that is silently offline.
    /// </summary>
    private async Task<string> EnsureAiRelayAsync()
    {
        if (_aiRelay is { Alive: true } current) return current.Server;
        DisposeAiRelay();
        var relay = new AutoWeaver.Services.Agent.AgentPolicyRelay(Proxy.Port, AiRelayRefusal);
        if (await relay.SelfTestAsync(TimeSpan.FromSeconds(5)) is { } problem)
        {
            await relay.DisposeAsync();
            var told = "The Studio browser was not started: AutoWeaver's browser connection relay could not reach its network gateway (" + problem + "). Try again; if it keeps failing, restart AutoWeaver.";
            Log?.Invoke(told);
            throw new InvalidOperationException(told);
        }
        relay.Log += line => { try { _browser.Dispatcher.BeginInvoke(() => Log?.Invoke(line)); } catch (Exception) { } };
        relay.Failed += reason => { try { _browser.Dispatcher.BeginInvoke(() => OnAiRelayFailed(relay, reason)); } catch (Exception) { } };
        _aiRelay = relay;
        return relay.Server;
    }

    /// <summary>
    /// The relay could not listen again on its address (review R1): browsing through it is impossible (and the address may
    /// now be someone else's), so the window replaces the browser at once; the new one starts on a new relay. The person
    /// is told.
    /// </summary>
    private void OnAiRelayFailed(AutoWeaver.Services.Agent.AgentPolicyRelay relay, string reason)
    {
        if (!ReferenceEquals(_aiRelay, relay)) return;
        _aiRelay = null;
        _ = relay.DisposeAsync().AsTask().ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        Log?.Invoke($"The Studio browser lost its connection relay ({reason}). The browser is restarted with a new one; open the page again if it did not load.");
        try { AiRelayLost?.Invoke(); } catch (Exception) { }
    }

    /// <summary>Checks: the Studio's current relay (null before the browser starts).</summary>
    internal AutoWeaver.Services.Agent.AgentPolicyRelay? AiRelayForChecks => _aiRelay;

    /// <summary>The relay's question (thread pool): a connection is refused only while an Agent task's policy blocks its website.</summary>
    private string? AiRelayRefusal(Uri target, bool navigate)
    {
        if (!AiGuard.Active || IsRunning || IsRecording) return null;
        var verdict = AiGuard.Decide(target, AutoWeaver.Services.Agent.AgentRequestKind.Connection, AutoWeaver.Services.Agent.AgentRequestInitiator.Page, false, "", out var request);
        if (verdict.Allowed) return null;
        var notice = AiGuard.Record(request, verdict.Reason, "proxy relay", true, AutoWeaver.Services.Agent.AgentRequestGuard.SentNothing);
        try { _browser.Dispatcher.BeginInvoke(() => AiNotice(notice)); } catch (Exception) { }
        return verdict.Reason;
    }

    /// <summary>Checks: connections the Studio's relay refused.</summary>
    internal int AiRelayRefusedForChecks => _aiRelay?.Refused ?? 0;

    private void DisposeAiRelay() { var relay = _aiRelay; _aiRelay = null; if (relay != null) _ = relay.DisposeAsync().AsTask().ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); }

    private void AiNotice(string? notice)
    {
        if (notice == null) return;
        lock (_aiNotices) if (_aiNotices.Count < 10) _aiNotices.Add(notice);
        Log?.Invoke("AI Mode: " + notice["AutoWeaver: ".Length..]);
    }

    /// <summary>Who caused a navigation: the agent's own (exact address, or Back), the person's (Windows input), or the page.</summary>
    private AutoWeaver.Services.Agent.AgentRequestInitiator AiInitiator(string uri, bool redirect, bool frame)
    {
        if (redirect) return AutoWeaver.Services.Agent.AgentRequestInitiator.Page;
        if (!frame && (_aiAgentHistory || _aiAgentTarget is { } wanted && Uri.TryCreate(wanted, UriKind.Absolute, out var w) && SameAddress(uri, w)))
            return AutoWeaver.Services.Agent.AgentRequestInitiator.Agent;
        return !_aiActing && PersonUsedBrowserWithin(3000) ? AutoWeaver.Services.Agent.AgentRequestInitiator.Person : AutoWeaver.Services.Agent.AgentRequestInitiator.Page;
    }

    /// <summary>NavigationStarting / FrameNavigationStarting: a navigation the policy refuses is cancelled (nothing is sent). True when cancelled.</summary>
    private bool AiNavigationRefused(CoreWebView2NavigationStartingEventArgs args, bool frame)
    {
        if (!AiGuard.Active || IsRunning || IsRecording || !Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https")) return false;
        // Decided by the request filter for this address just now (it may come first): the same decision, recorded once.
        if (AiDocumentDecided(args.Uri) is { } decided) { if (decided) args.Cancel = true; return decided; }
        var kind = frame ? AutoWeaver.Services.Agent.AgentRequestKind.Frame : AutoWeaver.Services.Agent.AgentRequestKind.TopLevel;
        var verdict = AiGuard.Decide(target, kind, AiInitiator(args.Uri, args.IsRedirected, frame), args.IsRedirected, CurrentUrl, out var request);
        AiDocumentDecide(args.Uri, !verdict.Allowed);
        if (verdict.Allowed) return false;
        args.Cancel = true;
        AiNotice(AiGuard.Record(request, verdict.Reason, frame ? "frame navigation" : "navigation", true,
            AutoWeaver.Services.Agent.AgentRequestGuard.SentNothing + (frame ? "; the frame stayed as it was" : "; the page stayed where it was")));
        return true;
    }

    private void OnAiFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args) => AiNavigationRefused(args, frame: true);

    /// <summary>
    /// WebResourceRequested (it holds the request): a refused request is answered here with 403 and never sent. A document
    /// takes the decision its navigation event made for that address; when the request comes first, it is decided here as
    /// a page navigation (the events cannot tell this filter which frame it is for) and the event then takes this decision.
    /// </summary>
    private void AiResourceRefused(CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!AiGuard.Active || IsRunning || IsRecording || !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var target) || target.Scheme is not ("http" or "https" or "ws" or "wss")) return;
        if (e.ResourceContext == CoreWebView2WebResourceContext.Document)
        {
            var decided = AiDocumentDecided(e.Request.Uri);
            if (decided == false) return;
            if (decided == null)
            {
                var document = AiGuard.Decide(target, AutoWeaver.Services.Agent.AgentRequestKind.TopLevel, AiInitiator(e.Request.Uri, false, false), false, CurrentUrl, out var navigation);
                AiDocumentDecide(e.Request.Uri, !document.Allowed);
                if (document.Allowed) return;
                AiNotice(AiGuard.Record(navigation, document.Reason, "request filter", true, AutoWeaver.Services.Agent.AgentRequestGuard.PageStayed));
            }
            e.Response = _browser.LiveCore().Environment.CreateWebResourceResponse(new MemoryStream(), 403, "Blocked by AutoWeaver", "Content-Type: text/plain");
            return;
        }
        var kind = AutoWeaver.Services.Agent.AgentRequestKind.Subresource;
        var verdict = AiGuard.Decide(target, kind, AutoWeaver.Services.Agent.AgentRequestInitiator.Page, false, CurrentUrl, out var request);
        if (verdict.Allowed) return;
        e.Response = _browser.LiveCore().Environment.CreateWebResourceResponse(new MemoryStream(), 403, "Blocked by AutoWeaver", "Content-Type: text/plain");
        AiNotice(AiGuard.Record(request, verdict.Reason, "request filter", true, AutoWeaver.Services.Agent.AgentRequestGuard.SentNothing));
    }
    /// <summary>Set by Agent mode for the task: every action is refused while the Studio's route is not a VPN tunnel or proxy.</summary>
    internal bool AiRouteRequired { get; set; }

    /// <summary>
    /// Called first by <see cref="OnNewWindowRequested"/>. While AI Mode / Agent mode is acting (and for 3 s after an
    /// action), a new window is handled here and never opens. It is followed in this tab with a plain GET only when its
    /// address is exactly the link the agent clicked (a link with target=_blank) and the task's website rules allow it;
    /// Back then returns to the page that opened it. A window opened by a form (its POST cannot be repeated as a GET),
    /// by a script, or to another address is refused, and the agent is told at its next observation. Never during a
    /// recording or a workflow run, whose popup handling is unchanged.
    /// </summary>
    private bool FollowAiPopup(CoreWebView2NewWindowRequestedEventArgs args)
    {
        if (IsRunning || IsRecording || !(_aiActing || Environment.TickCount64 - _aiActingEndedAt < 3000)) return false;
        // The person used the page just now (after the agent's action): the window is theirs, not the agent's. It is
        // handled as the Studio handles any window the person opens (they are told); the agent never takes it over.
        if (!_aiActing && PersonUsedBrowserWithin(3000)) return false;
        args.Handled = true;   // AI Mode decides: no window opens either way
        var clicked = Environment.TickCount64 - _aiClickedAt < 5000 ? _aiClickedLink : null;
        string? refusal = null;
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0) refusal = "its address is not a web page";
        else if (AiGuard.Active && AiGuard.Decide(uri, AutoWeaver.Services.Agent.AgentRequestKind.Popup, AutoWeaver.Services.Agent.AgentRequestInitiator.Page, false, CurrentUrl, out var popupRequest) is { Allowed: false } popupVerdict)
        {
            refusal = popupVerdict.Reason;
            AiGuard.Record(popupRequest, popupVerdict.Reason, "new window", true, AutoWeaver.Services.Agent.AgentRequestGuard.SentNothing + "; the window was not opened");
        }
        else if (clicked == null || !string.Equals(clicked.GetLeftPart(UriPartial.Query), uri.GetLeftPart(UriPartial.Query), StringComparison.Ordinal))
            refusal = "it was not opened by a link the agent clicked (a form, or a script), so it cannot be followed safely";
        else if (AiPopupPolicy?.Invoke(uri) is { } denied) refusal = denied;
        if (refusal != null)
        {
            AiPopupsRefused++;
            var shown = uri != null && uri.Host.Length > 0 ? uri.Host : "a new window";
            lock (_aiNotices) if (_aiNotices.Count < 10) _aiNotices.Add($"AutoWeaver: the page opened a window ({shown}) that was not followed: {refusal}. It was not opened.");
            var told = $"AI Mode did not open a window the page asked for ({shown}): {refusal}.";
            Log?.Invoke(told);
            try { AiWindowRefused?.Invoke(told); } catch (Exception) { }
            return true;
        }
        _aiClickedLink = null;
        AiPopupsFollowed++;
        Log?.Invoke($"AI Mode: the link opened a new window ({uri!.Host}); it is followed in this tab (Back returns to the page that opened it).");
        _aiPopupFollow = FollowPopupAsync(uri!);
        return true;
    }

    private async Task FollowPopupAsync(Uri uri)
    {
        try { await NavigateOperationAsync(() => _browser.LiveCore().Navigate(uri.AbsoluteUri), CancellationToken.None, 30000, uri); }
        catch (Exception ex) { Log?.Invoke("AI Mode: the popup's page did not load: " + ex.Message); }
    }

    /// <summary>A followed popup's page has loaded (or failed) before AI Mode looks at or uses the page.</summary>
    internal async Task WaitForAiPopupAsync()
    {
        if (_aiPopupFollow is not { } pending) return;
        try { await pending.WaitAsync(TimeSpan.FromSeconds(35)); } catch (Exception) { }
        if (ReferenceEquals(_aiPopupFollow, pending)) _aiPopupFollow = null;
    }

    public AiModeBrowser CreateAiModeBrowser() => new(this);

    public sealed class AiModeBrowser(BrowserAutomation owner) : IAiModeBrowser, AutoWeaver.Services.Agent.IAgentPageText, AutoWeaver.Services.Agent.IAgentObservedBrowser, AutoWeaver.Services.Agent.IAgentNavigationGuard
    {
        /// <summary>The task's website policy, enforced by the Studio browser (see <see cref="AutoWeaver.Services.Agent.IAgentNavigationGuard"/>).</summary>
        public Func<AutoWeaver.Services.Agent.AgentNavigationRequest, AutoWeaver.Services.Agent.AgentNavigationVerdict>? NavigationPolicy { get => owner.AiGuard.Policy; set => owner.AiGuard.Policy = value; }
        public IReadOnlyList<AutoWeaver.Services.Agent.AgentBlockedRequest> BlockedRequests => owner.AiGuard.List();
        public event Action<AutoWeaver.Services.Agent.AgentBlockedRequest>? RequestBlocked { add => owner.AiGuard.Blocked += value; remove => owner.AiGuard.Blocked -= value; }

        /// <summary>The Studio's network & console record (each AI step is one action in it).</summary>
        public Services.Observation.ObservationHub? Observations => owner.Observations;

        /// <summary>The page's text now (with open shadow roots), decoded from the script's JSON string.</summary>
        public async Task<string?> PageTextAsync(CancellationToken ct)
        {
            if (!owner.IsStarted) return null;
            try
            {
                await owner.WaitForAiPopupAsync();
                var raw = await Core.GuardedScriptAsync(AiModeScripts.Call(AiModeScripts.PageText)).WaitAsync(ct);
                return raw == "null" ? null : Decode(raw);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or TimeoutException) { return null; }
        }
        private CoreWebView2 Core => owner._browser.LiveCore();
        public string Engine => "studio";
        /// <summary>Checks only: the Studio engine behind this adapter.</summary>
        internal BrowserAutomation OwnerForChecks => owner;
        public string CurrentUrl => owner.CurrentUrl;
        public Uri? Gateway => Uri.TryCreate(owner.Proxy.ProxyUri, UriKind.Absolute, out var uri) && uri.IsLoopback && owner.Proxy.Mode != BrowserProxyMode.Blocked ? uri : null;
        /// <summary>The Studio shows one page: a popup is followed in it (see <see cref="FollowAiPopup"/>).</summary>
        public int OpenPages => owner.IsStarted ? 1 : 0;

        /// <summary>Asked before a popup is followed (the task's website rules); see <see cref="FollowAiPopup"/>.</summary>
        public Func<Uri, string?>? PopupPolicy { get => owner.AiPopupPolicy; set => owner.AiPopupPolicy = value; }

        /// <summary>For an Agent task: refuse every action while the Studio's route is not protected (VPN tunnel or proxy).</summary>
        public bool RequireProtectedRoute { get => owner.AiRouteRequired; set => owner.AiRouteRequired = value; }

        public bool RouteProtected => !owner.AiRouteRequired || BrowserProxyGateway.IsProtected(owner.Proxy.Mode);

        private void RequireRoute() { if (!RouteProtected) throw new InvalidOperationException(AutoWeaver.Services.Agent.BackgroundAgentBrowser.RouteLostMessage); }

        private static string Decode(string raw) => raw.StartsWith('"') ? JsonSerializer.Deserialize<string>(raw) ?? "" : raw;

        public async Task<AiModeObservation> ObserveAsync(int version, IReadOnlyList<string> exclude, string screenshot, CancellationToken ct)
        {
            owner.EnsureInitialized();
            await owner.WaitForAiPopupAsync();
            var clock = Stopwatch.StartNew();
            var raw = await Core.GuardedScriptAsync($"JSON.stringify({AiModeScripts.Call(AiModeScripts.Observation, "v" + version, exclude)})");
            var observation = JsonSerializer.Deserialize<AiModeObservation>(Decode(raw)) ?? new();
            observation.Version = version; observation.Url = owner.CurrentUrl; observation.Title = Core.DocumentTitle;
            observation.ObserveMs = clock.Elapsed.TotalMilliseconds;
            lock (owner._aiNotices) { observation.Messages.InsertRange(0, owner._aiNotices); owner._aiNotices.Clear(); }
            owner._aiObserved = AiModeScripts.Reresolvable(observation);
            await Core.GuardedScriptAsync(AiModeScripts.Call(AiModeScripts.Watch));
            if (screenshot.Length > 0)
            {
                clock.Restart();
                observation.Screenshot = await owner.CaptureJpegAsync(screenshot, exclude, ct);
                observation.ScreenshotKind = screenshot; observation.ScreenshotMs = clock.Elapsed.TotalMilliseconds;
            }
            return observation;
        }

        public Task<byte[]?> ScreenshotAsync(string kind, IReadOnlyList<string> exclude, CancellationToken ct) => owner.CaptureJpegAsync(kind, exclude, ct);
        public async Task RunStepAsync(WorkflowStep step, CancellationToken ct)
        {
            await owner.WaitForAiPopupAsync();
            RequireRoute();
            var key = AiModeScripts.KeyOf(step.Selector);
            // An approved or consequential click goes to the very control decided on, or nowhere (never a re-rendered copy).
            if (step.Kind == "click" && !AiModeScripts.MayReresolve(step) && key != null
                && await Core.GuardedScriptAsync(AiModeScripts.Call("(s) => !!(" + AiModeScripts.Find + ")(s)", step.Selector)) != "true")
                throw AiModeScripts.ApprovedControlReplaced();
            var seen = step.Kind == "click" && AiModeScripts.MayReresolve(step) && step.Context.Frames.Count == 0 && owner._aiObserved.TryGetValue(step.Selector, out var observed) ? observed : default((string Role, string Label)?);
            for (var attempt = 1; ; attempt++)
            {
                // The page re-rendered the element after it was observed: the click goes to the one element with the same
                // role and name, never to a guess (several, or one carrying another observed key: the click is not made).
                if (seen is { } s && key != null && await ReresolveAsync(step, s.Role, s.Label, key)) { }
                if (step.Kind == "click") await NoteClickedLinkAsync(step);
                try { await owner.RunInteractiveStepAsync(step, ct); return; }
                // Nothing at all was pressed, and the page re-rendered the element while the click was being prepared: one
                // more attempt on the re-resolved element is not a repeat (the first press is still to come).
                catch (ControlNotPressedException) when (attempt == 1 && seen != null && key != null && !ct.IsCancellationRequested) { }
            }
        }

        /// <summary>Re-resolves a re-rendered page element (see <see cref="AiModeScripts.Reresolve"/>); true when the step now names the replacement.</summary>
        private async Task<bool> ReresolveAsync(WorkflowStep step, string role, string label, string key)
        {
            try
            {
                var raw = await Core.GuardedScriptAsync(AiModeScripts.Call(AiModeScripts.Reresolve, step.Selector, role, label, key));
                using var answer = JsonDocument.Parse(raw);
                if (!answer.RootElement.TryGetProperty("status", out var status) || status.GetString() != "reresolved") return false;
                step.Selector = answer.RootElement.GetProperty("selector").GetString()!;
                lock (owner._aiNotices) if (owner._aiNotices.Count < 10 && !owner._aiNotices.Contains(AiModeScripts.ReresolvedNotice(label))) owner._aiNotices.Add(AiModeScripts.ReresolvedNotice(label));
                owner.Log?.Invoke($"AI Mode: “{label}” was re-rendered before the click; the one element with the same role and name is clicked.");
                return true;
            }
            catch (JsonException) { return false; }
        }

        /// <summary>The link the agent clicks (if it is one): the only new window this click may open and be followed.</summary>
        private async Task NoteClickedLinkAsync(WorkflowStep step)
        {
            owner._aiClickedLink = null;
            try
            {
                var raw = await Core.GuardedScriptAsync(AiModeScripts.Call("(s) => { const f = (" + AiModeScripts.Find + ")(s); const a = f && f[0].closest('a[href],area[href]'); return a ? a.href : null; }", step.Selector));
                if (raw != "null" && Uri.TryCreate(Decode(raw), UriKind.Absolute, out var link)) { owner._aiClickedLink = link; owner._aiClickedAt = Environment.TickCount64; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        public async Task NavigateAsync(string url, CancellationToken ct)
        {
            RequireRoute();
            // The policy before anything else: a refused address is never requested.
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && owner.AiGuard.Decide(uri, AutoWeaver.Services.Agent.AgentRequestKind.TopLevel, AutoWeaver.Services.Agent.AgentRequestInitiator.Agent, false, owner.CurrentUrl, out var request) is { Allowed: false } verdict)
            {
                owner.AiNotice(owner.AiGuard.Record(request, verdict.Reason, "before the navigation", true, AutoWeaver.Services.Agent.AgentRequestGuard.SentNothing));
                throw new InvalidOperationException($"{uri.Host} was not opened: {verdict.Reason.TrimEnd('.')}. Nothing was sent to it.");
            }
            var blockedBefore = owner.AiGuard.Count;
            owner._aiAgentTarget = uri?.AbsoluteUri;
            try { await owner.NavigateAsync(url, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException && BlockedSince(blockedBefore) is { } blocked) { throw new InvalidOperationException(blocked, ex); }
            finally { owner._aiAgentTarget = null; }
        }

        public async Task BackAsync(CancellationToken ct)
        {
            await owner.WaitForAiPopupAsync(); RequireRoute();
            var blockedBefore = owner.AiGuard.Count;
            owner._aiAgentHistory = true;
            try { await owner.BackAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException && BlockedSince(blockedBefore) is { } blocked) { throw new InvalidOperationException(blocked, ex); }
            finally { owner._aiAgentHistory = false; }
        }

        /// <summary>A page navigation the policy stopped since <paramref name="count"/> blocked requests, in words (null: none).</summary>
        private string? BlockedSince(int count)
        {
            var page = owner.AiGuard.List().Skip(count).LastOrDefault(b => b.Request.Kind == AutoWeaver.Services.Agent.AgentRequestKind.TopLevel);
            if (page == null) return null;
            var text = AutoWeaver.Services.Agent.AgentRequestGuard.Text(page);
            return char.ToUpperInvariant(text[0]) + text[1..];
        }

        /// <summary>The previous entry of this browser's own history (DevTools Page.getNavigationHistory).</summary>
        public async Task<string?> PreviousUrlAsync()
        {
            try
            {
                await owner.WaitForAiPopupAsync();
                using var history = JsonDocument.Parse(await Core.GuardedDevToolsAsync("Page.getNavigationHistory", "{}"));
                var index = history.RootElement.GetProperty("currentIndex").GetInt32();
                var entries = history.RootElement.GetProperty("entries");
                return index > 0 && index - 1 < entries.GetArrayLength() ? entries[index - 1].GetProperty("url").GetString() : "about:blank";
            }
            catch (Exception) { return null; }
        }

        public async Task HighlightAsync(IReadOnlyList<string> keys, string label, int milliseconds) =>
            await Core.GuardedScriptAsync(AiModeScripts.Call(AiModeScripts.HighlightScript, keys, label, milliseconds));

        public async Task ScrollAsync(string? key, int direction) =>
            await Core.GuardedScriptAsync(key != null ? AiModeScripts.Call(AiModeScripts.ScrollTo, key) : AiModeScripts.Call(AiModeScripts.ScrollBy, direction));

        /// <summary>The key still names exactly the element observed, whose label (stored and computed now) is unchanged.</summary>
        public async Task<bool> ElementMatchesAsync(AiModeElement element)
        {
            var raw = await Core.GuardedScriptAsync(AiModeScripts.Call(AiModeScripts.LabelOf, element.Key));
            if (raw == "null") return false;
            try { return JsonSerializer.Deserialize<string[]>(raw) is [var stored, var live] && stored == element.Label && live == element.Label; }
            catch (JsonException) { return false; }
        }

        private uint _inputSeen;
        private bool _inputBaseline;

        /// <summary>
        /// The person used the Studio browser since the last call (Windows input only; see PersonInputTick). The first
        /// call, or the first action, only sets the starting point: earlier input is not this task's.
        /// </summary>
        public Task<bool> UserActedAsync()
        {
            var at = owner.PersonInputTick();
            if (!_inputBaseline) { _inputBaseline = true; _inputSeen = at ?? 0; return Task.FromResult(TestIsolation.Active && PersonInputForChecks != null && at != null); }
            if (at is not { } tick || tick == _inputSeen) return Task.FromResult(false);
            _inputSeen = tick;
            return Task.FromResult(true);
        }

        public async Task SetActingAsync(bool acting)
        {
            owner._aiActing = acting;
            if (acting && !_inputBaseline) { _inputBaseline = true; _inputSeen = owner.PersonInputTick() ?? 0; }   // the task's starting point
            if (!acting) owner._aiActingEndedAt = Environment.TickCount64;
            try { await Core.GuardedScriptAsync($"window.__awAiActing = {(acting ? "true" : "false")}"); } catch (Exception) { }
        }

        public Task<string?> SetFileAsync(AiModeElement element, string path, CancellationToken ct) => RouteProtected ? owner.SetFileInputAsync(element.Key, element.FrameChain, path) : Task.FromResult<string?>(AutoWeaver.Services.Agent.BackgroundAgentBrowser.RouteLostMessage);

        public IDisposable CaptureDownloads(string folder, Action<string> saved) => CaptureDownloads(folder, _ => null, saved, (_, _) => { });

        /// <summary>
        /// Filtered downloads. The filter sees the name, address and size (when the server sent it) before anything is
        /// written: a refused download is cancelled in DownloadStarting (WebView2 then writes nothing, not even to the
        /// default Downloads folder). A download of unknown size is checked again as bytes arrive and cancelled (its
        /// partial file is removed by WebView2) as soon as the filter refuses it.
        /// </summary>
        public IDisposable CaptureDownloads(string folder, Func<AiModeDownload, string?> admit, Action<string> saved, Action<AiModeDownload, string> refused)
        {
            Directory.CreateDirectory(folder);
            void Starting(object? sender, CoreWebView2DownloadStartingEventArgs e)
            {
                var operation = e.DownloadOperation;
                var name = DataArchive.SafeFileName(Path.GetFileName(e.ResultFilePath)).Trim();
                if (name.Length == 0) name = "download";
                long? total = operation.TotalBytesToReceive is ulong t && t > 0 ? (long)t : null;
                var offered = new AiModeDownload(name, operation.Uri, total);
                string? reason = null;
                // The task's website policy (the server has answered by then; a download link to a blocked website is
                // normally stopped before its request by the navigation events).
                if (Uri.TryCreate(operation.Uri, UriKind.Absolute, out var source) && owner.AiGuard.Decide(source, AutoWeaver.Services.Agent.AgentRequestKind.Download, AutoWeaver.Services.Agent.AgentRequestInitiator.Page, false, owner.CurrentUrl, out var request) is { Allowed: false } verdict)
                {
                    reason = verdict.Reason;
                    owner.AiNotice(owner.AiGuard.Record(request, verdict.Reason, "download filter", false, "the website had already answered; the download was cancelled and nothing was written"));
                }
                if (reason == null) try { reason = admit(offered); } catch (Exception ex) { reason = "the download filter failed (" + ex.Message + ")"; }
                if (reason != null)
                {
                    e.Cancel = true; e.Handled = true;   // nothing is written; no download bubble
                    refused(offered, reason); return;
                }
                var target = ReserveUniquePath(folder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{name}");
                e.ResultFilePath = target; e.Handled = true;   // no download bubble or Save As dialog
                var stopped = false;
                if (total == null)
                    operation.BytesReceivedChanged += (_, _) =>
                    {
                        if (stopped) return;
                        var sized = offered with { Bytes = operation.BytesReceived };
                        string? late; try { late = admit(sized); } catch (Exception ex) { late = "the download filter failed (" + ex.Message + ")"; }
                        if (late == null) return;
                        stopped = true;
                        try { operation.Cancel(); } catch (Exception) { }
                        refused(sized, late);
                    };
                operation.StateChanged += (_, _) =>
                {
                    if (operation.State == CoreWebView2DownloadState.Completed && !stopped) { DataArchive.MarkFromInternet(target, operation.Uri); saved(target); }
                    else if (operation.State == CoreWebView2DownloadState.Interrupted)
                    {
                        // Cancelled or failed: nothing stays in the task's folder (the reserved name included).
                        try { if (File.Exists(target)) File.Delete(target); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { owner.Log?.Invoke($"AI Mode: WARNING: an unfinished download could not be deleted ({target}): {ex.Message}"); }
                    }
                };
            }
            var core = Core;
            core.DownloadStarting += Starting;
            return new Unsubscribe(() => { try { core.DownloadStarting -= Starting; } catch (Exception) { /* the browser is gone */ } });
        }

        /// <summary>
        /// A new file name in <paramref name="folder"/>, reserved by creating it (FileMode.CreateNew), so two downloads
        /// finishing at the same moment never get the same name.
        /// <para>Review F7: the empty file exists before WebView2 writes the download to that path. WebView2 replaces it
        /// (verified by --agent-browser-check: the saved file's bytes must match the server's); an interrupted download's
        /// reserved file is deleted. Keep that "bytes match" assertion as the guard if WebView2's behaviour changes.</para>
        /// </summary>
        internal static string ReserveUniquePath(string folder, string name)
        {
            for (var i = 1; i < 1000; i++)
            {
                var target = Path.Combine(folder, i == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                try { using (new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { } return target; }
                catch (IOException) when (File.Exists(target)) { }
            }
            throw new IOException("No free file name for the download in " + folder);
        }

        /// <summary>
        /// After a renderer crash (BrowserCrashGuard has marked the page lost): a new navigation starts a new renderer in
        /// the same browser and the guard clears when the page loads (OnNavigationCompleted). False when the browser
        /// process itself has ended: the window then releases it and starts a new browser when next needed, which this
        /// adapter cannot do by itself.
        /// </summary>
        public async Task<bool> RecoverAsync(string url, CancellationToken ct)
        {
            if (!owner.IsStarted || owner.BrowserGone || !RouteProtected) return false;
            try { await owner.NavigateAsync(url, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return false; }
            try { return await Core.GuardedScriptAsync("document.readyState") is { Length: > 0 }; }
            catch (Exception) { return false; }
        }

        /// <summary>Checks only: ends the page's renderer (DevTools Page.crash) and waits until the Studio has seen it.</summary>
        internal async Task CrashPageForChecksAsync()
        {
            var core = Core;
            try { _ = core.CallDevToolsProtocolMethodAsync("Page.crash", "{}").ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted); }
            catch (Exception) { }
            var clock = Stopwatch.StartNew();
            while (!BrowserCrashGuard.IsLost(core) && clock.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
            if (!BrowserCrashGuard.IsLost(core)) throw new InvalidOperationException("The Studio page did not crash.");
        }

        private sealed class Unsubscribe(Action action) : IDisposable { public void Dispose() => action(); }
    }
}
