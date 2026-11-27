using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Tools › Records: every record Data Fetch has saved, from every workflow, in one searchable list. Filter by text,
/// workflow, date and field; see the captures (versions) of a workflow and the history of one record across them;
/// export what is shown as CSV or JSON. Read-only: the record files themselves are never changed.
/// </summary>
public sealed class RecordsWindow : Window
{
    private static readonly Brush Muted = (Brush)Application.Current.Resources["Muted"];
    private readonly IReadOnlyList<RecordsDatabase.Workflow> _workflows;
    private List<RecordRow> _all = new(), _shown = new();
    private readonly TextBox _text = new() { Width = 220 }, _fieldValue = new() { Width = 140 };
    private readonly ComboBox _workflow = new() { Width = 220 }, _field = new() { Width = 140 };
    private readonly DatePicker _from = new() { Width = 130 }, _to = new() { Width = 130 };
    private readonly DataGrid _grid = new() { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column, SelectionMode = DataGridSelectionMode.Single, GridLinesVisibility = DataGridGridLinesVisibility.None };
    private readonly TextBlock _status = new() { Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };

    public RecordsWindow(IReadOnlyList<RecordsDatabase.Workflow> workflows)
    {
        _workflows = workflows;
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Datasets & Records"; Width = 1100; Height = 760; MinWidth = 760; MinHeight = 420; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var outer = new DockPanel { Margin = new Thickness(20, 16, 20, 16) };
        var header = new StackPanel();
        header.Children.Add(UiTheme.PageTitle("Datasets & Records"));
        header.Children.Add(new TextBlock { Text = "Everything Data Fetch has saved as records, from all workflows. Search and filter, look at one record's history across captures, and export what is shown. The record files are only read, never changed.", Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 10) });
        // Filters on one line: each with its label above; "Where field … contains …" is one filter, not two.
        var filters = new WrapPanel();
        void Add(string label, UIElement control) { var s = new StackPanel { Margin = new Thickness(0, 0, 12, 6) }; s.Children.Add(new TextBlock { Text = label, Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 0, 0, 2) }); s.Children.Add(control); filters.Children.Add(s); }
        Add("Search", _text); Add("Workflow", _workflow); Add("From", _from); Add("To", _to);
        var where = new StackPanel { Orientation = Orientation.Horizontal };
        where.Children.Add(_field);
        where.Children.Add(new TextBlock { Text = "contains", Foreground = Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) });
        where.Children.Add(_fieldValue);
        Add("Where field", where);
        var search = new Button { Content = "Search", MinWidth = 84, Margin = new Thickness(0, 0, 8, 6), IsDefault = true, VerticalAlignment = VerticalAlignment.Bottom };
        search.Click += (_, _) => _ = ApplyAsync();
        filters.Children.Add(search);
        var clear = new Button { Content = "Clear", MinWidth = 70, Margin = new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Bottom };
        clear.Click += (_, _) => { _text.Clear(); _fieldValue.Clear(); _workflow.SelectedIndex = 0; _field.SelectedIndex = 0; _from.SelectedDate = _to.SelectedDate = null; _ = ApplyAsync(); };
        filters.Children.Add(clear);
        header.Children.Add(filters);
        DockPanel.SetDock(header, Dock.Top); outer.Children.Add(header);

        // Below the table: the views of the records on the left; export, retention and reload on the right.
        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var bar = new DockPanel();
        Button Act(Panel host, string text, Action click, string? tip = null)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0), ToolTip = tip };
            b.SetResourceReference(StyleProperty, "Small");
            b.Click += (_, _) => { try { click(); } catch (Exception ex) { _status.Text = ex.Message; } };
            host.Children.Add(b); return b;
        }
        var views = new WrapPanel();
        views.Children.Add(new TextBlock { Text = "Show", Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        Act(views, "Current records", ShowCurrent, "The latest version of each record");
        Act(views, "Duplicates", ShowDuplicates, "Records that appear more than once");
        Act(views, "Record history", ShowHistory, "Every capture of the selected record");
        Act(views, "Workflow captures", ShowVersions, "Every capture made by the selected record's workflow");
        Act(views, "Compare captures…", CompareCaptures, "What changed between two captures");
        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        var export = Act(tools, "Export ▾", () => { }, "Export the records shown");
        var exportMenu = new ContextMenu { PlacementTarget = export, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (label, run) in new (string, Action)[] { ("CSV…", () => Export("csv")), ("JSON…", () => Export("json")), ("With Chosen Fields…", ExportMapped) })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => { try { run(); } catch (Exception ex) { _status.Text = ex.Message; } };
            exportMenu.Items.Add(item);
        }
        export.ContextMenu = exportMenu;
        export.Click += (_, _) => exportMenu.IsOpen = true;
        Act(tools, "Retention…", Retention, "Remove records older than a chosen age");
        var reload = Act(tools, "Reload", () => _ = ReloadAsync(), "Read the record files again");
        reload.Margin = new Thickness(0);
        DockPanel.SetDock(tools, Dock.Right); bar.Children.Add(tools); bar.Children.Add(views);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        DockPanel.SetDock(bar, Dock.Top); footer.Children.Add(bar); footer.Children.Add(_status);
        DockPanel.SetDock(footer, Dock.Bottom); outer.Children.Add(footer);
        outer.Children.Add(_grid);
        Content = outer;
        // Surfaces, headers, rows and cells come from the design system (DataGrid styles).
        Loaded += (_, _) => Loading = ReloadAsync();
        Closed += (_, _) => { _closed.Cancel(); _applying?.Cancel(); };   // a load or search still running stops
    }

    /// <summary>The newest load of the record files (checks and profiling wait for it).</summary>
    internal Task Loading { get; private set; } = Task.CompletedTask;
    private int _loads;
    private readonly CancellationTokenSource _closed = new();

    /// <summary>
    /// 0.20.4: the record files are read and indexed off the window's thread. Reading them on it froze the window for
    /// about half a second per 50,000 records (every open, every Reload), measured by the profile check. Only the newest
    /// load is shown when several overlap.
    /// </summary>
    private async Task ReloadAsync()
    {
        var load = ++_loads;
        _status.Text = "Loading records.";
        RecordsDatabase.LoadResult result; List<string> fields; List<(string Id, string Name)> flows;
        try
        {
            var workflows = _workflows; var closed = _closed.Token;
            // 0.20.5: the workflow list is built off the window's thread too (a GroupBy over every record).
            (result, fields, flows) = await Task.Run(() =>
            {
                var r = RecordsDatabase.Load(workflows, ct: closed);
                var seen = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var row in r.Rows) seen.TryAdd(row.WorkflowId, row.WorkflowName);
                return (r, RecordsDatabase.FieldNames(r.Rows, closed), seen.Select(kv => (kv.Key, kv.Value)).OrderBy(w => w.Value).ToList());
            }, closed);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)   // review 0.20.4: any failure is shown (the load's task is not awaited by anyone else)
        {
            if (load == _loads) _status.Text = "The records could not be read: " + ex.Message;
            return;
        }
        if (load != _loads || !IsLoaded) return;   // a newer load (or the window closed) meanwhile
        _all = result.Rows;
        _workflow.Items.Clear(); _workflow.Items.Add(new ComboBoxItem { Content = "All workflows", Tag = "" });
        foreach (var (id, name) in flows) _workflow.Items.Add(new ComboBoxItem { Content = name, Tag = id });
        _workflow.SelectedIndex = 0;
        _field.Items.Clear(); _field.Items.Add(new ComboBoxItem { Content = "(any field)", Tag = "" });
        foreach (var f in fields) _field.Items.Add(new ComboBoxItem { Content = f, Tag = f });
        _field.SelectedIndex = 0;
        await ApplyAsync(allFields: fields);
        if (load != _loads || !IsLoaded) return;
        _status.Text = $"{_all.Count:N0} record(s) from {result.Files} file(s)" + (result.SkippedLines > 0 ? $"; {result.SkippedLines} damaged line(s) skipped (the files were left as they are)" : "") + ".";
    }

    private CancellationTokenSource? _applying;
    private int _searches;
    private List<string> _columnFields = new();
    /// <summary>Most rows put in the grid at once (export uses every match).</summary>
    private const int GridLimit = 5000;

    /// <summary>
    /// 0.20.5: searching and filtering run off the window's thread. Before, every Search, Clear and the end of every load
    /// filtered all records, listed the field names of every match and rebuilt the grid's columns on it: about a tenth of
    /// a second per 50,000 records with text, during which the window did not respond. Now the newest search wins (an
    /// older one still running is cancelled), the columns are rebuilt only when the fields shown change, and a cell for a
    /// field a record does not have is empty without a binding error (the indexer binding threw a KeyNotFoundException per
    /// such cell, and a field name containing [ ] or a comma broke its column).
    /// </summary>
    internal async Task ApplyAsync(List<string>? allFields = null)
    {
        var query = new RecordQuery
        {
            Text = _text.Text.Trim(), WorkflowId = (_workflow.SelectedItem as ComboBoxItem)?.Tag as string ?? "",
            From = _from.SelectedDate is { } fromDate ? new DateTimeOffset(fromDate.Date) : null, To = _to.SelectedDate is { } toDate ? new DateTimeOffset(toDate.Date.AddDays(1).AddTicks(-1)) : null,
            Field = (_field.SelectedItem as ComboBoxItem)?.Tag as string ?? "", FieldValue = _fieldValue.Text.Trim(),
        };
        var search = ++_searches;
        _applying?.Cancel();
        var cancel = _applying = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        var all = _all;
        var unfiltered = query.Text.Length == 0 && query.WorkflowId.Length == 0 && query.From == null && query.To == null && query.Field.Length == 0;
        if (all.Count > 20_000) _status.Text = "Searching.";
        List<RecordRow> shown; List<string> fields;
        try
        {
            (shown, fields) = await Task.Run(() =>
            {
                // No filter: the loaded list itself (no copy) and the field names the load already listed.
                var rows = unfiltered ? all : RecordsDatabase.Query(all, query, cancel.Token);
                return (rows, unfiltered && allFields != null ? allFields : RecordsDatabase.FieldNames(rows, cancel.Token));
            }, cancel.Token);
        }
        catch (OperationCanceledException) { return; }
        finally { if (ReferenceEquals(_applying, cancel)) _applying = null; cancel.Dispose(); }
        if (search != _searches || !IsLoaded) return;   // a newer search (or the window closed) meanwhile
        _shown = shown;
        var columns = fields.Take(10).ToList();
        if (_grid.Columns.Count == 0 || !columns.SequenceEqual(_columnFields, StringComparer.Ordinal))
        {
            _columnFields = columns;
            _grid.Columns.Clear();
            _grid.Columns.Add(new DataGridTextColumn { Header = "Captured", Binding = new Binding("CapturedAt") { StringFormat = "d MMM yyyy HH:mm", ConverterCulture = System.Globalization.CultureInfo.CurrentCulture }, Width = 130 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "Workflow", Binding = new Binding("WorkflowName"), Width = 170 });
            foreach (var f in columns)
                _grid.Columns.Add(new DataGridTextColumn { Header = f, Binding = new Binding(nameof(RecordRow.Fields)) { Converter = FieldCell.Instance, ConverterParameter = f, Mode = BindingMode.OneTime }, Width = new DataGridLength(1, DataGridLengthUnitType.Star), MinWidth = 90 });
            _grid.Columns.Add(new DataGridTextColumn { Header = "Address", Binding = new Binding("Url"), Width = 200 });
        }
        _grid.ItemsSource = shown.Count <= GridLimit ? shown : shown.GetRange(0, GridLimit);
        _status.Text = $"Showing {Math.Min(shown.Count, GridLimit):N0} of {shown.Count:N0} matching record(s) ({all.Count:N0} in total)." + (shown.Count > GridLimit ? " Narrow the search to see the rest; export includes all matches." : "");
    }

    /// <summary>One field of a record for a grid cell: empty when the record does not have it (no exception, no binding error).</summary>
    private sealed class FieldCell : IValueConverter
    {
        public static readonly FieldCell Instance = new();
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is IReadOnlyDictionary<string, string> fields && parameter is string key && fields.TryGetValue(key, out var text) ? text : "";
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => Binding.DoNothing;
    }

    private void ShowHistory()
    {
        if (_grid.SelectedItem is not RecordRow row) { _status.Text = "Select a record first."; return; }
        // The key: the first field the user filters on, or the record's first field.
        var key = (_field.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } chosen && row.Fields.ContainsKey(chosen) ? chosen : row.Fields.Keys.First();
        var history = RecordsDatabase.History(_all, row.WorkflowId, key, row.Fields[key]);
        var text = string.Join(Environment.NewLine, history.Select(h => $"{h.Row.CapturedAt.ToLocalTime():d MMM yyyy HH:mm}  " + string.Join(" · ", h.Row.Fields.Select(f => (h.Changed.Contains(f.Key) ? "▲ " : "") + f.Key + " = " + f.Value))));
        Show($"History of {key} = '{row.Fields[key]}' ({history.Count} capture(s); ▲ marks a field that changed since the capture before)", text);
    }

    private void ShowVersions()
    {
        var id = (_workflow.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrEmpty(id)) { id = (_grid.SelectedItem as RecordRow)?.WorkflowId; }
        if (string.IsNullOrEmpty(id)) { _status.Text = "Choose a workflow (or select one of its records) first."; return; }
        var versions = RecordsDatabase.Versions(_all, id);
        Show($"Captures of '{_all.First(r => r.WorkflowId == id).WorkflowName}' ({versions.Count})", string.Join(Environment.NewLine, versions.Select(v => $"{v.CapturedAt.ToLocalTime():d MMM yyyy HH:mm:ss}  {v.Records} record(s)  · version {v.VersionId}")));
    }

    // ------------------------------------------------------------------ Dataset Manager

    private string? SelectedWorkflow()
    {
        var id = (_workflow.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrEmpty(id)) id = (_grid.SelectedItem as RecordRow)?.WorkflowId;
        if (string.IsNullOrEmpty(id)) { _status.Text = "Choose a workflow (or select one of its records) first."; return null; }
        return id;
    }

    /// <summary>The field that identifies a record: the one chosen in the Field filter, or else the stored mapping key.</summary>
    private string? KeyField() => (_field.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } f ? f : null;

    private Window Dialog(string title, UIElement content)
    {
        var dialog = new Window { Title = "AutoWeaver · " + title, SizeToContent = SizeToContent.WidthAndHeight, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content };
        dialog.SetResourceReference(StyleProperty, typeof(Window));
        return dialog;
    }

    private static Button DialogButton(string text, string style, Window owner)
    {
        var button = new Button { Content = text, IsDefault = true, Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        button.SetResourceReference(StyleProperty, style);
        button.Click += (_, _) => owner.DialogResult = true;
        return button;
    }

    private void CompareCaptures()
    {
        if (SelectedWorkflow() is not { } id) return;
        var versions = RecordsDatabase.Versions(_all, id);
        if (versions.Count < 2) { _status.Text = "This workflow has fewer than two captures to compare."; return; }
        var choices = versions.Select(v => new ComboBoxItem { Content = $"{v.CapturedAt.ToLocalTime():d MMM yyyy HH:mm} · {v.Records} record(s)", Tag = v.VersionId }).ToList();
        var older = new ComboBox { Width = 320, ItemsSource = choices.Select(c => new ComboBoxItem { Content = c.Content, Tag = c.Tag }).ToList(), SelectedIndex = 1 };
        var newer = new ComboBox { Width = 320, ItemsSource = choices, SelectedIndex = 0 };
        System.Windows.Automation.AutomationProperties.SetName(older, "Earlier capture"); System.Windows.Automation.AutomationProperties.SetName(newer, "Later capture");
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Compare an earlier capture with a later one. Records are matched by the field chosen in the Field filter, else by the key set in Information Mapping, else by their whole content.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), MaxWidth = 640 });
        panel.Children.Add(new TextBlock { Text = "Earlier capture" }); panel.Children.Add(older);
        panel.Children.Add(new TextBlock { Text = "Later capture", Margin = new Thickness(0, 8, 0, 0) }); panel.Children.Add(newer);
        var dialog = Dialog("Compare captures", panel);
        panel.Children.Add(DialogButton("Compare", "Primary", dialog));
        if (dialog.ShowDialog() != true) return;
        var a = (string)((ComboBoxItem)older.SelectedItem).Tag; var b = (string)((ComboBoxItem)newer.SelectedItem).Tag;
        var key = KeyField();
        var result = Services.Mapping.DatasetTools.Compare(Services.Mapping.DatasetTools.Capture(_all, id, a), Services.Mapping.DatasetTools.Capture(_all, id, b), key);
        static string Line(RecordRow r) => string.Join(" · ", r.Fields.Where(f => !f.Key.StartsWith('_')).Select(f => f.Key + " = " + f.Value));
        var text = new System.Text.StringBuilder();
        text.AppendLine($"Matched by: {key ?? "the mapping key or the whole record"}. Added {result.Added.Count} · removed {result.Removed.Count} · changed {result.Changed.Count} · unchanged {result.Unchanged}.").AppendLine();
        if (result.Added.Count > 0) { text.AppendLine("ADDED"); foreach (var r in result.Added.Take(500)) text.AppendLine("  + " + Line(r)); text.AppendLine(); }
        if (result.Removed.Count > 0) { text.AppendLine("REMOVED"); foreach (var r in result.Removed.Take(500)) text.AppendLine("  - " + Line(r)); text.AppendLine(); }
        if (result.Changed.Count > 0)
        {
            text.AppendLine("CHANGED");
            foreach (var c in result.Changed.Take(500))
            {
                text.AppendLine("  ~ " + Line(c.After));
                foreach (var f in c.Fields) text.AppendLine($"      {f.Field}: {f.Old} -> {f.New}");
            }
        }
        Show("Comparison of two captures", text.ToString());
    }

    private void ShowCurrent()
    {
        if (SelectedWorkflow() is not { } id) return;
        _shown = Services.Mapping.DatasetTools.Current(_all, id, KeyField());
        ++_searches; _applying?.Cancel();   // a search still running must not replace this list when it finishes
        _grid.ItemsSource = _shown.Count <= GridLimit ? _shown : _shown.GetRange(0, GridLimit);
        _status.Text = $"Current records: {_shown.Count:N0} (the latest full capture plus any later incremental captures; each record once). Exports use this list. Search again to see all records.";
    }

    private void ShowDuplicates()
    {
        if (SelectedWorkflow() is not { } id) return;
        var groups = Services.Mapping.DatasetTools.Duplicates(_all.Where(r => r.WorkflowId == id), KeyField());
        if (groups.Count == 0) { _status.Text = "No duplicates: no record appears twice in the same capture."; return; }
        Show($"Duplicates ({groups.Count} record(s) read more than once in a capture)", string.Join(Environment.NewLine, groups.Take(500).Select(g =>
            $"{g.Count()}x in the capture of {g.First().CapturedAt.ToLocalTime():d MMM yyyy HH:mm}: " + string.Join(" · ", g.First().Fields.Where(f => !f.Key.StartsWith('_')).Select(f => f.Key + " = " + f.Value)))));
    }

    private void ExportMapped()
    {
        if (_shown.Count == 0) { _status.Text = "Nothing to export: no record matches."; return; }
        var fields = RecordsDatabase.FieldNames(_shown).Where(f => !f.StartsWith('_')).ToList();
        var rows = new List<(CheckBox Use, TextBox Header, string Field)>();
        var list = new StackPanel();
        foreach (var f in fields)
        {
            var use = new CheckBox { IsChecked = true, Content = f, Width = 200, VerticalAlignment = VerticalAlignment.Center };
            var header = new TextBox { Text = f, Width = 220 };
            System.Windows.Automation.AutomationProperties.SetName(header, "Column name for " + f);
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            line.Children.Add(use); line.Children.Add(header); list.Children.Add(line);
            rows.Add((use, header, f));
        }
        var format = new ComboBox { ItemsSource = new[] { "CSV (spreadsheet)", "JSON", "JSON Lines (one record per line)" }, SelectedIndex = 0, Width = 260 };
        System.Windows.Automation.AutomationProperties.SetName(format, "Format");
        var source = new CheckBox { Content = "Include when and where each record was captured", IsChecked = true, Margin = new Thickness(0, 8, 0, 0) };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Choose the fields to export and the column names to use.", Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        panel.Children.Add(source);
        panel.Children.Add(new TextBlock { Text = "Format", Margin = new Thickness(0, 8, 0, 2) }); panel.Children.Add(format);
        var dialog = Dialog("Export with chosen fields", panel);
        panel.Children.Add(DialogButton("Export", "Primary", dialog));
        if (dialog.ShowDialog() != true) return;
        var columns = rows.Where(r => r.Use.IsChecked == true).Select(r => new Services.Mapping.ExportColumn(r.Field, r.Header.Text.Trim().Length > 0 ? r.Header.Text.Trim() : r.Field)).ToList();
        if (columns.Count == 0) { _status.Text = "Choose at least one field."; return; }
        var (kind, extension) = format.SelectedIndex switch { 1 => ("json", "json"), 2 => ("jsonl", "jsonl"), _ => ("csv", "csv") };
        var save = new Microsoft.Win32.SaveFileDialog { FileName = $"dataset-{DateTime.Now:yyyyMMdd-HHmm}.{extension}", Filter = $"{extension.ToUpperInvariant()}|*.{extension}" };
        if (save.ShowDialog(this) != true) return;
        File.WriteAllText(save.FileName, Services.Mapping.DatasetTools.Export(_shown, columns, kind, source.IsChecked == true), new System.Text.UTF8Encoding(kind == "csv"));
        _status.Text = $"Exported {_shown.Count:N0} record(s) with {columns.Count} field(s) to {save.FileName}.";
    }

    private void Retention()
    {
        if (SelectedWorkflow() is not { } id) return;
        var name = _all.First(r => r.WorkflowId == id).WorkflowName;
        var days = new TextBox { Text = "90", Width = 80 };
        System.Windows.Automation.AutomationProperties.SetName(days, "Days to keep");
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = $"Remove the records of '{name}' captured more than this many days ago. The original record file goes to the Recycle Bin first, so this can be undone. Captured files (pages, screenshots) follow the step's own retention setting.", TextWrapping = TextWrapping.Wrap, MaxWidth = 520 });
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        line.Children.Add(new TextBlock { Text = "Older than", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) }); line.Children.Add(days);
        line.Children.Add(new TextBlock { Text = "days", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        panel.Children.Add(line);
        var dialog = Dialog("Retention", panel);
        panel.Children.Add(DialogButton("Remove old records", "Danger", dialog));
        if (dialog.ShowDialog() != true) return;
        if (!int.TryParse(days.Text, out var n) || n < 1 || n > 36500) { _status.Text = "Enter a number of days between 1 and 36,500."; return; }
        var cutoff = DateTimeOffset.UtcNow.AddDays(-n);
        var old = _all.Count(r => r.WorkflowId == id && r.CapturedAt < cutoff);
        if (old == 0) { _status.Text = $"No records of '{name}' are older than {n} days."; return; }
        if (UiDialog.Show(this, $"Remove {old:N0} record(s) of '{name}' captured before {cutoff.ToLocalTime():d MMM yyyy}? The original file goes to the Recycle Bin.", "Retention", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        int kept = 0, removed = 0;
        foreach (var file in _all.Where(r => r.WorkflowId == id).Select(r => r.SourceFile).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (k, r) = Services.Mapping.DatasetTools.ApplyRetention(file, cutoff);
            kept += k; removed += r;
        }
        var summary = $"Removed {removed:N0} old record(s) of '{name}'; {kept:N0} kept. The previous file is in the Recycle Bin.";
        Loading = ReloadAsync().ContinueWith(_ => _status.Text = summary + " " + _status.Text, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void Show(string title, string text)
    {
        var box = new TextBox { Text = text, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.NoWrap };
        var window = new Window { Title = "AutoWeaver · " + title, Width = 900, Height = 520, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = new Border { Padding = new Thickness(14), Child = box } };
        window.SetResourceReference(StyleProperty, typeof(Window));
        window.ShowDialog();
    }

    private void Export(string kind)
    {
        if (_shown.Count == 0) { _status.Text = "Nothing to export: no record matches."; return; }
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = $"records-{DateTime.Now:yyyyMMdd-HHmm}.{kind}", Filter = kind == "csv" ? "CSV (spreadsheet)|*.csv" : "JSON|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        File.WriteAllText(dialog.FileName, kind == "csv" ? RecordsDatabase.ToCsv(_shown) : RecordsDatabase.ToJson(_shown), new System.Text.UTF8Encoding(kind == "csv"));
        _status.Text = $"Exported {_shown.Count:N0} record(s) to {dialog.FileName}.";
    }
}
