using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Something the recorder could not record, or recorded with a caveat. Shown in the log; kept for checks.</summary>
public sealed record RecordingDiagnostic(DateTimeOffset At, string Level, string Event, string Message);

/// <summary>
/// Recording integrity (0.20.0). Every message the recorder posts leaves through the top document, which numbers it:
/// a random id per top document and a sequence number. The host tracks the last number seen per document, so a lost
/// message (a gap) and a repeated one are visible, and it can wait until a flush's last message has arrived before it
/// records a step of its own (Open page, Go back, Stop recording). Pure logic, unit-tested.
/// </summary>
public sealed class RecorderSequence
{
    public enum Verdict { InOrder, First, Gap, Repeated }
    private readonly Dictionary<string, long> _last = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly List<(string Doc, long Seq, TaskCompletionSource<bool> Done)> _waiters = new();
    private const int MaxDocuments = 64;

    /// <summary>The last number seen for a document, 0 when none.</summary>
    public long Last(string doc) => _last.GetValueOrDefault(doc);

    /// <summary>Records a message number. Missing: how many numbers were skipped (a gap), or before the first one seen.</summary>
    public (Verdict Verdict, long Missing) Accept(string doc, long seq)
    {
        if (doc.Length == 0 || seq <= 0) return (Verdict.InOrder, 0);
        (Verdict, long) result;
        if (!_last.TryGetValue(doc, out var last))
        {
            _order.Enqueue(doc);
            while (_order.Count > MaxDocuments) _last.Remove(_order.Dequeue());
            result = (seq == 1 ? Verdict.First : Verdict.Gap, seq - 1);
            _last[doc] = seq;
        }
        else if (seq <= last) return (Verdict.Repeated, 0);
        else { result = seq == last + 1 ? (Verdict.InOrder, 0) : (Verdict.Gap, seq - last - 1); _last[doc] = seq; }
        for (var i = _waiters.Count - 1; i >= 0; i--)
            if (_waiters[i].Doc == doc && _waiters[i].Seq <= seq) { _waiters[i].Done.TrySetResult(true); _waiters.RemoveAt(i); }
        return result;
    }

    /// <summary>Completes when message <paramref name="seq"/> of <paramref name="doc"/> has arrived; false after the timeout.</summary>
    public async Task<bool> WaitForAsync(string doc, long seq, TimeSpan timeout)
    {
        if (doc.Length == 0 || seq <= 0 || Last(doc) >= seq) return true;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = (doc, seq, done);
        _waiters.Add(entry);
        var finished = await Task.WhenAny(done.Task, Task.Delay(timeout));
        if (finished == done.Task) return true;
        _waiters.Remove(entry);
        return Last(doc) >= seq;
    }

    /// <summary>The {doc, seq} a recorder flush returns (ExecuteScript JSON), or false for an older or absent recorder.</summary>
    public static bool TryReadMark(string? json, out string doc, out long seq)
    {
        doc = ""; seq = 0;
        if (string.IsNullOrWhiteSpace(json) || json == "null") return false;
        try
        {
            using var parsed = JsonDocument.Parse(json);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("doc", out var d) || d.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("seq", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt64(out seq)) return false;
            doc = d.GetString() ?? "";
            return doc.Length is > 0 and <= 64;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>A message's document id and number, when it carries them (pageError messages do not).</summary>
    public static bool TryReadStamp(JsonElement root, out string doc, out long seq)
    {
        doc = ""; seq = 0;
        if (!root.TryGetProperty("doc", out var d) || d.ValueKind != JsonValueKind.String || !root.TryGetProperty("seq", out var s)
            || s.ValueKind != JsonValueKind.Number || !s.TryGetInt64(out seq)) return false;
        doc = d.GetString() ?? "";
        return doc.Length is > 0 and <= 64 && seq > 0;
    }
}

/// <summary>Validation and clean-up of one recorded step as the page sent it (pure, unit-tested).</summary>
public static class RecordedStepRules
{
    /// <summary>Why the host cannot keep this step, or null. Every refusal is reported (never silently dropped).</summary>
    public static string? Rejection(WorkflowStep? step, IReadOnlySet<string> kinds)
    {
        if (step == null) return "The page sent an empty action.";
        // The execution engine also knows about network requests, data exports,
        // and other editor-only actions. A page cannot author those through the recorder.
        if (!kinds.Contains(step.Kind) || step.Kind is not ("click" or "doubleClick" or "rightClick" or "check" or
            "uncheck" or "fill" or "type" or "select" or "key" or "scroll" or "move" or "drag" or "manual"))
            return $"The page sent an action of an unsupported kind ({Cut(step.Kind, 40)}).";
        if (step.Selector == null || step.Value == null || step.Label == null || step.Url == null || step.Path == null) return "The page sent an incomplete action.";
        if (step.Selector.Length > 10000) return "The element's selector is longer than 10,000 characters.";
        if (step.Value.Length > 100000) return "The typed value is longer than 100,000 characters (the most a step can replay).";
        if (step.Label.Length > 500) return "The action's description is longer than 500 characters.";
        return null;
    }

    // Called only for new page messages, never for saved steps or edits made in Studio.
    internal static void ClearEditorSettings(WorkflowStep step)
    {
        step.ApiEndpoint=""; step.TrackApiValueOnJobs=false;
        step.Api=null; step.Ai=null; step.Fetch=null; step.Download=null;
        step.Change=null; step.Assign=null; step.Condition=null; step.Repeat=null;
        step.ContinueOnError=false; step.Question=null; step.Outcome=null;
    }

    /// <summary>Recovery hints are bounded by their own setters; a sensitive field keeps only its kind.</summary>
    public static void CleanHints(WorkflowStep step)
    {
        if (step.Hints is not { } hints) return;
        if (step.Sensitive) { hints.Name = ""; hints.Label = ""; hints.Text = ""; hints.Classes = new(); hints.Item = null; }
        hints.ShadowDepth = Math.Clamp(hints.ShadowDepth, 0, 32);
    }

    /// <summary>A step whose only identity is its position in the page (a structural selector and no alternative).</summary>
    public static bool IdentifiedOnlyByPosition(WorkflowStep step)
        => step.Kind is "click" or "doubleClick" or "rightClick" or "fill" or "check" or "uncheck" or "select" or "key" or "move" or "drag"
           && step.Hints is { Positional: true } && step.Candidates.Count == 0 && step.Selector.Length > 0;

    /// <summary>The click label for a double-click whose first click could not be found ("Double-click X" -> "Click X").</summary>
    public static string SingleClickLabel(string label) => label.StartsWith("Double-click ", StringComparison.Ordinal) ? "Click " + label["Double-click ".Length..] : label;

    /// <summary>Whether a double-click may turn the step recorded just before it into one double-click.</summary>
    public static bool CanBecomeDoubleClick(WorkflowStep? previous, WorkflowStep doubleClick)
        => previous is { Kind: "click" } click && click.Selector == doubleClick.Selector && click.Url == doubleClick.Url
           && click.Context.Frames.SequenceEqual(doubleClick.Context.Frames, StringComparer.Ordinal);

    /// <summary>
    /// The address to record for a page change the page reported itself (pushState, history, anchor): the page's own
    /// address, so the checkpoint keeps its place before the actions that follow it even while the browser still shows
    /// the previous address. Only an http(s) address on the current site is taken from the page; otherwise null (the
    /// browser's address is used).
    /// </summary>
    public static string? CheckpointUrl(string? current, string? reported)
        => Uri.TryCreate(reported, UriKind.Absolute, out var page) && page.Scheme is "http" or "https" && reported!.Length <= 8000
           && Uri.TryCreate(current, UriKind.Absolute, out var browser) && browser.Scheme == page.Scheme
           && string.Equals(browser.Authority, page.Authority, StringComparison.OrdinalIgnoreCase) ? reported : null;

    private static string Cut(string? text, int max) => text is null ? "" : text.Length <= max ? text : text[..max];
}
