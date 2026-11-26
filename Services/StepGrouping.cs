using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Step groups: named, coloured sections of the step list. Everything here changes only how the list is
/// organised. Assigning steps to a group never reorders them; only an explicit move (drag and drop) does.
/// Replay, the background worker and exports ignore groups entirely.
/// </summary>
public static partial class StepGrouping
{
    /// <summary>
    /// Twelve clearly different colours that stay readable on the dark theme, in the order new groups take them: each one
    /// far from the one before (0.20.6, owner: the 16 rainbow-ordered colours gave neighbouring groups near-identical
    /// hues, such as purple then fuchsia, amber then yellow, sky then cyan).
    /// </summary>
    public static readonly IReadOnlyList<string> Palette =
    [
        "#60A5FA", "#FB923C", "#4ADE80", "#F472B6", "#FACC15", "#A78BFA",
        "#2DD4BF", "#F87171", "#A3E635", "#22D3EE", "#D6A26B", "#CBD5E1"
    ];

    /// <summary>The group colour at low opacity (#AARRGGBB), for tinting a whole step row.</summary>
    public static string Tint(string color) => color.Length == 7 ? "#1F" + color[1..] : color;
    /// <summary>The group header's gradient (0.20.6): lighter at the top, a little darker at the bottom.</summary>
    public static string HeaderTop(string color) => color.Length == 7 ? "#40" + color[1..] : color;
    public static string HeaderBottom(string color) => color.Length == 7 ? "#14" + color[1..] : color;

    /// <summary>The unbroken run of <paramref name="first"/>'s group that starts at that step.</summary>
    public static List<WorkflowStep> RunFrom(Workflow workflow, WorkflowStep first)
    {
        var run = new List<WorkflowStep>();
        for (var i = workflow.Steps.IndexOf(first); i >= 0 && i < workflow.Steps.Count && Same(workflow.Steps[i].GroupId, first.GroupId); i++) run.Add(workflow.Steps[i]);
        return run;
    }

    /// <summary>
    /// Moves a whole run of a group, keeping it in its group, to before or after <paramref name="target"/>.
    /// It never lands inside another group: a drop on another group's step goes before or after that run.
    /// Returns false when nothing would change.
    /// </summary>
    public static bool MoveGroup(Workflow workflow, IReadOnlyList<WorkflowStep> run, WorkflowStep target, bool after)
    {
        if (run.Count == 0 || !workflow.Steps.Contains(target) || run.Contains(target)) return false;
        var steps = workflow.Steps;
        if (target.GroupId.Length > 0)
        {
            // Snap to the edge of the target's own run.
            var index = steps.IndexOf(target);
            if (after) while (index + 1 < steps.Count && Same(steps[index + 1].GroupId, target.GroupId) && !run.Contains(steps[index + 1])) index++;
            else while (index - 1 >= 0 && Same(steps[index - 1].GroupId, target.GroupId) && !run.Contains(steps[index - 1])) index--;
            target = steps[index];
        }
        var before = steps.ToList();
        foreach (var step in run) steps.Remove(step);
        var at = steps.IndexOf(target) + (after ? 1 : 0);
        for (var i = 0; i < run.Count; i++) steps.Insert(at + i, run[i]);
        return !before.SequenceEqual(steps);
    }

    private static bool Same(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>A name not used by another group: "Group 1", "Group 2", …</summary>
    public static string NextName(Workflow workflow)
    {
        var used = workflow.Groups.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var number = 1;
        while (used.Contains($"Group {number}")) number++;
        return $"Group {number}";
    }

    /// <summary>The palette colour used least so far, so new groups are easy to tell apart.</summary>
    public static string NextColor(Workflow workflow) =>
        Palette.OrderBy(color => workflow.Groups.Count(g => string.Equals(g.Color, color, StringComparison.OrdinalIgnoreCase))).ThenBy(color => Palette.ToList().IndexOf(color)).First();

    /// <summary>Puts the steps in the group (or takes them out, for an empty ID). Their order is unchanged.</summary>
    public static void Assign(Workflow workflow, IEnumerable<WorkflowStep> steps, string groupId)
    {
        if (groupId.Length > 0 && !workflow.Groups.Any(g => Same(g.Id, groupId))) throw new InvalidOperationException("That group no longer exists.");
        foreach (var step in steps) step.GroupId = groupId;
        Prune(workflow);
    }

    /// <summary>
    /// Moves steps (kept in their current relative order) to just before or after <paramref name="target"/>,
    /// and gives them the target's group: dropping onto a grouped step puts them in that group, onto an
    /// ungrouped step takes them out. Returns false when nothing would change.
    /// </summary>
    public static bool Move(Workflow workflow, IReadOnlyCollection<WorkflowStep> moving, WorkflowStep target, bool after)
    {
        var steps = workflow.Steps;
        var ordered = steps.Where(moving.Contains).ToList();
        if (ordered.Count == 0 || !steps.Contains(target)) return false;
        var group = target.GroupId;
        // Dropping a selection onto one of its own steps only changes the group.
        if (ordered.Contains(target))
        {
            var regrouped = ordered.Any(step => !string.Equals(step.GroupId, group, StringComparison.OrdinalIgnoreCase));
            if (regrouped) Assign(workflow, ordered, group);
            return regrouped;
        }
        var before = steps.ToList();
        foreach (var step in ordered) steps.Remove(step);
        var index = steps.IndexOf(target) + (after ? 1 : 0);
        for (var i = 0; i < ordered.Count; i++) steps.Insert(index + i, ordered[i]);
        var changed = !before.SequenceEqual(steps) || ordered.Any(step => !string.Equals(step.GroupId, group, StringComparison.OrdinalIgnoreCase));
        foreach (var step in ordered) step.GroupId = group;
        Prune(workflow);
        return changed;
    }

    /// <summary>Removes groups without steps, and memberships of groups that no longer exist.</summary>
    public static void Prune(Workflow workflow)
    {
        var ids = workflow.Groups.Select(g => g.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var step in workflow.Steps.Where(s => s.GroupId.Length > 0 && !ids.Contains(s.GroupId))) step.GroupId = "";
        var used = workflow.Steps.Select(s => s.GroupId).Where(id => id.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        workflow.Groups.RemoveAll(g => !used.Contains(g.Id));
    }

    /// <summary>
    /// Updates each step's display state: its group's colour, a header on the first step of every unbroken
    /// run of a group, and which steps a collapsed group hides.
    /// </summary>
    public static void Layout(Workflow workflow)
    {
        var groups = workflow.Groups.ToDictionary(g => g.Id, StringComparer.OrdinalIgnoreCase);
        var totals = workflow.Steps.Where(s => s.GroupId.Length > 0).GroupBy(s => s.GroupId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var runsSeen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        WorkflowStep? previous = null;
        for (var index = 0; index < workflow.Steps.Count; index++)
        {
            var step = workflow.Steps[index];
            if (step.GroupId.Length == 0 || !groups.TryGetValue(step.GroupId, out var group))
            {
                step.GroupColor = step.GroupTint = step.GroupHeaderTop = step.GroupHeaderBottom = null; step.GroupHeader = ""; step.GroupHidden = step.GroupHeaderOnly = step.GroupCollapsed = false;
                previous = step; continue;
            }
            var starts = previous == null || !Same(previous.GroupId, step.GroupId);
            var run = 0;
            if (starts) { runsSeen.TryGetValue(group.Id, out run); runsSeen[group.Id] = ++run; }
            var length = 0;
            if (starts) for (var i = index; i < workflow.Steps.Count && Same(workflow.Steps[i].GroupId, step.GroupId); i++) length++;
            step.GroupColor = group.Color;
            step.GroupTint = Tint(group.Color);
            step.GroupHeaderTop = HeaderTop(group.Color); step.GroupHeaderBottom = HeaderBottom(group.Color);
            step.GroupCollapsed = group.Collapsed;
            var total = totals[group.Id];
            step.GroupHeader = !starts ? ""
                : run == 1 ? $"{group.Name} · {total} step{(total == 1 ? "" : "s")}"
                : $"{group.Name} (continued) · {length} of {total}";
            step.GroupHeaderOnly = starts && group.Collapsed;
            step.GroupHidden = !starts && group.Collapsed;
            previous = step;
        }
    }
}
