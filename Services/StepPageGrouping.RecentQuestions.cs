using AutoWeaver.Models;

namespace AutoWeaver.Services;

public static partial class StepPageGrouping
{
    // Two actions, with a hard eight-row ceiling even if many scrolls intervene.
    // This is recording/display evidence only; runtime target matching is unchanged.
    private static bool RecentQuestionMatches(IReadOnlyList<WorkflowStep> steps, int index, bool[] startsPage)
    {
        var current = steps[index];
        if (!QuestionAction(current) || Transition(current)) return false;
        var question = QuestionMatching.Recorded(current);
        if (question.Prefix || question.Text.Length < 3 || current.Sensitive) return false;
        var actions = 0;
        var document = current.Page?.Doc ?? "";
        for (var i = index - 1; i >= Math.Max(0, index - 8) && actions < 2; i--)
        {
            var previous = steps[i];
            if (!SameQuestionPage(current, previous) || Transition(previous)) return false;
            if (previous.Page?.Doc is { Length: > 0 } previousDocument)
            {
                if (document.Length > 0 && document != previousDocument) return false;
                document = previousDocument;
            }
            if (previous.Kind != "scroll")
            {
                actions++;
                if (QuestionAction(previous) && !previous.Sensitive
                    && QuestionMatching.Recorded(previous) == question
                    && QuestionMatching.Source(previous) == QuestionMatching.Source(current)
                    && SameQuestionScope(previous, current)) return true;
            }
            if (startsPage[i]) break; // Never reach behind a confirmed or inferred page boundary.
        }
        return false;
    }

    private static bool QuestionAction(WorkflowStep step) => step.Kind is
        "click" or "doubleClick" or "check" or "uncheck" or "select" or "fill" or "type";

    private static bool Transition(WorkflowStep step) => IsNavigation(step) || step.Kind == "switchTab"
        || step.Fingerprint?.Submit == true || step.Fingerprint?.TargetKind is "submit" or "link"
        || step.Kind == "key" && step.Value is "Enter" or "NumpadEnter";

    private static bool SameQuestionPage(WorkflowStep a, WorkflowStep b) =>
        ParseUrl(a.Url) is { } url && ParseUrl(b.Url) is { } other
        && string.Equals(url.AbsoluteUri, other.AbsoluteUri, StringComparison.Ordinal)
        && (a.Context.Page is "" ? "main" : a.Context.Page) == (b.Context.Page is "" ? "main" : b.Context.Page)
        && a.Context.Frames.SequenceEqual(b.Context.Frames, StringComparer.Ordinal)
        // Missing document evidence is allowed for legacy files; conflicting evidence never is.
        && !(a.Page?.Doc is { Length: > 0 } doc && b.Page?.Doc is { Length: > 0 } old && doc != old);

    private static bool SameQuestionScope(WorkflowStep a, WorkflowStep b)
    {
        var x = a.Hints!; var y = b.Hints!;
        if (x.Group?.Role != y.Group?.Role || x.Group?.Name != y.Group?.Name) return false;
        if (x.Item?.Within?.Item != y.Item?.Within?.Item || x.Item?.Within?.Key != y.Item?.Within?.Key) return false;
        return x.Regions.Select(r => (r.Role, r.Name)).SequenceEqual(y.Regions.Select(r => (r.Role, r.Name)));
    }
}
