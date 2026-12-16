using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Workflow file format 4 (0.20.2): what the step editor remembers about a workflow besides its steps. Which groups are
/// collapsed, which steps were selected and where the list was scrolled are saved with the workflow and come back when
/// it is opened again. Folding or selecting never makes a workflow "unsaved": for a workflow with no unsaved edits the
/// view state alone is written to its file (on switching workflows, on closing, and shortly after a group is folded).
/// The last Studio run is recorded the same way.
/// </summary>
public partial class MainWindow
{
    private System.Windows.Threading.DispatcherTimer? _viewStateTimer;

    /// <summary>Copies the editor's view of the open workflow into it (saved with it).</summary>
    private void CaptureEditorState()
    {
        if (_workflow.Steps.Count == 0) { _workflow.Editor = null; return; }
        var selected = StepsList.SelectedItems.OfType<WorkflowStep>().Select(s => s.Id).Take(1000).ToList();
        _workflow.Editor = new WorkflowEditorState { SelectedStepIds = selected, TopStepId = TopVisibleStep()?.Id };
    }

    /// <summary>The first step whose row is at least partly visible at the top of the list.</summary>
    private WorkflowStep? TopVisibleStep()
    {
        if (!StepsList.IsLoaded || StepsList.ActualHeight <= 0) return null;
        // Only realized containers can be visible. Their visual order may differ
        // from item order after recycling, so select by position.
        var host = Descendants<Panel>(StepsList).FirstOrDefault(panel => panel.IsItemsHost);
        if (host == null) return null;
        WorkflowStep? first = null;
        double firstY = StepsList.ActualHeight;
        foreach (var child in host.Children)
        {
            if (child is not ListBoxItem { IsVisible: true, ActualHeight: > 0, Content: WorkflowStep step } row) continue;
            var y = row.TranslatePoint(new Point(), StepsList).Y;
            if (y < firstY && y + row.ActualHeight > 1) { firstY = y; first = step; }
        }
        return first;
    }

    /// <summary>Writes the view state of a saved, unchanged workflow to its file. Edited workflows are saved in full elsewhere.</summary>
    private void PersistViewState()
    {
        _viewStateTimer?.Stop();
        if (RunSelfTestOnLoad || _dirty || _workflow.Steps.Count == 0 || _workflow.FilePath == null || _workflow.RecipeEdit != null) return;
        try { CaptureEditorState(); _store.SaveViewState(_workflow); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException) { /* view state is a convenience */ }
    }

    /// <summary>Folding a group: written a moment later (several folds in a row write once).</summary>
    private void QueueViewStateSave()
    {
        if (RunSelfTestOnLoad) return;
        if (_viewStateTimer == null)
        {
            _viewStateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _viewStateTimer.Tick += (_, _) => PersistViewState();
        }
        _viewStateTimer.Stop(); _viewStateTimer.Start();
    }

    /// <summary>Opening a workflow: its saved selection and scroll position (folding is already on its groups).</summary>
    private void RestoreEditorState(Workflow workflow)
    {
        if (workflow.Editor is not { } editor || workflow.Steps.Count == 0) return;
        var byId = workflow.Steps.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        var selected = editor.SelectedStepIds.Select(id => byId.GetValueOrDefault(id)).OfType<WorkflowStep>().Where(s => !s.GroupHidden).ToList();
        if (selected.Count > 0)
        {
            StepsList.SelectedItems.Clear();
            foreach (var step in selected) StepsList.SelectedItems.Add(step);
        }
        var top = editor.TopStepId is { } topId ? byId.GetValueOrDefault(topId) : null;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (_closing || !ReferenceEquals(_workflow, workflow) || workflow.Steps.Count == 0) return;
            // Scrolled to the end first, so bringing the saved top row into view puts it at the top of the list.
            if (top is { GroupHidden: false } && workflow.Steps.Contains(top))
            {
                StepsList.ScrollIntoView(workflow.Steps[^1]);
                StepsList.UpdateLayout();
                if (ReferenceEquals(_workflow, workflow) && workflow.Steps.Contains(top)) StepsList.ScrollIntoView(top);
            }
            else if (selected.Count > 0 && workflow.Steps.Contains(selected[0])) StepsList.ScrollIntoView(selected[0]);
        });
    }

    /// <summary>The last Studio run, with running totals, kept on the workflow and written to its file.</summary>
    private void RecordLastRun(DateTimeOffset started, string scope, int repetitions, bool succeeded, bool stopped, Exception? failure)
    {
        try
        {
            var previous = _workflow.LastRun;
            var outcome = succeeded ? "succeeded" : stopped ? "stopped" : "failed";
            var failedEvent = succeeded || stopped ? null : _engine.LastRunQueue?.History.LastOrDefault(h => h.State == StepRunState.Failed);
            var failedStep = failedEvent == null ? null : _workflow.Steps.FirstOrDefault(s => s.Id == failedEvent.StepId);
            var message = failure == null || succeeded || stopped ? null : _engine.RedactRuntimeValues(failure.Message.ReplaceLineEndings(" "));
            _workflow.LastRun = new WorkflowRunSummary
            {
                At = started, Engine = "Studio", Outcome = outcome, Scope = scope, Repetitions = Math.Max(1, repetitions),
                DurationMs = Math.Max(0, (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds),
                StepsCompleted = _engine.LastRunQueue?.History.Count(h => h.State == StepRunState.Completed) ?? 0,
                FailedStepId = failedStep?.Id,
                FailedStep = failedStep == null ? null : failedStep.Sensitive ? "Sensitive field" : Cut(failedStep.Label, 200),
                Message = message == null ? null : Cut(message, 300),
                Runs = (previous?.Runs ?? 0) + 1,
                Succeeded = (previous?.Succeeded ?? 0) + (succeeded ? 1 : 0),
                Failed = (previous?.Failed ?? 0) + (outcome == "failed" ? 1 : 0),
                Stopped = (previous?.Stopped ?? 0) + (stopped && !succeeded ? 1 : 0),
            };
            if (!RunSelfTestOnLoad) _store.RecordRun(_workflow);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException) { /* history is a convenience */ }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
