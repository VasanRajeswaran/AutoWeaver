using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// --scroll-playback-check: real workflows on a loopback scroll fixture (ScrollFixtureSite), replayed by the Studio
/// (WebView2) and the Background engine with Fast scrolling (the default). The page samples its scroll positions with
/// timestamps; every pass condition is judged from those samples and from what the click actually hit:
/// several distinct intermediate positions (no single-frame jump), monotonic progress, a duration that grows with the
/// distance and stays bounded, the target clear of the sticky header and under the pointer at the click, no movement
/// when the target is already in view, upward scrolls, a nested box that moves while the page does not, content that
/// loads or moves while scrolling, a virtual infinite list, the cleaned-up workflow (Clean Up Steps removed every
/// scroll) still gliding, and Stop, Pause and the person scrolling during a glide. AW_CHECK_FILTER narrows scenarios.
/// </summary>
public partial class MainWindow
{
    private sealed record ScrollPlayback(bool Completed, string Error, JsonElement? Report, long Ms, List<string> Log);

    private sealed record ScrollScenario(string Name, string Page, string Target, string Axis, int Direction, string Kind, Func<string, Workflow> Build);

    internal static async Task CheckScrollPlaybackAsync(string file)
    {
        var lines = new List<string> { "INFO · loopback scroll fixture only; real workflows replayed by the Studio (WebView2) and the Background engine at speed 1, Fast scrolling (the default); positions sampled in the page with timestamps." };
        var ok = true;
        void Result(string engine, string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {engine} · {name} · {detail}"); File.WriteAllLines(file, lines); }
        void Info(string text) { lines.Add("INFO · " + text); File.WriteAllLines(file, lines); }
        var filter = (Environment.GetEnvironmentVariable("AW_CHECK_FILTER") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool Wanted(string name) => filter.Length == 0 || filter.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase));
        await using var site = new ScrollFixtureSite();
        var runNumber = 0;
        string UrlOf(string page) { var url = site.Url + page; return url + (url.Contains('?') ? "&" : "?") + "run=" + (++runNumber); }

        static WorkflowStep Click(string url, string selector, int timeout = 8000) => new() { Kind = "click", Label = "Click " + selector, Selector = selector, Url = url, TimeoutMs = timeout, DelayMs = 0 };
        static WorkflowStep Reported(string url, string id) => new() { Kind = "waitText", Label = "Report sent", Selector = "#status", Value = "reported " + id, Url = url, TimeoutMs = 8000, DelayMs = 0 };
        static WorkflowStep Scroll(string url, double y) => new() { Kind = "scroll", Label = "Scroll page", Selector = "", X = 0, Y = y, Url = url, TimeoutMs = 8000, DelayMs = 0 };
        static Workflow Flow(string url, params WorkflowStep[] steps) { var w = new Workflow { Name = "Scroll playback", StartUrl = url }; foreach (var s in steps) w.Steps.Add(s); return w; }
        static Workflow Recorded(string url)
        {
            var w = Flow(url);
            for (var y = 400; y <= 3600; y += 400) w.Steps.Add(Scroll(url, y));
            w.Steps.Add(Click(url, "#far")); w.Steps.Add(Reported(url, "far"));
            return w;
        }
        Workflow Cleaned(string url)
        {
            var w = Recorded(url);
            var suggestions = WorkflowCleanup.Analyze(w);
            var before = w.Steps.ToList();
            WorkflowCleanup.Apply(w, suggestions);
            if (w.Steps.Any(s => s.Kind == "scroll") || WorkflowCleanup.MovementViolation(before, w.Steps) != null)
                throw new InvalidOperationException("Clean Up Steps did not remove the scroll run as expected: " + string.Join(", ", w.Steps.Select(s => s.Kind)));
            return w;
        }
        var scenarios = new List<ScrollScenario>
        {
            new("Cleaned-up workflow (every scroll step removed): the click glides 0 → far, no jump", "long", "far", "page", 1, "glide", Cleaned),
            new("Recorded scroll steps (9 × 400 px) then the click: each step glides", "long", "far", "page", 1, "multi", Recorded),
            new("Shorter distance (mid, about 1,000 px): a shorter glide", "long", "mid", "page", 1, "glide", u => Flow(u, Click(u, "#mid"), Reported(u, "mid"))),
            new("Upward (opened 4,400 px down, target at about 1,400 px)", "long?start=4400", "mid", "page", -1, "glide", u => Flow(u, Click(u, "#mid"), Reported(u, "mid"))),
            new("Nested scroll box with its own sticky header: the box glides, the page does not move", "nested", "deep", "box", 1, "glide", u => Flow(u, Click(u, "#deep"), Reported(u, "deep"))),
            new("Content inserted and lazy blocks growing above the target while scrolling: followed to the moved target", "insert", "after", "page", 1, "multi", u => Flow(u, Click(u, "#after"), Reported(u, "after"))),
            new("The target moves while the page scrolls: re-measured every frame", "moving", "mover", "page", 1, "multi", u => Flow(u, Click(u, "#mover"), Reported(u, "mover"))),
            new("Virtual infinite list: the row exists only after loading and near the view", "infinite", "row-150", "page", 1, "multi", u => Flow(u, Click(u, "#row-150", 4000), Reported(u, "row-150"))),
            new("Target already in view: nothing moves", "inview", "here", "page", 0, "still", u => Flow(u, Click(u, "#here"), Reported(u, "here"))),
            // 0.20.4: the Background engine glides inside frames too (the frame's own page), as the Studio does.
            new("Inside a same-origin frame: the frame's page glides 0 → far, no jump", "framed", "far", "page", 1, "glide", u => InFrame(Flow(u, Click(u, "#far"), Reported(u, "far")), "#inner")),
        };
        static Workflow InFrame(Workflow w, string frame) { foreach (var s in w.Steps) s.Context.Frames.Add(frame); return w; }

        // ---------------------------------------------------------- judging from the page's samples
        static double[][] Samples(JsonElement report) => report.GetProperty("samples").EnumerateArray().Select(s => s.EnumerateArray().Select(v => v.GetDouble()).ToArray()).ToArray();
        static string F(double v) => v.ToString("0", CultureInfo.InvariantCulture);
        (bool Pass, string Detail, double Distance, double Duration) Judge(ScrollScenario scenario, ScrollPlayback run)
        {
            if (run.Report is not { } report) return (false, $"no click report (completed {run.Completed}; {Cut(run.Error)})", 0, 0);
            var id = report.GetProperty("id").GetString(); var hit = report.GetProperty("hit").GetString();
            var rect = report.GetProperty("rect").EnumerateArray().Select(v => v.GetDouble()).ToArray();
            var cover = Math.Max(report.GetProperty("header").GetDouble(), report.GetProperty("listHeader").GetDouble());
            var vh = report.GetProperty("vh").GetDouble();
            var clickOk = id == scenario.Target && hit == scenario.Target && report.GetProperty("trusted").GetBoolean();
            var clear = rect[1] >= cover - 0.5 && rect[3] <= vh + 0.5;
            var samples = Samples(report);
            var axis = scenario.Axis == "page" ? 1 : 2;
            var v = samples.Select(s => s[axis]).ToArray();
            var other = samples.Select(s => s[axis == 1 ? 2 : 1]).ToArray();
            var a = v[0]; var b = v[^1];
            var changes = Enumerable.Range(1, v.Length - 1).Where(i => Math.Abs(v[i] - v[i - 1]) > 0.05).ToArray();
            var otherStill = other.All(o => Math.Abs(o - other[0]) < 0.5);
            var basics = $"clicked '{id}', under pointer '{hit}', target top {F(rect[1])} / cover {F(cover)} / bottom {F(rect[3])} of {F(vh)}";
            if (scenario.Kind == "still")
                return (clickOk && changes.Length == 0 && otherStill, $"{basics}; {changes.Length} position changes ({samples.Length} samples)", 0, 0);
            var distance = Math.Abs(b - a);
            var duration = changes.Length == 0 ? 0 : samples[changes[^1]][0] - samples[changes[0] - 1][0];
            var monotonic = Enumerable.Range(1, v.Length - 1).All(i => scenario.Direction * (v[i] - v[i - 1]) >= -1);
            var intermediate = v.Where(x => Math.Min(a, b) + 1 < x && x < Math.Max(a, b) - 1).Select(x => Math.Round(x)).Distinct().Count();
            var maxStep = changes.Length == 0 ? 1 : changes.Max(i => Math.Abs(v[i] - v[i - 1])) / Math.Max(1, distance);
            var direction = Math.Sign(b - a) == scenario.Direction;
            var pass = clickOk && clear && monotonic && direction && intermediate >= 8 && maxStep <= 0.25 && (scenario.Axis == "page" || otherStill);
            return (pass, $"{basics}; {F(a)} → {F(b)} ({F(distance)} px) in {F(duration)} ms, {intermediate} distinct intermediate positions, largest single step {maxStep:P0}, monotonic {monotonic}"
                + (scenario.Axis == "box" ? $", page still {otherStill}" : "") + $"; run {run.Ms} ms", distance, duration);
        }
        void Grade(string engine, IReadOnlyList<(ScrollScenario Scenario, ScrollPlayback Run)> runs)
        {
            var durations = new Dictionary<string, (double Distance, double Duration)>();
            foreach (var (scenario, run) in runs)
            {
                var (pass, detail, distance, duration) = Judge(scenario, run);
                if (!run.Completed) { pass = false; detail = "run failed: " + Cut(run.Error) + "; " + detail; }
                Result(engine, scenario.Name, pass, detail);
                if (scenario.Kind == "glide") durations[scenario.Target + scenario.Page] = (distance, duration);
            }
            if (durations.TryGetValue("farlong", out var far) && durations.TryGetValue("midlong", out var mid))
            {
                var expected = SmoothScroll.DurationMs(far.Distance);
                Result(engine, "Duration grows with distance and is bounded (eased, distance-based)",
                    far.Duration > mid.Duration && far.Duration <= expected + 450 && far.Duration >= expected * 0.5 && mid.Duration >= SmoothScroll.DurationMs(mid.Distance) * 0.5,
                    $"{SmoothScroll.Describe(mid.Distance, mid.Duration)} (formula {F(SmoothScroll.DurationMs(mid.Distance))}); {SmoothScroll.Describe(far.Distance, far.Duration)} (formula {F(expected)}, bound {F(SmoothScroll.MaxMs)})");
                Info($"{engine}: added replay time per scroll = the glide: {F(mid.Duration)} ms for {F(mid.Distance)} px, {F(far.Duration)} ms for {F(far.Distance)} px (before 0.20.0 Fast scrolling jumped in one frame); a target already in view adds no scroll time.");
            }
        }
        static JsonElement? LastReport(ScrollFixtureSite site) { var last = site.Reports.LastOrDefault(); if (last == null) return null; try { using var doc = JsonDocument.Parse(last); return doc.RootElement.Clone(); } catch (JsonException) { return null; } }
        static bool FarClicked(ScrollFixtureSite site) => site.Reports.Any(r => r.Contains("\"id\":\"far\"", StringComparison.Ordinal));

        // ---------------------------------------------------------- Studio
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30);
            var engine = window._engine;
            engine.Proxy.UseDirect();
            window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            async Task<ScrollPlayback> Studio(Workflow flow, string url, CancellationTokenSource? cts = null, Func<Task>? during = null)
            {
                site.Clear();
                var log = new List<string>();
                void OnLog(string line) { lock (log) log.Add(line); }
                engine.Log += OnLog;
                var clock = Stopwatch.StartNew();
                try
                {
                    await engine.NavigateAsync(url);
                    clock.Restart();
                    var run = engine.ReplayAsync(flow, new ReplayOptions { UseWindowsCursor = false, Speed = 1 }, cts?.Token ?? CancellationToken.None);
                    if (during != null) { try { await during(); } catch (Exception ex) { lock (log) log.Add("check: " + ex.Message); } }   // the run is always awaited
                    await run;
                    return new(true, "", LastReport(site), clock.ElapsedMilliseconds, log);
                }
                catch (Exception ex) { return new(false, ex.GetType().Name + ": " + ex.Message, LastReport(site), clock.ElapsedMilliseconds, log); }
                finally { engine.Log -= OnLog; }
            }
            async Task<double> PageY() => double.TryParse(await window.Browser.CoreWebView2.ExecuteScriptAsync("(document.scrollingElement || document.documentElement).scrollTop"), NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ? y : 0;
            async Task<bool> UntilScrolledPast(double y) { var t = Stopwatch.StartNew(); while (t.Elapsed < TimeSpan.FromSeconds(15)) { if (await PageY() > y) return true; await Task.Delay(5); } return false; }

            var runs = new List<(ScrollScenario, ScrollPlayback)>();
            foreach (var scenario in scenarios.Where(s => Wanted(s.Name)))
            {
                var url = UrlOf(scenario.Page);
                Workflow flow;
                try { flow = scenario.Build(url); } catch (Exception ex) { Result("Studio", scenario.Name, false, ex.Message); continue; }
                runs.Add((scenario, await Studio(flow, url)));
            }
            Grade("Studio", runs);

            if (Wanted("Stop"))
            {
                var url = UrlOf("long"); using var cts = new CancellationTokenSource();
                double atCancel = 0, held = 0;
                var run = await Studio(Flow(url, Click(url, "#far"), Reported(url, "far")), url, cts, async () => { if (await UntilScrolledPast(300)) cts.Cancel(); });
                atCancel = await PageY(); await Task.Delay(600); held = await PageY();
                Result("Studio", "Stop during a glide: the run stops at once, the page holds still where it was, nothing is clicked",
                    !run.Completed && run.Error.Contains("Cancel", StringComparison.OrdinalIgnoreCase) && Math.Abs(held - atCancel) < 1 && atCancel < 3500 && !FarClicked(site),
                    $"{Cut(run.Error)}; at stop {F(atCancel)} px, 600 ms later {F(held)} px; far clicked {FarClicked(site)}");
            }
            if (Wanted("Pause"))
            {
                var url = UrlOf("long");
                double first = 0, second = 0;
                var run = await Studio(Flow(url, Click(url, "#far"), Reported(url, "far")), url, null, async () =>
                {
                    if (!await UntilScrolledPast(300)) return;
                    engine.Pause();
                    await Task.Delay(150); first = await PageY();
                    await Task.Delay(700); second = await PageY();
                    engine.Resume();
                });
                var (pass, detail, _, _) = Judge(new ScrollScenario("pause", "long", "far", "page", 1, "multi", _ => new Workflow()), run);
                Result("Studio", "Pause during a glide: the page holds still while paused; after Resume it glides on to the target and clicks it",
                    run.Completed && Math.Abs(second - first) < 1 && first > 300 && first < 3500 && pass,
                    $"paused at {F(first)} px, 700 ms later {F(second)} px; {detail}");
            }
            if (Wanted("person"))
            {
                var url = UrlOf("long");
                var run = await Studio(Flow(url, Click(url, "#far"), Reported(url, "far")), url, null, async () =>
                {
                    if (!await UntilScrolledPast(600)) return;
                    await window.Browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", "{\"type\":\"mouseWheel\",\"x\":300,\"y\":400,\"deltaX\":0,\"deltaY\":-500}");
                });
                var samples = run.Report is { } r ? Samples(r) : Array.Empty<double[]>();
                var reversed = Enumerable.Range(1, Math.Max(0, samples.Length - 1)).Any(i => samples[i][1] < samples[i - 1][1] - 5);
                var yielded = run.Log.Any(l => l.Contains("You scrolled", StringComparison.Ordinal));
                var clicked = run.Report is { } rr && rr.GetProperty("id").GetString() == "far" && rr.GetProperty("hit").GetString() == "far";
                Result("Studio", "The person scrolls during a glide: the glide yields (their scroll is kept), waits until they stop, then continues to the target",
                    run.Completed && reversed && yielded && clicked, $"completed {run.Completed}; the person's scroll kept {reversed}; waited for them {yielded}; far clicked {clicked}; run {run.Ms} ms {Cut(run.Error)}");
            }
        }
        catch (Exception ex) { Result("Studio", "Studio checks could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        finally { window.Close(); }

        // ---------------------------------------------------------- Background (same workflows)
        var root = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "scroll-playback-check");
        using var gateway = new BrowserProxyGateway();
        gateway.Start(); gateway.UseDirect();
        var counter = 0;
        async Task<ScrollPlayback> Background(Workflow flow, CancellationTokenSource? cts = null, Func<Task>? during = null)
        {
            site.Clear();
            var runner = new PlaywrightWorkflowRunner();
            var log = new List<string>();
            void OnLog(string line) { lock (log) log.Add(line); }
            runner.Log += OnLog;
            var n = "run" + (++counter);
            var clock = Stopwatch.StartNew();
            try
            {
                var run = runner.RunAsync(flow, new ReplayOptions { UseWindowsCursor = false, Speed = 1 }, new BackgroundBrowserOptions
                { ProfileDirectory = Path.Combine(root, "profiles", n), ArtifactsDirectory = Path.Combine(root, "runs", n), ProxyServer = gateway.ProxyUri, Headless = true }, cts?.Token ?? CancellationToken.None);
                if (during != null) { try { await during(); } catch (Exception ex) { lock (log) log.Add("check: " + ex.Message); } }   // the run is always awaited
                await run;
                return new(true, "", LastReport(site), clock.ElapsedMilliseconds, log);
            }
            catch (Exception ex) { return new(false, ex.GetType().Name + ": " + ex.Message, LastReport(site), clock.ElapsedMilliseconds, log); }
            finally { runner.Log -= OnLog; }
        }
        var backgroundRuns = new List<(ScrollScenario, ScrollPlayback)>();
        foreach (var scenario in scenarios.Where(s => Wanted(s.Name)))
        {
            var url = UrlOf(scenario.Page);
            Workflow flow;
            try { flow = scenario.Build(url); } catch (Exception ex) { Result("Background", scenario.Name, false, ex.Message); continue; }
            backgroundRuns.Add((scenario, await Background(flow)));
        }
        Grade("Background", backgroundRuns);
        if (Wanted("Stop"))
        {
            var url = UrlOf("long"); using var cts = new CancellationTokenSource();
            var stopClock = new Stopwatch();
            var run = await Background(Flow(url, Click(url, "#far"), Reported(url, "far")), cts, async () =>
            {
                var t = Stopwatch.StartNew();
                while (t.Elapsed < TimeSpan.FromSeconds(60) && !site.Events.Any(e => e.Contains("scrolling", StringComparison.Ordinal))) await Task.Delay(5);
                cts.Cancel(); stopClock.Start();
            });
            Result("Background", "Stop during a glide: the run stops promptly and nothing is clicked",
                !run.Completed && run.Error.Contains("cancel", StringComparison.OrdinalIgnoreCase) && stopClock.ElapsedMilliseconds < 8000 && !FarClicked(site),
                $"{Cut(run.Error)}; ended {stopClock.ElapsedMilliseconds} ms after Stop; far clicked {FarClicked(site)}");
        }

        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}");
        await File.WriteAllLinesAsync(file, lines);
    }
}
