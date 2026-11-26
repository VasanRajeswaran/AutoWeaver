using System.Text.Json.Serialization;

namespace AutoWeaver.Services.Agent;

/// <summary>
/// Where a task stands. The final statuses follow the Project Autonomy definition of done: success is claimed only
/// with checked evidence (<see cref="CompletedVerified"/>); everything else says exactly what is known.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentTaskStatus
{
    Starting, Running, WaitingForApproval, WaitingForUser, Paused, TakenOver,
    CompletedVerified, CompletedUnverified, PartiallyCompleted, Blocked, Failed, Cancelled, OutcomeUncertain
}

public static class AgentStatuses
{
    public static bool IsFinal(AgentTaskStatus s) => s is AgentTaskStatus.CompletedVerified or AgentTaskStatus.CompletedUnverified or AgentTaskStatus.PartiallyCompleted
        or AgentTaskStatus.Blocked or AgentTaskStatus.Failed or AgentTaskStatus.Cancelled;
    /// <summary>The task is alive but waiting on the person (it continues when they answer).</summary>
    public static bool IsWaiting(AgentTaskStatus s) => s is AgentTaskStatus.WaitingForApproval or AgentTaskStatus.WaitingForUser or AgentTaskStatus.Paused
        or AgentTaskStatus.TakenOver or AgentTaskStatus.OutcomeUncertain;
    public static string Describe(AgentTaskStatus s) => s switch
    {
        AgentTaskStatus.Starting => "Starting", AgentTaskStatus.Running => "Working", AgentTaskStatus.WaitingForApproval => "Waiting for your approval",
        AgentTaskStatus.WaitingForUser => "Waiting for your answer", AgentTaskStatus.Paused => "Paused", AgentTaskStatus.TakenOver => "You have control",
        AgentTaskStatus.CompletedVerified => "Completed (verified)", AgentTaskStatus.CompletedUnverified => "Completed (not verified)",
        AgentTaskStatus.PartiallyCompleted => "Partly completed", AgentTaskStatus.Blocked => "Blocked", AgentTaskStatus.Failed => "Failed",
        AgentTaskStatus.Cancelled => "Stopped", AgentTaskStatus.OutcomeUncertain => "Outcome uncertain: your decision needed", _ => s.ToString()
    };
}

/// <summary>One instruction from the person, in order. Instructions are the only source of new goals or constraints.</summary>
public sealed class AgentInstruction
{
    public long Seq { get; set; }
    public DateTimeOffset At { get; set; }
    public string Text { get; set; } = "";
    /// <summary>goal, add, constrain, correct, reprioritise, stop, pause, resume, progress, takeover, handback, answer, other.</summary>
    public string Kind { get; set; } = "other";
    /// <summary>typed, voice (a voice instruction arrives through the same stream).</summary>
    public string Source { get; set; } = "typed";
    /// <summary>The task specification version this instruction created (0 when it does not change the task).</summary>
    public int SpecVersion { get; set; }
    public bool Delivered { get; set; }
    /// <summary>What the instruction changed, in words ("" when it only reached the model), for the panel's "what changed".</summary>
    public string Effect { get; set; } = "";
    /// <summary>What the model is told for this instruction when it differs from the typed text (the constraints now in force); "" = the text.</summary>
    public string ModelText { get; set; } = "";
    /// <summary>
    /// The part of <see cref="Text"/> that counts for purchase intent when it differs (0.19.1): a queued goal's clause, or a
    /// "then / after that / once that's done …" clause with a purchase verb when the parser failed or the text answered a
    /// question, is removed. Null = the whole text counts. Always the person's own words, never page text.
    /// </summary>
    public string? IntentText { get; set; }
}

public sealed class AgentPlanItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>pending, active, done, blocked, skipped.</summary>
    public string Status { get; set; } = "pending";
    public string Note { get; set; } = "";
}

/// <summary>One action the agent proposed and AutoWeaver decided on (performed, refused or skipped), with its effect.</summary>
public sealed class AgentActionRecord
{
    public long Seq { get; set; }
    public string Tool { get; set; } = "";
    /// <summary>What was done, in words (no typed values from sensitive fields; masked).</summary>
    public string Summary { get; set; } = "";
    /// <summary>read, navigate, fill, click, consequential, download, upload, agent.</summary>
    public string Class { get; set; } = "";
    public int SpecVersion { get; set; }
    public int PolicyVersion { get; set; }
    public DateTimeOffset At { get; set; }
    public double Ms { get; set; }
    /// <summary>The engine's own result (what actually happened), not the model's expectation.</summary>
    public string Result { get; set; } = "";
    /// <summary>allowed (policy), approved, approved-similar, denied, refused, skipped.</summary>
    public string Decision { get; set; } = "";
    public bool Uncertain { get; set; }
    public string Url { get; set; } = "";
    /// <summary>The identity of a consequential action ("Click “Place order” on shop.example"), as kept in
    /// <see cref="AgentTask.ConsequentialDone"/> and <see cref="AgentTask.UncertainActions"/>; "" for other actions.</summary>
    public string Key { get; set; } = "";
    /// <summary>The model that proposed the action (the fallback model after a switch).</summary>
    public string Model { get; set; } = "";
    /// <summary>A purchase's total as read from the page when it was decided (only orders have one: verification and "show me the orders" read it).</summary>
    public decimal? Amount { get; set; }
    public string Currency { get; set; } = "";
    /// <summary>
    /// What this action adds to the task's spending if it happened (0.19.1): its share of the checkout's reservation
    /// (<see cref="AgentCheckoutReservation"/>), for a purchase or a checkout step. Counted against the cap when the outcome is
    /// unknown (a restart, a stop). Null in records written before 0.19.1: <see cref="Amount"/> counts then.
    /// </summary>
    public decimal? Spend { get; set; }
    /// <summary>The registrable domain of the checkout the spending belongs to ("" when none).</summary>
    public string Merchant { get; set; } = "";
    /// <summary>0.20.5: this action has been added to <see cref="AgentTask.ActionsCounted"/> (each action is counted once).</summary>
    public bool Counted { get; set; }
}

/// <summary>
/// The action limit's own count (0.20.5). The limit used to count the action log, which is trimmed to its latest 2,000
/// entries when the task is saved: with agent bookkeeping (plans, facts, questions) in the same log, a long task could
/// stay under a limit of 2,000 for ever. <see cref="AgentTask.ActionsCounted"/> is a durable counter in the task file: it
/// only grows, and trimming, compaction, pause, resume, a restart or recovery never lower it.
/// </summary>
public static class AgentActionCount
{
    /// <summary>What counts against the limit (unchanged rule): every browser action that was decided (done, refused or
    /// denied), not the agent's own bookkeeping tools and not actions skipped or superseded before they ran.</summary>
    public static bool CountsAgainstLimit(AgentActionRecord a) => a.Class != "agent" && a.Decision is not ("skipped" or "superseded");

    /// <summary>Counts one action once (the caller holds the task's lock or owns the task).</summary>
    public static void Count(AgentTask task, AgentActionRecord a)
    {
        if (a.Counted || !CountsAgainstLimit(a)) return;
        a.Counted = true;
        task.ActionsCounted++;
    }

    /// <summary>
    /// Before a run and after a restart: every countable action in the log not counted yet is counted now. That is an
    /// action that was in progress when the app closed or the run ended (fail closed: it may have happened), and every
    /// action of a task saved before 0.20.5 (its log is all that is left of them).
    /// </summary>
    public static void Reconcile(AgentTask task) { foreach (var a in task.Actions) Count(task, a); }

    /// <summary>The actions used so far, for display (does not change the task): the counter plus any action not counted yet.</summary>
    public static int Used(AgentTask task)
    {
        var used = task.ActionsCounted;
        foreach (var a in task.Actions) if (!a.Counted && CountsAgainstLimit(a)) used++;
        return used;
    }
}

/// <summary>
/// Optional for an <see cref="IAiModeBrowser"/>: the page's visible text now, read without re-tagging elements (an
/// observation re-tags them, which would void an action that is being approved). The runtime re-reads an order total
/// through it at the moment it decides an automatic purchase; without it, the latest observation is used.
/// </summary>
public interface IAgentPageText
{
    Task<string?> PageTextAsync(CancellationToken ct);
}

/// <summary>
/// Optional for an <see cref="IAiModeBrowser"/>: its network and console observations (the runner's hub), so the runtime
/// can judge from what the page actually sent whether a step changed something (the workflow action-safety rules).
/// </summary>
public interface IAgentObservedBrowser
{
    AutoWeaver.Services.Observation.ObservationHub? Observations { get; }
}

/// <summary>A file the task downloaded: where it is, its size and SHA-256, and whether it matches a checksum the website showed.</summary>
public sealed class AgentArtifact
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public long Bytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary>"" (no checksum seen), "matches the SHA-256 shown on &lt;url&gt;" or "does not match the checksum shown on &lt;url&gt;".</summary>
    public string Integrity { get; set; } = "";
}

/// <summary>One permission decision, for the audit trail.</summary>
public sealed class AgentDecisionRecord
{
    public DateTimeOffset At { get; set; }
    public string Action { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Verdict { get; set; } = "";
    public string Row { get; set; } = "";
    public string Reason { get; set; } = "";
}

/// <summary>The person's answer about an action whose outcome was uncertain (given through the app, never typed text).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AgentUncertainResolution { Happened, DidNotHappen }

public sealed class AgentUncertainDecision
{
    /// <summary>The action ("Click “Place order” on shop.example").</summary>
    public string Key { get; set; } = "";
    public AgentUncertainResolution Resolution { get; set; }
    public DateTimeOffset At { get; set; }
    /// <summary>Always "person": only the person resolves uncertainty (the model and the page cannot).</summary>
    public string By { get; set; } = "person";
    /// <summary>Spending released because the person said the purchase did not happen (0 otherwise).</summary>
    public decimal Released { get; set; }
}

/// <summary>A download the policy refused (it was cancelled: nothing of it was kept).</summary>
public sealed class AgentRefusedDownload
{
    public string Name { get; set; } = "";
    public string Reason { get; set; } = "";
}

/// <summary>How reliably one model behaved in this task (measured by AutoWeaver, not reported by the model).</summary>
public sealed class AgentModelReliability
{
    public string Model { get; set; } = "";
    public int Turns { get; set; }
    public int ToolCalls { get; set; }
    public int MalformedCalls { get; set; }
    public int InvalidTargets { get; set; }
    public int FailedActions { get; set; }
    public int TruncatedAnswers { get; set; }
    public int ProviderFailures { get; set; }
}

public sealed class AgentApprovalRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Action { get; set; } = "";
    public string Target { get; set; } = "";
    public string Website { get; set; } = "";
    public string Effect { get; set; } = "";
    public string Fields { get; set; } = "";
    public string Kind { get; set; } = "";
    public DateTimeOffset Asked { get; set; }
    /// <summary>pending, approved, approved-similar, denied, skipped, cancelled.</summary>
    public string Decision { get; set; } = "pending";
    /// <summary>
    /// Whether "Approve similar" would really grant similar actions (only then is it offered). False for purchases,
    /// uploads, submissions that may buy or cannot be undone (or on a page with prices), repeats of a consequential
    /// action, the one retry after "did not happen", actions on a website with an uncertain action, and actions with no
    /// website. Answering "Approve similar" when it is false counts as "Approve once".
    /// </summary>
    public bool AllowSimilar { get; set; }
    /// <summary>One sentence: exactly what approving covers ("this one order of 57.00 GBP at shop.example").</summary>
    public string Scope { get; set; } = "";
    /// <summary>When <see cref="AllowSimilar"/>: exactly what "Approve similar" grants for the rest of the task (the button's tooltip says this).</summary>
    public string SimilarScope { get; set; } = "";
    /// <summary>Unattended: the action is outside the task's expressly authorised permissions (the card says so).</summary>
    public bool OutOfScope { get; set; }
    /// <summary>The permission-matrix row that decided (docs/autonomy/PERMISSION-MATRIX.md).</summary>
    public string Row { get; set; } = "";
    public DateTimeOffset? Decided { get; set; }
}

/// <summary>A piece of evidence the agent cited for its result, and whether AutoWeaver could confirm it.</summary>
public sealed class AgentEvidence
{
    /// <summary>page_text, url, download.</summary>
    public string Kind { get; set; } = "";
    public string Value { get; set; } = "";
    public bool Verified { get; set; }
    public string Note { get; set; } = "";
    /// <summary>
    /// "proof" (verified after the last consequential action), "context" (real, but proves nothing about the result: shown
    /// only before that action, a price, number or date alone, or an echo of the agent's or the person's words), "not found"
    /// (AutoWeaver could not find it: it may be invented), or "mismatch" (a file that does not match its published checksum).
    /// </summary>
    public string Role { get; set; } = "";
}

/// <summary>A task: everything needed to show it, audit it and resume it, kept outside the model's context.</summary>
public sealed class AgentTask
{
    public const int CurrentSchema = 1;
    public int Schema { get; set; } = CurrentSchema;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Goal { get; set; } = "";
    public DateTimeOffset Created { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
    public AgentTaskStatus Status { get; set; } = AgentTaskStatus.Starting;
    public string StatusReason { get; set; } = "";
    public int SpecVersion { get; set; } = 1;
    public List<AgentInstruction> Instructions { get; set; } = new();
    public AgentPolicy Policy { get; set; } = new();
    public int PolicyVersion { get; set; } = 1;
    public List<string> PolicyHistory { get; set; } = new();
    public List<AgentGrant> Grants { get; set; } = new();
    public List<AgentPlanItem> Plan { get; set; } = new();
    /// <summary>Facts and learned constraints the agent chose to remember (working memory; bounded).</summary>
    public List<string> Facts { get; set; } = new();
    public List<AgentActionRecord> Actions { get; set; } = new();
    /// <summary>Actions counted against <see cref="AgentPolicy.MaxActions"/> over the whole task (0.20.5, see <see cref="AgentActionCount"/>):
    /// durable and monotonic, independent of the trimmed <see cref="Actions"/> log.</summary>
    public int ActionsCounted { get; set; }
    public List<AgentApprovalRecord> Approvals { get; set; } = new();
    public List<string> Artifacts { get; set; } = new();
    public List<AgentEvidence> Evidence { get; set; } = new();
    public string FinalSummary { get; set; } = "";
    public string Agent { get; set; } = "";
    public string Model { get; set; } = "";
    public string Engine { get; set; } = "studio";
    public int ModelCalls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal CostUsd { get; set; }
    /// <summary>Consequential actions whose outcome is unknown: never repeated without the person's decision.</summary>
    public List<string> UncertainActions { get; set; } = new();
    /// <summary>Consequential actions already carried out (action on website): repeating one always needs the person's approval.</summary>
    public List<string> ConsequentialDone { get; set; } = new();
    public string LastUrl { get; set; } = "";

    // ---- 0.19.0: reliability, recovery and files

    /// <summary>Tool calls with unreadable, truncated or missing arguments, or naming a tool that does not exist (nothing was executed).</summary>
    public int MalformedCalls { get; set; }
    /// <summary>Actions refused because the element was not in the latest observation or had changed since.</summary>
    public int InvalidTargets { get; set; }
    /// <summary>Browser actions that were attempted and did not work (the engine reported a failure).</summary>
    public int FailedActions { get; set; }
    /// <summary>Approvals asked + questions answered + takeovers by the person.</summary>
    public int Interventions { get; set; }
    /// <summary>The task continued from an earlier run (after a restart, a pause for a provider outage, or an interruption).</summary>
    public bool Resumed { get; set; }
    /// <summary>The model the task switched to when the primary model was unavailable ("" when no switch happened).</summary>
    public string FallbackModel { get; set; } = "";
    /// <summary>What the model said is still to do when it finished (and the plan steps that were not done).</summary>
    public List<string> Remaining { get; set; } = new();
    public List<AgentArtifact> Files { get; set; } = new();
    public List<AgentRefusedDownload> RefusedDownloads { get; set; } = new();
    /// <summary>Per-model counters (a task can use more than one model after a switch).</summary>
    public List<AgentModelReliability> Reliability { get; set; } = new();
    /// <summary>Answers cut off at the output limit (never executed) and provider failures, for the whole task.</summary>
    public int TruncatedAnswers { get; set; }
    public int ProviderFailures { get; set; }
    /// <summary>Times the working context was rebuilt because it was too long for the model.</summary>
    public int Compactions { get; set; }
    /// <summary>Browser recoveries (a new page re-opening <see cref="LastUrl"/> after the page stopped responding).</summary>
    public int BrowserRecoveries { get; set; }

    /// <summary>What this task has spent on purchases (orders placed or with an unknown outcome). A fact of the task, kept
    /// when the purchase permission is switched off and on again; <see cref="PurchasePolicy.Spent"/> mirrors it.</summary>
    public decimal Spent { get; set; }

    /// <summary>The person's decisions about actions whose outcome was uncertain (who, when, which action, which answer).</summary>
    public List<AgentUncertainDecision> UncertainDecisions { get; set; } = new();
    /// <summary>Actions the person said did not happen: each may be attempted ONE more time, and that attempt is always asked.</summary>
    public List<string> RetryAllowed { get; set; } = new();
    /// <summary>Actions whose one retry (after "did not happen") has been used.</summary>
    public List<string> RetryUsed { get; set; } = new();
    /// <summary>Consequential actions an executor reported as never pressed ("failed: not pressed: …"): allowed once per action; a second one is uncertain.</summary>
    public List<string> NotPressed { get; set; } = new();
    /// <summary>What the person put on hold by instruction ("don't submit yet"): refused until released (matrix N1).</summary>
    public AgentHolds Holds { get; set; }
    /// <summary>Every permission decision (bounded), for audit: action, kind, verdict, matrix row, reason.</summary>
    public List<AgentDecisionRecord> Decisions { get; set; } = new();

    // ---- typed completion verification (WS-B, Services/Agent/AgentVerification.cs)
    /// <summary>The completion contract that applies: the model's (set_completion_criteria) merged with what the goal states, or the derived one.</summary>
    public AgentCompletionContract? Completion { get; set; }
    /// <summary>The verification report at the end (deliverables met or not, with the recorded evidence), for the panel.</summary>
    public VerificationReport? Verification { get; set; }
    /// <summary>Orders AutoWeaver placed in this task (or with an unknown outcome), with the confirmation seen afterwards.</summary>
    public List<AgentPurchaseFact> Orders { get; set; } = new();
    /// <summary>The goal the person queued ("finish this, then …"). The runtime starts it in the same run once the first goal is
    /// VERIFIED as completed; otherwise the task ends and it stays here unstarted (nothing starts it later: the end message
    /// asks the person to type it again).</summary>
    public string NextGoal { get; set; } = "";
    /// <summary>Goals finished earlier in this task before a queued next goal started ("CompletedVerified: goal — summary"), oldest
    /// first. Only a goal AutoWeaver verified is recorded here: an unverified first goal ends the task with its own status.</summary>
    public List<string> CompletedGoals { get; set; } = new();
    /// <summary>Set (with the reason) when an APPROVED purchase or checkout step whose total or currency could not be read happened
    /// or may have happened: its spending cannot be counted, so no purchase is automatic for the rest of the task (matrix K16/K12).
    /// "" = automatic purchases as the policy allows.</summary>
    public string AutomaticPurchasesOff { get; set; } = "";
    /// <summary>Spending reserved per checkout (PERMISSION-MATRIX.md §3.5): counted once per checkout, kept until the person says it did not happen.</summary>
    public List<AgentCheckoutReservation> Checkouts { get; set; } = new();

    /// <summary>The identity of a consequential action: what was done, and on which website (host).</summary>
    public static string ActionKey(string action, string websiteOrUrl)
    {
        var host = Uri.TryCreate(websiteOrUrl, UriKind.Absolute, out var u) ? u.Host : websiteOrUrl;
        return $"{action} on {host}";
    }
}

/// <summary>
/// The spending reserved for one checkout on one merchant (PERMISSION-MATRIX.md §3.5). The page total is reserved (added to
/// <see cref="AgentTask.Spent"/>) by the first checkout step or purchase there that happened or may have happened; later
/// steps and the final order of the SAME checkout add only an increase of the total. Closing never releases anything: it
/// only means the next checkout step or order on that merchant is counted afresh. Only the person's "it did not happen"
/// for one of its actions releases the reservation.
/// </summary>
public sealed class AgentCheckoutReservation
{
    public string Site { get; set; } = "";
    public string Currency { get; set; } = "";
    /// <summary>What is counted against the cap for this checkout (the largest total seen at an action that happened).</summary>
    public decimal Amount { get; set; }
    /// <summary>The checkout steps and the order counted under it (action keys).</summary>
    public List<string> Keys { get; set; } = new();
    /// <summary>The page paths and the step labels of the checkout steps pressed under it (review M2: a step on a path already
    /// pressed, or a fifth distinct step label, is counted afresh).</summary>
    public List<string> Paths { get; set; } = new();
    /// <summary>The pages the steps were pressed on: "path#content" (content = a fingerprint of the page's heading, title and
    /// controls, without amounts): the same path with different content is progress (a single-path checkout), the same
    /// path with the same content is not (review M2b, round 3).</summary>
    public List<string> Pages { get; set; } = new();
    public List<string> Labels { get; set; } = new();
    public DateTimeOffset OpenedAt { get; set; }
    public bool Open { get; set; } = true;
    /// <summary>Why it closed: an order placed or uncertain, an order confirmation shown, an item added to the basket, released by the person.</summary>
    public string Closed { get; set; } = "";
}

/// <summary>The checkout reservations of a task (call under the runtime's lock, or on a task nothing else is using).</summary>
public static class AgentCheckouts
{
    public static AgentCheckoutReservation? OpenFor(AgentTask task, string site, string? currency) =>
        site.Length == 0 ? null : task.Checkouts.LastOrDefault(r => r.Open && r.Site == site && string.Equals(r.Currency, currency ?? "", StringComparison.OrdinalIgnoreCase));

    /// <summary>What is already reserved for the open checkout on this merchant in this currency (0 when none).</summary>
    public static decimal Reserved(AgentTask task, string site, string? currency) => OpenFor(task, site, currency)?.Amount ?? 0;

    /// <summary>
    /// An action of a checkout happened or may have happened: <paramref name="spend"/> (its share: the total minus what was
    /// already reserved) is added to the task's spending and to the reservation, which records the action. With
    /// <paramref name="close"/> (an order, an uncertain outcome) every open reservation on the merchant is closed afterwards.
    /// </summary>
    public static void Commit(AgentTask task, string site, string? currency, decimal spend, string key, bool close, string why, string path = "", string label = "", bool afresh = false, string content = "")
    {
        // Counted afresh (review M2: no progress through the checkout, or too many distinct steps): the open checkout is
        // closed first, and this action opens a new one with its full total.
        if (afresh && site.Length > 0) CloseOpen(task, site, "counted afresh: " + why);
        if (spend > 0)
        {
            task.Spent = Math.Max(task.Spent, task.Policy.Purchases?.Spent ?? 0) + spend;
            if (task.Policy.Purchases is { } buy) buy.Spent = task.Spent;
        }
        if (site.Length == 0) return;
        var open = OpenFor(task, site, currency);
        if (open == null && spend > 0) task.Checkouts.Add(open = new AgentCheckoutReservation { Site = site, Currency = currency ?? "", OpenedAt = DateTimeOffset.UtcNow });
        if (open != null)
        {
            open.Amount += spend;
            if (key.Length > 0 && !open.Keys.Contains(key)) open.Keys.Add(key);
            if (path.Length > 0 && !open.Paths.Contains(path)) open.Paths.Add(path);
            if (path.Length > 0 && !open.Pages.Contains(path + "#" + content)) open.Pages.Add(path + "#" + content);
            if (label.Length > 0 && !open.Labels.Contains(label)) open.Labels.Add(label);
        }
        if (close) CloseOpen(task, site, why);
    }

    /// <summary>Closes the open checkouts on a merchant: the next step or order there is counted afresh (nothing is released).</summary>
    public static void CloseOpen(AgentTask task, string site, string why)
    {
        foreach (var r in task.Checkouts.Where(r => r.Open && r.Site == site)) { r.Open = false; r.Closed = why; }
    }

    /// <summary>At most this many distinct step labels in one checkout; a further one is counted afresh (review M2).</summary>
    public const int MaxStepLabels = 4;

    /// <summary>
    /// Why a checkout step must be counted afresh rather than as part of the open checkout, or null (review M2): it is
    /// pressed on a page where an earlier step of this checkout was already pressed and the page still shows the same
    /// content (same path, same heading/title/controls: no progress through the checkout), or it would be the fifth distinct
    /// step label. The same path with different content is progress (single-path and SPA checkouts: review round 3).
    /// </summary>
    public static string? AfreshReason(AgentTask task, string site, string? currency, string path, string label, string content = "")
    {
        if (OpenFor(task, site, currency) is not { } open) return null;
        // Records written before the content fingerprint (Paths only): the same path is not progress (fail closed).
        var samePage = open.Pages.Count > 0 ? open.Pages.Contains(path + "#" + content) : open.Paths.Contains(path);
        if (path.Length > 0 && samePage) return $"a checkout step was already pressed on {path} with the page showing the same content (no progress through the checkout)";
        if (label.Length > 0 && !open.Labels.Contains(label) && open.Labels.Count >= MaxStepLabels) return $"more than {MaxStepLabels} different checkout steps";
        return null;
    }

    public static bool Contains(AgentTask task, string key) => key.Length > 0 && task.Checkouts.Any(r => r.Keys.Contains(key));

    /// <summary>The person said an action of a checkout did not happen: that checkout's whole reservation is released (returned) and closed.</summary>
    public static decimal Release(AgentTask task, string key)
    {
        decimal released = 0;
        foreach (var r in task.Checkouts.Where(r => r.Keys.Contains(key)))
        {
            released += r.Amount;
            r.Amount = 0; r.Open = false; r.Closed = "released: you said “" + key + "” did not happen";
        }
        return released;
    }
}

/// <summary>An event for the interaction layer (progress stream). Never contains private reasoning.</summary>
/// <summary>Criteria: the task's completion criteria changed (shown with the plan, never replacing it). Appended: kinds are stored as numbers.</summary>
public enum AgentEventKind { Status, Plan, Message, Activity, Approval, Usage, Error, Instruction, Criteria }
public sealed record AgentEvent(AgentEventKind Kind, string Text, string Detail = "");
