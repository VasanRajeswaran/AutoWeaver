using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// For WireGuard tunnels that are not NordVPN-verified (other providers): if the tunnel stops, the gateway is blocked and
/// the attempt cancelled at once. (NordVPN routes keep using <see cref="VpnRunGuard"/>, which also pins the exit address.)
/// </summary>
public sealed class TunnelRunGuard : IDisposable
{
    private readonly BrowserVpnSession _vpn; private readonly BrowserProxyGateway _gateway; private readonly CancellationTokenSource _attempt;
    public TunnelRunGuard(BrowserVpnSession vpn, BrowserProxyGateway gateway, CancellationTokenSource attempt)
    { _vpn = vpn; _gateway = gateway; _attempt = attempt; vpn.StateChanged += Check; Check(); }
    private void Check() { if (_vpn.State != BrowserVpnState.Running) { _gateway.Block(); try { _attempt.Cancel(); } catch (ObjectDisposedException) { } } }
    public void Dispose() => _vpn.StateChanged -= Check;
}

/// <summary>A connection applied to a gateway, after its route was verified.</summary>
public sealed record NetworkRoute(NetworkProfile Profile, string? PublicIp, bool UsesVpnTunnel, string Description, bool NordVerified = false);

/// <summary>
/// Applies a connection profile to a browser gateway and verifies it before any browser traffic flows. Never falls back
/// to Direct: a failure leaves the gateway blocked. Proxy and Direct routes are refused while Windows Firewall
/// enforcement is required (AutoWeaver itself may then reach only loopback, so they could not work; see
/// NETWORK-ENFORCEMENT.md).
/// </summary>
public static class NetworkRoutes
{
    /// <summary>The connection this workflow uses, or null for the existing behaviour (automatic NordVPN rotation).</summary>
    public static NetworkProfile? Resolve(Workflow workflow, NetworkSettings settings)
    {
        var id = !string.IsNullOrEmpty(workflow.NetworkProfileId) ? workflow.NetworkProfileId : settings.DefaultProfileId;
        if (string.IsNullOrEmpty(id)) return null;
        return settings.Profiles.FirstOrDefault(p => p.Id == id)
            ?? throw new InvalidOperationException("This workflow's network connection was deleted. Choose another in Preferences › Network › Connections. Nothing was started.");
    }

    public static void RequireAllowed(NetworkProfile profile, NetworkSettings settings)
    {
        if (profile.Type == "direct" && !settings.DirectConsent)
            throw new InvalidOperationException("Direct Internet (no VPN or proxy protection) is not allowed yet. Allow it in Preferences › Network › Connections first. Nothing was started.");
        if (profile.Type == "direct" && FirewallEnforcement.Required())
            throw new InvalidOperationException("Direct Internet cannot be used while the network kill switch (firewall enforcement) is on. Use a WireGuard connection or an allowed proxy. Nothing was started.");
        if (profile.IsProxy && FirewallEnforcement.Required() && FirewallEnforcement.ProxyReachable(profile.Host, profile.Port) is { Ok: false } blocked)
            throw new InvalidOperationException($"The {profile.Kind.ToLowerInvariant()} '{profile.Name}' cannot be used while the network kill switch is on: {blocked.Detail}. Nothing was started.");
    }

    /// <summary>Test processes only: the address-check endpoint (a loopback test server).</summary>
    private static Uri CheckEndpoint => TestIsolation.Active && Environment.GetEnvironmentVariable("AW_TEST_IPCHECK_URL") is { Length: > 0 } test ? new Uri(test) : new Uri("https://api.ipify.org/");

    public static async Task<NetworkRoute> ApplyAsync(NetworkProfile profile, NetworkSettings settings, NetworkProfileStore store, BrowserProxyGateway gateway,
        BrowserVpnSession vpn, VpnProfileStore vpnProfiles, Action<string> log, CancellationToken ct)
    {
        RequireAllowed(profile, settings);
        switch (profile.Type)
        {
            case "direct":
                gateway.UseDirect();
                return new(profile, null, false, $"Connection '{profile.Name}': Direct Internet. This run has NO VPN or proxy protection (explicitly chosen).");
            case "wireguard":
            {
                var configuration = vpnProfiles.LoadAll().FirstOrDefault(p => p.Id == profile.VpnProfileId)
                    ?? throw new InvalidOperationException($"The WireGuard configuration for '{profile.Name}' is no longer imported. Nothing was started.");
                await vpn.ConnectAsync(configuration, vpnProfiles, ct);
                var verification = vpn.Verification;
                if (vpn.State != BrowserVpnState.Running || gateway.Mode != BrowserProxyMode.Socks5 || verification?.PublicIp is null)
                { gateway.Block(); throw new InvalidOperationException($"The WireGuard tunnel '{profile.Name}' could not be verified. Nothing was started; the normal connection was not used."); }
                return new(profile, verification.PublicIp, true, verification.IsNordVerified
                    ? $"Connection '{profile.Name}': WireGuard tunnel, NordVPN verified, exit address {verification.PublicIp}."
                    : $"Connection '{profile.Name}': WireGuard tunnel, traffic verified through it (exit address {verification.PublicIp}); the provider itself is not verified.",
                    verification.IsNordVerified && VpnConnectionRetry.IsUnitedKingdom(verification));
            }
            default:
            {
                var upstream = new UpstreamProxy(profile.Type, profile.Host.Trim(), profile.Port, profile.Username.Length > 0 ? profile.Username : null, store.Password(profile));
                gateway.UseUpstream(upstream);
                string ip;
                try { ip = await CheckAsync(gateway, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    gateway.Block();
                    throw new InvalidOperationException($"The {profile.Kind} '{profile.Name}' could not be verified ({ex.Message}). Nothing was started; the normal connection was not used.");
                }
                return new(profile, ip, false, $"Connection '{profile.Name}': {upstream} verified, exit address {ip}. A proxy routes the browser's traffic; it is not a VPN.");
            }
        }
    }

    /// <summary>The public address seen through the gateway's current route (never the direct connection).</summary>
    public static async Task<string> CheckAsync(BrowserProxyGateway gateway, CancellationToken ct)
    {
        using var client = new HttpClient(ApiValueProvider.CreateProxyHandler(new Uri(gateway.ProxyUri)), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(20) };
        using var response = await client.GetAsync(CheckEndpoint, ct);
        if ((int)response.StatusCode == 407) throw new InvalidOperationException("the proxy rejected the username or password");
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(response.StatusCode == System.Net.HttpStatusCode.BadGateway ? (await response.Content.ReadAsStringAsync(ct)).Trim() is { Length: > 0 and < 300 } why ? why : "the proxy could not be reached" : $"HTTP {(int)response.StatusCode}");
        var text = (await response.Content.ReadAsStringAsync(ct)).Trim();
        if (!System.Net.IPAddress.TryParse(text, out _)) throw new InvalidOperationException("the address check returned no address");
        return text;
    }
}
