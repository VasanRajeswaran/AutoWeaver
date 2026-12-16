using System.IO;
using System.Text.Json.Nodes;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

internal static class WorkflowFileChecks
{
    internal static void Run(string report, string? source = null, string? destination = null)
    {
        File.WriteAllText(report, "");
        void Check(string name, bool ok)
        {
            File.AppendAllText(report, (ok ? "PASS " : "FAIL ") + name + Environment.NewLine);
            if (!ok) throw new InvalidOperationException(name);
        }
        var root = Path.Combine(Path.GetTempPath(), "AutoWeaver-file-check-" + Guid.NewGuid().ToString("N"));
        var store = new WorkflowStore(Path.Combine(root, "library"));
        var nest = new StepNest();
        var flow = new Workflow { Name = "Old name", Nests = [nest], Steps = new()
        {
            new() { Kind = "click", Selector = "#choice", NestId = nest.Id, Hints = new() { Name = "Choice", Question = "Pick an option", QuestionSource = "accessible" } },
            new() { Kind = "click", Selector = "#choice", NestId = nest.Id, Hints = new() { Name = "Choice", Question = "Pick an option", QuestionSource = "accessible" } },
            new() { Kind = "wait", Value = "1" }
        }};
        var path = Path.Combine(root, "Filename is the name.awflow");
        var ids = flow.Steps.Select(s => s.Id).ToArray();
        store.SaveAs(flow, path);
        Check("filename determines name", WorkflowStore.ReadFile(path).Name == "Filename is the name");
        var opened = store.Open(path);
        foreach (var n in opened.Nests) n.ChooseAvailable = true;
        store.Save(opened);
        var loaded = WorkflowStore.ReadFile(path);
        Check("Save updates the opened file and retains Auto Rotate", loaded.Nests.All(n => n.ChooseAvailable));
        Check("save and reload retain exact step order", ids.SequenceEqual(loaded.Steps.Select(s => s.Id)));
        Check("history stays inside the container without sidecars", !File.Exists(path + ".previous") && !File.Exists(path + ".previous.awflow") && WorkflowDatabase.History(path).Count > 1);
        Check("library remembers source after restart", new WorkflowStore(store.DirectoryPath).LoadAll().Single().FilePath == path);
        var node = System.Text.Json.JsonSerializer.SerializeToNode(loaded)!;
        var steps = node["Steps"]!.AsArray(); var first = steps[0]!.DeepClone();
        steps.RemoveAt(0); steps.Add(first);
        var damaged = Path.Combine(root, "damaged.json"); File.WriteAllText(damaged, node.ToJsonString());
        var rejected = false;
        try { WorkflowStore.ReadFile(damaged); } catch (InvalidDataException) { rejected = true; }
        Check("inconsistent layout is rejected rather than reordered", rejected);
        opened.Steps.Move(2, 0); store.Save(opened);
        Check("intentional editor move is retained", WorkflowStore.ReadFile(path).Steps.Select(s => s.Id).SequenceEqual(opened.Steps.Select(s => s.Id)));
        var separated = new Workflow { Nests = [new StepNest { ChooseAvailable = true }], Steps = new() };
        separated.Steps.Add(new() { Kind = "wait", Value = "1", NestId = separated.Nests[0].Id });
        separated.Steps.Add(new() { Kind = "wait", Value = "1" });
        separated.Steps.Add(new() { Kind = "wait", Value = "1", NestId = separated.Nests[0].Id });
        var order = separated.Steps.Select(s => s.Id).ToArray();
        Check("separated nest is split without moving steps", WorkflowLayout.SplitSeparatedNests(separated) == 1 && order.SequenceEqual(separated.Steps.Select(s => s.Id)));
        Check("split nest retains Auto Rotate", separated.Nests.All(n => n.ChooseAvailable));
        Check("execution preserves separated blocks", StepNests.Plan(separated, separated.Steps).Select(s => s.Id).SequenceEqual(order));
        if (source != null && destination != null)
        {
            var original = File.ReadAllBytes(source);
            var legacy = WorkflowStore.ReadFile(source);
            var layout = WorkflowLayout.Capture(legacy);
            foreach (var n in legacy.Nests) n.ChooseAvailable = true;
            store.Export(legacy, destination);
            var rebuilt = WorkflowStore.ReadFile(destination);
            Check("supplied workflow retains every step and membership", layout.SequenceEqual(WorkflowLayout.Capture(rebuilt)));
            Check("all supplied nests persist Auto Rotate", rebuilt.Nests.All(n => n.ChooseAvailable));
            Check("original workflow unchanged", original.SequenceEqual(File.ReadAllBytes(source)));
        }
        File.AppendAllText(report, "ALL PASSED" + Environment.NewLine);
    }
}
