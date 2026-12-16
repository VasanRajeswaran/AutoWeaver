using System.Collections.Specialized;
using System.ComponentModel;
using AutoWeaver.Models;

namespace AutoWeaver;

public partial class MainWindow
{
    private Workflow? _observedWorkflow;
    private readonly HashSet<WorkflowStep> _observedSteps = new();
    private readonly HashSet<StepNest> _observedNests = new();
    private readonly HashSet<StepGroup> _observedGroups = new();

    private void AttachWorkflowObservers(Workflow workflow)
    {
        DetachWorkflowObservers();
        _observedWorkflow = workflow;
        workflow.PropertyChanged += WorkflowChanged;
        workflow.Steps.CollectionChanged += WorkflowStepsChanged;
        foreach (var step in workflow.Steps) Observe(step);
        ObserveNests(workflow);
        ObserveGroups(workflow);
    }

    private void WorkflowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!_closing && ReferenceEquals(sender, _workflow) && args.PropertyName is not (nameof(Workflow.LastRunText) or nameof(Workflow.EditorName))) _dirty = true;
    }

    private void WorkflowStepsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (_closing || !ReferenceEquals(sender, _workflow.Steps)) return;
        // Reset has no OldItems; reconcile membership so deleted steps never retain editor callbacks.
        var current = _workflow.Steps.ToHashSet();
        foreach (var step in _observedSteps.Where(s => !current.Contains(s)).ToArray())
        {
            step.PropertyChanged -= ObservedStepChanged;
            _observedSteps.Remove(step);
        }
        foreach (var step in current) Observe(step);
        _dirty = true;
        UpdateCounts(); RefreshNests(); RefreshGroups();
    }

    private void DetachWorkflowObservers()
    {
        if (_observedWorkflow is { } previous)
        {
            previous.PropertyChanged -= WorkflowChanged;
            previous.Steps.CollectionChanged -= WorkflowStepsChanged;
        }
        foreach (var step in _observedSteps) step.PropertyChanged -= ObservedStepChanged;
        foreach (var nest in _observedNests) nest.PropertyChanged -= ObservedNestChanged;
        foreach (var group in _observedGroups) group.PropertyChanged -= ObservedGroupChanged;
        _observedSteps.Clear(); _observedNests.Clear(); _observedGroups.Clear();
        _observedWorkflow = null;
    }
}
