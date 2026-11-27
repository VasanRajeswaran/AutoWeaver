using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

public partial class BrowserSettingsWindow : HostableWindow
{
    private readonly BrowserAutomation _engine;
    private readonly BrowserSettingsStore _settingsStore;
    private readonly Action<BrowserSettings> _applied;
    private readonly ObservableCollection<UserAgentProfile> _agents;
    private readonly VpnProfileStore _vpnStore;
    private readonly WireGuardTunnelService _legacyTunnels = new();
    private readonly HashSet<string> _savedVpnIds = new();
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _busy;
    private readonly string _runVpnProfileId;
    private readonly bool _autoRotateRunIdentity;
    private BrowserSettings _savedSettings;
    public BrowserSettingsWindow(BrowserAutomation engine, BrowserSettingsStore settingsStore, BrowserSettings settings, Action<BrowserSettings> applied, VpnProfileStore? vpnStore = null)
    {
        InitializeComponent(); _engine = engine; _settingsStore = settingsStore; _applied = applied;
        WhenShown((_, _) => ProxyTab.Content ??= new ProxySettingsPanel(ProxyBrowse));
        LoadReporting();
        _savedSettings = CopySettings(settings);
        RunShortcutHintBox.IsChecked = settings.ShowRunShortcutHint;
        _runVpnProfileId = settings.RunVpnProfileId ?? "";
        _autoRotateRunIdentity = settings.AutoRotateRunIdentity;
        NativeIdentityButton.IsChecked = settings.UseNativeBrowserIdentity;
        RotateIdentityButton.IsChecked = !settings.UseNativeBrowserIdentity;
        _vpnStore = vpnStore ?? new VpnProfileStore();
        _agents = new(settings.Profiles.Select(profile => new UserAgentProfile { Id = profile.Id, Name = profile.Name, UserAgent = profile.UserAgent, AutoUpdateVersion = UserAgentVersions.ShouldUpdate(profile) }));
        AgentsList.ItemsSource = _agents;
        AgentsList.SelectedItem = _agents.FirstOrDefault(profile => profile.Id == settings.SelectedProfileId) ?? _agents.FirstOrDefault();
        EffectiveAgent.Text = engine.CurrentUserAgent;
        ProtectionLevelBox.SelectedValue = settings.TrackingProtectionLevel;
        RandomizeVpnBox.IsChecked = settings.RandomizeVpnOnStart;
        RandomizeVpnBox.Checked += (_, _) => SaveRandomizeVpn(true);
        RandomizeVpnBox.Unchecked += (_, _) => SaveRandomizeVpn(false);
        UpdatePrivacyState();
        WhenShown((_, _) => { RefreshVpn(); _statusTimer.Start(); });
        _statusTimer.Tick += (_, _) => { if (!_busy) UpdateVpnState(); };
        _engine.Vpn.StateChanged += VpnStateChanged;
        Closing += (_, e) => { if (_busy) { e.Cancel = true; SettingsStatus.Text = "Wait for the current operation to finish."; } };
        Closed += (_, _) => { _connectionLifetime.Cancel(); _statusTimer.Stop(); _engine.Vpn.StateChanged -= VpnStateChanged; };
    }
    private UserAgentProfile? Agent => AgentsList.SelectedItem as UserAgentProfile;
    private VpnProfile? Vpn => VpnList.SelectedItem as VpnProfile;
    /// <summary>Set by the studio: turns on browsing through a proxy ("Browse through it now").</summary>
    public Func<NetworkProfile, Task>? ProxyBrowse { get; set; }
    /// <summary>Set by the Studio: starts its browser (if stopped) for an operation that needs one.</summary>
    public Func<string, Task<IDisposable>>? AcquireBrowser { get; set; }
    /// <summary>Set by the Studio: its current settings. A save starts from them, so a setting changed elsewhere since this
    /// window opened (Preferences › General, the Run menu) is not overwritten with the value it had then.</summary>
    public Func<BrowserSettings>? CurrentSettings { get; set; }
    private BrowserSettings Base() => CopySettings(CurrentSettings?.Invoke() ?? _savedSettings);
    private void VpnStateChanged()
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(UpdateVpnState);
    }
    private void Agents_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AgentEditor.DataContext = Agent; AgentEditor.IsEnabled = Agent != null;
    }
    private string UniqueAgentName(string proposed)
    {
        var name = proposed; var number = 2;
        while (_agents.Any(profile => profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) name = proposed + " " + number++;
        return name;
    }
    private void AddAgent_Click(object sender, RoutedEventArgs e)
    {
        var profile = new UserAgentProfile { Name = UniqueAgentName("Custom user agent") };
        _agents.Add(profile); AgentsList.SelectedItem = profile;
    }
    private void CatalogAgents_Click(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<CatalogAgent> catalog;
        try { catalog = UserAgentCatalog.Build(_engine.DefaultUserAgent); }
        catch (InvalidOperationException ex) { _ = WhatsAppAlerts.NotifyAsync("Browser and VPN settings", ex); SettingsStatus.Text = ex.Message; return; }
        var room = BrowserSettingsStore.MaxProfiles - _agents.Count;
        var picker = new UserAgentCatalogWindow(catalog, _agents.Select(agent => agent.UserAgent.Length == 0 ? _engine.DefaultUserAgent : agent.UserAgent), room) { Owner = DialogOwner };
        if (picker.ShowDialog() != true || picker.Selected.Count == 0) return;
        var ids = _agents.Select(agent => agent.Id).ToHashSet(StringComparer.Ordinal);
        UserAgentProfile? last = null;
        foreach (var entry in picker.Selected.Take(Math.Max(0, room)))
        {
            var id = entry.Id;
            for (var n = 2; !ids.Add(id); n++) id = entry.Id + "-" + n;
            last = new UserAgentProfile { Id = id, Name = UniqueAgentName(entry.Name), UserAgent = entry.UserAgent, AutoUpdateVersion = true };
            _agents.Add(last);
        }
        var skipped = picker.Selected.Count - Math.Max(0, room);
        SettingsStatus.Text = (last == null ? "No room for more profiles." : $"Added {Math.Min(room, picker.Selected.Count)} user agent(s). Choose Rotate saved user-agent profiles to use them in automatic runs, then Save & apply.")
            + (skipped > 0 ? $" {skipped} not added: the limit is {BrowserSettingsStore.MaxProfiles} profiles." : "");
        if (last != null) { AgentsList.SelectedItem = last; AgentsList.ScrollIntoView(last); }
    }

    private void DuplicateAgent_Click(object sender, RoutedEventArgs e)
    {
        if (Agent == null) return;
        var profile = new UserAgentProfile { Name = UniqueAgentName(Agent.Name[..Math.Min(Agent.Name.Length, 60)] + " copy"), UserAgent = Agent.UserAgent, AutoUpdateVersion = Agent.AutoUpdateVersion };
        _agents.Add(profile); AgentsList.SelectedItem = profile;
    }
    private void RemoveAgent_Click(object sender, RoutedEventArgs e)
    {
        if (Agent == null) return;
        if (_agents.Count == 1) { SettingsStatus.Text = "Keep at least one user-agent profile."; return; }
        _agents.Remove(Agent); AgentsList.SelectedIndex = 0;
        SettingsStatus.Text = "Profile removed from this draft. Save & apply to keep the change.";
    }
    private async void ApplyAgent_Click(object sender, RoutedEventArgs e) => await ApplyAgent(false);
    private async void ReloadAgent_Click(object sender, RoutedEventArgs e) => await ApplyAgent(true);
    private async Task ApplyAgent(bool reload) => await Busy(async () =>
    {
        Keyboard.ClearFocus();
        if (Agent == null) return;
        var settings = Base();
        settings.Profiles = _agents.ToList(); settings.SelectedProfileId = Agent.Id;
        settings.RunVpnProfileId = _runVpnProfileId; settings.AutoRotateRunIdentity = _autoRotateRunIdentity;
        settings.RuntimeDefaultUserAgent = _engine.DefaultUserAgent;
        settings.UseNativeBrowserIdentity = NativeIdentityButton.IsChecked == true;
        BrowserSettingsStore.Validate(settings);
        var previous = _engine.CurrentUserAgent;
        await _engine.ApplyUserAgentAsync(UserAgentVersions.Resolve(Agent, _engine.DefaultUserAgent));
        try { _settingsStore.Save(settings); }
        catch { await _engine.ApplyUserAgentAsync(previous); throw; }
        _savedSettings = CopySettings(settings);
        _applied(CopySettings(settings));
        EffectiveAgent.Text = _engine.CurrentUserAgent;
        if (reload) await _engine.ReloadAsync();
        SettingsStatus.Text = reload ? "User-agent profiles saved and page reloaded." : "User-agent profiles saved. The selected profile applies on the next navigation.";
    });
    /// <summary>"Randomize VPN for privacy" is saved as soon as it is ticked; it takes effect at the next start.</summary>
    private void SaveRandomizeVpn(bool on)
    {
        try
        {
            var settings = Base();   // never saves unfinished edits from other tabs
            settings.RandomizeVpnOnStart = on;
            BrowserSettingsStore.Validate(settings);
            _settingsStore.Save(settings);
            _savedSettings = CopySettings(settings);
            _applied(CopySettings(settings));
            SettingsStatus.Text = on ? "Saved. Each time AutoWeaver starts, the browser connects to a random VPN server. Right-click the IP in the status bar to turn it on, off or rotate now."
                : "Saved. The browser starts on the normal connection. Right-click the IP in the status bar to turn the VPN on when you want it.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            SettingsStatus.Text = "Could not save: " + ex.Message;
            RandomizeVpnBox.IsChecked = !on;
        }
    }
    private void SaveAppearance_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = Base();
            settings.ShowRunShortcutHint = RunShortcutHintBox.IsChecked == true;
            _settingsStore.Save(settings);
            _savedSettings = CopySettings(settings);
            _applied(CopySettings(settings));
            SettingsStatus.Text = "Appearance settings saved. Keyboard shortcuts remain active.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        { SettingsStatus.Text = "Could not save appearance settings: " + ex.Message; }
    }
    private static BrowserSettings CopySettings(BrowserSettings settings) =>
        JsonSerializer.Deserialize<BrowserSettings>(JsonSerializer.Serialize(settings))!;

    private void UpdatePrivacyState() => PrivacyState.Text =
        $"Tracking protection: {_engine.TrackingProtectionLevel}\nWebsite JavaScript: {(_engine.IsJavaScriptEnabled ? "enabled" : "unavailable")}";

    private async void SavePrivacy_Click(object sender, RoutedEventArgs e) => await ApplyPrivacy(false);
    private async void ReloadPrivacy_Click(object sender, RoutedEventArgs e) => await ApplyPrivacy(true);
    private async Task ApplyPrivacy(bool reload) => await Busy(async () =>
    {
        var settings = Base(); // Do not save unfinished user-agent edits from the other tab.
        settings.TrackingProtectionLevel = ProtectionLevelBox.SelectedValue as string ?? "";
        BrowserSettingsStore.Validate(settings);
        var previous = _engine.TrackingProtectionLevel;
        _engine.ApplyTrackingProtection(settings.TrackingProtectionLevel);
        try { _settingsStore.Save(settings); }
        catch
        {
            _engine.ApplyTrackingProtection(previous);
            UpdatePrivacyState();
            throw;
        }
        _savedSettings = CopySettings(settings);
        _applied(CopySettings(settings));
        UpdatePrivacyState();
        if (reload) await _engine.ReloadAsync();
        SettingsStatus.Text = reload ? "Tracking protection saved and page reloaded. JavaScript is enabled."
            : "Tracking protection saved. Reload the current page to apply it to all its resources. JavaScript is enabled.";
    });
    private async void ClearBrowserData_Click(object sender, RoutedEventArgs e)
    {
        if (UiDialog.Show(DialogOwner, "Clear cookies, site storage, cache and browsing history in AutoWeaver's embedded browser? This closes the current page and signs you out of websites.\n\nSaved workflows (including recorded text/passwords), variables, API endpoints, downloaded files and VPN settings will remain.",
            "Clear stored browsing data", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Busy(async () =>
        {
            // Stored data lives in the browser profile: the browser is started for this if it is not running.
            using var lease = AcquireBrowser != null ? await AcquireBrowser("clear browsing data") : null;
            await _engine.ClearStoredBrowserDataAsync();
            UpdatePrivacyState();
            SettingsStatus.Text = "Stored browser data cleared. Open a website to begin again. Saved workflows and settings are kept.";
        });
    }
    private void RefreshVpn()
    {
        try
        {
            var selected = Vpn?.Id;
            var profiles = _vpnStore.LoadAll(); _savedVpnIds.Clear();
            foreach (var profile in profiles) _savedVpnIds.Add(profile.Id);
            VpnList.ItemsSource = profiles;
            VpnList.SelectedItem = profiles.FirstOrDefault(profile => profile.Id == selected) ?? profiles.FirstOrDefault();
            if (_vpnStore.Warnings.Count > 0) SettingsStatus.Text = string.Join(" ", _vpnStore.Warnings.Distinct());
            UpdateVpnState();
        }
        catch (Exception ex) { _ = WhatsAppAlerts.NotifyAsync("Browser and VPN settings", ex); SettingsStatus.Text = ex.Message; }
    }
    private void Vpn_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        VpnName.Text = Vpn?.Name ?? "";
        VpnDetails.Text = Vpn == null ? "" : $"Server: {Vpn.Endpoint}\nSaved configuration for the browser-only tunnel.";
        UpdateVpnState();
    }
    private void UpdateVpnState()
    {
        if (VpnPrerequisite == null) return;
        var session = _engine.Vpn;
        var legacy = WireGuardTunnelService.InstalledProfileIds().Count > 0;
        VpnPrerequisite.Text = legacy ? "An older Windows-wide AutoWeaver tunnel is installed. Remove it once to complete the switch to browser-only VPN."
            : "Browser-only VPN is ready. Your imported NordVPN configurations can be reused.";
        RemoveLegacyVpnButton.Visibility = legacy ? Visibility.Visible : Visibility.Collapsed;
        RemoveLegacyVpnButton.IsEnabled = !_busy;
        var fresh = session.Verification is { IsNordVerified: true } checkedResult && DateTimeOffset.UtcNow - checkedResult.CheckedAt < TimeSpan.FromMinutes(2);
        VpnState.Text = session.State switch
        {
            BrowserVpnState.Starting => "Connecting browser VPN",
            BrowserVpnState.Running when fresh => "Connected · NordVPN verified for this browser route",
            BrowserVpnState.Running => "Browser VPN running · verify connection",
            BrowserVpnState.Blocked when session.HeldByAgent => "Blocked (an agent task holds the protected route)",
            BrowserVpnState.Blocked => "VPN unavailable · browser traffic blocked",
            _ => "Browser VPN off · normal browser connection"
        };
        VpnState.Foreground = session.State == BrowserVpnState.Blocked ? UiTheme.Error : session.State == BrowserVpnState.Running && fresh ? UiTheme.Success : UiTheme.AccentText;
        if (session.ProfileName != null) VpnState.Text += "\n" + session.ProfileName;
        if (session.Verification is { } result)
            IpResult.Text = result.UserMessage + (string.IsNullOrEmpty(result.PublicIp) ? "" : $"\nBrowser route IP: {result.PublicIp}")
                + (string.IsNullOrEmpty(result.Country) ? "" : $" · {result.City}, {result.Country}") + $"\nChecked {result.CheckedAt.ToLocalTime():HH:mm:ss} · IPv4 check"
                + (session.ProfileName == null ? "" : $"\nActive server profile: {session.ProfileName}");
        else IpResult.Text = "Connection has not been verified for the current route. Verify connection checks NordVPN through the same route as the embedded browser.";
        ConnectVpnButton.IsEnabled = !_busy && !legacy && Vpn != null && _savedVpnIds.Contains(Vpn.Id)
            && !(session.State == BrowserVpnState.Running && session.ProfileId == Vpn.Id);
        DisconnectVpnButton.IsEnabled = !_busy && session.State != BrowserVpnState.Direct;
        RemoveVpnButton.IsEnabled = !_busy && Vpn != null && _savedVpnIds.Contains(Vpn.Id) && session.ProfileId != Vpn.Id;
    }
    private void ImportVpn_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "WireGuard configuration (*.conf)|*.conf", Multiselect = true };
        if (dialog.ShowDialog(DialogOwner) != true) return;
        var imported = 0; var failed = 0; string? error = null;
        foreach (var file in dialog.FileNames)
        {
            try { _vpnStore.Import(file); imported++; }
            catch (Exception ex) { failed++; error = ex.Message; }
        }
        RefreshVpn();
        SettingsStatus.Text = $"Imported {imported} VPN profile(s)." + (failed > 0 ? $" {failed} could not be imported: {error}" : " Choose a server and Connect when ready.");
    }
    private void RenameVpn_Click(object sender, RoutedEventArgs e)
    {
        try { if (Vpn != null && _savedVpnIds.Contains(Vpn.Id)) { _vpnStore.Rename(Vpn, VpnName.Text); RefreshVpn(); SettingsStatus.Text = "VPN profile renamed."; } }
        catch (Exception ex) { _ = WhatsAppAlerts.NotifyAsync("Browser and VPN settings", ex); SettingsStatus.Text = ex.Message; }
    }
    private void RemoveVpn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Vpn == null) return;
            if (_engine.Vpn.ProfileId == Vpn.Id) throw new InvalidOperationException("Disconnect this browser tunnel before removing its saved profile.");
            _vpnStore.Delete(Vpn); RefreshVpn(); SettingsStatus.Text = "Saved VPN profile removed. The original download is unchanged.";
        }
        catch (Exception ex) { _ = WhatsAppAlerts.NotifyAsync("Browser and VPN settings", ex); SettingsStatus.Text = ex.Message; }
    }
    private readonly CancellationTokenSource _connectionLifetime = new();
    private async void ConnectVpn_Click(object sender, RoutedEventArgs e) => await Busy(async () =>
    {
        if (Vpn == null) return;
        SettingsStatus.Text = "Starting the browser-only tunnel…";
        try
        {
            var connected = await VpnConnectionRetry.ConnectAsync(_engine.Vpn, _vpnStore, _connectionLifetime.Token, message => SettingsStatus.Text = message, Vpn);
            SettingsStatus.Text = "Browser VPN connected and verified · " + connected.Profile.Name;
        }
        catch { _engine.Vpn.Disconnect(); throw; }
    });
    private async void DisconnectVpn_Click(object sender, RoutedEventArgs e) => await Busy(async () =>
    {
        _engine.Vpn.Disconnect();
        SettingsStatus.Text = "Browser VPN disconnected. New browser requests use the normal connection.";
        await Task.CompletedTask;
    });
    private async void CheckIp_Click(object sender, RoutedEventArgs e) => await Busy(async () =>
    {
        SettingsStatus.Text = "Verifying the embedded browser's connection…";
        var result = await _engine.Vpn.VerifyAsync(); SettingsStatus.Text = result.UserMessage;
    });
    private async void RemoveLegacyVpn_Click(object sender, RoutedEventArgs e) => await Busy(async () =>
    {
        SettingsStatus.Text = "Windows will request permission once to remove the old system-wide tunnel.";
        foreach (var id in WireGuardTunnelService.InstalledProfileIds()) await _legacyTunnels.DisconnectAsync(new VpnProfile { Id = id });
        RefreshVpn(); SettingsStatus.Text = "Old Windows-wide AutoWeaver tunnels removed. Browser-only VPN is available.";
    });
    private static void OpenLink(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    private void VpnGuide_Click(object sender, RoutedEventArgs e) => OpenLink("https://support.nordvpn.com/hc/en-us/articles/51470867535633-How-to-set-up-a-manual-NordVPN-connection-on-Windows-using-WireGuard");
    private void RefreshVpn_Click(object sender, RoutedEventArgs e) => RefreshVpn();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private async Task Busy(Func<Task> action)
    {
        if (_busy) return;
        _busy = true; SetPagesEnabled(false); CloseButton.IsEnabled = true;
        try { await action(); }
        catch (Exception ex) { _ = WhatsAppAlerts.NotifyAsync("Browser and VPN settings", ex); SettingsStatus.Text = ex.Message; }
        finally { _busy = false; SetPagesEnabled(true); CloseButton.IsEnabled = true; UpdateVpnState(); }
    }
    private void SetPagesEnabled(bool enabled)
    {
        SettingsTabs.IsEnabled = enabled;
        foreach (var page in _takenTabs) page.IsEnabled = enabled;
    }

    // ------------------------------------------------------------------ pages of the unified Settings window

    private readonly List<FrameworkElement> _takenTabs = new();

    /// <summary>Settings: the page for one tab, by the start of its header ("User agents", "NordVPN", "Proxies", "Privacy"...).</summary>
    internal FrameworkElement TakeTab(string header)
    {
        var tab = SettingsTabs.Items.OfType<TabItem>().First(t => ((string)t.Header).StartsWith(header, StringComparison.Ordinal));
        if (ReferenceEquals(tab, ProxyTab)) ProxyTab.Content ??= new ProxySettingsPanel(ProxyBrowse);
        var page = TakeContent((FrameworkElement)tab.Content);
        _takenTabs.Add(page);
        return page;
    }
    /// <summary>Settings: messages this window writes to its status line (the Settings window shows them in its footer).</summary>
    internal TextBlock StatusLine => SettingsStatus;
    internal void ExportPackage() => ExportPackage_Click(this, new RoutedEventArgs());
    internal void ImportPackage() => ImportPackage_Click(this, new RoutedEventArgs());
}

