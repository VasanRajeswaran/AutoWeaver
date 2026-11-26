namespace AutoWeaver.Services.Agent;

/// <summary>
/// App only (the guard types live with the browsers; the unit tests compile the evaluator without them): the evaluation's
/// browser composes with the engine's request guard (WS-E, <see cref="IAgentNavigationGuard"/>). For the whole run, every
/// request the engine puts to the guard (top-level and frame navigations, popups, subresources, connections, downloads)
/// whose address is outside the evaluator's test websites is refused before it is sent. The runtime still installs its
/// own task policy through this browser; it is applied only to requests that already passed the test-website rule, so
/// the runtime can never widen what the evaluation allows.
/// </summary>
public sealed partial class TestHostBrowser : IAgentNavigationGuard
{
    private Func<AgentNavigationRequest, AgentNavigationVerdict>? _taskPolicy;
    private volatile bool _running;
    private IAgentNavigationGuard? Guard => _guardInner as IAgentNavigationGuard;

    /// <summary>What the runtime installs for a task; the engine gets it behind the test-website rule while the run lasts.</summary>
    public Func<AgentNavigationRequest, AgentNavigationVerdict>? NavigationPolicy
    {
        get => _taskPolicy;
        set { _taskPolicy = value; if (Guard is { } g) g.NavigationPolicy = _running ? Composed : value; }
    }

    public IReadOnlyList<AgentBlockedRequest> BlockedRequests => Guard?.BlockedRequests ?? [];

    public event Action<AgentBlockedRequest>? RequestBlocked
    {
        add { if (Guard is { } g) g.RequestBlocked += value; }
        remove { if (Guard is { } g) g.RequestBlocked -= value; }
    }

    /// <summary>Called by the engine for every request (fast, thread-safe, never waits).</summary>
    private AgentNavigationVerdict Composed(AgentNavigationRequest request)
    {
        if (!_guardIsTestUrl(request.Target.ToString()))
        {
            lock (GuardRefused) if (GuardRefused.Count < 200) GuardRefused.Add($"{request.Target} ({request.Initiator})");
            if (request.Initiator == AgentRequestInitiator.Agent) lock (Refused) Refused.Add(request.Target.ToString());
            return AgentNavigationVerdict.Block("the model evaluation uses only AutoWeaver's own test websites");
        }
        try { return _taskPolicy?.Invoke(request) ?? AgentNavigationVerdict.Allow; }
        catch (Exception) { return AgentNavigationVerdict.Block("the task's website rule failed"); }   // fail closed, as the engine would
    }

    partial void AttachGuard()
    {
        _running = true;
        if (Guard is { } g) g.NavigationPolicy = Composed;
    }

    partial void DetachGuard()
    {
        _running = false;
        if (Guard is { } g) g.NavigationPolicy = _taskPolicy;
    }
}
