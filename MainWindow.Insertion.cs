using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

public partial class MainWindow
{
    // Captured when recording starts; changing the list selection must not move the insertion point.
    private int? _recordInsertIndex;
    private Workflow? _editingRun;
    private HashSet<string> _runExcludedIds = new();
    /// <summary>
    /// A Studio run is going (running, paused, or recording a step here): the editor works as it does when nothing runs
    /// (0.20.6; 0.20.1 allowed it only while paused). Edits reach the run at its next step boundary.
    /// </summary>
    private bool LiveEditing => _ready && _running && (!_engine.IsRecording || _engine.IsInserting);
    /// <summary>Paused between or during steps (Review in a debug session).</summary>
    private bool PausedEditing => LiveEditing && (_engine.CanInsertRecording || _engine.IsPaused);
    private bool StepsEditable => !_closing;

    /// <summary>Resume: brings the run's copy up to date (the LostFocus fields are committed first).</summary>
    private void SyncPausedEdits()
    {
        System.Windows.Input.Keyboard.ClearFocus();
        CopyEditsIntoRun();
    }

    /// <summary>Copies the editor's list into the run's copy. At a step boundary this happens without touching the focus,
    /// so a person typing in the step editor keeps typing.</summary>
    private void CopyEditsIntoRun()
    {
        if (_editingRun == null || ReferenceEquals(_editingRun, _workflow)) return;
        var steps = _workflow.Steps.Where(s => !_runExcludedIds.Contains(s.Id)).ToArray();
        if (!_editingRun.Steps.SequenceEqual(steps))
        {
            _editingRun.Steps.Clear();
            foreach (var step in steps) _editingRun.Steps.Add(step);
        }
        _editingRun.Nests = _workflow.Nests.ToList();
        // Groups (a condition may name a group made while paused) and the workflow's run settings (0.20.1).
        _editingRun.Groups = _workflow.Groups.ToList();
        _editingRun.NaturalScrolling = _workflow.NaturalScrolling;
        _editingRun.ConsolePolicy = _workflow.ConsolePolicy;
    }

    private void OnRecordedStep(WorkflowStep step)
    {
        if (!_workflow.Steps.Contains(step))
        {
            if (_recordInsertIndex is int position)
            {
                _workflow.Steps.Insert(Math.Min(position, _workflow.Steps.Count), step);
                _recordInsertIndex = position + 1;
            }
            else if (_engine.IsInserting)
            {
                // Record a step here (0.20.6): right after the anchor (then after the action recorded before it), found
                // by identity in the editor's own list, so edits, deletions and moves made meanwhile never shift it. It
                // joins the anchor's page group unless the grouping service confirms a new page.
                var afterId = _engine.RecordedAfterId;
                _workflow.Steps.Insert(LiveRunQueue.InsertionIndex(_workflow.Steps, afterId, _engine.InsertionBefore), step);
                if (LiveEditGrouping.AfterStepsInserted(_workflow, [step]) is { } kept) Log("Groups: " + kept);
            }
            else _workflow.Steps.Add(step);
        }
        if (step.NestId.Length > 0 && !_workflow.Nests.Any(n => n.Id == step.NestId))
        {
            var nest = new StepNest { Id = step.NestId, Name = $"Nest {_workflow.Nests.Count + 1}", Collapsed = false };
            _workflow.Nests.Add(nest); ObserveNest(nest);
        }
        RefreshNests();
        StepsList.SelectedItem = step;
        StepsList.ScrollIntoView(step);
        _dirty = true;
        UpdateCounts();
    }

    private async void InsertRecording_Click(object sender, RoutedEventArgs e) => await Guard(ToggleInsertionAsync);

    /// <summary>Record a Step Here (the Run menu, the toolbar's Record while a run goes, Alt): the execution controller.</summary>
    private async Task ToggleInsertionAsync()
    {
        if (_engine.RepairPhase != RepairPhase.None) { await RepairRecordCommandAsync(); UpdateControls(); return; }
        if (_engine.IsInserting) await TogglePauseAsync(ExecutionCommandSource.RecordButton);   // finishes; stays paused
        else await RecordHereAsync(ExecutionCommandSource.RecordButton);
        UpdateControls();
    }
}
