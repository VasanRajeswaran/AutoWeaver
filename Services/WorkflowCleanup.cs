using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public enum CleanupConfidence { High, Medium }

/// <summary>One step "Clean Up Steps" proposes to remove (or, for a wait, to merge into the wait before it).</summary>
public sealed record CleanupSuggestion(string StepId, int StepIndex, string Rule, string Reason, CleanupConfidence Confidence, string? MergeIntoId = null, bool CanRemove = true);

/// <summary>
/// "Clean Up Steps": finds recorded steps that do not affect the workflow (extra scrolls, a click into a text box with
/// nothing typed, exact repeats …). Pure and deterministic; no AI. Fail safe: when in doubt, a step is kept.
///
/// Facts about the runners this relies on (checked in the code, 0.20.0):
///  * Element actions bring their target into view themselves, with a visible movement: with Fast scrolling (the
///    default) every scroll area around the target glides there (SmoothScroll.cs: eased, distance-based, measured again
///    every frame; Studio: ResolveTargetAsync → recorder.js smoothIntoView; Background: BringIntoViewAsync →
///    GlideIntoViewAsync), with Natural scrolling in mouse-wheel notches. Both scroll down to find content loaded on
///    scroll (Studio ResolveTargetAsync, Background DiscoverAsync), again gliding. Before 0.20.0 Fast scrolling jumped
///    (scrollTo 'instant', Playwright ScrollIntoViewIfNeeded), so removing the scrolls before a click turned a recorded
///    scroll into a single jump: a removed step must never remove the movement, only intermediate positions.
///  * A recorded scroll step glides from wherever the page is to its position (Studio ScrollAsync, Background
///    WheelScrollAsync), so the last scroll of a run of scrolls alone still moves through the whole distance.
///  * A fill focuses its field itself: the Studio clicks it only when it is not already focused (FillAsync); "type"
///    focuses it (focus()); the background runner's Fill/Type focus the locator.
///  * A scroll can change the address (infinite feeds rewrite it), so a scroll before a recorded page load is kept;
///    only a scroll before an address the user opened, Back, Reload or a new tab is "lost".
///
/// Never proposed: navigation, submits, clicks on buttons or links, steps with a value (except an exact repeat of the
/// same fill or choice), downloads, uploads, manual steps, waits (consecutive waits may only be merged), disabled or
/// annotated steps (outcome, variables, API value, continue-on-error, repeat rule, edited navigation rules), steps in a
/// randomized nest, steps a condition jumps to or skips (or that "skip next" can reach), the first step of a group, and
/// any step whose evidence lies in another loop, called group or group that a condition names.
///
/// Movement invariant (scrolls; checked by <see cref="MovementViolation"/> in the tests over generated workflows): after
/// Apply with any subset of the suggestions, every removed scroll still has a destination that replay moves to
/// continuously, namely the first step after it (same block) that was kept and is either
///  (a) a scroll of the same area in the same frame (it glides from wherever the page is: the removed one was only an
///      intermediate position), or
///  (b) an element action in the same frame whose target is brought into view by a glide, or
///  (c) a step that replaces the page (the position is lost anyway);
/// or, for an exact repeat, the identical scroll just before it was kept. Removing scrolls therefore only drops
/// intermediate positions, never the movement from where the page is to where the next step needs it. Apply enforces
/// it: a chosen scroll whose destination is chosen too (for example a hover with nothing after it) is kept.
/// </summary>
public static class WorkflowCleanup
{
    public const string ScrollsCollapsed = "Repeated scroll", ScrollBeforeAction = "Scroll before an element action", ScrollLost = "Scroll before a page load",
        EmptyFieldClick = "Click into a field with nothing typed", ClickBeforeFill = "Click before typing", Duplicate = "Exact repeat",
        UnusedHover = "Hover with nothing after it", WaitsMerge = "Consecutive waits";

    private static readonly HashSet<string> Waits = new(StringComparer.Ordinal) { "wait" };
    private static readonly HashSet<string> Never = new(StringComparer.Ordinal)
    {
        "navigate", "newTab", "switchTab", "closeTab", "back", "reload", "expectPopup", "waitPopup", "upload", "download", "waitDownload",
        "downloadFile", "manual", "dialog", "agent", "aiAgent", "condition", "setVariable", "changeDetect", "dataFetch", "apiRequest",
        "extract", "screenshot", "assertText", "waitFor", "waitHidden", "waitText", "waitUrl", "key", "doubleClick", "rightClick", "type", "drag"
    };

    public static List<CleanupSuggestion> Analyze(IReadOnlyList<WorkflowStep> steps) => Analyze(new Workflow { Steps = new(steps) });

    public static List<CleanupSuggestion> Analyze(Workflow workflow)
    {
        var steps = workflow.Steps;
        var context = new Context(workflow);
        var found = new Dictionary<string, CleanupSuggestion>(StringComparer.Ordinal);
        void Suggest(int index, string rule, string reason, CleanupConfidence confidence, IEnumerable<int> evidence, string? mergeInto = null)
        {
            var step = steps[index];
            if (found.ContainsKey(step.Id) || !context.Removable(index, evidence)) return;
            found[step.Id] = new(step.Id, index, rule, reason, confidence, mergeInto);
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var next = NextActive(steps, i);
            var after = next >= 0 ? steps[next] : null;
            switch (step.Kind)
            {
                case "scroll":
                    // 5. An exact repeat of the scroll just before it.
                    if (Previous(steps, i) is var p && p >= 0 && SameScroll(steps[p], step)) { Suggest(i, Duplicate, "It repeats the scroll just before it (same place, same position).", CleanupConfidence.High, [p]); break; }
                    if (after == null) break;
                    // 1. Consecutive scrolls of the same area are merged into ONE deliberate scroll (0.20.6, owner's design): the
                    //    last scroll of the run is kept as the run's scroll, and its wait takes the merged scrolls' time. It glides
                    //    from wherever the page is through every position in between (ScrollAsync / WheelScrollAsync), so content
                    //    that loads on scrolling still loads. Before 0.20.6 a run that went further was only Medium (unticked), and
                    //    its last scroll could then be removed as "before an element action", so all of them could go.
                    if (after.Kind == "scroll" && SameFrame(step, after) && step.Selector == after.Selector)
                    {
                        // An identical next scroll is reported as the repeat instead, so the two are never both removed.
                        if (SameScroll(step, after)) break;
                        var end = next; var count = 2;
                        for (var k = NextActive(steps, end); k >= 0 && steps[k].Kind == "scroll" && SameFrame(steps[k], step) && steps[k].Selector == step.Selector; k = NextActive(steps, k)) { end = k; count++; }
                        Suggest(i, ScrollsCollapsed, $"One of {count} scrolls in a row: they are merged into one scroll (the last one, step {end + 1}), which moves the page through the whole distance and waits as long as they did together.",
                            CleanupConfidence.High, [next], steps[end].Id);
                        break;
                    }
                    // 2. The page is replaced right after the scroll.
                    if (after.Kind is "back" or "reload" or "newTab" || after is { Kind: "navigate" } && after.Value != "checkpoint")
                    { Suggest(i, ScrollLost, "The next step opens another page, so this scroll position is lost.", CleanupConfidence.High, [next]); break; }
                    // 1b. Element actions scroll their target into view themselves. Not the scroll that ends a run of scrolls:
                    //     that is the run's merged scroll, kept on purpose (0.20.6).
                    var endsRun = Previous(steps, i) is var r && r >= 0 && steps[r].Kind == "scroll" && SameFrame(steps[r], step) && steps[r].Selector == step.Selector;
                    if (!endsRun && after.Kind is "click" or "fill" or "select" or "check" or "uncheck" or "move" && after.Selector.Length > 0 && SameFrame(step, after) && step.Selector.Length == 0)
                        Suggest(i, ScrollBeforeAction, "The next step acts on an element, and replay brings that element into view by itself. Kept unticked: some pages only load content when scrolled.", CleanupConfidence.Medium, [next]);
                    break;

                case "click":
                    if (IsButtonLike(step)) break;
                    var text = IsTextField(step);
                    if (text == false) break;
                    if (after == null)
                    {
                        // 3. The last step of the workflow clicks into a text field and nothing follows.
                        if (text == true) Suggest(i, EmptyFieldClick, "It clicks into a text field at the end of the workflow; nothing is typed there.", CleanupConfidence.High, []);
                        break;
                    }
                    // 4. A click into the field that the next step fills: the fill focuses the field itself.
                    if (after.Kind == "fill" && after.Selector == step.Selector && SameFrame(step, after) && step.Selector.Length > 0)
                    {
                        Suggest(i, ClickBeforeFill, "The next step types into this same field, and typing focuses the field by itself.",
                            text == true ? CleanupConfidence.High : CleanupConfidence.Medium, [next]);
                        break;
                    }
                    // 3. A click into a text field, then something else: nothing was typed there.
                    // Ticked (High) only when the next step types into another field or leaves the page. When it is a pointer
                    // action, the field's focus may have opened a panel (a date, address or suggestion list without any picker
                    // hint) that the next click uses, so it is left unticked (Medium).
                    if (text == true && !DependsOnFocus(step, after) && after.Selector != step.Selector)
                    {
                        var typesElsewhere = after.Kind is "fill" or "type" || after.Kind is "back" or "reload" or "newTab" || after is { Kind: "navigate" } && after.Value != "checkpoint";
                        Suggest(i, EmptyFieldClick, typesElsewhere
                            ? "It clicks into a text field, but nothing is typed there: the next step types into another field or opens another page."
                            : "It clicks into a text field and nothing is typed there. Kept unticked: focusing the field may open a panel (dates, addresses, suggestions) that the next step uses.",
                            typesElsewhere ? CleanupConfidence.High : CleanupConfidence.Medium, [next]);
                    }
                    break;

                case "fill" or "select" or "check" or "uncheck" or "move":
                    // 5. An exact repeat of the idempotent step just before it.
                    if (Previous(steps, i) is var q && q >= 0 && steps[q].Kind == step.Kind && steps[q].Selector == step.Selector && step.Selector.Length > 0
                        && steps[q].Value == step.Value && steps[q].Sensitive == step.Sensitive && SameFrame(steps[q], step) && !step.IsApiValue && !steps[q].IsApiValue)
                    { Suggest(i, Duplicate, "It repeats the step just before it exactly (same action, same element, same value).", CleanupConfidence.High, [q]); break; }
                    // 6. A hover that nothing uses. Hovers open menus, so anything pointer-like after it keeps it.
                    if (step.Kind == "move" && (after == null || after.Kind is not ("click" or "doubleClick" or "rightClick" or "move" or "check" or "uncheck" or "select" or "waitFor" or "manual")))
                        Suggest(i, UnusedHover, after == null
                            ? "A hover at the end of the workflow; nothing after it uses what it opens. Kept unticked: check that it is not needed."
                            : "A hover that is not followed by a click or another pointer action, so whatever it opened is not used. Kept unticked: hovers can open menus.",
                            CleanupConfidence.Medium, after == null ? [] : [next]);
                    break;

                case "wait":
                    // 7. Waits are never removed; directly consecutive ones can be merged into one (same total time).
                    if (i > 0 && steps[i - 1] is { Kind: "wait", Enabled: true } && step.Enabled)
                    {
                        // Merged into the first wait of the run, so merging several never loses time.
                        var start = i - 1;
                        while (start > 0 && steps[start - 1] is { Kind: "wait", Enabled: true }) start--;
                        var first = steps[start];
                        Suggest(i, WaitsMerge, $"It directly follows another wait. Merging adds its {step.DelayMs:N0} ms to that wait, so the total waiting time is unchanged.",
                            CleanupConfidence.Medium, [start], first.Id);
                    }
                    break;
            }
        }
        return found.Values.OrderBy(s => s.StepIndex).ToList();
    }

    public const string RecordedScroll = "Recorded scrolls";
    /// <summary>Explicit review includes every scroll, even terminal, disabled and nested scrolls.</summary>
    public static IReadOnlyList<CleanupSuggestion> Review(Workflow workflow)
    {
        var context = new Context(workflow);
        var result = Analyze(workflow).Where(s => workflow.Steps[s.StepIndex].Kind != "scroll").ToList();
        for (var i = 0; i < workflow.Steps.Count; i++)
        {
            if (workflow.Steps[i].Kind != "scroll") continue;
            var removable = context.ScrollRemovable(i);
            result.Add(new(workflow.Steps[i].Id, i, RecordedScroll,
                removable ? "Replay brings the next element into view automatically. Select to remove this recorded scroll; review pages that load content only when scrolled."
                : "Referenced by workflow logic or contains additional actions. Edit those dependencies before removing this scroll.",
                CleanupConfidence.Medium, CanRemove: removable));
        }
        return result.OrderBy(s => s.StepIndex).ToList();
    }

    /// <summary>Exactly what Apply changed, to put it back.</summary>
    public sealed record Snapshot(IReadOnlyList<WorkflowStep> Steps, IReadOnlyList<StepGroup> Groups, IReadOnlyList<StepNest> Nests, IReadOnlyDictionary<WorkflowStep, int> Delays, int Removed);

    /// <summary>
    /// Removes the chosen steps (a wait suggestion merges its time into the wait before it). The first step of a group is
    /// never suggested, so no group is ever emptied; group membership of the remaining steps is unchanged.
    /// </summary>
    public static Snapshot Apply(Workflow workflow, IEnumerable<CleanupSuggestion> chosen)
    {
        var before = workflow.Steps.ToList();
        var groups = workflow.Groups.ToList();
        var nests = workflow.Nests.ToList();
        var delays = new Dictionary<WorkflowStep, int>();
        var removed = 0;
        var list = chosen.Where(s => s.CanRemove).DistinctBy(s => s.StepId).ToList();
        // Recording or a live edit can change a step while the review dialog is open. Validate
        // the whole selection again before removing anything, including new logic dependencies.
        var current = (list.Any(s => s.Rule == RecordedScroll) ? Review(workflow) : Analyze(workflow))
            .Where(s => s.CanRemove).Select(s => (s.StepId, s.Rule)).ToHashSet();
        if (list.Any(s => !current.Contains((s.StepId, s.Rule))))
            throw new InvalidOperationException("The workflow changed while cleanup was open. Review cleanup again; no steps were removed.");
        var explicitScrolls = list.Where(s => s.Rule == RecordedScroll).Select(s => s.StepId).ToHashSet();
        // Movement invariant (class remarks): a chosen scroll whose destination is also chosen (a hover with nothing
        // after it, another scroll …) stays, so removing steps never removes the movement to a later target.
        var going = new HashSet<WorkflowStep>(list.Select(c => before.FirstOrDefault(s => s.Id == c.StepId)).OfType<WorkflowStep>(), ReferenceEqualityComparer.Instance);
        for (var changed = true; changed;)
        {
            changed = false;
            var kept = new HashSet<WorkflowStep>(before.Where(s => !going.Contains(s)), ReferenceEqualityComparer.Instance);
            for (var i = before.Count - 1; i >= 0; i--)
                if (going.Contains(before[i]) && !explicitScrolls.Contains(before[i].Id) && LostMovement(before, i, kept) != null) { going.Remove(before[i]); kept.Add(before[i]); changed = true; }
        }
        foreach (var suggestion in list)
        {
            var step = workflow.Steps.FirstOrDefault(s => s.Id == suggestion.StepId);
            if (step == null || !going.Contains(step)) continue;
            if (suggestion.MergeIntoId is { } into && workflow.Steps.FirstOrDefault(s => s.Id == into) is { } target)
            {
                if (!delays.ContainsKey(target)) delays[target] = target.DelayMs;
                target.DelayMs = (int)Math.Min(3600000L, (long)target.DelayMs + step.DelayMs);
            }
            workflow.Steps.Remove(step); removed++;
        }
        StepGrouping.Prune(workflow);
        return new(before, groups, nests, delays, removed);
    }

    /// <summary>Puts back the exact step list, groups and wait times from before Apply.</summary>
    public static void Undo(Workflow workflow, Snapshot snapshot)
    {
        // Insert and move (never clear), so the list keeps its items and selection handlers.
        foreach (var extra in workflow.Steps.Where(s => !snapshot.Steps.Contains(s)).ToList()) workflow.Steps.Remove(extra);
        for (var i = 0; i < snapshot.Steps.Count; i++)
        {
            var step = snapshot.Steps[i];
            var at = workflow.Steps.IndexOf(step);
            if (at == i) continue;
            if (at < 0) workflow.Steps.Insert(i, step); else workflow.Steps.Move(at, i);
        }
        workflow.Groups.Clear(); workflow.Groups.AddRange(snapshot.Groups);
        workflow.Nests.Clear(); workflow.Nests.AddRange(snapshot.Nests);
        foreach (var (step, delay) in snapshot.Delays) step.DelayMs = delay;
    }

    /// <summary>
    /// The movement invariant (class remarks) for a step list before and after Apply: null when it holds, otherwise
    /// which removed scroll lost its destination.
    /// </summary>
    public static string? MovementViolation(IReadOnlyList<WorkflowStep> before, IEnumerable<WorkflowStep> after)
    {
        var kept = new HashSet<WorkflowStep>(after, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < before.Count; i++)
            if (!kept.Contains(before[i]) && LostMovement(before, i, kept) is { } lost) return lost;
        return null;
    }

    /// <summary>Null when removing before[index] (absent from kept) keeps the movement invariant, otherwise why not.</summary>
    private static string? LostMovement(IReadOnlyList<WorkflowStep> before, int index, ISet<WorkflowStep> kept)
    {
        var removed = before[index];
        if (removed.Kind != "scroll" || !removed.Enabled) return null;
        // An exact repeat: the identical scroll just before it (over other removed repeats) is still there.
        var back = index - 1;
        while (back >= 0 && before[back].Enabled && !kept.Contains(before[back]) && SameScroll(before[back], removed)) back--;
        if (back >= 0 && before[back].Enabled && kept.Contains(before[back]) && SameScroll(before[back], removed)) return null;
        var next = before.Skip(index + 1).FirstOrDefault(s => s.Enabled && kept.Contains(s));
        if (next == null) return $"Step {index + 1} (a removed scroll) has no step after it to move the page.";
        var carries = next.Kind == "scroll" && next.Selector == removed.Selector && SameFrame(next, removed)
            || next.Kind is "click" or "fill" or "select" or "check" or "uncheck" or "move" && next.Selector.Length > 0 && SameFrame(next, removed)
            || next.Kind is "back" or "reload" or "newTab" || next is { Kind: "navigate" } && next.Value != "checkpoint";
        return carries ? null : $"Step {index + 1} (a removed scroll) is followed by '{next.Kind}', which does not move the page to a destination.";
    }

    // ---------------------------------------------------------------- helpers

    private static int NextActive(IList<WorkflowStep> steps, int index)
    {
        for (var i = index + 1; i < steps.Count; i++) if (steps[i].Enabled) return i;
        return -1;
    }

    private static int Previous(IList<WorkflowStep> steps, int index) => index > 0 && steps[index - 1].Enabled ? index - 1 : -1;

    private static bool SameFrame(WorkflowStep a, WorkflowStep b) =>
        (a.Context?.Page ?? "main") == (b.Context?.Page ?? "main") && (a.Context?.Frames ?? []).SequenceEqual(b.Context?.Frames ?? []);

    private static bool SameScroll(WorkflowStep a, WorkflowStep b) =>
        a.Kind == "scroll" && a.Selector == b.Selector && Math.Abs(a.X - b.X) < 1 && Math.Abs(a.Y - b.Y) < 1 && SameFrame(a, b);

    /// <summary>A step whose effect needs the focus left by the click before it (typing or a key with no target of its own).</summary>
    private static bool DependsOnFocus(WorkflowStep click, WorkflowStep next) =>
        next.Kind is "key" or "manual" || next.Kind == "type" && (next.Selector.Length == 0 || next.Selector == click.Selector);

    private static bool IsButtonLike(WorkflowStep step) =>
        step.Fingerprint?.Submit == true || step.Fingerprint?.TargetKind is "submit" or "button" or "link" or "picker" or "other";

    /// <summary>True: a text field (recorded from 0.19.1 on); false: something else (a picker, a button, a link …); null:
    /// unknown (older recordings), unless its selector suggests a picker or a list.</summary>
    private static bool? IsTextField(WorkflowStep step) => step.Fingerprint?.TargetKind switch
    {
        "text" => true,
        { Length: > 0 } => false,
        _ => Regex.IsMatch(step.Selector, "combo|autocomplete|picker|date|readonly|select|listbox|haspopup|button|submit", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? false : null
    };

    /// <summary>What may be removed, given the workflow's groups, nests and conditions.</summary>
    private sealed class Context
    {
        private readonly Workflow _workflow;
        private readonly HashSet<int> _protected = new();
        private readonly string[] _block;

        public Context(Workflow workflow)
        {
            _workflow = workflow;
            var steps = workflow.Steps;
            var index = steps.Select((s, i) => (s.Id, i)).GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);
            var referencedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _block = new string[steps.Count];
            for (var i = 0; i < steps.Count; i++) _block[i] = "";
            for (var i = 0; i < steps.Count; i++)
            {
                foreach (var action in WorkflowLogic.Actions(steps[i]))
                {
                    switch (action.Type)
                    {
                        case "goToStep" when index.TryGetValue(action.Target, out var target):
                            _protected.Add(target);
                            // A jump backwards is a loop: its body is one block.
                            if (target <= i) for (var k = target; k <= i; k++) _block[k] = _block[k].Length == 0 ? "loop:" + steps[i].Id : _block[k];
                            break;
                        case "skipSteps":
                            foreach (var id in action.Targets) if (index.TryGetValue(id, out var skipped)) _protected.Add(skipped);
                            break;
                        case "skipNext":
                            for (var k = i + 1; k < steps.Count && k <= i + Math.Clamp(action.Count, 1, 1000); k++) _protected.Add(k);
                            break;
                        case "runGroup" or "skipGroup" or "goToGroup":
                            referencedGroups.Add(action.Target);
                            break;
                    }
                }
            }
            var flowGroups = workflow.Groups.Where(g => g.Run != null || referencedGroups.Contains(g.Id)).Select(g => g.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < steps.Count; i++)
                if (steps[i].GroupId.Length > 0 && flowGroups.Contains(steps[i].GroupId)) _block[i] = "group:" + steps[i].GroupId.ToLowerInvariant();
        }

        public bool ScrollRemovable(int index) => !_protected.Contains(index) && _block[index].Length == 0 && !Annotated(_workflow.Steps[index]);

        public bool Removable(int index, IEnumerable<int> evidence)
        {
            var steps = _workflow.Steps;
            var step = steps[index];
            if (_protected.Contains(index) || !step.Enabled || step.Kind is null || Never.Contains(step.Kind) && !Waits.Contains(step.Kind)) return false;
            if (step.NestId.Length > 0 || Annotated(step)) return false;
            // The first step of every unbroken run of a group carries its header.
            if (step.GroupId.Length > 0 && (index == 0 || !string.Equals(steps[index - 1].GroupId, step.GroupId, StringComparison.OrdinalIgnoreCase))) return false;
            // A value is never thrown away, except by an exact repeat (the same value stays in the step before).
            foreach (var e in evidence) if (e < 0 || e >= steps.Count || _block[e] != _block[index]) return false;
            return true;
        }

        private static bool Annotated(WorkflowStep step) =>
            step.Outcome != null || step.Assign is { Count: > 0 } || step.ContinueOnError || step.Repeat != null || step.IsApiValue
            || step.Intent?.Provenance == "user" || step.Condition != null || step.Change != null || step.Fetch != null || step.Download != null
            || step.Api != null || step.Ai != null;
    }
}

/// <summary>
/// Watches a workflow for edits after a one-step undo was offered (Undo clean-up, Undo auto-grouping): any change to the
/// step list, to a step's saved settings or to a group calls <c>changed</c> once, so an undo is never applied on top of
/// later edits (it would restore an old wait time, or drop a group a step now belongs to). Display-only properties
/// (status, group headers and folding, nest captions, summaries) are not edits.
/// </summary>
public sealed class EditWatch : IDisposable
{
    public static readonly IReadOnlySet<string> DisplayOnly = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(WorkflowStep.NestHeader), nameof(WorkflowStep.NestHidden), nameof(WorkflowStep.NestHeaderOnly), nameof(WorkflowStep.NestCollapsed), nameof(WorkflowStep.DisplayLabel), nameof(WorkflowStep.DisplaySummary), nameof(WorkflowStep.Status), nameof(WorkflowStep.NestCaption), nameof(WorkflowStep.GroupColor), nameof(WorkflowStep.GroupTint), nameof(WorkflowStep.GroupHeaderTop), nameof(WorkflowStep.GroupHeaderBottom),
        nameof(WorkflowStep.GroupHeader), nameof(WorkflowStep.HasGroupHeader), nameof(WorkflowStep.GroupHidden), nameof(WorkflowStep.GroupHeaderOnly),
        nameof(WorkflowStep.GroupCollapsed), nameof(WorkflowStep.LogicSummary), nameof(WorkflowStep.Summary), nameof(WorkflowStep.KindDisplay),
        nameof(WorkflowStep.Glyph), nameof(WorkflowStep.IsNested), nameof(WorkflowStep.IsApiValue), nameof(WorkflowStep.SupportsApiValue)
    };
    private readonly Workflow _workflow;
    private readonly List<WorkflowStep> _steps;
    private readonly List<StepGroup> _groups;
    private Action? _changed;
    public bool Changed { get; private set; }

    public EditWatch(Workflow workflow, Action changed)
    {
        _workflow = workflow; _changed = changed;
        _steps = workflow.Steps.ToList(); _groups = workflow.Groups.ToList();
        workflow.Steps.CollectionChanged += OnList;
        foreach (var step in _steps) step.PropertyChanged += OnStep;
        foreach (var group in _groups) group.PropertyChanged += OnGroup;
    }

    private void OnList(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => Fire();
    private void OnStep(object? sender, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == null || !DisplayOnly.Contains(e.PropertyName)) Fire(); }
    private void OnGroup(object? sender, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName != nameof(StepGroup.Collapsed)) Fire(); }

    private void Fire()
    {
        if (Changed) return;
        Changed = true;
        var changed = _changed;
        Dispose();
        changed?.Invoke();
    }

    public void Dispose()
    {
        _changed = null;
        _workflow.Steps.CollectionChanged -= OnList;
        foreach (var step in _steps) step.PropertyChanged -= OnStep;
        foreach (var group in _groups) group.PropertyChanged -= OnGroup;
    }
}
