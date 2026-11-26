using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Resuming a paused run after edits (0.20.4). Every way a paused run continues goes through <see cref="PrepareResume"/>:
/// the toolbar's Resume, and the repair bar's "Fix it now" and "Try again". It brings the run's copy up to date
/// (<see cref="SyncPausedEdits"/>) and asks for the values of {{variables}} that edits made while paused introduced. Before
/// 0.20.4 such a variable was only asked for at the start, so the run failed at the step with "Provide a value for
/// variable 'x'". Cancel keeps the run paused; nothing else changes.
/// </summary>
public partial class MainWindow
{
    /// <summary>The variables the last Resume asked for (checks).</summary>
    internal IReadOnlyList<string> LastResumeVariablePrompt { get; private set; } = Array.Empty<string>();

    /// <summary>False when the run must stay paused (the person cancelled the variable prompt).</summary>
    private bool PrepareResume()
    {
        SyncPausedEdits();
        LastResumeVariablePrompt = Array.Empty<string>();
        if (!_running) return true;
        // The run's own list: the copy a manual run replays, or the open workflow itself for a scheduled run.
        var run = _editingRun ?? _workflow;
        var missing = WorkflowVariables.MissingInputs(run.Steps, _engine.RunVariableNames, RuntimeBindings);
        if (missing.Count == 0) return true;
        LastResumeVariablePrompt = missing;
        var dialog = new VariableDialog(missing, resuming: true) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            Log("Still paused: give a value for " + string.Join(", ", missing.Select(name => "{{" + name + "}}")) + " to resume, or remove it from the steps.");
            ShowState("Ⅱ  Paused");
            return false;
        }
        _engine.AddRunVariables(dialog.Values);
        Log($"Value{(missing.Count == 1 ? "" : "s")} given for {string.Join(", ", missing.Select(name => "{{" + name + "}}"))}: used for the rest of this run, never saved in the workflow.");
        return true;
    }

    /// <summary>The repair bar continues the run: paused edits (and their new variables) count first. False: still paused.</summary>
    private bool PrepareRepairResume()
    {
        if (!PrepareResume()) return false;
        _engine.ApplyEditsMadeDuringRepair();
        return true;
    }
}
