using System.IO;
using AutoWeaver.Models;
using AutoWeaver.Services.Recipes;

namespace AutoWeaver.Services;
internal static class RecipeStorageChecks
{
    internal static void Run(string report)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Isolation required.");
        File.WriteAllText(report, "");
        void Check(string name, bool ok) { File.AppendAllText(report, (ok ? "PASS " : "FAIL ") + name + "\n"); if (!ok) throw new Exception(name); }
        bool Refused(Action action) { try { action(); return false; } catch (IOException) { return true; } catch (InvalidOperationException) { return true; } }
        var root = Path.Combine(TestIsolation.Root!, "recipe-storage"); Directory.CreateDirectory(root);
        var store = new WorkflowStore(Path.Combine(root, "library"));
        var path = Path.Combine(root, "Recipes.awflow");
        var flow = new Workflow { Steps = new() { new() { Kind = "wait", Label = "Original", DelayMs = 10 } } };
        store.SaveAs(flow, path);
        flow.Steps[0].DelayMs = 20; store.Save(flow);
        flow.Steps[0].DelayMs = 30; store.Save(flow);
        var ids = flow.Steps.Select(s => s.Id).ToArray();
        var originalHistory = WorkflowDatabase.History(path).Count;
        WorkflowDatabase.BeforeCommitForTests = () => throw new IOException("Injected migration failure");
        try { Check("migration failure is reported", Refused(() => WorkflowDatabase.InitializeRecipes(path))); }
        finally { WorkflowDatabase.BeforeCommitForTests = null; }
        Check("failed migration leaves no partial catalog", WorkflowDatabase.RecipeCatalogFor(path) == null);
        Check("failed migration preserves steps", WorkflowStore.ReadFile(path).Steps.Select(s => s.Id).SequenceEqual(ids));
        var catalog = WorkflowDatabase.InitializeRecipes(path);
        Check("migration creates one default recipe, matching disabled", catalog.Recipes.Count == 1 && catalog.DefaultRecipe == catalog.OriginalRecipe && !catalog.MatchingEnabled);
        Check("legacy versions migrated independently", WorkflowDatabase.RecipeHistory(path, catalog.OriginalRecipe).Count == 3);
        Check("legacy workflow history retained", WorkflowDatabase.History(path).Count == originalHistory);
        Check("migration is idempotent", WorkflowDatabase.InitializeRecipes(path).Revision == catalog.Revision);
        var recoverBytes = File.ReadAllBytes(path);
        var recoverySupported = false;
        try { recoverySupported = WorkflowDatabase.Recover(path).Steps.Select(s => s.Id).SequenceEqual(ids); }
        catch (InvalidDataException) { }
        Check("schema three projection recovery reads valid embedded history", recoverySupported);
        Check("projection recovery never modifies the recipe container", recoverBytes.SequenceEqual(File.ReadAllBytes(path)));
        var crashStart = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false,CreateNoWindow=true };
        crashStart.ArgumentList.Add("--awflow-crash-check"); crashStart.ArgumentList.Add(path);
        using (var child = System.Diagnostics.Process.Start(crashStart)!) {
            if (!child.WaitForExit(30000)) { child.Kill(entireProcessTree:true); throw new TimeoutException("Isolated recipe crash check timed out."); }
            Check("schema three writer exits inside its transaction", child.ExitCode==87);
        }
        Check("crash rolls back projection and recipe catalog together", WorkflowDatabase.RecipeCatalogFor(path)!.Revision==catalog.Revision && WorkflowStore.ReadFile(path).Steps[0].DelayMs==30 && WorkflowDatabase.RecipeHistory(path,catalog.OriginalRecipe).Count==3);
        using (new FileStream(path+".lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
            Check("locked recipe save is refused without changing catalog",Refused(()=>WorkflowDatabase.SetRecipeMatching(path,catalog.Revision,true)));
        Check("lock failure preserves committed catalog",WorkflowDatabase.RecipeCatalogFor(path)!.Revision==catalog.Revision);


        var recording = new RecipeRecording { StartUrl = "https://fixture.invalid/", Steps = new() { new() { Kind = "wait", Label = "Alternative", DelayMs = 40 } } };
        catalog = WorkflowDatabase.AddRecipe(path, catalog.Revision, "Seasonal", recording);
        var alternative = catalog.Recipes.Single(r => r.Id != catalog.OriginalRecipe);
        Check("alternative does not replace original", WorkflowStore.ReadFile(path).Steps[0].Label == "Original");
        Check("new recipe has independent version one", alternative.Version == 1 && WorkflowDatabase.RecipeHistory(path, alternative.Id).Count == 1);
        var beforeValidation = System.Text.Json.JsonSerializer.Serialize(recording);
        recording.Validate();
        Check("Recipe validation preserves the input graph", beforeValidation == System.Text.Json.JsonSerializer.Serialize(recording));
        var independent = new Workflow();
        recording.ApplyTo(independent);
        independent.Steps[0].Label = "Edited separately";
        Check("Editing a loaded recipe keeps its recording isolated", recording.Steps[0].Label == "Alternative");
        var firstRevision = alternative.CurrentRevision;
        recording.Steps[0].DelayMs = 50;
        catalog = WorkflowDatabase.SaveRecipe(path, catalog.Revision, alternative.Id, firstRevision, recording);
        alternative = catalog.Recipes.Single(r => r.Id == alternative.Id);
        Check("editing appends a revision", alternative.Version == 2);
        Check("old revision remains immutable", WorkflowDatabase.ReadRecipe(path, alternative.Id, firstRevision).Steps[0].DelayMs == 40);
        Check("history pagination is metadata-only and ordered", WorkflowDatabase.RecipeHistory(path, alternative.Id, 1, 1).Single().Id == firstRevision);
        Check("stale recipe writer refused", Refused(() => WorkflowDatabase.SaveRecipe(path, catalog.Revision, alternative.Id, firstRevision, recording)));
        catalog = WorkflowDatabase.SaveRecipe(path, catalog.Revision, alternative.Id, alternative.CurrentRevision, recording, firstRevision);
        alternative = catalog.Recipes.Single(r => r.Id == alternative.Id);
        Check("restore appends new revision", alternative.Version == 3 && WorkflowDatabase.ReadRecipe(path, alternative.Id, alternative.CurrentRevision).Steps[0].DelayMs == 40);
        Check("restore provenance retained", WorkflowDatabase.RecipeHistory(path, alternative.Id).First().RestoredFrom == firstRevision);
        var stale = catalog.Revision;
        catalog = WorkflowDatabase.ConfigureRecipe(path, catalog.Revision, alternative.Id, "Seasonal renamed", true, true);
        Check("default can change without changing original recording", catalog.DefaultRecipe == alternative.Id && WorkflowStore.ReadFile(path).Steps[0].Label == "Original");
        Check("stale catalog writer refused", Refused(() => WorkflowDatabase.SetRecipeMatching(path, stale, true)));
        Check("default cannot be disabled", Refused(() => WorkflowDatabase.ConfigureRecipe(path, catalog.Revision, alternative.Id, alternative.Name, false)));
        catalog = WorkflowDatabase.SetRecipeMatching(path, catalog.Revision, true);
        Check("master checkbox persisted", WorkflowDatabase.RecipeCatalogFor(path)!.MatchingEnabled);
        flow = WorkflowStore.ReadFile(path); flow.Steps[0].DelayMs = 60; store.Save(flow);
        catalog = WorkflowDatabase.RecipeCatalogFor(path)!;
        Check("ordinary saves update original recipe", WorkflowDatabase.ReadRecipe(path, catalog.OriginalRecipe, catalog.Recipes.Single(r => r.Id == catalog.OriginalRecipe).CurrentRevision).Steps[0].DelayMs == 60);
        Check("ordinary saves preserve alternatives and chosen default", catalog.DefaultRecipe == alternative.Id && catalog.Recipes.Single(r => r.Id == alternative.Id).Version == 3);
        flow.Groups.Add(new StepGroup { Name = "Display group", Collapsed = false }); store.Save(flow);
        var beforeFold = WorkflowDatabase.RecipeCatalogFor(path)!;
        flow.Groups[0].Collapsed = true; store.SaveViewState(flow);
        Check("folding groups does not create recipe versions", WorkflowDatabase.RecipeCatalogFor(path)!.Revision == beforeFold.Revision);
        catalog = WorkflowDatabase.RecipeCatalogFor(path)!;
        var original = catalog.Recipes.Single(r => r.Id == catalog.OriginalRecipe);
        var originalRecording = WorkflowDatabase.ReadRecipe(path, original.Id, original.CurrentRevision);
        originalRecording.Steps[0].DelayMs = 70;
        catalog = WorkflowDatabase.SaveRecipe(path, catalog.Revision, original.Id, original.CurrentRevision, originalRecording);
        Check("editing original through recipe store updates root atomically", WorkflowStore.ReadFile(path).Steps[0].DelayMs == 70);
        var beforeFailure = catalog;
        WorkflowDatabase.BeforeCommitForTests = () => throw new IOException("Injected recipe edit failure");
        try { Check("failed edit is reported", Refused(() => WorkflowDatabase.ConfigureRecipe(path, catalog.Revision, alternative.Id, "Must not persist", true))); }
        finally { WorkflowDatabase.BeforeCommitForTests = null; }
        Check("failed edit rolls back catalog and metadata", WorkflowDatabase.RecipeCatalogFor(path)!.Revision == beforeFailure.Revision && WorkflowDatabase.RecipeCatalogFor(path)!.Recipes.All(r => r.Name != "Must not persist"));
        var moved = Path.Combine(root, "Copied.awflow"); File.Copy(path, moved);
        Check("copying single workflow carries recipe history", WorkflowDatabase.RecipeHistory(moved, alternative.Id).Count == 3);
        var editing = WorkflowDatabase.OpenRecipeEditor(path, alternative.Id);
        var staleEditor = WorkflowDatabase.OpenRecipeEditor(path, alternative.Id);
        editing.Steps[0].Label = "Edited alternative"; editing.NaturalScrolling = true;
        store.Save(editing);
        Check("editor save targets the alternative", WorkflowDatabase.OpenRecipeEditor(path, alternative.Id).Steps[0].Label == "Edited alternative");
        Check("editor save preserves original steps", WorkflowStore.ReadFile(path).Steps[0].Label == "Original");
        Check("editor save persists shared settings", WorkflowStore.ReadFile(path).NaturalScrolling);
        Check("stale editor cannot overwrite recipe", Refused(() => store.Save(staleEditor)));
        var alternateCopy = Path.Combine(root, "Edited copy.awflow");
        editing.Steps[0].DelayMs = 90; store.SaveAs(editing, alternateCopy);
        Check("save as moves editor lease to copy", editing.RecipeEdit?.Path == alternateCopy);
        Check("save as includes other recipes", WorkflowDatabase.RecipeCatalogFor(alternateCopy)!.Recipes.Count == 2);
        Check("save as includes unsaved recipe edits", WorkflowDatabase.OpenRecipeEditor(alternateCopy, alternative.Id).Steps[0].DelayMs == 90);
        Check("save as preserves source recording", WorkflowDatabase.OpenRecipeEditor(path, alternative.Id).Steps[0].DelayMs == 40);
        var imported = store.Import(alternateCopy);
        Check("import creates independent identity", imported.Id != editing.Id);
        Check("import preserves full recipe history", WorkflowDatabase.RecipeHistory(imported.FilePath!, alternative.Id).Count == WorkflowDatabase.RecipeHistory(alternateCopy, alternative.Id).Count);
        WorkflowDatabase.Encrypt(path, "Recipe fixture password 2026!", true);
        Check("encrypted file retains recipe catalog", WorkflowDatabase.RecipeCatalogFor(path)!.Recipes.Count == 2);
        Check("encrypted history can be read", WorkflowDatabase.ReadRecipe(path, alternative.Id, firstRevision).Steps[0].DelayMs == 40);
        var secured = WorkflowDatabase.OpenRecipeEditor(path, alternative.Id);
        var securedCopy = Path.Combine(root, "Encrypted copy.awflow"); store.SaveAs(secured, securedCopy);
        Check("encrypted save as remains encrypted", WorkflowKeys.IsEncrypted(securedCopy));
        Check("encrypted copy retains complete catalog", WorkflowDatabase.RecipeCatalogFor(securedCopy)!.Recipes.Count == 2);
        var encryptedImport=store.Import(securedCopy);
        Check("encrypted import keeps the key, independent identity and complete recipe history",
            encryptedImport.Id!=secured.Id && WorkflowKeys.IsEncrypted(encryptedImport.FilePath!) &&
            WorkflowDatabase.Unlock(encryptedImport.FilePath!,"Recipe fixture password 2026!",false).Id==encryptedImport.Id &&
            WorkflowDatabase.RecipeHistory(encryptedImport.FilePath!,alternative.Id).Count==WorkflowDatabase.RecipeHistory(securedCopy,alternative.Id).Count);
        Check("no previous workflow sidecar created", !File.Exists(path + ".previous.awflow"));
        catalog = WorkflowDatabase.RecipeCatalogFor(path)!;
        Check("default deletion refused", Refused(() => WorkflowDatabase.DeleteRecipe(path, catalog.Revision, catalog.DefaultRecipe)));
        catalog = WorkflowDatabase.DeleteRecipe(path, catalog.Revision, catalog.OriginalRecipe);
        Check("deleting nondefault original preserves selected recording", catalog.Recipes.Count == 1 && catalog.OriginalRecipe == alternative.Id && WorkflowStore.ReadFile(path).Steps[0].Label == "Edited alternative");
        Check("deletion preserves selected independent history", WorkflowDatabase.RecipeHistory(path, alternative.Id).Count == 4);
        var runtimePath = Path.Combine(root, "Runtime.awflow");
        var runtime = new Workflow(); runtime.Steps.Add(new() { Kind = "wait", Label = "Default A", DelayMs = 100 }); store.SaveAs(runtime, runtimePath);
        var runCatalog = WorkflowDatabase.InitializeRecipes(runtimePath);
        var b = RecipeRecording.Capture(runtime); b.Steps[0].Label = "Default B";
        runCatalog = WorkflowDatabase.AddRecipe(runtimePath, runCatalog.Revision, "B", b);
        var bInfo = runCatalog.Recipes.Single(r => r.Name == "B");
        runCatalog = WorkflowDatabase.ConfigureRecipe(runtimePath, runCatalog.Revision, bInfo.Id, "B", true, true);
        var replay = new ReplayOptions(); var runFlow = WorkflowStore.ReadFile(runtimePath);
        RecipeRunPreparation.Prepare(runFlow, replay);
        Check("full run selects latest default with matching disabled", runFlow.Steps[0].Label == "Default B" && replay.RecipeManifest!.Versions.Count == 1);
        b.Steps[0].Label = "Changed B";
        runCatalog = WorkflowDatabase.SaveRecipe(runtimePath, runCatalog.Revision, bInfo.Id, bInfo.CurrentRevision, b);
        RecipeRunPreparation.Prepare(runFlow, replay);
        Check("active run keeps immutable pinned recording after edit", runFlow.Steps[0].Label == "Default B");
        RecipeRunPreparation.Prepare(runFlow, new ReplayOptions());
        Check("next run receives latest recording", runFlow.Steps[0].Label == "Changed B");
        replay.UseRecipeDefault = false; RecipeRunPreparation.Prepare(runFlow, replay);
        Check("partial runs discard adaptive manifest", replay.RecipeManifest == null && runFlow.Steps[0].Label == "Changed B");
        var editor = WorkflowDatabase.OpenRecipeEditor(runtimePath, bInfo.Id);
        WorkflowDatabase.RecordRecipeRun(runtimePath, runtime.Id, [bInfo.Id, bInfo.Id], true);
        var stats = WorkflowDatabase.RecipeCatalogFor(runtimePath)!.Recipes.Single(r => r.Id == bInfo.Id);
        Check("run statistics count each recipe once", stats.Runs == 1 && stats.Successes == 1 && stats.LastSuccess != null);
        editor.Steps[0].DelayMs = 200; store.Save(editor);
        Check("statistics do not invalidate an open editor", WorkflowDatabase.OpenRecipeEditor(runtimePath, bInfo.Id).Steps[0].DelayMs == 200);
        var checkpoint = Path.Combine(root, "adaptive-checkpoint.json");
        File.WriteAllText(checkpoint, "stale");
        RunCheckpoints.Save(checkpoint, new() { Workflow = runtime, Options = new() { RecipeManifest = new() { MatchingEnabled = true } } }, runtime.Steps[0], 0, new Dictionary<string,string>(), null);
        Check("adaptive run cannot leave a stale restart checkpoint", !File.Exists(checkpoint));
        var legacyPath = Path.Combine(root, "Legacy input.json");
        File.WriteAllText(legacyPath, System.Text.Json.JsonSerializer.Serialize(new Workflow { Steps = new() { new() { Kind = "wait", Label = "Legacy imported", DelayMs = 50 } } }));
        runCatalog = WorkflowDatabase.RecipeCatalogFor(runtimePath)!;
        runCatalog = WorkflowDatabase.ImportRecipeFromFile(runtimePath, runCatalog.Revision, legacyPath);
        var importedLegacy = runCatalog.Recipes.Single(r => r.Name == "Legacy input");
        Check("legacy JSON imports as an independent recipe", WorkflowDatabase.ReadRecipe(runtimePath, importedLegacy.Id, importedLegacy.CurrentRevision).Steps[0].Label == "Legacy imported");
        var containerImportPath = Path.Combine(root, "Import destination.awflow"); store.SaveAs(new Workflow { Steps = new() { new() { Kind = "wait", DelayMs = 50 } } }, containerImportPath);
        var importCatalog = WorkflowDatabase.InitializeRecipes(containerImportPath);
        importCatalog = WorkflowDatabase.ImportRecipeFromFile(containerImportPath, importCatalog.Revision, runtimePath);
        var importedContainer = importCatalog.Recipes.Single(r => r.Name == "Runtime");
        Check("SQLite import selects source default recipe", WorkflowDatabase.ReadRecipe(containerImportPath, importedContainer.Id, importedContainer.CurrentRevision).Steps[0].Label == "Changed B");
        var sideFixture = RecipeRecording.Capture(runtime); sideFixture.SideRecipe = true; sideFixture.EntrySignature = new string('A',64);
        importCatalog = WorkflowDatabase.AddRecipe(containerImportPath, importCatalog.Revision, "Side fixture", sideFixture);
        var sideInfo = importCatalog.Recipes.Single(r => r.SideRecipe);
        Check("side recipes cannot become default journeys", Refused(() => WorkflowDatabase.ConfigureRecipe(containerImportPath, importCatalog.Revision, sideInfo.Id, sideInfo.Name, true, true)));
        var sideEditor = WorkflowDatabase.OpenRecipeEditor(containerImportPath, sideInfo.Id); sideEditor.Steps[0].DelayMs = 75; store.Save(sideEditor);
        var sideSaved = WorkflowDatabase.ReadRecipe(containerImportPath, sideInfo.Id, WorkflowDatabase.RecipeCatalogFor(containerImportPath)!.Recipes.Single(r=>r.Id==sideInfo.Id).CurrentRevision);
        Check("side recipe editor preserves entry signature and kind", sideSaved.SideRecipe && sideSaved.EntrySignature == new string('A',64));
        RecipeDurabilityChecks.Run(root, Check);
        File.AppendAllText(report, "ALL PASSED\n");
    }
}
