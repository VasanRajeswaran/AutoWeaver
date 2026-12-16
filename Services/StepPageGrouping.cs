using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// "Auto Group Steps by Page": finds where a recorded workflow moves to a new page and puts the ungrouped steps of each
/// page in a group "Page 1", "Page 2", … Pure and deterministic. Groups only organise the list (see StepGrouping), so
/// replay is unchanged. Existing groups keep every step they have: ungrouped steps are grouped, and an ungrouped step
/// next to a display-only group on the same page joins that group (steps recorded or inserted later, 0.20.6).
///
/// The logical page is decided from the page's structure first; addresses are supporting evidence (docs/PAGE-GROUPING.md).
/// A page boundary is scored from these signals (a score of <see cref="Threshold"/> or more starts a new page):
///  * an address typed by the user / a new tab / another tab: +3;   a recorded page load, redirect or SPA route: +1
///  * a new top-level document with no recorded page load (a form POSTed back to the same address, 0.20.6): +1, and +2
///    more right after a form submission
///  * the website (origin) changed: +4;   the address path changed (after normalising IDs): +2
///  * only an ID in the address changed (/order/123 → /order/456, ?id=7 → ?id=8): +0.5, and +3 more right after a
///    form submission (a submit that lands on another record is the next stage of the journey, even with a similar layout)
///  * page structure (PageFingerprint): kept (≥60% of the previous marks, and of its questions — headings and fields —
///    still there; content appended by scrolling, infinite loading or a revealed question counts as kept): −2;
///    replaced (the marks' Jaccard &lt; 0.3, or fewer than 40% of the previous questions left and new ones shown): +2,
///    but only when the action before it can move to a next stage (a button, link or submit, Enter). A change after an
///    answer (a choice, a dropdown, typing), a scroll, or a click on an option is a change inside the page.
///    The marks of the elements the user acted on are left out. Workflows recorded before outlines use the other signals.
///  * recorded page evidence (StepPageInfo, from 0.20.6): when two neighbouring steps both carry the page they were
///    recorded on, that decides (deleting or inserting steps elsewhere cannot change it).
/// A page that consists only of recorded page loads immediately followed by another recorded page load (a redirect chain)
/// is merged into the page it redirected to, unless recorded page evidence separates them.
/// </summary>
public static partial class StepPageGrouping
{
    public const double Threshold = 2;
    /// <summary>Hysteresis: a boundary decided earlier is withdrawn only when its score falls below this.</summary>
    public const double Release = 1;
    public const double SamePageContainment = 0.6;
    public const double ReplacedJaccard = 0.3;
    public const double ReplacedContent = 0.4;
    private const int MinimumMarks = 3;

    public sealed record PageBreak(int Index, double Score, string Reason);

    /// <summary>The page number (0-based) of every step, the reason each new page started, and every step's score.</summary>
    public sealed record Pages(IReadOnlyList<int> PageOf, IReadOnlyList<PageBreak> Breaks)
    {
        public IReadOnlyList<double> Scores { get; init; } = [];
        public IReadOnlyList<string> Reasons { get; init; } = [];
    }

    public static Pages Detect(IReadOnlyList<WorkflowStep> steps) => Detect(steps, i => Recorded(steps, i), null);

    /// <summary>The recorded decision between step i-1 and step i when both carry their page (StepPageInfo.Id), else null.</summary>
    internal static bool? Recorded(IReadOnlyList<WorkflowStep> steps, int i) =>
        i > 0 && PageId(steps[i - 1]) is { Length: > 0 } before && PageId(steps[i]) is { Length: > 0 } here ? before != here : null;

    internal static string PageId(WorkflowStep step) => step.Page?.Id ?? "";

    /// <param name="fixedAt">A decision that stands (recorded evidence), or null to score the step.</param>
    /// <param name="held">The decision made earlier for a step that is scored again (hysteresis), or null.</param>
    public static Pages Detect(IReadOnlyList<WorkflowStep> steps, Func<int, bool?>? fixedAt, Func<int, bool?>? held)
    {
        var breaks = new List<PageBreak>();
        var startsPage = new bool[steps.Count];
        var fixedBreak = new bool[steps.Count];
        var scores = new double[steps.Count];
        var reasons = new string[steps.Count];
        Uri? url = null; string tab = "main";
        HashSet<string>? reference = null; string? referenceKey = null;
        var self = new HashSet<string>(StringComparer.Ordinal);
        var submitted = false;
        string lastDoc = ""; var loadSinceDoc = false;
        WorkflowStep? cause = null;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            // A step inside a frame reports the frame's address when the top page cannot be read: never page evidence.
            var here = step.Context?.Frames is { Count: > 0 } ? null : ParseUrl(step.Url);
            var (marks, markKey) = EffectiveMarks(steps, i);
            // Outlines re-keyed with another installation's key (or not re-keyed) cannot be compared: no evidence either way.
            var comparable = marks != null && reference != null && string.Equals(markKey, referenceKey, StringComparison.Ordinal);
            var doc = step.Page?.Doc ?? "";
            var newDocument = doc.Length > 0 && lastDoc.Length > 0 && doc != lastDoc && !loadSinceDoc && !IsNavigation(step);
            if (i == 0)
            {
                startsPage[0] = true; scores[0] = Threshold; reasons[0] = "first step";
                breaks.Add(new(0, Threshold, "first step"));
            }
            else
            {
                var (score, reason) = Score(step, cause, url, here, tab, comparable ? reference : null, comparable ? marks : null, self, submitted, newDocument);
                var fixedDecision = fixedAt?.Invoke(i);
                if (fixedDecision == null && RecentQuestionMatches(steps, i, startsPage))
                {
                    score -= 2;
                    reason = string.IsNullOrEmpty(reason) ? "recent question context kept" : reason + ", recent question context kept";
                }
                scores[i] = score; reasons[i] = reason;
                if (fixedDecision is bool recorded)
                {
                    startsPage[i] = recorded; fixedBreak[i] = true;
                    if (recorded) reason = "recorded page change" + (step.Page?.Reason is { Length: > 0 } why ? " (" + why + ")" : "");
                }
                else startsPage[i] = score >= Threshold || held?.Invoke(i) == true && score >= Release;
                if (startsPage[i]) breaks.Add(new(i, score, reason));
            }
            if (startsPage[i]) { self.Clear(); reference = null; }
            if (step.Fingerprint is { } own) foreach (var mark in own.Self) self.Add(mark);
            if (marks != null) { reference = marks; referenceKey = markKey; }
            if (here != null) url = here;
            tab = string.IsNullOrEmpty(step.Context?.Page) ? tab : step.Context.Page;
            if (doc.Length > 0) { lastDoc = doc; loadSinceDoc = false; }
            else if (IsNavigation(step)) loadSinceDoc = true;
            // "After a submit" lasts until the next step that does something on a page.
            if (step.Fingerprint?.Submit == true) submitted = true;
            else if (!IsNavigation(step) && !IsWait(step)) submitted = false;
            if (!IsNavigation(step) && !IsWait(step)) cause = step;
        }
        // A redirect chain: a page with nothing but recorded page loads, followed directly by another page, is merged into it.
        for (var i = steps.Count - 1; i > 0; i--)
        {
            if (!startsPage[i]) continue;
            var end = i + 1;
            while (end < steps.Count && !startsPage[end]) end++;
            if (end >= steps.Count || fixedBreak[end] || steps[end] is not { Kind: "navigate", Value: "checkpoint" }) continue;
            var onlyLoads = true;
            for (var k = i; k < end; k++) onlyLoads &= steps[k] is { Kind: "navigate", Value: "checkpoint" };
            if (!onlyLoads) continue;
            startsPage[end] = false;
            var merged = breaks.FindIndex(b => b.Index == end);
            if (merged >= 0) breaks.RemoveAt(merged);
            var first = breaks.FindIndex(b => b.Index == i);
            if (first >= 0) breaks[first] = breaks[first] with { Reason = breaks[first].Reason + "; redirected on" };
        }
        var pageOf = new int[steps.Count];
        var page = -1;
        for (var i = 0; i < steps.Count; i++) { if (startsPage[i]) page++; pageOf[i] = Math.Max(page, 0); }
        return new(pageOf, breaks) { Scores = scores, Reasons = reasons.Select(r => r ?? "").ToArray() };
    }

    private static (double Score, string Reason) Score(WorkflowStep step, WorkflowStep? cause, Uri? url, Uri? here, string tab,
        HashSet<string>? reference, HashSet<string>? marks, HashSet<string> self, bool submitted, bool newDocument)
    {
        double score = 0;
        var reasons = new List<string>();
        void Add(double points, string why) { score += points; reasons.Add(why); }
        var sameAddress = url != null && here != null && string.Equals(WithoutFragment(url), WithoutFragment(here), StringComparison.Ordinal);
        if (step.Kind is "navigate" && step.Value != "checkpoint" || step.Kind is "newTab")
        {
            if (!sameAddress) Add(3, "opened an address");
        }
        else if (step.Kind is "switchTab" || !string.IsNullOrEmpty(step.Context?.Page) && !string.Equals(step.Context.Page, tab, StringComparison.Ordinal))
            Add(3, "another tab");
        else if (IsNavigation(step)) Add(1, "page load");
        if (newDocument)
        {
            Add(1, sameAddress ? "new document at the same address" : "new document");
            if (submitted) Add(2, "after a form submission");
        }
        if (url != null && here != null)
        {
            if (!string.Equals(url.GetLeftPart(UriPartial.Authority), here.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                Add(4, "website changed");
            else if (!string.Equals(Pattern(url), Pattern(here), StringComparison.Ordinal)) Add(2, "address changed");
            else if (!sameAddress && !string.Equals(Route(url), Route(here), StringComparison.Ordinal))
            {
                Add(0.5, "only an ID in the address changed");
                if (submitted) Add(3, "after a form submission");
            }
        }
        if (reference is { Count: >= MinimumMarks } && marks is { Count: >= MinimumMarks })
        {
            var before = reference.Where(m => !self.Contains(m)).ToHashSet(StringComparer.Ordinal);
            var after = marks.Where(m => !self.Contains(m) && step.Fingerprint?.Self.Contains(m) != true).ToHashSet(StringComparer.Ordinal);
            if (before.Count >= MinimumMarks && after.Count > 0)
            {
                var shared = before.Count(after.Contains);
                var containment = shared / (double)before.Count;
                var jaccard = shared / (double)(before.Count + after.Count - shared);
                // The questions (headings and fields) without the page's lasting frame (title, Next / Back, landmarks):
                // a wizard keeps its frame while every stage replaces its questions.
                var questions = before.Where(IsQuestion).ToList();
                // A small wizard may have just one heading after excluding its active field/button.
                // Ignoring that sole heading lets unchanged form landmarks hide a complete page replacement.
                double? kept = questions.Count >= 1 ? questions.Count(after.Contains) / (double)questions.Count : null;
                var newQuestions = after.Any(m => IsQuestion(m) && !before.Contains(m));
                if (containment >= SamePageContainment && (kept ?? 1) >= SamePageContainment) Add(-2, "page content kept");
                else if (jaccard < ReplacedJaccard || kept < ReplacedContent && newQuestions)
                {
                    if (InPageChange(step, cause, jaccard < ReplacedJaccard) is { } inside) reasons.Add(inside);
                    else Add(2, "page content replaced" + (cause == null ? "" : " after " + Describe(cause)));
                }
            }
        }
        return (score, string.Join(", ", reasons));
    }

    private static bool IsQuestion(string mark) => mark.StartsWith("h:", StringComparison.Ordinal) || mark.StartsWith("f:", StringComparison.Ordinal);

    /// <summary>Why a replaced outline is a change inside the page, or null when the action before it moved on.</summary>
    private static string? InPageChange(WorkflowStep step, WorkflowStep? cause, bool massive)
    {
        // An outline taken at the end of a scroll (before 0.20.6) shows what the scroll loaded; from 0.20.6 it is taken at its start.
        if (step.Kind == "scroll" && step.Fingerprint?.AtStart != true || cause?.Kind == "scroll") return "content changed while scrolling (same page)";
        if (cause == null) return null;
        if (cause.Fingerprint?.Submit == true) return null;
        if (cause.Kind is "check" or "uncheck" or "select" or "fill" or "type" or "upload" or "move" or "drag"
            || cause.Kind == "key" && cause.Value is not ("Enter" or "NumpadEnter"))
            return "content changed after an answer (same page)";
        if (cause.Kind is "click" or "doubleClick" or "rightClick" && cause.Fingerprint?.TargetKind is "text" or "picker" or "other" && !massive)
            return "content changed after choosing an option (same page)";
        if (cause.Kind == "rightClick") return "content changed after a right-click (same page)";
        return null;
    }

    private static string Describe(WorkflowStep cause) => cause.Kind switch
    {
        "key" => "pressing " + (cause.Value.Length is > 0 and <= 20 ? cause.Value : "a key"),
        "click" or "doubleClick" => cause.Fingerprint?.Submit == true ? "a submit" : "a click",
        _ => cause.Kind
    };

    private static bool IsNavigation(WorkflowStep step) => step.Kind is "navigate" or "newTab" or "back" or "reload";
    private static bool IsWait(WorkflowStep step) => step.Kind is "wait" or "waitFor" or "waitUrl" or "waitText" or "waitHidden";

    /// <summary>
    /// The step's own outline. A recorded page load has none, and the page an address change reports may not have drawn
    /// its new content yet, so a page load takes the outline of the next step on the same page (its own as a fallback).
    /// </summary>
    private static (HashSet<string>? Marks, string? KeyId) EffectiveMarks(IReadOnlyList<WorkflowStep> steps, int index)
    {
        var own = steps[index].Fingerprint is { Marks.Count: > 0 } f ? (f.Marks.ToHashSet(StringComparer.Ordinal), f.KeyId) : ((HashSet<string>?)null, (string?)null);
        if (!IsNavigation(steps[index])) return own;
        for (var i = index + 1; i < steps.Count && i <= index + 5; i++)
        {
            if (IsNavigation(steps[i])) break;
            if (steps[i].Fingerprint is { Marks.Count: > 0 } next) return (next.Marks.ToHashSet(StringComparer.Ordinal), next.KeyId);
        }
        return own;
    }

    // ---------------------------------------------------------------- addresses

    private static Uri? ParseUrl(string? text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "file" ? uri : null;

    private static string WithoutFragment(Uri uri) => uri.GetLeftPart(UriPartial.Query);

    private static readonly HashSet<string> Tracking = new(StringComparer.OrdinalIgnoreCase)
    { "gclid", "fbclid", "msclkid", "dclid", "_ga", "_gl", "mc_cid", "mc_eid", "sid", "sessionid", "jsessionid", "phpsessid", "cb", "_", "t", "ts", "timestamp", "nocache", "ref", "referrer" };

    [GeneratedRegex(@"^(?:\d+|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|(?=[a-z0-9_-]*\d)(?=[a-z0-9_-]*[a-z])[a-z0-9_]{6,}|[a-z0-9]+(?:-[a-z0-9]+)*-\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IdLike();

    /// <summary>A path segment or query value that identifies a record rather than a kind of page.</summary>
    public static bool IsIdLike(string value) => value.Length > 0 && value.Length <= 200 && IdLike().IsMatch(Uri.UnescapeDataString(value));

    /// <summary>Path + query (+ a hash route such as #/checkout), with tracking parameters removed: the exact place.</summary>
    private static string Route(Uri uri) => string.Join("|", Parts(uri, normaliseIds: false));

    /// <summary>
    /// The kind of page: the route with record IDs replaced by "#" (/order/123 and /order/456 → /order/#), query
    /// parameters sorted. Query values that are not IDs stay part of the pattern (?tab=billing differs from ?tab=shipping).
    /// </summary>
    public static string Pattern(Uri uri) => uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant() + string.Join("|", Parts(uri, normaliseIds: true));

    private static IEnumerable<string> Parts(Uri uri, bool normaliseIds)
    {
        var path = uri.AbsolutePath;
        var fragment = uri.Fragment.TrimStart('#');
        if (fragment.StartsWith('/') || fragment.StartsWith("!/", StringComparison.Ordinal)) path = path.TrimEnd('/') + "/" + fragment.TrimStart('!', '/');
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(s => normaliseIds && IsIdLike(s) ? "#" : s.ToLowerInvariant());
        yield return "/" + string.Join("/", segments);
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => { var at = pair.IndexOf('='); return (Key: Uri.UnescapeDataString(at < 0 ? pair : pair[..at]).ToLowerInvariant(), Value: at < 0 ? "" : pair[(at + 1)..]); })
            .Where(p => p.Key.Length > 0 && !Tracking.Contains(p.Key) && !p.Key.StartsWith("utm_", StringComparison.Ordinal))
            .OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal);
        foreach (var (key, value) in query) yield return key + "=" + (normaliseIds && IsIdLike(value) ? "#" : value.ToLowerInvariant());
    }

    // ---------------------------------------------------------------- applying

    /// <summary>What one auto-grouping did, so it can be undone exactly: the groups it created, and every step it put in a
    /// group (step ID → group ID), including steps that joined an existing group (<see cref="Joined"/>).</summary>
    public sealed record Result(IReadOnlyList<StepGroup> Created, IReadOnlyDictionary<string, string> Members)
    {
        public int StepsGrouped => Members.Count;
        public IReadOnlyList<StepGroup> Joined { get; init; } = [];
        public IReadOnlyList<StepGroup>? PreviousGroups { get; init; }
        public IReadOnlyDictionary<string, string>? PreviousMembers { get; init; }
        /// <summary>One line per page boundary found: "step N: reasons (score)", for the Log.</summary>
        public IReadOnlyList<string> Explanation { get; init; } = [];
    }

    /// <summary>
    /// Groups the ungrouped steps by page. Only ungrouped steps are touched (and, when <paramref name="eligible"/> is given,
    /// only those it accepts). An unbroken run of them on one page joins the display-only group right before or after it
    /// when that group's neighbouring step is on the same page (steps recorded or inserted next to a page group);
    /// otherwise it becomes a new group "Page N" with its own colour. Existing members, called groups and every condition
    /// that names a group are left exactly as they were.
    /// </summary>
    public static Result Apply(Workflow workflow, Func<WorkflowStep, bool>? eligible = null, bool joinExisting = true)
    {
        var steps = workflow.Steps;
        var pages = Detect(steps.ToList());
        var created = new List<StepGroup>();
        var joined = new List<StepGroup>();
        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        var number = NextPageNumber(workflow);
        bool Free(int i) => steps[i].GroupId.Length == 0 && eligible?.Invoke(steps[i]) != false;
        StepGroup? current = null; var currentPage = -1;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (!Free(i)) { current = null; continue; }
            if (current == null || pages.PageOf[i] != currentPage)
            {
                StepGroup? join = null;
                if (joinExisting && current == null && i > 0 && pages.PageOf[i - 1] == pages.PageOf[i]) join = DisplayGroup(workflow, steps[i - 1]);
                if (joinExisting && join == null)
                {
                    var end = i;
                    while (end < steps.Count && Free(end) && pages.PageOf[end] == pages.PageOf[i]) end++;
                    if (end < steps.Count && pages.PageOf[end] == pages.PageOf[i]) join = DisplayGroup(workflow, steps[end]);
                }
                if (join != null) { current = join; if (!joined.Contains(join)) joined.Add(join); }
                else
                {
                    var used = workflow.Groups.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    while (used.Contains($"Page {number}")) number++;
                    var before = i > 0 ? Color(workflow, steps[i - 1]) : null;
                    current = new StepGroup { Name = $"Page {number++}", Color = NextPageColor(workflow, before, NextGroupColorAfterRun(workflow, pages, i)) };
                    workflow.Groups.Add(current); created.Add(current);
                }
                currentPage = pages.PageOf[i];
            }
            step.GroupId = current.Id;
            members[step.Id] = current.Id;
        }
        var explanation = pages.Breaks.Where(b => b.Index > 0).Select(b => $"step {b.Index + 1}: {b.Reason} (score {b.Score:0.#})").ToList();
        return new(created, members) { Joined = joined, Explanation = explanation };
    }

    /// <summary>The step's group when it only organises the list (a called group is never joined: that would change replay).</summary>
    private static StepGroup? DisplayGroup(Workflow workflow, WorkflowStep step) =>
        step.GroupId.Length == 0 ? null : workflow.Groups.FirstOrDefault(g => string.Equals(g.Id, step.GroupId, StringComparison.OrdinalIgnoreCase) && g.Run == null);

    private static string? Color(Workflow workflow, WorkflowStep step) =>
        step.GroupId.Length == 0 ? null : workflow.Groups.FirstOrDefault(g => string.Equals(g.Id, step.GroupId, StringComparison.OrdinalIgnoreCase))?.Color;

    /// <summary>The colour of an existing group right after the ungrouped run that starts at <paramref name="start"/>.</summary>
    private static string? NextGroupColorAfterRun(Workflow workflow, Pages pages, int start)
    {
        for (var i = start; i < workflow.Steps.Count; i++)
        {
            if (workflow.Steps[i].GroupId.Length > 0) return Color(workflow, workflow.Steps[i]);
            if (pages.PageOf[i] != pages.PageOf[start]) return null;
        }
        return null;
    }

    /// <summary>One more than the highest "Page N" already used, so numbering continues.</summary>
    public static int NextPageNumber(Workflow workflow)
    {
        var highest = 0;
        foreach (var group in workflow.Groups)
            if (PageName().Match(group.Name.Trim()) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n)) highest = Math.Max(highest, n);
        return highest + 1;
    }

    /// <summary>Rebuilds display groups; called/referenced groups retain their identity and exact membership.</summary>
    public static Result Rebuild(Workflow workflow)
    {
        var previous = workflow.Groups.ToList();
        var membership = workflow.Steps.ToDictionary(s => s.Id, s => s.GroupId, StringComparer.Ordinal);
        var referenced = workflow.Steps.SelectMany(WorkflowLogic.Actions).Where(a => a.Type is "runGroup" or "skipGroup" or "goToGroup")
            .Select(a => a.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var locked = previous.Where(g => g.Run != null || referenced.Contains(g.Id)).Select(g => g.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var firstColor = workflow.Steps.Select(s => previous.FirstOrDefault(g => g.Id == s.GroupId && !locked.Contains(g.Id))?.Color).FirstOrDefault(c => c != null);
        var offset = (PageOrder.ToList().FindIndex(c => string.Equals(c, firstColor, StringComparison.OrdinalIgnoreCase)) + 1) % PageOrder.Count;
        foreach (var step in workflow.Steps) if (!locked.Contains(step.GroupId)) step.GroupId = "";
        workflow.Groups.RemoveAll(g => !locked.Contains(g.Id));
        var result = Apply(workflow, s => !locked.Contains(s.GroupId), joinExisting: false);
        for (var i = 0; i < result.Created.Count; i++) result.Created[i].Color = PageOrder[(offset + i) % PageOrder.Count];
        return result with { PreviousGroups = previous, PreviousMembers = membership };
    }

    [GeneratedRegex(@"^Page (\d{1,6})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageName();

    /// <summary>
    /// The palette visited in steps of five hues (gcd(5, 16) = 1, so every colour is used), so consecutive pages get
    /// clearly different colours instead of neighbouring shades.
    /// </summary>
    public static readonly IReadOnlyList<string> PageOrder = StepGrouping.Palette.ToList();   // already ordered so neighbours differ (0.20.6)

    /// <summary>The least-used colour in <see cref="PageOrder"/>, never the colour of an adjacent group.</summary>
    public static string NextPageColor(Workflow workflow, params string?[] avoid) =>
        PageOrder.Where(c => !avoid.Any(a => string.Equals(a, c, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => workflow.Groups.Count(g => string.Equals(g.Color, c, StringComparison.OrdinalIgnoreCase)))
            .ThenBy(c => PageOrder.ToList().IndexOf(c)).First();

    /// <summary>
    /// Undoes an auto-grouping: the steps it put in a group (still in that group) become ungrouped again, and the groups
    /// it created are removed once empty. Steps that joined an existing group leave it; the group's own steps stay. A
    /// group that has since been made a called group, or that a condition now names, keeps its steps (removing them
    /// would change that reference). Returns how many created groups were removed and how many kept.
    /// </summary>
    public static (int Removed, int Kept) Undo(Workflow workflow, Result result)
    {
        if (result.PreviousGroups is { } previous && result.PreviousMembers is { } membership)
        {
            workflow.Groups.Clear(); workflow.Groups.AddRange(previous);
            foreach (var step in workflow.Steps) if (membership.TryGetValue(step.Id, out var group)) step.GroupId = group;
            return (result.Created.Count, 0);
        }
        var referenced = workflow.Steps.SelectMany(WorkflowLogic.Actions).Where(a => a.Type is "runGroup" or "skipGroup" or "goToGroup")
            .Select(a => a.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Locked(StepGroup group) => group.Run != null || referenced.Contains(group.Id);
        foreach (var group in result.Created.Concat(result.Joined).Where(g => workflow.Groups.Contains(g) && !Locked(g)))
            foreach (var step in workflow.Steps.Where(s => string.Equals(s.GroupId, group.Id, StringComparison.OrdinalIgnoreCase)
                && result.Members.TryGetValue(s.Id, out var into) && string.Equals(into, group.Id, StringComparison.OrdinalIgnoreCase)))
                step.GroupId = "";
        int removed = 0, kept = 0;
        foreach (var group in result.Created)
        {
            if (!workflow.Groups.Contains(group)) continue;
            if (!workflow.Steps.Any(s => string.Equals(s.GroupId, group.Id, StringComparison.OrdinalIgnoreCase))) { workflow.Groups.Remove(group); removed++; }
            else kept++;
        }
        return (removed, kept);
    }

    /// <summary>A group name typed in the steps list: trimmed, 1–200 printable characters; null when refused.</summary>
    public static string? ValidGroupName(string? text)
    {
        var name = (text ?? "").Trim();
        return name.Length is 0 or > 200 || name.Any(char.IsControl) ? null : name;
    }
}

/// <summary>
/// The secret that keys page outlines (PageFingerprint) on this installation. The recorder's marks are plain 32-bit
/// hashes of headings and field names, which anyone could recompute to confirm a guess ("Welcome back, Sam"). Before a
/// recorded step is kept, each mark is replaced by the first 8 hex digits of HMAC-SHA256(key, mark). The key never
/// reaches the page (a page script could read anything given to it): it is 32 random bytes, stored DPAPI-protected
/// (current Windows user) in the app's data folder, created on first use. If it cannot be read, a new one is made:
/// outlines are only compared within workflows on this PC, so the only effect is that older outlines no longer match
/// new ones (grouping then falls back to addresses for that comparison, see KeyId).
/// </summary>
public static class PageOutlineKey
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoWeaver page outline key v1");
    private static readonly object Gate = new();
    private static (string Path, byte[] Key)? _cached;

    public static string DefaultPath => Path.Combine(AppPaths.DataRoot, "page-outline.key");

    /// <summary>This installation's key: read (and cached), or created when missing or unreadable.</summary>
    public static byte[] Load(string? path = null)
    {
        path = Path.GetFullPath(path ?? DefaultPath);
        lock (Gate)
        {
            if (_cached is { } cached && cached.Path == path) return cached.Key;
            byte[]? key = null;
            try
            {
                if (File.Exists(path))
                {
                    var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
                    if (plain.Length == 32) key = plain;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { key = null; }
            if (key == null)
            {
                key = RandomNumberGenerator.GetBytes(32);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var temporary = path + ".tmp";
                    File.WriteAllBytes(temporary, ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser));
                    File.Move(temporary, path, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { /* kept for this session only */ }
            }
            _cached = (path, key);
            return key;
        }
    }

    /// <summary>Checks only: forget the cached key (as if the app had restarted).</summary>
    public static void ForgetCached() { lock (Gate) _cached = null; }

    /// <summary>Checks only: the recorder's plain mark for a source text, exactly as recorder.js fpHash/fpText compute it
    /// (32-bit FNV-1a over UTF-16 code units of the kind letter + text, lower-cased, digits folded to "#").</summary>
    public static string RecorderMark(string token)
    {
        var h = 0x811c9dc5u;
        foreach (var c in token) { h ^= c; h *= 0x01000193u; }
        return token[0] + ":" + h.ToString("x8");
    }

    /// <summary>An identifier of the key (not the key): which outlines can be compared with each other.</summary>
    public static string KeyIdOf(byte[] key) => Mac(key, "autoweaver/page-outline/key-id");

    private static string Mac(byte[] key, string text) => Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)))[..8].ToLowerInvariant();

    /// <summary>"h:1a2b3c4d" → "h:" + the first 8 hex digits of HMAC-SHA256(key, "h:1a2b3c4d"). Equal marks stay equal.</summary>
    public static string Rekey(string mark, byte[] key) => mark[..2] + Mac(key, mark);

    /// <summary>Re-keys a fingerprint that came from the recorder (always: whatever the page sent as KeyId is ignored).</summary>
    public static void Rekey(PageFingerprint fingerprint, byte[] key)
    {
        fingerprint.Marks = fingerprint.Marks.Select(m => Rekey(m, key)).ToList();
        fingerprint.Self = fingerprint.Self.Select(m => Rekey(m, key)).ToList();
        fingerprint.KeyId = KeyIdOf(key);
    }
}
