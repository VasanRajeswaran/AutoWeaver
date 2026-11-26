using System.Collections.ObjectModel;
using System.Data;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Mapping;
using AutoWeaver.Services.Observation;

namespace AutoWeaver;

/// <summary>
/// Information Mapping: choose what to capture from a website by pointing at it, without writing selectors or JSON
/// paths. Lists, cards and table rows (repeated items, inferred from one click), fields inside an item or on a detail
/// page, whole tables, or a JSON response the page received. Each field can be typed and transformed; a live preview
/// shows the records exactly as the Data Fetch step will capture them (same page reader, same validation). Mappings can
/// be saved and reused. Works on the page open in the Studio; it never starts a browser or navigates by itself.
/// </summary>
public sealed class MappingWindow : Window
{
    public sealed class FieldRow
    {
        public string Name { get; set; } = "";
        public string Selector { get; set; } = "";
        public string Read { get; set; } = "text";
        public string Type { get; set; } = "text";
        public string Transforms { get; set; } = "";
        public bool Required { get; set; } = true;
        public bool Key { get; set; }
        public string Sample { get; set; } = "";
    }

    private readonly IStepEditorHost _host;
    private readonly Action<DataFetchOptions, string> _apply;
    private readonly ObservableCollection<FieldRow> _fields = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _rows = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid _preview = new() { IsReadOnly = true, AutoGenerateColumns = true, Height = 220, CanUserAddRows = false, HeadersVisibility = DataGridHeadersVisibility.Column };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly ComboBox _mode = new() { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox _paging = new() { Width = 220 };
    private readonly TextBox _pagingLimit = new() { Width = 70, Text = "5" };
    private readonly CheckBox _incremental = new() { Content = "Only save records that are new or changed since the last capture" };
    private readonly ComboBox _invalid = new() { Width = 260 };
    private readonly ListBox _responses = new() { Height = 110 };
    private readonly ListBox _paths = new() { Height = 150 };
    private readonly StackPanel _apiPanel = new();
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(250) };
    /// <summary>One poll at a time (0.20.5): a tick whose script call is still waiting for the page is not overlapped by the next.</summary>
    private readonly SingleFlight _taking = new();
    private bool _closed;
    private string _rowSelector = "", _tableSelector = "", _nextSelector = "", _picking = "", _responseUrl = "", _itemsPath = "", _responseBody = "";
    private string _sourceUrl = "";

    /// <param name="apply">Receives the settings and, for a whole table, the table's selector (the step's target).</param>
    public MappingWindow(IStepEditorHost host, DataFetchOptions? initial, string? initialSelector, Action<DataFetchOptions, string> apply, string applyLabel)
    {
        _host = host; _apply = apply;
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Information Mapping"; Width = 1040; Height = 900; MinWidth = 760; MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Margin = new Thickness(24, 18, 24, 12) };
        body.Children.Add(new TextBlock { Text = "Information Mapping", FontSize = 22, FontWeight = FontWeights.SemiBold });
        body.Children.Add(Muted("Point at the information on the page open in the Studio. AutoWeaver works out the selectors; you name and check the fields. The preview shows exactly what the Data Fetch step will capture."));

        body.Children.Add(Section("1 · What to capture"));
        _mode.ItemsSource = new[] { "A list of items (cards, results, rows)", "Fields on this page (a detail page)", "A whole table", "An API response the page received" };
        _mode.SelectedIndex = 0;
        AutomationProperties.SetName(_mode, "What to capture");
        _mode.SelectionChanged += (_, _) => ModeChanged();
        body.Children.Add(_mode);
        var pickRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        pickRow.Children.Add(Button("Choose the items: click one", () => StartPicking("records"), primary: true, name: "items"));
        pickRow.Children.Add(Button("Add a field: click it", () => StartPicking("field"), name: "field"));
        pickRow.Children.Add(Button("Choose the table: click it", () => StartPicking("table"), name: "table"));
        pickRow.Children.Add(Button("Stop picking", StopPicking));
        body.Children.Add(pickRow);
        body.Children.Add(_rows);

        _apiPanel.Children.Add(Muted("Responses the page received (JSON only, newest first). Choose one, then choose the list of items and the values to keep."));
        _apiPanel.Children.Add(_responses);
        _responses.SelectionChanged += async (_, _) => await LoadResponseAsync();
        _apiPanel.Children.Add(_paths);
        var apiButtons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        apiButtons.Children.Add(Button("Use as the list of items", UseListPath));
        apiButtons.Children.Add(Button("Add as a field", AddPathField));
        apiButtons.Children.Add(Button("Refresh responses", RefreshResponses));
        _apiPanel.Children.Add(apiButtons);
        body.Children.Add(_apiPanel);

        body.Children.Add(Section("2 · Fields"));
        body.Children.Add(Muted("Type converts and checks each value (number, currency, percent, date, web address, yes/no). Transformations run in order, separated by commas: trim, collapse, lower, upper, digits, number, absoluteUrl, regex:(pattern), replace:from=>to, default:value. Mark the fields that identify a record as Key."));
        body.Children.Add(FieldsGrid());
        var fieldButtons = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        fieldButtons.Children.Add(Button("Remove selected field", () => { if (_grid?.SelectedItem is FieldRow row) _fields.Remove(row); }));
        body.Children.Add(fieldButtons);

        body.Children.Add(Section("3 · More pages"));
        _paging.ItemsSource = new[] { "This page only", "Click Next and read each page", "Click Load more until nothing new loads", "Scroll to load more (infinite scroll)" };
        _paging.SelectedIndex = 0;
        var pagingRow = new WrapPanel();
        pagingRow.Children.Add(_paging);
        pagingRow.Children.Add(Button("Choose the Next / Load more control: click it", () => StartPicking("next")));
        pagingRow.Children.Add(new TextBlock { Text = "at most", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0) });
        pagingRow.Children.Add(_pagingLimit);
        pagingRow.Children.Add(new TextBlock { Text = "pages or loads", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
        body.Children.Add(pagingRow);

        body.Children.Add(Section("4 · Records"));
        body.Children.Add(_incremental);
        _invalid.ItemsSource = new[] { "Skip records that do not fit (counted)", "Keep them, marked as invalid", "Stop the step" };
        _invalid.SelectedIndex = 0;
        var invalidRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        invalidRow.Children.Add(new TextBlock { Text = "When a record does not fit its types:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        invalidRow.Children.Add(_invalid);
        body.Children.Add(invalidRow);

        body.Children.Add(Section("5 · Preview"));
        var previewRow = new WrapPanel();
        previewRow.Children.Add(Button("Preview from the open page", async () => await PreviewAsync(), primary: true));
        body.Children.Add(previewRow);
        body.Children.Add(_summary);
        body.Children.Add(_preview);
        body.Children.Add(_status);

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 10, 24, 18) };
        buttons.Children.Add(Button("Load a saved mapping", LoadSaved));
        buttons.Children.Add(Button("Save as a reusable mapping", SaveMapping));
        buttons.Children.Add(Button("Cancel", Close));
        buttons.Children.Add(Button(applyLabel, ApplyAndClose, primary: true));
        var layout = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom); layout.Children.Add(buttons);
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;

        // Ticks never run competing work: while one poll waits for the page, later ticks are skipped (a slow page used to
        // get several take() calls at once, and their picks were applied in whatever order they returned).
        _poll.Tick += async (_, _) => await _taking.RunAsync(TakePicksAsync);
        Closed += async (_, _) => { _closed = true; _poll.Stop(); try { await _host.RunScriptAsync("window.__awMap && window.__awMap.stop()"); } catch (Exception) { } };
        if (initial != null) { Load(initial); if (initial.Target == "table") _tableSelector = initialSelector ?? ""; }
        ModeChanged();
    }

    private DataGrid? _grid;
    private UIElement FieldsGrid()
    {
        _grid = new DataGrid { ItemsSource = _fields, AutoGenerateColumns = false, CanUserAddRows = false, Height = 190, HeadersVisibility = DataGridHeadersVisibility.Column };
        AutomationProperties.SetName(_grid, "Fields");
        _grid.Columns.Add(new DataGridTextColumn { Header = "Name", Binding = new Binding(nameof(FieldRow.Name)), Width = 130 });
        _grid.Columns.Add(new DataGridComboBoxColumn { Header = "Read", SelectedItemBinding = new Binding(nameof(FieldRow.Read)), ItemsSource = new[] { "text", "href", "src", "value", "html" }, Width = 70 });
        NameCells(_grid.Columns[^1], "What to read", nameof(FieldRow.Name));
        _grid.Columns.Add(new DataGridComboBoxColumn { Header = "Type", SelectedItemBinding = new Binding(nameof(FieldRow.Type)), ItemsSource = new[] { "text", "number", "currency", "percent", "date", "url", "boolean" }, Width = 85 });
        NameCells(_grid.Columns[^1], "Type", nameof(FieldRow.Name));
        _grid.Columns.Add(new DataGridTextColumn { Header = "Transformations", Binding = new Binding(nameof(FieldRow.Transforms)), Width = 170 });
        _grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Required", Binding = new Binding(nameof(FieldRow.Required)), Width = 70 });
        NameCells(_grid.Columns[^1], "Required", nameof(FieldRow.Name));
        _grid.Columns.Add(new DataGridCheckBoxColumn { Header = "Key", Binding = new Binding(nameof(FieldRow.Key)), Width = 45 });
        NameCells(_grid.Columns[^1], "Identifies the record (key)", nameof(FieldRow.Name));
        _grid.Columns.Add(new DataGridTextColumn { Header = "Example", Binding = new Binding(nameof(FieldRow.Sample)), IsReadOnly = true, Width = 160 });
        _grid.Columns.Add(new DataGridTextColumn { Header = "Where (worked out for you)", Binding = new Binding(nameof(FieldRow.Selector)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        return _grid;
    }

    private static TextBlock Section(string text) => new() { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 6) };
    private static TextBlock Muted(string text) { var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) }; t.SetResourceReference(TextBlock.ForegroundProperty, "Muted"); return t; }
    private readonly Dictionary<string, Button> _named = new();
    private Button Button(string text, Action run, bool primary = false, string? name = null)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6) };
        b.SetResourceReference(StyleProperty, primary ? "Primary" : "Secondary");
        b.Click += (_, _) => { try { run(); } catch (Exception ex) { Status("Could not do that: " + ex.Message); } };
        if (name != null) _named[name] = b;
        return b;
    }
    private Button Button(string text, Func<Task> run, bool primary = false)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6) };
        b.SetResourceReference(StyleProperty, primary ? "Primary" : "Secondary");
        b.Click += async (_, _) => { try { await run(); } catch (Exception ex) { Status("Could not do that: " + ex.Message); } };
        return b;
    }
    private void Status(string text) => _status.Text = text;

    private int Mode => _mode.SelectedIndex;   // 0 list, 1 detail fields, 2 table, 3 API response
    private void ModeChanged()
    {
        _apiPanel.Visibility = Mode == 3 ? Visibility.Visible : Visibility.Collapsed;
        _named["items"].Visibility = Mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        _named["field"].Visibility = Mode is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
        _named["table"].Visibility = Mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (Mode == 1) _rowSelector = "";
        if (Mode == 3) RefreshResponses();
        ShowRows();
    }

    private void ShowRows() => _rows.Text = Mode switch
    {
        0 => _rowSelector.Length == 0 ? "No items chosen yet: click \"Choose the items\", then click one item on the page." : $"Items chosen ({_rowSelector}). Now add the fields to keep, clicking them inside one item.",
        2 => _tableSelector.Length == 0 ? "No table chosen yet." : $"Table chosen ({_tableSelector}).",
        3 => _responseUrl.Length == 0 ? "" : $"Response: {_responseUrl}{(_itemsPath.Length > 0 ? " · list: " + _itemsPath : "")}",
        _ => "Click \"Add a field\", then click each value on the page."
    } + (_nextSelector.Length > 0 ? $" · Next / Load more: {_nextSelector}" : "");

    // ------------------------------------------------------------------ picking on the page

    private async Task<bool> EnsurePickerAsync()
    {
        if (!Uri.TryCreate(_host.CurrentUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            Status("Open the website in the Studio first (Information Mapping works on the open page and never opens one by itself).");
            return false;
        }
        _sourceUrl = _host.CurrentUrl;
        await _host.RunScriptAsync(MappingPicker.Script);
        return true;
    }

    private async void StartPicking(string what)
    {
        try
        {
            if (!await EnsurePickerAsync()) return;
            if (what == "field" && Mode == 0 && _rowSelector.Length == 0) { Status("Choose the items first: click \"Choose the items\", then one item on the page."); return; }
            _picking = what;
            await _host.RunScriptAsync($"window.__awMap.start({JsonSerializer.Serialize(what)}, {JsonSerializer.Serialize(Mode == 0 ? _rowSelector : "")})");
            _poll.Start();
            Status(what switch
            {
                "records" => "Click one item of the list on the page (a card, a result or a table row). Clicks are not passed to the website while picking.",
                "field" => "Click each value to keep (inside one item). Each click adds a field; click \"Stop picking\" when done.",
                "next" => "Click the Next or Load more control on the page.",
                _ => "Click inside the table on the page."
            });
        }
        catch (Exception ex) { Status("The page could not be prepared for picking: " + ex.Message); }
    }

    private async void StopPicking()
    {
        _poll.Stop(); _picking = "";
        try { await _host.RunScriptAsync("window.__awMap && window.__awMap.stop()"); } catch (Exception) { }
        Status("Picking stopped. The page works normally again.");
    }

    private async Task TakePicksAsync()
    {
        string raw;
        try { raw = await _host.RunScriptAsync("window.__awMap ? window.__awMap.take() : '[]'"); }
        catch (Exception) { _poll.Stop(); Status("The page changed or closed; picking stopped."); return; }
        if (_closed) return;   // the window closed while the page answered
        foreach (var pick in MappingPicker.Parse(raw))
        {
            switch (pick.Kind)
            {
                case "error": Status(pick.Message); break;
                case "rows":
                    _rowSelector = pick.Selector; _fields.Clear();
                    Status($"{pick.Count} items found and highlighted. Now click \"Add a field\" and click the values to keep inside one item.");
                    StopPicking();
                    break;
                case "field":
                    var name = pick.Name; var n = 2;
                    while (_fields.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) name = pick.Name + "_" + n++;
                    _fields.Add(new FieldRow { Name = name, Selector = pick.Selector, Read = pick.Read, Sample = pick.Sample, Type = GuessType(pick.Sample, pick.Read) });
                    Status($"Added '{name}' ({pick.Sample}). Click another value, or \"Stop picking\".");
                    break;
                case "next": _nextSelector = pick.Selector; if (_paging.SelectedIndex == 0) _paging.SelectedIndex = 1; Status($"Next / Load more control: '{pick.Sample}'."); StopPicking(); break;
                case "table": _tableSelector = pick.Selector; Status($"Table chosen ({pick.Count} rows)."); StopPicking(); break;
            }
            ShowRows();
        }
    }

    private static string GuessType(string sample, string read) =>
        read is "href" or "src" ? "url"
        : System.Text.RegularExpressions.Regex.IsMatch(sample.Trim(), @"^[£$€¥]\s?[\d.,]+$|^[\d.,]+\s?[£$€¥]$") ? "currency"
        : System.Text.RegularExpressions.Regex.IsMatch(sample.Trim(), @"^-?[\d.,]+\s?%$") ? "percent"
        : System.Text.RegularExpressions.Regex.IsMatch(sample.Trim(), @"^-?[\d.,]+$") ? "number" : "text";

    // ------------------------------------------------------------------ API responses

    private ObservationHub? Hub => _host.Observations;
    private void RefreshResponses()
    {
        var hub = Hub;
        if (hub == null) { _responses.ItemsSource = null; Status("Responses are observed while the Studio browser runs. Open the website first."); return; }
        _responses.ItemsSource = hub.Requests().Reverse().Where(r => r.Outcome == RequestOutcome.Completed && r.ResourceType is "xhr" or "fetch" && r.MimeType.Contains("json", StringComparison.OrdinalIgnoreCase))
            .Take(50).Select(r => new ListBoxItem { Content = $"{r.Method} {r.Url}", Tag = r }).ToList();
    }

    private async Task LoadResponseAsync()
    {
        if (_responses.SelectedItem is not ListBoxItem { Tag: ObservedRequest request } || Hub is not { } hub) return;
        var body = await hub.ReadBodyAsync(request, 5 * 1024 * 1024, CancellationToken.None);
        if (body == null) { Status("That response is no longer available in the browser. Reload the page, then choose it again."); return; }
        try
        {
            _responseBody = body; _responseUrl = AddressPart(request.Url);
            _paths.ItemsSource = RecordMapper.Describe(body).Select(p => new ListBoxItem { Content = $"{(p.Path.Length == 0 ? "(the whole response)" : p.Path)} · {p.Kind}{(p.Sample.Length > 0 ? " · " + p.Sample : "")}", Tag = p }).ToList();
            Status("Choose the list of items (a 'list of …' entry), then the values inside its first item.");
            ShowRows();
        }
        catch (JsonException) { Status("That response is not valid JSON."); }
    }

    /// <summary>The stable part of a response address for matching later runs (no query values, which change).</summary>
    private static string AddressPart(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.AbsolutePath : url;

    private void UseListPath()
    {
        if (_paths.SelectedItem is not ListBoxItem { Tag: ValueTuple<string, string, string> p } || !p.Item2.StartsWith("list", StringComparison.Ordinal)) { Status("Choose an entry that says 'list of …'."); return; }
        _itemsPath = p.Item1; _fields.Clear();
        Status($"Using '{(p.Item1.Length == 0 ? "the whole response" : p.Item1)}' as the list ({p.Item2}). Now add the values inside its first item.");
        ShowRows();
    }

    private void AddPathField()
    {
        if (_paths.SelectedItem is not ListBoxItem { Tag: ValueTuple<string, string, string> p }) return;
        var prefix = _itemsPath + "[0].";
        if (!p.Item1.StartsWith(prefix, StringComparison.Ordinal) && !(_itemsPath.Length == 0 && p.Item1.StartsWith("[0].", StringComparison.Ordinal)))
        { Status("Choose a value inside the first item of the chosen list."); return; }
        var path = _itemsPath.Length == 0 ? p.Item1["[0].".Length..] : p.Item1[prefix.Length..];
        var name = System.Text.RegularExpressions.Regex.Replace(path.Split('.').Last(), "[^A-Za-z0-9_]", "_");
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z_]")) name = "field_" + name;
        _fields.Add(new FieldRow { Name = name, Selector = path, Read = "text", Sample = p.Item3, Type = GuessType(p.Item3, "text") });
    }

    // ------------------------------------------------------------------ options, preview, save

    private DataFetchOptions Build()
    {
        if (Mode == 2)
        {
            if (_tableSelector.Length == 0) throw new InvalidOperationException("Choose the table first.");
            return new DataFetchOptions { Target = "table", Formats = ["json", "csv"], Discovery = Paging() };
        }
        if (_fields.Count == 0) throw new InvalidOperationException("Add at least one field.");
        if (Mode == 0 && _rowSelector.Length == 0) throw new InvalidOperationException("Choose the items first.");
        if (Mode == 3 && _responseUrl.Length == 0) throw new InvalidOperationException("Choose a response first.");
        var options = new DataFetchOptions
        {
            Target = "fields", Formats = ["json", "csv"], RowSelector = Mode == 0 ? _rowSelector : "",
            Source = Mode == 3 ? "response" : null, ResponseUrlContains = Mode == 3 ? _responseUrl : null, ItemsPath = Mode == 3 ? _itemsPath : null,
            Discovery = Mode == 3 ? null : Paging(),
            Incremental = _incremental.IsChecked == true, OnInvalid = _invalid.SelectedIndex switch { 1 => "keep", 2 => "fail", _ => "skip" },
            KeyFields = _fields.Where(f => f.Key).Select(f => f.Name).ToList() is { Count: > 0 } keys ? keys : null,
        };
        foreach (var f in _fields)
        {
            var transforms = f.Transforms.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            options.Fields.Add(new FetchField
            {
                Name = f.Name, Selector = Mode == 3 ? "" : f.Selector, Path = Mode == 3 ? f.Selector : null, Read = f.Read, Required = f.Required,
                Type = f.Type == "text" ? null : f.Type, Transforms = transforms.Count > 0 ? transforms : null
            });
        }
        WorkflowLogic.ValidateStep(new WorkflowStep { Kind = "dataFetch", Label = "mapping", Selector = _tableSelector, Fetch = options }, "");
        return options;
    }

    private ContentDiscovery? Paging()
    {
        if (_paging.SelectedIndex == 0) return null;
        var mode = _paging.SelectedIndex switch { 1 => "nextPage", 2 => "loadMore", _ => "infiniteScroll" };
        if (mode != "infiniteScroll" && _nextSelector.Length == 0) throw new InvalidOperationException("Choose the Next / Load more control on the page.");
        return new ContentDiscovery { Mode = mode, Selector = mode == "infiniteScroll" ? "" : _nextSelector, MaxPages = int.TryParse(_pagingLimit.Text, out var n) ? Math.Clamp(n, 1, 500) : 5 };
    }

    private async Task PreviewAsync()
    {
        DataFetchOptions options;
        try { options = Build(); } catch (Exception ex) { Status(ex.Message); return; }
        List<Dictionary<string, object?>> raw;
        if (options.Source == "response")
        {
            if (_responseBody.Length == 0) { Status("Choose a response first."); return; }
            raw = RecordMapper.FromJson(_responseBody, options.ItemsPath, options.Fields, 500);
        }
        else
        {
            if (!await EnsurePickerAsync()) return;
            // The same page reader the Data Fetch step uses at run time (this page only; no paging in the preview).
            var argument = options.Target == "table"
                ? JsonSerializer.Serialize(new { mode = "table", selector = _tableSelector })
                : options.RowSelector.Length > 0
                    ? JsonSerializer.Serialize(new { mode = "rows", rowSelector = options.RowSelector, fields = options.Fields.Select(f => new { name = f.Name, selector = f.Selector, read = f.Read, multiple = f.Multiple }) })
                    : JsonSerializer.Serialize(new { mode = "fields", fields = options.Fields.Select(f => new { name = f.Name, selector = f.Selector, read = f.Read, multiple = f.Multiple }) });
            var result = await _host.RunScriptAsync($"({StepScripts.Read})({argument})");
            using var doc = JsonDocument.Parse(result.StartsWith('"') ? JsonSerializer.Deserialize<string>(result)! : result);
            raw = new();
            if (options.Target == "table" || options.RowSelector.Length > 0)
                foreach (var row in doc.RootElement.EnumerateArray()) raw.Add(row.EnumerateObject().ToDictionary(p => p.Name, p => (object?)(p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.ToString())));
            else
                raw.Add(options.Fields.ToDictionary(f => f.Name, f => (object?)(doc.RootElement.GetProperty(f.Name).GetProperty("values").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } v ? v.GetString() : null)));
        }
        var (clean, invalid, problems) = RecordMapper.Clean(raw, options.Fields, "keep", _sourceUrl.Length > 0 ? _sourceUrl : null);
        var reconciled = RecordMapper.Reconcile(clean, options.KeyFields, null, false);
        var table = new DataTable();
        foreach (var column in reconciled.Records.SelectMany(r => r.Keys).Where(k => k != RecordMapper.KeyField).Distinct()) table.Columns.Add(column == RecordMapper.InvalidField ? "problem" : column);
        foreach (var record in reconciled.Records.Take(200))
            table.Rows.Add(table.Columns.Cast<DataColumn>().Select(c => record.GetValueOrDefault(c.ColumnName == "problem" ? RecordMapper.InvalidField : c.ColumnName) is { } v ? v is decimal d ? d.ToString(System.Globalization.CultureInfo.CurrentCulture) : v.ToString() : "").ToArray<object>());
        _preview.ItemsSource = table.DefaultView;
        _summary.Text = $"{raw.Count} found · {reconciled.Records.Count - invalid} valid · {invalid} not fitting their types · {reconciled.Duplicates} duplicate(s){(problems.Count > 0 ? " · e.g. " + problems[0] : "")}";
        Status(options.Discovery != null ? "The preview reads this page only; the step also follows the pages you chose." : "Preview ready.");
    }

    private void Load(DataFetchOptions o)
    {
        _fields.Clear();
        _rowSelector = o.RowSelector; _nextSelector = o.Discovery?.Selector ?? "";
        _responseUrl = o.ResponseUrlContains ?? ""; _itemsPath = o.ItemsPath ?? "";
        _mode.SelectedIndex = o.Source == "response" ? 3 : o.Target == "table" ? 2 : o.RowSelector.Length > 0 ? 0 : 1;
        _paging.SelectedIndex = o.Discovery?.Mode switch { "nextPage" => 1, "loadMore" => 2, "infiniteScroll" => 3, _ => 0 };
        if (o.Discovery != null) _pagingLimit.Text = o.Discovery.MaxPages.ToString();
        _incremental.IsChecked = o.Incremental;
        _invalid.SelectedIndex = o.OnInvalid switch { "keep" => 1, "fail" => 2, _ => 0 };
        foreach (var f in o.Fields)
            _fields.Add(new FieldRow { Name = f.Name, Selector = o.Source == "response" ? f.Path ?? "" : f.Selector, Read = f.Read, Type = f.Type ?? "text", Transforms = string.Join(", ", f.Transforms ?? []), Required = f.Required, Key = o.KeyFields?.Contains(f.Name) == true });
        ShowRows();
    }

    private void LoadSaved()
    {
        var saved = MappingStore.List();
        if (saved.Count == 0) { Status("No saved mappings yet."); return; }
        var menu = new ContextMenu();
        foreach (var m in saved)
        {
            var item = new MenuItem { Header = $"{m.Name} · {m.Options.Fields.Count} field(s) · saved {m.SavedAt.LocalDateTime:d}" };
            item.Click += (_, _) => { Load(MappingStore.CopyOf(m)); Status($"Loaded '{m.Name}'. Preview it on the open page before applying."); };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void SaveMapping()
    {
        var options = Build();
        var name = AskName(options.MappingName ?? "");
        if (string.IsNullOrWhiteSpace(name)) return;
        MappingStore.Save(new SavedMapping { Name = name.Trim(), SavedAt = DateTimeOffset.UtcNow, SourceUrl = _sourceUrl, Options = options });
        Status($"Saved '{name.Trim()}'. Use \"Load a saved mapping\" in any Data Fetch step to reuse it.");
    }

    private void ApplyAndClose()
    {
        var options = Build();
        _apply(options, options.Target == "table" ? _tableSelector : "");
        Close();
    }

    private string? AskName(string suggested)
    {
        var box = new TextBox { Text = suggested, MinWidth = 320, Margin = new Thickness(0, 8, 0, 12) };
        AutomationProperties.SetName(box, "Mapping name");
        var ok = new System.Windows.Controls.Button { Content = "Save", IsDefault = true, Margin = new Thickness(0, 0, 8, 0) }; ok.SetResourceReference(StyleProperty, "Primary");
        var cancel = new System.Windows.Controls.Button { Content = "Cancel", IsCancel = true }; cancel.SetResourceReference(StyleProperty, "Secondary");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Name this mapping to reuse it in other Data Fetch steps." });
        panel.Children.Add(box); panel.Children.Add(buttons);
        var dialog = new Window { Owner = this, Title = "Save mapping", SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        dialog.SetResourceReference(StyleProperty, typeof(Window));
        ok.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => box.Focus();
        return dialog.ShowDialog() == true ? box.Text : null;
    }

    /// <summary>Screen readers name each cell control after its column and its row ("Required: price"), not just its type.</summary>
    internal static void NameCells(System.Windows.Controls.DataGridColumn column, string label, string rowNamePath)
    {
        var name = new System.Windows.Setter(System.Windows.Automation.AutomationProperties.NameProperty, new System.Windows.Data.Binding(rowNamePath) { StringFormat = label + ": {0}" });
        switch (column)
        {
            case System.Windows.Controls.DataGridComboBoxColumn combo:
                combo.ElementStyle = new System.Windows.Style(typeof(System.Windows.Controls.ComboBox), System.Windows.Controls.DataGridComboBoxColumn.DefaultElementStyle) { Setters = { name } };
                combo.EditingElementStyle = new System.Windows.Style(typeof(System.Windows.Controls.ComboBox), System.Windows.Controls.DataGridComboBoxColumn.DefaultEditingElementStyle) { Setters = { name } };
                break;
            case System.Windows.Controls.DataGridCheckBoxColumn check:
                check.ElementStyle = new System.Windows.Style(typeof(System.Windows.Controls.CheckBox), System.Windows.Controls.DataGridCheckBoxColumn.DefaultElementStyle) { Setters = { name } };
                check.EditingElementStyle = new System.Windows.Style(typeof(System.Windows.Controls.CheckBox), System.Windows.Controls.DataGridCheckBoxColumn.DefaultEditingElementStyle) { Setters = { name } };
                break;
        }
    }
}
