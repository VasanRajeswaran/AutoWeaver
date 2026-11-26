using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services.Observation;

/// <summary>
/// An explanation of a failed step built only from recorded evidence (the step's linked requests and page errors).
/// It states what was observed and how certain the link is; it never invents a cause. Text is redacted.
/// </summary>
public sealed record Diagnosis(string Summary, IReadOnlyList<string> Evidence, string Certainty)
{
    public override string ToString() => Summary + (Evidence.Count > 0 ? " Evidence: " + string.Join(" | ", Evidence) : "");
}

public static class FailureDiagnosis
{
    /// <summary>
    /// Explains a failed step from the hub's observations for it, or returns null when there is nothing to add (no
    /// linked request and no page error: the existing failure message stands on its own).
    /// </summary>
    public static Diagnosis? Explain(WorkflowStep step, ObservationHub hub, bool actionPerformed)
    {
        var requests = hub.RequestsFor(step.Id).Where(r => r.CorrelationLevel is Correlation.Likely or Correlation.Possible).ToList();
        var errors = hub.ConsoleFor(step.Id).Where(c => c.Level == "error" || c.Source is "exception" or "rejection").ToList();
        var name = string.IsNullOrWhiteSpace(step.Label) ? step.Kind : $"'{Redaction.Text(step.Label, 80)}'";
        var evidence = new List<string>();
        string? summary = null;
        var certainty = "observed";

        // The most informative request: a transport failure or HTTP error from the page's own requests first.
        var important = requests.Where(r => r.ResourceType is "document" or "xhr" or "fetch" or "other")
            .OrderByDescending(r => r.Outcome switch { RequestOutcome.TransportError => 4, RequestOutcome.HttpError => 3, RequestOutcome.Blocked => 2, _ => 0 })
            .ThenByDescending(r => r.CorrelationLevel == Correlation.Likely).ThenBy(r => r.Seq).ToList();
        var failedRequest = important.FirstOrDefault(r => r.Outcome is RequestOutcome.TransportError or RequestOutcome.HttpError or RequestOutcome.Blocked);
        var verb = actionPerformed ? "was performed, but " : "was attempted; ";
        if (failedRequest != null)
        {
            if (failedRequest.CorrelationLevel == Correlation.Possible) certainty = "likely";
            var endpoint = $"{failedRequest.Method} {Short(failedRequest.Url)}";
            summary = failedRequest.Outcome switch
            {
                RequestOutcome.TransportError => $"The {name} step {verb}its request ({endpoint}) failed before any response: {failedRequest.Failure}. This is a connection problem, not the website's answer.",
                RequestOutcome.Blocked => $"The {name} step {verb}its request ({endpoint}) was blocked by AutoWeaver's network policy.",
                _ => $"The {name} step {verb}the server answered {endpoint}: {HttpMeaning.Describe(failedRequest.Status ?? 0)}."
                    + (HttpMeaning.ApplicationError(failedRequest.Preview) is { } why ? " " + Capital(why) + "." : failedRequest.Preview is { Length: > 0 } p ? " Response: " + Redaction.Text(p, 160) : "")
            };
            if (failedRequest.Status == 429) summary += " Retrying immediately would make it worse; wait before the next attempt.";
            if (failedRequest.Status is 401 or 403) summary += " Sign in again in the browser profile this workflow uses, then retry.";
        }
        else if (important.FirstOrDefault(r => r.Outcome == RequestOutcome.Completed && HttpMeaning.ApplicationError(r.Preview) != null) is { } logical)
        {
            summary = $"The {name} step {verb}{logical.Method} {Short(logical.Url)} returned HTTP {logical.Status} and {HttpMeaning.ApplicationError(logical.Preview)}. A successful HTTP status alone did not mean the operation succeeded.";
            if (logical.CorrelationLevel == Correlation.Possible) certainty = "likely";
        }
        else if (important.Any(r => r.Outcome == RequestOutcome.Pending))
        {
            var pending = important.First(r => r.Outcome == RequestOutcome.Pending);
            var waited = (DateTimeOffset.UtcNow - pending.Started).TotalSeconds;
            var when = waited < 1 ? "when the step ended (it began less than a second earlier)" : $"after {(int)waited} s";
            summary = $"The {name} step {verb}its request ({pending.Method} {Short(pending.Url)}) had not finished {when}.";
        }
        if (errors.Count > 0)
        {
            var first = errors[0];
            var line = $"The page reported {(first.Source == "rejection" ? "an unhandled promise rejection" : first.Source == "exception" ? "a script error" : "an error")}: {Redaction.Text(first.Text, 200)}";
            if (summary == null) { summary = line + (actionPerformed ? $" (during the {name} step)." : "."); certainty = "likely"; }
            else evidence.Add(line);
        }
        foreach (var r in important.Take(6))
            evidence.Add($"{r.Method} {Short(r.Url)} → {Describe(r)} ({r.CorrelationLevel}{(r.DurationMs is { } ms ? $", {ms:0} ms" : "")})");
        var messages = requests.Where(r => r.IsSocketMessage).ToList();
        foreach (var m in messages.Take(3))
            evidence.Add($"{m.Messages} WebSocket message{(m.Messages == 1 ? "" : "s")} sent ({m.Bytes ?? 0} bytes) over {Short(m.Url)} ({m.CorrelationLevel}; contents not recorded)");
        // A full buffer discarded observations during this step: absence of evidence is not evidence of absence.
        var incomplete = hub.DroppedSince(step.Id);
        if (summary == null)
        {
            if (incomplete && step.Kind is "click" or "doubleClick" or "key" && actionPerformed)
                return new Diagnosis($"The {name} step was performed. The page made so many requests that AutoWeaver's bounded record discarded older ones during this step, so whether the page reacted is not known.", evidence, "incomplete");
            if (messages.Count > 0 && important.Count == 0 && actionPerformed)
                return new Diagnosis($"The {name} step was performed and the page sent {messages.Sum(m => m.Messages)} WebSocket message(s) because of it; the website's answer over a WebSocket is not visible to AutoWeaver, so whether it acted is unknown.", evidence, "observed");
            if (requests.Count == 0 && step.Kind is "click" or "doubleClick" or "key" && actionPerformed)
                return new Diagnosis($"The {name} step was performed, but no network request followed it; the page did not react to it in a way AutoWeaver could observe. This does not prove that nothing happened on the website (it may act over a connection opened earlier, later, or from another window).", evidence, "observed");
            return null;
        }
        if (incomplete) { summary += " (Some observations of this step were discarded because the record was full; this explanation may be incomplete.)"; certainty = "incomplete"; }
        return new Diagnosis(summary, evidence, certainty);
    }

    public static string Describe(ObservedRequest r) => r.Outcome switch
    {
        RequestOutcome.Pending => r.Status is { } s ? $"HTTP {s}, still loading" : "pending",
        RequestOutcome.TransportError => "failed: " + r.Failure,
        RequestOutcome.Cancelled => "cancelled",
        RequestOutcome.Blocked => "blocked",
        _ => $"HTTP {r.Status}" + (r.FromCache ? " (cache)" : "") + (r.FromServiceWorker ? " (service worker)" : "")
    };

    private static string Short(string url) => url.Length <= 90 ? url : url[..87] + "…";
    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}

/// <summary>Matching and checking a <see cref="NetworkExpectation"/> (the "response" step outcome).</summary>
public static class NetworkExpectations
{
    /// <summary>Whether a request is the one the expectation is about (URL text or wildcard pattern, and method).</summary>
    public static bool Matches(NetworkExpectation expectation, ObservedRequest request)
    {
        if (request.LongLived || request.IsSocketMessage || request.ResourceType == "preflight") return false;
        if (expectation.Method.Length > 0 && !request.Method.Equals(expectation.Method, StringComparison.OrdinalIgnoreCase)) return false;
        var pattern = expectation.UrlContains.Trim();
        if (pattern.Length == 0) return request.ResourceType is "xhr" or "fetch" or "document";
        if (pattern.Contains('*'))
            return Regex.IsMatch(request.Url, "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
        return request.Url.Contains(pattern, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"2xx", "4xx", "200", "200-299", "200,201,204" or "any".</summary>
    public static bool StatusAccepted(string accepted, int? status)
    {
        if (status is not { } s) return false;
        var spec = accepted.Trim().ToLowerInvariant();
        if (spec is "" or "2xx") return s is >= 200 and < 300;
        if (spec == "any") return true;
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length == 3 && part.EndsWith("xx") && char.IsDigit(part[0]) && s / 100 == part[0] - '0') return true;
            var dash = part.IndexOf('-');
            if (dash > 0 && int.TryParse(part[..dash], out var lo) && int.TryParse(part[(dash + 1)..], out var hi) && s >= lo && s <= hi) return true;
            if (int.TryParse(part, out var exact) && exact == s) return true;
        }
        return false;
    }

    /// <summary>
    /// Checks a settled response against the expectation. Returns null when satisfied, otherwise the reason it is
    /// not (in plain English). <paramref name="body"/> is needed only for JSON checks and application errors.
    /// </summary>
    public static string? Check(NetworkExpectation expectation, ObservedRequest request, string? body)
    {
        var endpoint = $"{request.Method} {request.Url}";
        if (request.Outcome == RequestOutcome.TransportError) return $"{endpoint} failed before a response: {request.Failure}";
        if (request.Outcome is RequestOutcome.Cancelled or RequestOutcome.Blocked) return $"{endpoint} was {request.Outcome.ToString().ToLowerInvariant()}";
        if (!StatusAccepted(expectation.Status, request.Status)) return $"{endpoint} returned HTTP {request.Status} ({HttpMeaning.Describe(request.Status ?? 0)}); expected {(expectation.Status.Length == 0 ? "2xx" : expectation.Status)}";
        if (expectation.RejectApplicationErrors && HttpMeaning.ApplicationError(body) is { } appError) return $"{endpoint} returned HTTP {request.Status} but {appError}";
        if (expectation.JsonPath.Trim().Length == 0) return null;
        if (body == null) return $"{endpoint}: the response body could not be read to check {expectation.JsonPath}";
        JsonElement? value;
        try { using var doc = JsonDocument.Parse(body); value = Select(doc.RootElement, expectation.JsonPath)?.Clone(); }
        catch (JsonException) { return $"{endpoint}: the response is not JSON, so {expectation.JsonPath} cannot be checked"; }
        if (value == null) return $"{endpoint}: {expectation.JsonPath} is not in the response";
        if (expectation.JsonExpected.Length == 0) return null;
        var actual = value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString()! : value.Value.GetRawText();
        return string.Equals(actual, expectation.JsonExpected, StringComparison.Ordinal) ? null
            : $"{endpoint}: {expectation.JsonPath} is {Redaction.Text(actual, 80)}, expected {Redaction.Text(expectation.JsonExpected, 80)}";
    }

    /// <summary>
    /// The "response" step outcome, shared by both engines: waits (bounded) for the first matching request that started
    /// after the action and settled, then checks its status, application errors and JSON value. Throws with a plain
    /// explanation when not satisfied. Never repeats the action.
    /// </summary>
    public static async Task<ObservedRequest> VerifyAsync(ObservationHub hub, NetworkExpectation expectation, DateTimeOffset since, int timeoutMs, CancellationToken ct)
    {
        var request = await hub.WaitForRequestAsync(r => Matches(expectation, r), since, TimeSpan.FromMilliseconds(Math.Max(100, timeoutMs)), ct);
        var what = (expectation.Method.Length > 0 ? expectation.Method.ToUpperInvariant() + " " : "") + (expectation.UrlContains.Length > 0 ? $"request matching '{expectation.UrlContains}'" : "page request");
        if (request == null)
            throw new TimeoutException($"Expected response not observed: no {what} finished within {timeoutMs / 1000.0:0.#} s after the action. The action was not repeated.");
        string? body = null;
        if (expectation.JsonPath.Trim().Length > 0 || expectation.RejectApplicationErrors && request.Outcome is RequestOutcome.Completed or RequestOutcome.HttpError)
            body = await hub.ReadBodyAsync(request, 262144, ct);
        if (Check(expectation, request, body) is { } reason)
            throw new InvalidOperationException("Expected response check failed: " + reason + ". The action was not repeated.");
        return request;
    }

    /// <summary>
    /// Information Mapping from an API response: the most recent JSON response whose address matches (waiting for one up
    /// to <paramref name="timeoutMs"/>), read through the engine (bounded to 5 MB). Null when none arrives.
    /// </summary>
    public static async Task<(string Url, string Body)?> LatestJsonAsync(ObservationHub hub, string urlContains, int timeoutMs, CancellationToken ct)
    {
        var expectation = new NetworkExpectation { UrlContains = urlContains, Status = "2xx", RejectApplicationErrors = false };
        bool Json(ObservedRequest r) => Matches(expectation, r) && r.Status is >= 200 and < 300 && (r.MimeType.Contains("json", StringComparison.OrdinalIgnoreCase) || r.MimeType.Length == 0);
        var request = hub.Requests().Reverse().FirstOrDefault(r => r.IsSettled && Json(r))
            ?? await hub.WaitForRequestAsync(Json, DateTimeOffset.MinValue, TimeSpan.FromMilliseconds(Math.Max(500, timeoutMs)), ct);
        if (request == null) return null;
        var body = await hub.ReadBodyAsync(request, 5 * 1024 * 1024, ct);
        return body == null ? null : (request.Url, body);
    }

    /// <summary>A small JSON path: "data.items[0].name", "$.status", "errors.length" is not supported (use "errors[0]").</summary>
    public static JsonElement? Select(JsonElement root, string path)
    {
        var current = root;
        var p = path.Trim();
        if (p.StartsWith("$")) p = p[1..];
        foreach (Match m in Regex.Matches(p, @"\.?([^.\[\]]+)|\[(\d+)\]"))
        {
            if (m.Groups[2].Success)
            {
                var i = int.Parse(m.Groups[2].Value);
                if (current.ValueKind != JsonValueKind.Array || i >= current.GetArrayLength()) return null;
                current = current[i];
            }
            else
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(m.Groups[1].Value, out var next)) return null;
                current = next;
            }
        }
        return current;
    }
}
