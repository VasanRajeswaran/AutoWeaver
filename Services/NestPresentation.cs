using AutoWeaver.Models;
namespace AutoWeaver.Services;
internal static class NestPresentation
{
    public static void Layout(Workflow workflow)
    {
        var nests = workflow.Nests.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < workflow.Steps.Count; i++)
        {
            var step = workflow.Steps[i];
            if (!nests.TryGetValue(step.NestId, out var nest))
            {
                step.NestHeader = ""; step.NestHidden = step.NestHeaderOnly = step.NestCollapsed = false;
                continue;
            }
            var first = i == 0 || workflow.Steps[i-1].NestId != step.NestId || workflow.Steps[i-1].GroupId != step.GroupId;
            step.NestCollapsed = nest.Collapsed;
            step.NestHidden = nest.Collapsed && !first;
            step.NestHeaderOnly = nest.Collapsed && first;
            if (first) {
                var count = workflow.Steps.Skip(i).TakeWhile(s => s.NestId == step.NestId && s.GroupId == step.GroupId).Count();
                step.NestHeader = $"{nest.Name} · {StepNests.ModeName(nest.Mode)} · {count} options";
            }
            else step.NestHeader = "";
        }
    }
}
