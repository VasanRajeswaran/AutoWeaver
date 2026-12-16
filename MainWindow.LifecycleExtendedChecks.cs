using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// --browser-lifecycle-extended-check: the final verification of the browser lifecycle. Isolated data and local test
/// sites only; real input is never used (browser input only); AutoWeaver's own processes only.
///   S. scheduled Studio runs through the real scheduler path (success, failure, cancellation, pause, concurrent activity);
///   R. protected routes survive browser restarts and an unavailable route never falls back to Direct;
///   N. 1,000 start → use → release cycles with failures injected during start, navigation and release;
///   F. a fresh installation's first launch (run last: it uses the isolated data folder's own browser profile).
/// </summary>
public partial class MainWindow
{
    internal static async Task CheckBrowserLifecycleExtendedAsync(string file, int cycles)
    {
        var lines = new List<string> { "INFO · isolated data, local test sites and local test proxies only; browser input only (the real mouse is never used); AutoWeaver-owned processes only." };
        var ok = true;
        void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {name} · {detail}"); File.WriteAllLines(file, lines); }
        static string Or(string s) => s.Length == 0 ? "no change" : s;
        void Metric(string text) { lines.Add("METRIC · " + text); File.WriteAllLines(file, lines); }
        using var self = Process.GetCurrentProcess();
        await using var site = new MonitoringChecks.TestSite();
        var port = new Uri(site.Url).Port;
        var target = $"http://{NetworkProfileChecks.TargetName}:{port}/";   // resolvable only through a test proxy
        Environment.SetEnvironmentVariable("AW_TEST_IPCHECK_URL", target + "ip");
        using var proxy = new NetworkProfileChecks.TestProxy("socks5", "sched-user", "sched-pass", port);
        string[] traced = ["amsi.dll", "MpOav.dll", "wbemprox.dll", "fastprox.dll", "wbemcomn.dll", "userenv.dll"];
        var loadedAtStart = self.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).Where(n => traced.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
        var tracing = DllLoadTrace.Start(traced);
        UiDialog.SuppressForChecks = true;   // failures shown to a person as dialogs are recorded instead (injected failures)

        // ------------------------------------------------------------ F. fresh installation (the isolated data folder has no settings or profile yet)
        try
        {
            var settingsFile = new BrowserSettingsStore().FilePath;
            var profile = Path.Combine(AppPaths.DataRoot, "BrowserProfile");
            // Test isolation seeds the isolated data folder with a read-only copy of the owner's browser settings (for the
            // VPN checks). A fresh installation has none: that isolated copy is moved aside (the real file is never touched).
            if (TestIsolation.Active && File.Exists(settingsFile) && !Directory.Exists(profile)
                && Path.GetFullPath(settingsFile).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                File.Move(settingsFile, settingsFile + ".seeded-copy", overwrite: true);
            if (File.Exists(settingsFile) || Directory.Exists(profile)) { Result("F. Fresh installation", false, $"the isolated data folder is not fresh: settings file {File.Exists(settingsFile)}, profile {Directory.Exists(profile)} ({AppPaths.DataRoot})"); }
            else
            {
                var first = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, FirstRunForChecks = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
                try
                {
                    var t = Stopwatch.StartNew();
                    first.Show();
                    await Until(() => first._ready, 60);
                    var readyMs = t.ElapsedMilliseconds;
                    var life = first.StudioLifecycle;
                    var released = await Until(() => life.State == BrowserLifecycleState.Stopped && Studio().Processes == 0, 20);
                    var saved = new BrowserSettingsStore().Load("");
                    var seeded = File.Exists(Path.Combine(profile, "EBWebView", "Local State"));
                    Result("F1. First launch: the browser starts once to create the user-agent presets and the profile, then is released",
                        life.Starts == 1 && released && saved.RuntimeDefaultUserAgent.Contains("Edg/", StringComparison.Ordinal) && saved.Profiles.Count > 0 && seeded,
                        $"ready in {readyMs} ms; starts {life.Starts}; released {released}; default user agent {(saved.RuntimeDefaultUserAgent.Length > 0 ? "saved" : "MISSING")}; presets {saved.Profiles.Count}; profile seeded {seeded}");
                    first._engine.Proxy.UseDirect();
                    first.AddressBox.Text = site.Url + "searchform"; await first.NavigateFromAddress();
                    var reopened = first._engine.CurrentUrl.Contains("searchform", StringComparison.Ordinal);
                    await first.ClosePageAsync();
                    Result("F2. After the first launch the browser starts again on demand and is released again (no restart of AutoWeaver)", reopened && await Until(() => Studio().Processes == 0, 20) && life.Starts == 2,
                        $"page opened {reopened}; starts {life.Starts}, stops {life.Stops}");
                }
                finally { first.Close(); }
                await Until(() => Studio().Processes == 0, 20);
                // F3: the next launch (settings exist now) starts no browser.
                var second = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, FirstRunForChecks = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
                try
                {
                    second.Show(); await Until(() => second._ready, 30); await Task.Delay(3000);
                    Result("F3. The next launch starts no browser", second.StudioLifecycle.Starts == 0 && Studio().Processes == 0, $"starts {second.StudioLifecycle.Starts}, processes {Studio().Processes}");
                }
                finally { second.Close(); }
                // F4: closing AutoWeaver while the first-launch browser is still starting leaves no browser behind.
                File.Delete(settingsFile);
                var cancelled = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, FirstRunForChecks = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
                cancelled.Show();
                await Until(() => cancelled.StudioLifecycle?.State == BrowserLifecycleState.Starting, 10);
                await Task.Delay(150);
                cancelled.Close();
                var clean = await Until(() => Studio().Processes == 0, 30);
                Result("F4. Closing AutoWeaver while its first browser is starting leaves no browser process", clean, $"processes {Studio().Processes}");
            }
        }
        catch (Exception ex) { Result("Fresh installation checks could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        await Until(() => Studio().Processes == 0, 20);

        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, LazyBrowserForChecks = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            await Until(() => window._ready, 30);
            var life = window.StudioLifecycle;
            window._browserSettings.MouseMode = MouseModes.BrowserOnly;   // never the real mouse

            // ------------------------------------------------------------ S. scheduled Studio runs
            var networkStore = new NetworkProfileStore();
            var profile = new NetworkProfile { Name = "Scheduled test proxy", Type = "socks5", Host = "127.0.0.1", Port = proxy.Port, Username = "sched-user" };
            networkStore.SetPassword(profile, "sched-pass");
            networkStore.Save(new NetworkSettings { Profiles = { profile } });
            async Task<(WorkflowSchedule Schedule, ScheduledRun Run)> Scheduled(string name, params WorkflowStep[] steps)
            {
                var flow = new Workflow { Name = name, StartUrl = target + "searchform", NetworkProfileId = profile.Id, Steps = new ObservableCollection<WorkflowStep>(steps) };
                window._store.Save(flow);
                // Planned and claimed by AutoWeaver's own scheduler, exactly as a real due run (a fixed time two minutes ahead).
                var times = ScheduleStore.ParseFixedTimes(new[] { DateTime.Now.AddMinutes(2).ToString("HH:mm") });
                var schedule = new WorkflowSchedule { WorkflowId = flow.Id, WorkflowName = name, Enabled = true, Unattended = false, Retries = 0, Mode = "fixed", RunsPerDay = 1,
                    FixedTimes = times.Select(x => x.ToString("HH:mm")).ToList() };
                (schedule.StartTime, schedule.EndTime) = ScheduleStore.FixedWindow(times);
                window._scheduler.EnsurePlan(schedule, DateTimeOffset.Now);
                var run = window._scheduler.ClaimDue(schedule, schedule.Slots[0].DueAt) ?? throw new InvalidOperationException("The scheduler did not release the test run.");
                ScheduleStore.Validate(schedule);
                window._schedules.Add(schedule);
                await Task.CompletedTask;
                return (schedule, run);
            }
            WorkflowStep Fill(string value) => new() { Kind = "fill", Label = "Search box", Selector = "#q", Value = value, TimeoutMs = 8000, DelayMs = 0 };
            WorkflowStep Wait(int ms) => new() { Kind = "wait", Label = "Wait", DelayMs = ms };
            async Task<bool> Released() => await Until(() => Studio().Processes == 0 && life.State == BrowserLifecycleState.Stopped, 20);

            // S1: success — starts the browser when due, runs through the scheduled connection, releases everything after.
            var proxied = proxy.Targets.Count;
            var s1 = await Scheduled("Scheduled success", Fill("scheduled"), Wait(300));
            var startsBefore = life.Starts;
            var t = Stopwatch.StartNew();
            await window.RunScheduledAsync(s1.Schedule, s1.Run);
            var runMs = t.ElapsedMilliseconds;
            var released = await Released();
            Result("S1. A due Studio schedule starts the browser, runs through its connection, and every browser process exits after", s1.Run.Status == ScheduledRunStatus.Succeeded && life.Starts == startsBefore + 1 && released && proxy.Targets.Count > proxied,
                $"run {s1.Run.Status} in {runMs} ms; browser starts +{life.Starts - startsBefore}; released {released} ({t.ElapsedMilliseconds - runMs} ms after the run); proxy requests +{proxy.Targets.Count - proxied}");

            // S2: failure — recorded as failed; the browser is released.
            var s2 = await Scheduled("Scheduled failure", new WorkflowStep { Kind = "click", Label = "Missing", Selector = "#does-not-exist", TimeoutMs = 1500, DelayMs = 0 });
            await window.RunScheduledAsync(s2.Schedule, s2.Run);
            Result("S2. A failed scheduled run is recorded as failed and releases the browser", s2.Run.Status == ScheduledRunStatus.Failed && await Released(), $"run {s2.Run.Status}: {s2.Run.Message}; state {life.State}");

            // S3: cancellation — stopped mid-run; recorded; released.
            var s3 = await Scheduled("Scheduled cancel", Fill("x"), Wait(20000));
            var s3Task = window.RunScheduledAsync(s3.Schedule, s3.Run);
            await Until(() => window._running && Studio().Processes > 0, 20); await Task.Delay(2500);
            window._runCancellation?.Cancel();
            await s3Task;
            Result("S3. A cancelled scheduled run stops, is recorded, and releases the browser", s3.Run.Status == ScheduledRunStatus.Cancelled && await Released(), $"run {s3.Run.Status}; state {life.State}");

            // S4: pause and concurrent activity — nothing releases the browser of a running or paused scheduled run.
            var s4 = await Scheduled("Scheduled pause", Fill("before pause"), Wait(4000), Fill("after resume"));
            var s4Task = window.RunScheduledAsync(s4.Schedule, s4.Run);
            await Until(() => window._running && Studio().Processes > 0, 20);
            for (var w = 0; w < 100 && await window._engine.ExecuteScriptAsync("document.querySelector('#q') && document.querySelector('#q').value") != "\"before pause\""; w++) await Task.Delay(50);
            window._engine.Pause(); window.UpdateControls();
            await window.ClosePageAsync();                                   // refused while a run is in progress
            await life.ReleaseIfUnusedAsync("check", immediately: true);     // no release while held
            // A Background run at the same time: its own browser and profile.
            var root = Path.Combine(AppPaths.DataRoot, "extended-background");
            using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseDirect();
            var background = new PlaywrightWorkflowRunner().RunAsync(new Workflow { Name = "Concurrent background", ExecutionMode = "background", StartUrl = site.Url + "searchform",
                Steps = new() { Fill("background") } }, new ReplayOptions(), new BackgroundBrowserOptions { ProfileDirectory = Path.Combine(root, "p"), ArtifactsDirectory = Path.Combine(root, "a"), ProxyServer = gateway.ProxyUri, Headless = true }, CancellationToken.None);
            await Task.Delay(2000);
            var whilePaused = Studio(); var pausedState = life.State;
            var value = await window._engine.ExecuteScriptAsync("document.querySelector('#q').value");
            window._engine.Resume(); window.UpdateControls();
            await s4Task; await background;
            Result("S4. A paused scheduled run keeps its browser and page through Close page, a forced release attempt and a concurrent Background run; it completes",
                whilePaused.Processes > 0 && pausedState == BrowserLifecycleState.Paused && value == "\"before pause\"" && s4.Run.Status == ScheduledRunStatus.Succeeded,
                $"while paused: {whilePaused.Processes} processes, state {pausedState}, field {value}; run {s4.Run.Status}");
            Result("S4. After the scheduled and the Background run: no Studio or Background browser process remains", await Released() && await Until(() => Background().Processes == 0, 20),
                $"Studio {Studio().Processes}, Background {Background().Processes}");

            // ------------------------------------------------------------ R. protected routes across restarts
            async Task Open(string url) { window.AddressBox.Text = url; await window.NavigateFromAddress(); }
            async Task Close() { await window.ClosePageAsync(); await Released(); }
            // R1: a proxy route in force before a release is in force after the restart (the page is reachable only through it).
            window._engine.Proxy.UseUpstream(new("socks5", "127.0.0.1", proxy.Port, "sched-user", "sched-pass"));
            await Open(target + "searchform"); var firstOk = window._engine.CurrentUrl.Contains("searchform", StringComparison.Ordinal);
            await Close();
            var modeAfterRelease = window._engine.Proxy.Mode;
            var before = proxy.Targets.Count;
            await Open(target + "search?q=after-restart");
            var secondOk = window._engine.CurrentUrl.Contains("after-restart", StringComparison.Ordinal);
            Result("R1. A proxy route stays in force across a browser release and restart (never reset to Direct)",
                firstOk && secondOk && modeAfterRelease == BrowserProxyMode.Upstream && window._engine.Proxy.Mode == BrowserProxyMode.Upstream && proxy.Targets.Count > before,
                $"route after release {modeAfterRelease}, after restart {window._engine.Proxy.Mode}; page through the proxy before/after: {firstOk}/{secondOk}");
            await Close();
            // R2: an unavailable protected route: the browser cannot reach the site another way.
            var siteRequests = site.Requests.Count;
            window._engine.Proxy.UseUpstream(new("socks5", "127.0.0.1", 9, "nobody", "none"));   // nothing listens on port 9
            await Open(site.Url + "searchform?direct-bypass-attempt");
            await Task.Delay(1500);
            var bypassed = site.Requests.Skip(siteRequests).Any(r => r.Contains("direct-bypass-attempt", StringComparison.Ordinal));
            Result("R2. With the protected route unavailable, the restarted browser cannot reach the site directly (fail-closed)", !bypassed && window._engine.Proxy.Mode == BrowserProxyMode.Upstream,
                $"site saw the request directly: {bypassed}; route {window._engine.Proxy.Mode}");
            await Close();
            // R3: Blocked stays blocked across a restart.
            window._engine.Proxy.Block();
            siteRequests = site.Requests.Count;
            await Open(site.Url + "searchform?blocked-attempt"); await Task.Delay(1000);
            var leaked = site.Requests.Skip(siteRequests).Any(r => r.Contains("blocked-attempt", StringComparison.Ordinal));
            Result("R3. A blocked route stays blocked when the browser restarts", !leaked && window._engine.Proxy.Mode == BrowserProxyMode.Blocked, $"site reached: {leaked}; route {window._engine.Proxy.Mode}");
            await Close();
            // R4: a VPN-style SOCKS route (as the browsing VPN uses) survives a restart.
            using var tunnel = new NetworkProfileChecks.TestProxy("socks5", null, null, port);
            window._engine.Proxy.UseSocks5(tunnel.Port);
            await Open(target + "searchform"); await Close();
            var tunnelBefore = tunnel.Targets.Count;
            await Open(target + "search?q=vpn-route");
            Result("R4. A VPN (SOCKS) route survives a browser restart", window._engine.Proxy.Mode == BrowserProxyMode.Socks5 && tunnel.Targets.Count > tunnelBefore && window._engine.CurrentUrl.Contains("vpn-route", StringComparison.Ordinal),
                $"route {window._engine.Proxy.Mode}; tunnel requests +{tunnel.Targets.Count - tunnelBefore}");
            await Close();
            window._engine.Proxy.UseDirect();

            // ------------------------------------------------------------ N. extended cycles with injected failures
            var runtime = EngineBootstrap.WebView2Folder;
            var startMs = new List<long>(); var stopMs = new List<long>(); var leftovers = 0; var injected = new Dictionary<string, int>(); var recovered = new Dictionary<string, int>();
            Dictionary<string, int> census0 = new(); Dictionary<Guid, int> etw0 = new(); Dictionary<string, int> named0 = new(); long handles0 = 0, private0 = 0; var cpu0 = TimeSpan.Zero; var samples = new List<string>();
            var clock = Stopwatch.StartNew(); var wholeCycles = Stopwatch.StartNew();
            for (var i = 1; i <= cycles; i++)
            {
                if (i % 100 == 0)
                {
                    // A start that fails (the runtime is missing), then recovery with the real runtime.
                    injected["start failure"] = injected.GetValueOrDefault("start failure") + 1;
                    EngineBootstrap.OverrideWebView2FolderForChecks(Path.Combine(AppPaths.DataRoot, "missing-runtime"));
                    window.AddressBox.Text = site.Url + "searchform";
                    await window.NavigateFromAddress();   // the Guard reports the failure; nothing is left running
                    var faulted = life.State == BrowserLifecycleState.Faulted && Studio().Processes == 0;
                    EngineBootstrap.OverrideWebView2FolderForChecks(runtime);
                    t.Restart(); await Open(site.Url + "searchform");
                    if (faulted && window._engine.CurrentUrl.Contains("searchform", StringComparison.Ordinal)) recovered["start failure"] = recovered.GetValueOrDefault("start failure") + 1;
                }
                else if (i % 50 == 0)
                {
                    // Navigation to an address that refuses connections: an error page, then Close page.
                    injected["navigation failure"] = injected.GetValueOrDefault("navigation failure") + 1;
                    t.Restart(); await Open(site.Url + "searchform");
                    var core = window.Browser.CoreWebView2; var failedNavigation = false;
                    EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs> failed = (_, e) => { if (!e.IsSuccess) failedNavigation = true; };
                    core.NavigationCompleted += failed;
                    try { await Open("http://127.0.0.1:9/unreachable"); await Until(() => failedNavigation, 5); }
                    finally { core.NavigationCompleted -= failed; }
                    await Open(site.Url + "searchform");
                    if (failedNavigation && window._engine.CurrentUrl.Contains("searchform")) recovered["navigation failure"] = recovered.GetValueOrDefault("navigation failure") + 1;
                }
                else if (i % 25 == 0)
                {
                    // Release while a page is still loading (the page answers after 3 s).
                    injected["release during load"] = injected.GetValueOrDefault("release during load") + 1;
                    t.Restart(); await Open(site.Url + "searchform");
                    window.AddressBox.Text = site.Url + "slow";
                    var requestsBefore = site.Requests.Count(r => r == "/slow");
                    var loading = window.NavigateFromAddress();
                    var slowStarted = await Until(() => site.Requests.Count(r => r == "/slow") > requestsBefore, 2);
                    var interrupted = slowStarted && !loading.IsCompleted;
                    await window.ClosePageAsync();
                    await loading;
                    if (await Released() && interrupted) recovered["release during load"] = recovered.GetValueOrDefault("release during load") + 1;
                }
                else { t.Restart(); await Open(site.Url + (i % 2 == 0 ? "searchform" : "search?q=c" + i)); }
                if (i % 25 == 0)
                {
                    long childrenPrivate = 0; var childrenHandles = 0; var childrenThreads = 0; var children = 0;
                    foreach (var child in NetworkProbe.Descendants())
                        try { using var process = Process.GetProcessById(child.Id); childrenPrivate += process.PrivateMemorySize64; childrenHandles += process.HandleCount; childrenThreads += process.Threads.Count; children++; }
                        catch (ArgumentException) { } catch (InvalidOperationException) { }
                    self.Refresh();
                    Metric($"N. live #{i}: host private {self.PrivateMemorySize64 / 1048576d:F1} MB, managed {GC.GetTotalMemory(false) / 1048576d:F1} MB, handles {self.HandleCount}, threads {self.Threads.Count}; children {children}, private {childrenPrivate / 1048576d:F1} MB, handles {childrenHandles}, threads {childrenThreads}; total private {(self.PrivateMemorySize64 + childrenPrivate) / 1048576d:F1} MB");
                }
                startMs.Add(t.ElapsedMilliseconds);
                t.Restart(); await window.ClosePageAsync();
                if (!await Released()) leftovers++;
                stopMs.Add(t.ElapsedMilliseconds);
                if (i == 10) { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); self.Refresh(); handles0 = self.HandleCount; private0 = self.PrivateMemorySize64; census0 = HandleCensus.ByType(); etw0 = HandleCensus.EtwProviders(); named0 = HandleCensus.Named(); cpu0 = self.TotalProcessorTime; clock.Restart(); }
                if (i % 100 == 0)
                {
                    self.Refresh();
                    samples.Add($"#{i}: handles {self.HandleCount}, private {self.PrivateMemorySize64 / 1048576} MB, threads {self.Threads.Count}, browser processes {Studio().Processes}");
                }
            }
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); self.Refresh();
            var cpu = (self.TotalProcessorTime - cpu0).TotalMilliseconds / clock.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100;
            var handles1 = self.HandleCount; var private1 = self.PrivateMemorySize64; var census1 = HandleCensus.ByType(); var etw1 = HandleCensus.EtwProviders(); var named1 = HandleCensus.Named(); var providerName = HandleCensus.ProviderNames();
            startMs.Sort(); stopMs.Sort();
            Metric($"N. {cycles} cycles in {clock.Elapsed.TotalMinutes:0.0} min · start + page median {startMs[startMs.Count / 2]} ms, 95th {startMs[(int)(startMs.Count * 0.95)]} ms, max {startMs[^1]} ms · release until every process exited median {stopMs[stopMs.Count / 2]} ms, 95th {stopMs[(int)(stopMs.Count * 0.95)]} ms, max {stopMs[^1]} ms · AutoWeaver CPU {cpu:0.00}% of all cores");
            Metric($"N. from cycle 10 to {cycles} (after collection): handles {handles1 - handles0:+0;-0;0} ({(handles1 - handles0) / (double)(cycles - 10):+0.000;-0.000;0} per cycle), private {(private1 - private0) / 1048576.0:+0.0;-0.0;0} MB · by type: {HandleCensus.Difference(census0, census1)}");
            Metric($"N. ETW providers registered by this process, cycle 10 to {cycles} · {Or(HandleCensus.Difference(etw0, etw1, providerName))} · File/Key handles by name · {Or(HandleCensus.Difference(named0, named1))}");
            Metric("N. samples · " + string.Join("; ", samples));
            Metric("N. injected failures (recovered/injected) · " + string.Join(", ", injected.Select(k => $"{k.Key} {recovered.GetValueOrDefault(k.Key)}/{k.Value}")));
            Metric($"N. full cycle interval {wholeCycles.Elapsed.TotalMinutes:0.0} minutes; latency/CPU interval above excludes the first ten warm-up cycles.");
            if (cycles < 100) Metric("UNTESTED: not all periodic failure branches execute below 100 cycles.");
            Result($"N. {cycles} cycles: every browser exits each time, all reached failure branches recover, no lease or browser left",
                leftovers == 0 && injected.All(k => recovered.GetValueOrDefault(k.Key) == k.Value) && life.Leases == 0 && Studio().Processes == 0 && (handles1 - handles0) / (double)(cycles - 10) < 0.5 && (private1 - private0) / 1048576.0 < 80,
                $"cycles with a browser left: {leftovers}; starts {life.Starts}, stops {life.Stops}; leases {life.Leases}");
            // Idle: the same counts after 120 s without activity.
            await Task.Delay(TimeSpan.FromSeconds(120));
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); self.Refresh();
            Metric($"N. after 120 s idle: handles {self.HandleCount - handles0:+0;-0;0} vs cycle 10 ({self.HandleCount - handles1:+0;-0;0} vs the end of the cycles), private {(self.PrivateMemorySize64 - private0) / 1048576.0:+0.0;-0.0;0} MB · by type vs the end: {HandleCensus.Difference(census1, HandleCensus.ByType())}");
            Metric($"N. after 120 s idle, ETW providers vs cycle 10 · {Or(HandleCensus.Difference(etw0, HandleCensus.EtwProviders(), providerName))} · File/Key vs cycle 10 · {Or(HandleCensus.Difference(named0, HandleCensus.Named()))}");
        }
        catch (Exception ex) { Result("Extended lifecycle checks could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        finally { window.Close(); }
        await Until(() => Studio().Processes == 0, 20);


        DllLoadTrace.Stop();
        lines.Add($"INFO · DLL load trace ({string.Join(", ", traced)}): tracing {(tracing ? "on" : "unavailable")}; already loaded at start: {(loadedAtStart.Count == 0 ? "none" : string.Join(", ", loadedAtStart))}");
        lines.AddRange(DllLoadTrace.Report().Select(l => "TRACE · " + l));
        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}");
        await File.WriteAllLinesAsync(file, lines);
    }
}
