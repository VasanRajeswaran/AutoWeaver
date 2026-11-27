using System.IO;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Explicit user-authored question templates. Recorded evidence remains unchanged.</summary>
public static class QuestionMatching
{
    public const string Marker = "$IGNORE$";
    public static string Source(WorkflowStep step) => step.Hints?.Question is { Length: > 0 } ? step.Hints.QuestionSource ?? "accessible"
        : step.Hints?.Item?.Within?.Text is { Length: > 0 } ? "scope" : step.Hints?.Group?.Name is { Length: > 0 } ? "accessible" : "region";
    public static string Clean(string? text) => Regex.Replace((text ?? "").Replace("\u200b", "").Replace("\u00ad", ""), @"\s+", " ").Trim();
    public static (string Text, bool Prefix) Recorded(WorkflowStep step)
    {
        var h = step.Hints;
        if (h?.Question is { Length: > 0 } full) return (Clean(full), full.Length >= 1000);
        if (h?.Item?.Within?.Text is { Length: > 0 } scope) return (Clean(scope), scope.Length >= 300);
        if (h?.Group?.Name is { Length: > 0 } group) return (Clean(group), group.Length >= 120);
        var legacy = h?.Regions.FirstOrDefault(r => r.Role == "fieldset")?.Name ?? "";
        return (Clean(legacy), legacy.Length >= 60);
    }
    public static string? Error(QuestionMatch? question)
    {
        if (question == null) return null;
        var pattern = Clean(question.Pattern);
        if (pattern.Length < 3 || pattern.Length > 1000) return "Enter a question between 3 and 1,000 characters.";
        var at = pattern.IndexOf(Marker, StringComparison.Ordinal);
        if (at < 0) return null;
        if (pattern.IndexOf(Marker, at + Marker.Length, StringComparison.Ordinal) >= 0) return "Use one $IGNORE$ marker per question. Select the whole changing phrase.";
        if (at < 3 || pattern.Length - at - Marker.Length < 3 || pattern.Length - Marker.Length < 12)
            return "Keep at least three characters before and after $IGNORE$, and twelve fixed characters in total. The question must remain identifiable.";
        return null;
    }
    public static void Validate(WorkflowStep step)
    {
        if (step.Question == null) return;
        if (Error(step.Question) is { } error) throw new InvalidDataException(error);
        if (Source(step) is not ("accessible" or "region" or "scope" or "control-name")) throw new InvalidDataException("The recorded question uses an unsupported text source. Pick the target again to record its current context.");
        if (!TargetMatch.IdentityKind(step) || step.Hints is not { } h || step.Sensitive
            || string.IsNullOrWhiteSpace(h.Text + h.Name + h.Label + h.Item?.Text))
            throw new InvalidDataException("Question matching needs a non-sensitive recorded target with answer or field identity. Pick the target before editing its question.");
    }
    public static List<WorkflowStep> RelatedSteps(WorkflowStep step, IEnumerable<WorkflowStep> steps)
    {
        var recorded = Recorded(step);
        if (recorded.Text.Length == 0) return [];
        return steps.Where(s => s.Id != step.Id && s.Url == step.Url && s.Context.Page == step.Context.Page
            && s.Context.Frames.SequenceEqual(step.Context.Frames, StringComparer.Ordinal) && Recorded(s) == recorded
            && TargetMatch.IdentityKind(s) && !s.Sensitive && s.Hints is { } h && !string.IsNullOrWhiteSpace(h.Text + h.Name + h.Label + h.Item?.Text)).ToList();
    }
}
