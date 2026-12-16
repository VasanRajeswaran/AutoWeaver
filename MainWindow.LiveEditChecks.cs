using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// --live-step-edit-check: a real Studio workflow runs (the Studio's own Run button, its run copy, its run connection, the
/// engine's run loop) on a loopback page while steps are deleted through the editor's own commands: the Delete key on the
/// step list, the toolbar's Delete button and Step › Delete, during a long step, during a scroll, while paused, and on the
/// running step itself (0.20.6: deleted as soon as it has finished). The fixture's server counts every click that reached
/// it, so which steps really ran (exactly once, in order, deleted ones never) is measured, not inferred. Browser input
/// only; loopback only. 0.20.6 adds scenario 5 (live editing while running, the execution controller, record a step
/// here at the anchor, the run's overlay). AW_CHECK_FILTER (a regular expression) picks scenarios by key: pending,
/// condition, moves, added, live.
/// </summary>
public partial class MainWindow
{
    /// <summary>Checks only: a loopback page whose buttons report each click to the server, in order.</summary>
    private sealed class LiveEditSite : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accept;
        public string Url { get; }
        public readonly ConcurrentQueue<(DateTime At, string Button)> Hits = new();
        public readonly ConcurrentQueue<string> ReportStatuses = new();
        public void Reset() { while (Hits.TryDequeue(out _)) { } }
        public string Order => string.Join(" ", Hits.Select(h => h.Button));

        public LiveEditSite()
        {
            _listener.Start();
            Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/";
            _accept = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try { while (!_stop.IsCancellationRequested) { var c = await _listener.AcceptTcpClientAsync(_stop.Token); _ = ServeAsync(c); } }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private const string Page = """
            <!doctype html><html><head><meta charset="utf-8"><title>Live edits</title>
            <style>button{display:block;margin:10px;padding:8px 18px;font-size:16px}</style></head><body>
            <p id="status">Ready</p>
            <button id="b1">One</button><button id="b2">Two</button><button id="b3">Three</button><button id="b4">Four</button>
            <input id="t1" autocomplete="off"><button id="send">Send</button>
            <div style="height:18000px;background:linear-gradient(#fff,#ddd)"></div>
            <button id="b5">Five</button><button id="b6">Six</button><button id="b7">Seven</button><button id="b8">Eight</button>
            <div style="height:600px"></div>
            <script>
              document.querySelectorAll('button').forEach(b => b.addEventListener('click', () => {
                document.getElementById('status').textContent = 'Clicked ' + b.id;
                const typed = b.id === 'send' ? '-' + encodeURIComponent(document.getElementById('t1').value) : '';
                fetch('/hit?b=' + b.id + typed, { method: 'POST' });
              }));
            </script></body></html>
            """;

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            try
            {
                var stream = client.GetStream();
                var head = new StringBuilder(); var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(one, _stop.Token) == 0) return; head.Append((char)one[0]); }
                var target = head.ToString().Split("\r\n")[0].Split(' ')[1];
                var body = "ok"; var type = "text/plain";
                if (target.StartsWith("/hit?b=", StringComparison.Ordinal)) Hits.Enqueue((DateTime.UtcNow, target[7..]));
                else if (target.StartsWith("/page", StringComparison.Ordinal)) { body = Page; type = "text/html; charset=utf-8"; }
                else if (target.StartsWith("/api.php", StringComparison.Ordinal))
                {
                    var lengthHeader=head.ToString().Split("\r\n").First(h=>h.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase));
                    var length=int.Parse(lengthHeader.Split(':')[1].Trim());
                    if(length is <1 or >1048576)throw new IOException("Invalid fixture report size");
                    var payload=new byte[length];await stream.ReadExactlyAsync(payload,_stop.Token);
                    var text=Encoding.UTF8.GetString(payload);
                    using var data=System.Text.Json.JsonDocument.Parse(text[text.IndexOf('{')..(text.LastIndexOf('}')+1)]);
                    if(data.RootElement.TryGetProperty("status",out var status))ReportStatuses.Enqueue(status.GetString()??"");
                    body=System.Text.Json.JsonSerializer.Serialize(new {ok=true,job_id=data.RootElement.GetProperty("job_id").GetString(),screenshots=0});type="application/json";
                }
                var bytes = Encoding.UTF8.GetBytes(body);
                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, _stop.Token); await stream.WriteAsync(bytes, _stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); try { await _accept; } catch (Exception) { } }
    }

    internal static async Task CheckLiveStepEditsAsync(string file)
    {
        var lines = new List<string> { "INFO · loopback page; the Studio's own Run button (a Direct connection from Preferences › Network › Connections, isolated test data), its run copy and run loop; deletions through the Delete key, the toolbar, Step › Delete and the list's menu. Browser input only." };
        var ok = true;
        var filter = Environment.GetEnvironmentVariable("AW_CHECK_FILTER") is { Length: > 0 } pattern ? new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase) : null;
        bool Scenario(string key) => filter == null || filter.IsMatch(key);
        void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {name} · {detail}"); File.WriteAllLines(file, lines); }
        void Info(string text) { lines.Add("INFO · " + text); File.WriteAllLines(file, lines); }
        await using var site = new LiveEditSite();
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        try
        {
            window.Show();
            var clock = Stopwatch.StartNew();
            while (!window._ready && clock.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(30);
            if (!window._ready) { Result("Studio start", false, "the Studio was not ready within 60 s"); return; }
            var engine = window._engine;
            engine.Proxy.UseDirect();
            window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            var list = window.StepsList;
            async Task<bool> Until(Func<bool> condition, int ms)
            {
                var timer = Stopwatch.StartNew();
                while (!condition()) { if (timer.ElapsedMilliseconds > ms) return false; await Task.Delay(10); }
                return true;
            }
            void Select(params WorkflowStep[] steps) { list.SelectedItems.Clear(); foreach (var s in steps) list.SelectedItems.Add(s); }
            void PressDelete() => list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list)!, Environment.TickCount, Key.Delete) { RoutedEvent = Keyboard.KeyDownEvent });
            Button Toolbar(string tip) => FindVisuals<Button>(window).First(b => b.ToolTip as string == tip);
            // A command a person cannot reach (disabled control) must not count as working: refuse to click it.
            var unreachable = new List<string>();
            void Click(ButtonBase button) { if (!button.IsEnabled || !button.IsVisible) unreachable.Add(button.ToolTip as string ?? button.Name); button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
            void Choose(MenuItem item, MenuItem? parent = null) { if (!item.IsEnabled || parent is { IsEnabled: false }) unreachable.Add(item.Name); item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); }
            var page = site.Url + "page";
            WorkflowStep Press(string id, string label, int delay = 0) => new() { Kind = "click", Label = label, Selector = "#" + id, Url = page, DelayMs = delay, TimeoutMs = 15000 };
            // The run's connection: a Direct Internet connection chosen for these workflows in Preferences › Network &
            // Connections (isolated test data), so the Run button's own path prepares the run without any VPN.
            var direct = new NetworkProfile { Name = "Loopback check (direct)", Type = "direct" };
            new NetworkProfileStore().Save(new NetworkSettings { Profiles = { direct }, DirectConsent = true });
            async Task StartAsync(Workflow flow)
            {
                site.Reset();
                flow.NetworkProfileId = direct.Id;
                window._store.Save(flow); // User-owned file fixture; Save no longer opens a modal Save As dialog.
                window.SetWorkflow(flow);
                await Until(() => list.Items.Count == flow.Steps.Count, 5000);
                Click(window.RunButton);   // the Studio's Run button: RunAsync, the run copy, the connection, the engine
                await Until(() => window._running, 10000);
            }

            if (Scenario("remote-stop"))
            {
                var reportField=typeof(BrowserAutomation).GetField("_reportRuns",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
                var oldReportRuns=(bool)reportField.GetValue(engine)!;var oldSuppressed=JobReporting.Suppressed;
                try
                {
                    reportField.SetValue(engine,true);JobReporting.Suppressed=false;
                    JobReporting.Save(true,new Uri(page).GetLeftPart(UriPartial.Authority)+"/api.php","fixture-key",JobReportSettings.NoRuns,false,false);
                    var waiting=new WorkflowStep {Kind="wait",Label="Waiting for remote stop",DelayMs=60000};
                    var never=Press("b1","Must not execute after stop");
                    var stopFlow=new Workflow {Name="Remote stop fixture",StartUrl=page,Steps=new(){waiting,never}};
                    await StartAsync(stopFlow);
                    var started=await Until(()=>waiting.Status=="Running",15000);
                    engine.Pause();
                    var wasPaused=engine.IsPaused;
                    var queueStore=new BackgroundJobStore();
                    var active=RemoteRunControl.Active(queueStore.RootDirectory).Single(r=>r.WorkflowName==stopFlow.Name);
                    var command=System.Text.Json.JsonSerializer.SerializeToElement(new {id=Guid.NewGuid().ToString("N"),agent_id="fixture",operation="stop_run",job_id=active.ReportId,expires_at=DateTimeOffset.UtcNow.AddMinutes(1)});
                    RemoteScheduler.Apply(queueStore,window._store,command,"fixture");
                    var ended=await Until(()=>!window._running,15000);
                    Result("Remote stop ends a paused Studio run and prevents its next action",started&&wasPaused&&ended&&!window._lastRunSucceeded&&never.Status!="Passed"&&site.Order=="",
                        $"started {started}; paused {wasPaused}; ended {ended}; next status {never.Status}; actions [{site.Order}]");
                    Result("Ended Studio execution removes its remote-control registration",!RemoteRunControl.Active(queueStore.RootDirectory).Any(r=>r.ReportId==active.ReportId),"report ID is no longer active");
                    var reported=await Until(()=>site.ReportStatuses.Contains("cancelled"),5000);
                    Result("Remote Studio stop delivers a final cancelled report",reported,"local report endpoint received cancelled status");
                }
                finally {reportField.SetValue(engine,oldReportRuns);JobReporting.Suppressed=oldSuppressed;}
            }
            if (Scenario("settings"))
            {
                var firstWait = new WorkflowStep { Kind = "wait", Label = "First wait", DelayMs = 3000 };
                var secondWait = new WorkflowStep { Kind = "wait", Label = "Second wait", DelayMs = 1500 };
                var settingsFlow = new Workflow { Name = "Live settings", StartUrl = page, Steps = new() { firstWait, secondWait } };
                await StartAsync(settingsFlow);
                var started = await Until(() => firstWait.Status == "Running", 15000);
                settingsFlow.NaturalScrolling = true;
                settingsFlow.ConsolePolicy = new() { Default = "warn" };
                window._dirty = true;
                var nextStarted = await Until(() => secondWait.Status == "Running", 15000);
                var copied = window._editingRun is { NaturalScrolling: true, ConsolePolicy.Default: "warn" };
                var finished = await Until(() => !window._running, 15000);
                Result("Workflow-level settings reach the run at an unchanged-order step boundary",
                    started && nextStarted && copied && finished && window._lastRunSucceeded,
                    $"started {started}; next {nextStarted}; copied {copied}; finished {finished}");
            }

            // ------------------------------------------------ 1. the pending-step loop (no conditions)
            if (Scenario("pending"))
            {
                WorkflowStep one = Press("b1", "One"), two = Press("b2", "Two"), three = Press("b3", "Three"), four = Press("b4", "Four"), five = Press("b5", "Five"),
                    six = Press("b6", "Six"), seven = Press("b7", "Seven"), eight = Press("b8", "Eight");
                var wait = new WorkflowStep { Kind = "wait", Label = "Wait 2.5 s", DelayMs = 2500, TimeoutMs = 5000 };
                var scroll = new WorkflowStep { Kind = "scroll", Label = "Scroll far down", Url = page, Y = 15000, DelayMs = 0, TimeoutMs = 120000 };
                var flow = new Workflow { Name = "Live edits · pending loop", StartUrl = page, NaturalScrolling = true };
                foreach (var s in new[] { one, two, wait, three, scroll, four, five, six, seven, eight }) flow.Steps.Add(s);
                await StartAsync(flow);
                var started = window._running;

                // During the long wait: the running step itself is deleted as soon as it has finished (0.20.6; before, it
                // was refused), then two completed steps and a future one go in one Delete key press.
                var waitRunning = await Until(() => wait.Status == "Running", 20000);
                Select(wait); PressDelete();
                var refusal = window.LastStepEditMessage ?? "";
                var refused = flow.Steps.Contains(wait) && wait.Status == "Running" && refusal.Contains("deleted as soon as it has finished", StringComparison.Ordinal);
                Select(one, two, three); PressDelete();
                var firstDelete = !flow.Steps.Contains(one) && !flow.Steps.Contains(two) && !flow.Steps.Contains(three) && wait.Status == "Running";

                // During the scroll: a future step goes through the toolbar's Delete button while the page is still moving.
                var scrollRunning = await Until(() => scroll.Status == "Running", 30000);
                await Task.Delay(400);
                var y0 = await engine.ExecuteScriptAsync("scrollY"); var t0 = clock.ElapsedMilliseconds;
                Select(four); Click(Toolbar("Delete step (Del)"));
                var midScroll = scroll.Status == "Running";
                var y1 = await engine.ExecuteScriptAsync("scrollY"); var t1 = clock.ElapsedMilliseconds;
                // Pause (0.20.6: at the run's next safe point, the same command as Control) once the scroll has finished;
                // the later Six and the last step, Eight, go through Step › Delete; then Resume.
                await Until(() => scroll.Status == "Passed", 120000);
                Click(window.PauseButton);
                var paused = await Until(() => engine.IsPaused, 20000);
                var y2 = await engine.ExecuteScriptAsync("scrollY"); var t2 = clock.ElapsedMilliseconds;
                Select(six, eight);
                Choose(window.StepDeleteMenuItem, window.StepMenu);
                var pausedDelete = !flow.Steps.Contains(six) && !flow.Steps.Contains(eight) && engine.IsPaused;
                Click(window.PauseButton);
                var finished = await Until(() => !window._running, 60000);
                await Task.Delay(500);   // the last click's report reaches the server
                Info($"scroll positions while deleting: {y0} px at {t0} ms, {y1} px at {t1} ms (deleted between), {y2} px at {t2} ms (scroll finished, paused)");
                Result("Started through the Studio's Run button", started && waitRunning, $"running {started}; wait step observed running {waitRunning}");
                Result("The running step deleted (Delete key): it keeps running, is deleted as soon as it has finished, with a clear message", refused && !flow.Steps.Contains(wait), $"message: {refusal}; still listed {flow.Steps.Contains(wait)}");
                Result("Two completed steps and a future one deleted at once while a long step runs (Delete key)", firstDelete, $"remaining: {string.Join(", ", flow.Steps.Select(s => s.Label))}");
                Result("A future step deleted from the toolbar while the scroll step is moving the page; the scroll is not interrupted", scrollRunning && midScroll && double.TryParse(y1, out var mid) && double.TryParse(y2, out var end) && mid < end && end > 14000,
                    $"scroll running at delete {midScroll}; {y1} px then {y2} px");
                Result("While paused at a step boundary, a later step and the last step deleted (Step › Delete); Resume continues", paused && pausedDelete && finished, $"paused {paused}; deleted {pausedDelete}; finished {finished}");
                var order = site.Order;
                Result("Server: exactly the remaining clicks ran, once each, in order; deleted steps never ran", order == "b1 b2 b5 b7", $"clicks seen by the server: [{order}] (expected [b1 b2 b5 b7])");
                Result("The run ended successfully with nothing left (terminal state)", window._lastRunSucceeded && engine.LastRunQueue?.Running == null && five.Status == "Passed" && seven.Status == "Passed",
                    $"succeeded {window._lastRunSucceeded}; Five {five.Status}, Seven {seven.Status}");
                var queue = engine.LastRunQueue!;
                var record = queue.History.Count(h => (h.StepId == one.Id || h.StepId == two.Id) && h.State == StepRunState.Completed) == 2
                    && queue.DeletedDuringRun.Count == 7 && queue.DeletedDuringRun.Where(d => d.LastState == StepRunState.Pending).Select(d => d.Step.Label).OrderBy(x => x).SequenceEqual(["Eight", "Four", "Six", "Three"]);
                Result("The run's record keeps the deleted completed steps' results and lists the deleted pending ones as never run", record,
                    $"{queue.DeletedDuringRun.Count} deleted: {string.Join(", ", queue.DeletedDuringRun.Select(d => d.Step.Label + " (" + d.LastState + ")"))}");
                window.Save_Click(window, new RoutedEventArgs());
                var reloaded = window._store.LoadAll().SingleOrDefault(w => w.Id == flow.Id);
                Result("Saved and reloaded: the edited workflow without the deleted steps", reloaded != null && reloaded.Steps.Select(s => s.Label).SequenceEqual(["Scroll far down", "Five", "Seven"]),
                    "reloaded: " + string.Join(", ", reloaded?.Steps.Select(s => s.Label) ?? Array.Empty<string>()));
            }

            // ------------------------------------------------ 2. the condition flow (a workflow with a condition)
            if (Scenario("condition"))
            {
                WorkflowStep one = Press("b1", "One"), two = Press("b2", "Two"), three = Press("b3", "Three"), four = Press("b4", "Four");
                var wait = new WorkflowStep { Kind = "wait", Label = "Wait 2 s", DelayMs = 2000, TimeoutMs = 5000 };
                // Always true; its ELSE (never taken) skips Four, so Four is a step this condition names.
                var done = new WorkflowStep { Kind = "condition", Label = "Status shown?", DelayMs = 0,
                    Condition = new() { Branches = { new() { When = new() { Type = "rule", Left = "yes", Operator = "equals", Right = "yes" }, Then = new() } }, Else = new() { Type = "skipSteps", Targets = { four.Id } } } };
                var flow = new Workflow { Name = "Live edits · condition flow", StartUrl = page };
                foreach (var s in new[] { one, wait, two, three, four, done }) flow.Steps.Add(s);
                await StartAsync(flow);
                var waitRunning = await Until(() => wait.Status == "Running", 20000);
                // Paused at the boundary before Two (the flow has already chosen it): the completed first step and Two go
                // together (the list's own menu). The walk must continue right after them, at Three (not at a shifted
                // index, which skipped Three before 0.20.0). Four, which the condition names, cannot be deleted.
                Click(window.PauseButton);
                var paused = await Until(() => engine.IsPaused, 30000);
                var next = engine.LiveRun?.AfterNext().FirstOrDefault()?.Label;   // paused during the wait: Two comes after it
                Select(one, two);
                Choose(window.StepsListDeleteMenuItem);
                var deleted = !flow.Steps.Contains(one) && !flow.Steps.Contains(two);
                Select(four); PressDelete();
                var refusal = window.LastStepEditMessage ?? "";
                var refused = flow.Steps.Contains(four) && refusal.Contains("the condition 'Status shown?' skips it", StringComparison.Ordinal);
                Click(window.PauseButton);
                var finished = await Until(() => !window._running, 60000);
                await Task.Delay(500);
                var order = site.Order;
                Result("Condition flow: paused before the next step, it and a completed step deleted (list menu); the walk continues right after them", waitRunning && paused && next == "Two" && deleted && finished && order == "b1 b3 b4" && window._lastRunSucceeded && done.Status == "Passed",
                    $"paused before {next}; clicks seen by the server: [{order}] (expected [b1 b3 b4]); condition {done.Status}; succeeded {window._lastRunSucceeded}");
                Result("Condition flow: a step the condition names cannot be deleted during the run; nothing is deleted", refused, "message: " + refusal);
            }
            // ------------------------------------------------ 3. moving and adding steps (0.20.4), a new {{variable}} on Resume
            if (Scenario("moves"))
            {
                WorkflowStep one = Press("b1", "One"), two = Press("b2", "Two"), three = Press("b3", "Three"), four = Press("b4", "Four"), behind = Press("b6", "Added between done steps");
                var wait = new WorkflowStep { Kind = "wait", Label = "Wait 2.5 s", DelayMs = 2500, TimeoutMs = 5000 };
                var type = new WorkflowStep { Kind = "fill", Label = "Type the word", Selector = "#t1", Value = "{{word}}", Url = page, DelayMs = 0, TimeoutMs = 15000 };
                var send = Press("send", "Send");
                var flow = new Workflow { Name = "Live edits · moves and a new variable", StartUrl = page };
                foreach (var s in new[] { one, two, wait, three, four }) flow.Steps.Add(s);
                await StartAsync(flow);
                var waitRunning = await Until(() => wait.Status == "Running", 20000);
                // While the run goes (not paused), moving works (0.20.6): Four goes above Three at once in the editor; the
                // run picks it up at its next step boundary.
                Select(four);
                var upButton = Toolbar("Move up (Alt+Up)");
                var upEnabledWhileRunning = upButton.IsEnabled;
                Click(upButton);
                var movedWhileRunning = string.Join(",", flow.Steps.Select(s => s.Label)) == "One,Two,Wait 2.5 s,Four,Three" && wait.Status == "Running";
                // Paused before Three: One (done) goes to the end, Four (not run yet) goes to the top, a step is added between
                // two done steps (behind the run) and two steps using a new {{word}} in front of Three.
                Click(window.PauseButton);
                var paused = await Until(() => engine.IsPaused, 30000);
                for (var i = 0; i < 4; i++) { Select(one); Click(Toolbar("Move down (Alt+Down)")); }
                for (var i = 0; i < 3; i++) { Select(four); Click(Toolbar("Move up (Alt+Up)")); }
                flow.Steps.Insert(flow.Steps.IndexOf(two) + 1, behind);
                flow.Steps.Insert(flow.Steps.IndexOf(three), type); flow.Steps.Insert(flow.Steps.IndexOf(three), send);
                var editedOrder = string.Join(", ", flow.Steps.Select(s => s.Label));
                // Resume: the new variable is asked for. Cancel keeps the run paused.
                var prompts = new List<string>();
                VariableDialog.ShownForChecks = dialog => { prompts.Add(string.Join(",", dialog.Names) + "|" + dialog.AcceptLabel + "|" + dialog.Title); dialog.AnswerForChecks(null); };
                Click(window.PauseButton);
                await Task.Delay(300);
                var stillPaused = engine.IsPaused && window._running && window.LastResumeVariablePrompt.SequenceEqual(["word"]) && site.Order == "b1 b2";
                VariableDialog.ShownForChecks = dialog => { prompts.Add(string.Join(",", dialog.Names) + "|" + dialog.AcceptLabel + "|" + dialog.Title); dialog.AnswerForChecks(new Dictionary<string, string> { ["word"] = "pear" }); };
                Click(window.PauseButton);
                var finished = await Until(() => !window._running, 60000);
                VariableDialog.ShownForChecks = null;
                await Task.Delay(500);
                var order = site.Order;
                Result("Moving a step while the run goes (not paused) works at once in the editor (0.20.6)", waitRunning && upEnabledWhileRunning && movedWhileRunning, $"wait running {waitRunning}; toolbar Move up enabled {upEnabledWhileRunning}; moved {movedWhileRunning}");
                Result("Resume asks for a {{variable}} added while paused; Cancel keeps the run paused (nothing more runs)", paused && stillPaused && prompts.Count == 2 && prompts[0] == "word|Resume|New Runtime Variables",
                    $"paused {paused}; after Cancel still paused {stillPaused}; prompts: {string.Join(" / ", prompts)}");
                Result("Paused moves and additions by identity: the moved completed step never runs again, the moved upcoming step runs, the step added between done steps waits, the new variable's value is used",
                    finished && window._lastRunSucceeded && order == "b1 b2 b4 send-pear b3" && type.Value == "{{word}}" && behind.Status != "Passed",
                    $"edited order: {editedOrder}; clicks seen by the server: [{order}] (expected [b1 b2 b4 send-pear b3]); succeeded {window._lastRunSucceeded}; the value was not saved in the step {type.Value == "{{word}}"}");
            }

            // ------------------------------------------------ 4. a condition added while paused to a run that had none (0.20.4)
            if (Scenario("added"))
            {
                WorkflowStep one = Press("b1", "One"), two = Press("b2", "Two"), three = Press("b3", "Three"), four = Press("b4", "Four");
                var wait = new WorkflowStep { Kind = "wait", Label = "Wait 2 s", DelayMs = 2000, TimeoutMs = 5000 };
                var flow = new Workflow { Name = "Live edits · condition added while paused", StartUrl = page };
                foreach (var s in new[] { one, wait, two, three, four }) flow.Steps.Add(s);
                await StartAsync(flow);
                var waitRunning = await Until(() => wait.Status == "Running", 20000);
                Click(window.PauseButton);
                var paused = await Until(() => engine.IsPaused, 30000);
                var skip = new WorkflowStep { Kind = "condition", Label = "Skip Four?", DelayMs = 0,
                    Condition = new() { Branches = { new() { When = new() { Type = "rule", Left = "yes", Operator = "equals", Right = "yes" }, Then = new() { Type = "skipSteps", Targets = { four.Id } } } } } };
                flow.Steps.Insert(flow.Steps.IndexOf(three), skip);
                Click(window.PauseButton);
                var finished = await Until(() => !window._running, 60000);
                await Task.Delay(500);
                var order = site.Order;
                Result("A condition added while paused to a run without conditions counts at once (before 0.20.4: from the next repetition)", waitRunning && paused && finished && window._lastRunSucceeded && order == "b1 b2 b3" && four.Status == "Skipped by a condition" && skip.Status == "Passed",
                    $"clicks seen by the server: [{order}] (expected [b1 b2 b3]); Four: {four.Status}; condition: {skip.Status}; succeeded {window._lastRunSucceeded}");
            }
            // ------------------------------------------------ 5. live editing while running, one controller, record a step here (0.20.6)
            if (Scenario("live")) await CheckLiveEditing0206Async(window, site, page, StartAsync, Until, Select, Click, Result, Info);
            {
                Result("Every Delete command used during the runs was enabled and visible to a person (not only reachable from code)", unreachable.Count == 0 && window.StepsList.IsEnabled,
                    unreachable.Count == 0 ? "all enabled" : "disabled: " + string.Join(", ", unreachable));
            }
        }
        catch (Exception ex) { Result("Live step edit check", false, ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            window.Close();
            lines.Add(ok ? "ALL PASSED" : "SOME FAILED");
            File.WriteAllLines(file, lines);
        }
    }

    private static IEnumerable<T> FindVisuals<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var inner in FindVisuals<T>(child)) yield return inner;
        }
    }
}
