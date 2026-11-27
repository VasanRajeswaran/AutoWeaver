using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Schedule › AI Recovery Mode: when a scheduled run of this workflow is stuck because the website changed, an AI
/// Completion Agent may look at the page (element list, visible text, optionally a screenshot) and take a few checked
/// actions so the recorded workflow can continue. Off by default; only scheduled runs use it.
/// </summary>
public sealed partial class ScheduleEditorWindow
{
    private AiRecoverySettings _ai = new();
    private readonly CheckBox _aiEnabled = new() { Content = "Use AI Recovery Mode when a scheduled run gets stuck", VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _aiDetails = new() { Margin = new Thickness(0, 10, 0, 0) };

    private static readonly (string Label, string Text)[] AiTemplates =
    [
        ("Survey or feedback form", "This workflow fills in a survey/feedback form about a library book. My real preferences are: I liked the book; rate it 4 out of 5; I would recommend it. Use only these preferences. If a question asks something I have not stated, stop and ask me."),
        ("Account portal", "This workflow signs in to my account portal and downloads the latest statement. Never change account settings, never agree to new terms, and never close pop-ups that ask for consent: stop and ask me instead."),
        ("Booking or order form", "This workflow fills in a booking request with the recorded details. Do not choose paid extras or upgrades. Stop before anything that pays or confirms a purchase."),
        ("Form that changes layout", "The site sometimes renames buttons, adds a step or moves fields. Use the recorded values (@recorded) for fields the workflow already filled, and continue the same journey."),
    ];

    private UIElement AiRecoveryPanel()
    {
        _ai = _existing?.AiRecovery != null ? JsonSerializer.Deserialize<AiRecoverySettings>(JsonSerializer.Serialize(_existing.AiRecovery))! : new AiRecoverySettings();
        var panel = new StackPanel();
        _aiEnabled.SetResourceReference(ForegroundProperty, "Text");
        _aiEnabled.IsChecked = _ai.Enabled;
        panel.Children.Add(_aiEnabled);
        panel.Children.Add(Hint("Off by default. When a scheduled run cannot find a control (the website changed), the chosen AI Completion Agent sees a list of the page's controls and its visible text (passwords, card numbers and one-time codes are never included; e-mail addresses and long numbers are masked), proposes one action at a time, and AutoWeaver checks each before doing it. The recorded workflow then continues. Manual and Studio runs never use AI. Payments are never made; anything irreversible stops for a person."));
        panel.Children.Add(_aiDetails);
        _aiEnabled.Checked += (_, _) => { _ai.Enabled = true; BuildAiDetails(); };
        _aiEnabled.Unchecked += (_, _) => { _ai.Enabled = false; BuildAiDetails(); };
        BuildAiDetails();
        return panel;
    }

    private void BuildAiDetails()
    {
        _aiDetails.Children.Clear();
        _aiDetails.Visibility = _ai.Enabled ? Visibility.Visible : Visibility.Collapsed;
        if (!_ai.Enabled) return;
        AiAgentSettings agents;
        try { agents = new AiAgentStore().Load(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { agents = new(); }

        Label("AI Completion Agent");
        var agent = new ComboBox { MinHeight = 28 };
        agent.Items.Add(new ComboBoxItem { Tag = "", Content = "The default agent" + (agents.Find("") is { } d ? $" ({d.Name} · {d.EffectiveModel})" : " (none set yet)") });
        foreach (var a in agents.Agents.Where(a => a.Enabled))
            agent.Items.Add(new ComboBoxItem { Tag = a.Id, Content = $"{a.Name} · {a.EffectiveModel}" + (a.Capabilities.ActionPlanning == true ? "" : a.LastTestedAt == null ? " (not tested yet)" : " (did not pass the action-planning test)") });
        agent.SelectedItem = agent.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == _ai.AgentId) ?? agent.Items[0];
        agent.SelectionChanged += (_, _) => _ai.AgentId = (agent.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        _aiDetails.Children.Add(agent);
        var chosen = agents.Find(_ai.AgentId);
        if (chosen == null) _aiDetails.Children.Add(Note("No AI Completion Agent is set up yet. Add one in the Agents menu; until then scheduled runs of this workflow run without AI.", Warning));
        else if (chosen.Capabilities.ActionPlanning != true) _aiDetails.Children.Add(Note($"'{chosen.Name}' has not passed the action-planning test. Test it in Preferences › AI › Agents & connections before relying on it.", Warning));
        else if (chosen.Capabilities.Vision != true && _ai.SendScreenshots) _aiDetails.Children.Add(Note($"'{chosen.Name}' did not pass the vision test, so screenshots are not sent; it works from the element list and text only.", MutedBrush));

        Label("Additional instructions for AI Recovery (what the website and this workflow are about)");
        var templates = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        var instructions = new TextBox { Text = _ai.Instructions, AcceptsReturn = true, VerticalContentAlignment = VerticalAlignment.Top, TextWrapping = TextWrapping.Wrap, Height = 86, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        instructions.TextChanged += (_, _) => _ai.Instructions = instructions.Text;
        foreach (var (label, text) in AiTemplates)
        {
            var b = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4), ToolTip = text }; b.SetResourceReference(StyleProperty, "Small");
            b.Click += (_, _) => instructions.Text = text;
            templates.Children.Add(b);
        }
        _aiDetails.Children.Add(templates);
        _aiDetails.Children.Add(instructions);
        _aiDetails.Children.Add(Hint("These describe the task; they cannot override AutoWeaver's safety rules. For surveys and feedback, state your real answers: the AI never invents answers to assessments, eligibility checks or tests, and stops when a question is not covered."));

        Label("The AI may");
        var actions = new WrapPanel();
        foreach (var (value, text) in new[] { ("click", "Click"), ("fill", "Type into fields"), ("select", "Choose in lists"), ("check", "Tick boxes"), ("scroll", "Scroll"), ("key", "Press Enter/Tab/Escape"), ("wait", "Wait") })
        {
            var box = new CheckBox { Content = text, IsChecked = _ai.AllowedActions.Contains(value), Margin = new Thickness(0, 0, 14, 4) };
            box.SetResourceReference(ForegroundProperty, "Text");
            box.Checked += (_, _) => { if (!_ai.AllowedActions.Contains(value)) _ai.AllowedActions.Add(value); };
            box.Unchecked += (_, _) => _ai.AllowedActions.Remove(value);
            actions.Children.Add(box);
        }
        _aiDetails.Children.Add(actions);

        var screenshots = new CheckBox { Content = "Send a screenshot of the page with each request (excluded regions are painted over)", IsChecked = _ai.SendScreenshots, Margin = new Thickness(0, 8, 0, 0) };
        screenshots.SetResourceReference(ForegroundProperty, "Text");
        screenshots.Checked += (_, _) => _ai.SendScreenshots = true; screenshots.Unchecked += (_, _) => _ai.SendScreenshots = false;
        _aiDetails.Children.Add(screenshots);

        Label("If AI Recovery cannot help");
        var policy = new ComboBox { MinHeight = 28 };
        policy.Items.Add(new ComboBoxItem { Tag = "fail", Content = "The run fails, as it would without AI (retries and repair work as before)" });
        policy.Items.Add(new ComboBoxItem { Tag = "skip", Content = "Skip only the step that failed and continue" });
        policy.SelectedItem = policy.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == _ai.WhenUnrecovered);
        policy.SelectionChanged += (_, _) => _ai.WhenUnrecovered = (policy.SelectedItem as ComboBoxItem)?.Tag as string ?? "fail";
        _aiDetails.Children.Add(policy);

        var advanced = new Expander { Header = "Advanced: limits, shared variables, private regions, other websites", Margin = new Thickness(0, 12, 0, 0) };
        advanced.SetResourceReference(ForegroundProperty, "Text");
        var more = new StackPanel { Margin = new Thickness(18, 6, 0, 0) };
        advanced.Content = more;
        var limits = new WrapPanel();
        limits.Children.Add(Number("Recoveries per run", _ai.MaxIncidentsPerRun, v => _ai.MaxIncidentsPerRun = v));
        limits.Children.Add(Number("Actions per recovery", _ai.MaxActionsPerIncident, v => _ai.MaxActionsPerIncident = v));
        limits.Children.Add(Number("Seconds per recovery", _ai.MaxSecondsPerIncident, v => _ai.MaxSecondsPerIncident = v));
        more.Children.Add(limits);
        more.Children.Add(Hint("The agent's own limits (calls and output tokens per run) apply as well; set them in AI Completion Agents."));
        more.Children.Add(LinesBox("Variables the AI may see the values of (one per line). Others, and all run-start inputs, stay hidden; recorded values are typed with references the AI never sees.", _ai.SharedVariables));
        more.Children.Add(LinesBox("Private regions: never sent and painted over in screenshots (CSS selectors, one per line)", _ai.ExcludeSelectors));
        more.Children.Add(LinesBox("Other websites the AI may continue on, for example a sign-in page (https:// addresses, one per line)", _ai.ExtraOrigins));
        more.Children.Add(new TextBlock { Text = "Autonomy", Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold });
        var autonomy = new ComboBox { MinHeight = 28 };
        foreach (var (tag, text) in new[]
        {
            ("suggest", "Suggest only: every AI action waits for your approval"),
            ("safe", "Safe (default): routine actions; irreversible or legally significant ones stop the run"),
            ("supervised", "Supervised: routine actions; irreversible or legally significant ones wait for your approval"),
            ("advanced", "Advanced: also irreversible or legally significant actions, within the limits"),
        }) autonomy.Items.Add(new ComboBoxItem { Tag = tag, Content = text });
        if (_ai.AllowHighImpactActions && _ai.Autonomy == "safe") { _ai.Autonomy = "advanced"; _ai.AllowHighImpactActions = false; }
        autonomy.SelectedItem = autonomy.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == _ai.Autonomy);
        autonomy.SelectionChanged += (_, _) => { _ai.Autonomy = (string)((ComboBoxItem)autonomy.SelectedItem).Tag; _ai.AllowHighImpactActions = false; };
        more.Children.Add(autonomy);
        more.Children.Add(Number("Wait for an approval or answer (minutes)", _ai.ApprovalWaitMinutes, v => _ai.ApprovalWaitMinutes = v));
        more.Children.Add(Hint("Approvals are answered in AutoWeaver (Agents › Approvals); a WhatsApp alert tells you when one is waiting, if alerts are set up. No answer within the wait means not approved. Payments are never made by AI Recovery at any level."));
        _aiDetails.Children.Add(advanced);

        void Label(string text) => _aiDetails.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 12, 0, 4), FontWeight = FontWeights.SemiBold });
    }

    private static TextBlock Note(string text, Brush brush) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = brush, Margin = new Thickness(0, 4, 0, 0) };

    private static FrameworkElement Number(string label, int value, Action<int> set)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 18, 6) };
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        var box = new TextBox { Text = value.ToString(), Width = 56, HorizontalContentAlignment = HorizontalAlignment.Center };
        box.TextChanged += (_, _) => { if (int.TryParse(box.Text.Trim(), out var v)) set(v); else set(-1); };
        row.Children.Add(box);
        return row;
    }

    private static FrameworkElement LinesBox(string label, List<string> values)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        var box = new TextBox { Text = string.Join(Environment.NewLine, values), AcceptsReturn = true, Height = 56, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas") };
        box.TextChanged += (_, _) => { values.Clear(); values.AddRange(box.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)); };
        panel.Children.Add(box);
        return panel;
    }

    /// <summary>The AI Recovery settings to save with the schedule (kept, switched off, when the box is cleared).</summary>
    private AiRecoverySettings? ReadAiRecovery()
    {
        if (!_ai.Enabled) return _existing?.AiRecovery == null && _ai.Instructions.Length == 0 ? null : Copy(_ai);
        try { AiRecoveryRules.Validate(_ai); }
        catch (InvalidDataException ex) { throw new InvalidDataException("AI Recovery Mode: " + ex.Message); }
        return Copy(_ai);
        static AiRecoverySettings Copy(AiRecoverySettings s) => JsonSerializer.Deserialize<AiRecoverySettings>(JsonSerializer.Serialize(s))!;
    }
}
