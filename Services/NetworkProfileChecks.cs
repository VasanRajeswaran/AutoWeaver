using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using AutoWeaver.Models;
using static AutoWeaver.Services.MonitoringChecks;

namespace AutoWeaver.Services;

/// <summary>
/// Checks for connection profiles and the gateway's proxy bridge, with loopback-only test proxies (HTTP with Basic
/// sign-in, SOCKS5 with username/password, one that never answers) and a test site reachable only through them under the
/// name aw-target.invalid (which no DNS server can resolve: reaching it proves the name was not looked up locally).
/// </summary>
public static class NetworkProfileChecks
{
    public const string TargetName = "aw-target.invalid";

    public static async Task<bool> RunAsync(string report, CancellationToken ct = default)
    {
        var lines = new List<string>(); var ok = true;
        void Result(string engine, string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {engine} · {name} · {detail}"); File.WriteAllLines(report, lines); }
        async Task Check(string engine, string name, Func<Task<(bool, string)>> body)
        {
            try { var (pass, detail) = await body(); Result(engine, name, pass, detail); }
            catch (Exception ex) { Result(engine, name, false, ex.GetType().Name + ": " + ex.Message); }
        }
        const string Gateway = "Gateway (shared by both engines)";
        await using var site = new TestSite();
        var sitePort = new Uri(site.Url).Port;
        using var http = new TestProxy("http", "alice", "s3cret-pass", sitePort);
        using var socks = new TestProxy("socks5", "bob", "another-pass", sitePort);
        using var silent = new TestProxy("silent", null, null, sitePort);
        var target = $"http://{TargetName}:{sitePort}/";

        async Task<(int Status, string Body)> Fetch(BrowserProxyGateway gateway, string path)
        {
            using var client = new HttpClient(ApiValueProvider.CreateProxyHandler(new Uri(gateway.ProxyUri)), true) { Timeout = TimeSpan.FromSeconds(25) };
            using var response = await client.GetAsync(target + path, ct);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }

        foreach (var proxy in new[] { http, socks })
        {
            var label = proxy.Type.ToUpperInvariant();
            await Check(Gateway, $"{label} proxy with the right sign-in: page loads; the site name reaches the proxy unresolved", async () =>
            {
                using var gateway = new BrowserProxyGateway(); gateway.Start();
                gateway.UseUpstream(new(proxy.Type, "127.0.0.1", proxy.Port, proxy.User, proxy.Password));
                var (status, body) = await Fetch(gateway, "price");
                return (status == 200 && body.Contains("Widget") && proxy.Targets.Contains(TargetName), $"HTTP {status}; the proxy was asked for {string.Join(", ", proxy.Targets.Distinct())}");
            });
            await Check(Gateway, $"{label} proxy with a wrong password: refused, the site is not reached, nothing goes direct", async () =>
            {
                using var gateway = new BrowserProxyGateway(); gateway.Start();
                var before = site.Requests.Count;
                gateway.UseUpstream(new(proxy.Type, "127.0.0.1", proxy.Port, proxy.User, "wrong"));
                var (status, body) = await Fetch(gateway, "price");
                return (status == 407 && site.Requests.Count == before, $"HTTP {status} ({body.Trim()}); site requests unchanged: {site.Requests.Count == before}");
            });
        }
        await Check(Gateway, "A proxy that never answers: the request fails after the time limit (no direct fallback)", async () =>
        {
            using var gateway = new BrowserProxyGateway(); gateway.Start();
            var before = site.Requests.Count;
            gateway.UseUpstream(new("http", "127.0.0.1", silent.Port, null, null));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var (status, _) = await Fetch(gateway, "price");
            return (status is 502 or 504 && site.Requests.Count == before && watch.Elapsed < TimeSpan.FromSeconds(20), $"HTTP {status} after {watch.Elapsed.TotalSeconds:0.0} s; site not reached");
        });
        await Check(Gateway, "Proxy disconnected during a session: later requests fail; nothing goes direct", async () =>
        {
            using var proxy = new TestProxy("socks5", "carol", "pw", sitePort);
            using var gateway = new BrowserProxyGateway(); gateway.Start();
            gateway.UseUpstream(new("socks5", "127.0.0.1", proxy.Port, "carol", "pw"));
            var first = await Fetch(gateway, "price");
            proxy.Dispose();
            var before = site.Requests.Count;
            var after = await Fetch(gateway, "price");
            return (first.Status == 200 && after.Status == 502 && site.Requests.Count == before, $"before {first.Status}, after the proxy stopped {after.Status}; site not reached afterwards");
        });
        await Check(Gateway, "Two connections at once: each proxy carries only its own gateway's traffic", async () =>
        {
            using var a = new TestProxy("http", "u1", "p1", sitePort); using var b = new TestProxy("socks5", "u2", "p2", sitePort);
            using var ga = new BrowserProxyGateway(); ga.Start(); ga.UseUpstream(new("http", "127.0.0.1", a.Port, "u1", "p1"));
            using var gb = new BrowserProxyGateway(); gb.Start(); gb.UseUpstream(new("socks5", "127.0.0.1", b.Port, "u2", "p2"));
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Fetch(ga, "price")).Concat(Enumerable.Range(0, 3).Select(_ => Fetch(gb, "price"))));
            return (a.Connections == 5 && b.Connections == 3, $"HTTP proxy {a.Connections} connection(s), SOCKS5 proxy {b.Connections}");
        });

        // ---------------------------------------------------------------- profiles and policy
        var folder = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "network-profiles-check");
        var store = new NetworkProfileStore(folder);
        var profile = new NetworkProfile { Name = "Test SOCKS5", Type = "socks5", Host = "127.0.0.1", Port = socks.Port, Username = "bob" };
        await Check("Profiles", "Saved profiles keep the password only in the protected (DPAPI) store", () =>
        {
            store.SetPassword(profile, "another-pass");
            store.Save(new NetworkSettings { Profiles = { profile } });
            var file = File.ReadAllText(store.FilePath);
            return Task.FromResult((!file.Contains("another-pass") && store.Password(profile) == "another-pass", $"profile file contains the password: {file.Contains("another-pass")}; protected store returns it: {store.Password(profile) == "another-pass"}"));
        });
        await Check("Profiles", "Applying a proxy profile verifies the route first (exit address seen through the proxy)", async () =>
        {
            Environment.SetEnvironmentVariable("AW_TEST_IPCHECK_URL", target + "ip");
            using var gateway = new BrowserProxyGateway(); gateway.Start(); using var vpn = new BrowserVpnSession(gateway);
            var route = await NetworkRoutes.ApplyAsync(profile, store.Load(), store, gateway, vpn, new VpnProfileStore(Path.Combine(folder, "vpn")), _ => { }, ct);
            return (route.PublicIp == "203.0.113.7" && !route.UsesVpnTunnel && route.Description.Contains("not a VPN"), route.Description);
        });
        await Check("Profiles", "A proxy that fails verification leaves the gateway blocked (no direct fallback)", async () =>
        {
            var bad = new NetworkProfile { Name = "Bad", Type = "http", Host = "127.0.0.1", Port = http.Port, Username = "alice" };
            store.SetPassword(bad, "wrong");
            using var gateway = new BrowserProxyGateway(); gateway.Start(); using var vpn = new BrowserVpnSession(gateway);
            try { await NetworkRoutes.ApplyAsync(bad, new NetworkSettings { Profiles = { bad } }, store, gateway, vpn, new VpnProfileStore(Path.Combine(folder, "vpn")), _ => { }, ct); return (false, "verification passed with a wrong password"); }
            catch (InvalidOperationException ex) { return (gateway.Mode == BrowserProxyMode.Blocked && ex.Message.Contains("normal connection was not used"), ex.Message); }
        });
        await Check("Profiles", "Direct Internet needs explicit consent; proxies and Direct are refused while firewall enforcement is required", () =>
        {
            var direct = new NetworkProfile { Name = "Direct", Type = "direct" };
            string Refusal(Action a) { try { a(); return ""; } catch (InvalidOperationException ex) { return ex.Message; } }
            var noConsent = Refusal(() => NetworkRoutes.RequireAllowed(direct, new NetworkSettings()));
            var previous = FirewallEnforcement.MachinePolicy;
            FirewallEnforcement.MachinePolicy = () => "required";
            string enforced;
            try { enforced = Refusal(() => NetworkRoutes.RequireAllowed(profile, new NetworkSettings())); }
            finally { FirewallEnforcement.MachinePolicy = previous; }
            return Task.FromResult((noConsent.Contains("not allowed yet") && enforced.Contains("kill switch"), $"no consent → {noConsent} | enforcement → {enforced}"));
        });
        await Check("Profiles", "A workflow naming a deleted connection refuses to start", () =>
        {
            try { NetworkRoutes.Resolve(new Workflow { NetworkProfileId = Guid.NewGuid().ToString("N") }, new NetworkSettings()); return Task.FromResult((false, "resolved")); }
            catch (InvalidOperationException ex) { return Task.FromResult((ex.Message.Contains("deleted"), ex.Message)); }
        });

        // ---------------------------------------------------------------- the Background engine through each proxy
        foreach (var proxy in new[] { http, socks })
        {
            await Check(BackgroundEngine, $"Browser through an authenticated {proxy.Type.ToUpperInvariant()} proxy: page, data and WebRTC (no address candidates)", async () =>
            {
                using var gateway = new BrowserProxyGateway(); gateway.Start();
                gateway.UseUpstream(new(proxy.Type, "127.0.0.1", proxy.Port, proxy.User, proxy.Password));
                var flow = Flow(target + "rtc");
                flow.Steps.Add(new WorkflowStep { Kind = "waitText", Label = "Candidates", Selector = "#done", Value = "done", TimeoutMs = 15000, DelayMs = 0 });
                flow.Steps.Add(Extract("#candidates", "rtc"));
                flow.Steps.Add(new WorkflowStep { Kind = "navigate", Label = "Price", Url = target + "price", DelayMs = 0, TimeoutMs = 15000 });
                flow.Steps.Add(Extract("#price", "price"));
                var vars = new Dictionary<string, string>();
                var root = Path.Combine(folder, "runs", proxy.Type);
                await new PlaywrightWorkflowRunner().RunAsync(flow, new() { UseWindowsCursor = false, Speed = 3 }, new()
                { ProfileDirectory = Path.Combine(root, "profile"), ArtifactsDirectory = Path.Combine(root, "run"), ProxyServer = gateway.ProxyUri, Headless = true, CompletedVariables = v => { foreach (var (k, value) in v) vars[k] = value; } }, ct);
                var candidates = vars.GetValueOrDefault("rtc", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
                var exposed = candidates.Where(c => c.Split(' ') is { Length: > 4 } parts && !parts[4].EndsWith(".local", StringComparison.OrdinalIgnoreCase)).ToList();
                return (vars.GetValueOrDefault("price") == site.Price && exposed.Count == 0 && proxy.Targets.Contains(TargetName),
                    $"price {vars.GetValueOrDefault("price")}; WebRTC candidates {candidates.Length}, with an address {exposed.Count}; proxy asked for {TargetName}: {proxy.Targets.Contains(TargetName)}");
            });
        }
        Environment.SetEnvironmentVariable("AW_TEST_IPCHECK_URL", null);
        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count}");
        File.WriteAllLines(report, lines);
        return ok;
    }

    /// <summary>A loopback test proxy: HTTP (CONNECT with Basic sign-in), SOCKS5 (username/password) or one that never answers.</summary>
    internal sealed class TestProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly int _sitePort;
        public string Type { get; }
        public string? User { get; }
        public string? Password { get; }
        public int Port { get; }
        public ConcurrentBag<string> Targets { get; } = new();
        private int _connections;
        public int Connections => _connections;
        public TestProxy(string type, string? user, string? password, int sitePort)
        {
            Type = type; User = user; Password = password; _sitePort = sitePort;
            _listener.Start(); Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }
        private async Task AcceptAsync()
        {
            try { while (!_stop.IsCancellationRequested) { var c = await _listener.AcceptTcpClientAsync(_stop.Token); Interlocked.Increment(ref _connections); _ = ServeAsync(c); } }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }
        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            try
            {
                var stream = client.GetStream();
                if (Type == "silent") { await Task.Delay(Timeout.Infinite, _stop.Token); return; }
                string host; int port;
                if (Type == "socks5")
                {
                    var hello = new byte[2]; await stream.ReadExactlyAsync(hello, _stop.Token);
                    var methods = new byte[hello[1]]; await stream.ReadExactlyAsync(methods, _stop.Token);
                    if (User == null)
                    {
                        // No-auth proxy (a local VPN-style SOCKS endpoint): accept method 0 only.
                        if (!methods.Contains((byte)0)) { await stream.WriteAsync(new byte[] { 5, 0xFF }, _stop.Token); return; }
                        await stream.WriteAsync(new byte[] { 5, 0 }, _stop.Token);
                    }
                    else
                    {
                        if (!methods.Contains((byte)2)) { await stream.WriteAsync(new byte[] { 5, 0xFF }, _stop.Token); return; }
                        await stream.WriteAsync(new byte[] { 5, 2 }, _stop.Token);
                        var head = new byte[2]; await stream.ReadExactlyAsync(head, _stop.Token);
                        var u = new byte[head[1]]; await stream.ReadExactlyAsync(u, _stop.Token);
                        var pl = new byte[1]; await stream.ReadExactlyAsync(pl, _stop.Token);
                        var p = new byte[pl[0]]; await stream.ReadExactlyAsync(p, _stop.Token);
                        var good = Encoding.UTF8.GetString(u) == User && Encoding.UTF8.GetString(p) == Password;
                        await stream.WriteAsync(new byte[] { 1, (byte)(good ? 0 : 1) }, _stop.Token);
                        if (!good) return;
                    }
                    var request = new byte[4]; await stream.ReadExactlyAsync(request, _stop.Token);
                    if (request[3] == 3) { var len = new byte[1]; await stream.ReadExactlyAsync(len, _stop.Token); var name = new byte[len[0]]; await stream.ReadExactlyAsync(name, _stop.Token); host = Encoding.ASCII.GetString(name); }
                    else { var addr = new byte[request[3] == 1 ? 4 : 16]; await stream.ReadExactlyAsync(addr, _stop.Token); host = new IPAddress(addr).ToString(); }
                    var pb = new byte[2]; await stream.ReadExactlyAsync(pb, _stop.Token); port = pb[0] << 8 | pb[1];
                    Targets.Add(host);
                    if (!Allowed(host, port)) { await stream.WriteAsync(new byte[] { 5, 2, 0, 1, 0, 0, 0, 0, 0, 0 }, _stop.Token); return; }
                    await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, _stop.Token);
                }
                else
                {
                    var header = new StringBuilder(); var one = new byte[1];
                    while (!header.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(one, _stop.Token) == 0) return; header.Append((char)one[0]); }
                    var lines = header.ToString().Split("\r\n");
                    var authority = lines[0].Split(' ')[1]; host = authority[..authority.LastIndexOf(':')]; port = int.Parse(authority[(authority.LastIndexOf(':') + 1)..]);
                    Targets.Add(host);
                    var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(User + ":" + Password));
                    if (!lines.Any(l => l.Equals("Proxy-Authorization: " + expected, StringComparison.Ordinal)))
                    { await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), _stop.Token); return; }
                    if (!Allowed(host, port)) { await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), _stop.Token); return; }
                    await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), _stop.Token);
                }
                // Only the test site is reachable, under its test name (or 127.0.0.1): nothing leaves this computer.
                using var upstream = new TcpClient(); await upstream.ConnectAsync(IPAddress.Loopback, _sitePort, _stop.Token);
                var remote = upstream.GetStream();
                await Task.WhenAny(stream.CopyToAsync(remote, _stop.Token), remote.CopyToAsync(stream, _stop.Token));
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
        private bool Allowed(string host, int port) => port == _sitePort && host is TargetName or "127.0.0.1";
        public void Dispose() { _stop.Cancel(); try { _listener.Stop(); } catch { } }
    }
}
