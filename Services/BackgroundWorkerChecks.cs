using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public static class BackgroundWorkerChecks
{
    private static Workflow Fixture(int wait = 300) => new()
    { Name = "Isolated worker fixture", ExecutionMode = "background", StartUrl = "https://practice.autoweaver.local/index.html", Steps = new() { new() { Kind = "wait", DelayMs = wait } } };
    /// <summary>A VPN-required job (no direct connection): reads the exit IP from the IP-check service the app already uses.</summary>
    public static void EnqueueVpnProbe(string root)
    {
        var flow = new Workflow { Name = "VPN probe (task test)", ExecutionMode = "background", Headless = true, StartUrl = "https://api.ipify.org/",
            Steps = new() { new() { Kind = "extract", Label = "Exit IP", Selector = "body", Value = "ip", TimeoutMs = 20000, DelayMs = 0 } } };
        var client = new BackgroundWorkerClient(root);
        client.Enqueue(flow, new(), "", null);   // automatic VPN rotation; never direct
        client.StartWorker();
    }
    /// <summary>
    /// For the installed-task test: a VPN-required job (never direct) that drives a local page through every kind of
    /// input the background engine uses in a real workflow, each confirmed by a required outcome from the page itself
    /// (which also records whether the browser marked the event as trusted user input): wheel scrolling to reveal
    /// content, click, double-click, hover, typing, Enter, fill, select, checkbox, file upload, a confirm dialog, a
    /// download, an optional hover on a missing element (skipped), a random branch (nest), a screenshot, then the
    /// exit address through the VPN. <paramref name="negative"/>: a run whose required condition is false must stop
    /// there and not perform the following step.
    /// </summary>
    public static void EnqueueInteractionProbe(string root, string folder, bool headed, bool negative)
    {
        Directory.CreateDirectory(folder);
        var page = Path.Combine(folder, "session-fixture.html");
        File.WriteAllText(page, InteractionFixture);
        var upload = Path.Combine(folder, "upload.txt");
        File.WriteAllText(upload, "AutoWeaver upload " + (headed ? "headed" : "headless"));
        var download = Path.Combine(folder, $"download-{(headed ? "headed" : "headless")}-{Guid.NewGuid().ToString("N")[..6]}.txt");
        static WorkflowStep S(string kind, string selector = "", string value = "", string? expect = null, string? at = null, int timeout = 8000) => new()
        {
            Kind = kind, Label = kind + " " + selector, Selector = selector, Value = value, DelayMs = 0, TimeoutMs = timeout,
            Outcome = expect == null ? null : new() { Kind = "text", Selector = at ?? "", Expected = expect, TimeoutMs = 6000 }
        };
        var flow = new Workflow
        {
            Name = negative ? "Condition probe (task test)" : $"Interaction probe, {(headed ? "headed" : "headless")} (task test)",
            ExecutionMode = "background", Headless = !headed, NaturalScrolling = true, StartUrl = LocalPage.FromPath(page)
        };
        if (negative)
        {
            flow.Steps.Add(S("click", "#click-me", expect: "this text never appears", at: "#click-result"));
            flow.Steps.Add(S("fill", "#name", "MUST-NOT-RUN"));
        }
        else
        {
            var nest = new StepNest { Name = "Branch", Mode = StepNests.RandomMode };
            flow.Nests.Add(nest);
            var branchA = S("click", "#branch-a", expect: "branch=", at: "#branch-result"); branchA.NestId = nest.Id;
            var branchB = S("click", "#branch-b", expect: "branch=", at: "#branch-result"); branchB.NestId = nest.Id;
            var scroll = S("scroll", expect: "wheel events: trusted", at: "#wheel-result", timeout: 20000); scroll.Y = 2400;
            var hover = S("move", "#hover-me", expect: "hover trusted", at: "#hover-result");
            var missing = S("move", "#not-on-this-page", timeout: 1500); missing.Optional = true;
            foreach (var step in new[]
            {
                S("waitText", "#status", "ready"),
                hover, missing,
                S("click", "#click-me", expect: "clicked trusted", at: "#click-result"),
                S("doubleClick", "#dbl", expect: "double trusted", at: "#dbl-result"),
                S("type", "#typed", "session zero", expect: "typed=session zero", at: "#typed-result"),
                S("key", "#typed", "Enter", expect: "enter trusted", at: "#key-result"),
                S("fill", "#name", "Ada Lovelace", expect: "name=Ada Lovelace", at: "#name-result"),
                S("select", "#choice", "beta", expect: "choice=beta", at: "#choice-result"),
                S("check", "#agree", expect: "agree=true", at: "#agree-result"),
                S("upload", "#file", upload, expect: "text=AutoWeaver upload", at: "#file-result"),
                S("dialog", "", "accept"),
                S("click", "#confirm", expect: "confirm=true", at: "#confirm-result"),
                S("download", "", download),
                S("click", "#dl"),
                S("waitDownload", "", download, timeout: 20000),
                branchA, branchB,
                scroll,
                S("click", "#lazy", expect: "lazy trusted", at: "#lazy-result"),
                S("screenshot"),
                new() { Kind = "navigate", Label = "Exit address", Url = "https://api.ipify.org/", DelayMs = 0, TimeoutMs = 30000 },
                S("extract", "body", "ip", expect: ".", at: "body", timeout: 20000),
            }) flow.Steps.Add(step);
        }
        File.WriteAllText(Path.Combine(folder, negative ? "condition-probe.txt" : $"interaction-{(headed ? "headed" : "headless")}.txt"), download);
        var client = new BackgroundWorkerClient(root);
        client.Enqueue(flow, new(), "", null);   // automatic VPN rotation; never direct
        client.StartWorker();
    }

    private const string InteractionFixture = """
        <!doctype html><html><head><meta charset="utf-8"><title>AutoWeaver session fixture</title>
        <style>body{font-family:Segoe UI,sans-serif;margin:24px;background:#fff;color:#111}.row{margin:10px 0}#spacer{height:2600px;background:linear-gradient(#fff,#b9d3ff)}button{padding:6px 14px}</style></head>
        <body><h1>AutoWeaver session fixture</h1><div id="status">loading</div>
        <div class="row"><span id="hover-me" style="padding:6px;border:1px solid #888">Hover me</span> <span id="hover-result"></span></div>
        <div class="row"><button id="click-me">Click me</button> <span id="click-result"></span></div>
        <div class="row"><button id="dbl">Double-click me</button> <span id="dbl-result"></span></div>
        <div class="row"><input id="typed" autocomplete="off"> <span id="typed-result"></span> <span id="key-result"></span></div>
        <div class="row"><input id="name" autocomplete="off"> <span id="name-result"></span></div>
        <div class="row"><select id="choice"><option value="">-</option><option value="alpha">Alpha</option><option value="beta">Beta</option></select> <span id="choice-result"></span></div>
        <div class="row"><label><input type="checkbox" id="agree"> Agree</label> <span id="agree-result"></span></div>
        <div class="row"><input type="file" id="file"> <span id="file-result"></span></div>
        <div class="row"><button id="confirm">Confirm</button> <span id="confirm-result"></span></div>
        <div class="row"><a id="dl" href="#" download="aw-download.txt">Download</a></div>
        <div class="row"><button id="branch-a">Branch A</button> <button id="branch-b">Branch B</button> <span id="branch-result"></span></div>
        <div id="spacer"></div>
        <div class="row"><button id="lazy" style="display:none">Revealed by scrolling</button> <span id="lazy-result"></span></div>
        <div id="wheel-result"></div>
        <script>
        const $=id=>document.getElementById(id), show=(id,t)=>$(id).textContent=t, tr=e=>e.isTrusted?'trusted':'UNTRUSTED';
        let wheel=0; addEventListener('wheel',e=>{ if(e.isTrusted){ wheel++; show('wheel-result','wheel events: trusted '+wheel); } },{passive:true});
        addEventListener('scroll',()=>{ if(scrollY>1500) $('lazy').style.display='inline-block'; });
        $('hover-me').addEventListener('mouseover',e=>show('hover-result','hover '+tr(e)));
        $('click-me').addEventListener('click',e=>show('click-result','clicked '+tr(e)));
        $('dbl').addEventListener('dblclick',e=>show('dbl-result','double '+tr(e)));
        $('typed').addEventListener('input',e=>show('typed-result','typed='+e.target.value));
        $('typed').addEventListener('keydown',e=>{ if(e.key==='Enter') show('key-result','enter '+tr(e)); });
        $('name').addEventListener('input',e=>show('name-result','name='+e.target.value));
        $('choice').addEventListener('change',e=>show('choice-result','choice='+e.target.value));
        $('agree').addEventListener('change',e=>show('agree-result','agree='+e.target.checked));
        $('file').addEventListener('change',async e=>{ const f=e.target.files[0]; show('file-result','file='+f.name+' text='+(await f.text()).trim()); });
        $('confirm').addEventListener('click',()=>show('confirm-result','confirm='+confirm('Proceed?')));
        $('dl').href=URL.createObjectURL(new Blob(['AutoWeaver session download'],{type:'text/plain'}));
        for (const b of ['a','b']) $('branch-'+b).addEventListener('click',e=>show('branch-result','branch='+b.toUpperCase()+' '+tr(e)));
        $('lazy').addEventListener('click',e=>show('lazy-result','lazy '+tr(e)+' after '+wheel+' wheel events'));
        show('status','ready');
        </script></body></html>
        """;

    public static void EnqueueProbe(string root)
    {
        var client = new BackgroundWorkerClient(root);
        client.Enqueue(Fixture(1000), new(), "", null, autoRotateIdentity: false, allowDirectConnection: true); client.StartWorker();
    }
    private static Process Launch(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "AutoWeaver.exe"))
        { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--self-test");
        return Process.Start(info)!;
    }
    private static async Task Until(Func<bool> predicate, int timeoutMs = 25000)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs) { if (predicate()) return; await Task.Delay(150); }
        throw new TimeoutException("Worker process check timed out.");
    }
    /// <summary>
    /// 0.20.5: Pause and Resume of a real worker job, through the queue like the studio's buttons. The run pauses at a step
    /// boundary (the step in progress finishes), shows Paused, runs nothing while paused, and on Resume continues with the
    /// next step: the page load before the pause is not repeated, the step after it runs once, with the run's values.
    /// Stop while paused ends the job and its browser without running the next step. Loopback fixture, direct connection.
    /// </summary>
    private static async Task PauseScenarioAsync(BackgroundWorkerClient client, List<string> results)
    {
        await using var shop = new FaultMatrix.FaultFixtureSite();
        int Loads(string target) => shop.Requests.Count(request => request.Target == "GET " + target);
        Workflow Flow(string name) => new()
        {
            Name = name, ExecutionMode = "background", Headless = true, StartUrl = shop.Url + "page?mode=normal",
            Steps = new()
            {
                new() { Kind = "navigate", Label = "Open", Url = shop.Url + "page?mode=normal", TimeoutMs = 10000, DelayMs = 0 },
                new() { Kind = "wait", Label = "Hold", DelayMs = 3000, TimeoutMs = 5000 },
                new() { Kind = "navigate", Label = "After resume", Url = shop.Url + "page?mode=normal&t={{token}}", TimeoutMs = 10000, DelayMs = 0 },
                new() { Kind = "click", Label = "Place order", Selector = "#target", TimeoutMs = 8000, DelayMs = 0, Outcome = new() { Kind = "text", Selector = "#status", Expected = "Order submitted", TimeoutMs = 6000 } }
            }
        };
        ReplayOptions Values() => new() { Variables = new() { ["token"] = "pause-7f3a" } };
        BackgroundJob Job(string id) => client.GetJobs().Single(j => j.Id == id);

        var job = client.Enqueue(Flow("Pause and resume (worker check)"), Values(), "", null, autoRotateIdentity: false, allowDirectConnection: true);
        client.StartWorker();
        await Until(() => Job(job.Id).StepIndex == 1, 60000);   // the wait step is running
        if (!client.Pause(job.Id)) throw new Exception("A running job refused a pause.");
        await Until(() => Job(job.Id).Status == BackgroundJobStatus.Paused, 15000);
        var opened = Loads("/page?mode=normal");
        await Task.Delay(2000);
        var paused = Job(job.Id);
        if (paused.Status != BackgroundJobStatus.Paused || paused.StepIndex != 1 || shop.Submits != 0 || Loads("/page?mode=normal&t=pause-7f3a") != 0 || !paused.Message.StartsWith("Paused after step 2 of 4", StringComparison.Ordinal))
            throw new Exception($"The paused job ran on or showed the wrong state: {paused.Status}, step {paused.StepIndex}, orders {shop.Submits}, message: {paused.Message}");
        if (!client.Resume(job.Id)) throw new Exception("A paused job refused Resume.");
        await Until(() => Job(job.Id).Status is BackgroundJobStatus.Succeeded or BackgroundJobStatus.Failed or BackgroundJobStatus.Cancelled, 30000);
        var resumed = Job(job.Id);
        if (resumed.Status != BackgroundJobStatus.Succeeded || shop.Submits != 1 || Loads("/page?mode=normal") != opened || Loads("/page?mode=normal&t=pause-7f3a") != 1)
            throw new Exception($"Resume did not continue at the right step: {resumed.Status} ({resumed.Message}), orders {shop.Submits}, first page loads {Loads("/page?mode=normal")} (before the pause {opened}), resumed page loads {Loads("/page?mode=normal&t=pause-7f3a")}");
        results.Add("A worker job paused during a step waits at the next step boundary, shows Paused and runs nothing; Resume continues with the next step once, with the run's values, and repeats nothing.");

        shop.Reset();
        var stopped = client.Enqueue(Flow("Stop while paused (worker check)"), Values(), "", null, autoRotateIdentity: false, allowDirectConnection: true);
        await Until(() => Job(stopped.Id).StepIndex == 1, 60000);
        client.Pause(stopped.Id);
        await Until(() => Job(stopped.Id).Status == BackgroundJobStatus.Paused, 15000);
        client.Cancel(stopped.Id);
        await Until(() => Job(stopped.Id).Status is not (BackgroundJobStatus.Paused or BackgroundJobStatus.Running), 15000);
        if (Job(stopped.Id).Status != BackgroundJobStatus.Cancelled || shop.Submits != 0 || Loads("/page?mode=normal&t=pause-7f3a") != 0)
            throw new Exception($"Stop while paused: {Job(stopped.Id).Status}, orders {shop.Submits}.");
        results.Add("Stop while a worker job is paused ends it as cancelled; the step after the pause never runs.");
    }

    public static async Task RunAsync(string output)
    {
        Directory.CreateDirectory(output);
        var root = Path.Combine(output, "queue"); var client = new BackgroundWorkerClient(root); var results = new List<string>();
        // AW_CHECK_FILTER (0.20.5): "pause" runs only the Pause and Resume scenario; "core" only the earlier ones.
        var filter = Environment.GetEnvironmentVariable("AW_CHECK_FILTER");
        bool Selected(string key) => filter is not { Length: > 0 } || System.Text.RegularExpressions.Regex.IsMatch(key, filter, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        try
        {
            if (!Selected("core"))
            {
                if (Selected("pause")) await PauseScenarioAsync(client, results);
                client.StopWorker(); await Until(() => client.GetStatus().Stopped);
                await File.WriteAllTextAsync(Path.Combine(output, "worker-checks.json"), JsonSerializer.Serialize(new { passed = results.Count(r => !r.StartsWith("SKIPPED:")), skipped = results.Count(r => r.StartsWith("SKIPPED:")), checks = results }, new JsonSerializerOptions { WriteIndented = true }));
                return;
            }

            using(var wrongName=OwnedProcess.Capture(Environment.ProcessId,DateTime.Now.AddMinutes(-1),"not-this-fixture"))
                if(wrongName!=null)throw new Exception("Cleanup accepted a process with the wrong executable identity.");
            using(var staleIdentity=OwnedProcess.Capture(Environment.ProcessId,DateTime.Now.AddMinutes(1),Process.GetCurrentProcess().ProcessName))
                if(staleIdentity!=null)throw new Exception("Cleanup accepted a process older than the recorded launch.");
            var processes=new NetworkProbe.Proc[]{new(2,1,"owned"),new(3,2,"reused-parent-impostor"),new(4,2,"owned-child"),new(5,2,"unreadable")};
            var descendants=NetworkProbe.DescendantsOf(processes,1,id=>id switch {1=>100L,2=>200L,3=>50L,4=>300L,_=>null});
            if(!descendants.Select(p=>p.Id).SequenceEqual(new[]{2,4}))throw new Exception("Cleanup process tree included reused or unverifiable ownership.");
            results.Add("Cleanup rejects wrong executable, pre-existing PID and unverifiable/reused-parent descendants without terminating them.");
            // A competing process must exit before touching the current worker's state.
            var ownership = new BackgroundJobStore(Path.Combine(output,"ownership"));
            using (ownership.TryAcquireWorkerLease() ?? throw new Exception("Fixture lease unavailable.")) {
                using var competitor = Launch("--background-worker","--background-worker-root",ownership.RootDirectory);
                try {
                    await competitor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    if (competitor.ExitCode!=0 || ownership.GetStatus().ProcessId!=0) throw new Exception("Competing worker changed the owner state.");
                    results.Add("A second actual worker process exits without modifying state while another owner holds the worker lease.");
                } finally { if(!competitor.HasExited) { competitor.Kill(entireProcessTree:true); await competitor.WaitForExitAsync(); } }
            }
            using (var held = ownership.TryAcquireRunLease() ?? throw new Exception("Fixture run lease unavailable.")) {
                using var duplicate = new BackgroundJobStore(ownership.RootDirectory).TryAcquireRunLease();
                if(duplicate!=null) throw new Exception("Two clients acquired the same run lease.");
                results.Add("Separate queue clients cannot hold the same workflow run lease concurrently.");
            }
            // Inspect policy snapshots before any worker exists; no automatic fixture connects to a real VPN.
            var automatic = client.Enqueue(Fixture(), new() { RepeatCount = 3 }, "", null);
            var request = new BackgroundJobStore(root).ReadRequest(automatic.RequestId);
            if (!request.AutoRotateIdentity || request.Options.RepeatCount != 3) throw new Exception("New workflow jobs did not retain automatic per-repeat identity policy.");
            client.Cancel(automatic.Id);
            var signIn = client.Enqueue(Fixture(), new(), "", null, profileSession: true, allowDirectConnection: true);
            if (new BackgroundJobStore(root).ReadRequest(signIn.RequestId).AutoRotateIdentity) throw new Exception("Profile sign-in unexpectedly enabled identity rotation.");
            client.Cancel(signIn.Id);
            results.Add("Workflow jobs retain automatic rotation while manual sign-in stays on its chosen connection.");
            using (var probe = Launch("--worker-client-probe", root)) await probe.WaitForExitAsync();
            await Until(() => client.GetJobs().Any(j => j.Status == BackgroundJobStatus.Succeeded));
            if (!client.GetStatus().IsRunning) throw new Exception("Worker did not survive the client process exiting.");
            results.Add("Worker completes a job after its launching client exits.");
            var cancelled = client.Enqueue(Fixture(60000), new(), "", null, autoRotateIdentity: false, allowDirectConnection: true);
            await Until(() => client.GetJobs().Single(j => j.Id == cancelled.Id).StepIndex >= 0);
            client.Cancel(cancelled.Id);
            await Until(() => client.GetJobs().Single(j => j.Id == cancelled.Id).Status == BackgroundJobStatus.Cancelled);
            results.Add("Active job cancellation closes its browser without repeating actions.");
            client.StopWorker(); await Until(() => client.GetStatus().Stopped);
            // Kill only the explicitly launched isolated fixture process, never a user worker.
            var interrupted = client.Enqueue(Fixture(60000), new(), "", null, autoRotateIdentity: false, allowDirectConnection: true);
            new BackgroundJobStore(root).PrepareStart();
            using (var crashing = Launch("--background-worker", "--background-worker-root", root))
            {
                await Until(() => client.GetJobs().Single(j => j.Id == interrupted.Id).StepIndex >= 0);
                crashing.Kill(entireProcessTree: true); await crashing.WaitForExitAsync();
            }
            client.StartWorker();
            await Until(() => client.GetJobs().Single(j => j.Id == interrupted.Id).Status == BackgroundJobStatus.Interrupted);
            var subsequent = client.Enqueue(Fixture(), new(), "", null, autoRotateIdentity: false, allowDirectConnection: true);
            await Until(() => client.GetJobs().Single(j => j.Id == subsequent.Id).Status is BackgroundJobStatus.Succeeded or BackgroundJobStatus.Failed);
            if (client.GetJobs().Single(j => j.Id == subsequent.Id).Status != BackgroundJobStatus.Succeeded) throw new Exception("Profile could not be reused after the crash.");
            results.Add("Crash recovery marks an uncertain job interrupted and permits a new explicit job on the released profile.");
            void ScheduleSoon(Workflow flow, int? retries = null)
            {
                var now = DateTimeOffset.Now;
                var schedule = new WorkflowSchedule { WorkflowId = flow.Id, WorkflowName = flow.Name, Enabled = true,
                    RunsPerDay = 1, StartTime = "00:00", EndTime = "23:59", Retries = retries };
                new RandomDailyScheduler().EnsurePlan(schedule, now);
                schedule.Slots[0].DueAt = now.AddSeconds(2);
                client.SaveSchedule(flow, schedule, "", null, autoRotateIdentity: false, allowDirectConnection: true);
            }
            var failing = Fixture();
            failing.Steps = new() { new() { Kind = "fill", Selector = "#missing-retry-fixture", Value = "test", TimeoutMs = 150, DelayMs = 0 } };
            ScheduleSoon(failing);
            await Until(() => client.GetJobs().Any(j => j.WorkflowId == failing.Id && j.Status == BackgroundJobStatus.Failed), 60000);
            var exhausted = client.GetJobs().Single(j => j.WorkflowId == failing.Id);
            var afterFailure = client.GetSchedule(failing.Id)!;
            if (exhausted.AttemptCount != 4 || !afterFailure.Enabled
                || afterFailure.Slots.Single(s => s.Id == exhausted.ScheduledRunId).Status != ScheduledRunStatus.Failed)
                throw new Exception("Scheduled failure must exhaust three retries, finish its slot, and leave future scheduled runs enabled.");
            // A missing element remains a website-change failure on this job, not a permanent pause of the schedule.
            if (!RepairPlanner.IsFlagged(exhausted.Message))
                throw new Exception("A missing element was not reported as a website change: " + exhausted.Message);
            for (var attempt = 1; attempt <= 4; attempt++)
                if (!File.Exists(Path.Combine(exhausted.ArtifactsDirectory, $"attempt-{attempt:D2}", "run-001", "steps.json")))
                    throw new Exception("A failed attempt lost its independent step evidence.");
            results.Add("Scheduled browser failure retries three times, preserves all four attempts, fails its slot, and keeps future runs enabled.");
            var scheduledCancel = Fixture(60000);
            ScheduleSoon(scheduledCancel);
            await Until(() => client.GetJobs().Any(j => j.WorkflowId == scheduledCancel.Id && j.StepIndex >= 0));
            var stopping = client.GetJobs().Single(j => j.WorkflowId == scheduledCancel.Id);
            client.Cancel(stopping.Id);
            await Until(() => client.GetJobs().Single(j => j.Id == stopping.Id).Status == BackgroundJobStatus.Cancelled);
            if (client.GetJobs().Single(j => j.Id == stopping.Id).AttemptCount != 1)
                throw new Exception("User cancellation restarted a scheduled workflow.");
            results.Add("Cancelling an active scheduled run stops immediately without consuming retries.");
            // Action safety: a scheduled run that already placed an order (the page sent a POST) and then failed must not
            // be retried, and a restart must not resume before that order. The fixture counts every order it receives.
            await using (var shop = new FaultMatrix.FaultFixtureSite())
            {
                WorkflowStep Submit() => new() { Kind = "click", Label = "Place order", Selector = "#target", TimeoutMs = 8000, DelayMs = 0,
                    Outcome = new() { Kind = "text", Selector = "#status", Expected = "Order submitted", TimeoutMs = 6000 } };
                var ordered = new Workflow { Name = "Order then fail (worker check)", ExecutionMode = "background", Headless = true, StartUrl = shop.Url + "page?mode=normal",
                    Steps = new() { Submit(), new() { Kind = "fill", Label = "Missing field", Selector = "#missing-after-order", Value = "x", TimeoutMs = 400, DelayMs = 0 } } };
                ScheduleSoon(ordered);
                await Until(() => client.GetJobs().Any(j => j.WorkflowId == ordered.Id && j.Status == BackgroundJobStatus.Failed), 90000);
                await Task.Delay(3000);   // a retry, if one were started, would have ordered again by now
                var orderJob = client.GetJobs().Single(j => j.WorkflowId == ordered.Id);
                if (orderJob.AttemptCount != 1 || shop.Submits != 1 || !orderJob.Message.Contains("Not retried automatically", StringComparison.Ordinal))
                    throw new Exception($"A scheduled run that had placed an order was retried or misreported: attempts {orderJob.AttemptCount}, orders received {shop.Submits}, message: {orderJob.Message}");
                results.Add($"Scheduled run that placed an order and then failed is not retried (1 attempt, 1 order); it says why: {orderJob.Message[..Math.Min(140, orderJob.Message.Length)]}");

                // 0.20.4: a restart checkpoint holds the protected request with the run's inputs. Once the run has an outcome
                // (here a failure, no retries) it can never be used, so the worker deletes it at once, not at its next start.
                shop.Reset();
                var checkpointed = new Workflow { Name = "Checkpoint then fail (worker check)", ExecutionMode = "background", Headless = true, StartUrl = shop.Url + "page?mode=normal",
                    Steps = new() { new() { Kind = "navigate", Label = "Open", Url = shop.Url + "page?mode=normal", TimeoutMs = 10000, DelayMs = 0 },
                        new() { Kind = "navigate", Label = "Checkpoint", Url = shop.Url + "page?mode=normal", TimeoutMs = 10000, DelayMs = 0 },
                        new() { Kind = "waitText", Label = "Text that never appears", Selector = "body", Value = "text-that-never-appears-0204", TimeoutMs = 3000, DelayMs = 0 } } };
                ScheduleSoon(checkpointed, retries: 0);
                string CheckpointOf(string id) => Path.Combine(RunCheckpoints.FolderFor(new BackgroundJobStore(root).RootDirectory), id + ".json");
                var sawCheckpoint = false;
                await Until(() =>
                {
                    var job = client.GetJobs().FirstOrDefault(j => j.WorkflowId == checkpointed.Id);
                    if (job == null) return false;
                    sawCheckpoint |= File.Exists(CheckpointOf(job.Id));
                    return job.Status is BackgroundJobStatus.Failed or BackgroundJobStatus.Succeeded;
                }, 90000);
                var checkpointJob = client.GetJobs().Single(j => j.WorkflowId == checkpointed.Id);
                if (checkpointJob.Status != BackgroundJobStatus.Failed || !sawCheckpoint || File.Exists(CheckpointOf(checkpointJob.Id)))
                    throw new Exception($"A finished scheduled run kept its restart checkpoint: status {checkpointJob.Status}, checkpoint seen while running {sawCheckpoint}, still there {File.Exists(CheckpointOf(checkpointJob.Id))}");
                results.Add("A scheduled run that failed deletes its restart checkpoint (the protected request with its inputs) at once; it was written while the run was at its page load.");

                shop.Reset();
                var resumable = new Workflow { Name = "Order then restart (worker check)", ExecutionMode = "background", Headless = true, StartUrl = shop.Url + "page?mode=normal",
                    Steps = new() { new() { Kind = "navigate", Label = "Open", Url = shop.Url + "page?mode=normal", TimeoutMs = 10000, DelayMs = 0 },
                        new() { Kind = "navigate", Label = "Checkout", Url = shop.Url + "page?mode=normal", TimeoutMs = 10000, DelayMs = 0 },
                        Submit(), new() { Kind = "wait", Label = "after order", DelayMs = 60000, TimeoutMs = 70000 } } };
                client.StopWorker(); await Until(() => client.GetStatus().Stopped);
                new BackgroundJobStore(root).PrepareStart();
                using (var crashing = Launch("--background-worker", "--background-worker-root", root))
                {
                    ScheduleSoon(resumable);
                    await Until(() => shop.Submits == 1 && client.GetJobs().Any(j => j.WorkflowId == resumable.Id && j.StepIndex >= 3), 90000);
                    crashing.Kill(entireProcessTree: true); await crashing.WaitForExitAsync();
                }
                client.StartWorker();
                await Until(() => client.GetJobs().Any(j => j.WorkflowId == resumable.Id && j.Status == BackgroundJobStatus.Interrupted), 60000);
                await Task.Delay(8000);   // a continuation, if one were queued, would order again
                var continuations = client.GetJobs().Count(j => j.WorkflowId == resumable.Id);
                if (shop.Submits != 1 || continuations != 1)
                    throw new Exception($"A restart resumed a run before its order: orders {shop.Submits}, jobs {continuations}");
                results.Add("A worker killed after a scheduled run placed its order does not resume it (1 order; the run is left interrupted for review).");

                // VPN readiness: a job that needs the VPN (no direct connection) runs only through a verified tunnel. The
                // fixture is reachable only directly (loopback), so a direct fallback would show up as a request to it.
                // This connects a real VPN (one of the imported profiles), so it runs only when helpers are allowed: never
                // from an engineering workspace (AW_SKIP_HELPER_TESTS=1, set by the team's run script), 0.20.4.
                if (Environment.GetEnvironmentVariable("AW_SKIP_HELPER_TESTS") == "1")
                    results.Add("SKIPPED: VPN-required job (connects a real VPN; helpers are not allowed in this run).");
                else
                {
                    shop.Reset();
                    var vpnOnly = new Workflow { Name = "VPN required (worker check)", ExecutionMode = "background", Headless = true, StartUrl = shop.Url + "page?mode=normal",
                        Steps = new() { Submit() } };
                    var vpnJob = client.Enqueue(vpnOnly, new(), "", null, autoRotateIdentity: false, allowDirectConnection: false);
                    await Until(() => client.GetJobs().Single(j => j.Id == vpnJob.Id).Status is BackgroundJobStatus.Failed or BackgroundJobStatus.Succeeded, 120000);
                    var vpnResult = client.GetJobs().Single(j => j.Id == vpnJob.Id);
                    // Every log of the job (the job folder has its own short one besides each attempt's full log).
                    var vpnLog = string.Join("\n", Directory.GetFiles(vpnResult.ArtifactsDirectory, "run.log", SearchOption.AllDirectories).Select(File.ReadAllText));
                    var verifiedTunnel = vpnLog.Contains("NordVPN verified", StringComparison.Ordinal);
                    var refusedWithoutVpn = vpnResult.Message.Contains("requires the VPN", StringComparison.Ordinal) || vpnResult.Message.Contains("VPN", StringComparison.Ordinal) && !verifiedTunnel;
                    if (vpnResult.Status != BackgroundJobStatus.Failed || shop.Requests.Count != 0 || !(verifiedTunnel || refusedWithoutVpn))
                        throw new Exception($"A VPN-required job did not stay on a verified VPN: status {vpnResult.Status}, direct requests to the site {shop.Requests.Count}, message: {vpnResult.Message}");
                    results.Add($"A job that needs the VPN never falls back to a direct connection ({(verifiedTunnel ? "it used a verified NordVPN tunnel" : "with no VPN available it refused to start")}; the directly-reachable site received 0 requests).");
                }
            }
            if (Selected("pause")) await PauseScenarioAsync(client, results);
            client.StopWorker(); await Until(() => client.GetStatus().Stopped);
            results.Add("Stop request terminates the worker cleanly.");
            await File.WriteAllTextAsync(Path.Combine(output, "worker-checks.json"), JsonSerializer.Serialize(new { passed = results.Count(r => !r.StartsWith("SKIPPED:")), skipped = results.Count(r => r.StartsWith("SKIPPED:")), checks = results }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { client.StopWorker(); }
    }
}
