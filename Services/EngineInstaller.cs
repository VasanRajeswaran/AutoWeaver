using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>One-click official stable browser download, extraction and activation, without the updater test gate.</summary>
public static class EngineInstaller
{
    /// <summary>The versions that passed the full test gate with the bundled Patchright. Raise them only after testing.</summary>
    public const string BrowserVersion = "158.0.8127.88", StudioVersion = "158.0.4370.45";
    /// <summary>How long a download may receive nothing before it is started again.</summary>
    internal static TimeSpan StallLimit = TimeSpan.FromSeconds(45);
    private const int DownloadAttempts = 4;

    private static readonly object Gate = new();
    private static Task<bool>? _running;
    private static string _browserStatus = "", _studioStatus = "";
    private static readonly Dictionary<string, double> Progress = new();
    public static double ProgressPercent { get { lock (Gate) return Progress.Count == 0 ? 0 : Progress.Values.Average() * 100; } }
    private static void SetProgress(string name, double value) { lock (Gate) Progress[name] = Math.Clamp(value, 0, 1); }
    internal sealed record Package(string Version, string Url);
    internal static Package ChromePackage(string json)
    {
        using var feed = JsonDocument.Parse(json);
        var stable = feed.RootElement.GetProperty("channels").GetProperty("Stable");
        var url = stable.GetProperty("downloads").GetProperty("chrome").EnumerateArray()
            .First(d => d.GetProperty("platform").GetString() == "win64").GetProperty("url").GetString()!;
        return new(stable.GetProperty("version").GetString()!, url);
    }
    private static async Task<Package> LatestAsync(UpdateNetwork net, bool browser, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var custom = Environment.GetEnvironmentVariable(browser ? "AW_INSTALL_BROWSER_URL" : "AW_INSTALL_STUDIO_URL");
        if (custom != null) return new(browser ? BrowserVersion : StudioVersion, custom);
        if (browser) return ChromePackage(await net.GetStringAsync("https://googlechromelabs.github.io/chrome-for-testing/last-known-good-versions-with-downloads.json", deadline.Token));
        var packages = EngineUpdater.FixedVersionPackages(await net.GetStringAsync("https://developer.microsoft.com/en-us/microsoft-edge/webview2/", deadline.Token));
        var newest = packages.OrderByDescending(p => Version.Parse(p.Version)).FirstOrDefault();
        if (newest.Url == null) throw new InvalidOperationException("Microsoft's browser download is unavailable. Choose Install to retry.");
        return new(newest.Version, newest.Url);
    }

    public static bool Running { get { lock (Gate) return _running is { IsCompleted: false }; } }
    /// <summary>What is happening, in words, for the page and the install window.</summary>
    public static string Status { get { lock (Gate) return string.Join("\n", new[] { _browserStatus, _studioStatus }.Where(s => s.Length > 0)); } }
    /// <summary>Why the last install did not complete, or null.</summary>
    public static string? Error { get; private set; }
    /// <summary>True once this process has installed something it has not loaded (AutoWeaver restarts to use it).</summary>
    public static bool RestartNeeded { get; private set; }
    /// <summary>An install ended; true when everything needed is in place. Raised on a background thread.</summary>
    public static event Action<bool>? Finished;

    private static bool Older(EngineRecord? active, string version) => active == null || !EngineStore.Exists(active)
        || !Version.TryParse(active.Version, out var have) || have < Version.Parse(version);
    public static bool BrowserNeeded(EngineManifest manifest) => Older(manifest.Component(EngineStore.Browser).Active, BrowserVersion);
    public static bool StudioNeeded(EngineManifest manifest) => Older(manifest.Component(EngineStore.WebView2).Active, StudioVersion);
    public static bool Needed(EngineManifest manifest) => BrowserNeeded(manifest) || StudioNeeded(manifest);

    /// <summary>Starts an install, or returns the one already going (the page and the start-up window share it).</summary>
    public static Task<bool> Start()
    {
        lock (Gate)
        {
            if (_running is { IsCompleted: false } going) return going;
            Error = null; RestartNeeded = false; Progress.Clear(); _browserStatus = "Finding the latest stable browsers"; _studioStatus = "";
            return _running = Task.Run(async () =>
            {
                var ok = false;
                try
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                    ok = await RunAsync(deadline.Token);
                }
                catch (OperationCanceledException) { Error = "Browser installation timed out. Check the connection and choose Install to retry."; EngineStore.Log(Error); }
                catch (Exception ex) { Error = Explain(ex); EngineStore.Log("Install failed: " + Error); }
                _ = Task.Run(() => Finished?.Invoke(ok));
                return ok;
            });
        }
    }

    public static async Task<bool> RunAsync(CancellationToken ct)
    {
        using var updateLock = await TakeLockAsync(ct);
        var manifest = EngineStore.Load();
        EngineStore.Collect(manifest);   // also clears what an interrupted install left behind
        EngineStore.Log("Install started.");
        await using var net = await UpdateNetwork.OpenAsync(localOnly: false, ct, direct: true);
        var packages = await Task.WhenAll(LatestAsync(net, true, ct), LatestAsync(net, false, ct));
        var chrome = packages[0]; var webview = packages[1];
        var problems = new List<string>();
        async Task Part(bool needed, string name, string component, string version, Func<Task<EngineRecord>> install, Action<string> status)
        {
            if (!needed) { SetProgress(name, 1); status($"{name}: up to date"); return; }
            try
            {
                var record = await install();
                var program = File.Exists(record.Path) ? record.Path : Path.Combine(record.Path, "msedgewebview2.exe");
                // Only with the network kill switch on: its firewall rules must cover the new files before they are used.
                await FirewallEnforcement.RequireForNewVersionAsync(manifest, program, ct);
                lock (manifest)
                {
                    var state = manifest.Component(component);
                    state.LatestSeen = version; state.Warning = null; state.NewerSince = null; state.DiscoveryFailedSince = null;
                    EngineStore.Activate(manifest, component, record);
                }
                RestartNeeded = true;
                SetProgress(name, 1);
                status($"{name}: installed");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var why = Explain(ex);
                status($"{name}: not installed");
                EngineStore.Log($"{name} could not be installed: {why} ({ex.GetType().Name}: {ex.Message})");
                lock (manifest)
                {
                    problems.Add($"{name}: {why}");
                    manifest.History.Add(new() { At = DateTimeOffset.UtcNow, Component = component, Version = version, Result = "failed", Reason = why });
                    EngineStore.Save(manifest);
                }
            }
        }
        void BrowserSays(string s) { lock (Gate) _browserStatus = s; }
        void StudioSays(string s) { lock (Gate) _studioStatus = s; }
        BrowserSays("");
        bool browser = Older(manifest.Component(EngineStore.Browser).Active, chrome.Version), studio = Older(manifest.Component(EngineStore.WebView2).Active, webview.Version);
        SetProgress("Background browser", 0); SetProgress("Studio browser", 0);
        await Task.WhenAll(
            Part(browser, "Background browser", EngineStore.Browser, chrome.Version, () => InstallBrowserAsync(net, chrome, BrowserSays, ct), BrowserSays),
            Part(studio, "Studio browser", EngineStore.WebView2, webview.Version, () => InstallStudioAsync(net, webview, StudioSays, ct), StudioSays));
        Error = problems.Count == 0 ? null : string.Join(" ", problems);
        EngineStore.Log(Error == null ? "Install finished." : "Install finished with problems. " + Error);
        return Error == null;
    }

    /// <summary>The engines folder has one writer. A daily update that is still testing gives way to the person's Install.</summary>
    private static async Task<IDisposable> TakeLockAsync(CancellationToken ct)
    {
        for (var watch = Stopwatch.StartNew(); ;)
        {
            if (EngineStore.TryLock() is { } taken) return taken;
            if (watch.Elapsed > TimeSpan.FromSeconds(3)) EngineUpdater.EndRunningPass();
            if (watch.Elapsed > TimeSpan.FromSeconds(40))
                throw new InvalidOperationException("Another AutoWeaver update is still running on this computer. Close other AutoWeaver versions (or restart the computer) and choose Install again.");
            lock (Gate) _browserStatus = "Stopping an update check that is still running";
            await Task.Delay(500, ct);
        }
    }

    private static async Task<EngineRecord> InstallBrowserAsync(UpdateNetwork net, Package package, Action<string> status, CancellationToken ct)
    {
        var target = Path.Combine(EngineStore.Root, EngineStore.Browser, "cft-" + package.Version);
        var exe = Path.Combine(target, "chrome-win64", "chrome.exe");
        if (!File.Exists(exe))
        {
            var archive = UpdateNetwork.TemporaryFile("chrome-win64.zip");
            var stage = Path.Combine(EngineStore.Root, EngineStore.Browser, ".staging-install-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                await DownloadAsync(net, package.Url, archive, "Background browser", status, ct);
                status("Background browser: unpacking");
                await Task.Run(() => ZipFile.ExtractToDirectory(archive, stage), ct);
                if (!File.Exists(Path.Combine(stage, "chrome-win64", "chrome.exe"))) throw new InvalidDataException("The download has no chrome.exe.");
                await MoveAsync(stage, target, ct);
            }
            finally { Clean(archive, stage); }
        }
        return new() { Version = package.Version, Path = exe, BuildId = "cft-" + package.Version, Source = "Google (Chrome for Testing)" };
    }

    private static async Task<EngineRecord> InstallStudioAsync(UpdateNetwork net, Package package, Action<string> status, CancellationToken ct)
    {
        var target = Path.Combine(EngineStore.Root, EngineStore.WebView2, package.Version);
        if (!File.Exists(Path.Combine(target, "msedgewebview2.exe")))
        {
            var cab = UpdateNetwork.TemporaryFile("webview2.cab");
            var stage = Path.Combine(EngineStore.Root, EngineStore.WebView2, ".staging-install-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                await DownloadAsync(net, package.Url, cab, "Studio browser", status, ct);
                status("Studio browser: unpacking");
                Directory.CreateDirectory(stage);
                await EngineUpdater.ExpandCabAsync(cab, stage, ct);
                var found = Directory.GetFiles(stage, "msedgewebview2.exe", SearchOption.AllDirectories).FirstOrDefault() ?? throw new InvalidDataException("The download has no msedgewebview2.exe.");
                await MoveAsync(Path.GetDirectoryName(found)!, target, ct);
            }
            finally { Clean(cab, stage); }
        }
        await EngineUpdater.GrantAppContainerAccessAsync(target, ct);
        return new() { Version = package.Version, Path = target, BuildId = "webview2-fixed-" + package.Version, Source = "Microsoft (WebView2 Fixed Version)" };
    }

    /// <summary>One download, started again when the connection drops or goes quiet.</summary>
    private static async Task DownloadAsync(UpdateNetwork net, string url, string file, string name, Action<string> status, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallLimit);
            status($"{name}: connecting");
            try
            {
                await net.DownloadAsync(url, file, stall.Token, maxBytes: 2L << 30, timeLimit: TimeSpan.FromHours(2), progress: (done, total) =>
                {
                    stall.CancelAfter(StallLimit);
                    if (total is > 0) SetProgress(name, 0.9 * done / total.Value);
                    status(total is > 0 ? $"{name}: downloading {done * 100 / total}% ({done / 1048576} of {total / 1048576} MB)" : $"{name}: downloading {done / 1048576} MB");
                });
                SetProgress(name, 0.9);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < DownloadAttempts && ex is HttpRequestException or IOException or OperationCanceledException)
            {
                EngineStore.Log($"{name}: download attempt {attempt} of {DownloadAttempts} stopped ({ex.GetType().Name}: {ex.Message}); starting it again.");
                status($"{name}: the connection dropped; trying again");
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
            }
        }
    }

    /// <summary>A virus scanner may hold freshly unpacked files for a moment, which refuses the folder move.</summary>
    private static async Task MoveAsync(string from, string to, CancellationToken ct)
    {
        var root = Path.GetFullPath(EngineStore.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(from).StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Path.GetFullPath(to).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Browser installation paths must stay inside the engines folder.");
        for (var attempt = 1; ; attempt++)
            try
            {
                if (Directory.Exists(to)) Directory.Delete(to, true);
                Directory.Move(from, to);
                return;
            }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException) { await Task.Delay(1000, ct); }
    }

    private static void Clean(string file, string folder)
    {
        UpdateNetwork.DeleteQuietly(file);
        if (Directory.Exists(folder)) try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* removed by the next pass */ }
    }

    private static string Explain(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } code } => $"The download server answered {(int)code}.",
        HttpRequestException or OperationCanceledException => "The download did not complete. Check this computer's internet connection.",
        InvalidDataException => "The download was incomplete. Choose Install again.",
        UnauthorizedAccessException => "Windows refused access to AutoWeaver's engines folder.",
        IOException io when (io.HResult & 0xFFFF) is 112 or 39 => "There is not enough free disk space (about 2 GB is needed).",
        _ => ex.Message,
    };
}
