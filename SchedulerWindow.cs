using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>What the scheduler needs from the studio: the schedules, the workflow library, and persistence.</summary>
public interface ISchedulerHost
{
    IReadOnlyList<WorkflowSchedule> Schedules { get; }
    /// <summary>Saved workflows that have at least one enabled step.</summary>
    IReadOnlyList<ScheduleWorkflow> Workflows();
    string? CurrentWorkflowId { get; }
    /// <summary>Re-reads run state (times, outcomes) from the server worker.</summary>
    void Refresh();
    /// <summary>Saves one workflow's schedule, replacing any earlier one. Throws with a readable message on failure.</summary>
    void Save(WorkflowSchedule schedule);
    void Delete(WorkflowSchedule schedule);
    Workflow? LoadWorkflow(string workflowId);
    /// <summary>Adds a workflow to the library under its own ID, replacing a workflow with the same ID.</summary>
    void ImportWorkflow(Workflow workflow);
    void Log(string message);
    /// <summary>The Server Worker job carrying this schedule's current run, running or paused (0.20.5), as of the last Refresh; null when none.</summary>
    BackgroundJob? ActiveRun(WorkflowSchedule schedule) => null;
    /// <summary>Asks the run to pause before its next step. Throws with a readable message when it cannot.</summary>
    void PauseRun(BackgroundJob job) => throw new InvalidOperationException("Pausing a run needs the Server Worker.");
    /// <summary>Continues a paused run with the step it paused before (or withdraws a pause not yet taken).</summary>
    void ResumeRun(BackgroundJob job) => throw new InvalidOperationException("Resuming a run needs the Server Worker.");
    /// <summary>Stops the run (paused or not); its browser closes.</summary>
    void StopRun(BackgroundJob job) => throw new InvalidOperationException("Stopping a run needs the Server Worker.");
    /// <summary>The longest a run may stay paused before it is stopped and its browser closed; null when unknown.</summary>
    TimeSpan? PauseLimit => null;
    void SetPauseLimit(TimeSpan limit) => throw new InvalidOperationException("The longest pause is kept by the Server Worker.");
    /// <summary>The Server Worker's status as of the last Refresh (0.20.6 diagnostics); null when unknown.</summary>
    BackgroundWorkerStatus? WorkerStatus => null;
    /// <summary>Whether the Server Worker's queue holds this schedule (as of the last Refresh); null when unknown.</summary>
    bool? InWorkerQueue(WorkflowSchedule schedule) => null;
}

/// <summary>
/// The scheduler: every workflow's schedule as a card, the upcoming runs across all of them on one week
/// timeline, and the actions (new, edit, on/off, delete, import, export). A workflow may have several schedules (0.21).
/// </summary>
public sealed class SchedulerWindow : Window
{
    /// <summary>Replaced by UI checks so they never touch the real Task Scheduler registration.</summary>
    internal static Func<ServerWorkerState> ReadWorkerState = ServerWorkerInstaller.GetState;

    private static readonly Brush MutedBrush = (Brush)Application.Current.Resources["Muted"], LineBrush = (Brush)Application.Current.Resources["Line"],
        TextBrush = (Brush)Application.Current.Resources["Text"], DimBrush = (Brush)Application.Current.Resources["Dim"];
    private static readonly Brush Good = (SolidColorBrush)Application.Current.Resources["Success"], Warning = (SolidColorBrush)Application.Current.Resources["Warning"], Problem = (SolidColorBrush)Application.Current.Resources["Error"], Accent = (SolidColorBrush)Application.Current.Resources["AccentText"];
    private static SolidColorBrush Frozen(byte r, byte g, byte b, byte a = 0xFF) { var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b)); brush.Freeze(); return brush; }
    private static SolidColorBrush Soft(Brush brush, byte alpha = 0x26) { var c = ((SolidColorBrush)brush).Color; return Frozen(c.R, c.G, c.B, alpha); }

    private readonly ISchedulerHost _host;
    private readonly RandomDailyScheduler _planner = new();
    private readonly StackPanel _cards = new();
    private readonly TextBlock _cardsTitle = Heading("Your Schedules");
    private readonly Border _empty = new();
    private readonly StackPanel _hero = new();
    private readonly WeekTimeline _timeline = new();
    private readonly WrapPanel _legend = new() { Margin = new Thickness(76, 6, 0, 0) };
    private readonly StackPanel _upcoming = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _workerStrip = new() { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(12, 7, 8, 7), Margin = new Thickness(22, 14, 22, 0) };
    private readonly FluentIcon _workerIcon = new() { Data = Glyph("server_20_regular"), Size = 16, Margin = new Thickness(0, 0, 10, 0) };
    private readonly TextBlock _workerStatus = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _workerInstall = new() { Margin = new Thickness(6, 0, 0, 0) };
    private readonly Button _workerStart = new() { Margin = new Thickness(6, 0, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button _workerCheck = new() { Margin = new Thickness(6, 0, 0, 0), ToolTip = "Check the server worker again" };
    private readonly Button _exportAll = new() { Margin = new Thickness(0, 0, 8, 0) };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private ServerWorkerState? _worker;
    private int _workerCheckVersion;
    private string _shownKey = "";
    /// <summary>Schedules whose Details are open (kept while the cards are rebuilt).</summary>
    private readonly HashSet<string> _details = new(StringComparer.OrdinalIgnoreCase);
    private string? _focus;

    private static Geometry Glyph(string name) => (Geometry)Application.Current.Resources["Fi." + name];
    /// <summary>Button content: an icon and a label.</summary>
    internal static FrameworkElement IconText(string icon, string text, double size = 15)
        => UiTheme.IconLabel(icon, text, size);
    /// <summary>A small rounded status label in its colour.</summary>
    internal static Border Pill(string text, Brush brush) => new()
    {
        CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 3), VerticalAlignment = VerticalAlignment.Center, Background = Soft(brush),
        Child = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = brush }
    };
    private static Border Card(UIElement child, Thickness? padding = null)
    {
        var card = new Border { Child = child };
        card.SetResourceReference(StyleProperty, "Card");
        if (padding is { } p) card.Padding = p;
        return card;
    }

    /// <param name="focusScheduleId">Opens with this schedule's Details shown and scrolled into view (the status bar's menu).</param>
    public SchedulerWindow(ISchedulerHost host, string? focusScheduleId = null)
    {
        _host = host;
        if (focusScheduleId != null) { _details.Add(focusScheduleId); _focus = focusScheduleId; }
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Schedules"; Width = 1140; Height = 820; MinWidth = 920; MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;

        // Header: icon, title and the main actions.
        var header = new DockPanel { Margin = new Thickness(22, 18, 22, 0) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var import = new Button { Content = IconText("arrow_import_20_regular", "Import"), Margin = new Thickness(0, 0, 8, 0), ToolTip = "Import schedules from a .weaver file" };
        _exportAll.Content = IconText("arrow_export_ltr_20_regular", "Export All"); _exportAll.ToolTip = "Export every schedule to one .weaver file";
        var create = new Button { Content = IconText("calendar_add_20_regular", "New Schedule") }; create.SetResourceReference(StyleProperty, "Primary");
        import.Click += (_, _) => Guard(Import); _exportAll.Click += (_, _) => Guard(() => Export(_host.Schedules.ToList()));
        create.Click += (_, _) => Guard(() => Edit(null));
        actions.Children.Add(import); actions.Children.Add(_exportAll); actions.Children.Add(create);
        DockPanel.SetDock(actions, Dock.Right); header.Children.Add(actions);
        header.Children.Add(UiTheme.WorkspaceHeader("calendar_clock_20_regular","Scheduler",
            "Only one workflow runs at a time. Resolve overlapping schedules before enabling them."));
        System.Windows.Automation.AutomationProperties.SetName(_workerCheck,"Refresh worker status");

        // Server worker: one coloured strip.
        var workerRow = new DockPanel { LastChildFill = true };
        var workerButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _workerCheck.Content = IconText("arrow_sync_20_regular", "", 14);
        _workerStart.Content = IconText("play_20_regular", "Start Worker", 14);
        foreach (var button in new[] { _workerStart, _workerInstall, _workerCheck }) { button.SetResourceReference(StyleProperty, "Subtle"); workerButtons.Children.Add(button); }
        DockPanel.SetDock(workerButtons, Dock.Right); workerRow.Children.Add(workerButtons);
        DockPanel.SetDock(_workerIcon, Dock.Left); workerRow.Children.Add(_workerIcon); workerRow.Children.Add(_workerStatus);
        _workerStrip.Child = workerRow;
        _workerInstall.Click += (_, _) => { new ServerWorkerWindow { Owner = this }.ShowDialog(); _ = RefreshWorkerAsync(waitForStart: true); };
        _workerStart.Click += (_, _) => Guard(() => { ServerWorkerInstaller.Start(); _ = RefreshWorkerAsync(waitForStart: true); });
        _workerCheck.Click += (_, _) => _ = RefreshWorkerAsync();

        // Body: schedule cards on the left; next run, the week and upcoming runs on the right.
        var body = new Grid { Margin = new Thickness(22, 16, 16, 0) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 360 });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star), MinWidth = 400 });
        var left = new DockPanel();
        DockPanel.SetDock(_cardsTitle, Dock.Top); left.Children.Add(_cardsTitle);
        var cardList = new StackPanel(); cardList.Children.Add(_cards); cardList.Children.Add(_empty);
        left.Children.Add(new ScrollViewer { Content = cardList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) });
        var right = new StackPanel();
        right.Children.Add(Heading("Next Run"));
        var nextCard = Card(_hero, new Thickness(18, 14, 18, 14));
        nextCard.Background = UiTheme.BackgroundFor(UiStatus.Accent);
        nextCard.BorderBrush = Soft(Accent, 0x44);
        right.Children.Add(nextCard);
        right.Children.Add(Heading("This Week", top: 18));
        var week = new StackPanel(); week.Children.Add(_timeline); week.Children.Add(_legend);
        right.Children.Add(Card(week, new Thickness(12, 12, 16, 12)));
        right.Children.Add(Heading("Upcoming Runs", top: 18));
        right.Children.Add(Card(_upcoming, new Thickness(16, 6, 16, 12)));
        var rightScroll = new ScrollViewer { Content = right, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) };
        Grid.SetColumn(rightScroll, 2);
        body.Children.Add(left); body.Children.Add(rightScroll);

        var footer = new DockPanel { Margin = new Thickness(22, 12, 22, 12) };
        var close = new Button { Content = "Close", IsCancel = true, MinWidth = 96 }; close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right); footer.Children.Add(close);
        var pauseLimit = PauseLimitChoice(); DockPanel.SetDock(pauseLimit, Dock.Left); footer.Children.Add(pauseLimit);
        footer.Children.Add(_status);
        var footerBorder = new Border { Background = UiTheme.Chrome, Child = footer, BorderBrush = LineBrush, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 14, 0, 0) };

        var layout = new DockPanel();
        DockPanel.SetDock(header, Dock.Top); DockPanel.SetDock(_workerStrip, Dock.Top); DockPanel.SetDock(footerBorder, Dock.Bottom);
        layout.Children.Add(header); layout.Children.Add(_workerStrip); layout.Children.Add(footerBorder); layout.Children.Add(body);
        Content = layout;
        ShowWorker(null, "Checking the server worker");

        _timer.Tick += (_, _) => { try { _host.Refresh(); } catch (Exception) { /* The next tick retries. */ } Render(force: false); };
        Loaded += (_, _) => { _timer.Start(); _ = RefreshWorkerAsync(); };
        Closed += (_, _) => { _timer.Stop(); _workerCheckVersion++; };
        Render(force: true);
    }

    private static TextBlock Heading(string text, double top = 0) => new()
    { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = TextBrush, Margin = new Thickness(2, top, 0, 9) };

    private void Guard(Action action)
    {
        try { _status.Text = ""; action(); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { Say(ex.Message, Problem); }
        Render(force: true);
    }
    private void Say(string message, Brush? brush = null) { _status.Text = message; _status.Foreground = brush ?? MutedBrush; }

    private string? TurnOnBlocker() => _worker?.IsActive == true ? null
        : "The server worker is not active, so a schedule cannot be turned on. Install or start it at the top of the Schedules window, or save this schedule switched off.";

    // ---- Server worker ----

    /// <summary>Colours the worker strip: green when active, amber when installed but stopped, red otherwise; grey while checking.</summary>
    private void ShowWorker(ServerWorkerState? state, string text)
    {
        var brush = state == null ? MutedBrush : state.IsActive ? Good : state.Installed ? Warning : Problem;
        _workerStatus.Text = text; _workerStatus.Foreground = state == null ? MutedBrush : TextBrush;
        _workerIcon.Foreground = brush;
        _workerStrip.Background = state == null ? (Brush)Application.Current.Resources["Panel"] : UiTheme.TintFace(brush, 0x26, 0x0C);
        _workerStrip.BorderBrush = state == null ? LineBrush : Soft(brush, 0x44);
        _workerInstall.Content = IconText("server_20_regular", state?.Installed == true ? "Reinstall" : "Install Server Worker", 14);
    }

    private async Task RefreshWorkerAsync(bool waitForStart = false)
    {
        var version = ++_workerCheckVersion;
        ShowWorker(null, waitForStart ? "Waiting for the server worker to start" : "Checking the server worker");
        _workerCheck.IsEnabled = false;
        try
        {
            var state = await Task.Run(() => ReadWorkerState());
            for (var i = 0; waitForStart && !state.IsActive && state.Installed && i < 12; i++)
            {
                await Task.Delay(1500);
                if (version != _workerCheckVersion) return;
                state = await Task.Run(() => ReadWorkerState());
            }
            if (version != _workerCheckVersion) return;
            _worker = state;
            ShowWorker(state, state.Describe());
            _workerStart.Visibility = state.CanStart ? Visibility.Visible : Visibility.Collapsed;
            Render(force: true);
        }
        finally { if (version == _workerCheckVersion) _workerCheck.IsEnabled = true; }
    }

    // ---- Rendering ----

    private string Key(IEnumerable<WorkflowSchedule> schedules, DateTimeOffset now) => string.Join("|", schedules.Select(s =>
        $"{s.Id}:{s.WorkflowName}:{s.Enabled}:{s.PauseReason}:{s.NeedsReview}:{s.Revision}/{s.WorkerRevision}:{s.PlanDate}:{ScheduleText.Summary(s)}:{ScheduledRunRetry.RetriesOf(s)}:{string.Join(",", s.Slots.Select(slot => $"{slot.Id}/{slot.Revision}/{slot.DueAt.UtcTicks}/{slot.Status}/{slot.StartedAt?.UtcTicks}/{slot.CompletedAt?.UtcTicks}/{slot.HeldBehindRun}/{slot.Status==ScheduledRunStatus.Pending && slot.DueAt<=now}/{slot.Message}"))}"
            + $":{_details.Contains(s.Id)}:{_host.InWorkerQueue(s)}"
        + (_host.ActiveRun(s) is { } run ? $":{run.Id}/{run.Status}/{run.StepIndex}/{run.StepTotal}/{run.PauseRequested}/{run.CancelRequested}/{run.Message}" : "")));

    private long _timelineMinute = -1;
    private string? _countdown;
    internal void Render(bool force, DateTimeOffset? timestamp = null)
    {
        var schedules = _host.Schedules.OrderBy(s => s.WorkflowName, StringComparer.CurrentCultureIgnoreCase).ToList();
        var zone = _planner.TimeZone; var now = timestamp ?? DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var status = _host.WorkerStatus;
        var key = Key(schedules,now) + "#" + _worker?.IsActive + "#" + today + "#" + status?.IsRunning + "/" + status?.Message
            + "/" + _host.PauseLimit + (_details.Count>0 ? $"/{status?.HeartbeatAt}/{status?.ActiveJobId}" : "");
        var changed=force || key!=_shownKey;
        var minute=now.UtcTicks/TimeSpan.TicksPerMinute;
        var countdown=ScheduleForecast.Next(schedules) is { } next ? In(next.Run.DueAt-now) : "";
        if(changed || countdown!=_countdown)
        {
            RenderNext(schedules,now,zone);
            _countdown=countdown;
        }
        // A five-second poll rarely changes the seven-day forecast. Keep the timeline
        // moving at minute resolution without rebuilding controls on idle polls.
        if(!changed && minute==_timelineMinute) return;
        var forecast = ScheduleForecast.Build(schedules, today, 7, zone);
        _timeline.Show(forecast, schedules.Where(s => s.Enabled).Select(s => s.Id).ToList(), today, 7, zone, now);
        _timelineMinute=minute;
        if(!changed) return;
        _exportAll.IsEnabled = schedules.Count > 0;
        _cardsTitle.Text = schedules.Count == 0 ? "Your Schedules" : $"Your Schedules · {schedules.Count}";
        var active = schedules.Where(s => s.Enabled).Select(s => s.Id).ToList();
        _cards.Children.Clear();
        // The conflict manager (0.21): schedules that are on and clash (possible only for schedules turned on before it
        // existed) are named here; turning a schedule on is refused while it would clash.
        var clashes = ScheduleConflictManager.CheckAll(schedules, today);
        if (clashes.Count > 0)
            _cards.Children.Add(new Border { Margin = new Thickness(0, 0, 0, 10), Child = UiTheme.Banner("These schedules clash. Whichever run starts second waits for the first to finish:\n• " + string.Join("\n• ", clashes), UiStatus.Warning) });
        foreach (var schedule in schedules) _cards.Children.Add(ScheduleCard(schedule, active, now, zone));
        if (_focus != null && _cards.Children.OfType<FrameworkElement>().FirstOrDefault(card => card.Tag as string == _focus) is { } focused)
        { _focus = null; Dispatcher.BeginInvoke(() => focused.BringIntoView(), DispatcherPriority.Loaded); }
        _empty.Visibility = schedules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (schedules.Count == 0 && _empty.Child == null) _empty.Child = EmptyState();
        _legend.Children.Clear();
        foreach (var schedule in schedules.Where(s => s.Enabled))
            _legend.Children.Add(ScheduleEditorWindow.LegendItem(ScheduleText.Name(schedule, schedules), WeekTimeline.ColorFor(active, schedule.Id), strong: true));
        _legend.Visibility = _legend.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RenderUpcoming(forecast, active, now, zone, today);
        _shownKey=key;
    }

    private FrameworkElement EmptyState()
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 28, 0, 28) };
        stack.Children.Add(new FluentIcon { Data = Glyph("calendar_clock_20_regular"), Size = 34, Foreground = DimBrush, HorizontalAlignment = HorizontalAlignment.Center });
        stack.Children.Add(new TextBlock { Text = "No Schedules Yet", FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 4) });
        stack.Children.Add(new TextBlock { Text = "Choose a workflow and plan its week.", Foreground = MutedBrush, HorizontalAlignment = HorizontalAlignment.Center });
        var create = new Button { Content = IconText("calendar_add_20_regular", "New Schedule"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) };
        create.SetResourceReference(StyleProperty, "Primary"); create.Click += (_, _) => Guard(() => Edit(null));
        stack.Children.Add(create);
        var card = Card(stack); card.BorderBrush = DimBrush; card.BorderThickness = new Thickness(1);
        return card;
    }

    private static string In(TimeSpan span) =>
        span <= TimeSpan.FromSeconds(50) ? "in under a minute"
        : span.TotalMinutes < 90 ? $"in {Math.Max(1, (int)Math.Round(span.TotalMinutes))} min"
        : span.TotalHours < 36 ? $"in {(int)span.TotalHours} h {span.Minutes:00} min" : $"in {(int)Math.Round(span.TotalDays)} days";

    private static string DayName(DateOnly date, DateOnly today) =>
        date == today ? "Today" : date == today.AddDays(1) ? "Tomorrow" : date.ToString("ddd d MMM", CultureInfo.InvariantCulture);

    private static string When(DateTimeOffset at, TimeZoneInfo zone, DateOnly today)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        return $"{DayName(DateOnly.FromDateTime(local.DateTime), today)} {local:HH:mm}";
    }

    private void RenderNext(List<WorkflowSchedule> schedules, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var running = schedules.FirstOrDefault(s => s.Slots.Any(slot => slot.Status == ScheduledRunStatus.Running));
        var next = ScheduleForecast.Next(schedules);
        var active = schedules.Where(s => s.Enabled).Select(s => s.Id).ToList();
        _hero.Children.Clear();
        var top = new DockPanel();
        string big, sub; Brush bigBrush = TextBrush; Border? chip = null; WorkflowSchedule? who = null;
        if (running != null)
        {
            var paused = _host.ActiveRun(running)?.Status == BackgroundJobStatus.Paused;
            big = paused ? "Run paused" : "Running now"; bigBrush = paused ? Warning : Good; who = running; chip = paused ? Pill("Paused", Warning) : Pill("Running", Good);
            sub = next is { } after ? $"Then {after.Schedule.WorkflowName} · {When(after.Run.DueAt, zone, today)}" : "Nothing else is planned yet.";
        }
        else if (next is { } upcoming)
        {
            var local = TimeZoneInfo.ConvertTime(upcoming.Run.DueAt, zone);
            big = local.ToString("HH:mm", CultureInfo.InvariantCulture); who = upcoming.Schedule;
            var due = upcoming.Run.DueAt <= now;
            chip = due ? Pill("Due now", Warning) : Pill(In(upcoming.Run.DueAt - now), Accent);
            sub = DayName(DateOnly.FromDateTime(local.DateTime), today) + (due ? " · waiting for the worker" : "");
        }
        else
        {
            big = schedules.Any(s => s.Enabled) ? "No run times yet" : "Nothing scheduled"; bigBrush = MutedBrush;
            sub = schedules.Any(s => s.Enabled) ? "Each day's random times are drawn when that day starts." : "Turn a schedule on to see its runs here.";
        }
        if (chip != null) { DockPanel.SetDock(chip, Dock.Right); top.Children.Add(chip); }
        var line = new DockPanel();
        line.Children.Add(new TextBlock { Text = big, FontSize = who != null && running == null ? 26 : 18, FontWeight = FontWeights.SemiBold, Foreground = bigBrush, VerticalAlignment = VerticalAlignment.Bottom });
        line.Children.Add(new TextBlock { Text = sub, ToolTip = sub, Foreground = MutedBrush, FontSize = 12.5, Margin = new Thickness(10, 0, 0, 4), VerticalAlignment = VerticalAlignment.Bottom, TextTrimming = TextTrimming.CharacterEllipsis });
        top.Children.Add(line);
        _hero.Children.Add(top);
        var estimatedSlot = running?.Slots.FirstOrDefault(s => s.Status == ScheduledRunStatus.Running) ?? next?.Run;
        var estimatedSchedule = running ?? next?.Schedule;
        if (estimatedSchedule != null && estimatedSlot != null && ScheduleRuntime.EstimatedFinish(estimatedSchedule, estimatedSlot.DueAt, estimatedSlot.StartedAt) is { } targetFinish)
            _hero.Children.Add(UiTheme.Help("Estimated finish " + TimeZoneInfo.ConvertTime(targetFinish, zone).ToString("ddd HH:mm", CultureInfo.InvariantCulture) + " · approximate"));
        if (who != null)
        {
            var name = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
            name.Children.Add(new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(5), Background = new SolidColorBrush(WeekTimeline.ColorFor(active, who.Id)), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            name.Children.Add(new TextBlock { Text = ScheduleText.Name(who, schedules), ToolTip = ScheduleText.Name(who,schedules), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center });
            _hero.Children.Add(name);
        }
    }

    private static (string Text, Brush Brush)? StatusOf(ScheduledRunStatus? status, DateTimeOffset? at, DateTimeOffset now) => status switch
    {
        ScheduledRunStatus.Running => ("Running", Good), ScheduledRunStatus.Succeeded => ("Done", Good), ScheduledRunStatus.Failed => ("Failed", Problem),
        ScheduledRunStatus.Missed => ("Missed", Warning), ScheduledRunStatus.Interrupted => ("Interrupted", Problem), ScheduledRunStatus.Cancelled => ("Cancelled", MutedBrush),
        ScheduledRunStatus.Pending when at <= now => ("Due", Warning), _ => null
    };

    private void RenderUpcoming(IReadOnlyList<ForecastDay> forecast, List<string> order, DateTimeOffset now, TimeZoneInfo zone, DateOnly today)
    {
        _upcoming.Children.Clear();
        var anyRange = false;
        foreach (var group in forecast.GroupBy(day => day.Date).OrderBy(group => group.Key))
        {
            var rows = new List<(DateTimeOffset? At, string Time, ForecastDay Day, string Text, ScheduledRunStatus? Status)>();
            foreach (var day in group)
            {
                if (!day.Exact)
                {
                    if (day.Rule == null) continue;
                    anyRange = true;
                    var rule = day.Rule;
                    var count = rule.RunsMin == rule.RunsMax ? $"{rule.RunsMin}" : $"{rule.RunsMin}–{rule.RunsMax}";
                    rows.Add((null, $"{rule.StartTime}–{rule.EndTime}", day, $"{count} random", null)); continue;
                }
                foreach (var run in day.Runs)
                    rows.Add((run.At, TimeZoneInfo.ConvertTime(run.At, zone).ToString("HH:mm", CultureInfo.InvariantCulture), day, "", run.Status));
            }
            if (rows.Count == 0) continue;
            var head = new DockPanel { Margin = new Thickness(0, 12, 0, 4) };
            var exact = rows.Count(row => row.At != null);
            if (exact > 0) { var n = new TextBlock { Text = $"{exact} run{(exact == 1 ? "" : "s")}", FontSize = 11, Foreground = DimBrush }; DockPanel.SetDock(n, Dock.Right); head.Children.Add(n); }
            head.Children.Add(new TextBlock { Text = DayName(group.Key, today), FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = group.Key == today ? Accent : MutedBrush });
            _upcoming.Children.Add(head);
            const int limit = 14;
            foreach (var row in rows.OrderBy(row => row.At ?? DateTimeOffset.MaxValue).Take(limit))
            {
                var line = new Grid { Margin = new Thickness(0, 0, 0, 0), MinHeight = 28 };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(row.At == null ? 92 : 52) }); line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                line.ColumnDefinitions.Add(new ColumnDefinition()); line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var done = row.Status is not (null or ScheduledRunStatus.Pending or ScheduledRunStatus.Running);
                var time = new TextBlock { Text = row.Time, FontSize = 12.5, FontWeight = row.At == null ? FontWeights.Normal : FontWeights.SemiBold, Foreground = done ? DimBrush : row.At == null ? MutedBrush : TextBrush, VerticalAlignment = VerticalAlignment.Center };
                System.Windows.Documents.Typography.SetNumeralAlignment(time, FontNumeralAlignment.Tabular);
                line.Children.Add(time);
                var color = new SolidColorBrush(WeekTimeline.ColorFor(order, row.Day.Schedule.Id));
                var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
                if (row.At == null) { dot.BorderBrush = color; dot.BorderThickness = new Thickness(1.5); } else dot.Background = color;
                Grid.SetColumn(dot, 1); line.Children.Add(dot);
                var name = new TextBlock { Text = ScheduleText.Name(row.Day.Schedule, _host.Schedules), FontSize = 12.5, Foreground = done ? MutedBrush : TextBrush, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
                if (!done && row.At is { } due && ScheduleRuntime.EstimatedFinish(row.Day.Schedule, due,
                    row.Day.Schedule.Slots.FirstOrDefault(slot => slot.DueAt == due)?.StartedAt) is { } finish)
                    name.Text += "\nEstimated finish " + TimeZoneInfo.ConvertTime(finish, zone).ToString("ddd HH:mm", CultureInfo.InvariantCulture);
                Grid.SetColumn(name, 2); line.Children.Add(name);
                var state = row.At == null ? (row.Text, MutedBrush)
                    : row.Status == ScheduledRunStatus.Running && _host.ActiveRun(row.Day.Schedule)?.Status == BackgroundJobStatus.Paused ? ("Paused", Warning)
                    : StatusOf(row.Status, row.At, now);
                if (state is { } s) { var pill = Pill(s.Item1, s.Item2); pill.Margin = new Thickness(8, 0, 0, 0); Grid.SetColumn(pill, 3); line.Children.Add(pill); }
                _upcoming.Children.Add(line);
            }
            if (rows.Count > limit) _upcoming.Children.Add(new TextBlock { Text = $"+ {rows.Count - limit} more", Foreground = MutedBrush, FontSize = 11, Margin = new Thickness(70, 2, 0, 0) });
        }
        if (_upcoming.Children.Count == 0)
            _upcoming.Children.Add(new TextBlock { Text = "No runs in the next 7 days.", Foreground = MutedBrush, Margin = new Thickness(0, 10, 0, 0) });
        else
            _upcoming.Children.Add(new TextBlock { Text = (anyRange ? "Hollow dots: days whose random times are drawn when the day starts. " : "") + "Times use this computer's clock.", Foreground = DimBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
    }

    private FrameworkElement ScheduleCard(WorkflowSchedule schedule, List<string> activeOrder, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var needsAttention = !schedule.Enabled && schedule.NeedsReview || !schedule.Enabled && !string.IsNullOrEmpty(schedule.PauseReason) && schedule.PauseReason is not ("Turned off." or "Paused from the studio.") && !schedule.PauseReason.StartsWith("Imported", StringComparison.Ordinal);
        var running = schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Running);
        // The Server Worker job carrying the run (0.20.5): Paused is shown only once the run has really paused at a step boundary.
        var run = running ? _host.ActiveRun(schedule) : null;
        var runPaused = run?.Status == BackgroundJobStatus.Paused;
        var pausing = run is { Status: BackgroundJobStatus.Running, PauseRequested: true, CancelRequested: false };
        var color = schedule.Enabled ? WeekTimeline.ColorFor(activeOrder, schedule.Id) : UiTheme.C("LineStrong");
        var stack = new StackPanel { Margin = new Thickness(16, 13, 12, 10) };

        var top = new DockPanel();
        var toggle = new System.Windows.Controls.Primitives.ToggleButton { IsChecked = schedule.Enabled, ToolTip = schedule.Enabled ? "On: click to turn this schedule off" : "Off: click to turn this schedule on", Margin = new Thickness(10, 0, 0, 0) };
        toggle.SetResourceReference(StyleProperty, "Switch");
        System.Windows.Automation.AutomationProperties.SetName(toggle, "Enable " + ScheduleText.Name(schedule,_host.Schedules));
        toggle.Click += (_, _) => Guard(() => Toggle(schedule));
        DockPanel.SetDock(toggle, Dock.Right); top.Children.Add(toggle);
        var pill = runPaused ? Pill("Run Paused", Warning) : running ? Pill("Running", Good) : needsAttention ? Pill("Paused", Warning) : !schedule.Enabled ? Pill("Off", MutedBrush) : null;
        if (pill != null) { DockPanel.SetDock(pill, Dock.Right); top.Children.Add(pill); }
        // The colour that ties the card to its row on the week timeline: a small square before the name (no stripe).
        var swatch = new Border { Width = 9, Height = 9, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(color), Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(swatch, Dock.Left); top.Children.Add(swatch);
        top.Children.Add(new TextBlock { Text = ScheduleText.Name(schedule, _host.Schedules), ToolTip = ScheduleText.Name(schedule,_host.Schedules), FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = schedule.Enabled ? TextBrush : MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(top);

        var retries = ScheduledRunRetry.RetriesOf(schedule);
        stack.Children.Add(new TextBlock { Text = ScheduleText.Summary(schedule) + " · " + (retries == 0 ? "no retries" : retries == 1 ? "1 retry" : $"{retries} retries"), Foreground = MutedBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });

        string detail; Brush detailBrush = MutedBrush; var detailIcon = "clock_20_regular";
        if (runPaused) { detail = run!.Message; detailBrush = Warning; detailIcon = "pause_circle_20_regular"; }
        else if (run?.CancelRequested == true) { detail = "Stopping; the browser is closing."; detailBrush = Warning; detailIcon = "stop_20_filled"; }
        else if (pausing) { detail = "Pausing after the current step."; detailBrush = Warning; detailIcon = "pause_circle_20_regular"; }
        else if (running) { detail = "Running now" + (run is { StepIndex: >= 0, StepTotal: > 0 } ? $" · step {run.StepIndex + 1} of {run.StepTotal}" : ""); detailBrush = Good; detailIcon = "play_circle_20_regular"; }
        else if (!schedule.Enabled) { detail = string.IsNullOrEmpty(schedule.PauseReason) ? "Turned off." : schedule.PauseReason!; if (needsAttention) { detailBrush = Warning; detailIcon = "info_20_regular"; } else detailIcon = "power_20_regular"; }
        else if (schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending).OrderBy(slot => slot.DueAt).FirstOrDefault() is { } nextRun)
        {
            var left = schedule.Slots.Count(slot => slot.Status == ScheduledRunStatus.Pending);
            detail = $"Next run {When(nextRun.DueAt, zone, today)} · {left} left {(schedule.PlanDate == today ? "today" : "that day")}"; detailBrush = TextBrush;
        }
        else detail = schedule.PlanDate == today ? "Today's runs are finished." : "Run times are drawn when the next active day starts.";
        // Keep progress and errors readable even when a running card has six commands.
        var detailRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var icon = new FluentIcon { Data = Glyph(detailIcon), Size = 14, Foreground = detailBrush == TextBrush ? MutedBrush : detailBrush, Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(icon, Dock.Left); detailRow.Children.Add(icon);
        detailRow.Children.Add(new TextBlock { Text = detail, Foreground = detailBrush, FontSize = 12, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(detailRow);
        // 0.20.6 diagnostics: the worker's actual plan for this schedule, its revision and sync, and why runs did not run.
        var details = new Grid { Margin = new Thickness(21, 8, 0, 2), Visibility = _details.Contains(schedule.Id) ? Visibility.Visible : Visibility.Collapsed };
        details.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); details.ColumnDefinitions.Add(new ColumnDefinition());
        if (details.Visibility == Visibility.Visible)
        {
            var row = 0;
            foreach (var (label, text) in ScheduleDiagnostics.Describe(schedule, _host.WorkerStatus, _host.InWorkerQueue(schedule), now, zone))
            {
                details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var name = new TextBlock { Text = label, Foreground = MutedBrush, FontSize = 11.5, Margin = new Thickness(0, 1, 12, 1) };
                var value = new TextBlock { Text = text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
                Grid.SetRow(name, row); Grid.SetRow(value, row); Grid.SetColumn(value, 1);
                details.Children.Add(name); details.Children.Add(value); row++;
            }
        }
        stack.Children.Add(details);
        stack.Children.Add(new Border { Height=1, Margin=new Thickness(0,10,0,0), Background=UiTheme.Divider });
        stack.Children.Add(buttons);

        void Action(string icon, string text, string style, Action click, string tip)
        {
            var button = new Button { Content = IconText(icon, text, 14), Margin = new Thickness(0, 0, 5, 4), Padding = new Thickness(8,3,8,3), MinHeight = 28, ToolTip = tip }; button.SetResourceReference(StyleProperty, style);
            System.Windows.Automation.AutomationProperties.SetName(button, text.Length>0 ? text : tip);
            button.Click += (_, _) => Guard(click); buttons.Children.Add(button);
        }
        if (run != null && !run.CancelRequested)
        {
            var limit = _host.PauseLimit is { } most ? BackgroundJobPause.Describe(most) : "the longest pause allowed";
            if (runPaused || pausing)
                Action("play_20_regular", "Resume", "Subtle", () => { _host.ResumeRun(run); _host.Refresh(); Say($"'{schedule.WorkflowName}' continues with its next step.", Good); },
                    runPaused ? "Continue the run with the step it paused before" : "Withdraw the pause; the run keeps going");
            else
                Action("pause_circle_20_regular", "Pause", "Subtle", () => { _host.PauseRun(run); _host.Refresh(); Say($"'{schedule.WorkflowName}' pauses after its current step. Its browser stays open for up to {limit}.", null); },
                    $"Pause after the current step. The browser keeps its page; after {limit} paused, the run stops and its browser closes");
            Action("stop_20_filled", "Stop", "Danger", () => StopRun(schedule, run), "Stop this run now; its browser closes");
        }
        Action("info_20_regular", _details.Contains(schedule.Id) ? "Hide Details" : "Details", "Subtle",
            () => { if (!_details.Remove(schedule.Id)) _details.Add(schedule.Id); }, "The Server Worker's plan for this schedule: revision, next run, pending runs, last result, worker sync and reasons");
        Action("edit_20_regular", "Edit", "SoftAction", () => Edit(schedule), "Change the days, runs, times and retries");
        Action("arrow_export_ltr_20_regular", "Export", "Subtle", () => Export([schedule]), "Export this schedule to a .weaver file");
        Action("delete_20_regular", "", "Danger", () => Delete(schedule), "Delete this schedule (the workflow is kept)");

        // Match the timeline swatch while keeping the warning border for paused schedules.
        var card = Card(stack, new Thickness(0));
        card.Margin = new Thickness(0, 0, 0, 10); card.Tag = schedule.Id;
        if (needsAttention) card.BorderBrush = Soft(Warning, 0x55);
        card.MouseEnter += (_, _) => { if (!needsAttention) card.BorderBrush = (Brush)Application.Current.Resources["FieldHover"]; };
        card.MouseLeave += (_, _) => { if (!needsAttention) card.BorderBrush = LineBrush; };
        // Right-click: every action for this schedule in one place.
        var menu = new ContextMenu();
        void Item(string header, string icon, Action click, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            MenuIcon.SetName(item, icon);
            item.Click += (_, _) => Guard(click);
            menu.Items.Add(item);
        }
        Item("Edit", "edit_20_regular", () => Edit(schedule));
        Item(schedule.Enabled ? "Turn Off" : "Turn On", "power_20_regular", () => Toggle(schedule));
        if (run != null && !run.CancelRequested)
        {
            menu.Items.Add(new Separator());
            if (runPaused || pausing) Item("Resume Run", "play_20_regular", () => { _host.ResumeRun(run); _host.Refresh(); });
            else Item("Pause Run", "pause_circle_20_regular", () => { _host.PauseRun(run); _host.Refresh(); });
            Item("Stop Run", "stop_20_filled", () => StopRun(schedule, run));
        }
        menu.Items.Add(new Separator());
        Item("Duplicate…", "copy_20_regular", () => Duplicate(schedule));
        Item("Change Workflow…", "arrow_sync_20_regular", () => ChangeWorkflow(schedule), !running);
        menu.Items.Add(new Separator());
        Item("Export", "arrow_export_ltr_20_regular", () => Export([schedule]));
        Item("Delete", "delete_20_regular", () => Delete(schedule));
        card.ContextMenu = menu;
        return card;
    }

    /// <summary>Saved workflows a schedule can be given to; a workflow may have any number of schedules (0.21).</summary>
    private List<ScheduleWorkflow> FreeWorkflows(string? except = null) =>
        _host.Workflows().Where(w => !string.Equals(w.Id, except, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>A copy with no run times or history: the settings only, as a new schedule.</summary>
    private static WorkflowSchedule FreshCopy(WorkflowSchedule schedule)
    {
        var copy = JsonSerializer.Deserialize<WorkflowSchedule>(JsonSerializer.Serialize(schedule))!;
        copy.PlanDate = null; copy.PlanStartsAt = copy.PlanEndsAt = null; copy.Slots = new(); copy.History = new();
        copy.PlanTimeZoneId = copy.PlanStartTime = copy.PlanEndTime = "";
        return copy;
    }

    /// <summary>The same days, runs, times, retries, spacing and stop date, for this workflow or another. It arrives switched off.</summary>
    private void Duplicate(WorkflowSchedule schedule)
    {
        var free = FreeWorkflows();
        if (free.Count == 0) throw new InvalidOperationException("Save a workflow with at least one enabled step first.");
        var target = WorkflowPickerWindow.Pick(this, "Duplicate schedule", $"Copy the settings of '{schedule.WorkflowName}' into a new schedule, for this workflow or another one. The copy arrives switched off, so you can change its times first.", free);
        if (target == null) return;
        var copy = FreshCopy(schedule);
        copy.Id = Guid.NewGuid().ToString("N"); copy.WorkflowId = target.Id; copy.WorkflowName = target.Name;
        copy.Enabled = false; copy.PauseReason = $"Duplicated from '{schedule.WorkflowName}'. Turn it on when you are ready.";
        _host.Save(copy);
        Say($"Duplicated the schedule to '{target.Name}'. It is switched off until you turn it on.", Good);
    }

    /// <summary>Moves this schedule, with all its settings, to another workflow. Today's run times are planned again for it.</summary>
    private void ChangeWorkflow(WorkflowSchedule schedule)
    {
        if (schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Running)) throw new InvalidOperationException("Wait until the current run finishes, then change the workflow.");
        var free = FreeWorkflows(except: schedule.WorkflowId);
        if (free.Count == 0) throw new InvalidOperationException("There is no other saved workflow to move this schedule to.");
        var target = WorkflowPickerWindow.Pick(this, "Change workflow", $"Run this schedule's days, times and settings with a different workflow instead of '{schedule.WorkflowName}'.", free);
        if (target == null) return;
        var moved = FreshCopy(schedule);
        moved.Id = Guid.NewGuid().ToString("N"); moved.WorkflowId = target.Id; moved.WorkflowName = target.Name;
        var turnedOff = false;
        if (moved.Enabled)
        {
            if (TurnOnBlocker() is { } blocker) { moved.Enabled = false; moved.PauseReason = "Turned off: " + blocker; turnedOff = true; }
            else
            {
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _planner.TimeZone).DateTime);
                if (ScheduleConflictManager.Check(moved, Others(schedule.Id), today) is { Count: > 0 } clashes)
                { moved.Enabled = false; moved.PauseReason = "Turned off: it clashes with another schedule. " + clashes[0]; turnedOff = true; }
                else
                {
                    _planner.EnsurePlan(moved, DateTimeOffset.Now, date => ScheduleConflicts.Reserved(Others(schedule.Id), date, _planner.TimeZone));
                    turnedOff = !moved.Enabled;
                }
            }
        }
        // The old workflow's schedule (and its place in the worker's queue) goes first, then the new one is saved.
        _host.Delete(schedule);
        _host.Save(moved);
        Say($"The schedule now runs '{target.Name}' instead of '{schedule.WorkflowName}'." + (turnedOff ? " It is switched off: " + moved.PauseReason : ""), turnedOff ? Warning : Good);
    }

    // ---- Actions ----

    /// <summary>Every schedule except the one with this ID (other schedules of the same workflow included, 0.21).</summary>
    private IReadOnlyList<WorkflowSchedule> Others(string scheduleId) => _host.Schedules.Where(s => !string.Equals(s.Id, scheduleId, StringComparison.OrdinalIgnoreCase)).ToList();

    private void Edit(WorkflowSchedule? schedule)
    {
        var workflows = _host.Workflows();
        IReadOnlyList<ScheduleWorkflow> choices;
        if (schedule != null)
            choices = [workflows.FirstOrDefault(w => w.Id == schedule.WorkflowId) ?? new ScheduleWorkflow(schedule.WorkflowId, schedule.WorkflowName)];
        else
        {
            // Any workflow, including one that already has schedules (0.21): the conflict manager keeps them apart.
            choices = workflows;
            if (choices.Count == 0) throw new InvalidOperationException("Save a workflow with at least one enabled step first; then it can be scheduled.");
        }
        var editor = new ScheduleEditorWindow(choices, schedule, schedule == null ? _host.Schedules : Others(schedule.Id), TurnOnBlocker, _host.CurrentWorkflowId) { Owner = this };
        if (editor.ShowDialog() != true || editor.Result == null) return;
        _host.Save(editor.Result);
        // What the Server Worker planned from it (its copy is the one that runs), not the editor's own idea.
        var saved = _host.Schedules.FirstOrDefault(s => s.Id == editor.Result.Id) ?? editor.Result;
        var next = saved.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending && slot.Revision == saved.Revision).OrderBy(slot => slot.DueAt).FirstOrDefault();
        var zone = _planner.TimeZone; var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, zone).DateTime);
        Say(!saved.Enabled ? $"Saved '{saved.WorkflowName}' switched off."
            : $"Saved revision {saved.Revision}. '{saved.WorkflowName}' is scheduled: {ScheduleText.Summary(saved)}. " + (next != null ? $"Next run {When(next.DueAt, zone, today)}." : "No run left today; the next active day is planned when it starts."), Good);
    }

    private void Toggle(WorkflowSchedule schedule)
    {
        var draft = JsonSerializer.Deserialize<WorkflowSchedule>(JsonSerializer.Serialize(schedule))!;
        if (schedule.Enabled)
        {
            draft.Enabled = false; draft.PauseReason = "Turned off.";
            _host.Save(draft); Say($"'{schedule.WorkflowName}' is off. Its settings are kept.", null); return;
        }
        if (TurnOnBlocker() is { } blocker) throw new InvalidOperationException(blocker);
        var now = DateTimeOffset.Now;
        // The conflict manager (0.21): a schedule that would clash with the schedules already on stays off.
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _planner.TimeZone).DateTime);
        if (ScheduleConflictManager.Check(draft, Others(draft.Id), today) is { Count: > 0 } clashes)
            throw new InvalidOperationException(ScheduleConflictManager.Refusal(clashes));
        draft.Enabled = true; draft.PauseReason = null; draft.NeedsReview = false; draft.Unattended = true;
        // Times that passed while it was off are not run late: the runs that have not started are drawn again from now.
        // Runs already started today count toward today's total (the Server Worker reconciles its own copy the same way).
        _planner.Reconcile(draft, now, date => ScheduleConflicts.Reserved(Others(draft.Id), date, _planner.TimeZone));
        if (!draft.Enabled) throw new InvalidOperationException(draft.PauseReason ?? "This schedule has no runs left. Edit it to choose new days.");
        _host.Save(draft);
        Say($"'{schedule.WorkflowName}' is on.", Good);
    }

    /// <summary>Stops a schedule's current run, paused or not (0.20.5). Its browser closes; the schedule is paused for review.</summary>
    private void StopRun(WorkflowSchedule schedule, BackgroundJob run)
    {
        if (UiDialog.Show(this, $"Stop the run of '{schedule.WorkflowName}' now?\n\nIts browser closes. Steps that already ran are not undone, and the schedule is paused so you can review it.", "Stop Run", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _host.StopRun(run); _host.Refresh();
        Say($"Stopping the run of '{schedule.WorkflowName}'. Its browser is closing.", null);
    }

    /// <summary>Footer choice: the longest a run may stay paused before it is stopped and its browser closed.</summary>
    private FrameworkElement PauseLimitChoice()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0) };
        TimeSpan? current = null;
        try { current = _host.PauseLimit; } catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
        if (current is not { } limit) { row.Visibility = Visibility.Collapsed; return row; }
        row.Children.Add(new TextBlock { Text = "Longest Pause", Foreground = MutedBrush, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        var minutes = new[] { 5, 15, 30, 60, 120, 240 }.Append((int)Math.Round(limit.TotalMinutes)).Distinct().Order().ToList();
        var choice = new ComboBox { MinWidth = 104, ToolTip = "How long a paused run keeps its browser open. After this, the run stops and its browser closes." };
        foreach (var value in minutes) choice.Items.Add(new ComboBoxItem { Content = BackgroundJobPause.Describe(TimeSpan.FromMinutes(value)), Tag = value });
        choice.SelectedItem = choice.Items.Cast<ComboBoxItem>().First(item => (int)item.Tag == (int)Math.Round(limit.TotalMinutes));
        choice.SelectionChanged += (_, _) =>
        {
            if (choice.SelectedItem is not ComboBoxItem { Tag: int value }) return;
            Guard(() => { _host.SetPauseLimit(TimeSpan.FromMinutes(value)); Say($"A paused run now keeps its browser open for up to {BackgroundJobPause.Describe(TimeSpan.FromMinutes(value))}.", null); });
        };
        row.Children.Add(choice);
        return row;
    }

    private void Delete(WorkflowSchedule schedule)
    {
        if (UiDialog.Show(this, $"Delete the schedule for '{schedule.WorkflowName}'?\n\nThe workflow itself is kept. A run that is in progress is stopped.", "Delete schedule", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _host.Delete(schedule);
        Say($"Deleted the schedule for '{schedule.WorkflowName}'.", null);
    }

    private void Export(IReadOnlyList<WorkflowSchedule> schedules)
    {
        if (schedules.Count == 0) return;
        var options = new WeaverExportWindow(schedules.Count) { Owner = this };
        if (options.ShowDialog() != true) return;
        var items = new List<WeaverItem>(); var missing = new List<string>();
        foreach (var schedule in schedules)
        {
            Workflow? workflow = null;
            if (options.IncludeWorkflows && (workflow = _host.LoadWorkflow(schedule.WorkflowId)) == null) missing.Add(schedule.WorkflowName);
            items.Add(new WeaverItem { Schedule = schedule, Workflow = workflow });
        }
        var name = schedules.Count == 1 ? string.Concat(schedules[0].WorkflowName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + " schedule" : "AutoWeaver schedules";
        var dialog = new SaveFileDialog { Filter = WeaverFile.DialogFilter, FileName = name + WeaverFile.Extension, AddExtension = true, DefaultExt = WeaverFile.Extension };
        if (dialog.ShowDialog(this) != true) return;
        var bytes = WeaverFile.Pack(items, options.Password);
        var temporary = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temporary, bytes); File.Move(temporary, dialog.FileName, overwrite: true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        var what = $"{schedules.Count} schedule{(schedules.Count == 1 ? "" : "s")}" + (options.IncludeWorkflows ? " with " + (items.Count(i => i.Workflow != null) == 1 ? "its workflow" : "their workflows") : " (settings only)");
        Say($"Exported {what} to {Path.GetFileName(dialog.FileName)}." + (missing.Count > 0 ? $" Not in the library, so exported as settings only: {string.Join(", ", missing)}." : ""), Good);
        _host.Log($"Exported {what}: {dialog.FileName}");
    }

    private void Import()
    {
        var dialog = new OpenFileDialog { Filter = WeaverFile.DialogFilter };
        if (dialog.ShowDialog(this) != true) return;
        if (new FileInfo(dialog.FileName).Length > 64 * 1024 * 1024) throw new InvalidDataException("This .weaver file is too large.");
        var bytes = File.ReadAllBytes(dialog.FileName);
        string? password = null; WeaverPackage package;
        while (true)
        {
            try { package = WeaverFile.Unpack(bytes, password); break; }
            catch (WeaverPasswordException ex)
            {
                var prompt = new WeaverPasswordWindow(password == null ? "This file is protected. Enter its password." : ex.Message) { Owner = this };
                if (prompt.ShowDialog() != true) return;
                password = prompt.Password;
            }
        }
        var plan = PlanImport(package, _host.Workflows(), id => _host.LoadWorkflow(id) != null, _host.Schedules);
        var lines = plan.Select(entry => "• " + entry.Description).ToList();
        if (!plan.Any(entry => entry.Target != null)) throw new InvalidDataException("Nothing in this file can be imported here:\n" + string.Join("\n", lines));
        var message = $"Import from {Path.GetFileName(dialog.FileName)}?\n\n{string.Join("\n", lines)}\n\nImported schedules arrive switched off, so you can review them before turning them on.";
        if (UiDialog.Show(this, message, "Import schedules", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        var imported = 0;
        foreach (var entry in plan.Where(entry => entry.Target != null))
        {
            if (entry.Item.Workflow != null) _host.ImportWorkflow(entry.Item.Workflow);
            var schedule = entry.Item.Schedule;
            schedule.Id = Guid.NewGuid().ToString("N"); schedule.WorkflowId = entry.Target!.Id; schedule.WorkflowName = entry.Target.Name;
            schedule.Enabled = false; schedule.PauseReason = "Imported. Turn it on when you are ready.";
            _host.Save(schedule); imported++;
        }
        Say($"Imported {imported} schedule{(imported == 1 ? "" : "s")}. They are switched off until you turn them on.", Good);
        _host.Log($"Imported {imported} schedule(s) from {dialog.FileName}");
    }

    internal sealed record ImportEntry(WeaverItem Item, ScheduleWorkflow? Target, string Description);

    /// <summary>
    /// Decides, without changing anything, what each schedule in a file would do here. A schedule needs its
    /// workflow: the one in the file, else the workflow with the same ID, else the only workflow with the same name.
    /// </summary>
    internal static List<ImportEntry> PlanImport(WeaverPackage package, IReadOnlyList<ScheduleWorkflow> workflows, Func<string, bool> inLibrary, IReadOnlyList<WorkflowSchedule> existing)
    {
        var entries = new List<ImportEntry>(); var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in package.Items)
        {
            var name = item.Schedule.WorkflowName;
            ScheduleWorkflow? target; string how;
            if (item.Workflow != null)
            {
                target = new ScheduleWorkflow(item.Workflow.Id, item.Workflow.Name);
                how = inLibrary(item.Workflow.Id) ? "workflow included; it replaces the saved workflow with the same identity" : "workflow included; it is added to your library";
            }
            else if (workflows.FirstOrDefault(w => string.Equals(w.Id, item.Schedule.WorkflowId, StringComparison.OrdinalIgnoreCase)) is { } same) { target = same; how = "settings only; applies to your saved workflow"; }
            else if (workflows.Where(w => string.Equals(w.Name, name, StringComparison.CurrentCultureIgnoreCase)).ToArray() is { Length: 1 } byName) { target = byName[0]; how = "settings only; matched to your workflow with the same name"; }
            else { target = null; how = workflows.Count(w => string.Equals(w.Name, name, StringComparison.CurrentCultureIgnoreCase)) > 1 ? "skipped: several of your workflows have this name" : "skipped: this workflow is not on this computer and the file does not include it"; }
            // A workflow may have several schedules (0.21): an imported schedule is added beside the ones it already has.
            if (target != null && (!targets.Add(target.Id) || existing.Any(s => string.Equals(s.WorkflowId, target.Id, StringComparison.OrdinalIgnoreCase)))) how += "; added beside its other schedules";
            entries.Add(new ImportEntry(item, target, $"{name}: {ScheduleText.Summary(item.Schedule)} ({how})"));
        }
        return entries;
    }
}

/// <summary>Export choices: whether the workflows travel with the schedules, and an optional password.</summary>
public sealed class WeaverExportWindow : Window
{
    private readonly CheckBox _include = new() { Content = "Include The Workflows Themselves", Margin = new Thickness(0, 14, 0, 0) };
    private readonly PasswordBox _password = new() { Margin = new Thickness(0, 6, 0, 0) }, _confirm = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(UiTheme.C("Error")), Margin = new Thickness(0, 10, 0, 0) };
    public bool IncludeWorkflows => _include.IsChecked == true;
    public string? Password { get; private set; }

    public WeaverExportWindow(int count)
    {
        var muted = (Brush)Application.Current.Resources["Muted"];
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Export Schedules"; Width = 520; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(new TextBlock { Text = count == 1 ? "Export this schedule" : $"Export {count} schedules", FontSize = 20, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = "A .weaver file holds the schedule settings (days, runs, times and spacing). It is encrypted, so it cannot be opened or edited in other programs. Run times and history are not exported.", TextWrapping = TextWrapping.Wrap, Foreground = muted, Margin = new Thickness(0, 6, 0, 0) });
        panel.Children.Add(_include);
        panel.Children.Add(new TextBlock { Text = "Leave this off to export the settings only: on import they apply to the same workflow on the other computer. Turn it on to move the workflow too. A workflow includes its steps and any saved values, such as recorded passwords, so add a password below.", TextWrapping = TextWrapping.Wrap, Foreground = muted, FontSize = 11, Margin = new Thickness(21, 4, 0, 0) });
        panel.Children.Add(new TextBlock { Text = "Password (optional)", FontSize = 11, Foreground = muted, Margin = new Thickness(0, 16, 0, 0) });
        panel.Children.Add(_password);
        panel.Children.Add(new TextBlock { Text = "Repeat password", FontSize = 11, Foreground = muted, Margin = new Thickness(0, 10, 0, 0) });
        panel.Children.Add(_confirm);
        panel.Children.Add(new TextBlock { Text = "Without a password, any copy of AutoWeaver can import the file. With one, the file cannot be opened without it, and it cannot be recovered if forgotten.", TextWrapping = TextWrapping.Wrap, Foreground = muted, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
        panel.Children.Add(_status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var export = new Button { Content = "Choose File", IsDefault = true }; export.SetResourceReference(StyleProperty, "Primary");
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) }); buttons.Children.Add(export);
        panel.Children.Add(buttons); Content = panel;
        export.Click += (_, _) =>
        {
            if (_password.Password != _confirm.Password) { _status.Text = "The two passwords are different."; return; }
            if (_password.Password.Length is > 0 and < 6) { _status.Text = "Use at least 6 characters, or leave both boxes empty."; return; }
            Password = _password.Password.Length == 0 ? null : _password.Password;
            DialogResult = true;
        };
        Closed += (_, _) => { _password.Clear(); _confirm.Clear(); };
    }
}

/// <summary>Asks for the password of a protected .weaver file.</summary>
public sealed class WeaverPasswordWindow : Window
{
    private readonly PasswordBox _password = new() { Margin = new Thickness(0, 10, 0, 0) };
    public string Password { get; private set; } = "";
    public WeaverPasswordWindow(string message)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Password"; Width = 420; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(_password);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var open = new Button { Content = "Open", IsDefault = true }; open.SetResourceReference(StyleProperty, "Primary");
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) }); buttons.Children.Add(open);
        panel.Children.Add(buttons); Content = panel;
        open.Click += (_, _) => { if (_password.Password.Length == 0) return; Password = _password.Password; DialogResult = true; };
        Loaded += (_, _) => _password.Focus();
        Closed += (_, _) => _password.Clear();
    }
}

/// <summary>Chooses one workflow from a list (for duplicating a schedule or moving it to another workflow).</summary>
public sealed class WorkflowPickerWindow : Window
{
    private readonly ComboBox _list = new() { MinHeight = 30, Margin = new Thickness(0, 14, 0, 0) };
    private WorkflowPickerWindow(string title, string message, IReadOnlyList<ScheduleWorkflow> choices)
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · " + title; Width = 460; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["Muted"], Margin = new Thickness(0, 6, 0, 0) });
        _list.ItemsSource = choices; _list.SelectedIndex = 0;
        panel.Children.Add(_list);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var ok = new Button { Content = "Use This Workflow", IsDefault = true }; ok.SetResourceReference(StyleProperty, "Primary");
        ok.Click += (_, _) => DialogResult = _list.SelectedItem != null;
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) }); buttons.Children.Add(ok);
        panel.Children.Add(buttons);
        Content = panel;
    }

    public static ScheduleWorkflow? Pick(Window owner, string title, string message, IReadOnlyList<ScheduleWorkflow> choices)
    {
        var window = new WorkflowPickerWindow(title, message, choices) { Owner = owner };
        return window.ShowDialog() == true ? window._list.SelectedItem as ScheduleWorkflow : null;
    }
}