using System.Windows;
using System.Windows.Controls;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Prepares a stable browser-only connection and user agent for each workflow repetition.
/// </summary>
public partial class MainWindow
{
    private sealed record RunVpnChoice(string Id, string Name);
    private readonly VpnProfileStore _vpnProfiles = new();
    private const string AutomaticRunChoice = "@automatic";
    private bool _runAutoIdentity, _ownsRunVpn, _automaticConnectionTouched, _runConnectionPreparing;
    private string _runOriginalUserAgent = "";
    private string? _failedVpnProfileId;
    private readonly RunIdentityRotationStore _runIdentityRotation = new();
    private bool _automaticIdentityVerified, _runConnectionLost;
    /// <summary>The connection from Preferences › Network &amp; Connections used by the current run (null: the VPN choice as before).</summary>
    private NetworkRoute? _runNetworkRoute;
    private TunnelRunGuard? _runTunnelGuard;

    private void RunVpnStateChanged()
    {
        // VpnRunGuard blocks the gateway and cancels only the current attempt.
        // The outer cancellation token belongs exclusively to Stop/window closing.
    }

    private async Task ReplayWithVpnRecoveryAsync(Workflow workflow, ReplayOptions options,
        Func<int, CancellationToken, Action, Task> prepare, Action? retryFresh = null,
        bool scheduled = false, Action<int>? beforeAttempt = null, int scheduledAttempts = ScheduledRunRetry.DefaultAttempts)
    {
        scheduledAttempts = ScheduledRunRetry.Normalize(scheduledAttempts);
        var initialVariables = new Dictionary<string, string>(options.Variables, StringComparer.Ordinal);
        var stop = _runCancellation!.Token;
        using var errorDeadline = scheduled ? new ErrorRecoveryDeadline(_runCancellation, _activeSchedule?.ErrorTimeoutMinutes ?? 15) : null;
        if (errorDeadline != null) { options.ErrorObserved = errorDeadline.Observe; options.ErrorRecovered = errorDeadline.Recovered; }
        var stopKeys = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        stopKeys.Tick += (_, _) =>
        {
            if (WindowsCursor.EmergencyStopPressed && (_engine.RequiresForeground || StudioIsForeground))
                _runCancellation?.Cancel();
        };
        stopKeys.Start();
        var attemptNumber = 0;
        try
        {
            async Task<bool> Attempt(CancellationToken outerToken)
            {
                outerToken.ThrowIfCancellationRequested();
                attemptNumber++;
                beforeAttempt?.Invoke(attemptNumber);
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
                VpnRunGuard? guard = null;
                _runConnectionLost = false;
                if (scheduled)
                {
                    // Earlier attempts retry by themselves in case a page was only slow. The last one pauses for
                    // a repair, and gives up after a while so an unattended machine does not block other schedules.
                    options.PauseForRepair = attemptNumber >= scheduledAttempts && !RunSelfTestOnLoad;
                    options.RepairAcknowledgeTimeout = TimeSpan.FromMinutes(_activeSchedule?.ErrorTimeoutMinutes ?? 15);
                }
                try
                {
                    _engine.UnattendedRun = scheduled;   // a popup fails the step instead of pausing an unattended run
                    await _engine.ReplayAsync(workflow, options, attempt.Token, async (iteration, token) =>
                    {
                        if (guard != null) { await guard.DisposeAsync(); guard = null; }
                        await prepare(iteration, token, () =>
                        {
                            // NordVPN routes pin their verified exit; other tunnels are watched for loss; proxies and Direct need no VPN guard.
                            _runTunnelGuard?.Dispose(); _runTunnelGuard = null;
                            if (_runNetworkRoute == null || _runNetworkRoute.NordVerified) guard = new VpnRunGuard(_engine.Vpn, _engine.Proxy, attempt);
                            else if (_runNetworkRoute.UsesVpnTunnel) _runTunnelGuard = new TunnelRunGuard(_engine.Vpn, _engine.Proxy, attempt);
                            token.ThrowIfCancellationRequested();
                            _engine.ReleaseWorkflowTraffic();
                        });
                        errorDeadline?.Recovered("");
                        token.ThrowIfCancellationRequested();
                    });
                    return false;
                }
                catch (Exception ex) when (scheduled && !outerToken.IsCancellationRequested && !_closing)
                {
                    errorDeadline?.Observe();
                    if (guard?.Lost == true)
                    {
                        _runConnectionLost = true;
                        _failedVpnProfileId = _engine.Vpn.ProfileId;
                    }
                    _engine.BlockWorkflowTraffic();
                    if (_engine.Ledger.Any)
                        throw new InvalidOperationException(_engine.Ledger.RetryBlockedReason() + " " + ex.Message, ex);
                    if (attemptNumber >= scheduledAttempts)
                        throw new InvalidOperationException($"Scheduled run failed {ScheduledRunRetry.Describe(attemptNumber)}. " + ex.Message, ex);
                    Log($"Scheduled attempt {attemptNumber}/{scheduledAttempts} failed: {ex.Message} Clearing the page and restarting from step 1 immediately; completed actions may run again.");
                    return true;
                }
                catch (Exception ex) when (!scheduled && guard?.Lost == true && _engine.Ledger.Any && !outerToken.IsCancellationRequested && !_closing)
                {
                    _runConnectionLost = true;
                    _engine.BlockWorkflowTraffic();
                    throw new InvalidOperationException("The VPN connection was lost during the run. " + _engine.Ledger.RetryBlockedReason(), ex);
                }
                catch (Exception) when (!scheduled && guard?.Lost == true && !outerToken.IsCancellationRequested && !_closing)
                {
                    _runConnectionLost = true;
                    _failedVpnProfileId = _engine.Vpn.ProfileId;
                    _engine.BlockWorkflowTraffic();
                    Log("VPN disconnected, failed verification or changed IP. Clearing this attempt and restarting from step 1.");
                    return true;
                }
                finally { if (guard != null) await guard.DisposeAsync(); }
            }
            async Task Reset(CancellationToken token)
            {
                _automaticIdentityVerified = false;
                _engine.BlockWorkflowTraffic();
                _engine.Vpn.Disconnect(blockTraffic: true);
                await _engine.ClearStoredBrowserDataAsync();
                token.ThrowIfCancellationRequested();
                options.Variables.Clear();
                foreach (var pair in initialVariables) options.Variables[pair.Key] = pair.Value;
                foreach (var step in workflow.Steps) step.Status = "";
                retryFresh?.Invoke();
                ShowState("Preparing a fresh VPN attempt");
            }
            if (scheduled)
                await ScheduledRunRetry.RunAsync(scheduledAttempts, async (number, token) =>
                {
                    if (number > 1) await Reset(token);
                    return await Attempt(token);
                }, stop);
            else
                await VpnWorkflowRecovery.RunAsync(Attempt, Reset, stop);
        }
        catch (OperationCanceledException) when (errorDeadline?.Expired == true) { throw new TimeoutException(errorDeadline.Message); }
        finally { stopKeys.Stop(); initialVariables.Clear(); }
    }

    private List<RunVpnChoice> LoadRunVpnChoices()
    {
        var choices = new List<RunVpnChoice> { new(AutomaticRunChoice, _browserSettings.UseNativeBrowserIdentity ? "Random VPN + native browser · every run" : "Random VPN + rotating user agent · every run") };
        return choices;
    }

    /// <summary>The saved choice; null when it names a VPN profile that no longer exists.</summary>
    private RunVpnChoice? CurrentRunVpn(List<RunVpnChoice> choices) => choices[0];

    /// <summary>Refreshes the status-bar summary of the run connection (after load or a settings change).</summary>
    private void PopulateRunVpn()
    {
        try
        {
            var current = CurrentRunVpn(LoadRunVpnChoices());
            RunConnectionStatus.Text = current == null ? "Runs · chosen VPN missing" : "Runs · " + current.Name;
            RunConnectionStatus.Foreground = current == null ? IpWarning : IpMuted;
        }
        catch (Exception ex) { RunConnectionStatus.Text = "Runs · VPN list unavailable"; Log("Could not list VPN profiles: " + ex.Message); }
    }

    private void FillRunConnectionItems(ItemCollection items)
    {
        items.Clear();
        try
        {
            var choices = LoadRunVpnChoices();
            var current = CurrentRunVpn(choices);
            var network = new NetworkProfileStore().Load();
            var proxies = network.Profiles.Where(p => p.IsProxy).ToList();
            var proxyChosen = proxies.Any(p => p.Id == network.DefaultProfileId);
            for (var i = 0; i < choices.Count; i++)
            {
                var choice = choices[i];
                if (i == 2) items.Add(new Separator()); // Fixed servers below the two modes.
                var item = new MenuItem { Header = new TextBlock { Text = choice.Name }, IsChecked = choice == current && !proxyChosen };
                item.Click += (_, _) => { ChooseRunProxy(null); SelectRunVpn(choice); };
                items.Add(item);
            }
            // Proxies (Preferences › Network › Proxies) can carry workflow runs instead of the VPN.
            if (proxies.Count > 0) items.Add(new Separator());
            foreach (var proxy in proxies)
            {
                var item = new MenuItem { Header = new TextBlock { Text = $"Proxy · {proxy.Name} ({proxy.Type.ToUpperInvariant()} {proxy.Host}:{proxy.Port})" }, IsChecked = proxy.Id == network.DefaultProfileId };
                item.Click += (_, _) => ChooseRunProxy(proxy);
                items.Add(item);
            }
        }
        catch (Exception ex) { items.Add(new MenuItem { Header = "VPN Profiles Unavailable", IsEnabled = false }); Log("Could not list VPN profiles: " + ex.Message); }
    }

    private void RunConnectionMenu_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, RunConnectionMenu)) FillRunConnectionItems(RunConnectionMenu.Items);
    }

    private void RunConnectionStatus_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!Editable || _inspecting) return;
        var menu = new ContextMenu { PlacementTarget = RunConnectionStatus, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
        FillRunConnectionItems(menu.Items);
        menu.IsOpen = true;
    }

    /// <summary>Workflow runs use this proxy (null: back to the VPN choice). Workflows that chose their own connection keep it.</summary>
    private void ChooseRunProxy(NetworkProfile? proxy)
    {
        if (_running || !Editable || _inspecting) return;
        try
        {
            var store = new NetworkProfileStore(); var settings = store.Load();
            var previous = settings.DefaultProfileId;
            if (proxy == null && !settings.Profiles.Any(p => p.Id == previous && p.IsProxy)) return;
            settings.DefaultProfileId = proxy?.Id ?? "";
            store.Save(settings);
            Log(proxy == null ? "Workflow runs use the VPN again." : $"Workflow runs now go through the proxy '{proxy.Name}'. It is checked before each run; a failure stops the run (never the normal connection). A proxy is not a VPN.");
        }
        catch (Exception ex) { Log("Could not change the run connection: " + ex.Message); }
    }

    private void SelectRunVpn(RunVpnChoice choice)
    {
        if (_running || !Editable || _inspecting) return;
        var automatic = choice.Id == AutomaticRunChoice;
        if (automatic == _browserSettings.AutoRotateRunIdentity && (automatic || choice.Id == _browserSettings.RunVpnProfileId)) return;
        var previousAuto = _browserSettings.AutoRotateRunIdentity; var previousVpn = _browserSettings.RunVpnProfileId;
        _browserSettings.AutoRotateRunIdentity = automatic;
        if (!automatic) _browserSettings.RunVpnProfileId = choice.Id;
        try { if (!RunSelfTestOnLoad) _browserSettingsStore.Save(_browserSettings); }
        catch (Exception ex) { _browserSettings.AutoRotateRunIdentity = previousAuto; _browserSettings.RunVpnProfileId = previousVpn; PopulateRunVpn(); Log("Could not save the run connection choice: " + ex.Message); return; }
        Log(automatic ? (_browserSettings.UseNativeBrowserIdentity ? "Automatic runs: rotate saved VPN servers and keep native browser identity." : "Automatic runs: rotate saved VPN servers and saved user-agent profiles before each repetition.")
            : choice.Id.Length == 0 ? "Manual connection selected: workflow runs will use the normal connection and selected user agent."
            : $"Manual connection selected: workflow runs will connect {choice.Name[6..]} first and use the selected user agent.");
        PopulateRunVpn();
    }

    private void BeginRunConnection()
    {
        _engine.BlockWorkflowTraffic();
        _failedVpnProfileId = null;
        _runAutoIdentity = true;
        _ownsRunVpn = _automaticConnectionTouched = false;
        _automaticIdentityVerified = _runConnectionLost = false;
        _runOriginalUserAgent = _engine.CurrentUserAgent;
    }

    private async Task PrepareRunConnectionAsync(int iteration, CancellationToken token)
    {
        _engine.ReportMetadata = new() { RunMode = _activeSchedule == null ? "manual" : "scheduled" };
        _runConnectionPreparing = true;
        _engine.BlockWorkflowTraffic();
        try
        {
            if (_runAutoIdentity)
            {
                _automaticConnectionTouched = true;
                _automaticIdentityVerified = false;
                _engine.Vpn.Disconnect(blockTraffic: true);
            }
            ShowState("◌  Clearing browser data");
            Log($"Run {iteration} · clearing cookies, site storage, cache and browser history before execution.");
            await _engine.ClearBrowserDataForRunAsync(token);
            // A connection chosen for this workflow (or the default) in Preferences › Network › Connections replaces the VPN choice.
            var networkSettings = new NetworkProfileStore().Load();
            var networkProfile = NetworkRoutes.Resolve(_workflow, networkSettings);
            _runNetworkRoute = null;
            if (networkProfile != null)
            {
                _engine.Vpn.Disconnect(blockTraffic: true);
                ShowState("◌  Preparing run connection");
                _runNetworkRoute = await NetworkRoutes.ApplyAsync(networkProfile, networkSettings, new NetworkProfileStore(), _engine.Proxy, _engine.Vpn, _vpnProfiles, Log, token);
                _ownsRunVpn |= _runNetworkRoute.UsesVpnTunnel;
                _engine.ReportMetadata = _engine.ReportMetadata with { PublicIp = _runNetworkRoute.PublicIp, VpnProfile = networkProfile.Name + " (" + networkProfile.Kind + ")" };
                Log($"Run {iteration} · {_runNetworkRoute.Description}");
                return;
            }
            if (!_runAutoIdentity) { _ownsRunVpn |= await ConnectRunVpnAsync(token); return; }
            _automaticConnectionTouched = true;
            _automaticIdentityVerified = false;
            // Keep page background requests blocked while switching, including preparation failures.
            _engine.Vpn.Disconnect(blockTraffic: true);
            token.ThrowIfCancellationRequested();
            if (_browserSettingsStore.LastLoadWarning != null)
                throw new InvalidOperationException("Review and save Preferences › Browser before using automatic rotation; the saved settings could not be loaded.");
            var identity = _runIdentityRotation.Reserve(_vpnProfiles.LoadAll().Where(VpnConnectionRetry.IsUkProfile).ToArray(), _browserSettings, _engine.DefaultUserAgent, token, randomize: true, nativeIdentity: _browserSettings.UseNativeBrowserIdentity);
            ShowState("◌  Preparing run connection");
            Log($"Run {iteration} · VPN: {identity.Vpn.Name} · user agent: {identity.UserAgent.Name}.");
            if (identity.VpnCount == 1) Log("Only one distinct VPN server is imported; it will be reused until another server is added.");
            Log(_browserSettings.UseNativeBrowserIdentity ? "Keeping native browser identity and client hints." : "Rotating saved user-agent profiles; the browser engine remains WebView2.");
            await _engine.ApplyUserAgentAsync(identity.UserAgent.UserAgent, token: token);
            UpdateControls();
            var connected = await VpnConnectionRetry.ConnectAsync(_engine.Vpn, _vpnProfiles, token, Log, identity.Vpn, _failedVpnProfileId);
            var verification = connected.Verification;
            _engine.ReportMetadata = _engine.ReportMetadata with { UserAgent = _engine.CurrentUserAgent, PublicIp = verification.PublicIp,
                VpnProfile = connected.Profile.Name, VpnEndpoint = connected.Profile.Endpoint, VpnVerification = verification.Status.ToString(),
                VpnCheckedAt = verification.CheckedAt, Country = verification.Country, City = verification.City };
            if (_engine.Vpn.State != BrowserVpnState.Running || _engine.Vpn.ProfileId != connected.Profile.Id
                || _engine.Proxy.Mode != BrowserProxyMode.Socks5 || verification.Status != VpnVerificationStatus.NordVerified)
                throw new InvalidOperationException("The automatic VPN connection could not be verified. No workflow step was started. " + verification.UserMessage);
            _ipCheckedState = _engine.Vpn.State;
            _automaticIdentityVerified = true;
            RunVpnStateChanged();
            token.ThrowIfCancellationRequested();
            ShowResult(verification, _engine.Vpn.State);
            Log($"Run {iteration} · VPN verified · {connected.Profile.Name} · IP {verification.PublicIp}. Starting workflow.");
        }
        finally { _runConnectionPreparing = false; }
    }

    private async Task EndRunConnectionAsync(bool succeeded)
    {
        if (_closing) return; // Window disposal has already stopped the owned tunnel.
        try
        {
            _automaticIdentityVerified = false;
            // A change the last step sent and the page is still saving finishes first (bounded; never after Stop or a failure).
            if (succeeded && !_runConnectionLost) { try { await _engine.LetLastChangesFinishAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { } }
            _engine.BlockWorkflowTraffic();
            await _engine.CloseWorkflowPageAsync();
            // Send this run's report (queued when it finished) and the schedule through the run's verified tunnel
            // before it closes. Anything not sent waits for the next verified tunnel, never the normal connection.
            if (ReportRoute.Current != null && !_runConnectionLost)
            {
                try { await JobReporting.DrainBeforeDisconnectAsync(); } catch (Exception) { }
                try { await SchedulePublisher.PublishAsync(_schedules.ToList(), "studio", force: true).WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
            }
            if (_runAutoIdentity)
            {
                _engine.Vpn.Disconnect();
                _ipCheckedState = null;
                Log("Run ended. VPN disconnected; normal browsing restored.");
                try { await _engine.ApplyUserAgentAsync(_runOriginalUserAgent); }
                catch (Exception) { Log("The preferred user agent could not be restored. Select it in Preferences › Browser › User agents before normal browsing."); }
            }
            else if (_ownsRunVpn) DisconnectRunVpn();
            _runTunnelGuard?.Dispose(); _runTunnelGuard = null;
            if (_runNetworkRoute is { UsesVpnTunnel: false }) { _engine.Proxy.Block(); Log("Run ended. The run's connection (" + _runNetworkRoute.Profile.Kind + ") was closed."); }
            _runNetworkRoute = null;
            _engine.ReleaseWorkflowTraffic();
        }
        finally
        {
            // The run emptied the Studio. Its lease may already have ended (a scheduled run releases it before this cleanup),
            // so the lifecycle re-checks after its grace period, when the run has fully ended.
            if (_studioLifecycle != null) _ = _studioLifecycle.ReleaseIfUnusedAsync("the run ended");
            ReturnToLogoAfterRun();
            _runAutoIdentity = _ownsRunVpn = _automaticConnectionTouched = _runConnectionPreparing = false; _ = RefreshPublicIpAsync(); EndBrowsingVpnAfterRun();
        }
    }

    /// <summary>Connects the run VPN. Returns true when this run owns the connection and must disconnect it afterwards.</summary>
    private async Task<bool> ConnectRunVpnAsync(CancellationToken token)
    {
        var id = _browserSettings.RunVpnProfileId;
        if (string.IsNullOrEmpty(id)) return false;
        var profile = _vpnProfiles.LoadAll().FirstOrDefault(p => p.Id == id)
            ?? throw new InvalidOperationException("The VPN chosen for runs no longer exists. Choose another in Run ▸ Run connection.");
        var vpn = _engine.Vpn;
        var alreadyConnected = vpn.State == BrowserVpnState.Running && vpn.ProfileId == id;
        if (!alreadyConnected)
        {
            Log($"Connecting VPN {profile.Name} before the run…");
            ShowState("◌  Connecting VPN");
            await vpn.ConnectAsync(profile, _vpnProfiles, token);
        }
        try
        {
            var result = await vpn.VerifyAsync(token);
            var location = string.Join(", ", new[] { result.City, result.Country }.Where(p => !string.IsNullOrEmpty(p)));
            switch (result.Status)
            {
                case VpnVerificationStatus.NordVerified:
                    Log($"VPN verified · {profile.Name} · IP {result.PublicIp}{(location.Length > 0 ? " · " + location : "")}.");
                    break;
                case VpnVerificationStatus.InternetUnverified:
                    Log($"VPN {profile.Name} connected (IP {result.PublicIp}), but NordVPN's check service did not answer. Continuing.");
                    break;
                default:
                    throw new InvalidOperationException($"VPN {profile.Name} is not protecting the browser ({result.UserMessage}). The run was not started.");
            }
            await RefreshPublicIpAsync();
            return !alreadyConnected;
        }
        catch
        {
            if (!alreadyConnected) DisconnectRunVpn();
            throw;
        }
    }

    private void DisconnectRunVpn()
    {
        try { _engine.Vpn.Disconnect(); Log("VPN disconnected after the run."); }
        catch (ObjectDisposedException) { /* Closing. */ }
    }
}
