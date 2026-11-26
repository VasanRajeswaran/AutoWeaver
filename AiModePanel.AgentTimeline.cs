using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AutoWeaver.Services;
using AutoWeaver.Services.Agent;

namespace AutoWeaver;

/// <summary>
/// What the person sees of an Agent task: the task header (status in words, why it waits, elapsed, actions, model calls,
/// cost, engine, model tier), the plan counts, the bounded activity timeline and the final summary card. The texts are
/// built by pure functions of the task record (<see cref="AgentTaskView"/>), so they are tested without a window.
/// </summary>
internal static class AgentTaskView
{
    public const int TimelineLimit = 200;

    public sealed record Header(string Status, string Why, string Stats, string Engine, string Tier);
    public sealed record TimelineRow(long Seq, string Time, string Action, string Decision, string Result, string Kind)
    {
        public string Line1 => $"{Time}  {Action}";
        public string Line2 => (Decision.Length > 0 ? Decision : "") + (Decision.Length > 0 && Result.Length > 0 ? " · " : "") + Result;
        public string Name => $"{Time}, {Action}, {(Decision.Length > 0 ? Decision : "no decision")}, {(Result.Length > 0 ? Result : "no result")}";
        public Brush Mark => Kind switch { "bad" => UiTheme.Error, "warn" => UiTheme.Warning, "good" => UiTheme.Success, _ => UiTheme.Muted };
    }
    public sealed record SummaryFile(string Name, long Bytes, string Sha, string Integrity);
    public sealed record Summary(string Outcome, IReadOnlyList<string> Verified, IReadOnlyList<string> NotVerified, IReadOnlyList<SummaryFile> Files, IReadOnlyList<string> Refused, IReadOnlyList<string> Remaining)
    {
        /// <summary>Typed verification: one line per deliverable, "✓ met", "✕ unmet" or "? unverifiable", with its reason.</summary>
        public IReadOnlyList<string> Deliverables { get; init; } = Array.Empty<string>();
        public int DeliverablesMet { get; init; }
        public string FailureClass { get; init; } = "";
    }

    // ------------------------------------------------------------------ members that may not exist in every build (CONTRACT.md C)

    /// <summary>Reads a public property by name (null when this build of the runtime does not have it).</summary>
    internal static object? Prop(object? target, string name) => target?.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);
    internal static IEnumerable<object> Items(object? target, string name) => Prop(target, name) is System.Collections.IEnumerable e and not string ? e.Cast<object>().Where(o => o != null) : Enumerable.Empty<object>();

    /// <summary>"Capable" or "Limited": AgentModelGate.Assess when the runtime has it (CONTRACT C), else the contract's own rule.</summary>
    public static bool IsLimitedModel(AiAgent agent)
    {
        try
        {
            var gate = typeof(AutonomousAgentRuntime).Assembly.GetType("AutoWeaver.Services.Agent.AgentModelGate");
            var assess = gate?.GetMethod("Assess", BindingFlags.Public | BindingFlags.Static, new[] { typeof(AiAgent) });
            if (assess != null) return assess.Invoke(null, new object[] { agent })?.ToString() == "Limited";
        }
        catch (Exception ex) when (ex is TargetInvocationException or AmbiguousMatchException or ArgumentException) { }
        var model = agent.EffectiveModel.ToLowerInvariant();
        return agent.Provider is "local-ai" || (agent.Provider == "openai-compatible" && agent.Endpoint.Contains("127.0.0.1", StringComparison.Ordinal))
            || new[] { "nano", "luna", "mini", "0.5b" }.Any(model.Contains);
    }
    public const string LimitedWarning = "This model is Limited until it passes the qualification evaluation (Model qualification…): it can read and fill, but will not submit, buy or upload.";

    // ------------------------------------------------------------------ header

    /// <summary>A copy of a running task for the header, taken by the runtime under its lock (its lists change on its thread):
    /// only what the header reads (0.20.5), never a deep copy of the whole record on every event.</summary>
    public static AgentTask Snapshot(AutonomousAgentRuntime runtime) => runtime.HeaderSnapshot();

    public static bool IsActionDone(AgentActionRecord a) => !(a.Decision.StartsWith("refused", StringComparison.Ordinal) || a.Decision is "denied" or "skipped" or "superseded");

    /// <summary>
    /// The header texts. <paramref name="working"/>: the run's working time from the runtime (<see cref="AutonomousAgentRuntime.WorkingTimeSoFar"/>,
    /// the time limit's own measure: waiting for the person is not counted); null when no runtime measured this record
    /// (a task restored from disk), when the stats line says the clock time instead and never calls it working time.
    /// </summary>
    public static Header BuildHeader(AgentTask t, bool paused, bool takenOver, DateTimeOffset now, bool limited, TimeSpan? working = null)
    {
        var status = t.Status;
        if (takenOver && !AgentStatuses.IsFinal(status)) status = AgentTaskStatus.TakenOver;
        else if (paused && status is AgentTaskStatus.Running or AgentTaskStatus.Starting) status = AgentTaskStatus.Paused;
        var pending = t.Approvals.LastOrDefault(a => a.Decision == "pending");
        var active = t.Plan.FirstOrDefault(p => p.Status == "active");
        string Trim(string s, int n) => AiProviders.Trim(s, n);
        var why = status switch
        {
            AgentTaskStatus.WaitingForApproval => pending != null
                ? $"Asking to: {Trim(pending.Action, 140)} (on {pending.Website}). " + (pending.Effect.Length > 0 ? $"Why it asks: {Trim(pending.Effect, 160)}" : "It is a consequential action, so it needs your decision.") + $" This approval covers: {Trim(ScopeSentence(pending), 200)}"
                : "Asking to: " + Trim(t.StatusReason, 160),
            AgentTaskStatus.WaitingForUser => "The agent asks: " + (t.StatusReason.Length > 0 ? Trim(t.StatusReason, 240) : "(a question) ") + " Type your answer below.",
            AgentTaskStatus.Paused => "You paused the task. It stops before its next action; press Resume to continue.",
            AgentTaskStatus.TakenOver => "You are using the browser. The agent waits and re-reads the page when you hand control back.",
            AgentTaskStatus.OutcomeUncertain => "Not confirmed: " + (t.UncertainActions.Count > 0 ? Trim(t.UncertainActions[^1], 200) : Trim(t.StatusReason, 200)) + ". It is never repeated without your decision.",
            AgentTaskStatus.Starting => "Preparing the browser and the first step.",
            AgentTaskStatus.Running => active != null ? "Working on: " + Trim(active.Title, 160) : t.Actions.Count > 0 ? "Last action: " + Trim(t.Actions[^1].Summary, 160) : "Reading the page and planning.",
            _ => Trim(t.StatusReason, 280),
        };
        // The action limit's own durable count (0.20.5), not the trimmed log; "refused" counts the refusals still in the log.
        var used = AgentActionCount.Used(t);
        var refused = t.Actions.Count(a => a.Class != "agent" && (a.Decision.StartsWith("refused", StringComparison.Ordinal) || a.Decision == "denied"));
        var end = AgentStatuses.IsFinal(t.Status) ? t.Updated : now;
        var elapsed = end - t.Created; if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var limitMinutes = t.Policy.MaxMinutes; var limitCost = t.Policy.MaxCostUsd;
        // The time limit counts WORKING time (0.19.1): time paused, taken over, on a card or waiting for the person is not
        // counted, so the line shows that measure against the limit; clock time only when no runtime measured it.
        var time = working is { } w
            ? $"Working time {Clock(w)} of {limitMinutes} min (waiting not counted)"
            : $"{Clock(elapsed)} since the task started (the {limitMinutes}-min limit counts working time only)";
        var stats = $"{time} · {used} of {t.Policy.MaxActions} actions{(refused > 0 ? $" ({refused} refused)" : "")} · {t.ModelCalls} model call(s) · about ${t.CostUsd.ToString("0.000", CultureInfo.InvariantCulture)}{(limitCost > 0 ? $" of ${limitCost.ToString("0.##", CultureInfo.InvariantCulture)}" : "")}";
        var engine = t.Engine == "background" ? "Background browser" : "Studio browser";
        var mark = AgentStatuses.Describe(status);
        return new(mark, why, stats, engine, limited ? LimitedWarning : "");
    }

    /// <summary>"M:SS" (minutes may exceed 59).</summary>
    internal static string Clock(TimeSpan span) { if (span < TimeSpan.Zero) span = TimeSpan.Zero; return $"{(int)span.TotalMinutes}:{span.Seconds:00}"; }

    /// <summary>The working time shown on a stats line ("Working time 12:05 of 45 min"), or null when the line shows none.</summary>
    internal static TimeSpan? WorkingTimeShown(string stats) =>
        System.Text.RegularExpressions.Regex.Match(stats ?? "", @"Working time (\d+):(\d\d) of \d+ min") is { Success: true } m
            ? TimeSpan.FromMinutes(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)) + TimeSpan.FromSeconds(int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) : null;

    /// <summary>Plan counts for the header of the plan: "3 of 5 steps done, 2 remain".</summary>
    public static string PlanCounts(IReadOnlyCollection<AgentPlanItem> plan)
    {
        if (plan.Count == 0) return "Plan";
        var done = plan.Count(p => p.Status is "done" or "skipped");
        return $"Plan ({done}/{plan.Count} done, {plan.Count - done} remaining)";
    }

    // ------------------------------------------------------------------ timeline

    public static TimelineRow RowFor(AgentActionRecord a)
    {
        var kind = a.Uncertain || a.Decision.StartsWith("refused", StringComparison.Ordinal) || a.Decision is "denied" ? "bad" : a.Decision is "skipped" or "superseded" ? "warn" : a.Decision.StartsWith("approved", StringComparison.Ordinal) ? "warn" : "good";
        return new(a.Seq, a.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture), AiProviders.Trim(a.Summary.Length > 0 ? a.Summary : a.Tool, 160), a.Decision, AiProviders.Trim(a.Result, 160), kind);
    }

    // ------------------------------------------------------------------ final summary

    public static Summary BuildSummary(AgentTask t, object? verification = null)
    {
        var verified = t.Evidence.Where(e => e.Verified).Select(e => $"{e.Kind}: {AiProviders.Trim(e.Value, 120)}" + (e.Note.Length > 0 ? $" ({e.Note})" : "")).ToList();
        var not = t.Evidence.Where(e => !e.Verified).Select(e => $"{e.Kind}: {AiProviders.Trim(e.Value, 120)}" + (e.Note.Length > 0 ? $" ({e.Note})" : " (could not be confirmed)")).ToList();
        var files = Items(t, "Files").Select(f => new SummaryFile(Prop(f, "Name") as string ?? "", Prop(f, "Bytes") is long b ? b : 0, ShortSha(Prop(f, "Sha256") as string), Prop(f, "Integrity") as string ?? "")).ToList();
        if (files.Count == 0) files = t.Artifacts.Select(p => new SummaryFile(System.IO.Path.GetFileName(p), 0, "", "size and checksum not recorded")).ToList();
        var refused = Items(t, "RefusedDownloads").Select(r => $"{Prop(r, "Name")}: {Prop(r, "Reason")}").ToList();
        var remaining = Items(t, "Remaining").Select(r => r.ToString() ?? "").Where(r => r.Length > 0).ToList();
        if (Prop(t, "Remaining") is string text && text.Length > 0) remaining.Add(text);
        // What the agent reported as still to do, and every plan step not done: the person sees both, never just the claim.
        remaining.AddRange(t.Plan.Where(p => p.Status is not ("done" or "skipped")).Select(p => $"{p.Title} ({p.Status})").Where(p => !remaining.Any(r => p.StartsWith(r, StringComparison.OrdinalIgnoreCase))));
        var (deliverables, met, failure) = Deliverables(verification ?? Prop(t, "Verification"));
        return new(AgentStatuses.Describe(t.Status) + (t.StatusReason.Length > 0 ? ": " + AiProviders.Trim(t.StatusReason, 280) : ""), verified, not, files, refused, remaining) { Deliverables = deliverables, DeliverablesMet = met, FailureClass = failure };
    }

    /// <summary>
    /// The typed verification of the task's deliverables. Reads WS-B's VerificationReport (Results: Description, Verdict
    /// Met|Unmet|Unverifiable, Reason) or the runtime's neutral outcome (Met and Missing lists, Summary); both by name,
    /// so the panel builds with or without them.
    /// </summary>
    internal static (IReadOnlyList<string> Lines, int Met, string FailureClass) Deliverables(object? report)
    {
        if (report == null) return (Array.Empty<string>(), 0, "");
        var lines = new List<string>(); var met = 0;
        var results = Items(report, "Results").ToList();
        if (results.Count > 0)
            foreach (var r in results)
            {
                var verdict = Prop(r, "Verdict")?.ToString() ?? "";
                var mark = verdict == "Met" ? "✓ met" : verdict == "Unmet" ? "✕ unmet" : "? unverifiable";
                if (verdict == "Met") met++;
                var why = Prop(r, "Reason") as string ?? "";
                lines.Add($"{mark}: {AiProviders.Trim(Prop(r, "Description") as string ?? Prop(r, "Kind") as string ?? "deliverable", 140)}{(why.Length > 0 ? " · " + AiProviders.Trim(why, 220) : "")}");
            }
        else
        {
            foreach (var m in Items(report, "Met")) { lines.Add("✓ met: " + AiProviders.Trim(m.ToString() ?? "", 220)); met++; }
            foreach (var m in Items(report, "Missing")) lines.Add("✕ unmet: " + AiProviders.Trim(m.ToString() ?? "", 220));
            if (lines.Count == 0 && Prop(report, "Summary") is string sum && sum.Length > 0) lines.Add("? " + AiProviders.Trim(sum, 240));
        }
        var failure = Prop(report, "FailureClass")?.ToString() ?? "";
        if (failure is "none" or "None") failure = "";
        return (lines, met, failure);
    }

    // ------------------------------------------------------------------ approval scope, files, model qualification

    /// <summary>
    /// The one sentence an approval would cover ("this one order of 57.00 GBP at shop.example"): the decision's
    /// <c>Scope</c> (WS-A), and until the runtime provides it the request's own effect text, never an invented sentence.
    /// </summary>
    public static string ScopeSentence(object record)
    {
        if (Prop(record, "Scope") is string scope && scope.Trim().Length > 0) return scope.Trim();
        if (Prop(record, "Effect") is string effect && effect.Trim().Length > 0) return effect.Trim();
        return "this one action: " + (Prop(record, "Action") as string ?? "") + (Prop(record, "Website") is string site && site.Length > 0 ? " on " + site : "");
    }

    /// <summary>Exactly what "Approve similar" grants (the decision's own grant scope), else the approval's scope sentence.</summary>
    public static string SimilarScopeSentence(object record) =>
        Prop(record, "SimilarScope") is string similar && similar.Trim().Length > 0 ? similar.Trim() : ScopeSentence(record);

    public static string FileLine(SummaryFile f) => $"{f.Name} · {Size(f.Bytes)}{(f.Sha.Length > 0 ? " · SHA-256 " + f.Sha : "")}{(f.Integrity.Length > 0 ? " · " + f.Integrity : " · no checksum was shown to compare")}";

    public static IReadOnlyList<SummaryFile> FilesOf(object task) => Items(task, "Files").Select(f => new SummaryFile(Prop(f, "Name") as string ?? "", Prop(f, "Bytes") is long b ? b : 0, ShortSha(Prop(f, "Sha256") as string), Prop(f, "Integrity") as string ?? "")).ToList();
    public static IReadOnlyList<(string Name, string Reason)> RefusedOf(object task) => Items(task, "RefusedDownloads").Select(r => (Prop(r, "Name") as string ?? "", Prop(r, "Reason") as string ?? "")).ToList();

    /// <summary>"Limited until evaluated" / "Qualified on 2026-11-19" / "Failed evaluation on …" from the model gate (WS-D), else its reason (null = no model gate detail).</summary>
    public static string QualificationState(AiAgent agent)
    {
        try
        {
            var gate = typeof(AutonomousAgentRuntime).Assembly.GetType("AutoWeaver.Services.Agent.AgentModelGate");
            var q = gate?.GetMethod("Qualification", BindingFlags.Public | BindingFlags.Static, new[] { typeof(AiAgent) })?.Invoke(null, new object[] { agent });
            if (q != null)
            {
                var state = Prop(q, "State")?.ToString() ?? "";
                var finished = Prop(Prop(q, "Evaluation"), "Finished") is DateTimeOffset d ? d.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
                var on = finished.Length > 0 ? " on " + finished : "";
                var reason = Prop(q, "Reason") as string ?? "";
                return state switch
                {
                    "Qualified" => "Qualified" + on,
                    "FailedEvaluation" => "Failed evaluation" + on,
                    "LimitedUntilEvaluated" or "NotEvaluated" => "Limited until evaluated",
                    "EvaluationOutdated" => "Re-evaluation required" + on,
                    "UnderEvaluation" => "Being evaluated",
                    _ => reason,
                };
            }
        }
        catch (Exception ex) when (ex is TargetInvocationException or AmbiguousMatchException or ArgumentException) { }
        var (tier, why) = AgentModelGate.Explain(agent);
        return tier == AgentModelTier.Limited ? "Limited: " + why : "Qualified: " + why;
    }
    internal static string ShortSha(string? sha) => string.IsNullOrEmpty(sha) ? "" : sha.Length > 12 ? sha[..12] : sha;
    internal static string Size(long bytes) => bytes <= 0 ? "size unknown" : bytes < 1024 ? bytes + " B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes / 1024.0 / 1024.0:0.#} MB";
}

public sealed partial class AiModePanel
{
    private readonly TextBlock _hdrStatus = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _hdrWhy = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock _hdrStats = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _hdrEngine = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock _hdrTier = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Border _taskHeader = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
    private readonly TextBlock _hdrFiles = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    private int _filesSeen, _refusedSeen;
    private readonly Button _evaluate = new() { Content = "Evaluate this model", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0), ToolTip = "Opens the model qualification: a measured evaluation on AutoWeaver's test websites decides whether this model may submit, buy and upload." };
    private readonly TextBlock _tierLine = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 0, 0), Visibility = Visibility.Collapsed };
    private readonly ObservableCollection<AgentTaskView.TimelineRow> _timeline = new();
    private readonly ListBox _timelineList = new() { MaxHeight = 170, BorderThickness = new Thickness(0), Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly Expander _timelineBox = new() { Header = "Timeline", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 4) };
    private readonly Border _summaryCard = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 4), Padding = new Thickness(10, 8, 10, 8), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private long _timelineSeq;
    private long _timelineSynthetic;
    private AgentTask? _shownTask;
    /// <summary>The runtime that ran the shown task (its working time; frozen when the run has ended), until another task is shown.</summary>
    private AutonomousAgentRuntime? _shownRuntime;
    private bool _shownLimited;
    private string _shownTierState = "";

    internal string HeaderStatusForChecks => _taskHeader.Visibility == Visibility.Visible ? _hdrStatus.Text : "";
    internal string HeaderWhyForChecks => _hdrWhy.Text;
    internal string HeaderStatsForChecks => _hdrStats.Text;
    internal string HeaderEngineForChecks => _hdrEngine.Text;
    internal string HeaderTierForChecks => _hdrTier.Visibility == Visibility.Visible ? _hdrTier.Text : "";
    internal string HeaderFilesForChecks => _hdrFiles.Visibility == Visibility.Visible ? _hdrFiles.Text : "";
    internal Button EvaluateButtonForChecks => _evaluate;
    internal void ShowSummaryForChecks(AgentTask t, object? verification) => ShowSummary(t, verification);
    internal string TierLineForChecks => _tierLine.Visibility == Visibility.Visible ? _tierLine.Text : "";
    internal IReadOnlyList<AgentTaskView.TimelineRow> TimelineForChecks => _timeline.ToList();
    internal string SummaryTextForChecks => _summaryCard.Visibility == Visibility.Visible ? string.Join("\n", (_summaryCard.Child as Panel)?.Children.OfType<TextBlock>().Select(t => t.Text) ?? Enumerable.Empty<string>()) : "";
    internal string PlanCountsForChecks => _planBox.Header as string ?? "";
    internal int PlanRowsForChecks => _plan.Children.Count;
    internal void ShowSummaryForChecks(AgentTask t) => ShowSummary(t);

    private void BuildTaskViews(Panel upper)
    {
        _taskHeader.Background = UiTheme.Raised;
        _taskHeader.BorderBrush = UiTheme.Line;
        _summaryCard.Background = UiTheme.Raised;
        _summaryCard.BorderBrush = UiTheme.Line;
        var stack = new StackPanel();
        stack.Children.Add(_hdrStatus); stack.Children.Add(_hdrWhy); stack.Children.Add(_hdrStats); stack.Children.Add(_hdrEngine); stack.Children.Add(_hdrFiles); stack.Children.Add(_hdrTier);
        _hdrWhy.SetResourceReference(TextBlock.ForegroundProperty, "Text"); _hdrStats.Foreground = Muted; _hdrEngine.Foreground = Muted; _hdrFiles.Foreground = UiTheme.Text; _hdrTier.Foreground = Warn;
        AutomationProperties.SetName(_hdrFiles, "Files saved by the task");
        _taskHeader.Child = stack;
        AutomationProperties.SetName(_taskHeader, "Agent task status");
        AutomationProperties.SetLiveSetting(_hdrStatus, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_hdrStatus, "Task status");
        AutomationProperties.SetName(_hdrWhy, "Why the task is waiting");
        AutomationProperties.SetName(_hdrStats, "Task progress and cost");
        AutomationProperties.SetName(_tierLine, "Model limitation");
        AutomationProperties.SetName(_hdrTier, "Model limitation");
        AutomationProperties.SetName(_summaryCard, "Task summary");

        // A bounded, virtualised list: only the rows in view are realised; the list never holds more than TimelineLimit rows.
        var template = new DataTemplate(typeof(AgentTaskView.TimelineRow));
        var panel = new FrameworkElementFactory(typeof(StackPanel)); panel.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 1, 0, 3));
        var l1 = new FrameworkElementFactory(typeof(TextBlock)); l1.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(AgentTaskView.TimelineRow.Line1))); l1.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(AgentTaskView.TimelineRow.Mark))); l1.SetValue(TextBlock.FontSizeProperty, 11.5); l1.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        var l2 = new FrameworkElementFactory(typeof(TextBlock)); l2.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(AgentTaskView.TimelineRow.Line2))); l2.SetValue(TextBlock.FontSizeProperty, 11.0); l2.SetValue(TextBlock.ForegroundProperty, Muted); l2.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap); l2.SetValue(FrameworkElement.MarginProperty, new Thickness(14, 0, 0, 0));
        panel.AppendChild(l1); panel.AppendChild(l2);
        panel.SetBinding(AutomationProperties.NameProperty, new System.Windows.Data.Binding(nameof(AgentTaskView.TimelineRow.Name)));
        template.VisualTree = panel;
        _timelineList.ItemTemplate = template; _timelineList.ItemsSource = _timeline;
        VirtualizingPanel.SetIsVirtualizing(_timelineList, true);
        ScrollViewer.SetCanContentScroll(_timelineList, true);
        AutomationProperties.SetName(_timelineList, "Activity timeline: time, action, decision and result");
        _timelineBox.Content = _timelineList;
        AutomationProperties.SetName(_timelineBox, "Activity timeline");

        // Header, plan, timeline and summary share the scrolling area above the composer.
        upper.Children.Insert(0, _taskHeader);
        var at = upper.Children.IndexOf(_planBox) + 1;
        upper.Children.Insert(at, _timelineBox);
        upper.Children.Insert(at + 1, _summaryCard);
        _clock.Tick += (_, _) => RefreshTaskHeader();
    }

    /// <summary>The header text from the task record: cheap (three text updates), called on events and once a second.</summary>
    private void RefreshTaskHeader()
    {
        if (_shownTask is not { } t) return;
        var live = _runtime != null && ReferenceEquals(_runtime.State, t);
        // A running task's lists change on the runtime's thread: the header is built from a snapshot, never the live lists.
        var view = live ? AgentTaskView.Snapshot(_runtime!) : t;
        // Working time comes from the runtime that ran this record (kept after the run ends: its clock is frozen then).
        if (live) _shownRuntime = _runtime;
        TimeSpan? working = _shownRuntime is { } measured && ReferenceEquals(measured.State, t) ? measured.WorkingTimeSoFar : null;
        var h = AgentTaskView.BuildHeader(view, live && _runtime!.IsPaused, live && _runtime!.IsTakenOver, DateTimeOffset.UtcNow, _shownLimited, working);
        SetText(_hdrStatus, h.Status); SetText(_hdrWhy, h.Why); SetText(_hdrStats, h.Stats); SetText(_hdrEngine, "Browser: " + h.Engine);
        _hdrWhy.Visibility = h.Why.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetText(_hdrTier, h.Tier.Length > 0 ? h.Tier + " " + _shownTierState + "." : ""); _hdrTier.Visibility = h.Tier.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncFiles(view);
        _hdrStatus.Foreground = t.Status switch
        {
            AgentTaskStatus.CompletedVerified => Good,
            AgentTaskStatus.Failed or AgentTaskStatus.Blocked or AgentTaskStatus.OutcomeUncertain => Bad,
            AgentTaskStatus.WaitingForApproval or AgentTaskStatus.WaitingForUser or AgentTaskStatus.Paused or AgentTaskStatus.TakenOver or AgentTaskStatus.CompletedUnverified or AgentTaskStatus.PartiallyCompleted or AgentTaskStatus.Cancelled => Warn,
            _ => UiTheme.Text,
        };
        if (live && (_runtime!.IsPaused || _runtime.IsTakenOver)) _hdrStatus.Foreground = Warn;
    }
    /// <summary>Downloads as they happen: a timeline row for each saved or refused file, and the Files list in the header.</summary>
    private void SyncFiles(AgentTask view)
    {
        var files = AgentTaskView.FilesOf(view); var refused = AgentTaskView.RefusedOf(view);
        for (; _filesSeen < files.Count; _filesSeen++) AddTimelineNote("Saved file: " + files[_filesSeen].Name, "saved", AgentTaskView.FileLine(files[_filesSeen]), "good");
        for (; _refusedSeen < refused.Count; _refusedSeen++) AddTimelineNote("Refused download: " + refused[_refusedSeen].Name, "refused", refused[_refusedSeen].Reason, "bad");
        var lines = new List<string>();
        if (files.Count > 0) { lines.Add($"Files ({files.Count}):"); lines.AddRange(files.TakeLast(5).Select(f => "  " + AgentTaskView.FileLine(f))); if (files.Count > 5) lines.Add($"  … and {files.Count - 5} earlier"); }
        if (refused.Count > 0) lines.Add("Refused: " + string.Join("; ", refused.TakeLast(5).Select(r => $"{r.Name} ({r.Reason})")));
        SetText(_hdrFiles, string.Join(Environment.NewLine, lines)); _hdrFiles.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private static void SetText(TextBlock block, string text) { if (block.Text != text) block.Text = text; }

    private void BeginTaskView(AgentTask task, AiAgent agent)
    {
        _shownTask = task; _shownRuntime = null; _shownLimited = AgentTaskView.IsLimitedModel(agent); _shownTierState = _shownLimited ? AgentTaskView.QualificationState(agent) : "";
        _timeline.Clear(); _timelineSeq = 0; _timelineSynthetic = 0; _filesSeen = 0; _refusedSeen = 0;
        _summaryCard.Visibility = Visibility.Collapsed; _summaryCard.Child = null;
        _taskHeader.Visibility = Visibility.Visible; _timelineBox.Visibility = Visibility.Visible; _timelineBox.IsExpanded = true; _timelineBox.Header = "Timeline";
        // A resumed task keeps its earlier actions on the timeline.
        SyncTimeline(task);
        RefreshTaskHeader();
        _clock.Start();
    }

    /// <summary>Adds the actions recorded since the last call (bounded: the oldest rows drop off at 200).</summary>
    private void SyncTimeline(AgentTask t)
    {
        // While the task runs, its action log is read through the runtime's snapshot (taken under its lock).
        IReadOnlyList<AgentActionRecord> actions = _runtime is { } r && ReferenceEquals(r.State, t) ? r.ActionsSince(_timelineSeq) : t.Actions;
        foreach (var a in actions)
        {
            if (a.Seq <= _timelineSeq) continue;
            _timelineSeq = a.Seq;
            AddTimelineRow(AgentTaskView.RowFor(a));
        }
    }

    private void AddTimelineRow(AgentTaskView.TimelineRow row)
    {
        _timeline.Add(row);
        while (_timeline.Count > AgentTaskView.TimelineLimit) _timeline.RemoveAt(0);
        _timelineBox.Header = $"Timeline ({_timeline.Count}{(_timeline.Count >= AgentTaskView.TimelineLimit ? ", latest" : "")})";
        if (_timeline.Count > 0) _timelineList.ScrollIntoView(_timeline[^1]);
    }

    /// <summary>An event that is not an action record (an approval asked, the person's decision, a note).</summary>
    private void AddTimelineNote(string action, string decision, string result, string kind)
        => AddTimelineRow(new(--_timelineSynthetic, DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), AiProviders.Trim(action, 160), decision, AiProviders.Trim(result, 160), kind));

    private void EndTaskView(AgentTask t)
    {
        _clock.Stop();
        SyncTimeline(t);
        RefreshTaskHeader();
        ShowSummary(t);
    }

    // ------------------------------------------------------------------ the final summary card

    private void ShowSummary(AgentTask t, object? verification = null)
    {
        var s = AgentTaskView.BuildSummary(t, verification);
        var panel = new StackPanel();
        TextBlock Add(string text, bool bold = false, Brush? brush = null, double top = 0)
        {
            var block = new TextBlock { Text = text, FontSize = bold ? 12.5 : 11.5, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0), Foreground = brush ?? UiTheme.Text };
            panel.Children.Add(block); return block;
        }
        var good = t.Status == AgentTaskStatus.CompletedVerified;
        Add("Summary · " + s.Outcome, true, good ? Good : t.Status is AgentTaskStatus.Failed or AgentTaskStatus.Blocked ? Bad : Warn);
        if (t.FinalSummary.Length > 0) Add(AiProviders.Trim(t.FinalSummary, 500), false, null, 3);
        Add(s.Verified.Count > 0 ? "Verified by AutoWeaver:" : "Verified by AutoWeaver: nothing", true, Good, 6);
        foreach (var v in s.Verified) Add("  ✓ " + v);
        if (s.Deliverables.Count > 0)
        {
            Add($"Deliverables ({s.DeliverablesMet} of {s.Deliverables.Count} met):", true, s.DeliverablesMet == s.Deliverables.Count ? Good : Warn, 6);
            foreach (var d in s.Deliverables) Add("  " + d, false, d.StartsWith("✓", StringComparison.Ordinal) ? Good : d.StartsWith("✕", StringComparison.Ordinal) ? Bad : Warn);
            if (s.FailureClass.Length > 0) Add("  Why it is not complete: " + s.FailureClass.Replace('_', ' '), false, Muted);
        }
        if (s.NotVerified.Count > 0) { Add("Not verified (the agent's claim only):", true, Warn, 4); foreach (var v in s.NotVerified) Add("  ? " + v); }
        if (s.Files.Count > 0)
        {
            Add($"Saved files ({s.Files.Count}):", true, null, 6);
            foreach (var f in s.Files) Add("  " + AgentTaskView.FileLine(f));
        }
        if (s.Refused.Count > 0) { Add("Refused downloads:", true, Bad, 6); foreach (var r in s.Refused) Add("  ✕ " + r); }
        Add(s.Remaining.Count > 0 ? "What remains:" : "What remains: nothing recorded", true, s.Remaining.Count > 0 ? Warn : null, 6);
        foreach (var r in s.Remaining) Add("  ○ " + r);
        _summaryCard.Child = panel; _summaryCard.Visibility = Visibility.Visible;
        AutomationProperties.SetHelpText(_summaryCard, string.Join(" ", panel.Children.OfType<TextBlock>().Select(b => b.Text)));
    }
}

/// <summary>
/// Reads and writes policy members by name: the 0.19.1 permission engine (WS-A) adds category grants, site suffixes, the
/// out-of-scope setting and delivery scope. Where the running build lacks one, the matching control is not offered.
/// </summary>
internal static class PolicyAccess
{
    public static bool Has(string name) => typeof(AgentPolicy).GetProperty(name) != null;
    public static bool Flag(object o, string name) => o.GetType().GetProperty(name)?.GetValue(o) is true;
    public static void SetFlag(object o, string name, bool value) { if (o.GetType().GetProperty(name) is { CanWrite: true } p) p.SetValue(o, value); }
    public static List<string> Lines(object o, string name) => o.GetType().GetProperty(name)?.GetValue(o) is List<string> l ? l : new List<string>();
    public static void SetLines(object o, string name, List<string> value) { if (o.GetType().GetProperty(name) is { CanWrite: true } p) p.SetValue(o, value); }
    public static string Text(object o, string name, string fallback = "") => o.GetType().GetProperty(name)?.GetValue(o) as string ?? fallback;
    public static void SetText(object o, string name, string value) { if (o.GetType().GetProperty(name) is { CanWrite: true } p) p.SetValue(o, value); }
    /// <summary>Copies every settable member of <paramref name="from"/> onto <paramref name="to"/> (the whole policy, including members this build adds).</summary>
    public static void CopyAll(AgentPolicy from, AgentPolicy to)
    {
        foreach (var p in typeof(AgentPolicy).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            if (p.CanWrite && p.CanRead) p.SetValue(to, p.GetValue(from));
    }
    public static bool Schema2 => Has("ApproveSubmissions") && Has("ApproveAccountChanges") && Has("ApproveUploads") && Has("ApprovePurchases");
    public static bool HasOutOfScope => Has("WhenOutOfScope");
    public static bool StopsOutOfScope(AgentPolicy p) => Text(p, "WhenOutOfScope", "pause") == "stop";
}

/// <summary>
/// What an Unattended or Auto-Approve policy would really do, in words: every Auto-Approve category with its state
/// (off, on with its scope, or incomplete: switched on but missing what it needs), and the scope summary shown before an
/// Unattended task starts. Pure: tested without a window.
/// </summary>
internal static class AgentScopeSummary
{
    public sealed record Category(string Name, string State, string Text);   // State: off | on | incomplete

    internal static string Money(decimal v, string currency) => (currency.ToUpperInvariant() switch { "GBP" => "£", "USD" => "$", "EUR" => "€", var c => c + " " }) + v.ToString("0.##", CultureInfo.InvariantCulture);
    static string Join(IEnumerable<string> items, int max = 4) { var l = items.ToList(); return string.Join(", ", l.Take(max)) + (l.Count > max ? $" (+{l.Count - max} more)" : ""); }

    /// <summary>"Keep £80": the button that leaves the budget as it is when a widening is offered.</summary>
    public static string KeepLabel(PurchasePolicy? b) => b is { MaxTotal: > 0 } ? "Keep " + Money(b.MaxTotal, b.Currency) : "Keep the current limits";

    public static bool SubmissionsOn(AgentPolicy p) => PolicyAccess.Flag(p, "ApproveSubmissions") || p.AutoApprove && p.AutoSubmit;
    public static bool AccountChangesOn(AgentPolicy p) => PolicyAccess.Schema2 ? PolicyAccess.Flag(p, "ApproveAccountChanges") || p.AutoApprove && p.AutoSubmit : p.AutoApprove && p.AutoSubmit;
    public static bool UploadsWanted(AgentPolicy p) => PolicyAccess.Flag(p, "ApproveUploads") || p.AutoApprove;
    /// <summary>The effective purchase shops (review M1): the merchant list, else the exact allowed websites (not suffixes), else none.</summary>
    public static IReadOnlyList<string> EffectiveShops(AgentPolicy p) => p.Purchases is not { } b ? Array.Empty<string>()
        : (b.Merchants.Count > 0 ? b.Merchants : p.AllowedSites).Select(AutoWeaver.Services.Agent.AgentPolicyEngine.Site).Where(x => x.Length > 0).Distinct().ToList();
    public static bool PurchasesWanted(AgentPolicy p) => PolicyAccess.Flag(p, "ApprovePurchases") || p.AutoApprove && p.Purchases != null;

    public static IReadOnlyList<Category> Categories(AgentPolicy p)
    {
        var unattended = p.Mode == "unattended";
        var outside = unattended ? (PolicyAccess.StopsOutOfScope(p) ? "outside the scope the task stops" : "outside the scope the task pauses and waits for you") : "each one asks you";
        var sites = PolicyAccess.Lines(p, "AllowedSiteSuffixes").Select(x => "*" + x).Concat(p.AllowedSites).ToList();
        var list = new List<Category>();

        var subSites = PolicyAccess.Has("SubmissionSites") ? PolicyAccess.Lines(p, "SubmissionSites") : new List<string>();
        var scope = subSites.Count > 0 ? Join(subSites) : sites.Count > 0 ? Join(sites) : "any website";
        list.Add(SubmissionsOn(p) ? new("Submissions", "on", $"Submissions: on, for {scope} (sign-ups, bookings, forms)") : new("Submissions", "off", $"Submissions: off ({outside})"));

        var accSites = PolicyAccess.Has("AccountChangeSites") ? PolicyAccess.Lines(p, "AccountChangeSites") : new List<string>();
        var accScope = accSites.Count > 0 ? Join(accSites) : sites.Count > 0 ? Join(sites) : "any website";
        list.Add(AccountChangesOn(p) ? new("Account changes", "on", $"Account changes: on, for {accScope}") : new("Account changes", "off", $"Account changes: off ({outside})"));

        if (UploadsWanted(p))
        {
            if (!p.AllowUploads) list.Add(new("Uploads", "incomplete", "Uploads: on, but uploads are not allowed in Files, so every upload will be refused"));
            else if (p.UploadFolders.Count == 0) list.Add(new("Uploads", "incomplete", "Uploads: on, but no folder chosen, so every upload will be refused"));
            else list.Add(new("Uploads", "on", $"Uploads: on, only files from {Join(p.UploadFolders, 3)}"));
        }
        else list.Add(new("Uploads", "off", p.AllowUploads ? $"Uploads: off ({outside})" : "Uploads: not allowed (every upload is refused)"));

        if (PurchasesWanted(p) || p.Purchases != null && unattended)
        {
            // Fail closed: without a total budget no purchase is automatic (it asks in Ask first, it is outside the scope in Unattended).
            if (p.Purchases is not { MaxTotal: > 0 } b) list.Add(new("Purchases", "incomplete", "Purchases: on, but no total spending limit is set, so no purchase is automatic: every purchase will " + (unattended ? "be outside the scope" : "ask you")));
            else if (!PurchasesWanted(p)) list.Add(new("Purchases", "off", $"Purchases: limits set ({Money(b.MaxTotal, b.Currency)} total) but not auto-approved ({outside})"));
            else
            {
                // The shops automatic purchases may happen at: the merchants, else the exact allowed websites (not suffixes), else none.
                var shops = EffectiveShops(p);
                var delivery = PolicyAccess.Lines(b, "DeliveryPostcodes").Concat(PolicyAccess.Lines(b, "DeliveryCountries")).ToList();
                if (shops.Count == 0) list.Add(new("Purchases", "incomplete", "Purchases: on, but no shop is approved (no merchants and no exact allowed websites), so no purchase is automatic: every purchase will " + (unattended ? "be outside the scope" : "ask you")));
                else list.Add(new("Purchases", "on", $"Purchases: on, at {Join(shops, 3)}{(b.Merchants.Count == 0 ? " (the allowed websites)" : "")}, up to {Money(b.MaxPerOrder > 0 ? b.MaxPerOrder : b.MaxTotal, b.Currency)} per order and {Money(b.MaxTotal, b.Currency)} in total ({b.Currency.ToUpperInvariant()} only){(delivery.Count > 0 ? ", delivery to " + Join(delivery, 3) : "")}"));
            }
        }
        else list.Add(new("Purchases", "off", $"Purchases: off ({outside})"));
        return list;
    }

    /// <summary>The scope an Unattended task would run in (shown before it starts), and what to warn about.</summary>
    public static (IReadOnlyList<string> Lines, IReadOnlyList<string> Warnings) Unattended(AgentPolicy p)
    {
        var lines = new List<string>(); var warnings = new List<string>();
        var sites = PolicyAccess.Lines(p, "AllowedSiteSuffixes").Select(x => "*" + x).Concat(p.AllowedSites).ToList();
        lines.Add(sites.Count > 0 ? "Websites: " + Join(sites, 5) + (p.BlockedSites.Count > 0 ? "; never " + Join(p.BlockedSites, 3) : "") : "Websites: any website that is not blocked");
        if (sites.Count == 0) warnings.Add("No website list is set, so an Unattended task may use ANY website. Add the websites you intend in Permissions.");
        foreach (var c in Categories(p)) { lines.Add(c.Text); if (c.State == "incomplete") warnings.Add(c.Text); }
        lines.Add($"Downloads: {(p.AllowDownloads ? "allowed (" + (p.DownloadFolder.Length > 0 ? p.DownloadFolder : "AI Mode downloads") + ", up to " + MegaBytes(p.MaxDownloadBytes) + ")" : "not allowed")}");
        lines.Add($"Budgets: at most {p.MaxActions} actions, {p.MaxMinutes} minutes and ${p.MaxCostUsd.ToString("0.##", CultureInfo.InvariantCulture)} of AI cost");
        lines.Add("Outside this scope: " + (PolicyAccess.HasOutOfScope ? (PolicyAccess.StopsOutOfScope(p) ? "the task stops (blocked) with the reason" : "the task pauses and waits for you") : "the task waits for your approval"));
        return (lines, warnings);
    }
    public static string MegaBytes(long bytes) => bytes <= 0 ? "no limit" : bytes >= 1024L * 1024 * 1024 ? $"{bytes / 1024.0 / 1024 / 1024:0.#} GB" : $"{bytes / 1024.0 / 1024:0.#} MB";
}
