using System.IO;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed record WorkflowLayoutEntry(string StepId, string GroupId, string NestId);

public static class WorkflowLayout
{
    public static List<WorkflowLayoutEntry> Capture(Workflow workflow) => workflow.Steps.Select(s => new WorkflowLayoutEntry(s.Id, s.GroupId, s.NestId)).ToList();
    public static void VerifyFile(Workflow workflow)
    {
        if (workflow.Version < 5) return;
        if (workflow.LoadedLayout == null || !workflow.LoadedLayout.SequenceEqual(Capture(workflow)))
            throw new InvalidDataException("Workflow layout does not match its saved step order or memberships. The file was changed or damaged; open its previous saved copy instead. No steps were rearranged.");
    }

    // Dragging a member out of a nest must never pull it back to the old nest's execution position.
    // Split separated runs into independent nests, preserving every step and its exact list position.
    public static int SplitSeparatedNests(Workflow workflow)
    {
        var byId = workflow.Nests.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string previous = "", previousGroup = "", assigned = "";
        var count = 0;
        foreach (var step in workflow.Steps)
        {
            var original = step.NestId;
            if (!byId.TryGetValue(original, out var nest)) { previous = ""; continue; }
            if (!string.Equals(original, previous, StringComparison.OrdinalIgnoreCase) || !string.Equals(step.GroupId, previousGroup, StringComparison.OrdinalIgnoreCase))
            {
                assigned = original;
                if (!seen.Add(original))
                {
                    var split = new StepNest { Name = nest.Name + " (continued)", Mode = nest.Mode, ChooseAvailable = nest.ChooseAvailable, Collapsed = nest.Collapsed };
                    workflow.Nests.Add(split); assigned = split.Id; count++;
                }
            }
            step.NestId = assigned;
            previous = original; previousGroup = step.GroupId;
        }
        return count;
    }
}
