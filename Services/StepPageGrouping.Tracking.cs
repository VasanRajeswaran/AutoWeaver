using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Record-time page tracking (0.20.6). While recording, every new step is given the logical page it was recorded on
/// (<see cref="StepPageInfo.Id"/>) with the boundary evidence (score and reasons), so grouping later rebuilds from what was
/// seen at recording time instead of re-deciding from whichever neighbours are left after edits.
/// <list type="bullet">
/// <item>Bounded reconciliation: only the last <see cref="ReconcileWindow"/> steps of the recording are provisional. A page
/// load learns the outline of the page it led to from the next step, so a boundary there can be corrected when that step
/// arrives. Earlier steps are final and never re-decided.</item>
/// <item>Hysteresis: a provisional boundary needs a score of <see cref="Threshold"/> to start, and is withdrawn only when
/// later evidence puts it below <see cref="Release"/>; in between the earlier decision stands.</item>
/// <item>Identity: a page's ID is the ID of a step recorded on it (its first one). Steps inserted into an existing workflow
/// continue the page of the step before them when no new page is confirmed, and take the page of the step after them when
/// they end on that page.</item>
/// </list>
/// </summary>
public static partial class StepPageGrouping
{
    public const int ReconcileWindow = 3;
    /// <summary>How many steps before the provisional ones are read again for context (bounded, so each call is cheap).</summary>
    private const int TrackContext = 20;

    /// <param name="steps">The workflow's steps, with the recorded steps already in place.</param>
    /// <param name="session">This recording's steps, in the order they were recorded.</param>
    public static void Track(IReadOnlyList<WorkflowStep> steps, IReadOnlyList<WorkflowStep> session)
    {
        if (session.Count == 0 || steps.Count == 0) return;
        var index = new Dictionary<WorkflowStep, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < steps.Count; i++) index[steps[i]] = i;
        var present = session.Where(index.ContainsKey).Distinct().ToList();
        if (present.Count == 0) return;
        var inSession = new HashSet<WorkflowStep>(present, ReferenceEqualityComparer.Instance);
        var provisional = new HashSet<WorkflowStep>(present.Skip(Math.Max(0, present.Count - ReconcileWindow)), ReferenceEqualityComparer.Instance);
        var lo = present.Min(s => index[s]); var hi = present.Max(s => index[s]);
        var firstProvisional = provisional.Min(s => index[s]);
        var from = Math.Max(Math.Max(0, lo - 1), firstProvisional - TrackContext);
        var hasRight = hi + 1 < steps.Count && !inSession.Contains(steps[hi + 1]);
        var to = hasRight ? hi + 1 : hi;
        var span = new List<WorkflowStep>();
        for (var i = from; i <= to; i++) span.Add(steps[i]);
        var right = hasRight ? span.Count - 1 : -1;
        bool? Stored(int k) => Recorded(span, k);
        var pages = Detect(span,
            fixedAt: k => k == right || provisional.Contains(span[k]) ? null : Stored(k),
            held: k => k == right ? null : Stored(k));
        var current = "";
        var lastStart = 0;
        for (var k = 0; k < span.Count; k++)
        {
            if (k == right) break;
            var step = span[k];
            var starts = k == 0 || pages.PageOf[k] != pages.PageOf[k - 1];
            if (starts) lastStart = k;
            var stored = PageId(step);
            if (!inSession.Contains(step) || !provisional.Contains(step) && stored.Length > 0)
            {
                // Context and final steps keep their page; one without recorded evidence names its page by its own ID.
                current = stored.Length > 0 ? stored : starts || current.Length == 0 ? step.Id : current;
                continue;
            }
            var id = !starts ? current : k == 0 && stored.Length > 0 ? stored : step.Id;
            step.Page ??= new StepPageInfo();
            step.Page.Id = id;
            step.Page.Score = pages.Scores[k];
            step.Page.Reason = k == 0 && index[step] == 0 ? "first step" : starts ? "new page: " + pages.Reasons[k] : pages.Reasons[k];
            current = id;
        }
        // Recorded steps placed in front of an existing step: when they end on that step's page (no confirmed boundary
        // there) and that page is not the one before them, they are that page and take its ID.
        var before = lo > 0 ? (PageId(steps[lo - 1]) is { Length: > 0 } p ? p : steps[lo - 1].Id) : null;
        if (hasRight && right > 0 && PageId(span[right]) is { Length: > 0 } next && pages.PageOf[right] == pages.PageOf[right - 1] && current != before)
            for (var k = lastStart; k < right; k++)
                if (inSession.Contains(span[k]) && span[k].Page is { } info && info.Id == current) info.Id = next;
    }
}
