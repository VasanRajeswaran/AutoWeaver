using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// --live-step-edit-check, scenario 5 (0.20.6, key "live"): while a real Studio run goes, not paused, the editor is used
/// the way a person would: the step editor on a future step and on the step that is executing (a draft, applied once it
/// has finished), Add Step, the list's menu (every item enabled but the two that start another run), a new group step
/// position; then Alt's command (Record a Step Here) asks for a pause at the boundary, two actions are recorded through the
/// recorder's own channel and land right after the anchor in recording order and in its group; Control's command finishes
/// the recording (the run stays paused), and again resumes. The server measures which clicks ran. Saved and reloaded.
/// </summary>
public partial class MainWindow
{
    private static async Task CheckLiveEditing0206Async(MainWindow window, LiveEditSite site, string page, Func<Workflow, Task> startAsync,
        Func<Func<bool>, int, Task<bool>> until, Action<WorkflowStep[]> select, Action<ButtonBase> click, Action<string, bool, string> result, Action<string> info)
    {
        var engine = window._engine;
        WorkflowStep Press(string id, string label) => new() { Kind = "click", Label = label, Selector = "#" + id, Url = page, DelayMs = 0, TimeoutMs = 15000 };
        var group = new StepGroup { Name = "Page one", Color = StepGrouping.Palette[0] };
        WorkflowStep one = Press("b1", "One"), two = Press("b2", "Two"), three = Press("b3", "Three"), four = Press("b4", "Four");
        var wait = new WorkflowStep { Kind = "wait", Label = "Wait 3 s", DelayMs = 3000, TimeoutMs = 5000, Url = page };
        foreach (var s in new[] { one, wait, two }) s.GroupId = group.Id;
        var flow = new Workflow { Name = "Live edits · editing while running", StartUrl = page };
        flow.Groups.Add(group);
        foreach (var s in new[] { one, wait, two, three, four }) flow.Steps.Add(s);
        await startAsync(flow);
        var waitRunning = await until(() => wait.Status == "Running", 20000);
        var overlay = engine.RunHintVisible;

        // The step that is executing: edited through a draft; the running wait is not changed halfway.
        select([wait]);
        var draft = window.CurrentEditStep;
        var isDraft = draft != null && !ReferenceEquals(draft, wait) && window.RunningEditNote.Visibility == Visibility.Visible && window.EditorPanel.IsEnabled;
        if (draft != null) draft.Label = "Wait 3 s (edited while running)";
        var liveUntouched = wait.Label == "Wait 3 s";

        // A future step: its value is edited directly (counts when it starts); Four's target changes to Six.
        select([four]);
        var futureDirect = ReferenceEquals(window.CurrentEditStep, four);
        if (window.CurrentEditStep is { } futureStep) futureStep.Selector = "#b6";

        // The list's menu while running: every item enabled except Run This Step and Run From This Step.
        window.UpdateControls();
        var menuItems = window.StepsList.ContextMenu?.Items.OfType<MenuItem>().ToList() ?? [];
        var menuOk = menuItems.Count > 0 && menuItems.All(item => item.IsEnabled != IsRunCommand(item));

        // Add Step while running: after Three (selected), through the editor's own AddStep.
        select([three]);
        var added = Press("b7", "Added while running");
        window.AddStep(added);
        var addedAt = window._workflow.Steps.IndexOf(added) == window._workflow.Steps.IndexOf(three) + 1;

        // Alt's command: the run pauses at the boundary after the wait, then records after the wait (the anchor).
        var alt = await window.RecordHereAsync(ExecutionCommandSource.AltKey);
        var recording = await until(() => window.Execution.State == ExecutionState.RecordingInsertion, 15000);
        var anchor = engine.InsertionAnchor;
        var appliedDraft = await until(() => wait.Label == "Wait 3 s (edited while running)", 3000);
        // The person's click (the server counts it) and the recorder's step message for it (the real WebView message bridge).
        string Message(string id, string label) => "document.querySelector('#" + id + "').click(); window.chrome.webview.postMessage({channel:'" + engine.RecorderChannel + "',type:'step',step:{kind:'click',label:'" + label + "',selector:'#" + id + "',url:location.href,delayMs:0}});";
        await engine.ExecuteScriptAsync(Message("b5", "Recorded first"));
        await engine.ExecuteScriptAsync(Message("b8", "Recorded second"));
        await engine.FlushRecordingAsync();
        await Task.Delay(300);
        // An unrelated edit during the recording: Four moves to the top; the recorded steps keep their anchor.
        select([four]);
        for (var i = 0; i < 6; i++) window.Up_Click(window, new RoutedEventArgs());
        var labels = window._workflow.Steps.Select(s => s.Label).ToList();
        var w = labels.IndexOf("Wait 3 s (edited while running)");
        var placed = w >= 0 && w + 2 < labels.Count && labels[w + 1] == "Recorded first" && labels[w + 2] == "Recorded second";
        var grouped = window._workflow.Steps.Where(s => s.Label.StartsWith("Recorded", StringComparison.Ordinal)).All(s => s.GroupId == group.Id);
        var groupsSound = StepGrouping.Check(window._workflow).Count == 0;

        // Control's command: finishes the recording; the run stays paused for review; again: resumes.
        await window.TogglePauseAsync(ExecutionCommandSource.ControlKey);
        var reviewPaused = engine.IsPaused && !engine.IsRecording && window.Execution.State == ExecutionState.Paused;
        await Task.Delay(400);   // key debounce
        await window.TogglePauseAsync(ExecutionCommandSource.ControlKey);
        var finished = await until(() => !window._running, 60000);
        await Task.Delay(500);
        var order = site.Order;
        info("order after recording: " + string.Join(", ", labels));
        result("0.20.6 While running: the overlay shows; the running step is edited through a draft (the running action is not changed) and the draft applies once it has finished",
            waitRunning && overlay && isDraft && liveUntouched && appliedDraft, $"overlay {overlay}; draft {isDraft}; live untouched {liveUntouched}; applied after it finished {appliedDraft}");
        result("0.20.6 While running: a future step's target edited directly, the list's menu enabled (Run commands excepted), Add Step after the selected step",
            futureDirect && menuOk && addedAt, $"future direct {futureDirect}; menu {string.Join(", ", menuItems.Select(i => (i.Header as string ?? "?") + "=" + i.IsEnabled))}; added at {addedAt}");
        result("0.20.6 Alt's command records at the next boundary after the anchor (the wait), in recording order, in the anchor's group; edits during the recording keep it",
            alt.Accepted && recording && anchor == wait && placed && grouped && groupsSound, $"alt {alt.Message}; recording {recording}; anchor {anchor?.Label}; order: {string.Join(", ", labels)}; grouped {grouped}; groups sound {groupsSound}");
        result("0.20.6 Control's command finishes the recording paused for review, then resumes; the recorded clicks ran once (live), the edits counted, and the run continued",
            reviewPaused && finished && window._lastRunSucceeded && order == "b1 b5 b8 b6 b2 b3 b7",
            $"review paused {reviewPaused}; clicks seen by the server: [{order}] (expected [b1 b5 b8 b6 b2 b3 b7]); succeeded {window._lastRunSucceeded}");
        var journal = window.Execution.Journal.Select(j => j.Source + ":" + j.Command).ToList();
        result("0.20.6 One controller: Alt and Control went through the same command journal", journal.Contains("AltKey:record at boundary") && journal.Contains("ControlKey:finish recording") && journal.Contains("ControlKey:resume"),
            string.Join(", ", journal));
        window.Save_Click(window, new RoutedEventArgs());
        var reloaded = window._store.LoadAll().SingleOrDefault(x => x.Id == flow.Id);
        result("0.20.6 Saved and reloaded after live edits: the recorded steps, the edits and the groups are kept",
            reloaded != null && reloaded.Steps.Select(s => s.Label).SequenceEqual(window._workflow.Steps.Select(s => s.Label)) && reloaded.Steps.Any(s => s.Selector == "#b6")
            && reloaded.Steps.Where(s => s.Label.StartsWith("Recorded", StringComparison.Ordinal)).All(s => s.GroupId == group.Id),
            "reloaded: " + string.Join(", ", reloaded?.Steps.Select(s => s.Label) ?? Array.Empty<string>()));
    }
}
