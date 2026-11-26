using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AutoWeaver.Services.Observation;

namespace AutoWeaver;

/// <summary>
/// Studio › Network: Network &amp; Console Intelligence for the Studio browser. Shows what the hub observed (already
/// redacted), linked to workflow steps. It only reads: opening it never starts the browser, and refreshes are
/// coalesced from the hub's change notifications (no polling while nothing happens).
/// </summary>
public partial class MainWindow
{
    public sealed record NetworkRow(string Badge, Brush BadgeBackground, Brush BadgeForeground, string Title, string Subtitle, object Source);
    private DispatcherTimer? _networkTimer;
    private int _networkPending;

    private void InitializeNetworkPanel()
    {
        _networkTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(400) };
        _networkTimer.Tick += (_, _) => { _networkTimer.Stop(); Interlocked.Exchange(ref _networkPending, 0); RefreshNetworkPanel(); };
        _engine.Observations.Changed += () =>
        {
            if (Interlocked.Exchange(ref _networkPending, 1) == 1) return;   // a refresh is already scheduled
            Dispatcher.BeginInvoke(() => { if (!_closing) _networkTimer.Start(); }, DispatcherPriority.Background);
        };
        RefreshNetworkPanel();
    }

    private Brush Res(string key) => (Brush)FindResource(key);

    private void RefreshNetworkPanel()
    {
        var hub = _engine.Observations;
        var requests = hub.Requests();
        var console = hub.ConsoleEntries();
        var issues = requests.Count(r => r.Outcome is RequestOutcome.HttpError or RequestOutcome.TransportError or RequestOutcome.Blocked) + console.Count(c => c.Level == "error");
        NetworkIssuePill.Visibility = issues > 0 ? Visibility.Visible : Visibility.Collapsed;
        var issueText = $"{issues} problem{(issues == 1 ? "" : "s")}: failed requests, error statuses or page errors";
        NetworkIssuePill.ToolTip = issueText;
        System.Windows.Automation.AutomationProperties.SetName(NetworkIssuePill, issueText);
        NetworkCapabilities.Text = hub.Capabilities.Count == 0
            ? "Observation starts with the browser. Opening this panel never starts it."
            : string.Join(" ", new[] { hub.Capabilities.GetValueOrDefault("network") is { } netCap ? "Network: " + netCap + "." : null, hub.Capabilities.GetValueOrDefault("console") is { } conCap ? "Console: " + conCap + "." : null }.Where(x => x != null))
              + (hub.DroppedRequests + hub.DroppedConsole > 0 ? $" Oldest entries dropped: {hub.DroppedRequests + hub.DroppedConsole}." : "") + " Addresses and messages are redacted.";
        if (NetworkPaused.IsChecked == true || SideTabs.SelectedItem != NetworkTab) return;
        var search = NetworkSearch.Text.Trim();
        var problemsOnly = NetworkIssuesOnly.IsChecked == true;
        var rows = new List<NetworkRow>();
        if (NetworkViewTimeline.IsChecked == true)
        {
            var entries = ExecutionTimeline.Build(hub);
            var origin = entries.Count > 0 ? entries[0].Time : DateTimeOffset.MinValue;
            foreach (var t in Enumerable.Reverse(entries))
            {
                if (problemsOnly && !t.Problem) continue;
                var (badge, bg, fg) = t.Problem ? (t.Category == "step" ? "FAIL" : "ERR", "ErrorBg", "Error") : t.Category switch
                {
                    "step" => ("STEP", "SuccessBg", "Success"), "navigation" => ("NAV", "InfoBg", "Info"), "request" => ("NET", "InfoBg", "Muted"),
                    "download" => ("FILE", "InfoBg", "Info"), "dialog" => ("DLG", "WarningBg", "Warning"), "page" => ("PAGE", "InfoBg", "Info"), _ => ("LOG", "InfoBg", "Muted")
                };
                var subtitle = $"+{(t.Time - origin).TotalSeconds:0.000} s · {t.Category}{(t.Detail.Length > 0 ? " · " + t.Detail : "")}{(t.Step != null && t.Category != "step" ? " · step " + t.Step : "")}";
                if (search.Length > 0 && !(t.Title + " " + subtitle).Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
                rows.Add(new(badge, Res(bg), Res(fg), t.Title, subtitle, t));
            }
        }
        else if (NetworkViewConsole.IsChecked == true)
        {
            foreach (var c in console.Reverse())
            {
                if (problemsOnly && c.Level is not ("error" or "warning")) continue;
                var (bg, fg) = c.Level switch { "error" => ("ErrorBg", "Error"), "warning" => ("WarningBg", "Warning"), _ => ("InfoBg", "Info") };
                var title = c.Text.Split('\n')[0];
                var subtitle = $"{Source(c.Source)}{(c.Location.Length > 0 ? " · " + c.Location : "")}{(c.StepLabel != null ? " · step " + c.StepLabel : "")} · {c.Time.ToLocalTime():HH:mm:ss}";
                if (search.Length > 0 && !(title + " " + subtitle).Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
                rows.Add(new(c.Level switch { "error" => "ERROR", "warning" => "WARN", _ => "INFO" }, Res(bg), Res(fg), title, subtitle, c));
            }
        }
        else
        {
            foreach (var r in requests.Reverse())
            {
                if (problemsOnly && r.Outcome is not (RequestOutcome.HttpError or RequestOutcome.TransportError or RequestOutcome.Blocked)) continue;
                var (badge, bg, fg) = r.Outcome switch
                {
                    RequestOutcome.TransportError => ("FAIL", "ErrorBg", "Error"),
                    RequestOutcome.Blocked => ("BLOCK", "ErrorBg", "Error"),
                    RequestOutcome.Cancelled => ("STOP", "InfoBg", "Muted"),
                    RequestOutcome.HttpError => (r.Status.ToString()!, "ErrorBg", "Error"),
                    RequestOutcome.Pending when r.Status is { } s => (s.ToString(), "InfoBg", "Info"),
                    RequestOutcome.Pending => ("…", "InfoBg", "Muted"),
                    _ when r.ResourceType == "websocket" => ("WS", "InfoBg", "Info"),
                    _ when r.ResourceType == "eventsource" => ("SSE", "InfoBg", "Info"),
                    _ => (r.Status?.ToString() ?? "OK", "SuccessBg", "Success")
                };
                var path = r.Origin.Length > 0 && r.Url.StartsWith(r.Origin, StringComparison.OrdinalIgnoreCase) ? r.Url[r.Origin.Length..] : r.Url;
                var title = $"{r.Method} {(path.Length == 0 ? "/" : path)}";
                var link = r.StepLabel != null ? $" · step {r.StepLabel}{(r.CorrelationLevel == Correlation.Possible ? " (possible)" : "")}" : r.CorrelationLevel == Correlation.Background ? " · background" : "";
                var subtitle = $"{r.ResourceType}{(r.DurationMs is { } ms ? $" · {ms:0} ms" : "")}{link} · {HostOf(r.Origin)}";
                if (search.Length > 0 && !(title + " " + subtitle + " " + badge).Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
                rows.Add(new(badge, Res(bg), Res(fg), title, subtitle, r));
            }
        }
        var selected = (NetworkList.SelectedItem as NetworkRow)?.Source;
        NetworkList.ItemsSource = rows;
        if (selected != null) NetworkList.SelectedItem = rows.FirstOrDefault(row => ReferenceEquals(row.Source, selected));
    }

    private static string Source(string source) => source switch { "exception" => "script error", "rejection" => "unhandled rejection", "browser" => "browser report", _ => "console" };
    private static string HostOf(string origin) => Uri.TryCreate(origin, UriKind.Absolute, out var u) ? u.Authority : origin;

    private void NetworkView_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) { NetworkDetail.Text = "Select a request or message to see its details."; NetworkPreviewButton.Visibility = Visibility.Collapsed; RefreshNetworkPanel(); } }
    private void NetworkFilter_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) RefreshNetworkPanel(); }
    private void NetworkClear_Click(object sender, RoutedEventArgs e)
    {
        _engine.Observations.Clear();
        NetworkDetail.Text = "Select a request or message to see its details.";
        NetworkPreviewButton.Visibility = Visibility.Collapsed;
        RefreshNetworkPanel();
    }

    private void NetworkList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        NetworkPreviewButton.Visibility = Visibility.Collapsed;
        switch ((NetworkList.SelectedItem as NetworkRow)?.Source)
        {
            case ObservedRequest r:
                var text = new StringBuilder();
                text.AppendLine($"{r.Method} {r.Url}");
                text.AppendLine($"Result: {FailureDiagnosis.Describe(r)}{(r.Outcome == RequestOutcome.HttpError && r.Status is { } s ? " — " + HttpMeaning.Describe(s) : "")}");
                if (r.Failure != null) text.AppendLine("Failure: " + r.Failure + (r.Outcome == RequestOutcome.TransportError ? " (no response: a connection problem, not the website's answer)" : ""));
                text.AppendLine($"Type: {r.ResourceType} · started by: {r.Initiator}{(r.MimeType.Length > 0 ? " · content: " + r.MimeType : "")}{(r.Bytes is { } b ? $" · {b:N0} bytes" : "")}{(r.FromCache ? " · from cache" : "")}{(r.FromServiceWorker ? " · from a service worker" : "")}");
                text.AppendLine($"Started {r.Started.ToLocalTime():HH:mm:ss.fff}{(r.DurationMs is { } ms ? $", took {ms:0} ms" : ", not finished")}");
                foreach (var hop in r.Redirects) text.AppendLine("Redirected from: " + hop);
                text.AppendLine(r.StepLabel != null ? $"Workflow step: {r.StepLabel} ({(r.CorrelationLevel == Correlation.Likely ? "caused by the step" : "during the step; the link is not certain")})"
                    : r.CorrelationLevel == Correlation.Background ? "Not linked to a step: the page repeats this request by itself (polling) or keeps it open." : "Not linked to a workflow step.");
                if (r.Preview != null) text.AppendLine("Response preview (redacted): " + r.Preview);
                NetworkDetail.Text = text.ToString().TrimEnd();
                if (r.Preview == null && r.Outcome is RequestOutcome.Completed or RequestOutcome.HttpError && r.ResourceType is "xhr" or "fetch" or "document")
                    NetworkPreviewButton.Visibility = Visibility.Visible;
                break;
            case TimelineEntry t:
                NetworkDetail.Text = $"{t.Time.ToLocalTime():HH:mm:ss.fff} · {t.Category}{(t.Problem ? " · problem" : "")}\n{t.Title}{(t.Detail.Length > 0 ? "\n" + t.Detail : "")}{(t.Step != null ? "\nWorkflow step: " + t.Step : "")}";
                break;
            case ObservedConsole c:
                NetworkDetail.Text = $"{Source(c.Source)} · {c.Level} · {c.Time.ToLocalTime():HH:mm:ss.fff}\n{c.Text}{(c.Location.Length > 0 ? "\nWhere: " + c.Location : "")}{(c.StepLabel != null ? "\nDuring workflow step: " + c.StepLabel : "")}";
                break;
            default:
                NetworkDetail.Text = "Select a request or message to see its details.";
                break;
        }
    }

    /// <summary>Network › Export: the timeline as text, or the requests as a sanitised HAR (no headers, cookies or bodies).</summary>
    private void NetworkExport_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = NetworkExportButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var timeline = new MenuItem { Header = "Save The _Timeline" };
        timeline.Click += (_, _) => SaveObservations("timeline", "Text file (*.txt)|*.txt", () => ExecutionTimeline.ToText(ExecutionTimeline.Build(_engine.Observations, includeSubresources: true)));
        var har = new MenuItem { Header = "Save Requests As _HAR (Redacted)", ToolTip = HarExport.PrivacyNote };
        har.Click += (_, _) => SaveObservations("requests", "HTTP Archive (*.har)|*.har", () => HarExport.Build(_engine.Observations.Requests(), typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? ""));
        menu.Items.Add(timeline); menu.Items.Add(har);
        NetworkExportButton.ContextMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>UI checks only: the file a save dialog would have returned (no dialog is shown).</summary>
    internal static Func<string, string?>? SavePathForChecks { get; set; }

    private void SaveObservations(string name, string filter, Func<string> content)
    {
        if (SavePathForChecks?.Invoke(name) is { } chosen) { System.IO.File.WriteAllText(chosen, content()); return; }
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = filter, FileName = $"autoweaver-{name}-{DateTime.Now:yyyyMMdd-HHmmss}", AddExtension = true, OverwritePrompt = true };
        if (dialog.ShowDialog(this) != true) return;
        try { System.IO.File.WriteAllText(dialog.FileName, content()); Log($"Saved {System.IO.Path.GetFileName(dialog.FileName)} (redacted: addresses masked; no headers, cookies or bodies)."); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { Log("Could not save the file: " + ex.Message); }
    }

    /// <summary>UI checks only: sample observations (no browser) and the Network tab selected, for the layout screenshot.</summary>
    internal void PreviewNetwork(bool console = false, bool timeline = false)
    {
        var hub = _engine.Observations;
        var clock = DateTimeOffset.UtcNow; hub.Now = () => clock = clock.AddMilliseconds(37);   // preview only: entries spaced in time
        hub.Capabilities["network"] = "requests, responses, redirects, failures, cache and service-worker flags, initiator, WebSockets, event streams";
        hub.Capabilities["console"] = "script errors, unhandled rejections and browser reports";
        void Req(string id, string method, string url, string type, int? status, bool fail = false)
        {
            hub.RequestStarted("studio", id, method, url, type, type is "xhr" or "fetch" ? "script" : "parser");
            if (fail) { hub.RequestFailed("studio", id, "net::ERR_CONNECTION_REFUSED"); return; }
            if (status is { } st) { hub.ResponseReceived("studio", id, st, "", "application/json"); hub.RequestFinished("studio", id, 1840); }
        }
        Req("1", "GET", "https://shop.example.com/orders?page=2", "document", 200);
        Req("2", "GET", "https://shop.example.com/api/poll?ts=1794936832963", "fetch", 200);
        hub.Mark("studio", "navigation", "https://shop.example.com/orders?page=2", "HTTP 200");
        hub.BeginAction("s1", "Save order", "click");
        Req("3", "POST", "https://shop.example.com/api/orders/save?token=abc123", "fetch", 422);
        Req("4", "GET", "https://partner.example.net/stock", "xhr", null, fail: true);
        Req("5", "GET", "https://shop.example.com/api/orders/481", "fetch", 200);
        hub.Console("studio", "error", "rejection", "Error: Order service rejected the request", "");
        hub.EndAction();
        hub.StepEnded("studio", "s1", "Save order", "click", "Failed", "the server answered 422");
        Req("6", "GET", "wss://shop.example.com/live", "websocket", 101);
        Req("7", "GET", "https://cdn.example.com/app.js", "script", null);
        hub.Console("studio", "warning", "browser", "Mixed Content: the page requested an insecure image http://img.example.com/a.png", "https://shop.example.com/orders");
        hub.Console("studio", "error", "exception", "TypeError: Cannot read properties of undefined (reading 'id')", "https://shop.example.com/app.js:120:14");
        SideTabs.SelectedItem = NetworkTab;
        if (console) NetworkViewConsole.IsChecked = true;
        if (timeline) NetworkViewTimeline.IsChecked = true;
        RefreshNetworkPanel();
        NetworkList.SelectedIndex = console || timeline ? 0 : 3;
    }

    private async void NetworkPreview_Click(object sender, RoutedEventArgs e)
    {
        if ((NetworkList.SelectedItem as NetworkRow)?.Source is not ObservedRequest r) return;
        NetworkPreviewButton.IsEnabled = false;
        try
        {
            // Reads only from the running browser's memory; never starts or reloads anything.
            var body = await _engine.Observations.ReadBodyAsync(r, 65536, CancellationToken.None);
            if (body == null) NetworkDetail.Text += "\nResponse preview: no longer available (the browser was released or the response was not kept).";
            NetworkList_SelectionChanged(NetworkList, null!);
        }
        finally { NetworkPreviewButton.IsEnabled = true; }
    }
}
