using System.Text.Json;
using AutoWeaver.Models;
using AutoWeaver.Services.Recipes;

namespace AutoWeaver.Services;
public sealed partial class BrowserAutomation
{
    internal Action<IReadOnlyList<JobStepResult>>? RecipeReportForTests { get; set; }
    internal Action<WorkflowStep>? BeforeRecipeStepForTests { get; set; }
    internal Func<Task>? RecipeBoundaryForTests { get; set; }
    internal event Action<Workflow, RecipeRunVersion>? RecipeChanged;
    private RecipeRecoveryCoordinator? _activeRecipeCoordinator;
    private RecipeRunVersion? _lastRecordedSideVersion;
    internal void IncludeRecordedSide(RecipeRunVersion version)
    { _lastRecordedSideVersion = version; _activeRecipeCoordinator?.AddSideVersion(version); }
    private async Task<RecipePageState> CaptureRecipePageAsync(CancellationToken ct)
    {
        await WaitWhilePausedAsync(ct);
        return await CaptureRecipePageCoreAsync(ct);
    }
    private async Task<RecipePageState> CaptureRecipeObservationAsync(CancellationToken ct)
    {
        await WaitWhilePausedAsync(ct);
        return await CaptureRecipePageCoreAsync(ct,false);
    }
    private async Task<RecipePageState> CaptureRecipePageCoreAsync(CancellationToken ct, bool inventory = true)
    {
        return await RecipeBrowserProbe.ReadPageWebViewAsync(_browser.LiveCore(),inventory,ct);
    }
    private async Task<RecipeTargetState> ProbeRecipeTargetAsync(WorkflowStep step, CancellationToken ct)
    {
        return (await ProbeRecipeTargetsAsync([step],ct))[0];
    }
    private async Task<RecipeTargetState[]> ProbeRecipeTargetsAsync(IReadOnlyList<WorkflowStep> steps, CancellationToken ct)
    {
        foreach (var step in steps) EnsureExpectedOrigin(step.Url);
        return await RecipeBrowserProbe.ReadWebViewAsync(_browser.LiveCore(),steps,ct);
    }
}
