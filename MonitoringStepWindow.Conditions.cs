using System.Text.RegularExpressions;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// The plain-language Condition editor. Each check reads like a sentence: "[what to check] [comparison] [value]".
/// The things that can be checked are listed by name from the earlier steps of this workflow (no {{variables}} to
/// remember), comparisons are filtered to the ones that make sense for that kind of value, and a live summary says
/// what will happen in words, naming the steps it goes to. Rarely used options (NOT, value type, missing values,
/// nested groups, loop limit) sit behind "More options". The saved format is unchanged, so both engines run it exactly
/// as before.
/// </summary>
public sealed partial class MonitoringStepWindow
{
    private TextBlock? _summary;
    private List<ConditionSource> _sources = new();

    /// <summary>Something a check can look at. Key is a variable name, or "element" for an element on the page.</summary>
    internal sealed record ConditionSource(string Key, string Label, string Type, string Group);

    private static readonly string[] NumberOps = ["gt", "lt", "ge", "le", "eq", "ne", "between", "increasedBy", "decreasedBy", "percentChangeGreater", "empty", "notEmpty"];
    private static readonly string[] TextOps = ["equals", "notEquals", "contains", "notContains", "startsWith", "endsWith", "empty", "notEmpty", "matches", "gt", "lt", "ge", "le", "between"];
    private static readonly string[] DateOps = ["before", "after", "betweenDates", "isToday", "withinLast", "olderThan", "empty", "notEmpty"];
    internal static readonly IReadOnlyDictionary<string, string[]> OpsByType = new Dictionary<string, string[]>
    {
        ["element"] = ["exists", "notExists", "visible", "hidden", "enabled", "disabled", "selected", "notSelected"],
        ["bool"] = ["isTrue", "isFalse"],
        ["number"] = NumberOps,
        ["price"] = NumberOps,
        ["text"] = TextOps,
        ["date"] = DateOps,
        ["file"] = ["fileExists", "fileSizeGreater", "empty", "notEmpty"],
        ["any"] = TextOps.Concat(NumberOps).Concat(DateOps).Concat(["isTrue", "isFalse", "fileExists", "fileSizeGreater"]).Distinct().ToArray(),
    };

    /// <summary>Comparison names in everyday words (the engines' trace keeps the exact symbols).</summary>
    internal static string FriendlyOperator(string op) => op switch
    {
        "equals" => "is", "notEquals" => "is not", "contains" => "contains", "notContains" => "does not contain", "startsWith" => "starts with", "endsWith" => "ends with",
        "matches" => "matches the pattern (regular expression)", "empty" => "is empty", "notEmpty" => "has a value",
        "eq" => "is equal to", "ne" => "is not equal to", "gt" => "is more than", "lt" => "is less than", "ge" => "is at least", "le" => "is at most", "between" => "is between",
        "increasedBy" => "went up by at least", "decreasedBy" => "went down by at least", "percentChangeGreater" => "changed by more than (%)",
        "exists" => "is on the page", "notExists" => "is not on the page", "visible" => "can be seen", "hidden" => "is hidden", "enabled" => "can be used",
        "disabled" => "is greyed out", "selected" => "is ticked / selected", "notSelected" => "is not ticked / selected",
        "before" => "is before", "after" => "is after", "betweenDates" => "is between the dates", "isToday" => "is today", "withinLast" => "is within the last", "olderThan" => "is older than",
        "isTrue" => "is true", "isFalse" => "is false", "fileExists" => "exists on this computer", "fileSizeGreater" => "is larger than (bytes)",
        _ => op
    };

    private static string ValueHint(string op, string type) => op switch
    {
        "withinLast" or "olderThan" => "e.g. 7d, 12h, 30m",
        "before" or "after" or "betweenDates" => "e.g. 2026-12-31",
        "matches" => "e.g. ^Out of stock",
        "percentChangeGreater" => "percent, e.g. 10",
        "fileSizeGreater" => "bytes",
        _ when type == "price" => "e.g. 89.99",
        _ => "",
    };

    private static string? KeyOf(string template)
    {
        var m = Regex.Match(template ?? "", @"^\s*\{\{\s*([^{}]+?)\s*\}\}\s*$");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>What a check can look at, nearest earlier step first, then this run, then the Variables tab.</summary>
    internal List<ConditionSource> ConditionSources()
    {
        var list = new List<ConditionSource> { new("element", "An element on the page", "element", "The page") };
        void Add(string key, string label, string type, string group) { if (WorkflowVariables.IsValidName(key) && list.All(s => s.Key != key)) list.Add(new(key, label, type, group)); }
        var index = _workflow.Steps.IndexOf(_original);
        if (index < 0) index = _workflow.Steps.Count;
        for (var i = index - 1; i >= 0; i--)
        {
            var s = _workflow.Steps[i];
            var from = $"From step {i + 1} · {s.Label}";
            switch (s.Kind)
            {
                case "changeDetect":
                    var type = s.Change?.Detect is "price" ? "price" : s.Change?.Detect is "number" ? "number" : "text";
                    Add("change.detected", "A change was found", "bool", from);
                    Add("change.currentValue", "The value now", type, from);
                    Add("change.previousValue", "The value before", type, from);
                    if (type != "text") { Add("change.difference", "How much it changed (now minus before)", "number", from); Add("change.percentChange", "How much it changed (%)", "number", from); }
                    Add("change.changeType", "The kind of change (increased, decreased, appeared…)", "text", from);
                    Add("change.baselineValue", "The original baseline value", type, from);
                    Add("change.firstRun", "This is the first run (nothing to compare yet)", "bool", from);
                    break;
                case "downloadFile":
                    Add("download.completed", "The file was downloaded", "bool", from);
                    Add("download.fileName", "The downloaded file's name", "text", from);
                    Add("download.filePath", "The downloaded file", "file", from);
                    Add("download.size", "The downloaded file's size (bytes)", "number", from);
                    if (s.Download?.Upload != null) Add("download.uploaded", "The file was uploaded", "bool", from);
                    break;
                case "apiRequest":
                    var prefix = string.IsNullOrWhiteSpace(s.Api?.ResultVariable) ? "api" : s.Api!.ResultVariable;
                    Add(prefix + ".succeeded", "The API call succeeded", "bool", from);
                    Add(prefix + ".statusCode", "The API's status code", "number", from);
                    Add(prefix + ".body", "The API's response", "text", from);
                    break;
                case "dataFetch":
                    foreach (var f in s.Fetch?.Fields ?? []) Add("fetch.fields." + f.Name, $"The captured field '{f.Name}'", "any", from);
                    Add("fetch.text", "The captured text", "text", from);
                    if (s.Fetch?.Upload != null) Add("fetch.uploaded", "The capture was uploaded", "bool", from);
                    break;
                case "extract":
                    Add(s.Value, $"The text read into '{s.Value}'", "any", from);
                    break;
                case "aiAgent" when s.Ai != null:
                    var ai = s.Ai.ResultVariable;
                    Add(ai + ".succeeded", "The AI step succeeded", "bool", from);
                    switch (s.Ai.Task)
                    {
                        case "classify": Add(ai + ".classification", "The AI's category", "text", from); break;
                        case "decide": Add(ai + ".decision", "The AI's decision (yes = true)", "bool", from); break;
                        case "json": Add(ai + ".json", "The AI's JSON result", "text", from); break;
                        case "image": Add(ai + ".imagePath", "The generated image", "file", from); break;
                        default: Add(ai + ".text", "The AI's text", "text", from); break;
                    }
                    break;
            }
            foreach (var name in WorkflowLogic.DefinedVariables(s)) Add(name, $"The saved value '{name}'", "any", from);
        }
        Add("last.succeeded", "The previous step succeeded", "bool", "This run");
        Add("last.error", "The previous step's error message", "text", "This run");
        Add("page.url", "The page address", "text", "This run");
        Add("now", "The current date and time", "date", "This run");
        Add("run.iteration", "The repetition number", "number", "This run");
        foreach (var name in _host.SessionVariables.Keys) Add(name, $"The variable '{name}'", "any", "Variables tab");
        return list;
    }

    private ConditionSource? SourceOf(ConditionNode rule)
    {
        if (ConditionEvaluator.ElementOperators.Contains(rule.Operator)) return _sources[0];
        var key = KeyOf(rule.Left);
        return key == null ? null : _sources.FirstOrDefault(s => s.Key == key);
    }

    // ================================================================ editor

    private void BuildCondition()
    {
        var c = _step.Condition!;
        _sources = ConditionSources();
        var panel = Section("Condition", "Checks are tried from the top. The first one that is true decides what happens next; if none is true, the \"Otherwise\" choice at the bottom is used.");

        // Live summary: the whole condition in words, naming the steps it leads to.
        var summaryBox = new Border { Padding = new Thickness(12, 10, 12, 10), CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 4, 0, 6), BorderThickness = new Thickness(1) };
        summaryBox.SetResourceReference(Border.BorderBrushProperty, "Line");
        summaryBox.SetResourceReference(Border.BackgroundProperty, "Banner.Success");
        var summaryStack = new StackPanel();
        summaryStack.Children.Add(new TextBlock { Text = "In plain words", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Muted, Margin = new Thickness(0, 0, 0, 4) });
        _summary = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        summaryStack.Children.Add(_summary);
        summaryBox.Child = summaryStack;
        panel.Children.Add(summaryBox);

        if (IsUnconfigured(c)) panel.Children.Add(QuickStarts(c));

        for (var i = 0; i < c.Branches.Count; i++)
        {
            var branch = c.Branches[i]; var index = i;
            var card = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 8, 0, 0) };
            card.SetResourceReference(Border.BorderBrushProperty, "Line");
            var stack = new StackPanel();
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            if (index > 0) { var remove = SmallButton("Remove", () => { c.Branches.RemoveAt(index); Build(); }); DockPanel.SetDock(remove, Dock.Right); top.Children.Add(remove); }
            top.Children.Add(new TextBlock { Text = index == 0 ? "If" : "Otherwise, if", FontWeight = FontWeights.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(top);
            stack.Children.Add(GroupEditor(branch.When, null, 0));
            var more = new StackPanel();
            more.Children.Add(Toggle("Reverse the whole check (it passes when the checks above are NOT true)", branch.When.Not, v => { branch.When.Not = v; RefreshSummary(); }));
            more.Children.Add(SmallButton("＋ Add a group of checks (to mix \"all\" and \"any\")", () =>
            {
                branch.When.Children.Add(new() { Type = "group", Op = branch.When.Op == "and" ? "or" : "and", Children = { new() { Type = "rule", Operator = "equals" } } });
                Build();
            }, new Thickness(0, 4, 0, 0)));
            stack.Children.Add(MoreOptions(more, branch.When.Not));
            stack.Children.Add(new TextBlock { Text = "Then", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 2) });
            stack.Children.Add(ActionEditor(branch.Then));
            card.Child = stack;
            panel.Children.Add(card);
        }
        panel.Children.Add(SmallButton("＋ Add \"Otherwise, if\"", () => { c.Branches.Add(new() { When = new() { Type = "group", Children = { new() { Type = "rule", Operator = "equals" } } } }); Build(); }, new Thickness(0, 8, 0, 0)));

        var otherwise = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 8, 0, 0) };
        otherwise.SetResourceReference(Border.BorderBrushProperty, "Line");
        var otherwiseStack = new StackPanel();
        otherwiseStack.Children.Add(new TextBlock { Text = c.Branches.Count > 1 ? "Otherwise (none of the checks above is true)" : "Otherwise (the check is not true)", FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 0, 0, 4) });
        otherwiseStack.Children.Add(ActionEditor(c.Else));
        otherwise.Child = otherwiseStack;
        panel.Children.Add(otherwise);

        var advanced = new StackPanel();
        advanced.Children.Add(Field("Loop limit: how many times per run this condition may jump back to an earlier step", Number(c.MaxIterations, v => c.MaxIterations = (int)v)));
        panel.Children.Add(MoreOptions(advanced, false));

        _body.Children.Add(panel);
        _body.Children.Add(TryItSection(c));
        RefreshSummary();
    }

    private static bool IsUnconfigured(StepCondition c) =>
        c.Branches.Count == 1 && c.Branches[0].When.Children.Count == 1 && c.Branches[0].When.Children[0] is { Type: "rule" } r
        && string.IsNullOrWhiteSpace(r.Left) && string.IsNullOrWhiteSpace(r.Selector) && string.IsNullOrWhiteSpace(r.Right);

    /// <summary>One-click starting points, offered only for things the earlier steps actually produce.</summary>
    private UIElement QuickStarts(StepCondition c)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 4, 0, 2) };
        stack.Children.Add(new TextBlock { Text = "Start from a common check:", Foreground = Muted, Margin = new Thickness(0, 0, 0, 4) });
        var wrap = new WrapPanel();
        bool Has(string key) => _sources.Any(s => s.Key == key);
        string TypeOf(string key) => _sources.FirstOrDefault(s => s.Key == key)?.Type ?? "any";
        void Quick(string text, Action<ConditionNode> apply)
        {
            wrap.Children.Add(SmallButton(text, () =>
            {
                var rule = new ConditionNode { Type = "rule" };
                apply(rule);
                c.Branches[0].When.Children.Clear(); c.Branches[0].When.Children.Add(rule);
                Build();
            }, new Thickness(0, 0, 6, 6)));
        }
        if (Has("change.detected")) Quick("A change was found", r => { r.Left = "{{change.detected}}"; r.Operator = "isTrue"; });
        if (Has("change.difference"))
        {
            var t = TypeOf("change.currentValue");
            Quick(t == "price" ? "The price went down" : "The number went down", r => { r.Left = "{{change.currentValue}}"; r.Operator = "lt"; r.Right = "{{change.previousValue}}"; r.ValueType = t; });
            Quick(t == "price" ? "The price went up" : "The number went up", r => { r.Left = "{{change.currentValue}}"; r.Operator = "gt"; r.Right = "{{change.previousValue}}"; r.ValueType = t; });
            Quick(t == "price" ? "The price is below" : "The number is below", r => { r.Left = "{{change.currentValue}}"; r.Operator = "lt"; r.ValueType = t; });
        }
        Quick("An element is on the page", r => { r.Operator = "exists"; });
        Quick("The previous step failed", r => { r.Left = "{{last.succeeded}}"; r.Operator = "isFalse"; });
        if (Has("download.completed")) Quick("The file was downloaded", r => { r.Left = "{{download.completed}}"; r.Operator = "isTrue"; });
        if (_sources.FirstOrDefault(s => s.Key.EndsWith(".succeeded") && s.Label.Contains("API")) is { } api) Quick("The API call failed", r => { r.Left = "{{" + api.Key + "}}"; r.Operator = "isFalse"; });
        Quick("The page address contains", r => { r.Left = "{{page.url}}"; r.Operator = "contains"; });
        stack.Children.Add(wrap);
        return stack;
    }

    /// <summary>A list of checks joined by "all" or "any"; nested groups are drawn indented.</summary>
    private UIElement GroupEditor(ConditionNode group, List<ConditionNode>? siblings, int depth)
    {
        var stack = new StackPanel();
        if (group.Children.Count > 1 || depth > 0)
        {
            var bar = new WrapPanel { Margin = new Thickness(0, 2, 0, 2) };
            bar.Children.Add(new TextBlock { Text = depth > 0 ? "a group where" : "when", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), Foreground = Muted });
            bar.Children.Add(Choice([("and", "all"), ("or", "any")], group.Op, v => { group.Op = v; Build(); }, 70));
            bar.Children.Add(new TextBlock { Text = "of these are true:", VerticalAlignment = VerticalAlignment.Center, Foreground = Muted });
            if (depth > 0)
            {
                bar.Children.Add(Toggle("reverse (NOT)", group.Not, v => { group.Not = v; RefreshSummary(); }));
                if (siblings != null) bar.Children.Add(SmallButton("Remove group", () => { siblings.Remove(group); Build(); }));
            }
            stack.Children.Add(bar);
        }
        foreach (var child in group.Children.ToList())
            stack.Children.Add(child.Type == "group" ? GroupEditor(child, group.Children, depth + 1) : RuleEditor(child, group.Children, group));
        stack.Children.Add(SmallButton(group.Children.Count == 0 ? "＋ Add a check" : (group.Op == "or" ? "＋ Add another check (or…)" : "＋ Add another check (and…)"),
            () => { group.Children.Add(new() { Type = "rule", Operator = "equals" }); Build(); }, new Thickness(0, 4, 0, 0)));
        if (depth == 0) return stack;
        var border = new Border { Background = UiTheme.Raised, BorderBrush = UiTheme.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(10, 4, 8, 6), Margin = new Thickness(4, 6, 0, 6), Child = stack };
        return border;
    }

    private UIElement RuleEditor(ConditionNode rule, List<ConditionNode> siblings, ConditionNode parent)
    {
        var outer = new StackPanel { Margin = new Thickness(0, 3, 0, 3) };
        var row = new WrapPanel();
        var source = SourceOf(rule);
        var isElement = source?.Key == "element";
        var custom = source == null && !string.IsNullOrWhiteSpace(rule.Left);

        // What to check
        var pick = new ComboBox { Width = 270, Margin = new Thickness(0, 1, 6, 1), MaxDropDownHeight = 420 };
        System.Windows.Automation.AutomationProperties.SetName(pick, "What to check");
        pick.Items.Add(new ComboBoxItem { Content = "Choose what to check", Tag = "" });
        foreach (var group in _sources.GroupBy(s => s.Group))
        {
            pick.Items.Add(new ComboBoxItem { Content = group.Key, IsEnabled = false, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Muted });
            foreach (var s in group) pick.Items.Add(new ComboBoxItem { Content = s.Label, Tag = s.Key, ToolTip = s.Key == "element" ? "Checks an element on the page the workflow has open" : "{{" + s.Key + "}}", Padding = new Thickness(14, 3, 6, 3) });
        }
        pick.Items.Add(new ComboBoxItem { Content = "Something else (type a value or {{variable}})", Tag = "__custom" });
        var currentTag = isElement ? "element" : source?.Key ?? (custom ? "__custom" : "");
        pick.SelectedItem = pick.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (i.Tag as string) == currentTag);
        pick.SelectionChanged += (_, _) =>
        {
            if (pick.SelectedItem is not ComboBoxItem { Tag: string tag } || tag == currentTag) return;
            var chosen = _sources.FirstOrDefault(s => s.Key == tag);
            var type = tag == "__custom" ? "any" : chosen?.Type ?? "any";
            if (tag == "element") { rule.Left = ""; if (!ConditionEvaluator.ElementOperators.Contains(rule.Operator)) rule.Operator = "exists"; }
            else
            {
                rule.Left = tag is "" or "__custom" ? "" : "{{" + tag + "}}";
                rule.Selector = "";
                rule.ValueType = type switch { "price" => "price", "number" => "number", "date" => "date", _ => "auto" };
                if (!OpsByType[type].Contains(rule.Operator)) rule.Operator = OpsByType[type][0];
            }
            if (tag == "__custom") _customRules.Add(rule);
            Build();
        };
        row.Children.Add(pick);
        if (isElement)
            row.Children.Add(PlaceholderText(rule.Selector, v => { rule.Selector = v; RefreshSummary(); }, 200, "the element (CSS selector)"));
        else if (custom || _customRules.Contains(rule))
            row.Children.Add(VariableText(rule.Left, v => { rule.Left = v; RefreshSummary(); }, 180));

        // Comparison, filtered to the kind of value
        var type = isElement ? "element" : source?.Type ?? "any";
        var ops = OpsByType[type].ToList();
        if (!ops.Contains(rule.Operator)) ops.Insert(0, rule.Operator);   // keep an older choice visible rather than silently changing it
        row.Children.Add(Choice(ops.Select(o => (o, type == "bool" && o is "isTrue" or "isFalse" ? (o == "isTrue" ? "yes" : "no") : FriendlyOperator(o))).ToArray(), rule.Operator, v =>
        {
            var wasUnary = ConditionEvaluator.IsUnary(rule.Operator); var oldOp = rule.Operator;
            rule.Operator = v;
            if (v is "increasedBy" or "decreasedBy" or "percentChangeGreater" && rule.Right2.Length == 0 && rule.Left.Contains("change.currentValue")) rule.Right2 = "{{change.previousValue}}";
            if (wasUnary != ConditionEvaluator.IsUnary(v) || oldOp is "between" or "betweenDates" or "increasedBy" or "decreasedBy" or "percentChangeGreater" || v is "between" or "betweenDates" or "increasedBy" or "decreasedBy" or "percentChangeGreater") Build();
            else RefreshSummary();
        }, type == "bool" ? 90 : 200));
        System.Windows.Automation.AutomationProperties.SetName(row.Children[^1], "Comparison");

        // Value(s)
        if (!ConditionEvaluator.IsUnary(rule.Operator))
        {
            row.Children.Add(ValueBox(rule.Right, v => { rule.Right = v; RefreshSummary(); }, ValueHint(rule.Operator, type)));
            if (rule.Operator is "between" or "betweenDates")
            {
                row.Children.Add(new TextBlock { Text = "and", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), Foreground = Muted });
                row.Children.Add(ValueBox(rule.Right2, v => { rule.Right2 = v; RefreshSummary(); }, ValueHint(rule.Operator, type)));
            }
            if (rule.Operator is "increasedBy" or "decreasedBy" or "percentChangeGreater")
            {
                row.Children.Add(new TextBlock { Text = "compared with", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0), Foreground = Muted });
                row.Children.Add(CompareWith(rule));
            }
        }

        // ⋯ and ✕
        var extras = new WrapPanel { Margin = new Thickness(18, 2, 0, 4) };
        var showExtras = rule.Not || rule.WhenMissing != "error";
        extras.Visibility = showExtras ? Visibility.Visible : Visibility.Collapsed;
        var dots = SmallButton("⋯", () => extras.Visibility = extras.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible);
        dots.ToolTip = "More options for this check";
        row.Children.Add(dots);
        if (siblings.Count > 1 || parent != _step.Condition!.Branches.FirstOrDefault()?.When)
        {
            var remove = SmallButton("✕", () => { siblings.Remove(rule); Build(); });
            remove.ToolTip = "Remove this check";
            row.Children.Add(remove);
        }
        outer.Children.Add(row);
        extras.Children.Add(Toggle("Reverse this check (NOT)", rule.Not, v => { rule.Not = v; RefreshSummary(); }));
        if (!isElement)
            extras.Children.Add(Labeled("treat the value as", Choice([("auto", "automatic"), ("text", "text"), ("number", "a number"), ("price", "a price"), ("date", "a date"), ("boolean", "true / false")], rule.ValueType, v => rule.ValueType = v, 110)));
        extras.Children.Add(Labeled(isElement ? "if the page cannot be checked" : "if there is no value", Choice([("error", "stop the run and say why"), ("false", "count the check as not true"), ("true", "count the check as true")], rule.WhenMissing, v => { rule.WhenMissing = v; RefreshSummary(); }, 210)));
        outer.Children.Add(extras);
        return outer;
    }

    /// <summary>"compared with": a named value from an earlier step (the value before, the baseline…) or a typed one.</summary>
    private UIElement CompareWith(ConditionNode rule)
    {
        var options = _sources.Where(s => s.Type is "number" or "price" or "any" && s.Key != KeyOf(rule.Left)).ToList();
        var key = KeyOf(rule.Right2);
        var typed = rule.Right2.Length > 0 && (key == null || options.All(o => o.Key != key)) || _customCompare.Contains(rule);
        var stack = new StackPanel { Orientation = Orientation.Horizontal };
        var box = new ComboBox { Width = 200, Margin = new Thickness(0, 1, 6, 1) };
        System.Windows.Automation.AutomationProperties.SetName(box, "Value to compare with");
        foreach (var o in options) box.Items.Add(new ComboBoxItem { Content = o.Label, Tag = o.Key, ToolTip = "{{" + o.Key + "}}" });
        box.Items.Add(new ComboBoxItem { Content = "A value I type", Tag = "__custom" });
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == (typed ? "__custom" : key));
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
            if (tag == "__custom") { _customCompare.Add(rule); if (KeyOf(rule.Right2) != null) rule.Right2 = ""; }
            else { _customCompare.Remove(rule); rule.Right2 = "{{" + tag + "}}"; }
            Build();
        };
        stack.Children.Add(box);
        if (typed) stack.Children.Add(ValueBox(rule.Right2, v => { rule.Right2 = v; RefreshSummary(); }, "e.g. 99.99"));
        return stack;
    }
    private readonly HashSet<ConditionNode> _customCompare = new(ReferenceEqualityComparer.Instance);

    /// <summary>Rules the user switched to "Something else" while the value is still empty (kept until the window closes).</summary>
    private readonly HashSet<ConditionNode> _customRules = new(ReferenceEqualityComparer.Instance);

    private UIElement ValueBox(string value, Action<string> set, string hint)
    {
        var panel = new DockPanel { Margin = new Thickness(0, 0, 0, 0) };
        var box = Text(value, set, 150);
        System.Windows.Automation.AutomationProperties.SetName(box, hint.Length > 0 ? "Value (" + hint + ")" : "Value");
        box.Margin = new Thickness(0, 1, 0, 1);
        if (hint.Length > 0) box.ToolTip = hint;
        var placeholder = new TextBlock { Text = hint.Length > 0 ? hint : "value", Foreground = Muted, FontSize = 11, IsHitTestVisible = false, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = value.Length == 0 ? Visibility.Visible : Visibility.Collapsed };
        box.TextChanged += (_, _) => placeholder.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var grid = new Grid(); grid.Children.Add(box); grid.Children.Add(placeholder);
        var pick = VariablePickerFor(box); pick.ToolTip = "Compare with a value from an earlier step"; DockPanel.SetDock(pick, Dock.Right);
        panel.Children.Add(pick); panel.Children.Add(grid);
        return panel;
    }

    private static UIElement PlaceholderText(string value, Action<string> set, double width, string placeholder)
    {
        var box = Text(value, set, width);
        box.Margin = new Thickness(0, 1, 6, 1);
        box.ToolTip = placeholder;
        var hint = new TextBlock { Text = placeholder, Foreground = Muted, IsHitTestVisible = false, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = value.Length == 0 ? Visibility.Visible : Visibility.Collapsed };
        box.TextChanged += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var grid = new Grid(); grid.Children.Add(box); grid.Children.Add(hint);
        return grid;
    }

    private static Expander MoreOptions(UIElement content, bool expanded)
    {
        var header = new TextBlock { Text = "More options", FontSize = 12 }; header.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return new() { Header = header, Content = content, Margin = new Thickness(0, 6, 0, 0), IsExpanded = expanded };
    }

    // ================================================================ summary in words

    private void RefreshSummary()
    {
        if (_summary == null || _step.Condition is not { } c) return;
        _summary.Inlines.Clear();
        for (var i = 0; i < c.Branches.Count; i++)
        {
            if (i > 0) _summary.Inlines.Add(new System.Windows.Documents.LineBreak());
            _summary.Inlines.Add(new System.Windows.Documents.Run(i == 0 ? "If " : "Otherwise, if ") { FontWeight = FontWeights.SemiBold });
            _summary.Inlines.Add(new System.Windows.Documents.Run(Words(c.Branches[i].When, top: true)));
            _summary.Inlines.Add(new System.Windows.Documents.Run("  →  ") { Foreground = Muted });
            _summary.Inlines.Add(new System.Windows.Documents.Run(ActionText(c.Branches[i].Then)) { FontWeight = FontWeights.SemiBold });
        }
        _summary.Inlines.Add(new System.Windows.Documents.LineBreak());
        _summary.Inlines.Add(new System.Windows.Documents.Run("Otherwise") { FontWeight = FontWeights.SemiBold });
        _summary.Inlines.Add(new System.Windows.Documents.Run("  →  ") { Foreground = Muted });
        _summary.Inlines.Add(new System.Windows.Documents.Run(ActionText(c.Else)) { FontWeight = FontWeights.SemiBold });
    }

    private string Words(ConditionNode node, bool top = false)
    {
        if (node.Type == "group")
        {
            var parts = node.Children.Select(ch => Words(ch)).ToList();
            var joined = parts.Count switch
            {
                0 => "(no checks yet)",
                1 => parts[0],
                _ => (top ? "" : "(") + string.Join(node.Op == "or" ? ", or " : ", and ", parts) + (top ? "" : ")"),
            };
            return node.Not ? "NOT " + (parts.Count > 1 && top ? "(" + joined + ")" : joined) : joined;
        }
        string Name(string template)
        {
            if (string.IsNullOrWhiteSpace(template)) return "…";
            var key = KeyOf(template);
            if (key != null && _sources.FirstOrDefault(s => s.Key == key) is { } s) return s.Label.Length > 1 ? char.ToLowerInvariant(s.Label[0]) + s.Label[1..] : s.Label;
            return key != null ? "{{" + key + "}}" : "\"" + WorkflowVariables.Trim(template) + "\"";
        }
        var op = FriendlyOperator(node.Operator);
        string text;
        if (ConditionEvaluator.ElementOperators.Contains(node.Operator)) text = $"the element {(node.Selector.Length == 0 ? "…" : "\"" + WorkflowVariables.Trim(node.Selector) + "\"")} {op}";
        else if (node.Operator is "isTrue" && SourceOf(node)?.Type == "bool") text = Name(node.Left);
        else if (node.Operator is "isFalse" && SourceOf(node)?.Type == "bool") text = "it is not true that " + Name(node.Left);
        else if (ConditionEvaluator.IsUnary(node.Operator)) text = $"{Name(node.Left)} {op}";
        else if (node.Operator is "between" or "betweenDates") text = $"{Name(node.Left)} {op} {Name(node.Right)} and {Name(node.Right2)}";
        else if (node.Operator is "increasedBy" or "decreasedBy") text = $"{Name(node.Left)} {op} {Name(node.Right)} compared with {Name(node.Right2)}";
        else if (node.Operator == "percentChangeGreater") text = $"{Name(node.Left)} changed by more than {Name(node.Right)} % compared with {Name(node.Right2)}";
        else text = $"{Name(node.Left)} {op} {Name(node.Right)}";
        return (node.Not ? "NOT (" + text + ")" : text) + node.WhenMissing switch { "false" => " [no value: not true]", "true" => " [no value: true]", _ => "" };
    }

    /// <summary>The step that runs after this one when nothing jumps: named, so "continue" is not a guess.</summary>
    private string NextStepText()
    {
        var i = _workflow.Steps.IndexOf(_original);
        if (i < 0 || i + 1 >= _workflow.Steps.Count) return "finish the workflow (this is the last step)";
        return $"continue with step {i + 2} '{_workflow.Steps[i + 1].Label}'";
    }

    // ================================================================ try it

    private UIElement TryItSection(StepCondition c)
    {
        var test = Section("Try it", "Checks this condition now without running anything. Element checks use the page open in the Studio. Type example values for the rest (one per line); nothing is clicked or sent.");
        var referenced = c.Branches.SelectMany(b => Rules(b.When)).SelectMany(r => WorkflowVariables.ReferencedNames(r.Left + " " + r.Right + " " + r.Right2 + " " + r.Selector))
            .Where(n => !_host.SessionVariables.ContainsKey(n)).Distinct().ToList();
        var values = new TextBox
        {
            Text = string.Join(Environment.NewLine, referenced.Select(n => n + " = ")),
            AcceptsReturn = true, Height = 76, FontFamily = new FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, ToolTip = "for example: change.currentValue = 89.99"
        };
        var output = new TextBox { IsReadOnly = true, AcceptsReturn = true, Height = 130, FontFamily = new FontFamily("Consolas"), FontSize = 11, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(values, "Test values"); System.Windows.Automation.AutomationProperties.SetName(output, "Test result");
        test.Children.Add(values);
        test.Children.Add(SmallButton("Try it now", async () =>
        {
            Commit();
            var vars = new WorkflowVariables(new Dictionary<string, string>(_host.SessionVariables));
            foreach (var line in values.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Contains('=')))
            {
                var name = line[..line.IndexOf('=')].Trim(); var value = line[(line.IndexOf('=') + 1)..].Trim();
                if (value.Length > 0 && WorkflowVariables.IsValidName(name)) vars.Set(name, ValueConversion.TryNumber(value, out var n) && !value.Any(char.IsLetter) ? WorkflowValue.Of(n) : WorkflowValue.Of(value));
            }
            try
            {
                var decision = await ConditionEvaluator.DecideAsync(c, vars, async (selector, ct) =>
                {
                    using var r = JsonDocument.Parse(await _host.RunScriptAsync($"window.__autoweaver?.resolve({JsonSerializer.Serialize(vars.Resolve(selector))}, true, false) ?? null"));
                    if (r.RootElement.ValueKind != JsonValueKind.Object) return new(0, false, false, null);
                    var count = r.RootElement.GetProperty("count").GetInt32();
                    bool B(string k) => r.RootElement.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
                    return new(count, count == 1 && B("visible"), count == 1 && B("enabled"), r.RootElement.TryGetProperty("checked", out var ch) && ch.ValueKind is JsonValueKind.True or JsonValueKind.False ? ch.GetBoolean() : null);
                }, CancellationToken.None);
                var chosen = decision.Branch < 0 ? "Otherwise" : decision.Branch == 0 ? "\"If\"" : $"\"Otherwise, if\" number {decision.Branch}";
                output.Text = $"Result: {chosen} is used, so the workflow would {ActionText(decision.Action)}." + Environment.NewLine + Environment.NewLine
                    + "How it was decided:" + Environment.NewLine + string.Join(Environment.NewLine, decision.Trace.Select(t => "  " + t));
            }
            catch (Exception ex) { output.Text = "Could not decide: " + ex.Message + Environment.NewLine + "Give a value for each name above, or open the page in the Studio for element checks."; }
        }, new Thickness(0, 6, 0, 0)));
        test.Children.Add(output);
        return test;
    }

    private static IEnumerable<ConditionNode> Rules(ConditionNode node) => node.Type == "group" ? node.Children.SelectMany(Rules) : [node];
}
