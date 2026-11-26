using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>Pick ready-made user agents to add as profiles. Strings that are already saved are shown but cannot be added twice.</summary>
public sealed class UserAgentCatalogWindow : Window
{
    public sealed class Row(CatalogAgent agent, bool saved) : INotifyPropertyChanged
    {
        private bool _isChecked;
        public CatalogAgent Agent { get; } = agent;
        public bool Saved { get; } = saved;
        public bool CanAdd => !Saved;
        public string Name => Agent.Name;
        public string UserAgent => Agent.UserAgent;
        public string Note => Saved ? "Saved" : Agent.SameEngine ? "" : "Different engine";
        public bool IsChecked { get => _isChecked; set { if (_isChecked == value || Saved) return; _isChecked = value; Changed(); } }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private readonly List<Row> _rows;
    private readonly TextBlock _summary;
    public IReadOnlyList<CatalogAgent> Selected => _rows.Where(row => row.IsChecked).Select(row => row.Agent).ToList();

    public UserAgentCatalogWindow(IReadOnlyList<CatalogAgent> catalog, IEnumerable<string> savedUserAgents, int room)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · User-agent catalog"; Width = 680; Height = 640; MinWidth = 520; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var muted = (Brush)Application.Current.Resources["Muted"];
        var saved = new HashSet<string>(savedUserAgents, StringComparer.Ordinal);
        _rows = catalog.Select(agent => new Row(agent, saved.Contains(agent.UserAgent))).ToList();
        foreach (var row in _rows) row.PropertyChanged += (_, _) => UpdateSummary(room);

        var root = new DockPanel { Margin = new Thickness(18, 14, 18, 16) };
        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Foreground = muted, FontSize = 12, Margin = new Thickness(0, 0, 0, 10),
            Text = "Desktop Chrome and Edge profiles for Windows, macOS and Linux, using the installed Chromium major version. Updating WebView2 updates this catalog. User-agent strings do not change the browser engine or operating system."
        };
        DockPanel.SetDock(intro, Dock.Top); root.Children.Add(intro);

        var view = CollectionViewSource.GetDefaultView(_rows);
        view.GroupDescriptions.Add(new PropertyGroupDescription("Agent.Group"));
        var filter = new TextBox { Margin = new Thickness(0, 0, 0, 8), ToolTip = "Filter by browser, version or platform" };
        DockPanel.SetDock(filter, Dock.Top); root.Children.Add(filter);

        var buttons = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var small = (Style)Application.Current.Resources["Small"];
        var quick = new StackPanel { Orientation = Orientation.Horizontal };
        Button Quick(string text, string tip, Func<Row, bool> rule)
        {
            var button = new Button { Content = text, Style = small, Margin = new Thickness(0, 0, 6, 0), ToolTip = tip };
            button.Click += (_, _) => { foreach (var row in Visible()) row.IsChecked = rule(row); };
            quick.Children.Add(button);
            return button;
        }
        Quick("Chromium-based", "Select the shown entries that match this browser's engine", row => row.Agent.SameEngine);
        Quick("All shown", "Select every shown entry", _ => true);
        Quick("None", "Clear the shown selection", _ => false);
        var add = new Button { Content = "Add selected", Style = (Style)Application.Current.Resources["Primary"], IsDefault = true, Margin = new Thickness(8, 0, 0, 0) };
        add.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(cancel, Dock.Right); DockPanel.SetDock(add, Dock.Right);
        buttons.Children.Add(cancel); buttons.Children.Add(add);
        DockPanel.SetDock(quick, Dock.Left); buttons.Children.Add(quick);
        _summary = new TextBlock { Foreground = muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        buttons.Children.Add(_summary);
        root.Children.Add(buttons);

        var list = new ListBox { ItemsSource = _rows, ItemContainerStyle = (Style)Application.Current.Resources["CompactItem"], ItemTemplate = RowTemplate(muted) };
        list.GroupStyle.Add(new GroupStyle { HeaderTemplate = GroupHeader() });
        // Grouping disables virtualization by default; the catalog is small, so this stays cheap.
        filter.TextChanged += (_, _) =>
        {
            var text = filter.Text.Trim();
            view.Filter = text.Length == 0 ? null : item => item is Row row && (row.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || row.UserAgent.Contains(text, StringComparison.OrdinalIgnoreCase));
        };
        root.Children.Add(list);
        Content = root;
        IEnumerable<Row> Visible() => view.Cast<Row>();
        UpdateSummary(room);
        Loaded += (_, _) => filter.Focus();
    }

    private void UpdateSummary(int room)
    {
        var count = _rows.Count(row => row.IsChecked);
        var saved = _rows.Count(row => row.Saved);
        _summary.Text = $"{count} selected · {saved} already saved" + (count > room ? $" · only {room} more fit" : "");
    }

    private static DataTemplate RowTemplate(Brush muted)
    {
        var grid = new FrameworkElementFactory(typeof(DockPanel));
        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetBinding(ToggleButtonIsChecked, new Binding(nameof(Row.IsChecked)) { Mode = BindingMode.TwoWay });
        check.SetBinding(IsEnabledProperty, new Binding(nameof(Row.CanAdd)));
        check.SetValue(VerticalAlignmentProperty, VerticalAlignment.Top);
        check.SetValue(MarginProperty, new Thickness(0, 2, 8, 0));
        check.SetValue(DockPanel.DockProperty, Dock.Left);
        grid.AppendChild(check);
        var note = new FrameworkElementFactory(typeof(TextBlock));
        note.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Note)));
        note.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(UiTheme.C("Warning")));
        note.SetValue(TextBlock.FontSizeProperty, 10.0);
        note.SetValue(DockPanel.DockProperty, Dock.Right);
        note.SetValue(MarginProperty, new Thickness(8, 2, 0, 0));
        grid.AppendChild(note);
        var text = new FrameworkElementFactory(typeof(StackPanel));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.Name)));
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        name.SetValue(TextBlock.FontSizeProperty, 12.0);
        var agent = new FrameworkElementFactory(typeof(TextBlock));
        agent.SetBinding(TextBlock.TextProperty, new Binding(nameof(Row.UserAgent)));
        agent.SetBinding(ToolTipProperty, new Binding(nameof(Row.UserAgent)));
        agent.SetValue(TextBlock.ForegroundProperty, muted);
        agent.SetValue(TextBlock.FontSizeProperty, 10.5);
        agent.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
        agent.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        text.AppendChild(name); text.AppendChild(agent);
        grid.AppendChild(text);
        return new DataTemplate { VisualTree = grid };
    }

    private static readonly DependencyProperty ToggleButtonIsChecked = System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty;

    private static DataTemplate GroupHeader()
    {
        var header = new FrameworkElementFactory(typeof(TextBlock));
        header.SetBinding(TextBlock.TextProperty, new Binding("Name"));
        header.SetValue(TextBlock.FontSizeProperty, 11.0);
        header.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        header.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(UiTheme.C("AccentText")));
        header.SetValue(MarginProperty, new Thickness(4, 10, 0, 4));
        return new DataTemplate { VisualTree = header };
    }
}
