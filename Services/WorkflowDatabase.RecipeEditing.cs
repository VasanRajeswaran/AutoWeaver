using System.IO;
using System.Text.Json;
using AutoWeaver.Models;
using AutoWeaver.Services.Recipes;

namespace AutoWeaver.Services;

internal static partial class WorkflowDatabase
{
    internal static void SaveRecipeContainerAs(Workflow workflow, string destination)
    {
        WorkflowStore.Validate(workflow);
        var source = Path.GetFullPath(workflow.FilePath!); destination = Path.GetFullPath(destination);
        var temporary = destination + ".saving-recipe-" + Guid.NewGuid().ToString("N") + ".awflow";
        var key = WorkflowKeys.Get(source);
        try
        {
            var expected = workflow.StorageRevisions.GetValueOrDefault(source);
            var revision = CopyWorkflowContainer(source, temporary, expected);
            var draft = WorkflowStore.Snapshot(workflow);
            draft.FilePath = temporary; draft.Name = Path.GetFileNameWithoutExtension(destination);
            draft.UpdatedAt = DateTimeOffset.UtcNow;
            draft.StorageRevisions[temporary] = revision;
            if (workflow.RecipeEdit is { } edit)
            {
                draft.RecipeEdit = edit with { Path = temporary };
                SaveRecipeEditor(draft);
            }
            else WriteDocument(temporary, draft, sourceFile: null, copiedRevision: revision);
            using (var guard = new FileStream(destination + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
                File.Move(temporary, destination, overwrite: true);
            workflow.FilePath = destination; workflow.Name = draft.Name; workflow.UpdatedAt = draft.UpdatedAt;
            workflow.StorageRevisions[destination] = draft.StorageRevisions[temporary];
            if (draft.RecipeEdit is { } savedEdit) workflow.RecipeEdit = savedEdit with { Path = destination };
            if (key != null) { WorkflowKeys.Remember(destination, key, false); workflow.EncryptionIdentity = WorkflowKeys.Identity(destination); }
        }
        finally
        {
            WorkflowKeys.Forget(temporary);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal static Workflow OpenRecipeEditor(string path, string recipeId)
    {
        path = Path.GetFullPath(path);
        using var db = Connect(path); using var tx = db.BeginTransaction(deferred: true);
        var saved = Document(db, tx);
        var catalog = ReadRecipeCatalog(db, tx);
        var recipe = catalog.Recipes.SingleOrDefault(r => r.Id == recipeId) ?? throw new InvalidDataException("Recipe no longer exists.");
        var flow = saved.Document.Deserialize<Workflow>(Json)!;
        ReadRecipe(db, tx, recipe.Id, recipe.CurrentRevision).ApplyTo(flow);
        WorkflowStore.Validate(flow);
        flow.FilePath = path; flow.Name = Path.GetFileNameWithoutExtension(path);
        flow.StorageRevisions[path] = saved.Revision;
        if (WorkflowKeys.IsEncrypted(path)) flow.EncryptionIdentity = WorkflowKeys.Identity(path);
        flow.RecipeEdit = new(path, recipe.Id, recipe.Name, recipe.CurrentRevision, catalog.Revision, recipe.SideRecipe, ReadRecipe(db, tx, recipe.Id, recipe.CurrentRevision).EntrySignature);
        return flow;
    }

    /// <summary>Saves the selected recording and shared configuration in one transaction, without
    /// substituting an alternative recording for the original workflow's relational step rows.</summary>
    internal static void SaveRecipeEditor(Workflow editor)
    {
        var lease = editor.RecipeEdit ?? throw new InvalidOperationException("No recipe is selected for editing.");
        var path = Path.GetFullPath(editor.FilePath ?? throw new InvalidDataException("The workflow has no file."));
        if (!path.Equals(lease.Path, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Recipe editor source differs from the destination. Use Save Workflow As to copy the complete file.");
        string rootRevision = "";
        var catalog = MutateRecipes(path, lease.CatalogRevision, (db, tx, current) =>
        {
            var old = Document(db, tx);
            if (!editor.StorageRevisions.TryGetValue(path, out var expected) || expected != old.Revision)
                throw new IOException("The workflow changed in another window. Reopen the recipe before saving.");
            var recipe = current.Recipes.SingleOrDefault(r => r.Id == lease.RecipeId) ?? throw new InvalidDataException("Recipe was deleted.");
            if (recipe.CurrentRevision != lease.Revision) throw new IOException("The recipe changed in another window. Reopen it before saving.");
            var recording = RecipeRecording.Capture(editor);
            CommitRecipe(db, tx, recipe.Id, recording, editor.UpdatedAt.ToString("O"));
            var root = JsonSerializer.Deserialize<Workflow>(JsonSerializer.Serialize(editor, Json), Json)!;
            if (recipe.Id != current.OriginalRecipe)
                RecipeRecording.Capture(old.Document.Deserialize<Workflow>(Json)!).ApplyTo(root);
            WorkflowStore.Validate(root);
            var previous = old.Document.ToJsonString(Json);
            if (WorkflowHistory.Content(old.Document.Deserialize<Workflow>(Json)!) != WorkflowHistory.Content(root))
                Exec(db, tx, "INSERT OR IGNORE INTO revisions VALUES($p0,$p1,$p2,$p3)", old.Revision, old.Document["UpdatedAt"]!.GetValue<string>(), previous, Hash(previous));
            rootRevision = WriteCurrentDocument(db, tx, root, old.Source);
            Document(db, tx);
        });
        var updated = catalog.Recipes.Single(r => r.Id == lease.RecipeId);
        editor.StorageRevisions[path] = rootRevision;
        editor.RecipeEdit = new(path, updated.Id, updated.Name, updated.CurrentRevision, catalog.Revision, lease.SideRecipe, lease.EntrySignature);
    }

    /// <summary>Consistent SQLite backup, including recipes and all histories, then atomic publication.</summary>
    internal static string CopyWorkflowContainer(string source, string destination, string? expectedRevision)
    {
        source = Path.GetFullPath(source); destination = Path.GetFullPath(destination);
        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Choose a separate workflow file.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var staging = destination + ".copying-" + Guid.NewGuid().ToString("N");
        using var guard = new FileStream(destination + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var password = WorkflowKeys.Get(source);
        try
        {
            using (var input = Connect(source))
            using (var output = Connect(staging, create: true, password: password))
                input.BackupDatabase(output);
            string revision;
            using (var verify = Connect(staging, password: password))
            using (var tx = verify.BeginTransaction(deferred: true))
            {
                revision = Document(verify, tx).Revision;
                if (expectedRevision != null && revision != expectedRevision) throw new IOException("The source workflow changed. Reopen it before copying its recipes.");
                if (HasRecipes(verify, tx)) ReadRecipeCatalog(verify, tx);
            }
            File.Move(staging, destination, overwrite: true);
            if (password != null) WorkflowKeys.Remember(destination, password, false);
            return revision;
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}
