using System.Text.Json;

namespace AutoWeaver.Services.Observation;

/// <summary>How a request ended. An HTTP error status is a completed transaction; a transport error never got a response.</summary>
public enum RequestOutcome { Pending, Completed, HttpError, TransportError, Cancelled, Blocked }

/// <summary>How strongly a request is linked to the workflow action that preceded it.</summary>
public static class Correlation
{
    public const string None = "";
    /// <summary>A navigation or request started by the action itself (the page's document after a click, a form post).</summary>
    public const string Likely = "likely";
    /// <summary>Started during the action's window by page script; not proven to be caused by it.</summary>
    public const string Possible = "possible";
    /// <summary>A repeating request the page was already making before the action (polling): not linked.</summary>
    public const string Background = "background";
}

/// <summary>One observed network request. URLs and texts are redacted when recorded; nothing secret is kept.</summary>
public sealed class ObservedRequest
{
    public long Seq { get; init; }
    public string Engine { get; init; } = "";
    public string Id { get; init; } = "";
    public string Page { get; set; } = "main";
    public DateTimeOffset Started { get; init; }
    public DateTimeOffset? Finished { get; set; }
    /// <summary>When the response status arrived (the page's fetch resolves then; the body may finish later or never be read).</summary>
    public DateTimeOffset? Responded { get; set; }
    public double? DurationMs => Finished is { } f ? Math.Round((f - Started).TotalMilliseconds, 1) : null;
    public string Method { get; init; } = "GET";
    private string _url = "";
    private string? _endpoint;
    /// <summary>Redacted URL (no fragment, user info or secret values).</summary>
    public string Url { get => _url; set { _url = value; _endpoint = null; } }
    public string Origin { get; set; } = "";
    /// <summary>document, stylesheet, image, media, font, script, xhr, fetch, eventsource, websocket, preflight, ping, other.</summary>
    public string ResourceType { get; init; } = "other";
    public int? Status { get; set; }
    public string StatusText { get; set; } = "";
    public string? Failure { get; set; }
    public RequestOutcome Outcome { get; set; }
    public List<string> Redirects { get; } = new();
    public bool FromCache { get; set; }
    public bool FromServiceWorker { get; set; }
    public string MimeType { get; set; } = "";
    public long? Bytes { get; set; }
    /// <summary>parser, script, user (navigation from the address bar or a workflow), preflight, other.</summary>
    public string Initiator { get; init; } = "other";
    public string? StepId { get; set; }
    public string? StepLabel { get; set; }
    public string CorrelationLevel { get; set; } = Correlation.None;
    public bool LongLived => ResourceType is "websocket" or "eventsource";
    /// <summary>Origin of the document (page or frame) that issued the request; empty when the engine did not say.</summary>
    public string DocumentOrigin { get; set; } = "";
    /// <summary>The kind of the step this observation is linked to (for the action-safety rules).</summary>
    public string? StepKind { get; set; }
    /// <summary>Whether the linked step's control reads like an order, payment or submission (no name-based exemption then).</summary>
    public bool StepConsequential { get; set; }
    /// <summary>
    /// For a "websocket-message" entry: how many messages the page sent over that socket during the step. For a
    /// "websocket" entry: how many it sent in all. Sizes and times only; message contents are never read or kept.
    /// </summary>
    public int Messages { get; set; }
    /// <summary>Messages a page sent over a WebSocket during one step (one entry per socket and step).</summary>
    public bool IsSocketMessage => ResourceType == "websocket-message";
    /// <summary>A bounded, redacted preview of the response body, read only when a check needed it.</summary>
    public string? Preview { get; set; }
    /// <summary>"method origin path": the endpoint, used to recognise repeating requests.</summary>
    public string Endpoint => _endpoint ??= Method + " " + EndpointPath(_url);
    internal static string EndpointPath(string url) { var q = url.IndexOf('?'); return q < 0 ? url : url[..q]; }
    public bool IsSettled => Outcome != RequestOutcome.Pending;
}

/// <summary>A message the page or browser reported: console output, an uncaught exception, an unhandled promise rejection, a browser warning.</summary>
public sealed class ObservedConsole
{
    public long Seq { get; init; }
    public string Engine { get; init; } = "";
    public string Page { get; init; } = "main";
    public DateTimeOffset Time { get; init; }
    /// <summary>debug, info, log, warning, error.</summary>
    public string Level { get; init; } = "log";
    /// <summary>console, exception, rejection, browser (network/security/intervention reports from the browser itself).</summary>
    public string Source { get; init; } = "console";
    public string Text { get; init; } = "";
    public string Location { get; init; } = "";
    public string? StepId { get; set; }
    public string? StepLabel { get; set; }
}

/// <summary>
/// Something the run or the browser did, for the execution timeline: a step starting or ending, a page navigation, a
/// popup, a download, a website dialog. Texts are redacted and masked when recorded.
/// </summary>
public sealed class ObservedMark
{
    public long Seq { get; init; }
    public string Engine { get; init; } = "";
    public string Page { get; init; } = "main";
    public DateTimeOffset Time { get; init; }
    /// <summary>step, navigation, page, download, dialog.</summary>
    public string Kind { get; init; } = "";
    public string Text { get; init; } = "";
    /// <summary>For steps: started, passed, failed, stopped, skipped. For navigations: ok or the error.</summary>
    public string Status { get; init; } = "";
    public string? StepId { get; init; }
    public string? StepLabel { get; init; }
}

/// <summary>
/// One place where both browser engines report network and runtime observations. Bounded (oldest entries are dropped),
/// thread-safe, redacting at the door, and able to link observations to the workflow action that caused them.
/// Engine adapters feed it; waits, failure diagnosis and the Network &amp; Console panel read it.
/// </summary>
public sealed class ObservationHub
{
    private readonly object _gate = new();
    private readonly LinkedList<ObservedRequest> _requests = new();
    private readonly Dictionary<string, ObservedRequest> _byId = new(StringComparer.Ordinal);
    private readonly LinkedList<ObservedConsole> _console = new();
    /// <summary>The last few requests of each endpoint (newest last), for recognising repetition cheaply.</summary>
    private readonly Dictionary<string, Queue<ObservedRequest>> _recentByEndpoint = new(StringComparer.Ordinal);
    private int _insertsSincePrune;
    private readonly List<(Func<ObservedRequest, bool> Match, TaskCompletionSource<ObservedRequest> Done)> _waiters = new();
    private long _seq;
    private readonly List<string> _secrets = new();
    private readonly HashSet<string> _runOnlySecrets = new(StringComparer.Ordinal);

    /// <summary>A value of this run that must never appear in observations (a sensitive input, a runtime variable).</summary>
    public void AddSecret(string? value) => RegisterSecret(value, false);
    internal void AddRunSecret(string? value) => RegisterSecret(value, true);
    private void RegisterSecret(string? value, bool runOnly)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 4 || value.StartsWith("{{", StringComparison.Ordinal)) return;
        lock (_gate)
        {
            if (!runOnly) _runOnlySecrets.Remove(value);
            if (_secrets.Contains(value)) return;
            if (runOnly) _runOnlySecrets.Add(value);
            _secrets.Add(value);
            _secrets.Sort((a, b) => b.Length.CompareTo(a.Length));
        }
    }

    // Called only after all repetitions and their observers have finished.
    // Existing history is already masked. Keep caller-supplied masks intact.
    internal void EndBrowserSession()
    {
        lock (_gate)
        {
            _secrets.RemoveAll(_runOnlySecrets.Contains);
            _runOnlySecrets.Clear();
            _action = _lastAction = null;
        }
    }

    /// <summary>Masks this run's sensitive values (and redaction patterns) in text shown to the person.</summary>
    public string MaskText(string text) { lock (_gate) return Redaction.Text(Mask(text)); }

    private string Mask(string text)
    {
        foreach (var secret in _secrets)
        {
            if (text.Contains(secret, StringComparison.Ordinal)) text = text.Replace(secret, Redaction.Mask, StringComparison.Ordinal);
            var escaped = Uri.EscapeDataString(secret);
            if (escaped != secret && text.Contains(escaped, StringComparison.OrdinalIgnoreCase)) text = text.Replace(escaped, Redaction.Mask, StringComparison.OrdinalIgnoreCase);
        }
        return text;
    }
    private ActionWindow? _action;
    private ActionWindow? _lastAction;
    private static readonly HashSet<string> PassiveKinds = new(StringComparer.Ordinal)
        { "wait", "waitFor", "waitHidden", "waitText", "waitUrl", "assertText", "extract", "manual", "screenshot", "condition", "setVariable" };
    public int MaxRequests { get; }
    public int MaxConsole { get; }
    public long DroppedRequests { get; private set; }
    public long DroppedConsole { get; private set; }
    /// <summary>Raised (on the reporting thread) after any change; listeners must be cheap or throttle themselves.</summary>
    public event Action? Changed;
    /// <summary>Reads a bounded response body for a request still known to the engine adapter; null when unavailable.</summary>
    public Func<ObservedRequest, int, CancellationToken, Task<string?>>? BodyReader { get; set; }
    /// <summary>What this engine can observe (for the panel and the documentation of engine differences).</summary>
    public Dictionary<string, string> Capabilities { get; } = new(StringComparer.Ordinal);
    /// <summary>A clock for tests.</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>How long after an action ends its late requests (async UI updates) are still linked to it.</summary>
    public TimeSpan SettleWindow { get; set; } = TimeSpan.FromSeconds(3);

    private sealed record ActionWindow(string StepId, string Label, string Kind, DateTimeOffset Started, DateTimeOffset? Ended, HashSet<string> PollingEndpoints, bool Consequential);

    /// <summary>How long a page a step opened (and no step has taken over) has its requests and messages linked to that step.</summary>
    public TimeSpan PopupWindow { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>Pages opened during a step ("engine:page key"), with the step's window and when they opened (bounded).</summary>
    private readonly Dictionary<string, (ActionWindow Window, DateTimeOffset At)> _openers = new(StringComparer.Ordinal);
    /// <summary>The last messages each WebSocket sent (time and size only), for recognising its heartbeat.</summary>
    private readonly Dictionary<string, Queue<(DateTimeOffset At, long Bytes)>> _socketSends = new(StringComparer.Ordinal);
    /// <summary>The open "messages sent during this step" entry of each socket and step.</summary>
    private readonly Dictionary<string, ObservedRequest> _messageEntries = new(StringComparer.Ordinal);
    private long _messageIds;

    private readonly LinkedList<ObservedMark> _marks = new();
    public int MaxMarks { get; }
    public long DroppedMarks { get; private set; }

    public ObservationHub(int maxRequests = 2000, int maxConsole = 1000, int maxMarks = 1000) { MaxRequests = maxRequests; MaxConsole = maxConsole; MaxMarks = maxMarks; }

    /// <summary>The sequence number of the newest observation (a point to compare later observations with).</summary>
    public long LastSeq { get { lock (_gate) return _seq; } }

    // ------------------------------------------------------------------ timeline marks

    /// <summary>Records a timeline mark (redacted and masked). Linked to the current action when there is one.</summary>
    public void Mark(string engine, string kind, string text, string status = "", string page = "main", string? stepId = null, string? stepLabel = null)
    {
        lock (_gate)
        {
            var window = stepId == null ? _action : null;
            _marks.AddLast(new ObservedMark
            {
                Seq = ++_seq, Engine = engine, Page = page, Time = Now(), Kind = kind, Text = Mask(kind == "navigation" ? Redaction.Url(text) : Redaction.Text(text, 300)),
                Status = Redaction.Text(status, 200), StepId = stepId ?? window?.StepId, StepLabel = stepLabel != null ? Mask(Redaction.Text(stepLabel, 120)) : window?.Label
            });
            while (_marks.Count > MaxMarks) { _marks.RemoveFirst(); DroppedMarks++; }
            Raise();
        }
    }

    /// <summary>A workflow step ended (passed, failed, stopped, skipped), for the timeline.</summary>
    public void StepEnded(string engine, string stepId, string label, string kind, string status, string detail = "") =>
        Mark(engine, "step", kind + (detail.Length > 0 ? " · " + detail : ""), status.ToLowerInvariant(), stepId: stepId, stepLabel: label);

    public IReadOnlyList<ObservedMark> Marks() { lock (_gate) return _marks.ToList(); }

    // ------------------------------------------------------------------ actions (correlation)

    /// <summary>
    /// A workflow action starts. Requests begun from now until it ends (and its settle window) are linked to it unless
    /// they are long-lived connections or a repeating endpoint the page was already polling before the action.
    /// </summary>
    public void BeginAction(string stepId, string label, string kind)
    {
        lock (_gate)
        {
            var now = Now();
            // Waits and checks are not actions: they cause nothing, so they open no window (an earlier action's settle
            // window still covers its late consequences).
            AddStepStart(stepId, label, kind, now);
            if (PassiveKinds.Contains(kind)) { if (_action != null) _lastAction = _action with { Ended = now }; _action = null; return; }
            _action = new ActionWindow(stepId, Mask(Redaction.Text(label, 120)), kind, now, null, PollingEndpointsBefore(now), ActionSafety.LooksConsequential(label, kind));
        }
    }

    /// <summary>The drop counters when each recent step began (bounded): whether a step's evidence is complete.</summary>
    private readonly Dictionary<string, long> _dropsAtStart = new(StringComparer.Ordinal);
    private readonly Queue<string> _dropOrder = new();
    /// <summary>When each recent step last began (a step that runs again in a later repetition starts afresh).</summary>
    private readonly Dictionary<string, DateTimeOffset> _stepStarts = new(StringComparer.Ordinal);

    /// <summary>
    /// A page (popup, new tab, hidden window) opened: when it opens during a step (or its settle window), that step is
    /// remembered as its opener. Requests and WebSocket messages of the page while no step has taken it over are then
    /// linked to the opener for <see cref="PopupWindow"/>, even after the opener ended (a popup that sends the order
    /// seconds later is that step's doing).
    /// </summary>
    public void PageOpened(string engine, string pageKey)
    {
        lock (_gate)
        {
            var now = Now();
            var window = _action ?? (_lastAction is { Ended: { } ended } last && now - ended <= SettleWindow ? last : null);
            if (window == null) return;
            _openers[engine + ":" + pageKey] = (window, now);
            if (_openers.Count > 64) _openers.Remove(_openers.MinBy(o => o.Value.At).Key);
            _marks.AddLast(new ObservedMark { Seq = ++_seq, Engine = engine, Time = now, Kind = "page", Text = "page opened by this step", Page = pageKey, StepId = window.StepId, StepLabel = window.Label });
            while (_marks.Count > MaxMarks) { _marks.RemoveFirst(); DroppedMarks++; }
            Raise();
        }
    }

    /// <summary>The action an observation at <paramref name="at"/> belongs to: an unclaimed page's opener, else the running action or the last one's settle window.</summary>
    private ActionWindow? WindowAt(DateTimeOffset at, string? openedPage)
    {
        if (openedPage != null && _openers.TryGetValue(openedPage, out var opened) && at - opened.At <= PopupWindow && at >= opened.Window.Started) return opened.Window;
        return _action ?? (_lastAction is { Ended: { } ended } last && at - ended <= SettleWindow ? last : null);
    }

    /// <summary>The requests linked to the latest run of a step (earlier repetitions of the same step are left out).</summary>
    public IReadOnlyList<ObservedRequest> RequestsForLatest(string stepId)
    {
        lock (_gate)
        {
            var since = _stepStarts.TryGetValue(stepId, out var s) ? s : DateTimeOffset.MinValue;
            return _requests.Where(r => r.StepId == stepId && r.Started >= since).ToList();
        }
    }

    /// <summary>
    /// The page sent a message over a WebSocket (only its size is passed; contents are never read). A message sent
    /// during a step is linked to it, one entry per socket and step counting messages and bytes; the socket's own
    /// heartbeat (small messages of one size it was already sending at a steady rhythm before the step) is not.
    /// </summary>
    public void WebSocketMessageSent(string engine, string socketId, long bytes, string? openedPage = null)
    {
        lock (_gate)
        {
            var now = Now();
            var key = engine + ":" + socketId;
            _byId.TryGetValue(key, out var socket);
            if (socket != null) socket.Messages++;
            if (!_socketSends.TryGetValue(key, out var recent))
            {
                if (_socketSends.Count >= 256) _socketSends.Remove(_socketSends.MinBy(e => e.Value.Count == 0 ? DateTimeOffset.MinValue : e.Value.Last().At).Key);
                _socketSends[key] = recent = new Queue<(DateTimeOffset, long)>();
            }
            var window = WindowAt(now, openedPage == null ? null : engine + ":" + openedPage);
            var heartbeat = window != null && IsHeartbeat(recent, bytes, window.Started);
            recent.Enqueue((now, bytes)); while (recent.Count > 16) recent.Dequeue();
            if (window == null || heartbeat || now < window.Started) { Raise(); return; }
            var entryKey = key + "|" + window.StepId + "|" + window.Started.UtcTicks;
            if (_messageEntries.TryGetValue(entryKey, out var entry) && _byId.ContainsKey(entry.Engine + ":" + entry.Id))
            {
                entry.Messages++; entry.Bytes = (entry.Bytes ?? 0) + bytes; entry.Finished = now;
                Raise(); return;
            }
            entry = new ObservedRequest
            {
                Seq = ++_seq, Engine = engine, Id = socketId + "#m" + (++_messageIds), Page = socket?.Page ?? "main", Started = now, Finished = now, Method = "SEND",
                Url = socket?.Url ?? "(a WebSocket opened before observation started)", Origin = socket?.Origin ?? "", DocumentOrigin = socket?.DocumentOrigin ?? "",
                ResourceType = "websocket-message", Initiator = "script", Outcome = RequestOutcome.Completed, Messages = 1, Bytes = bytes,
                StepId = window.StepId, StepLabel = window.Label, StepKind = window.Kind, StepConsequential = window.Consequential,
                CorrelationLevel = now - window.Started <= TimeSpan.FromSeconds(2) ? Correlation.Likely : Correlation.Possible
            };
            if (_messageEntries.Count >= 256) foreach (var stale in _messageEntries.Where(e => !_byId.ContainsKey(e.Value.Engine + ":" + e.Value.Id)).Select(e => e.Key).ToList()) _messageEntries.Remove(stale);
            if (_messageEntries.Count >= 256) _messageEntries.Remove(_messageEntries.MinBy(e => e.Value.Seq).Key);
            _messageEntries[entryKey] = entry;
            Append(entry);
            Raise();
        }
    }

    /// <summary>
    /// A heartbeat: a small message (at most 64 bytes) of exactly the size the socket already sent at least twice, at
    /// least 300 ms apart, in the 90 s before the step began. Anything else sent during a step counts as the step's.
    /// </summary>
    private static bool IsHeartbeat(Queue<(DateTimeOffset At, long Bytes)> recent, long bytes, DateTimeOffset actionStarted)
    {
        if (bytes > 64) return false;
        DateTimeOffset? first = null, last = null; var count = 0;
        foreach (var (at, size) in recent)
        {
            if (size != bytes || at >= actionStarted || at < actionStarted - TimeSpan.FromSeconds(90)) continue;
            count++; first ??= at; last = at;
        }
        return count >= 2 && last - first >= TimeSpan.FromMilliseconds(300);
    }

    private void Append(ObservedRequest request)
    {
        _requests.AddLast(request); _byId[request.Engine + ":" + request.Id] = request;
        while (_requests.Count > MaxRequests) { _byId.Remove(_requests.First!.Value.Engine + ":" + _requests.First.Value.Id); _requests.RemoveFirst(); DroppedRequests++; }
    }

    /// <summary>Whether the buffers discarded observations since this step began: its evidence may be incomplete.</summary>
    public bool DroppedSince(string stepId)
    {
        lock (_gate) return _dropsAtStart.TryGetValue(stepId, out var at) && DroppedRequests + DroppedConsole > at;
    }

    private void AddStepStart(string stepId, string label, string kind, DateTimeOffset now)
    {
        if (!_dropsAtStart.ContainsKey(stepId)) { _dropOrder.Enqueue(stepId); while (_dropOrder.Count > 256) { var old = _dropOrder.Dequeue(); _dropsAtStart.Remove(old); _stepStarts.Remove(old); } }
        _dropsAtStart[stepId] = DroppedRequests + DroppedConsole;
        _stepStarts[stepId] = now;
        _marks.AddLast(new ObservedMark { Seq = ++_seq, Time = now, Kind = "step", Text = kind, Status = "started", StepId = stepId, StepLabel = Mask(Redaction.Text(label, 120)) });
        while (_marks.Count > MaxMarks) { _marks.RemoveFirst(); DroppedMarks++; }
    }

    public void EndAction()
    {
        lock (_gate)
        {
            if (_action == null) return;
            _lastAction = _action with { Ended = Now() };
            _action = null;
        }
    }

    /// <summary>Endpoints requested at least twice in the 30 s before an action, at least 300 ms apart: the page's own polling.</summary>
    private HashSet<string> PollingEndpointsBefore(DateTimeOffset at)
    {
        var since = at - TimeSpan.FromSeconds(30);
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (endpoint, recent) in _recentByEndpoint)
        {
            DateTimeOffset? first = null, last = null; var count = 0;
            foreach (var r in recent)
            {
                // Only reads poll: an order-like request (POST…) repeated is never "polling" and is never unlinked from its step.
                if (r.Started < since || r.Started >= at || r.ResourceType is not ("xhr" or "fetch" or "other") || r.Method is not ("GET" or "HEAD")) continue;
                count++; first ??= r.Started; last = r.Started;
            }
            if (count >= 2 && last - first >= TimeSpan.FromMilliseconds(300)) result.Add(endpoint);
        }
        return result;
    }

    private void Index(ObservedRequest request)
    {
        if (!_recentByEndpoint.TryGetValue(request.Endpoint, out var recent)) _recentByEndpoint[request.Endpoint] = recent = new Queue<ObservedRequest>();
        recent.Enqueue(request);
        while (recent.Count > 16) recent.Dequeue();
        // Endpoints not seen for a minute are forgotten (bounded however many distinct addresses a page uses).
        if (++_insertsSincePrune >= 256)
        {
            _insertsSincePrune = 0;
            var cutoff = Now() - TimeSpan.FromMinutes(1);
            foreach (var stale in _recentByEndpoint.Where(e => e.Value.Count == 0 || e.Value.Last().Started < cutoff).Select(e => e.Key).ToList()) _recentByEndpoint.Remove(stale);
        }
    }

    private void Correlate(ObservedRequest request, string? openedPage)
    {
        var window = WindowAt(request.Started, openedPage);
        if (window == null || request.Started < window.Started) return;
        if (request.LongLived || window.PollingEndpoints.Contains(request.Endpoint))
        {
            request.CorrelationLevel = Correlation.Background;
            return;
        }
        request.StepId = window.StepId; request.StepLabel = window.Label; request.StepKind = window.Kind; request.StepConsequential = window.Consequential;
        var soon = request.Started - window.Started <= TimeSpan.FromSeconds(2);
        // Strong evidence: a document or a script request (XHR/fetch) soon after the action. Sub-resources (scripts,
        // images, fonts) the page loads meanwhile are only possibly related.
        request.CorrelationLevel = soon && request.ResourceType is "document" or "xhr" or "fetch" ? Correlation.Likely : Correlation.Possible;
        UnlinkPollingStartedBefore(window, request);
    }

    /// <summary>
    /// Polling the page began shortly before the action (too few samples then to recognise it) is recognised once it
    /// repeats during the action at a steady interval: those requests are unlinked and marked as background. An
    /// endpoint first requested after the action (the action's own job polling, e.g. 202 → poll → done) stays linked.
    /// </summary>
    private void UnlinkPollingStartedBefore(ActionWindow window, ObservedRequest request)
    {
        if (request.ResourceType is not ("xhr" or "fetch" or "other") || request.Method is not ("GET" or "HEAD")) return;
        // Only earlier requests to the same endpoint are looked at (the index keeps the last 16 of each).
        if (!_recentByEndpoint.TryGetValue(request.Endpoint, out var recent) || recent.Count == 0) return;
        var from = window.Started - TimeSpan.FromSeconds(10);
        var before = 0; var during = 1;   // this request is during the action
        DateTimeOffset? previous = null; double minGap = double.MaxValue, maxGap = 0;
        foreach (var r in recent)
        {
            if (r.Started < from || ReferenceEquals(r, request)) continue;
            if (r.Started < window.Started) before++; else during++;
            if (previous is { } p) { var gap = (r.Started - p).TotalMilliseconds; minGap = Math.Min(minGap, gap); maxGap = Math.Max(maxGap, gap); }
            previous = r.Started;
        }
        if (previous is { } last) { var gap = (request.Started - last).TotalMilliseconds; minGap = Math.Min(minGap, gap); maxGap = Math.Max(maxGap, gap); }
        if (before < 1 || during < 2) return;
        if (minGap < 250 || maxGap > minGap * 2.5) return;   // not a steady repetition
        request.StepId = null; request.StepLabel = null; request.StepKind = null; request.CorrelationLevel = Correlation.Background;
        foreach (var r in recent)
            if (r.Started >= window.Started) { r.StepId = null; r.StepLabel = null; r.CorrelationLevel = Correlation.Background; }
    }

    // ------------------------------------------------------------------ recording (called by engine adapters)

    /// <param name="documentUrl">The address of the document (page or frame) that issued the request, when the engine says.</param>
    /// <param name="openedPage">The key of the page that sent it when that page was opened by a step and no step has taken
    /// it over (an unclaimed popup); see <see cref="PageOpened"/>.</param>
    public ObservedRequest RequestStarted(string engine, string id, string method, string url, string resourceType, string initiator, string page = "main", bool fromServiceWorker = false,
        string? documentUrl = null, string? openedPage = null)
    {
        lock (_gate)
        {
            if (_byId.TryGetValue(engine + ":" + id, out var existing) && existing.Outcome == RequestOutcome.Pending)
            {
                // A redirect reuses the request id: keep one entry with its chain.
                existing.Redirects.Add(existing.Url);
                existing.Url = Mask(Redaction.Url(url)); existing.Origin = OriginOf(url);
                Raise();
                return existing;
            }
            var request = new ObservedRequest
            {
                Seq = ++_seq, Engine = engine, Id = id, Page = page, Started = Now(), Method = method.ToUpperInvariant(),
                Url = Mask(Redaction.Url(url)), Origin = OriginOf(url), ResourceType = NormaliseType(resourceType, method), Initiator = initiator,
                FromServiceWorker = fromServiceWorker, DocumentOrigin = documentUrl == null ? "" : OriginOf(documentUrl)
            };
            Correlate(request, openedPage == null ? null : engine + ":" + openedPage);
            Index(request);
            Append(request);
            Raise();
            return request;
        }
    }

    public void ResponseReceived(string engine, string id, int status, string statusText, string mimeType, bool fromCache = false, bool fromServiceWorker = false)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(engine + ":" + id, out var request)) return;
            request.Status = status; request.StatusText = Redaction.Text(statusText, 100); request.MimeType = mimeType; request.Responded ??= Now();
            request.FromCache |= fromCache; request.FromServiceWorker |= fromServiceWorker;
            // A WebSocket upgrade (101) or an event stream stays open: it is "completed" as soon as it is established.
            if (request.LongLived && status is 101 or (>= 200 and < 300)) Settle(request, RequestOutcome.Completed);
            else NotifyWaiters(request);
            Raise();
        }
    }

    public void RequestFinished(string engine, string id, long? bytes = null)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(engine + ":" + id, out var request)) return;
            request.Bytes = bytes ?? request.Bytes;
            if (request.Outcome == RequestOutcome.Pending)
                Settle(request, request.Status is >= 400 ? RequestOutcome.HttpError : RequestOutcome.Completed);
            Raise();
        }
    }

    public void RequestFailed(string engine, string id, string error, bool cancelled = false, bool blocked = false)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(engine + ":" + id, out var request)) return;
            request.Failure = Mask(Redaction.Text(error, 300));
            if (request.Outcome == RequestOutcome.Pending || request.LongLived)
                Settle(request, blocked ? RequestOutcome.Blocked : cancelled ? RequestOutcome.Cancelled : request.Status is >= 400 ? RequestOutcome.HttpError : RequestOutcome.TransportError);
            Raise();
        }
    }

    public void Console(string engine, string level, string source, string text, string location = "", string page = "main")
    {
        lock (_gate)
        {
            var window = _action ?? (_lastAction is { Ended: { } ended } last && Now() - ended <= SettleWindow ? last : null);
            _console.AddLast(new ObservedConsole
            {
                Seq = ++_seq, Engine = engine, Page = page, Time = Now(), Level = NormaliseLevel(level), Source = source,
                Text = Mask(Redaction.Text(text, 1000)), Location = Mask(Redaction.Text(location, 300)), StepId = window?.StepId, StepLabel = window?.Label
            });
            while (_console.Count > MaxConsole) { _console.RemoveFirst(); DroppedConsole++; }
            Raise();
        }
    }

    private void Settle(ObservedRequest request, RequestOutcome outcome)
    {
        request.Outcome = outcome; request.Finished ??= Now();
        NotifyWaiters(request);
    }

    private void NotifyWaiters(ObservedRequest request)
    {
        for (var i = _waiters.Count - 1; i >= 0; i--)
        {
            bool matched;
            try { matched = _waiters[i].Match(request); } catch (Exception) { matched = false; }
            if (!matched) continue;
            _waiters[i].Done.TrySetResult(request); _waiters.RemoveAt(i);
        }
    }

    private void Raise() { try { Changed?.Invoke(); } catch (Exception) { } }

    public void Clear() { lock (_gate) { _requests.Clear(); _byId.Clear(); _console.Clear(); _marks.Clear(); _recentByEndpoint.Clear(); _openers.Clear(); _socketSends.Clear(); _messageEntries.Clear(); Raise(); } }

    // ------------------------------------------------------------------ reading

    public IReadOnlyList<ObservedRequest> Requests() { lock (_gate) return _requests.ToList(); }
    public IReadOnlyList<ObservedConsole> ConsoleEntries() { lock (_gate) return _console.ToList(); }
    public IReadOnlyList<ObservedRequest> RequestsFor(string stepId) { lock (_gate) return _requests.Where(r => r.StepId == stepId).ToList(); }
    public IReadOnlyList<ObservedConsole> ConsoleFor(string stepId) { lock (_gate) return _console.Where(c => c.StepId == stepId).ToList(); }

    /// <summary>
    /// Waits for a settled request matching <paramref name="match"/> that started at or after <paramref name="since"/>
    /// (requests already settled count). Returns null on timeout.
    /// </summary>
    public async Task<ObservedRequest?> WaitForRequestAsync(Func<ObservedRequest, bool> match, DateTimeOffset since, TimeSpan timeout, CancellationToken ct)
    {
        TaskCompletionSource<ObservedRequest> done;
        lock (_gate)
        {
            var existing = _requests.FirstOrDefault(r => r.Started >= since && Answered(r) && Safe(match, r));
            if (existing != null) return existing;
            done = new TaskCompletionSource<ObservedRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((r => r.Started >= since && Answered(r) && Safe(match, r), done));
        }
        try { return await done.Task.WaitAsync(timeout, ct); }
        catch (TimeoutException) { return null; }
        finally { lock (_gate) _waiters.RemoveAll(w => w.Done == done); }
    }

    /// <summary>
    /// Waits until no relevant request is in flight and none started for <paramref name="quiet"/>. Long-lived
    /// connections (WebSocket, event streams) and endpoints the page polls never count. False on timeout.
    /// </summary>
    public async Task<bool> WaitForQuietAsync(Func<ObservedRequest, bool> relevant, TimeSpan quiet, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = Now() + timeout;
        while (Now() < deadline)
        {
            ct.ThrowIfCancellationRequested();
            DateTimeOffset lastActivity; bool pending;
            lock (_gate)
            {
                var polling = PollingEndpointsBefore(Now());
                var relevantNow = _requests.Where(r => !r.LongLived && !r.IsSocketMessage && !polling.Contains(r.Endpoint) && Safe(relevant, r)).ToList();
                pending = relevantNow.Any(r => !r.IsSettled && Now() - r.Started < TimeSpan.FromSeconds(30));   // a request stuck 30 s is reported, not waited on forever
                lastActivity = relevantNow.Count == 0 ? DateTimeOffset.MinValue : relevantNow.Max(r => r.Finished ?? r.Started);
            }
            if (!pending && Now() - lastActivity >= quiet) return true;
            await Task.Delay(50, ct);
        }
        return false;
    }

    /// <summary>Settled, or its response status is known (the page may never read a body, so it may never "finish").</summary>
    private static bool Answered(ObservedRequest r) => r.IsSettled || r.Status != null;

    private static bool Safe(Func<ObservedRequest, bool> match, ObservedRequest r) { try { return match(r); } catch (Exception) { return false; } }

    // ------------------------------------------------------------------ helpers

    internal static string OriginOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ws" or "wss" ? u.GetLeftPart(UriPartial.Authority) : "";

    internal static string NormaliseType(string type, string method)
    {
        var t = type.ToLowerInvariant();
        if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase) && t is "other" or "preflight" or "") return "preflight";
        return t switch
        {
            "document" or "stylesheet" or "image" or "media" or "font" or "script" or "xhr" or "fetch" or "eventsource" or "websocket" or "ping" or "manifest" or "preflight" => t,
            "texttrack" => "media", "signedexchange" => "document", "cspviolationreport" => "ping", "prefetch" => "other",
            _ => "other"
        };
    }

    internal static string NormaliseLevel(string level) => level.ToLowerInvariant() switch
    {
        "warn" or "warning" => "warning", "error" or "assert" => "error", "debug" or "verbose" or "trace" => "debug", "info" => "info", _ => "log"
    };

    /// <summary>
    /// Reads a request's body (bounded) through the engine for a check, and keeps only a short redacted preview on the
    /// request. The raw body is returned to the caller and never stored. Null when the engine no longer holds it.
    /// </summary>
    public async Task<string?> ReadBodyAsync(ObservedRequest request, int maxBytes, CancellationToken ct)
    {
        var reader = BodyReader;
        if (reader == null) return null;
        // A body can be read once the response has finished loading (bounded wait).
        if (!request.IsSettled) await WaitForRequestAsync(r => ReferenceEquals(r, request) && r.IsSettled, request.Started, TimeSpan.FromSeconds(3), ct);
        if (!request.IsSettled) return null;
        string? body;
        try { body = await reader(request, maxBytes, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        if (body == null) return null;
        lock (_gate)
        {
            // A pending read may outlive the adapter and its run-specific masks.
            if (reader != BodyReader) return null;
            request.Preview = Mask(Redaction.Text(body, 600));
        }
        return body;
    }

    /// <summary>
    /// Before a failed step is explained: reads short previews of its own requests that answered with an error status or
    /// with JSON (an application error can hide in an HTTP 200). Bounded to a few requests and 64 KB each.
    /// </summary>
    public async Task EnrichAsync(string stepId, CancellationToken ct)
    {
        foreach (var request in RequestsFor(stepId).Where(r => r.Preview == null && r.ResourceType is "xhr" or "fetch" or "document"
                     && (r.Outcome == RequestOutcome.HttpError || r.Outcome == RequestOutcome.Completed && r.MimeType.Contains("json", StringComparison.OrdinalIgnoreCase))).Take(5))
        {
            try { await ReadBodyAsync(request, 65536, ct).WaitAsync(TimeSpan.FromSeconds(3), ct); }
            catch (TimeoutException) { }
        }
    }
}

/// <summary>Plain-English meaning of an HTTP status, for diagnoses.</summary>
public static class HttpMeaning
{
    public static string Describe(int status) => status switch
    {
        400 => "the request was rejected as invalid (400)",
        401 => "the site requires signing in again (401)",
        403 => "access was refused (403)",
        404 => "the address was not found (404)",
        405 => "the action is not allowed there (405)",
        408 => "the server timed out waiting (408)",
        409 => "the change conflicted with the current state (409)",
        410 => "the resource no longer exists (410)",
        413 => "the upload was too large (413)",
        422 => "the server rejected the submitted data (422, a validation error)",
        429 => "the site is limiting requests (429, too many requests)",
        500 => "the website's server failed (500)",
        502 => "a gateway in front of the website failed (502)",
        503 => "the website is unavailable (503)",
        504 => "a gateway in front of the website timed out (504)",
        >= 500 => $"the website's server failed ({status})",
        >= 400 => $"the request was refused ({status})",
        _ => $"HTTP {status}"
    };

    /// <summary>
    /// A completed response can still report failure in its body: GraphQL "errors", or common "success": false /
    /// "ok": false / "error" shapes. Returns the redacted reason, or null when the body does not report an error.
    /// </summary>
    public static string? ApplicationError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.TrimStart()[0] is not ('{' or '[')) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var root = doc.RootElement;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                var first = errors[0];
                var message = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("message", out var m) ? m.ToString() : first.ToString();
                return "the response reported " + errors.GetArrayLength() + " error(s): " + Redaction.Text(message, 200);
            }
            foreach (var flag in new[] { "success", "ok" })
                if (root.TryGetProperty(flag, out var value) && value.ValueKind == JsonValueKind.False)
                    return $"the response reported \"{flag}\": false" + (Message(root) is { } msg ? ": " + msg : "");
            if (root.TryGetProperty("error", out var error) && error.ValueKind is JsonValueKind.String or JsonValueKind.Object && error.ToString().Length > 0)
                return "the response reported an error: " + Redaction.Text(error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var em) ? em.ToString() : error.ToString(), 200);
        }
        catch (JsonException) { }
        return null;
    }

    private static string? Message(JsonElement root)
    {
        foreach (var name in new[] { "message", "error", "detail", "reason" })
            if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Length > 0) return Redaction.Text(v.GetString(), 200);
        return null;
    }
}
