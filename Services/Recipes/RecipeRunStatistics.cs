using AutoWeaver.Models;

namespace AutoWeaver.Services.Recipes;
internal sealed class RecipeRunStatistics(Workflow workflow, RecipeRunManifest? manifest, RecipeRecoveryCoordinator? coordinator, Action<string> log) : IDisposable
{
    internal bool Succeeded { get; set; }
    public void Dispose()
    {
        if (manifest == null || workflow.FilePath is not { } path) return;
        try { WorkflowDatabase.RecordRecipeRun(path, manifest.WorkflowId, coordinator?.UsedRecipes ?? [manifest.DefaultRecipeId], Succeeded); }
        catch (Exception ex) { log("Recipe statistics could not be saved: " + ex.GetType().Name + ". The run result is unchanged."); }
    }
}
