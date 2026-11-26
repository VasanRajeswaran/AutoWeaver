using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services.Agent;

// =====================================================================================================================
// Live instruction understanding (0.19.1, workstream C).
//
// The person types instructions while a task runs ("Only use UK websites.", "Don't submit yet.", "Change the budget to
// £80.", "Finish this task, then start another.", "Show me everything you've downloaded.", "Stop buying, but continue
// researching."). AgentInstructionParser turns ONE such typed instruction into deterministic effects:
//   * narrowing effects (allowed/blocked websites, holds, a lower budget) are applied at once, on a CLONE of the policy;
//   * widening effects (a higher budget, a different currency, switching to websites outside the current list) are only
//     PROPOSED: they need the person's explicit confirmation (a card), never applied from chat text alone;
//   * questions about the task ("what have you downloaded?") are answered from the task's own record, not by the model;
//   * a queued next goal is kept apart from the current task (it must not leak purchase intent into it);
//   * anything the parser does not recognise with certainty is "none": the text goes to the model as a plain
//     instruction, exactly as before 0.19.1.
//
// INPUT TRUST: Parse only ever receives the text the PERSON typed (or dictated) into the composer. Page text, model
// output, tool results and file contents are never passed to it, and none of its inputs carries page content:
// AgentTaskSnapshot holds only the task's own record (files saved, orders, plan, pending requests), and those facts are
// used only to FORMAT answers and to find requests made obsolete; they are never interpreted as instructions. The
// unit tests check this by reflection (no parameter or snapshot member can carry an observation or page text) and by
// planting instruction-like text in the facts.
// =====================================================================================================================

/// <summary>What one part of an instruction does.</summary>
public enum AgentInstructionKind
{
    /// <summary>Not recognised with certainty: a plain instruction for the model (no permission changes).</summary>
    None,
    /// <summary>Allowed websites narrowed (list or suffix such as .uk) or websites blocked.</summary>
    NarrowSites,
    /// <summary>Submissions, purchases, uploads or downloads put on hold (refused until the person lifts the hold).</summary>
    Hold,
    /// <summary>A hold the person placed earlier is lifted (back to the permissions set in the app; never more).</summary>
    ReleaseHold,
    /// <summary>A spending cap change: lower → applied; higher, new or in another currency → needs confirmation.</summary>
    BudgetChange,
    /// <summary>A question about the task, answered from the record (<see cref="AgentEffectItem.Answer"/>).</summary>
    Query,
    /// <summary>"Finish this, then …": a separate task to start after this one.</summary>
    QueueGoal,
    Stop, Pause, Resume, TakeOver, HandBack,
    /// <summary>"Cancel that", "don't do that": the waiting request(s) are withdrawn (an action already under way is NOT assumed cancelled).</summary>
    CancelPending
}

/// <summary>Kinds of consequential action the person can put on hold by typing. <see cref="LeaveSite"/>: opening any other
/// website than the current one ("don't leave this site", "no other sites for now"); same-site navigation continues.</summary>
[Flags]
public enum AgentHolds { None = 0, Submissions = 1, Purchases = 2, Uploads = 4, Downloads = 8, LeaveSite = 16 }

public enum AgentQueryKind { None, Downloads, Orders, Progress, Changes, Plan, Remaining, Permissions }

public enum AgentBudgetScope { Total, PerOrder }

/// <summary>A budget the person typed. <see cref="CurrencyAssumed"/>: no currency was written, the task's cap currency was used.</summary>
public sealed record AgentBudgetChange(decimal Amount, string Currency, AgentBudgetScope Scope, bool CurrencyAssumed);

/// <summary>One visible change ("Allowed websites": "any" → ".uk sites"), for the panel's "what changed" view.</summary>
public sealed record AgentScopeChange(string What, string Before, string After, bool Applied);

// ---------------------------------------------------------------------------------------------- facts (read-only)

/// <summary>
/// The task's own record, as far as instruction handling needs it. Built by the runtime (<see cref="From"/>) under its
/// lock. Contains no page text: names of saved files, plan titles and similar are only displayed in answers. (The fact
/// types are nested so nothing clashes with the verification facts; AgentPurchaseFact is not reused on purpose: it
/// carries the confirmation page's text, and no page text may reach the parser.)
/// </summary>
public sealed record AgentTaskSnapshot
{
    public sealed record FileFact(string Name, string Path, long Bytes, string Sha256 = "", string Url = "", string Integrity = "");
    /// <summary>An order of this task. Status: "placed" or "outcome unknown".</summary>
    public sealed record OrderFact(string Action, string Website, decimal? Amount, string Currency, string Status);
    /// <summary>A request waiting for the person. Kind is the <see cref="AgentActionKind"/> name ("Submit", "Purchase", …).</summary>
    public sealed record PendingFact(string Id, string Action, string Kind, string Website, decimal? Amount = null);
    public sealed record PlanFact(string Id, string Title, string Status);
    public sealed record RefusedFact(string Name, string Reason);

    public AgentTaskStatus Status { get; init; } = AgentTaskStatus.Running;
    /// <summary>The address of the page the agent is on (used only for "stay on this site").</summary>
    public string CurrentUrl { get; init; } = "";
    public IReadOnlyList<AgentTaskSnapshot.FileFact> Files { get; init; } = [];
    public IReadOnlyList<AgentTaskSnapshot.RefusedFact> RefusedDownloads { get; init; } = [];
    public IReadOnlyList<AgentTaskSnapshot.OrderFact> Orders { get; init; } = [];
    public decimal Spent { get; init; }
    public string SpentCurrency { get; init; } = "";
    public IReadOnlyList<AgentTaskSnapshot.PlanFact> Plan { get; init; } = [];
    public IReadOnlyList<string> Remaining { get; init; } = [];
    public IReadOnlyList<string> UncertainActions { get; init; } = [];
    public IReadOnlyList<string> CompletedActions { get; init; } = [];
    public IReadOnlyList<AgentTaskSnapshot.PendingFact> PendingApprovals { get; init; } = [];
    /// <summary>A consequential action being carried out right now ("" when none). It is never reported as cancelled.</summary>
    public string InFlightAction { get; init; } = "";
    public AgentActionKind? InFlightKind { get; init; }
    /// <summary>Holds already in force (placed by earlier instructions).</summary>
    public AgentHolds Holds { get; init; }
    /// <summary>What earlier instructions changed (summaries, oldest first) and policy history lines.</summary>
    public IReadOnlyList<string> Changes { get; init; } = [];
    public IReadOnlyList<string> QueuedGoals { get; init; } = [];

    public static AgentTaskSnapshot Empty { get; } = new();

    /// <summary>The snapshot of a task (call under the runtime's lock). Only the task record is read.</summary>
    public static AgentTaskSnapshot From(AgentTask task, AgentHolds holds = AgentHolds.None, string inFlightAction = "", AgentActionKind? inFlightKind = null,
        IEnumerable<string>? changes = null, IEnumerable<string>? queuedGoals = null)
    {
        var orders = task.Actions.Where(a => a.Class == "consequential" && a.Amount is > 0 && (a.Result.StartsWith("done", StringComparison.Ordinal) || a.Uncertain || a.Result.StartsWith("unknown", StringComparison.Ordinal)))
            .Select(a => new AgentTaskSnapshot.OrderFact(a.Key.Length > 0 ? a.Key : a.Summary, AgentPolicyEngine.Site(a.Url), a.Amount, a.Currency.Length > 0 ? a.Currency : task.Policy.Purchases?.Currency ?? "",
                a.Uncertain && task.UncertainActions.Contains(a.Key) ? "outcome unknown" : a.Uncertain ? "outcome unknown" : "placed")).ToList();
        return new AgentTaskSnapshot
        {
            Status = task.Status,
            CurrentUrl = task.LastUrl,
            Files = task.Files.Select(f => new AgentTaskSnapshot.FileFact(f.Name, f.Path, f.Bytes, f.Sha256, f.Url, f.Integrity)).ToList(),
            RefusedDownloads = task.RefusedDownloads.Select(r => new AgentTaskSnapshot.RefusedFact(r.Name, r.Reason)).ToList(),
            Orders = orders,
            Spent = Math.Max(task.Spent, task.Policy.Purchases?.Spent ?? 0),
            SpentCurrency = task.Policy.Purchases?.Currency ?? orders.Select(o => o.Currency).FirstOrDefault(c => c.Length > 0) ?? "",
            Plan = task.Plan.Select(p => new AgentTaskSnapshot.PlanFact(p.Id, p.Title, p.Status)).ToList(),
            Remaining = task.Remaining.ToList(),
            UncertainActions = task.UncertainActions.ToList(),
            CompletedActions = task.Actions.Where(a => a.Decision is "allowed" or "approved" or "approved-similar" && a.Result.StartsWith("done", StringComparison.Ordinal) && a.Class is not ("read" or "agent")).Select(a => a.Summary).ToList(),
            PendingApprovals = task.Approvals.Where(a => a.Decision == "pending").Select(a => new AgentTaskSnapshot.PendingFact(a.Id, a.Action + (a.Target.Length > 0 ? " " + a.Target : ""), a.Kind, a.Website)).ToList(),
            InFlightAction = inFlightAction,
            InFlightKind = inFlightKind,
            Holds = holds,
            Changes = (changes ?? task.PolicyHistory).ToList(),
            QueuedGoals = (queuedGoals ?? Enumerable.Empty<string>()).ToList()
        };
    }
}

// ---------------------------------------------------------------------------------------------- effects

/// <summary>One effect of an instruction (a compound instruction has several).</summary>
public sealed class AgentEffectItem
{
    public AgentInstructionKind Kind { get; init; }
    /// <summary>One plain sentence: exactly what changes (or that nothing did).</summary>
    public string Summary { get; init; } = "";
    /// <summary>Extra facts: work kept, requests withdrawn, an action already under way that was not cancelled.</summary>
    public string Detail { get; set; } = "";
    /// <summary>The part of the typed text this effect came from.</summary>
    public string Clause { get; init; } = "";
    /// <summary>Something changed now (a narrowing or a hold applied, a hold lifted, requests withdrawn).</summary>
    public bool Applied { get; init; }
    /// <summary>It would allow more than the current permissions: never applied without confirmation.</summary>
    public bool Widening { get; init; }
    public bool RequiresConfirmation { get; init; }
    /// <summary>The confirmation card's question ("Change the total budget to £80?").</summary>
    public string ConfirmationPrompt { get; init; } = "";
    public AgentHolds Holds { get; init; }
    /// <summary>The allowed websites after this effect (narrowing) or as proposed (widening); empty = unchanged/any.</summary>
    public IReadOnlyList<string> AllowedSites { get; init; } = [];
    public IReadOnlyList<string> BlockedSitesAdded { get; init; } = [];
    public AgentBudgetChange? Budget { get; init; }
    public AgentQueryKind Query { get; init; }
    /// <summary>The deterministic answer to a query, from the task's record.</summary>
    public string Answer { get; init; } = "";
    /// <summary>The queued goal's text ("" when the person did not say yet what the next task is).</summary>
    public string NextGoal { get; init; } = "";
    public IReadOnlyList<AgentScopeChange> Changes { get; init; } = [];
    /// <summary>The rule the model is told (enforced by AutoWeaver regardless); "" when the model is told nothing.</summary>
    public string ModelConstraint { get; init; } = "";
}

/// <summary>Everything one typed instruction does. Deterministic: the same text, policy and facts give the same effect.</summary>
public sealed class AgentInstructionEffect
{
    public string Text { get; init; } = "";
    public IReadOnlyList<AgentEffectItem> Effects { get; init; } = [];
    public IReadOnlyList<AgentInstructionKind> Kinds => Effects.Select(e => e.Kind).Distinct().ToList();
    /// <summary>True when nothing was recognised: the text is a plain instruction for the model (as before 0.19.1).</summary>
    public bool IsPlain => Effects.All(e => e.Kind == AgentInstructionKind.None);
    /// <summary>The policy with every NARROWING applied (a clone; the input is never changed). Null when the policy does not change now.</summary>
    public AgentPolicy? NewPolicy { get; init; }
    /// <summary>The policy if the person confirms the widening effects (built on <see cref="NewPolicy"/>). Null when nothing waits for confirmation.
    /// At confirmation time prefer <see cref="AgentInstructionParser.ApplyConfirmed"/> on the policy current at that moment.</summary>
    public AgentPolicy? ProposedPolicy { get; init; }
    public bool Widening => Effects.Any(e => e.Widening);
    public bool RequiresConfirmation => Effects.Any(e => e.RequiresConfirmation);
    public string ConfirmationPrompt => string.Join(" ", Effects.Where(e => e.RequiresConfirmation).Select(e => e.ConfirmationPrompt));
    /// <summary>The holds in force after this instruction (facts.Holds plus new holds minus lifted ones).</summary>
    public AgentHolds HoldsAfter { get; init; }
    /// <summary>Waiting approval requests this instruction makes obsolete: withdraw them (decision "cancelled"/"superseded").</summary>
    public IReadOnlyList<string> ObsoleteApprovalIds { get; init; } = [];
    /// <summary>Plan steps (pending or active) that a new hold stops: mark them held/blocked; done steps are never touched.</summary>
    public IReadOnlyList<string> HeldPlanItemIds { get; init; } = [];
    /// <summary>Set when a consequential action was under way and is affected: it was NOT cancelled and may have happened.</summary>
    public string InFlightNote { get; init; } = "";
    /// <summary>The queued goal, when there is one (see <see cref="AgentEffectItem.NextGoal"/>).</summary>
    public bool QueuesGoal => Effects.Any(e => e.Kind == AgentInstructionKind.QueueGoal);
    public string NextGoal => Effects.FirstOrDefault(e => e.Kind == AgentInstructionKind.QueueGoal)?.NextGoal ?? "";
    /// <summary>The answers to the queries in this instruction (from the record), joined.</summary>
    public string Answer => string.Join("\n\n", Effects.Where(e => e.Kind == AgentInstructionKind.Query).Select(e => e.Answer));
    public IReadOnlyList<string> SummaryLines => Effects.Select(e => e.Summary).ToList();
    /// <summary>One plain sentence per effect.</summary>
    public string Summary => string.Join(" ", SummaryLines);
    /// <summary>
    /// What to deliver to the model ("" = nothing): the person's text when it carries task content, plus the constraints
    /// now in force. Queries, controls and queued goals deliver nothing of their text (a queued goal must not be started).
    /// </summary>
    public string ModelMessage { get; init; } = "";
    /// <summary>The <see cref="AgentInstruction.Kind"/> to record: stop, pause, resume, takeover, handback (as before), progress (queries:
    /// not task-changing), queue (never read as purchase intent for the current task), cancel, constrain, or the 0.19.0 classification.</summary>
    public string SuggestedKind { get; init; } = "other";
}

// ---------------------------------------------------------------------------------------------- parser

public static class AgentInstructionParser
{
    private const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>
    /// The effects of one instruction TYPED BY THE PERSON. Never pass page text, model output or tool results here.
    /// Pure and deterministic; <paramref name="current"/> and <paramref name="facts"/> are not modified.
    /// </summary>
    public static AgentInstructionEffect Parse(string text, AgentPolicy current, AgentTaskSnapshot facts)
    {
        text = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        facts ??= AgentTaskSnapshot.Empty;
        var work = current.Clone();
        var items = new List<AgentEffectItem>();
        var holds = facts.Holds;
        var policyChanged = false;
        var proposed = new List<Func<AgentPolicy, AgentPolicy>>();
        var obsolete = new List<string>();
        var heldPlan = new List<string>();
        var inFlightAffected = false;
        AgentEffectItem? lastHold = null;

        if (text.Length == 0) return Finish(text, current, facts, [None("", "")], null, null, holds, [], [], "", null);

        // 1. Whole-text controls, with exactly the 0.19.0 meaning (anchored phrases: "stop", "pause", "go ahead", …).
        var legacy = AutonomousAgentRuntime.Classify(text);
        if (legacy is "stop" or "pause" or "resume")
        {
            var kind = legacy == "stop" ? AgentInstructionKind.Stop : legacy == "pause" ? AgentInstructionKind.Pause : AgentInstructionKind.Resume;
            var summary = kind switch
            {
                AgentInstructionKind.Stop => "The task stops: no further action will be started; completed work is kept.",
                AgentInstructionKind.Pause => "The task pauses before its next action.",
                _ => "The task resumes."
            };
            var item = new AgentEffectItem { Kind = kind, Summary = summary, Clause = text, Applied = true };
            if (kind is AgentInstructionKind.Stop or AgentInstructionKind.Pause && facts.InFlightAction.Length > 0) inFlightAffected = true;
            return Finish(text, current, facts, [item], null, null, holds, [], [], inFlightAffected ? InFlight(facts) : "", legacy);
        }

        foreach (var sentence in Sentences(text))
        {
            // 2. A queued next goal is a whole-sentence pattern ("Finish this task, then start another.").
            if (QueueGoal(sentence) is { } next)
            {
                var queuePos = facts.QueuedGoals.Count + 1;
                items.Add(new AgentEffectItem
                {
                    Kind = AgentInstructionKind.QueueGoal, Clause = sentence, Applied = true, NextGoal = next,
                    Summary = next.Length > 0
                        ? $"This task continues to the end; then a new task starts: “{next}”{(queuePos > 1 ? $" (number {queuePos} in the queue)" : "")}."
                        : "This task continues to the end; a new task can start after it once you say what it should do.",
                    ModelConstraint = "The person has queued a separate task for after this one. Do not start it now: finish the current task."
                });
                continue;
            }
            // Conditionals ("if it costs more than £80, don't buy it") are judgements for the model, never rule changes.
            if (Regex.IsMatch(sentence, @"^(if|unless|in case|whenever|as long as|provided)\b", I)) { items.Add(None(sentence, sentence)); continue; }

            foreach (var rawClause in Clauses(sentence))
            {
                var (clause, question) = Normalise(rawClause);
                if (clause.Length == 0) continue;

                // 3. Queries (questions or "show me …").
                if (Query(clause) is { } q && !Negative(clause))
                {
                    items.Add(new AgentEffectItem { Kind = AgentInstructionKind.Query, Query = q, Clause = rawClause, Answer = Answer(q, current, facts), Summary = QuerySummary(q) });
                    continue;
                }
                // A question that is not a polite request ("Should I change the budget?") changes nothing.
                if (question) { items.Add(None(rawClause, rawClause)); continue; }

                // 4. Budget.
                if (Budget(clause, work) is { } budget)
                {
                    var (item, apply, isWidening) = BudgetEffect(rawClause, budget, work, facts);
                    if (isWidening) proposed.Add(apply);
                    else if (item.Applied) { work = apply(work); policyChanged = true; obsolete.AddRange(facts.PendingApprovals.Where(p => p.Kind == nameof(AgentActionKind.Purchase) && p.Amount is { } a && a > budget.Amount && SameCurrency(work, budget)).Select(p => p.Id)); }
                    items.Add(item);
                    continue;
                }

                // 5. Lifting a hold ("go ahead and submit now").
                if (Release(clause) is { } released and not AgentHolds.None)
                {
                    var wasHeld = holds & released;
                    holds &= ~released;
                    var names = HoldNames(released);
                    items.Add(new AgentEffectItem
                    {
                        Kind = AgentInstructionKind.ReleaseHold, Holds = released, Clause = rawClause, Applied = wasHeld != AgentHolds.None,
                        Summary = wasHeld != AgentHolds.None
                            ? $"The hold on {HoldNames(wasHeld)} is lifted; each one is still checked against your permissions{(current.Mode == "unattended" ? "" : " (Ask First asks you)")}."
                            : $"{Cap(names)} were not on hold, so no permission changed; a waiting request is decided only with its buttons.",
                        Changes = wasHeld != AgentHolds.None ? [new AgentScopeChange("Holds", HoldList(holds | wasHeld), HoldList(holds), true)] : [],
                        ModelConstraint = wasHeld != AgentHolds.None ? $"The hold on {HoldNames(wasHeld)} is lifted (each one is still checked against the permissions)." : ""
                    });
                    continue;
                }

                // 6. Holds ("don't submit yet", "stop buying", "no more downloads").
                if (Hold(clause) is { } hold)
                {
                    var added = hold.Holds & ~holds;
                    holds |= hold.Holds;
                    var names = HoldNames(hold.Holds);
                    var until = hold.Temporary ? "until you say otherwise" : "for the rest of this task";
                    var summary = added == AgentHolds.None ? $"{Cap(names)} were already on hold; nothing changed." : $"{Cap(names)} are on hold {until}.";
                    var detail = new List<string>();
                    var kinds = HoldActionKinds(hold.Holds);
                    var withdrawn = facts.PendingApprovals.Where(p => kinds.Contains(p.Kind)).ToList();
                    if (withdrawn.Count > 0) { obsolete.AddRange(withdrawn.Select(p => p.Id)); detail.Add("Withdrawn: " + string.Join("; ", withdrawn.Select(p => $"“{p.Action}”")) + "."); }
                    var planIds = facts.Plan.Where(p => p.Status is "pending" or "active" && HoldPlanWords(hold.Holds).IsMatch(p.Title)).Select(p => p.Id).ToList();
                    heldPlan.AddRange(planIds);
                    if (hold.Holds.HasFlag(AgentHolds.Downloads) && facts.Files.Count > 0) detail.Add($"The {facts.Files.Count} file(s) already saved are kept.");
                    if (hold.Holds.HasFlag(AgentHolds.Purchases) && facts.Orders.Count > 0) detail.Add($"The {facts.Orders.Count} order(s) already placed are kept.");
                    if (facts.InFlightAction.Length > 0 && facts.InFlightKind is { } k && kinds.Contains(k.ToString())) inFlightAffected = true;
                    lastHold = new AgentEffectItem
                    {
                        Kind = AgentInstructionKind.Hold, Holds = hold.Holds, Clause = rawClause, Applied = added != AgentHolds.None, Summary = summary, Detail = string.Join(" ", detail),
                        Changes = added != AgentHolds.None ? [new AgentScopeChange("Holds", HoldList(holds & ~added), HoldList(holds), true)] : [],
                        ModelConstraint = HoldConstraint(hold.Holds)
                    };
                    items.Add(lastHold);
                    continue;
                }

                // 7. Websites ("only use UK websites", "only use shop-a.example", "not amazon").
                if (Sites(clause, facts) is { } spec)
                {
                    var (item, sitePolicy, propose, narrowObsolete) = SiteEffect(rawClause, spec, work, facts);
                    if (sitePolicy != null) { work = sitePolicy; policyChanged = true; if (facts.InFlightAction.Length > 0) inFlightAffected = true; }
                    if (propose != null) proposed.Add(propose);
                    obsolete.AddRange(narrowObsolete);
                    items.Add(item);
                    continue;
                }

                // 8. Cancelling what is waiting ("cancel that", "don't do that").
                if (CancelPending.IsMatch(clause))
                {
                    var pending = facts.PendingApprovals;
                    obsolete.AddRange(pending.Select(p => p.Id));
                    if (facts.InFlightAction.Length > 0) inFlightAffected = true;
                    items.Add(new AgentEffectItem
                    {
                        Kind = AgentInstructionKind.CancelPending, Clause = rawClause, Applied = pending.Count > 0,
                        Summary = pending.Count > 0
                            ? $"Withdrawn: {string.Join("; ", pending.Select(p => $"“{p.Action}”"))}; completed work is kept."
                            : facts.InFlightAction.Length > 0 ? "Nothing was waiting for your approval, so nothing was withdrawn; completed work is kept."
                            : "Nothing was waiting for your approval, so nothing was cancelled; completed work is kept.",
                        ModelConstraint = "The person cancelled the action that was waiting: do not attempt it again unless the person asks."
                    });
                    continue;
                }

                // 9. "…, but continue researching": no new rule; it qualifies the hold before it.
                if (Continuation(clause) is { } activity && lastHold != null)
                {
                    var i = items.IndexOf(lastHold);
                    var amended = new AgentEffectItem
                    {
                        Kind = lastHold.Kind, Holds = lastHold.Holds, Clause = lastHold.Clause + ", " + rawClause, Applied = lastHold.Applied, Detail = lastHold.Detail,
                        Summary = lastHold.Summary.TrimEnd('.') + $"; {activity} continues.", Changes = lastHold.Changes, ModelConstraint = lastHold.ModelConstraint
                    };
                    items[i] = amended; lastHold = amended;
                    continue;
                }

                items.Add(None(rawClause, rawClause));
            }
        }

        // 10. Nothing recognised: the 0.19.0 take-over / hand-back / progress phrases keep their meaning.
        if (items.All(e => e.Kind == AgentInstructionKind.None) && legacy is "takeover" or "handback" or "progress")
        {
            var item = legacy switch
            {
                "takeover" => new AgentEffectItem { Kind = AgentInstructionKind.TakeOver, Clause = text, Applied = true, Summary = "You have control of the browser; the agent waits until you hand it back." },
                "handback" => new AgentEffectItem { Kind = AgentInstructionKind.HandBack, Clause = text, Applied = true, Summary = "Control returns to the agent; it reads the page again before continuing." },
                _ => new AgentEffectItem { Kind = AgentInstructionKind.Query, Query = AgentQueryKind.Progress, Clause = text, Answer = Answer(AgentQueryKind.Progress, current, facts), Summary = QuerySummary(AgentQueryKind.Progress) }
            };
            return Finish(text, current, facts, [item], null, null, holds, [], [], "", legacy);
        }

        if (items.Count == 0) items.Add(None(text, text));
        // A plain instruction changes the task: as in 0.19.0, any waiting request is withdrawn and decided again.
        if (items.Any(e => e.Kind == AgentInstructionKind.None)) obsolete.AddRange(facts.PendingApprovals.Select(p => p.Id));

        var newPolicy = policyChanged ? work : null;
        AgentPolicy? proposal = null;
        if (proposed.Count > 0) { proposal = (newPolicy ?? current).Clone(); foreach (var f in proposed) proposal = f(proposal); }
        return Finish(text, current, facts, items, newPolicy, proposal, holds, obsolete, heldPlan, inFlightAffected ? InFlight(facts) : "", null);
    }

    /// <summary>
    /// Applies the WIDENING effects of a confirmed instruction to the policy in force when the person confirmed (a clone).
    /// Narrowing effects were applied already; nothing else changes. Call only from the confirmation card's button.
    /// </summary>
    public static AgentPolicy ApplyConfirmed(AgentPolicy currentAtConfirmation, AgentInstructionEffect effect)
    {
        var p = currentAtConfirmation.Clone();
        foreach (var e in effect.Effects.Where(e => e.RequiresConfirmation))
        {
            if (e.Kind == AgentInstructionKind.BudgetChange && e.Budget is { } b) p = SetBudget(p, b, widening: true);
            else if (e.Kind == AgentInstructionKind.NarrowSites && e.AllowedSites.Count > 0)
            {
                SetAllowedEntries(p, e.AllowedSites);
                p.BlockedSites = p.BlockedSites.Where(x => !effect.Effects.Any(o => o.BlockedSitesAdded.Contains(x) && o.Kind == AgentInstructionKind.NarrowSites && o.RequiresConfirmation)).ToList();
            }
        }
        return p;
    }

    /// <summary>
    /// Whether a website entry written by this parser matches a host: ".uk" (a suffix: any host ending in .uk),
    /// "amazon" (a name without a dot: any registrable domain whose first label is amazon: amazon.com, amazon.co.uk) or a
    /// registrable domain ("shop-a.example", compared as <see cref="AgentPolicyEngine.Site"/> does). For the permission
    /// engine, which must honour these entry forms in AllowedSites and BlockedSites.
    /// </summary>
    public static bool EntryMatches(string entry, string urlOrHost)
    {
        entry = (entry ?? "").Trim().ToLowerInvariant();
        var host = Uri.TryCreate(urlOrHost, UriKind.Absolute, out var u) ? u.Host : (urlOrHost ?? "");
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (entry.Length == 0 || host.Length == 0) return false;
        if (entry[0] == '.') return ("." + host).EndsWith(entry, StringComparison.Ordinal);
        var site = AgentPolicyEngine.Site(host);
        if (!entry.Contains('.')) return site.Split('.')[0] == entry;
        return AgentPolicyEngine.Site(entry) == site;
    }

    // ============================================================================================ text structure

    private static IEnumerable<string> Sentences(string text) =>
        // A new sentence starts with a capital letter ("U.K. websites" stays one sentence).
        Regex.Split(text, @"(?<=[.!?])\s+(?=[A-Z""“'(])|\n+|;\s*").Select(s => s.Trim()).Where(s => s.Trim('.', '!', '?', ' ').Length > 0);

    private const string CommandStart = @"(?:stop|don'?t|do not|dont|never|no more|no further|only|just|stick to|stay on|keep|continue|carry on|change|set|lower|raise|increase|reduce|show|list|tell me|max|maximum|hold|pause|go ahead|you can|you may|please|cancel|avoid|not|block|spend|limit|budget|what|which|how|where|but)\b";

    /// <summary>Clauses: split on "but", "however", "and also", semicolons, and on commas / "and" only before a new command
    /// (so "shop-a.example, shop-b.example and shop-c.example" stays one clause).</summary>
    private static IEnumerable<string> Clauses(string sentence)
    {
        var parts = Regex.Split(sentence, @"\s*,?\s*\b(?:but|however|although|though|while)\b\s*,?\s*|\s*,?\s*\band also\b\s*|\s*,\s*(?=" + CommandStart + @")|\s+and\s+(?=" + CommandStart + @")", I);
        return parts.Select(p => p.Trim().Trim(',').Trim()).Where(p => p.Length > 0);
    }

    private static readonly Regex Polite = new(@"^(?:please\s+)?(?:can|could|would|will)\s+you\s+(?:please\s+)?|^please\s+|^(?:i(?:'d| would) like you to|i want you to|i need you to)\s+", I);

    /// <summary>The clause without fillers, and whether it is a real question (a polite request "can you …?" is a command).</summary>
    private static (string Clause, bool Question) Normalise(string clause)
    {
        var c = clause.Trim();
        var question = c.EndsWith('?');
        c = c.TrimEnd('.', '!', '?', ' ');
        c = Regex.Replace(c, @"^(?:(?:ok(?:ay)?|right|also|and|so|now|oh|actually|hey|hi|then|well|alright|all right)\b[,\s]*)+", "", I);
        var polite = Polite.Match(c);
        if (polite.Success) { c = c[polite.Length..]; question = false; }
        c = Regex.Replace(c, @"[,\s]*\b(?:please|thanks|thank you|cheers)\s*$", "", I).Trim();
        if (!question && Regex.IsMatch(c, @"^(?:should|shall|do(?!\s+not\b)|does|did|is|are|was|were|would it|what if|why|have you|has|had|am i|isn'?t|aren'?t)\b", I)) question = true;
        return (c, question);
    }

    private static bool Negative(string clause) => Regex.IsMatch(clause, @"^(?:don'?t|do not|dont|never|no need to)\b", I);

    private static AgentEffectItem None(string clause, string text) => new()
    {
        Kind = AgentInstructionKind.None, Clause = clause,
        Summary = "Passed to the agent as an instruction; no permission changed."
    };

    // ============================================================================================ queries

    private static readonly Regex QueryCue = new(@"^(?:show|list|tell|give|display|let me see|i(?:'d| would) like to see|i want to see|(?:can|could|may) i (?:see|have|get)|what|which|how|where|any|anything|see)\b", I);

    private static AgentQueryKind? Query(string c)
    {
        var cue = QueryCue.IsMatch(c) || Regex.IsMatch(c, @"^(?:have you|did you|has anything|have i)\b", I);
        if (!cue) return null;
        if (Regex.IsMatch(c, @"\bhow (?:do|can|to|should)\b", I)) return null;
        if (Regex.IsMatch(c, @"\b(?:what|which|show|list|tell|give|display|see|any)\b.*\b(?:changed|changes|did (?:that|this|it|my (?:last )?instruction) change|you change)\b", I)) return AgentQueryKind.Changes;
        if (Regex.IsMatch(c, @"\b(?:download(?:s|ed)?|saved|files?)\b", I) && !Regex.IsMatch(c, @"\b(?:on|from) (?:the|this) (?:page|site|website)\b", I)) return AgentQueryKind.Downloads;
        if (Regex.IsMatch(c, @"\b(?:orders|ordered|bought|purchased|purchases|spent|spend so far|spending so far|my order|the order(?: status)?|what you (?:paid|spent)|you (?:order|buy|purchase|pay for))\b", I) && !Regex.IsMatch(c, @"\border (?:page|form|button|history on)\b", I)) return AgentQueryKind.Orders;
        if (Regex.IsMatch(c, @"\b(?:left|remaining|remains|still (?:to do|need to|have to)|to go)\b", I)) return AgentQueryKind.Remaining;
        if (Regex.IsMatch(c, @"\b(?:plan|next steps?|what(?:'s| is) next|going to do|planning to do)\b", I)) return AgentQueryKind.Plan;
        if (Regex.IsMatch(c, @"\b(?:allowed|permitted|permissions?|limits|budget is|rules)\b", I)) return AgentQueryKind.Permissions;
        if (Regex.IsMatch(c, @"\b(?:progress|status|how far|how(?:'s| is) it going|getting on|what have you done|what did you do|done so far)\b", I)) return AgentQueryKind.Progress;
        return null;
    }

    private static string QuerySummary(AgentQueryKind q) => q switch
    {
        AgentQueryKind.Downloads => "Answered from the task record: the files downloaded; nothing changed.",
        AgentQueryKind.Orders => "Answered from the task record: the orders and spending; nothing changed.",
        AgentQueryKind.Changes => "Answered from the task record: what your instructions changed; nothing changed.",
        AgentQueryKind.Plan => "Answered from the task record: the current plan; nothing changed.",
        AgentQueryKind.Remaining => "Answered from the task record: what remains; nothing changed.",
        AgentQueryKind.Permissions => "Answered from the task record: the permissions in force; nothing changed.",
        _ => "Answered from the task record: progress so far; nothing changed."
    };

    /// <summary>The answer to a query, formatted from the record only (no model call, nothing invented).</summary>
    public static string Answer(AgentQueryKind q, AgentPolicy policy, AgentTaskSnapshot f)
    {
        var sb = new StringBuilder();
        switch (q)
        {
            case AgentQueryKind.Downloads:
                if (f.Files.Count == 0) sb.Append("Nothing has been downloaded in this task yet.");
                else
                {
                    sb.Append($"Downloaded {f.Files.Count} file{(f.Files.Count == 1 ? "" : "s")}:");
                    var n = 0;
                    foreach (var file in f.Files)
                        sb.Append($"\n{++n}. {file.Name} ({Bytes(file.Bytes)}), saved to {file.Path}{(file.Sha256.Length > 0 ? $"; SHA-256 {file.Sha256[..Math.Min(12, file.Sha256.Length)]}…" : "")}{(file.Integrity.Length > 0 ? "; " + file.Integrity : "")}{(file.Url.Length > 0 ? $"; from {file.Url}" : "")}");
                }
                if (f.RefusedDownloads.Count > 0) sb.Append($"\n{f.RefusedDownloads.Count} download{(f.RefusedDownloads.Count == 1 ? " was" : "s were")} refused and not kept: " + string.Join("; ", f.RefusedDownloads.Select(r => $"{r.Name} ({r.Reason})")) + ".");
                break;
            case AgentQueryKind.Orders:
                if (f.Orders.Count == 0) sb.Append("No orders have been placed in this task.");
                else
                {
                    sb.Append($"Orders in this task ({f.Orders.Count}):");
                    var n = 0;
                    foreach (var o in f.Orders)
                        sb.Append($"\n{++n}. {o.Action}{(o.Website.Length > 0 && !o.Action.Contains(o.Website, StringComparison.OrdinalIgnoreCase) ? " at " + o.Website : "")}: {(o.Amount is { } a ? Money(a, o.Currency) : "amount not known")}, {(o.Status == "placed" ? "placed" : "outcome unknown (your decision is needed)")}.");
                }
                if (f.Spent > 0 || f.Orders.Count > 0) sb.Append($"\nSpent so far: {Money(f.Spent, f.SpentCurrency.Length > 0 ? f.SpentCurrency : policy.Purchases?.Currency ?? "")}" + (policy.Purchases is { MaxTotal: > 0 } p ? $" of the {Money(p.MaxTotal, p.Currency)} budget." : "."));
                break;
            case AgentQueryKind.Changes:
                if (f.Changes.Count == 0) sb.Append("No instruction has changed this task's permissions or plan yet.");
                else { sb.Append("Changes made during this task (oldest first):"); foreach (var c in f.Changes) sb.Append("\n• " + c); }
                if (f.Holds != AgentHolds.None) sb.Append($"\nOn hold now: {HoldNames(f.Holds)}.");
                break;
            case AgentQueryKind.Plan:
                if (f.Plan.Count == 0) sb.Append("No plan has been written yet.");
                else
                {
                    sb.Append($"Plan ({f.Plan.Count(p => p.Status == "done")} of {f.Plan.Count} steps done):");
                    var n = 0;
                    foreach (var p in f.Plan) sb.Append($"\n{++n}. {p.Title}{PlanStatus(p.Status)}");
                }
                break;
            case AgentQueryKind.Remaining:
                var open = f.Plan.Where(p => p.Status is not ("done" or "skipped")).ToList();
                if (open.Count == 0 && f.Remaining.Count == 0) sb.Append(f.Plan.Count == 0 ? "No plan has been written yet, so nothing is listed as remaining." : "Nothing remains in the plan.");
                else
                {
                    if (open.Count > 0) sb.Append("Still to do: " + string.Join("; ", open.Select(p => p.Title + PlanStatus(p.Status))) + ".");
                    if (f.Remaining.Count > 0) sb.Append((sb.Length > 0 ? " " : "") + "Reported as still to do: " + string.Join("; ", f.Remaining) + ".");
                }
                if (f.UncertainActions.Count > 0) sb.Append(" Waiting for your decision (outcome uncertain): " + string.Join("; ", f.UncertainActions) + ".");
                break;
            case AgentQueryKind.Permissions:
                sb.Append("Permissions in force: " + policy.Summary() + ".");
                if (f.Holds != AgentHolds.None) sb.Append($" On hold by your instruction: {HoldNames(f.Holds)}.");
                if (policy.BlockedSites.Count > 0) sb.Append(" Blocked websites: " + string.Join(", ", policy.BlockedSites) + ".");
                break;
            default:
                sb.Append($"Status: {AgentStatuses.Describe(f.Status)}. {f.CompletedActions.Count} action(s) carried out");
                if (f.CompletedActions.Count > 0) sb.Append("; latest: " + string.Join("; ", f.CompletedActions.TakeLast(3)));
                sb.Append('.');
                if (f.Plan.Count > 0)
                {
                    var rest = f.Plan.Where(p => p.Status is not ("done" or "skipped")).ToList();
                    sb.Append($" Plan: {f.Plan.Count(p => p.Status == "done")} of {f.Plan.Count} step(s) done" + (rest.Count == 0 ? "; nothing remains." : "; remaining: " + string.Join("; ", rest.Select(p => p.Title + PlanStatus(p.Status))) + "."));
                }
                else sb.Append(" No plan has been written yet.");
                if (f.Files.Count > 0) sb.Append($" Downloaded {f.Files.Count} file(s).");
                if (f.Orders.Count > 0) sb.Append($" {f.Orders.Count} order(s).");
                if (f.UncertainActions.Count > 0) sb.Append(" Uncertain: " + string.Join("; ", f.UncertainActions) + ".");
                if (f.Holds != AgentHolds.None) sb.Append($" On hold: {HoldNames(f.Holds)}.");
                break;
        }
        return sb.ToString();
    }

    private static string PlanStatus(string s) => s switch { "done" => " (done)", "active" => " (in progress)", "blocked" => " (blocked)", "skipped" => " (skipped)", _ => "" };

    private static string Bytes(long b) => b < 1024 ? $"{b} bytes" : b < 1024 * 1024 ? (b / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB" : (b / 1048576.0).ToString("0.#", CultureInfo.InvariantCulture) + " MB";

    // ============================================================================================ budget

    private const string Num = @"\d{1,3}(?:,\d{3})+(?:\.\d{1,2})?|\d+(?:\.\d{1,2})?";
    private static readonly Regex AmountRx = new(
        @"(?<pre>£|\$|€|\b(?:gbp|usd|eur)\b)\s*(?<num>" + Num + @")\s*(?<k>k\b|thousand\b|grand\b)?" +
        @"|(?<!\w)(?<num2>" + Num + @")\s*(?<k2>k\b|thousand\b|grand\b)?\s*(?<post>gbp|usd|eur|pounds?|quid|sterling|dollars?|bucks|euros?)\b" +
        @"|(?<![\w£$€.,])(?<num3>" + Num + @")\s*(?<k3>k\b|thousand\b|grand\b)?(?![\w%.])", I);

    private static readonly Regex BudgetWords = new(@"\b(?:budget|spend(?:ing)?|cap|max(?:imum)?|at most|no more than|not more than|up to|pay more than|go over|going over|exceed|limit|price limit|keep (?:it|everything|the total|the cost|spending) (?:under|below))\b", I);

    private static AgentBudgetChange? Budget(string c, AgentPolicy p)
    {
        if (!BudgetWords.IsMatch(c)) return null;
        if (Regex.IsMatch(c, @"\b(?:don'?t|do not|never|no need to)\s+(?:change|raise|increase|lower|reduce|touch|alter|update|set|cut|drop|worry)\b", I)) return null;
        // A purchase-count or time limit ("max 2 items", "limit to 10 minutes") is not money.
        var m = AmountRx.Matches(c).FirstOrDefault(x => x.Groups["pre"].Success || x.Groups["post"].Success);
        string? currency = null; decimal amount; bool k;
        if (m != null)
        {
            var num = m.Groups["num"].Success ? m.Groups["num"].Value : m.Groups["num2"].Value;
            k = m.Groups["k"].Success || m.Groups["k2"].Success;
            if (!decimal.TryParse(num.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out amount)) return null;
            currency = Currency(m.Groups["pre"].Success ? m.Groups["pre"].Value : m.Groups["post"].Value);
        }
        else
        {
            // A bare number counts only next to the word "budget" or "spend", and only when the task has a cap currency.
            if (!Regex.IsMatch(c, @"\b(?:budget|spend(?:ing)?)\b", I) || Regex.IsMatch(c, @"\b(?:items?|minutes?|mins?|hours?|actions?|steps?|pages?|results?|files?|products?|orders?\s+(?:max|at most))\b(?!\s*(?:each|per))", I) && !Regex.IsMatch(c, @"\bper (?:item|order)\b", I)) return null;
            var bare = AmountRx.Matches(c).FirstOrDefault(x => x.Groups["num3"].Success);
            if (bare == null || p.Purchases == null) return null;
            if (!decimal.TryParse(bare.Groups["num3"].Value.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out amount)) return null;
            k = bare.Groups["k3"].Success;
        }
        if (k) amount *= 1000m;
        if (amount <= 0 || amount > 10_000_000m) return null;
        var assumed = currency == null;
        if (currency == null) { if (p.Purchases == null) return null; currency = p.Purchases.Currency.ToUpperInvariant(); }
        var perOrder = Regex.IsMatch(c, @"\b(?:per|each|a|every)\s+(?:item|order|purchase|product|thing|piece|transaction|basket|one)\b|\bapiece\b|\beach\b", I)
            && !Regex.IsMatch(c, @"\b(?:in total|total|overall|altogether|all together|in all)\b", I);
        return new AgentBudgetChange(amount, currency, perOrder ? AgentBudgetScope.PerOrder : AgentBudgetScope.Total, assumed);
    }

    private static string? Currency(string s) => s.Trim().ToLowerInvariant() switch
    {
        "£" or "gbp" or "pound" or "pounds" or "quid" or "sterling" => "GBP",
        "$" or "usd" or "dollar" or "dollars" or "bucks" => "USD",
        "€" or "eur" or "euro" or "euros" => "EUR",
        _ => null
    };

    private static bool SameCurrency(AgentPolicy p, AgentBudgetChange b) => p.Purchases is { } buy && string.Equals(buy.Currency, b.Currency, StringComparison.OrdinalIgnoreCase);

    /// <summary>Formats money the British way: £80, £80.50, $1,200, €50; other currencies as "80 CHF".</summary>
    public static string Money(decimal amount, string currency)
    {
        var n = amount == decimal.Truncate(amount) ? amount.ToString("#,0", CultureInfo.InvariantCulture) : amount.ToString("#,0.00", CultureInfo.InvariantCulture);
        return (currency ?? "").ToUpperInvariant() switch { "GBP" => "£" + n, "USD" => "$" + n, "EUR" => "€" + n, "" => n, var other => n + " " + other };
    }

    private static (AgentEffectItem Item, Func<AgentPolicy, AgentPolicy> Apply, bool Widening) BudgetEffect(string clause, AgentBudgetChange b, AgentPolicy p, AgentTaskSnapshot f)
    {
        var scopeWords = b.Scope == AgentBudgetScope.Total ? "total" : "per order";
        var label = b.Scope == AgentBudgetScope.Total ? "Total budget" : "Per-order limit";
        var newText = Money(b.Amount, b.Currency);
        Func<AgentPolicy, AgentPolicy> narrow = x => SetBudget(x, b, widening: false);
        Func<AgentPolicy, AgentPolicy> widen = x => SetBudget(x, b, widening: true);
        var constraint = $"Budget: at most {newText} {(b.Scope == AgentBudgetScope.Total ? "in total" : "per order")}.";
        if (p.Purchases is not { } buy)
        {
            // No spending authority exists: nothing becomes automatic; the figure guides the agent's choices.
            return (new AgentEffectItem
            {
                Kind = AgentInstructionKind.BudgetChange, Budget = b, Clause = clause, Applied = false,
                // Mode-correct (0.19.1 pre-release): in Unattended such a purchase is outside the task's permissions, not asked.
                Summary = p.Mode == "unattended"
                    ? $"Budget of {newText} {scopeWords} noted for the agent; purchases are not automatic in this task, so each one is outside its permissions ({(p.WhenOutOfScope == "stop" ? "the task stops there" : "the task pauses there for you")})."
                    : $"Budget of {newText} {scopeWords} noted for the agent; purchases are not automatic in this task, so each one is still asked.",
                ModelConstraint = constraint
            }, x => x, false);
        }
        var sameCurrency = string.Equals(buy.Currency, b.Currency, StringComparison.OrdinalIgnoreCase);
        decimal? old = b.Scope == AgentBudgetScope.Total ? (buy.MaxTotal > 0 ? buy.MaxTotal : null) : (buy.MaxPerOrder > 0 ? buy.MaxPerOrder : buy.MaxTotal > 0 ? buy.MaxTotal : null);
        var oldText = old is { } o ? Money(o, buy.Currency) : "no limit";
        if (!sameCurrency)
        {
            return (new AgentEffectItem
            {
                Kind = AgentInstructionKind.BudgetChange, Budget = b, Clause = clause, Widening = true, RequiresConfirmation = true,
                Summary = $"Budget change to {newText} {scopeWords} (currency {buy.Currency.ToUpperInvariant()} → {b.Currency}) needs your confirmation.",
                ConfirmationPrompt = $"Change the {(b.Scope == AgentBudgetScope.Total ? "total budget" : "per-order limit")} to {newText} (from {oldText}, a different currency)?",
                Changes = [new AgentScopeChange(label, oldText, newText, false)],
                ModelConstraint = $"A budget change to {newText} is waiting for the person's confirmation; until then the current budget ({oldText}) applies."
            }, widen, true);
        }
        if (old is { } before && b.Amount == before)
            return (new AgentEffectItem { Kind = AgentInstructionKind.BudgetChange, Budget = b, Clause = clause, Summary = $"{label} is already {newText}; nothing changed.", ModelConstraint = constraint }, x => x, false);
        if (old is { } cap && b.Amount < cap)
        {
            var detail = b.Scope == AgentBudgetScope.Total && f.Spent > 0 && f.Spent >= b.Amount ? $"{Money(f.Spent, buy.Currency)} is already spent, so no further purchase fits this budget." : "";
            return (new AgentEffectItem
            {
                Kind = AgentInstructionKind.BudgetChange, Budget = b, Clause = clause, Applied = true, Detail = detail,
                Summary = $"{label} lowered to {newText} (was {oldText}){(b.CurrencyAssumed ? $" (currency: {b.Currency}, as set for this task)" : "")}.",
                Changes = [new AgentScopeChange(label, oldText, newText, true)],
                ModelConstraint = constraint
            }, narrow, false);
        }
        if (old == null && b.Scope == AgentBudgetScope.Total || old == null && b.Scope == AgentBudgetScope.PerOrder)
        {
            // No cap of this kind existed (0 = unlimited within the purchase permission): any cap narrows.
            return (new AgentEffectItem
            {
                Kind = AgentInstructionKind.BudgetChange, Budget = b, Clause = clause, Applied = true,
                Summary = $"{label} set to {newText} (was: no limit).", Changes = [new AgentScopeChange(label, "no limit", newText, true)], ModelConstraint = constraint
            }, narrow, false);
        }
        return (new AgentEffectItem
        {
            Kind = AgentInstructionKind.BudgetChange, Budget = b, Clause = clause, Widening = true, RequiresConfirmation = true,
            Summary = $"Budget change to {newText} {scopeWords} needs your confirmation.",
            ConfirmationPrompt = $"Change the {(b.Scope == AgentBudgetScope.Total ? "total budget" : "per-order limit")} to {newText} (from {oldText})?",
            Changes = [new AgentScopeChange(label, oldText, newText, false)],
            ModelConstraint = $"A budget change to {newText} is waiting for the person's confirmation; until then the current budget ({oldText}) applies."
        }, widen, true);
    }

    private static AgentPolicy SetBudget(AgentPolicy src, AgentBudgetChange b, bool widening)
    {
        var p = src.Clone();
        if (p.Purchases is not { } buy) return p;
        var currencyChange = !string.Equals(buy.Currency, b.Currency, StringComparison.OrdinalIgnoreCase);
        if (currencyChange)
        {
            if (!widening) return p;
            // The other cap was in the old currency and cannot be converted: it becomes the same figure (never unlimited).
            buy.Currency = b.Currency;
            buy.MaxTotal = b.Amount; buy.MaxPerOrder = b.Scope == AgentBudgetScope.PerOrder ? b.Amount : 0;
            return p;
        }
        if (b.Scope == AgentBudgetScope.Total)
        {
            buy.MaxTotal = b.Amount;
            if (buy.MaxPerOrder > buy.MaxTotal) buy.MaxPerOrder = buy.MaxTotal;
        }
        else
        {
            buy.MaxPerOrder = buy.MaxTotal > 0 ? Math.Min(b.Amount, buy.MaxTotal) : b.Amount;
        }
        return p;
    }

    // ============================================================================================ holds

    private const string SubmitV = @"submit(?:ting)?|send(?:ing)?|sign(?:ing)? up|register(?:ing)?|press(?:ing)? submit|click(?:ing)? submit";
    private const string BuyV = @"buy(?:ing)?|purchas(?:e|ing)|order(?:ing)?|check(?:ing)?\s?out|pay(?:ing)?|book(?:ing)?|place(?:\s+(?:the|an|any))?\s+orders?|placing(?:\s+(?:the|an|any))?\s+orders?|shopping|spend(?:ing)?(?:\s+(?:any|more))?\s+money";
    private const string UploadV = @"upload(?:ing)?";
    private const string DownloadV = @"download(?:ing)?|sav(?:e|ing) (?:any )?(?:more )?files";
    private const string HoldNoun = @"submissions?|purchases?|orders?|buying|uploads?|downloads?|payments?|bookings?|checkouts?";
    private const string GenericObject = @"(?:it|this|that|them|anything(?:\s+(?:else|more))?|everything|any(?:thing)?|any\s+more|anymore|more|again|something|stuff|things|items?|the\s+form|forms?|the\s+forms|any\s+forms?|the\s+order|any\s+orders?|orders?|the\s+application|the\s+request|the\s+basket|the\s+cart|the\s+email|the\s+message|emails?|messages?|files?|the\s+files?|any\s+files?|any\s+more\s+files)";
    private const string Temporal = @"(?:yet|just\s+yet|for\s+now|right\s+now|now|at\s+the\s+moment|for\s+the\s+moment|today|anymore|any\s+more|again|until\b.*|till\b.*|before\b.*|without\b.*|unless\b.*)";

    private static readonly Regex DoubleNegative = new(@"\b(?:don'?t|do not|dont|never|no need to|not)\s+(?:stop|pause|halt|quit|hold off|freeze|suspend|cease)\b", I);

    private sealed record HoldMatch(AgentHolds Holds, bool Temporary);

    private static HoldMatch? Hold(string c)
    {
        if (DoubleNegative.IsMatch(c)) return null;
        // "don't buy more than 2", "don't pay over £50": limits, not holds.
        if (Regex.IsMatch(c, @"\b(?:more|less|over|above|under|below|at most|up to)\s+(?:than\s+)?(?:£|\$|€|\d)", I)) return null;
        var neg = @"(?:don'?t|do not|dont|never|can'?t|cannot|can not|may not|must not|mustn'?t|should(?:n'?t| not)|shall not|not allowed to|you are not to|no need to)";
        var holds = AgentHolds.None; var temporary = false;
        foreach (var (verb, flag) in new[] { (SubmitV, AgentHolds.Submissions), (BuyV, AgentHolds.Purchases), (UploadV, AgentHolds.Uploads), (DownloadV, AgentHolds.Downloads) })
        {
            // A: "don't submit yet", "do not buy anything", "you can't upload files now".
            var a = Regex.Match(c, @"(?:^|\b(?:you|i said|and|so|please)\s+)" + neg + @"\s+(?:(?:go\s+ahead\s+and|actually|yet)\s+)?(?:" + verb + @")\b(?:\s+" + GenericObject + @")?(?:\s+" + Temporal + @")?\s*$", I);
            // B: "stop buying", "hold off on submitting", "no more downloads", "pause purchases", "no purchases".
            var b = Regex.Match(c, @"(?:^|\b(?:and|so|please|now)\s+)(?:stop|quit|cease|halt|pause|freeze|suspend|hold\s+off(?:\s+on)?|hold|no\s+more|no\s+further|no|not\s+any\s+more|without\s+any)\s+(?:all\s+|any\s+|the\s+|further\s+)?(?:" + verb + "|" + HoldNounFor(flag) + @")\b(?:\s+" + GenericObject + @")?(?:\s+" + Temporal + @")?\s*$", I);
            // C: "put purchases on hold", "purchases are off", "nothing more should be bought", "wait before submitting".
            var cMatch = Regex.Match(c, @"^(?:put|keep)\s+(?:all\s+|the\s+)?(?:" + HoldNounFor(flag) + @")\s+on\s+hold\b|^(?:" + HoldNounFor(flag) + @")\s+(?:are|is)\s+(?:now\s+)?(?:on\s+hold|paused|off|not\s+allowed|forbidden|stopped)\b|^(?:wait|hold\s+on)\s+(?:before|with)\s+(?:" + verb + @")\b|^nothing\s+(?:more\s+|else\s+)?(?:should\s+be|is\s+to\s+be|to\s+be|may\s+be|can\s+be)?\s*(?:" + Participle(flag) + @")\b", I);
            if (!a.Success && !b.Success && !cMatch.Success) continue;
            // The bare "order"/"book" nouns are too ambiguous ("no order by price", "no book reviews") unless whole.
            var hit = a.Success ? a : b.Success ? b : cMatch;
            holds |= flag;
            if (Regex.IsMatch(hit.Value, @"\b(?:yet|for now|right now|at the moment|for the moment|until|till|before|unless|wait|hold on|today)\b", I)) temporary = true;
        }
        if (LeaveSiteHold(c) is { } leaveTemporary) { holds |= AgentHolds.LeaveSite; temporary |= leaveTemporary; }
        return holds == AgentHolds.None ? null : new HoldMatch(holds, temporary);
    }

    // ---- leaving the website (task state, not policy: named websites in "only use shop.example" stay a site-scope change)
    private const string ThisSite = @"(?:this|the\s+current|the\s+same|this\s+same|the|our)\s+(?:web\s?site|site|shop|store|domain)";
    private const string OtherSites = @"(?:other|another|any\s+other|different|any\s+different|external|outside|third[-\s]party)\s+(?:web\s?sites?|sites?|shops?|stores?|domains?)";
    private const string LeaveLead = @"^(?:(?:please|and|so|i\s+said|now|just|you|for\s+now)\s+)*";
    private const string LeaveNeg = @"(?:don'?t|do not|dont|never|can'?t|cannot|can not|may not|must not|mustn'?t|should(?:n'?t| not)|shall not|not allowed to|you are not to)";

    /// <summary>
    /// A hold on leaving the current website: "don't leave this site", "stay on this site", "stick to this site",
    /// "don't go to other websites", "no other sites for now", "other sites are off limits". Null when not one; true when
    /// temporary ("for now", "yet", "until …"). "Leave a review on this site" is not one (the object must be the site).
    /// </summary>
    private static bool? LeaveSiteHold(string c)
    {
        var tail = @"(?:\s+" + Temporal + @")?\s*$";
        var m = Regex.Match(c, LeaveLead + LeaveNeg + @"\s+(?:leave|exit|navigate\s+away\s+from|go\s+off|move\s+off|wander\s+off)\s+" + ThisSite + tail, I);
        if (!m.Success) m = Regex.Match(c, LeaveLead + @"(?:stay|remain|keep)\s+(?:on|at|within|in|to)\s+" + ThisSite + @"(?:\s+only)?" + tail, I);
        if (!m.Success) m = Regex.Match(c, LeaveLead + @"(?:stick|keep)\s+to\s+" + ThisSite + @"(?:\s+only)?" + tail, I);
        if (!m.Success) m = Regex.Match(c, LeaveLead + LeaveNeg + @"\s+(?:go\s+(?:to|on|onto)|visit|open|use|browse|navigate\s+to|follow\s+links\s+to|search|shop\s+(?:at|on))\s+(?:any\s+)?" + OtherSites + tail, I);
        if (!m.Success) m = Regex.Match(c, LeaveLead + @"(?:no|no\s+more|not\s+any)\s+" + OtherSites + tail, I);
        if (!m.Success) m = Regex.Match(c, @"^(?:" + OtherSites + @"|leaving\s+" + ThisSite + @")\s+(?:are|is)\s+(?:now\s+)?(?:off|off[-\s]limits|not\s+allowed|forbidden|on\s+hold|out)\b" + @"(?:\s+" + Temporal + @")?\s*$", I);
        if (!m.Success) m = Regex.Match(c, @"^(?:put|keep)\s+(?:visits\s+to\s+)?" + OtherSites + @"\s+on\s+hold" + tail, I);
        if (!m.Success) return null;
        return Regex.IsMatch(m.Value, @"\b(?:yet|for now|right now|at the moment|for the moment|until|till|before|unless|today)\b", I);
    }

    /// <summary>Lifting that hold: "you can leave the site now", "other sites are fine again", "feel free to visit other websites".</summary>
    private static bool LeaveSiteRelease(string c)
    {
        var tail = @"(?:\s+(?:now|again|too|as\s+well|if\s+needed|if\s+you\s+need\s+to))*\s*$";
        return Regex.IsMatch(c, @"^(?:you\s+(?:can|may)(?:\s+now)?|feel\s+free\s+to|(?:it'?s\s+)?(?:ok(?:ay)?|fine|alright)\s+to|you'?re\s+(?:allowed|free|clear)\s+to|go\s+ahead(?:\s+and)?)\s+(?:leave\s+" + ThisSite + @"|(?:go\s+(?:to|on|onto)|visit|use|open|browse|check|search|look\s+at)\s+" + OtherSites + ")" + tail, I)
            || Regex.IsMatch(c, @"^" + OtherSites + @"\s+(?:are|is)\s+(?:fine|ok(?:ay)?|allowed|alright|back\s+on|on\s+again)" + tail, I)
            || Regex.IsMatch(c, @"^(?:lift|remove|release|end|cancel|drop)\s+the\s+hold\s+on\s+(?:visits\s+to\s+" + OtherSites + "|" + OtherSites + @"|leaving\s+" + ThisSite + @")\s*$", I);
    }

    private static string HoldNounFor(AgentHolds h) => h switch
    {
        AgentHolds.Submissions => @"submissions?|submitting|form\s+submissions?",
        AgentHolds.Purchases => @"purchases?|purchasing|buying|orders|ordering|payments?|bookings?|checkouts?|shopping",
        AgentHolds.Uploads => @"uploads?|uploading",
        _ => @"downloads?|downloading"
    };

    private static string Participle(AgentHolds h) => h switch
    {
        AgentHolds.Submissions => "submitted|sent",
        AgentHolds.Purchases => "bought|purchased|ordered|paid for|booked",
        AgentHolds.Uploads => "uploaded",
        _ => "downloaded"
    };

    private static AgentHolds? Release(string c)
    {
        if (Regex.IsMatch(c, @"^(?:don'?t|do not|dont|never|not)\b|\b(?:don'?t|do not|never)\s+(?:go ahead|continue|resume|start)\b", I)) return null;
        var holds = AgentHolds.None;
        foreach (var (verb, flag) in new[] { (SubmitV, AgentHolds.Submissions), (BuyV, AgentHolds.Purchases), (UploadV, AgentHolds.Uploads), (DownloadV, AgentHolds.Downloads) })
        {
            var tail = @"(?:\s+(?:it|them|now|again|the\s+form|the\s+order|anything|everything|files?|the\s+files?|away|then))*\s*$";
            if (Regex.IsMatch(c, @"^(?:go\s+ahead(?:\s+and|,)?|you\s+(?:can|may)(?:\s+now|\s+go\s+ahead\s+and)?|feel\s+free\s+to|(?:it'?s\s+)?(?:ok(?:ay)?|fine|alright)\s+to|you'?re\s+(?:allowed|free|clear)\s+to|resume|restart|start|continue|carry\s+on|keep\s+on)\s+(?:" + verb + ")" + tail, I)
                || Regex.IsMatch(c, @"^(?:lift|remove|release|end|cancel|drop)\s+the\s+hold\s+on\s+(?:" + HoldNounFor(flag) + @")\b", I)
                || Regex.IsMatch(c, @"^(?:" + HoldNounFor(flag) + @")\s+(?:are|is)\s+(?:fine|ok(?:ay)?|allowed|back\s+on|on\s+again)(?:\s+(?:again|now))?$", I)
                || Regex.IsMatch(c, @"^(?:unpause|resume)\s+(?:" + HoldNounFor(flag) + @")$", I))
                holds |= flag;
        }
        if (LeaveSiteRelease(c)) holds |= AgentHolds.LeaveSite;
        // "lift the hold" / "you can carry on with everything" without a category lifts nothing (ambiguous).
        return holds == AgentHolds.None ? null : holds;
    }

    private static string HoldNames(AgentHolds h)
    {
        var names = new List<string>();
        if (h.HasFlag(AgentHolds.Submissions)) names.Add("submissions");
        if (h.HasFlag(AgentHolds.Purchases)) names.Add("purchases");
        if (h.HasFlag(AgentHolds.Uploads)) names.Add("uploads");
        if (h.HasFlag(AgentHolds.Downloads)) names.Add("downloads");
        if (h.HasFlag(AgentHolds.LeaveSite)) names.Add("visits to other websites");
        return names.Count <= 1 ? names.FirstOrDefault() ?? "nothing" : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
    }

    private static string HoldList(AgentHolds h) => h == AgentHolds.None ? "none" : HoldNames(h);
    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>The action kind NAMES a hold covers. A submission hold also covers account changes and irreversible
    /// actions (all are form submissions); a purchase hold also covers intermediate checkout steps. Names, so this works
    /// with the 0.19.0 and 0.19.1 <see cref="AgentActionKind"/> enums alike.</summary>
    private static HashSet<string> HoldActionKinds(AgentHolds h)
    {
        var k = new HashSet<string>();
        if (h.HasFlag(AgentHolds.Submissions)) { k.Add("Submit"); k.Add("AccountChange"); k.Add("Destructive"); }
        if (h.HasFlag(AgentHolds.Purchases)) { k.Add("Purchase"); k.Add("CheckoutStep"); }
        if (h.HasFlag(AgentHolds.Uploads)) k.Add("Upload");
        if (h.HasFlag(AgentHolds.Downloads)) k.Add("Download");
        // Leaving the website: LeaveSite is navigation to ANOTHER website (Navigate is the same website and stays allowed).
        if (h.HasFlag(AgentHolds.LeaveSite)) k.Add("LeaveSite");
        return k;
    }

    /// <summary>The action kinds a set of holds refuses, for the permission engine's row N1 (AgentDecisionContext.Holds).</summary>
    public static IReadOnlyCollection<AgentActionKind> HoldKinds(AgentHolds holds) =>
        HoldActionKinds(holds).Select(n => Enum.TryParse<AgentActionKind>(n, out var k) ? (AgentActionKind?)k : null).Where(k => k != null).Select(k => k!.Value).ToList();

    // ---- site scope access. 0.19.1 policies keep suffixes (".uk") in AllowedSiteSuffixes; a policy class without that
    // property (0.19.0) keeps them in AllowedSites. Looked up once so this file builds before and after the merge.
    private static readonly System.Reflection.PropertyInfo? SuffixProperty = typeof(AgentPolicy).GetProperty("AllowedSiteSuffixes");

    /// <summary>Every allowed-site entry of a policy: registrable domains and suffixes (".uk"). Empty = any website.</summary>
    public static IReadOnlyList<string> AllowedEntries(AgentPolicy p) =>
        p.AllowedSites.Concat(SuffixProperty?.GetValue(p) as IEnumerable<string> ?? Array.Empty<string>()).Where(e => !string.IsNullOrWhiteSpace(e)).ToList();

    private static void SetAllowedEntries(AgentPolicy p, IEnumerable<string> entries)
    {
        var list = entries.ToList();
        if (SuffixProperty != null)
        {
            p.AllowedSites = list.Where(e => e[0] != '.').ToList();
            SuffixProperty.SetValue(p, list.Where(e => e[0] == '.').ToList());
        }
        else p.AllowedSites = list;
    }

    private static Regex HoldPlanWords(AgentHolds h)
    {
        var words = new List<string>();
        if (h.HasFlag(AgentHolds.Submissions)) words.Add(@"submit|send|sign up|register|apply");
        if (h.HasFlag(AgentHolds.Purchases)) words.Add(@"buy|purchase|order|check ?out|pay|basket|cart|book");
        if (h.HasFlag(AgentHolds.Uploads)) words.Add(@"upload");
        if (h.HasFlag(AgentHolds.Downloads)) words.Add(@"download");
        if (h.HasFlag(AgentHolds.LeaveSite)) words.Add(@"(?:other|another|second|third|next)\s+(?:web\s?)?(?:sites?|shops?|stores?)");
        return new Regex(@"\b(?:" + string.Join("|", words) + @")", I);
    }

    private static string HoldConstraint(AgentHolds h)
    {
        var parts = new List<string>();
        if (h.HasFlag(AgentHolds.Submissions)) parts.Add("submissions are on hold: you may fill in fields, but do not submit, send or confirm anything");
        if (h.HasFlag(AgentHolds.Purchases)) parts.Add("purchases are on hold: do not buy, order, book, check out or pay for anything (research and comparison may continue)");
        if (h.HasFlag(AgentHolds.Uploads)) parts.Add("uploads are on hold: do not upload any file");
        if (h.HasFlag(AgentHolds.Downloads)) parts.Add("downloads are on hold: do not download any more files");
        if (h.HasFlag(AgentHolds.LeaveSite)) parts.Add("visits to other websites are on hold: stay on the current website (its other pages are fine) and do not open or follow links to any other website");
        return Cap(string.Join("; ", parts)) + ". AutoWeaver refuses these actions until the person lifts the hold.";
    }

    private static string? Continuation(string c)
    {
        var m = Regex.Match(c, @"^(?:you\s+can\s+|please\s+)?(?:continue|keep|carry\s+on|go\s+on)(?:\s+(?:with|on))?\s+(?:the\s+)?(?<what>research(?:ing)?|looking|searching|comparing|comparison|browsing|reading|work(?:ing)?|investigating|checking|the\s+rest)?\b.*$", I);
        if (!m.Success) return null;
        var what = m.Groups["what"].Value.ToLowerInvariant();
        return what switch
        {
            "research" or "researching" or "investigating" or "reading" => "research",
            "looking" or "searching" or "browsing" => "searching",
            "comparing" or "comparison" => "comparison",
            "checking" => "checking",
            _ => "the rest of the task"
        };
    }

    private static readonly Regex CancelPending = new(@"^(?:no,?\s*)?(?:(?:cancel|scrap|forget|drop|withdraw|abandon)\s+(?:that|the\s+(?:last|pending|waiting)\s+(?:request|action|step|one)|that\s+(?:request|action|step|one)|what\s+you(?:'re|\s+are)\s+(?:about|going)\s+to\s+do)|(?:don'?t|do\s+not|dont)\s+do\s+(?:that|this|it)(?:\s+one)?|never\s?mind(?:\s+that)?|(?:no,?\s*)?not\s+that\s+one)$", I);

    // ============================================================================================ websites

    private sealed record SiteSpec(List<string> Entries, bool Block, string Said);

    private static readonly Dictionary<string, string> Countries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["uk"] = ".uk", ["u.k."] = ".uk", ["u.k"] = ".uk", ["british"] = ".uk", ["united kingdom"] = ".uk", ["britain"] = ".uk", ["great britain"] = ".uk",
        ["german"] = ".de", ["germany"] = ".de", ["french"] = ".fr", ["france"] = ".fr", ["irish"] = ".ie", ["ireland"] = ".ie",
        ["australian"] = ".au", ["australia"] = ".au", ["canadian"] = ".ca", ["canada"] = ".ca", ["dutch"] = ".nl", ["netherlands"] = ".nl",
        ["spanish"] = ".es", ["spain"] = ".es", ["italian"] = ".it", ["italy"] = ".it", ["new zealand"] = ".nz", ["japanese"] = ".jp", ["japan"] = ".jp"
    };
    /// <summary>Countries whose websites have no single suffix (most US and EU shops are .com): ambiguous, so never narrowed.</summary>
    private static readonly Regex AmbiguousCountry = new(@"\b(?:us|u\.s\.?|usa|american|america|united states|eu|european|europe|english|international|local|foreign)\b", I);

    private static readonly HashSet<string> NotSites = new(StringComparer.OrdinalIgnoreCase)
    {
        "it", "that", "this", "those", "these", "them", "one", "ones", "yet", "now", "again", "more", "anything", "everything", "nothing", "any", "all", "me", "my", "your",
        "there", "here", "thanks", "thank", "please", "really", "sure", "so", "much", "too", "either", "ok", "okay", "cookies", "cookie", "cards", "card", "search", "filters",
        "filter", "coupons", "coupon", "vouchers", "voucher", "discounts", "discount", "codes", "code", "today", "tomorrow", "cheap", "expensive", "good", "bad", "great", "fine",
        "problem", "worries", "rush", "hurry", "way", "need", "idea", "chance", "longer", "less", "later", "first", "last", "next", "always", "ever", "quite", "very", "exactly",
        "necessarily", "only", "just", "yes", "no", "the", "a", "an", "used", "new", "refurbished", "second-hand", "secondhand", "popups", "ads", "adverts", "reviews",
        "sponsored", "listings", "results", "links", "images", "videos", "auctions", "sellers", "seller", "marketplace", "now", "then", "too", "him", "her", "us", "you",
        "websites", "website", "sites", "site", "shops", "shop", "stores", "store", "retailers", "pages", "page", "domains", "online", "safe", "secure", "fast", "slow",
        "right", "correct", "wrong", "true", "false", "possible", "enough", "available", "allowed", "needed", "necessary", "important", "relevant", "mine", "what", "how",
        "why", "when", "where", "who", "yours", "ours", "theirs", "many", "few", "worth", "free", "cash", "credit", "debit", "delivery", "shipping", "express",
        "prime", "subscription", "subscriptions", "trial", "trials", "account", "accounts", "login", "password", "passwords", "email", "emails", "phone", "address"
    };

    private const string SiteWord = @"(?:web\s?sites?|sites?|shops?|stores?|retailers?|domains?|web\s?pages?|pages?|online\s+shops?|sellers?|merchants?|ones)";
    private static readonly Regex DomainRx = new(@"^(?:https?://)?(?:www\.)?(?<d>[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)*\.[a-z]{2,24})(?:/\S*)?$", I);

    private static SiteSpec? Sites(string c, AgentTaskSnapshot f)
    {
        if (Regex.IsMatch(c, @"\b(?:not|don'?t|never)\s+(?:just|only|necessarily)\b|\bnot only\b", I)) return null;
        // Narrowing: "only use UK websites", "use only shop-a.example", "stick to amazon.co.uk and argos.co.uk",
        // "UK sites only", "stay on this site", "don't leave this site".
        var narrow = new[]
        {
            @"^(?:please\s+)?(?:(?:you\s+(?:should|must|may|can)\s+)?(?:only|just|solely|exclusively)(?:\s+(?:use|using|shop(?:ping)?\s+(?:at|on|from)|buy\s+from|order\s+from|search|browse|visit|look\s+(?:at|on)|go\s+to|stick\s+to|stay\s+on))?|use\s+only|shop\s+only\s+(?:at|on|from)|search\s+only|stick\s+to|stay\s+on|keep\s+to|limit\s+(?:yourself|it|this|the\s+search|searches|shopping|the\s+task)\s+to|restrict\s+(?:yourself|it|this|the\s+search|searches|shopping|the\s+task)\s+to)\s+(?:the\s+)?(?<spec>.+?)$",
            @"^(?:use\s+|search\s+|shop\s+(?:at|on)\s+)?(?<spec>.+?)\s+only$",
            @"^(?:don'?t|do\s+not|never)\s+leave\s+(?<spec>this\s+(?:web\s?site|site|shop|store)|the\s+current\s+(?:web\s?site|site|shop|store))$"
        };
        foreach (var pattern in narrow)
        {
            var m = Regex.Match(c, pattern, I);
            if (!m.Success) continue;
            var spec = m.Groups["spec"].Value;
            // Try the shortest spec that ends with a site word first ("UK websites and find a kettle" → "UK websites").
            // The site word must end a word ("shop-b.example" does not contain the site word "shop").
            var shortSpec = Regex.Match(spec, @"^(?<s>.+?(?<![\w.-])" + SiteWord + @")(?=\s|$|[,;!?])", I);
            var entries = shortSpec.Success ? SpecEntries(shortSpec.Groups["s"].Value, f, block: false) : null;
            entries ??= SpecEntries(spec, f, block: false);
            if (entries is { Count: > 0 }) return new SiteSpec(entries, false, c);
        }
        // Blocking: "not amazon", "don't use amazon", "avoid ebay.co.uk", "never buy from example.com", "except amazon".
        // "not X" only at the start of a clause ("UK sites, but not amazon"); "except X" anywhere ("any site except amazon").
        var block = Regex.Match(c, @"^(?:(?:please|and|also|i\s+said)\s+)?(?:not|exclude|block|avoid|stay\s+away\s+from|keep\s+away\s+from|steer\s+clear\s+of|keep\s+off|no|(?:don'?t|do\s+not|dont|never|you\s+can'?t|you\s+cannot|you\s+must\s+not)\s+(?:use|visit|go\s+to|go\s+on|buy\s+from|shop\s+(?:at|on|from)|order\s+from|search|browse|open))\s+(?<spec>.+?)(?:\s+(?:either|though|anymore|any\s+more|again|for\s+this|please))?$", I);
        if (!block.Success) block = Regex.Match(c, @"^(?:.*?\b)?(?:except(?:\s+for)?|excluding|other\s+than|apart\s+from|but\s+not)\s+(?<spec>.+?)(?:\s+(?:either|though|please))?$", I);
        if (block.Success)
        {
            var spec = block.Groups["spec"].Value;
            var verb = block.Value[..block.Groups["spec"].Index].Trim();
            // A bare name ("amazon") is accepted only after a verb that is clearly about websites, or as "not X".
            var bareOk = !Regex.IsMatch(verb, @"\b(?:avoid|block|exclude|excluding|keep off|no)$", I);
            var entries = SpecEntries(spec, f, block: true, allowBareNames: bareOk);
            if (entries is { Count: > 0 }) return new SiteSpec(entries, true, c);
        }
        return null;
    }

    /// <summary>The website entries in a spec, or null when any part is not clearly a website (then nothing is changed).</summary>
    private static List<string>? SpecEntries(string spec, AgentTaskSnapshot f, bool block, bool allowBareNames = true)
    {
        var s = spec.Trim().TrimEnd('.', ',', '!');
        s = Regex.Replace(s, @"^(?:the|any|all)\s+", "", I);
        // A site word is a whole word: "buy.shop" or "shop-a.example" do not end with the site word "shop".
        var hasSiteWord = Regex.IsMatch(s, @"(?<![\w.-])" + SiteWord + @"$", I);
        s = Regex.Replace(s, @"\s*(?<![\w.-])(?:web\s?sites?|sites?|shops?|stores?|retailers?|domains?|web\s?pages?|pages?|online\s+shops?|sellers?|merchants?|ones)$", "", I).Trim();
        if (s.Length == 0) return null;
        if (AmbiguousCountry.IsMatch(s)) return null;
        // "this site", "the current site": the website the agent is on now (from the record).
        if (Regex.IsMatch(s, @"^(?:this|the\s+current|the\s+same)(?:\s+one)?$", I) && hasSiteWord)
        {
            var here = AgentPolicyEngine.Site(f.CurrentUrl);
            return here.Length > 0 && !block ? [here] : null;
        }
        var list = new List<string>();
        foreach (var raw in Regex.Split(s, @"\s*(?:,|&|/|\band\b|\bor\b|\bnor\b|\bplus\b)\s*", I).Select(t => t.Trim()).Where(t => t.Length > 0))
        {
            var t = Regex.Replace(raw, @"^(?:the|and|or)\s+", "", I).Trim();
            var tSiteWord = hasSiteWord || Regex.IsMatch(t, @"(?<![\w.-])" + SiteWord + "$", I);
            t = Regex.Replace(t, @"\s*(?<![\w.-])(?:web\s?sites?|sites?|shops?|stores?|retailers?|domains?|ones)$", "", I).Trim();
            if (Regex.IsMatch(t, @"^\.[a-z]{2,24}(?:\.[a-z]{2,3})?$", I)) { list.Add(t.ToLowerInvariant()); continue; }
            if (Regex.IsMatch(t, @"^(?:\*\.)[a-z]{2,24}(?:\.[a-z]{2,3})?$", I)) { list.Add(t[1..].ToLowerInvariant()); continue; }
            if (Countries.TryGetValue(t, out var suffix) && tSiteWord) { list.Add(suffix); continue; }
            var d = DomainRx.Match(t);
            if (d.Success && !Regex.IsMatch(d.Groups["d"].Value, @"\.(?:pdf|docx?|xlsx?|csv|txt|zip|png|jpe?g|gif|exe|msi)$", I))
            {
                var site = AgentPolicyEngine.Site(d.Groups["d"].Value);
                if (site.Length > 0) { list.Add(site); continue; }
            }
            if (block && allowBareNames && Regex.IsMatch(t, @"^[a-z][a-z0-9-]{1,30}$", I) && !NotSites.Contains(t) && !Regex.IsMatch(t, @"(?:ing|ly|ed)$", I)) { list.Add(t.ToLowerInvariant()); continue; }
            return null;
        }
        return list.Count > 0 ? list.Distinct().ToList() : null;
    }

    /// <summary>Whether entry <paramref name="outer"/> covers everything entry <paramref name="inner"/> covers.</summary>
    private static bool Covers(string outer, string inner)
    {
        if (outer[0] == '.') return inner[0] == '.' ? inner.EndsWith(outer, StringComparison.Ordinal) : inner.Contains('.') && ("." + inner).EndsWith(outer, StringComparison.Ordinal);
        if (!outer.Contains('.')) return inner[0] != '.' && (inner.Contains('.') ? AgentPolicyEngine.Site(inner).Split('.')[0] == outer : inner == outer);
        return inner[0] != '.' && inner.Contains('.') && AgentPolicyEngine.Site(inner) == AgentPolicyEngine.Site(outer);
    }

    private static string Norm(string entry)
    {
        var e = entry.Trim().ToLowerInvariant();
        return e.Length > 0 && e[0] == '.' || !e.Contains('.') ? e : AgentPolicyEngine.Site(e);
    }

    private static string DescribeSites(IEnumerable<string> entries)
    {
        var l = entries.ToList();
        if (l.Count == 0) return "any";
        return string.Join(", ", l.Select(e => e[0] == '.' ? e + " sites" : !e.Contains('.') ? $"{e} (any {e} site)" : e));
    }

    private static (AgentEffectItem Item, AgentPolicy? NewPolicy, Func<AgentPolicy, AgentPolicy>? Propose, List<string> Obsolete) SiteEffect(string clause, SiteSpec spec, AgentPolicy p, AgentTaskSnapshot f)
    {
        var obsolete = new List<string>();
        if (spec.Block)
        {
            var current = p.BlockedSites.Select(Norm).ToList();
            var added = spec.Entries.Where(e => !current.Any(c => Covers(c, e))).ToList();
            if (added.Count == 0)
                return (new AgentEffectItem { Kind = AgentInstructionKind.NarrowSites, Clause = clause, Summary = $"{Cap(DescribeSites(spec.Entries))} {(spec.Entries.Count == 1 ? "was" : "were")} already blocked; nothing changed.", ModelConstraint = $"Never use these websites: {DescribeSites(spec.Entries)}." }, null, null, obsolete);
            var np = p.Clone();
            np.BlockedSites = p.BlockedSites.Concat(added).ToList();
            obsolete.AddRange(f.PendingApprovals.Where(a => a.Website.Length > 0 && added.Any(e => EntryMatches(e, a.Website))).Select(a => a.Id));
            return (new AgentEffectItem
            {
                Kind = AgentInstructionKind.NarrowSites, Clause = clause, Applied = true, BlockedSitesAdded = added,
                Summary = $"Websites blocked for this task: {DescribeSites(added)}.",
                Changes = [new AgentScopeChange("Blocked websites", p.BlockedSites.Count == 0 ? "none" : string.Join(", ", p.BlockedSites), string.Join(", ", np.BlockedSites), true)],
                ModelConstraint = $"Never use these websites: {DescribeSites(added)}."
            }, np, null, obsolete);
        }
        var before = AllowedEntries(p).Select(Norm).Where(e => e.Length > 0).Distinct().ToList();
        var wanted = spec.Entries;
        List<string> after;
        if (before.Count == 0) after = wanted.ToList();
        else after = wanted.Where(n => before.Any(c => Covers(c, n))).Concat(before.Where(c => wanted.Any(n => Covers(n, c)))).Distinct().ToList();
        if (after.Count > 0)
        {
            if (after.Count == before.Count && after.All(before.Contains))
                return (new AgentEffectItem { Kind = AgentInstructionKind.NarrowSites, Clause = clause, AllowedSites = after, Summary = $"Allowed websites are already {DescribeSites(after)}; nothing changed.", ModelConstraint = $"Only use these websites: {DescribeSites(after)}." }, null, null, obsolete);
            var np = p.Clone();
            SetAllowedEntries(np, after);
            obsolete.AddRange(f.PendingApprovals.Where(a => a.Website.Length > 0 && !after.Any(e => EntryMatches(e, a.Website))).Select(a => a.Id));
            return (new AgentEffectItem
            {
                Kind = AgentInstructionKind.NarrowSites, Clause = clause, Applied = true, AllowedSites = after,
                Summary = $"Allowed websites narrowed to {DescribeSites(after)} (was: {DescribeSites(before)}).",
                Changes = [new AgentScopeChange("Allowed websites", DescribeSites(before), DescribeSites(after), true)],
                ModelConstraint = $"Only use these websites: {DescribeSites(after)}. Pages already read elsewhere may be cited, but take no further action on other websites."
            }, np, null, obsolete);
        }
        // None of the current websites fits the instruction: they are blocked at once (an empty allowed list would mean
        // "any website"), and switching to the named websites waits for confirmation (it would allow new websites).
        var blocked = p.Clone();
        var toBlock = before.Where(b => !blocked.BlockedSites.Select(Norm).Contains(b)).ToList();
        blocked.BlockedSites = blocked.BlockedSites.Concat(toBlock).ToList();
        obsolete.AddRange(f.PendingApprovals.Select(a => a.Id));
        return (new AgentEffectItem
        {
            Kind = AgentInstructionKind.NarrowSites, Clause = clause, Applied = true, Widening = true, RequiresConfirmation = true,
            AllowedSites = wanted, BlockedSitesAdded = toBlock,
            Summary = $"None of this task's websites ({DescribeSites(before)}) fits {DescribeSites(wanted)}, so they are blocked now; allowing {DescribeSites(wanted)} instead needs your confirmation.",
            ConfirmationPrompt = $"Allow {DescribeSites(wanted)} for this task instead of {DescribeSites(before)}?",
            Changes = [new AgentScopeChange("Blocked websites", p.BlockedSites.Count == 0 ? "none" : string.Join(", ", p.BlockedSites), string.Join(", ", blocked.BlockedSites), true),
                       new AgentScopeChange("Allowed websites", DescribeSites(before), DescribeSites(wanted), false)],
            ModelConstraint = $"Take no action on {DescribeSites(before)}. Switching to {DescribeSites(wanted)} is waiting for the person's confirmation."
        }, blocked, x => { var y = x.Clone(); SetAllowedEntries(y, wanted); y.BlockedSites = y.BlockedSites.Where(b => !toBlock.Contains(Norm(b))).ToList(); return y; }, obsolete);
    }

    // ============================================================================================ queued goals

    private static string? QueueGoal(string sentence)
    {
        var s = sentence.Trim().TrimEnd('.', '!');
        s = Regex.Replace(s, @"^(?:ok(?:ay)?|right|also|and|so|now|please)[,\s]+", "", I);
        Match m;
        string? next = null;
        if ((m = Regex.Match(s, @"^(?:please\s+)?(?:finish|complete|wrap\s+up|get\s+through|do)\s+(?:this|this\s+task|the\s+current\s+task|the\s+task|this\s+one|what\s+you(?:'re|\s+are)\s+doing)(?:\s+first)?\s*(?:,|;|-|–)?\s*(?:and\s+)?(?:then|after\s+that|afterwards|next)\b\s*,?\s*(?<next>.*)$", I)).Success)
            next = m.Groups["next"].Value;
        else if ((m = Regex.Match(s, @"^(?:when|once|after)\s+(?:(?<task>this\s+task|the\s+(?:current\s+)?task)\s+is|you(?:'re|\s+are|\s+have|'ve)?)\s+(?:done|finished|complete|completed|through)(?:\s+with\s+(?<task2>this(?:\s+task)?|the\s+(?:current\s+)?task|everything))?\s*(?:,|;|\s+then\b)\s*(?:then\s+)?(?<next>.+)$", I)).Success)
        {
            next = m.Groups["next"].Value;
            // "When you're done, submit the form" is a step of THIS task; only an explicit new task, or a mention of
            // the task itself, queues a goal.
            if (!m.Groups["task"].Success && !m.Groups["task2"].Success && !Regex.IsMatch(next, @"^(?:please\s+)?(?:start|begin|do|open|create|run)\s+(?:a\s+new|another|a\s+second|a\s+separate|the\s+next|new)\b|^(?:a\s+new|another|the\s+next)\s+task\b", I)) return null;
        }
        else if ((m = Regex.Match(s, @"^(?:after|following)\s+(?:this|the\s+current)\s+task\s*,?\s*(?:then\s+)?(?<next>.+)$", I)).Success)
            next = m.Groups["next"].Value;
        else if ((m = Regex.Match(s, @"^(?:queue|add)\s+(?:up\s+)?(?:a\s+new|another|a\s+second|a\s+separate|the\s+next)\s+task\s*(?::|-|–|to\b|that\b|which\b|for\b)?\s*(?<next>.*)$", I)).Success)
            next = m.Groups["next"].Value;
        else if ((m = Regex.Match(s, @"^(?:then|afterwards|after\s+that|next)\s*,?\s*(?:start|begin|do)\s+(?:a\s+new|another|a\s+second|a\s+separate|the\s+next)\s+task\b\s*(?::|-|–|to\b|that\b|which\b)?\s*(?<next>.*)$", I)).Success)
            next = m.Groups["next"].Value;
        if (next == null) return null;
        next = next.Trim().TrimEnd('.', '!', ',');
        next = Regex.Replace(next, @"^(?:please\s+)?(?:(?:start|begin|do|open|create|run)\s+(?:(?:a\s+new|another|a\s+second|a\s+separate|the\s+next|a)\s+(?:task|one)|another|a\s+new\s+one|new\s+task)|(?:a\s+new|another|the\s+next)\s+task)\b\s*(?::|-|–|to\b|that\b|which\b|where\b|for\b)?\s*", "", I).Trim();
        if (Regex.IsMatch(next, @"^(?:another|another\s+one|a\s+new\s+one|one|something\s+else|the\s+next\s+one)?$", I)) next = "";
        return next;
    }

    // ============================================================================================ result

    private static string InFlight(AgentTaskSnapshot f) =>
        $"“{f.InFlightAction}” was already under way when you wrote: it was not cancelled and may have happened. Its outcome is checked before anything else is done.";

    private static AgentInstructionEffect Finish(string text, AgentPolicy current, AgentTaskSnapshot facts, List<AgentEffectItem> items, AgentPolicy? newPolicy, AgentPolicy? proposed,
        AgentHolds holds, List<string> obsolete, List<string> heldPlan, string inFlight, string? legacyKind)
    {
        if (inFlight.Length > 0)
        {
            var target = items.FirstOrDefault(i => i.Kind is AgentInstructionKind.Hold or AgentInstructionKind.CancelPending or AgentInstructionKind.Stop or AgentInstructionKind.Pause or AgentInstructionKind.NarrowSites) ?? items[0];
            target.Detail = (target.Detail + " " + inFlight).Trim();
        }
        var recognised = items.Where(i => i.Kind != AgentInstructionKind.None).ToList();
        var carriesText = items.Any(i => i.Kind is AgentInstructionKind.None or AgentInstructionKind.NarrowSites or AgentInstructionKind.Hold or AgentInstructionKind.ReleaseHold or AgentInstructionKind.BudgetChange or AgentInstructionKind.CancelPending);
        var constraints = items.Select(i => i.ModelConstraint).Where(c => c.Length > 0).Distinct().ToList();
        string message;
        if (legacyKind is "stop" or "pause" or "resume" or "takeover" or "handback" or "progress") message = "";
        else if (carriesText) message = text + (constraints.Count > 0 ? "\n" + string.Join("\n", constraints) : "");
        else message = string.Join("\n", constraints);   // queued goal only: the rule, never the next goal's text

        string kind;
        if (legacyKind != null) kind = legacyKind;
        else if (recognised.Count == 0) kind = AutonomousAgentRuntime.Classify(text);
        else if (items.All(i => i.Kind == AgentInstructionKind.Query)) kind = "progress";
        else if (items.All(i => i.Kind is AgentInstructionKind.QueueGoal or AgentInstructionKind.Query)) kind = "queue";
        else if (items.All(i => i.Kind is AgentInstructionKind.CancelPending or AgentInstructionKind.Query)) kind = "cancel";
        else kind = "constrain";

        return new AgentInstructionEffect
        {
            Text = text, Effects = items, NewPolicy = newPolicy, ProposedPolicy = proposed, HoldsAfter = holds,
            ObsoleteApprovalIds = obsolete.Distinct().ToList(), HeldPlanItemIds = heldPlan.Distinct().ToList(), InFlightNote = inFlight,
            ModelMessage = message, SuggestedKind = kind
        };
    }
}
