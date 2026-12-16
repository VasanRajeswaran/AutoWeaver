using System.IO;
using System.Text.RegularExpressions;
using AutoWeaver.Models;
using AutoWeaver.Services.Observation;

namespace AutoWeaver.Services;

/// <summary>A step of this run that may have changed something on a server (an order, a payment, a deletion…).</summary>
public sealed record CommittedAction(int StepNumber, string Label, string Evidence, bool Uncertain)
{
    public string? ActionId { get; init; }
}

/// <summary>
/// The actions of one run that may not be repeated automatically. Once a run has one, a failure later in the run is
/// not retried from step 1, and a worker restart does not resume before it: a repeat could place the order again.
/// Evidence that arrives after a step ended (a popup it opened sends the order seconds later, a late request in its
/// settle window) is picked up whenever the ledger is read: steps assessed through <see cref="Assess"/> are looked at
/// again, so the retry decision, which reads the ledger after the failure, sees it.
/// </summary>
public sealed class ActionLedger
{
    private readonly List<CommittedAction> _items = new();
    private readonly object _gate = new();
    /// <summary>Steps that acted but had no evidence when they ended: looked at again for late evidence (bounded).</summary>
    private readonly List<(WorkflowStep Step, int Number, ObservationHub Hub, string Identity)> _watched = new();
    public IReadOnlyList<CommittedAction> Items { get { Refresh(); lock (_gate) return _items.ToList(); } }
    public bool Any { get { Refresh(); lock (_gate) return _items.Count > 0; } }
    public void Clear() { lock (_gate) { _items.Clear(); _watched.Clear(); } }
    public bool Add(CommittedAction action)
    {
        lock (_gate)
        {
            if (_items.Any(i => action.ActionId == null ? i.ActionId == null && i.StepNumber == action.StepNumber : i.ActionId == action.ActionId)) return false;
            _items.Add(action); return true;
        }
    }

    /// <summary>
    /// After a step ran (or failed partway): records the committed action it represents, if any, and returns it when it
    /// is new (for the run log). A step without evidence yet stays watched for evidence that arrives later. The same
    /// rules for every engine and every way a run starts (manual, scheduled, Background, Server Worker).
    /// </summary>
    public CommittedAction? Assess(WorkflowStep step, int number, ObservationHub hub, bool started = true, string? identity = null)
    {
        identity ??= step.Id;
        var committed = ActionSafety.Assess(step, number, hub.RequestsForLatest(step.Id), started, hub.DroppedSince(step.Id));
        if (committed != null) committed = committed with { ActionId = identity };
        if (committed != null) return Add(committed) ? committed : null;
        if (started && step.Repeat != ActionSafety.Safe)
            lock (_gate)
            {
                _watched.RemoveAll(w => w.Identity == identity);
                _watched.Add((step, number, hub, identity));
                if (_watched.Count > 512) _watched.RemoveAt(0);
            }
        return null;
    }

    /// <summary>Looks at watched steps again: an order-like request or WebSocket message linked to one after it ended.</summary>
    private void Refresh()
    {
        List<(WorkflowStep Step, int Number, ObservationHub Hub, string Identity)> watched;
        lock (_gate) { if (_watched.Count == 0) return; watched = _watched.ToList(); }
        foreach (var (step, number, hub, identity) in watched)
        {
            if (ActionSafety.AssessLate(step, number, hub.RequestsForLatest(step.Id)) is not { } late) continue;
            lock (_gate)
            {
                _watched.RemoveAll(w => w.Identity == identity);
                if (!_items.Any(i => i.ActionId == identity)) _items.Add(late with { ActionId = identity });
            }
        }
    }

    /// <summary>Why the run is not retried, naming the first action that makes a repeat unsafe.</summary>
    public string RetryBlockedReason()
    {
        var first = Items.OrderBy(i => i.StepNumber).FirstOrDefault();
        if (first == null) return "";
        return $"Not retried automatically: step {first.StepNumber} '{first.Label}' {first.Evidence} before the failure{(first.Uncertain ? ", and whether the website completed it is unknown" : "")}. " +
               "Running the workflow again could repeat it (for example a second order or payment). Check the website, then run it again yourself if it is needed.";
    }
}

/// <summary>
/// Which actions make a repeat unsafe. Evidence, not guesswork: the browser was seen sending a state-changing request
/// (POST, PUT, PATCH, DELETE, a same-site beacon) or a WebSocket message because of the step, or the step is an API call
/// with such a method, or the person marked the step "never repeat automatically", or the step's control looks like an
/// order, payment, submission or deletion (then it counts even when nothing was seen: missing evidence is not evidence
/// that nothing happened). A request that got no answer counts too (its outcome is uncertain). Only well-known sign-in
/// endpoints, platform-reserved paths and third-party telemetry are exempt, never for a consequential or "never repeat"
/// step, and a step marked "safe to repeat" never counts. When in doubt the rule errs towards not repeating.
/// </summary>
public static class ActionSafety
{
    public const string Never = "never";
    public const string Safe = "safe";

    /// <summary>
    /// Telemetry, analytics and challenge names: exempt only for a request to another site than the document that sent
    /// it (third-party analytics). A same-site endpoint with such a name may be the site's own order API.
    /// </summary>
    private static readonly Regex ThirdPartyTelemetry = new(
        @"(^|[/._-])(captcha|recaptcha|hcaptcha|turnstile|collect|analytics|telemetry|beacon|track(ing)?|metrics|stats|rum|pixel|csp-report|report-uri|heartbeat|keep-?alive|log|logs|events?|batch|sentry|envelope)([/._?=-]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Exact sign-in and session-keeping endpoints (any site): the whole path is at most three sign-in-like segments
    /// (/api/v1/auth/…, /oauth2/…, /users/…) followed by one of these final names. "/session/confirm" or
    /// "/orders/token" are not exempt: the final name or a prefix is not a sign-in one.
    /// </summary>
    private static readonly Regex ExactAuthEndpoint = new(
        @"^(/(api|v\d+|rest|auth|oauth2?|openid|connect|identity|id|account|accounts|user|users|sso|saml2?|idp|security|session|sessions|login|signin))*" +
        @"/(log-?in|log_in|sign-?in|sign_in|log-?on|log-?out|sign-?out|sign_out|token|refresh|refresh-token|authorize|authenticate|callback|keep-?alive|heartbeat|ping|j_security_check|wp-login\.php|session|sessions)/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Paths reserved by hosting platforms for their own beacons and challenges (never a website's own API).</summary>
    private static readonly Regex PlatformReserved = new(@"^/(cdn-cgi|_vercel)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Browser-generated reports (CSP, network errors, deprecations): sent as beacons, never by the page's own logic.</summary>
    private static readonly Regex BrowserReport = new(@"(^|[/._-])(csp|csp-report|report-uri|reports?|nel|violations?)([/._?=-]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The words of a control that places an order, pays, submits, sends, deletes, books or subscribes.</summary>
    private static readonly Regex ConsequentialWords = new(
        @"\b(place\s+(an\s+|my\s+|the\s+)?order|order\s+now|complete\s+(the\s+)?(order|purchase|booking|payment)|check\s?out|pay|pay\s+now|payment|purchase|buy|buy\s+now|confirm|submit|send|delete|remove|transfer|book|book\s+now|reserve|subscribe|unsubscribe|donate|publish|approve|withdraw|sign\s+up|register|cancel\s+(the\s+|my\s+)?(order|subscription|booking|reservation|account)|close\s+account|start\s+(a\s+|your\s+)?(free\s+)?trial|trial|claim|redeem|join|activate|save|update|reject|decline|vote|invite)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Steps that only read, wait or move around: they cannot place an order however often they run.</summary>
    private static readonly HashSet<string> ReadOnlyKinds = new(StringComparer.Ordinal)
    {
        "navigate", "back", "reload", "wait", "waitFor", "waitHidden", "waitText", "waitUrl", "assertText", "extract", "screenshot",
        "scroll", "move", "setVariable", "condition", "dataFetch", "newTab", "switchTab", "closeTab", "expectPopup", "waitPopup",
        "download", "waitDownload", "dialog", "manual", "changeDetect"
    };

    public static void Validate(WorkflowStep step, string prefix)
    {
        if (step.Repeat is not (null or Never or Safe)) throw new InvalidDataException(prefix + "repeat safety must be automatic, never or safe.");
    }

    /// <summary>
    /// Methods that may change something. PUT and DELETE are idempotent for one request (an HTTP retry is fine, see
    /// ApiCaller), but a whole run repeated may aim them at a different record, so for repeating a run they count.
    /// </summary>
    public static bool ChangesState(string method) => method.ToUpperInvariant() is not ("GET" or "HEAD" or "OPTIONS" or "TRACE");

    /// <summary>Whether a step kind can act on a website (anything but reading, waiting and moving).</summary>
    public static bool MayCommitKind(string? kind) => kind != null && !ReadOnlyKinds.Contains(kind);

    /// <summary>
    /// Whether a control's text (its label, recorded name or selector) reads like an order, payment, submission,
    /// deletion, booking or subscription. camelCase and separators count as word breaks ("placeOrder", "btn-pay").
    /// </summary>
    public static bool LooksConsequential(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var words = Regex.Replace(text, "([a-z])([A-Z])", "$1 $2");
        words = Regex.Replace(words, @"[^\p{L}\p{N}]+", " ");
        return ConsequentialWords.IsMatch(words);
    }

    /// <summary>Kinds that press a control: a consequential name on one of these makes the step consequential.</summary>
    private static bool Presses(WorkflowStep step) => step.Kind is "click" or "doubleClick"
        || step.Kind == "key" && step.Value.Trim() is "Enter" or "NumpadEnter" or " " or "Space";

    /// <summary>The step presses a control whose label, recorded name or selector reads like an order, payment, submission…</summary>
    public static bool LooksConsequential(WorkflowStep step) =>
        Presses(step) && (LooksConsequential(step.Label) || LooksConsequential(step.Selector) || step.Candidates.Any(LooksConsequential));

    /// <summary>For the observation hub, which knows only the label and kind of the running step.</summary>
    public static bool LooksConsequential(string label, string kind) => kind is "click" or "doubleClick" or "key" && LooksConsequential(label);

    /// <summary>
    /// A request the step caused that may have changed something on the server, as judged from the request alone (the
    /// hub records whether its step's control looked consequential). Used by the in-step "press again?" and "start AI
    /// Recovery?" decisions; <see cref="Assess"/> uses the same rule with the step itself.
    /// </summary>
    public static bool IsStateChanging(ObservedRequest r) => IsStateChanging(r, r.StepConsequential, MayCommitKind(r.StepKind));

    /// <param name="noExemptions">The step looks consequential or is marked "never repeat": no name-based exemption applies.</param>
    /// <param name="stepMayCommit">The step can act: then a WebSocket message sent during it counts.</param>
    public static bool IsStateChanging(ObservedRequest r, bool noExemptions, bool stepMayCommit)
    {
        if (r.CorrelationLevel is not (Correlation.Likely or Correlation.Possible) || r.Outcome == RequestOutcome.Blocked) return false;
        // A message over a WebSocket: no method, no status, no visible answer. Counts when the step could act.
        if (r.IsSocketMessage) return stepMayCommit && r.Messages > 0;
        if (!ChangesState(r.Method)) return false;
        var path = PathOf(r.Url);
        var thirdParty = IsThirdParty(r);
        if (r.ResourceType == "ping")
        {
            // Beacons: browser reports never count; the site's own beacon (navigator.sendBeacon) may carry an order.
            if (BrowserReport.IsMatch(path)) return false;
            if (!noExemptions && thirdParty) return false;
        }
        else if (r.ResourceType is not ("document" or "xhr" or "fetch" or "other")) return false;
        if (noExemptions) return true;
        if (ExactAuthEndpoint.IsMatch(path) || PlatformReserved.IsMatch(path)) return false;
        if (thirdParty && ThirdPartyTelemetry.IsMatch(path)) return false;
        return true;
    }

    /// <summary>The path of a URL (no origin, query or fragment); "/" when there is none.</summary>
    internal static string PathOf(string url)
    {
        var endpoint = ObservedRequest.EndpointPath(url);
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var u)) return u.AbsolutePath.Length == 0 ? "/" : u.AbsolutePath;
        var scheme = endpoint.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return endpoint;
        var slash = endpoint.IndexOf('/', scheme + 3);
        return slash < 0 ? "/" : endpoint[slash..];
    }

    /// <summary>
    /// The request went to another site than the document that sent it. Unknown document → not third-party (no
    /// exemption). Sites are compared by their last two host labels (three for short second-level names such as
    /// co.uk): a mistake can only make two sites look the same, which removes an exemption, never adds one.
    /// </summary>
    internal static bool IsThirdParty(ObservedRequest r) => r.DocumentOrigin.Length > 0 && r.Origin.Length > 0 && !SameSite(r.Origin, r.DocumentOrigin);

    internal static bool SameSite(string a, string b) => SiteOf(a).Equals(SiteOf(b), StringComparison.OrdinalIgnoreCase);

    internal static string SiteOf(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var u)) return origin;
        var host = u.Host.TrimEnd('.');
        if (u.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || !host.Contains('.')) return host;
        var labels = host.Split('.');
        var take = labels.Length >= 3 && labels[^1].Length == 2 && labels[^2].Length <= 3 ? 3 : 2;
        return string.Join('.', labels[^Math.Min(take, labels.Length)..]);
    }

    /// <summary>Whether a step can trigger an action on the website (anything but reading, waiting and moving).</summary>
    public static bool MayCommit(WorkflowStep step) =>
        step.Repeat != Safe && (step.Repeat == Never || !ReadOnlyKinds.Contains(step.Kind)
            || step.Kind == "apiRequest" && step.Api?.Target is { } t && ChangesState(t.Method));

    /// <summary>
    /// The step may have done something that must not run twice: what <see cref="Assess"/> would record. For decisions
    /// inside a step (start AI Recovery, press again) that must follow the same rule as the run-level retry.
    /// </summary>
    public static bool MayHaveCommitted(WorkflowStep step, IEnumerable<ObservedRequest> requests) => Assess(step, 0, requests) != null;

    /// <summary>
    /// After a step ran (or failed partway): the committed action it represents, if any. <paramref name="started"/> says
    /// whether the step's action was attempted at all (a step that failed before acting commits nothing).
    /// </summary>
    public static CommittedAction? Assess(WorkflowStep step, int number, IEnumerable<ObservedRequest> requests, bool started = true, bool observationsIncomplete = false)
    {
        if (step.Repeat == Safe || !started) return null;
        var label = Label(step);
        var consequential = LooksConsequential(step);
        if (Evidence(step, number, label, requests, consequential) is { } seen) return seen;
        if (step.Kind == "apiRequest" && step.Api?.Target is { } target && ChangesState(target.Method))
            return new(number, label, $"called its API with {target.Method.ToUpperInvariant()}", true);
        if (step.Repeat == Never) return new(number, label, "is marked 'never repeat automatically'", true);
        // The record of requests was full and discarded some during this step: an order-like request cannot be ruled out.
        if (observationsIncomplete && MayCommit(step)) return new(number, label, "ran while the request record was full (some requests were not kept), so whether it sent an order-like request is unknown", true);
        // Missing evidence is not evidence that nothing happened: the website may act over a connection AutoWeaver cannot
        // see, later, or from another window. A control that reads like an order is treated as one.
        if (consequential) return new(number, label, "pressed a control that reads like an order, payment or submission, and AutoWeaver saw no request or WebSocket message from it, so whether the website acted is unknown", true);
        return null;
    }

    /// <summary>Evidence that arrived after the step ended (a popup's request, a late message): only what was seen counts.</summary>
    public static CommittedAction? AssessLate(WorkflowStep step, int number, IEnumerable<ObservedRequest> requests) =>
        step.Repeat == Safe ? null : Evidence(step, number, Label(step), requests, LooksConsequential(step));

    private static string Label(WorkflowStep step) => step.Sensitive ? "Sensitive field" : step.Label.Length > 0 ? step.Label : step.Kind;

    private static CommittedAction? Evidence(WorkflowStep step, int number, string label, IEnumerable<ObservedRequest> requests, bool consequential)
    {
        var mayCommit = MayCommit(step);
        var sent = requests.Where(r => IsStateChanging(r, consequential || step.Repeat == Never, mayCommit)).OrderBy(r => r.Started).FirstOrDefault();
        if (sent == null) return null;
        var where = sent.Page is "main" or "" ? "" : $" from the {(sent.Page == "popup" ? "popup window it opened" : "page '" + sent.Page + "'")}";
        // A WebSocket gives no answer AutoWeaver can tie to the message: whether the website acted is unknown.
        if (sent.IsSocketMessage)
            return new(number, label, $"sent {sent.Messages} WebSocket message{(sent.Messages == 1 ? "" : "s")} ({sent.Bytes ?? 0} bytes){where} over {sent.Url} (no answer AutoWeaver can tie to it)", true);
        var answer = sent.Status is { } status ? $"answered {status}" : sent.Outcome == RequestOutcome.TransportError ? "no answer: the connection failed" : "no answer";
        // No answer, or a server/route error (5xx, 408, 425, 429): whether the website completed it is unknown.
        return new(number, label, $"sent {sent.Method} {sent.Url}{where} ({answer})", sent.Status is null or >= 500 or 408 or 425 or 429);
    }
}
