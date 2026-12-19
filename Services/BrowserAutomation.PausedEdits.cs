using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Edits made while a Studio run is paused (0.20.1; by identity from 0.20.4). The editor works on the run's own step
/// objects, so a changed field counts at once; these are the parts of a run that were settled when it started or when the
/// repetition began, and are brought up to date when it resumes:
/// <list type="bullet">
/// <item>a randomized nest made while paused gets its member chosen now (before, all of its steps sat the repetition out);</item>
/// <item>the run continues by identity (<see cref="LiveRunQueue.ApplyPausedEdits"/>): a step that ran is never repeated,
/// a step that had not run is never skipped, wherever either was moved; a new step runs when it was placed in front of a
/// step that has not run yet;</item>
/// <item>which groups run only when called, and the workflow's scrolling setting;</item>
/// <item>logic steps added to a run that started without any get their executor;</item>
/// <item>the first condition or called group added to a run that had none counts at once, from where the run is (before
/// 0.20.4 it waited for the next repetition);</item>
/// <item>new sensitive values, and runtime variables given on Resume (<see cref="AddRunVariables"/>), are masked from then on;</item>
/// <item>a step edited while it was in the middle of running (Ctrl or a Manual step) finishes as it started, and the run
/// log says that the change counts from its next run.</item>
/// </list>
/// </summary>
public sealed partial class BrowserAutomation
{
    private IReadOnlyList<WorkflowStep>? _planAtPause;
    private Dictionary<string, string>? _groupsAtPause;
    /// <summary>The current repetition's report writer for skipped steps (set by the run loop; used by a flow started while paused).</summary>
    private Action<WorkflowStep, string>? _recordSkipped;
    private (WorkflowStep Step, string Json)? _runningAtPause;

    private void RememberPlanAtPause()
    {
        // 0.20.6: the plan is also the sync point of live edits made while the run goes. With edits not applied yet, the
        // point taken at the last sync is kept: the editor changes a step's group on the shared step object at once, so
        // a point taken now would already hold the new group and the run would not see that the step moved.
        if (_planAtPause != null && LiveEditsPending)
        {
            try { _runningAtPause = _liveRun?.Running is { } held ? (held, JsonSerializer.Serialize(held)) : null; } catch (Exception) { _runningAtPause = null; }
            return;
        }
        try { _planAtPause = _liveRun?.Plan().ToList(); } catch (Exception) { _planAtPause = null; }
        _groupsAtPause = _planAtPause == null ? null : LiveRunQueue.GroupsOf(_planAtPause);   // groups change on the shared steps at once (0.20.5)
        try { _runningAtPause = _liveRun?.Running is { } running ? (running, JsonSerializer.Serialize(running)) : null; }
        catch (Exception) { _runningAtPause = null; }
    }

    /// <summary>The run's runtime values (supplied at the start, or on Resume), for the missing-variable check on Resume.</summary>
    public IReadOnlyCollection<string> RunVariableNames => IsRunning ? _options.Variables.Keys.ToArray() : Array.Empty<string>();

    /// <summary>
    /// Values given on Resume for {{variables}} added while the run was paused (0.20.4). They join the run's runtime values
    /// (never saved in the workflow), are masked in logs, reports and observations, and are kept out of traces.
    /// </summary>
    public void AddRunVariables(IReadOnlyDictionary<string, string> values)
    {
        if (!IsRunning) throw new InvalidOperationException("No run is going.");
        foreach (var (name, value) in values)
        {
            if (!WorkflowVariables.IsValidName(name) || name.Contains('.')) throw new InvalidOperationException($"'{name}' is not a valid variable name.");
            _options.Variables[name] = value;
            Observations.AddRunSecret(value);
            _vars?.Protect(name);
        }
    }

    /// <summary>
    /// The repair bar's "Fix it now" and "Try again" (0.20.4): edits made while the run waited for the repair decision
    /// count before the run acts again, as they do on Resume. Before, only the toolbar's Resume applied them. The plan is
    /// remembered again, because the run stays paused while the fix is recorded (or when the edit is refused).
    /// </summary>
    public void ApplyEditsMadeDuringRepair()
    {
        if (_repair is not { Phase: RepairPhase.AwaitingAcknowledgement }) return;
        ApplyPausedEdits();
        RememberPlanAtPause();
    }

    private void ApplyPausedEdits()
    {
        var workflow = _replayWorkflow; var queue = _liveRun;
        var before = _planAtPause; _planAtPause = null;
        var groupsBefore = _groupsAtPause; _groupsAtPause = null;
        var runningAtPause = _runningAtPause; _runningAtPause = null;
        if (!IsRunning || workflow == null || queue == null) return;
        // The editor's list first (0.20.6): edits made since the last sync, whichever way the run continues (Resume, the
        // repair bar, a step boundary). The Studio also copies on Resume; copying twice changes nothing.
        if (LiveEdits is { } source && source.Version != _appliedEditVersion) source.CopyInto(workflow);
        _naturalScrolling = workflow.NaturalScrolling;
        foreach (var step in workflow.Steps.Where(s => s.Enabled && s.Sensitive && s.Value.Length > 0)) Observations.AddRunSecret(step.Value);
        foreach (var (nest, pick, members) in queue.ChooseNestsMadeWhilePaused())
        {
            foreach (var member in members) if (!ReferenceEquals(member, pick)) member.Status = "Not chosen this run";
            Log?.Invoke($"{nest.Name} (made while paused): chose '{pick.Label}' ({members.ToList().IndexOf(pick) + 1} of {members.Count}).");
        }
        queue.ApplyPausedEdits(before, groupsBefore);
        if (_executor == null && (workflow.Steps.Any(s => s.Enabled && WorkflowStepExecutor.Handles(s)) || WorkflowLogic.UsesFlow(workflow)))
        {
            PrepareStudioLogic(workflow);
            Log?.Invoke("Logic steps added while paused are ready for this run.");
        }
        if (queue.Flow == null && WorkflowLogic.UsesFlow(workflow))
        {
            // The run loop set up no flow handling for this repetition, so this flow brings its own: what it skips is
            // marked and logged as the loop does, and each finished step's branch is applied right after it.
            queue.StartFlowNow(
                skipped: (skipped, why) =>
                {
                    skipped.Status = why == "condition" ? "Skipped by a condition" : "Not called";
                    queue.Mark(skipped, StepRunState.Skipped, why == "condition" ? "Skipped by a condition." : "Group runs only when called.");
                    _recordSkipped?.Invoke(skipped, why == "condition" ? "Skipped by a condition." : "Group runs only when called.");   // in the run's report too (review 0.20.4)
                    if (why == "condition") Log?.Invoke($"  Skipped '{skipped.Label}' (condition).");
                },
                afterStep: finished =>
                {
                    if (queue.Flow is not { } flow) return;
                    if (_executor?.TakeBranch() is { } branch) Log?.Invoke("  → " + _executor.ApplyBranch(flow, branch, finished));
                    if (flow.Stopped) Log?.Invoke("Workflow stopped successfully by a condition" + (flow.StopReason.Length > 0 ? ": " + flow.StopReason : "."));
                });
            Log?.Invoke("A condition or called group was added while paused: it counts from here in this repetition. Steps that already ran are not repeated.");
        }
        if (runningAtPause is { } running && queue.Running == running.Step && workflow.Steps.Contains(running.Step))
        {
            string now;
            try { now = JsonSerializer.Serialize(running.Step); } catch (Exception) { now = running.Json; }
            if (now != running.Json)
                Log?.Invoke($"'{(running.Step.Sensitive ? "Sensitive field" : running.Step.Label)}' was changed while it was running: it finishes as it started, and the change counts from its next run.");
        }
        // The new sync point (0.20.6): later edits are compared with what the run continues with now.
        NoteLiveEditsApplied(workflow);
        RememberPlanAtPause();
    }
}
