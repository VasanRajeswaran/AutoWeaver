using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>What the guided step editor may ask the studio to do (it never touches the browser itself).</summary>
public interface IStepEditorHost
{
    /// <summary>Runs a script in the Studio page and returns its JSON result.</summary>
    Task<string> RunScriptAsync(string script);
    string CurrentUrl { get; }
    /// <summary>The Studio's network route for test requests (the VPN gateway; blocked when the VPN is off).</summary>
    Uri? Gateway { get; }
    /// <summary>Values from the Variables tab, for tests.</summary>
    IReadOnlyDictionary<string, string> SessionVariables { get; }
    /// <summary>The Studio's Network & Console observations (Information Mapping from API responses). Null: not available.</summary>
    Services.Observation.ObservationHub? Observations => null;
}

/// <summary>
/// The guided editor for Workflow Conditions, Change Detection, Data Fetch (Page Archiving, Information Mapping,
/// Content Discovery), Download File (Report Automation), API Request and Set variable. Edits a copy of the step;
/// Save validates it with the same rules the engines use and only then writes it back.
/// </summary>
public sealed partial class MonitoringStepWindow : Window
{
    private readonly Workflow _workflow;
    private readonly WorkflowStep _original;
    private readonly WorkflowStep _step;
    private readonly IStepEditorHost _host;
    private readonly StackPanel _body = new();
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.Error, Margin = new Thickness(0, 8, 0, 0) };
    private readonly List<Action> _commit = new();
    /// <summary>The user chose "Select from page": the studio picks the element, then reopens this editor.</summary>
    public bool PickRequested { get; private set; }
    /// <summary>After Select from page: capture the Change Detection baseline from the page when the step has none yet.</summary>
    public bool CaptureBaselineOnOpen { get; set; }
    private static Brush Muted => (Brush)Application.Current.Resources["Muted"];

    public static readonly (string Kind, string Title, string Purpose)[] Kinds =
    [
        ("changeDetect", "Change Detection", "Page Monitoring: compares an element or the whole page with its baseline or the previous run, keeps Version History and can send an alert."),
        ("dataFetch", "Data Fetch", "Page Archiving and Information Mapping: saves the page or chosen fields as files and records, optionally across pages (Content Discovery)."),
        ("downloadFile", "Download File", "Report Automation: finds the download control by its meaning, saves the file without any dialog and can upload it."),
        ("condition", "Condition", "Decides what the workflow does next, from what earlier steps found or what is on the page: carry on, skip, jump to a step, run a group, or stop."),
        ("setVariable", "Set variable", "Stores values for later steps and conditions."),
        ("apiRequest", "API Request", "API Integration: calls an endpoint you configure; its status and response become variables."),
        ("aiAgent", "AI Agent", "AI Completion Agents: one task for an AI agent (text, image, JSON, classification, decision, page analysis); fill a field or upload the result."),
    ];

    public MonitoringStepWindow(Workflow workflow, WorkflowStep step, IStepEditorHost host)
    {
        _workflow = workflow; _original = step; _host = host;
        _step = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(step))!;
        EnsureDefaults(_step);
        SetResourceReference(StyleProperty, typeof(Window));
        var kind = Kinds.First(k => k.Kind == _step.Kind);
        Title = "AutoWeaver · " + kind.Title; Width = 900; Height = 860; MinWidth = 640; MinHeight = 480; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var outer = new DockPanel { Margin = new Thickness(22, 18, 22, 16) };
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = kind.Title, FontSize = 22, FontWeight = FontWeights.SemiBold });
        header.Children.Add(new TextBlock { Text = kind.Purpose, TextWrapping = TextWrapping.Wrap, Foreground = Muted, Margin = new Thickness(0, 4, 0, 10) });
        DockPanel.SetDock(header, Dock.Top); outer.Children.Add(header);
        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var save = new Button { Content = "Save", IsDefault = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) }; save.SetResourceReference(StyleProperty, "Primary");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(save, Dock.Right); DockPanel.SetDock(cancel, Dock.Right);
        footer.Children.Add(save); footer.Children.Add(cancel); footer.Children.Add(_error);
        DockPanel.SetDock(footer, Dock.Bottom); outer.Children.Add(footer);
        outer.Children.Add(new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = outer;
        save.Click += (_, _) => Save();
        Build();
        Loaded += async (_, _) =>
        {
            if (CaptureBaselineOnOpen && _step.Change is { Target: "element" } && _step.Change.Detect != "visual" && _step.Selector.Length > 0 && new ChangeDetectionStore().Load(_workflow.Id, _step.Id)?.Baseline == null)
                await CaptureBaselineAsync(false);
        };
    }

    internal static void EnsureDefaults(WorkflowStep step)
    {
        switch (step.Kind)
        {
            case "condition": step.Condition ??= new() { Branches = { new() { When = new() { Type = "group", Op = "and", Children = { new() { Type = "rule", Left = "", Operator = "equals" } } } } } }; break;
            case "setVariable": step.Assign ??= new() { new() { Name = "result", Value = "" } }; break;
            case "changeDetect": step.Change ??= new(); break;
            case "dataFetch": step.Fetch ??= new(); break;
            case "downloadFile": step.Download ??= new(); break;
            case "apiRequest": step.Api ??= new(); break;
            case "aiAgent": step.Ai ??= new(); break;
        }
        if (step.TimeoutMs < 1000) step.TimeoutMs = 10000;
    }

    private void Build()
    {
        _body.Children.Clear(); _commit.Clear();
        var common = Section("Step");
        _body.Children.Add(common);
        common.Children.Add(Field("Name", Text(_step.Label, v => _step.Label = v)));
        if (WorkflowLogic.AdvancedKinds.Contains(_step.Kind))
            common.Children.Add(Toggle("Continue on error: record the failure in variables (last.succeeded, last.error) and go on, instead of stopping the run", _step.ContinueOnError, v => _step.ContinueOnError = v));
        switch (_step.Kind)
        {
            case "condition": BuildCondition(); break;
            case "setVariable": BuildAssignments(); break;
            case "changeDetect": BuildChange(); break;
            case "dataFetch": BuildFetch(); break;
            case "downloadFile": BuildDownload(); break;
            case "apiRequest": BuildApi(); break;
            case "aiAgent": BuildAi(); break;
        }
        _body.Children.Add(Transparency());
    }

    // ================================================================ Workflow Conditions (see MonitoringStepWindow.Conditions.cs)
    private string ActionText(BranchAction a)
    {
        string Step(string id) => _workflow.Steps.Select((s, i) => (s, i)).FirstOrDefault(x => x.s.Id == id) is { s: not null } x
            ? $"step {x.i + 1} '{x.s.Label}'" + (x.s.Enabled ? "" : " (⚠ that step is switched off, so this would fail)") : (id.Length == 0 ? "… (choose a step)" : "⚠ a step that was deleted (choose another)");
        string Group(string id) => _workflow.Groups.FirstOrDefault(g => g.Id == id)?.Name is { } n ? $"group '{n}'" : (id.Length == 0 ? "… (choose a group)" : "⚠ a group that was deleted (choose another)");
        return a.Type switch
        {
            "next" or "" => NextStepText(), "skipNext" => $"skip the next {a.Count} step(s)", "goToStep" => "go to " + Step(a.Target),
            "skipSteps" => $"skip {a.Targets.Count} chosen step(s)", "runGroup" => "run " + Group(a.Target) + ", then continue", "skipGroup" => "skip " + Group(a.Target),
            "goToGroup" => "continue from " + Group(a.Target), "stop" => "stop the workflow successfully", "fail" => "fail the workflow: " + a.Message, _ => a.Type
        } + (a.Set.Count > 0 ? $" (and set {string.Join(", ", a.Set.Select(x => x.Name))})" : "");
    }

    private UIElement ActionEditor(BranchAction action)
    {
        var stack = new StackPanel();
        var row = new WrapPanel();
        row.Children.Add(Choice([("next", "Continue with the next step" + (_workflow.Steps.IndexOf(_original) is var at && at >= 0 && at + 1 < _workflow.Steps.Count ? $" ({at + 2}. {_workflow.Steps[at + 1].Label})" : at >= 0 ? " (the workflow ends)" : "")), ("skipNext", "Skip the next step(s)"), ("goToStep", "Go to a step"), ("skipSteps", "Skip chosen steps"),
            ("runGroup", "Run a group, then continue"), ("skipGroup", "Skip a group"), ("goToGroup", "Continue from a group"), ("stop", "Stop the workflow successfully"), ("fail", "Fail the workflow with a reason")],
            action.Type, v => { action.Type = v; Build(); }, 260));
        var steps = _workflow.Steps.Select((s, i) => (s.Id, $"{i + 1}. {s.Label}")).ToArray();
        var groups = _workflow.Groups.Select(g => (g.Id, g.Name + (g.RunsOnlyWhenCalled ? " (runs only when called)" : ""))).ToArray();
        switch (action.Type)
        {
            case "skipNext": row.Children.Add(Labeled("how many", Number(action.Count, v => { action.Count = (int)v; RefreshSummary(); }, 60))); break;
            case "goToStep": row.Children.Add(Choice(steps, action.Target, v => { action.Target = v; RefreshSummary(); }, 260)); break;
            case "runGroup" or "skipGroup" or "goToGroup":
                if (groups.Length == 0) row.Children.Add(new TextBlock { Text = "Create a step group first (select steps → Group).", Foreground = UiTheme.Warning, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
                else row.Children.Add(Choice(groups, action.Target, v => { action.Target = v; RefreshSummary(); }, 260));
                break;
            case "stop" or "fail": row.Children.Add(Labeled(action.Type == "fail" ? "reason" : "note", Text(action.Message, v => { action.Message = v; RefreshSummary(); }, 240))); break;
        }
        stack.Children.Add(row);
        if (action.Type == "skipSteps")
        {
            var list = new WrapPanel();
            foreach (var (id, name) in steps)
            {
                var box = new CheckBox { Content = name, IsChecked = action.Targets.Contains(id), Margin = new Thickness(0, 2, 12, 2) };
                box.SetResourceReference(ForegroundProperty, "Text");
                box.Click += (_, _) => { action.Targets.Remove(id); if (box.IsChecked == true) action.Targets.Add(id); };
                list.Children.Add(box);
            }
            stack.Children.Add(list);
        }
        if (action.Type is "goToStep" or "runGroup" or "skipGroup" or "goToGroup" && action.Target.Length > 0 && !steps.Any(s => s.Id == action.Target) && !groups.Any(g => g.Id == action.Target))
            stack.Children.Add(new TextBlock { Text = "⚠ The step or group this action named was deleted. Choose another.", Foreground = UiTheme.Error });
        var sets = new TextBox { Text = string.Join(Environment.NewLine, action.Set.Select(a => a.Name + " = " + a.Value)), AcceptsReturn = true, MinHeight = 28, Width = 360, FontFamily = new FontFamily("Consolas"), ToolTip = "One per line: name = value. Later steps and conditions can use {{name}}." };
        _commit.Add(() => action.Set = ParseAssignments(sets.Text));
        var setsPanel = new StackPanel { Margin = new Thickness(0, 4, 0, 0), Visibility = action.Set.Count > 0 ? Visibility.Visible : Visibility.Collapsed };
        setsPanel.Children.Add(new TextBlock { Text = "Also save these values for later steps (one per line: name = value)", Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 0, 0, 2) });
        var setsRow = new StackPanel { Orientation = Orientation.Horizontal }; setsRow.Children.Add(sets); setsRow.Children.Add(VariablePickerFor(sets));
        setsPanel.Children.Add(setsRow);
        Button? reveal = null;
        reveal = SmallButton("＋ Also save a value", () => { setsPanel.Visibility = Visibility.Visible; reveal!.Visibility = Visibility.Collapsed; sets.Focus(); }, new Thickness(0, 4, 0, 0));
        reveal.Visibility = action.Set.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        stack.Children.Add(reveal); stack.Children.Add(setsPanel);
        return stack;
    }

    private void BuildAssignments()
    {
        var panel = Section("Set variable", "One per line: name = value. Values may use {{variables}}. Names with dots group related values (report.total).");
        var box = new TextBox { Text = string.Join(Environment.NewLine, _step.Assign!.Select(a => a.Name + " = " + a.Value)), AcceptsReturn = true, Height = 140, FontFamily = new FontFamily("Consolas") };
        _commit.Add(() => _step.Assign = ParseAssignments(box.Text));
        panel.Children.Add(box); panel.Children.Add(VariablePickerFor(box));
        _body.Children.Add(panel);
    }

    private static List<VariableAssignment> ParseAssignments(string text) => text.Split('\n').Select(l => l.Trim()).Where(l => l.Contains('='))
        .Select(l => new VariableAssignment { Name = l[..l.IndexOf('=')].Trim(), Value = l[(l.IndexOf('=') + 1)..].Trim() }).ToList();

    // ================================================================ Change Detection
    private void BuildChange()
    {
        var c = _step.Change!;
        var target = Section("Element Tracking", "Choose what to watch. AutoWeaver remembers the element by its meaning and several fallbacks, so it is still found after the layout changes.");
        target.Children.Add(Field("Watch", Choice([("element", "One element or region (Element Tracking)"), ("page", "The whole page")], c.Target, v => { c.Target = v; if (v == "page" && c.Detect != "visual") c.Detect = "page"; else if (v == "element" && c.Detect == "page") c.Detect = "text"; Build(); })));
        if (c.Target == "element") target.Children.Add(TargetPicker());
        if (c.Target == "page" || c.Detect == "visual") target.Children.Add(Field(c.Detect == "visual" ? "Leave out these regions: they are painted over before every screenshot (CSS selectors, one per line: adverts, clocks, carousels)" : "Leave out these regions (CSS selectors, one per line: adverts, clocks, banners)", Lines(c.ExcludeSelectors)));
        var what = Section("Change Detection");
        if (c.Target == "element")
            what.Children.Add(Field("Compare", Choice([("text", "Text"), ("number", "Number"), ("price", "Price (currency-aware)"), ("html", "Content (HTML)"), ("attribute", "An attribute"), ("visual", "Appearance (screenshot of the element)"), ("appeared", "Element appeared"), ("disappeared", "Element disappeared")], c.Detect, v => { c.Detect = v; Build(); })));
        else what.Children.Add(Field("Compare", Choice([("page", "Visible text of the page"), ("html", "Page content (HTML)"), ("visual", "Appearance (screenshot of the whole page)")], c.Detect is "html" or "visual" ? c.Detect : "page", v => { c.Detect = v; Build(); })));
        if (c.Detect == "visual")
        {
            var visual = new WrapPanel();
            visual.Children.Add(Labeled("report a change when at least", Number(c.VisualSensitivity, v => c.VisualSensitivity = v, 70)));
            visual.Children.Add(new TextBlock { Text = "% of the image changed", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0), Foreground = Muted });
            visual.Children.Add(Labeled("ignore colour differences up to", Number(c.VisualTolerance, v => c.VisualTolerance = (int)v, 60)));
            visual.Children.Add(new TextBlock { Text = "(0–254)", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0), Foreground = Muted });
            what.Children.Add(Field("Sensitivity", visual));
            var visualRecord = new ChangeDetectionStore().Load(_workflow.Id, _step.Id);
            var engines = visualRecord?.VisualBaselines ?? new();
            if (!engines.ContainsKey("Background (Patchright)"))
                what.Children.Add(new TextBlock
                {
                    Text = "⚠ Scheduled runs use the Background engine, which has no visual baseline for this monitor yet"
                        + (engines.Count > 0 ? $" (only the {string.Join(", ", engines.Keys)} has one, from {engines.Values.Min(v => v.ObservedAt).ToLocalTime():d MMM HH:mm})" : "")
                        + ". The first scheduled run sets it, so a change made before that run is not detected. To close the gap, run the workflow once in the background straight after setting it up.",
                    Foreground = UiTheme.Warning, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
                });
            what.Children.Add(new TextBlock { Text = "Each run takes a screenshot and compares it pixel by pixel; changed pixels are shown in red in a difference image kept with Version History. Lower the percentage to catch small changes; raise the colour tolerance if harmless shading differences are reported. The first run sets the visual baseline.", Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        }
        if (c.Detect == "attribute") what.Children.Add(Field("Attribute name", Text(c.Attribute, v => c.Attribute = v)));
        what.Children.Add(Field("Compare with", Choice([("previous", "The previous successful observation"), ("baseline", "The original baseline"), ("version", "A chosen version from Version History")], c.CompareWith, v => { c.CompareWith = v; Build(); })));
        var record = new ChangeDetectionStore().Load(_workflow.Id, _step.Id);
        if (c.CompareWith == "version")
            what.Children.Add(Field("Version", Choice((record?.History ?? []).Where(h => h.ChangeType is not ("reset")).OrderByDescending(h => h.At).Take(200).Select(h => (h.Id, $"{h.At.ToLocalTime():d MMM yyyy HH:mm} · {WorkflowVariables.Trim(h.Current)}")).ToArray(), c.VersionId, v => c.VersionId = v, 420)));
        if (c.Detect is "number" or "price")
        {
            var rule = new WrapPanel();
            rule.Children.Add(Choice([("any", "Any change"), ("increased", "Increased"), ("decreased", "Decreased"), ("below", "Now below"), ("above", "Now above"), ("percentGreater", "Changed by more than %"), ("absoluteGreater", "Changed by more than")], c.Rule, v => { c.Rule = v; Build(); }, 220));
            if (c.Rule is not ("any" or "increased" or "decreased")) rule.Children.Add(Labeled("threshold", Text(c.Threshold, v => c.Threshold = v, 100)));
            what.Children.Add(Field("Report a change when", rule));
        }
        var adv = new StackPanel();
        adv.Children.Add(Toggle("Ignore whitespace", c.IgnoreWhitespace, v => c.IgnoreWhitespace = v));
        adv.Children.Add(Toggle("Ignore upper/lower case", c.IgnoreCase, v => c.IgnoreCase = v));
        adv.Children.Add(Toggle("Ignore dynamic content (times, dates, session IDs, tokens)", c.IgnoreDynamic, v => c.IgnoreDynamic = v));
        adv.Children.Add(Field("Also ignore text matching (regular expressions, one per line)", Lines(c.IgnorePatterns)));
        adv.Children.Add(Field("If the element is missing", Choice([("fail", "Stop the run"), ("change", "Count it as a change (disappeared)"), ("ignore", "Skip the comparison")], c.WhenMissing, v => c.WhenMissing = v)));
        adv.Children.Add(Toggle("Save a page snapshot (MHTML) when a change is found", c.SnapshotOnChange, v => c.SnapshotOnChange = v));
        what.Children.Add(Advanced(adv));
        var baseline = Section("Baseline and Version History");
        baseline.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = record?.Baseline is { } b ? $"Original baseline: '{WorkflowVariables.Trim(b.Value)}' ({b.Source}, {b.ObservedAt.ToLocalTime():d MMM yyyy HH:mm}). Last observed: {(record.Last is { } l ? $"'{WorkflowVariables.Trim(l.Value)}' at {l.ObservedAt.ToLocalTime():d MMM yyyy HH:mm}" : "not yet")}. {record.History.Count} version(s)."
                : "No baseline yet. Capture it now from the page open in the Studio, or the first run will set it (that run cannot report a change)."
        });
        var buttons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(SmallButton(record?.Baseline == null ? "Capture baseline now" : "Replace baseline with the current value", async () => await CaptureBaselineAsync(record?.Baseline != null)));
        if (record?.Baseline != null) buttons.Children.Add(SmallButton("Reset baseline (next run sets it)", () => { new ChangeDetectionStore().ResetBaseline(_workflow.Id, _step.Id); Build(); }));
        buttons.Children.Add(SmallButton("Version History", () => new VersionHistoryWindow(_workflow, _step) { Owner = this }.ShowDialog()));
        baseline.Children.Add(buttons);
        var then = Section("Then");
        then.Children.Add(new TextBlock { Text = "When a change is found", FontWeight = FontWeights.SemiBold }); then.Children.Add(ActionEditor(c.WhenChanged));
        then.Children.Add(new TextBlock { Text = "When nothing changed", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) }); then.Children.Add(ActionEditor(c.WhenUnchanged));
        var alert = Section("Alert API (optional)", "Sent once per new value, after the change is recorded. Undelivered alerts are kept and retried on the next runs, with the same event ID (no duplicates).");
        alert.Children.Add(OptionalTarget(c.Alert, t => c.Alert = t, isUpload: false, defaultBody: """{"event":"change_detected","workflow":"{{workflow.name}}","target":"{{change.currentValue}}","previous_value":"{{change.previousValue}}","current_value":"{{change.currentValue}}","difference":"{{change.difference}}","changed_at":"{{now}}"}"""));
        foreach (var s in new[] { target, what, baseline, then, alert }) _body.Children.Add(s);
    }

    private async Task CaptureBaselineAsync(bool replace)
    {
        try
        {
            Commit();
            var c = _step.Change!;
            if (c.Detect == "visual") throw new InvalidOperationException("A screenshot baseline is taken by the first run (in the engine that runs it), so it matches that engine's rendering exactly.");
            string? raw;
            if (c.Target == "page")
            {
                using var page = JsonDocument.Parse(await _host.RunScriptAsync($"({StepScripts.Read})({JsonSerializer.Serialize(new { mode = "page", exclude = c.ExcludeSelectors })})"));
                raw = page.RootElement.GetProperty(c.Detect == "html" ? "html" : "text").GetString();
            }
            else
            {
                var read = c.Detect switch { "html" => "html", "attribute" => "attr:" + c.Attribute, _ => "text" };
                using var r = JsonDocument.Parse(await _host.RunScriptAsync($"window.__autoweaver?.readTarget({JsonSerializer.Serialize(_step.Selector)},{JsonSerializer.Serialize(read)}) ?? null"));
                if (r.RootElement.ValueKind != JsonValueKind.Object || r.RootElement.GetProperty("count").GetInt32() != 1)
                    throw new InvalidOperationException("The element is not on the page open in the Studio (or matches several). Open the page, or use Select from page.");
                raw = r.RootElement.TryGetProperty("value", out var v) ? v.GetString() : "";
            }
            var observation = ChangeComparer.Observe(c, raw != null, raw ?? "", DateTimeOffset.UtcNow, "studio");
            new ChangeDetectionStore().SetBaseline(_workflow, _step, observation, replace, "Studio (WebView2)");
            Build();
        }
        catch (Exception ex) { _error.Text = ex.Message; }
    }

    // ================================================================ Data Fetch
    private void BuildFetch()
    {
        var f = _step.Fetch!;
        var target = Section("Information Mapping", "Choose what to capture. Fields read text, links, images or attributes; a record selector turns each repeated item (a product, a row) into one record.");
        target.Children.Add(SmallButton("Pick on the page (no selectors to write)", () =>
        {
            Commit();
            new MappingWindow(_host, _step.Fetch, _step.Selector, (options, selector) => { _step.Fetch = options; if (selector.Length > 0) _step.Selector = selector; Build(); }, "Use in this step") { Owner = this }.ShowDialog();
        }, new Thickness(0, 0, 0, 8)));
        target.Children.Add(Field("Capture", Choice([("page", "The whole page"), ("element", "One element"), ("fields", "Fields (one record, or one per repeated item)"), ("table", "A table")], f.Target, v => { f.Target = v; Build(); })));
        if (f.Target is "element" or "table") target.Children.Add(TargetPicker());
        if (f.Target == "fields")
        {
            target.Children.Add(Field("Record selector (each match is one record; empty = the whole page is one record)", Text(f.RowSelector, v => f.RowSelector = v)));
            target.Children.Add(SmallButton("Detect repeated items from the selected element", async () => await DetectRowsAsync(), new Thickness(0, 4, 0, 0)));
            target.Children.Add(new TextBlock { Text = "Fields: name | CSS selector (inside the record) | read: text, html, value, href, src or attr:NAME | list | required", Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 8, 0, 2) });
            var fields = new TextBox { Text = string.Join(Environment.NewLine, f.Fields.Select(x => $"{x.Name} | {x.Selector} | {x.Read} | {(x.Multiple ? "list" : "")} | {(x.Required ? "required" : "")}")), AcceptsReturn = true, Height = 110, FontFamily = new FontFamily("Consolas") };
            _commit.Add(() =>
            {
                // Information Mapping settings (types, transformations, patterns, response paths) are kept by field name:
                // this text form does not show them, and saving it must not lose them.
                var before = f.Fields.GroupBy(x => x.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                f.Fields = fields.Text.Split('\n').Select(l => l.Split('|').Select(p => p.Trim()).ToArray()).Where(p => p.Length >= 2 && p[0].Length > 0)
                    .Select(p => new FetchField { Name = p[0], Selector = p[1], Read = p.Length > 2 && p[2].Length > 0 ? p[2] : "text", Multiple = p.Length > 3 && p[3] == "list", Required = p.Length <= 4 || p[4] == "required" })
                    .Select(x => { if (before.TryGetValue(x.Name, out var old)) { x.Type = old.Type; x.Transforms = old.Transforms; x.Pattern = old.Pattern; x.Path = old.Path; } return x; }).ToList();
            });
            target.Children.Add(fields);
            target.Children.Add(SmallButton("Preview records from the page open in the Studio", async () =>
            {
                Commit();
                try
                {
                    var arg = f.RowSelector.Length > 0 ? JsonSerializer.Serialize(new { mode = "rows", rowSelector = f.RowSelector, fields = f.Fields.Select(x => new { name = x.Name, selector = x.Selector, read = x.Read, multiple = x.Multiple }) })
                        : JsonSerializer.Serialize(new { mode = "fields", fields = f.Fields.Select(x => new { name = x.Name, selector = x.Selector, read = x.Read, multiple = x.Multiple }) });
                    var json = await _host.RunScriptAsync($"({StepScripts.Read})({arg})");
                    UiDialog.Show(this, json.Length > 3000 ? json[..3000] + "…" : json, "Preview (first records)");
                }
                catch (Exception ex) { _error.Text = ex.Message; }
            }, new Thickness(0, 4, 0, 0)));
        }
        if (f.Target != "element")
        {
            var discovery = Section("Content Discovery", "Reach more items: follow Next links, press Load More, or scroll an endless list. Limits always apply and the wait between moves also keeps the pace gentle.");
            var mode = f.Discovery?.Mode ?? "none";
            discovery.Children.Add(Field("Pages", Choice([("none", "This page only"), ("nextPage", "Follow the Next link (pagination)"), ("loadMore", "Press Load More"), ("infiniteScroll", "Scroll an endless list")], mode,
                v => { f.Discovery = v == "none" ? null : (f.Discovery ?? new()); if (f.Discovery != null) f.Discovery.Mode = v; Build(); })));
            if (f.Discovery is { } d)
            {
                if (d.Mode != "infiniteScroll") discovery.Children.Add(Field("Next / Load More control (CSS selector)", Text(d.Selector, v => d.Selector = v)));
                var limits = new WrapPanel();
                limits.Children.Add(Labeled("max pages / moves", Number(d.MaxPages, v => d.MaxPages = (int)v, 70)));
                limits.Children.Add(Labeled("max records", Number(d.MaxItems, v => d.MaxItems = (int)v, 80)));
                limits.Children.Add(Labeled("wait between (ms)", Number(d.WaitMs, v => d.WaitMs = (int)v, 80)));
                limits.Children.Add(Labeled("time limit (s)", Number(d.TimeoutMs / 1000, v => d.TimeoutMs = (int)v * 1000, 70)));
                discovery.Children.Add(limits);
            }
            _body.Children.Add(target); _body.Children.Add(discovery);
        }
        else _body.Children.Add(target);
        var archive = Section("Page Archiving", "Formats saved in each timestamped version folder (with metadata: time, source addresses, checksums).");
        var formats = new WrapPanel();
        foreach (var (key, label) in new[] { ("text", "Text"), ("html", "HTML"), ("json", "JSON"), ("csv", "CSV (spreadsheet)"), ("screenshot", "Screenshot"), ("mhtml", "MHTML (single-file page)"), ("pdf", "PDF") })
        {
            var box = new CheckBox { Content = label, IsChecked = f.Formats.Contains(key), Margin = new Thickness(0, 2, 14, 2) };
            box.SetResourceReference(ForegroundProperty, "Text");
            box.Click += (_, _) => { f.Formats.Remove(key); if (box.IsChecked == true) f.Formats.Add(key); };
            formats.Children.Add(box);
        }
        archive.Children.Add(formats);
        archive.Children.Add(new TextBlock { Text = "MHTML saves one page with its images and styles in a single file (not a whole website). PDF needs a headless background run or the Studio.", Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        archive.Children.Add(FolderPicker(f.Folder, v => f.Folder = v, "Data"));
        archive.Children.Add(Toggle("Add the records to this workflow's records database (records.jsonl)", f.SaveRecord, v => f.SaveRecord = v));
        var adv = new StackPanel();
        adv.Children.Add(Field("Maximum size per capture (MB)", Number(f.MaxBytes / 1024 / 1024, v => f.MaxBytes = (long)v * 1024 * 1024)));
        adv.Children.Add(Field("Keep versions for (days, 0 = keep)", Number(f.RetentionDays, v => f.RetentionDays = (int)v)));
        archive.Children.Add(Advanced(adv));
        var upload = Section("API Integration (optional)", "Upload each saved file (multipart with metadata, or raw). The local copy is removed only after a confirmed upload, if you choose.");
        upload.Children.Add(OptionalTarget(f.Upload, t => f.Upload = t, isUpload: true, defaultBody: ""));
        upload.Children.Add(Toggle("Remove the local copy after a confirmed upload (Recycle Bin)", f.DeleteAfterUpload, v => f.DeleteAfterUpload = v));
        _body.Children.Add(archive); _body.Children.Add(upload);
    }

    private async Task DetectRowsAsync()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_step.Selector)) throw new InvalidOperationException("First use Select from page on one of the repeated items.");
            var json = await _host.RunScriptAsync($$"""
                (() => { let e; try { e = document.querySelector({{JsonSerializer.Serialize(_step.Selector)}}); } catch { return null; } if (!e) return null;
                  const sig = x => x.tagName.toLowerCase() + [...x.classList].filter(c => !/\d{3,}/.test(c)).map(c => '.' + CSS.escape(c)).join('');
                  for (let row = e; row && row !== document.body; row = row.parentElement) {
                    const s = sig(row); const n = document.querySelectorAll(s).length;
                    if (n >= 2 && s.includes('.')) {
                      const fields = []; const seen = new Set();
                      for (const c of row.querySelectorAll('*')) { if (c.children.length || !(c.innerText || '').trim() && !c.href && !c.src) continue;
                        const cs = sig(c); if (seen.has(cs)) continue; seen.add(cs);
                        fields.push({ name: (c.classList[0] || c.tagName.toLowerCase()).replace(/[^A-Za-z0-9_]/g, '_'), selector: cs, read: c.href ? 'href' : c.src ? 'src' : 'text' }); if (fields.length >= 8) break; }
                      return { row: s, count: n, fields };
                    } }
                  return null; })()
                """);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("No repeated items were found around the selected element. Select one item of the list, then try again (or type a record selector).");
            Commit();
            var f = _step.Fetch!;
            f.RowSelector = doc.RootElement.GetProperty("row").GetString()!;
            f.Fields = doc.RootElement.GetProperty("fields").EnumerateArray().Select(x => new FetchField { Name = x.GetProperty("name").GetString()!, Selector = x.GetProperty("selector").GetString()!, Read = x.GetProperty("read").GetString()!, Required = false })
                .GroupBy(x => x.Name).Select((g, i) => { var x = g.First(); if (i > 0 && g.Count() > 1) x.Name += i; return x; }).ToList();
            _error.Text = $"Found {doc.RootElement.GetProperty("count").GetInt32()} repeated items ({f.RowSelector}) and {f.Fields.Count} field(s). Review the names, then Preview.";
            Build();
        }
        catch (Exception ex) { _error.Text = ex.Message; }
    }

    // ================================================================ Download File
    private void BuildDownload()
    {
        var d = _step.Download!;
        var target = Section("Report Automation", "Choose the button or link by its meaning (for example a link named 'Download now'). Its address may change every day; AutoWeaver finds the control, never a fixed URL, and refuses to click when the choice is ambiguous.");
        target.Children.Add(TargetPicker());
        var saving = Section("Saving", "Files are saved without any Windows dialog, marked as downloaded from the internet, and never opened or run.");
        saving.Children.Add(FolderPicker(d.Folder, v => d.Folder = v, "Downloads"));
        saving.Children.Add(Field("File name ({name} {ext} {date} {time} {timestamp} {workflow} {counter})", Text(d.FileName, v => d.FileName = v)));
        saving.Children.Add(Field("If the file exists", Choice([("unique", "Keep both (add a number)"), ("overwrite", "Replace (old file to the Recycle Bin)"), ("fail", "Stop the run")], d.Overwrite, v => d.Overwrite = v)));
        saving.Children.Add(Field("Accepted file types (comma separated, empty = any)", Text(string.Join(", ", d.AllowedExtensions), v => d.AllowedExtensions = v.Split(',').Select(x => x.Trim().TrimStart('.')).Where(x => x.Length > 0).ToList())));
        var adv = new StackPanel();
        adv.Children.Add(Field("Maximum file size (MB)", Number(d.MaxBytes / 1024 / 1024, v => d.MaxBytes = Math.Max(1, (long)v) * 1024 * 1024)));
        adv.Children.Add(Field("Wait for the download to start (s) — for reports generated on the server", Number(d.StartTimeoutMs / 1000, v => d.StartTimeoutMs = (int)v * 1000)));
        adv.Children.Add(Field("Wait for the download to finish (s)", Number(d.CompleteTimeoutMs / 1000, v => d.CompleteTimeoutMs = (int)v * 1000)));
        adv.Children.Add(Field("Keep files for (days, 0 = keep)", Number(d.RetentionDays, v => d.RetentionDays = (int)v)));
        saving.Children.Add(Advanced(adv));
        saving.Children.Add(new TextBlock { Text = "Tip: for a report that is generated first, add 'Click Generate' and 'Wait visible' steps before this one (no fixed delays needed).", Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        var upload = Section("API Integration (optional)", "Upload the downloaded file automatically. download.filePath, fileName, size, contentType, sha256 and uploaded are available to later steps.");
        upload.Children.Add(OptionalTarget(d.Upload, t => d.Upload = t, isUpload: true, defaultBody: ""));
        upload.Children.Add(Toggle("Remove the local file after a confirmed upload (Recycle Bin)", d.DeleteAfterUpload, v => d.DeleteAfterUpload = v));
        foreach (var s in new[] { target, saving, upload }) _body.Children.Add(s);
    }

    // ================================================================ API Request
    private void BuildApi()
    {
        var a = _step.Api!;
        var panel = Section("API Integration", "One request to an endpoint you configure, through the run's own network route (the VPN when it is required). The status and response become variables; JSON paths work, for example {{api.body.price}}.");
        panel.Children.Add(TargetEditor(a.Target, isUpload: false, defaultBody: "", apiStep: true));
        panel.Children.Add(Field("Result variable prefix", Text(a.ResultVariable, v => a.ResultVariable = v, 160)));
        _body.Children.Add(panel);
    }


    // ================================================================ AI Agent
    private void BuildAi()
    {
        var a = _step.Ai!;
        var panel = Section("AI Agent", "Ask an AI Completion Agent to do one task. Only the inputs you choose below are sent to the provider, through this run's VPN or proxy.");
        var agents = new AiAgentSettings();
        try { agents = new AiAgentStore().Load(); } catch (Exception) { }
        var agentItems = new List<(string, string)> { ("", "The default agent" + (agents.Find("") is { } d ? $" ({d.Name})" : " (none set yet)")) };
        agentItems.AddRange(agents.Agents.Where(x => x.Enabled).Select(x => (x.Id, $"{x.Name} · {x.EffectiveModel}")));
        panel.Children.Add(Field("Agent", Choice(agentItems.ToArray(), a.AgentId, v => a.AgentId = v)));
        if (agents.Agents.Count == 0) panel.Children.Add(new TextBlock { Text = "No AI Completion Agent is set up yet. Add one in the Agents menu.", Foreground = UiTheme.Warning, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(Field("Task", Choice(WorkflowStepExecutor.AiTasks.Select(t => (t.Value, t.Label)).ToArray(), a.Task, v => { a.Task = v; if (v == "image" && a.Then is "fill" or "append") a.Then = "variable"; Build(); })));
        panel.Children.Add(new TextBlock { Text = WorkflowStepExecutor.AiTasks.First(t => t.Value == a.Task).Help, Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        var prompt = new TextBox { Text = a.Prompt, AcceptsReturn = true, Height = 90, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        prompt.TextChanged += (_, _) => a.Prompt = prompt.Text;
        var promptRow = new DockPanel(); var pick = VariablePickerFor(prompt); DockPanel.SetDock(pick, Dock.Right); promptRow.Children.Add(pick); promptRow.Children.Add(prompt);
        panel.Children.Add(Field(a.Task == "image" ? "Describe the image" : "Instructions", promptRow));
        if (a.Task == "classify") panel.Children.Add(Field("Categories (one per line; the AI must choose one of them, or \"unknown\")", Lines(a.Categories)));
        if (a.Task == "json") { var schema = new TextBox { Text = a.JsonSchema, AcceptsReturn = true, Height = 90, FontFamily = new FontFamily("Consolas") }; schema.TextChanged += (_, _) => a.JsonSchema = schema.Text; panel.Children.Add(Field("Structure of the result (a JSON schema object)", schema)); }
        if (a.Task is "text" or "rewrite" or "summarise" or "analysePage") panel.Children.Add(Field("Format", Choice([("plain", "Plain text"), ("markdown", "Markdown"), ("html", "HTML")], a.Format, v => a.Format = v)));
        if (a.Task == "image") panel.Children.Add(Field("Size", Choice([("1024x1024", "Square (1024 × 1024)"), ("1536x1024", "Landscape (1536 × 1024)"), ("1024x1536", "Portrait (1024 × 1536)"), ("auto", "Automatic")], a.ImageSize, v => a.ImageSize = v)));
        var inputs = Section("What the AI receives", "Nothing from the page or your variables is sent unless chosen here. Protected variables are never sent.");
        inputs.Children.Add(Field("Variables to send as data (names, comma separated; for example fetch.text, product)", Text(string.Join(", ", a.InputVariables), v => a.InputVariables = v.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList())));
        if (a.Task != "image")
            inputs.Children.Add(Field(a.Task == "document" ? "Document: the variable holding its file path (for example download.path)" : "A document to send too (optional: a variable holding a file path)", Text(a.DocumentVariable, v => a.DocumentVariable = v.Trim(), 240)));
        if (a.Task != "image")
        {
            inputs.Children.Add(Toggle("The visible text of the current page", a.IncludePageText || a.Task == "analysePage", v => a.IncludePageText = v));
            inputs.Children.Add(Toggle("A screenshot of the page (needs a model that reads images)", a.IncludeScreenshot, v => a.IncludeScreenshot = v));
            if (a.IncludePageText || a.Task == "analysePage") inputs.Children.Add(Field("Leave out these regions (CSS selectors, one per line)", Lines(a.ExcludeSelectors)));
        }
        var result = Section("Use the result");
        if (a.Task == "completeForm") a.Then = "variable";
        var thenOptions = a.Task == "completeForm" ? new[] { ("variable", "Fill the form's fields on the page (nothing is submitted)") } : a.Task == "image"
            ? new[] { ("variable", "Keep the file (variables only)"), ("upload", "Upload it into a file input on the page (no file dialog)") }
            : new[] { ("variable", "Store it in variables only"), ("fill", "Type it into a field (replacing its text)"), ("append", "Add it to the end of a field's text") };
        result.Children.Add(Field("Then", Choice(thenOptions, a.Then, v => { a.Then = v; Build(); })));
        if (a.Then is "fill" or "append" or "upload") result.Children.Add(TargetPicker());
        if (a.Task is "text" or "rewrite" or "summarise" or "analysePage" or "document")
        {
            var reviewers = new List<(string, string)> { ("", "No review") };
            reviewers.AddRange(agents.Agents.Where(x => x.Enabled).Select(x => (x.Id, $"{x.Name} · {x.EffectiveModel}")));
            result.Children.Add(Field("Hand off to a second agent for review (optional)", Choice(reviewers.ToArray(), a.ReviewAgentId, v => { a.ReviewAgentId = v; Build(); })));
            if (a.ReviewAgentId.Length > 0)
            {
                var review = new TextBox { Text = a.ReviewPrompt, AcceptsReturn = true, Height = 60, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top };
                review.TextChanged += (_, _) => a.ReviewPrompt = review.Text;
                result.Children.Add(Field("Review instructions (for example: check the facts against the inputs and shorten to two sentences)", review));
            }
        }
        result.Children.Add(Field("Variable name prefix (\"ai\" gives {{ai.text}}; use a different one per AI step to keep results apart)", Text(a.ResultVariable, v => a.ResultVariable = v, 160)));
        result.Children.Add(new TextBlock { Text = "Results: " + (a.Task switch { "json" => "{{PREFIX.json}} and {{PREFIX.json.FIELD}}", "classify" => "{{PREFIX.classification}}, {{PREFIX.reason}}", "decide" => "{{PREFIX.decision}} (true/false), {{PREFIX.reason}}", "image" => "{{PREFIX.imagePath}}, {{PREFIX.imageWidth}}, {{PREFIX.imageHeight}}, {{PREFIX.imageFormat}}", _ => "{{PREFIX.text}}" }).Replace("PREFIX", a.ResultVariable) + $", plus {{{{{a.ResultVariable}.succeeded}}}}, {{{{{a.ResultVariable}.model}}}}, {{{{{a.ResultVariable}.duration}}}}.", Foreground = Muted, FontSize = 11, TextWrapping = TextWrapping.Wrap });
        foreach (var s in new[] { panel, inputs, result }) _body.Children.Add(s);
    }

    // ================================================================ shared editors
    private UIElement TargetPicker()
    {
        var stack = new StackPanel();
        var row = new DockPanel();
        var pick = SmallButton("Select from page", () => { Commit(); PickRequested = true; CopyBack(); DialogResult = true; });
        pick.ToolTip = "Closes this editor; click the element in the Studio browser, then the editor opens again.";
        DockPanel.SetDock(pick, Dock.Right); row.Children.Add(pick);
        row.Children.Add(Text(_step.Selector, v => _step.Selector = v));
        stack.Children.Add(Field("Element (chosen on the page; editable selector)", row));
        if (_step.Candidates.Count > 0) stack.Children.Add(new TextBlock { Text = $"{_step.Candidates.Count} fallback way(s) to find it are kept for when the page changes.", Foreground = Muted, FontSize = 11 });
        return stack;
    }

    private UIElement OptionalTarget(ApiTarget? target, Action<ApiTarget?> set, bool isUpload, string defaultBody)
    {
        var stack = new StackPanel();
        var on = Toggle(isUpload ? "Upload to an API endpoint" : "Send an alert to an API endpoint", target != null, v => { set(v ? new ApiTarget { Body = defaultBody, MaxAttempts = 3 } : null); Build(); });
        stack.Children.Add(on);
        if (target != null) stack.Children.Add(TargetEditor(target, isUpload, defaultBody));
        return stack;
    }

    private UIElement TargetEditor(ApiTarget t, bool isUpload, string defaultBody, bool apiStep = false)
    {
        var stack = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var line = new DockPanel();
        var method = Choice([("POST", "POST"), ("PUT", "PUT"), ("PATCH", "PATCH"), ("GET", "GET"), ("DELETE", "DELETE")], t.Method, v => t.Method = v, 90);
        DockPanel.SetDock(method, Dock.Left); line.Children.Add(method);
        line.Children.Add(VariableText(t.Url, v => t.Url = v, 0));
        stack.Children.Add(Field("Endpoint (HTTPS required when a secret is used)", line));
        var auth = new WrapPanel();
        auth.Children.Add(Choice([("none", "No authentication"), ("bearer", "Bearer token"), ("apiKey", "API key header"), ("basic", "Basic (user:password)")], t.Auth, v => { t.Auth = v; Build(); }, 190));
        if (t.Auth == "apiKey") auth.Children.Add(Labeled("header", Text(t.ApiKeyHeader, v => t.ApiKeyHeader = v, 120)));
        if (t.Auth != "none")
        {
            var secret = new PasswordBox { Width = 220, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Stored encrypted for your Windows account (DPAPI); never shown, logged or saved in the workflow." };
            _commit.Add(() => { if (secret.Password.Length > 0) { t.CredentialId = new ApiCredentialStore().Save(secret.Password, _workflow.Name + " · " + _step.Label, t.CredentialId.Length > 0 ? t.CredentialId : null); secret.Clear(); } });
            auth.Children.Add(Labeled(t.CredentialId.Length > 0 && new ApiCredentialStore().Exists(t.CredentialId) ? "secret (saved; type to replace)" : "secret", secret));
        }
        stack.Children.Add(Field("Authentication", auth));
        var headers = new TextBox { Text = string.Join(Environment.NewLine, t.Headers.Select(h => h.Name + ": " + h.Value)), AcceptsReturn = true, MinHeight = 28, FontFamily = new FontFamily("Consolas"), ToolTip = "Name: value, one per line (no secrets here)" };
        _commit.Add(() => t.Headers = headers.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Contains(':')).Select(l => new HeaderValue { Name = l[..l.IndexOf(':')].Trim(), Value = l[(l.IndexOf(':') + 1)..].Trim() }).ToList());
        if (!isUpload)
        {
            var body = new TextBox { Text = t.Body, AcceptsReturn = true, Height = 90, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, ToolTip = "JSON with {{variables}} (inserted JSON-safely). Empty: a standard payload." };
            body.TextChanged += (_, _) => t.Body = body.Text;
            stack.Children.Add(Field("Request body (JSON; {{variables}} are inserted safely)", body));
            var tools = new WrapPanel(); tools.Children.Add(VariablePickerFor(body));
            if (defaultBody.Length > 0) tools.Children.Add(SmallButton("Insert example payload", () => body.Text = defaultBody));
            stack.Children.Add(tools);
        }
        else
        {
            var mode = new WrapPanel();
            mode.Children.Add(Choice([("multipart", "Multipart form (file + metadata)"), ("raw", "Raw file as the body")], t.UploadMode, v => t.UploadMode = v, 240));
            mode.Children.Add(Labeled("file field", Text(t.FileField, v => t.FileField = v, 100)));
            stack.Children.Add(Field("Upload as", mode));
        }
        var adv = new StackPanel();
        adv.Children.Add(Field("Extra headers", headers));
        adv.Children.Add(Field("Timeout per attempt (s)", Number(t.TimeoutMs / 1000, v => t.TimeoutMs = Math.Max(1, (int)v) * 1000)));
        adv.Children.Add(Field("Attempts in total", Number(t.MaxAttempts, v => t.MaxAttempts = Math.Max(1, (int)v))));
        if (apiStep)
        {
            // POST and PATCH are repeated only when the request never reached the server, or the server said "not now".
            adv.Children.Add(Toggle("Also repeat a POST or PATCH after an uncertain failure (timeout, dropped connection, server error)", t.RetryUncertain, v => t.RetryUncertain = v));
            adv.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = .75, Margin = new Thickness(0, 4, 0, 0),
                Text = "Leave this off unless the endpoint ignores duplicates (for example, it honours the Idempotency-Key header AutoWeaver sends). Otherwise a repeat can submit the same order or payment twice. GET, PUT and DELETE are always safe to repeat." });
        }
        stack.Children.Add(Advanced(adv));
        if (!isUpload) stack.Children.Add(SmallButton("Send a test request", async () =>
        {
            Commit();
            try
            {
                var gateway = _host.Gateway ?? throw new InvalidOperationException("The Studio has no network route right now (turn on the VPN first).");
                using var caller = new ApiCaller(gateway);
                var vars = new WorkflowVariables(new Dictionary<string, string>(_host.SessionVariables));
                foreach (var name in WorkflowVariables.ReferencedNames(t.Url + t.Body).Where(n => !vars.TryGet(n, out _))) vars.Set(name, "test");
                var result = await caller.SendAsync(t, vars, t.Method is "GET" or "DELETE" || t.Body.Length == 0 ? null : vars.ResolveJson(t.Body), WorkflowStepExecutor.NewExecutionId(), CancellationToken.None);
                _error.Text = result.Succeeded ? $"Test request succeeded: HTTP {result.StatusCode}." : $"Test request failed: {result.Error}.";
            }
            catch (Exception ex) { _error.Text = "Test request not sent: " + ex.Message; }
        }, new Thickness(0, 6, 0, 0)));
        return stack;
    }

    private UIElement FolderPicker(string current, Action<string> set, string managed)
    {
        var row = new DockPanel();
        var browse = SmallButton("Choose", () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Save to folder" };
            if (dialog.ShowDialog(this) == true) { set(dialog.FolderName); Build(); }
        });
        var reset = SmallButton("Use the managed folder", () => { set(""); Build(); });
        DockPanel.SetDock(browse, Dock.Right); DockPanel.SetDock(reset, Dock.Right);
        row.Children.Add(browse); row.Children.Add(reset);
        row.Children.Add(new TextBox { Text = current.Length > 0 ? current : $"{DataArchive.Root}\\{DataArchive.SafeFileName(_workflow.Name)}-…\\{managed.ToLowerInvariant()}", IsReadOnly = true, Foreground = current.Length > 0 ? null : Muted });
        return Field("Save to", row);
    }

    /// <summary>A plain statement of what this step opens, reads, saves and sends (transparency).</summary>
    private UIElement Transparency()
    {
        Commit();
        var text = _step.Kind switch
        {
            "changeDetect" => $"Reads {(_step.Change!.Target == "page" ? "the visible text of the page" : "the chosen element")} on the page this workflow has open. Saves the values it sees in Version History on this computer{(_step.Change.SnapshotOnChange ? ", and a page snapshot when something changes" : "")}. Sends {(_step.Change.Alert != null ? "an alert to " + Host(_step.Change.Alert.Url) + " when a change is found" : "nothing")}.",
            "dataFetch" => $"Reads {_step.Fetch!.Target switch { "page" => "the whole page", "table" => "the chosen table", "fields" => "the chosen fields", _ => "the chosen element" }}{(_step.Fetch.Discovery != null ? $" on up to {_step.Fetch.Discovery.MaxPages} page(s)" : "")}. Saves {string.Join(", ", _step.Fetch.Formats)} on this computer. Sends {(_step.Fetch.Upload != null ? "the saved files to " + Host(_step.Fetch.Upload.Url) : "nothing")}.",
            "downloadFile" => $"Clicks the chosen control and saves the file it downloads on this computer (never opened). Sends {(_step.Download!.Upload != null ? "the file to " + Host(_step.Download.Upload.Url) : "nothing")}.",
            "apiRequest" => $"Sends one {_step.Api!.Target.Method} request to {Host(_step.Api.Target.Url)} with the values in its body.",
            "aiAgent" => $"Sends your instructions{(_step.Ai!.InputVariables.Count > 0 ? ", the variables " + string.Join(", ", _step.Ai.InputVariables) : "")}{(_step.Ai.IncludePageText || _step.Ai.Task == "analysePage" ? ", the page's visible text (e-mail addresses and long numbers masked)" : "")}{(_step.Ai.IncludeScreenshot ? ", a screenshot" : "")} to the chosen AI Completion Agent through this run's VPN or proxy. {(_step.Ai.Then is "fill" or "append" ? "Types the result into the chosen field." : _step.Ai.Then == "upload" ? "Uploads the image into the chosen file input." : "Keeps the result in variables.")}",
            "condition" => "Reads variables and, for element rules, the page. Sends nothing.",
            _ => "Stores values in memory for this run only. Sends nothing.",
        };
        var panel = Section("What this step accesses");
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        return panel;
    }
    private static string Host(string url) => Uri.TryCreate(url.Split("{{")[0], UriKind.Absolute, out var u) ? u.Host : "the configured endpoint";

    // ================================================================ save
    private void Commit() { foreach (var c in _commit) c(); }
    private void CopyBack()
    {
        _original.Label = _step.Label; _original.Selector = _step.Selector; _original.TimeoutMs = _step.TimeoutMs; _original.ContinueOnError = _step.ContinueOnError;
        _original.Condition = _step.Condition; _original.Assign = _step.Assign; _original.Change = _step.Change; _original.Fetch = _step.Fetch; _original.Download = _step.Download; _original.Api = _step.Api; _original.Ai = _step.Ai;
        _original.Refresh();
    }
    private void Save()
    {
        try
        {
            Commit();
            WorkflowLogic.ValidateStep(_step, "");
            CopyBack();
            DialogResult = true;
        }
        catch (Exception ex) { _error.Text = ex.Message.Length > 0 ? char.ToUpperInvariant(ex.Message[0]) + ex.Message[1..] : ex.Message; }
    }

    // ================================================================ small builders
    private StackPanel Section(string title, string? hint = null)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 4) };
        var label = new TextBlock { Text = title }; label.SetResourceReference(StyleProperty, "Label");
        panel.Children.Add(label);
        if (hint != null) panel.Children.Add(new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 0, 0, 4) });
        return panel;   // callers add sections to the page in their own order
    }
    private static StackPanel Field(string label, UIElement control)
    {
        var s = new StackPanel { Margin = new Thickness(0, 4, 0, 2) };
        s.Children.Add(new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 0, 0, 2) });
        s.Children.Add(control); return s;
    }
    private static StackPanel Labeled(string label, UIElement control)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        s.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0), Foreground = Muted });
        s.Children.Add(control); return s;
    }
    private static TextBox Text(string value, Action<string> set, double width = 0)
    {
        var box = new TextBox { Text = value ?? "", Margin = new Thickness(0, 1, 0, 1) };
        if (width > 0) box.Width = width;
        box.TextChanged += (_, _) => set(box.Text);
        return box;
    }
    private UIElement VariableText(string value, Action<string> set, double width)
    {
        var box = Text(value, set, width);
        var panel = new DockPanel { Margin = new Thickness(width > 0 ? 6 : 0, 0, 0, 0) };
        var pick = VariablePickerFor(box); DockPanel.SetDock(pick, Dock.Right);
        panel.Children.Add(pick); panel.Children.Add(box);
        return panel;
    }
    private static TextBox Number(double value, Action<double> set, double width = 120)
    {
        var box = new TextBox { Text = value.ToString(CultureInfo.InvariantCulture), Width = width, HorizontalAlignment = HorizontalAlignment.Left };
        box.TextChanged += (_, _) => { if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0) set(v); };
        return box;
    }
    private static ComboBox Choice((string Value, string Label)[] items, string current, Action<string> set, double width = 0)
    {
        var box = new ComboBox { Margin = new Thickness(0, 1, 6, 1), MinWidth = 80 };
        if (width > 0) box.Width = width;
        foreach (var (value, label) in items) box.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == current);
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is ComboBoxItem { Tag: string v } && v != current) { current = v; set(v); } };
        return box;
    }
    private static CheckBox Toggle(string text, bool value, Action<bool> set)
    {
        var box = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center };
        box.SetResourceReference(ForegroundProperty, "Text");
        box.Click += (_, _) => set(box.IsChecked == true);
        return box;
    }
    private static TextBox Lines(List<string> list)
    {
        var box = new TextBox { Text = string.Join(Environment.NewLine, list), AcceptsReturn = true, MinHeight = 44, FontFamily = new FontFamily("Consolas") };
        box.TextChanged += (_, _) => { list.Clear(); list.AddRange(box.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)); };
        return box;
    }
    private static Expander Advanced(UIElement content)
    {
        var header = new TextBlock { Text = "Advanced options" }; header.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        return new() { Header = header, Content = content, Margin = new Thickness(0, 6, 0, 0), IsExpanded = false };
    }
    private static Button SmallButton(string text, Action click, Thickness? margin = null)
    {
        var b = new Button { Content = text, Margin = margin ?? new Thickness(4, 1, 0, 1), HorizontalAlignment = HorizontalAlignment.Left };
        b.SetResourceReference(StyleProperty, "Small");
        b.Click += (_, _) => click();
        return b;
    }
    private static Button SmallButton(string text, Func<Task> click, Thickness? margin = null) => SmallButton(text, () => { _ = click(); }, margin);

    /// <summary>A {{ }} button listing the variables available at this step: AutoWeaver's own, earlier steps', and the run's inputs.</summary>
    private Button VariablePickerFor(TextBox box)
    {
        var button = new Button { Content = "{{ }}", ToolTip = "Insert a variable", Padding = new Thickness(6, 0, 6, 0), Margin = new Thickness(4, 1, 0, 1) };
        button.SetResourceReference(StyleProperty, "Small");
        button.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
            var index = _workflow.Steps.IndexOf(_original);
            var earlier = _workflow.Steps.Take(index < 0 ? _workflow.Steps.Count : index).SelectMany(WorkflowLogic.DefinedVariables)
                .Concat(_workflow.Steps.Where(s => s.Kind == "extract").Select(s => s.Value)).Concat(_host.SessionVariables.Keys).Distinct();
            foreach (var name in earlier.Where(WorkflowVariables.IsValidName)) menu.Items.Add(Item(name, "set earlier in this workflow"));
            if (earlier.Any()) menu.Items.Add(new Separator());
            foreach (var (name, description) in WorkflowLogic.BuiltInVariables) menu.Items.Add(Item(name, description));
            menu.IsOpen = true;
            MenuItem Item(string name, string description)
            {
                var item = new MenuItem { Header = name, ToolTip = description };
                item.Click += (_, _) => { var at = box.CaretIndex; box.Text = box.Text.Insert(at, "{{" + name + "}}"); box.CaretIndex = at + name.Length + 4; box.Focus(); };
                return item;
            }
        };
        return button;
    }
}
