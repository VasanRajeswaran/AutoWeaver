using System.IO;
using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// The browsing VPN: the same connection a workflow run makes, started by hand. Turning it on (or rotating) reserves the
/// next identity from the run rotation (a UK VPN server, and a user agent unless native identity is kept), clears the
/// browser's cookies and site data as a run does, connects with the run's retry logic and requires the same NordVPN
/// verification. Turning it off disconnects and restores the normal user agent. Right-click the IP or VPN status in
/// the status bar for the menu; "Randomize VPN for privacy" in Browser &amp; VPN turns it on at start-up.
/// </summary>
public partial class MainWindow
{
    /// <summary>The person wants the browsing VPN on (from the menu or the start-up setting); runs restore it afterwards.</summary>
    private bool _browsingVpnWanted;
    private bool _browsingVpnBusy;
    private string? _browsingOriginalUserAgent;
    /// <summary>
    /// The same rotation as runs, with its own history file: connecting by hand never counts against, or changes, the
    /// order in which workflow runs and schedules rotate their VPN servers and user agents.
    /// </summary>
    private readonly RunIdentityRotationStore _browsingIdentityRotation = new(System.IO.Path.Combine(AppPaths.DataRoot, "browsing-identity-rotation.json"));

    private void InitializeVpnMenu()
    {
        foreach (var panel in new FrameworkElement[] { IpStatusPanel, NetworkStatusPanel })
        {
            var menu = new ContextMenu();
            panel.ContextMenu = menu;
            panel.ContextMenuOpening += (_, _) => FillVpnMenu(menu);
        }
    }

    private void FillVpnMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        var state = _engine.Vpn.State;
        var locked = _running || _runConnectionPreparing || !_ready;
        void Item(string header, string icon, Action click, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled && !locked };
            MenuIcon.SetName(item, icon);
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }
        if (_browsingVpnBusy || state == BrowserVpnState.Starting)
        {
            Item("Connecting VPN", "arrow_sync_20_regular", () => { }, false);
            if (_browsingVpnBusy) Item("Stop And Turn Off VPN", "power_20_regular", TurnOffBrowsingVpn);
        }
        else if (state == BrowserVpnState.Running)
        {
            Item("Turn Off VPN", "power_20_regular", TurnOffBrowsingVpn);
            Item("Rotate VPN", "arrow_shuffle_20_regular", () => _ = TurnOnBrowsingVpnAsync(rotate: true));
        }
        else if (state == BrowserVpnState.Blocked)
        {
            Item("Turn off VPN (use the normal connection)", "power_20_regular", TurnOffBrowsingVpn);
            Item("Try Another Server", "arrow_shuffle_20_regular", () => _ = TurnOnBrowsingVpnAsync(rotate: true));
        }
        else Item("Turn On VPN", "shield_lock_20_regular", () => _ = TurnOnBrowsingVpnAsync(rotate: false));
        // Proxies (Preferences › Network › Proxies) are offered like VPN servers.
        try
        {
            var proxies = new NetworkProfileStore().Load().Profiles.Where(p => p.IsProxy).ToList();
            if (proxies.Count > 0) menu.Items.Add(new Separator());
            foreach (var proxy in proxies) Item($"Browse through proxy · {proxy.Name} ({proxy.Type.ToUpperInvariant()} {proxy.Host}:{proxy.Port})", "globe_20_regular", () => _ = UseBrowsingProxyAsync(proxy));
            if (_engine.Proxy.Mode == BrowserProxyMode.Upstream) Item("Stop Using The Proxy", "power_20_regular", TurnOffBrowsingVpn);
        }
        catch (Exception ex) { Log("Proxies could not be listed: " + ex.Message); }
        if (locked) menu.Items.Add(new MenuItem { Header = _ready ? "Not available while a workflow runs" : "Available when the browser is ready", IsEnabled = false });
        menu.Items.Add(new Separator());
        Item("Check IP Again", "arrow_clockwise_20_regular", () => _ = RefreshPublicIpAsync());
        var settings = new MenuItem { Header = "VPN Preferences…" };
        MenuIcon.SetName(settings, "settings_20_regular");
        settings.Click += (_, _) => OpenSettings("vpn");
        menu.Items.Add(settings);
    }

    /// <summary>How long one server gets to connect and verify before the next attempt.</summary>
    private static readonly TimeSpan BrowsingVpnAttemptLimit = TimeSpan.FromSeconds(15);
    private CancellationTokenSource? _browsingVpnStop;

    /// <summary>
    /// Connects (or rotates) the browsing VPN the way a workflow run prepares its connection: the next identity from the
    /// rotation, a fresh browser (cookies and site data cleared), then a verified United Kingdom exit. Each server gets
    /// 15 seconds; then it is dropped and the next server is tried (the same one again when only one is saved), until one
    /// verifies or the person turns the VPN off. The kill switch never lifts: between attempts, and if every attempt
    /// fails, browser traffic stays blocked. Only Turn off VPN restores the normal connection.
    /// </summary>
    private async Task TurnOnBrowsingVpnAsync(bool rotate)
    {
        if (_closing || !_ready || _running || _runConnectionPreparing || _browsingVpnBusy) return;
        _browsingVpnStop?.Dispose();
        _browsingVpnStop = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        var token = _browsingVpnStop.Token;
        _browsingVpnBusy = true; _browsingVpnWanted = true;
        _browsingOriginalUserAgent ??= _engine.CurrentUserAgent;
        var current = _engine.Vpn.State == BrowserVpnState.Running ? _engine.Vpn.ProfileId : null;
        try
        {
            if (_browserSettingsStore.LastLoadWarning != null)
                throw new InvalidOperationException("Review and save Preferences › Browser first; the saved settings could not be loaded.");
            ShowIpBusy(rotate ? "Rotating VPN" : "Connecting VPN", "Preparing a fresh identity: the browser's data is cleared and the next server is chosen.");
            // The kill switch: traffic is blocked from here until a server verifies (or the person turns the VPN off).
            _engine.Vpn.Disconnect(blockTraffic: true);
            ShowState("◌  Clearing browser data");
            Log("Browser VPN · clearing cookies, site storage, cache and history for a fresh identity.");
            await _engine.ClearStoredBrowserDataAsync();
            token.ThrowIfCancellationRequested();
            var pool = _vpnProfiles.LoadAll().Where(VpnConnectionRetry.IsUkProfile).ToArray();
            var identity = _browsingIdentityRotation.Reserve(pool, _browserSettings, _engine.DefaultUserAgent, token,
                randomize: true, nativeIdentity: _browserSettings.UseNativeBrowserIdentity);
            Log($"Browser VPN · {(rotate ? "rotating to" : "connecting")} {identity.Vpn.Name} · user agent: {identity.UserAgent.Name}.");
            await _engine.ApplyUserAgentAsync(identity.UserAgent.UserAgent, token: token);
            // The reserved server first, then the others in random order (the one just left goes last when rotating).
            var others = pool.Where(p => p.Id != identity.Vpn.Id).OrderBy(_ => Random.Shared.Next()).OrderBy(p => p.Id == current ? 1 : 0);
            var order = new[] { identity.Vpn }.Concat(others).ToList();
            if (order.Count == 1) Log("Only one VPN server is saved; it is retried until it connects.");
            for (var attempt = 1; ; attempt++)
            {
                var profile = order[(attempt - 1) % order.Count];
                token.ThrowIfCancellationRequested();
                // A workflow run takes over the VPN; stop trying without touching its connection.
                if (_running || _runConnectionPreparing) { Log("Browser VPN · a workflow run started; it manages the VPN now."); return; }
                ShowState("◌  Connecting VPN");
                ShowIpBusy(rotate ? "Rotating VPN" : "Connecting VPN", $"Trying {profile.Name} (attempt {attempt}). Each server gets {BrowsingVpnAttemptLimit.TotalSeconds:0} seconds. Browser traffic stays blocked until it verifies.");
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(BrowsingVpnAttemptLimit);
                try
                {
                    await _engine.Vpn.ConnectAsync(profile, _vpnProfiles, limit.Token);
                    var verification = await _engine.Vpn.VerifyAsync(limit.Token);
                    if (_running || _runConnectionPreparing) return;
                    if (verification.IsNordVerified && VpnConnectionRetry.IsUnitedKingdom(verification) && _engine.Vpn.State == BrowserVpnState.Running
                        && _engine.Vpn.ProfileId == profile.Id && _engine.Proxy.Mode == BrowserProxyMode.Socks5)
                    {
                        _ipCheckedState = _engine.Vpn.State;
                        ShowResult(verification, _engine.Vpn.State);
                        Log($"Browser VPN verified · {profile.Name} · IP {verification.PublicIp}{(attempt > 1 ? $" · after {attempt} attempts" : "")}.");
                        return;
                    }
                    Log($"Browser VPN · {profile.Name} connected but did not verify a UK exit ({verification.UserMessage}).");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) { Log($"Browser VPN · {profile.Name} did not connect within {BrowsingVpnAttemptLimit.TotalSeconds:0} seconds."); }
                catch (Exception ex) { Log($"Browser VPN · {profile.Name} failed: {ex.Message}"); }
                if (_running || _runConnectionPreparing) return;
                // Drop the attempt and keep the kill switch on before the next one.
                _engine.Vpn.Disconnect(blockTraffic: true);
                Log(order.Count == 1 ? "Browser VPN · retrying the same server. Traffic stays blocked." : "Browser VPN · trying the next server. Traffic stays blocked.");
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (OperationCanceledException) { /* Turned off by the person: TurnOffBrowsingVpn restored the connection. */ }
        catch (Exception ex)
        {
            // A problem before any server could be tried (no servers, unreadable settings): stay blocked, never leak.
            try { if (!_running && !_runConnectionPreparing) _engine.Vpn.Disconnect(blockTraffic: true); } catch (ObjectDisposedException) { }
            Log("Browser VPN could not start: " + ex.Message + " Browser traffic is blocked. Right-click the IP in the status bar to turn the VPN off.");
        }
        finally
        {
            _browsingVpnBusy = false;
            if (!_closing) { UpdateControls(); UpdateNetworkStatus(); _ = RefreshPublicIpAsync(); }
        }
    }
    /// <summary>Disconnects the browsing VPN and restores the normal user agent, as a run does when it ends.</summary>
    /// <summary>Studio browsing through a proxy: checked first; a failure leaves browsing blocked, never on the normal connection.</summary>
    internal async Task UseBrowsingProxyAsync(NetworkProfile profile)
    {
        if (_closing || _running || _runConnectionPreparing || !_ready || _browsingVpnBusy) { Log("The proxy can be turned on when no workflow is running."); return; }
        _browsingVpnBusy = true;
        try
        {
            _browsingVpnStop?.Cancel();
            _engine.Vpn.Disconnect(blockTraffic: true);
            Log($"Connecting browsing through proxy '{profile.Name}'…");
            var route = await NetworkRoutes.ApplyAsync(profile, new NetworkProfileStore().Load(), new NetworkProfileStore(), _engine.Proxy, _engine.Vpn, _vpnProfiles, Log, _windowLifetime.Token);
            Log("Browsing: " + route.Description);
        }
        catch (Exception ex) { Log("Browsing through the proxy did not start: " + ex.Message + " Browsing stays blocked; choose Turn off VPN for the normal connection."); }
        finally { _browsingVpnBusy = false; _ = RefreshPublicIpAsync(); }
    }

    private async void TurnOffBrowsingVpn()
    {
        if (_closing || _running || _runConnectionPreparing) return;
        _browsingVpnWanted = false;
        _browsingVpnStop?.Cancel();   // stops any attempts still in progress
        try { _engine.Vpn.Disconnect(); } catch (ObjectDisposedException) { return; }
        Log("Browser VPN off. Normal connection restored.");
        if (_browsingOriginalUserAgent is { } original)
        {
            _browsingOriginalUserAgent = null;
            try { await _engine.ApplyUserAgentAsync(original); }
            catch (Exception) { Log("The preferred user agent could not be restored. Select it in Preferences › Browser › User agents before browsing."); }
        }
        UpdateNetworkStatus();
        _ = RefreshPublicIpAsync();
    }

    // ---- Right-click the user agent in the status bar to switch it ----

    private void InitializeUserAgentMenu()
    {
        var menu = new ContextMenu();
        UserAgentPanel.ContextMenu = menu;
        UserAgentPanel.ContextMenuOpening += (_, _) => FillUserAgentMenu(menu);
    }

    private void FillUserAgentMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        var locked = _running || _runConnectionPreparing || _browsingVpnBusy || !_ready;
        menu.Items.Add(new MenuItem { Header = "User Agent For Browsing", IsEnabled = false });
        var current = _engine.CurrentUserAgent;
        var choices = new List<(UserAgentProfile Profile, string Resolved)>();
        foreach (var profile in _browserSettings.Profiles)
        {
            try { choices.Add((profile, UserAgentVersions.Resolve(profile, _engine.DefaultUserAgent))); } catch (InvalidDataException) { }
        }
        // Tick the profile the browser is using; when none matches exactly (for example the browser's own default), the saved choice.
        var exact = choices.Any(choice => choice.Resolved == current);
        foreach (var (profile, resolved) in choices)
        {
            var ticked = exact ? resolved == current : profile.Id == _browserSettings.SelectedProfileId;
            var item = new MenuItem { Header = profile.Name, IsChecked = ticked, IsEnabled = !locked, ToolTip = resolved };
            item.Click += async (_, _) => await SwitchUserAgentAsync(profile, resolved);
            menu.Items.Add(item);
        }
        if (locked) menu.Items.Add(new MenuItem { Header = _ready ? "Not available while a workflow runs or the VPN connects" : "Available when the browser is ready", IsEnabled = false });
        menu.Items.Add(new Separator());
        var edit = new MenuItem { Header = "User Agent Preferences…" };
        MenuIcon.SetName(edit, "settings_20_regular");
        edit.Click += (_, _) => OpenSettings("user-agents");
        menu.Items.Add(edit);
    }

    /// <summary>Switches the browsing user agent, remembers the choice, and reloads the page so sites see it straight away.</summary>
    private async Task SwitchUserAgentAsync(UserAgentProfile profile, string userAgent)
    {
        if (_closing || _running || _runConnectionPreparing || _browsingVpnBusy || !_ready) return;
        try
        {
            await _engine.ApplyUserAgentAsync(userAgent);
            // The person's choice is now the one to return to when the VPN is turned off.
            _browsingOriginalUserAgent = null;
            var settings = System.Text.Json.JsonSerializer.Deserialize<BrowserSettings>(System.Text.Json.JsonSerializer.Serialize(_browserSettings))!;
            settings.SelectedProfileId = profile.Id;
            BrowserSettingsStore.Validate(settings);
            _browserSettingsStore.Save(settings);
            _browserSettings = settings;
            Log($"User agent switched to {profile.Name}.");
            UpdateControls();
            if (Uri.TryCreate(_engine.CurrentUrl, UriKind.Absolute, out var page) && page.Scheme is "http" or "https") await _engine.ReloadAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log("Could not switch the user agent: " + ex.Message);
        }
    }

    /// <summary>
    /// After a run (which disconnects its own VPN), the VPN stays off: a finished or stopped run leaves no connection
    /// behind. The browsing VPN, if it was on before the run, is not reconnected; turn it on again from the IP address in
    /// the status bar. The user agent browsing used before that VPN is restored.
    /// </summary>
    private void EndBrowsingVpnAfterRun()
    {
        if (!_browsingVpnWanted || _closing) return;
        _browsingVpnWanted = false;
        _browsingVpnStop?.Cancel();
        _ = Dispatcher.BeginInvoke(async () =>
        {
            // The run finishes tidying up (and clears its running flag) just after this; wait for it.
            for (var i = 0; i < 100 && (_running || _runConnectionPreparing) && !_closing; i++) await Task.Delay(100);
            if (_closing || _browsingVpnWanted) return;
            if (_browsingOriginalUserAgent is { } original)
            {
                _browsingOriginalUserAgent = null;
                try { await _engine.ApplyUserAgentAsync(original); }
                catch (Exception) { Log("The preferred user agent could not be restored. Select it in Preferences › Browser › User agents before browsing."); }
            }
            Log("The browser VPN stays off after the run. Right-click the IP address in the status bar to turn it on again.");
            UpdateNetworkStatus();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }
}
