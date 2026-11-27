using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AutoWeaver.Services;

public enum BrowserProxyMode { Blocked, Direct, Socks5, Upstream }

/// <summary>
/// A user-configured proxy the gateway connects through (HTTP, HTTPS or SOCKS5, optionally with a username and
/// password). The browser only ever talks to the loopback gateway, so credentials never reach the browser, and target
/// host names are handed to the proxy unresolved (no local DNS lookup of the sites visited).
/// </summary>
public sealed record UpstreamProxy(string Type, string Host, int Port, string? Username, string? Password)
{
    public override string ToString() => $"{Type.ToUpperInvariant()} proxy {Host}:{Port}{(string.IsNullOrEmpty(Username) ? "" : " (authenticated)")}";   // never the password
}

/// <summary>
/// A loopback-only HTTP proxy for one embedded-browser instance. Route changes close existing
/// connections, and a SOCKS failure never falls back to the computer's direct connection.
/// </summary>
public sealed class BrowserProxyGateway : IDisposable
{
    private const int MaximumHeaderBytes = 32768;
    private const int MaximumConnections = 256;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<long, Connection> _connections = new();
    private CancellationTokenSource _routeCancellation = new();
    private TcpListener? _listener;
    private BrowserProxyMode _mode = BrowserProxyMode.Blocked;
    private int _socksPort, _port;
    private UpstreamProxy? _upstream;
    private long _nextConnection;
    private bool _disposed;

    /// <summary>Allowed local endpoints with their number of holders (overlapping holders never remove each other's entries).</summary>
    private readonly Dictionary<string, int> _localEndpoints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The model evaluation's own test websites on this computer (exact loopback "host:port"s), reached directly whatever
    /// the route, while the returned handle is held: over a VPN tunnel or a proxy, a loopback address would otherwise be
    /// the far side's own. Everything else keeps following the route (and Blocked still blocks all). Only loopback
    /// addresses with an explicit port are accepted: no website and no other local service is reached this way.
    /// </summary>
    public IDisposable AllowLocalEndpoints(IEnumerable<string> authorities)
    {
        var keys = new List<string>();
        foreach (var authority in authorities)
        {
            var host = authority.Contains("]:") ? authority[..(authority.LastIndexOf(':'))] : authority.Contains(':') ? authority[..authority.LastIndexOf(':')] : "";
            var portText = authority.Contains(':') ? authority[(authority.LastIndexOf(':') + 1)..] : "";
            var bare = host.Trim('[', ']');
            if (!int.TryParse(portText, out var port) || port is < 1 or > 65535 || !(bare.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(bare, out var ip) && IPAddress.IsLoopback(ip)))
                throw new ArgumentException("Only exact loopback addresses with a port can be reached directly: " + authority);
            keys.Add(LocalKey(bare, port));
        }
        lock (_gate) foreach (var key in keys) _localEndpoints[key] = _localEndpoints.GetValueOrDefault(key) + 1;
        return new LocalRelease(() =>
        {
            lock (_gate)
                foreach (var key in keys)
                    if (_localEndpoints.TryGetValue(key, out var holders)) { if (holders <= 1) _localEndpoints.Remove(key); else _localEndpoints[key] = holders - 1; }
        });
    }
    private static string LocalKey(string host, int port) => host.Trim('[', ']').ToLowerInvariant() + ":" + port;
    private bool IsLocalEndpoint(string host, int port) { lock (_gate) return _localEndpoints.Count > 0 && _localEndpoints.ContainsKey(LocalKey(host, port)); }
    private sealed class LocalRelease(Action release) : IDisposable { private Action? _release = release; public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke(); }

    public int Port { get { lock (_gate) return _port; } }
    public string ProxyUri => $"http://127.0.0.1:{Port}";
    public BrowserProxyMode Mode { get { lock (_gate) return _mode; } }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener != null) return;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start(128);
            _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync(_listener);
        }
    }

    /// <summary>Route changes in this process (time, from → to, open connections cut): diagnostics for the checks.</summary>
    internal static readonly List<string> RouteChanges = new();
    public void UseDirect() => ChangeRoute(BrowserProxyMode.Direct, 0);

    /// <summary>A VPN tunnel (SOCKS5) or a configured proxy: the routes AutoWeaver calls protected.</summary>
    public static bool IsProtected(BrowserProxyMode mode) => mode is BrowserProxyMode.Socks5 or BrowserProxyMode.Upstream;

    /// <summary>
    /// Raised after every real route change, with the new mode (on the thread that changed it). Agent tasks watch it:
    /// anything but a protected route pauses them.
    /// </summary>
    public event Action<BrowserProxyMode>? RouteChanged;

    private int _protectedHolds;
    private bool _directDeferred;

    /// <summary>
    /// Keeps this gateway off the direct connection while an agent task uses it: from now until the hold is disposed,
    /// a request for the direct route (UseDirect, as a VPN disconnect does) blocks all traffic instead, so nothing leaves
    /// unprotected even for a moment. Releasing the last hold then applies the direct route that was asked for meanwhile.
    /// Refused when the route is not protected now.
    /// </summary>
    public IDisposable HoldProtectedRoute()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!IsProtected(_mode)) throw new InvalidOperationException("The connection is not protected (no VPN tunnel or proxy).");
            _protectedHolds++;
        }
        return new ProtectedHold(this);
    }

    /// <summary>The person asked for the direct route while an agent task held the protected route: traffic is blocked until the hold ends.</summary>
    public bool DirectDeferred { get { lock (_gate) return _directDeferred && _protectedHolds > 0; } }

    /// <summary>True while an agent task holds the protected route (see <see cref="HoldProtectedRoute"/>).</summary>
    public bool ProtectedRouteHeld { get { lock (_gate) return _protectedHolds > 0; } }

    private void ReleaseProtectedHold()
    {
        bool applyDirect;
        lock (_gate)
        {
            if (_protectedHolds == 0) return;
            _protectedHolds--;
            applyDirect = _protectedHolds == 0 && _directDeferred && _mode == BrowserProxyMode.Blocked && !_disposed;
            if (_protectedHolds == 0) _directDeferred = false;
        }
        if (applyDirect) ChangeRoute(BrowserProxyMode.Direct, 0);
    }

    private sealed class ProtectedHold(BrowserProxyGateway gateway) : IDisposable
    {
        private int _released;
        public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) gateway.ReleaseProtectedHold(); }
    }
    /// <summary>Routes through a user-configured proxy. A proxy failure never falls back to the direct connection.</summary>
    public void UseUpstream(UpstreamProxy proxy)
    {
        if (proxy.Type is not ("http" or "https" or "socks5")) throw new ArgumentException("Unsupported proxy type.");
        if (string.IsNullOrWhiteSpace(proxy.Host) || proxy.Port is < 1 or > 65535) throw new ArgumentException("Enter the proxy address and port.");
        lock (_gate) _upstream = proxy;
        ChangeRoute(BrowserProxyMode.Upstream, 0);
    }
    public UpstreamProxy? Upstream { get { lock (_gate) return _mode == BrowserProxyMode.Upstream ? _upstream : null; } }
    public void Block() => ChangeRoute(BrowserProxyMode.Blocked, 0);
    public void UseSocks5(int upstreamPort)
    {
        if (upstreamPort is < 1 or > 65535 || upstreamPort == Port) throw new ArgumentOutOfRangeException(nameof(upstreamPort));
        ChangeRoute(BrowserProxyMode.Socks5, upstreamPort);
    }

    private void ChangeRoute(BrowserProxyMode mode, int socksPort)
    {
        CancellationTokenSource previous;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // An agent task holds the protected route: the direct connection is never used meanwhile (blocked instead).
            if (mode == BrowserProxyMode.Direct && _protectedHolds > 0) { _directDeferred = true; mode = BrowserProxyMode.Blocked; socksPort = 0; }
            else if (mode != BrowserProxyMode.Direct) _directDeferred = false;
            // Re-applying the route already in force (Direct, Blocked, or the same SOCKS port) changes nothing, so open
            // connections are kept: cutting them only aborted page loads in progress. Any real change, and every
            // upstream proxy choice (it may be a different proxy), still closes every connection.
            if (mode == _mode && socksPort == _socksPort && mode is BrowserProxyMode.Direct or BrowserProxyMode.Blocked or BrowserProxyMode.Socks5) return;
            // Shared by every gateway in the process (each locks only its own _gate): 0.20.4 locks the list itself.
            lock (RouteChanges) if (RouteChanges.Count < 200) RouteChanges.Add($"{DateTime.Now:HH:mm:ss.fff} {_mode}→{mode} (port {_port}, {_connections.Count} open)");
            previous = _routeCancellation;
            _routeCancellation = new();
            _mode = mode;
            _socksPort = socksPort;
        }
        // Each connection registered both its socket close callback and linked cancellation while
        // holding _gate. A connection accepted after the change sees only the new route token.
        previous.Cancel();
        previous.Dispose();
        try { RouteChanged?.Invoke(mode); } catch (Exception) { /* a watcher's failure never undoes a route change */ }
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(_lifetime.Token).ConfigureAwait(false);
                Connection? connection = null;
                BrowserProxyMode mode;
                int socksPort;
                UpstreamProxy? upstreamProxy;
                lock (_gate)
                {
                    mode = _mode; socksPort = _socksPort; upstreamProxy = _upstream;
                    if (!_disposed && _connections.Count < MaximumConnections)
                    {
                        connection = new(++_nextConnection, client, _lifetime.Token, _routeCancellation.Token);
                        _connections.Add(connection.Id, connection);
                    }
                }
                if (connection == null) { client.Dispose(); continue; }
                _ = HandleAsync(connection, mode, socksPort, upstreamProxy);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Listener failure cannot enable direct access. Browser requests then fail locally.
            lock (_gate) { if (!_disposed) _mode = BrowserProxyMode.Blocked; }
        }
    }

    private async Task HandleAsync(Connection connection, BrowserProxyMode mode, int socksPort, UpstreamProxy? upstreamProxy = null)
    {
        var responseStarted = false;
        try
        {
            var downstream = connection.Client.GetStream();
            HeaderBlock header;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                header = await ReadHeaderAsync(downstream, timeout.Token).ConfigureAwait(false);
            }
            if (mode == BrowserProxyMode.Blocked)
            {
                await WriteErrorAsync(downstream, 503, "Browser connection is blocked.", connection.Token).ConfigureAwait(false);
                return;
            }
            var request = ParseRequest(header.Text);
            if (request.Port == Port && (request.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || IPAddress.TryParse(request.Host, out var address) && IPAddress.IsLoopback(address)))
                throw new ProtocolException(400, "A proxy cannot target itself.");

            using var upstream = new TcpClient { NoDelay = true };
            connection.SetUpstream(upstream);
            Stream? tunnel = null;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(connection.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                if (IsLocalEndpoint(request.Host, request.Port))
                {
                    // The evaluation's test website on this computer: a loopback address only ("localhost" is 127.0.0.1, never the
                    // hosts file or [::1]), and the connection must really have reached this computer.
                    var bare = request.Host.Trim('[', ']');
                    var localAddress = bare.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? IPAddress.Loopback : IPAddress.Parse(bare);
                    await upstream.ConnectAsync(localAddress, request.Port, timeout.Token).ConfigureAwait(false);
                    // The socket is dual-mode: an IPv4 peer is reported as "::ffff:127.0.0.2" (0.19.1: only 127.0.0.1 used to pass),
                    // so the address is normalised, and it must be exactly the loopback address that was asked for.
                    if (upstream.Client.RemoteEndPoint is not IPEndPoint reached
                        || (reached.Address.IsIPv4MappedToIPv6 ? reached.Address.MapToIPv4() : reached.Address) is not { } peer
                        || !IPAddress.IsLoopback(peer) || !peer.Equals(localAddress.IsIPv4MappedToIPv6 ? localAddress.MapToIPv4() : localAddress))
                        throw new ProtocolException(403, "A local test website must be on this computer.");
                }
                else if (mode == BrowserProxyMode.Upstream)
                    tunnel = await ConnectUpstreamAsync(upstream, upstreamProxy ?? throw new ProtocolException(502, "No proxy is configured."), request.Host, request.Port, timeout.Token).ConfigureAwait(false);
                else if (mode == BrowserProxyMode.Socks5)
                {
                    await upstream.ConnectAsync(IPAddress.Loopback, socksPort, timeout.Token).ConfigureAwait(false);
                    await ConnectSocksAsync(upstream.GetStream(), request.Host, request.Port, timeout.Token).ConfigureAwait(false);
                }
                else
                {
                    await ConnectDirectAsync(upstream, request.Host, request.Port, timeout.Token).ConfigureAwait(false);
                    if (upstream.Client.RemoteEndPoint is IPEndPoint endpoint && endpoint.Port == Port && IPAddress.IsLoopback(endpoint.Address))
                        throw new ProtocolException(400, "A proxy cannot target itself.");
                }
            }
            // 0.20.4: a TLS tunnel to an HTTPS proxy is disposed with the connection (its native TLS context was left to the finalizer).
            using var tunnelOwner = tunnel;
            var remote = tunnel ?? upstream.GetStream();
            if (request.IsConnect)
            {
                responseStarted = true;
                await downstream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), connection.Token).ConfigureAwait(false);
                if (header.Remaining.Length > 0) await remote.WriteAsync(header.Remaining, connection.Token).ConfigureAwait(false);
                await RelayAsync(downstream, remote, connection.Token).ConfigureAwait(false);
            }
            else
            {
                await remote.WriteAsync(Encoding.Latin1.GetBytes(request.ForwardHeader), connection.Token).ConfigureAwait(false);
                responseStarted = true;
                if (request.IsUpgrade)
                {
                    if (header.Remaining.Length > 0) await remote.WriteAsync(header.Remaining, connection.Token).ConfigureAwait(false);
                    await RelayAsync(downstream, remote, connection.Token).ConfigureAwait(false);
                }
                else
                {
                    if (request.ExpectsContinue)
                        await downstream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), connection.Token).ConfigureAwait(false);
                    var body = new BufferedInput(downstream, header.Remaining);
                    if (request.IsChunked) await CopyChunkedBodyAsync(body, remote, connection.Token).ConfigureAwait(false);
                    else if (request.ContentLength > 0) await CopyExactBodyAsync(body, remote, request.ContentLength, connection.Token).ConfigureAwait(false);
                    // Only this one HTTP request is forwarded. Bytes from a pipelined request are
                    // never sent to the first request's host. CONNECT/WebSocket streams stay duplex.
                    await remote.CopyToAsync(downstream, connection.Token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or ArgumentException or InvalidOperationException)
        {
            if (!responseStarted && !connection.Token.IsCancellationRequested)
            {
                var protocol = ex as ProtocolException;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await WriteErrorAsync(connection.Client.GetStream(), protocol?.Status ?? 502,
                        protocol?.Message ?? "The configured browser connection is unavailable.", timeout.Token).ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
            }
        }
        finally
        {
            connection.Dispose();
            lock (_gate) _connections.Remove(connection.Id);
        }
    }

    /// <summary>
    /// A direct connection to a website, IPv4 addresses first (0.21). Each address but the last gets a short attempt, so an
    /// address family this computer cannot reach does not use up the whole connection timeout: with only a local IPv6
    /// address (no route to the internet over IPv6), a connection to a site's IPv6 address hangs, and plain connecting
    /// tried it first, gave up after 12 s and the page came back empty (ERR_EMPTY_RESPONSE). Browsers avoid this the same
    /// way ("happy eyeballs"). The connected socket replaces <paramref name="client"/>'s own, so disposing the client
    /// (which a route change does) still closes it.
    /// </summary>
    internal static async Task ConnectDirectAsync(TcpClient client, string host, int port, CancellationToken token)
    {
        var bare = host.Trim('[', ']');
        var addresses = IPAddress.TryParse(bare, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(bare, token).ConfigureAwait(false);
        var ordered = addresses.Where(address => address.AddressFamily == AddressFamily.InterNetwork)
            .Concat(addresses.Where(address => address.AddressFamily == AddressFamily.InterNetworkV6)).ToArray();
        if (ordered.Length == 0) throw new SocketException((int)SocketError.HostNotFound);
        Exception? last = null;
        for (var i = 0; i < ordered.Length; i++)
        {
            var socket = new Socket(ordered[i].AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (i < ordered.Length - 1) attempt.CancelAfter(PerAddressAttempt);
            try
            {
                await socket.ConnectAsync(ordered[i], port, attempt.Token).ConfigureAwait(false);
                var own = client.Client;
                client.Client = socket;
                own?.Dispose();
                return;
            }
            catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                socket.Dispose();
                last = ex;
            }
            catch { socket.Dispose(); throw; }
        }
        throw last is SocketException failure ? failure : new SocketException((int)SocketError.TimedOut);
    }

    /// <summary>How long one address may take before the next one is tried.</summary>
    internal static readonly TimeSpan PerAddressAttempt = TimeSpan.FromSeconds(3);

    private static async Task RelayAsync(Stream first, Stream second, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var outward = first.CopyToAsync(second, stop.Token);
        var inward = second.CopyToAsync(first, stop.Token);
        await Task.WhenAny(outward, inward).ConfigureAwait(false);
        stop.Cancel();
        try { await Task.WhenAll(outward, inward).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
    }

    /// <summary>Opens a tunnel to host:port through the user's proxy (HTTP CONNECT, optionally over TLS, or SOCKS5).</summary>
    private static async Task<Stream> ConnectUpstreamAsync(TcpClient client, UpstreamProxy proxy, string host, int port, CancellationToken token)
    {
        try { await client.ConnectAsync(proxy.Host, proxy.Port, token).ConfigureAwait(false); }
        catch (SocketException) { throw new ProtocolException(502, $"The {proxy.Type.ToUpperInvariant()} proxy {proxy.Host}:{proxy.Port} could not be reached."); }
        Stream stream = client.GetStream();
        if (proxy.Type == "socks5")
        {
            var withPassword = !string.IsNullOrEmpty(proxy.Username);
            await stream.WriteAsync(withPassword ? new byte[] { 5, 1, 2 } : new byte[] { 5, 1, 0 }, token).ConfigureAwait(false);
            var choice = new byte[2]; await stream.ReadExactlyAsync(choice, token).ConfigureAwait(false);
            if (choice[0] != 5 || choice[1] == 0xFF) throw new ProtocolException(502, withPassword ? "The SOCKS5 proxy does not accept username/password sign-in." : "The SOCKS5 proxy requires a username and password.");
            if (choice[1] == 2)
            {
                if (!withPassword) throw new ProtocolException(502, "The SOCKS5 proxy requires a username and password.");
                var user = Encoding.UTF8.GetBytes(proxy.Username!); var pass = Encoding.UTF8.GetBytes(proxy.Password ?? "");
                if (user.Length > 255 || pass.Length > 255) throw new ProtocolException(502, "The proxy username or password is too long for SOCKS5.");
                var auth = new byte[3 + user.Length + pass.Length];
                auth[0] = 1; auth[1] = (byte)user.Length; user.CopyTo(auth, 2); auth[2 + user.Length] = (byte)pass.Length; pass.CopyTo(auth, 3 + user.Length);
                await stream.WriteAsync(auth, token).ConfigureAwait(false);
                var status = new byte[2]; await stream.ReadExactlyAsync(status, token).ConfigureAwait(false);
                if (status[1] != 0) throw new ProtocolException(407, "The SOCKS5 proxy rejected the username or password.");
            }
            else if (choice[1] != 0) throw new ProtocolException(502, "The SOCKS5 proxy chose an unsupported sign-in method.");
            await ConnectSocksRequestAsync(stream, host, port, token).ConfigureAwait(false);
            return stream;
        }
        if (proxy.Type == "https")
        {
            // TLS to the proxy itself, certificate always verified; the CONNECT and credentials travel inside it.
            var tls = new System.Net.Security.SslStream(stream, leaveInnerStreamOpen: false);
            try { await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions { TargetHost = proxy.Host }, token).ConfigureAwait(false); }
            catch { await tls.DisposeAsync().ConfigureAwait(false); throw; }
            try { return await ConnectHttpTunnelAsync(tls, proxy, host, port, token).ConfigureAwait(false); }
            catch { await tls.DisposeAsync().ConfigureAwait(false); throw; }
        }
        return await ConnectHttpTunnelAsync(stream, proxy, host, port, token).ConfigureAwait(false);
    }

    /// <summary>HTTP CONNECT through the proxy (plain, or inside the TLS stream to an HTTPS proxy).</summary>
    private static async Task<Stream> ConnectHttpTunnelAsync(Stream stream, UpstreamProxy proxy, string host, int port, CancellationToken token)
    {
        if (host.Any(c => c is '\r' or '\n' or ' ')) throw new ProtocolException(400, "Invalid target hostname.");
        var target = (host.Contains(':') ? "[" + host + "]" : host) + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var head = new StringBuilder($"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n");
        if (!string.IsNullOrEmpty(proxy.Username))
            head.Append("Proxy-Authorization: Basic ").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(proxy.Username + ":" + (proxy.Password ?? "")))).Append("\r\n");
        head.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), token).ConfigureAwait(false);
        var reply = await ReadHeaderAsync(stream, token).ConfigureAwait(false);
        var statusLine = reply.Text.Split("\r\n")[0];
        var code = statusLine.Split(' ').Skip(1).FirstOrDefault();
        if (code == "407") throw new ProtocolException(407, "The proxy rejected the username or password (HTTP 407).");
        if (code != "200") throw new ProtocolException(502, $"The proxy refused the connection ({statusLine.Trim()}).");
        if (reply.Remaining.Length > 0) throw new ProtocolException(502, "The proxy sent unexpected data.");
        return stream;
    }

    private static async Task ConnectSocksAsync(Stream stream, string host, int port, CancellationToken token)
    {
        await stream.WriteAsync(new byte[] { 5, 1, 0 }, token).ConfigureAwait(false);
        var reply = new byte[2]; await stream.ReadExactlyAsync(reply, token).ConfigureAwait(false);
        if (reply[0] != 5 || reply[1] != 0) throw new IOException("SOCKS proxy rejected the connection.");
        await ConnectSocksRequestAsync(stream, host, port, token).ConfigureAwait(false);
    }

    private static async Task ConnectSocksRequestAsync(Stream stream, string host, int port, CancellationToken token)
    {
        byte[] connect;
        if (IPAddress.TryParse(host, out var address))
        {
            var bytes = address.GetAddressBytes(); connect = new byte[6 + bytes.Length];
            connect[3] = (byte)(address.AddressFamily == AddressFamily.InterNetwork ? 1 : 4); bytes.CopyTo(connect, 4);
        }
        else
        {
            // Domain names are passed to the VPN's SOCKS server unchanged: no local DNS lookup.
            var hostname = Encoding.ASCII.GetBytes(host);
            if (hostname.Length is < 1 or > 255 || host.Any(character => character > 127)) throw new ProtocolException(400, "Invalid target hostname.");
            connect = new byte[7 + hostname.Length]; connect[3] = 3; connect[4] = (byte)hostname.Length; hostname.CopyTo(connect, 5);
        }
        connect[0] = 5; connect[1] = 1; connect[^2] = (byte)(port >> 8); connect[^1] = (byte)port;
        await stream.WriteAsync(connect, token).ConfigureAwait(false);
        var prefix = new byte[4]; await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        if (prefix[0] != 5 || prefix[1] != 0 || prefix[2] != 0) throw new IOException("SOCKS proxy could not reach the target.");
        int addressLength;
        switch (prefix[3])
        {
            case 1: addressLength = 4; break;
            case 4: addressLength = 16; break;
            case 3:
                var length = new byte[1]; await stream.ReadExactlyAsync(length, token).ConfigureAwait(false); addressLength = length[0]; break;
            default: throw new IOException("Invalid SOCKS reply.");
        }
        await stream.ReadExactlyAsync(new byte[addressLength + 2], token).ConfigureAwait(false);
    }

    private sealed record HeaderBlock(string Text, byte[] Remaining);
    private static async Task<HeaderBlock> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[MaximumHeaderBytes];
        var used = 0;
        while (used < buffer.Length)
        {
            var previous = used;
            var received = await stream.ReadAsync(buffer.AsMemory(used, Math.Min(8192, buffer.Length - used)), token).ConfigureAwait(false);
            if (received == 0) throw new IOException("Client closed before sending its headers.");
            used += received;
            for (var index = Math.Max(0, previous - 3); index <= used - 4; index++)
            {
                if (buffer[index] != 13 || buffer[index + 1] != 10 || buffer[index + 2] != 13 || buffer[index + 3] != 10) continue;
                return new(Encoding.Latin1.GetString(buffer, 0, index), buffer.AsSpan(index + 4, used - index - 4).ToArray());
            }
        }
        throw new ProtocolException(431, "Request headers exceed the supported size.");
    }

    private sealed record Request(string Host, int Port, bool IsConnect, string ForwardHeader, long ContentLength, bool IsChunked, bool IsUpgrade, bool ExpectsContinue);
    private static Request ParseRequest(string text)
    {
        if (text.Contains('\0')) throw new ProtocolException(400, "Invalid request header.");
        var lines = text.Split("\r\n", StringSplitOptions.None);
        var start = lines[0].Split(' ');
        if (start.Length != 3 || !IsToken(start[0]) || start[0].Length > 32 || start[2] is not ("HTTP/1.1" or "HTTP/1.0"))
            throw new ProtocolException(400, "Invalid proxy request.");
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || !IsToken(line[..colon]) || line.Any(character => character == '\r' || character == '\n' || character < 32 && character != '\t'))
                throw new ProtocolException(400, "Invalid request header.");
            headers.Add(new(line[..colon], line[(colon + 1)..].Trim()));
        }
        List<string> Values(string name) => headers.Where(header => header.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(header => header.Value).ToList();
        var lengths = Values("Content-Length"); var encodings = Values("Transfer-Encoding");
        var expectations = Values("Expect");
        if (expectations.Count > 1 || expectations.Count == 1 && !expectations[0].Equals("100-continue", StringComparison.OrdinalIgnoreCase))
            throw new ProtocolException(400, "Unsupported request expectation.");
        long contentLength = 0;
        if (lengths.Count > 1 || encodings.Count > 1 || lengths.Count > 0 && encodings.Count > 0
            || lengths.Count == 1 && (!long.TryParse(lengths[0], NumberStyles.None, CultureInfo.InvariantCulture, out contentLength) || contentLength < 0)
            || encodings.Count == 1 && !encodings[0].Equals("chunked", StringComparison.OrdinalIgnoreCase) || Values("Host").Count > 1)
            throw new ProtocolException(400, "Ambiguous request framing.");
        if (start[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            var target = ParseAuthority(start[1]);
            if (contentLength != 0 || encodings.Count != 0) throw new ProtocolException(400, "CONNECT requests cannot have an HTTP body.");
            return new(target.Host, target.Port, true, "", 0, false, false, false);
        }
        if (!Uri.TryCreate(start[1], UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host.Length == 0
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Port is < 1 or > 65535)
            throw new ProtocolException(400, "An absolute HTTP target or CONNECT is required.");
        var host = uri.IdnHost.Trim('[', ']');
        var isUpgrade = Values("Upgrade").Any(value => value.Equals("websocket", StringComparison.OrdinalIgnoreCase))
            && Values("Connection").Any(value => value.Split(',').Any(part => part.Trim().Equals("upgrade", StringComparison.OrdinalIgnoreCase)));
        if (isUpgrade && (contentLength != 0 || encodings.Count != 0)) throw new ProtocolException(400, "WebSocket upgrades cannot have an HTTP body.");
        var forward = new StringBuilder().Append(start[0]).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(start[2]).Append("\r\n");
        var hostHeader = host.Contains(':') ? $"[{host}]" : host;
        if (uri.Port != 80) hostHeader += ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
        forward.Append("Host: ").Append(hostHeader).Append("\r\n");
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Host", "Proxy-Authorization", "Proxy-Connection", "Connection", "Keep-Alive", "Expect" };
        // Remove hop-by-hop fields explicitly nominated by the caller, but not Upgrade for ws.
        foreach (var connection in Values("Connection"))
            foreach (var name in connection.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (!isUpgrade || !name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) excluded.Add(name);
        // Connection tokens must not remove the body framing we already validated.
        if (excluded.Contains("Content-Length") || excluded.Contains("Transfer-Encoding")) throw new ProtocolException(400, "Invalid connection framing.");
        foreach (var header in headers)
            if (!excluded.Contains(header.Key)) forward.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        forward.Append(isUpgrade ? "Connection: Upgrade\r\n\r\n" : "Connection: close\r\n\r\n");
        return new(host, uri.Port, false, forward.ToString(), contentLength, encodings.Count != 0, isUpgrade, expectations.Count != 0);
    }

    private static (string Host, int Port) ParseAuthority(string authority)
    {
        if (authority.Any(character => char.IsWhiteSpace(character) || character is '/' or '\\' or '@' or '?' or '#'))
            throw new ProtocolException(400, "Invalid CONNECT target.");
        string host, portText;
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            if (close < 2 || close + 1 >= authority.Length || authority[close + 1] != ':') throw new ProtocolException(400, "Invalid CONNECT target.");
            host = authority[1..close]; portText = authority[(close + 2)..];
        }
        else
        {
            var separator = authority.LastIndexOf(':');
            if (separator <= 0 || separator != authority.IndexOf(':')) throw new ProtocolException(400, "Invalid CONNECT target.");
            host = authority[..separator]; portText = authority[(separator + 1)..];
        }
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            throw new ProtocolException(400, "Invalid CONNECT target.");
        if (!IPAddress.TryParse(host, out _)) host = new IdnMapping().GetAscii(host);
        return (host, port);
    }

    private static bool IsToken(string value) => value.Length != 0 && value.All(character => char.IsAsciiLetterOrDigit(character) || "!#$%&'*+-.^_`|~".Contains(character));

    private sealed class BufferedInput(Stream stream, byte[] initial)
    {
        private int _position;
        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token)
        {
            if (_position < initial.Length)
            {
                var count = Math.Min(buffer.Length, initial.Length - _position);
                initial.AsMemory(_position, count).CopyTo(buffer); _position += count; return count;
            }
            return await stream.ReadAsync(buffer, token).ConfigureAwait(false);
        }
        public async Task<string> ReadLineAsync(int limit, CancellationToken token)
        {
            var line = new List<byte>(); var single = new byte[1];
            while (line.Count < limit)
            {
                if (await ReadAsync(single, token).ConfigureAwait(false) == 0) throw new IOException("Incomplete request body.");
                line.Add(single[0]);
                if (line.Count >= 2 && line[^2] == 13 && line[^1] == 10) return Encoding.Latin1.GetString(line.ToArray(), 0, line.Count - 2);
            }
            throw new ProtocolException(400, "Request body framing exceeds the supported size.");
        }
    }
    private static async Task CopyExactBodyAsync(BufferedInput input, Stream output, long count, CancellationToken token)
    {
        var buffer = new byte[16384];
        while (count > 0)
        {
            var received = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), token).ConfigureAwait(false);
            if (received == 0) throw new IOException("Incomplete request body.");
            await output.WriteAsync(buffer.AsMemory(0, received), token).ConfigureAwait(false); count -= received;
        }
    }
    private static async Task CopyChunkedBodyAsync(BufferedInput input, Stream output, CancellationToken token)
    {
        while (true)
        {
            var line = await input.ReadLineAsync(8192, token).ConfigureAwait(false);
            var length = line.Split(';', 2)[0];
            if (!long.TryParse(length, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var count) || count < 0 || line.Any(character => character < 32 || character > 126))
                throw new ProtocolException(400, "Invalid chunk size.");
            await output.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), token).ConfigureAwait(false);
            if (count == 0)
            {
                var trailerBytes = 0;
                while (true)
                {
                    var trailer = await input.ReadLineAsync(8192, token).ConfigureAwait(false);
                    trailerBytes += trailer.Length + 2;
                    if (trailerBytes > MaximumHeaderBytes) throw new ProtocolException(400, "Request trailers are too large.");
                    if (trailer.Length != 0)
                    {
                        var colon = trailer.IndexOf(':');
                        if (colon <= 0 || !IsToken(trailer[..colon]) || trailer.Any(character => character < 32 && character != '\t')
                            || new[] { "Host", "Content-Length", "Transfer-Encoding", "Connection", "Proxy-Authorization" }.Contains(trailer[..colon], StringComparer.OrdinalIgnoreCase))
                            throw new ProtocolException(400, "Invalid request trailer.");
                    }
                    await output.WriteAsync(Encoding.Latin1.GetBytes(trailer + "\r\n"), token).ConfigureAwait(false);
                    if (trailer.Length == 0) return;
                }
            }
            await CopyExactBodyAsync(input, output, count, token).ConfigureAwait(false);
            if ((await input.ReadLineAsync(2, token).ConfigureAwait(false)).Length != 0) throw new ProtocolException(400, "Invalid chunk terminator.");
            await output.WriteAsync("\r\n"u8.ToArray(), token).ConfigureAwait(false);
        }
    }

    private static async Task WriteErrorAsync(Stream stream, int status, string message, CancellationToken token)
    {
        var body = Encoding.UTF8.GetBytes(message);
        var reason = status switch { 400 => "Bad Request", 431 => "Request Header Fields Too Large", 503 => "Service Unavailable", _ => "Bad Gateway" };
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nConnection: close\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\n\r\n");
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
    }
    private sealed class ProtocolException(int status, string message) : IOException(message) { public int Status { get; } = status; }

    private sealed class Connection : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellation;
        private readonly CancellationToken _token;
        private readonly CancellationTokenRegistration _close;
        private TcpClient? _upstream;
        private bool _disposed;
        public long Id { get; }
        public TcpClient Client { get; }
        public CancellationToken Token => _token;
        public Connection(long id, TcpClient client, CancellationToken lifetime, CancellationToken route)
        {
            Id = id; Client = client; Client.NoDelay = true;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, route);
            _token = _cancellation.Token;
            _close = _token.Register(CloseSockets);
        }
        public void SetUpstream(TcpClient client)
        {
            lock (_gate)
            {
                if (_disposed || _cancellation.IsCancellationRequested) { client.Dispose(); throw new OperationCanceledException(Token); }
                _upstream = client;
            }
        }
        private void CloseSockets()
        {
            lock (_gate) { Client.Dispose(); _upstream?.Dispose(); }
        }
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                Client.Dispose(); _upstream?.Dispose();
            }
            _close.Dispose(); _cancellation.Dispose();
        }
    }
    public void Dispose()
    {
        Connection[] active;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true; _mode = BrowserProxyMode.Blocked;
            _listener?.Stop(); active = _connections.Values.ToArray();
        }
        _lifetime.Cancel(); _routeCancellation.Cancel();
        foreach (var connection in active) connection.Dispose();
        _routeCancellation.Dispose(); _lifetime.Dispose();
    }
}
