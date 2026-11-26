namespace AutoWeaver.Services;

/// <summary>
/// An AI Mode click failed and provably nothing reached the page: no press (pointer down or up), keystroke or text was
/// dispatched during the step by either engine's executor (each is counted before it is sent, so a press that reached
/// the page always counts). AI Mode reports it as "failed: not pressed: ...", the only failure the agent runtime may treat
/// as not performed. Thrown only for AI Mode / Agent mode steps (see NotPressed); workflow runs are unchanged.
/// </summary>
public sealed class ControlNotPressedException(Exception inner) : InvalidOperationException("The control was not pressed: " + inner.Message, inner)
{
    /// <summary>Always false: nothing was sent to the page.</summary>
    public bool ActionPerformed => false;
}

/// <summary>Labels AI Mode gives the steps it runs (the adapters read them).</summary>
public static class AiModeStepLabels
{
    /// <summary>A step the person approved, or that is consequential: never redirected to a re-rendered copy of its control.</summary>
    public const string Approved = "AI Mode · approved";
}
