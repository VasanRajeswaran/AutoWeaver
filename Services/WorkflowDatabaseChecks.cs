using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AutoWeaver.Models;
using Microsoft.Data.Sqlite;

namespace AutoWeaver.Services;

internal static class WorkflowDatabaseChecks
{
    internal static async Task RunAsync(string report, string? source, string? destination)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Test isolation required.");
        File.WriteAllText(report, "");
        void Check(string name, bool ok) { File.AppendAllText(report, (ok ? "PASS " : "FAIL ") + name + "\n"); if (!ok) throw new Exception(name); }
        var root = Path.Combine(Path.GetTempPath(), "awflow-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var store = new WorkflowStore(Path.Combine(root, "library"));
        var sharedPath = Path.Combine(root, "Shared.awflow");
        var shared = new Workflow { Steps = new(Enumerable.Range(0, 1200).Select(_ => new WorkflowStep { Kind="wait", Value="1" })) };
        store.SaveAs(shared, sharedPath);
        var peer = WorkflowStore.ReadFile(sharedPath);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var watch = Stopwatch.StartNew();
        store.SaveViewState(shared);
        watch.Stop();
        File.AppendAllText(report,$"METRIC unchanged view, 1200 steps, {watch.Elapsed.TotalMilliseconds:F1} ms, {GC.GetAllocatedBytesForCurrentThread()-before} bytes\n");
        var sameRevision = WorkflowStore.ReadFile(sharedPath).StorageRevisions[sharedPath] == peer.StorageRevisions[sharedPath];
        shared.Editor = new(){ TopStepId=shared.Steps[1].Id, SelectedStepIds=[shared.Steps[2].Id] };
        store.SaveViewState(shared);
        var folded = WorkflowStore.ReadFile(sharedPath);
        var changed = folded.Editor?.TopStepId == shared.Editor.TopStepId;
        peer.Editor = new(){ TopStepId=peer.Steps[3].Id };
        store.SaveViewState(peer);
        var protectedSelection = WorkflowStore.ReadFile(sharedPath).StorageRevisions[sharedPath] == folded.StorageRevisions[sharedPath];
        var other = new Workflow { Steps = new() { new() { Kind="wait", Value="5" } } };
        var otherPath = Path.Combine(root,"Another.awflow");
        store.SaveAs(other,otherPath);
        File.Copy(otherPath, sharedPath, overwrite:true);
        var replacedBytes = File.ReadAllBytes(sharedPath);
        shared.LastRun = new(){ At=DateTimeOffset.UtcNow, Outcome="failed" };
        store.RecordRun(shared);
        var protectedSummary = File.ReadAllBytes(sharedPath).SequenceEqual(replacedBytes);
        try { store.Delete(shared); } catch (IOException) { }
        var protectedDelete = File.Exists(sharedPath);
        File.Copy(otherPath,otherPath+".previous.awflow");
        store.Delete(other);
        var protectedNeighbor = File.Exists(otherPath+".previous.awflow");
        File.AppendAllText(report,$"METRIC unchanged={sameRevision}, changed={changed}, staleProtected={protectedSelection}, replacementProtected={protectedSummary}, deleteProtected={protectedDelete}, neighborProtected={protectedNeighbor}\n");
        Check("unchanged view leaves peer revision valid", sameRevision);
        Check("changed selection persists", changed);
        Check("stale editor cannot overwrite newer selection", protectedSelection);
        Check("replacement file cannot inherit a run summary",protectedSummary);
        Check("replacement file cannot be deleted from an obsolete editor",protectedDelete);
        Check("delete leaves adjacent files alone",protectedNeighbor);
        var flow = new Workflow { Name = "Fixture", Steps = new() { new() { Kind = "wait", Value = "1" }, new() { Kind = "wait", Value = "2" } } };
        var path = Path.Combine(root, "Fixture.awflow");
        store.SaveAs(flow, path);
        Check("SQLite file published with expected name", WorkflowDatabase.IsDatabase(path) && WorkflowStore.ReadFile(path).Name == "Fixture");
        var original = flow.Steps.Select(s => s.Id).ToArray();
        flow.Steps.Move(0, 1); store.Save(flow);
        Check("explicit step order survives save", WorkflowStore.ReadFile(path).Steps.Select(s => s.Id).SequenceEqual(original.Reverse()));
        Check("embedded version retains previous order without a sidecar", !File.Exists(path + ".previous.awflow") && WorkflowDatabase.History(path).Any(v=>!v.Current&&v.Document.Steps.Select(s=>s.Id).SequenceEqual(original)));
        var first = WorkflowStore.ReadFile(path); var stale = WorkflowStore.ReadFile(path);
        first.Steps[0].Value = "3"; store.Save(first);
        store.SaveViewState(stale); // Metadata updates must not bless an obsolete editor revision.
        var conflict = false; try { store.Save(stale); } catch (IOException) { conflict = true; }
        Check("stale window cannot overwrite newer save", conflict && WorkflowStore.ReadFile(path).Steps[0].Value == "3");
        var currentEditor = WorkflowStore.ReadFile(path); store.SaveViewState(currentEditor); store.Save(currentEditor);
        Check("same editor can save after view-state patch", WorkflowStore.ReadFile(path).Steps[0].Value == "3");
        var rollback = WorkflowStore.ReadFile(path); rollback.Steps.Clear(); rollback.Steps.Add(new() { Kind = "wait", Value = "9" });
        WorkflowDatabase.BeforeCommitForTests = () => throw new IOException("simulated disk failure");
        try { store.Save(rollback); } catch (IOException) { } finally { WorkflowDatabase.BeforeCommitForTests = null; }
        Check("failure before commit rolls back all changes", WorkflowStore.ReadFile(path).Steps.Count == 2 && WorkflowStore.ReadFile(path).Steps[0].Value == "3");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--awflow-crash-check"); start.ArgumentList.Add(path);
        using (var child = Process.Start(start)!) { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); Check("writer terminated inside transaction", child.ExitCode == 87); }
        Check("hot journal recovers after process crash", WorkflowStore.ReadFile(path).Steps.Count == 2 && WorkflowStore.ReadFile(path).Steps[0].Value == "3");
        var failedFirst = Path.Combine(root, "Failed first save.awflow");
        WorkflowDatabase.BeforeCommitForTests = () => throw new IOException("first save failure");
        try { store.SaveAs(WorkflowStore.ReadFile(path), failedFirst); } catch (IOException) { } finally { WorkflowDatabase.BeforeCommitForTests = null; }
        Check("failed first save never publishes incomplete file", !File.Exists(failedFirst));
        var damaged = Path.Combine(root, "Damaged.awflow"); File.Copy(path, damaged);
        using (var db = new SqliteConnection("Data Source=" + damaged + ";Pooling=False"))
        {
            db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "UPDATE steps SET properties=replace(properties,'\"3\"','\"7\"') WHERE position=0"; cmd.ExecuteNonQuery();
        }
        var rejected = false; try { WorkflowStore.ReadFile(damaged); } catch (InvalidDataException) { rejected = true; }
        Check("changed action payload is detected", rejected);
        var recovered = WorkflowDatabase.Recover(damaged);
        Check("embedded history recovers a valid earlier revision", recovered.Steps.Count == 2);
        var savedBackup = WorkflowDatabase.Recover(path);
        Check("embedded recovery is readable without changing original", savedBackup.Steps.Count == 2 && WorkflowStore.ReadFile(path).Steps[0].Value == "3" && !File.Exists(path+".previous.awflow"));
        var missing = WorkflowStore.ReadFile(path); store.SaveAs(missing, Path.Combine(root, "Missing.awflow"));
        File.Move(missing.FilePath!, missing.FilePath! + ".moved");
        Check("missing external file cannot silently run stale cache", !store.LoadAll().Any(w => w.Id == missing.Id) && store.Warnings.Count > 0);
        using (var db = new SqliteConnection("Data Source=" + path + ";Pooling=False;Foreign Keys=True"))
        {
            db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "UPDATE steps SET group_id='missing' WHERE position=0";
            var fk = false; try { cmd.ExecuteNonQuery(); } catch (SqliteException) { fk = true; }
            Check("database rejects dangling group membership", fk);
        }
        var unsupported = Path.Combine(root, "Future.awflow"); File.Copy(path, unsupported);
        using (var db = new SqliteConnection("Data Source=" + unsupported + ";Pooling=False"))
        {
            db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA user_version=999"; cmd.ExecuteNonQuery();
        }
        var futureRejected = false; try { WorkflowStore.ReadFile(unsupported); } catch (InvalidDataException) { futureRejected = true; }
        Check("unsupported schema is rejected without migration guesses", futureRejected);
        Check("library contains references, not workflow copies", !Directory.GetFiles(store.DirectoryPath).Any(f => f.EndsWith(".awflow") || Guid.TryParse(Path.GetFileNameWithoutExtension(f), out _)));
        var external = WorkflowStore.ReadFile(path); store.Open(path); external.Steps[0].Value = "8"; store.Save(external);
        Check("library reload reads external file", store.LoadAll().Single(w => w.Id == external.Id).Steps[0].Value == "8");
        external.Steps.Clear(); store.Save(external);
        Check("deleting the final step persists an empty file", WorkflowStore.ReadFile(path).Steps.Count == 0);
        store.Delete(external);
        Check("delete removes actual file and recovery copy", !File.Exists(path) && !File.Exists(path + ".previous.awflow") && !store.LoadAll().Any(w => w.Id == external.Id));
        if (source != null && destination != null)
        {
            var unchanged = File.ReadAllBytes(source);
            var imported = WorkflowStore.ReadFile(source);
            foreach (var nest in imported.Nests) nest.ChooseAvailable = true;
            var steps = JsonSerializer.Serialize(imported.Steps); var groups = JsonSerializer.Serialize(imported.Groups); var nests = JsonSerializer.Serialize(imported.Nests);
            store.SaveAs(imported, destination);
            var read = WorkflowStore.ReadFile(destination);
            Check("all original step properties and order survive migration", steps == JsonSerializer.Serialize(read.Steps));
            Check("groups and nests survive migration exactly", groups == JsonSerializer.Serialize(read.Groups) && nests == JsonSerializer.Serialize(read.Nests));
            Check("migration leaves original JSON untouched", unchanged.SequenceEqual(File.ReadAllBytes(source)));
            Check("library restart opens the authoritative file", store.LoadAll().Single(w => w.Id == imported.Id).FilePath == destination);
        }
        File.AppendAllText(report, "ALL PASSED\n");
    }
}
