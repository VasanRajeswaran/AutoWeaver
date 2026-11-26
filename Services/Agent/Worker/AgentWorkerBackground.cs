using System.Diagnostics;

namespace AutoWeaver.Services.Agent.Worker;

/// <summary>
/// The runner's real pieces (app only: they need Patchright): the Background browser adapter, the model resolver for
/// this account's AI Completion Agents, and the routes. The production VPN route for agent jobs is deliberately NOT
/// enabled in this build: it needs the owner's separate approval (docs/autonomy/WORKER-AGENT-DESIGN.md).
/// </summary>
public static class AgentWorkerBackground
{
    /// <summary>
    /// Starts the task's <see cref="BackgroundAgentBrowser"/> on the route's gateway: protected route required (always;
    /// no test exemption is used), headless, a fresh seeded temporary profile, its own policy relay, processes in a
    /// kill-on-close job. The browser-level website policy (request filter + relay) is the runtime's: it attaches it when
    /// the task starts (AutonomousAgentRuntime.Navigation.cs) and clears it when the task ends.
    /// </summary>
    public static async Task<IAgentWorkerBrowser> StartBrowserAsync(AgentWorkerJob job, BrowserProxyGateway gateway, string artifacts, CancellationToken ct, Action<string>? log = null)
    {
        var browser = await BackgroundAgentBrowser.StartAsync(new BackgroundAgentBrowserOptions
        {
            Gateway = gateway, RequireProtectedRoute = true, Headless = true, ArtifactsDirectory = artifacts, Log = log,
        }, ct);
        return new BackgroundWorkerBrowser(browser);
    }

    private sealed class BackgroundWorkerBrowser(BackgroundAgentBrowser browser) : IAgentWorkerBrowser
    {
        public IAiModeBrowser Browser => browser;
        public int ProcessesLeft { get; private set; }

        public void Attach(AutonomousAgentRuntime runtime) => browser.PopupPolicy = address => PopupRule(runtime, browser, address);

        public async Task OpenStartAsync(string url, AgentTask task, CancellationToken ct)
        {
            // Snapshots (never the live task): the rule is asked for every request, on any thread.
            var policy = task.Policy.Clone();
            IReadOnlyList<AgentGrant> grants = task.Grants.ToList();
            var holds = AgentInstructionParser.HoldKinds(task.Holds);
            browser.NavigationPolicy ??= request =>
            {
                var decision = AgentPermissionEngine.Navigation(policy, grants, request.Target.ToString(), request.FromUrl, request.Kind == AgentRequestKind.Frame,
                    request.Kind is AgentRequestKind.TopLevel or AgentRequestKind.Frame or AgentRequestKind.Popup, request.Initiator is AgentRequestInitiator.Agent or AgentRequestInitiator.Person, "", holds);
                return decision.Verdict == AgentVerdict.Allow ? AgentNavigationVerdict.Allow
                    : AgentNavigationVerdict.Block(decision.Verdict == AgentVerdict.OutOfScope ? $"outside this task's permissions ({decision.Reason.TrimEnd('.')})" : decision.Reason.TrimEnd('.'));
            };
            await browser.NavigateAsync(url, ct);
        }

        public async ValueTask DisposeAsync()
        {
            // Every process of this browser (driver and its descendants), by id and start time, so a reused id is not counted.
            var own = new List<(int Id, long? Created)>();
            if (browser.DriverProcessIdForChecks is { } driver) own.Add((driver, NetworkProbe.CreationTime(driver)));
            foreach (var p in browser.BrowserProcessesForChecks()) if (!p.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)) own.Add((p.Id, NetworkProbe.CreationTime(p.Id)));
            browser.PopupPolicy = null;
            await browser.DisposeAsync();
            var clock = Stopwatch.StartNew();
            while (own.Any(p => BackgroundAgentBrowser.IsRunning(p.Id, p.Created)) && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(100);
            ProcessesLeft = own.Count(p => BackgroundAgentBrowser.IsRunning(p.Id, p.Created));
        }
    }

    /// <summary>
    /// Popups are followed only when the runtime's own website decision allows the address (the permission engine's
    /// navigation rule with the task's policy, grants, the person's holds and the website allowed for the action in
    /// progress, exactly as the browser's request filter decides it). Anything but Allow: not followed, with the reason.
    /// </summary>
    internal static string? PopupRule(AutonomousAgentRuntime runtime, IAiModeBrowser browser, Uri address)
    {
        string from; try { from = browser.CurrentUrl; } catch (Exception) { from = ""; }
        var decision = runtime.NavigationDecision(address.ToString(), from, frame: false, document: true, byAgentOrPerson: false);
        return decision.Verdict switch
        {
            AgentVerdict.Allow => null,
            AgentVerdict.Deny => decision.Reason,
            AgentVerdict.OutOfScope => $"outside this task's permissions ({decision.Reason.TrimEnd('.')})",
            _ => $"{AgentPolicyEngine.Site(address.Host)} needs your approval ({decision.Reason.TrimEnd('.')})",
        };
    }

    /// <summary>
    /// This account's AI Completion Agent for the reference, with its key read from this account's DPAPI store and its
    /// traffic through the route's gateway. A ChatGPT-plan connection must allow scheduled (unattended) use. (Not used by
    /// the check: it uses the scripted stand-in model only.)
    /// </summary>
    public static (AiAgent Agent, IAiProvider Provider) ResolveFromStore(AgentWorkerModelRef model, Uri gateway)
    {
        var agent = new AiAgentStore().Load().Agents.FirstOrDefault(a => a.Id == model.AgentId && a.Enabled)
            ?? throw new KeyNotFoundException("The AI Completion Agent named by the job does not exist (or is switched off) for this Windows account.");
        ChatGptSignIn.RequireAllowed(agent, unattended: true);
        return (agent, AiProviders.Create(agent, gateway));
    }

    /// <summary>
    /// The worker's production route (a verified VPN tunnel through <see cref="BrowserVpnSession"/>): not enabled in this
    /// build. It refuses, so a job can never run on an unapproved route.
    /// </summary>
    public static Task<IAgentWorkerRoute> VpnRouteNotEnabled(AgentWorkerJob job, CancellationToken ct) =>
        throw new InvalidOperationException("The Server Worker's protected route for agent jobs is not enabled in this build (it needs the owner's approval). Nothing was started.");

    /// <summary>
    /// Test processes only: a "protected" route made of two loopback gateways of this process (the outer one relays,
    /// as an upstream proxy, through the inner one on the direct route to the loopback fixture website). The outer
    /// gateway's mode is Upstream, so the Background browser's protected-route rules apply unchanged. Refused anywhere else.
    /// </summary>
    public static IAgentWorkerRoute LoopbackRelayForChecks()
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("The loopback relay route exists for test processes only.");
        return new LoopbackRelay();
    }

    private sealed class LoopbackRelay : IAgentWorkerRoute
    {
        private readonly BrowserProxyGateway _relay = new();
        public BrowserProxyGateway Gateway { get; } = new();
        public string Description => $"loopback relay for checks (gateway {Gateway.ProxyUri} → relay 127.0.0.1:{_relay.Port}, direct)";
        public LoopbackRelay()
        {
            _relay.Start(); _relay.UseDirect();
            Gateway.Start(); Gateway.UseUpstream(new UpstreamProxy("http", "127.0.0.1", _relay.Port, null, null));
        }
        public void Dispose() { Gateway.Dispose(); _relay.Dispose(); }
    }
}
