using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Live editing's calls into the grouping service (0.20.6), in one place: every insertion and deletion the editor makes
/// during a run (and outside one) goes through the grouping service's transaction (Services/StepGrouping.Integrity.cs):
/// <see cref="StepGrouping.Begin"/>, the change, <see cref="StepGrouping.AfterStepsInserted"/> or
/// <see cref="StepGrouping.AfterStepsRemoved"/>, then <see cref="GroupChange.Commit"/>, which verifies the grouping and
/// rolls the GROUPING back (never the steps) with a reason when the change would split, merge or orphan a group.
/// Rule for inserted steps: they join the group of the step before them (the anchor) unless a confirmed new page starts.
/// </summary>
public static class LiveEditGrouping
{
    /// <summary>
    /// Steps were put into the list (Record a Step Here, Add Step, Duplicate, a pick from the page). Call after they are
    /// in the list. Returns the grouping service's reason when it kept the grouping as it was, else null.
    /// </summary>
    public static string? AfterStepsInserted(Workflow workflow, IReadOnlyList<WorkflowStep> inserted)
    {
        if (inserted.Count == 0) return null;
        var change = StepGrouping.Begin(workflow, GroupChangeKind.Insert, inserted);
        try { StepGrouping.AfterStepsInserted(workflow, inserted); }
        catch { change.Rollback(); throw; }
        return change.Commit();
    }

    /// <summary>Removes steps from the list inside a grouping transaction (live or paused deletes). Returns the service's reason, or null.</summary>
    public static string? RemoveSteps(Workflow workflow, IReadOnlyCollection<WorkflowStep> doomed)
    {
        if (doomed.Count == 0) return null;
        var change = StepGrouping.Begin(workflow, GroupChangeKind.Remove);
        try
        {
            foreach (var step in doomed) workflow.Steps.Remove(step);
            StepGrouping.AfterStepsRemoved(workflow);
        }
        catch { change.Rollback(); throw; }
        return change.Commit();
    }
}
