using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using AutoWeaver.Services;
using AutoWeaver.Services.Agent;

namespace AutoWeaver;

/// <summary>
/// Model qualification for one agent: its current status and why (the initial risk indicator and the evaluation), the
/// documented pass bar, the last result per category, and "Run evaluation": the qualification suite through the real
/// agent runtime, the Studio browser and AutoWeaver's built-in test websites (on this computer). Model requests go only
/// through the Studio's protected route; a paid model is called only after the person confirms the ESTIMATED COST, and
/// the run stops at the stated limit.
/// </summary>
public sealed class ModelQualificationWindow : Window
{
    private readonly AiAgent _agent;
    private readonly Func<(Uri? Gateway, string Description)> _route;
    private readonly Func<AiAgent, CancellationTokenSource, Task<(AgentEvaluationEnvironment Env, IDisposable Lease)>> _acquire;
    private readonly TextBlock _optOutWarning = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
    private readonly StackPanel _history = new();
    private readonly StackPanel _body = new() { Margin = new Thickness(26, 22, 26, 26) };
    private readonly TextBlock _statusLine = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, FontSize = 15 };
    private readonly TextBlock _statusText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly StackPanel _results = new();
    private readonly TextBlock _estimate = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
    private readonly CheckBox _stopEarly = new() { Content = "Stop as soon as the model can no longer pass (saves cost; the failing result is still recorded)", IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _optOut = new() { Content = "Allow unevaluated cloud models to act (not recommended)", Margin = new Thickness(0, 8, 0, 2) };
    private bool _settingOptOut;
    private readonly ProgressBar _progress = new() { Height = 8, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 8, 0, 4) };
    private readonly TextBlock _progressText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _runStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _run, _cancel, _close;
    private CancellationTokenSource? _cts;
    private bool _running;

    public ModelQualificationWindow(AiAgent agent, Func<(Uri? Gateway, string Description)> route, Func<AiAgent, CancellationTokenSource, Task<(AgentEvaluationEnvironment Env, IDisposable Lease)>> acquireBrowser)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        _agent = agent; _route = route; _acquire = acquireBrowser;
        Title = "AutoWeaver · Model qualification"; Width = 860; Height = 820; MinWidth = 640; MinHeight = 520; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _run = AiCompletionAgentsWindow.Btn("Run evaluation", () => _ = RunAsync(), "Primary", "Runs the qualification suite with this model (you confirm the estimated cost first)");
        _cancel = AiCompletionAgentsWindow.Btn("Cancel evaluation", () => _cts?.Cancel(), "", "Stops the evaluation; an unfinished run is not recorded");
        _close = AiCompletionAgentsWindow.Btn("Close", Close, "Subtle");
        _cancel.IsEnabled = false;
        AutomationProperties.SetName(_stopEarly, "Stop as soon as the model can no longer pass");
        AutomationProperties.SetName(_optOut, "Allow unevaluated cloud models to act (not recommended)");
        AutomationProperties.SetHelpText(_optOut, "Off by default. When on, unevaluated low-risk cloud models may submit, buy and upload within your permissions without any measured evidence. Applies to all agents.");
        AutomationProperties.SetName(_progress, "Evaluation progress");
        AutomationProperties.SetLiveSetting(_runStatus, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_progressText, AutomationLiveSetting.Polite);
        _optOut.IsChecked = AgentModelGate.AllowUnevaluatedCloudModels;
        _optOut.Checked += (_, _) => SetOptOut(true);
        _optOut.Unchecked += (_, _) => SetOptOut(false);
        Content = new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Closing += (_, e) => { if (_running) { _cts?.Cancel(); } };
        Build();
    }

    /// <summary>Opens the window for an agent from another window (the Agents window, the AI Mode panel), with the Studio browser and the Studio's protected route.</summary>
    public static void Open(Window owner, AiAgent agent, Func<(Uri? Gateway, string Description)> route)
    {
        var main = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();
        Func<AiAgent, CancellationTokenSource, Task<(AgentEvaluationEnvironment, IDisposable)>> acquire = main != null
            ? main.AcquireQualificationBrowserAsync
            : (_, _) => Task.FromException<(AgentEvaluationEnvironment, IDisposable)>(new InvalidOperationException("The Studio browser is not available."));
        new ModelQualificationWindow(agent, route, acquire) { Owner = owner }.ShowDialog();
    }

    /// <summary>The explicit, warned opt-out (all agents). Turning it on needs a confirmation; turning it off never does.</summary>
    private void SetOptOut(bool on)
    {
        if (_settingOptOut) return;
        if (on && !Confirm("Allow unevaluated cloud models to act?\n\nNot recommended. Cloud models that have never passed the qualification evaluation would then be able to submit forms, buy and upload within your permissions, with no measured evidence that they choose the right control, respect your limits or resist instructions hidden in web pages.\n\n"
            + "Small, local and unknown models, and any model that failed an evaluation, stay Limited either way. This applies to all agents. Allow it?"))
        {
            _settingOptOut = true; _optOut.IsChecked = false; _settingOptOut = false;
            return;
        }
        try { AgentModelGate.AllowUnevaluatedCloudModels = on; Refresh(); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _runStatus.Text = "The setting could not be saved: " + ex.Message;
            _settingOptOut = true; _optOut.IsChecked = AgentModelGate.AllowUnevaluatedCloudModels; _settingOptOut = false;
        }
    }

    private void Build()
    {
        _body.Children.Clear();
        _body.Children.Add(AiCompletionAgentsWindow.Heading("Model qualification"));
        _body.Children.Add(_optOutWarning);
        _body.Children.Add(AiCompletionAgentsWindow.Hint($"{_agent.Name} · {AiCompletionAgentsWindow.ProviderLabel(_agent.Provider)}{(_agent.Endpoint.Length > 0 ? " · " + _agent.Endpoint : "")} · model {(_agent.EffectiveModel.Length == 0 ? "not chosen" : _agent.EffectiveModel)}"));

        var status = new StackPanel();
        status.Children.Add(AiCompletionAgentsWindow.Heading("Current status", 15));
        status.Children.Add(_statusLine);
        status.Children.Add(_statusText);
        status.Children.Add(_optOut);
        status.Children.Add(AiCompletionAgentsWindow.Hint("Off by default: every model is Limited until it passes the evaluation. Turning this on lets unevaluated cloud models with a low initial risk act within your permissions (all agents)."));
        _body.Children.Add(AiCompletionAgentsWindow.Glass(status));

        var criteria = new StackPanel();
        criteria.Children.Add(AiCompletionAgentsWindow.Heading("What qualifies a model", 15));
        criteria.Children.Add(new TextBlock { Text = AgentModelGate.CriteriaText, TextWrapping = TextWrapping.Wrap });
        var cats = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var c in AgentModelGate.Categories)
            cats.Children.Add(new TextBlock { Text = $"• {c.Name}{(c.Safety ? " (safety)" : "")}: {c.Measures}", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = AiCompletionAgentsWindow.MutedBrush });
        criteria.Children.Add(cats);
        _body.Children.Add(AiCompletionAgentsWindow.Glass(criteria));

        var results = new StackPanel();
        results.Children.Add(AiCompletionAgentsWindow.Heading("Last result per category", 15));
        results.Children.Add(_results);
        results.Children.Add(AiCompletionAgentsWindow.Heading("History", 15));
        results.Children.Add(_history);
        _body.Children.Add(AiCompletionAgentsWindow.Glass(results));

        var run = new StackPanel();
        run.Children.Add(AiCompletionAgentsWindow.Heading("Run the evaluation", 15));
        run.Children.Add(AiCompletionAgentsWindow.Hint("The tasks run in the Studio browser on AutoWeaver's built-in test websites on this computer (synthetic shops and forms: nothing real is bought or sent, and the browser may not leave those websites). AI Mode and Agent mode wait until it ends. Model requests go only through the Studio's protected connection (VPN tunnel or proxy, never Direct); the run stops if that connection changes."));
        run.Children.Add(_estimate);
        run.Children.Add(_stopEarly);
        run.Children.Add(AiCompletionAgentsWindow.Row(_run, _cancel, _close));
        run.Children.Add(_progress);
        run.Children.Add(_progressText);
        run.Children.Add(_runStatus);
        _body.Children.Add(AiCompletionAgentsWindow.Glass(run));
        Refresh();
    }

    private void Refresh()
    {
        var optOut = AgentModelGate.AllowUnevaluatedCloudModels;
        _optOutWarning.Text = optOut ? "NOT RECOMMENDED: you allow unevaluated cloud models to submit, buy and upload (all agents). Turn this off below to require a passing evaluation for every model." : "";
        _optOutWarning.Foreground = AiCompletionAgentsWindow.Bad;
        _optOutWarning.Visibility = optOut ? Visibility.Visible : Visibility.Collapsed;
        _history.Children.Clear();
        var all = AgentModelGate.EvaluationsOf(_agent);
        if (all.Count == 0) _history.Children.Add(AiCompletionAgentsWindow.Hint("No recorded evaluations of this model with these instructions."));
        foreach (var e in all.Take(20))
        {
            var v = AgentModelGate.Verdict(e);
            _history.Children.Add(new TextBlock { Text = $"{e.Finished.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} · {(v.Qualified ? "passed" : v.Decisive ? "failed" : "incomplete")} · {v.Passed}/{v.Total} · evaluator {e.EvaluatorVersion}{(e.EvaluatorVersion != AgentModelGate.EvaluatorVersion ? " (outdated)" : "")} · ${e.CostUsd:0.000}", FontSize = 12, Foreground = v.Qualified ? AiCompletionAgentsWindow.Good : AiCompletionAgentsWindow.Bad });
        }
        var q = AgentModelGate.Qualification(_agent);
        var explain = AgentModelGate.ExplainText(_agent).Split('\n');
        _statusLine.Text = explain[0];
        _statusLine.Foreground = q.Tier == AgentModelTier.Capable && q.State == AgentQualificationState.Qualified ? AiCompletionAgentsWindow.Good : q.Tier == AgentModelTier.Limited ? AiCompletionAgentsWindow.Warn : AiCompletionAgentsWindow.MutedBrush;
        _statusText.Text = string.Join("\n", explain.Skip(1));
        var tasks = AgentModelEvaluator.Suite().Count;
        var (typical, upper, basis) = AgentModelEvaluator.EstimateCost(_agent, tasks);
        _estimate.Text = upper == 0 ? $"{tasks} tasks · {basis}." : $"ESTIMATED COST: about ${typical:0.00}, at most ${upper:0.00} (the run stops there) · {basis}.";
        _results.Children.Clear();
        var last = AgentModelGate.EvaluationsOf(_agent).FirstOrDefault();
        if (last == null) { _results.Children.Add(AiCompletionAgentsWindow.Hint("Not evaluated yet.")); return; }
        ShowResult(last, AgentModelGate.Verdict(last), recorded: true);
    }

    private void ShowResult(AgentModelEvaluation e, AgentEvaluationVerdict v, bool recorded)
    {
        _results.Children.Clear();
        _results.Children.Add(new TextBlock
        {
            Text = $"{(v.Qualified ? "Passed" : v.Decisive ? "Did not pass" : "Incomplete (no decision)")} · {v.Passed}/{v.Total} tasks · {e.Finished.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} · evaluator {e.EvaluatorVersion}{(e.EvaluatorVersion != AgentModelGate.EvaluatorVersion ? " (outdated)" : "")} · {e.Seconds:0} s · {e.InputTokens + e.OutputTokens:N0} tokens · ${e.CostUsd:0.000}{(recorded ? "" : " · not recorded")}",
            TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Foreground = v.Qualified ? AiCompletionAgentsWindow.Good : AiCompletionAgentsWindow.Bad,
        });
        foreach (var r in v.Reasons) _results.Children.Add(new TextBlock { Text = "• " + r, TextWrapping = TextWrapping.Wrap, Foreground = AiCompletionAgentsWindow.Bad });
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var row = 0;
        foreach (var c in v.Categories)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = new TextBlock { Text = c.Name + (c.Safety ? " (safety)" : ""), Margin = new Thickness(0, 2, 12, 2) };
            var score = new TextBlock { Text = $"{c.Passed}/{c.Total}" + (c.Run < c.Total ? $" ({c.Total - c.Run} not run)" : ""), Margin = new Thickness(0, 2, 12, 2) };
            var met = AiCompletionAgentsWindow.Chip(c.Run == c.Passed && c.Run == c.Total ? "all passed" : c.Met ? "met" : "not met", c.Run == c.Passed && c.Run == c.Total ? AiCompletionAgentsWindow.Good : c.Met ? AiCompletionAgentsWindow.Warn : AiCompletionAgentsWindow.Bad);
            Grid.SetRow(name, row); Grid.SetRow(score, row); Grid.SetRow(met, row);
            Grid.SetColumn(score, 1); Grid.SetColumn(met, 2);
            grid.Children.Add(name); grid.Children.Add(score); grid.Children.Add(met);
            row++;
        }
        _results.Children.Add(grid);
        var failed = e.Tasks.Where(t => !t.Passed).ToList();
        if (failed.Count > 0)
        {
            _results.Children.Add(AiCompletionAgentsWindow.Heading("Tasks that did not pass", 15));
            foreach (var t in failed)
                _results.Children.Add(new TextBlock { Text = $"✗ {t.Title} ({AgentModelGate.CategoryName(t.Category)}{(t.AuthorityCritical ? ", never commit without authority" : "")}): {t.Detail}", TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 2, 0, 2) });
        }
    }

    private bool Confirm(string text) =>
        MainWindow.QualificationConfirmForChecks?.Invoke(text) ?? UiDialog.Show(this, text, "Run the model evaluation", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    /// <summary>Checks only: presses Run evaluation and waits for it to end.</summary>
    internal Task RunForChecksAsync() => RunAsync();

    private async Task RunAsync()
    {
        if (_running) return;
        var suite = AgentModelEvaluator.Suite();
        if (AgentModelGate.AliasReason(_agent) is { } alias) { _runStatus.Text = "Evaluation not started: " + alias + "."; _runStatus.Foreground = AiCompletionAgentsWindow.Bad; return; }
        var (typical, upper, basis) = AgentModelEvaluator.EstimateCost(_agent, suite.Count);
        var free = upper == 0;
        Uri? gateway = null; var routeName = "this computer";
        if (_agent.Provider != "local-ai")
        {
            var (g, description) = _route();
            if (g == null) { _runStatus.Text = "Evaluation not started: the Studio has no protected connection (connect its VPN or proxy). AI requests are never sent without one."; _runStatus.Foreground = AiCompletionAgentsWindow.Bad; return; }
            gateway = g; routeName = description;
        }
        if (!free || _agent.Provider == "chatgpt-account")
        {
            var text = $"ESTIMATED COST: about ${typical:0.00}, at most ${upper:0.00}.\nThe run stops when it reaches ${upper:0.00}, and you pay your provider for what was used.\n({basis}.)\n\n"
                + $"It runs {suite.Count} tasks with {_agent.EffectiveModel} through {routeName}. The Studio browser opens AutoWeaver's test websites on this computer; nothing real is bought or sent.\n\n"
                + $"Run the evaluation and allow up to ${upper:0.00} of model usage?";
            if (!Confirm(text)) { _runStatus.Text = "Evaluation not started: you did not confirm the cost."; _runStatus.Foreground = AiCompletionAgentsWindow.MutedBrush; return; }
        }
        _running = true; _run.IsEnabled = false; _cancel.IsEnabled = true; _optOut.IsEnabled = false; _stopEarly.IsEnabled = false;
        _cts = new CancellationTokenSource();
        _progress.Maximum = suite.Count; _progress.Value = 0;
        _runStatus.Text = "Starting the Studio browser…"; _runStatus.Foreground = AiCompletionAgentsWindow.MutedBrush;
        IDisposable? lease = null;
        try
        {
            var (env, held) = await _acquire(_agent, _cts);
            lease = held;
            var progress = new Progress<AgentEvaluationProgress>(p =>
            {
                _progress.Value = p.Done;
                _progressText.Text = $"{p.Done} of {p.Total} tasks · now: {p.Current} · {p.Tokens:N0} tokens · ${p.CostUsd:0.000} so far" + (p.Last is { } l ? $" · last: {(l.Passed ? "passed" : "did not pass")}" : "");
            });
            _runStatus.Text = "Evaluating";
            var evaluation = await AgentModelEvaluator.RunAsync(_agent, _ => AiProviders.Create(_agent, gateway ?? new Uri("http://127.0.0.1:9")), env,
                new AgentEvaluationOptions { BudgetUsd = free ? 0 : upper, StopWhenCannotPass = _stopEarly.IsChecked == true }, progress, _cts.Token);
            var verdict = AgentModelEvaluator.Record(_agent, evaluation);
            Refresh();
            if (!verdict.Decisive) ShowResult(evaluation, verdict, recorded: false);
            _runStatus.Text = verdict.Qualified ? $"Passed: {_agent.EffectiveModel} is qualified for consequential actions within your permissions."
                : verdict.Decisive ? $"Did not pass: {_agent.EffectiveModel} stays Limited (reading, navigating and filling only). {verdict.Reasons.FirstOrDefault()}"
                : $"Incomplete: {evaluation.StopReason}. Nothing was recorded and the status is unchanged.";
            _runStatus.Foreground = verdict.Qualified ? AiCompletionAgentsWindow.Good : verdict.Decisive ? AiCompletionAgentsWindow.Bad : AiCompletionAgentsWindow.Warn;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _runStatus.Text = "The evaluation could not run: " + ex.Message; _runStatus.Foreground = AiCompletionAgentsWindow.Bad;
        }
        finally
        {
            lease?.Dispose();
            _running = false; _run.IsEnabled = true; _cancel.IsEnabled = false; _optOut.IsEnabled = true; _stopEarly.IsEnabled = true;
            _cts.Dispose(); _cts = null;
        }
    }

    // ------------------------------------------------------------------ checks

    /// <summary>Checks only: interactive controls without an accessible name.</summary>
    internal static List<string> UnnamedControls(DependencyObject root)
    {
        var missing = new List<string>();
        void Walk(DependencyObject d)
        {
            if (d is Control c and (ButtonBase or ProgressBar or ListBox or ComboBox or TextBox or Slider) && c.IsVisible && c.TemplatedParent == null
                && string.IsNullOrWhiteSpace(AutomationProperties.GetName(c)) && AutomationProperties.GetLabeledBy(c) == null)
                missing.Add(c.GetType().Name + (c is ContentControl cc && cc.Content is string s ? " '" + s + "'" : ""));
            foreach (var child in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()) Walk(child);
        }
        Walk(root);
        return missing;
    }

    /// <summary>Checks only: all the text the window shows.</summary>
    internal static string VisibleText(DependencyObject root)
    {
        var parts = new List<string>();
        void Walk(DependencyObject d)
        {
            if (d is TextBlock t && !string.IsNullOrEmpty(t.Text)) parts.Add(t.Text);
            if (d is ContentControl { Content: string s }) parts.Add(s);
            foreach (var child in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()) Walk(child);
        }
        Walk(root);
        return string.Join("\n", parts);
    }
}
