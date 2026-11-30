using System.Net;
using System.Net.Http;

namespace AutoWeaver.Services;

/// <summary>
/// The way out for job reports, live screenshots, the published schedule and WhatsApp alerts. With the jobs server's
/// "send through the VPN" setting (the default), these use only a VPN tunnel that is up and verified at that moment:
/// a run's tunnel, or the studio's browsing VPN. When none is, nothing is sent and reports stay queued (encrypted on
/// this computer) until the next verified tunnel. There is no fallback to the normal connection. A loopback endpoint
/// (a local test server) never leaves the computer and is reached directly.
/// </summary>
public static class ReportRoute
{
    private static readonly object Gate = new();
    private static readonly List<Lease> Leases = new();

    /// <summary>Offers this verified tunnel for uploads until the returned lease is disposed.</summary>
    public static IDisposable Use(BrowserVpnSession vpn, BrowserProxyGateway gateway)
    {
        var lease = new Lease(vpn, gateway);
        lock (Gate) Leases.Add(lease);
        return lease;
    }

    /// <summary>
    /// The SOCKS5 port of the most recent tunnel that is running and NordVPN-verified, as a proxy URI; otherwise null.
    /// The helper's SOCKS port (not the browser gateway, which the studio can switch to the normal connection) is used,
    /// so an upload can only ever enter the tunnel: if the tunnel closes, the port closes and the upload fails.
    /// </summary>
    public static Uri? Current
    {
        get
        {
            lock (Gate)
            {
                for (var i = Leases.Count - 1; i >= 0; i--)
                {
                    var lease = Leases[i];
                    try
                    {
                        if (lease.Vpn.TunnelSocksPort is { } port && lease.Vpn.Verification is { IsNordVerified: true })
                            return new Uri("socks5://127.0.0.1:" + port);
                    }
                    catch (ObjectDisposedException) { }
                }
                return null;
            }
        }
    }

    /// <summary>
    /// An HTTP client for <paramref name="endpoint"/> under the routing rule, or null (with the reason) when the VPN is
    /// required and no verified tunnel is available.
    /// </summary>
    public static HttpClient? CreateClient(string endpoint, bool throughVpn, TimeSpan timeout, out string reason)
    {
        reason = "";
        var loopback = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.IsLoopback;
        HttpClientHandler handler;
        if (!throughVpn || loopback)
            handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        else
        {
            var route = Current;
            if (route == null) { reason = "Waiting for a verified VPN connection; nothing is sent over the normal connection."; return null; }
            handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = true, Proxy = new WebProxy(route) { BypassProxyOnLocal = false } };
        }
        return new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
    }

    /// <summary>
    /// The client for the website's control calls: force_claim, force_hold, force_complete and the schedule snapshot.
    /// A verified tunnel is used whenever one is up. With none (between runs) they use the normal connection when
    /// <see cref="JobReportSettings.ControlOverNormalConnection"/> is on; otherwise they wait like reports do.
    /// These calls carry no run data: no screenshots, steps, logs, values or VPN details.
    /// </summary>
    public static HttpClient? CreateControlClient(JobReportSettings settings, TimeSpan timeout, out string reason) =>
        CreateClient(settings.Endpoint, settings.RouteThroughVpn && !(settings.ControlOverNormalConnection && Current == null), timeout, out reason);

    private sealed class Lease(BrowserVpnSession vpn, BrowserProxyGateway gateway) : IDisposable
    {
        public BrowserVpnSession Vpn { get; } = vpn;
        public BrowserProxyGateway Gateway { get; } = gateway;
        public void Dispose() { lock (Gate) Leases.Remove(this); }
    }
}
