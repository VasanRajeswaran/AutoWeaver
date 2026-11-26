using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// --browser-lifecycle-check: the browser lifecycle end to end, measured on AutoWeaver's own process tree only
/// (descendants of this process; other programs' Chrome, Edge or WebView2 processes are never counted or touched).
/// Studio (WebView2) and Background (Patchright + Chrome for Testing) are measured separately. Local test sites only.
/// </summary>
public partial class MainWindow
{
    private sealed record TreeSample(int Processes, double PrivateMb, double WorkingSetMb);

    /// <summary>AutoWeaver-owned browser processes (by name) under this process; private memory is per process (not shared pages).</summary>
    private static TreeSample OwnedTree(params string[] names)
    {
        int count = 0; long privateBytes = 0, workingSet = 0;
        foreach (var p in NetworkProbe.Descendants().Where(p => names.Any(n => p.Name.Equals(n + ".exe", StringComparison.OrdinalIgnoreCase) || p.Name.Equals(n, StringComparison.OrdinalIgnoreCase))))
        {
            try { using var process = Process.GetProcessById(p.Id); privateBytes += process.PrivateMemorySize64; workingSet += process.WorkingSet64; count++; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }   // exited meanwhile
        }
        return new(count, privateBytes / 1048576.0, workingSet / 1048576.0);
    }
    private static TreeSample Studio() => OwnedTree("msedgewebview2");
    private static TreeSample Background() => OwnedTree("chrome", "node", "msedge");

    private static async Task<bool> Until(Func<bool> condition, int seconds)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(seconds)) { if (condition()) return true; await Task.Delay(100); }
        return condition();
    }

    internal static async Task CheckBrowserLifecycleAsync(string file)
    {
        var lines = new List<string> { "INFO · counts and memory are AutoWeaver's own browser processes (descendants of the check process); private memory is summed per process (no shared pages)." };
        var ok = true;
        void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {name} · {detail}"); File.WriteAllLines(file, lines); }
        void Metric(string text) { lines.Add("METRIC · " + text); File.WriteAllLines(file, lines); }
        using var self = Process.GetCurrentProcess();
        string App() { self.Refresh(); return $"AutoWeaver process private {self.PrivateMemorySize64 / 1048576} MB, working set {self.WorkingSet64 / 1048576} MB, handles {self.HandleCount}"; }
        await using var site = new MonitoringChecks.TestSite();

        // ---- Baseline: the 0.14 behaviour (browser started at launch and kept on a blank page), same build, same PC.
        {
            var eager = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
            eager.Show();
            await Until(() => eager._ready, 30);
            await eager._engine.CloseWorkflowPageAsync(); await Task.Delay(3000);
            var tree = Studio();
            Metric($"baseline (0.14: browser kept at launch, blank page) · Studio browser processes {tree.Processes}, private {tree.PrivateMb:0} MB, working set {tree.WorkingSetMb:0} MB · {App()}");
            eager.Close();
            await Until(() => Studio().Processes == 0, 20);
        }

        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, LazyBrowserForChecks = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            var launched = Stopwatch.StartNew();
            window.Show();
            await Until(() => window._ready, 30);
            var life = window.StudioLifecycle;
            Metric($"A. Studio ready without a browser · {launched.ElapsedMilliseconds} ms · {App()}");

            // A + B: fresh start and a blank Studio over time.
            await Task.Delay(3000);
            var a = Studio();
            Result("A. Fresh start: the Studio opens with its placeholder and no browser process", a.Processes == 0 && life.State == BrowserLifecycleState.NotStarted && window.BrowserHost.Child == window.BrowserPlaceholder,
                $"{a.Processes} Studio browser processes; state {life.State}");
            await Task.Delay(10000);
            Result("B. Blank Studio for 10 s: the browser stays stopped (no start/stop churn)", Studio().Processes == 0 && life.Starts == 0 && life.Stops == 0, $"starts {life.Starts}, stops {life.Stops}");

            // L (part 1): AI Mode opened with no page does not start a browser.
            window.AiMode_Click(window, new RoutedEventArgs()); await Task.Delay(3000);
            Result("L. Opening AI Mode with no page starts no browser", Studio().Processes == 0 && life.Starts == 0, $"starts {life.Starts}");
            window.AiMode_Click(window, new RoutedEventArgs());

            // C: an address starts the browser and opens the page.
            window._engine.Proxy.UseDirect();   // the local test site only
            window.AddressBox.Text = site.Url + "searchform";
            var t = Stopwatch.StartNew();
            await window.NavigateFromAddress();
            var startToPage = t.ElapsedMilliseconds;
            var c = Studio();
            Result("C. Entering an address starts the browser and loads the page", c.Processes > 0 && window._engine.CurrentUrl.Contains("searchform", StringComparison.Ordinal),
                $"{c.Processes} processes, private {c.PrivateMb:0} MB; page {window._engine.CurrentUrl}");
            Metric($"C. stopped → browser started and first page loaded · {startToPage} ms · Studio browser private {c.PrivateMb:0} MB, working set {c.WorkingSetMb:0} MB");

            // A page the user is reading is a session: never released by an idle check.
            await life.ReleaseIfUnusedAsync("check", immediately: true);
            Result("Browsing session kept: an open page is not released", Studio().Processes > 0 && window._engine.CurrentUrl.Contains("searchform", StringComparison.Ordinal), $"state {life.State}");

            // L (part 2): closing AI Mode does not close the user's page.
            window.AiMode_Click(window, new RoutedEventArgs()); window.AiMode_Click(window, new RoutedEventArgs()); await Task.Delay(500);
            Result("L. Opening and closing AI Mode keeps the page", Studio().Processes > 0 && window._engine.CurrentUrl.Contains("searchform", StringComparison.Ordinal), window._engine.CurrentUrl);

            // G: a paused run keeps its browser and page; it resumes and completes.
            var flow = new Workflow { Name = "Lifecycle pause", StartUrl = site.Url + "searchform", Steps = new ObservableCollection<WorkflowStep>
            {
                new() { Kind = "fill", Label = "Search box", Selector = "#q", Value = "kept", TimeoutMs = 5000, DelayMs = 0 },
                new() { Kind = "wait", Label = "Wait", DelayMs = 2500 },
                new() { Kind = "fill", Label = "Search box again", Selector = "#q", Value = "kept after resume", TimeoutMs = 5000, DelayMs = 0 },
            } };
            Task run;
            using (await window.StudioLeaseAsync("check run"))
            {
                run = window._engine.ReplayAsync(flow, new ReplayOptions { UseWindowsCursor = false }, CancellationToken.None);
                // Pause once the first value is in the field (during the wait step), as a user would.
                for (var w = 0; w < 100 && await window._engine.ExecuteScriptAsync("document.querySelector('#q') && document.querySelector('#q').value") != "\"kept\""; w++) await Task.Delay(50);
                window._engine.Pause(); life.Pause();
                await life.ReleaseIfUnusedAsync("check", immediately: true);
                await Task.Delay(1500);
                var paused = Studio();
                var value = await window._engine.ExecuteScriptAsync("document.querySelector('#q').value");
                Result("G. A paused run keeps its browser, page and form value", paused.Processes > 0 && life.State == BrowserLifecycleState.Paused && value == "\"kept\"",
                    $"{paused.Processes} processes, state {life.State}, field {value}");
                window._engine.Resume(); life.Resume();
                await run;
            }
            var after = await window._engine.ExecuteScriptAsync("document.querySelector('#q').value");
            Result("G. The resumed run completes on the same page", after == "\"kept after resume\"", "field " + after);

            // D: Close page empties the Studio and releases the browser; the processes exit.
            t.Restart();
            await window.ClosePageAsync();
            var released = await Until(() => Studio().Processes == 0, 20);
            Result("D. Close page releases the browser: every Studio browser process exits", released && life.State == BrowserLifecycleState.Stopped && window.BrowserHost.Child == window.BrowserPlaceholder,
                $"released in {t.ElapsedMilliseconds} ms; state {life.State}");
            Metric($"D. after release · Studio browser processes {Studio().Processes}, private {Studio().PrivateMb:0} MB · {App()}");

            // K: a request cancelled while the browser starts leaves nothing running.
            var startsBefore = life.Starts;
            using (var cancel = new CancellationTokenSource(40))
            {
                try { using var lease = await window.StudioLeaseAsync("cancelled", cancel.Token); } catch (OperationCanceledException) { }
            }
            var clean = await Until(() => Studio().Processes == 0 && life.State is BrowserLifecycleState.Stopped && life.Leases == 0, 25);
            Result("K. Cancelling during browser start: no deadlock, no unowned browser left", clean, $"state {life.State}, leases {life.Leases}, processes {Studio().Processes}, starts {life.Starts - startsBefore}");

            // L (part 3): an AI Mode request with the browser stopped starts it for the request; with no page opened, it is released after.
            var aiStarts = life.Starts;
            await window.AiMode.SendAsync("What is on this page?", act: false);   // no agent is set up in the check: the request ends at once
            var aiReleased = await Until(() => life.State == BrowserLifecycleState.Stopped && Studio().Processes == 0, 20);
            Result("L. An AI Mode request starts the browser it needs; with the Studio still empty it is released afterwards", life.Starts == aiStarts + 1 && aiReleased,
                $"starts +{life.Starts - aiStarts}; state {life.State}; processes {Studio().Processes}");

            // N: repeated start → navigate → close cycles: process count, handles and memory must not grow.
            const int cycles = 100;
            var samples = new List<string>(); long handles0 = 0, private0 = 0; Dictionary<string, int> census0 = new(); var startTimes = new List<long>(); var stopTimes = new List<long>(); var leftovers = 0;
            for (var i = 1; i <= cycles; i++)
            {
                window.AddressBox.Text = site.Url + (i % 2 == 0 ? "searchform" : "search?q=cycle" + i);
                t.Restart(); await window.NavigateFromAddress(); startTimes.Add(t.ElapsedMilliseconds);
                t.Restart(); await window.ClosePageAsync();
                if (!await Until(() => Studio().Processes == 0, 20)) leftovers++;
                stopTimes.Add(t.ElapsedMilliseconds);
                if (i == 5) { self.Refresh(); handles0 = self.HandleCount; private0 = self.PrivateMemorySize64; census0 = HandleCensus.ByType(); }
                if (i is 1 or 5 or 25 or 50 or 75 or 100) { self.Refresh(); samples.Add($"#{i}: handles {self.HandleCount}, threads {self.Threads.Count}, private {self.PrivateMemorySize64 / 1048576} MB"); }
            }
            self.Refresh();
            var handleGrowth = self.HandleCount - handles0; var privateGrowth = (self.PrivateMemorySize64 - private0) / 1048576.0;
            // Measurement only (the app never forces collections): handles still held after finalisers have run are a real leak;
            // handles that go away were COM wrappers of disposed browsers awaiting collection.
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); await Task.Delay(500); self.Refresh();
            var retainedHandles = self.HandleCount - handles0;
            Metric("N. handle types that changed from cycle 5 to " + cycles + " (after collection): " + HandleCensus.Difference(census0, HandleCensus.ByType()));
            Metric($"N. handles from cycle 5 to {cycles}: {handleGrowth:+0;-0;0} before collection, {retainedHandles:+0;-0;0} after a full collection (retained)");
            handleGrowth = retainedHandles;
            Result($"N. {cycles} start → page → release cycles: every browser exits each time; handles and memory do not keep growing",
                leftovers == 0 && Studio().Processes == 0 && life.Starts == life.Stops && handleGrowth < 150 && privateGrowth < 60,
                $"cycles with a browser left behind: {leftovers}; starts {life.Starts}, stops {life.Stops}; handles {handleGrowth:+0;-0;0}, private {privateGrowth:+0.0;-0.0;0} MB from cycle 5 to {cycles}");
            startTimes.Sort(); stopTimes.Sort();
            Metric($"N. browser start + first page: median {startTimes[startTimes.Count / 2]} ms, 95th {startTimes[(int)(startTimes.Count * 0.95)]} ms · release until every process exited: median {stopTimes[stopTimes.Count / 2]} ms, 95th {stopTimes[(int)(stopTimes.Count * 0.95)]} ms · {string.Join("; ", samples)}");

            // O (0.20.4, measurement): write I/O and data-folder growth of one Studio run (start, page, 3-step workflow, release).
            {
                var ioFlow = new Workflow { Name = "Lifecycle I/O", StartUrl = site.Url + "searchform", Steps = new ObservableCollection<WorkflowStep>
                {
                    new() { Kind = "fill", Label = "Search box", Selector = "#q", Value = "io", TimeoutMs = 5000, DelayMs = 0 },
                    new() { Kind = "fill", Label = "Search box again", Selector = "#q", Value = "io again", TimeoutMs = 5000, DelayMs = 0 },
                    new() { Kind = "wait", Label = "Wait", DelayMs = 300 },
                } };
                var dataBefore = FolderBytes(AppPaths.DataRoot);
                var io = new TreeWriteSampler();
                window.AddressBox.Text = site.Url + "searchform"; await window.NavigateFromAddress();
                using (await window.StudioLeaseAsync("check i/o run")) await window._engine.ReplayAsync(ioFlow, new ReplayOptions { UseWindowsCursor = false }, CancellationToken.None);
                await window.ClosePageAsync(); await Until(() => Studio().Processes == 0, 20);
                var (selfMb, browsersMb) = await io.StopAsync(); await io.DisposeAsync();
                Metric($"O. one Studio run (start, page, 3 steps, release) · write I/O: AutoWeaver {selfMb:0.0} MB, its browser processes {browsersMb:0.0} MB (Windows I/O counters: files and pipes) · data folder grew {(FolderBytes(AppPaths.DataRoot) - dataBefore) / 1024.0:0} KB");
            }
        }
        catch (Exception ex) { Result("Studio lifecycle checks could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        finally { window.Close(); }

        // ---- Background (Patchright + Chrome for Testing): one browser per run; nothing left after success, failure or cancellation.
        try
        {
            var root = Path.Combine(AppPaths.DataRoot, "lifecycle-background");
            using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseDirect();
            BackgroundBrowserOptions Settings(string name) => new() { ProfileDirectory = Path.Combine(root, "profiles", name), ArtifactsDirectory = Path.Combine(root, "runs", name), ProxyServer = gateway.ProxyUri, Headless = true };
            Workflow Flow(params WorkflowStep[] steps) => new() { Name = "Lifecycle background", ExecutionMode = "background", StartUrl = site.Url + "searchform", Steps = new(steps) };
            Result("E. Waiting (no run): no Background browser process", Background().Processes == 0, $"{Background().Processes} processes");
            async Task<(string Outcome, TreeSample Peak, bool Clean, long Ms)> Run(string name, Workflow flow, CancellationToken ct)
            {
                var runner = new PlaywrightWorkflowRunner();
                var peak = new TreeSample(0, 0, 0); var sampling = true;
                var sampler = Task.Run(async () => { while (sampling) { var s = Background(); if (s.PrivateMb > peak.PrivateMb) peak = s; await Task.Delay(250); } });
                var clock = Stopwatch.StartNew(); string outcome;
                try { await runner.RunAsync(flow, new ReplayOptions(), Settings(name), ct); outcome = "succeeded"; }
                catch (OperationCanceledException) { outcome = "cancelled"; }
                catch (Exception ex) { outcome = "failed (" + ex.GetType().Name + ")"; }
                var ms = clock.ElapsedMilliseconds;
                sampling = false; await sampler;
                var clean = await Until(() => Background().Processes == 0, 20);
                return (outcome, peak, clean, ms);
            }
            var ioBackground = new TreeWriteSampler();
            var ok1 = await Run("success", Flow(new WorkflowStep { Kind = "fill", Label = "Search box", Selector = "#q", Value = "x", TimeoutMs = 8000, DelayMs = 0 }), CancellationToken.None);
            var (bgSelfMb, bgBrowsersMb) = await ioBackground.StopAsync(); await ioBackground.DisposeAsync();
            Metric($"F. one Background run · write I/O: AutoWeaver {bgSelfMb:0.0} MB, its browser and driver processes {bgBrowsersMb:0.0} MB (Windows I/O counters: files and pipes) · left on disk: profile {FolderBytes(Path.Combine(root, "profiles", "success")) / 1024.0:0} KB, run folder {FolderBytes(Path.Combine(root, "runs", "success")) / 1024.0:0} KB");
            Result("F. A Background run starts its browser and leaves nothing running after it succeeds", ok1.Outcome == "succeeded" && ok1.Peak.Processes > 0 && ok1.Clean, $"{ok1.Outcome}; peak {ok1.Peak.Processes} processes, {ok1.Peak.PrivateMb:0} MB private; all exited: {ok1.Clean}");
            Metric($"F. Background run (start browser, page, fill, close) · {ok1.Ms} ms · peak browser tree {ok1.Peak.Processes} processes, private {ok1.Peak.PrivateMb:0} MB, working set {ok1.Peak.WorkingSetMb:0} MB · after: {Background().Processes} processes");
            var fail = await Run("failure", Flow(new WorkflowStep { Kind = "click", Label = "Missing", Selector = "#does-not-exist", TimeoutMs = 1500, DelayMs = 0 }), CancellationToken.None);
            Result("I. A failed Background run is reported and leaves nothing running", fail.Outcome.StartsWith("failed", StringComparison.Ordinal) && fail.Clean, $"{fail.Outcome}; all exited: {fail.Clean}");
            using var cancelRun = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var cancelled = await Run("cancel", Flow(new WorkflowStep { Kind = "wait", Label = "Long wait", DelayMs = 30000 }), cancelRun.Token);
            Result("J. A cancelled Background run stops and leaves nothing running", cancelled.Outcome == "cancelled" && cancelled.Clean && cancelled.Ms < 15000, $"{cancelled.Outcome} after {cancelled.Ms} ms; all exited: {cancelled.Clean}");
            // H: two runs at the same time, each with its own browser and profile; one finishing does not stop the other.
            var first = Run("concurrent-a", Flow(new WorkflowStep { Kind = "wait", Label = "Short", DelayMs = 1500 }), CancellationToken.None);
            var second = Run("concurrent-b", Flow(new WorkflowStep { Kind = "wait", Label = "Long", DelayMs = 5000 }, new WorkflowStep { Kind = "fill", Label = "Search box", Selector = "#q", Value = "y", TimeoutMs = 8000, DelayMs = 0 }), CancellationToken.None);
            var both = await Task.WhenAll(first, second);
            Result("H. Two Background runs at once: separate browsers; one ending does not stop the other; nothing left after both", both.All(r => r.Outcome == "succeeded") && Background().Processes == 0,
                $"{both[0].Outcome} ({both[0].Ms} ms), {both[1].Outcome} ({both[1].Ms} ms); left {Background().Processes}");
        }
        catch (Exception ex) { Result("Background lifecycle checks could not complete", false, ex.GetType().Name + ": " + ex.Message); }

        // ---- Crash: a test AutoWeaver process driving a browser is killed (as a crash would end it). Its browser processes,
        // recorded by process ID as its descendants, must exit by themselves. Nothing else is looked at or touched.
        foreach (var (engineName, args, names) in new[] { ("Studio (WebView2)", "--monitoring-check-studio", new[] { "msedgewebview2" }), ("Background (Chrome for Testing)", "--monitoring-check-background", new[] { "chrome", "node" }) })
        {
            try
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = false, CreateNoWindow = true };
                using var child = Process.Start(start)!;
                List<NetworkProbe.Proc> browsers = [];
                for (var w = 0; w < 120 && browsers.Count == 0 && !child.HasExited; w++)
                {
                    await Task.Delay(500);
                    browsers = NetworkProbe.Descendants(child.Id).Where(p => names.Any(n => p.Name.Equals(n + ".exe", StringComparison.OrdinalIgnoreCase))).ToList();
                }
                if (browsers.Count == 0) { Result($"Crash cleanup · {engineName}", false, "the test process never started a browser"); if (!child.HasExited) child.Kill(true); continue; }
                await Task.Delay(1500);
                // Both samples (0.20.4): a short run may have closed its first browser by now, and an empty second sample
                // made this case pass without testing anything ("its 0 browser processes exit").
                browsers = browsers.Concat(NetworkProbe.Descendants(child.Id).Where(p => names.Any(n => p.Name.Equals(n + ".exe", StringComparison.OrdinalIgnoreCase)))).DistinctBy(p => p.Id).ToList();
                child.Kill(entireProcessTree: false);   // only the AutoWeaver process: its browsers are left to the crash path
                bool Alive(NetworkProbe.Proc p) { try { using var x = Process.GetProcessById(p.Id); return !x.HasExited && x.ProcessName.Equals(Path.GetFileNameWithoutExtension(p.Name), StringComparison.OrdinalIgnoreCase); } catch (ArgumentException) { return false; } }
                var t = Stopwatch.StartNew();
                var gone = await Until(() => !browsers.Any(Alive), 30);
                var left = browsers.Where(Alive).ToList();
                Result($"Crash cleanup · {engineName}: after the AutoWeaver process is killed, its {browsers.Count} browser processes exit by themselves", gone,
                    gone ? $"all exited within {t.ElapsedMilliseconds} ms" : $"{left.Count} still running after 30 s: {string.Join(", ", left.Select(p => p.Name + " " + p.Id))}");
                // Positively identified leftovers of the killed test process only.
                foreach (var p in left) { try { using var x = Process.GetProcessById(p.Id); x.Kill(); } catch (Exception) { } }
            }
            catch (Exception ex) { Result($"Crash cleanup · {engineName}", false, ex.GetType().Name + ": " + ex.Message); }
        }

        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}");
        await File.WriteAllLinesAsync(file, lines);
    }
}
