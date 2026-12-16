using System.Text.Json;
using AutoWeaver.Models;
using AutoWeaver.Services.Recipes;

namespace AutoWeaver.Services;
internal static partial class WorkflowDatabase
{
    internal static RecipeCatalog ImportRecipeFromFile(string destination, string expectedCatalog, string sourcePath)
    {
        var source = WorkflowStore.ReadFile(sourcePath);
        if (System.IO.Path.GetExtension(sourcePath).Equals(".awflow", StringComparison.OrdinalIgnoreCase) && RecipeCatalogFor(sourcePath) is { } catalog)
            source = OpenRecipeEditor(sourcePath, catalog.DefaultRecipe);
        var recording = RecipeRecording.Capture(source); recording.SideRecipe = false; recording.EntrySignature = null;
        return AddRecipe(destination, expectedCatalog, System.IO.Path.GetFileNameWithoutExtension(sourcePath), recording);
    }
    internal static void RecordRecipeRun(string path, string workflowId, IEnumerable<string> recipes, bool success)
    {
        if (!System.IO.File.Exists(path)) return;
        using var guard = new System.IO.FileStream(path + ".lock", System.IO.FileMode.OpenOrCreate, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None, 1, System.IO.FileOptions.DeleteOnClose);
        using var db = Connect(path); using var tx = db.BeginTransaction();
        if (!HasRecipes(db, tx) || Document(db, tx).Document["Id"]!.GetValue<string>() != workflowId) return;
        foreach (var id in recipes.Distinct(StringComparer.Ordinal))
            Exec(db, tx, "UPDATE recipes SET runs=runs+1,successes=successes+$p0,last_success=CASE WHEN $p0=1 THEN $p1 ELSE last_success END WHERE id=$p2", success ? 1 : 0, DateTimeOffset.UtcNow.ToString("O"), id);
        tx.Commit(); // Statistics never invalidate an editor's recording/catalog revision.
    }
    internal static RecipeRunManifest? PinRecipes(string path, bool includeHistory)
    {
        using var db = Connect(path); using var tx = db.BeginTransaction(deferred: true);
        var source = Document(db, tx);
        if (!HasRecipes(db, tx)) return null;
        var catalog = ReadRecipeCatalog(db, tx);
        var manifest = new RecipeRunManifest { WorkflowId = source.Document["Id"]!.GetValue<string>(), DefaultRecipeId = catalog.DefaultRecipe, MatchingEnabled = catalog.MatchingEnabled };
        foreach (var recipe in catalog.Recipes.Where(r => r.Id == catalog.DefaultRecipe || catalog.MatchingEnabled && r.Enabled))
        {
            manifest.Versions.Add(new() { RecipeId = recipe.Id, RevisionId = recipe.CurrentRevision, Name = recipe.Name, Number = recipe.Version, Latest = true,
                Recording = ReadRecipe(db, tx, recipe.Id, recipe.CurrentRevision) });
            if (!catalog.MatchingEnabled || !includeHistory) continue;
            // Pin the selected histories under the same SQLite read transaction. No active run
            // observes a newer edit or loses its recording when a manager deletes a recipe.
            var revisions = new List<(string Id, int Number)>();
            using (var command = Command(db, tx, "SELECT id,ordinal FROM recipe_versions WHERE recipe_id=$p0 AND id<>$p1 ORDER BY ordinal DESC", recipe.Id, recipe.CurrentRevision))
            using (var reader = command.ExecuteReader()) while (reader.Read()) revisions.Add((reader.GetString(0), reader.GetInt32(1)));
            foreach (var revision in revisions) manifest.Versions.Add(new() { RecipeId = recipe.Id, RevisionId = revision.Id, Name = recipe.Name, Number = revision.Number,
                Recording = ReadRecipe(db, tx, recipe.Id, revision.Id) });
        }
        return manifest;
    }
}
