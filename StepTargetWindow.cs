using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

public sealed class StepTargetWindow : Window
{
    public bool ApplyQuestionToRelated { get; private set; }
    public StepTargetWindow(WorkflowStep step, Func<Task<(string Url, Services.Navigation.PageIdentity Identity)?>>? openPage = null, int relatedQuestions = 0)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "Target context & outcome"; Width = 660; Height = 780; MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Margin = new Thickness(24) };
        body.Children.Add(new TextBlock { Text = "Find the right target. Verify the result.", FontSize = 21, TextWrapping = TextWrapping.Wrap });
        var question = new QuestionEditor(step);
        body.Children.Add(question);
        var related = new CheckBox { Content = $"Also apply this question rule to {relatedQuestions} related step(s)", Margin = new Thickness(0, 12, 0, 0),
            Visibility = relatedQuestions > 0 ? Visibility.Visible : Visibility.Collapsed,
            ToolTip = "Updates other answers/actions with the same recorded question, page and frame. Their target selectors and answers stay unchanged." };
        body.Children.Add(related);
        TextBox Field(string label, string value, bool multi = false, Panel? into = null)
        {
            var target = into ?? body;
            target.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 14, 0, 5) });
            var input = new TextBox { Text = value, AcceptsReturn = multi, Height = multi ? 75 : double.NaN, VerticalScrollBarVisibility = multi ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled };
            AutomationProperties.SetName(input, label);
            target.Children.Add(input); return input;
        }
        var page = Field("Page alias · main, or a name created by newTab / expectPopup", step.Context.Page);
        var frames = Field("Frame chain · one iframe selector per line, outermost first", string.Join("\n", step.Context.Frames), true);
        var alternatives = Field("Fallback targets (one selector per line)", string.Join("\n", step.Candidates), true);
        body.Children.Add(new TextBlock { Text = "Fallbacks are used only when the earlier target is absent. An ambiguous or covered target is never forced. Frame and named-page actions use background execution.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 9, 0, 0) });
        body.Children.Add(new TextBlock { Text = "Required result after this action", Margin = new Thickness(0, 16, 0, 5) });
        var kinds = new ComboBox { ItemsSource = new[] { "none", "visible", "hidden", "text", "value", "checked", "unchecked", "url", "response" }, SelectedItem = step.Outcome?.Kind ?? "none" };
        AutomationProperties.SetName(kinds, "Required result after this action");
        body.Children.Add(kinds);
        var elementFields = new StackPanel(); body.Children.Add(elementFields);
        var selector = Field("Result selector (empty uses the action target)", step.Outcome?.Selector ?? "", into: elementFields);
        var expected = Field("Expected text, value or URL part · {{input}} uses this step's input", step.Outcome?.Expected ?? "", into: elementFields);
        // Network & Console Intelligence: the response the page must receive after this action.
        var networkFields = new StackPanel(); body.Children.Add(networkFields);
        var current = step.Outcome?.Network ?? new NetworkExpectation();
        networkFields.Children.Add(new TextBlock { Text = "The action must be followed by this response. A successful status alone is not treated as success when the response itself reports an error.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0), Opacity = .8 });
        var url = Field("Request address contains · e.g. /api/orders, or a pattern such as */orders/*/submit", current.UrlContains, into: networkFields);
        networkFields.Children.Add(new TextBlock { Text = "Method", Margin = new Thickness(0, 14, 0, 5) });
        var method = new ComboBox { ItemsSource = new[] { "Any", "GET", "POST", "PUT", "PATCH", "DELETE" }, SelectedItem = current.Method.Length == 0 ? "Any" : current.Method.ToUpperInvariant() };
        AutomationProperties.SetName(method, "Method");
        networkFields.Children.Add(method);
        var statuses = Field("Accepted status · 2xx (default), 200, 200-299, 200,201 or any", current.Status, into: networkFields);
        var jsonPath = Field("Value to check in the JSON response (optional) · e.g. data.order.state", current.JsonPath, into: networkFields);
        var jsonExpected = Field("Expected value (empty: the value only has to exist)", current.JsonExpected, into: networkFields);
        var rejectErrors = new CheckBox { Content = "Fail when a successful response reports an error (GraphQL errors, \"success\": false)", IsChecked = current.RejectApplicationErrors, Margin = new Thickness(0, 12, 0, 0) };
        networkFields.Children.Add(rejectErrors);
        void ShowFields()
        {
            var kind = kinds.SelectedItem as string;
            networkFields.Visibility = kind == "response" ? Visibility.Visible : Visibility.Collapsed;
            elementFields.Visibility = kind is "response" or "none" ? Visibility.Collapsed : Visibility.Visible;
        }
        kinds.SelectionChanged += (_, _) => ShowFields();
        ShowFields();
        var timeout = Field("Result timeout (ms)", (step.Outcome?.TimeoutMs ?? 10000).ToString());
        body.Children.Add(new TextBlock { Text = "A missing or unverified result fails the step. The action is not repeated automatically. Fill/check/select actions also verify their resulting state.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });

        // Repeat safety: whether a failed run may be started again automatically after this step has acted.
        body.Children.Add(new TextBlock { Text = "If the run fails after this step", FontSize = 16, Margin = new Thickness(0, 22, 0, 4) });
        body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = .8, Text = "Scheduled runs are retried from the start when they fail. A retry could repeat this step: a second order, payment or deletion. Automatic: AutoWeaver does not retry once it has seen this step send an order-like request (POST, PUT, PATCH or DELETE; sign-in and analytics requests do not count)." });
        var repeatOptions = new[] { ((string?)null, "Automatic (recommended)"), (Services.ActionSafety.Never, "Never repeat automatically (payment, order, submission, deletion)"), (Services.ActionSafety.Safe, "Safe to repeat (searching, filtering, signing in)") };
        var repeat = new ComboBox { ItemsSource = repeatOptions.Select(o => o.Item2).ToList(), SelectedIndex = Math.Max(0, Array.FindIndex(repeatOptions, o => o.Item1 == step.Repeat)) };
        AutomationProperties.SetName(repeat, "If the run fails after this step");
        body.Children.Add(repeat);

        // Dynamic navigation (page-change steps): how a later visit with a different address is judged.
        var isCheckpoint = step is { Kind: "navigate", Value: "checkpoint" };
        TextBox? heading = null, pageTitle = null;
        var partChoices = new List<(string Name, ComboBox Choice)>();
        if (isCheckpoint)
        {
            var intent = step.Intent ?? new NavigationIntent();
            body.Children.Add(new TextBlock { Text = "When the address changes", FontSize = 16, Margin = new Thickness(0, 22, 0, 4) });
            body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = .8, Text = "Websites often change record numbers and session values in their addresses. AutoWeaver follows the page's current link and then checks that it reached the same page: the heading (or title) below must match. A page that shows something else stops the run before any action." });
            heading = Field("Expected page heading", intent.Heading);
            pageTitle = Field("Expected page title (used when there is no heading)", intent.Title);
            var recorded = Uri.TryCreate(step.Url, UriKind.Absolute, out var u) ? u : null;
            var names = new List<(string Key, string Label)>();
            if (recorded != null)
            {
                var segments = recorded.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                for (var k = 0; k < segments.Length; k++) if (segments[k].Any(char.IsDigit)) names.Add(($"path:{k + 1}", $"Path part '{Services.Observation.Redaction.Text(segments[k], 40)}'"));
                foreach (var pair in recorded.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var name = Uri.UnescapeDataString(pair.Split('=')[0]);
                    if (!names.Any(n => n.Key == name)) names.Add((name, $"Address value '{name}'"));
                }
            }
            foreach (var r in intent.Parts) if (!names.Any(n => n.Key == r.Name)) names.Add((r.Name, $"Address value '{r.Name}'"));
            var options = new[] { ("auto", "Decide from the page (default)"), ("mustMatch", "Must stay the same (a record or account)"), ("mayVary", "May change (session or tracking value)"), ("ask", "Stop and ask before continuing") };
            foreach (var (key, label) in names)
            {
                body.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 12, 0, 5) });
                var currentRule = intent.Parts.FirstOrDefault(r => r.Name == key)?.Rule ?? "auto";
                var choice = new ComboBox { ItemsSource = options.Select(o => o.Item2).ToList(), SelectedIndex = Math.Max(0, Array.FindIndex(options, o => o.Item1 == currentRule)) };
                AutomationProperties.SetName(choice, label);
                body.Children.Add(choice);
                partChoices.Add((key, choice));
            }
            if (openPage != null)
            {
                var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
                var useOpen = new Button { Content = "Use the open page", Margin = new Thickness(0, 0, 8, 0), ToolTip = "Fill the heading and title from the page open in the Studio" };
                var test = new Button { Content = "Test against the open page", ToolTip = "Shows whether the page open in the Studio would count as this destination" };
                tools.Children.Add(useOpen); tools.Children.Add(test);
                body.Children.Add(tools);
                var verdict = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
                body.Children.Add(verdict);
                useOpen.Click += async (_, _) =>
                {
                    var open = await openPage();
                    if (open == null) { verdict.Text = "No page is open in the Studio. Open the destination page first (nothing is started for this)."; return; }
                    heading.Text = open.Value.Identity.Heading; pageTitle.Text = open.Value.Identity.Title;
                    verdict.Text = "Filled from the open page.";
                };
                test.Click += async (_, _) =>
                {
                    var open = await openPage();
                    if (open == null || recorded == null) { verdict.Text = "No page is open in the Studio. Open a page to test against (nothing is started for this)."; return; }
                    var match = Services.Navigation.NavigationMatcher.Evaluate(recorded, new Uri(open.Value.Url), BuildIntent(), open.Value.Identity);
                    verdict.Text = match.Verdict switch
                    {
                        Services.Navigation.NavigationVerdict.Exact or Services.Navigation.NavigationVerdict.Equivalent => "✓ Would continue: ",
                        Services.Navigation.NavigationVerdict.Different => "✕ Would stop: ",
                        _ => "? Would wait, then stop if still unclear: "
                    } + match.Explanation;
                };
            }
        }
        NavigationIntent BuildIntent() => new()
        {
            Heading = heading?.Text.Trim() ?? "", Title = pageTitle?.Text.Trim() ?? "", LinkText = step.Intent?.LinkText ?? "",
            Provenance = step.Intent == null ? "user" : step.Intent.Provenance,
            Parts = partChoices.Where(p => p.Choice.SelectedIndex > 0).Select(p => new UrlPartRule { Name = p.Name, Rule = new[] { "auto", "mustMatch", "mayVary", "ask" }[p.Choice.SelectedIndex] }).ToList()
        };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) }; body.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 12, 24, 20) };
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) });
        var save = new Button { Content = "Apply", IsDefault = true }; save.SetResourceReference(StyleProperty, "Primary"); buttons.Children.Add(save);
        save.Click += (_, _) =>
        {
            try
            {
                var clone = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(step))!;
                clone.Context = new() { Page = page.Text.Trim(), Frames = Lines(frames.Text) };
                clone.Candidates = Lines(alternatives.Text);
                clone.Question = question.Read();
                var kind = (string)kinds.SelectedItem;
                clone.Outcome = kind == "none" ? null : new StepOutcome
                {
                    Kind = kind, Selector = kind == "response" ? "" : selector.Text.Trim(), Expected = kind == "response" ? "" : expected.Text, TimeoutMs = int.Parse(timeout.Text),
                    Network = kind != "response" ? null : new NetworkExpectation
                    {
                        UrlContains = url.Text.Trim(), Method = method.SelectedItem as string is "Any" or null ? "" : (string)method.SelectedItem,
                        Status = statuses.Text.Trim().Length == 0 ? "2xx" : statuses.Text.Trim(), JsonPath = jsonPath.Text.Trim(), JsonExpected = jsonExpected.Text,
                        RejectApplicationErrors = rejectErrors.IsChecked == true
                    }
                };
                // Only this step's target and outcome are checked here; its group and nest belong to the workflow.
                clone.GroupId = ""; clone.NestId = "";
                WorkflowStore.Validate(new Workflow { Steps = new() { clone } });
                if (isCheckpoint)
                {
                    var built = BuildIntent();
                    var changed = built.Heading != (step.Intent?.Heading ?? "") || built.Title != (step.Intent?.Title ?? "") || built.Parts.Count != (step.Intent?.Parts.Count ?? 0)
                        || built.Parts.Any(p => step.Intent?.Parts.FirstOrDefault(r => r.Name == p.Name)?.Rule != p.Rule);
                    if (changed) built.Provenance = "user";
                    step.Intent = built.Heading.Length == 0 && built.Title.Length == 0 && built.Parts.Count == 0 ? null : built;
                }
                step.Context = clone.Context; step.Candidates = clone.Candidates; step.Outcome = clone.Outcome;
                step.Question = clone.Question;
                ApplyQuestionToRelated = related.IsChecked == true;
                step.Repeat = repeatOptions[Math.Max(0, repeat.SelectedIndex)].Item1; step.Refresh();
                DialogResult = true;
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        var layout = new DockPanel(); DockPanel.SetDock(buttons, Dock.Bottom); layout.Children.Add(buttons);
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }); Content = layout;
    }
    private static List<string> Lines(string value) => value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
