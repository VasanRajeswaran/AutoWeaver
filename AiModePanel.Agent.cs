using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoWeaver.Services;
using AutoWeaver.Services.Agent;

namespace AutoWeaver;

/// <summary>
/// Agent mode of the AI Mode panel: the person gives a goal, the <see cref="AutonomousAgentRuntime"/> works through it,
/// and the composer stays usable the whole time. Anything typed while a task runs goes to the runtime as a live
/// instruction (control words act at once; everything else is applied at the next safe point). Approvals offer
/// Approve once, Approve similar, Deny and Skip, and never time out into an approval.
/// </summary>
public sealed partial class AiModePanel
{
    private readonly RadioButton _agentRadio = new() { Content = "Agent", GroupName = "aimode", Padding = new Thickness(14, 4, 14, 4) };
    private readonly StackPanel _agentBar = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
    private readonly ComboBox _agentMode = new() { Width = 130, FontSize = 12 };
    private readonly CheckBox _autoApprove = new() { Content = "Auto-Approve", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly TextBlock _policyLine = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 0, 0) };
    private readonly StackPanel _recovered = new();
    private readonly StackPanel _plan = new();
    /// <summary>The task's completion criteria, shown with the plan (never replacing it).</summary>
    private readonly TextBlock _criteria = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4), Visibility = Visibility.Collapsed };
    private readonly Expander _planBox = new() { Header = "Plan", Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
    private readonly Button _takeover = new() { Content = "Take over", Visibility = Visibility.Collapsed, IsEnabled = false, Margin = new Thickness(0, 0, 6, 0), ToolTip = "Use the browser yourself; the agent waits and re-reads the page when you hand it back" };
    private readonly ComboBox _engineBox = new() { Width = 170, FontSize = 12, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Expander _scopeBox = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
    private AutonomousAgentRuntime? _runtime;
    private TaskCompletionSource<AgentApprovalAnswer>? _agentApproval;
    private bool _agentUiSync;
    private static bool _recoveryDone;

    /// <summary>Checks only: answers the agent's approval requests (null shows the card as usual).</summary>
    internal static Func<AgentApprovalRecord, AgentApprovalAnswer?>? AgentApproveForChecks;
    internal AutonomousAgentRuntime? AgentRuntimeForChecks => _runtime;
    internal bool ComposerEnabledForChecks => _prompt.IsEnabled && _send.IsEnabled;
    internal string PolicyLineForChecks => _policyLine.Text;
    internal void UseAgentModeForChecks() => _agentRadio.IsChecked = true;
    internal IReadOnlyList<string> ApprovalChoicesForChecks => (_approval.Child as Panel)?.Children.OfType<WrapPanel>().SelectMany(w => w.Children.OfType<Button>()).Select(b => b.Content as string ?? "").ToList() ?? new List<string>();
    internal void ChooseApprovalForChecks(AgentApprovalChoice choice) => _agentApproval?.TrySetResult(new(choice));
    internal bool ApprovalShownForChecks => _agentApproval != null && _approval.Visibility == Visibility.Visible;
    internal Task SendAgentForChecks(string text) => SendAgentAsync(text);
    internal void AgentReportForChecks(AgentEvent e) => AgentReport(e);
    internal void SetAutoApproveForChecks(bool on) => _autoApprove.IsChecked = on;
    internal void ShowPermissionsForChecks() => ShowAgentPermissions();
    /// <summary>
    /// Set by the Studio window: the protected route a Background task may use. Gateway is a loopback AutoWeaver gateway
    /// whose route is a VPN tunnel or a configured proxy (Protected = true). Null, or an unprotected route, makes a
    /// Background task fail closed before anything starts.
    /// </summary>
    internal Func<(Uri? Gateway, bool Protected, string Description)>? BackgroundRoute { get; set; }
    /// <summary>Checks only (test processes alone): the browser a Background task runs on, instead of starting the real one.</summary>
    internal static Func<CancellationToken, Task<IAiModeBrowser>>? BackgroundBrowserForChecks;
    internal string EngineChoiceForChecks { get => (_engineBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "studio"; set => _engineBox.SelectedItem = _engineBox.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == value); }
    internal Button TakeOverButtonForChecks => _takeover;
    internal Button PauseButtonForChecks => _pause;
    internal Button StopButtonForChecks => _stop;
    internal Button SendButtonForChecks => _send;
    internal IReadOnlyList<Button> ApprovalButtonsForChecks => (_approval.Child as Panel)?.Children.OfType<WrapPanel>().SelectMany(w => w.Children.OfType<Button>()).ToList() ?? new List<Button>();
    internal IReadOnlyList<Button> RecoveredButtonsForChecks => All<Button>(_recovered).ToList();
    internal Button PermissionsButtonForChecks => _permissionsButton;
    internal bool RecoveredShownForChecks => _recovered.Children.Count > 0;
    internal void LoadRecoveredForChecks() => LoadRecoveredTasks();
    internal string StatusLineForChecks => _status.Text;
    internal string TakeOverLabelForChecks => _takeover.Content as string ?? "";
    internal string TakeOverTipForChecks => _takeover.ToolTip as string ?? "";
    internal string ScopeBoxTextForChecks => _scopeBox.Visibility == Visibility.Visible ? string.Join("\n", new[] { _scopeBox.Header as string ?? "" }.Concat(All<TextBlock>(_scopeBox).Select(t => t.Text))) : "";
    internal string ApprovalCoversForChecks => ApprovalTextForChecks.Split('\n').FirstOrDefault(l => l.StartsWith("This approval covers:", StringComparison.Ordinal) || l.StartsWith("This change covers:", StringComparison.Ordinal)) ?? "";
    internal Task<AgentApprovalAnswer> RequestApprovalForChecks(AgentApprovalRecord request) => AgentApprovalAsync(request, CancellationToken.None);
    internal void ChooseModeForChecks(string tag) => _agentMode.SelectedItem = _agentMode.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == tag);
    internal void ChangePolicyForChecks(Action<AgentPolicy> change) => ChangePolicy(change);
    internal void ShowFilesForChecks(AgentTask view) => SyncFiles(view);
    internal void InstructionEffectForChecks(string text, string kind, string effect) => ShowInstructionEffect(text, kind, effect);
    /// <summary>Checks only: opens the model qualification instead of the real window.</summary>
    internal static Action<AiAgent>? QualificationOpenForChecks;
    private Button _permissionsButton = null!;
    private static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()) { if (child is T t) yield return t; foreach (var d in All<T>(child)) yield return d; }
    }
    internal string PlanHeaderForChecks => _planBox.Visibility == Visibility.Visible ? _planBox.Header as string ?? "" : "";
    internal string CriteriaForChecks => _criteria.Visibility == Visibility.Visible ? _criteria.Text : "";

    private UIElement BuildAgentBar()
    {
        _agentMode.Items.Add(new ComboBoxItem { Tag = "askFirst", Content = "Ask first" });
        _agentMode.Items.Add(new ComboBoxItem { Tag = "unattended", Content = "Unattended" });
        _agentMode.ToolTip = "Ask first: consequential actions wait for you. Unattended: works through everything your permissions allow without stopping; anything outside them either pauses and waits for your approval or, if you choose Stop in Permissions (“When something is outside the permissions”), ends the task as Blocked with the reason (the task's time limit still applies). Other websites are then allowed when no website list is set.";
        System.Windows.Automation.AutomationProperties.SetName(_agentMode, "Agent mode");
        _autoApprove.SetResourceReference(Control.ForegroundProperty, "Text");
        _autoApprove.ToolTip = "Auto-Approve: actions your permissions cover (submissions on allowed websites, purchases under your caps) run without asking. Everything else still asks or is refused.";
        var row = new DockPanel();
        var permissions = new Button { Content = "Permissions", ToolTip = "Websites, submissions, purchases, downloads, uploads and limits for agent tasks" };
        _permissionsButton = permissions;
        System.Windows.Automation.AutomationProperties.SetName(permissions, "Agent permissions");
        System.Windows.Automation.AutomationProperties.SetName(_autoApprove, "Auto-Approve");
        System.Windows.Automation.AutomationProperties.SetName(_engineBox, "Agent browser engine");
        _engineBox.Items.Add(new ComboBoxItem { Tag = "studio", Content = "Studio browser" });
        _engineBox.Items.Add(new ComboBoxItem { Tag = "background", Content = "Background browser" });
        _engineBox.SelectedIndex = 0;
        _engineBox.ToolTip = "Studio browser: the task works in the Studio's own window, where you can watch and take over. Background browser: a separate hidden browser that exists only while the task runs; it needs a protected route (VPN or proxy) and you cannot take over.";
        permissions.SetResourceReference(StyleProperty, "Subtle");
        permissions.Click += (_, _) => ShowAgentPermissions();
        DockPanel.SetDock(permissions, Dock.Right); row.Children.Add(permissions);
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(_agentMode); left.Children.Add(_autoApprove);
        row.Children.Add(left);
        _agentBar.Children.Add(row);
        var engineRow = new StackPanel { Orientation = Orientation.Horizontal };
        _takeover.Margin = new Thickness(10, 6, 0, 0);
        engineRow.Children.Add(_engineBox); engineRow.Children.Add(_takeover);
        _agentBar.Children.Add(engineRow);
        _agentBar.Children.Add(_policyLine);
        _scopeBox.Header = "Unattended scope"; _scopeBox.FontSize = 11.5;
        System.Windows.Automation.AutomationProperties.SetName(_scopeBox, "Unattended scope: what runs without asking");
        _agentBar.Children.Add(_scopeBox);
        _agentBar.Children.Add(_tierLine);
        _evaluate.SetResourceReference(StyleProperty, "Small");
        System.Windows.Automation.AutomationProperties.SetName(_evaluate, "Evaluate this model");
        _evaluate.Click += (_, _) => { if (SelectedAgent() is { } a) { OpenQualification(a); UpdateAgentLine(); } };
        _agentBar.Children.Add(_evaluate);
        _engineBox.SelectionChanged += (_, _) => UpdateTakeOver();
        _agentBar.Children.Add(_recovered);
        _agentBar.Children.Add(_uncertainBox);
        _agentBar.Children.Add(_routeBox);
        System.Windows.Automation.AutomationProperties.SetName(_criteria, "Completion criteria");
        _planBox.Content = new StackPanel { Children = { _criteria, new ScrollViewer { Content = _plan, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } };
        _takeover.Click += (_, _) => ToggleTakeOver();
        System.Windows.Automation.AutomationProperties.SetName(_takeover, "Take over the browser");
        SyncAgentControls();
        _agentMode.SelectionChanged += (_, _) => { if (!_agentUiSync && _agentMode.SelectedItem is ComboBoxItem { Tag: string m }) ChangePolicy(p => p.Mode = m); };
        // With category grants (0.19.1) the all-in-one Auto-Approve switch is replaced by the categories in Permissions…
        _autoApprove.Visibility = PolicyAccess.Schema2 ? Visibility.Collapsed : Visibility.Visible;
        _autoApprove.Checked += (_, _) => { if (!_agentUiSync) ChangePolicy(p => p.AutoApprove = true); };
        _autoApprove.Unchecked += (_, _) => { if (!_agentUiSync) ChangePolicy(p => p.AutoApprove = false); };
        return _agentBar;
    }

    private void SyncAgentControls()
    {
        _agentUiSync = true;
        var p = _runtime?.State.Policy ?? _settings.AgentPolicy;
        _agentMode.SelectedItem = _agentMode.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == p.Mode) ?? _agentMode.Items[0];
        _autoApprove.IsChecked = p.AutoApprove;
        _policyLine.Text = (_runtime != null ? $"This task (permissions v{_runtime.State.PolicyVersion}): " : "Permissions: ") + p.Summary();
        _policyLine.Foreground = p.Mode == "unattended" || p.AutoApprove ? Warn : Muted;
        SyncScopeBox(p);
        _agentUiSync = false;
    }

    /// <summary>Unattended: the scope it would run in, and a warning when it has none (shown before a task starts).</summary>
    private void SyncScopeBox(AgentPolicy p)
    {
        if (p.Mode != "unattended") { _scopeBox.Visibility = Visibility.Collapsed; return; }
        var (lines, warnings) = AgentScopeSummary.Unattended(p);
        var stack = new StackPanel();
        foreach (var w in warnings) stack.Children.Add(new TextBlock { Text = "⚠ " + w, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = Warn, Margin = new Thickness(0, 1, 0, 1) });
        foreach (var l in lines) stack.Children.Add(new TextBlock { Text = l, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Foreground = Muted, Margin = new Thickness(0, 1, 0, 1) });
        _scopeBox.Content = stack;
        _scopeBox.Header = warnings.Count > 0 ? $"Unattended scope · {warnings.Count} warning(s): " + AiProviders.Trim(warnings[0], 70) : "Unattended scope: what runs without asking";
        _scopeBox.IsExpanded = warnings.Count > 0;
        _scopeBox.Visibility = Visibility.Visible;
    }

    /// <summary>A permission change: saved for new tasks and, while a task runs, applied to it from its next action (versioned).</summary>
    private void ChangePolicy(Action<AgentPolicy> change)
    {
        var next = (_runtime?.State.Policy ?? _settings.AgentPolicy).Clone();
        change(next);
        try { next.Validate(); }
        catch (InvalidDataException ex) { SetState("error", ex.Message); SyncAgentControls(); return; }
        var saved = next.Clone(); if (saved.Purchases != null) saved.Purchases.Spent = 0;   // spending belongs to a task, not to the saved defaults
        _settings.AgentPolicy = saved; _settings.Save();
        _runtime?.UpdatePolicy(next);
        SyncAgentControls();
    }

    /// <summary>Returns true when Agent mode is shown (the caller's Ask/Act texts are skipped).</summary>
    private bool UpdateAgentMode()
    {
        var on = _agentRadio.IsChecked == true;
        _agentBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _activityBox.Visibility = on ? Visibility.Collapsed : Visibility.Visible;   // Agent mode shows the task timeline instead
        _taskHeader.Visibility = on && _shownTask != null ? Visibility.Visible : Visibility.Collapsed;
        _timelineBox.Visibility = on && _shownTask != null ? Visibility.Visible : Visibility.Collapsed;
        _summaryCard.Visibility = on && _summaryCard.Child != null ? Visibility.Visible : Visibility.Collapsed;
        SyncTier();
        _takeover.Visibility = on || _runtime != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateTakeOver();
        if (!on) return false;
        _modeHelp.Text = "Agent: give a goal. The AI plans and works through it within the permissions below, and you can type new instructions while it works.";
        _hint.Text = _runtime != null ? "Type an instruction at any time (\"stop\", \"pause\", \"only use…\", \"what have you done?\")…" : "Give the agent a goal…";
        _prompt.ToolTip = "Agent mode: Enter sends. While a task runs, what you type is applied before the agent's next action.";
        if (!_recoveryDone) { _recoveryDone = true; LoadRecoveredTasks(); }
        SyncAgentControls();
        return true;
    }

    // ------------------------------------------------------------------ model tier, take over

    private static Type? QualificationWindowType => typeof(AiModePanel).Assembly.GetType("AutoWeaver.ModelQualificationWindow");
    private static System.Reflection.MethodInfo? QualificationOpen => QualificationWindowType?.GetMethod("Open", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
    /// <summary>The model qualification window exists in this build (otherwise the link is not offered).</summary>
    internal static bool QualificationAvailable => QualificationOpen != null || TestIsolation.Active && QualificationOpenForChecks != null;

    private void SyncTier()
    {
        var show = _agentRadio.IsChecked == true && _tierLine.Text.Length > 0;
        _tierLine.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _evaluate.Visibility = show && QualificationAvailable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenQualification(AiAgent agent)
    {
        if (TestIsolation.Active && QualificationOpenForChecks != null) { QualificationOpenForChecks(agent); return; }
        if (QualificationOpen is not { } open) return;
        Func<(Uri? Gateway, string Description)> route = () =>
        {
            var g = ProtectedGateway?.Invoke();
            return g != null && BrowserProxyGateway.IsProtected(g.Mode) ? (new Uri(g.ProxyUri), "the Studio's protected route") : (null, "no protected route");
        };
        var args = open.GetParameters().Select(prm => prm.ParameterType == typeof(AiAgent) ? (object?)agent : typeof(Window).IsAssignableFrom(prm.ParameterType) ? Window.GetWindow(this) : prm.ParameterType == typeof(Func<(Uri? Gateway, string Description)>) ? route : null).ToArray();
        try { open.Invoke(null, args); }
        catch (System.Reflection.TargetInvocationException ex) { Note("The model qualification could not be opened: " + (ex.InnerException?.Message ?? ex.Message), Bad); }
    }

    /// <summary>
    /// Take over works on the Studio browser only. With the Background browser the button says so and is disabled (it is
    /// not merely greyed): there is no window to take control of.
    /// </summary>
    private void UpdateTakeOver()
    {
        var background = _runtime != null ? _runtime.State.Engine == "background" : EngineChoiceForChecks == "background";
        if (background)
        {
            _takeover.Content = "Take over (Studio browser only)"; _takeover.IsEnabled = false;
            _takeover.ToolTip = "The Background browser has no window you can take over. Stop the task and choose the Studio browser if you need to use the page yourself.";
            System.Windows.Automation.AutomationProperties.SetName(_takeover, "Take over: not available with the Background browser, Studio browser only");
            return;
        }
        var taken = _runtime?.IsTakenOver == true;
        _takeover.Content = taken ? "Hand back" : "Take over"; _takeover.IsEnabled = _runtime != null;
        _takeover.ToolTip = "Use the browser yourself; the agent waits and re-reads the page when you hand it back";
        System.Windows.Automation.AutomationProperties.SetName(_takeover, taken ? "Hand the browser back to the agent" : "Take over the browser");
    }

    // ------------------------------------------------------------------ interrupted tasks (after a restart)

    /// <param name="recover">Marks tasks left running as interrupted: only at start-up (or by a check). Refreshing the cards
    /// later must not, because a task resumed meanwhile is running and its file still says so (review P2).</param>
    private void LoadRecoveredTasks(bool recover = true)
    {
        _recovered.Children.Clear();
        List<AgentTask> tasks;
        var running = _runtime?.State.Id;
        try { if (recover) AgentTaskStore.RecoverInterrupted(); tasks = AgentTaskStore.List(20).Where(t => t.Id != running && t.Status is (AgentTaskStatus.Paused or AgentTaskStatus.OutcomeUncertain)).Take(3).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return; }
        foreach (var task in tasks)
        {
            var uncertain = task.Status == AgentTaskStatus.OutcomeUncertain;
            var card = new StackPanel();
            card.Children.Add(new TextBlock { Text = (uncertain ? "Interrupted task, outcome uncertain: " : "Interrupted task: ") + AiProviders.Trim(task.Goal, 120), FontWeight = FontWeights.SemiBold, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = uncertain ? Warn : UiTheme.Text });
            card.Children.Add(new TextBlock { Text = task.StatusReason + (task.UncertainActions.Count > 0 ? "\nUncertain: " + string.Join("; ", task.UncertainActions) : ""), FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4) });
            var buttons = new WrapPanel();
            // An uncertain action is answered first (it happened / it did not happen); Resume appears once none is left.
            var keys = uncertain ? task.UncertainActions.ToList() : new List<string>();
            foreach (var key in keys)
                card.Children.Add(UncertainRow(key, (how, said) =>
                {
                    bool ok;
                    try { ok = AgentUncertainty.Resolve(task, key, how); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { said.Text = "Your answer could not be saved: " + ex.Message; said.Foreground = Bad; return; }
                    if (!ok) { said.Text = RefusedAnswer(key, how); said.Foreground = Bad; Note(said.Text, Bad); return; }
                    Note(how == AgentUncertainResolution.Happened ? $"Recorded: “{key}” happened. It will not be repeated." : $"Recorded: “{key}” did not happen. The task may try it once more, and will ask you first.", Lilac);
                    LoadRecoveredTasks(recover: false);
                }));
            var resume = new Button { Content = uncertain ? "I checked the website: resume" : "Resume", Margin = new Thickness(0, 0, 6, 0), ToolTip = uncertain ? "The uncertain action is never repeated without asking you." : null, Visibility = keys.Count > 0 ? Visibility.Collapsed : Visibility.Visible };
            resume.SetResourceReference(StyleProperty, "SmallPrimary");
            System.Windows.Automation.AutomationProperties.SetName(resume, "Resume interrupted task: " + AiProviders.Trim(task.Goal, 60));
            var dismiss = new Button { Content = "Dismiss" }; dismiss.SetResourceReference(StyleProperty, "Small");
            System.Windows.Automation.AutomationProperties.SetName(dismiss, "Dismiss interrupted task: " + AiProviders.Trim(task.Goal, 60));
            var host = UiTheme.Inset(card);
            resume.Click += async (_, _) => { if (_runtime != null || Busy) return; _recovered.Children.Remove(host); await StartAgentAsync(task, resumed: true); };
            dismiss.Click += (_, _) =>
            {
                task.Status = AgentTaskStatus.Cancelled; task.StatusReason = "Dismissed after an interruption." + (uncertain ? " The outcome of the uncertain action was not confirmed by AutoWeaver." : "");
                try { AgentTaskStore.Save(task); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                _recovered.Children.Remove(host);
            };
            buttons.Children.Add(resume); buttons.Children.Add(dismiss);
            card.Children.Add(buttons);
            host.Margin = new Thickness(0, 6, 0, 0);
            _recovered.Children.Add(host);
        }
    }

    // ------------------------------------------------------------------ starting a task, live instructions

    private async Task SendAgentAsync(string text)
    {
        if (text.Length == 0) return;
        if (_runtime is { } running)
        {
            // While the protected route is lost the task stays paused: "continue" waits until the route is back.
            if (RouteLost && running.IsPaused && System.Text.RegularExpressions.Regex.IsMatch(text.Trim(), @"^(resume|continue|go on|carry on|proceed)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            { Note(RouteLostNote, Bad); return; }
            _prompt.Text = "";
            Bubble("you", text, user: true);
            var instruction = running.Instruct(text);
            ShowInstructionEffect(text, instruction.Kind, AgentTaskView.Prop(instruction, "EffectSummary") as string ?? AgentTaskView.Prop(instruction, "Effect") as string ?? "");
            SyncAgentButtons();
            return;
        }
        if (Busy) { SetState("error", "Wait for the current request to finish, or press Stop."); return; }
        AgentPolicy policy;
        try { policy = _settings.AgentPolicy.Clone(); policy.Validate(); }
        catch (InvalidDataException ex) { SetState("error", "Agent permissions: " + ex.Message); return; }
        _prompt.Text = "";
        Bubble("you", text, user: true);
        AnnounceUnattendedScope(policy);
        await StartAgentAsync(new AgentTask { Goal = text, Policy = policy, Engine = "studio" }, resumed: false);
    }

    /// <summary>Before an Unattended task starts: the scope it will run in (and the warning when it has none).</summary>
    private void AnnounceUnattendedScope(AgentPolicy policy)
    {
        if (policy.Mode != "unattended") return;
        var (lines, warnings) = AgentScopeSummary.Unattended(policy);
        Note("Unattended: this task runs without asking only inside this scope. " + string.Join(" · ", lines), Muted);
        foreach (var w in warnings) Note("⚠ " + w, Warn);
    }

    /// <summary>What the person's instruction changed (the parser's summary), as a note and a "what changed" row on the timeline.</summary>
    private void ShowInstructionEffect(string text, string kind, string effect)
    {
        if (effect.Length > 0) Note("What changed: " + effect, Lilac);
        AddTimelineNote("You: " + AiProviders.Trim(text, 100),
            effect.Length > 0 ? "What changed: " + effect : kind is "progress" or "query" ? "answered from the task record" : "sent to the agent",
            effect.Length > 0 ? "" : kind is "stop" or "pause" or "resume" or "takeover" or "handback" ? kind : "applied before its next action", effect.Length > 0 ? "warn" : "good");
    }

    internal const string NoProtectedRouteMessage = "The Background browser needs a verified protected route (a VPN tunnel or a configured proxy), and none is available right now. Nothing was started. Connect first, or choose the Studio browser.";

    /// <summary>Checks only: approval cards removed because their request was withdrawn (stop or a new instruction).</summary>
    internal int ApprovalCardsWithdrawnForChecks { get; private set; }
    internal const string ApprovalSupersededNote = "That approval is no longer needed: your new instruction replaced it.";
    internal const string StudioNoProtectedRouteMessage = "The Studio has no protected connection right now (VPN tunnel or proxy). Agent tasks run, and reach the AI provider, only through one. Connect, then try again.";
    internal const string RouteLostNote = "Paused: the protected route (VPN tunnel or proxy) was lost. Nothing more is done in the browser or sent to the AI provider until it is back; then press Resume.";

    /// <summary>
    /// Set by the Studio window: the Studio's gateway. An Agent task needs it on a protected route (VPN tunnel or
    /// configured proxy) on both engines; the task holds that route (the gateway blocks traffic instead of going direct)
    /// and is paused the moment the route stops being protected.
    /// </summary>
    internal Func<BrowserProxyGateway?>? ProtectedGateway { get; set; }

    private TaskCompletionSource? _agentFinished;

    // ------------------------------------------------------------------ outcome uncertain: the person's answer

    private readonly StackPanel _uncertainBox = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
    private string _uncertainShown = "";
    internal IReadOnlyList<Button> UncertainButtonsForChecks => All<Button>(_uncertainBox).ToList();
    internal string UncertainTextForChecks => _uncertainBox.Visibility == Visibility.Visible ? string.Join("\n", All<TextBlock>(_uncertainBox).Select(t => t.Text)) : "";
    internal string ApprovalTextForChecks => _approval.Visibility == Visibility.Visible && _approval.Child is Panel p ? string.Join("\n", p.Children.OfType<TextBlock>().Select(t => t.Text)) : "";

    /// <summary>Why an answer was not accepted (the runtime refuses an action that is no longer uncertain, or a second "did not happen").</summary>
    private static string RefusedAnswer(string key, AgentUncertainResolution how) => how == AgentUncertainResolution.DidNotHappen
        ? $"Not accepted: “{key}” may be tried again only once, and that attempt has already been allowed (or it is no longer uncertain). Check the website: if it happened, press “It happened”; otherwise stop the task."
        : $"Not accepted: “{key}” is no longer waiting for your answer.";

    /// <summary>One uncertain action: its key, "It happened" and "It did not happen" (named for screen readers), and the answer's outcome.</summary>
    private UIElement UncertainRow(string key, Action<AgentUncertainResolution, TextBlock> answer)
    {
        var row = new StackPanel { Margin = new Thickness(0, 2, 0, 4) };
        row.Children.Add(new TextBlock { Text = "Did this happen? " + key, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.Text });
        var said = new TextBlock { FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Muted };
        var buttons = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        Button Choice(string text, AgentUncertainResolution how, string tip)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0), ToolTip = tip };
            b.SetResourceReference(StyleProperty, "Small");
            System.Windows.Automation.AutomationProperties.SetName(b, text + ": " + AiProviders.Trim(key, 80));
            b.Click += (_, _) => answer(how, said);
            buttons.Children.Add(b);
            return b;
        }
        Choice("It happened", AgentUncertainResolution.Happened, "You checked the website and it was done: it counts as done and is never repeated.");
        Choice("It did not happen", AgentUncertainResolution.DidNotHappen, "You checked the website and it was not done: the agent may try it once more, and will always ask you first.");
        row.Children.Add(buttons);
        row.Children.Add(said);
        return row;
    }

    /// <summary>While the running task waits in Outcome uncertain, its uncertain actions are shown with the two answers.</summary>
    private void SyncUncertainCard()
    {
        string[] keys = [];
        if (_runtime is { } r && r.State.Status == AgentTaskStatus.OutcomeUncertain)
            for (var attempt = 0; attempt < 3; attempt++) { try { keys = r.State.UncertainActions.ToArray(); break; } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { } }
        var signature = string.Join("\n", keys);
        if (signature == _uncertainShown) return;
        _uncertainShown = signature;
        _uncertainBox.Children.Clear();
        _uncertainBox.Visibility = keys.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (keys.Length == 0) return;
        var card = new StackPanel();
        card.Children.Add(new TextBlock { Text = "Outcome uncertain: check the website, then tell AutoWeaver what happened.", FontWeight = FontWeights.SemiBold, FontSize = 12, Foreground = Warn, TextWrapping = TextWrapping.Wrap });
        foreach (var key in keys)
            card.Children.Add(UncertainRow(key, (how, said) =>
            {
                if (_runtime is not { } running) return;
                if (!running.ResolveUncertain(key, how)) { said.Text = RefusedAnswer(key, how); said.Foreground = Bad; Note(said.Text, Bad); return; }
                said.Text = how == AgentUncertainResolution.Happened ? "Recorded: it happened." : "Recorded: it did not happen (one more attempt, always asked).";
                SyncUncertainCard();
            }));
        var host = UiTheme.Inset(card);
        System.Windows.Automation.AutomationProperties.SetName(host, "Outcome uncertain");
        _uncertainBox.Children.Add(host);
    }
    private BrowserProxyGateway? _agentRoute;
    /// <summary>The running task's protected route is lost (the task stays paused until it is back).</summary>
    private bool RouteLost => _agentRoute is { } g && !BrowserProxyGateway.IsProtected(g.Mode);

    /// <summary>An agent task is starting or running (the window asks before closing).</summary>
    internal bool AgentTaskRunning => _agentFinished is { Task.IsCompleted: false };

    /// <summary>Stops the running agent task and waits (bounded) until its browser is closed. True when it ended in time.</summary>
    internal async Task<bool> StopAgentAndWaitAsync(TimeSpan bound)
    {
        if (_agentFinished is not { } finished) return true;
        try { _run?.Cancel(); } catch (ObjectDisposedException) { }
        try { await finished.Task.WaitAsync(bound); return true; }
        catch (TimeoutException) { return false; }
    }

    private async Task StartAgentAsync(AgentTask task, bool resumed)
    {
        if (EvaluationRunning) { SetState("error", EvaluationRunningMessage); return; }
        if (!resumed) task.Engine = EngineChoiceForChecks;
        var background = task.Engine == "background";
        if (!background && _workflowRunning()) { SetState("error", "A workflow is running in the Studio. The agent waits until it ends."); return; }
        var agent = SelectedAgent();
        if (agent == null) { SetState("error", "Choose or set up an AI Completion Agent first."); LoadAgents(); return; }
        IDisposable? lease = null, routeHold = null;
        IAiModeBrowser? browser; Uri? gateway;
        IAsyncDisposable? owned = null;
        BrowserProxyGateway? routeGateway = null;
        BrowserAutomation.AiModeBrowser? studio = null;
        Action<BrowserProxyMode>? watchRoute = null;
        IAiProvider? createdProvider = null;   // the provider made for this task (its HTTP connections end with the task)
        var finished = _agentFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentTaskStatus? endedStatus = null;
        var starting = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var startClock = System.Diagnostics.Stopwatch.StartNew();
        _run = starting;   // marks the panel busy while the browser starts
        try
        {
            if (background && TestIsolation.Active && BackgroundBrowserForChecks != null)
            {
                // Checks only: a stand-in browser and a stated route (the real route rules are checked by --agent-browser-check).
                var route = BackgroundRoute?.Invoke() ?? default;
                if (route.Gateway is not { IsLoopback: true } || !route.Protected)
                { SetState("error", NoProtectedRouteMessage); Note(NoProtectedRouteMessage, Bad); return; }
                gateway = route.Gateway;
                browser = await BackgroundBrowserForChecks(starting.Token); owned = browser as IAsyncDisposable;
            }
            else if (background)
            {
                // Fail closed: a Background task never runs without this process's gateway on a protected route.
                routeGateway = ProtectedGateway?.Invoke();
                if (routeGateway == null || !BrowserProxyGateway.IsProtected(routeGateway.Mode))
                { SetState("error", NoProtectedRouteMessage); Note(NoProtectedRouteMessage, Bad); return; }
                gateway = new Uri(routeGateway.ProxyUri);
                try { var started = await StartBackgroundBrowserAsync(routeGateway, line => Dispatcher.BeginInvoke(() => AgentBrowserLog(line)), starting.Token); browser = started; owned = started; }
                catch (OperationCanceledException) when (starting.IsCancellationRequested)
                {
                    var why = startClock.Elapsed >= TimeSpan.FromSeconds(85) ? "The Background browser did not start within 90 seconds. Nothing was done on any website; try again." : "Starting the Background browser was cancelled. Nothing was done on any website.";
                    SetState("error", why); Note(why, Bad); return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { SetState("error", "The Background browser could not start: " + ex.Message); Note("The Background browser could not start: " + ex.Message, Bad); return; }
            }
            else
            {
                if (AcquireBrowser != null)
                {
                    try { lease = await AcquireBrowser("AI Mode agent"); }
                    catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or ObjectDisposedException) { SetState("error", "The browser could not start: " + ex.Message); return; }
                }
                browser = _browser();
                if (browser == null) { SetState("error", "The Studio browser is not ready yet."); return; }
                gateway = browser.Gateway;
                studio = browser as BrowserAutomation.AiModeBrowser;
                routeGateway = ProtectedGateway?.Invoke();
                var protectedNow = routeGateway != null && BrowserProxyGateway.IsProtected(routeGateway.Mode);
                // Agent tasks need the protected route on the Studio engine too (the browser and the AI provider use it).
                // Test processes with a scripted stand-in model only may run on a loopback website without it.
                if (!protectedNow && !(TestIsolation.Active && ProviderForChecks != null))
                { SetState("error", StudioNoProtectedRouteMessage); Note(StudioNoProtectedRouteMessage, Bad); return; }
                if (protectedNow)
                {
                    try { routeHold = routeGateway!.HoldProtectedRoute(); }
                    catch (InvalidOperationException) { SetState("error", StudioNoProtectedRouteMessage); Note(StudioNoProtectedRouteMessage, Bad); return; }
                    if (studio != null) studio.RequireProtectedRoute = true;
                    gateway = new Uri(routeGateway!.ProxyUri);
                }
                else routeGateway = null;
            }
            if (gateway == null && agent.Provider != "local-ai" && !(TestIsolation.Active && ProviderForChecks != null))
            { SetState("error", StudioNoProtectedRouteMessage); return; }
            AutonomousAgentRuntime runtime;
            try
            {
                var provider = TestIsolation.Active && ProviderForChecks != null ? ProviderForChecks : createdProvider = AiProviders.Create(agent, gateway ?? new Uri("http://127.0.0.1:9"));
                ChatGptSignIn.RequireAllowed(agent, unattended: task.Policy.Mode == "unattended");
                runtime = new AutonomousAgentRuntime(task, agent, provider, browser, new PanelHost(this));
            }
            catch (Exception ex) when (ex is AiProviderException or InvalidDataException) { SetState("error", ex.Message); return; }
            // Popups are followed only within the task's website rules.
            if (browser is BackgroundAgentBrowser bgBrowser) bgBrowser.PopupPolicy = address => PopupRule(runtime, browser, address);
            if (studio != null) studio.PopupPolicy = address => PopupRule(runtime, browser, address);
            // The route is watched for the whole task: anything but a protected route pauses it at once.
            _agentRoute = routeGateway;
            if (routeGateway != null)
            {
                watchRoute = mode => Dispatcher.BeginInvoke(() => AgentRouteChanged(runtime, mode));
                routeGateway.RouteChanged += watchRoute;
                if (!BrowserProxyGateway.IsProtected(routeGateway.Mode)) AgentRouteChanged(runtime, routeGateway.Mode);
            }
            if (resumed) Note($"Resuming: {AiProviders.Trim(task.Goal, 140)} ({AgentActionCount.Used(task)} of its {task.Policy.MaxActions} actions are used).", Lilac);
            _runtime = runtime;
            starting.Dispose();
            _run = new CancellationTokenSource();
            _plan.Children.Clear(); _planBox.Visibility = Visibility.Collapsed; _criteria.Text = ""; _criteria.Visibility = Visibility.Collapsed;
            _send.IsEnabled = true; _stop.IsEnabled = true; _pause.IsEnabled = true; _pause.Content = "Pause";
            BeginTaskView(task, agent);
            UpdateMode(); UpdateTakeOver(); SetState("busy", "Working on the goal");
            AgentTaskStatus final;
            try { final = await runtime.RunAsync(_run.Token); }
            catch (OperationCanceledException) { final = AgentTaskStatus.Cancelled; }
            catch (AiProviderException ex) { Note(ex.Message, Bad); final = runtime.State.Status; }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException)
            { Note("The agent stopped: " + ex.Message, Bad); final = runtime.State.Status; }
            var t = runtime.State;
            var line = AgentStatuses.Describe(t.Status == AgentTaskStatus.Running ? final : t.Status) + (t.StatusReason.Length > 0 ? ": " + AiProviders.Trim(t.StatusReason, 220) : "");
            SetState(t.Status is AgentTaskStatus.CompletedVerified ? "idle" : t.Status is AgentTaskStatus.Failed or AgentTaskStatus.OutcomeUncertain ? "error" : "idle", line);
            Note(line, t.Status == AgentTaskStatus.CompletedVerified ? Good : t.Status is AgentTaskStatus.CompletedUnverified or AgentTaskStatus.PartiallyCompleted or AgentTaskStatus.Cancelled ? Warn : Bad);
            _usage.Text = $"This task: {t.ModelCalls} model call(s) · {t.InputTokens:N0} in / {t.OutputTokens:N0} out tokens · about ${t.CostUsd:0.000} (from published prices)";
            _runtime = null;   // the header and the summary now show the finished record
            EndTaskView(t);
            endedStatus = t.Status;
        }
        finally
        {
            try
            {
                if (routeGateway != null && watchRoute != null) routeGateway.RouteChanged -= watchRoute;
                _agentRoute = null; _routeLostTimer?.Stop(); _routeLostTimer = null; HideRouteBox();
                if (studio != null) { studio.PopupPolicy = null; studio.RequireProtectedRoute = false; }
                lease?.Dispose();
                if (owned != null)
                {
                    try { await owned.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60)); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { Note("The Background browser did not close cleanly: " + ex.Message, Warn); }
                }
            }
            finally
            {
                // Always released, whatever failed above; after the browser is closed: only then may a deferred direct route apply.
                routeHold?.Dispose();
                // 0.20.4: each task's provider (an HttpClient and its connection pool) was left for the garbage collector.
                try { createdProvider?.Dispose(); } catch (Exception) { }
            }
            if (_directDeferredSeen && routeGateway?.Mode == BrowserProxyMode.Direct)
                Note("The agent task has ended: the direct connection you chose is now in use.", Muted);
            _directDeferredSeen = false;
            _run?.Dispose(); _run = null; _runtime = null;
            _agentApproval?.TrySetCanceled(); _agentApproval = null; _approval.Visibility = Visibility.Collapsed;
            _send.IsEnabled = true; _stop.IsEnabled = false; _pause.IsEnabled = false; _pause.Content = "Pause";
            _clock.Stop(); RefreshTaskHeader(); SyncUncertainCard();
            UpdateMode(); UpdateTakeOver();
            // A task that ended Paused or Outcome uncertain in this session gets its card now (Resume, the answers, Dismiss).
            if (endedStatus is AgentTaskStatus.Paused or AgentTaskStatus.OutcomeUncertain) LoadRecoveredTasks(recover: false);
            finished.TrySetResult();
        }
    }

    /// <summary>A message from the browser for the person (for example a window AI Mode refused to open).</summary>
    internal void BrowserNote(string text) => Dispatcher.BeginInvoke(() => Note(text, Warn));

    internal const string DirectDeferredNote = "Direct browsing starts when the agent task ends — Stop it to browse directly now.";
    /// <summary>A task whose protected route stays lost this long is stopped, so the connection the person chose applies (checks shorten it).</summary>
    internal static TimeSpan RouteLostTimeout = TimeSpan.FromMinutes(10);
    private readonly StackPanel _routeBox = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
    private System.Windows.Threading.DispatcherTimer? _routeLostTimer;
    private bool _directDeferredSeen;
    internal Button? RouteStopButtonForChecks => All<Button>(_routeBox).FirstOrDefault();
    internal string RouteBoxTextForChecks => _routeBox.Visibility == Visibility.Visible ? string.Join("\n", All<TextBlock>(_routeBox).Select(t => t.Text)) : "";

    /// <summary>The route changed during a task: a lost protected route pauses it (nothing more is done or sent); its return is announced.</summary>
    private void AgentRouteChanged(AutonomousAgentRuntime runtime, BrowserProxyMode mode)
    {
        if (!ReferenceEquals(_runtime, runtime) && _runtime != null) return;
        if (!BrowserProxyGateway.IsProtected(mode))
        {
            if (!runtime.IsPaused) runtime.Pause();
            AgentRouteLostForChecks++;
            Note(RouteLostNote, Bad); SetState("paused", RouteLostNote);
            AddTimelineNote("Protected route lost", "paused", "VPN tunnel or proxy no longer in use", "bad");
            // The person chose the direct connection (VPN off): it applies when the task ends; they can end it now.
            if (_agentRoute?.DirectDeferred == true) { _directDeferredSeen = true; ShowRouteBox(); }
            // A task cannot go on without the route; after a long loss it is stopped, so the person's choice applies.
            _routeLostTimer?.Stop();
            _routeLostTimer = new System.Windows.Threading.DispatcherTimer { Interval = RouteLostTimeout };
            _routeLostTimer.Tick += (_, _) =>
            {
                _routeLostTimer?.Stop();
                if (!ReferenceEquals(_runtime, runtime) || !RouteLost) return;
                Note($"The protected route has been lost for {RouteLostTimeout.TotalMinutes:0} minutes: the task was stopped, so the connection you chose applies.", Warn);
                AgentRouteTimeoutsForChecks++;
                try { _run?.Cancel(); } catch (ObjectDisposedException) { }
            };
            _routeLostTimer.Start();
        }
        else
        {
            _routeLostTimer?.Stop(); HideRouteBox();
            Note("The protected route is available again. Press Resume to continue the task.", Good);
        }
        SyncAgentButtons();
    }

    /// <summary>Checks only: tasks stopped because their protected route stayed lost.</summary>
    internal int AgentRouteTimeoutsForChecks { get; private set; }

    private void ShowRouteBox()
    {
        _routeBox.Children.Clear();
        var card = new StackPanel();
        card.Children.Add(new TextBlock { Text = DirectDeferredNote, FontSize = 12, Foreground = Warn, TextWrapping = TextWrapping.Wrap });
        var stop = new Button { Content = "Stop the task", Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Ends the agent task; its browser closes and the direct connection you chose applies." };
        stop.SetResourceReference(StyleProperty, "Small");
        System.Windows.Automation.AutomationProperties.SetName(stop, "Stop the agent task to browse directly");
        stop.Click += (_, _) => { Note("Stopping the task so that the direct connection applies.", Muted); try { _run?.Cancel(); } catch (ObjectDisposedException) { } };
        card.Children.Add(stop);
        var host = UiTheme.Inset(card);
        System.Windows.Automation.AutomationProperties.SetName(host, "Direct connection waiting for the agent task");
        _routeBox.Children.Add(host);
        _routeBox.Visibility = Visibility.Visible;
    }

    private void HideRouteBox() { _routeBox.Children.Clear(); _routeBox.Visibility = Visibility.Collapsed; }

    /// <summary>Checks only: how many times a task was paused because the protected route was lost.</summary>
    internal int AgentRouteLostForChecks { get; private set; }

    /// <summary>The Background browser's log: warnings are shown as notes, the rest in the activity list.</summary>
    private void AgentBrowserLog(string line)
    {
        if (line.Contains("WARNING", StringComparison.Ordinal) || line.Contains("NOT network-isolated", StringComparison.Ordinal)) Note(line, Warn);
        else Activity(line, "");
    }

    /// <summary>Whether a popup's address may be shown: the task's website rules, as for a navigation (null = allowed).</summary>
    private static string? PopupRule(AutonomousAgentRuntime runtime, IAiModeBrowser browser, Uri address)
    {
        AgentPolicy policy; List<AgentGrant> grants;
        try { policy = runtime.State.Policy.Clone(); grants = runtime.State.Grants.ToList(); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return "the task's website rules could not be read"; }
        var site = AgentPolicyEngine.Site(address.Host);
        var from = AgentPolicyEngine.Site(Uri.TryCreate(browser.CurrentUrl, UriKind.Absolute, out var current) ? current.Host : "");
        var decision = AgentPolicyEngine.Evaluate(policy, grants, site == from ? AgentActionKind.Navigate : AgentActionKind.LeaveSite, site);
        return decision.Verdict switch
        {
            AgentVerdict.Allow => null,
            AgentVerdict.Deny => decision.Reason,
            _ => $"{site} needs your approval ({decision.Reason}); the agent can ask to open it",
        };
    }

    /// <summary>Starts the Background browser for one task: this process's gateway, held on its protected route; the browser and its temporary profile are removed when the task ends.</summary>
    private static async Task<BackgroundAgentBrowser> StartBackgroundBrowserAsync(BrowserProxyGateway gateway, Action<string> log, CancellationToken ct)
    {
        var artifacts = Path.Combine(AppPaths.DataRoot, "AI Mode downloads", "agent-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(artifacts);
        return await BackgroundAgentBrowser.StartAsync(new BackgroundAgentBrowserOptions { Gateway = gateway, ArtifactsDirectory = artifacts, Headless = true, Log = log }, ct);
    }

    private void ToggleAgentPause()
    {
        if (_runtime is not { } r) return;
        if (r.IsPaused && RouteLost) { Note(RouteLostNote, Bad); return; }
        if (r.IsPaused) r.Resume(); else r.Pause();
        SyncAgentButtons();
    }

    private void ToggleTakeOver()
    {
        if (_runtime is not { } r) return;
        if (r.IsTakenOver) r.HandBack(); else r.TakeOver();
        SyncAgentButtons();
    }

    private void SyncAgentButtons()
    {
        if (_runtime is not { } r) return;
        _pause.Content = r.IsPaused && !r.IsTakenOver ? "Resume" : "Pause";
        UpdateTakeOver();
        System.Windows.Automation.AutomationProperties.SetName(_pause, _pause.Content as string == "Resume" ? "Resume the task" : "Pause the task");
        RefreshTaskHeader();
        _pause.IsEnabled = !r.IsTakenOver;
        _send.IsEnabled = true;
    }

    // ------------------------------------------------------------------ progress stream and approvals

    private void AgentReport(AgentEvent e)
    {
        switch (e.Kind)
        {
            case AgentEventKind.Status:
                var state = e.Text.StartsWith("Waiting", StringComparison.Ordinal) || e.Text.StartsWith("Outcome uncertain", StringComparison.Ordinal) ? "waiting"
                    : e.Text.StartsWith("Paused", StringComparison.Ordinal) || e.Text.StartsWith("You have control", StringComparison.Ordinal) ? "paused" : "busy";
                SetState(state, e.Text);
                break;
            case AgentEventKind.Plan: ShowPlan(e.Text); break;
            case AgentEventKind.Criteria: ShowCriteria(e.Text); break;
            case AgentEventKind.Message: if (e.Text.Length > 0) Bubble("AI", e.Text, user: false); break;
            case AgentEventKind.Activity: Activity(e.Text, e.Detail); break;
            case AgentEventKind.Approval: Activity("Approval needed: " + e.Text, e.Detail); AddTimelineNote("Approval needed: " + e.Text, "waiting for you", e.Detail, "warn"); break;
            case AgentEventKind.Usage: Activity(e.Text, ""); if (_runtime is { } r) _usage.Text = $"This task so far: {r.State.ModelCalls} model call(s) · about ${r.State.CostUsd:0.000}"; break;
            case AgentEventKind.Error: Note(e.Text, Bad); break;
            case AgentEventKind.Instruction: Note(e.Text, Lilac); if (e.Text.StartsWith("Permissions updated", StringComparison.Ordinal)) SyncAgentControls(); break;
        }
        if (_shownTask is { } shown) SyncTimeline(shown);
        SyncUncertainCard();
        SyncAgentButtons();
        // SyncAgentButtons already refreshed the header while a task runs (0.20.4: it was built twice per event, each time
        // from a full copy of the task record).
        if (_runtime == null) RefreshTaskHeader();
    }

    private void ShowPlan(string text)
    {
        _plan.Children.Clear();
        foreach (var raw in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var m = System.Text.RegularExpressions.Regex.Match(raw, @"^\[(?<s>\w+)\]\s*(?<t>.*)$");
            var status = m.Success ? m.Groups["s"].Value : "pending";
            var title = m.Success ? m.Groups["t"].Value : raw;
            var (mark, brush) = status switch { "done" => ("✓", Good), "active" => ("▶", Lilac), "blocked" => ("✕", Bad), "skipped" => ("–", Muted), _ => ("○", Muted) };
            var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
            var glyph = new TextBlock { Text = mark, Foreground = brush, Width = 16, FontSize = 12 };
            DockPanel.SetDock(glyph, Dock.Left);
            row.Children.Add(glyph);
            row.Children.Add(new TextBlock { Text = title, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = status == "skipped" ? Muted : UiTheme.Text });
            _plan.Children.Add(row);
        }
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var finished = lines.Count(l => l.StartsWith("[done]", StringComparison.Ordinal) || l.StartsWith("[skipped]", StringComparison.Ordinal));
        _planBox.Header = $"Plan ({finished}/{_plan.Children.Count} done, {_plan.Children.Count - finished} remaining)";
        System.Windows.Automation.AutomationProperties.SetName(_planBox, _planBox.Header as string);
        _planBox.Visibility = _plan.Children.Count > 0 || _criteria.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _planBox.IsExpanded = true;
    }

    /// <summary>The completion criteria AutoWeaver will check at the end, shown above the plan rows (the plan stays as it is).</summary>
    private void ShowCriteria(string text)
    {
        _criteria.Text = text.Length > 0 ? "Done when: " + text : "";
        _criteria.Foreground = Muted;
        _criteria.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_plan.Children.Count == 0) { _planBox.Header = "Plan (no steps yet)"; System.Windows.Automation.AutomationProperties.SetName(_planBox, "Plan (no steps yet)"); }
        if (text.Length > 0) _planBox.Visibility = Visibility.Visible;
    }

    private Task<AgentApprovalAnswer> AgentApprovalAsync(AgentApprovalRecord request, CancellationToken ct)
    {
        if (TestIsolation.Active && AgentApproveForChecks?.Invoke(request) is { } decided) return Task.FromResult(decided);
        var tcs = new TaskCompletionSource<AgentApprovalAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _agentApproval = tcs;
        var registration = ct.Register(() => tcs.TrySetCanceled());
        var card = new StackPanel();
        var kind = request.Kind switch { "Purchase" => "Purchase", "LeaveSite" => "Another website", "Submit" => "Submit or change", "Click" => "Click", "Download" => "Download", "Upload" => "Upload", "PolicyChange" => "Permission change", _ => "Action" };
        var policyChange = request.Kind == "PolicyChange";
        var outside = AgentTaskView.Prop(request, "OutOfScope") is true;
        card.Children.Add(new TextBlock { Text = policyChange ? "Confirm a change to this task's permissions" : outside ? $"Outside this task's permissions · {kind}" : $"Approval needed · {kind}", FontWeight = FontWeights.SemiBold, Foreground = Warn, FontSize = 13 });
        if (outside && !policyChange) card.Children.Add(new TextBlock { Text = "You did not authorise this in advance, so the task is waiting for you.", FontSize = 11.5, Foreground = Muted, TextWrapping = TextWrapping.Wrap });
        card.Children.Add(new TextBlock { Text = request.Action, TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 4, 0, 2) });
        var details = $"Website: {request.Website}" + (request.Effect.Length > 0 ? $"\nWhy it asks: {request.Effect}" : "") + (request.Fields.Length > 0 ? $"\nDetails: {AiProviders.Trim(request.Fields, 300)}" : "");
        card.Children.Add(new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Foreground = Muted });
        // Exactly what approving covers (the permission engine's sentence; until it provides one, the request's own effect text).
        var covers = new TextBlock { Text = (policyChange ? "This change covers: " : "This approval covers: ") + AgentTaskView.ScopeSentence(request), TextWrapping = TextWrapping.Wrap, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(covers, "What this approval covers");
        card.Children.Add(covers);
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        Button Choice(string text, AgentApprovalChoice choice, string style, string tip)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 6, 4), ToolTip = tip };
            System.Windows.Automation.AutomationProperties.SetName(b, text + ": " + AiProviders.Trim(request.Action, 80));
            b.SetResourceReference(StyleProperty, style);
            b.Click += (_, _) => tcs.TrySetResult(new(choice));
            row.Children.Add(b);
            return b;
        }
        if (policyChange)
        {
            // A widening asked for in chat (for example a bigger budget): applied only after this confirmation.
            Choice("Confirm", AgentApprovalChoice.ApproveOnce, "SmallPrimary", "Apply this change to the running task");
            Choice(AgentScopeSummary.KeepLabel(_runtime?.State.Policy.Purchases), AgentApprovalChoice.Deny, "Small", "Leave the task's permissions as they are");
        }
        else
        {
            Choice("Approve once", AgentApprovalChoice.ApproveOnce, "SmallPrimary", "Do this one action");
            // "Approve similar" only where it can grant something (not purchases, uploads, risky submissions or repeats).
            if (request.AllowSimilar)
                Choice("Approve similar", AgentApprovalChoice.ApproveSimilar, "Small", "Approve similar covers exactly: " + AgentTaskView.SimilarScopeSentence(request) + " (a repeat of something already done still asks)");
            Choice("Deny", AgentApprovalChoice.Deny, "Small", "Do not do this; the agent looks for another way or stops");
            Choice("Skip", AgentApprovalChoice.Skip, "Small", "Leave this step out and continue with the rest");
        }
        card.Children.Add(row);
        _approval.Child = card; _approval.Padding = new Thickness(12, 10, 12, 10); _approval.CornerRadius = new CornerRadius(10);
        _approval.BorderBrush = Warn; _approval.BorderThickness = new Thickness(1); _approval.Background = UiTheme.BannerFor(UiStatus.Warning);
        _approval.Visibility = Visibility.Visible;
        _upper.ScrollToTop();
        return tcs.Task.ContinueWith(t =>
        {
            registration.Dispose();
            Dispatcher.InvokeAsync(() => { if (_agentApproval == tcs) { _approval.Visibility = Visibility.Collapsed; _agentApproval = null; } });
            if (t.IsCanceled)
            {
                // Stopped, or superseded by a new instruction: the card goes, and the person is told why.
                Dispatcher.InvokeAsync(() =>
                {
                    var stopped = _run == null || _run.IsCancellationRequested;
                    var note = stopped ? "That approval is no longer needed: the task was stopped." : ApprovalSupersededNote;
                    ApprovalCardsWithdrawnForChecks++;
                    Note(note, Muted);
                    AddTimelineNote(request.Action, "no longer needed", stopped ? "the task was stopped" : "your new instruction replaced it", "warn");
                });
                throw new OperationCanceledException(ct);
            }
            var answer = t.Result;
            Dispatcher.InvokeAsync(() => AddTimelineNote(request.Action, policyChange ? (answer.Choice == AgentApprovalChoice.ApproveOnce ? "you confirmed the change" : "you kept the current limits") : answer.Choice switch { AgentApprovalChoice.ApproveOnce => "you approved once", AgentApprovalChoice.ApproveSimilar => "you approved similar", AgentApprovalChoice.Skip => "you skipped", _ => "you denied" }, request.Website, answer.Choice is AgentApprovalChoice.ApproveOnce or AgentApprovalChoice.ApproveSimilar ? "good" : "warn"));
            Dispatcher.InvokeAsync(() => Activity(answer.Choice switch { AgentApprovalChoice.ApproveOnce => "You approved", AgentApprovalChoice.ApproveSimilar => "You approved similar actions", AgentApprovalChoice.Skip => "You skipped", _ => "You denied" } + ": " + request.Action, request.Website));
            return answer;
        }, TaskScheduler.Default);
    }

    /// <summary>The runtime may report from any thread: everything is shown on the panel's thread.</summary>
    private sealed class PanelHost(AiModePanel panel) : IAgentHost
    {
        public Task<AgentApprovalAnswer> RequestApprovalAsync(AgentApprovalRecord request, CancellationToken ct)
            => panel.Dispatcher.CheckAccess() ? panel.AgentApprovalAsync(request, ct) : panel.Dispatcher.InvokeAsync(() => panel.AgentApprovalAsync(request, ct)).Task.Unwrap();
        public void Report(AgentEvent e)
        {
            if (panel.Dispatcher.CheckAccess()) panel.AgentReport(e);
            else panel.Dispatcher.InvokeAsync(() => panel.AgentReport(e));
        }
    }

    // ------------------------------------------------------------------ permissions editor

    /// <summary>Checks only: answers the "remove a default blocked file type?" confirmation (null shows the real dialog).</summary>
    internal static Func<IReadOnlyList<string>, bool>? ConfirmRemoveDefaultTypesForChecks;
    /// <summary>Checks only: the permissions window that is open (to read its category states).</summary>
    internal static Window? PermissionsWindowForChecks { get; private set; }

    private void ShowAgentPermissions()
    {
        var current = (_runtime?.State.Policy ?? _settings.AgentPolicy).Clone();
        var schema2 = PolicyAccess.Schema2;
        var window = new Window { Title = "AI Mode · Agent permissions", Width = 600, SizeToContent = SizeToContent.Height, MaxHeight = SystemParameters.WorkArea.Height - 40, Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        window.SetResourceReference(StyleProperty, typeof(Window));
        var panel = new StackPanel { Margin = new Thickness(20) };
        Action refresh = () => { };
        panel.Children.Add(AiCompletionAgentsWindow.Heading("Agent permissions", 18));
        panel.Children.Add(new TextBlock { Text = _runtime != null ? "Changes apply to the running task from its next action, and to new tasks." : "New agent tasks start with these permissions.", Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 8) });
        TextBlock Section(string text) { var t = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 2) }; panel.Children.Add(t); return t; }
        TextBlock Hint(string text) { var t = new TextBlock { Text = text, Foreground = Muted, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 2) }; panel.Children.Add(t); return t; }
        CheckBox Toggle(string text, bool value, string tip = "")
        {
            var c = new CheckBox { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, IsChecked = value, Margin = new Thickness(0, 3, 0, 3), ToolTip = tip.Length > 0 ? tip : null };
            c.SetResourceReference(Control.ForegroundProperty, "Text");
            System.Windows.Automation.AutomationProperties.SetName(c, AiProviders.Trim(text, 90));
            c.Checked += (_, _) => refresh(); c.Unchecked += (_, _) => refresh();
            panel.Children.Add(c); return c;
        }
        TextBox Lines(string label, IEnumerable<string> values, int height = 44)
        {
            panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 6, 0, 3), TextWrapping = TextWrapping.Wrap });
            var box = new TextBox { Text = string.Join(Environment.NewLine, values), AcceptsReturn = true, Height = height, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            box.TextChanged += (_, _) => refresh();
            panel.Children.Add(box); return box;
        }
        WrapPanel? numbers = null;
        TextBox Num(string label, string value, double width = 70)
        {
            if (numbers == null) { numbers = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) }; panel.Children.Add(numbers); }
            var s = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 6) };
            s.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 12 });
            var box = new TextBox { Text = value, Width = width };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            box.TextChanged += (_, _) => refresh();
            s.Children.Add(box); numbers.Children.Add(s); return box;
        }
        var inv = CultureInfo.InvariantCulture;
        var unattendedNow = current.Mode == "unattended";

        Section("How the agent works");
        var unattended = Toggle(schema2
                ? "Unattended: works through everything inside the permissions below without asking"
                : "Unattended: works through everything these permissions allow without stopping; anything outside them waits for your approval, or ends the task if set to Stop (the task's time limit still applies)", unattendedNow,
            schema2 ? "Anything outside the permissions is handled by the setting below. An agent signed in with a ChatGPT plan needs “Use in scheduled runs”." : "Also: with no allowed-website list, other websites are allowed without asking; an agent signed in with a ChatGPT plan needs “Use in scheduled runs”.");
        ComboBox? outOfScope = null;
        if (PolicyAccess.HasOutOfScope)
        {
            panel.Children.Add(new TextBlock { Text = "When something is outside the permissions (Unattended only)", FontSize = 12, Margin = new Thickness(0, 6, 0, 3), TextWrapping = TextWrapping.Wrap });
            outOfScope = new ComboBox { Width = 330, HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Pause: the task waits for you, with a notice, and continues if you approve. Stop: the task ends as Blocked and says what it was refused." };
            outOfScope.Items.Add(new ComboBoxItem { Tag = "pause", Content = "Pause and wait for me" });
            outOfScope.Items.Add(new ComboBoxItem { Tag = "stop", Content = "Stop the task (ends as Blocked)" });
            outOfScope.SelectedIndex = PolicyAccess.StopsOutOfScope(current) ? 1 : 0;
            System.Windows.Automation.AutomationProperties.SetName(outOfScope, "When something is outside the permissions");
            outOfScope.SelectionChanged += (_, _) => refresh();
            panel.Children.Add(outOfScope);
        }
        var fill = Toggle("Fill in non-sensitive fields", current.AllowFill);

        Section("Auto-Approve: what runs without asking");
        CheckBox? auto = null, submit = null, subs = null, accounts = null, upApprove = null;
        TextBox? subSites = null, accountSites = null;
        if (schema2)
        {
            Hint("Each category is its own permission. A category that is on but missing what it needs is shown below as incomplete, and then refuses or asks, never guesses.");
            subs = Toggle("Submissions: submit forms (sign-ups, bookings, enquiries) without asking", AgentScopeSummary.SubmissionsOn(current));
            subSites = Lines("Websites for submissions (one per line; empty = the task's websites)", PolicyAccess.Lines(current, "SubmissionSites"), 36);
            accounts = Toggle("Account changes: change settings or account details without asking", AgentScopeSummary.AccountChangesOn(current));
            accountSites = Lines("Websites for account changes (one per line; empty = the task's websites)", PolicyAccess.Lines(current, "AccountChangeSites"), 36);
            upApprove = Toggle("Uploads: send files from the upload folders (set under Files) without asking", PolicyAccess.Flag(current, "ApproveUploads") || current.AutoApprove && current.AllowUploads);
        }
        else
        {
            auto = Toggle("Auto-Approve: actions these permissions cover run without asking", current.AutoApprove);
            submit = Toggle("With Auto-Approve, submit forms and change account details on the allowed websites", current.AutoSubmit, "Sign-ups, bookings, settings changes. Payments are governed by the purchase limits below.");
        }
        var states = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(states, "Auto-Approve status per category");
        panel.Children.Add(states);

        Section("Websites");
        var allowed = Lines("Allowed websites (one per line, e.g. example.com; empty = any website" + (schema2 ? ")" : ", other websites ask in Ask first)"), current.AllowedSites);
        TextBox? suffixes = null;
        if (PolicyAccess.Has("AllowedSiteSuffixes")) suffixes = Lines("Allowed website endings (one per line, e.g. .uk or .co.uk: any website that ends this way is allowed)", PolicyAccess.Lines(current, "AllowedSiteSuffixes"), 36);
        var blocked = Lines("Never use these websites", current.BlockedSites);

        Section("Purchases");
        var buy = Toggle(schema2 ? "Purchases: approve orders within these limits without asking" : "Allow purchases under these limits (with Auto-Approve; otherwise each order asks)", current.Purchases is { MaxTotal: > 0 } && (!schema2 || AgentScopeSummary.PurchasesWanted(current)));
        var merchants = Lines("Merchants (one per line; empty = the exact allowed websites above, not suffixes; with neither, no shop is approved and no purchase is automatic)", current.Purchases?.Merchants ?? new List<string>(), 36);
        numbers = null;
        var currency = Num("Currency", current.Purchases?.Currency ?? "GBP", 52);
        var perOrder = Num("Per order", (current.Purchases?.MaxPerOrder ?? 0).ToString("0.##", inv));
        var total = Num("Total", (current.Purchases?.MaxTotal ?? 0).ToString("0.##", inv));
        TextBox? postcodes = null, countries = null;
        if (current.Purchases == null ? typeof(PurchasePolicy).GetProperty("DeliveryPostcodes") != null : current.Purchases.GetType().GetProperty("DeliveryPostcodes") != null)
        {
            postcodes = Lines("Delivery postcodes (one per line; optional: the checkout page must show one of them for an automatic order)", current.Purchases == null ? new List<string>() : PolicyAccess.Lines(current.Purchases, "DeliveryPostcodes"), 30);
            countries = Lines("Delivery countries (one per line; optional)", current.Purchases == null ? new List<string>() : PolicyAccess.Lines(current.Purchases, "DeliveryCountries"), 30);
        }

        Section("Files");
        var downloads = Toggle("Download files", current.AllowDownloads);
        var downloadFolder = Lines("Download folder (full path; empty = AI Mode downloads)", current.DownloadFolder.Length > 0 ? new[] { current.DownloadFolder } : Array.Empty<string>(), 26);
        var shownTypes = current.GetType().GetProperty("EffectiveBlockedTypes")?.GetValue(current) as IEnumerable<string> ?? current.BlockedDownloadTypes;
        var blockedTypes = Lines("Blocked file types (one per line, e.g. .exe). Downloads of these types are always refused. Removing one of the defaults asks you to confirm.", shownTypes, 62);
        Hint("Defaults: " + string.Join(" ", AgentPolicy.DefaultBlockedDownloadTypes));
        numbers = null;
        var maxMb = Num("Largest download (MB, 1 to 4096)", (current.MaxDownloadBytes <= 0 ? 4096m : Math.Ceiling(current.MaxDownloadBytes / 1048576m)).ToString("0.##", inv), 80);
        var uploads = Toggle("Upload files from these folders", current.AllowUploads);
        var uploadFolders = Lines("Upload folders (full paths, one per line)", current.UploadFolders, 36);

        Section("Limits per task");
        numbers = null;
        var actions = Num("Actions", current.MaxActions.ToString(inv));
        var minutes = Num("Minutes", current.MaxMinutes.ToString(inv));
        var cost = Num("Max AI cost (USD)", current.MaxCostUsd.ToString("0.##", inv));
        var error = new TextBlock { Foreground = Bad, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetLiveSetting(error, System.Windows.Automation.AutomationLiveSetting.Assertive);
        System.Windows.Automation.AutomationProperties.SetName(error, "Permissions error");
        panel.Children.Add(error);
        var save = new Button { Content = "Save", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0), IsDefault = true, MinWidth = 80 };
        save.SetResourceReference(StyleProperty, "Primary");
        System.Windows.Automation.AutomationProperties.SetName(save, "Save agent permissions");
        static List<string> Split(TextBox box) => box.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        static string Ext(string t) { t = t.Trim().ToLowerInvariant(); return t.Length == 0 || t[0] == '.' ? t : "." + t; }

        // The form as a policy (not validated, not saved): used for the live category states and by Save.
        AgentPolicy? Collect(out string problem)
        {
            problem = "";
            var p = current.Clone();
            p.Mode = unattended.IsChecked == true ? "unattended" : "askFirst";
            if (outOfScope?.SelectedItem is ComboBoxItem { Tag: string oos }) PolicyAccess.SetText(p, "WhenOutOfScope", oos);
            p.AllowFill = fill.IsChecked == true;
            if (schema2)
            {
                p.AutoApprove = false; p.AutoSubmit = false;   // the categories below replace the all-in-one switch
                PolicyAccess.SetFlag(p, "ApproveSubmissions", subs!.IsChecked == true); PolicyAccess.SetLines(p, "SubmissionSites", Split(subSites!).Select(AgentPolicyEngine.Site).Where(s => s.Length > 0).ToList());
                PolicyAccess.SetFlag(p, "ApproveAccountChanges", accounts!.IsChecked == true); PolicyAccess.SetLines(p, "AccountChangeSites", Split(accountSites!).Select(AgentPolicyEngine.Site).Where(s => s.Length > 0).ToList());
                PolicyAccess.SetFlag(p, "ApproveUploads", upApprove!.IsChecked == true);
                PolicyAccess.SetFlag(p, "ApprovePurchases", buy.IsChecked == true);
            }
            else { p.AutoApprove = auto!.IsChecked == true; p.AutoSubmit = submit!.IsChecked == true; }
            p.AllowedSites = Split(allowed).Select(AgentPolicyEngine.Site).Where(s => s.Length > 0).ToList();
            if (suffixes != null) PolicyAccess.SetLines(p, "AllowedSiteSuffixes", Split(suffixes).Select(Ext).Where(s => s.Length > 0).Distinct().ToList());
            p.BlockedSites = Split(blocked).Select(AgentPolicyEngine.Site).Where(s => s.Length > 0).ToList();
            p.AllowDownloads = downloads.IsChecked == true; p.DownloadFolder = Split(downloadFolder).FirstOrDefault() ?? "";
            p.BlockedDownloadTypes = Split(blockedTypes).Select(Ext).Where(s => s.Length > 0).Distinct().ToList();
            if (!decimal.TryParse(maxMb.Text, NumberStyles.Number, inv, out var mb) || mb < 1 || mb > 4096) { problem = "The largest download must be between 1 and 4096 MB."; return null; }
            p.MaxDownloadBytes = (long)(mb * 1048576m);
            p.AllowUploads = uploads.IsChecked == true; p.UploadFolders = Split(uploadFolders);
            if (!int.TryParse(actions.Text, NumberStyles.Integer, inv, out var a) || !int.TryParse(minutes.Text, NumberStyles.Integer, inv, out var m) || !decimal.TryParse(cost.Text, NumberStyles.Number, inv, out var c))
            { problem = "Limits must be numbers."; return null; }
            p.MaxActions = a; p.MaxMinutes = m; p.MaxCostUsd = c;
            if (buy.IsChecked == true)
            {
                if (!decimal.TryParse(perOrder.Text, NumberStyles.Number, inv, out var po) || !decimal.TryParse(total.Text, NumberStyles.Number, inv, out var to) || to <= 0)
                { problem = "Purchase limits must be numbers, with a total above zero."; return null; }
                p.Purchases = new PurchasePolicy { Merchants = Split(merchants).Select(AgentPolicyEngine.Site).Where(s => s.Length > 0).ToList(), Currency = currency.Text.Trim().ToUpperInvariant(), MaxPerOrder = po, MaxTotal = to, Spent = current.Purchases?.Spent ?? 0 };
                if (postcodes != null) { PolicyAccess.SetLines(p.Purchases, "DeliveryPostcodes", Split(postcodes)); PolicyAccess.SetLines(p.Purchases, "DeliveryCountries", Split(countries!)); }
            }
            else p.Purchases = null;
            return p;
        }

        refresh = () =>
        {
            states.Children.Clear();
            var p = Collect(out _) ?? current;
            foreach (var cat in AgentScopeSummary.Categories(p))
            {
                var line = new TextBlock { Text = cat.Text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1), Foreground = cat.State == "on" ? Good : cat.State == "incomplete" ? Bad : Muted, Tag = cat.State };
                System.Windows.Automation.AutomationProperties.SetName(line, (cat.State == "incomplete" ? "Incomplete. " : "") + cat.Text);
                states.Children.Add(line);
            }
        };
        refresh();

        save.Click += (_, _) =>
        {
            var p = Collect(out var problem);
            if (p == null) { error.Text = problem; return; }
            try { p.Validate(); }
            catch (InvalidDataException ex) { error.Text = ex.Message; return; }
            // Removing one of the default blocked types (programs, installers, scripts) takes an explicit confirmation.
            var removed = AgentPolicy.DefaultBlockedDownloadTypes.Where(d => !p.BlockedDownloadTypes.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();
            var wasRemoved = AgentPolicy.DefaultBlockedDownloadTypes.Where(d => !current.BlockedDownloadTypes.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();
            var newlyRemoved = removed.Except(wasRemoved, StringComparer.OrdinalIgnoreCase).ToList();
            if (newlyRemoved.Count > 0)
            {
                var ok = TestIsolation.Active && ConfirmRemoveDefaultTypesForChecks != null ? ConfirmRemoveDefaultTypesForChecks(newlyRemoved)
                    : UiDialog.Show(window, $"Allow the agent to download {string.Join(", ", newlyRemoved)} files?\n\nThese are programs, installers or scripts that can harm this computer. Downloads of these types are refused unless you allow them here.", "Remove a blocked file type?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
                if (!ok) { error.Text = $"Not saved: {string.Join(", ", newlyRemoved)} stay blocked until you confirm removing them."; return; }
                PolicyAccess.SetFlag(p, "AllowUnblockingDefaultTypes", true);
            }
            else if (removed.Count == 0) PolicyAccess.SetFlag(p, "AllowUnblockingDefaultTypes", false);
            ChangePolicy(target => PolicyAccess.CopyAll(p, target));
            window.Close();
        };
        panel.Children.Add(save);
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        window.Loaded += (_, _) => PermissionsWindowForChecks = window;
        window.Closed += (_, _) => { if (ReferenceEquals(PermissionsWindowForChecks, window)) PermissionsWindowForChecks = null; };
        if (TestIsolation.Active && PermissionsForChecks != null) { window.Loaded += (_, _) => { PermissionsForChecks(window, save); }; }
        window.ShowDialog();
    }

    /// <summary>Checks only: drives the permissions window once it has loaded.</summary>
    internal static Action<Window, Button>? PermissionsForChecks;
}
