using System.Diagnostics;
using System.IO;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Observation;

namespace AutoWeaver;

/// <summary>
/// --network-console-check: Network &amp; Console Intelligence in both engines, with real workflows run against the
/// local observation fixture (loopback only; nothing leaves this computer). Each scenario checks the workflow result
/// (pass or the expected failure), the explanation given, how the requests were classified and linked, and redaction.
/// </summary>
public partial class MainWindow
{
    internal static async Task CheckNetworkConsoleAsync(string file)
    {
        var lines = new List<string> { "INFO · loopback fixture site only; browser input only; both engines run the same workflows." };
        var ok = true;
        void Result(string engine, string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {engine} · {name} · {detail}"); File.WriteAllLines(file, lines); }
        void Info(string text) { lines.Add("INFO · " + text); File.WriteAllLines(file, lines); }
        await using var site = new ObservationFixtureSite();
        var start = site.Url + "net";
        // AW_CHECK_FILTER=signals: only the recording-signals part (MainWindow.SignalsChecks.cs).
        var signalsOnly = Environment.GetEnvironmentVariable("AW_CHECK_FILTER") == "signals";
        await using var signalsSite = new SignalsFixtureSite();
        List<WorkflowStep>? signalsRecorded = null;

        static WorkflowStep Click(string selector, string label, StepOutcome? outcome = null) => new() { Kind = "click", Label = label, Selector = selector, TimeoutMs = 5000, DelayMs = 0, Outcome = outcome };
        static StepOutcome Response(string url, int timeout = 4000, string method = "", string json = "", string expected = "") =>
            new() { Kind = "response", TimeoutMs = timeout, Network = new NetworkExpectation { UrlContains = url, Method = method, JsonPath = json, JsonExpected = expected } };
        Workflow Flow(string name, params WorkflowStep[] steps) { var w = new Workflow { Name = name, StartUrl = start, ExecutionMode = "background" }; foreach (var s in steps) w.Steps.Add(s); return w; }

        // The scenarios, identical for both engines. Each returns (pass, detail) from the run's error and its hub.
        var scenarios = new List<(string Name, Func<Workflow> Build, Func<bool, string, ObservationHub, (bool, string)> Judge)>
        {
            ("422 validation error is explained with the server's message", () => Flow("422", Click("#save-invalid", "Save", new StepOutcome { Kind = "text", Selector = "#result", Expected = "Saved", TimeoutMs = 2500 })),
                (passed, error, hub) =>
                {
                    var save = hub.Requests().FirstOrDefault(r => r.Url.Contains("/api/save"));
                    return (!passed && error.Contains("422") && error.Contains("Email is required") && save?.Outcome == RequestOutcome.HttpError && save.CorrelationLevel == Correlation.Likely,
                        $"failed as expected: {!passed}; save request {save?.Outcome} {save?.CorrelationLevel}; message: {Cut(error)}");
                }),
            ("A response check passes on the right status and JSON value, and the page shows the result", () => Flow("ok",
                    Click("#save-ok", "Save", Response("/api/save", method: "POST", json: "id", expected: "481")),
                    new WorkflowStep { Kind = "waitText", Label = "Saved banner", Selector = "#result", Value = "Saved order 481", TimeoutMs = 4000, DelayMs = 0 }),
                (passed, error, hub) => (passed, passed ? "response POST /api/save 200 with id 481, banner shown" : Cut(error))),
            ("HTTP 200 carrying \"success\": false fails the step (a 2xx alone is not success)", () => Flow("pay", Click("#pay", "Pay", Response("/api/pay"))),
                (passed, error, hub) => (!passed && error.Contains("Card declined") && error.Contains("success"), Cut(error))),
            ("GraphQL errors inside HTTP 200 fail the step", () => Flow("gql", Click("#graphql", "Load profile", Response("/graphql"))),
                (passed, error, hub) => (!passed && error.Contains("Not authorised"), Cut(error))),
            ("429 is reported as rate limiting, not retried", () => Flow("rate", Click("#rate", "Refresh prices", Response("/api/rate"))),
                (passed, error, hub) => (!passed && error.Contains("429") && hub.Requests().Count(r => r.Url.Contains("/api/rate")) == 1, $"rate requests {hub.Requests().Count(r => r.Url.Contains("/api/rate"))}; {Cut(error)}")),
            ("A connection failure is a transport error, not an HTTP answer", () => Flow("down", Click("#down", "Load partner data", Response("/partner"))),
                (passed, error, hub) =>
                {
                    var partner = hub.Requests().FirstOrDefault(r => r.Url.Contains("/partner"));
                    return (!passed && error.Contains("before a response") && partner?.Outcome == RequestOutcome.TransportError && partner.Status == null, $"{partner?.Outcome}: {partner?.Failure}; {Cut(error)}");
                }),
            ("A click that triggers nothing is stated as such; the page's polling is not mistaken for a reaction", () => Flow("nothing", Click("#nothing", "Does nothing", new StepOutcome { Kind = "text", Selector = "#result", Expected = "Saved", TimeoutMs = 1500 })),
                (passed, error, hub) =>
                {
                    var polls = hub.Requests().Where(r => r.Url.Contains("/api/poll")).ToList();
                    var linkedPolls = polls.Count(r => r.StepId != null);
                    return (!passed && error.Contains("no network request followed") && polls.Count >= 3 && linkedPolls == 0, $"polls observed {polls.Count}, linked to the step {linkedPolls}; {Cut(error)}");
                }),
            ("A slow response (2 s) is waited for within its timeout", () => Flow("slow", Click("#slow", "Slow report", Response("/api/slow", timeout: 6000)), new WorkflowStep { Kind = "waitText", Label = "Report", Selector = "#result", Value = "Report ready", TimeoutMs = 4000, DelayMs = 0 }),
                (passed, error, hub) => (passed, passed ? $"slow request {hub.Requests().FirstOrDefault(r => r.Url.Contains("/api/slow"))?.DurationMs:0} ms" : Cut(error))),
            ("A redirect chain is one request with its hops; the token in the final address is redacted", () => Flow("redirect", Click("#redirect", "Open report", new StepOutcome { Kind = "url", Expected = "/final", TimeoutMs = 5000 }),
                    new WorkflowStep { Kind = "waitText", Label = "Report heading", Selector = "#report", Value = "Monthly report", TimeoutMs = 4000, DelayMs = 0 }),
                (passed, error, hub) =>
                {
                    var doc = hub.Requests().FirstOrDefault(r => r.Url.Contains("/final"));
                    var leaked = hub.Requests().Any(r => r.Url.Contains("REDIRECTSECRET") || r.Redirects.Any(h => h.Contains("REDIRECTSECRET")));
                    return (passed && doc != null && doc.Redirects.Count >= 2 && !leaked && doc.Url.Contains("report=7"), $"hops {doc?.Redirects.Count}; final {doc?.Url}; secret kept: {leaked}; {(passed ? "" : Cut(error))}");
                }),
            ("Page errors and unhandled rejections are captured and linked; console noise does not fail a workflow; secrets in console text are masked", () => Flow("console", Click("#noise", "Noise"), Click("#crash", "Crash"), Click("#reject", "Reject"),
                    new WorkflowStep { Kind = "wait", Label = "Settle", DelayMs = 600, TimeoutMs = 1000 }),
                (passed, error, hub) =>
                {
                    var entries = hub.ConsoleEntries();
                    var crash = entries.FirstOrDefault(c => c.Source == "exception" && c.Text.Contains("undefined", StringComparison.OrdinalIgnoreCase));
                    var reject = entries.FirstOrDefault(c => c.Source == "rejection" && c.Text.Contains("Order service rejected"));
                    var leaked = entries.Any(c => c.Text.Contains("SECRETTOKEN0123456789") || c.Text.Contains("buyer@example.com"));
                    return (passed && crash != null && reject != null && !leaked && crash.StepLabel == "Crash" && reject.StepLabel == "Reject",
                        $"workflow passed {passed}; script error {(crash == null ? "missing" : "linked to " + crash.StepLabel)}; rejection {(reject == null ? "missing" : "linked to " + reject.StepLabel)}; secret in console {leaked}; console lines {entries.Count} ({string.Join(", ", entries.GroupBy(e => e.Source).Select(g => g.Key + " " + g.Count()))})");
                }),
            ("Long-lived connections (event stream, WebSocket) are recognised and never block waits", () => Flow("live", new WorkflowStep { Kind = "waitText", Label = "Socket", Selector = "#socket", Value = "connected", TimeoutMs = 5000, DelayMs = 0 },
                    new WorkflowStep { Kind = "waitText", Label = "Live", Selector = "#live", Value = "tick", TimeoutMs = 5000, DelayMs = 0 }),
                (passed, error, hub) =>
                {
                    var ws = hub.Requests().FirstOrDefault(r => r.ResourceType == "websocket");
                    var sse = hub.Requests().FirstOrDefault(r => r.ResourceType == "eventsource");
                    return (passed && ws is { LongLived: true, Outcome: RequestOutcome.Completed } && sse is { LongLived: true, Outcome: RequestOutcome.Completed },
                        $"WebSocket {ws?.Outcome} (status {ws?.Status}); event stream {sse?.Outcome} (status {sse?.Status}); {(passed ? "" : Cut(error))}");
                }),
        };

        // ------------------------------------------------------------------ Studio
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30);
            var engine = window._engine;
            engine.Proxy.UseDirect();   // the loopback fixture only
            window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            try { signalsRecorded = await CheckRecordingSignalsStudioAsync(window, signalsSite, Result, Info); }
            catch (Exception ex) { Result("Studio", "Recording signals could not complete", false, ex.GetType().Name + ": " + ex.Message); }
            foreach (var (name, build, judge) in signalsOnly ? new() : scenarios)
            {
                engine.Observations.Clear();
                var flow = build();
                string error = ""; var passed = false;
                try
                {
                    await engine.NavigateAsync(flow.StartUrl);
                    await Task.Delay(1500);   // the page's polling is under way before the action
                    await engine.ReplayAsync(flow, new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, CancellationToken.None);
                    passed = true;
                }
                catch (Exception ex) { error = ex.Message; }
                try { var (pass, detail) = judge(passed, error, engine.Observations); Result("Studio", name, pass, detail); }
                catch (Exception ex) { Result("Studio", name, false, ex.GetType().Name + ": " + ex.Message); }
            }
            Info("Studio capabilities · " + string.Join(" · ", engine.Observations.Capabilities.Select(c => c.Key + ": " + c.Value)));
            // Lifecycle: observation stops with the browser and never keeps it alive; history stays readable.
            engine.Observations.Clear();
            await engine.NavigateAsync(start); await Task.Delay(1200);
            var before = engine.Observations.Requests().Count;
            window._checksLease?.Dispose(); window._checksLease = null;
            await window.ClosePageAsync();
            var released = await Until(() => Studio().Processes == 0, 20);
            var after = engine.Observations.Requests().Count;
            // Opening the Network panel (and asking for a response preview) only reads: no browser starts.
            window.SideTabs.SelectedItem = window.NetworkTab; window.RefreshNetworkPanel();
            var preview = engine.Observations.Requests().FirstOrDefault() is { } first ? await engine.Observations.ReadBodyAsync(first, 1000, CancellationToken.None) : null;
            await Task.Delay(1500);
            var shown = (window.NetworkList.ItemsSource as System.Collections.ICollection)?.Count ?? 0;
            Result("Studio", "Observation stops with the browser release, keeps its history; the Network panel and previews start no browser", released && before > 0 && engine.Observations.Requests().Count == after && Studio().Processes == 0 && shown == after && preview == null,
                $"released {released}; requests observed {before}, after release {after} → {engine.Observations.Requests().Count} 1.5 s later; panel rows {shown}; preview after release {(preview == null ? "unavailable (correct)" : "read")}; Studio processes {Studio().Processes}");
        }
        catch (Exception ex) { Result("Studio", "Studio checks could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        finally { window.Close(); }

        // ------------------------------------------------------------------ Background
        var root = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "network-console-check");
        using var gateway = new BrowserProxyGateway();
        gateway.Start(); gateway.UseDirect();
        var counter = 0;
        var consoleMechanisms = "";
        if (signalsRecorded != null)
            try { await CheckRecordingSignalsBackgroundAsync(signalsRecorded, signalsSite, gateway, root, Result); }
            catch (Exception ex) { Result("Background", "Recording signals could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        foreach (var (name, build, judge) in signalsOnly ? new() : scenarios)
        {
            var runner = new PlaywrightWorkflowRunner();
            string error = ""; var passed = false;
            var flow = build();
            // The page's polling is under way before the first action (as in the Studio).
            flow.Steps.Insert(0, new WorkflowStep { Kind = "wait", Label = "Page settles", DelayMs = 1500, TimeoutMs = 2000 });
            try
            {
                var n = "run" + (++counter);
                await runner.RunAsync(flow, new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, new BackgroundBrowserOptions
                {
                    ProfileDirectory = Path.Combine(root, "profiles", n), ArtifactsDirectory = Path.Combine(root, "runs", n), ProxyServer = gateway.ProxyUri, Headless = true
                }, CancellationToken.None);
                passed = true;
            }
            catch (Exception ex) { error = ex.Message; }
            try { var (pass, detail) = judge(passed, error, runner.Observations); Result("Background", name, pass, detail); }
            catch (Exception ex) { Result("Background", name, false, ex.GetType().Name + ": " + ex.Message); }
            if (name.StartsWith("Page errors", StringComparison.Ordinal))
                consoleMechanisms = string.Join(", ", runner.Observations.ConsoleEntries().GroupBy(c => c.Source).Select(g => g.Key + " " + g.Count()));
            if (counter == 1) Info("Background capabilities · " + string.Join(" · ", runner.Observations.Capabilities.Select(c => c.Key + ": " + c.Value)));
        }
        Info("Background console sources observed in the console scenario · " + (consoleMechanisms.Length == 0 ? "none" : consoleMechanisms));
        var networkFile = Directory.Exists(Path.Combine(root, "runs")) ? Directory.GetFiles(Path.Combine(root, "runs"), "network.json", SearchOption.AllDirectories) : [];
        var leakedInEvidence = networkFile.Any(f => File.ReadAllText(f) is var t && (t.Contains("REDIRECTSECRET") || t.Contains("SECRETTOKEN0123456789") || t.Contains("buyer@example.com")));
        Result("Background", "Run evidence (network.json) is written for every run and contains no secrets", networkFile.Length == counter && !leakedInEvidence, $"files {networkFile.Length} of {counter}; secrets found {leakedInEvidence}");

        // ------------------------------------------------------------------ Overhead of the hub itself
        {
            var hub = new ObservationHub();
            var clock = Stopwatch.StartNew();
            using var self = Process.GetCurrentProcess();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 20000; i++)
            {
                var id = i.ToString();
                if (i % 100 == 0) { hub.EndAction(); hub.BeginAction("s" + i, "Step " + i, "click"); }
                hub.RequestStarted("t", id, "GET", $"https://shop.example/api/items/{i}?page=2&token=abc{i}def", "Fetch", "script");
                hub.ResponseReceived("t", id, 200, "OK", "application/json"); hub.RequestFinished("t", id, 1200);
                if (i % 10 == 0) hub.Console("t", "warning", "browser", "Mixed content warning for https://x.example/a?session=abcdef123456 " + i);
            }
            var perEvent = clock.Elapsed.TotalMilliseconds * 1000 / 20000 / 3.1;
            var allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / 20000.0;
            Result("Hub", "Observation cost is small and memory is bounded", perEvent < 15 && allocated < 64 * 1024 && hub.Requests().Count == hub.MaxRequests && hub.ConsoleEntries().Count == 1000,
                $"{perEvent:0.0} µs per event (redaction included); {allocated / 1024:0.0} KB allocated per request (transient); kept {hub.Requests().Count} requests and {hub.ConsoleEntries().Count} console lines, dropped {hub.DroppedRequests} / {hub.DroppedConsole}");
        }

        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}");
        await File.WriteAllLinesAsync(file, lines);
    }

    private static string Cut(string text) => text.Length <= 400 ? text : text[..400] + "…";
}
