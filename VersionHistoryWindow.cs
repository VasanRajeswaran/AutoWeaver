using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>Version History of one Change Detection step: every observation, changes and alerts, a price/number chart, export.</summary>
public sealed class VersionHistoryWindow : Window
{
    private readonly Workflow _workflow;
    private readonly WorkflowStep _step;
    private readonly StackPanel _body = new();
    private static Brush Muted => (Brush)Application.Current.Resources["Muted"];

    public VersionHistoryWindow(Workflow workflow, WorkflowStep step)
    {
        _workflow = workflow; _step = step;
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Version History · " + step.Label; Width = 980; Height = 760; MinWidth = 640; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { Content = _body, Padding = new Thickness(22, 18, 22, 18), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Fill();
    }

    private void Fill()
    {
        _body.Children.Clear();
        var record = new ChangeDetectionStore().Load(_workflow.Id, _step.Id);
        _body.Children.Add(new TextBlock { Text = "Version History", FontSize = 22, FontWeight = FontWeights.SemiBold });
        _body.Children.Add(new TextBlock { Text = $"{_workflow.Name} · {_step.Label}. Times are shown in your local time (stored in UTC). Kept on this computer: {new ChangeDetectionStore().PathFor(_workflow.Id, _step.Id)}", Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 10) });
        if (record == null || record.History.Count == 0) { _body.Children.Add(new TextBlock { Text = "No observations yet. Run the workflow, or capture a baseline in the step editor." }); return; }
        _body.Children.Add(new TextBlock { Text = record.Baseline is { } b ? $"Original baseline: '{WorkflowVariables.Trim(b.Value)}' ({b.Source}, {b.ObservedAt.ToLocalTime():d MMM yyyy HH:mm})" : "No baseline: the next run sets one.", FontWeight = FontWeights.SemiBold });
        var points = record.History.Where(h => h.CurrentNumber.HasValue).ToList();
        if (points.Count >= 2) _body.Children.Add(Chart(points));
        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 6) };
        buttons.Children.Add(Button("Export CSV", () => Export(record)));
        buttons.Children.Add(Button("Reset baseline", () => { if (UiDialog.Show(this, "Remove the baseline? The next run sets a new one; history is kept.", "Reset baseline", MessageBoxButton.YesNo) == MessageBoxResult.Yes) { new ChangeDetectionStore().ResetBaseline(_workflow.Id, _step.Id); Fill(); } }));
        var snapshots = DataArchive.FolderFor(_workflow, "", "changes");
        if (Directory.Exists(snapshots)) buttons.Children.Add(Button("Open snapshots folder", () => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{snapshots}\"") { UseShellExecute = true })));
        _body.Children.Add(buttons);
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, HeadersVisibility = DataGridHeadersVisibility.Column, MaxHeight = 420, CanUserAddRows = false,
            ItemsSource = record.History.OrderByDescending(h => h.At).Select(h => new
            {
                When = h.At.ToLocalTime().ToString("d MMM yyyy HH:mm:ss", CultureInfo.CurrentCulture), h.ChangeType, Previous = WorkflowVariables.Trim(h.Previous), Current = WorkflowVariables.Trim(h.Current),
                h.Difference, h.Percent, Matched = h.Detected ? "yes" : "", Alert = h.AlertStatus == "none" ? "" : h.AlertStatus, h.Engine, h.Note, h.Id,
            }).ToList(),
        };
        foreach (var (header, path) in new[] { ("When", "When"), ("Change", "ChangeType"), ("Previous", "Previous"), ("Now", "Current"), ("Difference", "Difference"), ("%", "Percent"), ("Rule matched", "Matched"), ("Alert", "Alert"), ("Engine", "Engine"), ("Note", "Note") })
            grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new System.Windows.Data.Binding(path) });
        var compare = Button("Compare future runs with the selected version", () =>
        {
            if (grid.SelectedItem == null) return;
            var id = (string)grid.SelectedItem.GetType().GetProperty("Id")!.GetValue(grid.SelectedItem)!;
            _step.Change ??= new(); _step.Change.CompareWith = "version"; _step.Change.VersionId = id; _step.Refresh();
            UiDialog.Show(this, "From the next run, this step compares with the selected version. Save the workflow to keep it.", "Version History");
        });
        _body.Children.Add(grid); _body.Children.Add(compare);
    }

    private static UIElement Chart(List<ChangeHistoryEntry> points)
    {
        const double width = 900, height = 180, pad = 30;
        var canvas = new Canvas { Width = width, Height = height + 20, Margin = new Thickness(0, 10, 0, 0) };
        var min = points.Min(p => p.CurrentNumber!.Value); var max = points.Max(p => p.CurrentNumber!.Value);
        if (min == max) { min -= 1; max += 1; }
        var t0 = points.First().At; var span = Math.Max(1, (points.Last().At - t0).TotalSeconds);
        var line = new Polyline { Stroke = new SolidColorBrush(UiTheme.C("Accent")), StrokeThickness = 2 };
        foreach (var p in points)
        {
            var x = pad + (p.At - t0).TotalSeconds / span * (width - 2 * pad);
            var y = pad / 2 + (double)((max - p.CurrentNumber!.Value) / (max - min)) * (height - pad);
            line.Points.Add(new Point(x, y));
            if (p.Detected) { var dot = new Ellipse { Width = 7, Height = 7, Fill = UiTheme.Error }; Canvas.SetLeft(dot, x - 3.5); Canvas.SetTop(dot, y - 3.5); canvas.Children.Add(dot); }
        }
        canvas.Children.Insert(0, line);
        void Label(string text, double y) { var t = new TextBlock { Text = text, FontSize = 10, Foreground = Muted }; Canvas.SetLeft(t, 0); Canvas.SetTop(t, y); canvas.Children.Add(t); }
        Label(max.ToString("0.##", CultureInfo.CurrentCulture), 0); Label(min.ToString("0.##", CultureInfo.CurrentCulture), height - pad / 2);
        var note = new TextBlock { Text = $"{points.First().At.ToLocalTime():d MMM} – {points.Last().At.ToLocalTime():d MMM yyyy} · red dots: the step's rule matched", FontSize = 10, Foreground = Muted };
        Canvas.SetLeft(note, pad); Canvas.SetTop(note, height + 4); canvas.Children.Add(note);
        return canvas;
    }

    private void Export(ChangeRecord record)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = DataArchive.SafeFileName($"{_workflow.Name} - {_step.Label} - history.csv"), Filter = "CSV|*.csv" };
        if (dialog.ShowDialog(this) != true) return;
        static string Cell(string s) { if (s.Length > 0 && "=+-@\t\r".Contains(s[0])) s = "'" + s; return s.IndexOfAny([',', '"', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s; }
        var text = new StringBuilder("time_utc,change,previous,current,difference,percent,rule_matched,alert,engine,note\r\n");
        foreach (var h in record.History)
            text.Append(string.Join(",", new[] { h.At.ToString("O", CultureInfo.InvariantCulture), h.ChangeType, h.Previous, h.Current, h.Difference, h.Percent, h.Detected ? "yes" : "no", h.AlertStatus, h.Engine, h.Note }.Select(Cell))).Append("\r\n");
        File.WriteAllText(dialog.FileName, text.ToString(), new UTF8Encoding(true));
    }

    private static Button Button(string text, Action click)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0) };
        b.SetResourceReference(StyleProperty, "Small");
        b.Click += (_, _) => click();
        return b;
    }
}

/// <summary>
/// Tools › Website Monitoring: every monitor in the saved workflows, in plain words: the pages it opens, what it reads,
/// where it saves, and where (if anywhere) it sends data, with the latest observation and links to its history and files.
/// </summary>
public sealed class WebsiteMonitoringWindow : Window
{
    public WebsiteMonitoringWindow(IEnumerable<Workflow> workflows)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Website Monitoring"; Width = 1000; Height = 760; MinWidth = 640; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel();
        Content = new ScrollViewer { Content = body, Padding = new Thickness(22, 18, 22, 18), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.Children.Add(new TextBlock { Text = "Website Monitoring", FontSize = 22, FontWeight = FontWeights.SemiBold });
        body.Children.Add(new TextBlock
        {
            Text = "Page Monitoring, Page Archiving, Report Automation and API Integration in your workflows. Everything is stored on this computer unless a step names an API destination.",
            TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["Muted"], Margin = new Thickness(0, 4, 0, 12)
        });
        var any = false;
        foreach (var workflow in workflows.OrderBy(w => w.Name))
        {
            var monitors = workflow.Steps.Where(s => s.Kind is "changeDetect" or "dataFetch" or "downloadFile" or "apiRequest").ToList();
            if (monitors.Count == 0) continue;
            any = true;
            var card = new Border { BorderBrush = (Brush)Application.Current.Resources["Line"], BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 10) };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = workflow.Name, FontSize = 16, FontWeight = FontWeights.SemiBold });
            stack.Children.Add(new TextBlock { Text = "Opens: " + workflow.StartUrl + (workflow.Steps.Any(s => s.Kind == "navigate") ? " (and the pages its Navigate steps name)" : ""), TextWrapping = TextWrapping.Wrap });
            foreach (var step in monitors)
            {
                var line = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
                line.Children.Add(new TextBlock { Text = $"{MonitoringStepWindow.Kinds.First(k => k.Kind == step.Kind).Title} · {step.Label}", FontWeight = FontWeights.SemiBold });
                line.Children.Add(new TextBlock { Text = Describe(workflow, step), TextWrapping = TextWrapping.Wrap });
                var buttons = new WrapPanel();
                if (step.Kind == "changeDetect")
                {
                    var b = new Button { Content = "Version History", Margin = new Thickness(0, 4, 8, 0) }; b.SetResourceReference(StyleProperty, "Small");
                    b.Click += (_, _) => new VersionHistoryWindow(workflow, step) { Owner = this }.ShowDialog();
                    buttons.Children.Add(b);
                }
                var folder = step.Kind switch { "dataFetch" => DataArchive.FolderFor(workflow, step.Fetch?.Folder ?? "", "data"), "downloadFile" => DataArchive.FolderFor(workflow, step.Download?.Folder ?? "", "downloads"), _ => null };
                if (folder != null && Directory.Exists(folder))
                {
                    var b = new Button { Content = "Open saved files", Margin = new Thickness(0, 4, 8, 0) }; b.SetResourceReference(StyleProperty, "Small");
                    b.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
                    buttons.Children.Add(b);
                }
                line.Children.Add(buttons);
                stack.Children.Add(line);
            }
            card.Child = stack; body.Children.Add(card);
        }
        if (!any) body.Children.Add(new TextBlock { Text = "No monitors yet. Add a Change Detection, Data Fetch, Download File or API Request step (Add step › Monitoring, Data or Integrations).", TextWrapping = TextWrapping.Wrap });
    }

    private static string Describe(Workflow workflow, WorkflowStep step)
    {
        string Send(ApiTarget? t) => t == null ? "Sends: nothing." : $"Sends: to {(Uri.TryCreate(t.Url.Split("{{")[0], UriKind.Absolute, out var u) ? u.Host : "the configured endpoint")}.";
        switch (step.Kind)
        {
            case "changeDetect":
                var record = new ChangeDetectionStore().Load(workflow.Id, step.Id);
                return $"Reads: {(step.Change?.Target == "page" ? "the page's visible text" : "one element (" + step.Selector + ")")}. Saves: Version History ({record?.History.Count ?? 0} entries). {Send(step.Change?.Alert)}"
                    + (record?.Last is { } last ? $" Latest: '{WorkflowVariables.Trim(last.Value)}' at {last.ObservedAt.ToLocalTime():d MMM HH:mm}." : " Not run yet.");
            case "dataFetch":
                return $"Reads: {step.Fetch?.Target}{(step.Fetch?.Discovery != null ? $", up to {step.Fetch.Discovery.MaxPages} pages" : "")}. Saves: {string.Join(", ", step.Fetch?.Formats ?? [])} in {DataArchive.FolderFor(workflow, step.Fetch?.Folder ?? "", "data")}. {Send(step.Fetch?.Upload)}";
            case "downloadFile":
                return $"Clicks: {step.Selector}. Saves: the downloaded file in {DataArchive.FolderFor(workflow, step.Download?.Folder ?? "", "downloads")} (never opened). {Send(step.Download?.Upload)}";
            default:
                return $"Sends: one {step.Api?.Target.Method} request to {(Uri.TryCreate(step.Api?.Target.Url.Split("{{")[0], UriKind.Absolute, out var u) ? u.Host : "the configured endpoint")}.";
        }
    }
}
