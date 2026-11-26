using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Live step editing. 0.20.0: any step but the one executing could be deleted during a run; other edits waited for a
/// pause. 0.20.6: everything the editor offers works in every execution state (running, paused, recording a step here):
/// the step editor, Use API Value, Target Context, Pick, the list's menu and the Step menu, Add Step, Duplicate, moving,
/// groups, nests and deleting. How each edit reaches the run:
/// <list type="bullet">
/// <item>The editor edits its own list; every edit advances <see cref="_editVersion"/>. The run picks the edits up at
/// its next step boundary (<see cref="BrowserAutomation.ApplyLiveEditsAtBoundary"/>) or on Resume, validates them,
/// copies the list (<see cref="StudioLiveEdits"/>) and continues by identity: completed steps are not run again, pending
/// steps run with their edits, new steps run where they were placed.</item>
/// <item>The step that is executing is edited through a draft (<see cref="CurrentEditStep"/>): the editor shows and keeps
/// the changes, and they are applied to the step as soon as it has finished. The running action is never changed halfway,
/// interrupted, or run twice. The same holds while the run is paused in the middle of that step.</item>
/// <item>Deleting the running step deletes it as soon as it has finished (before 0.20.6 it was refused).</item>
/// </list>
/// </summary>
public partial class MainWindow
{
    /// <summary>The last message of a delete during a run (refusals included), for the checks.</summary>
    internal string? LastStepEditMessage { get; private set; }
    private bool _wasRunning, _selectionTouchedDuringRun, _followingRunningStep;

    // ---------------------------------------------------------------- the edit version

    private bool _dirtyFlag;
    private long _editVersion;
    /// <summary>
    /// The workflow has unsaved edits. Every edit path sets it, so it also advances the edit version a running workflow
    /// picks up at its next step boundary (0.20.6). Run history and display-only properties never set it.
    /// </summary>
    private bool _dirty
    {
        get => _dirtyFlag;
        set { _dirtyFlag = value; if (value) _editVersion++; }
    }

    /// <summary>The editor, as the source of a Studio run's live edits (one per run).</summary>
    private sealed class StudioLiveEdits(MainWindow window, Workflow run) : ILiveEditSource
    {
        public long BaseVersion { get; } = window._editVersion;
        public long Version => window._editVersion;
        public Workflow Candidate()
        {
            var view = window.PausedEditView();
            view.NaturalScrolling = window._workflow.NaturalScrolling;
            view.ConsolePolicy = window._workflow.ConsolePolicy;
            return view;
        }
        public void CopyInto(Workflow target)
        {
            if (ReferenceEquals(target, run) && !ReferenceEquals(run, window._workflow) && ReferenceEquals(window._editingRun, run))
                window.CopyEditsIntoRun();
        }
    }

    // ---------------------------------------------------------------- deleting during a run

    private void DeleteStepsDuringRun(List<WorkflowStep> chosen)
    {
        if (chosen.Count == 0) return;
        // The run continues with the editor's list, so a condition added or changed meanwhile counts too (paused or not,
        // 0.20.6). Before, only the run's own list was checked while running: a deletion could break a new condition.
        var refusal = LiveRunQueue.ReferenceConflict(PausedEditView(), chosen, paused: _engine.IsPaused);
        // The run's own list: the copy a manual run replays, or the open workflow itself for a scheduled run.
        var result = refusal != null ? new StepDeletion([], null, refusal) : _engine.DeleteStepsDuringRun(chosen, _editingRun ?? _workflow);
        // Steps only in the editor (added during the run, not picked up yet) are not in the run's list: they just go.
        var editorOnly = refusal != null ? [] : chosen.Where(s => !result.Deleted.Contains(s) && !ReferenceEquals(s, result.KeptRunning) && !(_editingRun ?? _workflow).Steps.Contains(s)).ToList();
        if (result.Deleted.Count + editorOnly.Count > 0) RemoveFromEditor(result.Deleted.Concat(editorOnly).ToList());
        var message = editorOnly.Count > 0 && result.Deleted.Count == 0 && result.KeptRunning == null
            ? $"Deleted {(editorOnly.Count == 1 ? $"'{LiveRunQueue.Name(editorOnly[0])}'" : editorOnly.Count + " steps")} (added during the run; never run)."
            : result.Message;
        LastStepEditMessage = message;
        Log(message);
        StatusText.Text = message;
        if (result.KeptRunning != null || result.Refusal != null) BrowserHint.Text = message;
    }

    /// <summary>The running step the person deleted has finished (any result): it goes now, through the same path.</summary>
    private void DeleteFinishedStep(WorkflowStep step)
    {
        if (_closing || !_workflow.Steps.Contains(step)) return;
        if (ReferenceEquals(step, _draftFor)) DiscardRunningDraft();
        if (_running) { DeleteStepsDuringRun([step]); return; }
        RemoveFromEditor([step]);
        LastStepEditMessage = $"Deleted '{LiveRunQueue.Name(step)}' after it finished.";
        Log(LastStepEditMessage);
    }

    /// <summary>Steps leave the editor's list inside the grouping service's transaction (groups stay whole; a refused
    /// grouping change is rolled back and logged, the steps still go), then nests and the list refresh.</summary>
    private void RemoveFromEditor(IReadOnlyCollection<WorkflowStep> doomed)
    {
        if (LiveEditGrouping.RemoveSteps(_workflow, doomed) is { } kept) Log("Groups: " + kept);
        PruneNests(); RefreshNests(); RefreshGroups(); _dirty = true; UpdateCounts();
    }

    /// <summary>The steps and groups the run continues with (what <see cref="CopyEditsIntoRun"/> copies).</summary>
    private Workflow PausedEditView() => new()
    {
        Id = _workflow.Id, Name = _workflow.Name, StartUrl = _workflow.StartUrl, Groups = _workflow.Groups.ToList(), Nests = _workflow.Nests.ToList(),
        Steps = new System.Collections.ObjectModel.ObservableCollection<WorkflowStep>(_workflow.Steps.Where(s => !_runExcludedIds.Contains(s.Id)))
    };

    // ---------------------------------------------------------------- what can be used during a run

    private void UpdateLiveEditControls()
    {
        if (_running && !_wasRunning) _selectionTouchedDuringRun = false;
        _wasRunning = _running;
        // The step list and every editing command work during a run (0.20.6), the rows' include ticks too. Only what
        // starts another run (Run This Step, Run From This Step) waits for this run to end.
        StepsList.IsEnabled = true;
        StepsList.Tag = StepsEditable || !_running;
        StepMenu.IsEnabled = StepsEditable || _running;
        foreach (var item in StepMenu.Items.OfType<MenuItem>()) item.IsEnabled = CommandAvailable(item);
        if (StepsList.ContextMenu is { } menu)
            foreach (var item in menu.Items.OfType<MenuItem>()) item.IsEnabled = CommandAvailable(item);
        RunningEditNote.Visibility = _draft != null && ReferenceEquals(EditorPanel.DataContext, _draft) ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool CommandAvailable(MenuItem item)
    {
        if (ReferenceEquals(item, StepDeleteMenuItem) || ReferenceEquals(item, StepsListDeleteMenuItem)) return StepsEditable || _running;
        if (IsRunCommand(item)) return !_running && Editable;
        return !_running || StepsEditable;
    }

    private static bool IsRunCommand(MenuItem item) => item.Header is string header && header.Replace("_", "") is "Run This Step" or "Run From This Step";

    /// <summary>The list follows the running step, unless the person chose steps themselves during this run, or is typing
    /// in the step editor (following would move the editor to another step under their hands).</summary>
    private void FollowRunningStep(WorkflowStep? active)
    {
        if (active == null || _selectionTouchedDuringRun && StepsList.SelectedItems.Count > 0) return;
        if (EditorPanel.IsKeyboardFocusWithin) { _selectionTouchedDuringRun = true; return; }
        _followingRunningStep = true;
        try { StepsList.SelectedItem = active; StepsList.ScrollIntoView(active); }
        finally { _followingRunningStep = false; }
    }

    private void NoteSelectionDuringRun() { if (_running && !_followingRunningStep) _selectionTouchedDuringRun = true; }

    // ---------------------------------------------------------------- editing the step that is executing

    private WorkflowStep? _draftFor, _draft, _draftBase;
    private static readonly JsonSerializerOptions DraftJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The step the editor works on: the selected step, or a draft of it while it is executing.</summary>
    private WorkflowStep? CurrentEditStep => EditorPanel.DataContext as WorkflowStep ?? Selected;

    private bool IsExecuting(WorkflowStep step) => _running && _engine.LiveRun?.Running is { } running && ReferenceEquals(running, step);

    /// <summary>What the step editor shows for <paramref name="step"/>: the step, or its draft while it is executing.</summary>
    private WorkflowStep? EditTarget(WorkflowStep? step)
    {
        if (step == null) return null;
        if (ReferenceEquals(step, _draftFor)) return _draft;
        if (!IsExecuting(step)) return step;
        ApplyRunningDraftIfDone();
        _draft = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(step, DraftJson), DraftJson)!;
        _draftBase = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(step, DraftJson), DraftJson)!;
        _draft.Status = step.Status;
        _draftFor = step;
        return _draft;
    }

    /// <summary>Binds the step editor to the selection (a draft while the selected step executes).</summary>
    private void BindStepEditor()
    {
        var target = EditTarget(Selected);
        if (!ReferenceEquals(EditorPanel.DataContext, target)) EditorPanel.DataContext = target;
        RunningEditNote.Visibility = target != null && ReferenceEquals(target, _draft) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A step's Status changed: it may have started (the editor moves to its draft) or finished (the draft applies).</summary>
    private void OnStepStatusChanged(WorkflowStep step)
    {
        if (step.Status == "Running" && ReferenceEquals(Selected, step) && !ReferenceEquals(EditorPanel.DataContext, _draft)) BindStepEditor();
        else if (ReferenceEquals(step, _draftFor) && step.Status != "Running") Dispatcher.BeginInvoke(ApplyRunningDraftIfDone);
    }

    /// <summary>After pauses, repairs and the end of the run: a draft whose step no longer executes is applied.</summary>
    private void ReconcileRunningDraft() => ApplyRunningDraftIfDone();

    private void ApplyRunningDraftIfDone()
    {
        if (_draftFor is not { } live || _draft is not { } draft || _draftBase is not { } baseline || IsExecuting(live)) return;
        _draftFor = null; _draft = null; _draftBase = null;
        var changed = CopyStepFields(draft, baseline, live);
        if (ReferenceEquals(Selected, live) || ReferenceEquals(EditorPanel.DataContext, draft)) BindStepEditor();
        if (changed.Count == 0) return;
        live.Refresh(); _dirty = true; RefreshLogicSummaries(); UpdateHelp();
        var note = $"'{LiveRunQueue.Name(live)}' has finished; your change ({string.Join(", ", changed.Take(4))}{(changed.Count > 4 ? ", …" : "")}) is saved and counts from its next run.";
        LastStepEditMessage = note;
        Log(note);
    }

    private void DiscardRunningDraft() { _draftFor = null; _draft = null; _draftBase = null; BindStepEditor(); }

    // The properties a person edits in the step editor and its dialogs. List-level properties (enabled, group, nest) are
    // changed on the step itself at once (they do not change a running action) and are never taken from the draft.
    private static readonly PropertyInfo[] DraftFields = typeof(WorkflowStep).GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0
            && p.Name is not (nameof(WorkflowStep.Id) or nameof(WorkflowStep.Enabled) or nameof(WorkflowStep.GroupId) or nameof(WorkflowStep.NestId) or nameof(WorkflowStep.Status))
            && p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always })
        .ToArray();

    /// <summary>
    /// Copies the fields the person changed in the draft (<paramref name="from"/> differs from <paramref name="baseline"/>,
    /// the step when the draft was made) onto <paramref name="to"/>, as fresh copies. A field the person did not touch is
    /// left as the run left it (a target the run refined meanwhile is kept). Returns the names of the fields copied.
    /// </summary>
    internal static List<string> CopyStepFields(WorkflowStep from, WorkflowStep baseline, WorkflowStep to)
    {
        var fresh = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(from, DraftJson), DraftJson)!;
        var changed = new List<string>();
        foreach (var property in DraftFields)
        {
            var after = JsonSerializer.Serialize(property.GetValue(fresh), property.PropertyType, DraftJson);
            if (after == JsonSerializer.Serialize(property.GetValue(baseline), property.PropertyType, DraftJson)) continue;   // not edited
            if (after == JsonSerializer.Serialize(property.GetValue(to), property.PropertyType, DraftJson)) continue;
            property.SetValue(to, property.GetValue(fresh));
            changed.Add(property.Name);
        }
        return changed;
    }
}
