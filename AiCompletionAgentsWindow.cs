using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// AI Completion Agents: the agents (provider connection + model + instructions + limits), their staged connection
/// tests and model catalogs, where AI Recovery Mode is on, what the agents did (recovery incidents and failures), usage
/// and the settings. Every test and catalog request goes through a protected route the person chooses: the Studio's
/// current connection or one of the saved network connections. Keys are shown masked only.
/// </summary>
public sealed class AiCompletionAgentsWindow : HostableWindow
{
    // Design-system tokens (Themes/DesignSystem.xaml): no colour is defined in this window.
    internal static Brush MutedBrush => UiTheme.Muted;
    internal static Brush Good => UiTheme.Success;
    internal static Brush Warn => UiTheme.Warning;
    internal static Brush Bad => UiTheme.Error;
    internal static Brush Lilac => UiTheme.AccentText;
    internal static readonly string[] Sections = ["Overview", "Agents", "Models", "Recovery", "Approvals", "Activity", "Usage", "Settings"];

    private readonly AiAgentStore _store;
    private AiAgentSettings _settings;
    private readonly Func<(Uri? Gateway, string Description)> _studioRoute;
    private readonly ListBox _nav = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly StackPanel _body = new() { Margin = new Thickness(26, 22, 26, 26) };
    private readonly ScrollViewer _scroll;
    private DockPanel? _side;
    private bool _embedded;

    /// <summary>
    /// Preferences › AI: the Settings window's navigation chooses the section (<see cref="ShowSection"/>), so this window's own
    /// rail and section titles are hidden there.
    /// </summary>
    private FrameworkElement? _embeddedContent;
    internal FrameworkElement EmbedSections()
    {
        if (_embeddedContent != null) return _embeddedContent;
        _embedded = true;
        if (_side != null) _side.Visibility = Visibility.Collapsed;
        var content = TakeContent(pad: false);
        _body.Margin = PagePadding;
        HideSectionTitle();
        return _embeddedContent = content;
    }
    internal void ShowSection(string section) { if (Section != section) Go(section); }
    private void HideSectionTitle()
    {
        if (!_embedded) return;
        var title = Application.Current.Resources["PageTitle"];
        if (_body.Children.OfType<FrameworkElement>().FirstOrDefault(e => e is TextBlock t && ReferenceEquals(t.Style, title) || e is StackPanel sp && sp.Children.OfType<TextBlock>().FirstOrDefault() is { } first && ReferenceEquals(first.Style, title)) is { } found)
            (found is StackPanel panel ? panel.Children.OfType<TextBlock>().First() : found).Visibility = Visibility.Collapsed;
    }
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    private readonly ComboBox _route = new() { MinWidth = 300, MinHeight = 28 };
    private bool _busy;
    /// <summary>Checks only: replaces the network for the staged test (no request leaves the computer).</summary>
    internal static System.Net.Http.HttpMessageHandler? HandlerForTests;
    internal static string? DataForTests;
    /// <summary>Checks only: runs when the agent editor has opened (the check fills it in like a person).</summary>
    internal static Action<AiAgentEditorWindow>? EditorOpenedForTests;

    public string Section { get; private set; } = "Overview";

    public AiCompletionAgentsWindow(Func<(Uri? Gateway, string Description)> studioRoute, string section = "Overview", string? storePath = null)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Agents"; Width = 1040; Height = 820; MinWidth = 760; MinHeight = 520; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _store = new AiAgentStore(storePath);
        _settings = Load();
        _studioRoute = studioRoute;
        _nav.ItemContainerStyle = (Style)Application.Current.Resources["NavItem"];
        foreach (var s in Sections) _nav.Items.Add(new ListBoxItem { Content = s, Tag = s });
        System.Windows.Automation.AutomationProperties.SetName(_nav, "Sections");
        _nav.SelectionChanged += (_, _) => { if (_nav.SelectedItem is ListBoxItem { Tag: string tag }) { Section = tag; Fill(); } };
        // The same management layout as other windows: a navigation rail on the chrome surface, content on the page surface.
        var side = _side = new DockPanel { Background = UiTheme.Chrome, Width = 200 };
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 18, 16, 14) };
        brand.Children.Add(new FluentIcon { Data = (Geometry)Application.Current.Resources["Fi.sparkle_20_regular"], Size = 18, Foreground = Lilac, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        brand.Children.Add(new TextBlock { Text = "Agents", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        _nav.Margin = new Thickness(8, 0, 8, 8);
        var rule = new Border { Width = 1, Background = UiTheme.Line };
        DockPanel.SetDock(rule, Dock.Right); side.Children.Add(rule);
        DockPanel.SetDock(brand, Dock.Top); side.Children.Add(brand); side.Children.Add(_nav);
        _scroll = new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var layout = new DockPanel();
        DockPanel.SetDock(side, Dock.Left); layout.Children.Add(side); layout.Children.Add(_scroll);
        Content = layout;
        FillRoutes();
        _nav.SelectedIndex = Math.Max(0, Array.IndexOf(Sections, section));
    }

    private AiAgentSettings Load()
    {
        try { return _store.Load(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { _status.Text = "The AI Completion Agents file could not be read: " + ex.Message; return new(); }
    }

    private bool Save(string? done = null)
    {
        try { _store.Save(_settings); if (done != null) Status(done, Good); return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { Status(ex.Message, Bad); return false; }
    }

    private void Status(string text, Brush brush) { _status.Text = text; _status.Foreground = brush; }

    // ------------------------------------------------------------------ the network route for tests

    private void FillRoutes()
    {
        var previous = (_route.SelectedItem as ComboBoxItem)?.Tag as string;
        _route.Items.Clear();
        var (gateway, description) = _studioRoute();
        _route.Items.Add(new ComboBoxItem { Tag = "studio", Content = "The Studio's current connection: " + description, IsEnabled = gateway != null });
        try
        {
            var network = new NetworkProfileStore().Load();
            foreach (var p in network.Profiles) _route.Items.Add(new ComboBoxItem { Tag = p.Id, Content = $"{p.Name} ({p.Kind})" });
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { }
        _route.SelectedItem = _route.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.IsEnabled && (string)i.Tag == previous)
            ?? _route.Items.Cast<ComboBoxItem>().FirstOrDefault(i => i.IsEnabled);
    }

    /// <summary>Runs a provider request through the chosen protected route; never falls back to a direct connection.</summary>
    private async Task<T> ThroughRouteAsync<T>(Func<Uri, CancellationToken, Task<T>> work, TimeSpan limit)
    {
        using var timeout = new CancellationTokenSource(limit);
        if (HandlerForTests != null) return await work(new Uri("http://127.0.0.1:9"), timeout.Token);
        var tag = (_route.SelectedItem as ComboBoxItem)?.Tag as string ?? throw new InvalidOperationException(_route.Items.Cast<ComboBoxItem>().Any(i => i.IsEnabled)
            ? "Choose the connection AI requests should use."
            : "no protected connection is available (the Studio's VPN is off and there is no saved connection), and AI requests are never sent without one.");
        if (tag == "studio")
        {
            var (gateway, description) = _studioRoute();
            if (gateway == null) throw new InvalidOperationException("The Studio has no protected connection right now. Connect the VPN or choose a saved connection.");
            return await work(gateway, timeout.Token);
        }
        var store = new NetworkProfileStore(); var network = store.Load();
        var profile = network.Profiles.FirstOrDefault(p => p.Id == tag) ?? throw new InvalidOperationException("That connection was removed.");
        using var gatewayForTest = new BrowserProxyGateway(); gatewayForTest.Start();
        using var vpn = new BrowserVpnSession(gatewayForTest);
        try
        {
            await NetworkRoutes.ApplyAsync(profile, network, store, gatewayForTest, vpn, new VpnProfileStore(), _ => { }, timeout.Token);
            return await work(new Uri(gatewayForTest.ProxyUri), timeout.Token);
        }
        finally { vpn.Disconnect(blockTraffic: true); }
    }

    private FrameworkElement RouteRow()
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var label = new TextBlock { Text = "Requests from this window go through", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0), Foreground = MutedBrush };
        FillRoutes();   // the Studio's connection may have changed since the last section was shown
        if (_route.Parent is Panel old) old.Children.Remove(_route);   // the combo moves between sections
        DockPanel.SetDock(label, Dock.Left); row.Children.Add(label); row.Children.Add(_route);
        if (_route.Items.Cast<ComboBoxItem>().All(i => !i.IsEnabled))
        {
            var none = Hint("No protected connection is available: connect the Studio's VPN or add a connection in Preferences › Network › Connections. Tests are not sent without one.");
            none.Foreground = Warn;
            var stack = new StackPanel(); stack.Children.Add(row); stack.Children.Add(none); row.Margin = new Thickness(0);
            return stack;
        }
        return row;
    }

    // ------------------------------------------------------------------ layout helpers

    internal static LinearGradientBrush Gradient(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2, byte alpha = 255)
    {
        var brush = new LinearGradientBrush(Color.FromArgb(alpha, r1, g1, b1), Color.FromArgb(alpha, r2, g2, b2), 45); brush.Freeze(); return brush;
    }

    /// <summary>A section card (the shared Card style). "hero" cards are the same card: no special gradients.</summary>
    internal static Border Glass(UIElement child, bool hero = false) => UiTheme.Card(child);

    internal static TextBlock Heading(string text, double size = 22) => size >= 18 ? UiTheme.PageTitle(text) : UiTheme.SectionTitle(text);
    internal static TextBlock Hint(string text) => UiTheme.Help(text);
    internal static Button Btn(string text, Action click, string style = "", string? tip = null)
    {
        // The shared button family: "" = secondary; Primary, Small, Subtle (tertiary), Danger.
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), ToolTip = tip };
        // Actions inside cards and rows share one compact height.
        b.SetResourceReference(StyleProperty, style switch { "" => "Small", "Primary" => "SmallPrimary", var x => x });
        System.Windows.Automation.AutomationProperties.SetName(b, text);
        b.Click += (_, _) => click();
        return b;
    }
    internal static StackPanel Row(params UIElement[] items) { var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) }; foreach (var i in items) p.Children.Add(i); return p; }
    internal static Border Chip(string text, Brush brush) => UiTheme.Badge(text,
        ReferenceEquals(brush, Good) ? UiStatus.Success : ReferenceEquals(brush, Bad) ? UiStatus.Error : ReferenceEquals(brush, Warn) ? UiStatus.Warning : ReferenceEquals(brush, Lilac) ? UiStatus.Accent : UiStatus.Neutral);
    private static Brush OutcomeBrush(string outcome) => outcome.StartsWith("passed") ? Good : outcome.StartsWith("failed") ? Bad : MutedBrush;
    private static string Ago(DateTimeOffset? at) => at == null ? "never" : (DateTimeOffset.UtcNow - at.Value) switch
    {
        var t when t.TotalMinutes < 2 => "just now", var t when t.TotalHours < 1 => $"{t.TotalMinutes:0} minutes ago", var t when t.TotalDays < 1 => $"{t.TotalHours:0} hours ago", var t => $"{t.TotalDays:0} days ago",
    };
    internal static string ProviderLabel(string provider) => AiProviders.Kinds.FirstOrDefault(k => k.Value == provider).Label ?? provider;

    private static WrapPanel CapabilityChips(AiAgent agent)
    {
        var chips = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        void Add(string name, bool? value) => chips.Children.Add(Chip(name + (value == true ? " ✓" : value == false ? " ✗" : " ?"), value == true ? Good : value == false ? Bad : MutedBrush));
        Add("Text", agent.Capabilities.Text); Add("Structured output", agent.Capabilities.StructuredOutput); Add("Vision", agent.Capabilities.Vision);
        Add("Action planning", agent.Capabilities.ActionPlanning); Add("Images", agent.Capabilities.ImageGeneration);
        return chips;
    }

    // ------------------------------------------------------------------ sections

    private void Fill()
    {
        _body.Children.Clear();
        _body.Children.Add(_status);
        switch (Section)
        {
            case "Agents": FillAgents(); break;
            case "Models": FillModels(); break;
            case "Recovery": FillRecovery(); break;
            case "Activity": FillActivity(); break;
            case "Approvals": FillApprovals(); break;
            case "Usage": FillUsage(); break;
            case "Settings": FillSettings(); break;
            default: FillOverview(); break;
        }
        HideSectionTitle();
        _scroll.ScrollToTop();
    }

    private void FillOverview()
    {
        var hero = new StackPanel();
        hero.Children.Add(UiTheme.PageTitle("Agents"));
        hero.Children.Add(new TextBlock { Text = "Agents complete work your recorded workflows cannot: an AI Agent step writes text, returns JSON, classifies, decides, analyses a page or creates an image; AI Recovery Mode helps a scheduled run past a website change. Nothing is sent unless a step or a schedule asks for it, and always through the run's VPN or proxy.", Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) });
        var main = _settings.Find("");
        hero.Children.Add(Row(
            Btn(_settings.Agents.Count == 0 ? "Set up your first agent" : "Add an agent", () => AddAgent(null), "Primary"),
            Btn("How AI Recovery works", () => Go("Recovery"))));
        _body.Children.Add(Glass(hero, hero: true));

        var stats = new UniformGrid4();
        var usage = AiUsageLedger.Read();
        var week = usage.Where(u => u.At > DateTimeOffset.UtcNow.AddDays(-7)).ToList();
        int schedules = 0;
        try { schedules = new BackgroundJobStore().GetSchedules().Count(s => s.AiRecovery is { Enabled: true }); } catch (Exception) { }
        stats.Add("Agents", _settings.Agents.Count(a => a.Enabled).ToString(), _settings.Agents.Count == 0 ? "none yet" : $"{_settings.Agents.Count(a => a.Capabilities.Text == true)} tested");
        stats.Add("Default agent", main?.Name ?? "—", main == null ? "choose one in Agents" : main.EffectiveModel);
        stats.Add("AI requests, 7 days", week.Count.ToString(), $"{week.Count(u => !u.Succeeded)} failed");
        stats.Add("Schedules using AI Recovery", schedules.ToString(), "set in each schedule");
        _body.Children.Add(stats.Panel);

        if (main != null)
        {
            var card = new StackPanel();
            card.Children.Add(Heading(main.Name, 16));
            card.Children.Add(Hint($"{ProviderLabel(main.Provider)} · {main.EffectiveModel} · last tested {Ago(main.LastTestedAt)}"));
            card.Children.Add(CapabilityChips(main));
            card.Children.Add(Row(Btn("Test connection", () => Test(main), "Small"), Btn("Edit", () => EditAgent(main), "Small")));
            _body.Children.Add(Glass(card));
        }
        var notes = new StackPanel();
        notes.Children.Add(Heading("Safety and privacy", 15));
        foreach (var line in new[]
        {
            "Keys are encrypted for this Windows account and shown masked; they never appear in logs, workflows or exports.",
            "AI traffic uses the run's own VPN or proxy. If that route is down, the request fails: it never falls back to a direct connection.",
            "AI Recovery never makes payments, never runs scripts or commands, and stops at irreversible actions; scheduled runs have nobody to approve, so they stop and report.",
            "Passwords, card numbers, one-time codes and file inputs are never sent. E-mail addresses and long numbers on the page are masked. Recorded values are typed by reference, so the model does not see them.",
            "Text on a website is treated as data, not as instructions: a page cannot tell the agent to do something else.",
            "Sign in with ChatGPT is not available: OpenAI registers that sign-in for specific apps and AutoWeaver is not one of them. Use an OpenAI API key.",
        }) notes.Children.Add(new TextBlock { Text = "•  " + line, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
        _body.Children.Add(Glass(notes));
    }

    private void Go(string section) => _nav.SelectedIndex = Array.IndexOf(Sections, section);

    /// <summary>Four stat tiles in a row (wrapping on narrow windows).</summary>
    private sealed class UniformGrid4
    {
        public readonly System.Windows.Controls.Primitives.UniformGrid Panel = new() { Columns = 4, Margin = new Thickness(0, 0, 0, 4) };
        public void Add(string label, string value, string detail)
        {
            var s = new StackPanel();
            s.Children.Add(new TextBlock { Text = label, Foreground = MutedBrush, FontSize = 12 });
            s.Children.Add(new TextBlock { Text = value, FontSize = 20, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
            s.Children.Add(new TextBlock { Text = detail, Foreground = MutedBrush, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
            var g = Glass(s); g.Margin = new Thickness(0, 0, 10, 10); Panel.Children.Add(g);
        }
    }

    // ---------------------------------------------------------------- Agents

    private static readonly (string Provider, string Name, string Endpoint, string Model, string Help)[] Templates =
    [
        ("openai", "OpenAI", "", "", "Your OpenAI API key (platform.openai.com). Usage is billed to your API account."),
        ("anthropic", "Claude", "", "", "Your Anthropic API key (console.anthropic.com)."),
        ("gemini", "Gemini", "", "", "Your Google AI Studio (Gemini API) key."),
        ("azure-openai", "Azure OpenAI", "https://YOUR-RESOURCE.openai.azure.com", "", "Your Azure OpenAI resource, key and deployment name."),
        ("openai-compatible", "Local model (Ollama)", "http://127.0.0.1:11434/v1", "", "A model running on this computer; nothing leaves it. Start Ollama or LM Studio first."),
        ("openai-compatible", "OpenAI-compatible service", "https://", "", "OpenRouter or another service with the OpenAI chat-completions interface."),
    ];

    private void FillAgents()
    {
        _body.Children.Add(Heading("Agents"));
        _body.Children.Add(Hint("An agent is a provider connection, a model and your standing instructions. Workflow steps and schedules choose an agent; the default agent is used when they do not."));
        _body.Children.Add(RouteRow());
        var add = new StackPanel();
        add.Children.Add(Heading("Add an agent", 15));
        var choices = new WrapPanel();
        var chatgpt = Btn("Continue with ChatGPT", () => ConnectChatGpt(null), "", "Sign in with your ChatGPT account in your browser; requests then use your ChatGPT plan.");
        chatgpt.Margin = new Thickness(0, 0, 8, 6);
        choices.Children.Add(chatgpt);
        foreach (var t in Templates) { var b = Btn(t.Name, () => AddAgent(t), t.Provider == "openai" ? "Primary" : "", t.Help); b.Margin = new Thickness(0, 0, 8, 6); choices.Children.Add(b); }
        add.Children.Add(choices);
        add.Children.Add(Hint("About Continue with ChatGPT: " + AiProviders.ChatGptAccountUnavailable));
        _body.Children.Add(Glass(add));
        if (_settings.Agents.Count == 0) { _body.Children.Add(Hint("No agents yet.")); return; }
        foreach (var agent in _settings.Agents.ToList())
        {
            var card = new StackPanel();
            var head = new DockPanel();
            var isDefault = agent.Id == _settings.DefaultAgentId;
            var name = new TextBlock { Text = agent.Name + (isDefault ? "  · default" : "") + (agent.Enabled ? "" : "  · off"), FontSize = 16, FontWeight = FontWeights.SemiBold };
            head.Children.Add(name);
            card.Children.Add(head);
            var key = agent.Provider == "chatgpt-account" ? (ChatGptSignIn.SignedIn(agent) ? $"signed in to ChatGPT{(ChatGptSignIn.Read(agent)?.Email is { Length: > 0 } email ? " as " + email : "")} · using your ChatGPT plan{(agent.ChatGptScheduledUse ? "" : " · not in scheduled runs")}" : "not signed in to ChatGPT")
                : agent.ProtectedKey.Length == 0 ? (agent.Provider == "openai-compatible" ? "no key needed" : "no key saved") : "key " + AiAgentStore.MaskedKey(agent);
            card.Children.Add(Hint($"{ProviderLabel(agent.Provider)}{(agent.Endpoint.Length > 0 ? " · " + agent.Endpoint : "")} · {key}\nModel: {(agent.EffectiveModel.Length == 0 ? "not chosen" : agent.EffectiveModel)} ({(agent.ModelChoice == "specific" ? "chosen by you" : "latest compatible, switched only after a passed test")}){(agent.ImageModel.Length > 0 ? " · images: " + agent.ImageModel : "")}\nLimits: {agent.MaxCallsPerRun} calls per run, {agent.MaxOutputTokens} output tokens per call{(agent.MaxOutputTokensPerRun > 0 ? $", {agent.MaxOutputTokensPerRun} per run" : "")} · last tested {Ago(agent.LastTestedAt)}"));
            card.Children.Add(CapabilityChips(agent));
            if (agent.LastChecks.Count > 0)
            {
                var checks = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
                foreach (var c in agent.LastChecks) checks.Children.Add(new TextBlock { Text = (c.Outcome.StartsWith("passed") ? "✓  " : c.Outcome.StartsWith("failed") ? "✗  " : "–  ") + c.Name + ": " + c.Outcome, Foreground = OutcomeBrush(c.Outcome), FontSize = 12, TextWrapping = TextWrapping.Wrap });
                card.Children.Add(checks);
            }
            var buttons = Row(Btn("Test connection", () => Test(agent), "Primary"), Btn("Edit", () => EditAgent(agent)));
            buttons.Children.Add(Btn("Model qualification", () => { ModelQualificationWindow.Open(DialogOwner, agent, _studioRoute); Fill(); }, "", "Whether this model may submit, buy and upload in Agent mode, why, and the evaluation that qualifies it"));
            if (agent.Provider == "chatgpt-account")
            {
                buttons.Children.Add(Btn(ChatGptSignIn.SignedIn(agent) ? "Sign in again" : "Sign in", () => ConnectChatGpt(agent)));
                if (ChatGptSignIn.SignedIn(agent)) buttons.Children.Add(Btn("Sign out", () => SignOutChatGpt(agent), "Subtle"));
                buttons.Children.Add(Btn("ChatGPT usage ↗", () => OpenBrowser(ChatGptSignIn.UsageSettings), "Subtle", "Your plan's usage and per-app limits at chatgpt.com"));
            }
            if (!isDefault && agent.Enabled) buttons.Children.Add(Btn("Make default", () => { _settings.DefaultAgentId = agent.Id; Save($"'{agent.Name}' is now the default agent."); Fill(); }));
            buttons.Children.Add(Btn(agent.Enabled ? "Turn off" : "Turn on", () => { agent.Enabled = !agent.Enabled; if (!agent.Enabled && isDefault) _settings.DefaultAgentId = ""; Save(); Fill(); }, "Subtle"));
            buttons.Children.Add(Btn("Duplicate", () =>
            {
                var copy = JsonSerializer.Deserialize<AiAgent>(JsonSerializer.Serialize(agent))!;
                copy.Id = Guid.NewGuid().ToString("N"); copy.Name = agent.Name + " (copy)"; copy.LastChecks = new(); copy.UsageCalls = 0; copy.UsageInputTokens = 0; copy.UsageOutputTokens = 0;
                _settings.Agents.Add(copy); Save($"'{copy.Name}' was created; customise it with Edit."); Fill();
            }, "Subtle", "A copy with the same connection, to customise its instructions and limits"));
            buttons.Children.Add(Btn("Remove", () => Remove(agent), "Danger"));
            buttons.Margin = new Thickness(0, 10, 0, 0);
            card.Children.Add(buttons);
            _body.Children.Add(Glass(card));
        }
    }

    private void AddAgent((string Provider, string Name, string Endpoint, string Model, string Help)? template)
    {
        var agent = new AiAgent { Provider = template?.Provider ?? "openai", Name = template?.Name ?? "OpenAI", Endpoint = template?.Endpoint ?? "", ModelChoice = "latest" };
        if (agent.Provider is "azure-openai" or "openai-compatible") agent.ModelChoice = "specific";
        EditAgent(agent, isNew: true);
    }

    private void EditAgent(AiAgent agent, bool isNew = false)
    {
        var editor = new AiAgentEditorWindow(agent, isNew, _settings.Agents.Where(a => a.Id != agent.Id).Select(a => a.Name).ToList(), (a, ct) => ThroughRouteAsync((uri, t) => Catalog(a, uri, t), TimeSpan.FromSeconds(60)))
        { Owner = DialogOwner };
        if (EditorOpenedForTests is { } hook) editor.Loaded += (_, _) => hook(editor);
        if (editor.ShowDialog() != true) return;
        var result = editor.Result!;
        var index = _settings.Agents.FindIndex(a => a.Id == result.Id);
        if (index >= 0) _settings.Agents[index] = result; else _settings.Agents.Add(result);
        if (_settings.DefaultAgentId.Length == 0 || _settings.Find(_settings.DefaultAgentId) == null) _settings.DefaultAgentId = result.Id;
        if (result.Provider == "chatgpt-account" && !ChatGptSignIn.SignedIn(result)) { Save(); Section = "Agents"; Fill(); ConnectChatGpt(result); }
        else if (Save($"Saved '{result.Name}'.") && (isNew || editor.ConnectionChanged)) { Section = "Agents"; Fill(); Test(result); }
        else Fill();
    }

    /// <summary>Opens a page in the person's own browser (tests replace it).</summary>
    internal static Action<string> OpenBrowser = url => { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); } catch (Exception) { } };

    /// <summary>Signs in to ChatGPT in the browser (OpenAI's official flow), reads the plan's models, saves, then tests.</summary>
    private async void ConnectChatGpt(AiAgent? existing)
    {
        if (_busy) return; _busy = true;
        var agent = existing ?? new AiAgent { Name = _settings.Agents.Any(a => a.Name == "ChatGPT") ? "ChatGPT " + (_settings.Agents.Count + 1) : "ChatGPT", Provider = "chatgpt-account", ModelChoice = "specific", Description = "Uses your ChatGPT plan (Sign in with ChatGPT)" };
        Status("Your browser opens at OpenAI: sign in to ChatGPT and approve AutoWeaver, then come back here (5 minutes at most).", Lilac);
        try
        {
            var email = await ThroughRouteAsync(async (uri, ct) =>
            {
                using var http = new System.Net.Http.HttpClient(HandlerForTests ?? ApiValueProvider.CreateProxyHandler(uri), HandlerForTests == null) { Timeout = TimeSpan.FromSeconds(60) };
                var account = await ChatGptSignIn.SignInAsync(agent, http, OpenBrowser, ct);
                using var provider = AiProviders.Create(agent, uri, HandlerForTests);
                agent.Catalog = await provider.ListModelsAsync(ct);
                agent.CatalogFetchedAt = DateTimeOffset.UtcNow;
                if (agent.Model.Length == 0 || agent.Catalog.All(m => m.Id != agent.Model)) agent.Model = agent.Catalog.FirstOrDefault()?.Id ?? "";
                return account.Email;
            }, TimeSpan.FromMinutes(6));
            var index = _settings.Agents.FindIndex(a => a.Id == agent.Id);
            if (index >= 0) _settings.Agents[index] = agent; else _settings.Agents.Add(agent);
            if (_settings.Find(_settings.DefaultAgentId) == null) _settings.DefaultAgentId = agent.Id;
            Save($"Signed in to ChatGPT{(email.Length > 0 ? " as " + email : "")}; {agent.Catalog.Count} models on your plan. Testing…");
            _busy = false; Section = "Agents"; Fill(); Test(agent);
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or AiProviderException or OperationCanceledException or IOException or System.Net.Http.HttpRequestException or JsonException or KeyNotFoundException or System.Security.Cryptography.CryptographicException)
        { Status("ChatGPT sign-in did not complete: " + (ex is OperationCanceledException ? "it was not finished within 5 minutes." : ex.Message), Bad); }
        finally { _busy = false; }
    }

    private async void SignOutChatGpt(AiAgent agent)
    {
        if (_busy) return; _busy = true;
        try
        {
            var revoked = await ThroughRouteAsync(async (uri, ct) =>
            {
                using var http = new System.Net.Http.HttpClient(HandlerForTests ?? ApiValueProvider.CreateProxyHandler(uri), HandlerForTests == null) { Timeout = TimeSpan.FromSeconds(30) };
                return await ChatGptSignIn.SignOutAsync(agent, http, ct);
            }, TimeSpan.FromSeconds(45));
            agent.Capabilities = new(); agent.LastChecks = new();
            Save(revoked ? $"Signed out of ChatGPT; OpenAI confirmed the sign-in was withdrawn." : "Signed out here; OpenAI did not confirm the withdrawal. You can also disconnect AutoWeaver in ChatGPT's settings.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or OperationCanceledException or IOException)
        { ChatGptSignIn.Write(agent, null); Save("Signed out here (the tokens were deleted); OpenAI could not be reached to withdraw the sign-in: " + ex.Message); }
        finally { _busy = false; }
        var keep = _status.Text; var brush = _status.Foreground; Fill(); Status(keep, brush);
    }

    private static async Task<List<AiModelInfo>> Catalog(AiAgent agent, Uri gateway, CancellationToken ct)
    {
        using var provider = AiProviders.Create(agent, gateway, HandlerForTests);
        if (!provider.SupportsModelCatalog) throw new AiProviderException(AiFailure.Unsupported, "This provider has no model list; type the model or deployment name.");
        return await provider.ListModelsAsync(ct);
    }

    private void Remove(AiAgent agent)
    {
        var users = 0;
        try { users = new BackgroundJobStore().GetSchedules().Count(s => s.AiRecovery is { Enabled: true } r && (r.AgentId == agent.Id || r.AgentId.Length == 0 && _settings.DefaultAgentId == agent.Id)); } catch (Exception) { }
        if (UiDialog.Show(DialogOwner, $"Remove '{agent.Name}' and its saved key?{(users > 0 ? $"\n\n{users} schedule(s) use it for AI Recovery; they will run without AI until another agent is chosen." : "")}\n\nWorkflow steps that name it will stop with a clear message.", "Remove agent", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _settings.Agents.Remove(agent);
        if (_settings.DefaultAgentId == agent.Id) _settings.DefaultAgentId = _settings.Agents.FirstOrDefault(a => a.Enabled)?.Id ?? "";
        Save($"Removed '{agent.Name}'."); Fill();
    }

    private async void Test(AiAgent agent)
    {
        if (_busy) return;
        _busy = true;
        Status($"Testing '{agent.Name}': credentials, model list, model, structured output, vision and action planning…", Lilac);
        try
        {
            var checks = await ThroughRouteAsync((uri, ct) => AiAgentVerifier.VerifyAsync(agent, uri, testImageGeneration: false, ct, HandlerForTests), TimeSpan.FromMinutes(3));
            var failed = checks.Count(c => c.Outcome.StartsWith("failed"));
            Save();
            Status(failed == 0 ? $"'{agent.Name}' passed {checks.Count(c => c.Outcome.StartsWith("passed"))} checks." : $"'{agent.Name}': {failed} check(s) failed. See the list below.", failed == 0 ? Good : Warn);
        }
        catch (Exception ex) when (ex is InvalidOperationException or AiProviderException or OperationCanceledException or IOException or System.Net.Http.HttpRequestException or InvalidDataException)
        {
            Status($"Test of '{agent.Name}' did not run: " + (ex is OperationCanceledException ? "it took too long." : ex.Message), Bad);
        }
        finally { _busy = false; }
        if (Section is "Agents" or "Overview" or "Models") { var keep = _status.Text; var brush = _status.Foreground; Fill(); Status(keep, brush); }
    }

    // ---------------------------------------------------------------- Models

    private void FillModels()
    {
        _body.Children.Add(Heading("Models"));
        _body.Children.Add(Hint("Models are read from each provider's own list, never assumed. \"Latest compatible\" moves to a newer model only after it passes the connection test; otherwise the tested model is kept. Agents check once a day, before a scheduled run that uses AI."));
        _body.Children.Add(RouteRow());
        if (_settings.Agents.Count == 0) { _body.Children.Add(Hint("Add an agent first.")); return; }
        foreach (var agent in _settings.Agents)
        {
            var card = new StackPanel();
            card.Children.Add(Heading(agent.Name, 15));
            card.Children.Add(Hint($"In use: {(agent.EffectiveModel.Length == 0 ? "none" : agent.EffectiveModel)} · {(agent.ModelChoice == "specific" ? "chosen by you" : "latest compatible")} · list read {Ago(agent.CatalogFetchedAt)}{(agent.CatalogError.Length > 0 ? " · last error: " + agent.CatalogError : "")}"));
            var mode = new ComboBox { Width = 330, HorizontalAlignment = HorizontalAlignment.Left };
            mode.Items.Add(new ComboBoxItem { Tag = "latest", Content = "Latest compatible (tested before any switch)" });
            mode.Items.Add(new ComboBoxItem { Tag = "specific", Content = "Keep the model I choose" });
            mode.SelectedIndex = agent.ModelChoice == "specific" ? 1 : 0;
            mode.SelectionChanged += (_, _) => { agent.ModelChoice = (string)((ComboBoxItem)mode.SelectedItem).Tag; Save("Saved."); };
            card.Children.Add(mode);
            var buttons = Row(Btn("Read the model list", () => RefreshCatalog(agent), "Small"));
            if (agent.ModelChoice != "specific") buttons.Children.Add(Btn("Check for a newer model now", () => CheckLatest(agent), "Small", "Reads the list and, if a newer model exists, runs the connection test on it before switching."));
            card.Children.Add(buttons);
            if (agent.Catalog.Count > 0)
            {
                var list = new ListBox { MaxHeight = 220, Margin = new Thickness(0, 8, 0, 0) };
                foreach (var m in agent.Catalog.Take(300))
                {
                    var line = new DockPanel();
                    var use = Btn(m.Id == agent.EffectiveModel ? "In use" : "Use", () => { agent.Model = m.Id; agent.ModelChoice = "specific"; agent.VerifiedModel = ""; agent.Capabilities = new(); Save($"'{agent.Name}' now uses {m.Id}. Test the connection before relying on it."); Fill(); }, "Small");
                    use.IsEnabled = m.Id != agent.EffectiveModel;
                    DockPanel.SetDock(use, Dock.Right); line.Children.Add(use);
                    line.Children.Add(new TextBlock { Text = m.Id + (m.DisplayName.Length > 0 && m.DisplayName != m.Id ? "  ·  " + m.DisplayName : "") + (m.Created is { } c ? "  ·  " + c.ToLocalTime().ToString("d MMM yyyy") : "") + (m.Notes.Length > 0 ? "  ·  " + m.Notes : ""), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                    list.Items.Add(new ListBoxItem { Content = line, HorizontalContentAlignment = HorizontalAlignment.Stretch });
                }
                card.Children.Add(list);
                card.Children.Add(Hint($"{agent.Catalog.Count} models listed by the provider. A model's abilities are shown on the agent only after its connection test."));
            }
            _body.Children.Add(Glass(card));
        }
    }

    private async void RefreshCatalog(AiAgent agent)
    {
        if (_busy) return; _busy = true;
        Status($"Reading the model list for '{agent.Name}'…", Lilac);
        try
        {
            agent.Catalog = await ThroughRouteAsync((uri, ct) => Catalog(agent, uri, ct), TimeSpan.FromSeconds(60));
            agent.CatalogFetchedAt = DateTimeOffset.UtcNow; agent.CatalogError = "";
            Save($"{agent.Catalog.Count} models listed for '{agent.Name}'.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or AiProviderException or OperationCanceledException or IOException or System.Net.Http.HttpRequestException or InvalidDataException)
        { agent.CatalogError = ex.Message; Save(); Status("The model list could not be read: " + ex.Message, Bad); }
        finally { _busy = false; }
        var keep = _status.Text; var brush = _status.Foreground; Fill(); Status(keep, brush);
    }

    private async void CheckLatest(AiAgent agent)
    {
        if (_busy) return; _busy = true;
        Status($"Checking for a newer model for '{agent.Name}' (a newer one is tested before it is used)…", Lilac);
        try
        {
            var outcome = await ThroughRouteAsync((uri, ct) => AiAgentVerifier.RefreshLatestAsync(agent, uri, ct, HandlerForTests), TimeSpan.FromMinutes(5));
            Save(); Status(outcome, Good);
        }
        catch (Exception ex) when (ex is InvalidOperationException or AiProviderException or OperationCanceledException or IOException or System.Net.Http.HttpRequestException or InvalidDataException)
        { Status("The check did not complete: " + ex.Message + " The current model is kept.", Bad); }
        finally { _busy = false; }
        var keep = _status.Text; var brush = _status.Foreground; Fill(); Status(keep, brush);
    }

    // ---------------------------------------------------------------- Recovery

    private void FillRecovery()
    {
        _body.Children.Add(Heading("AI Recovery Mode"));
        _body.Children.Add(Hint("Switched on per schedule (Run › Schedules… › AI Recovery Mode). Only scheduled runs use it; manual, Background and Studio runs fail exactly as before."));
        var how = new StackPanel();
        how.Children.Add(Heading("What happens when a scheduled run gets stuck", 15));
        foreach (var (n, text) in new[]
        {
            ("1", "AutoWeaver's own repairs run first (saved alternatives, nearby labels). AI is asked only when they cannot find the control."),
            ("2", "The agent receives the step that failed, the next steps, the page's controls as a numbered list (E001, E002…) and its visible text, plus a screenshot if allowed. Private fields are left out; e-mail addresses and long numbers are masked."),
            ("3", "It answers with one action (click, type, choose, tick, scroll, press a key, wait), or asks to look again, to resume, to stop for a person, or gives up."),
            ("4", "AutoWeaver checks every answer: the element must exist, the action must be allowed, values come from your recording by reference, other websites are refused, payments are never made and irreversible actions stop."),
            ("5", "When the recorded step's control is back (or a later navigation step is ready), the workflow resumes there. Steps the AI did for it are marked \"Replaced by AI Recovery\" in the report."),
            ("6", "Limits stop it: recoveries per run, actions per recovery, time per recovery, the agent's call and token limits, and a guard against repeating an action that changed nothing."),
        })
        {
            var line = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var badge = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(4), Background = (Brush)Application.Current.Resources["Raised"], Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top, Child = new TextBlock { Text = n, Foreground = Brushes.White, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            DockPanel.SetDock(badge, Dock.Left); line.Children.Add(badge);
            line.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
            how.Children.Add(line);
        }
        _body.Children.Add(Glass(how));
        var list = new StackPanel();
        list.Children.Add(Heading("Schedules", 15));
        IReadOnlyList<WorkflowSchedule> schedules = [];
        try { schedules = new BackgroundJobStore().GetSchedules(); }
        catch (Exception ex) { list.Children.Add(Hint("The schedules could not be read: " + ex.Message)); }
        foreach (var s in schedules.OrderBy(s => s.WorkflowName))
        {
            var r = s.AiRecovery;
            var agent = r is { Enabled: true } ? _settings.Find(r.AgentId) : null;
            var text = r is { Enabled: true }
                ? $"on · {(agent == null ? "its agent is missing: runs go ahead without AI" : agent.Name + " · " + agent.EffectiveModel)} · up to {r.MaxIncidentsPerRun} recoveries, {r.MaxActionsPerIncident} actions each · {(r.SendScreenshots ? "screenshots" : "no screenshots")} · if it cannot help: {(r.WhenUnrecovered == "skip" ? "skip the step" : "the run fails")}"
                : "off";
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var title = new TextBlock { Text = s.WorkflowName, Width = 240, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold };
            DockPanel.SetDock(title, Dock.Left); row.Children.Add(title);
            row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = r is { Enabled: true } ? (agent == null ? Warn : Good) : MutedBrush });
            list.Children.Add(row);
        }
        if (schedules.Count == 0) list.Children.Add(Hint("No schedules yet."));
        _body.Children.Add(Glass(list));
    }

    // ---------------------------------------------------------------- Approvals

    private void FillApprovals()
    {
        _body.Children.Add(Heading("Approvals"));
        _body.Children.Add(Hint("Scheduled runs set to Supervised or Suggest only wait here for you. No answer within the schedule's wait means not approved: the run stops safely."));
        var all = AiApprovals.All();
        var pending = all.Where(a => a.Status == "pending").ToList();
        var card = new StackPanel();
        card.Children.Add(Heading(pending.Count == 0 ? "Nothing is waiting" : $"Waiting for you ({pending.Count})", 15));
        foreach (var a in pending)
        {
            var item = new StackPanel { Margin = new Thickness(0, 6, 0, 10) };
            item.Children.Add(new TextBlock { Text = (a.Kind == "information" ? "Question: " : "Proposed action: ") + a.Action, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            item.Children.Add(Hint($"{a.Workflow} · step '{a.Step}' · {a.Website} · {AiProviders.Trim(a.Reason, 200)} · waits until {a.ExpiresAt.ToLocalTime():HH:mm}"));
            if (a.Kind == "information")
            {
                var answer = new TextBox { MinWidth = 360, Margin = new Thickness(0, 0, 0, 6) };
                item.Children.Add(answer);
                item.Children.Add(Row(Btn("Send answer", () => { if (answer.Text.Trim().Length > 0) { AiApprovals.Decide(a.Id, "answered", answer.Text.Trim()); Fill(); } }, "Primary"), Btn("Decline", () => { AiApprovals.Decide(a.Id, "rejected"); Fill(); })));
            }
            else item.Children.Add(Row(Btn("Approve", () => { AiApprovals.Decide(a.Id, "approved"); Fill(); }, "Primary"), Btn("Reject", () => { AiApprovals.Decide(a.Id, "rejected"); Fill(); })));
            card.Children.Add(item);
        }
        card.Children.Add(Row(Btn("Refresh", Fill, "Small")));
        _body.Children.Add(Glass(card));
        var history = new StackPanel();
        history.Children.Add(Heading("History", 15));
        foreach (var a in all.Where(x => x.Status != "pending").Take(40))
            history.Children.Add(new TextBlock { Text = $"{a.CreatedAt.ToLocalTime():d MMM HH:mm}  {a.Workflow} · {a.Action} → {a.Status}{(a.Answer.Length > 0 ? ": " + AiProviders.Trim(a.Answer, 80) : "")}", TextWrapping = TextWrapping.Wrap, Foreground = a.Status == "approved" || a.Status == "answered" ? Good : a.Status == "expired" ? Warn : MutedBrush, Margin = new Thickness(0, 2, 0, 2) });
        if (all.All(x => x.Status == "pending")) history.Children.Add(Hint("None yet."));
        _body.Children.Add(Glass(history));
    }

    // ---------------------------------------------------------------- Activity

    internal sealed record Incident(DateTimeOffset At, string Workflow, string Step, string Outcome, int Actions, string Agent, string Model, string Path);

    internal static List<Incident> ReadIncidents(string root, int maximum = 200)
    {
        var list = new List<Incident>();
        try
        {
            var artifacts = System.IO.Path.Combine(root, "Artifacts");
            if (!Directory.Exists(artifacts)) return list;
            var files = new DirectoryInfo(artifacts).EnumerateFiles("ai-recovery-*.json", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).Take(maximum);
            foreach (var file in files)
            {
                try
                {
                    if (file.Length > 2 * 1024 * 1024) continue;
                    using var doc = JsonDocument.Parse(File.ReadAllText(file.FullName));
                    var r = doc.RootElement;
                    string S(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    var at = r.TryGetProperty("at", out var a) && a.TryGetDateTimeOffset(out var when) ? when : new DateTimeOffset(file.LastWriteTimeUtc);
                    var actions = r.TryGetProperty("actions", out var x) && x.ValueKind == JsonValueKind.Array ? x.GetArrayLength() : 0;
                    list.Add(new(at, S("workflowName") is { Length: > 0 } n ? n : S("workflow"), S("stepLabel"), S("outcome"), actions, S("agent"), S("model"), file.FullName));
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return list;
    }

    private void FillActivity()
    {
        _body.Children.Add(Heading("Activity"));
        _body.Children.Add(Hint("AI Recovery incidents from scheduled runs (each saved with its run: states, actions, outcome; no screenshots or secrets) and recent AI requests that failed."));
        var suggestions = AiRecoveryMemory.Suggestions();
        if (suggestions.Count > 0)
        {
            var repairs = new StackPanel();
            repairs.Children.Add(Heading($"Suggested repairs ({suggestions.Count})", 15));
            repairs.Children.Add(Hint("AI Recovery used another control in place of a recorded click. Applying updates the saved workflow (a backup copy is kept), so the next run needs no AI for it."));
            foreach (var s in suggestions)
            {
                repairs.Children.Add(new TextBlock { Text = $"{s.Workflow} · step '{s.StepLabel}' → click '{s.ReplacementLabel}' ({s.ReplacementSelector}) · seen {s.Times}× · {s.At.ToLocalTime():d MMM HH:mm}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 2) });
                repairs.Children.Add(Row(Btn("Apply to the workflow", () => { try { Status(AiRecoveryMemory.Apply(s), Good); } catch (Exception ex) when (ex is InvalidDataException or IOException) { Status(ex.Message, Bad); } var keep = _status.Text; var b = _status.Foreground; Fill(); Status(keep, b); }, "Small"),
                    Btn("Dismiss", () => { AiRecoveryMemory.Mark(s, "dismissed"); Fill(); }, "Small")));
            }
            _body.Children.Add(Glass(repairs));
        }
        var incidents = ReadIncidents(DataForTests ?? new BackgroundJobStore().RootDirectory);
        var card = new StackPanel();
        card.Children.Add(Heading("AI Recovery incidents", 15));
        if (incidents.Count == 0) card.Children.Add(Hint("None yet."));
        foreach (var i in incidents.Take(60))
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
            var open = Btn("Open", () => { try { Process.Start(new ProcessStartInfo("notepad.exe", "\"" + i.Path + "\"") { UseShellExecute = false }); } catch (Exception ex) { Status(ex.Message, Bad); } }, "Small");
            DockPanel.SetDock(open, Dock.Right); row.Children.Add(open);
            var resumed = i.Outcome.StartsWith("resumed");
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
            text.Inlines.Add(new System.Windows.Documents.Run((resumed ? "✓ " : "✗ ") + i.At.ToLocalTime().ToString("d MMM HH:mm") + "  ") { Foreground = resumed ? Good : Warn });
            text.Inlines.Add(new System.Windows.Documents.Run(i.Workflow) { FontWeight = FontWeights.SemiBold });
            text.Inlines.Add(new System.Windows.Documents.Run($" · step '{i.Step}' · {i.Actions} action(s) · {i.Agent} {i.Model}\n{i.Outcome}") { Foreground = MutedBrush });
            row.Children.Add(text);
            card.Children.Add(row);
        }
        _body.Children.Add(Glass(card));
        var failures = AiUsageLedger.Read(2000).Where(u => !u.Succeeded).Take(40).ToList();
        var fail = new StackPanel();
        fail.Children.Add(Heading("Failed AI requests", 15));
        if (failures.Count == 0) fail.Children.Add(Hint("None."));
        foreach (var f in failures)
            fail.Children.Add(new TextBlock { Text = $"{f.At.ToLocalTime():d MMM HH:mm}  {f.Workflow} · {f.Kind} · {f.Agent} ({f.Model}): {f.Error}", TextWrapping = TextWrapping.Wrap, Foreground = Warn, Margin = new Thickness(0, 2, 0, 2) });
        _body.Children.Add(Glass(fail));
    }

    // ---------------------------------------------------------------- Usage

    private void FillUsage()
    {
        _body.Children.Add(Heading("Usage"));
        _body.Children.Add(Hint("Counted from every AI request AutoWeaver made (Studio, Background and the Server Worker). Token counts are what the provider reported; costs depend on your provider's prices and are not estimated here. Limits per run are set on each agent."));
        var usage = AiUsageLedger.Read();
        var stats = new UniformGrid4();
        foreach (var (label, days) in new[] { ("Last 24 hours", 1), ("Last 7 days", 7), ("Last 30 days", 30) })
        {
            var part = usage.Where(u => u.At > DateTimeOffset.UtcNow.AddDays(-days)).ToList();
            stats.Add(label, part.Count.ToString("N0"), $"{part.Sum(u => (long)u.InputTokens):N0} in · {part.Sum(u => (long)u.OutputTokens):N0} out tokens");
        }
        stats.Add("Failed", usage.Count(u => !u.Succeeded && u.At > DateTimeOffset.UtcNow.AddDays(-30)).ToString(), "last 30 days");
        _body.Children.Add(stats.Panel);
        var table = new StackPanel();
        table.Children.Add(Heading("By agent and model (30 days)", 15));
        var groups = usage.Where(u => u.At > DateTimeOffset.UtcNow.AddDays(-30)).GroupBy(u => (u.Agent, u.Model)).OrderByDescending(g => g.Count()).ToList();
        if (groups.Count == 0) table.Children.Add(Hint("No AI requests yet."));
        foreach (var g in groups)
            table.Children.Add(new TextBlock { Text = $"{g.Key.Agent} · {g.Key.Model}:  {g.Count():N0} requests ({g.Count(u => u.Kind == "recovery")} recovery, {g.Count(u => u.Kind.StartsWith("step"))} steps) · {g.Sum(u => (long)u.InputTokens):N0} in / {g.Sum(u => (long)u.OutputTokens):N0} out tokens · {g.Count(u => !u.Succeeded)} failed", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
        _body.Children.Add(Glass(table));
        var byWorkflow = new StackPanel();
        byWorkflow.Children.Add(Heading("By workflow (30 days)", 15));
        foreach (var g in usage.Where(u => u.At > DateTimeOffset.UtcNow.AddDays(-30)).GroupBy(u => u.Workflow).OrderByDescending(g => g.Count()).Take(30))
            byWorkflow.Children.Add(new TextBlock { Text = $"{g.Key}:  {g.Count():N0} requests · {g.Sum(u => (long)u.OutputTokens):N0} output tokens", Margin = new Thickness(0, 2, 0, 2) });
        _body.Children.Add(Glass(byWorkflow));
    }

    // ---------------------------------------------------------------- Settings

    private void FillSettings()
    {
        _body.Children.Add(Heading("Settings"));
        var card = new StackPanel();
        var refresh = new CheckBox { Content = "Agents set to \"latest compatible\" check for a newer model once a day (it is tested before it is used)", IsChecked = _settings.AutoRefreshModels };
        refresh.SetResourceReference(ForegroundProperty, "Text");
        refresh.Checked += (_, _) => { _settings.AutoRefreshModels = true; Save("Saved."); };
        refresh.Unchecked += (_, _) => { _settings.AutoRefreshModels = false; Save("Saved. Models change only when you choose."); };
        card.Children.Add(refresh);
        card.Children.Add(Hint("The check runs before a scheduled run that uses AI, through that run's own VPN or proxy. A test costs a few small requests."));
        _body.Children.Add(Glass(card));
        var data = new StackPanel();
        data.Children.Add(Heading("Data", 15));
        data.Children.Add(Hint($"Agents: {_store.FilePath}\nUsage ledger (counts only, no prompts or answers): {AiUsageLedger.FilePath}\nRecovery incidents: saved with each scheduled run under BackgroundRuns › Artifacts."));
        data.Children.Add(Row(Btn("Remove all saved keys", () =>
        {
            if (UiDialog.Show(DialogOwner, "Remove the API keys of all agents? The agents stay; add a key again to use them.", "Remove keys", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            foreach (var a in _settings.Agents) { a.ProtectedKey = []; a.Capabilities = new(); a.LastChecks = new(); }
            Save("All saved keys were removed."); Fill();
        }, "Danger")));
        _body.Children.Add(Glass(data));
        var about = new StackPanel();
        about.Children.Add(Heading("Sign in with ChatGPT", 15));
        about.Children.Add(Hint(AiProviders.ChatGptAccountUnavailable + " AutoWeaver never uses ChatGPT website sessions, cookies or another app's sign-in. Sign-in tokens are encrypted for this Windows account; Sign out withdraws them at OpenAI."));
        about.Children.Add(Row(Btn("OpenAI interest form ↗", () => OpenBrowser(ChatGptSignIn.InterestForm), "Small"), Btn("ChatGPT usage ↗", () => OpenBrowser(ChatGptSignIn.UsageSettings), "Small")));
        _body.Children.Add(Glass(about));
    }
}

/// <summary>Add or edit one agent: provider, key (masked), endpoint, model selection, image model, instructions and limits.</summary>
public sealed class AiAgentEditorWindow : Window
{
    /// <summary>Reusable agent profiles: a purpose and standing instructions to start from (all editable).</summary>
    internal static readonly (string Title, string Description, string Instructions)[] Profiles =
    [
        ("Workflow Recovery Agent", "Understands website changes and helps scheduled workflows continue", "Prefer the control whose meaning matches the recorded step even if its wording or position changed. Never guess answers the owner has not given."),
        ("Form Completion Agent", "Fills authorised forms from the data supplied by the workflow", "Use only the data provided. Leave a field empty and report it when no value was given. Never invent personal details."),
        ("Document Assistant", "Reads and interprets documents and reports", "Quote figures exactly as they appear. Say which page or section a fact comes from. Say clearly when something is not in the document."),
        ("Text Generation Agent", "Writes text from workflow information", "Write clearly and concisely in British English unless asked otherwise. Do not add facts that were not provided."),
        ("Image Generation Agent", "Creates images for upload", "Produce simple, clean images without text unless asked. Avoid real people's likenesses and brand logos."),
        ("Website Navigation Agent", "Finds the way through websites in AI Mode", "Take the smallest useful step, explain where you are going, and stop to ask when the path is unclear."),
    ];

    public AiAgent? Result { get; private set; }
    public bool ConnectionChanged { get; private set; }
    private readonly AiAgent _agent;
    private readonly Func<AiAgent, CancellationToken, Task<List<AiModelInfo>>> _catalog;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };

    public AiAgentEditorWindow(AiAgent original, bool isNew, IReadOnlyList<string> otherNames, Func<AiAgent, CancellationToken, Task<List<AiModelInfo>>> catalog)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = isNew ? "Add an AI Completion Agent" : "Edit " + original.Name; Width = 660; Height = 820; MinHeight = 480; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _agent = JsonSerializer.Deserialize<AiAgent>(JsonSerializer.Serialize(original))!;
        _catalog = catalog;
        var a = _agent;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(AiCompletionAgentsWindow.Heading(isNew ? "Add an agent" : "Edit agent"));
        TextBox Text(string label, string value, string hint = "")
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold });
            var box = new TextBox { Text = value };
            panel.Children.Add(box);
            if (hint.Length > 0) panel.Children.Add(AiCompletionAgentsWindow.Hint(hint));
            return box;
        }
        var name = Text("Name", a.Name);
        panel.Children.Add(new TextBlock { Text = "Start from a profile (optional)", Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold });
        var role = new ComboBox();
        System.Windows.Automation.AutomationProperties.SetName(role, "Start from a profile");
        role.Items.Add(new ComboBoxItem { Content = "Keep my own settings" });
        foreach (var (title, desc, text) in Profiles) role.Items.Add(new ComboBoxItem { Content = title, Tag = (desc, text) });
        role.SelectedIndex = 0;
        panel.Children.Add(role);
        var description = Text("Description (optional: what this agent is for)", a.Description);
        panel.Children.Add(new TextBlock { Text = "Provider", Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold });
        var provider = new ComboBox();
        System.Windows.Automation.AutomationProperties.SetName(provider, "Provider");
        foreach (var k in AiProviders.Kinds) provider.Items.Add(new ComboBoxItem { Tag = k.Value, Content = k.Label, ToolTip = k.Help });
        provider.SelectedItem = provider.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == a.Provider);
        panel.Children.Add(provider);
        var providerHelp = AiCompletionAgentsWindow.Hint(""); panel.Children.Add(providerHelp);
        var endpointLabel = new TextBlock { Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold };
        var endpoint = new TextBox { Text = a.Endpoint };
        var endpointHint = AiCompletionAgentsWindow.Hint("");
        panel.Children.Add(endpointLabel); panel.Children.Add(endpoint); panel.Children.Add(endpointHint);
        var versionLabel = new TextBlock { Text = "API version", Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold };
        var version = new TextBox { Text = a.ApiVersion, Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(versionLabel); panel.Children.Add(version);

        var apiLabel = new TextBlock { Text = "API", Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold };
        var api = new ComboBox { Width = 360, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(api, "API");
        api.Items.Add(new ComboBoxItem { Tag = "", Content = "Default for this provider" });
        api.Items.Add(new ComboBoxItem { Tag = "responses", Content = "Responses API (tools, streaming, images)" });
        api.Items.Add(new ComboBoxItem { Tag = "chat", Content = "Chat Completions" });
        api.SelectedItem = api.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == a.Api);
        var stream = new CheckBox { Content = "Stream answers (text appears as it is written)", IsChecked = a.Stream, Margin = new Thickness(0, 6, 0, 0) };
        stream.SetResourceReference(ForegroundProperty, "Text");
        panel.Children.Add(apiLabel); panel.Children.Add(api); panel.Children.Add(stream);
        var chatGptNote = AiCompletionAgentsWindow.Hint("Sign in with ChatGPT happens in your browser after saving (or with Sign in on the agent's card). " + AiProviders.ChatGptAccountUnavailable);
        var scheduledUse = new CheckBox { Content = "Use this ChatGPT plan connection in scheduled runs too", IsChecked = a.ChatGptScheduledUse, Margin = new Thickness(0, 6, 0, 0) };
        scheduledUse.SetResourceReference(ForegroundProperty, "Text");
        panel.Children.Add(chatGptNote); panel.Children.Add(scheduledUse);

        var keyLabel = new TextBlock { Text = "API key", Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold };
        panel.Children.Add(keyLabel);
        var key = new PasswordBox { Padding = new Thickness(8, 5, 8, 5) };
        panel.Children.Add(key);
        var keyHint = AiCompletionAgentsWindow.Hint(a.ProtectedKey.Length > 0 ? $"Saved: {AiAgentStore.MaskedKey(a)}. Leave empty to keep it." : "Encrypted for this Windows account. It is shown masked only, and never written to logs, workflows or exports.");
        panel.Children.Add(keyHint);

        panel.Children.Add(new TextBlock { Text = "Model", Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold });
        var choice = new ComboBox();
        System.Windows.Automation.AutomationProperties.SetName(choice, "Model choice");
        choice.Items.Add(new ComboBoxItem { Tag = "latest", Content = "Latest compatible: the newest model that passes the connection test" });
        choice.Items.Add(new ComboBoxItem { Tag = "specific", Content = "A specific model" });
        choice.SelectedIndex = a.ModelChoice == "specific" ? 1 : 0;
        panel.Children.Add(choice);
        var modelRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var load = new Button { Content = "Read models", Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(load, Dock.Right); modelRow.Children.Add(load);
        var model = new ComboBox { IsEditable = true };
        System.Windows.Automation.AutomationProperties.SetName(model, "Model");
        foreach (var m in a.Catalog) model.Items.Add(m.Id);
        model.Text = a.Model;   // after the items: adding items resets an editable box's text
        modelRow.Children.Add(model);
        panel.Children.Add(modelRow);
        panel.Children.Add(AiCompletionAgentsWindow.Hint("The list comes from your provider account (Read models). For Azure, type the deployment name; for a local server, the model name it serves. With \"latest compatible\", leave it empty to start with the newest model that passes the test."));
        var image = Text("Image model (optional, for Generate an image)", a.ImageModel, "For example gpt-image-1 for OpenAI. Leave empty if this agent should not create images.");

        panel.Children.Add(new TextBlock { Text = "Standing instructions (optional)", Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold });
        var instructions = new TextBox { Text = a.Instructions, AcceptsReturn = true, VerticalContentAlignment = VerticalAlignment.Top, TextWrapping = TextWrapping.Wrap, Height = 80, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(instructions);
        panel.Children.Add(AiCompletionAgentsWindow.Hint("Sent with every request of this agent, for example a writing style or language. They cannot change AutoWeaver's safety rules."));
        var limits = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        TextBox Num(string label, int value) { var s = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 6) }; s.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }); var b = new TextBox { Text = value.ToString(), Width = 70 }; s.Children.Add(b); limits.Children.Add(s); return b; }
        var calls = Num("Calls per run", a.MaxCallsPerRun); var tokens = Num("Output tokens per call", a.MaxOutputTokens); var perRun = Num("Output tokens per run (0 = no limit)", a.MaxOutputTokensPerRun);
        panel.Children.Add(limits);
        var prices = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        TextBox Price(string label, decimal value) { var s = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 6) }; s.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }); var b = new TextBox { Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture), Width = 70 }; s.Children.Add(b); prices.Children.Add(s); return b; }
        var inPrice = Price("Your price per 1M input tokens", a.InputPricePerMillion); var outPrice = Price("per 1M output tokens", a.OutputPricePerMillion);
        panel.Children.Add(prices);
        panel.Children.Add(AiCompletionAgentsWindow.Hint("Optional, in your currency, from your provider's price list: used only for cost estimates (shown as estimates). 0 = unknown."));
        panel.Children.Add(_status);

        void Update()
        {
            var p = (string)((ComboBoxItem)provider.SelectedItem).Tag;
            providerHelp.Text = AiProviders.Kinds.First(k => k.Value == p).Help;
            var needsEndpoint = p is "azure-openai" or "openai-compatible";
            endpointLabel.Visibility = endpoint.Visibility = endpointHint.Visibility = needsEndpoint ? Visibility.Visible : Visibility.Collapsed;
            endpointLabel.Text = p == "azure-openai" ? "Azure resource address" : "Server address (base URL ending in /v1)";
            endpointHint.Text = p == "azure-openai" ? "For example https://my-resource.openai.azure.com" : "For example http://127.0.0.1:11434/v1 (Ollama) or https://openrouter.ai/api/v1. Plain HTTP only for this computer.";
            versionLabel.Visibility = version.Visibility = p == "azure-openai" ? Visibility.Visible : Visibility.Collapsed;
            var chatGpt = p == "chatgpt-account";
            keyLabel.Visibility = key.Visibility = keyHint.Visibility = chatGpt ? Visibility.Collapsed : Visibility.Visible;
            chatGptNote.Visibility = scheduledUse.Visibility = chatGpt ? Visibility.Visible : Visibility.Collapsed;
            apiLabel.Visibility = api.Visibility = p is "openai" or "openai-compatible" ? Visibility.Visible : Visibility.Collapsed;
            stream.Visibility = p is "openai" or "openai-compatible" ? Visibility.Visible : Visibility.Collapsed;
            load.Visibility = chatGpt ? Visibility.Collapsed : Visibility.Visible;
        }
        provider.SelectionChanged += (_, _) => Update();
        role.SelectionChanged += (_, _) =>
        {
            if (role.SelectedItem is ComboBoxItem { Tag: ValueTuple<string, string> preset })
            {
                description.Text = preset.Item1; instructions.Text = preset.Item2;
                if (name.Text.Trim() is "" or "OpenAI" or "Claude" or "Gemini" or "ChatGPT" or "My AI agent") name.Text = (string)((ComboBoxItem)role.SelectedItem).Content;
            }
        };
        Update();

        AiAgent Read()
        {
            var p = (string)((ComboBoxItem)provider.SelectedItem).Tag;
            if (otherNames.Contains(name.Text.Trim(), StringComparer.OrdinalIgnoreCase)) throw new InvalidDataException("Another agent already has that name.");
            int N(TextBox b, string what) => int.TryParse(b.Text.Trim(), out var v) ? v : throw new InvalidDataException(what + " must be a whole number.");
            var connectionChanged = p != original.Provider || endpoint.Text.Trim() != original.Endpoint || key.Password.Length > 0 || model.Text.Trim() != original.Model;
            a.Name = name.Text.Trim(); a.Provider = p; a.Endpoint = p is "azure-openai" or "openai-compatible" ? endpoint.Text.Trim().TrimEnd('/') : "";
            a.ApiVersion = version.Text.Trim(); a.ModelChoice = (string)((ComboBoxItem)choice.SelectedItem).Tag; a.Model = model.Text.Trim(); a.ImageModel = image.Text.Trim();
            decimal D(TextBox b, string what) => decimal.TryParse(b.Text.Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : throw new InvalidDataException(what + " must be a number such as 2.50.");
            a.Description = description.Text.Trim(); a.Api = p is "openai" or "openai-compatible" ? (string)((ComboBoxItem)api.SelectedItem).Tag : "";
            a.Stream = stream.IsChecked == true; a.ChatGptScheduledUse = scheduledUse.IsChecked == true;
            a.InputPricePerMillion = D(inPrice, "The input price"); a.OutputPricePerMillion = D(outPrice, "The output price");
            a.Instructions = instructions.Text.Trim(); a.MaxCallsPerRun = N(calls, "Calls per run"); a.MaxOutputTokens = N(tokens, "Output tokens per call"); a.MaxOutputTokensPerRun = N(perRun, "Output tokens per run");
            if (key.Password.Length > 0) AiAgentStore.SetKey(a, key.Password.Trim());
            if (connectionChanged) { a.Capabilities = new(); a.LastChecks = new(); a.VerifiedModel = ""; }
            ConnectionChanged |= connectionChanged;
            AiAgentStore.Validate(a);
            return a;
        }

        load.Click += async (_, _) =>
        {
            try
            {
                var draft = Read();
                if (draft.ProtectedKey.Length == 0 && draft.Provider != "openai-compatible") { _status.Text = "Enter the API key first."; _status.Foreground = AiCompletionAgentsWindow.Warn; return; }
                load.IsEnabled = false; _status.Text = "Reading the model list through the chosen connection…"; _status.Foreground = AiCompletionAgentsWindow.Lilac;
                var models = await _catalog(draft, CancellationToken.None);
                draft.Catalog = models; draft.CatalogFetchedAt = DateTimeOffset.UtcNow;
                var current = model.Text;
                model.Items.Clear(); foreach (var m in models) model.Items.Add(m.Id);
                model.Text = current.Length > 0 ? current : models.FirstOrDefault(m => !AiAgentVerifier.NotAChatModel(m.Id))?.Id ?? "";
                key.Clear(); keyHint.Text = $"Saved: {AiAgentStore.MaskedKey(draft)}. Leave empty to keep it.";
                _status.Text = $"{models.Count} models found. The authentication worked; the full connection test runs after saving."; _status.Foreground = AiCompletionAgentsWindow.Good;
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or AiProviderException or OperationCanceledException or IOException or System.Net.Http.HttpRequestException)
            { _status.Text = ex.Message; _status.Foreground = AiCompletionAgentsWindow.Bad; }
            finally { load.IsEnabled = true; }
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 10, 24, 16) };
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) });
        var save = new Button { Content = isNew ? "Save and test" : "Save", IsDefault = true }; save.SetResourceReference(StyleProperty, "Primary");
        save.Click += (_, _) =>
        {
            try
            {
                var result = Read();
                if (result.Provider is not ("openai-compatible" or "chatgpt-account") && result.ProtectedKey.Length == 0) throw new InvalidDataException("Enter the API key.");
                if (result.Provider != "chatgpt-account" && result.ModelChoice == "specific" && result.Model.Length == 0) throw new InvalidDataException("Choose or type the model.");
                if (result.Provider != "chatgpt-account" && result.ModelChoice == "latest" && result.Model.Length == 0)
                {
                    var newest = result.Catalog.Where(m => !AiAgentVerifier.NotAChatModel(m.Id)).OrderByDescending(m => m.Created).FirstOrDefault();
                    if (newest == null) throw new InvalidDataException("Read the models first (or type a model), so there is one to test.");
                    result.Model = newest.Id;
                }
                Result = result; DialogResult = true;
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or System.Security.Cryptography.CryptographicException) { _status.Text = ex.Message; _status.Foreground = AiCompletionAgentsWindow.Bad; }
        };
        buttons.Children.Add(save);
        var layout = new DockPanel();
        var footer = new Border { Child = buttons, BorderBrush = (Brush)Application.Current.Resources["Line"], BorderThickness = new Thickness(0, 1, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        layout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;
        Closed += (_, _) => key.Clear();
    }
}
