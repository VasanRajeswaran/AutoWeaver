using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Observation;

namespace AutoWeaver;

/// <summary>
/// Recording signals (0.20.0), part of --network-console-check (AW_CHECK_FILTER=signals runs only this part): a real
/// recording in the Studio on the loopback signals fixture (browser input through the DevTools protocol, so the
/// recorder sees trusted events), then replays of the recorded steps in both engines: the replay waits for the recorded
/// Save request, reports when the page no longer sends it, and fails when the server refuses it.
/// </summary>
public partial class MainWindow
{
    private sealed record SignalRun(bool Passed, string Error, List<string> Log, ObservationHub Hub);

    private static async Task<bool> UntilAsync(Func<Task<bool>> condition, int seconds)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(seconds)) { if (await condition()) return true; await Task.Delay(50); }
        return false;
    }

    private static Workflow SignalFlow(SignalsFixtureSite site, IEnumerable<WorkflowStep> recorded, bool stripSignals)
    {
        var flow = new Workflow { Name = "Recording signals", StartUrl = site.Url + "app", ExecutionMode = "background" };
        foreach (var original in recorded)
        {
            // As saved and opened again; no recorded pause, so any wait comes from the signals alone.
            var step = JsonSerializer.Deserialize<WorkflowStep>(JsonSerializer.Serialize(original))!;
            step.DelayMs = 0;
            if (stripSignals) step.Signals = null;
            flow.Steps.Add(step);
        }
        return flow;
    }

    private static string ShowSignals(WorkflowStep? step) => step?.Signals == null ? "(none)" : string.Join(" | ", step.Signals.Requests.Select(r => $"{r.Method} {r.Path} {r.Type} {r.Status} {r.Ms} ms{(r.Wait ? " wait" : "")}{(r.Redirect.Length > 0 ? " → " + r.Redirect : "")}"));

    /// <summary>How long after the Save step began the next step began, whether it began after Save was answered, and when Save was answered (after its start).</summary>
    private static (double AfterSaveStartMs, bool AfterAnswer, double SaveMs) NextStepTiming(ObservationHub hub, WorkflowStep save, WorkflowStep next)
    {
        var marks = hub.Marks();
        var saveStart = marks.LastOrDefault(m => m is { Kind: "step", Status: "started" } && m.StepId == save.Id)?.Time;
        var nextStart = marks.LastOrDefault(m => m is { Kind: "step", Status: "started" } && m.StepId == next.Id)?.Time;
        var request = hub.Requests().LastOrDefault(r => r.Method == "POST" && r.Url.Contains("/api/settings/"));
        if (saveStart == null || nextStart == null || request == null) return (-1, false, -1);
        // Answered = its response status arrived (the page's fetch resolves then; the body may finish later).
        var answered = request.Responded ?? request.Finished ?? DateTimeOffset.MaxValue;
        return ((nextStart.Value - saveStart.Value).TotalMilliseconds, nextStart.Value >= answered.AddMilliseconds(-20), answered == DateTimeOffset.MaxValue ? -1 : (answered - request.Started).TotalMilliseconds);
    }

    /// <summary>Studio: records on the fixture, checks the recorded signals, replays. Returns the recorded steps for the Background part.</summary>
    internal static async Task<List<WorkflowStep>?> CheckRecordingSignalsStudioAsync(MainWindow window, SignalsFixtureSite site, Action<string, string, bool, string> result, Action<string> info)
    {
        var engine = window._engine;
        var recorded = new List<WorkflowStep>();
        void OnRecorded(WorkflowStep s) => recorded.Add(s);
        async Task Click(string selector)
        {
            using var target = JsonDocument.Parse(await engine.ExecuteScriptAsync($"window.__autoweaver.resolve({JsonSerializer.Serialize(selector)})"));
            var x = target.RootElement.GetProperty("x").GetDouble(); var y = target.RootElement.GetProperty("y").GetDouble();
            foreach (var type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
                await window.Browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type, x, y, button = type == "mouseMoved" ? "none" : "left", clickCount = type == "mouseMoved" ? 0 : 1 }));
        }
        Task<bool> Shows(string text, int seconds) => UntilAsync(async () => (await engine.ExecuteScriptAsync("document.getElementById('result')?.textContent || ''")).Contains(text), seconds);

        // ------------------------------------------------------------------ recording
        site.Mode = "ok";
        engine.Observations.Clear();
        await engine.NavigateAsync(site.Url + "app");
        await Task.Delay(1600);   // the page's polling is under way before the first action
        var pollsBefore = site.Polls;
        var eventsBefore = engine.Observations.Requests().Count;
        engine.StepRecorded += OnRecorded;
        var clock = Stopwatch.StartNew();
        try
        {
            await engine.StartRecordingAsync(includeStartingPage: false);
            await Click("#save");
            var saved = await Shows("Saved", 8);
            await Task.Delay(400);
            await Click("#load");
            var loaded = await Shows("Report 503", 5);
            await Task.Delay(300);
            await Click("#submit");
            var navigated = await UntilAsync(() => Task.FromResult(recorded.Any(s => s is { Kind: "navigate", Value: "checkpoint" } && s.Url.Contains("/done"))), 8);
            await engine.StopRecordingAsync();
            info($"Recording signals · recorded in {clock.ElapsedMilliseconds} ms: saved {saved}, report {loaded}, navigated {navigated}; steps: {string.Join(", ", recorded.Select(s => s.Kind + " '" + s.Label + "'"))}");
        }
        finally { engine.StepRecorded -= OnRecorded; if (engine.IsRecording) await engine.StopRecordingAsync(); }

        var save = recorded.FirstOrDefault(s => s.Kind == "click" && s.Label.Contains("Save"));
        var load = recorded.FirstOrDefault(s => s.Kind == "click" && s.Label.Contains("Load report"));
        var submit = recorded.FirstOrDefault(s => s.Kind == "click" && s.Label.Contains("Submit"));
        var polls = site.Polls - pollsBefore;
        var saveSignal = save?.Signals?.Requests.SingleOrDefault();
        result("Studio", "Recording signals: the Save click carries its fetch POST (method, path pattern, answer, time); the page's polling and another website's analytics are not linked",
            saveSignal is { Method: "POST", Path: "/api/settings/*", Type: "fetch", Status: "2xx", Wait: true } && saveSignal.Ms >= site.SaveDelayMs - 50 && save!.Signals!.Requests.Count == 1 && polls >= 5,
            $"save: {ShowSignals(save)}; polls during the recording {polls}");
        var loadSignal = load?.Signals?.Requests.SingleOrDefault();
        result("Studio", "Recording signals: a refused XMLHttpRequest (503) is recorded as a failed read, not waited for at replay",
            loadSignal is { Method: "GET", Path: "/api/report/*", Type: "fetch", Status: "5xx", Wait: false }, "load: " + ShowSignals(load));
        var submitSignal = submit?.Signals?.Requests.FirstOrDefault(r => r.Type == "document");
        result("Studio", "Recording signals: the form POST keeps its first address and where the redirect led",
            submitSignal is { Method: "POST", Path: "/submit", Status: "2xx", Redirect: "/done", Wait: true }, "submit: " + ShowSignals(submit));
        var stored = JsonSerializer.Serialize(recorded.Select(s => s.Signals));
        var leaked = new[] { "SECRETDRAFT", "SECRETTOKEN", "5521", "user=", "?", "ann", "Ann", "localhost", "event=" }.Where(stored.Contains).ToList();
        result("Studio", "Recording signals: no query value, body, token, cookie or other website is stored; steps that sent nothing carry nothing",
            leaked.Count == 0 && recorded.Where(s => s.Kind is "navigate" or "move" or "scroll").All(s => s.Signals == null),
            $"stored {stored.Length} characters for {recorded.Count} steps; leaked {(leaked.Count == 0 ? "nothing" : string.Join(", ", leaked))}");
        var collector = engine.RecordingSignalCollector;
        var observed = engine.Observations.Requests().Count - eventsBefore;
        info($"Recording signals overhead · last correlation {collector.LastCorrelationMicroseconds:0} µs and {collector.LastCorrelationBytes / 1024.0:0.0} KB (once per recorded action, after its window closed); per network event: 0 (no hook on the request path; the existing observer feeds the hub); requests observed during the recording {observed}; actions finalised {collector.Finalized}, open {collector.Open}");
        result("Studio", "Recording signals: correlation is cheap and nothing stays open after the recording", collector.LastCorrelationMicroseconds < 5000 && collector.Open == 0,
            $"{collector.LastCorrelationMicroseconds:0} µs, {collector.LastCorrelationBytes / 1024.0:0.0} KB, open {collector.Open}");
        if (save == null || load == null || submit == null) return null;

        // ------------------------------------------------------------------ replay
        async Task<SignalRun> Replay(string mode, bool strip)
        {
            site.Mode = mode;
            engine.Observations.Clear();
            var log = new List<string>();
            void OnLog(string line) { lock (log) log.Add(line); }
            engine.Log += OnLog;
            var flow = SignalFlow(site, recorded, strip);
            try
            {
                await engine.NavigateAsync(flow.StartUrl);
                await Task.Delay(1500);
                await engine.ReplayAsync(flow, new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, CancellationToken.None);
                return new SignalRun(true, "", log, engine.Observations);
            }
            catch (Exception ex) { return new SignalRun(false, ex.Message, log, engine.Observations); }
            finally { engine.Log -= OnLog; }
        }
        await RunJudgedReplaysAsync("Studio", site, save, load, Replay, result);
        return recorded;
    }

    /// <summary>The four replays, identical for both engines.</summary>
    private static async Task RunJudgedReplaysAsync(string engine, SignalsFixtureSite site, WorkflowStep save, WorkflowStep load, Func<string, bool, Task<SignalRun>> replay, Action<string, string, bool, string> result)
    {
        static string Cut(string s) => s.Length <= 300 ? s : s[..300] + "…";
        static string Waited(SignalRun run) { lock (run.Log) return run.Log.FirstOrDefault(l => l.Contains("Waited for POST /api/settings/*")) ?? ""; }
        // 1. Recorded signals: the next step begins only after the Save request was answered (not after a fixed delay).
        var saves = site.Saves;
        var ok = await replay("ok", false);
        var (after, afterAnswer, saveMs) = NextStepTiming(ok.Hub, save, load);
        result(engine, "Recording signals at replay: the run waits for the recorded Save request to be answered before the next step",
            ok.Passed && afterAnswer && after >= site.SaveDelayMs - 50 && Waited(ok).Length > 0 && site.Saves == saves + 1,
            $"next step began {after:0} ms after Save began; Save answered after {saveMs:0} ms; after the answer {afterAnswer}; log: {Cut(Waited(ok))}{(ok.Passed ? "" : "; error " + Cut(ok.Error))}");
        // 2. The same steps without signals (an earlier workflow): no wait, no mark; the run moves on while the page saves.
        var plain = await replay("ok", true);
        var (plainAfter, plainAfterAnswer, _) = NextStepTiming(plain.Hub, save, load);
        result(engine, "Recording signals at replay: a workflow without signals is not slowed (no wait, no check)",
            plain.Passed && Waited(plain).Length == 0 && !plain.Hub.Marks().Any(m => m.Kind == "signal"),
            $"next step began {plainAfter:0} ms after Save began (before its answer: {!plainAfterAnswer})");
        // 3. The page claims "Saved" but sends nothing: the missing effect is reported; the run is not failed for it.
        saves = site.Saves;
        var silent = await replay("silent", false);
        string warning; lock (silent.Log) warning = silent.Log.FirstOrDefault(l => l.StartsWith("Warning: the request this step sent when it was recorded (POST /api/settings/*)", StringComparison.Ordinal)) ?? "";
        result(engine, "Recording signals at replay: a Save that no longer sends its request is reported (the page still showed \"Saved\")",
            silent.Passed && warning.Contains("not observed") && silent.Hub.Marks().Any(m => m.Kind == "signal" && m.Status == "not observed" && m.StepId == save.Id) && site.Saves == saves,
            $"{Cut(warning)}{(silent.Passed ? "" : "; error " + Cut(silent.Error))}");
        // 4. The server refuses the change (500): the step fails with the reason and the next step never runs.
        var error = await replay("error", false);
        var loadRan = error.Hub.Marks().Any(m => m is { Kind: "step", Status: "started" } && m.StepId == load.Id);
        result(engine, "Recording signals at replay: a refused change (HTTP 500 where the recording saw 200) fails the step; nothing after it runs",
            !error.Passed && error.Error.Contains("500") && error.Error.Contains("did not accept") && !loadRan,
            $"next step ran {loadRan}; {Cut(error.Error)}");
    }

    /// <summary>Background: the steps recorded in the Studio, replayed by the background engine.</summary>
    internal static async Task CheckRecordingSignalsBackgroundAsync(List<WorkflowStep> recorded, SignalsFixtureSite site, BrowserProxyGateway gateway, string root, Action<string, string, bool, string> result)
    {
        var save = recorded.First(s => s.Kind == "click" && s.Label.Contains("Save"));
        var load = recorded.First(s => s.Kind == "click" && s.Label.Contains("Load report"));
        var counter = 0;
        async Task<SignalRun> Replay(string mode, bool strip)
        {
            site.Mode = mode;
            var runner = new PlaywrightWorkflowRunner();
            var log = new List<string>();
            runner.Log += line => { lock (log) log.Add(line); };
            var flow = SignalFlow(site, recorded, strip);
            flow.Steps.Insert(0, new WorkflowStep { Kind = "wait", Label = "Page settles", DelayMs = 1500, TimeoutMs = 2000 });
            var n = "signals" + (++counter);
            try
            {
                await runner.RunAsync(flow, new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, new BackgroundBrowserOptions
                {
                    ProfileDirectory = Path.Combine(root, "signals-profiles", n), ArtifactsDirectory = Path.Combine(root, "signals-runs", n), ProxyServer = gateway.ProxyUri, Headless = true
                }, CancellationToken.None);
                return new SignalRun(true, "", log, runner.Observations);
            }
            catch (Exception ex) { return new SignalRun(false, ex.Message, log, runner.Observations); }
        }
        await RunJudgedReplaysAsync("Background", site, save, load, Replay, result);
    }
}
