using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Recipes;

namespace AutoWeaver;
public partial class MainWindow
{
    private void OnRecipeChanged(Workflow run, RecipeRunVersion version)
    {
        var path = _workflow.FilePath;
        var editor = WorkflowStore.Snapshot(run);
        editor.FilePath = path; editor.EncryptionIdentity = _workflow.EncryptionIdentity;
        foreach (var revision in _workflow.StorageRevisions) editor.StorageRevisions[revision.Key] = revision.Value;
        if (path != null && WorkflowDatabase.RecipeCatalogFor(path) is { } catalog)
            editor.RecipeEdit = new(path, version.RecipeId, version.Name, version.RevisionId, catalog.Revision, version.Recording.SideRecipe, version.Recording.EntrySignature);
        // Keep the editor's step instances identical to the executing instances, as ordinary
        // Studio playback does. Existing live-edit/version-boundary rules still apply.
        editor.Steps = run.Steps; editor.Groups = run.Groups; editor.Nests = run.Nests;
        SetWorkflow(editor); _editingRun = run; _runExcludedIds = [];
        _engine.LiveEdits = new StudioLiveEdits(this, run);
        Log("Editing the active recipe: " + version.Name + ". Saving creates a new version; the default recipe is unchanged.");
    }
}
