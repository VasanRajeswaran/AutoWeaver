using System.Diagnostics;
using System.Text;
using AutoWeaver.Models;

namespace AutoWeaver.Services.Observation;

/// <summary>
/// Recording signals (0.20.0): which requests a recorded user action started, kept on the step as privacy-safe
/// signatures (<see cref="StepSignals"/>), and used at replay to wait for the expected request instead of moving on
/// while the page is still saving, and to report when it never came or the server refused it.
/// <para>
/// Correlation is event-driven and reads the <see cref="ObservationHub"/> the browser observer already feeds (no extra
/// browser instrumentation, no polling): an action recorded at time T owns the page's own fetch/XHR and document
/// requests that started from shortly before T (the recorder reports a click from its capture-phase listener, before the
/// page's own handler runs; the grace covers a handler that acts on pointer-down and the two message channels arriving
/// out of order) until the next recorded action or the settle window ends. Excluded: the page's polling (an endpoint read
/// repeatedly before the action), long-lived connections, sub-resources, beacons, other websites' fetches (analytics),
/// other tabs and windows, and the new page's own loads after the action navigated. A 2xx is never taken as proof
/// that the operation the person saw succeeded; the page's state remains the authority, and these signals only add
/// what the network showed.
/// </para>
/// </summary>
public static class RecordingSignals
{
    /// <summary>Recorded kinds that are user actions able to start a request (fills are reported after a typing pause, so their timing does not say what caused a request).
    /// 0.20.4: a drag too (a drop usually saves the new order or place); without it, a drag that ended a Studio run had its save cut off.</summary>
    public static bool IsActionKind(string kind) => kind is "click" or "doubleClick" or "check" or "uncheck" or "select" or "key" or "drag";

    /// <summary>Requests may start up to this long after the action and still be linked to it.</summary>
    public static readonly TimeSpan StartCutoff = TimeSpan.FromMilliseconds(2500);

    private static bool Mutating(string method) => method is "POST" or "PUT" or "PATCH" or "DELETE";

    /// <summary>The address of the request as first sent (a redirect keeps its chain on the same entry).</summary>
    private static string FirstUrl(ObservedRequest r) => r.Redirects.Count > 0 ? r.Redirects[0] : r.Url;

    private static bool Answered(ObservedRequest r) => r.IsSettled || r.Status != null;

    // ------------------------------------------------------------------ correlation (recording)

    /// <summary>
    /// The signals of an action recorded at <paramref name="actionAt"/>, from the hub's observations
    /// (<paramref name="observed"/>, oldest first). Requests that started in [<paramref name="from"/>, <paramref name="to"/>)
    /// and no later than <see cref="StartCutoff"/> after the action are considered. Null when none is relevant.
    /// </summary>
    public static StepSignals? Correlate(IReadOnlyList<ObservedRequest> observed, DateTimeOffset actionAt, DateTimeOffset from, DateTimeOffset to, string? pageUrl, DateTimeOffset? now = null)
    {
        var pageHost = HostOf(pageUrl);
        var candidates = new List<ObservedRequest>();
        var history = actionAt - TimeSpan.FromSeconds(30);
        // Newest first: stop once older than the polling history needs.
        Dictionary<string, (int Before, DateTimeOffset First, DateTimeOffset Last, int During)>? reads = null;
        var latestStart = actionAt + StartCutoff;
        if (to > latestStart) to = latestStart;
        for (var i = observed.Count - 1; i >= 0; i--)
        {
            var r = observed[i];
            if (r.Started < history) break;
            if (r.Method is "GET" or "HEAD" && r.ResourceType is "xhr" or "fetch" or "other")
            {
                reads ??= new(StringComparer.Ordinal);
                reads.TryGetValue(r.Endpoint, out var e);
                // Newest first: the first read before the window is the latest, each further one an earlier one.
                if (r.Started < from) reads[r.Endpoint] = (e.Before + 1, r.Started, e.Before == 0 ? r.Started : e.Last, e.During);
                else if (r.Started < to) reads[r.Endpoint] = (e.Before, e.First, e.Last, e.During + 1);
            }
            if (r.Started < from || r.Started >= to) continue;
            if (!Relevant(r, pageHost)) continue;
            candidates.Add(r);
        }
        if (candidates.Count == 0) return null;
        candidates.Reverse();   // oldest first
        // A navigation the action started: the new page's own loads (and the old page's aborted ones) are not its doing.
        var navigation = candidates.FirstOrDefault(r => r.ResourceType == "document" && !r.Id.Contains(':'));
        var kept = new List<ObservedRequest>();
        foreach (var r in candidates)
        {
            if (navigation != null && r.ResourceType != "document" && r.Started > navigation.Started) continue;
            if (r.Method is "GET" or "HEAD" && reads != null && reads.TryGetValue(r.Endpoint, out var e)
                && (e.Before >= 2 && e.Last - e.First >= TimeSpan.FromMilliseconds(300) || e.Before >= 1 && e.During >= 2)) continue;   // the page's polling
            kept.Add(r);
        }
        if (kept.Count == 0) return null;
        var clock = now ?? DateTimeOffset.UtcNow;
        var signatures = new List<(RequestSignature Signature, ObservedRequest Request)>();
        foreach (var r in kept)
        {
            var signature = Signature(r, pageHost, actionAt, clock);
            // Repeats of one request (an action's own job polling, a retry) are one signature: the first answer is kept,
            // except that a later success replaces an earlier failure (a retry that worked).
            var same = signatures.FindIndex(s => s.Signature.Method == signature.Method && s.Signature.Path == signature.Path && s.Signature.Type == signature.Type);
            if (same < 0) signatures.Add((signature, r));
            else if (!Success(signatures[same].Signature.Status) && Success(signature.Status)) signatures[same] = (signature, r);
        }
        var anyChange = signatures.Any(s => s.Signature.Wait);
        var ordered = signatures
            .Where(s => !anyChange || s.Signature.Wait || s.Signature.Type == "document")   // with a change sent, reads are context noise
            .OrderByDescending(s => s.Signature.Wait).ThenByDescending(s => s.Signature.Type == "document").ThenBy(s => s.Request.Seq)
            .Take(StepSignals.MaxRequests).Select(s => s.Signature).ToList();
        return ordered.Count == 0 ? null : new StepSignals { Requests = ordered };
    }

    /// <summary>The page's own fetch/XHR/document request of the recorded tab (not a sub-resource, beacon, socket or another website's fetch).</summary>
    private static bool Relevant(ObservedRequest r, string pageHost)
    {
        if (r.Page != "main" || r.LongLived || r.IsSocketMessage) return false;
        var type = r.ResourceType;
        if (type == "document") return true;
        if (type is not ("xhr" or "fetch" or "other")) return false;
        if (type == "other" && !Mutating(r.Method)) return false;
        var host = HostOf(FirstUrl(r));
        if (host.Length == 0) return false;
        if (pageHost.Length == 0 || SameSite(host, pageHost)) return true;
        // A frame of another website (a payment form) sending a change to its own website belongs to the tab too.
        return Mutating(r.Method) && HostOf(r.DocumentOrigin) is { Length: > 0 } documentHost && SameSite(host, documentHost) && !SameSite(documentHost, pageHost);
    }

    private static RequestSignature Signature(ObservedRequest r, string pageHost, DateTimeOffset actionAt, DateTimeOffset now)
    {
        // Not answered yet: how long it had been waiting is a lower bound for the replay wait.
        var at = r.Responded ?? r.Finished ?? now;
        var signature = new RequestSignature
        {
            Method = r.Method, Path = Pattern(FirstUrl(r), pageHost), Type = r.ResourceType == "document" ? "document" : "fetch",
            Status = StatusClass(r), Ms = (int)Math.Min(60000, Math.Max(0, (at - actionAt).TotalMilliseconds)),
            Wait = Mutating(r.Method),
            Frame = r.Id.Contains(':') || HostOf(r.DocumentOrigin) is { Length: > 0 } d && pageHost.Length > 0 && !SameSite(d, pageHost)
        };
        if (r.Redirects.Count > 0) signature.Redirect = Pattern(r.Url, pageHost);
        return signature;
    }

    public static string StatusClass(ObservedRequest r) => r.Outcome switch
    {
        RequestOutcome.TransportError => "failed",
        RequestOutcome.Cancelled => r.Status is { } s ? Class(s) : "cancelled",
        RequestOutcome.Blocked => "blocked",
        _ => r.Status is { } status ? Class(status) : "pending"
    };

    private static string Class(int status) => status switch { >= 200 and < 300 => "2xx", >= 300 and < 400 => "3xx", >= 400 and < 500 => "4xx", >= 500 and < 600 => "5xx", _ => "" };

    private static bool Success(string status) => status is "2xx" or "3xx";

    // ------------------------------------------------------------------ address patterns (privacy)

    /// <summary>
    /// The privacy-safe pattern of an address: no scheme, port, user info, query or fragment; the path alone when the
    /// request went to the page's own host, otherwise host and path; identifier-like segments as "*".
    /// </summary>
    public static string Pattern(string? url, string? pageHost)
    {
        if (string.IsNullOrEmpty(url)) return "";
        var text = url;
        var cut = text.IndexOfAny(['?', '#']);
        if (cut >= 0) text = text[..cut];
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        string host = "", path = text;
        if (scheme >= 0)
        {
            var rest = text[(scheme + 3)..];
            var slash = rest.IndexOf('/');
            host = slash < 0 ? rest : rest[..slash];
            path = slash < 0 ? "/" : rest[slash..];
            var at = host.LastIndexOf('@'); if (at >= 0) host = host[(at + 1)..];
            host = StripPort(host).ToLowerInvariant();
        }
        var pattern = Generalize(path);
        return host.Length == 0 || pageHost is { Length: > 0 } && host == pageHost ? pattern : CleanPattern(host + pattern);
    }

    /// <summary>
    /// Cleans a stored pattern (also when a file is loaded): only address characters, no query, identifiers and anything
    /// that looks personal or secret as "*", bounded length. Idempotent.
    /// </summary>
    public static string CleanPattern(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = value.Trim();
        var cut = text.IndexOfAny(['?', '#', ' ', '\t', '\r', '\n']);
        if (cut >= 0) text = text[..cut];
        if (text.Length == 0) return "";
        if (text[0] == '/') return Generalize(text);
        var slash = text.IndexOf('/');
        var host = (slash < 0 ? text : text[..slash]).ToLowerInvariant();
        if (host.Length > 100 || !host.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' or '[' or ']' or ':')) return "";
        return host + Generalize(slash < 0 ? "/" : text[slash..]);
    }

    private static string Generalize(string path)
    {
        var builder = new StringBuilder();
        var count = 0;
        foreach (var segment in path.Split('/'))
        {
            if (segment.Length == 0) continue;
            if (++count > 12) break;
            builder.Append('/').Append(Segment(segment));
            if (builder.Length > 200) break;
        }
        if (builder.Length == 0) return "/";
        if (path.EndsWith('/') && count <= 12) builder.Append('/');
        var result = builder.ToString();
        return result.Length > 200 ? result[..200] : result;
    }

    /// <summary>A path segment, or "*" when it identifies a record, a person or a session.</summary>
    private static string Segment(string segment)
    {
        if (segment == "*") return segment;
        // Matrix parameters (";jsessionid=…") are dropped like a query; a segment that still carries a value is one.
        var matrix = segment.IndexOf(';');
        if (matrix == 0) return "*";
        if (matrix > 0) segment = segment[..matrix];
        if (segment.Contains('=')) return "*";
        if (segment.Length > 40 || segment.Contains('@') || segment.Contains("%40", StringComparison.OrdinalIgnoreCase) || segment.Contains("redacted", StringComparison.OrdinalIgnoreCase)) return "*";
        int digits = 0, hex = 0;
        foreach (var c in segment)
        {
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.' or '~' or '%' or '+' or ',' or ';' or '=' or ':' or '!' or '$' or '(' or ')' or '\'')) return "*";
            if (char.IsAsciiDigit(c)) digits++;
            if (char.IsAsciiHexDigit(c)) hex++;
        }
        if (digits == segment.Length) return "*";                                          // 48291
        if (segment.Length >= 8 && hex + segment.Count(c => c == '-') == segment.Length && digits > 0) return "*";   // hashes, GUIDs
        if (segment.Length >= 6 && digits >= 3 && digits * 4 >= segment.Length) return "*";  // a8f3k29x, ord-20391
        if (segment.Length >= 20 && digits > 0) return "*";                                // long opaque tokens
        return segment;
    }

    private static string StripPort(string host)
    {
        if (host.StartsWith('[')) { var end = host.IndexOf(']'); return end > 0 ? host[..(end + 1)] : host; }
        var colon = host.LastIndexOf(':');
        return colon > 0 ? host[..colon] : host;
    }

    internal static string HostOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ws" or "wss" ? u.Host.ToLowerInvariant() : "";

    /// <summary>The same host, or hosts that share their last two labels (www.shop.example and api.shop.example).</summary>
    internal static bool SameSite(string a, string b)
    {
        if (a == b) return true;
        static string Site(string host)
        {
            if (host.Length == 0 || host.All(c => char.IsAsciiDigit(c) || c == '.') || host.Contains(':')) return host;   // IP addresses
            var parts = host.Split('.');
            return parts.Length <= 2 ? host : parts[^2] + "." + parts[^1];
        }
        return Site(a) == Site(b);
    }

    // ------------------------------------------------------------------ replay

    /// <summary>Whether an observed request is the one a signature describes (method, type, address pattern).</summary>
    public static bool Matches(RequestSignature signature, ObservedRequest r)
    {
        if (r.LongLived || r.IsSocketMessage || r.ResourceType is "preflight" or "ping") return false;
        if (!r.Method.Equals(signature.Method, StringComparison.OrdinalIgnoreCase)) return false;
        if ((r.ResourceType == "document" ? "document" : "fetch") != signature.Type) return false;
        if (signature.Type == "fetch" && r.ResourceType is not ("xhr" or "fetch" or "other")) return false;
        var host = HostOf(FirstUrl(r));
        // A path-only signature was the page's own website: compare paths (the website may be served under another address).
        var pattern = Pattern(FirstUrl(r), signature.Path.StartsWith('/') ? host : "");
        return PatternEquals(pattern, signature.Path);
    }

    private static bool PatternEquals(string observed, string recorded)
    {
        if (string.Equals(observed, recorded, StringComparison.Ordinal)) return true;
        // "*" in either matches one segment (an id recorded as text matches a new id, and the reverse).
        var a = observed.Split('/'); var b = recorded.Split('/');
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i] && a[i] != "*" && b[i] != "*") return false;
        return true;
    }

    /// <summary>How long replay waits for an expected request: a few times what it took when recorded, bounded.</summary>
    public static int WaitMs(RequestSignature signature) => Math.Clamp(signature.Ms * 3 + 2000, 3000, 15000);

    /// <summary>What replay found for a step's recorded signals.</summary>
    public sealed record Check(IReadOnlyList<string> Observed, IReadOnlyList<string> Missing, TimeSpan Waited);

    /// <summary>
    /// After a recorded action ran at replay: waits (bounded, event-driven) for each request the action sent when it was
    /// recorded and the page is expected to send again (a change: POST, PUT, PATCH, DELETE), so the run does not move on
    /// while the page is still saving. A request the server answered with an error, where the recording saw success, fails
    /// the step (the website refused the change); one that never came is reported as a warning (the website may have
    /// changed how it saves; the page's own state checks stay the authority). Returns null when the step has no
    /// expected request (no wait at all), or when its own response check (Outcome "response") already covers it.
    /// </summary>
    public static async Task<Check?> VerifyAsync(ObservationHub hub, WorkflowStep step, DateTimeOffset since, Action<string>? log, string engine, CancellationToken ct)
    {
        if (step.Signals is not { Requests.Count: > 0 } signals || !IsActionKind(step.Kind) || step.Outcome?.Kind == "response") return null;
        var expected = signals.Requests.Where(s => s.Wait).ToList();
        if (expected.Count == 0) return null;
        var timer = Stopwatch.StartNew();
        var observed = new List<string>(); var missing = new List<string>();
        var label = step.Sensitive ? "Sensitive field" : step.Label;
        foreach (var signature in expected)
        {
            var name = signature.Method + " " + signature.Path;
            var deadline = TimeSpan.FromMilliseconds(WaitMs(signature));
            ObservedRequest? answer = null, refused = null;
            long after = 0;
            while (deadline - timer.Elapsed is var left && left > TimeSpan.Zero)
            {
                var floor = after;
                var r = await hub.WaitForRequestAsync(x => x.Seq > floor && Matches(signature, x), since, left, ct);
                if (r == null) break;
                if (!Success(signature.Status) || Success(StatusClass(r))) { answer = r; break; }
                // The server refused the change. A retry the page makes at once may still succeed: allow a short while.
                refused = r; after = r.Seq;
                var retry = TimeSpan.FromMilliseconds(Math.Min(2000, Math.Max(0, (deadline - timer.Elapsed).TotalMilliseconds)));
                deadline = timer.Elapsed + retry;
            }
            if (answer != null)
            {
                var how = answer.Status is { } s ? "HTTP " + s : StatusClass(answer);
                observed.Add(name);
                hub.Mark(engine, "signal", $"{name} answered {how} as recorded", "ok", stepId: step.Id, stepLabel: label);
                log?.Invoke($"  Waited for {name} ({how}, {(int)((answer.Responded ?? answer.Finished ?? hub.Now()) - since).TotalMilliseconds} ms after the action started), the request this step sent when it was recorded.");
                continue;
            }
            if (refused != null)
            {
                var how = refused.Outcome == RequestOutcome.TransportError ? "failed before any response this time (" + refused.Failure + ")"
                    : refused.Status is { } s ? $"was answered HTTP {s} this time: {HttpMeaning.Describe(s)}" : "was " + StatusClass(refused) + " this time";
                hub.Mark(engine, "signal", $"{name} {how}", "error: refused", stepId: step.Id, stepLabel: label);
                throw new InvalidOperationException($"The request this step sent when it was recorded ({name}, answered {signature.Status} then) {how}. The website did not accept the change; the action was not repeated.");
            }
            missing.Add(name);
            hub.Mark(engine, "signal", $"{name} not observed within {deadline.TotalSeconds:0.#} s", "not observed", stepId: step.Id, stepLabel: label);
            log?.Invoke($"Warning: the request this step sent when it was recorded ({name}) was not observed within {deadline.TotalSeconds:0.#} s. The page may not have saved the change; check the page before relying on it.");
        }
        return new Check(observed, missing, timer.Elapsed);
    }
}

/// <summary>
/// Studio recording: links each recorded action to the requests it started and writes the signatures on the step once
/// they are known (the settle window passed, or the next action began, and the requests in flight were answered, or a
/// bound passed). Event-driven: one delay per recorded action, no polling; at most <see cref="MaxPending"/> actions are
/// open at once. Reads the hub's bounded record only; the network path is not touched, so the per-request cost is zero.
/// </summary>
public sealed class RecordingSignalCollector
{
    public const int MaxPending = 8;
    private readonly ObservationHub _hub;
    private readonly object _gate = new();
    private readonly LinkedList<Pending> _pending = new();
    private DateTimeOffset _lastActionAt = DateTimeOffset.MinValue;
    /// <summary>How long before the action's report a request may have started (pointer-down handlers, message order).</summary>
    public TimeSpan Grace { get; set; } = TimeSpan.FromMilliseconds(300);
    /// <summary>How long after the action new requests are still linked to it (unless the next action comes first).</summary>
    public TimeSpan Settle { get; set; } = TimeSpan.FromSeconds(3);
    /// <summary>How long after the action a request in flight is waited for before its signature is kept as pending.</summary>
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(12);
    /// <summary>Statistics for the checks: steps finalised, and the cost of the last correlation.</summary>
    public int Finalized => Volatile.Read(ref _finalized);
    private int _finalized;
    public double LastCorrelationMicroseconds { get; private set; }
    public long LastCorrelationBytes { get; private set; }
    public int Open { get { lock (_gate) return _pending.Count; } }

    private sealed class Pending(WorkflowStep step, DateTimeOffset at, DateTimeOffset from, DateTimeOffset to)
    {
        public WorkflowStep Step { get; } = step;
        public DateTimeOffset At { get; } = at;
        public DateTimeOffset From { get; } = from;
        public DateTimeOffset To = to;
        /// <summary>Ends the settle window early (the next action, or recording stopped).</summary>
        public CancellationTokenSource Cut { get; } = new();
        /// <summary>Ends the wait for requests in flight (recording stopped, or too many actions open).</summary>
        public CancellationTokenSource Hurry { get; } = new();
        public Task Done = Task.CompletedTask;
    }

    public RecordingSignalCollector(ObservationHub hub) { _hub = hub; }

    /// <summary>A step was recorded. Only this collector writes <see cref="WorkflowStep.Signals"/> on recorded steps.</summary>
    public void Noted(WorkflowStep step)
    {
        step.Signals = null;
        if (!RecordingSignals.IsActionKind(step.Kind)) return;
        Pending pending;
        var release = new List<CancellationTokenSource>();
        lock (_gate)
        {
            var now = _hub.Now();
            // The next action closes the open ones: requests from shortly before it on are its own. Every request
            // belongs to one action at most (the boundary never goes back before the previous action).
            var boundary = now - Grace;
            if (boundary < _lastActionAt) boundary = _lastActionAt;
            foreach (var open in _pending) if (open.To > boundary) { open.To = boundary; release.Add(open.Cut); }
            pending = new Pending(step, now, boundary, now + Settle);
            _lastActionAt = now;
            _pending.AddLast(pending);
            // Bounded: a burst of actions finalises the oldest at once with what is known.
            if (_pending.Count > MaxPending) release.Add(_pending.First!.Value.Hurry);
        }
        pending.Done = CompleteAsync(pending);
        // Outside the lock: a cancelled wait may continue inline and finish (and leave the list) at once.
        foreach (var source in release) try { source.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task CompleteAsync(Pending pending)
    {
        try
        {
            using (var either = CancellationTokenSource.CreateLinkedTokenSource(pending.Cut.Token, pending.Hurry.Token))
                try { await Task.Delay(Settle, either.Token); } catch (OperationCanceledException) { }
            DateTimeOffset to;
            lock (_gate) to = pending.To;
            // Requests of the window still in flight: wait for their answers (event-driven, bounded).
            foreach (var open in _hub.Requests().Where(r => r.Started >= pending.From && r.Started < to && !(r.IsSettled || r.Status != null)
                         && r.Page == "main" && !r.LongLived && r.ResourceType is "xhr" or "fetch" or "document" or "other"))
            {
                var left = pending.At + MaxWait - _hub.Now();
                if (left <= TimeSpan.Zero || pending.Hurry.IsCancellationRequested) break;
                try { await _hub.WaitForRequestAsync(r => ReferenceEquals(r, open), open.Started, left, pending.Hurry.Token); }
                catch (OperationCanceledException) { break; }
            }
            var clock = Stopwatch.StartNew();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var signals = RecordingSignals.Correlate(_hub.Requests(), pending.At, pending.From, to, pending.Step.Url, _hub.Now());
            LastCorrelationBytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            LastCorrelationMicroseconds = clock.Elapsed.TotalMilliseconds * 1000;
            pending.Step.Signals = signals;
            Interlocked.Increment(ref _finalized);
        }
        catch (Exception) { /* signals are additional; the recorded step stands without them */ }
        finally
        {
            lock (_gate) _pending.Remove(pending);
            pending.Cut.Dispose(); pending.Hurry.Dispose();
        }
    }

    /// <summary>
    /// Recording stops: every open action is finalised now (its requests in flight are waited for at most
    /// <paramref name="bound"/>), so the steps carry their signals before the workflow is saved.
    /// </summary>
    public async Task FlushAsync(TimeSpan bound)
    {
        Task[] open; Pending[] closing;
        lock (_gate)
        {
            var now = _hub.Now();
            closing = _pending.ToArray();
            open = closing.Select(p => p.Done).ToArray();
            foreach (var p in closing) if (p.To > now) p.To = now;
            _lastActionAt = DateTimeOffset.MinValue;
        }
        if (open.Length == 0) return;
        foreach (var p in closing) try { p.Hurry.CancelAfter(bound); p.Cut.Cancel(); } catch (ObjectDisposedException) { }
        try { await Task.WhenAll(open).WaitAsync(bound + TimeSpan.FromSeconds(1)); } catch (TimeoutException) { }
    }
}
