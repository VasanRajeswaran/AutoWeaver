namespace AutoWeaver.Services;

/// <summary>Pins the verified exit for an attempt and closes its route before cancelling input.</summary>
public sealed class VpnRunGuard : IAsyncDisposable
{
    private readonly BrowserVpnSession _vpn;
    private readonly BrowserProxyGateway _gateway;
    private readonly CancellationTokenSource _attempt;
    private readonly CancellationTokenSource _stop = new();
    private readonly string? _address;
    private readonly Task _monitor;
    private readonly object _gate = new();
    private bool _disposed;
    private int _lost;
    public bool Lost => Volatile.Read(ref _lost) != 0;
    public VpnRunGuard(BrowserVpnSession vpn, BrowserProxyGateway gateway, CancellationTokenSource attempt)
    {
        _vpn = vpn; _gateway = gateway; _attempt = attempt;
        _address = vpn.Verification?.PublicIp;
        vpn.StateChanged += Check;
        Check();
        _monitor = MonitorAsync();
    }
    public static bool IsIntact(BrowserVpnState state, VpnVerificationResult? verification, string? address) =>
        state == BrowserVpnState.Running && !string.IsNullOrWhiteSpace(address) &&
        verification is { IsNordVerified: true } && VpnConnectionRetry.IsUnitedKingdom(verification) &&
        string.Equals(address, verification.PublicIp, StringComparison.Ordinal);
    private void Check()
    {
        if (!IsIntact(_vpn.State, _vpn.Verification, _address)) Interrupt();
    }
    private void Interrupt()
    {
        lock (_gate)
        {
            if (_disposed || Interlocked.Exchange(ref _lost, 1) != 0) return;
            _gateway.Block();
            _attempt.Cancel();
        }
    }
    private async Task MonitorAsync()
    {
        try
        {
            while (!Lost)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), _stop.Token).ConfigureAwait(false);
                await _vpn.VerifyAsync(_stop.Token).ConfigureAwait(false);
                Check();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception) { if (!_stop.IsCancellationRequested) Interrupt(); }
    }
    public async ValueTask DisposeAsync()
    {
        lock (_gate) _disposed = true;
        _vpn.StateChanged -= Check;
        _stop.Cancel();
        await _monitor.ConfigureAwait(false);
        _stop.Dispose();
    }
}
