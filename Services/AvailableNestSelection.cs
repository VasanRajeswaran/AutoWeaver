using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

internal sealed class AvailableNestUnavailableException(string message) : InvalidOperationException(message), IWebsiteChange
{
    public bool ActionPerformed => false;
}

/// <summary>One repetition's deferred nest choices. Probing never performs an input action.</summary>
internal sealed class AvailableNestSelection
{
    internal sealed record Probe(string Status, string Selector, bool Enabled);
    private readonly Dictionary<string, string> _chosen = new(StringComparer.OrdinalIgnoreCase);
    internal static bool Applies(Workflow workflow, WorkflowStep step) => workflow.Nests.Any(n =>
        string.Equals(n.Id, step.NestId, StringComparison.OrdinalIgnoreCase) && (n.ChooseAvailable || step.VariableNesting));
    internal static string Script => "s => { if(document.readyState === 'loading') return []; return JSON.parse(s).map(h => (" + TargetMatch.InstalledAvailable + ")(JSON.stringify(h))); }";
    internal static string Hints(IReadOnlyList<WorkflowStep> steps) => "[" + string.Join(",", steps.Select(s => TargetMatch.HintsJson(s) ?? "null")) + "]";
    internal static Probe[] Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        return doc.RootElement.EnumerateArray().Select(v => new Probe(v.GetProperty("status").GetString() ?? "none",
            v.TryGetProperty("selector", out var selector) ? selector.GetString() ?? "" : "",
            v.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True)).ToArray();
    }
    internal static void Validate(Workflow workflow, StepNest nest)
    {
        if (!nest.ChooseAvailable && !workflow.Steps.Any(s => s.Enabled && s.NestId == nest.Id && s.VariableNesting)) return;
        var members = workflow.Steps.Where(s => s.Enabled && string.Equals(s.NestId, nest.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (members.Length == 0) return;
        if (members.Length > 100) throw new InvalidDataException("Available-option nests support at most 100 enabled options.");
        var first = members[0];
        foreach (var s in members)
        {
            if (s.Kind is not ("click" or "check" or "uncheck") || s.Sensitive || s.Hints == null || QuestionMatching.Recorded(s).Text.Length == 0
                || string.IsNullOrWhiteSpace(s.Hints.Text + s.Hints.Name + s.Hints.Label + s.Hints.Item?.Text))
                throw new InvalidDataException("Choose from available options needs recorded click or checkbox choices with question and answer identity. Inspect the target to add missing identity.");
            if (s.GroupId != first.GroupId || s.Url != first.Url || s.Context.Page != first.Context.Page || !s.Context.Frames.SequenceEqual(first.Context.Frames)
                || QuestionMatching.Recorded(s) != QuestionMatching.Recorded(first) || QuestionMatching.Source(s) != QuestionMatching.Source(first)
                || s.Question?.Pattern != first.Question?.Pattern || s.Question?.Prefix != first.Question?.Prefix)
                throw new InvalidDataException("All available options in a nest must belong to the same recorded question, page, frame and group, with the same question rule.");
        }
    }
    internal async Task<WorkflowStep> ResolveAsync(Workflow workflow, WorkflowStep current,
        Func<IReadOnlyList<WorkflowStep>, CancellationToken, Task<Probe[]>> probe, StepNests.Chooser choose, Action<string>? log, CancellationToken ct)
    {
        var nest = workflow.Nests.FirstOrDefault(n => string.Equals(n.Id, current.NestId, StringComparison.OrdinalIgnoreCase));
        if (nest == null || !Applies(workflow, current)) return current;
        Validate(workflow, nest);
        var members = workflow.Steps.Where(s => s.Enabled && string.Equals(s.NestId, nest.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (_chosen.TryGetValue(nest.Id, out var pinned))
            return members.FirstOrDefault(s => s.Id == pinned) ?? throw new AvailableNestUnavailableException("The nest's selected option was removed or disabled. A retry cannot silently choose another answer.");
        if (members.Length == 0) throw new AvailableNestUnavailableException("This nest has no enabled options. No answer was entered.");
        var watch = Stopwatch.StartNew(); var stable = Stopwatch.StartNew(); string previous = "";
        var completeProbes = 0;
        var mostMatched = 0;
        var mostEnabled = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Math.Clamp(members.Max(s => s.TimeoutMs), 1500, 30000));
        log?.Invoke($"Nest '{nest.Name}': checking {members.Length} recorded options on the current question; values redacted.");
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var results = await probe(members, timeout.Token);
                if (results.Any(r => r.Status == "ambiguous")) throw new TargetAmbiguousException("Available-option nest is ambiguous: a recorded answer or question identifies multiple targets. No option was chosen.");
                var available = results.Length == members.Length ? results.Select((r, i) => (r, i)).Where(x => x.r.Status == "unique" && x.r.Enabled).ToArray() : [];
                if (results.Length == members.Length)
                {
                    completeProbes++;
                    mostMatched = Math.Max(mostMatched, results.Count(r => r.Status == "unique"));
                    mostEnabled = Math.Max(mostEnabled, available.Length);
                }
                if (available.Select(x => x.r.Selector).Distinct(StringComparer.Ordinal).Count() != available.Length)
                    throw new TargetAmbiguousException("Multiple recorded options resolve to the same target. No option was chosen.");
                var signature = string.Join("|", results.Select(r => r.Status + ":" + r.Enabled + ":" + r.Selector));
                if (signature != previous) { previous = signature; stable.Restart(); }
                if (available.Length > 0 && watch.ElapsedMilliseconds >= 1000 && stable.ElapsedMilliseconds >= 800)
                {
                    // A per-step setting keeps its planned choice when it is available.
                    var preferred = !nest.ChooseAvailable ? Array.FindIndex(available, x => members[x.i].Id == current.Id) : -1;
                    var index = preferred >= 0 ? preferred : choose(workflow, nest, available.Length);
                    if (index < 0 || index >= available.Length) throw new InvalidOperationException("Nest choice was out of range.");
                    var chosen = members[available[index].i];
                    _chosen[nest.Id] = chosen.Id;
                    for (var i = 0; i < members.Length; i++)
                        members[i].Status = members[i] == chosen ? "Running" : results[i].Status != "unique" || !results[i].Enabled
                            ? "Skipped: option unavailable" : "Not chosen this run";
                    log?.Invoke($"Nest '{nest.Name}': {available.Length}/{members.Length} options available; selected option {Array.IndexOf(members, chosen) + 1}. This choice is retained for retries; values redacted.");
                    return chosen;
                }
                await Task.Delay(250, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            // A missing page, a disabled choice and a changing DOM need different repairs.
            // Report counts only. The recorded question and answers may contain private data.
            var detail = completeProbes == 0 ? "The page or frame never returned a complete set of results."
                : mostMatched == 0 ? $"None of the {members.Length} recorded options matched this question. Check for a different page or a missing side recipe."
                : mostEnabled == 0 ? "Matching options were disabled throughout the check."
                : "Enabled options appeared but did not stay stable long enough to select.";
            log?.Invoke($"Nest timeout after {completeProbes} complete checks. Peak matches {mostMatched}/{members.Length}, peak enabled {mostEnabled}/{members.Length}.");
            throw new AvailableNestUnavailableException($"Nest timeout. {detail} No answer was entered.");
        }
    }
}
