using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>A saved workflow that can be scheduled.</summary>
public sealed record ScheduleWorkflow(string Id, string Name) { public override string ToString() => Name; }

/// <summary>
/// Creates or edits one workflow's schedule: which workflow, a plan for each day (off, a random number of
/// runs inside a window, or fixed times), spacing, and a live week preview that also shows the other
/// workflows' schedules. Saving plans today's runs around the time the other workflows have reserved.
/// </summary>
public sealed partial class ScheduleEditorWindow : Window
{
    private readonly CheckBox _previousRecipes = new() { Content = "Include Previous Recipe Versions When Matching", Margin = new Thickness(16, 10, 16, 10), ToolTip = "Only used when recipe matching is enabled for the workflow. Current versions are considered first." };
    private static readonly Brush MutedBrush = (Brush)Application.Current.Resources["Muted"];
    private static readonly Brush LineBrush = (Brush)Application.Current.Resources["Line"];
    private static readonly Brush Warning = (SolidColorBrush)Application.Current.Resources["Warning"], Problem = (SolidColorBrush)Application.Current.Resources["Error"], Good = (SolidColorBrush)Application.Current.Resources["Success"];
    private static SolidColorBrush Frozen(byte r, byte g, byte b) { var brush = new SolidColorBrush(Color.FromRgb(r, g, b)); brush.Freeze(); return brush; }

    /// <summary>One day's controls: on/off, random or fixed, and that mode's inputs.</summary>
    private sealed class DayRow
    {
        public DayOfWeek Day { get; }
        public Grid Root { get; } = new() { Margin = new Thickness(0, 0, 0, 2), MinHeight = 38 };
        public ToggleButton Active { get; }
        private readonly ComboBox _mode = new() { Width = 128, Margin = new Thickness(8, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBox _min = Box(40), _max = Box(40), _start = Box(56), _end = Box(56);
        private readonly TextBox _times = new() { MinWidth = 220, VerticalAlignment = VerticalAlignment.Center, ToolTip = "24-hour times separated by commas, for example 07:30, 12:15, 21:00" };
        private readonly StackPanel _random = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        private readonly DockPanel _fixed = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _off = new() { Text = "No runs", Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        public Button Copy { get; } = new() { Content = new FluentIcon { Data = (Geometry)Application.Current.Resources["Fi.copy_20_regular"], Size = 14 }, ToolTip = "Use this day's plan for every active day", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        public event Action? Changed;
        private bool _loading;
        private readonly bool _allowCopy;

        private static TextBox Box(double width) => new() { Width = width, VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center };
        private static TextBlock Word(string text) => new() { Text = text, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 7, 0) };

        public DayRow(DayOfWeek day, string label, bool canTurnOff)
        {
            Day = day;
            // A single-date row is always on: it keeps the look but is not clickable.
            Active = new ToggleButton { Content = label, Width = canTurnOff ? 56 : 86, MinHeight = 30, Padding = new Thickness(8, 4, 8, 4), VerticalAlignment = VerticalAlignment.Center, IsChecked = true, IsHitTestVisible = canTurnOff, Focusable = canTurnOff, ToolTip = canTurnOff ? "Turn this day on or off" : null };
            _allowCopy = canTurnOff;
            Active.SetResourceReference(FrameworkElement.StyleProperty, "ChoiceButton");
            // An always-visible icon button (no hover-only commands): compact, so seven of them do not crowd the plan.
            Copy.SetResourceReference(FrameworkElement.StyleProperty, "IconButton");
            System.Windows.Automation.AutomationProperties.SetName(Copy, $"Copy {label}'s plan to every active day");
            System.Windows.Automation.AutomationProperties.SetName(_mode, $"{label} run times");
            Root.Background = Brushes.Transparent;
            _mode.Items.Add(new ComboBoxItem { Content = "Random times", Tag = "random" });
            _mode.Items.Add(new ComboBoxItem { Content = "Fixed times", Tag = "fixed" });
            _mode.SelectedIndex = 0;
            foreach (var element in new UIElement[] { Word("Runs"), _min, Word("to"), _max, Word("between"), _start, Word("and"), _end }) _random.Children.Add(element);
            ((TextBlock)_random.Children[0]).Margin = new Thickness(0, 0, 7, 0);
            var at = Word("At"); at.Margin = new Thickness(0, 0, 7, 0); DockPanel.SetDock(at, Dock.Left);
            _fixed.Children.Add(at); _fixed.Children.Add(_times);
            for (var i = 0; i < 4; i++) Root.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            var content = new Grid(); content.Children.Add(_random); content.Children.Add(_fixed); content.Children.Add(_off);
            Grid.SetColumn(_mode, 1); Grid.SetColumn(content, 2); Grid.SetColumn(Copy, 3);
            Root.Children.Add(Active); Root.Children.Add(_mode); Root.Children.Add(content); Root.Children.Add(Copy);
            Active.Checked += (_, _) => { Refresh(); Notify(); }; Active.Unchecked += (_, _) => { Refresh(); Notify(); };
            _mode.SelectionChanged += (_, _) => { Refresh(); Notify(); };
            foreach (var box in new[] { _min, _max, _start, _end, _times }) box.TextChanged += (_, _) => Notify();
            // Typing only the lower number is the common case: keep "to" in step until it is edited separately.
            _min.LostFocus += (_, _) => { if (int.TryParse(_min.Text, out var low) && (!int.TryParse(_max.Text, out var high) || high < low)) _max.Text = _min.Text; };
            Load(new ScheduleDayRule { Day = day, RunsMin = 3, RunsMax = 5, StartTime = "09:00", EndTime = "21:00" }, active: true);
        }

        private void Notify() { if (!_loading) Changed?.Invoke(); }
        private string Mode => (_mode.SelectedItem as ComboBoxItem)?.Tag as string ?? "random";
        public bool IsActive => Active.IsChecked == true;

        private void Refresh()
        {
            var on = IsActive;
            _mode.Visibility = on ? Visibility.Visible : Visibility.Hidden;
            Copy.Visibility = !_allowCopy ? Visibility.Collapsed : on ? Visibility.Visible : Visibility.Hidden;
            _random.Visibility = on && Mode == "random" ? Visibility.Visible : Visibility.Collapsed;
            _fixed.Visibility = on && Mode == "fixed" ? Visibility.Visible : Visibility.Collapsed;
            _off.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        }

        public void Load(ScheduleDayRule rule, bool active)
        {
            _loading = true;
            try
            {
                Active.IsChecked = active;
                _mode.SelectedIndex = rule.Mode == "fixed" ? 1 : 0;
                _min.Text = rule.RunsMin.ToString(CultureInfo.InvariantCulture); _max.Text = rule.RunsMax.ToString(CultureInfo.InvariantCulture);
                _start.Text = rule.StartTime; _end.Text = rule.EndTime;
                _times.Text = string.Join(", ", rule.FixedTimes);
                Refresh();
            }
            finally { _loading = false; }
        }

        /// <summary>The rule as typed. Throws <see cref="InvalidDataException"/> naming the day and the problem.</summary>
        public ScheduleDayRule Read(DayOfWeek day, string label)
        {
            if (Mode == "fixed")
            {
                List<TimeOnly> times;
                try { times = ScheduleStore.ParseFixedTimes(_times.Text.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries)); }
                catch (InvalidDataException ex) { throw new InvalidDataException($"{label}: {ex.Message}"); }
                // Keep the random inputs with the rule, so switching the mode back restores them.
                return new ScheduleDayRule { Day = day, Mode = "fixed", FixedTimes = times.Select(time => time.ToString("HH:mm", CultureInfo.InvariantCulture)).ToList(), RunsMin = times.Count, RunsMax = times.Count };
            }
            if (!int.TryParse(_min.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var min) || !int.TryParse(_max.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var max))
                throw new InvalidDataException($"{label}: enter whole numbers of runs, for example 3 to 5.");
            if (min < 1 || max < min || max > 10000) throw new InvalidDataException($"{label}: runs must be at least 1, and the first number cannot be larger than the second.");
            string Time(TextBox box) => TimeOnly.TryParseExact(box.Text.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                ? time.ToString("HH:mm", CultureInfo.InvariantCulture) : throw new InvalidDataException($"{label}: '{box.Text.Trim()}' is not a 24-hour time such as 09:00 or 17:30.");
            var rule = new ScheduleDayRule { Day = day, Mode = "random", RunsMin = min, RunsMax = max, StartTime = Time(_start), EndTime = Time(_end) };
            if (TimeOnly.Parse(rule.EndTime, CultureInfo.InvariantCulture) <= TimeOnly.Parse(rule.StartTime, CultureInfo.InvariantCulture))
                throw new InvalidDataException($"{label}: the end time must be later than the start time on the same day.");
            return rule;
        }

        public void CopyFrom(DayRow source)
        {
            _loading = true;
            try
            {
                _mode.SelectedIndex = source._mode.SelectedIndex;
                _min.Text = source._min.Text; _max.Text = source._max.Text; _start.Text = source._start.Text; _end.Text = source._end.Text; _times.Text = source._times.Text;
                Refresh();
            }
            finally { _loading = false; }
        }
    }

    private readonly WorkflowSchedule? _existing;
    private readonly IReadOnlyList<WorkflowSchedule> _others;
    private readonly Func<string?>? _turnOnBlocker;
    private readonly RandomDailyScheduler _planner = new();
    private readonly PasswordBox _workflowPassword = new();
    private readonly CheckBox _rememberWorkflowKey = new() { Content="Save The Decrypt Key Locally" };
    private readonly ComboBox _workflow = new() { MinHeight = 30 };
    private readonly RadioButton _weekly = new() { Content = "Every Week", GroupName = "repeat", IsChecked = true, Margin = new Thickness(0, 0, 8, 0) };
    private readonly RadioButton _once = new() { Content = "One Date Only", GroupName = "repeat" };
    private readonly DatePicker _date = new() { Width = 150, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly List<DayRow> _rows = new();
    private readonly DayRow _onceRow = new(DayOfWeek.Monday, "That day", canTurnOff: false);
    private readonly StackPanel _weekPanel = new(), _oncePanel = new();
    // Random days (0.20.2): run on N of the ticked days, a different set every week.
    private readonly CheckBox _randomDays = new() { Content = "Randomize Days", VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "Run on only some of the ticked days, chosen at random: a different set of days every week." };
    private readonly ComboBox _randomCount = new() { Width = 56, Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _randomOf = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _randomPreview = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) };
    private int _randomSeed;
    private bool _updatingRandom;
    private readonly TextBox _gap = new() { Width = 56, HorizontalContentAlignment = HorizontalAlignment.Center }, _reserve = new() { Width = 56, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly ComboBox _retries = new() { Width = 56, HorizontalContentAlignment = HorizontalAlignment.Center };
    private readonly CheckBox _clockChange = new() { Content = "A time in the hour skipped when the clocks go forward runs once at the next valid time", Margin = new Thickness(0, 10, 0, 0), IsChecked = true,
        ToolTip = "On (recommended): for example 01:30 on the spring clock-change night runs at 02:00, and the adjustment is logged. Off: that run is skipped." };
    private readonly CheckBox _stopOn = new() { Content = "Stop On", VerticalAlignment = VerticalAlignment.Center, ToolTip = "Run up to and including this day, then switch the schedule off by itself." };
    private readonly DatePicker _stopDate = new() { Width = 150, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _suggestion = new() { Foreground = MutedBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
    private readonly CheckBox _enabled = new() { Content = "Turn This Schedule On", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly WeekTimeline _timeline = new() { Margin = new Thickness(0, 6, 0, 4) };
    private readonly WrapPanel _legend = new() { Margin = new Thickness(76, 0, 0, 0) };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _notes = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Problem, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(200) };

    public WorkflowSchedule? Result { get; private set; }

    /// <param name="workflows">The workflows that can be chosen. When editing, only the schedule's own workflow.</param>
    /// <param name="existing">The schedule being edited, or null for a new one.</param>
    /// <param name="others">Every other schedule, used for the preview and to keep runs from coinciding.</param>
    /// <param name="turnOnBlocker">Returns why a schedule cannot be turned on right now, or null when it can.</param>
    public ScheduleEditorWindow(IReadOnlyList<ScheduleWorkflow> workflows, WorkflowSchedule? existing, IReadOnlyList<WorkflowSchedule> others,
        Func<string?>? turnOnBlocker = null, string? selectedWorkflowId = null)
    {
        _existing = existing; _others = others; _turnOnBlocker = turnOnBlocker;
        SetResourceReference(StyleProperty, typeof(Window));
        Title = existing == null ? "AutoWeaver · New Schedule" : "AutoWeaver · Edit Schedule";
        Width = 880; Height = 860; MinWidth = 760; MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;

        var panel = new StackPanel { Margin = new Thickness(26, 20, 26, 12) };
        panel.Children.Add(UiTheme.WorkspaceHeader("calendar_clock_20_regular", existing == null ? "New Schedule" : "Edit Schedule",
            "Choose a workflow and set the days and times it should run. AutoWeaver keeps runs apart."));

        panel.Children.Add(Section("1", "Workflow"));
        _workflow.ItemsSource = workflows;
        _workflow.SelectedItem = workflows.FirstOrDefault(w => w.Id == (existing?.WorkflowId ?? selectedWorkflowId)) ?? workflows.FirstOrDefault();
        _workflow.IsEnabled = existing == null && workflows.Count > 1;
        panel.Children.Add(_workflow);
        var protection = new StackPanel();
        protection.Children.Add(UiTheme.IconLabel("lock_closed_20_regular","Encrypted Workflow"));
        protection.Children.Add(UiTheme.Help("Enter the password if no key is saved. It stays protected for this schedule unless you allow all runs under this Windows account to use it. Leave blank to keep an existing key."));
        System.Windows.Automation.AutomationProperties.SetName(_workflowPassword,"Workflow Password");
        _workflowPassword.Margin=new Thickness(0,0,0,8);
        protection.Children.Add(_workflowPassword);
        protection.Children.Add(_rememberWorkflowKey);
        var protectedWorkflow = Boxed(protection, new Thickness(14,12,14,12));
        protectedWorkflow.Margin = new Thickness(0,10,0,0);
        panel.Children.Add(protectedWorkflow);

        panel.Children.Add(Section("2", "Days And Runs"));
        var repeat = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        foreach (var choice in new[] { _weekly, _once }) { choice.SetResourceReference(StyleProperty, "ChoiceButton"); repeat.Children.Add(choice); }
        repeat.Children.Add(_date);
        panel.Children.Add(repeat);

        var quick = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        quick.Children.Add(new TextBlock { Text = "Quick Select", Foreground = MutedBrush, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        void Quick(string text, Func<DayOfWeek, bool> include)
        {
            var button = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0) }; button.SetResourceReference(StyleProperty, "Small");
            button.Click += (_, _) => { foreach (var row in _rows) row.Active.IsChecked = include(row.Day); };
            quick.Children.Add(button);
        }
        Quick("Every Day", _ => true);
        Quick("Weekdays", day => day is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
        Quick("Weekend", day => day is DayOfWeek.Saturday or DayOfWeek.Sunday);
        Quick("None", _ => false);
        _weekPanel.Children.Add(quick);
        var random = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var randomRow = new WrapPanel();
        randomRow.Children.Add(_randomDays);
        randomRow.Children.Add(new TextBlock { Text = "How many days each week:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 0, 0) });
        randomRow.Children.Add(_randomCount);
        randomRow.Children.Add(_randomOf);
        System.Windows.Automation.AutomationProperties.SetName(_randomCount, "How many days each week");
        random.Children.Add(randomRow); random.Children.Add(_randomPreview);
        var randomOptions = Boxed(random, new Thickness(12, 8, 10, 8));
        randomOptions.Margin = new Thickness(0,0,0,8);
        _weekPanel.Children.Add(randomOptions);
        var days = new StackPanel();
        foreach (var day in ScheduleText.WeekOrder)
        {
            var row = new DayRow(day, ScheduleText.Short(day), canTurnOff: true);
            row.Changed += QueueRefresh;
            row.Copy.Click += (_, _) => { foreach (var other in _rows.Where(other => other != row && other.IsActive)) other.CopyFrom(row); QueueRefresh(); };
            _rows.Add(row); days.Children.Add(row.Root);
        }
        _weekPanel.Children.Add(Boxed(days, new Thickness(12, 8, 10, 8)));
        _onceRow.Changed += QueueRefresh;
        _oncePanel.Children.Add(Boxed(_onceRow.Root, new Thickness(12, 8, 10, 8)));
        panel.Children.Add(_weekPanel); panel.Children.Add(_oncePanel);
        panel.Children.Add(Hint("Random times: the number of runs is drawn afresh each day from your range, and the times are spread across the window. Fixed times: one run at each listed time; a run that cannot start within 30 minutes of its time is marked missed, unless it is waiting for a longer run to finish, in which case it starts straight after that run."));

        panel.Children.Add(Section("3", "Spacing And Retries"));
        var spacing = new Grid();
        spacing.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); spacing.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); spacing.ColumnDefinitions.Add(new ColumnDefinition());
        spacing.RowDefinitions.Add(new RowDefinition()); spacing.RowDefinitions.Add(new RowDefinition()); spacing.RowDefinitions.Add(new RowDefinition()); spacing.RowDefinitions.Add(new RowDefinition());
        void Field(int row, string label, Control box, string tip, UIElement? extra, string unit = "minutes")
        {
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), ToolTip = tip };
            var input = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
            box.ToolTip = tip; input.Children.Add(box);
            input.Children.Add(new TextBlock { Text = unit, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0) });
            Grid.SetRow(text, row); Grid.SetRow(input, row); Grid.SetColumn(input, 1);
            spacing.Children.Add(text); spacing.Children.Add(input);
            if (extra != null) { Grid.SetRow(extra, row); Grid.SetColumn(extra, 2); spacing.Children.Add(extra); }
        }
        var suggestion = new StackPanel { Orientation = Orientation.Horizontal };
        var use = new Button { Content = "Use", Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) }; use.SetResourceReference(StyleProperty, "Small");
        suggestion.Children.Add(_suggestion); suggestion.Children.Add(use);
        Field(0, "Time Reserved For Each Run", _reserve, "How long one run usually takes. Other workflows are not planned in this time after each run, and this workflow's own runs are at least this far apart.", suggestion);
        Field(1, "Minimum Gap Between Its Runs", _gap, "Extra spacing between this workflow's own runs. 0 uses only the reserved time.", null);
        for (var count = 0; count <= ScheduledRunRetry.MaximumRetries; count++) _retries.Items.Add(count);
        Field(2, "Retries If A Run Fails", _retries,
            "How many times a failed run starts again from step 1 straight away, with a fresh browser and VPN. 0 stops at the first failure. Default: 3.",
            Hint($"Default {ScheduledRunRetry.DefaultRetries}. Recovery is bounded by the error timeout below; later runs stay enabled."), unit: "retries");
        // Stop date: the schedule runs up to and including this day, then turns itself off.
        var stopLabel = new TextBlock { Text = "End the schedule", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        // The controls span the hint column too, so this row never widens the column the other rows line up on.
        var stopInput = new DockPanel { Margin = new Thickness(0, 3, 0, 3), LastChildFill = true };
        DockPanel.SetDock(_stopOn, Dock.Left); DockPanel.SetDock(_stopDate, Dock.Left);
        var stopHint = Hint("Runs up to and including that day, then switches itself off.");
        stopHint.Margin = new Thickness(12, 0, 0, 0); stopHint.VerticalAlignment = VerticalAlignment.Center;
        stopInput.Children.Add(_stopOn); stopInput.Children.Add(_stopDate); stopInput.Children.Add(stopHint);
        Grid.SetRow(stopLabel, 3); Grid.SetRow(stopInput, 3); Grid.SetColumn(stopInput, 1); Grid.SetColumnSpan(stopInput, 2);
        spacing.Children.Add(stopLabel); spacing.Children.Add(stopInput);
        spacing.RowDefinitions.Add(new RowDefinition());
        _clockChange.SetResourceReference(ForegroundProperty, "Text");
        Grid.SetRow(_clockChange, 4); Grid.SetColumn(_clockChange, 0); Grid.SetColumnSpan(_clockChange, 3);
        spacing.Children.Add(_clockChange);
        _clockChange.Checked += (_, _) => QueueRefresh(); _clockChange.Unchecked += (_, _) => QueueRefresh();
        _stopOn.Checked += (_, _) => { _stopDate.IsEnabled = true; QueueRefresh(); }; _stopOn.Unchecked += (_, _) => { _stopDate.IsEnabled = false; QueueRefresh(); };
        _stopDate.SelectedDateChanged += (_, _) => QueueRefresh();
        panel.Children.Add(Boxed(spacing, new Thickness(16, 10, 16, 10)));

        panel.Children.Add(RuntimePanel());
        panel.Children.Add(_previousRecipes);
        panel.Children.Add(Section("4", "The Week Ahead"));
        var ahead = new StackPanel(); ahead.Children.Add(_timeline); ahead.Children.Add(_legend); ahead.Children.Add(_summary); ahead.Children.Add(_notes);
        panel.Children.Add(Boxed(ahead, new Thickness(12, 10, 16, 12)));

        panel.Children.Add(Section("5", "AI Recovery Mode"));
        panel.Children.Add(Boxed(AiRecoveryPanel(), new Thickness(16, 12, 16, 12)));

        var footer = new DockPanel { Margin = new Thickness(26, 10, 26, 18), LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var save = new Button { Content = UiTheme.IconLabel("save_20_regular","Save Schedule"), IsDefault = true }; save.SetResourceReference(StyleProperty, "Primary");
        System.Windows.Automation.AutomationProperties.SetName(save,"Save Schedule");
        save.Click += (_, _) => Save();
        buttons.Children.Add(cancel); buttons.Children.Add(save);
        DockPanel.SetDock(buttons, Dock.Right); DockPanel.SetDock(_enabled, Dock.Left);
        footer.Children.Add(buttons); footer.Children.Add(_enabled); footer.Children.Add(new Border { Child = _status, Margin = new Thickness(16, 0, 0, 0) });
        var layout = new DockPanel();
        var footerBorder = new Border { Background = UiTheme.Chrome, Child = footer, BorderBrush = LineBrush, BorderThickness = new Thickness(0, 1, 0, 0) };
        DockPanel.SetDock(footerBorder, Dock.Bottom); layout.Children.Add(footerBorder);
        layout.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;

        LoadExisting();
        if (ScheduleConflicts.SuggestedReserveMinutes(existing ?? new WorkflowSchedule()) is { } suggested)
        {
            _suggestion.Text = $"Its recent runs suggest {suggested} minutes.";
            use.Visibility = Visibility.Visible; use.Click += (_, _) => _reserve.Text = suggested.ToString(CultureInfo.InvariantCulture);
        }
        else _suggestion.Text = "After a few runs, AutoWeaver suggests this from how long they took.";
        _weekly.Checked += (_, _) => { UpdateRepeat(); QueueRefresh(); }; _once.Checked += (_, _) => { UpdateRepeat(); QueueRefresh(); };
        _date.SelectedDateChanged += (_, _) => QueueRefresh();
        _randomDays.Checked += (_, _) => QueueRefresh(); _randomDays.Unchecked += (_, _) => QueueRefresh();
        _randomCount.SelectionChanged += (_, _) => { if (!_updatingRandom) QueueRefresh(); };
        _gap.TextChanged += (_, _) => QueueRefresh(); _reserve.TextChanged += (_, _) => QueueRefresh();
        _workflow.SelectionChanged += (_, _) => QueueRefresh();
        _refresh.Tick += (_, _) => { _refresh.Stop(); RefreshPreview(); };
        Closed += (_, _) => _refresh.Stop();
        UpdateRepeat(); UpdateRandomDays(); RefreshPreview();
        if (_workflow.SelectedItem == null) { _status.Text = "Save a workflow with at least one enabled step first."; save.IsEnabled = false; }
    }

    private static FrameworkElement Section(string number, string title)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 20, 0, 9) };
        row.Children.Add(new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(7), Background = UiTheme.BackgroundFor(UiStatus.Accent), Margin = new Thickness(0, 0, 9, 0),
            Child = new TextBlock { Text = number, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = UiTheme.AccentText, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        });
        row.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }
    private static Border Boxed(UIElement child, Thickness padding)
    {
        var card = new Border { Child = child };
        card.SetResourceReference(StyleProperty, "Card");
        card.Padding = padding;
        return card;
    }
    private static TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(0, 4, 0, 0) };

    private void UpdateRepeat()
    {
        var once = _once.IsChecked == true;
        _weekPanel.Visibility = once ? Visibility.Collapsed : Visibility.Visible;
        _oncePanel.Visibility = _date.Visibility = once ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadExisting()
    {
        var schedule = _existing;
        _gap.Text = (schedule?.MinimumGapMinutes ?? 0).ToString(CultureInfo.InvariantCulture);
        _reserve.Text = (schedule is { ReserveMinutes: > 0 } ? schedule.ReserveMinutes : 15).ToString(CultureInfo.InvariantCulture);
        _retries.SelectedItem = ScheduledRunRetry.RetriesOf(schedule);
        _stopOn.IsChecked = schedule?.EndDate != null;
        _clockChange.IsChecked = schedule?.RunSkippedTimesAfterClockChange ?? true;
        _previousRecipes.IsChecked = schedule?.IncludePreviousRecipeVersions ?? false;
        _stopDate.IsEnabled = schedule?.EndDate != null;
        _stopDate.SelectedDate = (schedule?.EndDate ?? DateOnly.FromDateTime(DateTime.Today.AddDays(30))).ToDateTime(TimeOnly.MinValue);
        // A schedule paused for review after a failed or stopped run (0.20.6): editing it is the review, so the editor opens
        // with it switched on, and says so. Saving it on clears the pause and plans today again from the new settings.
        _enabled.IsChecked = schedule == null || schedule.Enabled || schedule.NeedsReview;
        _date.SelectedDate = schedule?.SpecificDate?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Today.AddDays(1);
        _randomSeed = schedule?.RandomDaysSeed is > 0 and var seed ? seed : Random.Shared.Next(1, int.MaxValue);
        _randomDays.IsChecked = schedule?.RandomDays != null;
        if (schedule?.RandomDays is int randomCount) { _randomCount.Items.Clear(); _randomCount.Items.Add(randomCount); _randomCount.SelectedItem = randomCount; }
        if (schedule == null) return;
        if (schedule.Recurrence == "date")
        {
            _once.IsChecked = true;
            if (schedule.RuleFor(schedule.SpecificDate ?? default) is { } only) _onceRow.Load(only, active: true);
            return;
        }
        // Rules depend only on the weekday here, so any week shows them all. Older schedules have one shared rule.
        var monday = new DateOnly(2024, 1, 1);
        foreach (var row in _rows)
        {
            var rule = schedule.TickedRuleFor(monday.AddDays(((int)row.Day + 6) % 7));
            if (rule != null) row.Load(rule, active: true); else row.Active.IsChecked = false;
        }
    }

    private void QueueRefresh() { _status.Text = ""; UpdateRandomDays(); _refresh.Stop(); _refresh.Start(); }

    /// <summary>The count choices follow the ticked days (1 to one fewer than them); the preview shows the next weeks' days.</summary>
    private void UpdateRandomDays()
    {
        if (_updatingRandom) return;
        _updatingRandom = true;
        try
        {
            var ticked = _rows.Where(row => row.IsActive).Select(row => row.Day).ToList();
            var keep = _randomCount.SelectedItem as int? ?? Math.Max(1, (ticked.Count + 1) / 2);
            var choices = Enumerable.Range(1, Math.Max(0, ticked.Count - 1)).ToList();
            if (!_randomCount.Items.Cast<int>().SequenceEqual(choices))
            {
                _randomCount.Items.Clear();
                foreach (var choice in choices) _randomCount.Items.Add(choice);
            }
            _randomCount.SelectedItem = choices.Count == 0 ? null : Math.Clamp(keep, 1, choices[^1]);
            var possible = ticked.Count >= 2;
            _randomDays.IsEnabled = possible || _randomDays.IsChecked == true;
            _randomCount.IsEnabled = possible && _randomDays.IsChecked == true;
            _randomOf.Text = $"of the {ticked.Count} ticked {(ticked.Count == 1 ? "day" : "days")}, a different set every week";
            _randomOf.Foreground = _randomCount.IsEnabled ? (Brush)Application.Current.Resources["Text"] : MutedBrush;
            if (_randomDays.IsChecked != true) { _randomPreview.Text = "Off: every ticked day runs every week."; _randomPreview.Foreground = MutedBrush; return; }
            if (!possible) { _randomPreview.Text = "Tick at least two days to choose from."; _randomPreview.Foreground = Problem; return; }
            var count = (int)_randomCount.SelectedItem!;
            var sample = new WorkflowSchedule { Recurrence = "weekly", Weekdays = ticked, Days = ticked.Select(day => new ScheduleDayRule { Day = day }).ToList(), RandomDays = count, RandomDaysSeed = _randomSeed };
            var today = DateOnly.FromDateTime(DateTime.Today);
            var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
            string Week(int offset) => string.Join(", ", RandomWeekDays.For(sample, monday.AddDays(7 * offset), count).Select(ScheduleText.Short));
            _randomPreview.Text = $"This week: {Week(0)}  ·  Next week: {Week(1)}  ·  The week after: {Week(2)}";
            _randomPreview.Foreground = MutedBrush;
        }
        finally { _updatingRandom = false; }
    }

    /// <summary>The settings as typed, without any run times. Throws with a message that names what to fix.</summary>
    private WorkflowSchedule ReadSettings()
    {
        if (_workflow.SelectedItem is not ScheduleWorkflow choice) throw new InvalidDataException("Choose a workflow.");
        var draft = _existing != null ? Clone(_existing) : new WorkflowSchedule { WorkflowId = choice.Id };
        draft.WorkflowName = choice.Name; draft.Unattended = true;
        if (!int.TryParse(_reserve.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var reserve) || reserve is < 1 or > 720)
            throw new InvalidDataException("Time reserved for each run must be between 1 and 720 minutes.");
        if (!int.TryParse(_gap.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var gap) || gap is < 0 or > 1440)
            throw new InvalidDataException("Minimum gap must be between 0 and 1440 minutes.");
        draft.ReserveMinutes = reserve; draft.MinimumGapMinutes = gap;
        ReadRuntime(draft);
        draft.Retries = _retries.SelectedItem is int retries ? retries : ScheduledRunRetry.DefaultRetries;
        if (_stopOn.IsChecked == true)
        {
            if (_stopDate.SelectedDate is not DateTime stop) throw new InvalidDataException("Choose the day the schedule should stop on.");
            var end = DateOnly.FromDateTime(stop);
            if (end < DateOnly.FromDateTime(DateTime.Today)) throw new InvalidDataException("The stop date has already passed. Choose today or a later day.");
            draft.EndDate = end;
        }
        else draft.EndDate = null;
        draft.RunSkippedTimesAfterClockChange = _clockChange.IsChecked == true;
        draft.IncludePreviousRecipeVersions = _previousRecipes.IsChecked == true;
        if (_once.IsChecked == true)
        {
            if (_date.SelectedDate is not DateTime picked) throw new InvalidDataException("Choose the date.");
            var date = DateOnly.FromDateTime(picked);
            draft.Recurrence = "date"; draft.SpecificDate = date; draft.Weekdays = new();
            draft.Days = [_onceRow.Read(date.DayOfWeek, "That day")];
        }
        else
        {
            var rules = _rows.Where(row => row.IsActive).Select(row => row.Read(row.Day, ScheduleText.Short(row.Day))).ToList();
            if (rules.Count == 0) throw new InvalidDataException("Turn on at least one day.");
            draft.Recurrence = "weekly"; draft.SpecificDate = null; draft.Weekdays = rules.Select(rule => rule.Day).ToList(); draft.Days = rules;
        }
        // The seed is kept with the schedule only once random days is used (a schedule without it stays exactly as it was).
        if (_once.IsChecked == true || _randomDays.IsChecked != true) draft.RandomDays = null;
        else
        {
            if (draft.Weekdays.Count < 2) throw new InvalidDataException("Random days needs at least two days ticked to choose from.");
            if (_randomCount.SelectedItem is not int count) throw new InvalidDataException("Choose how many days should run each week.");
            draft.RandomDays = count; draft.RandomDaysSeed = _randomSeed;
        }
        ScheduleRuntime.ValidateGap(draft);
        foreach (var rule in draft.Days) ScheduleStore.ValidateRule(rule, ScheduleStore.EffectiveGapMinutes(draft));
        draft.AiRecovery = ReadAiRecovery();
        return draft;
    }

    /// <summary>What the user configured, independent of plan state: two schedules with the same key behave the same.</summary>
    private static string SettingsKey(WorkflowSchedule schedule) => SchedulePlanKey.Of(schedule);

    private Func<DateOnly, IReadOnlyList<BusyRange>> Reserved(WorkflowSchedule draft) =>
        date => ScheduleConflicts.Reserved(_others.Where(other => other.Id != draft.Id), date, _planner.TimeZone);

    /// <summary>The conflict manager's verdict (0.21): why this schedule cannot be on alongside the schedules already on.</summary>
    private IReadOnlyList<string> Clashes(WorkflowSchedule draft, DateOnly today) =>
        ScheduleConflictManager.Check(draft, _others.Where(other => other.Id != draft.Id), today);

    private void RefreshPreview()
    {
        var zone = _planner.TimeZone; var now = DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var others = _others.Where(other => other.Enabled).ToList();
        WorkflowSchedule? draft = null; string? problem = null;
        try
        {
            draft = ReadSettings();
            // The preview shows the rules, not today's drawn times: those are generated when the schedule is saved.
            draft.Enabled = true; draft.PlanDate = null; draft.PlanStartsAt = draft.PlanEndsAt = null; draft.Slots = new(); draft.History = new();
        }
        catch (InvalidDataException ex) { problem = ex.Message; }
        var shown = draft == null ? others : others.Where(other => other.Id != draft.Id).Append(draft).ToList();
        var order = shown.OrderBy(schedule => schedule.WorkflowName, StringComparer.CurrentCultureIgnoreCase).Select(schedule => schedule.Id).ToList();
        _timeline.Show(ScheduleForecast.Build(shown, today, 7, zone), order, today, 7, zone, now, draft?.Id);
        _legend.Children.Clear();
        foreach (var schedule in shown.OrderBy(schedule => schedule.WorkflowName, StringComparer.CurrentCultureIgnoreCase))
            _legend.Children.Add(LegendItem(ReferenceEquals(schedule, draft) && others.Any(other => other.WorkflowId == schedule.WorkflowId) ? schedule.WorkflowName + " · this schedule" : ScheduleText.Name(schedule, shown),
                WeekTimeline.ColorFor(order, schedule.Id), draft == null || schedule.Id == draft.Id));
        if (draft == null) { _summary.Text = problem; _summary.Foreground = Problem; _notes.Text = ""; return; }
        _summary.Foreground = (Brush)Application.Current.Resources["Text"];
        _summary.Text = ScheduleText.Summary(draft);
        var notes = new List<string>();
        var gapMinutes = ScheduleStore.EffectiveGapMinutes(draft);
        foreach (var rule in draft.Days.Where(rule => rule.Mode == "random" && gapMinutes > 0))
        {
            var window = (TimeOnly.Parse(rule.EndTime, CultureInfo.InvariantCulture) - TimeOnly.Parse(rule.StartTime, CultureInfo.InvariantCulture)).TotalMinutes;
            var fits = (int)Math.Ceiling(window / gapMinutes);
            if (rule.RunsMax > fits)
                notes.Add($"{(draft.Recurrence == "date" ? "That day" : ScheduleText.Short(rule.Day))}: only about {fits} runs fit between {rule.StartTime} and {rule.EndTime} at {gapMinutes}-minute spacing. Higher numbers are trimmed on the day.");
        }
        // The conflict manager (0.21): a clash with a schedule that is on keeps this one from being turned on.
        var clashes = Clashes(draft, today);
        if (clashes.Count > 0) notes.Add("Clashes, so it cannot be turned on:\n• " + string.Join("\n• ", clashes));
        var warnings = notes.Count;
        if (others.Any(other => other.Id != draft.Id) && notes.Count == 0)
            notes.Add("No clashes with the other schedules. Random run times are drawn around them each day, and a run that takes longer than planned makes the next one wait and start straight after it.");
        if (TodayNote(_existing, draft, today) is { } todayNote) notes.Add(todayNote);
        if (_existing is { Enabled: false, NeedsReview: true } paused)
            notes.Add($"Paused for review: {paused.PauseReason} Saving with \"Turn this schedule on\" ticked clears this and plans the rest of today from these settings.");
        _notes.Foreground = clashes.Count > 0 ? Problem : warnings == 0 ? Good : Warning;
        _notes.Text = string.Join("\n", notes);
    }

    /// <summary>
    /// What saving does to today when runs already happened today (0.20.6 rule, RandomDailyScheduler.Reconcile): for random
    /// times only runs that succeeded or are running count toward today's number; failed, cancelled, interrupted and missed
    /// runs never do. Fixed times: each listed time still ahead runs once. Null when nothing has happened today.
    /// </summary>
    internal static string? TodayNote(WorkflowSchedule? existing, WorkflowSchedule draft, DateOnly today)
    {
        if (existing?.PlanDate != today) return null;
        var done = existing.Slots.Count(slot => slot.CountsTowardDay);
        var other = existing.Slots.Count(slot => slot.Status != ScheduledRunStatus.Pending && !slot.CountsTowardDay);
        if (done == 0 && other == 0) return null;
        var rule = draft.RuleFor(today);
        var ignored = other == 0 ? "" : $" {other} earlier {(other == 1 ? "run" : "runs")} today that did not succeed {(other == 1 ? "does" : "do")} not count.";
        if (rule == null) return "Today is not a run day under these settings, so nothing more runs today." + ignored;
        if (rule.Mode == "fixed") return "Today: each listed time still ahead runs once, whatever ran earlier today." + ignored;
        if (done == 0) return "Today: no run has succeeded yet, so today's full number of runs is planned in what is left of the window." + ignored;
        var runs = done == 1 ? "1 run has" : $"{done} runs have";
        if (rule.RunsMax <= done) return $"Today: {runs} already succeeded or {(done == 1 ? "is" : "are")} running, which meets today's count, so nothing more runs today." + ignored;
        var left = rule.RunsMin == rule.RunsMax || rule.RunsMin <= done ? $"up to {rule.RunsMax - done}" : $"{rule.RunsMin - done} to {rule.RunsMax - done}";
        return $"Today: {runs} already succeeded or {(done == 1 ? "is" : "are")} running and count toward today's total, so {left} more run today, in what is left of the window." + ignored;
    }

    internal static FrameworkElement LegendItem(string name, Color color, bool strong)
    {
        var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 14, 2), Opacity = strong ? 1 : .55 };
        item.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(4.5), Background = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        item.Children.Add(new TextBlock { Text = name, FontSize = 11, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis });
        return item;
    }

    /// <summary>The schedule to save: the typed settings, with today's run times generated when it is on.</summary>
    internal WorkflowSchedule BuildResult(DateTimeOffset now)
    {
        var draft = ReadSettings();
        var unchanged = _existing != null && SettingsKey(_existing) == SettingsKey(draft);
        // The schedule-wide fields follow the new settings (today's rule replaces them when today is planned again).
        if (!unchanged) ScheduleStore.ApplyRule(draft, draft.Days[0], draft.Days[0].RunsMin);
        draft.Enabled = _enabled.IsChecked == true;
        if (!draft.Enabled)
        {
            // Unticked after a review pause: the user chose to keep it off, so it is simply off now.
            if (string.IsNullOrEmpty(draft.PauseReason) || draft.NeedsReview) draft.PauseReason = "Turned off.";
            draft.NeedsReview = false; ScheduleStore.Validate(draft); return draft;
        }
        draft.PauseReason = null; draft.NeedsReview = false;
        // The conflict manager (0.21): it cannot be on while it clashes with a schedule that is on.
        if (Clashes(draft, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _planner.TimeZone).DateTime)) is { Count: > 0 } clashes)
            throw new InvalidDataException(ScheduleConflictManager.Refusal(clashes) + " Or untick \"Turn this schedule on\" to save it switched off.");
        // Changed settings apply straight away, and so does turning the schedule back on (times that slipped into the past
        // while it was off are not run late). Today is reconciled, not started again: runs already started today count
        // toward today's total, and only the runs that have not started are drawn again from now. The Server Worker does
        // the same on its own copy when this is saved, so a copy that is out of date here cannot add runs.
        if (!unchanged || _existing?.Enabled != true || draft.Slots.Any(slot => slot.Status == ScheduledRunStatus.Pending && slot.DueAt < now))
            _planner.Reconcile(draft, now, Reserved(draft));
        else _planner.EnsurePlan(draft, now, Reserved(draft));
        if (!draft.Enabled) throw new InvalidDataException(draft.PauseReason ?? "This schedule has no runs left.");
        return draft;
    }

    private void Save()
    {
        try
        {
            if (_enabled.IsChecked == true && _turnOnBlocker?.Invoke() is { } blocker) { _status.Text = blocker; return; }
            Result = BuildResult(DateTimeOffset.Now);
            var files=new WorkflowStore();
            var source=new WorkflowReferences(files.DirectoryPath).Read().FirstOrDefault(w=>w.Id==Result.WorkflowId)?.Path;
            if(source!=null && WorkflowKeys.IsEncrypted(source))
            {
                if(_workflowPassword.Password.Length>0) WorkflowDatabase.Unlock(source,_workflowPassword.Password,true,_rememberWorkflowKey.IsChecked==true?null:Result.Id);
                if(Result.Enabled && !WorkflowKeys.HasSchedule(source,Result.Id)) throw new InvalidDataException("Enter the password to authorize unattended runs of this encrypted workflow.");
            }
            _workflowPassword.Clear();DialogResult = true;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException) { _status.Text = ex.Message; }
    }

    private static WorkflowSchedule Clone(WorkflowSchedule schedule) => JsonSerializer.Deserialize<WorkflowSchedule>(JsonSerializer.Serialize(schedule))!;
}
