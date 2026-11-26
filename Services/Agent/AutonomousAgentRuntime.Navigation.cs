namespace AutoWeaver.Services.Agent;

/// <summary>
/// The runtime's wiring of the browser-level website policy (WS-E, <see cref="IAgentNavigationGuard"/>), compiled into
/// the app only (the guard types live with the Playwright browser; the unit tests exercise
/// <see cref="AutonomousAgentRuntime.NavigationDecision"/> and <see cref="AutonomousAgentRuntime.PageRequestRefused"/>
/// directly). Set when the task starts, cleared when it ends. The callback answers from volatile snapshots of the
/// policy and grants (replaced on every UpdatePolicy and grant), never under the runtime's lock; an exception or a null
/// answer is a Block in the browser (fail closed).
/// </summary>
public sealed partial class AutonomousAgentRuntime
{
    private Action<AgentBlockedRequest>? _onRequestBlocked;

    partial void AttachNavigationGuard()
    {
        if (_browser is not IAgentNavigationGuard guard) return;
        guard.NavigationPolicy = request =>
        {
            var decision = NavigationDecision(request.Target.ToString(), request.FromUrl, request.Kind == AgentRequestKind.Frame,
                request.Kind is AgentRequestKind.TopLevel or AgentRequestKind.Frame or AgentRequestKind.Popup,
                request.Initiator is AgentRequestInitiator.Agent or AgentRequestInitiator.Person);
            if (decision.Verdict == AgentVerdict.Allow) return AgentNavigationVerdict.Allow;
            var reason = decision.Reason.TrimEnd('.');
            return AgentNavigationVerdict.Block(decision.Verdict switch
            {
                AgentVerdict.Deny => reason,
                AgentVerdict.OutOfScope => $"outside this task's permissions ({reason})",
                _ => $"{request.Site} needs your approval ({reason}); the agent can ask to open it"
            });
        };
        _onRequestBlocked = blocked => PageRequestRefused(blocked.Request.Target.ToString(), blocked.Request.FromUrl,
            blocked.Request.Kind == AgentRequestKind.TopLevel && blocked.Request.Initiator == AgentRequestInitiator.Page, blocked.Reason);
        guard.RequestBlocked += _onRequestBlocked;
    }

    partial void DetachNavigationGuard()
    {
        if (_browser is not IAgentNavigationGuard guard) return;
        guard.NavigationPolicy = null;
        if (_onRequestBlocked != null) guard.RequestBlocked -= _onRequestBlocked;
        _onRequestBlocked = null;
    }
}
