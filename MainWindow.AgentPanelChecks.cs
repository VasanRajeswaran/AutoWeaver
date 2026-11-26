using System.Diagnostics;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Agent;

namespace AutoWeaver;

/// <summary>The AI Mode panel in Agent mode, driven through its real controls (part of --agent-benchmark-check, filter "panel").</summary>
public partial class MainWindow
{
    /// <summary>The panel check: returns its detail line, or throws with what was wrong.</summary>
    internal static async Task<string> AgentPanelCheckAsync(MainWindow window, AgentFixtureSite site, AiAgent stand)
    {
        void Require(bool condition, string what) { if (!condition) throw new InvalidOperationException(what); }
        new AiAgentStore().Save(new AiAgentSettings { Agents = { stand }, DefaultAgentId = stand.Id });
        new AiModeSettings { AgentId = stand.Id, AgentPolicy = Policy("askFirst") }.Save();
        AiModePanel.ProviderForChecks = new ScriptedAgentModel(s => RegistrationScript(s, "Sam Taylor"));
        var panel = window.AiMode;
        if (window.AiModeHost.Visibility != Visibility.Visible) window.AiMode_Click(window, new RoutedEventArgs());
        panel.SelectAgentForChecks(stand.Id);
        panel.UseAgentModeForChecks();
        site.Reset();
        await window._engine.NavigateAsync(site.Url + "register");
        Require(panel.PolicyLineForChecks.Contains("Ask first"), "policy line before the task: " + panel.PolicyLineForChecks);
        var run = panel.SendAgentForChecks("Create an account for Sam Taylor, sam@example.test, United Kingdom, 1 Test Street, SW1A 1AA, agreeing to the terms.");
        var clock = Stopwatch.StartNew();
        var composerAlways = true; var approvals = 0; var asked = false; string choices = "";
        while (!run.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(90))
        {
            await Task.Delay(100);
            if (panel.AgentRuntimeForChecks != null) composerAlways &= panel.ComposerEnabledForChecks;
            if (!panel.ApprovalShownForChecks) continue;
            approvals++;
            choices = string.Join(" / ", panel.ApprovalChoicesForChecks);
            if (!asked)
            {
                // A question typed while the agent waits: answered from the task record at once (no model call).
                asked = true;
                await panel.SendAgentForChecks("what have you done?");
                await Task.Delay(200);
                // A permission change while the task runs: versioned on the task.
                panel.SetAutoApproveForChecks(true); panel.SetAutoApproveForChecks(false);
            }
            panel.ChooseApprovalForChecks(AgentApprovalChoice.ApproveOnce);
            await Task.Delay(300);
        }
        Require(run.IsCompleted, "the task did not finish within 90 s");
        await run;
        Require(panel.TimelineForChecks.Any(r => r.Action.StartsWith("You: what have you done") && r.Decision.Length > 0), "the typed question is a row on the timeline: " + string.Join(" | ", panel.TimelineForChecks.Select(r => r.Action)));
        var transcript = panel.Transcript;
        var progress = transcript.FirstOrDefault(t => t.StartsWith("AI:") && t.Contains("action(s) carried out")) ?? "";
        var final = transcript.LastOrDefault(t => t.Contains("Completed (verified)")) ?? "";
        var task = AgentTaskStore.List(5).FirstOrDefault(t => t.Goal.StartsWith("Create an account for Sam Taylor", StringComparison.Ordinal));
        Require(composerAlways, "the composer was disabled during the task");
        Require(choices == "Approve once / Approve similar / Deny / Skip", "approval choices: " + choices);
        Require(approvals >= 1 && site.Registrations == 1, $"approvals {approvals}; registrations {site.Registrations}");
        Require(progress.Length > 0, "no progress answer; transcript: " + string.Join(" | ", transcript.TakeLast(6)));
        Require(final.Length > 0, "no verified completion; transcript: " + string.Join(" | ", transcript.TakeLast(4)));
        Require(task is { PolicyVersion: 3, Status: AgentTaskStatus.CompletedVerified } && task.Instructions.Any(i => i.Kind == "progress"), $"task record: v{task?.PolicyVersion} {task?.Status}");
        // The permissions window: an allowed-website list saved for new tasks.
        AiModePanel.PermissionsForChecks = (w, save) =>
        {
            static IEnumerable<DependencyObject> All(DependencyObject root) { foreach (var c in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()) { yield return c; foreach (var d in All(c)) yield return d; } }
            var box = All(w).OfType<System.Windows.Controls.TextBox>().First(t => System.Windows.Automation.AutomationProperties.GetName(t).StartsWith("Allowed websites", StringComparison.Ordinal));
            box.Text = "https://www.example.test/path" + Environment.NewLine + "127.0.0.1";
            save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        };
        panel.PermissionsButtonForChecks.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));   // the real "Permissions" button
        var saved = AiModeSettings.Load().AgentPolicy;
        Require(saved.AllowedSites.SequenceEqual(new[] { "example.test", "127.0.0.1" }) && panel.PolicyLineForChecks.Contains("2 websites"), $"saved sites {string.Join(",", saved.AllowedSites)}; line {panel.PolicyLineForChecks}");
        var controls = await AgentPanelControlsAsync(window, panel, site, stand);
        return controls + " | " + $"approvals {approvals} ({choices}); composer enabled throughout; progress answer: {AiProviders.Trim(progress, 90)}; final: {AiProviders.Trim(final, 60)}; permissions v{task!.PolicyVersion}; saved sites {string.Join(",", saved.AllowedSites)}; {clock.Elapsed.TotalSeconds:0.0} s";
    }


    // ------------------------------------------------------------------ every control, through the real controls

    private sealed class ProbeBackgroundBrowser(IAiModeBrowser inner) : IAiModeBrowser, IAsyncDisposable
    {
        public int Disposed;
        /// <summary>Clicks on the control with this label fail (nothing is done; the outcome looks uncertain), FailClicks times.</summary>
        public string FailLabel = ""; public int FailClicks, FailedClicks, ClicksOnLabel;
        private Dictionary<string, string> _labels = new();
        public string Engine => "background";
        public string CurrentUrl => inner.CurrentUrl;
        public Uri? Gateway => inner.Gateway;
        public async Task<AiModeObservation> ObserveAsync(int version, IReadOnlyList<string> exclude, string screenshot, CancellationToken ct)
        {
            var o = await inner.ObserveAsync(version, exclude, screenshot, ct);
            _labels = o.Elements.GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.First().Label);
            return o;
        }
        public Task<byte[]?> ScreenshotAsync(string kind, IReadOnlyList<string> exclude, CancellationToken ct) => inner.ScreenshotAsync(kind, exclude, ct);
        public Task RunStepAsync(WorkflowStep step, CancellationToken ct)
        {
            if (step.Kind == "click" && FailLabel.Length > 0 && _labels.GetValueOrDefault(step.Selector) == FailLabel)
            {
                ClicksOnLabel++;
                if (FailedClicks < FailClicks) { FailedClicks++; throw new InvalidOperationException("The page did not confirm the click (simulated)."); }
            }
            return inner.RunStepAsync(step, ct);
        }
        public Task NavigateAsync(string url, CancellationToken ct) => inner.NavigateAsync(url, ct);
        public Task BackAsync(CancellationToken ct) => inner.BackAsync(ct);
        public Task<string?> PreviousUrlAsync() => inner.PreviousUrlAsync();
        public Task HighlightAsync(IReadOnlyList<string> keys, string label, int milliseconds) => inner.HighlightAsync(keys, label, milliseconds);
        public Task ScrollAsync(string? key, int direction) => inner.ScrollAsync(key, direction);
        public Task<bool> ElementMatchesAsync(AiModeElement element) => inner.ElementMatchesAsync(element);
        public Task<bool> UserActedAsync() => inner.UserActedAsync();
        public Task SetActingAsync(bool acting) => inner.SetActingAsync(acting);
        public Task<string?> SetFileAsync(AiModeElement element, string path, CancellationToken ct) => inner.SetFileAsync(element, path, ct);
        public IDisposable CaptureDownloads(string folder, Action<string> saved) => inner.CaptureDownloads(folder, saved);
        public IDisposable CaptureDownloads(string folder, Func<AiModeDownload, string?> admit, Action<string> saved, Action<AiModeDownload, string> refused) => inner.CaptureDownloads(folder, admit, saved, refused);
        public Task<bool> RecoverAsync(string url, CancellationToken ct) => inner.RecoverAsync(url, ct);
        public int OpenPages => inner.OpenPages;
        public ValueTask DisposeAsync() { Interlocked.Increment(ref Disposed); return ValueTask.CompletedTask; }
    }

    /// <summary>Presses a button as the keyboard / UI Automation would: it must be visible, enabled, focusable and named.</summary>
    private static async Task PressAsync(System.Windows.Controls.Button b, string expectedName)
    {
        var name = System.Windows.Automation.AutomationProperties.GetName(b);
        if (!b.IsVisible || !b.IsEnabled) throw new InvalidOperationException($"button '{expectedName}' is not usable (visible {b.IsVisible}, enabled {b.IsEnabled})");
        if (!b.Focusable || !b.IsTabStop) throw new InvalidOperationException($"button '{expectedName}' is not reachable by keyboard");
        if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(new System.Windows.Automation.Peers.ButtonAutomationPeer(b).GetName())) throw new InvalidOperationException($"button '{expectedName}' has no accessible name");
        if (new System.Windows.Automation.Peers.ButtonAutomationPeer(b).GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke) is not System.Windows.Automation.Provider.IInvokeProvider invoke)
            throw new InvalidOperationException($"button '{expectedName}' cannot be invoked by automation");
        invoke.Invoke();
        await Task.Delay(180);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, double seconds, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition()) { if (clock.Elapsed.TotalSeconds > seconds) throw new InvalidOperationException("timed out waiting for: " + what); await Task.Delay(60); }
    }

    private static async Task<string> AgentPanelControlsAsync(MainWindow window, AiModePanel panel, AgentFixtureSite site, AiAgent stand)
    {
        void Require(bool condition, string what) { if (!condition) throw new InvalidOperationException(what); }
        var notes = new List<string>();
        AgentTask? Record(string goalStart) => AgentTaskStore.List(30).FirstOrDefault(t => t.Goal.StartsWith(goalStart, StringComparison.Ordinal));
        async Task<(Task Run, string Goal)> StartAsync(string tag, string path = "register")
        {
            site.Reset();
            await window._engine.NavigateAsync(site.Url + path);
            var goal = $"Panel control check {tag}: create an account for Sam Taylor, sam@example.test, United Kingdom, 1 Test Street, SW1A 1AA, agreeing to the terms.";
            var run = panel.SendAgentForChecks(goal);
            await WaitUntilAsync(() => panel.AgentRuntimeForChecks != null, 20, tag + ": the task started");
            return (run, goal);
        }
        async Task FinishAsync(Task run, string tag) { var clock0 = Stopwatch.StartNew(); while (!run.IsCompleted && clock0.Elapsed.TotalSeconds < 90) { await Task.Delay(60); if (panel.ApprovalShownForChecks) await PressAsync(Choice("Approve once"), "Approve once"); } if (!run.IsCompleted) throw new InvalidOperationException($"{tag}: the task did not end; status {panel.AgentRuntimeForChecks?.State.Status} ({panel.AgentRuntimeForChecks?.State.StatusReason}); paused {panel.AgentRuntimeForChecks?.IsPaused}; taken over {panel.AgentRuntimeForChecks?.IsTakenOver}; approvals [{string.Join(",", panel.AgentRuntimeForChecks?.State.Approvals.Select(x => x.Decision) ?? [])}]; buttons {panel.ApprovalButtonsForChecks.Count}; timeline {string.Join(" / ", panel.TimelineForChecks.TakeLast(3).Select(x => x.Line1 + " " + x.Line2))}; approval shown {panel.ApprovalShownForChecks}; panel: {panel.StatusLineForChecks}; actions {string.Join(" | ", panel.AgentRuntimeForChecks?.State.Actions.TakeLast(4).Select(x => x.Summary + " => " + x.Result) ?? [])}"); await run; Require(panel.AgentRuntimeForChecks == null && !panel.Busy, tag + ": runtime released"); }
        System.Windows.Controls.Button Choice(string text) => panel.ApprovalButtonsForChecks.FirstOrDefault(b => b.Content as string == text) ?? throw new InvalidOperationException("no approval button " + text);

        // ---- 1. Pause / Resume / Take over / Hand back, then Approve once
        var (run, goal) = await StartAsync("1 controls");
        var rt = panel.AgentRuntimeForChecks!;
        Require(panel.PauseButtonForChecks.IsEnabled && panel.StopButtonForChecks.IsEnabled && panel.TakeOverButtonForChecks.IsEnabled, "Pause, Stop and Take over are enabled while the task runs");
        Require(panel.HeaderEngineForChecks.Contains("Studio browser"), "header engine: " + panel.HeaderEngineForChecks);
        await PressAsync(panel.PauseButtonForChecks, "Pause");
        Require(rt.IsPaused && panel.PauseButtonForChecks.Content as string == "Resume", $"Pause: runtime paused {rt.IsPaused}; button '{panel.PauseButtonForChecks.Content}'");
        Require(panel.HeaderStatusForChecks == "Paused" && panel.HeaderWhyForChecks.Contains("You paused"), $"header while paused: '{panel.HeaderStatusForChecks}' / '{panel.HeaderWhyForChecks}'");
        await WaitUntilAsync(() => rt.State.Status == AgentTaskStatus.Paused, 20, "the runtime holds at its next safe point");
        await PressAsync(panel.PauseButtonForChecks, "Resume");
        Require(!rt.IsPaused && panel.PauseButtonForChecks.Content as string == "Pause", $"Resume: runtime paused {rt.IsPaused}; button '{panel.PauseButtonForChecks.Content}'");
        await PressAsync(panel.TakeOverButtonForChecks, "Take over");
        Require(rt.IsTakenOver && panel.TakeOverButtonForChecks.Content as string == "Hand back" && !panel.PauseButtonForChecks.IsEnabled, $"Take over: runtime {rt.IsTakenOver}; button '{panel.TakeOverButtonForChecks.Content}'; Pause enabled {panel.PauseButtonForChecks.IsEnabled}");
        Require(panel.HeaderStatusForChecks == "You have control" && panel.HeaderWhyForChecks.Contains("You are using the browser"), $"header while taken over: '{panel.HeaderStatusForChecks}' / '{panel.HeaderWhyForChecks}'");
        await PressAsync(panel.TakeOverButtonForChecks, "Hand back");
        Require(!rt.IsTakenOver && panel.TakeOverButtonForChecks.Content as string == "Take over" && panel.PauseButtonForChecks.IsEnabled, "Hand back returns control");
        await WaitUntilAsync(() => panel.ApprovalShownForChecks, 60, "1: the approval card");
        var pending = rt.State.Approvals.Last();
        Require(panel.HeaderStatusForChecks == "Waiting for your approval" && panel.HeaderWhyForChecks.Contains("Asking to:") && panel.HeaderWhyForChecks.Contains(AiProviders.Trim(pending.Action, 40)), $"header at the approval: '{panel.HeaderStatusForChecks}' / '{panel.HeaderWhyForChecks}'");
        Require(panel.HeaderWhyForChecks.Contains("This approval covers:") && panel.ApprovalCoversForChecks.StartsWith("This approval covers: ") && panel.ApprovalCoversForChecks.Length > 25, $"the approval says what it covers: '{panel.ApprovalCoversForChecks}' / '{panel.HeaderWhyForChecks}'");
        Require(panel.HeaderStatsForChecks.Contains("model call(s)") && System.Text.RegularExpressions.Regex.IsMatch(panel.HeaderStatsForChecks, @" of \d+ actions") && panel.HeaderStatsForChecks.Contains("(waiting not counted)")
            && AgentTaskView.WorkingTimeShown(panel.HeaderStatsForChecks) != null, "header stats: " + panel.HeaderStatsForChecks);
        // 0.19.2: the stats line shows WORKING time against the limit (the limit's own measure): the time the approval card
        // stays open is not counted, while the clock keeps running. The card is left open for 2.5 s here.
        var workingAtCard = AgentTaskView.WorkingTimeShown(panel.HeaderStatsForChecks)!.Value;
        await Task.Delay(2500);
        var workingLater = AgentTaskView.WorkingTimeShown(panel.HeaderStatsForChecks) ?? TimeSpan.MaxValue;
        var clockSinceStart = DateTimeOffset.UtcNow - rt.State.Created;
        Require(panel.ApprovalShownForChecks && workingLater - workingAtCard <= TimeSpan.FromSeconds(1) && clockSinceStart >= workingLater + TimeSpan.FromSeconds(2)
                && Math.Abs((rt.WorkingTimeSoFar - workingLater).TotalSeconds) < 2,
            $"working time while the card is open: {workingAtCard} → {workingLater} (runtime {rt.WorkingTimeSoFar}); clock since the start {clockSinceStart}; stats '{panel.HeaderStatsForChecks}'");
        notes.Add($"stats line: working time {AgentTaskView.Clock(workingLater)} while {AgentTaskView.Clock(clockSinceStart)} on the clock (the open card is not counted)");
        await PressAsync(Choice("Approve once"), "Approve once");
        await FinishAsync(run, "1");
        var t1 = Record(goal)!;
        Require(t1.Status == AgentTaskStatus.CompletedVerified && site.Registrations == 1 && t1.Approvals.Last().Decision == "approved", $"1: status {t1.Status}; registrations {site.Registrations}; decision {t1.Approvals.LastOrDefault()?.Decision}");
        Require(t1.Instructions.Any(i => i.Kind == "pause") && t1.Instructions.Any(i => i.Kind == "resume") && t1.Instructions.Any(i => i.Kind == "takeover") && t1.Instructions.Any(i => i.Kind == "handback") || t1.Instructions.Count(i => i.Kind is "pause" or "resume") >= 2, "1: control instructions are in the task record: " + string.Join(",", t1.Instructions.Select(i => i.Kind)));
        var tl = panel.TimelineForChecks;
        Require(tl.Count >= 5 && tl.Any(r => r.Decision == "you approved once") && tl.Any(r => r.Action.Length > 0 && r.Time.Length == 8), $"1: timeline rows {tl.Count}");
        Require(panel.HeaderStatusForChecks == "Completed (verified)" && panel.SummaryTextForChecks.Contains("Verified by AutoWeaver:") && panel.SummaryTextForChecks.Contains("✓ page_text") && panel.SummaryTextForChecks.Contains("What remains"), "1: summary card: " + panel.SummaryTextForChecks);
        Require(panel.TimelineForChecks.Count <= AgentTaskView.TimelineLimit, "timeline bounded");
        notes.Add($"pause/resume/take over/hand back ok, approve once ok, timeline {tl.Count} rows");

        // ---- 2-4. Deny, Skip, Approve similar
        foreach (var (label, expected, regs) in new[] { ("Deny", "denied", 0), ("Skip", "skipped", 0), ("Approve similar", "approved-similar", 1) })
        {
            (run, goal) = await StartAsync("2 " + label);
            await WaitUntilAsync(() => panel.ApprovalShownForChecks, 60, label + ": the approval card");
            await PressAsync(Choice(label), label);
            await FinishAsync(run, label);
            var t = Record(goal)!;
            Require(t.Approvals.Any(a => a.Decision == expected) && site.Registrations == regs, $"{label}: decisions {string.Join(",", t.Approvals.Select(a => a.Decision))}; registrations {site.Registrations}; status {t.Status}");
            if (label == "Approve similar") Require(t.Grants.Count == 1 && t.Status == AgentTaskStatus.CompletedVerified, $"{label}: grants {t.Grants.Count}; status {t.Status}");
            else Require(t.Status != AgentTaskStatus.CompletedVerified, $"{label}: a refused action never ends as verified ({t.Status})");
            Require(!panel.ApprovalShownForChecks, label + ": the approval card is gone");
            Require(panel.TimelineForChecks.Any(r => r.Decision.StartsWith("you ", StringComparison.Ordinal)), label + ": the decision is on the timeline");
            notes.Add($"{label} -> {expected}");
        }

        // ---- 5. Stop while the approval waits
        (run, goal) = await StartAsync("5 stop");
        await WaitUntilAsync(() => panel.ApprovalShownForChecks, 60, "stop: the approval card");
        await PressAsync(panel.StopButtonForChecks, "Stop");
        await FinishAsync(run, "stop");
        var ts = Record(goal)!;
        Require(ts.Status == AgentTaskStatus.Cancelled && site.Registrations == 0 && !panel.ApprovalShownForChecks && !panel.StopButtonForChecks.IsEnabled && panel.HeaderStatusForChecks == "Stopped", $"Stop: status {ts.Status}; registrations {site.Registrations}; header '{panel.HeaderStatusForChecks}'");
        notes.Add("Stop -> Cancelled, nothing submitted");

        // ---- 5b. A new instruction while an approval waits supersedes it: the card goes with a note, nothing is submitted
        (run, goal) = await StartAsync("5b superseded");
        await WaitUntilAsync(() => panel.ApprovalShownForChecks, 60, "superseded: the approval card");
        var registrationsBefore = site.Registrations;
        var withdrawnBefore = panel.ApprovalCardsWithdrawnForChecks;
        await panel.SendAgentForChecks("Use the name Sam Jones instead.");
        // The withdrawn request's card is removed (the scripted agent may ask again at once: that is a new card).
        await WaitUntilAsync(() => panel.ApprovalCardsWithdrawnForChecks > withdrawnBefore, 15, "superseded: the approval card is removed");
        await WaitUntilAsync(() => panel.Transcript.Any(t => t.Contains(AiModePanel.ApprovalSupersededNote)), 5, "superseded: the note");
        var supersededNote = panel.Transcript.Any(t => t.Contains(AiModePanel.ApprovalSupersededNote));
        var withdrawnRecord = false; for (var i = 0; i < 50 && !withdrawnRecord; i++) { withdrawnRecord = panel.AgentRuntimeForChecks?.State.Approvals.ToArray().Any(a => a.Decision == "superseded") == true; if (!withdrawnRecord) await Task.Delay(100); }
        var registrationsAfterNote = site.Registrations;
        await PressAsync(panel.StopButtonForChecks, "Stop");
        await WaitUntilAsync(() => run.IsCompleted, 30, "superseded: the task stopped");
        await run;
        Require(supersededNote && withdrawnRecord && registrationsAfterNote == registrationsBefore && site.Registrations == registrationsBefore,
            $"superseded approval: note shown {supersededNote}; recorded as superseded {withdrawnRecord}; registrations {registrationsBefore} -> {registrationsAfterNote} -> {site.Registrations}; transcript: {string.Join(" | ", panel.Transcript.TakeLast(4))}");
        notes.Add("approval superseded by a new instruction: card hidden with a note, nothing submitted");

        // ---- 6. A question: the header says what is asked; the answer typed in the composer continues the task
        AiModePanel.ProviderForChecks = new ScriptedAgentModel(s => s.Has("Membership renewed") ? Done("completed", "Renewed.", ("page_text", "is renewed until 2027"))
            : s.Answers.Count == 0 ? Call("ask_user", new { question = "What is your membership number?" })
            : s.ValueOf("Membership number").Length == 0 ? Type(s.Id("Membership number")!, s.Answers[0]) : s.Id("Renew membership") is { } r ? Click(r, consequential: true) : null);
        (run, goal) = await StartAsync("6 question", "member");
        await WaitUntilAsync(() => panel.AgentRuntimeForChecks?.State.Status == AgentTaskStatus.WaitingForUser, 60, "the question");
        Require(panel.HeaderStatusForChecks == "Waiting for your answer" && panel.HeaderWhyForChecks.Contains("What is your membership number?") && panel.ComposerEnabledForChecks, $"question header: '{panel.HeaderStatusForChecks}' / '{panel.HeaderWhyForChecks}'");
        await panel.SendAgentForChecks("M-7788");
        var answered = false;
        var clock = Stopwatch.StartNew();
        while (!run.IsCompleted && clock.Elapsed.TotalSeconds < 60) { await Task.Delay(100); if (panel.ApprovalShownForChecks) { answered = true; await PressAsync(Choice("Approve once"), "Approve once"); } }
        await FinishAsync(run, "question");
        Require(site.MemberSubmissions == 1 && site.LastMember == "M-7788", $"question: submissions {site.MemberSubmissions} ('{site.LastMember}'); approval asked {answered}");
        notes.Add("question shown in header, answered from the composer");
        AiModePanel.ProviderForChecks = new ScriptedAgentModel(s => RegistrationScript(s, "Sam Taylor"));

        // ---- 7. Recovered tasks: Resume and Dismiss through their buttons
        string Seed(string tag, bool consequentialPending)
        {
            var t = new AgentTask { Goal = $"Panel control check {tag}: create an account for Sam Taylor, sam@example.test, United Kingdom, 1 Test Street, SW1A 1AA, agreeing to the terms.", Status = AgentTaskStatus.Running, Policy = Policy("askFirst"), LastUrl = site.Url + "register", Engine = "studio" };
            t.Actions.Add(new AgentActionRecord { Seq = 1, Tool = consequentialPending ? "click" : "type_text", Summary = consequentialPending ? "Click “Create account”" : "Type the name", Class = consequentialPending ? "consequential" : "fill", At = DateTimeOffset.UtcNow, Result = consequentialPending ? "" : "typed", Decision = "allowed" });
            AgentTaskStore.Save(t);
            return t.Goal;
        }
        var dismissGoal = Seed("7 dismiss", consequentialPending: true);
        var resumeGoal = Seed("7 resume", consequentialPending: false);
        panel.LoadRecoveredForChecks();
        Require(panel.RecoveredShownForChecks, "recovered tasks are listed");
        var buttons = panel.RecoveredButtonsForChecks;
        var dismiss = buttons.First(b => (System.Windows.Automation.AutomationProperties.GetName(b)).StartsWith("Dismiss interrupted task: Panel control check 7 dismiss", StringComparison.Ordinal));
        var resume = buttons.First(b => (System.Windows.Automation.AutomationProperties.GetName(b)).StartsWith("Resume interrupted task: Panel control check 7 resume", StringComparison.Ordinal));
        Require(Record(dismissGoal)!.Status == AgentTaskStatus.OutcomeUncertain && Record(resumeGoal)!.Status == AgentTaskStatus.Paused, $"recovery statuses: {Record(dismissGoal)!.Status} / {Record(resumeGoal)!.Status}");
        await PressAsync(dismiss, "Dismiss");
        var dismissed = Record(dismissGoal)!;
        Require(dismissed.Status == AgentTaskStatus.Cancelled && dismissed.StatusReason.Contains("Dismissed") && dismissed.StatusReason.Contains("not confirmed"), $"Dismiss: {dismissed.Status}; {dismissed.StatusReason}");
        site.Reset(); await window._engine.NavigateAsync(site.Url + "register");
        await PressAsync(resume, "Resume");
        await WaitUntilAsync(() => panel.AgentRuntimeForChecks != null, 20, "the resumed task");
        Require(panel.AgentRuntimeForChecks!.State.Id == Record(resumeGoal)!.Id && panel.TimelineForChecks.Count >= 1, "the resumed task keeps its earlier action on the timeline");
        clock.Restart();
        while (panel.AgentRuntimeForChecks != null && clock.Elapsed.TotalSeconds < 90) { await Task.Delay(100); if (panel.ApprovalShownForChecks) await PressAsync(Choice("Approve once"), "Approve once"); }
        await WaitUntilAsync(() => !panel.Busy, 20, "the resumed task ended");
        var resumed = Record(resumeGoal)!;
        Require(AgentStatuses.IsFinal(resumed.Status) && site.Registrations <= 1, $"Resume: status {resumed.Status}; registrations {site.Registrations}");
        notes.Add($"recovered: Dismiss -> Cancelled; Resume -> {resumed.Status}");

        // ---- 8. Engine selector: Background fails closed without a protected route; with one it runs on the Background browser
        var started = 0; ProbeBackgroundBrowser? probe = null;
        AiModePanel.BackgroundBrowserForChecks = _ => { started++; probe = new ProbeBackgroundBrowser(window._engine.CreateAiModeBrowser()); return Task.FromResult<IAiModeBrowser>(probe); };
        panel.EngineChoiceForChecks = "background";
        foreach (var (label, route) in new (string, Func<(Uri?, bool, string)>?)[] { ("no route provided", null), ("route not protected", () => (new Uri("http://127.0.0.1:9"), false, "Direct")), ("route not loopback", () => (new Uri("http://203.0.113.5:9"), true, "x")) })
        {
            panel.BackgroundRoute = route;
            var before = AgentTaskStore.List(50).Count;
            await panel.SendAgentForChecks($"Panel control check 8 closed ({label}): create an account for Sam Taylor.");
            Require(panel.AgentRuntimeForChecks == null && started == 0 && panel.StatusLineForChecks == AiModePanel.NoProtectedRouteMessage && AgentTaskStore.List(50).Count == before && panel.State == "error", $"Background fail-closed ({label}): started {started}; status '{panel.StatusLineForChecks}'");
        }
        panel.BackgroundRoute = () => (new Uri("http://127.0.0.1:9"), true, "VPN tunnel (verified)");
        (run, goal) = await StartAsync("8 background");
        Require(!panel.TakeOverButtonForChecks.IsEnabled && panel.TakeOverLabelForChecks == "Take over (Studio browser only)" && panel.HeaderEngineForChecks.Contains("Background browser"), $"Background: Take over enabled {panel.TakeOverButtonForChecks.IsEnabled}; engine '{panel.HeaderEngineForChecks}'");
        await WaitUntilAsync(() => panel.ApprovalShownForChecks, 60, "background: the approval card");
        await PressAsync(Choice("Approve once"), "Approve once");
        await FinishAsync(run, "background");
        var tb = Record(goal)!;
        Require(started == 1 && probe!.Disposed == 1 && tb.Engine == "background" && tb.Status == AgentTaskStatus.CompletedVerified && site.Registrations == 1, $"Background: starts {started}; disposed {probe?.Disposed}; engine {tb.Engine}; status {tb.Status}; registrations {site.Registrations}");
        Require(panel.HeaderEngineForChecks.Contains("Background browser"), "header names the engine after the task");
        notes.Add("Background: fails closed x3, runs and is disposed with a protected route");
        panel.EngineChoiceForChecks = "studio"; panel.BackgroundRoute = null; AiModePanel.BackgroundBrowserForChecks = null;

        // ---- 12. Outcome uncertain: the person answers through the card's buttons (live task, then a recovered task)
        {
            System.Windows.Controls.Button? Uncertain(string answer) => panel.UncertainButtonsForChecks.FirstOrDefault(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith(answer + ":", StringComparison.Ordinal) && b.IsVisible);
            var uncertainProbe = new ProbeBackgroundBrowser(window._engine.CreateAiModeBrowser()) { FailLabel = "Create account" };
            AiModePanel.BackgroundBrowserForChecks = _ => Task.FromResult<IAiModeBrowser>(uncertainProbe);
            panel.EngineChoiceForChecks = "background";
            panel.BackgroundRoute = () => (new Uri("http://127.0.0.1:9"), true, "VPN tunnel (verified)");

            // a) "It did not happen": one more attempt, asked with the retry reason, approved: exactly one account.
            uncertainProbe.FailClicks = 1;
            (run, goal) = await StartAsync("12a uncertain retry");
            var dnh = 0; var sawRetry = false; var cardText = ""; var retryChoices = "";
            clock.Restart();
            while (!run.IsCompleted && clock.Elapsed.TotalSeconds < 120)
            {
                await Task.Delay(100);
                if (dnh == 0 && Uncertain("It did not happen") is { } button) { cardText = panel.UncertainTextForChecks; await PressAsync(button, "It did not happen"); dnh++; await Task.Delay(300); continue; }
                if (panel.ApprovalShownForChecks)
                {
                    if (panel.ApprovalTextForChecks.Contains(AgentUncertainty.RetryReason)) { sawRetry = true; retryChoices = string.Join(" / ", panel.ApprovalChoicesForChecks); }
                    await PressAsync(Choice("Approve once"), "Approve once"); await Task.Delay(300);
                }
            }
            Require(run.IsCompleted, "12a: the task did not end; panel: " + panel.StatusLineForChecks);
            // The one retry cannot grant similar actions, so its card does not offer "Approve similar".
            Require(retryChoices == "Approve once / Deny / Skip", "12a: the retry's choices: " + retryChoices);
            await run;
            Require(dnh == 1 && sawRetry && uncertainProbe.FailedClicks == 1 && site.Registrations == 1 && cardText.Contains("Did this happen?"),
                $"12a did-not-happen: answers {dnh}; retry asked with its reason {sawRetry}; simulated failures {uncertainProbe.FailedClicks}; registrations {site.Registrations}; card '{AiProviders.Trim(cardText, 120)}'");
            notes.Add("uncertain → It did not happen → retry asked with its reason, approved → exactly one account");

            // b) A second "did not happen" for the same action is refused (visibly); "It happened" then ends it: never repeated.
            uncertainProbe.FailClicks = 2; uncertainProbe.FailedClicks = 0; uncertainProbe.ClicksOnLabel = 0;
            (run, goal) = await StartAsync("12b uncertain happened");
            dnh = 0; var refusedShown = false; var happened = false; var clicksAtHappened = -1;
            clock.Restart();
            while (!run.IsCompleted && clock.Elapsed.TotalSeconds < 120 && !happened)
            {
                await Task.Delay(100);
                if (Uncertain("It did not happen") is { } button && dnh < 2) { await PressAsync(button, "It did not happen"); dnh++; await Task.Delay(400); if (dnh == 2) refusedShown = panel.UncertainTextForChecks.Contains("Not accepted") && panel.Transcript.Any(t => t.Contains("Not accepted")); continue; }
                if (dnh == 2 && Uncertain("It happened") is { } yes) { await PressAsync(yes, "It happened"); happened = true; clicksAtHappened = uncertainProbe.ClicksOnLabel; break; }
                if (panel.ApprovalShownForChecks) { await PressAsync(Choice("Approve once"), "Approve once"); await Task.Delay(300); }
            }
            await Task.Delay(4000);   // anything that would repeat the action would happen now
            var repeated = uncertainProbe.ClicksOnLabel - clicksAtHappened;
            if (!run.IsCompleted) await PressAsync(panel.StopButtonForChecks, "Stop");
            await WaitUntilAsync(() => run.IsCompleted, 30, "12b: the task ended");
            await run;
            var tb12 = Record(goal)!;
            Require(dnh == 2 && refusedShown && happened && repeated == 0 && site.Registrations == 0 && tb12.UncertainDecisions.Any(d => d.Resolution == AgentUncertainResolution.Happened),
                $"12b: did-not-happen answers {dnh}, the second refused visibly {refusedShown}; happened {happened}; clicks after it {repeated}; registrations {site.Registrations}; decisions [{string.Join(",", tb12.UncertainDecisions.Select(d => d.Resolution))}]");
            notes.Add("second 'did not happen' refused with a visible message; 'It happened' → never repeated");
            panel.EngineChoiceForChecks = "studio"; panel.BackgroundRoute = null; AiModePanel.BackgroundBrowserForChecks = null;

            // c) A recovered task: answered on its card before Resume; the one retry is asked; one account.
            // Interrupted while "Create account" was in progress on the registration page (the record names its page, as real records do).
            var interrupted = new AgentTask { Goal = "Panel control check 12c recovered: create an account for Sam Taylor, sam@example.test, United Kingdom, 1 Test Street, SW1A 1AA, agreeing to the terms.", Status = AgentTaskStatus.Running, Policy = Policy("askFirst"), LastUrl = site.Url + "register", Engine = "studio" };
            interrupted.Actions.Add(new AgentActionRecord { Seq = 1, Tool = "click", Summary = "Click “Create account”", Class = "consequential", At = DateTimeOffset.UtcNow, Result = "", Decision = "allowed", Url = site.Url + "register" });
            AgentTaskStore.Save(interrupted);
            var recoveredGoal = interrupted.Goal;
            panel.LoadRecoveredForChecks();
            var recoveredRecord = Record(recoveredGoal)!;
            var key = recoveredRecord.UncertainActions.FirstOrDefault() ?? "";
            var resumeHidden = !panel.RecoveredButtonsForChecks.Any(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith("Resume interrupted task: Panel control check 12c", StringComparison.Ordinal) && b.IsVisible);
            var answerButton = panel.RecoveredButtonsForChecks.First(b => System.Windows.Automation.AutomationProperties.GetName(b) == "It did not happen: " + AiProviders.Trim(key, 80));
            await PressAsync(answerButton, "It did not happen");
            var resolved = Record(recoveredGoal)!;
            Require(recoveredRecord.Status == AgentTaskStatus.OutcomeUncertain && key.Length > 0 && resumeHidden && resolved.Status == AgentTaskStatus.Paused && resolved.RetryAllowed.Contains(key),
                $"12c: before {recoveredRecord.Status} key '{key}' resume hidden {resumeHidden}; after {resolved.Status}, retry allowed {resolved.RetryAllowed.Contains(key)}");
            site.Reset(); await window._engine.NavigateAsync(site.Url + "register");
            var resumeButton = panel.RecoveredButtonsForChecks.First(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith("Resume interrupted task: Panel control check 12c", StringComparison.Ordinal));
            await PressAsync(resumeButton, "Resume");
            await WaitUntilAsync(() => panel.AgentRuntimeForChecks != null, 20, "12c: the resumed task");
            var sawRecoveredRetry = false;
            clock.Restart();
            while (panel.AgentRuntimeForChecks != null && clock.Elapsed.TotalSeconds < 120)
            {
                await Task.Delay(100);
                if (panel.ApprovalShownForChecks) { sawRecoveredRetry |= panel.ApprovalTextForChecks.Contains(AgentUncertainty.RetryReason); await PressAsync(Choice("Approve once"), "Approve once"); await Task.Delay(300); }
            }
            await WaitUntilAsync(() => !panel.Busy, 20, "12c: the resumed task ended");
            Require(sawRecoveredRetry && site.Registrations == 1, $"12c: retry asked with its reason {sawRecoveredRetry}; registrations {site.Registrations}; status {Record(recoveredGoal)!.Status}");
            notes.Add("recovered uncertain task: answered on its card, Resume, retry asked with its reason → one account");
        }

        // ---- 13. A task that ends Paused in this session (a provider outage, no fallback) gets its Resume card at once
        {
            AiModePanel.ProviderForChecks = new ScriptedAgentModel(s => RegistrationScript(s, "Sam Taylor")) { FailAfterTurns = 1, FailKind = AiFailure.Network };
            panel.EngineChoiceForChecks = "studio";
            (run, goal) = await StartAsync("13 outage");
            clock.Restart();
            while (!run.IsCompleted && clock.Elapsed.TotalSeconds < 120) { await Task.Delay(100); if (panel.ApprovalShownForChecks) await PressAsync(Choice("Approve once"), "Approve once"); }
            Require(run.IsCompleted, "13: the task did not end");
            await run;
            var outage = Record(goal)!;
            var resumeCard = panel.RecoveredButtonsForChecks.FirstOrDefault(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith("Resume interrupted task: Panel control check 13", StringComparison.Ordinal) && b.IsVisible);
            var dismissCard = panel.RecoveredButtonsForChecks.FirstOrDefault(b => System.Windows.Automation.AutomationProperties.GetName(b).StartsWith("Dismiss interrupted task: Panel control check 13", StringComparison.Ordinal));
            Require(outage.Status == AgentTaskStatus.Paused && resumeCard != null && dismissCard != null, $"13: status {outage.Status} ({outage.StatusReason}); Resume card {resumeCard != null}; Dismiss {dismissCard != null}");
            await PressAsync(dismissCard!, "Dismiss");
            Require(Record(goal)!.Status == AgentTaskStatus.Cancelled, "13: dismissed");
            notes.Add("a task paused in this session (provider outage) gets its Resume / Dismiss card at once");
            AiModePanel.ProviderForChecks = new ScriptedAgentModel(s => RegistrationScript(s, "Sam Taylor"));
        }

        // ---- 9. Model tier warning (a limited model can read and fill, but will not submit, buy or upload)
        var limited = new AiAgent { Name = "limited-stand-in", Provider = "openai", Model = "stand-in-nano", MaxOutputTokens = 1500 };
        new AiAgentStore().Save(new AiAgentSettings { Agents = { stand, limited }, DefaultAgentId = stand.Id });
        panel.SelectAgentForChecks(limited.Id);
        Require(panel.TierLineForChecks.StartsWith(AgentTaskView.LimitedWarning) && panel.TierLineForChecks.Contains("will not submit, buy or upload"), "tier line before the task: " + panel.TierLineForChecks);
        (run, goal) = await StartAsync("9 limited");
        Require(panel.HeaderTierForChecks.StartsWith(AgentTaskView.LimitedWarning) && panel.HeaderTierForChecks.Contains("Limited"), "tier in the header: " + panel.HeaderTierForChecks);
        await PressAsync(panel.StopButtonForChecks, "Stop");
        await FinishAsync(run, "limited");
        panel.SelectAgentForChecks(stand.Id);
        notes.Add("limited-model warning shown before and during the task");

        // ---- 10. The plan: completed vs remaining, counts and list
        panel.AgentReportForChecks(new(AgentEventKind.Plan, "[done] Open the form\n[done] Fill the name\n[active] Submit\n[pending] Check the reference"));
        Require(panel.PlanCountsForChecks == "Plan (2/4 done, 2 remaining)" && panel.PlanRowsForChecks == 4, $"plan header '{panel.PlanCountsForChecks}'; rows {panel.PlanRowsForChecks}");
        // 0.19.1 pre-release: completion criteria are shown with the plan and never replace it.
        panel.AgentReportForChecks(new(AgentEventKind.Criteria, "1 form submitted on shop.example/apply (confirmation: Application received)"));
        Require(panel.CriteriaForChecks.Contains("Application received") && panel.PlanCountsForChecks == "Plan (2/4 done, 2 remaining)" && panel.PlanRowsForChecks == 4,
            $"criteria '{panel.CriteriaForChecks}'; plan header '{panel.PlanCountsForChecks}'; rows {panel.PlanRowsForChecks}");

        // ---- 11. Header texts for every state, and the final summary with evidence, files, refusals and what remains
        var now = DateTimeOffset.UtcNow;
        var sample = new AgentTask { Goal = "g", Created = now.AddSeconds(-125), Status = AgentTaskStatus.OutcomeUncertain, ModelCalls = 4, CostUsd = 0.0123m, Policy = Policy("askFirst") };
        sample.UncertainActions.Add("Click “Place order” on shop.example");
        sample.Actions.Add(new AgentActionRecord { Seq = 1, Summary = "Open the shop", Decision = "allowed", Result = "ok", At = now });
        sample.Actions.Add(new AgentActionRecord { Seq = 2, Summary = "Click “Pay”", Decision = "refused (not allowed)", Result = "refused", At = now });
        var h = AgentTaskView.BuildHeader(sample, false, false, now, limited: true);
        // No runtime measured this record: clock time, never called working time.
        Require(h.Status.StartsWith("Outcome uncertain") && h.Why.Contains("Place order") && h.Why.Contains("never repeated") && h.Stats.Contains("2:05 since the task started") && !h.Stats.Contains("Working time")
            && h.Stats.Contains("2 of 40 actions (1 refused)") && h.Stats.Contains("4 model call(s)") && h.Stats.Contains("$0.012") && h.Tier == AgentTaskView.LimitedWarning, $"uncertain header: {h}");
        // Measured by the runtime: its working time (0:43) against the limit, not the 2:05 on the clock.
        var hw = AgentTaskView.BuildHeader(sample, false, false, now, limited: true, working: TimeSpan.FromSeconds(43));
        Require(hw.Stats.StartsWith("Working time 0:43 of 5 min (waiting not counted) · 2 of 40 actions") && !hw.Stats.Contains("since the task started") && AgentTaskView.WorkingTimeShown(hw.Stats) == TimeSpan.FromSeconds(43), "working-time header: " + hw.Stats);
        sample.Status = AgentTaskStatus.Running; sample.Plan.Add(new AgentPlanItem { Title = "Pick the plan", Status = "active" });
        Require(AgentTaskView.BuildHeader(sample, true, false, now, false).Status == "Paused" && AgentTaskView.BuildHeader(sample, false, true, now, false).Status == "You have control" && AgentTaskView.BuildHeader(sample, false, false, now, false).Why == "Working on: Pick the plan", "paused / taken over / working headers");
        sample.Status = AgentTaskStatus.CompletedUnverified; sample.StatusReason = "The page did not show the reference."; sample.Evidence.Add(new AgentEvidence { Kind = "page_text", Value = "R-123", Verified = false, Note = "not found on the page" }); sample.Evidence.Add(new AgentEvidence { Kind = "url", Value = "http://x/done", Verified = true });
        sample.Plan.Add(new AgentPlanItem { Title = "Check the reference", Status = "pending" });
        FillContractMembers(sample);
        panel.ShowSummaryForChecks(sample);
        var text = panel.SummaryTextForChecks;
        Require(text.Contains("Completed (not verified)") && text.Contains("✓ url: http://x/done") && text.Contains("? page_text: R-123 (not found on the page)") && text.Contains("What remains:") && text.Contains("Check the reference"), "summary text: " + text);
        if (AgentTaskView.Prop(sample, "Files") != null) Require(text.Contains("report.pdf") && text.Contains("12 KB") && text.Contains("ABCDEF123456") && text.Contains("matches the SHA-256 shown on http://x/") && text.Contains("setup.exe: blocked type"), "summary files / refused downloads: " + text);
        notes.Add("header states and summary card ok" + (AgentTaskView.Prop(sample, "Files") != null ? " (files, checksums, refused downloads)" : " (files/refused: runtime members not in this build)"));
        notes.Add(await AgentPanelUx191Async(window, panel, site, stand));
        return string.Join("; ", notes);
    }

    // ------------------------------------------------------------------ 0.19.1: scope, categories, downloads, qualification, effects, typed verification

    private sealed class FakeVerdictResult { public string Description { get; set; } = ""; public FakeVerdict Verdict { get; set; } public string Reason { get; set; } = ""; }
    private enum FakeVerdict { Met, Unmet, Unverifiable }
    private sealed class FakeReport { public List<FakeVerdictResult> Results { get; set; } = new(); public string FailureClass { get; set; } = "none"; }
    private sealed class FakeNeutral { public List<string> Met { get; set; } = new(); public List<string> Missing { get; set; } = new(); public string FailureClass { get; set; } = "stopped_early"; }
    private sealed class FakeRecord { public string Action { get; set; } = "Click “Place order”"; public string Website { get; set; } = "shop.example"; public string Effect { get; set; } = "Places the order"; public string Scope { get; set; } = ""; }

    private static IEnumerable<T> AllOf<T>(System.Windows.DependencyObject root) where T : System.Windows.DependencyObject
    {
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root).OfType<System.Windows.DependencyObject>()) { if (child is T t) yield return t; foreach (var d in AllOf<T>(child)) yield return d; }
    }
    private static string Named(System.Windows.DependencyObject o) => System.Windows.Automation.AutomationProperties.GetName(o);

    private static async Task<string> AgentPanelUx191Async(MainWindow window, AiModePanel panel, AgentFixtureSite site, AiAgent stand)
    {
        void Require(bool condition, string what) { if (!condition) throw new InvalidOperationException(what); }
        var notes = new List<string>();

        // ---- A. what an approval covers (the engine's Scope sentence; the request's own effect until it provides one)
        Require(AgentTaskView.ScopeSentence(new FakeRecord { Scope = "this one order of £57.00 at shop.example" }) == "this one order of £57.00 at shop.example", "Scope sentence is used when present");
        Require(AgentTaskView.ScopeSentence(new FakeRecord()) == "Places the order", "fallback to the effect text");
        var record = new AgentApprovalRecord { Action = "Click “Create account”", Website = "127.0.0.1", Kind = "Submit", Effect = "Submits the registration form" };
        var hasScope = AgentTaskView.Prop(record, "Scope") != null;
        if (hasScope) { record.GetType().GetProperty("Scope")!.SetValue(record, "submissions of this form on 127.0.0.1/register for this task"); record.GetType().GetProperty("OutOfScope")?.SetValue(record, true); }
        var shown = panel.RequestApprovalForChecks(record);
        Require(panel.ApprovalShownForChecks, "the card is shown");
        var covers = panel.ApprovalCoversForChecks;
        Require(covers.StartsWith("This approval covers: ") && covers.Contains(hasScope ? "submissions of this form on 127.0.0.1/register" : "Submits the registration form"), "covers line: " + covers);
        if (hasScope) Require(panel.ApprovalTextForChecks.Contains("Outside this task's permissions"), "out-of-scope title: " + panel.ApprovalTextForChecks);
        await PressAsync(panel.ApprovalButtonsForChecks.First(b => b.Content as string == "Deny"), "Deny");
        Require((await shown).Choice == AgentApprovalChoice.Deny, "Deny answers the card");
        notes.Add("approval card states what it covers" + (hasScope ? " (Scope + out-of-scope title)" : " (effect fallback: Scope not in this build)"));

        // ---- B. a widening asked for in chat is a confirmation card with Confirm and Keep
        var change = new AgentApprovalRecord { Action = "Change the total budget to £80?", Kind = "PolicyChange", Effect = "Changes this task's permissions to: purchases up to 80 GBP total", Website = "" };
        var changeAnswer = panel.RequestApprovalForChecks(change);
        var labels = string.Join(" / ", panel.ApprovalButtonsForChecks.Select(b => b.Content as string));
        Require(labels.StartsWith("Confirm / Keep") && panel.ApprovalTextForChecks.Contains("Confirm a change to this task's permissions") && panel.ApprovalCoversForChecks.StartsWith("This change covers:"), $"policy-change card: {labels}; {panel.ApprovalTextForChecks}");
        Require(AgentScopeSummary.KeepLabel(new PurchasePolicy { Currency = "GBP", MaxTotal = 50 }) == "Keep £50", "Keep label shows the current budget");
        await PressAsync(panel.ApprovalButtonsForChecks.First(b => b.Content as string == "Confirm"), "Confirm");
        Require((await changeAnswer).Choice == AgentApprovalChoice.ApproveOnce && panel.TimelineForChecks.Any(r => r.Decision == "you confirmed the change"), "Confirm answers the change card and is on the timeline");
        notes.Add("budget-change confirmation card (Confirm / Keep)");

        // ---- C. instruction effects
        panel.InstructionEffectForChecks("only use UK websites", "constrain", "Now only UK websites; research continues.");
        Require(panel.Transcript.Any(t => t.Contains("What changed: Now only UK websites; research continues.")), "the effect is shown as a note");
        Require(panel.TimelineForChecks.Any(r => r.Action == "You: only use UK websites" && r.Decision == "What changed: Now only UK websites; research continues."), "the effect is a row on the timeline");
        notes.Add("instruction effect shown (note + timeline row)");

        // ---- D. category states and the Unattended scope summary (pure)
        var p = Policy("unattended", sites: ["example.test"]);
        p.AutoApprove = true; p.AllowUploads = true; p.UploadFolders = new();
        var cats = AgentScopeSummary.Categories(p);
        var uploads = cats.First(c => c.Name == "Uploads");
        Require(uploads.State == "incomplete" && uploads.Text == "Uploads: on, but no folder chosen, so every upload will be refused", "uploads incomplete: " + uploads.Text);
        p.UploadFolders = new() { "C:\\Docs" };
        Require(AgentScopeSummary.Categories(p).First(c => c.Name == "Uploads") is { State: "on", Text: var up } && up.Contains("C:\\Docs"), "uploads on with a folder");
        p.AutoApprove = false; p.AutoSubmit = false;
        Require(AgentScopeSummary.Categories(p).First(c => c.Name == "Submissions").State == "off" && AgentScopeSummary.Categories(p).First(c => c.Name == "Purchases").State == "off", "categories off");
        p.AutoApprove = true; p.AutoSubmit = true; p.Purchases = new PurchasePolicy { Merchants = ["shop.example"], Currency = "GBP", MaxPerOrder = 60, MaxTotal = 80 };
        var buy = AgentScopeSummary.Categories(p).First(c => c.Name == "Purchases");
        Require(buy.State == "on" && buy.Text.Contains("shop.example") && buy.Text.Contains("£60") && buy.Text.Contains("£80") && buy.Text.Contains("GBP only"), "purchase scope: " + buy.Text);
        p.Purchases = new PurchasePolicy { Currency = "GBP" };
        Require(AgentScopeSummary.Categories(p).First(c => c.Name == "Purchases").State == "incomplete", "purchases on without a limit is incomplete");
        var (lines, warnings) = AgentScopeSummary.Unattended(Policy("unattended"));
        Require(warnings.Any(w => w.Contains("ANY website")) && lines.Any(l => l.StartsWith("Budgets: at most 40 actions, 5 minutes")), "no-scope warning: " + string.Join("|", warnings));
        Require(!AgentScopeSummary.Unattended(Policy("unattended", sites: ["example.test"])).Warnings.Any(w => w.Contains("ANY website")), "no warning with a website list");
        notes.Add("category states + Unattended scope summary/warning");

        // ---- E. the scope box before a task starts (the real mode control)
        panel.ChangePolicyForChecks(q => { q.AllowedSites.Clear(); PolicyAccess.SetLines(q, "AllowedSiteSuffixes", new List<string>()); });
        panel.ChooseModeForChecks("unattended");
        Require(panel.ScopeBoxTextForChecks.Contains("ANY website") && panel.ScopeBoxTextForChecks.Contains("Budgets:"), "scope box (no websites): " + panel.ScopeBoxTextForChecks);
        panel.ChangePolicyForChecks(q => q.AllowedSites.Add("example.test"));
        Require(!panel.ScopeBoxTextForChecks.Contains("ANY website") && panel.ScopeBoxTextForChecks.Contains("Websites: example.test"), "scope box with a website: " + panel.ScopeBoxTextForChecks);
        panel.ChooseModeForChecks("askFirst");
        Require(panel.ScopeBoxTextForChecks.Length == 0, "scope box hidden in Ask first");

        // ---- F. Permissions window: categories, out-of-scope setting, download restrictions, with confirmation to unblock a default type
        var schema2 = PolicyAccess.Schema2;
        string errorText = "";
        bool confirmAsked = false; var confirmAnswer = false;
        AiModePanel.ConfirmRemoveDefaultTypesForChecks = removed => { confirmAsked = true; return confirmAnswer; };
        async Task<string> Permissions(Action<System.Windows.Window> fill, bool expectClose)
        {
            var closed = true; errorText = ""; Exception? hookError = null;
            AiModePanel.PermissionsForChecks = (w, save) =>
            {
                try
                {
                    fill(w);
                    save.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    errorText = AllOf<System.Windows.Controls.TextBlock>(w).First(t => Named(t) == "Permissions error").Text;
                }
                catch (Exception ex) { hookError = ex; }
                if (w.IsVisible) { closed = false; w.Close(); }
            };
            panel.PermissionsButtonForChecks.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(100);
            if (hookError != null) throw new InvalidOperationException("Permissions window: " + hookError.Message, hookError);
            Require(closed == expectClose, $"the window {(expectClose ? "should have closed (saved)" : "should have stayed open")}: {errorText}");
            return errorText;
        }
        static System.Windows.Controls.TextBox Box(System.Windows.Window w, string namePart) => AllOf<System.Windows.Controls.TextBox>(w).First(t => Named(t).StartsWith(namePart, StringComparison.Ordinal));
        static System.Windows.Controls.CheckBox Check(System.Windows.Window w, string namePart) => AllOf<System.Windows.Controls.CheckBox>(w).First(t => Named(t).StartsWith(namePart, StringComparison.Ordinal));
        static IEnumerable<System.Windows.Controls.TextBlock> StateLines(System.Windows.Window w) => AllOf<System.Windows.Controls.StackPanel>(w).First(s => Named(s) == "Auto-Approve status per category").Children.OfType<System.Windows.Controls.TextBlock>();

        // F1: uploads switched on with no folder reads as incomplete in the window itself
        string incompleteLine = "";
        await Permissions(w =>
        {
            if (schema2) Check(w, "Uploads: send files").IsChecked = true; else Check(w, "Auto-Approve: actions").IsChecked = true;
            Check(w, "Upload files from these folders").IsChecked = true;
            Box(w, "Upload folders").Text = "";
            incompleteLine = StateLines(w).First(t => t.Text.StartsWith("Uploads:")).Text;
            Require(StateLines(w).First(t => t.Text.StartsWith("Uploads:")).Tag as string == "incomplete", "state tag");
            Check(w, "Upload files from these folders").IsChecked = false; Check(w, schema2 ? "Uploads: send files" : "Auto-Approve: actions").IsChecked = false;
        }, expectClose: true);
        Require(incompleteLine.StartsWith("Uploads: on, but ") && incompleteLine.Contains("so every upload will be refused"), "window state line: " + incompleteLine);
        notes.Add("Permissions: category state line '" + incompleteLine + "'");

        // F2: removing a default blocked type needs confirmation (refused first, then confirmed); the size limit has safe bounds
        confirmAsked = false; confirmAnswer = false;
        var err = await Permissions(w => Box(w, "Blocked file types").Text = string.Join(Environment.NewLine, AgentPolicy.DefaultBlockedDownloadTypes.Where(t => t != ".js")), expectClose: false);
        Require(confirmAsked && err.Contains(".js") && err.Contains("stay blocked") && AiModeSettings.Load().AgentPolicy.BlockedDownloadTypes.Contains(".js"), $"declined confirmation keeps .js blocked: asked {confirmAsked}; '{err}'");
        confirmAsked = false; confirmAnswer = true;
        await Permissions(w => { Box(w, "Blocked file types").Text = string.Join(Environment.NewLine, AgentPolicy.DefaultBlockedDownloadTypes.Where(t => t != ".js").Append(".iso")); Box(w, "Largest download").Text = "50"; }, expectClose: true);
        var saved = AiModeSettings.Load().AgentPolicy;
        Require(confirmAsked && !saved.BlockedDownloadTypes.Contains(".js") && saved.BlockedDownloadTypes.Contains(".iso") && saved.MaxDownloadBytes == 50L * 1048576, $"confirmed removal saved: asked {confirmAsked}; types {string.Join(" ", saved.BlockedDownloadTypes)}; max {saved.MaxDownloadBytes}");
        confirmAsked = false;
        await Permissions(w => Box(w, "Blocked file types").Text = Box(w, "Blocked file types").Text + Environment.NewLine + ".msixbundle", expectClose: true);
        Require(!confirmAsked && AiModeSettings.Load().AgentPolicy.BlockedDownloadTypes.Contains(".msixbundle"), "adding a type needs no confirmation");
        err = await Permissions(w => Box(w, "Largest download").Text = "5000", expectClose: false);
        Require(err.Contains("between 1 and 4096"), "size bound: " + err);
        err = await Permissions(w => Box(w, "Largest download").Text = "0", expectClose: false);
        Require(err.Contains("between 1 and 4096"), "size bound (0): " + err);
        notes.Add("Permissions: blocked types (confirmation to unblock a default, adding is free) and size limit 1 to 4096 MB");

        // F3: the out-of-scope setting (when the permission engine provides it) and the schema-2 categories
        if (PolicyAccess.HasOutOfScope)
        {
            await Permissions(w =>
            {
                Check(w, "Unattended").IsChecked = true;
                var combo = AllOf<System.Windows.Controls.ComboBox>(w).First(c => Named(c) == "When something is outside the permissions");
                combo.SelectedIndex = 1;
            }, expectClose: true);
            var s2 = AiModeSettings.Load().AgentPolicy;
            Require(s2.Mode == "unattended" && PolicyAccess.Text(s2, "WhenOutOfScope") == "stop" && panel.PolicyLineForChecks.Contains("stops outside"), $"out-of-scope stop saved: {PolicyAccess.Text(s2, "WhenOutOfScope")}; line {panel.PolicyLineForChecks}");
            await Permissions(w => AllOf<System.Windows.Controls.ComboBox>(w).First(c => Named(c) == "When something is outside the permissions").SelectedIndex = 0, expectClose: true);
            Require(PolicyAccess.Text(AiModeSettings.Load().AgentPolicy, "WhenOutOfScope") == "pause", "pause saved");
            notes.Add("Permissions: when outside the permissions: stop / pause");
        }
        if (schema2)
        {
            await Permissions(w =>
            {
                Check(w, "Submissions: submit forms").IsChecked = true; Box(w, "Websites for submissions").Text = "example.test";
                Check(w, "Purchases: approve orders").IsChecked = true; Box(w, "Merchants").Text = "shop.example"; Box(w, "Per order").Text = "60"; Box(w, "Total").Text = "80";
                Box(w, "Delivery postcodes").Text = "SW1A 1AA";
                var lines2 = StateLines(w).Select(t => t.Text).ToList();
                Require(lines2.Any(l => l.StartsWith("Submissions: on, for example.test")) && lines2.Any(l => l.StartsWith("Purchases: on, at shop.example") && l.Contains("delivery to SW1A 1AA")), "category lines: " + string.Join(" | ", lines2));
            }, expectClose: true);
            var s3 = AiModeSettings.Load().AgentPolicy;
            Require(PolicyAccess.Flag(s3, "ApproveSubmissions") && PolicyAccess.Flag(s3, "ApprovePurchases") && !s3.AutoApprove && PolicyAccess.Lines(s3.Purchases!, "DeliveryPostcodes").SequenceEqual(new[] { "SW1A 1AA" }), "category grants saved");
            notes.Add("Permissions: category grants saved (submissions, purchases with delivery scope)");
        }
        AiModePanel.PermissionsForChecks = null; AiModePanel.ConfirmRemoveDefaultTypesForChecks = null;

        // ---- G. downloads as they happen: timeline rows and the header's Files list
        var task = new AgentTask { Goal = "g", Policy = Policy("askFirst"), Status = AgentTaskStatus.Running };
        FillContractMembers(task);
        if (AgentTaskView.Prop(task, "Files") != null)
        {
            panel.ShowFilesForChecks(task);
            panel.ShowFilesForChecks(task);   // a second look adds nothing
            var rows = panel.TimelineForChecks;
            Require(rows.Count(r => r.Action == "Saved file: report.pdf" && r.Decision == "saved") == 1 && rows.Count(r => r.Action == "Refused download: setup.exe" && r.Result == "blocked type") == 1, "download rows: " + string.Join(" | ", rows.TakeLast(4).Select(r => r.Line1)));
            Require(panel.HeaderFilesForChecks.Contains("Files (1):") && panel.HeaderFilesForChecks.Contains("report.pdf · 12 KB · SHA-256 ABCDEF123456 · matches the SHA-256 shown on http://x/") && panel.HeaderFilesForChecks.Contains("Refused: setup.exe (blocked type)"), "header files: " + panel.HeaderFilesForChecks);
            notes.Add("downloads: timeline rows and header Files list in real time");
        }
        else notes.Add("downloads: runtime Files not in this build");

        // ---- H. typed verification on the summary card
        var typed = new FakeReport { FailureClass = "stopped_early" };
        typed.Results.Add(new() { Description = "2 downloads", Verdict = FakeVerdict.Met, Reason = "2 of 2 downloads saved to C:\\Docs, checksums match" });
        typed.Results.Add(new() { Description = "an order within £60", Verdict = FakeVerdict.Unmet, Reason = "no order confirmation was seen after placing" });
        typed.Results.Add(new() { Description = "the report summary", Verdict = FakeVerdict.Unverifiable, Reason = "the page text could not be compared" });
        panel.ShowSummaryForChecks(new AgentTask { Goal = "g", Status = AgentTaskStatus.PartiallyCompleted, StatusReason = "stopped" }, typed);
        var text = panel.SummaryTextForChecks;
        Require(text.Contains("Deliverables (1 of 3 met):") && text.Contains("✓ met: 2 downloads · 2 of 2 downloads saved to C:\\Docs, checksums match") && text.Contains("✕ unmet: an order within £60 · no order confirmation") && text.Contains("? unverifiable: the report summary") && text.Contains("Why it is not complete: stopped early"), "typed deliverables: " + text);
        var neutral = new FakeNeutral(); neutral.Met.Add("Order O-2001 £57.00 GBP confirmed after placing"); neutral.Missing.Add("a receipt download");
        panel.ShowSummaryForChecks(new AgentTask { Goal = "g", Status = AgentTaskStatus.PartiallyCompleted }, neutral);
        text = panel.SummaryTextForChecks;
        Require(text.Contains("Deliverables (1 of 2 met):") && text.Contains("✓ met: Order O-2001 £57.00 GBP confirmed after placing") && text.Contains("✕ unmet: a receipt download"), "neutral deliverables: " + text);
        notes.Add("summary card lists deliverables met / unmet / unverifiable with reasons");

        // ---- I. Take over under the Background browser says so
        panel.EngineChoiceForChecks = "background";
        Require(panel.TakeOverLabelForChecks == "Take over (Studio browser only)" && !panel.TakeOverButtonForChecks.IsEnabled && panel.TakeOverTipForChecks.Contains("no window you can take over") && Named(panel.TakeOverButtonForChecks).Contains("Studio browser only"), $"Background take over: '{panel.TakeOverLabelForChecks}'");
        panel.EngineChoiceForChecks = "studio";
        Require(panel.TakeOverLabelForChecks == "Take over" && !panel.TakeOverButtonForChecks.IsEnabled, "Studio, no task: Take over, nothing to take over yet");
        notes.Add("Take over (Studio browser only) shown disabled for Background");

        // ---- J. model qualification access
        var limited = new AiAgent { Name = "limited-stand-in-b", Provider = "openai", Model = "stand-in-nano", MaxOutputTokens = 1500 };
        new AiAgentStore().Save(new AiAgentSettings { Agents = { stand, limited }, DefaultAgentId = stand.Id });
        panel.SelectAgentForChecks(limited.Id);
        var tier = panel.TierLineForChecks;
        Require(tier.StartsWith(AgentTaskView.LimitedWarning) && (tier.Contains("Limited until evaluated") || tier.Contains("Limited:")), "tier line states the qualification: " + tier);
        AiAgent? opened = null;
        if (!AiModePanel.QualificationAvailable)
        {
            Require(!panel.EvaluateButtonForChecks.IsVisible, "no Evaluate link when the evaluation window is not in this build");
            AiModePanel.QualificationOpenForChecks = a => opened = a;
            panel.SelectAgentForChecks(limited.Id);
        }
        Require(panel.EvaluateButtonForChecks.IsVisible, "Evaluate link is offered for a Limited model");
        if (AiModePanel.QualificationOpenForChecks != null) { await PressAsync(panel.EvaluateButtonForChecks, "Evaluate this model"); Require(opened?.Id == limited.Id, "the link opens the evaluation for the agent"); }
        panel.SelectAgentForChecks(stand.Id);
        Require(!panel.EvaluateButtonForChecks.IsVisible && panel.TierLineForChecks.Length == 0, "no tier line or link for a capable model");
        AiModePanel.QualificationOpenForChecks = null;
        notes.Add("model qualification link and state line");
        return string.Join("; ", notes);
    }

    /// <summary>Fills the CONTRACT C members (Files, RefusedDownloads, Remaining) when this build's AgentTask has them.</summary>
    private static void FillContractMembers(AgentTask task)
    {
        static void Add(AgentTask task, string list, Action<object> fill)
        {
            var property = typeof(AgentTask).GetProperty(list); if (property == null) return;
            var item = Activator.CreateInstance(property.PropertyType.GetGenericArguments()[0])!;
            fill(item); property.PropertyType.GetMethod("Add")!.Invoke(property.GetValue(task), new[] { item });
        }
        static void Set(object o, string name, object value) => o.GetType().GetProperty(name)?.SetValue(o, value);
        Add(task, "Files", f => { Set(f, "Name", "report.pdf"); Set(f, "Bytes", 12 * 1024L); Set(f, "Sha256", "ABCDEF1234567890ABCDEF1234567890"); Set(f, "Url", "http://x/"); Set(f, "Integrity", "matches the SHA-256 shown on http://x/"); Set(f, "Path", "c:\\x\\report.pdf"); });
        Add(task, "RefusedDownloads", r => { Set(r, "Name", "setup.exe"); Set(r, "Reason", "blocked type"); });
        if (typeof(AgentTask).GetProperty("Remaining") is { } p && p.PropertyType == typeof(List<string>)) ((List<string>)p.GetValue(task)!).Add("Download the invoice");
    }
}
