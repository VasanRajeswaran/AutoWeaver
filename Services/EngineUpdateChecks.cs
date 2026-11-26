using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>
/// End-to-end checks of the engine update pipeline in a temporary engines folder (never the real one):
/// stage 1 runs a real update pass (real feeds, through the VPN, full test gate); stage 2 serves controlled releases
/// from a local feed to prove activation, each rejection path, interrupted-install recovery, rollback, lease protection
/// and that a running worker moves to a newly activated engine only between jobs.
/// </summary>
public static class EngineUpdateChecks
{
    public static async Task<bool> RunAsync(string reportFile, bool fullGateForSimulations)
    {
        var report = new StringBuilder(); var ok = true;
        void Result(string name, bool pass, string detail) { ok &= pass; report.AppendLine($"{(pass ? "PASS" : "FAIL")} · {name} · {detail}"); File.WriteAllText(reportFile, report.ToString()); }
        var root = Path.Combine(Path.GetTempPath(), "aw-engines-" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable("AW_ENGINES_DIR", root);
        report.AppendLine("Temporary engines folder: " + root);
        try
        {
            // Stage 1: the real pipeline.
            var timer = Stopwatch.StartNew();
            var real = await EngineUpdater.RunAsync(force: true, CancellationToken.None);
            var m = EngineStore.Load();
            var browser = m.Component(EngineStore.Browser).Active; var webview = m.Component(EngineStore.WebView2).Active;
            Result("Real update pass through the VPN (NuGet, GitHub tag, Edge feed, Chrome for Testing stable channel, WebView2, full gates)",
                browser != null && webview != null && m.Component(EngineStore.Patchright).LatestSeen != null && m.LatestEdgeStable != null,
                $"{real} Latest Patchright on NuGet: {m.Component(EngineStore.Patchright).LatestSeen}; latest Edge Stable: {m.LatestEdgeStable}; latest stable Chrome for Testing: {m.Component(EngineStore.Browser).LatestSeen}; private browser: {browser?.Version ?? "not activated"} [{browser?.Tests}]; warning: {m.Component(EngineStore.Browser).Warning ?? "none"}; studio WebView2: {webview?.Version ?? "not activated"} [{webview?.Tests}] ({timer.Elapsed.TotalMinutes:0.0} min)");
            // The updater's own memory, before any test fixture is loaded (stage 2 holds a 214 MB package in memory by design).
            using (var self = Process.GetCurrentProcess())
                report.AppendLine($"INFO · memory of the real update pass (downloads, verification, installs; gates run in their own processes): peak private {self.PeakPagedMemorySize64 / 1048576} MB, peak working set {self.PeakWorkingSet64 / 1048576} MB");
            if (browser == null) { report.AppendLine(File.Exists(EngineStore.LogPath) ? File.ReadAllText(EngineStore.LogPath) : ""); return false; }

            // Stage 2: controlled releases from a local feed (loopback: no VPN involved, by design of the network rule).
            var bundledPackage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "patchright", EngineUpdater.BundledPatchrightVersion, $"patchright.{EngineUpdater.BundledPatchrightVersion}.nupkg");
            if (!File.Exists(bundledPackage)) { Result("Simulated releases", false, "the bundled Patchright package is not in the NuGet cache on this computer"); return false; }
            var good = File.ReadAllBytes(bundledPackage);
            await using var feed = new LocalFeed();
            foreach (var name in new[] { "AW_UPDATE_NUGET", "AW_UPDATE_GITHUB", "AW_UPDATE_EDGE", "AW_UPDATE_CFT_MIRROR", "AW_UPDATE_CFT" }) Environment.SetEnvironmentVariable(name, feed.Url);
            Environment.SetEnvironmentVariable("AW_UPDATE_CFT_FEED", feed.Url + "/cft.json");
            Environment.SetEnvironmentVariable("AW_UPDATE_WEBVIEW2", feed.Url + "/webview2");
            feed.WebView2Version = EngineStore.Load().Component(EngineStore.WebView2).Active?.Version ?? "1.0.0.0";
            if (!fullGateForSimulations) TestGate.Override = QuickGateAsync;

            async Task<string> Offer(string version, byte[] package, string? publishedHash = null, bool tagged = true)
            {
                feed.Offer(version, package, publishedHash, tagged);
                return await EngineUpdater.RunAsync(force: false, CancellationToken.None);
            }
            string Active() => EngineStore.Load().Component(EngineStore.Patchright).Active?.Version ?? "bundled";
            string LastReason(string version) => EngineStore.Load().History.LastOrDefault(h => h.Version == version)?.Reason ?? "";

            var s1 = await Offer("1.64.2", good);
            Result("New release detected, verified, tested and activated", Active() == "1.64.2", s1 + " Gate: " + EngineStore.Load().Component(EngineStore.Patchright).Active?.Tests);
            var s2 = await Offer("1.64.3", good, publishedHash: Convert.ToBase64String(SHA512.HashData(Encoding.UTF8.GetBytes("tampered"))));
            Result("Package that does not match NuGet's hash is rejected; active version kept", Active() == "1.64.2" && LastReason("1.64.3").Contains("SHA-512"), s2);
            var s3 = await Offer("1.64.4", good, tagged: false);
            Result("Release without a matching upstream tag is rejected", Active() == "1.64.2" && LastReason("1.64.4").Contains("upstream tag"), s3);
            var s4 = await Offer("1.64.5", Corrupt(good));
            Result("Engine that fails the test gate is rejected with the reason; active version kept", Active() == "1.64.2" && LastReason("1.64.5").StartsWith("Compatibility tests failed"), s4 + " Reason: " + LastReason("1.64.5"));

            // Interrupted install: a staging folder left behind is cleared by the next pass.
            var leftover = Path.Combine(root, EngineStore.Patchright, ".staging-9.9.9-interrupted"); Directory.CreateDirectory(leftover);
            Directory.SetLastWriteTimeUtc(leftover, DateTime.UtcNow.AddDays(-1));
            var s6 = await Offer("1.64.6", good);
            Result("Interrupted installation is cleaned up; next release activates; previous kept", !Directory.Exists(leftover) && Active() == "1.64.6" && EngineStore.Load().Component(EngineStore.Patchright).Previous?.Version == "1.64.2", s6);
            Result("Rollback restores the previous verified version", EngineStore.Rollback(EngineStore.Patchright, "check") && Active() == "1.64.2", "active now " + Active());

            // A version in use by a running process is never deleted.
            var orphan = Path.Combine(root, EngineStore.Patchright, "0.0.1"); Directory.CreateDirectory(orphan); File.WriteAllText(Path.Combine(orphan, "Microsoft.Playwright.dll"), "x");
            File.WriteAllText(Path.Combine(root, "leases", Environment.ProcessId + ".txt"), orphan);
            EngineStore.Collect(EngineStore.Load()); var kept = Directory.Exists(orphan);
            File.Delete(Path.Combine(root, "leases", Environment.ProcessId + ".txt"));
            EngineStore.Collect(EngineStore.Load());
            Result("A version in use is kept; unused ones are removed", kept && !Directory.Exists(orphan), $"kept while leased: {kept}; removed after: {!Directory.Exists(orphan)}");

            // A worker picks up the activated engine, only while idle, in a fresh process.
            var queue = Path.Combine(root, "queue");
            var worker = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--background-worker", "--background-worker-root", queue } })!;
            string Seen() { try { return File.ReadAllText(Path.Combine(root, "worker-engine.txt")); } catch { return ""; } }
            var wait = Stopwatch.StartNew(); while (!Seen().Contains("pid " + worker.Id) && wait.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(250);
            var before = Seen();
            EngineStore.Rollback(EngineStore.Patchright, "check: activate another version under a running worker");   // active becomes 1.64.6
            var newPath = EngineStore.Load().Component(EngineStore.Patchright).Active!.Path;
            wait.Restart(); while (!(Seen().Contains(newPath) && !Seen().Contains("pid " + worker.Id)) && wait.Elapsed < TimeSpan.FromSeconds(90)) await Task.Delay(500);
            var after = Seen();
            Result("Running (idle) worker restarts onto the newly activated engine", before.Contains("pid " + worker.Id) && after.Contains(newPath) && !after.Contains("pid " + worker.Id),
                $"before: {before.Trim()} | after: {after.Trim()}");
            foreach (var pid in new[] { worker.Id }.Concat(System.Text.RegularExpressions.Regex.Matches(after, @"pid (\d+)").Select(x => int.Parse(x.Groups[1].Value))))
                try { using var p = Process.GetProcessById(pid); p.Kill(); } catch { }
        }
        catch (Exception ex) { Result("Engine update checks", false, ex.ToString()); }
        finally
        {
            // Never leave test workers behind, even after a failure.
            foreach (var child in NetworkProbe.Descendants().Where(c => c.Name.Equals("AutoWeaver.exe", StringComparison.OrdinalIgnoreCase)))
                try { using var p = Process.GetProcessById(child.Id); p.Kill(); } catch { }
            TestGate.Override = null;
            foreach (var name in new[] { "AW_UPDATE_NUGET", "AW_UPDATE_GITHUB", "AW_UPDATE_EDGE", "AW_UPDATE_CFT_MIRROR", "AW_UPDATE_CFT", "AW_UPDATE_CFT_FEED", "AW_UPDATE_WEBVIEW2" }) Environment.SetEnvironmentVariable(name, null);
            report.AppendLine("--- update log ---"); try { report.Append(File.ReadAllText(EngineStore.LogPath)); } catch { }
            File.WriteAllText(reportFile, (ok ? "passed" : "FAILED") + Environment.NewLine + report);
        }
        return ok;
    }

    /// <summary>For simulated releases: the gate's first check only (browser start, targets, input), plus proof the staged engine was loaded.</summary>
    private static async Task<TestGate.Result> QuickGateAsync(string? patchright, string? browser, CancellationToken ct)
    {
        var reportPath = Path.Combine(EngineStore.Root, "gate-quick.txt"); File.Delete(reportPath);
        var start = new ProcessStartInfo(Environment.ProcessPath!, "--background-engine-check") { UseShellExecute = false, CreateNoWindow = true };
        start.Environment["AW_ENGINE_PATCHRIGHT"] = patchright ?? ""; start.Environment["AW_ENGINE_BROWSER"] = browser ?? "";
        start.Environment["AW_ENGINE_REPORT"] = reportPath; start.Environment["AW_CHECK_FILTER"] = "Semantic fallback";
        using var process = Process.Start(start)!;
        await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromMinutes(5), ct);
        var loaded = File.Exists(reportPath) ? File.ReadAllText(reportPath) : "";
        var used = patchright == null || loaded.Contains(patchright, StringComparison.OrdinalIgnoreCase);
        return new(process.ExitCode == 0 && used, process.ExitCode != 0 ? "engine check failed (quick gate)" : !used ? "did not load the staged engine (quick gate)" : "engine check passed with the staged engine (quick gate)");
    }

    /// <summary>A package whose managed library is not a valid assembly: it cannot be loaded, so the gate must reject it.</summary>
    private static byte[] Corrupt(byte[] package)
    {
        using var output = new MemoryStream();
        using (var source = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read))
        using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var entry in source.Entries)
            {
                var copy = target.CreateEntry(entry.FullName);
                using var to = copy.Open();
                if (entry.FullName.EndsWith("Microsoft.Playwright.dll", StringComparison.Ordinal)) to.Write(Encoding.UTF8.GetBytes("not an assembly"));
                else using (var from = entry.Open()) from.CopyTo(to);
            }
        return output.ToArray();
    }

    private sealed class LocalFeed : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, (byte[] Package, string Hash, bool Tagged)> _versions = new();
        private readonly Task _loop;
        public string Url { get; }
        /// <summary>The version the local WebView2 page lists (the active one: nothing to install).</summary>
        public string WebView2Version { get; set; } = "1.0.0.0";
        public LocalFeed()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            Url = $"http://127.0.0.1:{port}"; _listener.Prefixes.Add(Url + "/"); _listener.Start(); _loop = LoopAsync();
        }
        public void Offer(string version, byte[] package, string? hash, bool tagged) { lock (_versions) _versions[version] = (package, hash ?? Convert.ToBase64String(SHA512.HashData(package)), tagged); }
        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); } catch { return; }
                var path = context.Request.Url!.AbsolutePath; byte[] body; var status = 200;
                lock (_versions)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(path, @"([0-9]+\.[0-9]+\.[0-9]+)");
                    var v = m.Success && _versions.TryGetValue(m.Groups[1].Value, out var entry) ? entry : default;
                    if (path.EndsWith("/patchright/index.json")) body = JsonSerializer.SerializeToUtf8Bytes(new { versions = new[] { EngineUpdater.BundledPatchrightVersion }.Concat(_versions.Keys).Append("9.0.0-beta") });
                    else if (path.Contains("/registration5-semver1/") && v.Package != null) body = JsonSerializer.SerializeToUtf8Bytes(new { catalogEntry = $"{Url}/catalog/{m.Groups[1].Value}.json" });
                    else if (path.StartsWith("/catalog/") && v.Package != null) body = JsonSerializer.SerializeToUtf8Bytes(new { packageHash = v.Hash, packageHashAlgorithm = "SHA512" });
                    else if (path.EndsWith(".nupkg") && v.Package != null) body = v.Package;
                    else if (path.Contains("/git/ref/tags/") && v.Package != null && v.Tagged) body = JsonSerializer.SerializeToUtf8Bytes(new { @object = new { sha = "0123456789abcdef0123456789abcdef01234567" } });
                    else if (path == "/webview2") body = Encoding.UTF8.GetBytes($"\"x64\",\"{Url}/files/Microsoft.WebView2.FixedVersionRuntime.{WebView2Version}.x64.cab\"");
                    else if (path == "/cft.json") body = JsonSerializer.SerializeToUtf8Bytes(new { channels = new { Stable = new { version = "0.0.0.1", downloads = new { chrome = new[] { new { platform = "win64", url = Url + "/old.zip" } } } } } });
                    else if (path == "/api/products") body = JsonSerializer.SerializeToUtf8Bytes(new[] { new { Product = "Stable", Releases = new[] { new { Platform = "Windows", Architecture = "x64", ProductVersion = "157.0.4341.60" } } } });
                    else { status = 404; body = Encoding.UTF8.GetBytes("not found"); }
                }
                try { context.Response.StatusCode = status; await context.Response.OutputStream.WriteAsync(body); context.Response.Close(); } catch { }
            }
        }
        public async ValueTask DisposeAsync() { _listener.Stop(); _listener.Close(); try { await _loop; } catch { } }
    }
}
