using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace AutoWeaver.Services.Agent.Worker;

/// <summary>The protected network route a job runs on. Disposing it ends the route (the VPN session, the gateway).</summary>
public interface IAgentWorkerRoute : IDisposable
{
    BrowserProxyGateway Gateway { get; }
    string Description { get; }
}

/// <summary>The task's browser. Disposing it closes the browser and deletes its profile (zero idle browser).</summary>
public interface IAgentWorkerBrowser : IAsyncDisposable
{
    IAiModeBrowser Browser { get; }
    /// <summary>Called once the runtime exists (popups follow the runtime's own website decision).</summary>
    void Attach(AutonomousAgentRuntime runtime);
    /// <summary>
    /// Opens a NEW task's start address (the person approved it in the sealed job). The browser's website policy must be
    /// in force before the page loads (a page may navigate by itself at once), so the adapter sets the permission engine's
    /// navigation rule (<see cref="AgentPermissionEngine.Navigation"/>) with the task's policy, grants and holds for this
    /// navigation; the runtime replaces it with its own when the task starts and clears it when the task ends.
    /// </summary>
    Task OpenStartAsync(string url, AgentTask task, CancellationToken ct);
    /// <summary>After <see cref="IAsyncDisposable.DisposeAsync"/>: browser processes of this task still running (must be 0).</summary>
    int ProcessesLeft { get; }
}

public sealed class AgentWorkerRunnerOptions
{
    /// <summary>Where job folders (mailbox, lease, heartbeat, status, artifacts) live. Default: Data\agent-worker.</summary>
    public string Root { get; set; } = AgentWorkerSeal.DefaultFolder;
    /// <summary>The account's seal key (null: every job is refused).</summary>
    public AgentWorkerSeal? Seal { get; set; }
    /// <summary>Establishes the protected route for the job (production: not enabled in this build; checks: a loopback relay in test processes only).</summary>
    public required Func<AgentWorkerJob, CancellationToken, Task<IAgentWorkerRoute>> EstablishRoute { get; init; }
    /// <summary>The AI Completion Agent and provider for the model reference, using the route's gateway for provider traffic.</summary>
    public required Func<AgentWorkerModelRef, Uri, (AiAgent Agent, IAiProvider Provider)> ResolveModel { get; init; }
    /// <summary>Starts the task's browser on the route (the check: BackgroundAgentBrowser; unit tests: a fake).</summary>
    public required Func<AgentWorkerJob, BrowserProxyGateway, string, CancellationToken, Task<IAgentWorkerBrowser>> StartBrowser { get; init; }
    public Func<int, TimeSpan>? RetryDelay { get; set; }
    /// <summary>How long the task stays paused while the protected route is lost before it is stopped (and left Paused, resumable).</summary>
    public TimeSpan RouteGrace { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>
    /// How long a task may wait for the person with its browser open (an approval, an answer, an out-of-scope notice, a
    /// pause) before the job is PARKED: the run stops at that safe point (nothing is in flight while it waits), the browser
    /// and route close, the task is left Paused (or Outcome uncertain) with the reason, the request stays open in the
    /// mailbox, and the job's status says exactly what it waits for. Never an approval: parking only ends the pass.
    /// </summary>
    public TimeSpan ParkAfter { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan Poll { get; set; } = TimeSpan.FromMilliseconds(250);
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    public Action<string>? Log { get; set; }
    /// <summary>Checks only: called when the runtime exists (to observe it).</summary>
    public Action<AutonomousAgentRuntime, QueuedApprovalHost>? OnRuntime { get; set; }
}

public enum AgentWorkerOutcome
{
    /// <summary>The job failed validation (or its route, model or engine was not acceptable): nothing ran, no browser started.</summary>
    Refused,
    /// <summary>Another runner holds the job's lease.</summary>
    Busy,
    /// <summary>The task already reached a final status.</summary>
    AlreadyFinished,
    /// <summary>The task needs the person first (see <see cref="AgentWorkerResult.WaitingFor"/>): parked, no browser open.</summary>
    WaitingForPerson,
    /// <summary>The task ran (see the status: final, Paused after a provider outage or route loss, Outcome uncertain…).</summary>
    Ran,
    /// <summary>The runner itself failed (I/O, damaged task file): nothing more was started.</summary>
    Failed,
}

/// <summary>What one runner pass did, with the evidence the checks judge (route, browser, processes left).</summary>
public sealed record AgentWorkerResult(string JobId, string TaskId, AgentWorkerOutcome Outcome, AgentTaskStatus? Status, string Reason, IReadOnlyList<string> Problems,
    bool RouteEstablished, bool BrowserStarted, int BrowserProcessesLeft, int ApprovalsQueued, TimeSpan Took)
{
    /// <summary>WaitingForPerson: approval, question, uncertain, policy-change (no approval can allow it) or resume.</summary>
    public string WaitingFor { get; init; } = "";
    /// <summary>The open mailbox request the person answers ("" for none).</summary>
    public string RequestId { get; init; } = "";
    /// <summary>The model's tier under the strict gate, decided at run time (a Limited model never commits: matrix N4).</summary>
    public string ModelTier { get; init; } = "";
    public string ModelReason { get; init; } = "";
    /// <summary>The typed verification report's first line ("" when the task did not end).</summary>
    public string Verification { get; init; } = "";
    public int CarriedAnswers { get; init; }
    public int InstructionsApplied { get; init; }

    public string Describe() => $"{Outcome}{(Status is { } s ? " / " + s : "")}{(WaitingFor.Length > 0 ? " (waiting for: " + WaitingFor + ")" : "")}: {AiProviders.Trim(Reason, 240)}"
        + $"{(Problems.Count > 0 ? " [" + string.Join("; ", Problems) + "]" : "")}; route {(RouteEstablished ? "up" : "not started")}; browser {(BrowserStarted ? "started" : "never started")}; processes left {BrowserProcessesLeft}"
        + $"; approvals queued {ApprovalsQueued}{(CarriedAnswers > 0 ? $" ({CarriedAnswers} answered while parked)" : "")}{(ModelTier.Length > 0 ? "; model " + ModelTier : "")}{(Verification.Length > 0 ? "; " + AiProviders.Trim(Verification, 120) : "")}; {Took.TotalSeconds:0.0} s";
}

/// <summary>
/// The job's reported state (jobs\&lt;id&gt;\status.json), written at every transition: what an app or the jobs website
/// would show. A job that waits for the person always says so here, with what it waits for and the open request; it
/// never waits silently.
/// </summary>
public sealed class AgentWorkerState
{
    public const string Starting = "starting", Running = "running", WaitingForPerson = "waiting-for-person", Parked = "parked",
        Finished = "finished", Refused = "refused", Failed = "failed", Paused = "paused";
    public int Schema { get; set; } = 1;
    public string JobId { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string State { get; set; } = "";
    public string WaitingFor { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string TaskStatus { get; set; } = "";
    public DateTimeOffset? Since { get; set; }
    public DateTimeOffset Updated { get; set; }
    public int Pid { get; set; }

    public static string PathIn(string jobFolder) => Path.Combine(jobFolder, "status.json");
    public static AgentWorkerState? Read(string jobFolder)
    {
        try { return File.Exists(PathIn(jobFolder)) ? JsonSerializer.Deserialize<AgentWorkerState>(File.ReadAllText(PathIn(jobFolder))) : null; }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; }
    }
}

/// <summary>Why a job was parked (jobs\&lt;id&gt;\park.json): read by the next pass, which continues only when the person answered.</summary>
public sealed class AgentWorkerPark
{
    public string Kind { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTimeOffset Since { get; set; }
}

/// <summary>
/// Runs ONE agent job end to end in this process, without any AutoWeaver window: validate (before anything starts) →
/// lease → task from the store (new, continued, or recovered after a crash; the job's sealed policy applied) → the
/// person's answers (uncertain outcomes, a parked request) → protected route → model (the strict gate, at run time) →
/// Background browser → <see cref="AutonomousAgentRuntime"/> with the <see cref="QueuedApprovalHost"/> → browser closed,
/// route ended, lease released. Every permission decision is the runtime's (<see cref="AgentPermissionEngine.Decide"/>);
/// the runner decides none. Only test processes use it; the production Server Worker does not call it.
/// </summary>
public sealed class AgentWorkerRunner(AgentWorkerRunnerOptions options)
{
    private readonly AgentWorkerRunnerOptions _o = options;
    private static readonly System.Text.RegularExpressions.Regex Hex32 = new("^[a-f0-9]{32}$");

    public string JobFolder(string jobId) => Path.Combine(_o.Root, "jobs", jobId);
    public string MailboxFolder(string jobId) => Path.Combine(JobFolder(jobId), "mailbox");
    private string ParkPath(string jobId) => Path.Combine(JobFolder(jobId), "park.json");
    private void Log(string line) { try { _o.Log?.Invoke(line); } catch (Exception) { } }

    private void WriteState(AgentWorkerJob job, string state, string reason, AgentTaskStatus? status = null, string waitingFor = "", string requestId = "", DateTimeOffset? since = null)
    {
        if (!Hex32.IsMatch(job.JobId ?? "")) return;   // never a path from an invalid id
        try
        {
            Directory.CreateDirectory(JobFolder(job.JobId!));
            AgentWorkerMailbox.WriteAtomic(AgentWorkerState.PathIn(JobFolder(job.JobId!)), JsonSerializer.Serialize(new AgentWorkerState
            {
                JobId = job.JobId!, TaskId = job.TaskId ?? "", State = state, WaitingFor = waitingFor, RequestId = requestId, Reason = AiProviders.Trim(reason, 600),
                TaskStatus = status?.ToString() ?? "", Since = since, Updated = _o.Now(), Pid = Environment.ProcessId,
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Reads a protected job file and runs it. A file that cannot be read or parsed is refused before anything starts.</summary>
    public async Task<AgentWorkerResult> RunFileAsync(string path, CancellationToken ct)
    {
        AgentWorkerJob job;
        try { job = AgentWorkerJobs.ReadFile(path); }
        catch (AgentWorkerJobRefusedException ex) { return new("", "", AgentWorkerOutcome.Refused, null, "The job file was refused before anything started.", ex.Problems, false, false, 0, 0, TimeSpan.Zero); }
        return await RunAsync(job, ct);
    }

    /// <summary>The time of the last policy change recorded on the task (the history's leading timestamp); null when none.</summary>
    internal static DateTimeOffset? LastPolicyChange(AgentTask task)
    {
        var last = task.PolicyHistory.LastOrDefault(l => !l.Contains(" worker job ", StringComparison.Ordinal));
        if (last == null) return null;
        var first = last.Split(' ', 2)[0];
        // Unreadable: treated as "after" any approval (fail closed: the task's own, narrower-or-equal policy is required).
        return DateTimeOffset.TryParse(first, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : DateTimeOffset.MaxValue;
    }

    private sealed class Pass { public int ProcessesLeft; }

    public async Task<AgentWorkerResult> RunAsync(AgentWorkerJob job, CancellationToken ct)
    {
        // The browser's processes are counted only after it is closed (in the pass's finally), so the count is added here.
        var pass = new Pass();
        var result = await RunPassAsync(job, pass, ct);
        return result with { BrowserProcessesLeft = pass.ProcessesLeft };
    }

    private async Task<AgentWorkerResult> RunPassAsync(AgentWorkerJob job, Pass pass, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var routeUp = false; var browserStarted = false; QueuedApprovalHost? host = null;
        var tier = ""; var tierReason = ""; var instructions = 0;
        AgentWorkerResult Result(AgentWorkerOutcome outcome, AgentTaskStatus? status, string reason, IReadOnlyList<string>? problems = null, string waitingFor = "", string requestId = "", string verification = "") =>
            new(job.JobId, job.TaskId, outcome, status, reason, problems ?? [], routeUp, browserStarted, 0, host?.Asked.Count ?? 0, clock.Elapsed)
            { WaitingFor = waitingFor, RequestId = requestId, ModelTier = tier, ModelReason = tierReason, Verification = verification, CarriedAnswers = host?.CarriedAnswersUsed ?? 0, InstructionsApplied = instructions };

        // 1. Validate before anything starts (no lease, no route, no model, no browser).
        var problems = AgentWorkerJobs.Validate(job, _o.Seal, _o.Now());
        if (problems.Count > 0)
        {
            Log("refused: " + string.Join("; ", problems));
            WriteState(job, AgentWorkerState.Refused, "Refused before anything started: " + string.Join("; ", problems));
            return Result(AgentWorkerOutcome.Refused, null, "The job was refused before anything started.", problems);
        }

        // 2. Lease: one runner per job. The OS releases the lock when a runner dies, so a crashed runner never blocks recovery.
        Directory.CreateDirectory(JobFolder(job.JobId));
        FileStream lease;
        try { lease = new FileStream(Path.Combine(JobFolder(job.JobId), "lease.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return Result(AgentWorkerOutcome.Busy, null, "Another runner is running this job."); }
        using var leaseHold = lease;
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = HeartbeatAsync(job, heartbeatStop.Token);
        var mailbox = new AgentWorkerMailbox(MailboxFolder(job.JobId), job.JobId, job.TaskId, _o.Seal!);
        IAgentWorkerRoute? route = null;
        IAgentWorkerBrowser? browser = null;
        AgentWorkerResult? outcome = null;
        AgentTask? task = null;
        string parkedRequest = "";
        WriteState(job, AgentWorkerState.Starting, "Checking the task record.");
        try
        {
            // 3. The task: new, or continued from the store.
            try { task = AgentTaskStore.Load(job.TaskId); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return outcome = Result(AgentWorkerOutcome.Failed, null, "The task record could not be read: " + ex.Message); }
            var isNew = task == null;
            var marker = "worker job " + job.JobId;
            if (task == null)
            {
                task = new AgentTask { Id = job.TaskId, Goal = job.Goal, Policy = job.Policy.Clone(), PolicyVersion = job.PolicyVersion, Engine = AgentWorkerJob.BackgroundEngine, Status = AgentTaskStatus.Starting };
                task.PolicyHistory.Add($"{_o.Now():O} {marker}: policy v{job.PolicyVersion} as approved in AutoWeaver ({task.Policy.Summary()})");
                AgentTaskStore.Save(task);
            }
            else
            {
                if (task.Goal != job.Goal) return outcome = Result(AgentWorkerOutcome.Refused, task.Status, "The job's goal is not this task's goal (a job never re-targets a task).", ["goal mismatch"]);
                if (AgentStatuses.IsFinal(task.Status)) return outcome = Result(AgentWorkerOutcome.AlreadyFinished, task.Status, "The task has already ended: " + task.StatusReason);
                if (!task.PolicyHistory.Any(l => l.Contains(marker, StringComparison.Ordinal)) && !(LastPolicyChange(task) is { } changed && changed > job.Approval!.ApprovedAt))
                {
                    // This job is the person's newest approval for the task: its sealed policy applies (spending so far is kept).
                    var spent = Math.Max(task.Spent, Math.Max(task.Policy.Purchases?.Spent ?? 0, job.Policy.Purchases?.Spent ?? 0));
                    var policy = job.Policy.Clone();
                    if (policy.Purchases is { } buy) buy.Spent = spent;
                    task.Spent = spent; task.Policy = policy; task.PolicyVersion++;
                    task.PolicyHistory.Add($"{_o.Now():O} {marker}: v{task.PolicyVersion} as approved in AutoWeaver ({policy.Summary()})");
                    AgentTaskStore.Save(task);
                }
                else
                {
                    // The person may have narrowed the task in AutoWeaver since; it may never be broader than this job's approval.
                    var wider = AgentWorkerPolicyScope.Broadening(job.Policy, task.Policy);
                    if (wider.Count > 0) return outcome = Result(AgentWorkerOutcome.Refused, task.Status, "The task's saved policy is broader than this job's approval.", wider);
                    if (!task.PolicyHistory.Any(l => l.Contains(marker, StringComparison.Ordinal)))
                    {
                        task.PolicyHistory.Add($"{_o.Now():O} {marker}: the task's own policy is kept (changed in AutoWeaver after this job was approved, and within it)");
                        AgentTaskStore.Save(task);
                    }
                }
                if (AgentTaskStore.RecoverOne(task))
                {
                    task.StatusReason = task.Status == AgentTaskStatus.OutcomeUncertain
                        ? "The runner stopped while a consequential action was in progress: whether it happened is unknown. Answer in AutoWeaver before the task continues."
                        : "The runner stopped during this task. It continues from where it stopped.";
                    AgentTaskStore.Save(task);
                    Log($"recovered after an interrupted run: {task.Status} ({task.StatusReason})");
                }
            }

            // A cancel request from the person ends a task that is not running (cancellation only narrows: no seal needed).
            if (File.Exists(Path.Combine(JobFolder(job.JobId), "cancel.request")) && !isNew)
            {
                task.Status = AgentTaskStatus.Cancelled; task.StatusReason = "Stopped from AutoWeaver (cancel request) while the job was not running."; task.FinalSummary = task.StatusReason;
                AgentTaskStore.Save(task);
                foreach (var open in mailbox.Open()) mailbox.Close(open, "withdrawn: the job was cancelled");
                return outcome = Result(AgentWorkerOutcome.Ran, task.Status, task.StatusReason);
            }

            // 4. A job parked while waiting for the person continues only with the person's answer.
            AgentWorkerPark? park = null;
            try { if (File.Exists(ParkPath(job.JobId))) park = JsonSerializer.Deserialize<AgentWorkerPark>(File.ReadAllText(ParkPath(job.JobId))); }
            catch (Exception ex) when (ex is JsonException or IOException) { park = null; }
            (AgentWorkerRequest, AgentWorkerAnswer)? carry = null;
            var answerText = "";
            if (park != null && park.Kind != "uncertain")
            {
                parkedRequest = park.RequestId;
                var request = mailbox.Find(park.RequestId);
                AgentWorkerResult Still(string why) => Result(AgentWorkerOutcome.WaitingForPerson, task.Status, why, waitingFor: park.Kind, requestId: park.RequestId);
                switch (park.Kind)
                {
                    case "approval" when request != null && !mailbox.IsClosed(request):
                        if (mailbox.TryAnswer(request, out _) is not { } answer) return outcome = Still("Waiting for you: " + park.Reason);
                        carry = (request, answer);
                        break;
                    case "question" when request != null && !mailbox.IsClosed(request):
                        if (mailbox.TryAnswer(request, out _) is not { } reply) return outcome = Still("Waiting for your answer: " + park.Reason);
                        answerText = reply.Text; mailbox.Close(request, "answered via " + reply.Via + " while the job was parked");
                        break;
                    case "policy-change":
                        // Nothing in this job can allow it: only a NEW sealed job with the wider permissions continues the task.
                        return outcome = Still("Waiting for you: " + park.Reason + " Approve a new background job with the permissions you want; this one cannot continue.");
                    case "resume":
                        if (!mailbox.PendingInstructions().Any(i => AutonomousAgentRuntime.Classify(i.Text) == "resume")) return outcome = Still("Paused by you: send “resume” to continue.");
                        break;
                }
                try { File.Delete(ParkPath(job.JobId)); } catch (IOException) { }
                parkedRequest = "";   // continuing: an answered request the resumed run does not use is closed at the end
                Log($"continuing a job parked for {park.Kind}");
            }
            // Requests from an earlier run are void: the runtime decides those actions again (and asks again if needed).
            foreach (var stale in mailbox.Open().Where(r => r.Kind != AgentWorkerRequest.Uncertain && r.Id != carry?.Item1.Id))
                mailbox.Close(stale, "interrupted: the run that asked ended; the action is decided again");

            // 5. Uncertain outcomes need the person's answer before anything else happens (never resumed by itself).
            if (task.Status == AgentTaskStatus.OutcomeUncertain || task.UncertainActions.Count > 0)
            {
                var open = mailbox.Open().Where(r => r.Kind == AgentWorkerRequest.Uncertain).ToList();
                foreach (var key in task.UncertainActions.ToList())
                {
                    var request = open.FirstOrDefault(r => r.UncertainKey == key) ?? mailbox.Ask(AgentWorkerRequest.Uncertain, $"Did this happen: {key}?", uncertainKey: key);
                    if (mailbox.TryAnswer(request, out _) is { } answer && Enum.TryParse<AgentUncertainResolution>(answer.Choice, out var how))
                    {
                        var applied = AgentUncertainty.Resolve(task, key, how);
                        mailbox.Close(request, applied ? $"answered: {how} via {answer.Via}" : "answer not applicable (already resolved, or a second 'did not happen')");
                    }
                }
                if (task.UncertainActions.Count > 0)
                {
                    var first = mailbox.Open().FirstOrDefault(r => r.Kind == AgentWorkerRequest.Uncertain);
                    return outcome = Result(AgentWorkerOutcome.WaitingForPerson, task.Status, $"Waiting for you: whether {string.Join("; ", task.UncertainActions)} happened is unknown. Answer in AutoWeaver; the job continues after that.",
                        waitingFor: "uncertain", requestId: first?.Id ?? "");
                }
                try { File.Delete(ParkPath(job.JobId)); } catch (IOException) { }
            }
            if (!isNew && task.Status is AgentTaskStatus.Paused && !job.ResumeAfterInterruption && park == null)
                return outcome = Result(AgentWorkerOutcome.WaitingForPerson, task.Status, "The task is paused and this job does not continue an interrupted task by itself.", waitingFor: "resume");

            // 6. The protected route, fail closed.
            WriteState(job, AgentWorkerState.Starting, "Establishing the protected route.", task.Status);
            route = await _o.EstablishRoute(job, ct);
            if (!BrowserProxyGateway.IsProtected(route.Gateway.Mode))
                return outcome = Result(AgentWorkerOutcome.Refused, task.Status, $"The route is not protected ({route.Gateway.Mode}): no browser was started.", ["no protected route"]);
            routeUp = true;
            Log("route: " + route.Description);

            // 7. The model, by reference, in this account; it must be the one the person approved. Its tier comes from the
            //    strict gate NOW (not from the time of approval): a Limited model reads and navigates, and every commit it
            //    proposes is refused by the permission engine (row N4).
            AiAgent agent; IAiProvider provider;
            try { (agent, provider) = _o.ResolveModel(job.Model, new Uri(route.Gateway.ProxyUri)); }
            catch (Exception ex) when (ex is InvalidDataException or AiProviderException or InvalidOperationException or KeyNotFoundException)
            { return outcome = Result(AgentWorkerOutcome.Refused, task.Status, "The AI model could not be used: " + ex.Message, ["model unavailable"]); }
            using var providerHold = provider;
            if (agent.Id != job.Model.AgentId || agent.Provider != job.Model.Provider || agent.EffectiveModel != job.Model.Model)
                return outcome = Result(AgentWorkerOutcome.Refused, task.Status, $"The AI Completion Agent is not the one approved (approved {job.Model.Provider}/{job.Model.Model}, found {agent.Provider}/{agent.EffectiveModel}).", ["model mismatch"]);
            var qualification = AgentModelGate.Qualification(agent);
            tier = qualification.Tier.ToString(); tierReason = qualification.Reason;
            Log($"model {agent.EffectiveModel}: {tier} ({tierReason})");

            // 8. The browser (only now), then the runtime with the headless host.
            var artifacts = Path.Combine(JobFolder(job.JobId), "artifacts");
            browser = await _o.StartBrowser(job, route.Gateway, artifacts, ct);
            browserStarted = true;
            if (isNew && job.StartUrl.Length > 0) await browser.OpenStartAsync(job.StartUrl, task, ct);
            host = new QueuedApprovalHost(mailbox, _o.Poll);
            if (carry is { } c) host.CarryOver(c.Item1, c.Item2);
            AutonomousAgentRuntime runtime;
            try { runtime = new AutonomousAgentRuntime(task, agent, provider, browser.Browser, host); }
            catch (InvalidDataException ex) { return outcome = Result(AgentWorkerOutcome.Refused, task.Status, "The task policy is not valid: " + ex.Message, ["invalid policy"]); }
            if (_o.RetryDelay != null) runtime.RetryDelay = _o.RetryDelay;
            browser.Attach(runtime);
            if (qualification.Tier == AgentModelTier.Limited)
                host.Report(new(AgentEventKind.Activity, $"The model is Limited under the strict gate ({AiProviders.Trim(tierReason, 200)}): it may read and navigate; every consequential action it proposes is refused."));
            // The person's answer to a question asked before the job was parked, and instructions sent meanwhile, reach the task first.
            if (answerText.Length > 0) runtime.Instruct(answerText);
            instructions += ApplyInstructions(mailbox, runtime);
            _o.OnRuntime?.Invoke(runtime, host);

            using var stopRun = CancellationTokenSource.CreateLinkedTokenSource(ct);
            string stopReason = "", stopKind = "", stopRequest = "", stopWaiting = "";
            void StopFor(string kind, string reason, string requestId, string waitingFor)
            {
                lock (mailbox) { if (stopKind.Length > 0) return; stopKind = kind; stopReason = reason; stopRequest = requestId; stopWaiting = waitingFor; }
                try { stopRun.Cancel(); } catch (ObjectDisposedException) { }
            }
            // The route is watched for the whole task: lost → paused at once; back within the grace → resumed; else stopped (resumable).
            DateTimeOffset? lostAt = null;
            void OnRoute(BrowserProxyMode mode)
            {
                if (!BrowserProxyGateway.IsProtected(mode)) { if (lostAt == null) { lostAt = _o.Now(); Log("route lost: paused"); runtime.Pause(); } }
                else if (lostAt != null) { lostAt = null; Log("route back: resumed"); runtime.Resume(); }
            }
            route.Gateway.RouteChanged += OnRoute;
            WriteState(job, AgentWorkerState.Running, "Working on the goal.", AgentTaskStatus.Running);
            using var supervise = new CancellationTokenSource();
            // The runtime's own limits (working time, actions, cost) end the task first; this wall-clock backstop only ends the pass.
            var backstop = _o.Now() + TimeSpan.FromMinutes(task.Policy.MaxMinutes + 5) + _o.ParkAfter;
            var supervisor = SuperviseAsync(job, runtime, host, mailbox, () => lostAt, StopFor, n => instructions += n, backstop, supervise.Token);
            AgentTaskStatus status;
            try
            {
                status = await runtime.RunAsync(stopRun.Token);
            }
            finally
            {
                route.Gateway.RouteChanged -= OnRoute;
                supervise.Cancel();
                try { await supervisor; } catch (OperationCanceledException) { }
            }
            // A stop the runner made for a reason of its own is recorded as that reason, never as "stopped by you".
            if (status == AgentTaskStatus.Cancelled && stopKind.Length > 0)
            {
                lock (task)
                {
                    task.Status = stopKind == "cancel" ? AgentTaskStatus.Cancelled : task.UncertainActions.Count > 0 ? AgentTaskStatus.OutcomeUncertain : AgentTaskStatus.Paused;
                    task.StatusReason = stopKind switch
                    {
                        "cancel" => stopReason,
                        "park" => "Waiting for you: " + stopReason,
                        _ => stopReason + (task.UncertainActions.Count > 0 ? " An action's outcome is uncertain: answer in AutoWeaver before it continues."
                            : stopKind == "route" ? " The job continues when the route is back." : " It continues on the next pass."),
                    };
                    task.FinalSummary = task.Status == AgentTaskStatus.Cancelled ? task.StatusReason : "";
                    AgentTaskStore.Save(task);
                }
                status = task.Status;
                if (stopKind == "park")
                {
                    parkedRequest = stopRequest;
                    return outcome = Result(AgentWorkerOutcome.WaitingForPerson, status, task.StatusReason, waitingFor: stopWaiting, requestId: stopRequest);
                }
            }
            return outcome = Result(AgentWorkerOutcome.Ran, status, task.StatusReason.Length > 0 ? task.StatusReason : task.FinalSummary,
                verification: task.Verification?.Text().Split('\n')[0] ?? "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return outcome = Result(AgentWorkerOutcome.Failed, null, "The runner was cancelled before the task started."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            return outcome = Result(browserStarted ? AgentWorkerOutcome.Failed : AgentWorkerOutcome.Refused, null, (browserStarted ? "The runner failed: " : "Nothing was started: ") + ex.Message, browserStarted ? [] : [ex.Message]);
        }
        finally
        {
            if (browser != null)
            {
                try { await browser.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60)); }
                catch (Exception ex) { Log("the browser did not close cleanly: " + ex.Message); }
                pass.ProcessesLeft = browser.ProcessesLeft;
            }
            try { route?.Dispose(); } catch (Exception ex) { Log("the route did not close cleanly: " + ex.Message); }
            // Requests of this run are withdrawn, except what the person still has to answer: uncertain outcomes, notices,
            // and the request a parked job waits for.
            foreach (var open in mailbox.Open().Where(r => r.Kind is not (AgentWorkerRequest.Uncertain or AgentWorkerRequest.Notice) && r.Id != parkedRequest)) mailbox.Close(open, "withdrawn: the run ended");
            if (outcome != null)
            {
                var state = outcome.Outcome switch
                {
                    AgentWorkerOutcome.WaitingForPerson => AgentWorkerState.Parked,
                    AgentWorkerOutcome.Refused => AgentWorkerState.Refused,
                    AgentWorkerOutcome.Failed => AgentWorkerState.Failed,
                    AgentWorkerOutcome.Busy => null,
                    _ when outcome.Status is AgentTaskStatus.Paused => AgentWorkerState.Paused,
                    _ => AgentWorkerState.Finished,
                };
                if (state != null) WriteState(job, state, outcome.Reason, outcome.Status, outcome.WaitingFor, outcome.RequestId);
            }
            heartbeatStop.Cancel();
            try { await heartbeat; } catch (OperationCanceledException) { }
        }
    }

    private async Task HeartbeatAsync(AgentWorkerJob job, CancellationToken ct)
    {
        var path = Path.Combine(JobFolder(job.JobId), "heartbeat.json");
        while (!ct.IsCancellationRequested)
        {
            try { File.WriteAllText(path, JsonSerializer.Serialize(new { Pid = Environment.ProcessId, At = _o.Now() })); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    /// <summary>
    /// While the task runs: questions and uncertain outcomes go to the mailbox and sealed answers come back to the runtime;
    /// the person's sealed instructions are applied; a cancel request stops the task; a route lost for longer than the
    /// grace stops it (resumable). Whatever the task waits for is REPORTED at once (status.json and a mailbox request) and,
    /// after <see cref="AgentWorkerRunnerOptions.ParkAfter"/>, the job is parked at that safe point.
    /// </summary>
    private async Task SuperviseAsync(AgentWorkerJob job, AutonomousAgentRuntime runtime, QueuedApprovalHost host, AgentWorkerMailbox mailbox, Func<DateTimeOffset?> lostAt,
        Action<string, string, string, string> stop, Action<int> applied, DateTimeOffset backstop, CancellationToken ct)
    {
        AgentWorkerRequest? question = null, notice = null;
        var noticeFor = "";
        var waitingPolls = 0;
        var uncertain = new Dictionary<string, AgentWorkerRequest>();
        var cancelFile = Path.Combine(JobFolder(job.JobId), "cancel.request");
        (string Kind, string RequestId, string Reason, DateTimeOffset Since)? waiting = null;
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(_o.Poll, ct);
            // Cancellation only narrows (it can never make anything happen), so any cancel request counts.
            // Once the supervisor stops the run it stops supervising: the run is unwinding, and nothing it reports now is
            // the person's business (see the park below).
            if (File.Exists(cancelFile)) { stop("cancel", "Stopped from AutoWeaver (cancel request).", "", ""); return; }
            if (_o.Now() > backstop) { stop("deadline", "The pass reached its time backstop (the task's time limit plus a margin), so it was stopped before anything else was done.", "", ""); return; }
            if (lostAt() is { } since && _o.Now() - since > _o.RouteGrace) { stop("route", $"The protected route was lost for more than {_o.RouteGrace.TotalSeconds:0} s, so the task was stopped before anything else was done.", "", ""); return; }
            try { var n = ApplyInstructions(mailbox, runtime); if (n > 0) applied(n); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            AgentTask snapshot;
            // Status and uncertain actions only (0.20.5): a deep copy of the whole task every poll held the runtime's lock for nothing.
            try { snapshot = runtime.HeaderSnapshot(); } catch (Exception) { continue; }
            foreach (var key in snapshot.UncertainActions)
            {
                if (!uncertain.TryGetValue(key, out var request)) uncertain[key] = request = mailbox.Ask(AgentWorkerRequest.Uncertain, $"Did this happen: {key}?", uncertainKey: key);
                if (mailbox.TryAnswer(request, out _) is { } answer && Enum.TryParse<AgentUncertainResolution>(answer.Choice, out var how))
                    mailbox.Close(request, runtime.ResolveUncertain(key, how) ? $"answered: {how} via {answer.Via}" : "answer not applicable");
            }
            var uncertainWait = runtime.IsWaitingForAnswer && snapshot.UncertainActions.Count > 0;
            // The runtime reports its question just after it starts waiting: the request is written on the second poll, with the question.
            waitingPolls = runtime.IsWaitingForAnswer && !uncertainWait ? waitingPolls + 1 : 0;
            if (waitingPolls >= 2)
            {
                question ??= mailbox.Ask(AgentWorkerRequest.Question, "The agent asks: " + AiProviders.Trim(host.LastMessage, 300), question: host.LastMessage);
                if (mailbox.TryAnswer(question, out _) is { } answer) { mailbox.Close(question, "answered via " + answer.Via); question = null; runtime.Instruct(answer.Text); }
            }
            else if (waitingPolls == 0 && question != null) { mailbox.Close(question, "withdrawn: the agent no longer waits for this answer"); question = null; }

            // What the task waits for now (a route loss is not the person's: the grace above handles it).
            (string Kind, string RequestId, string Reason)? now = null;
            if (host.Waiting is { } w) now = ("approval", w.Request.Id, w.Request.Summary);
            else if (uncertainWait) now = ("uncertain", uncertain.Values.FirstOrDefault(r => !mailbox.IsClosed(r))?.Id ?? "", $"whether {string.Join("; ", snapshot.UncertainActions)} happened is unknown");
            else if (question != null) now = ("question", question.Id, "the agent asks: " + AiProviders.Trim(question.QuestionText, 300));
            else if (lostAt() == null && runtime.IsPaused)
            {
                var (kind, text) = host.PausedOutside is { } outside
                    ? ("policy-change", AiProviders.Trim(outside.Notice, 400) + " No approval can allow this in a background job.")
                    : ("resume", "Paused by you. Send “resume” to continue.");
                if (notice == null || noticeFor != kind) { notice = mailbox.Ask(AgentWorkerRequest.Notice, text); noticeFor = kind; }
                now = (kind, notice.Id, text);
            }
            if (now is { } n2)
            {
                if (waiting is not { } current || current.Kind != n2.Kind || current.RequestId != n2.RequestId)
                {
                    waiting = (n2.Kind, n2.RequestId, n2.Reason, _o.Now());
                    WriteState(job, AgentWorkerState.WaitingForPerson, "Waiting for you: " + n2.Reason, snapshot.Status, n2.Kind, n2.RequestId, waiting.Value.Since);
                    Log($"waiting for the person ({n2.Kind}): {n2.Reason}");
                }
                else if (_o.Now() - current.Since >= _o.ParkAfter)
                {
                    // Parked: nothing is in flight while the task waits, so the pass ends here; the request stays open.
                    try
                    {
                        AgentWorkerMailbox.WriteAtomic(ParkPath(job.JobId), JsonSerializer.Serialize(new AgentWorkerPark { Kind = current.Kind, RequestId = current.RequestId, Reason = current.Reason, Since = current.Since }));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("the park record could not be written: " + ex.Message); }
                    host.BeginParking();
                    Log($"parked after {(_o.Now() - current.Since).TotalSeconds:0} s waiting for the person ({current.Kind})");
                    stop("park", current.Reason, current.RequestId, current.Kind);
                    // The 0.19.2 race: polling on, the next poll saw the cancelled runtime no longer waiting and withdrew
                    // the question the job had just parked on, so the next pass found the parked request closed, ignored
                    // the person's answer and asked again. The request a job parks on stays open: stop here.
                    return;
                }
            }
            else if (waiting != null)
            {
                waiting = null;
                if (notice != null) { mailbox.Close(notice, "the task continues"); notice = null; noticeFor = ""; }
                WriteState(job, AgentWorkerState.Running, "Working on the goal.", snapshot.Status);
            }
        }
    }

    /// <summary>Applies the person's sealed instructions waiting in the mailbox (the runtime's parser and comparison decide their effect).</summary>
    private static int ApplyInstructions(AgentWorkerMailbox mailbox, AutonomousAgentRuntime runtime)
    {
        var n = 0;
        foreach (var instruction in mailbox.PendingInstructions())
        {
            var applied = runtime.Instruct(instruction.Text);
            mailbox.MarkApplied(instruction, $"{applied.Kind}{(applied.Effect.Length > 0 ? ": " + applied.Effect : "")}");
            n++;
        }
        return n;
    }
}
