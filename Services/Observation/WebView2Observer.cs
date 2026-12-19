using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace AutoWeaver.Services.Observation;

/// <summary>
/// Studio engine (WebView2): feeds an <see cref="ObservationHub"/> from the DevTools protocol's Network domain
/// (requests, responses, redirects, failures, cache and service-worker flags, WebSockets with the size of each message
/// the page sends (never its contents), event streams) and Log domain
/// (the browser's own reports: blocked requests, CSP and mixed-content violations, interventions). The page's full
/// console (the Runtime domain) is opt-in: enabling it can be detected by some websites. Page errors are reported by the
/// recorder's capture-phase listener instead. Created when the browser starts, disposed when it is released.
/// Frames from other websites (out-of-process iframes such as a payment form) and dedicated workers run in their own
/// targets: they are attached automatically (Target.setAutoAttach, flat sessions, never paused) and their requests and
/// WebSocket messages are observed too. A window the Studio opens for a popup is observed by its own instance
/// (<see cref="AttachPopupAsync"/>), linked to the step that opened it.
/// </summary>
public sealed class WebView2Observer : IAsyncDisposable
{
    public const string Engine = "studio";
    private CoreWebView2? _core;
    private readonly ObservationHub _hub;
    private readonly List<Action> _detach = new();
    private readonly HashSet<string> _domains = new(StringComparer.Ordinal);
    private bool _disposed;
    public int Events;
    /// <summary>For a popup window: its page key (requests are linked to the step that opened it) and id prefix.</summary>
    private readonly string? _popup;
    /// <summary>Child sessions attached (frames of other websites, workers), bounded.</summary>
    private readonly HashSet<string> _sessions = new(StringComparer.Ordinal);
    public int ChildSessions => _sessions.Count;

    private WebView2Observer(CoreWebView2 core, ObservationHub hub, string? popup = null) { _core = core; _hub = hub; _popup = popup; }

    /// <summary>
    /// Observes a popup window the Studio created (a hidden window for a download, or any other window it opens): its
    /// requests and WebSocket messages are linked to the step that was running when it opened. Leaves the main
    /// observer's capabilities and body reader alone. Dispose it when the window closes.
    /// </summary>
    public static async Task<WebView2Observer> AttachPopupAsync(CoreWebView2 core, ObservationHub hub, string pageKey)
    {
        hub.PageOpened(Engine, pageKey);
        var o = new WebView2Observer(core, hub, pageKey);
        try
        {
            o.Subscribe(hub, fullConsole: false);
            await o.Enable("Network", """{"maxTotalBufferSize":1000000,"maxResourceBufferSize":200000}""");
            await o.AttachChildTargetsAsync();
            return o;
        }
        catch { await o.DisposeAsync(); throw; }
    }

    /// <summary>Starts observing. <paramref name="fullConsole"/> also enables the page console (Runtime domain).</summary>
    public static async Task<WebView2Observer> AttachAsync(CoreWebView2 core, ObservationHub hub, bool fullConsole)
    {
        var o = new WebView2Observer(core, hub);
        hub.Capabilities["engine"] = "Studio (WebView2)";
        hub.Capabilities["network"] = "requests, responses, redirects, failures, cache and service-worker flags, initiator, WebSockets, event streams (main page and same-process frames)";
        hub.Capabilities["console"] = fullConsole ? "full page console and script errors (Runtime domain on)" : "script errors, unhandled rejections and browser reports (page console off: it can be detected by websites)";
        try
        {
            o.Subscribe(hub, fullConsole);
            // Bounded buffers inside the browser for response bodies (read only when a check needs one).
            await o.Enable("Network", """{"maxTotalBufferSize":8000000,"maxResourceBufferSize":1000000}""");
            await o.Enable("Log", "{}");
            if (fullConsole) await o.Enable("Runtime", "{}");
            if (await o.AttachChildTargetsAsync()) hub.Capabilities["network"] += "; frames of other websites and workers (attached automatically)";
            hub.BodyReader = o.ReadBodyAsync;
            return o;
        }
        catch { await o.DisposeAsync(); throw; }
    }

    /// <summary>A request id unique across this window's sessions (child targets number their requests independently).</summary>
    private string Id(JsonElement p, string? session) => (_popup != null ? _popup + ":" : "") + (string.IsNullOrEmpty(session) ? "" : session + ":") + p.GetProperty("requestId").GetString();
    private string Page => _popup != null ? "popup" : "main";

    /// <summary>
    /// Attaches frames of other websites and workers as they appear (flat sessions; never paused, so the page does not
    /// notice) and enables their Network domain. False when this runtime does not support it.
    /// </summary>
    private async Task<bool> AttachChildTargetsAsync()
    {
        try
        {
            await _core!.CallDevToolsProtocolMethodAsync("Target.setAutoAttach", """{"autoAttach":true,"waitForDebuggerOnStart":false,"flatten":true}""");
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>On the browser's thread (protocol events arrive there): the child session's network, and its own frames.</summary>
    private static async Task EnableSessionAsync(CoreWebView2 core, string session, bool frame)
    {
        try
        {
            await core.CallDevToolsProtocolMethodForSessionAsync(session, "Network.enable", """{"maxTotalBufferSize":1000000,"maxResourceBufferSize":200000}""");
            // Frames inside that frame are attached in turn.
            if (frame) await core.CallDevToolsProtocolMethodForSessionAsync(session, "Target.setAutoAttach", """{"autoAttach":true,"waitForDebuggerOnStart":false,"flatten":true}""");
        }
        catch (Exception) { }   // the frame went away, or the runtime refused: observation never disturbs the page
    }

    private void Subscribe(ObservationHub hub, bool fullConsole)
    {
        var o = this;
        o.On("Target.attachedToTarget", (p, parent) =>
        {
            var session = p.GetProperty("sessionId").GetString();
            var type = p.TryGetProperty("targetInfo", out var info) && info.TryGetProperty("type", out var t) ? t.GetString() : "";
            if (string.IsNullOrEmpty(session) || type is not ("iframe" or "worker" or "service_worker" or "shared_worker") || _core is not { } core) return;
            lock (_sessions) { if (_sessions.Count >= 64 || !_sessions.Add(session)) return; }
            _ = EnableSessionAsync(core, session, type == "iframe");
        });
        o.On("Target.detachedFromTarget", (p, _) => { if (p.TryGetProperty("sessionId", out var sid) && sid.GetString() is { } session) lock (_sessions) _sessions.Remove(session); });
        o.On("Network.requestWillBeSent", (p, session) =>
        {
            var id = o.Id(p, session);
            var request = p.GetProperty("request");
            var type = p.TryGetProperty("type", out var t) ? t.GetString() ?? "other" : "other";
            var initiator = p.TryGetProperty("initiator", out var i) && i.TryGetProperty("type", out var it) ? it.GetString() ?? "other" : "other";
            var documentUrl = p.TryGetProperty("documentURL", out var du) ? du.GetString() : null;
            if (documentUrl != null && type == "Document" && initiator == "other" && string.IsNullOrEmpty(session)) initiator = "user";
            // A document request's documentURL is its own address: the page that issued it is not known then.
            hub.RequestStarted(Engine, id, request.GetProperty("method").GetString() ?? "GET", request.GetProperty("url").GetString() ?? "", type, initiator, o.Page,
                documentUrl: type == "Document" ? null : documentUrl, openedPage: o._popup);
        });
        o.On("Network.responseReceived", (p, session) =>
        {
            var r = p.GetProperty("response");
            hub.ResponseReceived(Engine, o.Id(p, session), r.GetProperty("status").GetInt32(), r.TryGetProperty("statusText", out var st) ? st.GetString() ?? "" : "",
                r.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? "" : "",
                fromCache: Bool(r, "fromDiskCache") || Bool(r, "fromPrefetchCache"), fromServiceWorker: Bool(r, "fromServiceWorker"));
        });
        o.On("Network.requestServedFromCache", (p, session) => hub.ResponseReceived(Engine, o.Id(p, session), 200, "", "", fromCache: true));
        o.On("Network.loadingFinished", (p, session) => hub.RequestFinished(Engine, o.Id(p, session), p.TryGetProperty("encodedDataLength", out var b) ? (long)b.GetDouble() : null));
        o.On("Network.loadingFailed", (p, session) =>
        {
            var blocked = p.TryGetProperty("blockedReason", out var br) && br.ValueKind == JsonValueKind.String;
            hub.RequestFailed(Engine, o.Id(p, session), (p.TryGetProperty("errorText", out var e) ? e.GetString() : null) ?? "failed",
                cancelled: Bool(p, "canceled"), blocked: blocked);
        });
        o.On("Network.webSocketCreated", (p, session) => hub.RequestStarted(Engine, o.Id(p, session), "GET", p.GetProperty("url").GetString() ?? "", "websocket", "script", o.Page, openedPage: o._popup));
        o.On("Network.webSocketHandshakeResponseReceived", (p, session) => hub.ResponseReceived(Engine, o.Id(p, session), p.GetProperty("response").GetProperty("status").GetInt32(), "", ""));
        o.On("Network.webSocketClosed", (p, session) => hub.RequestFinished(Engine, o.Id(p, session)));
        o.On("Network.webSocketFrameError", (p, session) => hub.RequestFailed(Engine, o.Id(p, session), p.TryGetProperty("errorMessage", out var m) ? m.GetString() ?? "" : "WebSocket error"));
        // A message the page sent: its size only. The payload is measured and dropped, never stored or passed on.
        o.On("Network.webSocketFrameSent", (p, session) =>
        {
            if (!p.TryGetProperty("response", out var frame)) return;
            var opcode = frame.TryGetProperty("opcode", out var op) && op.TryGetDouble(out var code) ? (int)code : 1;
            if (opcode >= 8) return;   // close, ping and pong are the protocol's own frames
            var payload = frame.TryGetProperty("payloadData", out var data) ? data.GetString() ?? "" : "";
            hub.WebSocketMessageSent(Engine, o.Id(p, session), opcode == 2 ? Base64Length(payload) : System.Text.Encoding.UTF8.GetByteCount(payload), o._popup);
        });
        if (_popup != null) return;
        o.On("Log.entryAdded", (p, _) =>
        {
            var entry = p.GetProperty("entry");
            var where = entry.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
            if (entry.TryGetProperty("lineNumber", out var ln)) where += ":" + ln.GetInt32();
            hub.Console(Engine, entry.GetProperty("level").GetString() ?? "info", "browser", entry.GetProperty("text").GetString() ?? "", where);
        });
        if (fullConsole)
        {
            o.On("Runtime.consoleAPICalled", (p, _) =>
            {
                // Values as the protocol already rendered them (no getters are run, nothing is serialised by us).
                var parts = new List<string>();
                if (p.TryGetProperty("args", out var args))
                    foreach (var a in args.EnumerateArray().Take(10))
                        parts.Add(a.TryGetProperty("value", out var v) ? v.ToString() : a.TryGetProperty("description", out var d) ? d.GetString() ?? "" : a.TryGetProperty("type", out var ty) ? ty.GetString() ?? "" : "");
                var where = "";
                if (p.TryGetProperty("stackTrace", out var st) && st.TryGetProperty("callFrames", out var frames) && frames.GetArrayLength() > 0)
                    where = $"{frames[0].GetProperty("url").GetString()}:{frames[0].GetProperty("lineNumber").GetInt32() + 1}";
                hub.Console(Engine, p.GetProperty("type").GetString() ?? "log", "console", string.Join(" ", parts), where);
            });
            o.On("Runtime.exceptionThrown", (p, _) =>
            {
                var d = p.GetProperty("exceptionDetails");
                var text = d.TryGetProperty("exception", out var ex) && ex.TryGetProperty("description", out var desc) ? desc.GetString() ?? "" : d.GetProperty("text").GetString() ?? "";
                hub.Console(Engine, "error", "exception", text.Split('\n')[0], d.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "");
            });
        }
    }

    /// <summary>Decoded size of base64 text without decoding it.</summary>
    internal static long Base64Length(string base64)
    {
        var length = base64.Length;
        if (length == 0) return 0;
        var padding = base64.EndsWith("==", StringComparison.Ordinal) ? 2 : base64.EndsWith('=') ? 1 : 0;
        return length / 4 * 3 - padding;
    }

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>Handles a protocol event of the page or of an attached child session (its id is passed; empty for the page).</summary>
    private void On(string name, Action<JsonElement, string?> handle)
    {
        var receiver = _core!.GetDevToolsProtocolEventReceiver(name);
        EventHandler<CoreWebView2DevToolsProtocolEventReceivedEventArgs> handler = (_, e) =>
        {
            if (_disposed) return;
            Events++;
            try { using var doc = JsonDocument.Parse(e.ParameterObjectAsJson); string? session; try { session = e.SessionId; } catch (Exception) { session = null; } handle(doc.RootElement, session); }
            catch (Exception) { }   // observation never disturbs the browser
        };
        receiver.DevToolsProtocolEventReceived += handler;
        _detach.Add(() => receiver.DevToolsProtocolEventReceived -= handler);
    }

    private async Task Enable(string domain, string parameters)
    {
        await _core!.CallDevToolsProtocolMethodAsync(domain + ".enable", parameters);
        _domains.Add(domain);
    }

    private async Task<string?> ReadBodyAsync(ObservedRequest request, int maxBytes, CancellationToken ct)
    {
        if (_disposed || request.Engine != Engine || _core is not { } core) return null;
        // Bodies are read only from the page's own session (a child session's or a popup's request id has a prefix).
        if (request.Id.Contains(':') || request.IsSocketMessage) return null;
        var raw = await core.CallDevToolsProtocolMethodAsync("Network.getResponseBody", JsonSerializer.Serialize(new { requestId = request.Id })).WaitAsync(TimeSpan.FromSeconds(5), ct);
        using var doc = JsonDocument.Parse(raw);
        var body = doc.RootElement.GetProperty("body").GetString() ?? "";
        if (doc.RootElement.TryGetProperty("base64Encoded", out var b64) && b64.ValueKind == JsonValueKind.True)
        {
            var bytes = Convert.FromBase64String(body);
            body = System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, maxBytes));
        }
        return body.Length > maxBytes ? body[..maxBytes] : body;
    }

    /// <summary>
    /// Removes every handler and lets go of the browser, synchronously. Called when the browser is released, so the
    /// domains are not switched off: a protocol call to a closing browser may never complete, and a pending call would
    /// keep this observer, and with it the browser objects and their process handle, alive (verified: +2 Process handles
    /// per restart when the domains were disabled here).
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        foreach (var d in _detach) try { d(); } catch (Exception) { }
        _detach.Clear(); _domains.Clear(); lock (_sessions) _sessions.Clear();
        if (_hub.BodyReader == ReadBodyAsync) _hub.BodyReader = null;
        _core = null;
        return ValueTask.CompletedTask;
    }
}
