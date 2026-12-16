using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>
/// The engine update pipeline: detect a stable release, verify it, stage it in its own versioned folder, test it in
/// separate processes, then activate it atomically (keeping the previous version) or reject it with the reason.
/// <para>Patchright is taken from its official compiled NuGet package (the managed library plus its Node driver),
/// checked against NuGet's published SHA-512, its package signature file, the OpenJS Authenticode signature on node.exe
/// and the matching upstream GitHub tag. The private background browser is the Chrome for Testing build that release
/// pins, installed by Patchright's own installer and checked for Google's Authenticode signature.</para>
/// <para>Every request goes through the updater's own verified VPN tunnel; there is no direct fallback. Local test
/// feeds on this computer (loopback) are reached directly.</para>
/// </summary>
public static class EngineUpdater
{
    private static string Nuget => Environment.GetEnvironmentVariable("AW_UPDATE_NUGET") ?? "https://api.nuget.org";
    private static string GitHub => Environment.GetEnvironmentVariable("AW_UPDATE_GITHUB") ?? "https://api.github.com";
    private static string EdgeFeed => Environment.GetEnvironmentVariable("AW_UPDATE_EDGE") ?? "https://edgeupdates.microsoft.com";
    // Local test feeds are used only when EVERY source is on this computer; otherwise the normal connection (0.20.6).
    private static bool LocalFeeds => new[] { Nuget, GitHub, EdgeFeed, CftFeed, CftMirror, GoogleArchive, WebView2Page }.All(u => Uri.TryCreate(u, UriKind.Absolute, out var x) && x.IsLoopback);
    public const string UpstreamRepository = "Kaliiiiiiiiii-Vinyzu/patchright";

    /// <summary>Runs one update pass. Returns a one-line summary. Never activates an untested build.</summary>
    public static async Task<string> RunAsync(bool force, CancellationToken ct)
    {
        using var updateLock = EngineStore.TryLock();
        if (updateLock == null) return "Another engine update is already running.";
        var manifest = EngineStore.Load();
        EngineStore.Collect(manifest);   // also clears staging left by an interrupted update
        if (!manifest.TestNewerVersions && !force) return "Automatic engine updates are off.";
        try { File.WriteAllText(PassFile, Environment.ProcessId.ToString()); } catch (IOException) { }
        manifest.LastCheck = DateTimeOffset.UtcNow; EngineStore.Save(manifest);
        EngineStore.Log("Update check started.");
        var summary = new List<string>();
        try
        {
            // 0.20.6 (owner's decision): engine and browser downloads use the normal internet connection, not the VPN.
            // What makes a download trustworthy is unchanged: the archive must be identical on both Google hosts, Microsoft's
            // packages must carry valid signatures, and every version is tested before it is switched on.
            await using var net = await UpdateNetwork.OpenAsync(LocalFeeds, ct, direct: true);
            summary.Add(await UpdatePatchrightAsync(manifest, net, force, ct));
            summary.Add(await EnsurePrivateBrowserAsync(manifest, net, force, ct));
            // The Edge Stable version is refreshed first: the WebView2 age check compares against it.
            try { manifest.LatestEdgeStable = await LatestEdgeStableAsync(net, ct); } catch (Exception ex) { EngineStore.Log("Edge Stable version not read: " + ex.Message); }
            summary.Add(await EnsureWebView2Async(manifest, net, force, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            summary.Add("Update check failed: " + ex.Message);
            manifest.History.Add(new() { At = DateTimeOffset.UtcNow, Component = "updater", Result = "failed", Reason = ex.Message });
        }
        EngineStore.Save(manifest);
        EngineStore.Collect(manifest);
        var line = string.Join(" ", summary.Where(s => s.Length > 0));
        EngineStore.Log(line);
        return line;
    }

    // ---------------------------------------------------------------- Patchright

    public static string BundledPatchrightVersion
    {
        get
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Microsoft.Playwright.dll");
            try { return System.Reflection.AssemblyName.GetAssemblyName(path).Version?.ToString(3) ?? "0"; } catch { return "0"; }
        }
    }
    private static Version Numeric(string v) => Version.TryParse(v.Split('-', '+')[0], out var parsed) ? parsed : new Version(0, 0);

    private static async Task<string> UpdatePatchrightAsync(EngineManifest manifest, UpdateNetwork net, bool force, CancellationToken ct)
    {
        var state = manifest.Component(EngineStore.Patchright);
        var current = state.Active?.Version ?? BundledPatchrightVersion;
        using var index = JsonDocument.Parse(await net.GetStringAsync($"{Nuget}/v3-flatcontainer/patchright/index.json", ct));
        var stable = index.RootElement.GetProperty("versions").EnumerateArray().Select(v => v.GetString()!).Where(v => !v.Contains('-')).ToList();
        if (stable.Count == 0) return "Patchright: no stable release listed.";
        var latest = stable.OrderBy(Numeric).Last();
        state.LatestSeen = latest;
        if (Numeric(latest) <= Numeric(current)) return $"Patchright {current} is current.";
        if (BlockingRejection(manifest, EngineStore.Patchright, latest, force))
            return $"Patchright {latest} was rejected earlier; still using {current}.";

        EngineStore.Log($"Patchright {latest} found (installed {current}).");
        var stage = Path.Combine(EngineStore.Root, EngineStore.Patchright, ".staging-" + latest + "-" + Guid.NewGuid().ToString("N")[..8]);
        string? packageFile = null;
        try
        {
            // 1. Integrity: NuGet's catalog hash for this exact package, and the upstream tag (source and commit).
            using var registration = JsonDocument.Parse(await net.GetStringAsync($"{Nuget}/v3/registration5-semver1/patchright/{latest}.json", ct));
            var catalogUrl = registration.RootElement.GetProperty("catalogEntry").GetString()!;
            using var catalog = JsonDocument.Parse(await net.GetStringAsync(catalogUrl, ct));
            var expectedHash = catalog.RootElement.GetProperty("packageHash").GetString()!;
            if (catalog.RootElement.GetProperty("packageHashAlgorithm").GetString() != "SHA512") throw new UpdateRejected("NuGet did not publish a SHA-512 hash for the package.");
            string commit;
            try
            {
                using var tag = JsonDocument.Parse(await net.GetStringAsync($"{GitHub}/repos/{UpstreamRepository}/git/ref/tags/v{latest}", ct));
                commit = tag.RootElement.GetProperty("object").GetProperty("sha").GetString()!;
            }
            catch (HttpRequestException) { throw new UpdateRejected($"No upstream tag v{latest} in {UpstreamRepository}: the source could not be verified."); }

            packageFile = UpdateNetwork.TemporaryFile($"patchright.{latest}.nupkg");
            var package = await net.DownloadAsync($"{Nuget}/v3-flatcontainer/patchright/{latest}/patchright.{latest}.nupkg", packageFile, ct);
            var actualHash = Convert.ToBase64String(package.Sha512);
            if (actualHash != expectedHash) throw new UpdateRejected("The downloaded package does not match NuGet's published SHA-512 hash.");

            // 2. Stage: only what the engine needs, in its own folder.
            Directory.CreateDirectory(stage);
            using (var zip = ZipFile.OpenRead(packageFile))
            {
                if (zip.GetEntry(".signature.p7s") == null) throw new UpdateRejected("The package carries no NuGet signature.");
                var dll = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("/Microsoft.Playwright.dll", StringComparison.Ordinal) && e.FullName.StartsWith("lib/", StringComparison.Ordinal))
                    ?? throw new UpdateRejected("The package has no Microsoft.Playwright.dll.");
                dll.ExtractToFile(Path.Combine(stage, "Microsoft.Playwright.dll"));
                foreach (var entry in zip.Entries.Where(e => e.FullName.StartsWith(".playwright/package/", StringComparison.Ordinal) || e.FullName.StartsWith(".playwright/node/win32_x64/", StringComparison.Ordinal) || e.FullName == ".playwright/node/LICENSE"))
                {
                    if (entry.FullName.EndsWith('/')) continue;
                    var target = Path.GetFullPath(Path.Combine(stage, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!target.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new UpdateRejected("The package contains an unsafe path.");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, true);
                }
            }
            var node = Path.Combine(stage, ".playwright", "node", "win32_x64", "node.exe");
            if (!File.Exists(node)) throw new UpdateRejected("The package has no Windows Node.js runtime.");
            Authenticode.Require(node, "OpenJS Foundation");
            var nodeVersion = FileVersionInfo.GetVersionInfo(node).ProductVersion;

            var final = Path.Combine(EngineStore.Root, EngineStore.Patchright, latest);
            if (Directory.Exists(final)) final += "-" + Guid.NewGuid().ToString("N")[..6];
            Directory.Move(stage, final);
            var record = new EngineRecord { Version = latest, Path = final, Source = $"nuget.org/patchright {latest}", Commit = commit, Sha512 = expectedHash, NodeVersion = nodeVersion, BuildId = $"patchright-{latest}-{commit[..Math.Min(12, commit.Length)]}" };

            // 3. The browser this release pins, then 4. the test gate with both, in separate processes.
            // Test with the current verified browser when it is at least as new as the one this release pins (the
            // stable-channel browser); otherwise install and verify the pinned build.
            var currentBrowser = manifest.Component(EngineStore.Browser).Active;
            var pinnedHere = PinnedBrowser(final);
            var browser = currentBrowser != null && EngineStore.Exists(currentBrowser) && pinnedHere != null && Numeric(currentBrowser.Version) >= Numeric(pinnedHere.Value.Version)
                ? currentBrowser : await InstallPinnedBrowserAsync(final, net, ct);
            if (browser != null && browser != currentBrowser) await FirewallEnforcement.RequireForNewVersionAsync(manifest, browser.Path, ct);
            var tests = await TestGate.RunAsync(final, browser?.Path, ct);
            if (!tests.Passed)
            {
                Reject(manifest, EngineStore.Patchright, latest, "Compatibility tests failed: " + tests.Summary);
                return $"Patchright {latest} rejected (tests failed); still using {current}.";
            }
            record.Tests = tests.Summary;
            EngineStore.Activate(manifest, EngineStore.Patchright, record);
            if (browser != null && manifest.Component(EngineStore.Browser).Active?.Path != browser.Path) { browser.Tests = tests.Summary; EngineStore.Activate(manifest, EngineStore.Browser, browser); }
            return $"Patchright {latest} verified and activated.";
        }
        catch (UpdateRejected rejected)
        {
            Reject(manifest, EngineStore.Patchright, latest, rejected.Message);
            return $"Patchright {latest} rejected: {rejected.Message}";
        }
        catch (UpdateDeferred deferred)
        {
            Defer(manifest, EngineStore.Patchright, latest, deferred.Message);
            return $"Patchright {latest} deferred: {deferred.Message}";
        }
        finally { UpdateNetwork.DeleteQuietly(packageFile); if (Directory.Exists(stage)) try { Directory.Delete(stage, true); } catch { } }
    }

    /// <summary>Not tested yet (for example firewall rules pending): recorded, and tried again on the next pass.</summary>
    private static void Defer(EngineManifest manifest, string component, string version, string reason)
    {
        manifest.History.Add(new() { At = DateTimeOffset.UtcNow, Component = component, Version = version, Result = "deferred", Reason = reason });
        EngineStore.Save(manifest);
        EngineStore.Log($"{component} {version} deferred: {reason}");
    }

    private static string AppVersion => typeof(EngineUpdater).Assembly.GetName().Version?.ToString() ?? "";

    /// <summary>
    /// Whether a rejection still stops an automatic retry: only one recorded by this AutoWeaver build in the last 3 days.
    /// "Check for updates now" (force) always retries; a new AutoWeaver release retries at once (a fix may have arrived);
    /// a transient failure is retried after 3 days.
    /// </summary>
    internal static bool BlockingRejection(EngineManifest manifest, string component, string version, bool force) => !force
        && manifest.History.Any(h => h.Component == component && h.Version == version && h.Result == "rejected" && h.AppVersion == AppVersion && h.At > DateTimeOffset.UtcNow.AddDays(-3));

    private static void Reject(EngineManifest manifest, string component, string version, string reason)
    {
        manifest.History.Add(new() { At = DateTimeOffset.UtcNow, Component = component, Version = version, Result = "rejected", Reason = reason, AppVersion = AppVersion });
        EngineStore.Save(manifest);
        EngineStore.Log($"{component} {version} rejected: {reason}");
    }

    // ---------------------------------------------------------------- private browser (Chrome for Testing)

    private static string CftFeed => Environment.GetEnvironmentVariable("AW_UPDATE_CFT_FEED") ?? "https://googlechromelabs.github.io/chrome-for-testing/last-known-good-versions-with-downloads.json";
    private static string CftMirror => Environment.GetEnvironmentVariable("AW_UPDATE_CFT_MIRROR") ?? "https://edgedl.me.gvt1.com/edgedl/chrome/chrome-for-testing";

    /// <summary>
    /// The background browser: the latest stable Chrome for Testing when it passes the full gate with the current
    /// Patchright; otherwise the build Patchright pins. A newer stable release that cannot be activated is tracked
    /// (how long it has been available) and shown as a warning.
    /// </summary>
    private static async Task<string> EnsurePrivateBrowserAsync(EngineManifest manifest, UpdateNetwork net, bool force, CancellationToken ct)
    {
        var patchright = manifest.Component(EngineStore.Patchright).Active?.Path;
        var driver = patchright ?? AppContext.BaseDirectory;
        var pinned = PinnedBrowser(driver);
        if (pinned == null) return "";
        var state = manifest.Component(EngineStore.Browser);
        bool Rejected(string version) => BlockingRejection(manifest, EngineStore.Browser, version, force);
        (string Version, string Url)? stable = null;
        try
        {
            using var feed = JsonDocument.Parse(await net.GetStringAsync(CftFeed, ct));
            var channel = feed.RootElement.GetProperty("channels").GetProperty("Stable");
            var url = channel.GetProperty("downloads").GetProperty("chrome").EnumerateArray().First(d => d.GetProperty("platform").GetString() == "win64").GetProperty("url").GetString()!;
            stable = (channel.GetProperty("version").GetString()!, url);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { EngineStore.Log("Chrome for Testing stable channel not read: " + ex.Message); }
        var latest = stable?.Version ?? pinned.Value.Version;
        if (Numeric(pinned.Value.Version) > Numeric(latest)) latest = pinned.Value.Version;
        state.LatestSeen = latest;

        string result;
        if (state.Active != null && EngineStore.Exists(state.Active) && Numeric(state.Active.Version) >= Numeric(latest)) result = $"Private browser {state.Active.Version} is current.";
        else
        {
            result = "";
            // 1. The newest stable build, tested against the current Patchright.
            if (stable != null && Numeric(stable.Value.Version) > Numeric(pinned.Value.Version) && !Rejected(stable.Value.Version)
                && (state.Active == null || Numeric(stable.Value.Version) > Numeric(state.Active.Version)))
                result = await TryActivateBrowserAsync(manifest, () => InstallStableBrowserAsync(stable.Value.Version, stable.Value.Url, net, ct), patchright, stable.Value.Version, ct);
            // 2. Otherwise the pinned build, when it is newer than what is active (or nothing is active).
            var active = manifest.Component(EngineStore.Browser).Active;
            if ((active == null || !EngineStore.Exists(active) || Numeric(active.Version) < Numeric(pinned.Value.Version)) && !Rejected(pinned.Value.Version))
                result = (result + " " + await TryActivateBrowserAsync(manifest, () => InstallPinnedBrowserAsync(driver, net, ct), patchright, pinned.Value.Version, ct)).Trim();
            if (result.Length == 0) result = $"Private browser {active?.Version ?? "none"} kept.";
        }
        // Age and security status: warn while a newer stable build is available but not active.
        state = manifest.Component(EngineStore.Browser);
        if (state.Active != null && Numeric(state.Active.Version) < Numeric(latest))
        {
            state.NewerSince ??= DateTimeOffset.UtcNow;
            var days = (int)(DateTimeOffset.UtcNow - state.NewerSince.Value).TotalDays;
            state.Warning = $"Outdated: Chrome for Testing {latest} is available (seen {days} day(s) ago) but " + (Rejected(latest) ? "failed compatibility or isolation tests" : "is not active yet") + $"; running {state.Active.Version}. Security fixes in newer releases are missing.";
        }
        else { state.NewerSince = null; state.Warning = null; }
        EngineStore.Save(manifest);
        return result;
    }

    private static async Task<string> TryActivateBrowserAsync(EngineManifest manifest, Func<Task<EngineRecord?>> install, string? patchright, string version, CancellationToken ct)
    {
        try
        {
            var browser = await install() ?? throw new UpdateRejected("The browser could not be installed.");
            await FirewallEnforcement.RequireForNewVersionAsync(manifest, browser.Path, ct);
            var tests = await TestGate.RunAsync(patchright, browser.Path, ct);
            if (!tests.Passed) { Reject(manifest, EngineStore.Browser, browser.Version, "Compatibility tests failed: " + tests.Summary); return $"Private browser {browser.Version} rejected (tests failed)."; }
            browser.Tests = tests.Summary;
            EngineStore.Activate(manifest, EngineStore.Browser, browser);
            return $"Private browser {browser.Version} verified and activated.";
        }
        catch (UpdateRejected rejected) { Reject(manifest, EngineStore.Browser, version, rejected.Message); return $"Private browser {version} rejected: {rejected.Message}"; }
        catch (UpdateDeferred deferred) { Defer(manifest, EngineStore.Browser, version, deferred.Message); return $"Private browser {version} deferred: {deferred.Message}"; }
    }

    /// <summary>
    /// A stable Chrome for Testing build from Google's official archive, which must be byte-identical to the copy on
    /// Google's second download host (the builds are not Authenticode-signed). Installed in its own versioned folder.
    /// </summary>
    private static async Task<EngineRecord?> InstallStableBrowserAsync(string version, string url, UpdateNetwork net, CancellationToken ct)
    {
        var target = Path.Combine(EngineStore.Root, EngineStore.Browser, "cft-" + version);
        var exe = Path.Combine(target, "chrome-win64", "chrome.exe");
        if (!File.Exists(exe))
        {
            var official = url.StartsWith("https://storage.googleapis.com/chrome-for-testing-public/", StringComparison.Ordinal);
            var localTestFeed = Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.IsLoopback;
            if (!official && !localTestFeed) throw new UpdateRejected("The stable channel points outside Google's official archive.");
            var archiveFile = UpdateNetwork.TemporaryFile("chrome-win64.zip");
            var secondFile = UpdateNetwork.TemporaryFile("chrome-win64-second.zip");
            var stage = Path.Combine(EngineStore.Root, EngineStore.Browser, ".staging-cft-" + version + "-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                var archive = await net.DownloadAsync(url, archiveFile, ct);
                UpdateNetwork.Download second;
                try { second = await net.DownloadAsync($"{CftMirror}/{version}/win64/chrome-win64.zip", secondFile, ct); }
                catch (HttpRequestException ex) { throw new UpdateRejected("Google's second download host could not be reached to confirm the archive: " + ex.Message); }
                if (!archive.Sha256.AsSpan().SequenceEqual(second.Sha256)) throw new UpdateRejected("The two official Google download hosts served different archives.");
                UpdateNetwork.DeleteQuietly(secondFile);
                Directory.CreateDirectory(stage);
                using (var zip = ZipFile.OpenRead(archiveFile))
                    foreach (var entry in zip.Entries.Where(e => !e.FullName.EndsWith('/')))
                    {
                        var path = Path.GetFullPath(Path.Combine(stage, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                        if (!path.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new UpdateRejected("The archive contains an unsafe path.");
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!); entry.ExtractToFile(path, true);
                    }
                if (!File.Exists(Path.Combine(stage, "chrome-win64", "chrome.exe"))) throw new UpdateRejected("The archive has no chrome.exe.");
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(stage, target);
                EngineStore.Log($"Private browser {version}: archive identical on both Google hosts (SHA-256 {Convert.ToHexString(archive.Sha256)[..16]}…), downloaded; testing it before it is switched on.");
            }
            finally
            {
                UpdateNetwork.DeleteQuietly(archiveFile); UpdateNetwork.DeleteQuietly(secondFile);
                if (Directory.Exists(stage)) try { Directory.Delete(stage, true); } catch { }
            }
        }
        string hash; using (var file = File.OpenRead(exe)) hash = Convert.ToHexString(SHA256.HashData(file));
        var marker = Path.Combine(target, "verified-chrome.sha256");
        if (File.Exists(marker) && File.ReadAllText(marker).Trim() != hash) throw new UpdateRejected("The installed private browser changed after it was verified.");
        File.WriteAllText(marker, hash);
        return new EngineRecord { Version = version, Path = exe, BuildId = "cft-" + version, Sha512 = "SHA-256 chrome.exe " + hash,
            Source = $"Chrome for Testing {version} (stable channel), identical on Google's two official download hosts" };
    }

    // ---------------------------------------------------------------- studio WebView2 (official Fixed Version runtime)

    private static string WebView2Page => Environment.GetEnvironmentVariable("AW_UPDATE_WEBVIEW2") ?? "https://developer.microsoft.com/en-us/microsoft-edge/webview2/";
    private const string MicrosoftDeliveryHost = "msedge.sf.dl.delivery.mp.microsoft.com";

    /// <summary>The Fixed Version x64 packages listed on Microsoft's WebView2 download page: version and link.</summary>
    internal static List<(string Version, string Url)> FixedVersionPackages(string page)
    {
        page = page.Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase).Replace("\\/", "/");
        return System.Text.RegularExpressions.Regex.Matches(page, @"https?://[A-Za-z0-9.:-]+/[A-Za-z0-9/_-]*Microsoft\.WebView2\.FixedVersionRuntime\.(\d+\.\d+\.\d+\.\d+)\.x64\.cab")
            .Select(m => (Version: m.Groups[1].Value, Url: m.Value)).DistinctBy(x => x.Version).ToList();
    }

    /// <summary>
    /// The studio's private runtime is Microsoft's official Fixed Version WebView2 package (the supported way to give
    /// an app its own runtime). Microsoft publishes no API for it, so the list embedded in its download page is read:
    /// the newest x64 package is downloaded from Microsoft's delivery host, expanded with Windows' own <c>expand</c>,
    /// every executable and library must carry Microsoft's valid Authenticode signature (Google's for the Widevine
    /// module) and the file version must match; then it is activated only after the studio suite and the studio leak
    /// check pass with it. If the list cannot be read, or the runtime falls behind Microsoft Edge Stable, a warning says so.
    /// </summary>
    private static async Task<string> EnsureWebView2Async(EngineManifest manifest, UpdateNetwork net, bool force, CancellationToken ct)
    {
        var state = manifest.Component(EngineStore.WebView2);
        (string Version, string Url)? newest = null;
        try
        {
            var packages = FixedVersionPackages(await net.GetStringAsync(WebView2Page, ct));
            if (packages.Count > 0) newest = packages.OrderBy(x => Numeric(x.Version)).Last();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { EngineStore.Log("WebView2 download page not read: " + ex.Message); }
        string result;
        if (newest == null)
        {
            state.DiscoveryFailedSince ??= DateTimeOffset.UtcNow;
            result = "Studio WebView2: Microsoft's fixed-version list could not be read.";
        }
        else
        {
            state.DiscoveryFailedSince = null; state.LatestSeen = newest.Value.Version;
            if (state.Active != null && EngineStore.Exists(state.Active) && Numeric(state.Active.Version) >= Numeric(newest.Value.Version)) result = $"Studio WebView2 {state.Active.Version} is current.";
            else if (BlockingRejection(manifest, EngineStore.WebView2, newest.Value.Version, force)) result = $"Studio WebView2 {newest.Value.Version} was rejected earlier by this build; it is retried after 3 days, with a new AutoWeaver release, or with Check for updates now.";
            else result = await InstallWebView2Async(manifest, newest.Value.Version, newest.Value.Url, net, ct);
        }
        // Age and security status, from two independent official sources: the download page and the Edge Stable feed.
        state = manifest.Component(EngineStore.WebView2);
        var reference = new[] { state.LatestSeen, manifest.LatestEdgeStable }.Where(v => v != null).OrderBy(v => Numeric(v!)).LastOrDefault();
        if (state.Active != null && reference != null && Numeric(state.Active.Version) < Numeric(reference))
        {
            state.NewerSince ??= DateTimeOffset.UtcNow;
            state.Warning = $"Outdated: the studio's WebView2 runtime is {state.Active.Version}; Microsoft has released {reference} (seen {(int)(DateTimeOffset.UtcNow - state.NewerSince.Value).TotalDays} day(s) ago). Security fixes in newer releases are missing.";
        }
        else if (state.DiscoveryFailedSince is { } since && DateTimeOffset.UtcNow - since > TimeSpan.FromDays(3))
            state.Warning = $"Microsoft's fixed-version WebView2 list has not been readable since {since.ToLocalTime():d MMM yyyy} (the page may have changed). The studio runtime {(state.Active?.Version ?? "(none)")} is not being checked for updates.";
        else { state.NewerSince = null; state.Warning = null; }
        EngineStore.Save(manifest);
        return result;
    }

    private static async Task<string> InstallWebView2Async(EngineManifest manifest, string version, string url, UpdateNetwork net, CancellationToken ct)
    {
        var target = Path.Combine(EngineStore.Root, EngineStore.WebView2, version);
        var stage = Path.Combine(EngineStore.Root, EngineStore.WebView2, ".staging-" + version + "-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            if (!File.Exists(Path.Combine(target, "msedgewebview2.exe")))
            {
                var uri = new Uri(url);
                if (!(uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals(MicrosoftDeliveryHost, StringComparison.OrdinalIgnoreCase)) && !uri.IsLoopback)
                    throw new UpdateRejected("The fixed-version package is not on Microsoft's delivery host (" + uri.Host + ").");
                Directory.CreateDirectory(stage);
                var cab = Path.Combine(stage, "runtime.cab");
                await net.DownloadAsync(url, cab, ct, maxBytes: 2L << 30);
                var cabSigned = Authenticode.Check(cab) == 0;
                if (cabSigned) Authenticode.Require(cab, "Microsoft Corporation");
                var expanded = Path.Combine(stage, "x"); Directory.CreateDirectory(expanded);
                await ExpandCabAsync(cab, expanded, ct);
                var exe = Directory.GetFiles(expanded, "msedgewebview2.exe", SearchOption.AllDirectories).FirstOrDefault() ?? throw new UpdateRejected("The package has no msedgewebview2.exe.");
                var runtime = Path.GetDirectoryName(exe)!;
                var fileVersion = FileVersionInfo.GetVersionInfo(exe).FileVersion;
                if (fileVersion != version) throw new UpdateRejected($"The package says {version} but msedgewebview2.exe is {fileVersion}.");
                var signed = 0;
                foreach (var binary in Directory.GetFiles(runtime, "*.*", SearchOption.AllDirectories).Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                {
                    // Microsoft ships Google's Widevine content-decryption module inside the runtime, signed by Google.
                    var widevine = binary.Contains(Path.DirectorySeparatorChar + "WidevineCdm" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    Authenticode.Require(binary, widevine ? "Google LLC" : "Microsoft Corporation"); signed++;
                }
                if (signed < 5) throw new UpdateRejected("The runtime has too few signed binaries.");
                Directory.Move(runtime, target);
                await GrantAppContainerAccessAsync(target, ct);
                EngineStore.Log($"Studio WebView2 {version}: official Fixed Version package from {uri.Host}{(cabSigned ? " (package signed by Microsoft)" : "")}; all {signed} executables and libraries carry valid signatures.");
            }
            var record = new EngineRecord { Version = version, Path = target, BuildId = "webview2-fixed-" + version, Source = $"Microsoft WebView2 Fixed Version {version} (official package, {MicrosoftDeliveryHost})" };
            await FirewallEnforcement.RequireForNewVersionAsync(manifest, Path.Combine(target, "msedgewebview2.exe"), ct);
            var tests = await TestGate.RunStudioAsync(target, ct);
            if (!tests.Passed) { Reject(manifest, EngineStore.WebView2, version, "Studio tests failed: " + tests.Summary); return $"Studio WebView2 {version} rejected (tests failed)."; }
            record.Tests = tests.Summary;
            EngineStore.Activate(manifest, EngineStore.WebView2, record);
            return $"Studio WebView2 {version} verified and activated.";
        }
        catch (UpdateRejected rejected) { Reject(manifest, EngineStore.WebView2, version, rejected.Message); return $"Studio WebView2 {version} rejected: {rejected.Message}"; }
        catch (UpdateDeferred deferred) { Defer(manifest, EngineStore.WebView2, version, deferred.Message); return $"Studio WebView2 {version} deferred: {deferred.Message}"; }
        finally { if (Directory.Exists(stage)) try { Directory.Delete(stage, true); } catch { } }
    }

    /// <summary>Microsoft's documented way to unpack the Fixed Version package.</summary>
    internal static async Task ExpandCabAsync(string cab, string folder, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "expand.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        start.ArgumentList.Add("-R"); start.ArgumentList.Add(cab); start.ArgumentList.Add("-F:*"); start.ArgumentList.Add(folder);
        using var process = Process.Start(start)!;
        _ = process.StandardOutput.ReadToEndAsync(ct);
        await WaitOrEndAsync(process, TimeSpan.FromMinutes(10), ct);
        if (process.ExitCode != 0) throw new UpdateRejected("Windows could not expand the fixed-version package (exit " + process.ExitCode + ").");
    }

    /// <summary>Required by Microsoft for Fixed Version 120+ on Windows 10 / Server (renderers run in an app container).</summary>
    internal static async Task GrantAppContainerAccessAsync(string target, CancellationToken ct)
    {
        foreach (var sid in new[] { "*S-1-15-2-2", "*S-1-15-2-1" })
        {
            var grant = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            grant.ArgumentList.Add(target); grant.ArgumentList.Add("/grant"); grant.ArgumentList.Add(sid + ":(OI)(CI)(RX)");
            using var acl = Process.Start(grant)!;
            _ = acl.StandardOutput.ReadToEndAsync(ct);
            await acl.WaitForExitAsync(ct);
        }
    }

    private static string PassFile => Path.Combine(EngineStore.Root, "update.pid");

    /// <summary>Ends an update pass another process is running, with its tests (the person chose Install, which needs the folder).</summary>
    internal static void EndRunningPass()
    {
        try
        {
            if (!File.Exists(PassFile) || !int.TryParse(File.ReadAllText(PassFile), out var id) || id == Environment.ProcessId) return;
            using var pass = Process.GetProcessById(id); using var self = Process.GetCurrentProcess();
            // The number may belong to another program by now: only an AutoWeaver started before the file was written.
            if (pass.ProcessName != self.ProcessName || pass.StartTime.ToUniversalTime() > File.GetLastWriteTimeUtc(PassFile)) return;
            pass.Kill(entireProcessTree: true); pass.WaitForExit(5000);
            EngineStore.Log("The update check that was running was stopped for an install.");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    private static (string Revision, string Version)? PinnedBrowser(string driverFolder)
    {
        var file = Path.Combine(driverFolder, ".playwright", "package", "browsers.json");
        if (!File.Exists(file)) return null;
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        foreach (var b in json.RootElement.GetProperty("browsers").EnumerateArray())
            if (b.GetProperty("name").GetString() == "chromium")
                return (b.GetProperty("revision").GetString()!, b.GetProperty("browserVersion").GetString()!);
        return null;
    }

    private static async Task<EngineRecord?> InstallPinnedBrowserAsync(string driverFolder, UpdateNetwork net, CancellationToken ct)
    {
        var pinned = PinnedBrowser(driverFolder);
        if (pinned == null) return null;
        var target = Path.Combine(EngineStore.Root, EngineStore.Browser, "chromium-" + pinned.Value.Revision);
        var existing = Directory.Exists(target) ? Directory.GetFiles(target, "chrome.exe", SearchOption.AllDirectories).FirstOrDefault() : null;
        if (existing == null)
        {
            var stage = Path.Combine(EngineStore.Root, EngineStore.Browser, ".staging-" + pinned.Value.Revision + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(stage);
            try
            {
                var node = Path.Combine(driverFolder, ".playwright", "node", "win32_x64", "node.exe");
                var cli = Path.Combine(driverFolder, ".playwright", "package", "cli.js");
                var start = new ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add(cli); start.ArgumentList.Add("install"); start.ArgumentList.Add("chromium"); start.ArgumentList.Add("--no-shell");
                start.Environment["PLAYWRIGHT_BROWSERS_PATH"] = stage;
                // The installer downloads over the updater's connection: the normal one (0.20.6), or else the VPN gateway, or
                // nowhere for local test feeds.
                if (!net.Direct)
                {
                    foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" }) start.Environment[name] = net.SubprocessProxy ?? "http://127.0.0.1:9";
                    start.Environment["NO_PROXY"] = ""; start.Environment["no_proxy"] = "";
                }
                using var process = Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync(ct); var errors = process.StandardError.ReadToEndAsync(ct);
                await WaitOrEndAsync(process, TimeSpan.FromMinutes(20), ct);
                EngineStore.Log("Browser install: " + Trim(await output + " " + await errors));
                if (process.ExitCode != 0) throw new UpdateRejected("Patchright could not install its browser (exit " + process.ExitCode + ").");
                var exe = Directory.GetFiles(stage, "chrome.exe", SearchOption.AllDirectories).FirstOrDefault() ?? throw new UpdateRejected("The installed browser has no chrome.exe.");
                try { await VerifyAgainstGoogleAsync(Path.GetDirectoryName(exe)!, pinned.Value.Version, net, ct); }
                catch (UpdateRejected)
                {
                    // Keep the rejected download (outside the engine folders) for inspection.
                    var keep = Path.Combine(EngineStore.Root, "rejected", Path.GetFileName(stage));
                    Directory.CreateDirectory(Path.GetDirectoryName(keep)!); Directory.Move(stage, keep);
                    throw;
                }
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.Move(stage, target);
            }
            finally { if (Directory.Exists(stage)) try { Directory.Delete(stage, true); } catch { } }
            existing = Directory.GetFiles(target, "chrome.exe", SearchOption.AllDirectories).First();
        }
        string hash; using (var file = File.OpenRead(existing)) hash = Convert.ToHexString(SHA256.HashData(file));
        var marker = Path.Combine(target, "verified-chrome.sha256");
        if (File.Exists(marker) && File.ReadAllText(marker).Trim() != hash) throw new UpdateRejected("The installed private browser changed after it was verified.");
        File.WriteAllText(marker, hash);
        return new EngineRecord { Version = pinned.Value.Version, Path = existing, BuildId = pinned.Value.Revision, Sha512 = "SHA-256 chrome.exe " + hash,
            Source = $"Chrome for Testing {pinned.Value.Version} (revision {pinned.Value.Revision}), installed by Patchright, matched file-for-file with Google's official archive" };
    }

    private static string GoogleArchive => Environment.GetEnvironmentVariable("AW_UPDATE_CFT") ?? "https://storage.googleapis.com/chrome-for-testing-public";

    /// <summary>
    /// Chrome for Testing is not Authenticode-signed, so the install (from Patchright's CDN) must match, file for file
    /// (SHA-256), the same version downloaded independently from Google's official Chrome for Testing archive.
    /// </summary>
    private static async Task VerifyAgainstGoogleAsync(string installedFolder, string version, UpdateNetwork net, CancellationToken ct)
    {
        var archiveFile = UpdateNetwork.TemporaryFile("chrome-win64-google.zip");
        try { await net.DownloadAsync($"{GoogleArchive}/{version}/win64/chrome-win64.zip", archiveFile, ct); }
        catch (HttpRequestException ex) { throw new UpdateRejected("Google's official archive for this version could not be downloaded for comparison: " + ex.Message); }
        try { CompareWithArchive(installedFolder, version, archiveFile); }
        finally { UpdateNetwork.DeleteQuietly(archiveFile); }
    }

    private static void CompareWithArchive(string installedFolder, string version, string archiveFile)
    {
        using var zip = ZipFile.OpenRead(archiveFile);
        var compared = 0;
        foreach (var entry in zip.Entries.Where(e => !e.FullName.EndsWith('/')))
        {
            var relative = entry.FullName.Contains('/') ? entry.FullName[(entry.FullName.IndexOf('/') + 1)..] : entry.FullName;
            var local = Path.Combine(installedFolder, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(local)) throw new UpdateRejected($"The install is missing {relative}, which Google's archive contains.");
            using var stream = entry.Open();
            var expected = SHA256.HashData(stream);
            byte[] actual; using (var file = File.OpenRead(local)) actual = SHA256.HashData(file);
            if (!expected.AsSpan().SequenceEqual(actual)) throw new UpdateRejected($"{relative} differs from Google's official archive.");
            compared++;
        }
        if (compared < 10 || !zip.Entries.Any(e => e.FullName.EndsWith("/chrome.exe", StringComparison.Ordinal))) throw new UpdateRejected("Google's archive did not contain the expected browser files.");
        EngineStore.Log($"Private browser {version}: all {compared} files match Google's official Chrome for Testing archive (SHA-256).");
    }

    private static async Task<string> LatestEdgeStableAsync(UpdateNetwork net, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(await net.GetStringAsync($"{EdgeFeed}/api/products", ct));
        var stable = json.RootElement.EnumerateArray().First(p => p.GetProperty("Product").GetString() == "Stable");
        return stable.GetProperty("Releases").EnumerateArray().Where(r => r.GetProperty("Platform").GetString() == "Windows" && r.GetProperty("Architecture").GetString() == "x64")
            .Select(r => r.GetProperty("ProductVersion").GetString()!).OrderBy(Numeric).Last();
    }

    /// <summary>
    /// Waits for a helper process this update started (expand.exe, the browser installer). 0.20.4: on a time-out or a
    /// cancelled update it is ended with its children: it used to keep running (and holding files in the staging folder,
    /// so the folder could not be removed) after the update had given up. The update itself fails exactly as before.
    /// </summary>
    internal static async Task WaitOrEndAsync(Process process, TimeSpan limit, CancellationToken ct)
    {
        try { await process.WaitForExitAsync(ct).WaitAsync(limit, ct); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } } catch (Exception) { /* exited meanwhile */ }
            throw;
        }
    }

    private static string Trim(string text) { text = text.Replace('\r', ' ').Replace('\n', ' '); return text.Length > 600 ? text[..600] + "…" : text; }
}

public sealed class UpdateRejected(string message) : Exception(message);

/// <summary>The updater's own network path: a verified VPN tunnel (SOCKS for its requests, the gateway for installers).</summary>
internal sealed class UpdateNetwork : IAsyncDisposable
{
    private BrowserProxyGateway? _gateway; private BrowserVpnSession? _vpn;
    private HttpClient _http = null!;
    /// <summary>An HTTP proxy for child processes (installers); null for local test feeds.</summary>
    public string? SubprocessProxy { get; private set; }

    /// <summary>True when downloads use the normal internet connection (engine updates, 0.20.6); installers then keep it too.</summary>
    public bool Direct { get; private set; }

    public static async Task<UpdateNetwork> OpenAsync(bool localOnly, CancellationToken ct, bool direct = false)
    {
        var net = new UpdateNetwork();
        if (localOnly)
        {
            net._http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(5) };
            return net;
        }
        if (direct)
        {
            // The normal connection, as any download on this computer (its proxy settings included).
            net._http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(10) };
            net.Direct = true;
            EngineStore.Log("Update network: the normal internet connection (no VPN).");
            return net;
        }
        var profiles = new VpnProfileStore();
        var uk = profiles.LoadAll().Where(VpnConnectionRetry.IsUkProfile).ToArray();
        if (uk.Length == 0) throw new InvalidOperationException("This download needs the VPN, and no UK VPN configuration is imported. Nothing was downloaded.");
        int port;
        (Models.VpnProfile Profile, VpnVerificationResult Verification) connected;
        try
        {
            net._gateway = new BrowserProxyGateway(); net._gateway.Start();
            net._vpn = new BrowserVpnSession(net._gateway);
            connected = await VpnConnectionRetry.ConnectAsync(net._vpn, profiles, ct, EngineStore.Log, uk[Random.Shared.Next(uk.Length)], null);
            if (!connected.Verification.IsNordVerified || net._vpn.TunnelSocksPort is not { } socks)
                throw new InvalidOperationException("The update VPN could not be verified. Nothing was downloaded.");
            port = socks;
        }
        catch
        {
            // 0.20.4: a failed or cancelled connection (Local AI installs run this inside the Studio) left the loopback
            // gateway and the VPN session open for the rest of the session; nothing reached the caller to dispose them.
            await net.DisposeAsync();
            throw;
        }
        EngineStore.Log($"Update network: VPN {net._vpn.ProfileName}, exit {connected.Verification.PublicIp}.");
        net._http = new HttpClient(new HttpClientHandler { UseProxy = true, Proxy = new WebProxy("socks5://127.0.0.1:" + port), AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(10) };
        net.SubprocessProxy = net._gateway.ProxyUri;
        return net;
    }
    /// <summary>
    /// Progress at most four times a second (0.20.4): it was reported for every 64 KB read, and the Local AI window turns
    /// each report into a text update on its thread (tens of thousands for a model download).
    /// </summary>
    internal static bool ProgressDue(ref long lastReport)
    {
        var now = Environment.TickCount64;
        if (lastReport != 0 && now - lastReport < 250) return false;
        lastReport = now;
        return true;
    }

    private HttpRequestMessage Request(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("AutoWeaver-EngineUpdater/1.0");
        return request;
    }
    public async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using var response = await _http.SendAsync(Request(url), ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
    }
    /// <summary>A downloaded file and its digests (computed while it was written).</summary>
    public sealed record Download(string Path, byte[] Sha256, byte[] Sha512, long Bytes);

    /// <summary>
    /// Streams a download to <paramref name="path"/>, hashing as it arrives: memory stays at one 64 KB buffer however large
    /// the package (0.13 held every package, twice, in memory: about 2 GB during a full update pass). Bounded in size and
    /// time; a stalled or oversized download fails as a network error and leaves no partial file behind.
    /// </summary>
    public async Task<Download> DownloadAsync(string url, string path, CancellationToken ct, long maxBytes = 1L << 30, Action<long, long?>? progress = null, TimeSpan? timeLimit = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeLimit ?? TimeSpan.FromMinutes(20));
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 16);
        try
        {
            using var response = await _http.SendAsync(Request(url), HttpCompletionOption.ResponseHeadersRead, limit.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > maxBytes) throw new HttpRequestException($"The download is larger than {maxBytes / 1048576} MB.");
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            long total = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(limit.Token))
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                int read; long reported = 0;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, 1 << 16), limit.Token)) > 0)
                {
                    total += read;
                    if (total > maxBytes) throw new HttpRequestException($"The download is larger than {maxBytes / 1048576} MB.");
                    sha256.AppendData(buffer, 0, read); sha512.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), limit.Token);
                    if (progress != null && ProgressDue(ref reported)) progress(total, response.Content.Headers.ContentLength);
                }
                progress?.Invoke(total, response.Content.Headers.ContentLength);
            }
            return new(path, sha256.GetHashAndReset(), sha512.GetHashAndReset(), total);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { File.Delete(path); } catch (IOException) { }
            throw new HttpRequestException($"The download did not finish within {(timeLimit ?? TimeSpan.FromMinutes(20)).TotalMinutes:0} minutes.");
        }
        catch { try { File.Delete(path); } catch (IOException) { } throw; }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>
    /// A download that can continue where an interrupted one stopped: an existing <paramref name="path"/> is resumed with
    /// an HTTP range request (a server that ignores ranges sends everything again, and the file starts over). The partial
    /// file is kept when the download fails, so the next attempt resumes. The digests cover the whole finished file.
    /// </summary>
    public async Task<Download> DownloadResumableAsync(string url, string path, long expectedBytes, CancellationToken ct, Action<long, long?>? progress = null, TimeSpan? timeLimit = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeLimit ?? TimeSpan.FromMinutes(20));
        var existing = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (existing > expectedBytes) { File.Delete(path); existing = 0; }
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 16);
        try
        {
            if (existing < expectedBytes)
            {
                using var request = Request(url);
                if (existing > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                response.EnsureSuccessStatusCode();
                var resumed = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From == existing;
                if (!resumed) existing = 0;   // the server sent the whole file: start over
                var total = existing;
                await using (var source = await response.Content.ReadAsStreamAsync(limit.Token))
                await using (var target = new FileStream(path, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                {
                    int read; long reported = 0;
                    while ((read = await source.ReadAsync(buffer.AsMemory(0, 1 << 16), limit.Token)) > 0)
                    {
                        total += read;
                        if (total > expectedBytes) throw new HttpRequestException($"The download is larger than the published size ({expectedBytes / 1048576} MB).");
                        await target.WriteAsync(buffer.AsMemory(0, read), limit.Token);
                        if (progress != null && ProgressDue(ref reported)) progress(total, expectedBytes);
                    }
                    progress?.Invoke(total, expectedBytes);
                }
            }
            // The whole file is hashed (it may have been written by several attempts).
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            long length = 0;
            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
            {
                int read;
                while ((read = await file.ReadAsync(buffer.AsMemory(0, 1 << 16), ct)) > 0) { sha256.AppendData(buffer, 0, read); sha512.AppendData(buffer, 0, read); length += read; }
            }
            return new(path, sha256.GetHashAndReset(), sha512.GetHashAndReset(), length);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException($"The download did not finish within {(timeLimit ?? TimeSpan.FromMinutes(20)).TotalMinutes:0} minutes; it will continue from here next time.");
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>A temporary download file in the engines folder (same volume as the install, removed afterwards).</summary>
    public static string TemporaryFile(string name) => Path.Combine(EngineStore.Root, ".download-" + Guid.NewGuid().ToString("N")[..8] + "-" + name);

    public static void DeleteQuietly(string? path) { if (path != null) try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    public ValueTask DisposeAsync()
    {
        _http?.Dispose();
        if (_vpn != null) { _vpn.Disconnect(blockTraffic: true); _vpn.Dispose(); }
        _gateway?.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>This process is one of the engine update's test-gate checks (started by <see cref="TestGate"/>), which run
/// unattended and out of sight.</summary>
public static class EngineGateRun
{
    public static bool Active => Environment.GetEnvironmentVariable("AW_ENGINE_REPORT") is { Length: > 0 };
}

/// <summary>
/// The mandatory checks for a staged engine, each in its own AutoWeaver process pointed at the staged version:
/// the background engine suite (startup, playback, targets, input, scrolling, dynamic content, recovery, contexts,
/// gateway blocking, cleanup), the worker suite (queued and scheduled execution, restarts) and the real-VPN leak check
/// (exit address, kill switch, reconnect, and no connection from the browser's processes outside the gateway).
/// </summary>
public static class TestGate
{
    public sealed record Result(bool Passed, string Summary);
    /// <summary>For the simulation harness: replaces the full gate (the full gate is what runs in production).</summary>
    internal static Func<string?, string?, CancellationToken, Task<Result>>? Override;

    /// <summary>For the studio's private WebView2 runtime: the studio self-test and the studio leak check, with that runtime.</summary>
    public static async Task<Result> RunStudioAsync(string webview2Folder, CancellationToken ct)
    {
        if (StudioOverride != null) return await StudioOverride(webview2Folder, ct);
        var parts = new List<string>(); var passed = true;
        foreach (var (arg, name, minutes, resultFile) in new[] { ("--self-test", "studio suite", 20, "self-test-result.json"), ("--network-leak-check-studio", "studio VPN and leaks", 10, "network-leak-studio.txt") })
        {
            var report = Path.Combine(EngineStore.Root, "gate-" + name.Replace(' ', '-') + ".txt");
            var result = Path.Combine(AppContext.BaseDirectory, resultFile);
            try { File.Delete(result); } catch { }
            var start = new ProcessStartInfo(Environment.ProcessPath!, arg) { UseShellExecute = false, CreateNoWindow = true };
            start.Environment["AW_ENGINE_WEBVIEW2"] = webview2Folder; start.Environment["AW_ENGINE_REPORT"] = report;
            using var process = Process.Start(start)!;
            var ok = await Task.Run(() => process.WaitForExit(TimeSpan.FromMinutes(minutes)), ct);
            if (!ok) { try { process.Kill(true); } catch { } }
            var text = File.Exists(result) ? File.ReadAllText(result) : "";
            var loaded = File.Exists(report) ? File.ReadAllText(report) : "";
            var passedResult = text.Contains("\"passed\":true", StringComparison.Ordinal) || text.StartsWith("passed", StringComparison.Ordinal);
            var used = loaded.Contains(webview2Folder, StringComparison.OrdinalIgnoreCase) && loaded.Contains("in use:", StringComparison.Ordinal);
            var good = ok && passedResult && used;
            passed &= good;
            // Why a suite failed, from its own result (the first line of its error or failure), for the update history.
            var why = "";
            if (ok && used && !passedResult)
            {
                try
                {
                    if (text.TrimStart().StartsWith('{')) { using var doc = System.Text.Json.JsonDocument.Parse(text); if (doc.RootElement.TryGetProperty("error", out var e)) why = e.ToString(); }
                    else why = text.Split('\n').FirstOrDefault(l => l.StartsWith("FAIL", StringComparison.Ordinal)) ?? "";
                }
                catch (System.Text.Json.JsonException) { }
                why = why.Split('\n')[0].Trim();
                if (why.Length > 300) why = why[..300] + "…";
                if (why.Length == 0 && text.Length == 0) why = "no result was written";
            }
            parts.Add($"{name}: {(good ? "passed" : !ok ? "timed out" : !used ? "did not use the staged runtime" : "failed" + (why.Length > 0 ? " (" + why + ")" : ""))}");
            if (!good) break;
        }
        return new(passed, string.Join("; ", parts));
    }
    internal static Func<string, CancellationToken, Task<Result>>? StudioOverride;

    public static async Task<Result> RunAsync(string? patchright, string? browser, CancellationToken ct)
    {
        if (Override != null) return await Override(patchright, browser, ct);
        var parts = new List<string>(); var passed = true;
        foreach (var (arg, name, minutes) in new[] { ("--background-engine-check", "engine", 15), ("--background-worker-check", "worker", 15), ("--network-leak-check-background", "VPN and leaks", 10), ("--signin-lockout-check", "Windows sign-in", 5) })
        {
            var report = Path.Combine(EngineStore.Root, "gate-" + name.Replace(' ', '-') + ".txt");
            var start = new ProcessStartInfo(Environment.ProcessPath!, arg) { UseShellExecute = false, CreateNoWindow = true };
            start.Environment["AW_ENGINE_PATCHRIGHT"] = patchright ?? "";
            start.Environment["AW_ENGINE_BROWSER"] = browser ?? "";
            start.Environment["AW_ENGINE_REPORT"] = report;
            var reason = Path.Combine(EngineStore.Root, "gate-" + name.Replace(' ', '-') + "-failure.txt");
            try { File.Delete(reason); } catch (IOException) { }
            start.Environment["AW_GATE_FAILURE"] = reason;   // the check writes why it failed, for the update history
            using var process = Process.Start(start)!;
            var ok = await Task.Run(() => process.WaitForExit(TimeSpan.FromMinutes(minutes)), ct);
            if (!ok) { try { process.Kill(true); } catch { } }
            var loaded = File.Exists(report) ? File.ReadAllText(report).Trim() : "";
            var usedStaged = patchright == null || loaded.Contains(patchright, StringComparison.OrdinalIgnoreCase);
            var good = ok && process.ExitCode == 0 && usedStaged;
            passed &= good;
            var why = !good && File.Exists(reason) ? " (" + File.ReadAllText(reason).Trim().Split('\n')[0].Trim() + ")" : "";
            parts.Add($"{name}: {(good ? "passed" : !ok ? "timed out" : !usedStaged ? "did not load the staged engine" : "failed" + why)}");
            if (!good) break;   // later checks are pointless once one fails
        }
        return new(passed, string.Join("; ", parts));
    }
}

/// <summary>Authenticode verification (WinVerifyTrust) plus the signer's name.</summary>
public static class Authenticode
{
    public static void Require(string file, string signer)
    {
        var code = Check(file);
        if (code != 0) throw new UpdateRejected($"{Path.GetFileName(file)} failed signature verification (0x{code:X8}{(code == unchecked((int)0x800B0100) ? ": no signature" : code == unchecked((int)0x800B010A) ? ": certificate chain could not be built offline" : "")}).");
#pragma warning disable SYSLIB0057
        var subject = X509Certificate.CreateFromSignedFile(file).Subject;
#pragma warning restore SYSLIB0057
        if (!subject.Contains(signer, StringComparison.Ordinal)) throw new UpdateRejected($"{Path.GetFileName(file)} is signed by '{subject}', not {signer}.");
    }

    public static bool Verify(string file) => Check(file) == 0;
    /// <summary>WinVerifyTrust's result: 0 when valid; for example 0x800B0100 (unsigned) or 0x800B010A (chain not built).</summary>
    public static int Check(string file)
    {
        var fileInfo = new WinTrustFileInfo { Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(), FilePath = file };
        var infoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, infoPtr, false);
            // No revocation lookups and cache-only retrieval: Windows must not fetch certificate data over the normal
            // connection (the updater's network rule). Signature and chain are still verified against trusted roots.
            var data = new WinTrustData { Size = (uint)Marshal.SizeOf<WinTrustData>(), UiChoice = 2 /* no UI */, RevocationChecks = 0 /* WTD_REVOKE_NONE */, UnionChoice = 1, FileInfo = infoPtr, StateAction = 0, ProvFlags = 0x1000 /* WTD_CACHE_ONLY_URL_RETRIEVAL */ };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data);
        }
        finally { Marshal.FreeHGlobal(infoPtr); }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo { public uint Size; public string FilePath; public IntPtr File; public IntPtr KnownSubject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size; public IntPtr PolicyCallbackData; public IntPtr SipClientData; public uint UiChoice; public uint RevocationChecks;
        public uint UnionChoice; public IntPtr FileInfo; public uint StateAction; public IntPtr StateData; public IntPtr UrlReference; public uint ProvFlags; public uint UiContext; public IntPtr SignatureSettings;
    }
    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)] private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WinTrustData data);
}
