using System.Text.Json;
using AutoWeaver.Models;
using AutoWeaver.Services.Recipes;
using Microsoft.Playwright;

namespace AutoWeaver.Services;
public sealed partial class PlaywrightWorkflowRunner
{
    internal Action<IReadOnlyList<JobStepResult>>? RecipeReportForTests { get; set; }
    internal Func<IPage, Task>? RecipeBoundaryForTests { get; set; }
    private static Task<RecipePageState> CaptureRecipePageAsync(IPage page, CancellationToken ct, bool inventory = true) =>
        RecipeBrowserProbe.ReadPageParameterizedAsync((function,data)=>page.EvaluateAsync<string>(function,data),inventory,ct);
    private static async Task<RecipeTargetState> ProbeRecipeTargetAsync(IPage page, WorkflowStep step, CancellationToken ct)
    {
        if (!Uri.TryCreate(step.Url, UriKind.Absolute, out var expected) || !Uri.TryCreate(page.Url, UriKind.Absolute, out var actual)
            || expected.GetLeftPart(UriPartial.Authority) != actual.GetLeftPart(UriPartial.Authority)) return new(false, false, null, null);
        return (await ProbeRecipeTargetsAsync(page,[step],ct))[0];
    }
    private static async Task<RecipeTargetState[]> ProbeRecipeTargetsAsync(IPage page, IReadOnlyList<WorkflowStep> steps, CancellationToken ct)
    {
        return await RecipeBrowserProbe.ReadParameterizedAsync(steps,(function,data)=>page.EvaluateAsync<string>(function,data),ct);
    }
}
