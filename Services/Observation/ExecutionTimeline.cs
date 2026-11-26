using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoWeaver.Services.Observation;

/// <summary>One line of the unified execution timeline.</summary>
public sealed record TimelineEntry(DateTimeOffset Time, string Category, string Title, string Detail, string? Step, bool Problem)
{
    public string Format(DateTimeOffset origin) =>
        $"+{Math.Max(0, (Time - origin).TotalSeconds),8:0.000}s  {Category,-10} {Title}{(Detail.Length > 0 ? "  · " + Detail : "")}{(Step != null && Category != "step" ? "  [step: " + Step + "]" : "")}";
}

/// <summary>
/// The unified execution timeline: workflow steps, the browser's navigations, popups, downloads and dialogs, network
/// requests with their outcome, and page errors, in time order. Built from the observation hub only (already bounded,
/// redacted and masked), so it never contains a header, a cookie or a body.
/// </summary>
public static class ExecutionTimeline
{
    public static List<TimelineEntry> Build(ObservationHub hub, bool includeSubresources = false)
    {
        var entries = new List<TimelineEntry>();
        foreach (var m in hub.Marks())
            entries.Add(m.Kind == "step"
                ? new(m.Time, "step", $"{m.StepLabel} ({m.Text.Split(" · ")[0]}) {m.Status}", m.Text.Contains(" · ") ? m.Text[(m.Text.IndexOf(" · ", StringComparison.Ordinal) + 3)..] : "", m.StepLabel, m.Status == "failed")
                : new(m.Time, m.Kind, m.Text, m.Status + (m.Page != "main" ? (m.Status.Length > 0 ? " · " : "") + "page " + m.Page : ""), m.StepLabel, m.Status.StartsWith("error", StringComparison.OrdinalIgnoreCase) || m.Status == "dismissed"));
        foreach (var r in hub.Requests())
        {
            var problem = r.Outcome is RequestOutcome.HttpError or RequestOutcome.TransportError or RequestOutcome.Blocked;
            // Images, fonts, stylesheets and scripts that loaded normally are noise in a timeline (they stay in the HAR).
            if (!includeSubresources && !problem && r.ResourceType is "image" or "font" or "stylesheet" or "script" or "media") continue;
            if (r.IsSocketMessage)
            {
                entries.Add(new(r.Started, "websocket", $"{r.Messages} message{(r.Messages == 1 ? "" : "s")} sent over {r.Url}", $"{r.Bytes ?? 0} bytes (contents not recorded)", r.StepLabel, false));
                continue;
            }
            var result = r.Outcome switch
            {
                RequestOutcome.Pending => r.Status is { } s ? s.ToString(CultureInfo.InvariantCulture) + " (not finished)" : "no answer yet",
                RequestOutcome.TransportError => "failed: " + r.Failure,
                RequestOutcome.Blocked => "blocked",
                RequestOutcome.Cancelled => "cancelled",
                _ => r.Status?.ToString(CultureInfo.InvariantCulture) ?? "done"
            };
            entries.Add(new(r.Started, "request", $"{r.Method} {r.Url}", $"{r.ResourceType} · {result}{(r.DurationMs is { } ms ? $" · {ms:0} ms" : "")}{(r.CorrelationLevel == Correlation.Background ? " · page polling" : "")}", r.StepLabel, problem));
        }
        foreach (var c in hub.ConsoleEntries())
            entries.Add(new(c.Time, c.Level == "error" ? "page error" : "console", c.Text.Split('\n')[0], c.Location, c.StepLabel, c.Level == "error"));
        return entries.OrderBy(e => e.Time).ToList();
    }

    public static string ToText(IReadOnlyList<TimelineEntry> entries)
    {
        if (entries.Count == 0) return "Nothing was observed.";
        var origin = entries[0].Time;
        var text = new StringBuilder($"Execution timeline from {origin.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} (times relative to the first entry). Addresses and messages are redacted.\n");
        foreach (var e in entries) text.Append(e.Problem ? "! " : "  ").AppendLine(e.Format(origin));
        return text.ToString();
    }

    public static string ToJson(IReadOnlyList<TimelineEntry> entries) => JsonSerializer.Serialize(entries.Select(e => new
    {
        time = e.Time.ToString("O", CultureInfo.InvariantCulture), category = e.Category, title = e.Title, detail = e.Detail, step = e.Step, problem = e.Problem
    }), new JsonSerializerOptions { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}

/// <summary>
/// A sanitised HAR 1.2 export of the observed requests, for sharing with developers or support. It carries what the
/// hub already keeps: redacted addresses, statuses, types, sizes and timing. It never contains request or response
/// headers, cookies, request bodies or response bodies (not even the redacted previews); the log's comment says so.
/// </summary>
public static class HarExport
{
    public const string PrivacyNote = "Exported by AutoWeaver with privacy redaction: addresses are redacted (secret values and tokens replaced), and no headers, cookies, request bodies or response bodies are included.";

    public static string Build(IEnumerable<ObservedRequest> requests, string creatorVersion)
    {
        var entries = new JsonArray();
        foreach (var r in requests.OrderBy(r => r.Started))
        {
            // Messages sent over a WebSocket are not HTTP exchanges: they are kept on the socket's entry as a count.
            if (r.IsSocketMessage) continue;
            var time = r.DurationMs ?? 0;
            var entry = new JsonObject
            {
                ["startedDateTime"] = r.Started.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
                ["time"] = time,
                ["request"] = new JsonObject
                {
                    ["method"] = r.Method, ["url"] = r.Url, ["httpVersion"] = "", ["cookies"] = new JsonArray(), ["headers"] = new JsonArray(),
                    ["queryString"] = new JsonArray(), ["headersSize"] = -1, ["bodySize"] = -1
                },
                ["response"] = new JsonObject
                {
                    ["status"] = r.Status ?? 0, ["statusText"] = r.StatusText, ["httpVersion"] = "", ["cookies"] = new JsonArray(), ["headers"] = new JsonArray(),
                    ["content"] = new JsonObject { ["size"] = r.Bytes ?? -1, ["mimeType"] = r.MimeType, ["comment"] = "Body not exported (privacy)." },
                    ["redirectURL"] = "", ["headersSize"] = -1, ["bodySize"] = r.Bytes ?? -1
                },
                ["cache"] = new JsonObject(),
                ["timings"] = new JsonObject { ["send"] = 0, ["wait"] = time, ["receive"] = 0 },
                ["pageref"] = r.Page,
                ["_resourceType"] = r.ResourceType,
                ["_initiator"] = r.Initiator,
                ["_outcome"] = r.Outcome.ToString(),
            };
            if (r.Failure != null) entry["_error"] = r.Failure;
            if (r.Redirects.Count > 0) entry["_redirectedFrom"] = new JsonArray(r.Redirects.Select(u => (JsonNode?)JsonValue.Create(u)).ToArray());
            if (r.StepLabel != null) { entry["_step"] = r.StepLabel; entry["_correlation"] = r.CorrelationLevel; }
            if (r.FromCache) entry["_fromCache"] = true;
            if (r.FromServiceWorker) entry["_fromServiceWorker"] = true;
            if (r.ResourceType == "websocket" && r.Messages > 0) entry["_webSocketMessagesSent"] = r.Messages;
            entries.Add(entry);
        }
        var har = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["version"] = "1.2",
                ["creator"] = new JsonObject { ["name"] = "AutoWeaver", ["version"] = creatorVersion },
                ["comment"] = PrivacyNote,
                ["pages"] = new JsonArray(),
                ["entries"] = entries
            }
        };
        return har.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}

/// <summary>A rule of a workflow's console policy: page errors whose text contains <see cref="Contains"/> get <see cref="Action"/>.</summary>
public sealed class ConsoleRule
{
    public string Contains { get; set; } = "";
    /// <summary>ignore, warn or fail.</summary>
    public string Action { get; set; } = "ignore";
}

/// <summary>
/// What a workflow does when the page reports an error (an uncaught script error, an unhandled rejection, an error
/// message) during a step: ignore it (the default, as before), warn in the run log, or fail the step. The first rule
/// whose text matches decides; otherwise <see cref="Default"/>.
/// </summary>
public sealed class ConsolePolicy
{
    public static readonly string[] Actions = ["ignore", "warn", "fail"];
    public string Default { get; set; } = "ignore";
    public List<ConsoleRule> Rules { get; set; } = new();

    public static void Validate(ConsolePolicy? policy, string prefix = "Page errors: ")
    {
        if (policy == null) return;
        if (!Actions.Contains(policy.Default)) throw new InvalidDataException(prefix + "choose ignore, warn or fail.");
        if (policy.Rules.Count > 50) throw new InvalidDataException(prefix + "at most 50 rules.");
        foreach (var rule in policy.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Contains) || rule.Contains.Length > 200) throw new InvalidDataException(prefix + "each rule needs the text to look for (up to 200 characters).");
            if (!Actions.Contains(rule.Action)) throw new InvalidDataException(prefix + "each rule must ignore, warn or fail.");
        }
    }

    /// <summary>The action for one error message.</summary>
    public string ActionFor(string text) =>
        Rules.FirstOrDefault(r => r.Contains.Length > 0 && text.Contains(r.Contains.Trim(), StringComparison.OrdinalIgnoreCase))?.Action ?? Default;

    /// <summary>
    /// The page errors of one step (observed after <paramref name="sinceSeq"/>): the first that must fail the step (or
    /// null), and those to warn about.
    /// </summary>
    public (ObservedConsole? Fail, List<ObservedConsole> Warn) Evaluate(IEnumerable<ObservedConsole> entries, long sinceSeq)
    {
        ObservedConsole? fail = null; var warn = new List<ObservedConsole>();
        foreach (var e in entries)
        {
            if (e.Seq <= sinceSeq || e.Level != "error") continue;
            switch (ActionFor(e.Text))
            {
                case "fail": fail ??= e; break;
                case "warn": warn.Add(e); break;
            }
        }
        return (fail, warn);
    }

    /// <summary>The explanation a failed step shows: what the page reported, that the action was performed, what to do.</summary>
    public static string Explain(ObservedConsole error) =>
        $"The page reported an error during this step ({(error.Source switch { "exception" => "script error", "rejection" => "unhandled rejection", "browser" => "browser report", _ => "error message" })}: \"{(error.Text.Length > 200 ? error.Text[..200] + "…" : error.Text)}\"). " +
        "This workflow's page-error policy stops on it. The step's action was performed and was not repeated. If this error is expected, add a rule to ignore it (Run › Page errors during runs).";
}
