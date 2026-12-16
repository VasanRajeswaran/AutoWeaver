using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Preferences › Browser &amp; engine updates. One status line at the top says what is happening and offers the one
/// useful action: Install when a browser is missing or older than the one this release was tested with. One card per
/// component shows what is installed and how to go back; then the settings and a short history. Testing newer versions on
/// this computer is opt-in; only then does the page also offer to check, and say why a version was not accepted.
/// </summary>
public sealed class EngineUpdatesWindow : HostableWindow
{
    private static readonly Brush MutedBrush = (Brush)Application.Current.Resources["Muted"];
    private static readonly Brush Good = new SolidColorBrush(UiTheme.C("Success"));
    private static readonly Brush Info = new SolidColorBrush(UiTheme.C("AccentText"));
    private static readonly Brush Warn = new SolidColorBrush(UiTheme.C("Warning"));
    private readonly StackPanel _body = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private TextBlock? _liveLine;
    private ProgressBar? _installProgress;
    private bool _wasRunning;
    private DateTime _startedAt = DateTime.MinValue;
    private bool _showAllHistory;
    /// <summary>Starts an update pass (tests replace it, so a check never downloads anything).</summary>
    internal static Action<bool> StartUpdate = force => EngineMaintenance.Start(force);
    /// <summary>Downloads and switches on the browsers this release was tested with (tests replace it).</summary>
    internal static Action StartInstall = () => _ = EngineInstaller.Start();
    private bool _wasInstalling;

    public EngineUpdatesWindow()
    {
        SetResourceReference(StyleProperty, typeof(Window));
        Title = "AutoWeaver · Browser & Engine Updates"; Width = 780; Height = 880; MinWidth = 600; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var outer = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        Content = new ScrollViewer { Content = outer, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        outer.Children.Add(UiTheme.PageTitle("Browser & Engine Updates"));
        outer.Children.Add(Hint("Install downloads the browsers this version of AutoWeaver was tested with over your normal internet connection, then restarts AutoWeaver."));
        outer.Children.Add(_body);
        Fill();
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private static bool Installing => EngineInstaller.Running;
    private bool Running => !Installing && EngineStore.UpdateRunning || DateTime.UtcNow - _startedAt < TimeSpan.FromSeconds(8);

    private void Tick()
    {
        var installing = Installing; var running = Running;
        if (running != _wasRunning || installing != _wasInstalling) { Fill(); return; }
        if (installing && _installProgress != null) { _installProgress.IsIndeterminate = EngineInstaller.ProgressPercent == 0; _installProgress.Value = EngineInstaller.ProgressPercent; }
        if (installing && _liveLine != null) _liveLine.Text = EngineInstaller.Status;
        else if (running && _liveLine != null) _liveLine.Text = LastLogLine() ?? "Starting";
    }

    private static string? LastLogLine()
    {
        try
        {
            if (!File.Exists(EngineStore.LogPath)) return null;
            using var stream = new FileStream(EngineStore.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(Math.Max(0, stream.Length - 4096), SeekOrigin.Begin);
            var last = new StreamReader(stream).ReadToEnd().Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            return last != null && last.Length > 21 ? last[21..] : last;   // drop the timestamp
        }
        catch (IOException) { return null; }
    }

    private void StartCheck()
    {
        StartUpdate(true);
        _startedAt = DateTime.UtcNow;
        Fill();
    }

    private void Install()
    {
        StartInstall();
        Fill();
    }

    // ------------------------------------------------------------------ layout

    private void Fill()
    {
        _body.Children.Clear();
        _wasInstalling = Installing;
        var running = Running; _wasRunning = running;
        var m = EngineStore.Load();
        var parts = new[]
        {
            Describe(m, EngineStore.Patchright, "Patchright engine", "Drives background runs.", m.Component(EngineStore.Patchright).Active?.Version ?? EngineUpdater.BundledPatchrightVersion),
            Describe(m, EngineStore.Browser, "Private background browser", "Chrome for Testing, kept in AutoWeaver's folder; used by background runs and the server worker.", m.Component(EngineStore.Browser).Active?.Version),
            Describe(m, EngineStore.WebView2, "Studio browser", "Microsoft WebView2 (private copy), used by the Studio.", m.Component(EngineStore.WebView2).Active?.Version),
        };
        if (m.BackgroundBrowser == "edge") _body.Children.Add(EdgeWarning());
        _body.Children.Add(Banner(m, parts, running));
        foreach (var part in parts) _body.Children.Add(Card(part, running || Installing));
        _body.Children.Add(SettingsSection(m));
        _body.Children.Add(HistorySection(m));
        var footer = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
        footer.Children.Add(Button("View the full update log", () => { if (File.Exists(EngineStore.LogPath)) Process.Start(new ProcessStartInfo("notepad.exe", EngineStore.LogPath) { UseShellExecute = true }); }));
        footer.Children.Add(Button("Refresh", Fill));
        _body.Children.Add(footer);
    }

    private sealed record Part(string Key, string Name, string Purpose, string? Installed, string? Latest, string State, string? Reason, EngineComponentState Component, string Details);

    private static Part Describe(EngineManifest m, string key, string name, string purpose, string? installed)
    {
        var c = m.Component(key);
        // Newer releases matter only when this computer is asked to test them; otherwise the compatible version is the latest.
        var latest = m.TestNewerVersions ? c.LatestSeen : null;
        if (key == EngineStore.Browser && EngineInstaller.BrowserNeeded(m)) latest = EngineInstaller.BrowserVersion;
        if (key == EngineStore.WebView2 && EngineInstaller.StudioNeeded(m)) latest = EngineInstaller.StudioVersion;
        var newer = latest != null && installed != null && Newer(latest, installed);
        var rejection = m.History.LastOrDefault(h => h.Component == key && h.Version == latest && h.Result is "rejected" or "failed");
        var state = installed == null ? "missing" : !newer ? "current" : rejection != null ? "rejected" : "available";
        var details = key switch
        {
            var k when k == EngineStore.Patchright => c.Active != null ? $"build {c.Active.BuildId} · Node.js {c.Active.NodeVersion ?? "bundled"}{(c.Active.Commit is { Length: > 0 } commit ? " · commit " + commit[..Math.Min(10, commit.Length)] : "")}" : "bundled with this version of AutoWeaver",
            var k when k == EngineStore.Browser => c.Active != null ? $"from {c.Active.Source}" + (m.LatestEdgeStable != null ? $" · latest Microsoft Edge {m.LatestEdgeStable} (for comparison only)" : "") : "background runs wait for it and never fall back to Edge by themselves",
            _ => c.Active != null ? (m.StudioRuntime == "fixed" ? "private copy in use" : "installed, but the shared system runtime is chosen") : "the shared system runtime is used until it is installed",
        };
        if (c.Active?.Tests is { Length: > 0 } tests) details += " · verified: " + tests;
        return new(key, name, purpose, installed, latest, state, rejection?.Reason, c, details);
    }

    private static bool Newer(string a, string b) =>
        Version.TryParse(a, out var va) && Version.TryParse(b, out var vb) ? va > vb : !string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private UIElement Banner(EngineManifest m, Part[] parts, bool running)
    {
        Brush accent; string headline; string? detail = null; Button? action = null;
        var rejected = parts.Where(p => p.State == "rejected").ToList();
        var available = parts.Where(p => p.State == "available").ToList();
        if (Installing)
        {
            accent = Info; headline = "Installing";
            detail = EngineInstaller.Status;
        }
        else if (EngineInstaller.Error is { } installError)
        {
            accent = Warn; headline = "Installation could not finish."; detail = installError;
            action = Button("Try again", Install, primary: true);
        }
        else if (EngineInstaller.Needed(m))
        {
            // Offered even while a test of a newer version runs: Install stops that test.
            var missing = parts.Any(p => p.State == "missing");
            accent = EngineInstaller.Error != null || missing ? Warn : Info;
            headline = EngineInstaller.Error != null ? "The browsers could not be installed." : missing ? "AutoWeaver's browsers are not installed yet." : "Newer browsers are ready to install.";
            detail = EngineInstaller.Error ?? (missing ? "Background runs and the server worker need them." : "Download and install the latest stable browsers.") + " AutoWeaver restarts by itself when they are installed.";
            action = Button(EngineInstaller.Error != null ? "Try again" : "Install", Install, primary: true);
        }
        else if (EngineInstaller.RestartNeeded)
        {
            accent = Good; headline = "The browsers are installed.";
            detail = "Restart AutoWeaver to use them.";
            if (Application.Current.MainWindow is MainWindow studio) action = Button("Restart now", studio.RestartStudio, primary: true);
        }
        else if (running)
        {
            accent = Info; headline = "Checking for updates";
            detail = LastLogLine() ?? "Starting";
        }
        else if (rejected.Count > 0)
        {
            accent = Warn;
            headline = string.Join(" ", rejected.Select(p => $"{p.Name} {p.Latest} was not installed."));
            detail = "It failed a test, so you are still on the version that works. " + string.Join(" ", rejected.Select(p => p.Reason).Where(r => !string.IsNullOrEmpty(r)).Distinct().Select(Plain));
            action = Button("Try again", StartCheck, primary: true);
        }
        else if (available.Count > 0)
        {
            accent = Info; headline = "An update is available: " + string.Join(", ", available.Select(p => $"{p.Name} {p.Latest}")) + ".";
            detail = "It is tested before it is switched on; running workflows finish on the version they started with.";
            action = Button("Update now", StartCheck, primary: true);
        }
        else if (!m.TestNewerVersions)
        {
            accent = Good; headline = "Everything is installed.";
            detail = "Install downloads the latest stable browsers and restarts AutoWeaver.";
            action = Button("Install latest", Install, primary: true);
        }
        else
        {
            accent = Good; headline = "Everything is up to date.";
            detail = m.LastCheck is { } at ? $"Last checked {Ago(at)}." : "Not checked yet.";
            action = Button("Check now", StartCheck, primary: true);
        }
        foreach (var warning in parts.Select(p => p.Component.Warning).Where(w => !string.IsNullOrEmpty(w)))
            detail += (detail?.Length > 0 ? "\n" : "") + "⚠ " + warning;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = headline, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = accent });
        if (detail != null)
        {
            var line = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 0), Foreground = MutedBrush };
            if (running || Installing) _liveLine = line;
            text.Children.Add(line);
        }
        _installProgress = null;
        if (running || Installing)
        {
            _installProgress = new ProgressBar { IsIndeterminate = !Installing || EngineInstaller.ProgressPercent == 0,
                Value = EngineInstaller.ProgressPercent, Height = 3, Margin = new Thickness(0, 8, 0, 0) };
            text.Children.Add(_installProgress);
        }
        grid.Children.Add(text);
        if (action != null) { action.VerticalAlignment = VerticalAlignment.Center; action.Margin = new Thickness(16, 0, 0, 0); Grid.SetColumn(action, 1); grid.Children.Add(action); }
        var border = new Border { Child = grid, BorderBrush = StatusEdge(accent), BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 16, 0, 4), CornerRadius = new CornerRadius(6) };
        border.Background = UiTheme.TintFace(accent, 0x2A, 0x0E);
        return border;
    }

    /// <summary>A status banner's outline: its status colour, softened, all the way round (never a side stripe).</summary>
    private static Brush StatusEdge(Brush status) => status is SolidColorBrush solid ? new SolidColorBrush(solid.Color) { Opacity = 0.45 } : UiTheme.Line;

    /// <summary>Shown whenever the installed Edge is chosen for background runs.</summary>
    private UIElement EdgeWarning()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = "Background runs use the installed Microsoft Edge (not isolated).", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Warn, TextWrapping = TextWrapping.Wrap });
        text.Children.Add(new TextBlock { Text = "Edge's own services (account sign-in, sync, updates) can connect to Microsoft directly, bypassing the VPN or proxy that protects the pages your workflows open. It is refused while the network kill switch is on. The private browser has none of these services.", FontSize = 12, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        grid.Children.Add(text);
        var use = Button("Use the private browser", () => { var x = EngineStore.Load(); x.BackgroundBrowser = "private"; EngineStore.Save(x); Fill(); }, primary: true);
        use.VerticalAlignment = VerticalAlignment.Center; use.Margin = new Thickness(16, 0, 0, 0); Grid.SetColumn(use, 1); grid.Children.Add(use);
        return new Border { Child = grid, BorderBrush = StatusEdge(Warn), BorderThickness = new Thickness(1), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 16, 0, 0), CornerRadius = new CornerRadius(6), Background = UiTheme.TintFace(Warn, 0x2A, 0x0E) };
    }

    private UIElement Card(Part p, bool running)
    {
        var stack = new StackPanel();
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition()); top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var names = new StackPanel();
        names.Children.Add(new TextBlock { Text = p.Name, FontSize = 14, FontWeight = FontWeights.SemiBold });
        names.Children.Add(new TextBlock { Text = p.Purpose, FontSize = 11, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap });
        top.Children.Add(names);
        var version = new TextBlock { Text = p.Installed ?? "not installed", FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 0, 0) };
        Grid.SetColumn(version, 1); top.Children.Add(version);
        stack.Children.Add(top);

        var (chip, brush) = p.State switch
        {
            "current" => ("✓ Up to date" + (p.Latest != null ? $" (latest is {p.Latest})" : ""), Good),
            "available" => ($"↑ Version {p.Latest} is available", Info),
            "rejected" => ($"✗ Version {p.Latest} failed its tests and was not installed", Warn),
            _ => ("Not installed", Warn),
        };
        stack.Children.Add(new TextBlock { Text = chip, Foreground = brush, FontWeight = FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap });
        if (p.State == "rejected" && !string.IsNullOrEmpty(p.Reason))
            stack.Children.Add(new TextBlock { Text = "Why: " + Plain(p.Reason), TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 2, 0, 0) });
        if (p.Component.DiscoveryFailedSince is { } since)
            stack.Children.Add(new TextBlock { Text = $"⚠ The official release list could not be read since {since.ToLocalTime():d MMM HH:mm}.", Foreground = Warn, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        stack.Children.Add(new TextBlock { Text = p.Details, Foreground = MutedBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });

        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (p.State == "rejected") buttons.Children.Add(Button($"Try {p.Latest} again", StartCheck, enabled: !running));
        if (p.Component.Previous is { } previous && p.Key != EngineStore.WebView2)
            buttons.Children.Add(Button($"Go back to {previous.Version}", () =>
            {
                var ok = EngineStore.Rollback(p.Key, "Restored by the user.");
                UiDialog.Show(DialogOwner, ok ? $"{p.Name} {previous.Version} is active again for new runs." : "It could not be restored (an update may be running). Try again in a moment.", Title);
                Fill();
            }, enabled: !running));
        if (buttons.Children.Count > 0) stack.Children.Add(buttons);
        var card = new Border { Child = stack, Margin = new Thickness(0, 10, 0, 0) };
        card.SetResourceReference(StyleProperty, "Card");
        return card;
    }

    private UIElement SettingsSection(EngineManifest m)
    {
        var choice = new StackPanel();
        var auto = new CheckBox { Content = "Look for newer browsers once a day and test them on this computer before use", IsChecked = m.TestNewerVersions };
        auto.SetResourceReference(ForegroundProperty, "Text");
        auto.Click += (_, _) => { var x = EngineStore.Load(); x.TestNewerVersions = auto.IsChecked == true; EngineStore.Save(x); Fill(); };
        choice.Children.Add(auto);
        choice.Children.Add(Hint("Off: AutoWeaver keeps the versions it was tested with. On: the tests can take up to 45 minutes, need a working VPN, and never start within 20 minutes of a scheduled run."));
        choice.Children.Add(new TextBlock { Text = "Browser for background runs", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 0) });
        void Option(string text, string detail, string value)
        {
            var panel = new StackPanel(); panel.Children.Add(new TextBlock { Text = text }); panel.Children.Add(Hint(detail));
            var radio = new RadioButton { Content = panel, GroupName = "browser", IsChecked = m.BackgroundBrowser == value, Margin = new Thickness(0, 8, 0, 0) };
            // With the kill switch on, Edge cannot be isolated: it cannot be chosen (runs would be refused anyway).
            if (value == "edge" && FirewallEnforcement.Required()) { radio.IsEnabled = false; panel.Children.Add(Hint("Not available while the network kill switch is on.")); }
            radio.SetResourceReference(ForegroundProperty, "Text");
            radio.Checked += (_, _) =>
            {
                if (value == "edge" && UiDialog.Show(DialogOwner, "The installed Microsoft Edge is NOT network-isolated: its own services connect to Microsoft outside the VPN, and it cannot be firewalled without affecting your own Edge. Use it anyway for background runs?", Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                { Fill(); return; }
                var x = EngineStore.Load(); x.BackgroundBrowser = value; EngineStore.Save(x);
                Fill();
            };
            choice.Children.Add(radio);
        }
        Option("Private browser (recommended)", "Chrome for Testing in AutoWeaver's folder: no Microsoft account services, reports itself as Chromium. Background runs wait until it is installed and never fall back to Edge by themselves.", "private");
        Option("Installed Microsoft Edge (not isolated)", "Your own Edge. Its account services connect to Microsoft outside the VPN. Used only when chosen here, and refused while the network kill switch is on.", "edge");
        choice.Children.Add(Hint("A change applies to new background runs; a running workflow is never switched."));
        var fw = FirewallEnforcement.Required()
            ? (m.Component(EngineStore.Browser).Active is { } b ? FirewallEnforcement.Verify(b.Path).Detail : "on; no private browser yet")
            : "off (switching it on permanently needs your separate approval; see NETWORK-ENFORCEMENT.md)";
        choice.Children.Add(new TextBlock { Text = "Network kill switch: " + fw, FontSize = 12, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
        return Section("Settings", choice);
    }

    private UIElement HistorySection(EngineManifest m)
    {
        var list = new StackPanel();
        var entries = m.History.AsEnumerable().Reverse().ToList();
        foreach (var h in entries.Take(_showAllHistory ? 200 : 8))
        {
            var (mark, brush) = h.Result switch
            {
                "activated" => ("✓", Good), "up to date" => ("✓", Good), "rolled back" => ("↶", Info),
                "rejected" or "failed" => ("✗", Warn), _ => ("•", MutedBrush),
            };
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new TextBlock { Text = mark, Foreground = brush, FontWeight = FontWeights.Bold });
            var when = new TextBlock { Text = h.At.ToLocalTime().ToString("d MMM HH:mm"), Foreground = MutedBrush, FontSize = 12 }; Grid.SetColumn(when, 1); row.Children.Add(when);
            var what = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Text = $"{FriendlyComponent(h.Component)} {h.Version} · {h.Result}" + (h.Reason.Length > 0 ? " · " + Plain(h.Reason) : "") };
            Grid.SetColumn(what, 2); row.Children.Add(what);
            list.Children.Add(row);
        }
        if (entries.Count == 0) list.Children.Add(Hint("No updates yet."));
        if (entries.Count > 8)
            list.Children.Add(Button(_showAllHistory ? "Show fewer" : $"Show all {entries.Count}", () => { _showAllHistory = !_showAllHistory; Fill(); }));
        return Section("History", list);
    }

    // ------------------------------------------------------------------ helpers

    private static string FriendlyComponent(string key) =>
        key == EngineStore.Patchright ? "Patchright" : key == EngineStore.Browser ? "Background browser" : key == EngineStore.WebView2 ? "Studio browser" : key;

    /// <summary>Test-gate wording turned into a sentence ("worker: failed" → "the server worker test failed").</summary>
    internal static string Plain(string reason)
    {
        var text = reason.Trim();
        if (text.StartsWith("Compatibility tests failed:", StringComparison.OrdinalIgnoreCase))
        {
            var failed = text["Compatibility tests failed:".Length..].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(x => x.Contains("failed", StringComparison.OrdinalIgnoreCase) || x.Contains("timed out", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Split(':', 2) is [var name, var rest] ? $"the {(name.Trim() switch { "engine" => "engine", "worker" => "server worker", "studio" => "Studio", "isolation" => "network isolation", var n => n })} test {rest.Trim()}" : x).ToList();
            if (failed.Count > 0) return char.ToUpperInvariant(failed[0][0]) + string.Join("; ", failed)[1..] + ".";
        }
        return text.EndsWith('.') ? text : text + ".";
    }

    private static string Ago(DateTimeOffset at)
    {
        var span = DateTimeOffset.UtcNow - at;
        return span.TotalMinutes < 1 ? "just now" : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min ago" : span.TotalDays < 1 ? $"{(int)span.TotalHours} h ago" : at.ToLocalTime().ToString("d MMM yyyy HH:mm");
    }

    private static Button Button(string text, Action click, bool primary = false, bool enabled = true)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 8), MinWidth = 90, IsEnabled = enabled };
        if (primary) button.SetResourceReference(StyleProperty, "Primary");
        button.Click += (_, _) => click();
        return button;
    }
    private static FrameworkElement Section(string title, UIElement content)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 20, 0, 8) });
        var card = new Border { Child = content }; card.SetResourceReference(StyleProperty, "Card"); stack.Children.Add(card);
        return stack;
    }
    private static TextBlock Hint(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 11, Foreground = MutedBrush, Margin = new Thickness(0, 4, 0, 0) };
}
