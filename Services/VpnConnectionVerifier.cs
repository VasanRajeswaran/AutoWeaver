using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

public enum VpnVerificationStatus
{
    NordVerified,
    NordNotProtected,
    InternetUnverified,
    Unavailable
}

public sealed record VpnVerificationResult(
    VpnVerificationStatus Status,
    string? PublicIp,
    string? Country,
    string? City,
    DateTimeOffset CheckedAt,
    string UserMessage)
{
    public bool IsNordVerified => Status == VpnVerificationStatus.NordVerified;
}

/// <summary>
/// Checks the browser's explicit loopback-proxy route, never the machine's direct route.
/// Provider verification is an IPv4 observation, not a claim about every protocol or a specific peer.
/// </summary>
public sealed class VpnConnectionVerifier : IDisposable
{
    private const int MaximumResponseBytes = 16 * 1024;
    private static readonly Uri NordEndpoint = new("https://api.nordvpn.com/v1/helpers/ips/insights");
    private static readonly Uri[] FallbackEndpoints = [new("https://api.ipify.org"), new("https://checkip.amazonaws.com")];
    private readonly HttpClient _client;

    /// <param name="handlerForTests">Optional deterministic test transport; production callers must omit it.</param>
    public VpnConnectionVerifier(Uri loopbackHttpProxy, HttpMessageHandler? handlerForTests = null)
    {
        ValidateProxyUri(loopbackHttpProxy);
        _client = new HttpClient(handlerForTests ?? CreateProxyHandler(loopbackHttpProxy), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("AutoWeaver-Connection-Check/1.0");
    }

    internal static HttpClientHandler CreateProxyHandler(Uri loopbackHttpProxy)
    {
        ValidateProxyUri(loopbackHttpProxy);
        return new HttpClientHandler
        {
            Proxy = new WebProxy(loopbackHttpProxy) { BypassProxyOnLocal = false },
            UseProxy = true,
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false
            // Keep the framework's normal certificate validation. No direct retry is permitted.
        };
    }

    private static void ValidateProxyUri(Uri proxy)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        if (!proxy.IsAbsoluteUri || proxy.Scheme != Uri.UriSchemeHttp || proxy.Host != "127.0.0.1"
            || proxy.Port is < 1 or > 65535 || proxy.UserInfo.Length != 0
            || proxy.AbsolutePath != "/" || proxy.Query.Length != 0 || proxy.Fragment.Length != 0)
            throw new ArgumentException("The connection check needs AutoWeaver's local HTTP proxy address.", nameof(proxy));
    }

    public async Task<VpnVerificationResult> VerifyAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(token);
        overall.CancelAfter(TimeSpan.FromSeconds(12));
        string? providerIpWithoutVerdict = null;
        var body = await ProbeAsync(NordEndpoint, overall.Token, token).ConfigureAwait(false);
        if (body != null)
        {
            try
            {
                using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8 });
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ip", out var ipValue)
                    && ipValue.ValueKind == JsonValueKind.String && TryPublicIpv4(ipValue.GetString(), out var ip))
                {
                    // Receiving a usable IP proves reachability, but never infer a missing verdict.
                    providerIpWithoutVerdict = ip;
                    if (root.TryGetProperty("protected", out var protection) && protection.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        token.ThrowIfCancellationRequested();
                        var verified = protection.GetBoolean();
                        return new(verified ? VpnVerificationStatus.NordVerified : VpnVerificationStatus.NordNotProtected,
                            ip, ReadLocation(root, "country"), ReadLocation(root, "city"), DateTimeOffset.UtcNow,
                            verified ? "NordVPN verified for this browser connection (IPv4)."
                                : "Browser internet works, but NordVPN reports this connection is not protected (IPv4).");
                    }
                }
            }
            catch (JsonException) { /* Provider schema or response changed. An IP fallback cannot verify NordVPN. */ }
        }

        foreach (var endpoint in FallbackEndpoints)
        {
            token.ThrowIfCancellationRequested();
            if (overall.IsCancellationRequested) break;
            var fallback = await ProbeAsync(endpoint, overall.Token, token).ConfigureAwait(false);
            if (TryPublicIpv4(fallback?.Trim(), out var ip)) { token.ThrowIfCancellationRequested(); return Unverified(ip); }
        }
        token.ThrowIfCancellationRequested();
        return providerIpWithoutVerdict != null ? Unverified(providerIpWithoutVerdict)
            : new(VpnVerificationStatus.Unavailable, null, null, null, DateTimeOffset.UtcNow,
                "Connection check unavailable. The browser route or the check services may be unreachable. Try again.");
    }

    private static VpnVerificationResult Unverified(string ip) => new(VpnVerificationStatus.InternetUnverified,
        ip, null, null, DateTimeOffset.UtcNow, "Browser internet works; NordVPN protection could not be verified (IPv4).");

    private async Task<string?> ProbeAsync(Uri endpoint, CancellationToken overall, CancellationToken caller)
    {
        if (overall.IsCancellationRequested) { caller.ThrowIfCancellationRequested(); return null; }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(overall);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            // Redirects are disabled, so only the named provider can supply its protection verdict.
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumResponseBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[2048];
            while (true)
            {
                var count = await stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (output.Length + count > MaximumResponseBytes) return null;
                output.Write(buffer, 0, count);
            }
            return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
        }
        catch (OperationCanceledException) { caller.ThrowIfCancellationRequested(); return null; }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
    }

    private static string? ReadLocation(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString()?.Trim();
        return text is { Length: > 0 and <= 100 } && !text.Any(char.IsControl) ? text : null;
    }

    internal static bool TryPublicIpv4(string? text, out string ip)
    {
        ip = "";
        if (text == null || text.Length is < 7 or > 15) return false;
        var pieces = text.Split('.');
        if (pieces.Length != 4) return false;
        var bytes = new byte[4];
        for (var index = 0; index < 4; index++)
            if (pieces[index].Length is < 1 or > 3 || pieces[index].Length > 1 && pieces[index][0] == '0'
                || !byte.TryParse(pieces[index], NumberStyles.None, CultureInfo.InvariantCulture, out bytes[index])) return false;
        var a = bytes[0]; var b = bytes[1]; var c = bytes[2];
        // Conservative exclusion of local, private, shared, documentation, benchmarking and multicast space.
        if (a is 0 or 10 or 127 || a >= 224 || a == 100 && b is >= 64 and <= 127
            || a == 169 && b == 254 || a == 172 && b is >= 16 and <= 31
            || a == 192 && (b == 168 || b == 0 && c is 0 or 2 || b == 88 && c == 99)
            || a == 198 && (b is 18 or 19 || b == 51 && c == 100)
            || a == 203 && b == 0 && c == 113) return false;
        ip = new IPAddress(bytes).ToString();
        return true;
    }

    public void Dispose() => _client.Dispose();
}
