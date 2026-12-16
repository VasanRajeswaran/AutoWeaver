using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AutoWeaver;

/// <summary>One page of the Settings window. <paramref name="Create"/> runs the first time the page is opened.</summary>
/// <param name="NeedsIdleStudio">The page changes the Studio's browser or machine set-up: it opens only while nothing runs or records.</param>
/// <param name="Shown">Runs every time the page is shown (pages that share one element choose their section here).</param>
internal sealed record SettingsPage(string Id, string Group, string Title, string Icon, string Description, string Keywords,
    Func<SettingsWindow, FrameworkElement> Create, bool NeedsIdleStudio = false, Action<SettingsWindow>? Shown = null);

/// <summary>A command in the Settings footer that applies to all settings (e.g. the settings package).</summary>
internal sealed record SettingsCommand(string Label, string Tooltip, Action<SettingsWindow> Run);

/// <summary>
/// The unified Settings window: every setting of the app in one place. A navigation rail groups the pages (General, Browser,
/// Network, AI, Integrations, System) and a search box filters them by title, description and keywords; the page header
/// names the page and says what it controls; the footer holds the commands that apply to all settings and the latest
/// status message. Pages are built the first time they are opened and keep their state while the window is open.
/// </summary>
public sealed class SettingsWindow : Window
{
    private readonly IReadOnlyList<SettingsPage> _pages;
    private readonly Func<string?>? _studioBusy;
    private readonly ListBox _nav = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0) };
    private readonly Dictionary<ListBoxItem, SettingsPage> _items = new();
    private readonly List<(ListBoxItem Header, List<ListBoxItem> Entries)> _groups = new();
    private readonly Grid _host = new();
    private readonly Dictionary<string, FrameworkElement> _built = new();
    private readonly FluentIcon _pageIcon = UiTheme.Glyph("settings_20_regular",23,UiTheme.AccentText);
    private readonly TextBlock _title = UiTheme.PageTitle("");
    private readonly TextBlock _description = new() { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(0, 0, 16, 0) };
    private readonly TextBox _search = new() { Padding = new Thickness(8, 5, 8, 5), MinHeight = 30 };
    private readonly Dictionary<Type, HostableWindow> _sources = new();
    private FrameworkElement? _blocked;

    /// <summary>The page shown now.</summary>
    internal SettingsPage? Current { get; private set; }

    internal SettingsWindow(IReadOnlyList<SettingsPage> pages, IReadOnlyList<SettingsCommand> commands, string? startPage = null, Func<string?>? studioBusy = null)
    {
        _pages = pages; _studioBusy = studioBusy;
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Preferences"; Width = 1180; Height = 820; MinWidth = 880; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetName(this, "Preferences");

        var layout = new DockPanel();
        var rail = BuildRail(); DockPanel.SetDock(rail, Dock.Left); layout.Children.Add(rail);

        // Header: the page's name and what it controls, over a fine rule.
        var header = new StackPanel { VerticalAlignment=VerticalAlignment.Center };
        var titleRow = new DockPanel { Margin=new Thickness(28,18,28,16) };
        titleRow.Children.Add(new Border { Child=_pageIcon, CornerRadius=new CornerRadius(10),
            Width=40,Height=40,Background=UiTheme.BackgroundFor(UiStatus.Accent),Margin=new Thickness(0,0,12,0),VerticalAlignment=VerticalAlignment.Center });
        titleRow.Children.Add(header);
        _title.Margin = new Thickness(0);
        _description.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        header.Children.Add(_title); header.Children.Add(_description);
        var headerBox = new Border { Child = titleRow, BorderThickness = new Thickness(0, 0, 0, 1) };
        headerBox.SetResourceReference(Border.BorderBrushProperty, "Line");
        DockPanel.SetDock(headerBox, Dock.Top);

        // Footer: commands for all settings on the left, the latest message, Close on the right.
        var footer = new DockPanel { Margin = new Thickness(32, 12, 24, 14), LastChildFill = true };
        var close = new Button { Content = "Close", MinWidth = 96, IsCancel = true };
        close.SetResourceReference(StyleProperty, "Secondary");
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right); footer.Children.Add(close);
        foreach (var command in commands)
        {
            var b = new Button { Content = command.Label, ToolTip = command.Tooltip, Margin = new Thickness(0, 0, 8, 0) };
            b.SetResourceReference(StyleProperty, "Secondary");
            AutomationProperties.SetName(b, command.Label);
            b.Click += (_, _) => command.Run(this);
            DockPanel.SetDock(b, Dock.Left); footer.Children.Add(b);
        }
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _status.Margin = new Thickness(commands.Count > 0 ? 8 : 0, 0, 16, 0);
        footer.Children.Add(_status);
        var footerBox = new Border { Child = footer, Background=UiTheme.Chrome, BorderThickness = new Thickness(0, 1, 0, 0) };
        footerBox.SetResourceReference(Border.BorderBrushProperty, "Line");
        DockPanel.SetDock(footerBox, Dock.Bottom);

        var main = new DockPanel();
        main.Children.Add(headerBox); main.Children.Add(footerBox); main.Children.Add(_host);
        layout.Children.Add(main);
        Content = layout;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { _search.Focus(); _search.SelectAll(); e.Handled = true; }
        };
        Closing += OnClosingSettings;
        Closed += (_, _) => { foreach (var source in _sources.Values) source.Release(); };
        Select(startPage ?? _pages[0].Id);
    }

    // ------------------------------------------------------------------ navigation rail

    private FrameworkElement BuildRail()
    {
        var rail = new DockPanel { Width = 264 };
        rail.SetResourceReference(Panel.BackgroundProperty, "Chrome");
        var rule = new Border { Width = 1 }; rule.SetResourceReference(Border.BackgroundProperty, "Line");
        DockPanel.SetDock(rule, Dock.Right); rail.Children.Add(rule);

        var top = new StackPanel { Margin = new Thickness(18, 22, 16, 12) };
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 0, 16) };
        if (PageIcon("settings_20_regular", 20) is { } gear) { gear.Margin = new Thickness(0, 0, 10, 0); brand.Children.Add(gear); }
        brand.Children.Add(new TextBlock { Text = "Preferences", FontSize = 17, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        top.Children.Add(brand);

        // Search: filters the pages as you type; Enter opens the first match, Esc clears.
        var searchBox = new Grid();
        AutomationProperties.SetName(_search, "Search preferences");
        _search.ToolTip = "Search preferences (Ctrl+F)";
        var hint = new TextBlock { Text = "Search preferences", IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 0, 0), FontSize = 13 };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        searchBox.Children.Add(_search); searchBox.Children.Add(hint);
        _search.TextChanged += (_, _) => { hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Filter(_search.Text); };
        _search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _items.Keys.FirstOrDefault(i => i.Visibility == Visibility.Visible) is { } first) { _nav.SelectedItem = first; e.Handled = true; }
            else if (e.Key == Key.Escape && _search.Text.Length > 0) { _search.Clear(); e.Handled = true; }
            else if (e.Key == Key.Down) { (_nav.SelectedItem as ListBoxItem ?? _items.Keys.FirstOrDefault())?.Focus(); e.Handled = true; }
        };
        top.Children.Add(searchBox);
        DockPanel.SetDock(top, Dock.Top); rail.Children.Add(top);

        _nav.ItemContainerStyle = null;
        AutomationProperties.SetName(_nav, "Preference pages");
        ScrollViewer.SetHorizontalScrollBarVisibility(_nav, ScrollBarVisibility.Disabled);
        foreach (var group in _pages.GroupBy(p => p.Group))
        {
            var header = new ListBoxItem
            {
                Content = new TextBlock { Text = group.Key.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold },
                Focusable = false, IsHitTestVisible = false, Padding = new Thickness(12, _groups.Count == 0 ? 2 : 12, 0, 4),
                Template = PlainTemplate(),
            };
            header.SetResourceReference(Control.ForegroundProperty, "Dim");
            AutomationProperties.SetName(header, group.Key);
            _nav.Items.Add(header);
            var entries = new List<ListBoxItem>();
            foreach (var page in group)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                if (PageIcon(page.Icon, 16) is { } icon) { icon.Margin = new Thickness(0, 0, 10, 0); row.Children.Add(icon); }
                row.Children.Add(new TextBlock { Text = page.Title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                var item = new ListBoxItem { Content = row, ToolTip = page.Description };
                item.SetResourceReference(StyleProperty, "NavItem");
                AutomationProperties.SetName(item, page.Title);
                _items[item] = page; entries.Add(item);
                _nav.Items.Add(item);
            }
            _groups.Add((header, entries));
        }
        _nav.Margin = new Thickness(8, 0, 8, 12);
        _nav.SelectionChanged += (_, _) => { if (_nav.SelectedItem is ListBoxItem item && _items.TryGetValue(item, out var page)) Show(page); };
        rail.Children.Add(_nav);
        return rail;
    }

    private static ControlTemplate PlainTemplate()
    {
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
        return new ControlTemplate(typeof(ListBoxItem)) { VisualTree = presenter };
    }

    private static FluentIcon? PageIcon(string name, double size)
        => Application.Current.TryFindResource("Fi." + name) is Geometry data ? new FluentIcon { Data = data, Size = size, VerticalAlignment = VerticalAlignment.Center } : null;

    /// <summary>Shows the pages whose title, group, description or keywords contain every word of <paramref name="query"/>.</summary>
    private void Filter(string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var (header, entries) in _groups)
        {
            var any = false;
            foreach (var entry in entries)
            {
                var page = _items[entry];
                var text = $"{page.Group} {page.Title} {page.Description} {page.Keywords}";
                var match = words.All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
                entry.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                any |= match;
            }
            header.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_nav.SelectedItem is ListBoxItem { Visibility: Visibility.Collapsed } && _items.Keys.FirstOrDefault(i => i.Visibility == Visibility.Visible) is { } first)
            _nav.SelectedItem = first;
        Status(words.Length > 0 && _items.Keys.All(i => i.Visibility != Visibility.Visible) ? $"No preference matches \"{query.Trim()}\"." : "");
    }

    // ------------------------------------------------------------------ pages

    /// <summary>Opens the page with this id.</summary>
    internal void Select(string id)
    {
        var item = _items.FirstOrDefault(p => p.Value.Id == id).Key ?? _items.Keys.First();
        if (item.Visibility != Visibility.Visible) _search.Clear();
        _nav.SelectedItem = item;
        item.BringIntoView();
    }

    private void Show(SettingsPage page)
    {
        Current = page;
        _pageIcon.Data = TryFindResource("Fi."+page.Icon) as Geometry ?? (Geometry)FindResource("Fi.settings_20_regular");
        _title.Text = page.Title; _description.Text = page.Description;
        AutomationProperties.SetName(_host, page.Title);
        FrameworkElement element;
        if (_built.TryGetValue(page.Id, out var built)) element = built;
        else if (page.NeedsIdleStudio && _studioBusy?.Invoke() is { } reason) element = Blocked(page, reason);
        else
        {
            try { element = page.Create(this); }
            catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
            {
                element = Blocked(page, "This page could not be opened: " + ex.Message);
                ShowElement(element); return;
            }
            _built[page.Id] = element;
        }
        ShowElement(element);
        page.Shown?.Invoke(this);
    }

    private void ShowElement(FrameworkElement element)
    {
        if (element.Parent == null) _host.Children.Add(element);
        foreach (UIElement child in _host.Children) child.Visibility = ReferenceEquals(child, element) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A page that cannot open right now (a run or recording is in progress): says why, and offers to try again.</summary>
    private FrameworkElement Blocked(SettingsPage page, string reason)
    {
        if (_blocked != null) _host.Children.Remove(_blocked);
        var retry = UiTheme.Button("Try Again", () => Show(page));
        var panel = new StackPanel { Margin = HostableWindow.PagePadding };
        panel.Children.Add(UiTheme.Banner(reason, UiStatus.Warning));
        panel.Children.Add(UiTheme.ActionRow(retry));
        return _blocked = panel;
    }

    /// <summary>The window a page is taken from, created once per Settings window and released when it closes.</summary>
    internal T Source<T>(Func<T> create) where T : HostableWindow
    {
        if (_sources.TryGetValue(typeof(T), out var existing)) return (T)existing;
        var source = create();
        source.AttachTo(this);
        source.Saved += message => Status(message);
        if (source is BrowserSettingsWindow browser)
            DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock)).AddValueChanged(browser.StatusLine, (_, _) => Status(browser.StatusLine.Text));
        _sources[typeof(T)] = source;
        return source;
    }

    /// <summary>The window a page was taken from, if that page has been opened.</summary>
    internal T? Existing<T>() where T : HostableWindow => _sources.TryGetValue(typeof(T), out var w) ? (T)w : null;

    /// <summary>Shows a message in the footer (the latest result of a save, test or import).</summary>
    internal void Status(string message) => _status.Text = message;

    private void OnClosingSettings(object? sender, CancelEventArgs e)
    {
        foreach (var source in _sources.Values)
        {
            if (source.CanRelease()) continue;
            e.Cancel = true;
            Status("Wait for the current operation to finish before closing Preferences.");
            return;
        }
    }
}
