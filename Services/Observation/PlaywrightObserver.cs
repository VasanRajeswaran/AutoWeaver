using Microsoft.Playwright;

namespace AutoWeaver.Services.Observation;

/// <summary>
/// Background engine (Patchright / Chrome for Testing): feeds an <see cref="ObservationHub"/> from the browser
/// context's request, response, finished and failed events (every page of the context: the main page, popups and other
/// tabs), each page's WebSocket (its handshake and the size of each message it sends, never the contents), console and
/// page-error events, and
/// (for page errors, where console events are unavailable) a capture-phase error listener installed at document
/// creation. Every handler is removed on <see cref="DisposeAsync"/>; response bodies are read only on demand, bounded.
/// </summary>
public sealed class PlaywrightObserver : IAsyncDisposable
{
    public const string Engine = "background";
    private readonly IBrowserContext _context;
    private readonly ObservationHub _hub;
    private readonly List<Action> _detach = new();
    private readonly Dictionary<IPage,Action> _pageSubscriptions = new(ReferenceEqualityComparer.Instance);
    internal int WatchedPageCount { get { lock (_gate) return _pageSubscriptions.Count; } }
    private readonly Dictionary<IRequest, string> _ids = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, IResponse> _responses = new(StringComparer.Ordinal);
    private readonly Queue<string> _responseOrder = new();
    private readonly HashSet<IRequest> _redirecting = new(ReferenceEqualityComparer.Instance);
    private readonly object _gate = new();
    private readonly string _errorStore = "__aw" + Guid.NewGuid().ToString("N")[..12];
    private readonly Func<IPage, string> _pageAlias;
    /// <summary>A stable key per page, for linking an unclaimed popup's traffic to the step that opened it.</summary>
    private readonly Dictionary<IPage, string> _pageKeys = new(ReferenceEqualityComparer.Instance);
    private volatile bool _disposed;
    private long _next;
    private readonly string _session = Guid.NewGuid().ToString("N") + "-";
    public int ConsoleEvents, PageErrorEvents, ScriptErrorReports;
    private bool[] _worldOrder = [false, true];

    private PlaywrightObserver(IBrowserContext context, ObservationHub hub, Func<IPage, string> pageAlias) { _context = context; _hub = hub; _pageAlias = pageAlias; }

    /// <summary>
    /// Attaches to every page of the context. <paramref name="pageErrorInitScript"/> (the default, workflow runs) adds the
    /// page-error listener at document creation. Patchright injects init scripts by intercepting each document response,
    /// which holds back a download started by a navigation until it has been fetched completely; agent sessions
    /// therefore pass false and add the listener with <see cref="EnsureErrorListenerAsync"/> when they act on a page.
    /// </summary>
    public static async Task<PlaywrightObserver> AttachAsync(IBrowserContext context, ObservationHub hub, Func<IPage, string>? pageAlias = null, bool pageErrorInitScript = true)
    {
        var observer = new PlaywrightObserver(context, hub, pageAlias ?? (_ => "main"));
        hub.Capabilities["engine"] = "Background (Patchright, Chrome for Testing)";
        hub.Capabilities["network"] = "requests, responses, redirects, failures, WebSockets (handshake and the size of each message sent) of every page and popup of the browser context; initiator is inferred from the request type";
        EventHandler<IRequest> request = (_, r) => observer.OnRequest(r);
        EventHandler<IResponse> response = (_, r) => observer.OnResponse(r);
        EventHandler<IRequest> finished = (_, r) => observer.OnFinished(r);
        EventHandler<IRequest> failed = (_, r) => observer.OnFailed(r);
        EventHandler<IPage> page = (_, p) => observer.Watch(p, opened: true);
        try
        {
            observer._detach.Add(() => context.Request -= request);
            observer._detach.Add(() => context.Response -= response);
            observer._detach.Add(() => context.RequestFinished -= finished);
            observer._detach.Add(() => context.RequestFailed -= failed);
            observer._detach.Add(() => context.Page -= page);
            context.Request += request; context.Response += response; context.RequestFinished += finished; context.RequestFailed += failed; context.Page += page;
            if (pageErrorInitScript) await context.AddInitScriptAsync(observer.ErrorListenerScript);
            else hub.Capabilities["console"] = "script errors and unhandled rejections from the moment AutoWeaver first works on each page (error listener added then, not at document creation, so a download is never held back)";
            foreach (var existing in context.Pages) observer.Watch(existing, opened: false);
            hub.BodyReader = observer.ReadBodyAsync;
            return observer;
        }
        catch
        {
            // The caller cannot dispose an observer that never finished attaching.
            await observer.DisposeAsync();
            throw;
        }
    }

    /// <summary>The page-error listener (a closure-held store under a random name, read at step boundaries).</summary>
    private string ErrorListenerScript => $$"""
            (() => { try {
              if (window['{{_errorStore}}']) return;
              const store = []; let n = 0;
              Object.defineProperty(window, '{{_errorStore}}', { value: () => store.splice(0), enumerable: false });
              const add = (kind, text, where) => { if (n++ < 50) store.push([kind, String(text).slice(0, 2000), String(where || '').slice(0, 500)]); };
              window.addEventListener('error', e => { if (e instanceof ErrorEvent) add('exception', e.message, (e.filename || '') + (e.lineno ? ':' + e.lineno + ':' + e.colno : '')); }, true);
              window.addEventListener('unhandledrejection', e => { let t; try { const r = e.reason; t = r instanceof Error ? r.name + ': ' + r.message : typeof r === 'string' ? r : Object.prototype.toString.call(r); } catch (_) { t = 'unknown reason'; } add('rejection', t, ''); }, true);
            } catch (_) {} })();
            """;

    /// <summary>Adds the page-error listener to the page now (it ignores a second call); errors from this moment on are kept.</summary>
    public async Task EnsureErrorListenerAsync(IPage page)
    {
        var script = "() => { " + ErrorListenerScript + " }";
        foreach (var isolated in _worldOrder)
        {
            try { await page.EvaluateAsync(script, null, isolated).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception ex) when (ex is PlaywrightException or TimeoutException) { }
        }
    }

    private string KeyOf(IPage page)
    {
        lock (_gate)
        {
            if (_pageKeys.TryGetValue(page, out var key)) return key;
            key = "pw-page-" + _session + Interlocked.Increment(ref _next);
            _pageKeys[page] = key;
            if (_pageKeys.Count > 200) foreach (var closed in _pageKeys.Keys.Where(p => p.IsClosed).ToList()) _pageKeys.Remove(closed);
            return key;
        }
    }

    /// <summary>The page's key when it is a popup or tab no step has taken over (its traffic belongs to the step that opened it).</summary>
    private string? Unclaimed(IPage page)
    {
        try { return _pageAlias(page) == "popup" ? KeyOf(page) : null; } catch (Exception) { return null; }
    }

    private void Watch(IPage page, bool opened)
    {
        if (_disposed || page.IsClosed) return;
        // A page that appears during a step was opened by it (a popup, a target=_blank link, window.open).
        if (opened) _hub.PageOpened(Engine, KeyOf(page));
        EventHandler<IConsoleMessage> console = (_, m) =>
        {
            Interlocked.Increment(ref ConsoleEvents);
            string text; try { text = m.Text; } catch (Exception) { text = "(unreadable message)"; }
            _hub.Console(Engine, m.Type, "console", text, m.Location, _pageAlias(page));
        };
        EventHandler<string> error = (_, message) => { Interlocked.Increment(ref PageErrorEvents); _hub.Console(Engine, "error", "exception", message, "", _pageAlias(page)); };
        EventHandler<IWebSocket> socket = (_, ws) =>
        {
            var id = "ws-" + _session + Interlocked.Increment(ref _next);
            string? documentUrl; try { documentUrl = page.Url; } catch (Exception) { documentUrl = null; }
            _hub.RequestStarted(Engine, id, "GET", ws.Url, "websocket", "script", _pageAlias(page), documentUrl: documentUrl, openedPage: Unclaimed(page));
            _hub.ResponseReceived(Engine, id, 101, "Switching Protocols", "");
            ws.Close += (_, _) => _hub.RequestFinished(Engine, id);
            ws.SocketError += (_, e) => _hub.RequestFailed(Engine, id, e);
            // Each message the page sends: its size only (the frame's contents are never kept or passed on).
            ws.FrameSent += (_, frame) =>
            {
                if (_disposed) return;
                try
                {
                    long size = frame.Binary is { } binary ? binary.Length : System.Text.Encoding.UTF8.GetByteCount(frame.Text ?? "");
                    _hub.WebSocketMessageSent(Engine, id, size, Unclaimed(page));
                }
                catch (Exception) { }   // observation never disturbs a run
            };
        };
        void Detach()
        {
            page.Close -= Closed;
            page.Console -= console;
            page.PageError -= error;
            page.WebSocket -= socket;
        }
        void Closed(object? sender, IPage target)
        {
            lock (_gate)
            {
                _pageKeys.Remove(page);
                if (!_pageSubscriptions.Remove(page)) return;
            }
            try { Detach(); } catch (Exception) { }
        }
        lock (_gate)
        {
            if (_disposed || !_pageSubscriptions.TryAdd(page, Detach)) return;
            page.Console += console;
            page.PageError += error;
            page.WebSocket += socket;
            page.Close += Closed;
        }
        if (page.IsClosed) Closed(null, page);
    }

    private string IdFor(IRequest request)
    {
        lock (_gate)
        {
            if (_ids.TryGetValue(request, out var id)) return id;
            // A redirect continues the request it came from (one entry with its chain).
            if (request.RedirectedFrom is { } from && _ids.TryGetValue(from, out var previous)) { _ids[request] = previous; return previous; }
            id = "r" + _session + Interlocked.Increment(ref _next);
            _ids[request] = id;
            if (_ids.Count > 4000) foreach (var old in _ids.Keys.Take(1000).ToList()) _ids.Remove(old);
            return id;
        }
    }

    private void OnRequest(IRequest request)
    {
        try
        {
            var type = request.ResourceType;
            var initiator = request.IsNavigationRequest ? "user" : type is "xhr" or "fetch" or "eventsource" or "websocket" ? "script" : "parser";
            string page; string? documentUrl = null; string? unclaimed = null;
            try
            {
                var frame = request.Frame;
                page = frame.Page is { } p ? _pageAlias(p) : "main";
                documentUrl = frame.Url;
                if (frame.Page is { } owner) unclaimed = Unclaimed(owner);
            }
            catch (Exception) { page = "service worker"; }
            _hub.RequestStarted(Engine, IdFor(request), request.Method, request.Url, type, initiator, page, documentUrl: documentUrl, openedPage: unclaimed);
        }
        catch (Exception) { }   // observation never disturbs a run
    }

    private void OnResponse(IResponse response)
    {
        try
        {
            var id = IdFor(response.Request);
            if (response.Status is >= 300 and < 400 && response.Headers.ContainsKey("location")) { lock (_gate) _redirecting.Add(response.Request); return; }
            response.Headers.TryGetValue("content-type", out var type);
            _hub.ResponseReceived(Engine, id, response.Status, response.StatusText, (type ?? "").Split(';')[0].Trim(), fromServiceWorker: response.FromServiceWorker);
            lock (_gate)
            {
                _responses[id] = response; _responseOrder.Enqueue(id);
                while (_responseOrder.Count > 300) _responses.Remove(_responseOrder.Dequeue());
            }
        }
        catch (Exception) { }
    }

    private void OnFinished(IRequest request)
    {
        try
        {
            lock (_gate) if (_redirecting.Remove(request)) return;   // the redirect's next hop continues this entry
            _hub.RequestFinished(Engine, IdFor(request));
        }
        catch (Exception) { }
    }

    private void OnFailed(IRequest request)
    {
        try
        {
            var failure = request.Failure ?? "failed";
            _hub.RequestFailed(Engine, IdFor(request), failure, cancelled: failure.Contains("ERR_ABORTED", StringComparison.Ordinal),
                blocked: failure.Contains("ERR_BLOCKED", StringComparison.Ordinal) || failure.Contains("ERR_ACCESS_DENIED", StringComparison.Ordinal));
        }
        catch (Exception) { }
    }

    private async Task<string?> ReadBodyAsync(ObservedRequest request, int maxBytes, CancellationToken ct)
    {
        IResponse? response;
        lock (_gate) _responses.TryGetValue(request.Id, out response);
        if (response == null) return null;
        if (response.Headers.TryGetValue("content-length", out var length) && long.TryParse(length, out var n) && n > maxBytes) return null;
        var bytes = await response.BodyAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
        return System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, maxBytes));
    }

    /// <summary>Moves page errors reported since the last call into the hub (call at step boundaries).</summary>
    public async Task CollectPageErrorsAsync(IPage page)
    {
        try
        {
            // Init scripts run in the page's own world; Patchright evaluates in an isolated world unless asked otherwise.
            var expression = $"() => (window['{_errorStore}'] ? window['{_errorStore}']() : null)";
            string[][]? items = null;
            foreach (var isolated in _worldOrder)
            {
                try { items = await page.EvaluateAsync<string[][]?>(expression, null, isolated).WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (PlaywrightException) { items = null; }
                if (items == null) continue;
                if (_worldOrder[0] != isolated) _worldOrder = [isolated, !isolated];
                _hub.Capabilities["console"] = "script errors and unhandled rejections (error listener, read from the " + (isolated ? "isolated" : "page") + " world); the page console is not available in this engine (Patchright disables it to stay undetectable)";
                break;
            }
            if (items == null) return;
            foreach (var item in items.Where(i => i.Length >= 3))
            {
                Interlocked.Increment(ref ScriptErrorReports);
                _hub.Console(Engine, "error", item[0] == "rejection" ? "rejection" : "exception", item[1], item[2], _pageAlias(page));
            }
        }
        catch (Exception) { }   // a page that is navigating or closed has nothing to collect
    }

    public ValueTask DisposeAsync()
    {
        List<Action> detach;
        _disposed = true;
        lock (_gate)
        {
            detach = _detach.Concat(_pageSubscriptions.Values).ToList();
            _detach.Clear(); _pageSubscriptions.Clear();
            _ids.Clear(); _responses.Clear(); _responseOrder.Clear(); _redirecting.Clear(); _pageKeys.Clear();
        }
        foreach (var d in detach) try { d(); } catch (Exception) { }
        if (_hub.BodyReader == ReadBodyAsync) _hub.BodyReader = null;
        return ValueTask.CompletedTask;
    }
}
