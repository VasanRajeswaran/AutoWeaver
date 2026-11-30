using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Everything that talks to the jobs server (AW Jobs): the connection, which runs send screenshots, whether the
/// upcoming schedule is shared with the website, and the upload queue. Settings are saved for this Windows account
/// (the key encrypted) and are read by the studio and the Server Worker alike.
/// </summary>
public sealed class JobsServerWindow : HostableWindow
{
    private static readonly Brush MutedBrush = (Brush)Application.Current.Resources["Muted"];

    public JobsServerWindow()
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Jobs server"; Width = 700; Height = 820; MinWidth = 560; MinHeight = 520; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        JobReportSettings settings; var readError = "";
        try { settings = JobReporting.Load(); } catch { settings = new(); readError = "The saved settings could not be read. Enter them again to replace them."; }
        var hasKey = false;
        try { hasKey = JobReporting.Key(settings).Length > 0; } catch { readError = "The saved API key could not be read on this account. Enter it again."; }

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(UiTheme.PageTitle("Jobs server"));
        panel.Children.Add(Hint("Reports each run (times, steps, run log and, if you choose, screenshots) to your AW Jobs website, and can show your upcoming scheduled runs there. Applies to studio runs and to the Server Worker."));

        // 1 · Connection
        panel.Children.Add(Section("1", "Connection"));
        var connection = new StackPanel();
        var enabled = new CheckBox { Content = "Report runs to the jobs server", IsChecked = settings.Enabled, Margin = new Thickness(0, 0, 0, 12) };
        connection.Children.Add(enabled);
        connection.Children.Add(Label("API endpoint (the jobs site's api.php)"));
        var endpoint = new TextBox { Text = settings.Endpoint };
        connection.Children.Add(endpoint);
        connection.Children.Add(Label(hasKey ? "API key (saved; leave blank to keep it)" : "API key"));
        var key = new PasswordBox();
        connection.Children.Add(key);
        connection.Children.Add(Hint("The key is encrypted for this Windows account."));
        var viaVpn = new CheckBox { Content = "Send only through a verified VPN connection (recommended)", IsChecked = settings.RouteThroughVpn, Margin = new Thickness(0, 12, 0, 0) };
        viaVpn.SetResourceReference(ForegroundProperty, "Text");
        connection.Children.Add(viaVpn);
        var routeHint = Hint("");
        void ShowRoute() => routeHint.Text = viaVpn.IsChecked == true
            ? "Reports, live previews, the schedule and WhatsApp alerts go out only through a run's tunnel (or the browsing VPN) while it is verified. Otherwise they wait, encrypted on this computer; an alert that cannot be sent is dropped."
            : "NOT PROTECTED: uploads use this computer's normal connection, so the jobs server sees your real IP address.";
        routeHint.Foreground = viaVpn.IsChecked == true ? MutedBrush : UiTheme.Warning;
        viaVpn.Checked += (_, _) => { ShowRoute(); routeHint.Foreground = MutedBrush; };
        viaVpn.Unchecked += (_, _) => { ShowRoute(); routeHint.Foreground = UiTheme.Warning; };
        ShowRoute();
        connection.Children.Add(routeHint);
        var control = new CheckBox { Content = "Between runs, check for force runs and refresh the schedule over the normal connection", IsChecked = settings.ControlOverNormalConnection, Margin = new Thickness(0, 12, 0, 0) };
        control.SetResourceReference(ForegroundProperty, "Text");
        connection.Children.Add(control);
        connection.Children.Add(UiTheme.Help("Applies only while no verified VPN tunnel is up. Only the force run requests and the schedule (names and run times) use it; run reports, screenshots and logs follow the setting above."));
        panel.Children.Add(Boxed(connection));

        // 2 · Screenshots
        panel.Children.Add(Section("2", "Screenshots"));
        var shots = new StackPanel();
        RadioButton Choice(string title, string detail, string value)
        {
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold });
            text.Children.Add(Hint(detail));
            var radio = new RadioButton { Content = text, GroupName = "shots", IsChecked = settings.Screenshots == value, Tag = value, Margin = new Thickness(0, 0, 0, 10) };
            radio.SetResourceReference(ForegroundProperty, "Text");
            shots.Children.Add(radio);
            return radio;
        }
        var all = Choice("Every run", "Manual, debug, background and scheduled runs all send screenshots.", JobReportSettings.AllRuns);
        var scheduled = Choice("Only scheduled runs", "Runs you start yourself report times, steps and the run log, without screenshots.", JobReportSettings.ScheduledRuns);
        var none = Choice("Never", "No run sends screenshots; the website still shows each run's times, steps and log.", JobReportSettings.NoRuns);
        if (all.IsChecked != true && scheduled.IsChecked != true && none.IsChecked != true) all.IsChecked = true;
        shots.Children.Add(Hint("Covers the final screenshot, step evidence and the live preview while a run is going. Screenshots show whatever is visible on the browser page. The website marks runs sent without screenshots as \"Screenshots off\"."));
        panel.Children.Add(Boxed(shots));

        // 3 · Scheduled runs on the website
        panel.Children.Add(Section("3", "Scheduled runs on the website"));
        var share = new CheckBox { Content = "Show my upcoming scheduled runs on the jobs website", IsChecked = settings.PublishSchedules };
        var shareBox = new StackPanel();
        shareBox.Children.Add(share);
        shareBox.Children.Add(Hint("Sends workflow names, plan descriptions and run times for the next 7 days: never steps, values or VPN details. Turning this off clears the schedule from the website."));
        panel.Children.Add(Boxed(shareBox));

        // 4 · Force runs from the website
        panel.Children.Add(Section("4", "Force runs"));
        var force = new StackPanel();
        var forceBanner = new ContentControl();
        var forceLine = UiTheme.Body("");
        forceLine.TextWrapping = TextWrapping.Wrap;
        var pollLine = UiTheme.Help("");
        force.Children.Add(forceBanner);
        force.Children.Add(forceLine);
        force.Children.Add(pollLine);
        force.Children.Add(UiTheme.Help("The website's Force run button runs a schedule's workflow once in the Server Worker. If another workflow is running, it waits (Awaiting) and starts as soon as that run ends. Checked every 30 seconds by the Server Worker, or by the studio while the worker is not running."));
        void ShowForce()
        {
            var state = ForceRunStore.LoadStatus();
            forceLine.Text = ForceText(state);
            pollLine.Text = state.LastPollAt is { } polled
                ? $"Last checked {polled.ToLocalTime():HH:mm:ss} by the {state.LastPollBy ?? "studio"}" + (string.IsNullOrEmpty(state.LastPollNote) ? "." : " · " + state.LastPollNote)
                : "Not checked yet.";
            var rejected = state.KeyRejectedAt is { } at && DateTimeOffset.UtcNow - at < ForceRunCoordinator.KeyPause;
            forceBanner.Content = rejected ? UiTheme.Banner(ForceRunCoordinator.KeyRejectedText + " Force runs are paused until the key is saved again, or for 10 minutes.", UiStatus.Error) : null;
        }
        ShowForce();
        var forceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        forceTimer.Tick += (_, _) => ShowForce();
        force.Loaded += (_, _) => forceTimer.Start();
        force.Unloaded += (_, _) => forceTimer.Stop();
        panel.Children.Add(Boxed(force));

        // 5 · Upload queue
        panel.Children.Add(Section("5", "Upload queue"));
        var queue = new StackPanel();
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = readError.Length > 0 ? readError : JobReporting.LastStatus + " " + SchedulePublisher.LastStatus };
        queue.Children.Add(status);
        queue.Children.Add(Hint("Reports that could not be sent stay encrypted on this computer and are retried while AutoWeaver or the Server Worker is running."));
        var retry = new Button { Content = "Retry pending reports", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        retry.Click += async (_, _) => { retry.IsEnabled = false; status.Text = "Retrying pending reports"; await JobReporting.FlushAsync(); status.Text = JobReporting.LastStatus; retry.IsEnabled = true; };
        queue.Children.Add(retry);
        panel.Children.Add(Boxed(queue));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 0, 8, 0), MinWidth = 90 });
        var save = new Button { Content = "Save", IsDefault = true, MinWidth = 90 };
        save.SetResourceReference(StyleProperty, "Primary");
        buttons.Children.Add(save);
        panel.Children.Add(buttons);
        save.Click += (_, _) =>
        {
            try
            {
                var policy = scheduled.IsChecked == true ? JobReportSettings.ScheduledRuns : none.IsChecked == true ? JobReportSettings.NoRuns : JobReportSettings.AllRuns;
                var keyText = key.Password.Length > 0 ? key.Password : hasKey ? JobReporting.Key(settings) : "";
                JobReporting.Save(enabled.IsChecked == true, endpoint.Text.Trim(), keyText, policy, share.IsChecked == true, viaVpn.IsChecked == true, control.IsChecked == true);
                // A saved key lifts the pause after "API key rejected" straight away (the saved key is new, so its fingerprint differs).
                if (key.Password.Length > 0) { ForceRunStore.UpdateStatus(s => { s.KeyRejectedAt = null; s.KeyRejectedFor = null; }); ShowForce(); }
                key.Clear();
                Accept("Jobs server settings saved. They apply from the next run."); if (IsHosted) status.Text = "Saved. These settings apply from the next run.";
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };
    }

    /// <summary>The last request and its state: Waiting, Awaiting: reason, Running, Done, Failed …</summary>
    internal static string ForceText(ForceRunStatus state)
    {
        if (state.State == null) return "No force run requested yet.";
        var what = state.State switch
        {
            "Awaiting" => "Awaiting" + (string.IsNullOrEmpty(state.Detail) ? "" : ": " + state.Detail),
            _ => state.State + (string.IsNullOrEmpty(state.Detail) ? "" : " · " + state.Detail)
        };
        return $"Last request: {state.Workflow ?? "workflow not named"} · {what}" + (state.StateAt is { } at ? $" ({at.ToLocalTime():ddd HH:mm})" : "");
    }

    private static FrameworkElement Section(string number, string title)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 20, 0, 9) };
        row.Children.Add(new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(4), Background = (Brush)Application.Current.Resources["Raised"], Margin = new Thickness(0, 0, 9, 0),
            Child = new TextBlock { Text = number, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        });
        row.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }
    private static Border Boxed(UIElement child)
    {
        var card = new Border { Child = child };
        card.SetResourceReference(StyleProperty, "Card");
        return card;
    }
    private static TextBlock Label(string text) => new() { Text = text, FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(0, 10, 0, 5) };
    private static TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(0, 4, 0, 0) };
}
