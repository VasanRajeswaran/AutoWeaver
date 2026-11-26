using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// Live public IP and location in the status bar. The check travels through the browser's own proxy
/// route, so it shows the address websites see: the VPN exit when connected, the normal address otherwise.
/// </summary>
public partial class MainWindow
{
    private static readonly Brush IpVerified = (SolidColorBrush)System.Windows.Application.Current.Resources["Success"], IpWarning = (SolidColorBrush)System.Windows.Application.Current.Resources["Warning"], IpMuted = (SolidColorBrush)System.Windows.Application.Current.Resources["Muted"];
    private readonly DispatcherTimer _ipTimer = new() { Interval = NetworkPollingPolicy.TimerInterval };
    private BrowserVpnState? _ipCheckedState;
    private DateTimeOffset? _ipLastChecked;
    private bool _ipChecking, _ipRecheck;
    private Action? _ipStateChanged;


    /// <summary>Starts live IP checks once the browser and its proxy route exist.</summary>
    private void StartPublicIpMonitor()
    {
        // 0.20.4: every 90 s only while the browser VPN runs (that check also enforces the UK exit); on the normal or a
        // blocked connection every 15 minutes, and never while minimized (NetworkPollingPolicy).
        _ipTimer.Tick += async (_, _) =>
        {
            if (NetworkPollingPolicy.PublicIpCheckDue(_engine.Vpn.State, WindowState == System.Windows.WindowState.Minimized, _ipLastChecked, DateTimeOffset.UtcNow))
                await RefreshPublicIpAsync();
        };
        _ipTimer.Start();
        Closed += (_, _) => _ipTimer.Stop();
        // A finished check also raises StateChanged, so only a real route change triggers a new check.
        _ipStateChanged = () =>
        {
            if (_closing || Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(async () =>
            {
                if (_closing) return;
                var state = _engine.Vpn.State;
                if (state == _ipCheckedState) return;
                if (state == BrowserVpnState.Starting) { ShowIp("IP · connecting VPN", IpMuted, "Waiting for the VPN connection."); return; }
                await RefreshPublicIpAsync();
            });
        };
        _engine.Vpn.StateChanged += _ipStateChanged;
        _ = RefreshPublicIpAsync();
    }
    private void StopPublicIpMonitor()
    {
        _ipTimer.Stop(); _ipRecheck = false;
        if (_ipStateChanged != null) _engine.Vpn.StateChanged -= _ipStateChanged;
        _ipStateChanged = null;
    }

    private async void IpStatus_Click(object sender, MouseButtonEventArgs e) => await RefreshPublicIpAsync();

    private async Task RefreshPublicIpAsync()
    {
        // While a run or the browsing VPN is switching servers, traffic is held on purpose; check once it has finished.
        if (_closing || !_ready || Dispatcher.HasShutdownStarted || _runConnectionPreparing || _browsingVpnBusy) return;
        if (_ipChecking) { _ipRecheck = true; return; }
        _ipChecking = true;
        try
        {
            do
            {
                if (_closing || _runConnectionPreparing) return;
                _ipRecheck = false;
                var state = _engine.Vpn.State;
                _ipCheckedState = state;
                if (state == BrowserVpnState.Starting) { ShowIp("IP · connecting VPN", IpMuted, "Waiting for the VPN connection."); return; }
                // Keep the last known address visible while re-checking; placeholders become "checking".
                var current = IpStatus.Text;
                ShowIp(current.StartsWith("IP ·", StringComparison.Ordinal) ? "IP · checking" : current.EndsWith("↻", StringComparison.Ordinal) ? current : current + "  ↻",
                    IpStatus.Foreground, "Checking the public IP");
                try
                {
                    var result = await _engine.Vpn.VerifyAsync(_windowLifetime.Token);
                    _ipLastChecked = DateTimeOffset.UtcNow;
                    if (_closing) return;
                    ShowResult(result, _engine.Vpn.State);
                }
                // Another check (for example in Browser & VPN) or a route change superseded this one.
                catch (OperationCanceledException) when (_closing) { return; }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { if (_closing || _runConnectionPreparing) return; _ipRecheck = true; await Task.Delay(1500, _windowLifetime.Token); }
                catch (Exception ex) when (ex is ArgumentException or ObjectDisposedException)
                { ShowIp("IP · unavailable", IpWarning, "The browser route is not ready."); return; }
            } while (_ipRecheck && !_closing && !Dispatcher.HasShutdownStarted);
        }
        catch (OperationCanceledException) when (_closing) { }
        finally { _ipChecking = false; UpdateNetworkStatus(); }
    }

    private void ShowResult(VpnVerificationResult result, BrowserVpnState state)
    {
        var location = string.Join(", ", new[] { result.City, result.Country }.Where(part => !string.IsNullOrEmpty(part)));
        if (result.PublicIp == null)
        {
            ShowIp(state == BrowserVpnState.Blocked ? "IP · blocked (VPN failed)" : "IP · unavailable", IpWarning, result.UserMessage);
            return;
        }
        var text = result.PublicIp + (location.Length > 0 ? " · " + location : " · location unknown");
        var vpnOn = state == BrowserVpnState.Running;
        // Browsing on the normal connection is a separate, explicit mode (workflow runs always use the VPN): say so plainly.
        if (!vpnOn) text = "No VPN · " + text;
        var brush = vpnOn ? (result.IsNordVerified ? IpVerified : IpWarning) : IpWarning;
        var route = vpnOn ? (result.IsNordVerified ? "VPN exit address, verified by NordVPN." : "VPN connected, but NordVPN did not confirm protection.") : "Normal connection (no VPN).";
        ShowIp(text, brush, $"{route}\n{result.UserMessage}\nChecked {result.CheckedAt.ToLocalTime():HH:mm:ss}. Click to check again.");
    }

    private void ShowIp(string text, Brush brush, string tooltip)
    {
        if (_closing) return;
        // Connecting (a run's VPN or the browsing VPN) and the very first IP check get the animated state, not a dash.
        if (text == "IP · connecting VPN") { ShowIpBusy(_browsingVpnBusy ? IpStatus.Text : "Connecting VPN", tooltip); return; }
        if (text == "IP · checking") { ShowIpBusy("Checking IP", tooltip); return; }
        EndIpBusy();
        if (text.StartsWith("IP ·", StringComparison.Ordinal)) text = "—";
        IpStatus.Text = text; IpStatus.Foreground = brush; IpStatus.ToolTip = tooltip;
    }

    private static readonly Brush IpBusyBrush = (SolidColorBrush)System.Windows.Application.Current.Resources["AccentText"];
    private bool _ipBusy;

    /// <summary>
    /// The connecting state: a spinning sync icon and the current stage in the accent colour, gently pulsing. Runs only
    /// while connecting (two cheap animations at 30 frames per second) and stops the moment a result is shown.
    /// </summary>
    private void ShowIpBusy(string text, string? tooltip = null)
    {
        if (_closing) return;
        IpStatus.Text = text; IpStatus.Foreground = IpBusyBrush; IpStatus.ToolTip = tooltip ?? text + "…";
        if (_ipBusy) return;
        _ipBusy = true;
        IpStatusIcon.Data = (Geometry)FindResource("Fi.arrow_sync_20_regular");
        IpStatusIcon.IsSpinning = true;
        var pulse = new System.Windows.Media.Animation.DoubleAnimation(1, 0.45, TimeSpan.FromSeconds(0.85))
        { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever, EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut } };
        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(pulse, 30);
        IpStatus.BeginAnimation(OpacityProperty, pulse);
    }

    private void EndIpBusy()
    {
        if (!_ipBusy) return;
        _ipBusy = false;
        IpStatus.BeginAnimation(OpacityProperty, null); IpStatus.Opacity = 1;
        IpStatusIcon.IsSpinning = false;
        IpStatusIcon.Data = (Geometry)FindResource("Fi.globe_20_regular");
    }
}
