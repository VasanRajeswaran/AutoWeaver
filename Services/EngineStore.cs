using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;

namespace AutoWeaver.Services;

public sealed class EngineRecord
{
    public string Version { get; set; } = "";
    /// <summary>The folder (Patchright: holds Microsoft.Playwright.dll and .playwright) or the executable (browser).</summary>
    public string Path { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string Source { get; set; } = "";
    public string? Commit { get; set; }
    public string? Sha512 { get; set; }
    public string? NodeVersion { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public string Tests { get; set; } = "";
}

public sealed class EngineHistoryEntry
{
    public DateTimeOffset At { get; set; }
    public string Component { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>activated, rejected, rolled back, failed, up to date.</summary>
    public string Result { get; set; } = "";
    public string Reason { get; set; } = "";
    /// <summary>The AutoWeaver build that recorded this entry (a rejection blocks automatic retries only for that build).</summary>
    public string AppVersion { get; set; } = "";
}

public sealed class EngineComponentState
{
    public EngineRecord? Active { get; set; }
    public EngineRecord? Previous { get; set; }
    public string? LatestSeen { get; set; }
    public DateTimeOffset? LastSuccess { get; set; }
    /// <summary>When a newer stable release than the active one was first seen (null while current): the age warning.</summary>
    public DateTimeOffset? NewerSince { get; set; }
    /// <summary>Since when the official release list could not be read (null while it can).</summary>
    public DateTimeOffset? DiscoveryFailedSince { get; set; }
    /// <summary>A warning to show, for example an outdated browser whose newer release failed its tests.</summary>
    public string? Warning { get; set; }
}

/// <summary>The compatibility manifest: what is active, what came before, and what happened.</summary>
public sealed class EngineManifest
{
    public string AutoWeaverVersion { get; set; } = "";
    public Dictionary<string, EngineComponentState> Components { get; set; } = new(StringComparer.Ordinal);
    public List<EngineHistoryEntry> History { get; set; } = new();
    /// <summary>Opt-in: look for newer browsers daily and test them here before use. Off by default since 0.20.26 (a new name, so
    /// the old setting, which was on for everyone, is not carried over): Install puts in the versions the release was tested with.</summary>
    public bool TestNewerVersions { get; set; }
    /// <summary>"private" (Chrome for Testing, the default once verified) or "edge" (the installed Microsoft Edge).</summary>
    public string BackgroundBrowser { get; set; } = "private";
    /// <summary>"fixed" (AutoWeaver's private WebView2 runtime, the default once verified) or "evergreen" (the shared system runtime).</summary>
    public string StudioRuntime { get; set; } = "fixed";
    /// <summary>"off" (default until production approval) or "required": protected browsers start only when their firewall rules are verified.</summary>
    public string FirewallEnforcement { get; set; } = "off";
    public DateTimeOffset? LastCheck { get; set; }
    public string? LatestEdgeStable { get; set; }
    public EngineComponentState Component(string name) => Components.TryGetValue(name, out var state) ? state : Components[name] = new();
}

/// <summary>
/// Versioned engine folders under %LOCALAPPDATA%\AutoWeaver\Engines (AW_ENGINES_DIR for tests), the manifest, the
/// update lock, per-process leases (a version in use is never deleted) and atomic activation and rollback.
/// </summary>
public static class EngineStore
{
    public const string Patchright = "patchright", Browser = "browser", WebView2 = "webview2";
    /// <summary>The real engines folder of this Windows account (a test process never uses it; see <see cref="TestIsolation"/>).</summary>
    public static string RealRoot => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPaths.FolderName, "Engines");
    public static string Root => TestIsolation.EnginesFolder(RealRoot);
    private static string ManifestPath => System.IO.Path.Combine(Root, "manifest.json");
    public static string LogPath => System.IO.Path.Combine(Root, "update.log");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static EngineManifest Load() => Load(out _);

    /// <summary><paramref name="unreadable"/> is true when a manifest exists but could not be read: callers that
    /// decide on protection must then assume the strictest setting (see FirewallEnforcement.Required).</summary>
    public static EngineManifest Load(out bool unreadable)
    {
        unreadable = false;
        try { return File.Exists(ManifestPath) ? JsonSerializer.Deserialize<EngineManifest>(File.ReadAllText(ManifestPath)) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { unreadable = true; return new(); }
    }

    /// <summary>Atomic: a reader sees the old manifest or the new one, never half of it.</summary>
    public static void Save(EngineManifest manifest)
    {
        RefuseReadOnly("save the engines manifest");
        Directory.CreateDirectory(Root);
        manifest.AutoWeaverVersion = typeof(EngineStore).Assembly.GetName().Version?.ToString() ?? "";
        if (manifest.History.Count > 200) manifest.History.RemoveRange(0, manifest.History.Count - 200);
        var temp = ManifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(manifest, Json));
        File.Move(temp, ManifestPath, true);
    }

    public static void Log(string message)
    {
        if (TestIsolation.EnginesReadOnly) return;
        try { BoundedLog.Append(LogPath, DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message); } catch { }
    }

    /// <summary>One updater at a time (across processes). Null when another update is running.</summary>
    public static IDisposable? TryLock()
    {
        RefuseReadOnly("take the update lock");
        Directory.CreateDirectory(Root);
        try { return new FileStream(System.IO.Path.Combine(Root, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { return null; }
    }
    public static bool UpdateRunning { get { try { using var l = TryLock(); return l == null; } catch { return false; } } }

    /// <summary>Records which engine folders this process uses; removed when the process ends (checked by id).</summary>
    public static void LeaseCurrent(params string?[] paths)
    {
        if (TestIsolation.EnginesReadOnly) return;   // a read-only check leaves the installed engines folder byte-for-byte unchanged
        try
        {
            var dir = System.IO.Path.Combine(Root, "leases"); Directory.CreateDirectory(dir);
            File.WriteAllLines(System.IO.Path.Combine(dir, Environment.ProcessId + ".txt"), paths.Where(p => !string.IsNullOrEmpty(p))!);
        }
        catch { }
    }
    private static HashSet<string> LeasedPaths()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dir = System.IO.Path.Combine(Root, "leases");
        if (!Directory.Exists(dir)) return used;
        foreach (var file in Directory.GetFiles(dir, "*.txt"))
        {
            var alive = int.TryParse(System.IO.Path.GetFileNameWithoutExtension(file), out var pid) && ProcessAlive(pid);
            if (!alive) { try { File.Delete(file); } catch { } continue; }
            foreach (var line in File.ReadAllLines(file)) used.Add(line);
        }
        return used;
    }
    private static bool ProcessAlive(int pid) { try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch { return false; } }

    /// <summary>The new version becomes active, the old one previous (kept for rollback), atomically.</summary>
    public static void Activate(EngineManifest manifest, string component, EngineRecord record)
    {
        var state = manifest.Component(component);
        record.ActivatedAt = DateTimeOffset.UtcNow;
        if (state.Active != null && !string.Equals(state.Active.Path, record.Path, StringComparison.OrdinalIgnoreCase)) state.Previous = state.Active;
        state.Active = record; state.LastSuccess = record.ActivatedAt;
        manifest.History.Add(new() { At = DateTimeOffset.UtcNow, Component = component, Version = record.Version, Result = "activated", Reason = record.Tests });
        Save(manifest);
        Log($"{component} {record.Version} activated.");
    }

    public static bool Rollback(string component, string reason)
    {
        using var lease = TryLock();
        if (lease == null) return false;
        var manifest = Load(); var state = manifest.Component(component);
        if (state.Previous == null || !Exists(state.Previous)) return false;
        (state.Active, state.Previous) = (state.Previous, state.Active);
        manifest.History.Add(new() { At = DateTimeOffset.UtcNow, Component = component, Version = state.Active!.Version, Result = "rolled back", Reason = reason });
        Save(manifest);
        Log($"{component} rolled back to {state.Active.Version}: {reason}");
        return true;
    }

    public static bool Exists(EngineRecord record) => File.Exists(record.Path) || Directory.Exists(record.Path)
        && (File.Exists(System.IO.Path.Combine(record.Path, "Microsoft.Playwright.dll")) || File.Exists(System.IO.Path.Combine(record.Path, "msedgewebview2.exe")));

    /// <summary>Deletes versions that are neither active, previous, nor in use by a running process; and interrupted staging.</summary>
    /// <summary>A check using the installed engines read-only may start them, never change them.</summary>
    private static void RefuseReadOnly(string what)
    {
        if (TestIsolation.EnginesReadOnly) throw new InvalidOperationException($"Refused: the installed engines are in read-only use by a check (tried to {what}).");
    }

    public static void Collect(EngineManifest manifest)
    {
        RefuseReadOnly("delete unused versions");
        var keep = manifest.Components.Values.SelectMany(s => new[] { s.Active?.Path, s.Previous?.Path }).Where(p => p != null).Select(p => p!).ToList();
        var leased = LeasedPaths();
        foreach (var component in new[] { Patchright, Browser, WebView2 })
        {
            var dir = System.IO.Path.Combine(Root, component);
            if (!Directory.Exists(dir)) continue;
            foreach (var version in Directory.GetDirectories(dir))
            {
                var name = System.IO.Path.GetFileName(version);
                var staging = name.StartsWith(".staging", StringComparison.Ordinal);
                bool Inside(string p) => p.StartsWith(version + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || string.Equals(p, version, StringComparison.OrdinalIgnoreCase);
                if (!staging && (keep.Any(Inside) || leased.Any(Inside))) continue;
                if (staging && Directory.GetLastWriteTimeUtc(version) > DateTime.UtcNow.AddHours(-6) && UpdateRunning) continue;
                try { Directory.Delete(version, true); Log($"Removed {(staging ? "interrupted staging" : "unused version")} {component}/{name}."); } catch { }
            }
        }
        // Downloads of an update pass that was interrupted (the app closed or the PC restarted mid-download).
        if (Directory.Exists(Root))
            foreach (var partial in Directory.GetFiles(Root, ".download-*"))
            {
                if (File.GetLastWriteTimeUtc(partial) > DateTime.UtcNow.AddHours(-6) && UpdateRunning) continue;
                try { File.Delete(partial); Log("Removed an interrupted download " + System.IO.Path.GetFileName(partial) + "."); } catch { }
            }
    }
}

/// <summary>
/// Runs before anything else in AutoWeaver (module initializer): points this process at the active, verified
/// Patchright engine (driver via PLAYWRIGHT_DRIVER_SEARCH_PATH, managed library preloaded from its versioned folder)
/// and the active private browser. The update test gate sets AW_ENGINE_PATCHRIGHT / AW_ENGINE_BROWSER to try a staged
/// version in a separate process. With nothing installed, the copy bundled with the app is used, as before.
/// </summary>
public static class EngineBootstrap
{
    public static string? PatchrightVersion { get; private set; }
    public static string? PatchrightPath { get; private set; }
    public static string? BrowserExecutable { get; private set; }
    public static string? BrowserVersion { get; private set; }
    public static string BrowserChoice { get; private set; } = "private";
    /// <summary>The private fixed-version WebView2 runtime folder for the studio, or null for the shared Evergreen runtime.</summary>
    public static string? WebView2Folder { get; private set; }
    public static string? WebView2Version { get; private set; }
    /// <summary>Checks only: points the Studio at another runtime folder (e.g. a missing one, to make a start fail). Refused outside tests.</summary>
    internal static void OverrideWebView2FolderForChecks(string? folder)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Only test processes may change the Studio runtime folder.");
        WebView2Folder = folder;
    }
    /// <summary>Filled by the studio once its environment exists: the runtime it actually uses.</summary>
    public static string? WebView2InUse { get; set; }

#pragma warning disable CA2255 // deliberate: must run before Microsoft.Playwright is first loaded
    [ModuleInitializer]
    internal static void Initialize()
    {
        try
        {
            var manifest = EngineStore.Load();
            BrowserChoice = manifest.BackgroundBrowser;
            var patchright = Environment.GetEnvironmentVariable("AW_ENGINE_PATCHRIGHT") is { Length: > 0 } staged ? staged : manifest.Component(EngineStore.Patchright).Active?.Path;
            if (patchright != null && File.Exists(System.IO.Path.Combine(patchright, "Microsoft.Playwright.dll")) && Directory.Exists(System.IO.Path.Combine(patchright, ".playwright")))
            {
                Environment.SetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH", patchright);
                var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(System.IO.Path.Combine(patchright, "Microsoft.Playwright.dll"));
                PatchrightPath = patchright;
                PatchrightVersion = manifest.Component(EngineStore.Patchright).Active is { } a && a.Path == patchright ? a.Version : assembly.GetName().Version?.ToString();
            }
            // AW_ENGINE_BROWSER: a staged browser path, or "edge" (an explicit choice of the installed Edge, for checks).
            var browserOverride = Environment.GetEnvironmentVariable("AW_ENGINE_BROWSER");
            if (browserOverride == "edge") BrowserChoice = "edge";
            var browser = browserOverride is { Length: > 0 } and not "edge" ? browserOverride
                : BrowserChoice == "private" ? manifest.Component(EngineStore.Browser).Active?.Path : null;
            if (!string.IsNullOrEmpty(browser) && File.Exists(browser))
            {
                BrowserExecutable = browser;
                BrowserVersion = manifest.Component(EngineStore.Browser).Active is { } b && b.Path == browser ? b.Version : "staged";
            }
            var webview = Environment.GetEnvironmentVariable("AW_ENGINE_WEBVIEW2") is { } stagedWebView ? stagedWebView
                : manifest.StudioRuntime == "fixed" ? manifest.Component(EngineStore.WebView2).Active?.Path : null;
            if (!string.IsNullOrEmpty(webview) && File.Exists(System.IO.Path.Combine(webview, "msedgewebview2.exe")))
            {
                WebView2Folder = webview;
                WebView2Version = manifest.Component(EngineStore.WebView2).Active is { } w && w.Path == webview ? w.Version : "staged";
            }
            // Commands that never start an engine (the read-only preflight and preview, the firewall and kill switch
            // administration) leave the engines folder untouched: no lease.
            if (!Environment.GetCommandLineArgs().Skip(1).Any(a => a == "--server-preflight" || a.StartsWith("--kill-switch-", StringComparison.Ordinal) || a.StartsWith("--firewall-", StringComparison.Ordinal)))
                EngineStore.LeaseCurrent(PatchrightPath, BrowserExecutable, WebView2Folder);
            BrowserVpnSession.StrictMode = FirewallEnforcement.Required;
        }
        catch { /* Never stop AutoWeaver from starting: the bundled engine remains. */ }
    }
#pragma warning restore CA2255

    /// <summary>The managed Patchright library actually loaded (its file), for evidence in checks.</summary>
    public static string LoadedLibrary()
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Microsoft.Playwright");
        return loaded?.Location ?? "(not loaded yet)";
    }
    public static string Describe() => $"Patchright {(PatchrightPath == null ? "bundled with the app" : PatchrightVersion + " from " + PatchrightPath)}; background browser {(BrowserExecutable != null ? "private " + BrowserVersion + " (" + BrowserExecutable + ")" : BrowserChoice == "edge" ? "installed Microsoft Edge (explicit choice; NOT isolated)" : "private browser not installed yet")}; studio WebView2 {(WebView2Folder == null ? "shared Evergreen runtime" : "private " + WebView2Version + " (" + WebView2Folder + ")")}{(WebView2InUse != null ? ", in use: " + WebView2InUse : "")}";

    /// <summary>
    /// The background browser policy: the verified private browser, or the installed Edge only when explicitly chosen
    /// (never as a silent fallback), and never when firewall enforcement is required (Edge cannot be isolated).
    /// </summary>
    /// <summary>
    /// Why no background run can start on this computer yet (the private browser is not installed and verified, and the
    /// installed Edge was not chosen), or null when runs can start. 0.20.6: the worker claims nothing meanwhile. Before,
    /// a scheduled run came due, every attempt was refused at once, its retries were used up within seconds, and the
    /// schedule was switched off, although nothing had run.
    /// </summary>
    public static string? BackgroundBrowserNotReady()
    {
        if (BrowserExecutable != null || BrowserChoice == "edge") return null;
        return "Waiting for the private background browser: it is not installed yet. Choose Install in Preferences › System › Browser & engine updates. Due runs start when it is ready.";
    }

    public static void RequireAllowedBackgroundBrowser()
    {
        if (BrowserExecutable != null) return;
        if (BrowserChoice != "edge")
            throw new InvalidOperationException("The private background browser is not installed yet. Choose Install in Preferences › System › Browser & engine updates. This run did not start; it never falls back to the installed Edge by itself.");
        if (FirewallEnforcement.Required())
            throw new InvalidOperationException("Firewall enforcement is required, and the installed Microsoft Edge cannot be isolated. Use the private browser. This run did not start.");
    }
    /// <summary>True when the manifest's active versions differ from those this process loaded (a newer engine was activated).</summary>
    public static bool ActiveChanged()
    {
        // A process pinned to a staged engine (the update test gate) uses it on purpose: never "restart onto the active one".
        // (Without this, the gate's worker suite restarted its worker mid-test and every new browser was rejected.)
        if (Environment.GetEnvironmentVariable("AW_ENGINE_BROWSER") is { Length: > 0 } || Environment.GetEnvironmentVariable("AW_ENGINE_PATCHRIGHT") is { Length: > 0 }) return false;
        var manifest = EngineStore.Load();
        var p = manifest.Component(EngineStore.Patchright).Active?.Path;
        var b = manifest.BackgroundBrowser == "private" ? manifest.Component(EngineStore.Browser).Active?.Path : null;
        return !string.Equals(p, PatchrightPath, StringComparison.OrdinalIgnoreCase) && p != null
            || !string.Equals(b, BrowserExecutable, StringComparison.OrdinalIgnoreCase);
    }
}
