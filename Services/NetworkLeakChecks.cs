using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Real-VPN leak checks for the background (Patchright) engine, without administrator rights. Uses the worker's own
/// pieces (gateway, VPN session, connect-and-retry, run guard, runner) and only read-only GET requests: the IP-check
/// service the app already uses and a random, nonexistent example.com name. Results are written to a text report.
/// </summary>
public static class NetworkLeakChecks
{
    /// <summary>
    /// A route change during a protected background session (real VPN), applied by an administrator helper on request
    /// (files in <paramref name="helperDir"/>): a blackhole host route for the VPN server only, in the active store, then
    /// removed. Expected: no connection from the browser outside the gateway at any time; the run guard blocks the browser
    /// and stops the run (no direct fallback). Adapter changes are deliberately not performed (see below).
    /// </summary>
    public static async Task<bool> RunNetworkChangesAsync(string file, string helperDir)
    {
        var report = new StringBuilder(); var passed = true;
        void Result(string name, bool ok, string detail) { passed &= ok; report.AppendLine($"{(ok ? "PASS" : "FAIL")} · background (Patchright) · {name} · {detail}"); File.WriteAllText(file, report.ToString()); }
        async Task<bool> Ask(string request, string done, TimeSpan wait)
        {
            File.WriteAllText(Path.Combine(helperDir, request), DateTimeOffset.UtcNow.ToString("O"));
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < wait) { if (File.Exists(Path.Combine(helperDir, done))) return true; await Task.Delay(250); }
            return false;
        }
        var violations = new List<string>();
        using var stop = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { var found = NetworkProbe.NonLoopbackTcp(NetworkProbe.Descendants()); lock (violations) violations.AddRange(found.Where(v => !violations.Contains(v))); } catch { }
                try { await Task.Delay(100, stop.Token); } catch (OperationCanceledException) { }
            }
        });
        var root = Path.Combine(AppContext.BaseDirectory, "network-change-checks", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        BrowserVpnSession? vpn = null; BrowserProxyGateway? gateway = null;
        try
        {
            var profiles = new VpnProfileStore();
            var uk = profiles.LoadAll().Where(VpnConnectionRetry.IsUkProfile).ToArray();
            gateway = new BrowserProxyGateway(); gateway.Start(); vpn = new BrowserVpnSession(gateway);
            var connected = await VpnConnectionRetry.ConnectAsync(vpn, profiles, CancellationToken.None, _ => { }, uk[Random.Shared.Next(uk.Length)], null);
            var endpointHost = connected.Profile.Endpoint.Split(':')[0];
            var endpointIps = IPAddress.TryParse(endpointHost, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(endpointHost);
            report.AppendLine($"  connected {vpn.ProfileName} (server {string.Join(",", endpointIps.Select(i => i.ToString()))}) · verified exit {connected.Verification.PublicIp}");

            using var attempt = new CancellationTokenSource();
            await using var guard = new VpnRunGuard(vpn, gateway, attempt);
            var flow = new Workflow { Name = "Network change check", ExecutionMode = "background", StartUrl = "https://api.ipify.org/",
                Steps = new() { new() { Kind = "wait", Label = "idle", DelayMs = 120000, TimeoutMs = 130000 } } };
            var run = new PlaywrightWorkflowRunner().RunAsync(flow, new() { UseWindowsCursor = false }, new BackgroundBrowserOptions
            { ProfileDirectory = Path.Combine(root, "profile"), ArtifactsDirectory = Path.Combine(root, "run"), ProxyServer = gateway.ProxyUri, Headless = true }, attempt.Token);
            await Task.Delay(6000);

            // Adapter and address changes are NOT made on a real computer: adding an address with New-NetIPAddress switches
            // that adapter's DHCP off (it cut a development PC's Ethernet once). They are tested only in an isolated VM.
            // 2. Route change: the VPN server becomes unreachable (blackhole host route for that server only).
            File.WriteAllText(Path.Combine(helperDir, "route-target.txt"), string.Join(",", endpointIps.Where(i => i.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)));
            var routed = await Ask("route-add.request", "route-add.done", TimeSpan.FromSeconds(60));
            var lostWatch = Stopwatch.StartNew();
            while (!guard.Lost && lostWatch.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(250);
            try { await run.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception) { }
            await Ask("route-del.request", "route-del.done", TimeSpan.FromSeconds(60));
            Result("route change (VPN server unreachable): browser blocked, run stopped, no direct fallback", routed && guard.Lost && gateway.Mode == BrowserProxyMode.Blocked && attempt.IsCancellationRequested,
                $"route added: {routed}; detected after {lostWatch.ElapsedMilliseconds} ms; guard lost: {guard.Lost}; gateway {gateway.Mode}; run stopped: {attempt.IsCancellationRequested}");
        }
        catch (Exception ex) { passed = false; report.AppendLine("FAIL · background (Patchright) · check could not complete · " + ex.Message); }
        finally
        {
            try { File.WriteAllText(Path.Combine(helperDir, "finished.request"), "x"); } catch { }
            stop.Cancel(); await sampler;
            vpn?.Disconnect(blockTraffic: true); vpn?.Dispose(); gateway?.Dispose();
        }
        lock (violations) Result("browser processes never connect anywhere but the local gateway (whole check)", violations.Count == 0,
            violations.Count == 0 ? "every TCP connection sampled (every 100 ms) went to 127.0.0.1" : string.Join("; ", violations));
        await File.WriteAllTextAsync(file, (passed ? "passed" : "FAILED") + Environment.NewLine + report);
        return passed;
    }

    public static async Task<bool> RunBackgroundAsync(string file)
    {
        var report = new StringBuilder();
        var passed = true;
        void Line(string text) => report.AppendLine(text);
        void Result(string name, bool ok, string detail) { passed &= ok; Line($"{(ok ? "PASS" : "FAIL")} · background (Patchright) · {name} · {detail}"); }
        void NotTested(string name, string detail) => Line($"NOT TESTED · background (Patchright) · {name} · {detail}");
        var root = Path.Combine(AppContext.BaseDirectory, "network-leak-checks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var violations = new List<string>();
        using var stopSampling = new CancellationTokenSource();
        var snapshots = NetworkProbe.LogProcessesAsync(Path.Combine(AppContext.BaseDirectory, "processes-background.jsonl"), stopSampling.Token);
        // Sample every connection owned by this process's descendants (the browser processes and the VPN helper).
        var sampler = Task.Run(async () =>
        {
            while (!stopSampling.IsCancellationRequested)
            {
                try
                {
                    var found = NetworkProbe.NonLoopbackTcp(NetworkProbe.Descendants());
                    List<string> fresh; lock (violations) { fresh = found.Where(v => !violations.Contains(v)).ToList(); violations.AddRange(fresh); }
                    foreach (var v in fresh)
                        if (int.TryParse(System.Text.RegularExpressions.Regex.Match(v, @"\((\d+)\)").Groups[1].Value, out var pid))
                            lock (violations) violations.Add("   command line of " + pid + ": " + NetworkProbe.CommandLine(pid));
                }
                catch { }
                try { await Task.Delay(100, stopSampling.Token); } catch (OperationCanceledException) { }
            }
        });
        try
        {
            var profiles = new VpnProfileStore();
            var uk = profiles.LoadAll().Where(VpnConnectionRetry.IsUkProfile).ToArray();
            if (uk.Length == 0) throw new InvalidOperationException("No UK VPN profile is imported.");
            // Control: a real name not yet cached is looked up directly; it must then appear in the cache.
            var control = NetworkProbe.Uncached(NetworkProbe.DnsProbeNames);
            if (control != null) { try { await Dns.GetHostAddressesAsync(control); } catch (Exception) { } }
            var controlSeen = control != null && NetworkProbe.DnsCacheContains(control);
            if (controlSeen) Result("DNS method control", true, $"a direct lookup of {control} appeared in the Windows DNS cache, so local lookups are visible");
            else NotTested("DNS method control", "a direct lookup by this computer does not appear in the Windows DNS cache here (reading it needs administrator rights on this system), so local DNS lookups cannot be observed");

            async Task<(BrowserProxyGateway Gateway, BrowserVpnSession Vpn, VpnVerificationResult Verified)> ConnectAsync(VpnProfile profile)
            {
                var gateway = new BrowserProxyGateway(); gateway.Start();
                var vpn = new BrowserVpnSession(gateway);
                var connected = await VpnConnectionRetry.ConnectAsync(vpn, profiles, CancellationToken.None, message => Line("  log: " + message), profile, null);
                return (gateway, vpn, connected.Verification);
            }
            async Task<string> ExitIpAsync(BrowserProxyGateway gateway, string key, string? leakName = null)
            {
                IReadOnlyDictionary<string, string>? values = null;
                var steps = new List<WorkflowStep> { new() { Kind = "extract", Label = "IP", Selector = "body", Value = "ip", TimeoutMs = 15000, DelayMs = 0 } };
                // Idle with the browser open (background services get their chance to connect).
                if (key == "exit") steps.Add(new() { Kind = "wait", Label = "idle", DelayMs = 15000, TimeoutMs = 20000 });
                if (leakName != null) steps = [new() { Kind = "navigate", Label = "Probe site", Url = "https://" + leakName + "/", TimeoutMs = 20000, DelayMs = 0 }];
                var flow = new Workflow { Name = "Leak check", ExecutionMode = "background", StartUrl = "https://api.ipify.org/", Steps = new(steps) };
                try
                {
                    await new PlaywrightWorkflowRunner().RunAsync(flow, new() { UseWindowsCursor = false }, new BackgroundBrowserOptions
                    {
                        ProfileDirectory = Path.Combine(root, "profiles", key), ArtifactsDirectory = Path.Combine(root, "runs", key),
                        ProxyServer = gateway.ProxyUri, Headless = true, CompletedVariables = v => values = v
                    }, CancellationToken.None);
                }
                catch (Exception) when (leakName != null) { /* the random name does not exist: the navigation must fail remotely */ }
                return values?.GetValueOrDefault("ip")?.Trim() ?? "";
            }

            // 1. Browser exit address and DNS, through the verified tunnel.
            var first = await ConnectAsync(uk[Random.Shared.Next(uk.Length)]);
            try
            {
                Line($"  connected {first.Vpn.ProfileName} · verified exit {first.Verified.PublicIp}");
                var ip = await ExitIpAsync(first.Gateway, "exit");
                Result("browser exit address is the VPN", ip == first.Verified.PublicIp, $"page saw {ip}, NordVPN verified {first.Verified.PublicIp}");
                // For a packet capture: a unique name looked up directly by this computer (control) and one visited
                // only through the browser. On the wire, the first must appear and the second must not.
                var directName = "aw-direct-" + Guid.NewGuid().ToString("N")[..12] + ".example.com";
                var tunnelName = "aw-tunnel-" + Guid.NewGuid().ToString("N")[..12] + ".example.com";
                try { await Dns.GetHostAddressesAsync(directName); } catch (Exception) { }
                await ExitIpAsync(first.Gateway, "dns-probe", tunnelName);
                Line($"  DNS probe names (background): direct lookup {directName}; visited through the VPN {tunnelName}");
                // A real site not yet in the cache is visited through the tunnel; it must not appear in the cache.
                var leak = NetworkProbe.Uncached(NetworkProbe.DnsProbeNames.Where(n => n != control));
                if (leak == null || !controlSeen) NotTested("no local DNS lookup for a visited site", "needs a working DNS observation method (see the control)");
                else
                {
                    await ExitIpAsync(first.Gateway, "dns", leak);
                    var leaked = NetworkProbe.DnsCacheContains(leak);
                    Result("no local DNS lookup for a visited site", !leaked, leaked ? $"{leak} appeared in the Windows DNS cache after the visit: resolved locally" : $"{leak} was visited but never reached the Windows DNS client");
                }
                var udp = NetworkProbe.UdpSockets(); var mine = NetworkProbe.Descendants().ToDictionary(p => p.Id, p => p.Name);
                Line("  UDP sockets of AutoWeaver's child processes: " + string.Join(", ", udp.Where(u => mine.ContainsKey(u.Pid)).Select(u => $"{mine[u.Pid]} {u.Local}").Distinct().DefaultIfEmpty("none")));

                // 2. Kill switch: the tunnel dies during a run.
                using var attempt = new CancellationTokenSource();
                await using (var guard = new VpnRunGuard(first.Vpn, first.Gateway, attempt))
                {
                    var flow = new Workflow { Name = "Kill switch check", ExecutionMode = "background", StartUrl = "https://api.ipify.org/",
                        Steps = new() { new() { Kind = "wait", Label = "wait", DelayMs = 20000, TimeoutMs = 25000 } } };
                    var run = new PlaywrightWorkflowRunner().RunAsync(flow, new() { UseWindowsCursor = false }, new BackgroundBrowserOptions
                    { ProfileDirectory = Path.Combine(root, "profiles", "kill"), ArtifactsDirectory = Path.Combine(root, "runs", "kill"), ProxyServer = first.Gateway.ProxyUri, Headless = true }, attempt.Token);
                    await Task.Delay(5000);
                    var helper = NetworkProbe.Descendants().FirstOrDefault(p => p.Name.Equals("wireproxy.exe", StringComparison.OrdinalIgnoreCase));
                    if (helper != null) using (var process = Process.GetProcessById(helper.Id)) process.Kill();
                    var stopped = Stopwatch.StartNew();
                    try { await run.WaitAsync(TimeSpan.FromSeconds(30)); } catch (Exception) { }
                    Result("tunnel loss blocks the browser and stops the run", helper != null && guard.Lost && first.Gateway.Mode == BrowserProxyMode.Blocked && attempt.IsCancellationRequested,
                        $"helper killed: {helper != null}; guard lost: {guard.Lost}; gateway: {first.Gateway.Mode}; run stopped after {stopped.ElapsedMilliseconds} ms");
                }
                await Task.Delay(3000);
                var leftovers = NetworkProbe.Descendants().Where(p => p.Name.StartsWith("msedge", StringComparison.OrdinalIgnoreCase)).ToArray();
                Result("browser processes cleaned up after the stopped run", leftovers.Length == 0, leftovers.Length == 0 ? "none left" : string.Join(", ", leftovers.Select(p => p.Name + " " + p.Id)));
            }
            finally { first.Vpn.Disconnect(blockTraffic: true); first.Vpn.Dispose(); first.Gateway.Dispose(); }

            // 3. Reconnect: a fresh tunnel is verified again before the browser uses it.
            var second = await ConnectAsync(uk[Random.Shared.Next(uk.Length)]);
            try
            {
                var ip = await ExitIpAsync(second.Gateway, "reconnect");
                Result("reconnect verifies the new exit before use", second.Verified.IsNordVerified && ip == second.Verified.PublicIp, $"{second.Vpn.ProfileName}: page saw {ip}, verified {second.Verified.PublicIp}");
            }
            finally { second.Vpn.Disconnect(blockTraffic: true); second.Vpn.Dispose(); second.Gateway.Dispose(); }
        }
        catch (Exception ex) { passed = false; Line("FAIL · background (Patchright) · check could not complete · " + ex.Message); }
        finally { stopSampling.Cancel(); await sampler; await snapshots; }
        lock (violations) Result("browser processes never connect anywhere but the local gateway", violations.Count == 0,
            violations.Count == 0 ? "every TCP connection sampled (every 100 ms) went to 127.0.0.1" : $"{violations.Count} connection(s) elsewhere: " + string.Join("; ", violations));
        await File.WriteAllTextAsync(file, report.ToString());
        return passed;
    }
}
