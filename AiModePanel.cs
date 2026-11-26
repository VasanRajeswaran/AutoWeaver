using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// The AI Mode panel beside the Studio browser: Ask (answers and highlights, never changes the page) and Act (the AI
/// operates the page through validated actions, with approval for consequential ones). It reuses the AI Completion
/// Agents (credentials, models, network route) and talks to the page only through <see cref="IAiModeBrowser"/>.
/// </summary>
public sealed partial class AiModePanel : Border
{
    private static Brush Muted => UiTheme.Muted;
    private static Brush Lilac => UiTheme.AccentText;
    private static Brush Good => UiTheme.Success;
    private static Brush Warn => UiTheme.Warning;
    private static Brush Bad => UiTheme.Error;
    /// <summary>Checks only (honoured in test processes alone): a stand-in model for every agent.</summary>
    internal static IAiProvider? ProviderForChecks;
    internal static Func<string, string?>? ChooseFileForChecks;
    internal static Func<AiModeApproval, bool?>? ApproveForChecks;
    /// <summary>Checks only: an approval that takes time (the page may change while it is open).</summary>
    internal static Func<AiModeApproval, Task<bool?>>? ApproveForChecksAsync;

    private readonly Func<IAiModeBrowser?> _browser;
    private readonly Func<bool> _workflowRunning;
    private readonly Action _openAgents;
    private readonly AiModeSettings _settings = AiModeSettings.Load();
    private readonly ComboBox _agent = new() { MinHeight = 28 };
    private readonly TextBlock _model = new() { FontSize = 11, Foreground = Muted, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _viewing = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _status = new() { FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    private readonly Border _badgeHost = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 2, 0, 0) };
    private readonly TextBlock _modeHelp = new();
    private readonly TextBlock _sharing = new();
    private readonly System.Text.StringBuilder _pendingDelta = new();
    private readonly System.Windows.Threading.DispatcherTimer _flush = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private int _activityCount;
    private readonly RadioButton _ask = new() { Content = "Ask", GroupName = "aimode", IsChecked = true, Padding = new Thickness(14, 4, 14, 4) };
    private readonly RadioButton _act = new() { Content = "Act", GroupName = "aimode", Padding = new Thickness(14, 4, 14, 4) };
    private readonly ComboBox _visual = new() { Width = 150, FontSize = 12 };
    private readonly StackPanel _messages = new();
    /// <summary>An instruction to operate the page ("click…", "can you fill…"): in Ask mode the user is told to switch to Act.</summary>
    internal static bool LooksLikeInstruction(string request) => System.Text.RegularExpressions.Regex.IsMatch(request, @"^\s*(please\s+|can you\s+|i want you to\s+|could you\s+)?(click|press|tap|enter|type|fill|open|go to|navigate|select|choose|tick|check|submit|download|log ?in|sign in)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private readonly ScrollViewer _scroll;
    private readonly ScrollViewer _upper;
    private bool? _short;

    /// <summary>
    /// On a short panel (under 640 px: a laptop or 175-200% scaling) the secondary captions (model line, what is shared,
    /// mode help, usage) collapse into tooltips, and the approval/activity area takes at most a quarter of the height.
    /// </summary>
    private void FitHeight()
    {
        var h = ActualHeight;
        _upper.MaxHeight = Math.Max(90, h * (h < 640 ? 0.25 : 0.38));
        var isShort = h < 640;
        if (isShort == _short) return;
        _short = isShort;
        var v = isShort ? Visibility.Collapsed : Visibility.Visible;
        _model.Visibility = v; _sharing.Visibility = v; _modeHelp.Visibility = v; _usage.Visibility = v;
        _prompt.MinHeight = isShort ? 40 : 54;
    }
    private readonly WrapPanel _suggestions = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly Border _approval = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _activity = new();
    private readonly Expander _activityBox;
    private readonly TextBox _prompt = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 54, MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
    private readonly Button _send, _stop, _pause;
    private readonly TextBlock _hint = new();
    private readonly TextBlock _usage = new() { FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _privacy = new() { FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _setup = new() { Visibility = Visibility.Collapsed };
    private AiModeSession? _session;
    private string _sessionKey = "";
    private CancellationTokenSource? _run;
    private AiAnswerText? _streaming;
    private TaskCompletionSource<bool>? _pendingApproval;

    /// <summary>idle, busy, waiting, paused, error: shown on the panel and on the AI Mode button.</summary>
    public string State { get; private set; } = "idle";
    public event Action<string>? StateChanged;
    public bool Busy => _run != null;
    /// <summary>A model qualification evaluation is using the Studio browser (ModelQualificationWindow): new AI Mode and Agent work waits.</summary>
    internal static volatile bool EvaluationRunning;
    internal const string EvaluationRunningMessage = "A model evaluation is running in the Studio browser. AI Mode and Agent mode wait until it ends.";
    public string ModelLine => _model.Text;
    public string StatusText => _status.Text;
    public IReadOnlyList<string> Transcript => _messages.Children.OfType<FrameworkElement>().Select(c => c is Border b ? (b.Tag as string ?? "") + ": " + (b.Child is AiAnswerText answer ? answer.Text : (b.Child as TextBlock)?.Text ?? "") : "note: " + ((c as TextBlock)?.Text ?? "")).ToList();

    /// <summary>Layout check only: a sample conversation, an approval card and activity (nothing is sent).</summary>
    internal void Preview()
    {
        _viewing.Text = "Viewing: Settings · Acme Cloud Console · console.example";
        Bubble("you", "Where do I find advanced settings?", user: true);
        Bubble("AI", "Advanced settings are on this page: use “Show advanced settings” [E004]. It reveals API access and the region.", user: false);
        Note("✦ Highlighted on the page: “Show advanced settings”", Lilac);
        Bubble("you", "Open them and enable API access.", user: true);
        Activity("Read the page: 9 controls", ""); Activity("Clicking “Show advanced settings” — done", "click · 182 ms");
        _ = AskApprovalAsync(new AiModeApproval("Tick “Enable API access”", "Enable API access", "console.example", "Turns on API access for this project", ""));
        _activityBox.IsExpanded = true;
        SetState("waiting", "Waiting for your approval");
        _usage.Text = "This conversation: 3 request(s) · 5,812 in / 214 out tokens (provider-reported)";
        UpdateMode();
    }

    /// <summary>Chooses the agent (as the picker does).</summary>
    internal void SelectAgent(string id)
    {
        _settings.AgentId = id; _settings.Save();
        LoadAgents();
    }

    public AiModePanel(Func<IAiModeBrowser?> browser, Func<bool> workflowRunning, Action openAgents)
    {
        _browser = browser; _workflowRunning = workflowRunning; _openAgents = openAgents;
        Width = Math.Clamp(_settings.PanelWidth, 340, 900); MinWidth = 320;
        BorderThickness = new Thickness(1, 0, 0, 0);
        SetResourceReference(BorderBrushProperty, "Line");
        SetResourceReference(BackgroundProperty, "Chrome");
        var outer = new Grid();
        Child = outer;
        var root = new DockPanel { Margin = new Thickness(14, 10, 14, 12) };
        outer.Children.Add(root);
        // The left edge resizes the panel (the browser narrows; its width is kept for the next time).
        var grip = new Thumb { Width = 6, HorizontalAlignment = HorizontalAlignment.Left, Cursor = Cursors.SizeWE, ToolTip = "Drag to resize AI Mode" };
        var gripFace = new FrameworkElementFactory(typeof(Border));
        gripFace.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        grip.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = gripFace };
        grip.DragDelta += (_, e) => Width = Math.Clamp(Width - e.HorizontalChange, 320, MaximumWidth());
        grip.DragCompleted += (_, _) => { _settings.PanelWidth = (int)Width; _settings.Save(); };
        outer.Children.Add(grip);

        // Header: name, state, settings, close.
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var close = IconButton("dismiss_20_regular", "Close AI Mode (the conversation is kept until the Studio closes)");
        close.Click += (_, _) => { if (Busy) Stop(); Visibility = Visibility.Collapsed; };
        var gear = IconButton("settings_20_regular", "AI Mode settings: permissions, privacy and limits");
        gear.Click += (_, _) => ShowSettings();
        DockPanel.SetDock(close, Dock.Right); DockPanel.SetDock(gear, Dock.Right);
        header.Children.Add(close); header.Children.Add(gear);
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(new FluentIcon { Data = (Geometry)Application.Current.Resources["Fi.sparkle_20_regular"], Size = 18, Foreground = Lilac, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(new TextBlock { Text = "AI Mode", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(_badgeHost);
        header.Children.Add(title);
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);

        // Agent, page context, mode.
        var context = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(_agent, "AI agent");
        _agent.SelectionChanged += (_, _) => { if (_agent.SelectedItem is ComboBoxItem { Tag: string id }) { _settings.AgentId = id; _settings.Save(); _session = null; UpdateAgentLine(); } };
        context.Children.Add(_agent);
        _model.Margin = new Thickness(2, 3, 0, 8);
        context.Children.Add(_model);
        var page = new StackPanel();
        _viewing.FontSize = 12; _viewing.Foreground = UiTheme.Text;
        // The full context (also when the captions are collapsed on a short panel) is always one hover away.
        _viewing.ToolTip = ""; _viewing.ToolTipOpening += (_, _) => _viewing.ToolTip = string.Join(Environment.NewLine, new[] { _viewing.Text, _model.Text, _sharing.Text, _modeHelp.Text }.Where(t => !string.IsNullOrWhiteSpace(t)));
        _sharing.FontSize = 11; _sharing.Foreground = Muted; _sharing.TextWrapping = TextWrapping.Wrap; _sharing.Margin = new Thickness(0, 2, 0, 0);
        page.Children.Add(_viewing); page.Children.Add(_sharing);
        context.Children.Add(UiTheme.Inset(page));
        var modes = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var track = new Border { HorizontalAlignment = HorizontalAlignment.Left }; track.SetResourceReference(StyleProperty, "SegmentTrack");
        var segments = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var r in new[] { _ask, _act, _agentRadio }) { r.SetResourceReference(StyleProperty, "Segment"); r.Padding = new Thickness(18, 4, 18, 4); segments.Children.Add(r); }
        track.Child = segments;
        _ask.ToolTip = "Ask: the AI reads the page and answers; it never clicks, types or navigates. It may highlight controls.";
        _act.ToolTip = "Act: the AI may operate this page within your permissions; consequential actions wait for your approval.";
        _act.Checked += (_, _) => UpdateMode(); _ask.Checked += (_, _) => UpdateMode(); _agentRadio.Checked += (_, _) => UpdateMode();
        _agentRadio.ToolTip = "Agent: give a goal; the AI works through it step by step within your permissions. You can type new instructions at any time.";
        foreach (var (tag, text) in new[] { ("auto", "Visual: automatic"), ("view", "Visual: current view"), ("full", "Visual: full page"), ("none", "Text and elements only") })
            _visual.Items.Add(new ComboBoxItem { Tag = tag, Content = text });
        _visual.SelectedItem = _visual.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _settings.VisualContext) ?? _visual.Items[0];
        _visual.SelectionChanged += (_, _) => { _settings.VisualContext = (string)((ComboBoxItem)_visual.SelectedItem).Tag; _settings.Save(); UpdateAgentLine(); };
        _visual.Width = 160; _visual.ToolTip = "When screenshots are shared with the AI";
        DockPanel.SetDock(_visual, Dock.Right); modes.Children.Add(_visual);
        modes.Children.Add(track);
        context.Children.Add(modes);
        _modeHelp.FontSize = 11; _modeHelp.Foreground = Muted; _modeHelp.TextWrapping = TextWrapping.Wrap; _modeHelp.Margin = new Thickness(2, 4, 0, 0);
        context.Children.Add(_modeHelp);
        context.Children.Add(BuildAgentBar());
        context.Children.Add(_setup);
        DockPanel.SetDock(context, Dock.Top); root.Children.Add(context);

        // Composer (always visible): approval, status, prompt, commands.
        var bottom = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        // Approval, activity and status scroll within a share of the panel height, so the prompt and Stop are always
        // reachable even on a short (high-scaling) screen.
        var upper = new StackPanel();
        upper.Children.Add(_approval);
        upper.Children.Add(_planBox);
        _activityBox = new Expander { Header = "Activity", Content = new ScrollViewer { Content = _activity, MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Margin = new Thickness(0, 4, 0, 4) };
        upper.Children.Add(_activityBox);
        _status.FontSize = 11; _status.Margin = new Thickness(2, 2, 0, 4);
        upper.Children.Add(_status);
        BuildTaskViews(upper);
        _upper = new ScrollViewer { Content = upper, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        bottom.Children.Add(_upper);
        _prompt.Margin = new Thickness(0, 2, 0, 6);
        _prompt.ToolTip = "Enter sends; Shift+Enter starts a new line.";
        System.Windows.Automation.AutomationProperties.SetName(_prompt, "Message to the AI");
        _prompt.KeyDown += (_, e) => { if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None) { e.Handled = true; Send(); } };
        var promptHost = new Grid();
        _hint.IsHitTestVisible = false; _hint.Margin = new Thickness(9, 9, 9, 0); _hint.Foreground = UiTheme.Dim; _hint.FontSize = 12.5;
        _prompt.TextChanged += (_, _) => _hint.Visibility = _prompt.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        promptHost.Children.Add(_prompt); promptHost.Children.Add(_hint);
        bottom.Children.Add(promptHost);
        var buttons = new DockPanel();
        _send = new Button { Content = "Send", MinWidth = 72 };
        System.Windows.Automation.AutomationProperties.SetName(_send, "Send to the AI"); _send.SetResourceReference(StyleProperty, "Primary"); _send.Click += (_, _) => Send();
        _pause = new Button { Content = "Pause", IsEnabled = false, Margin = new Thickness(0, 0, 6, 0), ToolTip = "Pause before the next action (take control), then Resume" }; _pause.Click += (_, _) => TogglePause();
        _stop = new Button { Content = "Stop", IsEnabled = false, Margin = new Thickness(0, 0, 6, 0), ToolTip = "Stop now: no further action is started" }; _stop.SetResourceReference(StyleProperty, "Danger"); _stop.MinHeight = 30; _stop.Click += (_, _) => Stop();
        System.Windows.Automation.AutomationProperties.SetName(_stop, "Stop the task"); System.Windows.Automation.AutomationProperties.SetName(_pause, "Pause the task");
        var right = new StackPanel { Orientation = Orientation.Horizontal }; right.Children.Add(_stop); right.Children.Add(_pause); right.Children.Add(_send);
        DockPanel.SetDock(right, Dock.Right); buttons.Children.Add(right);
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var clear = new Button { Content = "Clear", ToolTip = "Clear the conversation", Margin = new Thickness(0, 0, 6, 0) }; clear.SetResourceReference(StyleProperty, "Subtle"); clear.Click += (_, _) => ClearConversation();
        var refresh = new Button { Content = "Refresh", ToolTip = "Read the page again (stays on this computer until you send a prompt)" }; refresh.SetResourceReference(StyleProperty, "Subtle"); refresh.Click += async (_, _) => await RefreshContextAsync();
        left.Children.Add(clear); left.Children.Add(refresh);
        buttons.Children.Add(left);
        bottom.Children.Add(buttons);
        _usage.Margin = new Thickness(2, 6, 0, 0); _privacy.Margin = new Thickness(2, 2, 0, 0);
        bottom.Children.Add(_usage);
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);

        // Conversation
        var conversation = new StackPanel(); conversation.Children.Add(_messages); conversation.Children.Add(_suggestions);
        _scroll = new ScrollViewer { Content = conversation, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 4, 0) };
        root.Children.Add(_scroll);

        SizeChanged += (_, e) => { if (e.HeightChanged) FitHeight(); };

        // Streamed text is applied in small batches (not per token), so long answers stay smooth.
        _flush.Tick += (_, _) => FlushDelta();
        LoadAgents(); UpdateMode(); SetState("idle", "Ask about this page or tell AI what to do.");
        IsVisibleChanged += (_, _) => { if (IsVisible) { LoadAgents(); _ = RefreshContextAsync(silent: true); } };
    }

    private static Button IconButton(string icon, string tooltip)
    {
        var b = new Button { Content = new FluentIcon { Data = (Geometry)Application.Current.Resources["Fi." + icon], Size = 15 }, ToolTip = tooltip, Margin = new Thickness(4, 0, 0, 0) };
        b.SetResourceReference(StyleProperty, "IconButton");
        System.Windows.Automation.AutomationProperties.SetName(b, tooltip.Split(':')[0]);
        return b;
    }

    /// <summary>Leaves the browser at least 480 px.</summary>
    private double MaximumWidth() => Math.Max(340, (Window.GetWindow(this)?.ActualWidth ?? 1200) - 480 - 360);

    private void FlushDelta()
    {
        _flush.Stop();
        if (_pendingDelta.Length == 0) return;
        // Appended to the answer's last block only (0.20.5): the text so far is never copied or laid out again.
        _streaming ??= (AiAnswerText)Bubble("AI", "", user: false);
        _streaming.Append(_pendingDelta.ToString());
        _pendingDelta.Clear();
        _scroll.ScrollToEnd();
    }

    // ------------------------------------------------------------------ agents and state

    public void LoadAgents()
    {
        AiAgentSettings agents;
        try { agents = new AiAgentStore().Load(); } catch (Exception) { agents = new(); }
        _agent.Items.Clear();
        foreach (var a in agents.Agents.Where(a => a.Enabled))
            _agent.Items.Add(new ComboBoxItem { Tag = a.Id, Content = $"{a.Name} · {(a.EffectiveModel.Length > 0 ? a.EffectiveModel : "no model")}" });
        // Default: the saved choice, else the default agent, else a verified OpenAI agent, else the first.
        var choice = agents.Agents.FirstOrDefault(a => a.Id == _settings.AgentId && a.Enabled) ?? agents.Find("")
            ?? agents.Agents.FirstOrDefault(a => a.Enabled && a.Provider is "openai" or "chatgpt-account" && a.VerifiedModel.Length > 0) ?? agents.Agents.FirstOrDefault(a => a.Enabled);
        _agent.SelectedItem = _agent.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == choice?.Id);
        _agent.Visibility = _agent.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _setup.Children.Clear();
        _setup.Visibility = _agent.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_agent.Items.Count == 0)
        {
            _setup.Children.Add(new TextBlock { Text = "AI Mode uses an AI Completion Agent. Set one up first: OpenAI, Claude, Gemini, a ChatGPT account, or a local model.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) });
            var go = new Button { Content = "Set up an AI agent" }; go.SetResourceReference(StyleProperty, "Primary");
            go.Click += (_, _) => { _openAgents(); LoadAgents(); };
            _setup.Children.Add(go);
        }
        UpdateAgentLine();
    }

    /// <summary>Checks only: selects an agent in the picker by its ID.</summary>
    internal void SelectAgentForChecks(string id)
    {
        LoadAgents();
        foreach (var item in _agent.Items.OfType<ComboBoxItem>()) if (item.Tag as string == id) { _agent.SelectedItem = item; return; }
    }

    private AiAgent? SelectedAgent()
    {
        try { return new AiAgentStore().Load().Agents.FirstOrDefault(a => a.Id == (_agent.SelectedItem as ComboBoxItem)?.Tag as string && a.Enabled); }
        catch (Exception) { return null; }
    }

    private void UpdateAgentLine()
    {
        var a = SelectedAgent();
        if (a == null) { _model.Text = ""; _privacy.Text = ""; _tierLine.Text = ""; SyncTier(); return; }
        var limited = AgentTaskView.IsLimitedModel(a);
        _tierLine.Text = limited ? AgentTaskView.LimitedWarning + " " + AgentTaskView.QualificationState(a) + "." : ""; _tierLine.Foreground = Warn;
        SyncTier();
        var vision = a.Capabilities.Vision switch { true => "reads screenshots", false => "text only (no screenshots)", _ => "vision not tested" };
        _model.Text = $"Connected to {a.Name} · {AiCompletionAgentsWindow.ProviderLabel(a.Provider)} · {a.EffectiveModel} · {vision}{(a.Provider == "openai-compatible" && a.Endpoint.Contains("127.0.0.1") ? " · local model" : "")}";
        var route = _browser()?.Gateway != null ? "the Studio's current connection (VPN or proxy)" : "no protected connection (requests are refused)";
        _sharing.Text = $"Shared when you send: page text and controls{(!_settings.ShareScreenshots || a.Capabilities.Vision == false || _settings.VisualContext == "none" ? "" : _settings.VisualContext == "auto" ? ", a screenshot when needed" : ", a screenshot")} · {(_browser()?.Gateway != null ? "through your VPN or proxy" : "no protected connection")}";
        _privacy.Text = $"When you send a prompt, this page's visible text and controls{(_settings.ShareScreenshots && a.Capabilities.Vision != false ? " and, when needed, a screenshot" : "")} go to {AiCompletionAgentsWindow.ProviderLabel(a.Provider)} through {route}. Passwords, card and one-time-code fields are never included.";
        _sharing.ToolTip = _privacy.Text;
    }

    private void UpdateMode()
    {
        if (UpdateAgentMode()) return;
        _modeHelp.Text = _act.IsChecked == true ? "Act: the AI can operate this page, one checked step at a time. Anything consequential asks you first." : "Ask: the AI reads the page and answers. It never clicks, types or navigates.";
        _hint.Text = _act.IsChecked == true ? "Tell AI what to do on this page…" : "Ask about this page…";
        _prompt.ToolTip = _act.IsChecked == true ? "Act mode: the AI may operate this page (consequential actions ask you first)." : "Ask mode: the AI only reads and answers.";
    }

    private void SetState(string state, string text)
    {
        // The badge is rebuilt only when the state changes (0.20.5): a task reports its status several times per step.
        var changed = state != State || _badgeHost.Child == null;
        State = state; _status.Text = text;
        if (changed) _badgeHost.Child = UiTheme.Badge(state switch { "busy" => "Working", "waiting" => "Needs you", "paused" => "Paused", "error" => "Problem", _ => "Ready" },
            state switch { "busy" => UiStatus.Running, "waiting" or "paused" => UiStatus.Warning, "error" => UiStatus.Error, _ => UiStatus.Success });
        _status.Foreground = state == "error" ? Bad : Muted;
        StateChanged?.Invoke(state);
    }

    /// <summary>Updates "Viewing: …" after navigation (local only).</summary>
    public void PageChanged(string title, string url)
    {
        _viewing.Text = "Viewing: " + (title.Length > 0 ? title : url) + (Uri.TryCreate(url, UriKind.Absolute, out var u) ? " · " + u.Host : "");
        if (_settings.KeepAware && IsVisible && !Busy) _ = RefreshContextAsync(silent: true);
    }

    private async Task RefreshContextAsync(bool silent = false)
    {
        if (Busy || EvaluationRunning || _browser() is not { } browser) return;
        try
        {
            var o = await browser.ObserveAsync(0, _settings.ExcludeSelectors, "", CancellationToken.None);
            _viewing.Text = "Viewing: " + (o.Title.Length > 0 ? o.Title : o.Url) + (Uri.TryCreate(o.Url, UriKind.Absolute, out var u) ? " · " + u.Host : "");
            ShowSuggestions(o);
            if (!silent) SetState("idle", $"Page read here: {o.Elements.Count} controls, {o.Text.Length:N0} characters (nothing was sent).");
        }
        catch (Exception ex) { if (!silent) SetState("error", "The page could not be read: " + ex.Message); }
    }

    private void ShowSuggestions(AiModeObservation? o)
    {
        _suggestions.Children.Clear();
        if (_messages.Children.Count > 0) return;
        _suggestions.Children.Add(new TextBlock { Text = "Try:", Foreground = Muted, FontSize = 12, Margin = new Thickness(0, 4, 8, 6), VerticalAlignment = VerticalAlignment.Center });
        foreach (var s in AiModeSession.Suggestions(o))
        {
            var b = new Button { Content = s, Margin = new Thickness(0, 0, 6, 6) }; b.SetResourceReference(StyleProperty, "Subtle");
            b.Click += (_, _) => { _prompt.Text = s; if (s is "Fill in these fields." or "Show me where to click.") _prompt.Focus(); else Send(); };
            _suggestions.Children.Add(b);
        }
    }

    // ------------------------------------------------------------------ conversation

    /// <summary>A message: the person's in one TextBlock, the AI's as an <see cref="AiAnswerText"/> (long answers in parts).</summary>
    private FrameworkElement Bubble(string who, string text, bool user)
    {
        FrameworkElement block = user ? new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 19 } : new AiAnswerText(text);
        var bubble = user
            ? new Border { Child = block, Tag = who, Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(40, 8, 0, 4), CornerRadius = new CornerRadius(8), Background = UiTheme.Raised, BorderBrush = UiTheme.Line, BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Right }
            : new Border { Child = block, Tag = who, Padding = new Thickness(10, 2, 4, 2), Margin = new Thickness(0, 6, 8, 4), BorderBrush = UiTheme.Accent, BorderThickness = new Thickness(2, 0, 0, 0) };
        _messages.Children.Add(bubble);
        TrimConversation();
        _suggestions.Children.Clear();
        _scroll.ScrollToEnd();
        return block;
    }

    private void Note(string text, Brush brush) { _messages.Children.Add(new TextBlock { Text = text, Foreground = brush, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 3, 8, 3) }); TrimConversation(); _scroll.ScrollToEnd(); }

    /// <summary>The conversation keeps its newest messages (0.20.4): a long unattended agent task added a bubble per model
    /// turn and a note per instruction for the whole session, and every layout of the panel grew with them. The task record
    /// and the activity list keep the full history.</summary>
    internal const int ConversationLimit = 500;
    private void TrimConversation() { while (_messages.Children.Count > ConversationLimit) _messages.Children.RemoveAt(0); }

    private void Activity(string text, string detail)
    {
        // A timeline row: a mark for its kind (done, failed or refused, approval, reading), the time, the step.
        var (mark, brush) = text.Contains("failed", StringComparison.OrdinalIgnoreCase) || text.Contains("refused", StringComparison.OrdinalIgnoreCase) ? ("✕", Bad)
            : text.StartsWith("You approved") || text.StartsWith("You rejected") ? ("!", Warn)
            : text.Contains("done", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Downloaded") ? ("✓", Good) : ("•", Muted);
        var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1), ToolTip = detail.Length > 0 ? detail : null };
        var glyph = new TextBlock { Text = mark, Foreground = brush, Width = 14, FontSize = 11 };
        var time = new TextBlock { Text = $"{DateTime.Now:HH:mm:ss}", Foreground = UiTheme.Dim, FontSize = 11, Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(glyph, Dock.Left); DockPanel.SetDock(time, Dock.Left);
        row.Children.Add(glyph); row.Children.Add(time); row.Children.Add(new TextBlock { Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        _activity.Children.Add(row);
        if (_activity.Children.Count > 300) _activity.Children.RemoveAt(0);
        _activityBox.Header = $"Activity ({++_activityCount})";
    }

    private void ClearConversation()
    {
        if (Busy) return;
        _messages.Children.Clear(); _activity.Children.Clear(); _session?.Clear(); _usage.Text = ""; _activityCount = 0; _activityBox.Header = "Activity";
        SetState("idle", "Conversation cleared.");
        _ = RefreshContextAsync(silent: true);
    }

    public async void Send()
    {
        if (_agentRadio.IsChecked == true || _runtime != null) { await SendAgentAsync(_prompt.Text.Trim()); return; }
        await SendAsync(_prompt.Text.Trim(), _act.IsChecked == true);
    }

    /// <summary>Sends a request (Ask or Act). Public for checks: the same path as typing and pressing Send.</summary>
    /// <summary>Set by the Studio: starts its browser if needed and holds it while an AI task works on the page.</summary>
    internal Func<string, Task<IDisposable>>? AcquireBrowser { get; set; }

    public async Task SendAsync(string request, bool act)
    {
        if (Busy || request.Length == 0) return;
        IDisposable? lease = null;
        if (AcquireBrowser != null)
        {
            try { lease = await AcquireBrowser("AI Mode"); }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or ObjectDisposedException) { SetState("error", "The browser could not start: " + ex.Message); return; }
        }
        try { await SendCoreAsync(request, act); }
        finally { lease?.Dispose(); }
    }

    private async Task SendCoreAsync(string request, bool act)
    {
        if (Busy || request.Length == 0) return;
        if (EvaluationRunning) { SetState("error", EvaluationRunningMessage); return; }
        if (_workflowRunning()) { SetState("error", "A workflow is running in the Studio. AI Mode waits until it ends."); return; }
        var browser = _browser();
        if (browser == null) { SetState("error", "The Studio browser is not ready yet."); return; }
        var agent = SelectedAgent();
        if (agent == null) { SetState("error", "Choose or set up an AI Completion Agent first."); LoadAgents(); return; }
        // Cloud requests need the Studio's protected connection; Built-in Local AI stays on 127.0.0.1 and needs none.
        if (browser.Gateway == null && agent.Provider != "local-ai" && !(TestIsolation.Active && ProviderForChecks != null)) { SetState("error", "The Studio has no protected connection right now (VPN or proxy), and AI requests are never sent without one. Connect, then try again."); return; }
        try
        {
            var key = agent.Id + "|" + agent.EffectiveModel;
            if (_session == null || _sessionKey != key)
            {
                var provider = TestIsolation.Active && ProviderForChecks != null ? ProviderForChecks : AiProviders.Create(agent, browser.Gateway ?? new Uri("http://127.0.0.1:9"));
                ChatGptSignIn.RequireAllowed(agent, unattended: false);
                _session = new AiModeSession(agent, provider, browser, _settings) { Approve = AskApprovalAsync, ChooseFile = ChooseFileAsync };
                _sessionKey = key;
            }
        }
        catch (Exception ex) when (ex is AiProviderException or InvalidDataException) { SetState("error", ex.Message); return; }
        _prompt.Text = "";
        Bubble("you", request, user: true);
        // Ask mode only reads: an instruction to click or type would otherwise get only an explanation.
        if (!act && LooksLikeInstruction(request))
            Note("You are in Ask mode: the AI only reads the page and explains. To let it click and type, choose Act and send the instruction again.", Warn);
        _streaming = null;
        _run = new CancellationTokenSource();
        _send.IsEnabled = false; _stop.IsEnabled = true; _pause.IsEnabled = act; _pause.Content = "Pause";
        SetState("busy", act ? "Working on the page" : "Reading");
        var session = _session!;
        try
        {
            if (act) await session.ActAsync(request, Report, _run.Token);
            else await session.AskAsync(request, Report, _run.Token);
            SetState("idle", act ? "Done. Ask a follow-up or give the next instruction." : "Ask a follow-up, or switch to Act to let AI do it.");
        }
        catch (OperationCanceledException) { Note("Stopped. No further action was started.", Warn); SetState("idle", "Stopped."); }
        catch (AiProviderException ex) { Note(ex.Message.TrimEnd(' ', ':').Length > 12 ? ex.Message : $"The AI provider refused the request ({ex.Kind}) without a reason.", Bad); SetState("error", ex.Kind switch { AiFailure.Network => "The AI provider could not be reached through the protected connection. The page is unchanged; try again when the connection is back.", AiFailure.Authentication => "The provider did not accept the credentials (or the ChatGPT sign-in expired).", _ => ex.Message }); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException or System.Runtime.InteropServices.COMException or System.Text.Json.JsonException or KeyNotFoundException)
        { Note("AI Mode stopped: " + (ex is System.Text.Json.JsonException ? "the AI's answer could not be read." : ex.Message), Bad); SetState("error", "The page is unchanged since the last reported action."); }
        finally
        {
            _run?.Dispose(); _run = null; _streaming = null;
            _send.IsEnabled = true; _stop.IsEnabled = false; _pause.IsEnabled = false;
            if (_pendingApproval != null) { _pendingApproval.TrySetResult(false); _approval.Visibility = Visibility.Collapsed; }
            session.Resume();
            _usage.Text = $"This conversation: {session.Requests} request(s) · {session.InputTokens:N0} in / {session.OutputTokens:N0} out tokens (provider-reported){(session.EstimatedCost > 0 ? $" · about {session.EstimatedCost:0.####} (estimate from your prices)" : "")}";
        }
    }

    /// <summary>Checks only: the next request starts a new session (picks up a changed stand-in provider).</summary>
    internal void ResetSessionForChecks() => _session = null;

    /// <summary>Profiling and checks: feed the panel the events a session would.</summary>
    internal void ReportForChecks(AiModeEvent e) => Report(e);

    private void Report(AiModeEvent e)
    {
        switch (e.Kind)
        {
            case AiModeEventKind.Status: SetState(e.Text.StartsWith("Waiting for your approval") ? "waiting" : e.Text.StartsWith("Paused") ? "paused" : "busy", e.Text); break;
            case AiModeEventKind.Delta:
                _pendingDelta.Append(e.Text);
                if (!_flush.IsEnabled) _flush.Start();
                break;
            case AiModeEventKind.Message:
                _pendingDelta.Clear(); _flush.Stop();
                if (_streaming != null) { _streaming.Text = e.Text; _streaming = null; }
                else if (e.Text.Length > 0) Bubble("AI", e.Text, user: false);
                break;
            case AiModeEventKind.Activity: Activity(e.Text, e.Detail); break;
            case AiModeEventKind.Highlight: Note("✦ " + e.Text, Lilac); Activity(e.Text, ""); break;
            case AiModeEventKind.Usage: Activity(e.Text, ""); break;
            case AiModeEventKind.Error: Note(e.Text, Bad); break;
        }
    }

    public void Stop()
    {
        _runtime?.Stop();
        _run?.Cancel();
        _session?.Resume();
        _pendingApproval?.TrySetResult(false);
    }

    private void TogglePause()
    {
        if (_runtime != null) { ToggleAgentPause(); return; }
        if (_session == null) return;
        if (_session.Paused) { _session.Resume(); _pause.Content = "Pause"; SetState("busy", "Resumed."); }
        else { _session.Pause(); _pause.Content = "Resume"; SetState("paused", "Paused before the next action. Use the page yourself, then Resume or Stop."); }
    }

    // ------------------------------------------------------------------ approvals and files

    private async Task<bool> AskApprovalAsync(AiModeApproval request)
    {
        if (TestIsolation.Active && ApproveForChecksAsync != null && await ApproveForChecksAsync(request) is { } later) return later;
        if (TestIsolation.Active && ApproveForChecks?.Invoke(request) is { } decided) return decided;
        _pendingApproval = new TaskCompletionSource<bool>();
        var card = new StackPanel();
        card.Children.Add(new TextBlock { Text = "Approval needed", FontWeight = FontWeights.SemiBold, Foreground = Warn, FontSize = 13 });
        card.Children.Add(new TextBlock { Text = request.Action, TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 4, 0, 2) });
        card.Children.Add(new TextBlock { Text = $"Website: {request.Website}" + (request.Effect.Length > 0 ? $"\nWhy: {request.Effect}" : "") + (request.Fields.Length > 0 ? $"\nText: {AiProviders.Trim(request.Fields, 200)}" : ""), TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Foreground = Muted });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var approve = new Button { Content = "Approve" }; approve.SetResourceReference(StyleProperty, "SmallPrimary");
        var reject = new Button { Content = "Reject", Margin = new Thickness(8, 0, 0, 0) }; reject.SetResourceReference(StyleProperty, "Small");
        var tcs = _pendingApproval;
        approve.Click += (_, _) => tcs.TrySetResult(true);
        reject.Click += (_, _) => tcs.TrySetResult(false);
        row.Children.Add(approve); row.Children.Add(reject); card.Children.Add(row);
        _approval.Child = card; _approval.Padding = new Thickness(12, 10, 12, 10); _approval.CornerRadius = new CornerRadius(10);
        _approval.BorderBrush = Warn; _approval.BorderThickness = new Thickness(1); _approval.Background = UiTheme.BannerFor(UiStatus.Warning);
        _approval.Visibility = Visibility.Visible;
        return await tcs.Task.ContinueWith(t => { Dispatcher.Invoke(() => { _approval.Visibility = Visibility.Collapsed; _pendingApproval = null; }); return t.Result; }, TaskScheduler.Default);
    }

    private Task<string?> ChooseFileAsync(string what)
    {
        if (TestIsolation.Active && ChooseFileForChecks != null) return Task.FromResult(ChooseFileForChecks(what));
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Choose the file to upload" + (what.Length > 0 ? ": " + AiProviders.Trim(what, 80) : ""), CheckFileExists = true };
        return Task.FromResult(dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null);
    }

    // ------------------------------------------------------------------ settings

    private void ShowSettings()
    {
        var window = new Window { Title = "AI Mode · Settings", Width = 520, SizeToContent = SizeToContent.Height, Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        window.SetResourceReference(StyleProperty, typeof(Window));
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(AiCompletionAgentsWindow.Heading("AI Mode settings", 18));
        CheckBox Toggle(string text, bool value, Action<bool> set) { var c = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 4, 0, 4) }; c.SetResourceReference(Control.ForegroundProperty, "Text"); c.Checked += (_, _) => set(true); c.Unchecked += (_, _) => set(false); panel.Children.Add(c); return c; }
        panel.Children.Add(new TextBlock { Text = "Act mode may", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 2) });
        Toggle("Fill in non-sensitive fields", _settings.AllowFill, v => _settings.AllowFill = v);
        Toggle("Open other pages of the same website", _settings.AllowNavigateSite, v => _settings.AllowNavigateSite = v);
        Toggle("Open other websites (each one asks you first)", _settings.AllowOtherSites, v => _settings.AllowOtherSites = v);
        Toggle("Submit forms and other consequential actions (each one asks you first)", _settings.AllowSubmitWithApproval, v => _settings.AllowSubmitWithApproval = v);
        Toggle("Download files (saved in AI Mode downloads)", _settings.AllowDownloads, v => _settings.AllowDownloads = v);
        Toggle("Upload files you choose", _settings.AllowUploads, v => _settings.AllowUploads = v);
        panel.Children.Add(new TextBlock { Text = "Privacy", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 2) });
        Toggle("Share the page's visible text", _settings.ShareText, v => _settings.ShareText = v);
        Toggle("Share screenshots when needed (sensitive fields are blurred)", _settings.ShareScreenshots, v => _settings.ShareScreenshots = v);
        Toggle("Keep AI aware of page changes (reads the page locally after navigation; nothing is sent until you ask)", _settings.KeepAware, v => _settings.KeepAware = v);
        panel.Children.Add(new TextBlock { Text = "Leave out these page regions (CSS selectors, one per line)", Margin = new Thickness(0, 8, 0, 4) });
        var exclude = new TextBox { Text = string.Join(Environment.NewLine, _settings.ExcludeSelectors), AcceptsReturn = true, Height = 50, FontFamily = new FontFamily("Consolas") };
        panel.Children.Add(exclude);
        panel.Children.Add(new TextBlock { Text = "Limits per task", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 2) });
        var limits = new WrapPanel();
        TextBox Num(string label, string value) { var s = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 6) }; s.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) }); var b = new TextBox { Text = value, Width = 60 }; s.Children.Add(b); limits.Children.Add(s); return b; }
        var actions = Num("Actions", _settings.MaxActions.ToString()); var requests = Num("AI requests", _settings.MaxRequests.ToString()); var seconds = Num("Seconds", _settings.MaxSeconds.ToString());
        var cost = Num("Max estimated cost (0 = none)", _settings.MaxCost.ToString(System.Globalization.CultureInfo.InvariantCulture));
        panel.Children.Add(limits);
        var save = new Button { Content = "Save", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0), IsDefault = true }; save.SetResourceReference(StyleProperty, "Primary");
        save.Click += (_, _) =>
        {
            _settings.ExcludeSelectors = exclude.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            if (int.TryParse(actions.Text, out var a)) _settings.MaxActions = a;
            if (int.TryParse(requests.Text, out var r)) _settings.MaxRequests = r;
            if (int.TryParse(seconds.Text, out var s)) _settings.MaxSeconds = s;
            if (decimal.TryParse(cost.Text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var c)) _settings.MaxCost = Math.Max(0, c);
            _settings.Save(); _session = null; UpdateAgentLine(); window.Close();
        };
        panel.Children.Add(save);
        window.Content = panel;
        window.ShowDialog();
    }
}
