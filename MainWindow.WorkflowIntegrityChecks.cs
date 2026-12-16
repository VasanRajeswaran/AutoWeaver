using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.FaultMatrix;

namespace AutoWeaver;
public partial class MainWindow
{
    internal static async Task CheckWorkflowIntegrityAsync(string file)
    {
        var lines = new List<string>(); var failures = 0;
        void Check(string name, bool ok) { if (!ok) failures++; lines.Add((ok ? "PASS " : "FAIL ") + name); File.WriteAllLines(file, lines); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var site = new FaultFixtureSite();
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        try
        {
            window.Show(); var clock = Stopwatch.StartNew();
            while (!window._ready && clock.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30, deadline.Token);
            if (!window._ready) throw new Exception("Studio did not initialize");
            window._engine.Proxy.UseDirect(); window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            var emptyFile = new Workflow { Steps = new() { new() { Kind="wait", Value="1" } } };
            window._store.Save(emptyFile);
            emptyFile.Steps.Clear();
            window._store.Save(emptyFile);
            window.SetWorkflow(emptyFile);
            window.New_Click(window, new RoutedEventArgs());
            Check("New Workflow detaches from an empty saved document",
                window._workflow.FilePath == null && window._workflow.Id != emptyFile.Id &&
                WorkflowStore.ReadFile(emptyFile.FilePath!).Steps.Count == 0);
            var pendingRestore = new Workflow { Steps = new() { new() { Kind="wait", Value="1" } } };
            pendingRestore.Editor = new() { TopStepId = pendingRestore.Steps[0].Id };
            window.SetWorkflow(pendingRestore);
            pendingRestore.Steps.Clear();
            await window.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            Check("queued scroll restoration tolerates a cleared editor",window.StepsList.Items.Count==0);
            var nest = new StepNest(); var first = new WorkflowStep { Label = "Choice A", NestId = nest.Id };
            var second = new WorkflowStep { Label = "Choice B", NestId = nest.Id }; var next = new WorkflowStep { Label = "Next" };
            var flow = new Workflow { Nests = [nest], Steps = new() { first, second, next } };
            window.SetWorkflow(flow);
            var autoRotate = window.BuildStepToolsMenu().Items.OfType<System.Windows.Controls.MenuItem>()
                .Single(i => i.Header?.ToString() == "Enable Auto Rotate For All Nests");
            autoRotate.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            Check("Tools command enables Auto Rotate and marks edits without being a checkbox", nest.ChooseAvailable && window._dirty && !autoRotate.IsCheckable);
            nest.ChooseAvailable = false;
            var before = flow.Steps.Select(s => s.Id).ToArray();
            for (var i = 0; i < 10; i++) { nest.Collapsed = !nest.Collapsed; window.RefreshNests(); }
            Check("actual editor nest folding preserves order", before.SequenceEqual(flow.Steps.Select(s => s.Id)));
            window._dragStart = new Point(1, 1); window._dragPressed = first; window._dragWholeGroup = true;
            window.StepsList.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });
            Check("mouse release clears pending group drag", window._dragStart == null && window._dragPressed == null && !window._dragWholeGroup);
            var skipped = RepairPlanner.ExpandSkippedNests(flow, RepairPlanner.Skipped(new[] { second, next }, next));
            Check("repair skipping a nest covers every enabled alternative", skipped.Count == 2 && skipped.Contains(first) && skipped.Contains(second) && !skipped.Contains(next));
            // Actual editor recording callback, not a reimplementation of its insertion logic.
            window._recordInsertIndex = 2;
            var a = new WorkflowStep { Label = "Recorded A" }; var b = new WorkflowStep { Label = "Recorded B" };
            window.OnRecordedStep(a); window.StepsList.SelectedItem = first; window.OnRecordedStep(b);
            Check("recording selection changes do not redirect insertion", flow.Steps.SequenceEqual(new[] { first, second, a, b, next }));
            window._recordInsertIndex = null;
            var recorded = "Apart from Asda, which other retailers do you use to buy groceries?";
            var probeStep = new WorkflowStep { Selector = "#answer", Hints = new() { Tag = "div", Text = "Tesco", Question = recorded, QuestionSource = "accessible", Group = new() { Role = "fieldset", Name = recorded } },
                Question = new() { Pattern = recorded.Replace("Asda", "$IGNORE$") } };
            async Task<bool> Probe(string mode, string[]? frames = null)
            {
                await window._engine.NavigateAsync(site.Url + "question-matching?mode=" + mode);
                var items = "[{primary:'#answer',alternatives:[],mode:'present',frames:" + JsonSerializer.Serialize(frames ?? []) + ",hints:" + TargetMatch.HintsJson(probeStep) + "}]";
                using var reply = JsonDocument.Parse(await window._engine.ExecuteScriptAsync("window.__autoweaver.probe(" + items + ")"));
                return reply.RootElement.GetProperty("results")[0].GetProperty("ready").GetBoolean();
            }
            Check("repair probe accepts correct question with ignored phrase", await Probe("legacy"));
            Check("repair probe rejects same selector under wrong question", !await Probe("different"));
            Check("repair probe rejects wrong answer text", !await Probe("wrong-answer"));
            Check("repair probe refuses a missing frame despite matching top-level control", !await Probe("legacy", ["#missingFrame"]));
            Check("repair probe resolves the candidate's frame", await Probe("nested-frame", ["#questionFrame"]));
            await window._engine.NavigateAsync(site.Url + "question-matching?mode=legacy");
            var recording = new Workflow(); window.SetWorkflow(recording);
            async Task Send(string label, bool amend = false, string[]? frames = null)
            {
                var message = JsonSerializer.Serialize(new { channel = window._engine.RecorderChannel, type = "step", frames = frames ?? [], step = new { kind = "fill", selector = "#notes", label, value = label, amend } });
                await window._engine.ExecuteScriptAsync("window.chrome.webview.postMessage(" + message + ")");
                await window._engine.FlushRecordingAsync();
            }
            await window._engine.StartRecordingAsync(includeStartingPage: false);
            await Send("A"); await Send("A edited", true); await Send("B");
            await window._engine.StopRecordingAsync();
            Check("fresh recording bridge preserves actions and typing amendments", recording.Steps.Select(s => s.Label).SequenceEqual(new[] { "A edited", "B" }));
            window._recordInsertIndex = 1;
            await window._engine.StartRecordingAsync(includeStartingPage: false);
            await Send("C"); window.StepsList.SelectedItem = recording.Steps.Last(); await Send("D");
            await window._engine.StopRecordingAsync(); window._recordInsertIndex = null;
            Check("append recording bridge keeps selected insertion anchor", recording.Steps.Select(s => s.Label).SequenceEqual(new[] { "A edited", "C", "D", "B" }));
            var countBeforeFrames = recording.Steps.Count;
            await window._engine.StartRecordingAsync(includeStartingPage: false);
            await Send("Frame A value", frames: ["#frameA"]);
            await Send("Frame B value", true, ["#frameB"]);
            await window._engine.StopRecordingAsync();
            Check("typing amendments never merge identically named fields in different frames", recording.Steps.Count == countBeforeFrames + 2
                && recording.Steps[countBeforeFrames].Value == "Frame A value" && recording.Steps.Last().Context.Frames.SequenceEqual(new[] { "#frameB" }));
            await window._engine.StartRecordingAsync(includeStartingPage: false);
            await Send("Delete this recorded field");
            var removed = recording.Steps.Last(); recording.Steps.Remove(removed);
            await Send("Late amendment", true);
            await window._engine.StopRecordingAsync();
            Check("late typing amendment cannot resurrect a deleted step at the end", !recording.Steps.Contains(removed));
            // Save/load and view-state patches must not rewrite step order or question rules.
            window._store.Save(flow); nest.Collapsed = true; window._store.SaveViewState(flow);
            var loaded = window._store.LoadAll().Single(w => w.Id == flow.Id);
            Check("save and view-state patch preserve ordered definitions", loaded.Steps.Select(s => s.Id).SequenceEqual(flow.Steps.Select(s => s.Id)));
            foreach (var running in new[] { false, true })
            {
                var group = new StepGroup { Name = "Delete group fixture" };
                var grouped = new Workflow { Groups = [group], Steps = new() { new() { Kind="wait", Value="1", GroupId=group.Id }, new() { Kind="wait", Value="2", GroupId=group.Id }, new() { Kind="wait", Value="3" } } };
                window.SetWorkflow(grouped); window.StepsList.SelectedItems.Clear(); window._contextGroupId=group.Id; window._running=running;
                window.DeleteStep_Click(window,new RoutedEventArgs());
                Check("group-header Delete removes its members with no selected row (running=" + running + ")",grouped.Steps.Count==1 && grouped.Steps[0].Value=="3" && window._dirty);
                window._running=false; window._contextGroupId=null;
            }
            window.SetWorkflow(recording);
            recording.Steps[0].Hints = probeStep.Hints; recording.Steps[0].Question = probeStep.Question;
            window._store.Save(recording);
            var savedRecording = window._store.LoadAll().Single(w => w.Id == recording.Id);
            Check("recorded sequence and question rule survive actual store reload", savedRecording.Steps.Select(s => s.Id).SequenceEqual(recording.Steps.Select(s => s.Id)) && savedRecording.Steps[0].Question?.Pattern == probeStep.Question.Pattern);
        }
        finally { window.Close(); }
        lines.Add(failures == 0 ? "ALL PASSED" : $"FAILED {failures}");
        File.WriteAllLines(file, lines);
    }
}
