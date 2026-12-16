using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// The unified Settings window: every setting of the app, reached from one place. Each menu command that used to open its
/// own settings window now opens Settings at that page.
/// </summary>
public partial class MainWindow
{
    private SettingsWindow? _settingsWindow;

    /// <summary>Preferences › any page: opens the Settings window at <paramref name="page"/> (or brings it to that page).</summary>
    internal void OpenSettings(string? page = null)
    {
        if (_settingsWindow != null) { if (page != null) _settingsWindow.Select(page); _settingsWindow.Activate(); return; }
        Keyboard.ClearFocus();
        var window = new SettingsWindow(SettingsPages(), SettingsCommands(), page, SettingsBusyReason) { Owner = this };
        _settingsWindow = window;
        try { window.ShowDialog(); }
        finally { _settingsWindow = null; }
        if (window.Existing<NetworkConnectionsWindow>() is { WorkflowChanged: true }) _dirty = true;
        _ = _studioLifecycle.ReleaseIfUnusedAsync("settings closed");
        PopulateRunVpn();   // VPN servers may have been imported, renamed or removed
        UpdateControls();
    }

    /// <summary>Pages that change the Studio's browser or this computer's set-up wait until nothing runs or records.</summary>
    private string? SettingsBusyReason()
    {
        if (!_ready) return "AutoWeaver is still starting. Choose Try again in a moment.";
        if (_running || _engine.IsRecording) return "This page changes the Studio's browser or this computer's set-up, so it opens when nothing is running or recording. Stop the run or recording, then choose Try again.";
        if (_inspecting) return "Finish inspecting the page first, then choose Try again.";
        if (_debugSession) return "Close the debug session first, then choose Try again.";
        return null;
    }

    private BrowserSettingsWindow BrowserSource(SettingsWindow s) => s.Source(() => new BrowserSettingsWindow(_engine, _browserSettingsStore, _browserSettings, settings =>
    {
        _browserSettings = settings;
        Log("Browser settings saved. User agent: " + settings.SelectedProfile!.Name + "; tracking protection: " + settings.TrackingProtectionLevel + ".");
    }) { ProxyBrowse = UseBrowsingProxyAsync, AcquireBrowser = purpose => StudioLeaseAsync(purpose), CurrentSettings = () => _browserSettings });

    /// <summary>Agents and its sections share one element; without a Studio (the layout check) requests have no route.</summary>
    private static Func<SettingsWindow, FrameworkElement> AgentsPage(MainWindow? studio) =>
        s => s.Source(() => new AiCompletionAgentsWindow(studio != null ? studio.StudioAiRoute : () => (null, "none (preview)"), "Agents")).EmbedSections();

    /// <summary>A page built by the Studio; without one (the layout check) it says where it is.</summary>
    private static Func<SettingsWindow, FrameworkElement> S(MainWindow? studio, Func<MainWindow, SettingsWindow, FrameworkElement> create) =>
        s => studio != null ? create(studio, s) : new StackPanel { Margin = HostableWindow.PagePadding, Children = { UiTheme.Help("This page is available in the Studio.") } };

    private IReadOnlyList<SettingsPage> SettingsPages() => SettingsCatalog(this);
    private static Action<SettingsWindow> AgentsSection(string section) => s => s.Existing<AiCompletionAgentsWindow>()?.ShowSection(section);

    /// <summary>Every page of the Settings window, in navigation order.</summary>
    internal static IReadOnlyList<SettingsPage> SettingsCatalog(MainWindow? studio) =>
    [
        new("general", "General", "General", "settings_20_regular",
            "How recording groups new steps, how replays move the mouse, and when the Studio's browser is released.",
            "auto group page recording mouse input real browser memory release", S(studio, (m, _) => m.GeneralSettingsPage())),

        new("user-agents", "Browser", "User Agents", "window_new_20_regular",
            "The browser identity automatic runs use, and your saved user-agent profiles.",
            "user agent identity profile chrome edge firefox safari rotate native", S(studio, (m, s) => m.BrowserSource(s).TakeTab("User agents")), NeedsIdleStudio: true),
        new("privacy", "Browser", "Privacy & Tracking", "shield_checkmark_20_regular",
            "Tracking protection for the embedded browser, and clearing stored browsing data.",
            "tracking protection strict balanced cookies cache history clear data", S(studio, (m, s) => m.BrowserSource(s).TakeTab("Privacy")), NeedsIdleStudio: true),
        new("appearance", "Browser", "Run Hints", "keyboard_20_regular",
            "The keyboard shortcut reminder shown in the browser during Studio runs.",
            "appearance keyboard shortcut hint ctrl alt", S(studio, (m, s) => m.BrowserSource(s).TakeTab("Appearance")), NeedsIdleStudio: true),

        new("connections", "Network", "Connections", "globe_20_regular",
            "How workflows reach the internet: the default connection, this workflow's connection, and connection tests.",
            "network connection default direct internet wireguard proxy test workflow", s => s.Source(() => new NetworkConnectionsWindow(studio?._workflow, studio?.StudioRouteDescription() ?? "Direct")).TakeContent()),
        new("vpn", "Network", "NordVPN · WireGuard", "shield_lock_20_regular",
            "WireGuard servers for the browser-only VPN: import, connect, verify and randomize.",
            "vpn nordvpn wireguard conf server tunnel connect verify ip randomize", S(studio, (m, s) => m.BrowserSource(s).TakeTab("NordVPN")), NeedsIdleStudio: true),
        new("proxies", "Network", "Proxies", "link_20_regular",
            "HTTP, HTTPS and SOCKS5 proxies for browsing and workflow runs.",
            "proxy socks5 http https upstream", S(studio, (m, s) => m.BrowserSource(s).TakeTab("Proxies")), NeedsIdleStudio: true),
        new("kill-switch", "Network", "Kill Switch", "shield_20_regular",
            "Server preflight, and the Windows Firewall kill switch for AutoWeaver's browsers.",
            "kill switch firewall leak preflight block emergency", s => s.Source(() => new KillSwitchWindow()).TakeContent()),

        new("ai-agents", "AI", "Agents & Connections", "sparkle_20_regular",
            "OpenAI, Claude, Gemini, Azure OpenAI and local agents: add one, set its key and test the connection.",
            "ai agent openai claude gemini azure chatgpt key provider connection", AgentsPage(studio), Shown: AgentsSection("Agents")),
        new("ai-models", "AI", "Models", "arrow_sync_20_regular",
            "Which model each agent uses, and whether it moves to the latest compatible model.",
            "ai model version latest compatible", AgentsPage(studio), Shown: AgentsSection("Models")),
        new("ai-recovery", "AI", "AI Recovery Mode", "arrow_repeat_all_20_regular",
            "Where scheduled runs may ask an agent for help when a website has changed.",
            "ai recovery schedule stuck repair", AgentsPage(studio), Shown: AgentsSection("Recovery")),
        new("local-ai", "AI", "Local AI", "tab_desktop_20_regular",
            "A small AI model that runs on this computer: nothing leaves the PC.",
            "local ai model offline gpu cpu install", s => s.Source(() => new LocalAiWindow()).TakeContent()),
        new("autonomous", "AI", "Autonomous Task AI", "cursor_click_20_regular",
            "The hosted model used by the older Autonomous task step.",
            "autonomous task hosted model endpoint api key", s => s.Source(() => new HostedModelWindow()).TakeContent(), NeedsIdleStudio: true),
        new("ai-data", "AI", "AI Data & Keys", "braces_variable_20_regular",
            "Model checks, where agent data is kept, saved keys, and Sign in with ChatGPT.",
            "ai settings data keys remove chatgpt sign in usage ledger", AgentsPage(studio), Shown: AgentsSection("Settings")),

        new("jobs", "Integrations", "Jobs Server", "arrow_upload_20_regular",
            "Run reports, screenshots and the schedule on your AW Jobs website.",
            "jobs server report screenshots website schedule publish", s => studio != null ? studio.JobsPage(s) : s.Source(() => new JobsServerWindow()).TakeContent()),
        new("alerts", "Integrations", "WhatsApp Alerts", "chat_bubbles_question_20_regular",
            "Error alerts sent to a WhatsApp number.",
            "whatsapp alert notification error message", S(studio, (m, s) => m.BrowserSource(s).TakeTab("WhatsApp")), NeedsIdleStudio: true),

        new("updates", "System", "Browser & Engine Updates", "arrow_download_20_regular",
            "Patchright and the private background browser: versions, automatic updates, history and rollback.",
            "update engine patchright browser version rollback chrome edge", s => s.Source(() => new EngineUpdatesWindow()).TakeContent()),
        new("server-worker", "System", "Server Worker", "calendar_clock_20_regular",
            "Runs scheduled workflows in the background, even when the Studio is closed.",
            "server worker service background scheduled install", s => s.Source(() => new ServerWorkerWindow()).TakeContent(), NeedsIdleStudio: true),
        new("display-driver", "System", "Display Driver", "tab_desktop_20_regular",
            "A virtual display, so unattended runs have a screen when no monitor is connected.",
            "display driver virtual monitor resolution unattended", s => s.Source(() => new DisplayDriverWindow()).TakeContent(), NeedsIdleStudio: true),
    ];

    private FrameworkElement JobsPage(SettingsWindow s)
    {
        var window = s.Source(() =>
        {
            var w = new JobsServerWindow();
            w.Saved += message =>
            {
                Log(message);
                SchedulePublisher.Publish(_schedules, "studio", force: true);   // show (or clear) the schedule on the website now
            };
            return w;
        });
        return window.TakeContent();
    }

    private IReadOnlyList<SettingsCommand> SettingsCommands() =>
    [
        new("Export settings package", "Save every user agent, VPN configuration and proxy in one password-protected file, to move them to another computer",
            s => { if (SettingsBusyReason() is { } why) s.Status(why); else BrowserSource(s).ExportPackage(); }),
        new("Import settings package", "Add the settings from a password-protected settings package. Nothing connects and the current connection does not change",
            s => { if (SettingsBusyReason() is { } why) s.Status(why); else BrowserSource(s).ImportPackage(); }),
    ];

    private string StudioRouteDescription()
    {
        var proxy = _engine.Proxy;
        return proxy.Mode switch
        {
            BrowserProxyMode.Upstream => proxy.Upstream?.ToString() ?? "a proxy",
            BrowserProxyMode.Socks5 => "WireGuard VPN tunnel (" + (_engine.Vpn.ProfileName ?? "") + ")",
            BrowserProxyMode.Direct => "Direct Internet (no protection)",
            _ => "blocked (no connection until a VPN or connection is chosen)",
        };
    }

    // ------------------------------------------------------------------ Preferences › General

    /// <summary>Preferences › General: the Studio-wide switches that used to be menu ticks (they stay in the menus too).</summary>
    private FrameworkElement GeneralSettingsPage()
    {
        var page = new StackPanel { Margin = HostableWindow.PagePadding, MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left };

        var keepWorker = new CheckBox { Content = "Keep Server Worker running after Studio closes", IsChecked = _browserSettings.KeepServerWorkerRunningAfterStudioCloses, FontWeight = FontWeights.SemiBold };
        keepWorker.Click += (_, _) =>
        {
            var previous = _browserSettings.KeepServerWorkerRunningAfterStudioCloses;
            _browserSettings.KeepServerWorkerRunningAfterStudioCloses = keepWorker.IsChecked == true;
            try { _browserSettingsStore.Save(_browserSettings); }
            catch (Exception ex) { _browserSettings.KeepServerWorkerRunningAfterStudioCloses = previous; keepWorker.IsChecked = previous; _settingsWindow?.Status("Could not save closing preference: " + ex.Message); }
        };
        page.Children.Add(Section("Closing AutoWeaver", keepWorker,
            "Off by default: closing Studio cancels active worker runs and stops the worker. Turn on to keep scheduled runs available after Studio closes. Studio's own browser always closes."));

        // Recording
        var autoGroup = new CheckBox { Content = "Auto-group recorded steps by page", IsChecked = _browserSettings?.AutoGroupStepsByPage == true, FontWeight = FontWeights.SemiBold };
        autoGroup.Click += (_, _) =>
        {
            if (_browserSettings == null) { autoGroup.IsChecked = false; return; }
            SetAutoGroupSetting(autoGroup.IsChecked == true);
            _settingsWindow?.Status(autoGroup.IsChecked == true ? "Recorded steps are grouped by page from the next recording." : "Recorded steps are no longer grouped automatically.");
        };
        page.Children.Add(Section("Recording", autoGroup,
            "When you finish recording, the new steps are put in groups by page (Page 1, Page 2, …). Existing groups are never changed; Undo is in the steps editor's Step tools menu."));

        // Replay input
        var modes = new StackPanel();
        var choices = new List<(RadioButton Radio, string Mode)>();
        foreach (var (mode, label, hint) in new[]
        {
            (MouseModes.Automatic, "Automatic", "Real mouse while AutoWeaver is in front; browser input when you are using another app or the real mouse cannot reach the target. Never pauses for focus."),
            (MouseModes.RealOnly, "Real mouse only", "Always moves your real mouse. AutoWeaver stays in front and pauses if it loses focus."),
            (MouseModes.BrowserOnly, "Browser input only", "Never touches your real mouse; other apps stay free. Ctrl and F8 work while AutoWeaver is active."),
        })
        {
            var radio = new RadioButton { Content = label, GroupName = "settings-mouse", IsChecked = MouseMode == mode, Margin = new Thickness(0, 8, 0, 0) };
            radio.Checked += (_, _) =>
            {
                if (MouseMode == mode) return;
                SetMouseMode(mode);
                foreach (var (r, m) in choices) r.IsChecked = MouseMode == m;   // a run in progress keeps the old choice
                _settingsWindow?.Status(MouseMode == mode ? "Mouse input: " + label + "." : "Change the mouse input after this run finishes.");
            };
            choices.Add((radio, mode));
            modes.Children.Add(radio);
            var help = UiTheme.Help(hint); help.Margin = new Thickness(24, 2, 0, 0); modes.Children.Add(help);
        }
        page.Children.Add(Section("Replay Input", modes, "How runs move the mouse and type. Applies to every workflow from its next run."));

        // Browser memory
        var release = new CheckBox { Content = "Intelligent browser memory management", IsChecked = _browserSettings?.ReleaseUnusedBrowser == true, FontWeight = FontWeights.SemiBold };
        release.Click += (_, _) =>
        {
            SetReleaseBrowserSetting(release.IsChecked == true);
            _settingsWindow?.Status(release.IsChecked == true ? "Unused browser processes are released automatically." : "The Studio browser stays running once started.");
        };
        page.Children.Add(Section("Browser Memory", release,
            "Automatically releases unused browser processes when no browser session or workflow needs them. Browsers start again when required."));

        var folder = UiTheme.Button("Open Workspace Folder", () => Folder_Click(this, new RoutedEventArgs()));
        page.Children.Add(Section("Workspace", UiTheme.ActionRow(folder), "Saved workflows: " + _store.DirectoryPath));
        return new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    /// <summary>A settings card: a section title, the control, and one line on what it does.</summary>
    private static Border Section(string title, UIElement control, string help)
    {
        var stack = new StackPanel();
        stack.Children.Add(UiTheme.SectionTitle(title));
        stack.Children.Add(control);
        var text = UiTheme.Help(help); text.Margin = new Thickness(control is CheckBox ? 24 : 0, 4, 0, 0);
        stack.Children.Add(text);
        return UiTheme.Card(stack);
    }
}
