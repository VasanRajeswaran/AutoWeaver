using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Group integrity (0.20.6): every change to the step list keeps the groups next to it intact.
///
/// API (the steps editor, live editing during a run, recording and auto grouping all use it):
/// <code>
/// StepGrouping.Check(workflow)                       // problems that must never exist; empty = sound
/// var change = StepGrouping.Begin(workflow, kind, targets);   // before the edit: a snapshot of the grouping
///     … remove / insert / move steps, assign groups …
/// string? problem = change.Commit();                 // verifies; on a problem rolls the GROUPING back (never steps) and
///                                                    // returns the reason to log; null = kept
/// StepGrouping.AfterStepsRemoved(workflow)           // after deleting steps: drops empty groups; returns Check()
/// StepGrouping.AfterStepsInserted(workflow, steps)   // after inserting steps: each run joins the group of the step
///                                                    // before (or after) it unless a confirmed new page starts there
/// </code>
/// What <see cref="GroupChange.Commit"/> verifies, by kind (<see cref="GroupChangeKind"/>):
/// <list type="bullet">
/// <item>always: <see cref="Check"/> (no membership of a missing group, no empty group, unique IDs) and every step keeps
/// its ID;</item>
/// <item>steps that were there keep their relative order (Move: the steps not moved);</item>
/// <item>a step that was there changes group only as the kind allows: Remove never; Insert only the targets, from
/// ungrouped; AutoGroup and Edit only from ungrouped into a group; Undo only the targets, out of their group; Assign and
/// Move only the targets;</item>
/// <item>call Begin before deleting steps, and after inserting them (so the inserted steps are part of the snapshot);</item>
/// <item>Remove, Insert, AutoGroup, Undo: no group is split into more runs than it had (a new group is one run);</item>
/// <item>Insert, AutoGroup: a step that joins a group is on the page of a step that was already in it, and a new group's
/// steps are on one page (pages as <see cref="StepPageGrouping.Detect(IReadOnlyList{WorkflowStep})"/> decides).</item>
/// </list>
/// Steps are never put back or removed by a rollback: recorded work is never lost, only a wrong grouping is undone.
/// </summary>
public static partial class StepGrouping
{
    /// <summary>Problems that must never exist in a workflow's grouping (empty when it is sound).</summary>
    public static IReadOnlyList<string> Check(Workflow workflow)
    {
        var problems = new List<string>();
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in workflow.Groups)
            if (!groups.Add(group.Id)) problems.Add($"two groups share the ID {group.Id}");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in workflow.Steps)
        {
            if (!ids.Add(step.Id)) problems.Add($"two steps share the ID {step.Id}");
            if (step.GroupId.Length == 0) continue;
            used.Add(step.GroupId);
            if (!groups.Contains(step.GroupId)) problems.Add($"'{step.Label}' belongs to a group that does not exist");
        }
        foreach (var group in workflow.Groups.Where(g => !used.Contains(g.Id))) problems.Add($"the group '{group.Name}' has no steps");
        return problems;
    }

    /// <summary>Snapshots the grouping before a change; <see cref="GroupChange.Commit"/> verifies the change.</summary>
    public static GroupChange Begin(Workflow workflow, GroupChangeKind kind, IEnumerable<WorkflowStep>? targets = null) => new(workflow, kind, targets);

    /// <summary>After steps were deleted: groups left without steps are removed (no other group changes). Returns <see cref="Check"/>.</summary>
    public static IReadOnlyList<string> AfterStepsRemoved(Workflow workflow)
    {
        Prune(workflow);
        return Check(workflow);
    }

    /// <summary>
    /// After steps were inserted (recorded into a paused run, appended, added): each unbroken run of the inserted steps
    /// that are ungrouped joins the display-only group of the step before it when it starts on that step's page, or else
    /// the group of the step after it when it ends on that step's page. A run on another page (a confirmed new page)
    /// stays ungrouped; "Auto Group Steps by Page" then gives it a group of its own. Called groups are never joined (that
    /// would change replay). Returns the steps that joined a group.
    /// </summary>
    public static IReadOnlyList<WorkflowStep> AfterStepsInserted(Workflow workflow, IEnumerable<WorkflowStep> inserted)
    {
        var steps = workflow.Steps;
        var chosen = new HashSet<WorkflowStep>(inserted.Where(s => s.GroupId.Length == 0), ReferenceEqualityComparer.Instance);
        var joined = new List<WorkflowStep>();
        if (chosen.Count == 0) return joined;
        var pages = StepPageGrouping.Detect(steps.ToList());
        for (var i = 0; i < steps.Count; i++)
        {
            if (!chosen.Contains(steps[i])) continue;
            var end = i;
            while (end + 1 < steps.Count && chosen.Contains(steps[end + 1])) end++;
            // The run [i, end] in page parts.
            var start = i;
            while (start <= end)
            {
                var stop = start;
                while (stop + 1 <= end && pages.PageOf[stop + 1] == pages.PageOf[start]) stop++;
                StepGroup? into = null;
                if (start == i && i > 0 && pages.PageOf[i - 1] == pages.PageOf[start]) into = DisplayGroupOf(workflow, steps[i - 1]);
                if (into == null && stop == end && end + 1 < steps.Count && pages.PageOf[end + 1] == pages.PageOf[stop]) into = DisplayGroupOf(workflow, steps[end + 1]);
                if (into != null)
                    for (var k = start; k <= stop; k++) { steps[k].GroupId = into.Id; joined.Add(steps[k]); }
                start = stop + 1;
            }
            i = end;
        }
        return joined;
    }

    private static StepGroup? DisplayGroupOf(Workflow workflow, WorkflowStep step) =>
        step.GroupId.Length == 0 ? null : workflow.Groups.FirstOrDefault(g => Same(g.Id, step.GroupId) && g.Run == null);

    /// <summary>How many unbroken runs each group has in the list.</summary>
    internal static Dictionary<string, int> Runs(IReadOnlyList<WorkflowStep> steps)
    {
        var runs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < steps.Count; i++)
            if (steps[i].GroupId.Length > 0 && (i == 0 || !Same(steps[i - 1].GroupId, steps[i].GroupId)))
                runs[steps[i].GroupId] = runs.GetValueOrDefault(steps[i].GroupId) + 1;
        return runs;
    }
}

/// <summary>What a grouping change may do; see <see cref="StepGrouping"/> (Integrity) for the rules of each.</summary>
public enum GroupChangeKind
{
    /// <summary>Steps deleted: no remaining step changes group.</summary>
    Remove,
    /// <summary>Steps inserted (and <see cref="StepGrouping.AfterStepsInserted"/>): only the new steps get a group.</summary>
    Insert,
    /// <summary>Auto Group Steps by Page: only ungrouped steps get a group.</summary>
    AutoGroup,
    /// <summary>Undo auto-grouping: only the targets leave their group.</summary>
    Undo,
    /// <summary>The person put the targets in a group (or took them out).</summary>
    Assign,
    /// <summary>The person dragged the targets to another place (and group).</summary>
    Move,
    /// <summary>Any other edit (the automatic check after every change): no step that was in a group changes group.</summary>
    Edit
}

/// <summary>One transactional grouping change (<see cref="StepGrouping.Begin"/>).</summary>
public sealed class GroupChange
{
    private readonly Workflow _workflow;
    private readonly GroupChangeKind _kind;
    private readonly HashSet<WorkflowStep> _targets;
    private readonly List<WorkflowStep> _steps;
    private readonly Dictionary<WorkflowStep, (string Id, string Group)> _before = new(ReferenceEqualityComparer.Instance);
    private readonly List<StepGroup> _groups;
    private readonly Dictionary<string, int> _runs;

    internal GroupChange(Workflow workflow, GroupChangeKind kind, IEnumerable<WorkflowStep>? targets)
    {
        _workflow = workflow; _kind = kind;
        _targets = new HashSet<WorkflowStep>(targets ?? [], ReferenceEqualityComparer.Instance);
        _steps = workflow.Steps.ToList();
        foreach (var step in _steps) _before[step] = (step.Id, step.GroupId);
        _groups = workflow.Groups.ToList();
        _runs = StepGrouping.Runs(_steps);
    }

    public GroupChangeKind Kind => _kind;

    /// <summary>Verifies the change. Null when it is kept; otherwise the grouping was rolled back and this says why.</summary>
    public string? Commit()
    {
        StepGrouping.Prune(_workflow);
        var problem = Problem();
        if (problem == null) return null;
        Rollback();
        return $"{Describe(_kind)}: {problem}. The grouping was put back as it was; no step was changed.";
    }

    /// <summary>Puts every remaining step back in the group it had, and the groups back (empty ones are dropped).</summary>
    public void Rollback()
    {
        _workflow.Groups.Clear();
        _workflow.Groups.AddRange(_groups);
        // A step added since Begin had no group then.
        foreach (var step in _workflow.Steps) step.GroupId = _before.TryGetValue(step, out var was) ? was.Group : "";
        StepGrouping.Prune(_workflow);
    }

    private static string Describe(GroupChangeKind kind) => kind switch
    {
        GroupChangeKind.Remove => "Deleting steps",
        GroupChangeKind.Insert => "Grouping inserted steps",
        GroupChangeKind.AutoGroup => "Auto grouping",
        GroupChangeKind.Undo => "Undoing auto grouping",
        GroupChangeKind.Assign => "Changing a group",
        GroupChangeKind.Move => "Moving steps",
        _ => "Editing steps"
    };

    private string? Problem()
    {
        if (StepGrouping.Check(_workflow) is { Count: > 0 } problems) return problems[0];
        var now = _workflow.Steps;
        foreach (var step in now)
            if (_before.TryGetValue(step, out var was) && !string.Equals(was.Id, step.Id, StringComparison.Ordinal)) return $"the step '{step.Label}' changed its ID";
        if (_kind != GroupChangeKind.Edit)
        {
            var order = _steps.Where(s => _kind != GroupChangeKind.Move || !_targets.Contains(s)).ToList();
            var kept = now.Where(s => _before.ContainsKey(s) && (_kind != GroupChangeKind.Move || !_targets.Contains(s))).ToList();
            var remaining = order.Where(kept.Contains).ToList();
            if (!remaining.SequenceEqual(kept)) return "the order of the steps changed";
        }
        foreach (var step in now)
        {
            if (!_before.TryGetValue(step, out var was) || string.Equals(was.Group, step.GroupId, StringComparison.OrdinalIgnoreCase)) continue;
            var allowed = _kind switch
            {
                GroupChangeKind.AutoGroup => was.Group.Length == 0,
                GroupChangeKind.Undo => _targets.Contains(step) && step.GroupId.Length == 0,
                GroupChangeKind.Assign or GroupChangeKind.Move => _targets.Contains(step),
                GroupChangeKind.Insert => was.Group.Length == 0 && _targets.Contains(step),
                // The automatic check: a step that was in a group never leaves it or moves to another one unchecked.
                GroupChangeKind.Edit => was.Group.Length == 0,
                _ => false
            };
            if (!allowed) return $"the step '{step.Label}' would have moved to another group";
        }
        if (_kind is GroupChangeKind.Remove or GroupChangeKind.Insert or GroupChangeKind.AutoGroup or GroupChangeKind.Undo)
        {
            foreach (var (group, runs) in StepGrouping.Runs(now))
                if (runs > Math.Max(_runs.GetValueOrDefault(group), 1))
                    return $"the group '{_workflow.Groups.FirstOrDefault(g => string.Equals(g.Id, group, StringComparison.OrdinalIgnoreCase))?.Name}' would be split";
        }
        if (_kind is GroupChangeKind.Insert or GroupChangeKind.AutoGroup)
        {
            var pages = StepPageGrouping.Detect(now.ToList());
            var pageOf = new Dictionary<WorkflowStep, int>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < now.Count; i++) pageOf[now[i]] = pages.PageOf[i];
            foreach (var group in now.Where(s => s.GroupId.Length > 0).GroupBy(s => s.GroupId, StringComparer.OrdinalIgnoreCase))
            {
                var old = group.Where(s => _before.TryGetValue(s, out var was) && string.Equals(was.Group, s.GroupId, StringComparison.OrdinalIgnoreCase)).Select(s => pageOf[s]).ToHashSet();
                var added = group.Where(s => !old.Contains(pageOf[s]) && !(_before.TryGetValue(s, out var was) && string.Equals(was.Group, s.GroupId, StringComparison.OrdinalIgnoreCase))).Select(s => pageOf[s]).ToHashSet();
                if (old.Count > 0 ? added.Count > 0 : added.Count > 1)
                    return $"the group '{_workflow.Groups.FirstOrDefault(g => string.Equals(g.Id, group.Key, StringComparison.OrdinalIgnoreCase))?.Name}' would span two pages";
            }
        }
        return null;
    }
}
