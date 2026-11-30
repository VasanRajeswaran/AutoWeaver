using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Force runs from the jobs website, against a fake api.php on 127.0.0.1 (temporary key and folders; never the live
/// domain): claim → live reports under run_job_id → complete; holds while busy and their 5-minute repeat; a hold the
/// server closed (409); two pollers; restarts while held, claimed and running; 401 and 503 handling; retry job IDs; and
/// the schedule snapshot fixes (outcome saved before the snapshot, generated_at, the idle route). A real worker queue
/// and the real coordinator, on a fixed clock; the worker's browser is simulated through the queue's own calls.
/// Run with <c>AutoWeaver.exe --force-run-check</c> (also part of <c>--schedule-conflict-check</c>).
/// </summary>
internal static class ForceRunChecks
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    // Tuesday 1 December 2026, 09:00 UTC.
    private static readonly DateTimeOffset Morning = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    internal static async Task RunAsync(List<string> passed)
    {
        void Check(bool ok, string what) { if (!ok) throw new InvalidOperationException("Failed: " + what); passed.Add(what); }
        var oldRoot = JobReporting.Root; var oldSuppressed = JobReporting.Suppressed;
        var root = Path.Combine(TestIsolation.Root ?? throw new InvalidOperationException("Force run checks need a test process."), "force-run-check-" + Guid.NewGuid().ToString("N")[..8]);
        using var server = new FakeServer();
        try
        {
            JobReporting.Root = Path.Combine(root, "JobReports"); JobReporting.Suppressed = false;
            JobReporting.Save(true, server.Endpoint, "local-test-key", JobReportSettings.AllRuns, true, true, true);

            // ------------------------------------------------------------ pure rules
            Check(ForceRunApi.IsRequestId("fr_7876e10d0206a92f") && !ForceRunApi.IsRequestId("fr_7876e10d0206a92") && !ForceRunApi.IsRequestId("../fr_7876e10d0206a92f"),
                "Only the documented request ID form (fr_ + 16 hex) is accepted; it also names local files.");
            Check(JobReporting.UploadPriority("fr_7876e10d0206a92f.pending") == 1 && JobReporting.UploadPriority("fr_7876e10d0206a92f-2.pending") == 1
                && JobReporting.UploadPriority("fr_7876e10d0206a92f-start.pending") == 0 && JobReporting.UploadPriority("fr_7876e10d0206a92f-step-" + Guid.NewGuid().ToString("N") + ".pending") == 2
                && JobReporting.UploadPriority(Guid.NewGuid().ToString("N") + ".pending") == 1,
                "A force run's finish report (fr_… and fr_…-2) has the same upload priority as an ordinary one, ahead of step evidence.");
            Check(JobReporting.SendsScreenshots(JobReportSettings.ScheduledRuns, JobReporting.ForceRunMode) && !JobReporting.SendsScreenshots(JobReportSettings.ScheduledRuns, "background"),
                "Under \"only scheduled runs\" a force run sends screenshots; a manual background run still does not.");
            Check(ForceRunCoordinator.Backoff(1) == TimeSpan.FromSeconds(10) && ForceRunCoordinator.Backoff(2) == TimeSpan.FromSeconds(30)
                && ForceRunCoordinator.Backoff(3) == TimeSpan.FromMinutes(1) && ForceRunCoordinator.Backoff(9) == TimeSpan.FromMinutes(1),
                "Errors back off 10 s, 30 s, 1 min, then every minute.");
            {
                var remote = new JobReportSettings(true, "https://jobs.invalid/api.php", "", RouteThroughVpn: true, ControlOverNormalConnection: true);
                using var idle = ReportRoute.CreateControlClient(remote, TimeSpan.FromSeconds(1), out _);
                using var strict = ReportRoute.CreateControlClient(remote with { ControlOverNormalConnection = false }, TimeSpan.FromSeconds(1), out _);
                using var report = ReportRoute.CreateClient(remote.Endpoint, remote.RouteThroughVpn, TimeSpan.FromSeconds(1), out _);
                Check(ReportRoute.Current != null || idle != null && strict == null && report == null,
                    "Between runs (no verified tunnel) force polls and the schedule may use the normal connection; run reports never do, and with the option off nothing does.");
            }
            var fixtures = new[]
            {
                new WorkflowSchedule { Id = "6e08da74b45040a4bcc4ad923f555169", WorkflowName = "Xmas26_Fixed", Enabled = true },
                new WorkflowSchedule { Id = Guid.NewGuid().ToString("N"), WorkflowName = "Orders", Enabled = false },
            };
            Check(ForceRunCoordinator.Resolve(new() { ScheduleId = fixtures[1].Id, Workflow = "Xmas26_Fixed" }, fixtures) == fixtures[1]
                && ForceRunCoordinator.Resolve(new() { ScheduleId = Guid.NewGuid().ToString("N"), Workflow = "Xmas26_Fixed" }, fixtures) == fixtures[0]
                && ForceRunCoordinator.Resolve(new() { }, fixtures) == fixtures[0]
                && ForceRunCoordinator.Resolve(new() { Workflow = "xmas26_fixed" }, fixtures) == null
                && ForceRunCoordinator.Resolve(new() { }, [fixtures[0], new WorkflowSchedule { Id = Guid.NewGuid().ToString("N"), WorkflowName = "B", Enabled = true }]) == null,
                "The workflow is resolved by schedule_id, else the exact workflow name, else (neither named) the only enabled schedule.");

            // A real worker queue with two Server Worker schedules (fixed times 10:00 and 10:30).
            var queue = new BackgroundJobStore(Path.Combine(root, "BackgroundRuns"));
            var planner = new RandomDailyScheduler(Utc, new Random(7));
            var xmas = Fixed("Xmas26_Fixed", "10:00"); var orders = Fixed("Orders", "10:30");
            xmas.AddVariableDelay = true; xmas.MinimumRuntimeMinutes = 5; xmas.MaximumRuntimeMinutes = 9;   // runtime 5–9 minutes
            queue.SaveSchedule(Request(Flow(xmas.WorkflowId, xmas.WorkflowName)), xmas, Morning, planner);
            queue.SaveSchedule(Request(Flow(orders.WorkflowId, orders.WorkflowName)), orders, Morning, planner);
            queue.PlanOnly(Morning, planner);
            ForceBusy? extraBusy = null;
            var published = 0; var logs = new List<string>();
            QueueForceRunHost Host(string source = "server worker") => new(queue, source, executes: true, _ => extraBusy, log: logs.Add,
                afterComplete: () => { Interlocked.Increment(ref published); return Task.CompletedTask; });
            void Reset() { ForceRunStore.Save(null); File.Delete(Path.Combine(JobReporting.Root, "force-runs.json")); extraBusy = null; }
            async Task Flush()
            {
                for (var i = 0; i < 40 && Directory.GetFiles(JobReporting.Root, "*.pending").Length > 0; i++) { await JobReporting.FlushAsync(wait: true); await Task.Delay(50); }
                if (Directory.GetFiles(JobReporting.Root, "*.pending").Length > 0) throw new InvalidOperationException("Reports stayed queued: " + JobReporting.LastStatus);
            }
            // The worker side of one attempt: what ExecuteJobAsync and the runner do for a force run.
            async Task<string> Attempt(BackgroundJob job, int attempt, string outcome, int steps)
            {
                queue.BeginAttempt(job.Id, attempt);
                var started = Morning.AddMinutes(attempt);
                var reportId = ForceRunStore.BeginReport(job.ForceRequestId!, attempt, started);
                var settings = JobReporting.Begin(JobReporting.ForceRunMode)!;
                var metadata = new JobRunMetadata { RunMode = JobReporting.ForceRunMode, ForceRequestId = job.ForceRequestId, Attempt = attempt, ExpectedSeconds = 300 };
                await JobReporting.StartAsync(settings, job.WorkflowName, 1, started, metadata, reportId);
                queue.Progress(job.Id, new RunProgress(steps - 1, steps, 1, "click"));
                await JobReporting.CaptureStepAsync(settings, reportId, job.WorkflowName, 1, started, 3, "Click Submit", "click", "After", () => Task.FromResult(new byte[] { 1, 2, 3 }), CancellationToken.None);
                await JobReporting.CompleteAsync(settings, job.WorkflowName, 1, started, outcome, () => Task.FromResult(new byte[] { 1, 2, 3 }), metadata: metadata, runId: reportId);
                ForceRunStore.ReportFinished(job.ForceRequestId!, reportId);
                await Flush();
                return reportId;
            }
            BackgroundJob Job(string requestId) => queue.GetJobs().Single(j => j.ForceRequestId == requestId);

            // ------------------------------------------------------------ claim → live reports → complete success
            {
                Reset();
                const string id = "fr_7876e10d0206a92f";
                server.Add(id, xmas.Id, "Xmas26_Fixed");
                var coordinator = new ForceRunCoordinator(Host());
                var at = Morning;
                await coordinator.TickAsync(at);
                var job = Job(id);
                Check(server.Count("force_claim") == 1 && job.Status == BackgroundJobStatus.Pending && job.ScheduleId == null && job.ForceScheduleId == xmas.Id
                    && job.MaxAttempts == ScheduledRunRetry.AttemptsOf(xmas) && ForceRunStore.Load()?.LocalJobId == job.Id,
                    "A claimed request is queued at once as one run of its schedule's workflow, with that schedule's retry count.");
                Check(job.TargetRuntimeSeconds is >= 300 and <= 540 && job.ErrorTimeoutMinutes == xmas.ErrorTimeoutMinutes,
                    "The force run takes the schedule's runtime (a target inside its 5–9 minute range, as for a run due now) and error deadline.");
                var slotsBefore = JsonSerializer.Serialize(queue.GetScheduleById(xmas.Id)!.Slots);
                var claimed = queue.ClaimNext(at, planner);
                Check(claimed?.Id == job.Id && JsonSerializer.Serialize(queue.GetScheduleById(xmas.Id)!.Slots) == slotsBefore,
                    "The worker starts the force run without taking or moving any of the schedule's planned runs.");
                var reportId = await Attempt(claimed!, 1, "success", 14);
                // The live preview and progress beat of a running force run.
                var settings = JobReporting.Begin(JobReporting.ForceRunMode)!;
                using (var stop = new CancellationTokenSource())
                {
                    var live = JobReporting.StartLive(settings, reportId, "Xmas26_Fixed", at, () => Task.FromResult(new byte[] { 1, 2, 3 }), stop.Token, () => "Step 3 of 14")!;
                    await using (var beat = new ForceRunHeartbeat(settings, reportId, stop.Token, TimeSpan.FromMilliseconds(150)))
                    {
                        beat.Update(new RunProgress(3, 14, 1, "click"));
                        for (var i = 0; i < 80 && (server.Count("snapshot") == 0 || server.Count("log") == 0); i++) await Task.Delay(100);
                    }
                    await live.DisposeAsync();
                }
                await coordinator.TickAsync(at.AddSeconds(5));
                Check(ForceRunStore.Load()?.Phase == ForceRunPhase.Running && ForceRunStore.LoadStatus().State == "Running", "Once its first report is out, the request shows as running.");
                queue.Complete(job.Id, BackgroundJobStatus.Succeeded, at.AddMinutes(5), "Workflow completed and required outcomes passed.");
                await coordinator.TickAsync(at.AddMinutes(5));
                var start = server.Body("start", id); var finish = server.Body("finish", id); var complete = server.Body("force_complete", id);
                Check(reportId == id && start.Contains("\"run_mode\":\"force\"") && start.Contains("\"force_request_id\":\"" + id + "\"") && start.Contains("\"attempt\":1")
                    && start.Contains("\"step\":\"Starting\"") && start.Contains("\"expected_seconds\":300"),
                    "start is sent under job_id = run_job_id with run_mode force, force_request_id, attempt, step and expected_seconds.");
                Check(server.Body("checkpoint", id).Contains("Click Submit") && server.Body("snapshot", id).Contains("Step 3 of 14") && server.Body("log", id).Contains("\"step\":\"Step 4 of 14\""),
                    "Step evidence, live previews (with the current step) and progress beats use the same job ID.");
                Check(server.Body("log", id).Contains("{\"job_id\":\"" + id + "\",\"step\":\"Step 4 of 14\"}") && !server.Body("log", id).Contains("message") && !server.Body("log", id).Contains("progress"),
                    "The keep-alive log beat carries only job_id and step, never a message.");
                Check(ForceRunApi.Plain("Failed after 3 attempts (2 retries). Step 7 (click) failed: Timed out waiting for a target or required outcome. This attempt stopped. Stage: target resolution.\n   at AutoWeaver.Run()")
                        == "Timed out waiting for a target or required outcome."
                    && ForceRunApi.Plain("Execution could not be verified (NullReferenceException); inspect the workflow before retrying.") == "Execution could not be verified; inspect the workflow before retrying."
                    && ForceRunApi.Plain("The page did not load (net::ERR_TIMED_OUT). Check the VPN.") == "The page did not load."
                    && ForceRunApi.Plain(" \n") == null,
                    "force_complete messages are reduced to one plain sentence without retry counts, exception names, error codes or stack frames.");
                Check(finish.Contains("\"status\":\"success\"") && finish.Contains("\"force_request_id\":\"" + id + "\"") && finish.Contains("finished_at"),
                    "finish carries the outcome, finish time and the force details.");
                Check(complete.Contains("\"status\":\"success\"") && complete.Contains("\"job_id\":\"" + id + "\"") && complete.Contains("Completed 14 steps")
                    && ForceRunStore.Load() == null && ForceRunStore.LoadStatus().State == "Done" && published == 1,
                    "force_complete reports success with the last job ID and \"Completed 14 steps\"; the request is cleared and the schedule is sent again.");
                Check(server.Index("start", id) < server.Index("finish", id) && server.Index("finish", id) < server.Index("force_complete", id),
                    "Reports go out as things happen: start, then finish, then force_complete.");
            }

            // ------------------------------------------------------------ busy: hold, repeat every 5 minutes, run straight after
            {
                Reset();
                const string id = "fr_00000000000000b1";
                server.Add(id, orders.Id, "Orders");
                // A scheduled run of Xmas26_Fixed is in progress.
                var running = queue.ClaimNext(Morning.AddHours(1), planner)!;
                Check(running.ScheduleId == xmas.Id, "A scheduled run is in progress for the busy case.");
                var coordinator = new ForceRunCoordinator(Host());
                var at = Morning.AddHours(1).AddMinutes(1);
                await coordinator.TickAsync(at);
                var hold = server.Body("force_hold", id);
                Check(server.Count("force_hold", id) == 1 && hold.Contains("\"reason\":\"Another workflow is running\"") && hold.Contains("Xmas26_Fixed (started ")
                    && ForceRunStore.Load()?.Phase == ForceRunPhase.Held && ForceRunStore.LoadStatus().State == "Awaiting",
                    "While another workflow runs, force_hold is sent (\"Another workflow is running\", waiting for it) and the page shows Awaiting.");
                await coordinator.TickAsync(at.AddMinutes(2));
                await coordinator.TickAsync(at.AddMinutes(4.9));
                Check(server.Count("force_hold", id) == 1, "The hold is not repeated sooner than every 5 minutes.");
                await coordinator.TickAsync(at.AddMinutes(5));
                Check(server.Count("force_hold", id) == 2, "The hold is repeated after 5 minutes.");
                // Orders' 10:30 run comes due while Xmas is still going: it is held behind the run in progress.
                queue.Heartbeat(running.Id, Morning.AddMinutes(95));
                queue.Complete(running.Id, BackgroundJobStatus.Succeeded, Morning.AddMinutes(96), "Done.");
                var next = queue.ClaimNext(Morning.AddMinutes(96), planner);
                Check(next?.ForceRequestId == id && queue.GetScheduleById(orders.Id)!.Slots.Single().Status == ScheduledRunStatus.Pending,
                    "When that run ends the force run starts straight away, before the scheduled run that is waiting.");
                await Attempt(next!, 1, "success", 3);
                queue.Complete(next!.Id, BackgroundJobStatus.Succeeded, Morning.AddMinutes(100), "Done.");
                await coordinator.TickAsync(Morning.AddMinutes(100));
                await coordinator.TickAsync(Morning.AddMinutes(100).AddSeconds(5));
                var after = queue.ClaimNext(Morning.AddMinutes(100).AddSeconds(5), planner);
                Check(server.Body("force_complete", id).Contains("\"status\":\"success\"") && after?.ScheduleId == orders.Id,
                    "The force run completes, and the waiting scheduled run follows as a delayed start.");
                queue.Complete(after!.Id, BackgroundJobStatus.Succeeded, Morning.AddMinutes(105), "Done.");
            }

            // ------------------------------------------------------------ due within 2 minutes: hold without queueing
            {
                Reset();
                const string id = "fr_00000000000000c1";
                server.Add(id, xmas.Id, null);
                var day2 = Morning.AddDays(1);
                queue.PlanOnly(day2, planner);
                var coordinator = new ForceRunCoordinator(Host());
                await coordinator.TickAsync(day2.AddMinutes(59));   // Xmas26_Fixed is due at 10:00
                Check(server.Body("force_hold", id).Contains("Scheduled run due at ") && ForceRunStore.Load()?.LocalJobId == null,
                    "A scheduled run due within 2 minutes holds the force run (\"Scheduled run due at HH:MM\") without queueing it.");
                // The hold is answered 409 when repeated: the request expired on the page. It is dropped and never run.
                server.Expire(id);
                extraBusy = new ForceBusy("Another workflow is running", "Studio run (started 10:00)", QueueBehind: false);
                await coordinator.TickAsync(day2.AddMinutes(59).AddMinutes(5));
                Check(ForceRunStore.Load() == null && !queue.GetJobs().Any(j => j.ForceRequestId == id) && server.Count("force_complete", id) == 0
                    && ForceRunStore.LoadStatus().State == "Expired",
                    "A hold repeat answered 409 not_open drops the request: it is never run and not completed.");
            }

            // ------------------------------------------------------------ 409 while queued behind a run: the queued job is cancelled
            {
                Reset();
                const string id = "fr_00000000000000c2";
                server.Add(id, orders.Id, "Orders");
                var day3 = Morning.AddDays(2);
                queue.PlanOnly(day3, planner);
                var running = queue.ClaimNext(day3.AddHours(1), planner)!;
                var coordinator = new ForceRunCoordinator(Host());
                await coordinator.TickAsync(day3.AddHours(1).AddMinutes(1));
                var queued = Job(id);
                server.Expire(id);
                await coordinator.TickAsync(day3.AddHours(1).AddMinutes(6));
                Check(Job(id).Status == BackgroundJobStatus.Cancelled && Job(id).AttemptCount == 0 && ForceRunStore.Load() == null,
                    "A request that expires while queued behind another run is cancelled in the queue and never runs.");
                queue.Complete(running.Id, BackgroundJobStatus.Succeeded, day3.AddHours(1).AddMinutes(20), "Done.");
                Check(queue.ClaimNext(day3.AddHours(1).AddMinutes(20), planner)?.ForceRequestId != id, "The cancelled force run does not start afterwards.");
                foreach (var left in queue.GetJobs().Where(j => j.Status == BackgroundJobStatus.Running)) queue.Complete(left.Id, BackgroundJobStatus.Succeeded, day3.AddHours(2), "Done.");
            }

            // ------------------------------------------------------------ two pollers (studio and worker): only one claims
            {
                Reset();
                const string id = "fr_00000000000000d1";
                server.Add(id, xmas.Id, "Xmas26_Fixed");
                var claimsBefore = server.Given;
                var worker = new ForceRunCoordinator(Host("server worker"));
                var studio = new ForceRunCoordinator(new QueueForceRunHost(queue, "studio", executes: false, _ => null));
                var at = Morning.AddDays(3);
                await Task.WhenAll(worker.TickAsync(at), studio.TickAsync(at), worker.TickAsync(at), studio.TickAsync(at));
                await studio.TickAsync(at.AddSeconds(5)); await worker.TickAsync(at.AddSeconds(5));
                Check(server.Given - claimsBefore == 1 && queue.GetJobs().Count(j => j.ForceRequestId == id) == 1,
                    "With the studio and the worker polling at once, the request is claimed once and queued once.");
                var job = queue.ClaimNext(at.AddSeconds(6), planner)!;
                await Attempt(job, 1, "success", 2);
                queue.Complete(job.Id, BackgroundJobStatus.Succeeded, at.AddMinutes(2), "Done.");
                await worker.TickAsync(at.AddMinutes(2)); await worker.TickAsync(at.AddMinutes(2).AddSeconds(5));
                Check(ForceRunStore.Load() == null && server.Count("force_complete", id) == 1, "The request the two pollers shared is completed once.");
            }

            // ------------------------------------------------------------ restarts: held, claimed, running
            {
                Reset();
                const string held = "fr_00000000000000e1";
                server.Add(held, xmas.Id, "Xmas26_Fixed");
                extraBusy = new ForceBusy("Another workflow is running", "Studio run (started 11:00)", QueueBehind: false);
                var at = Morning.AddDays(4);
                await new ForceRunCoordinator(Host()).TickAsync(at);
                Check(ForceRunStore.Load()?.Phase == ForceRunPhase.Held && server.Count("force_hold", held) == 1, "Held before the restart.");
                // A fresh process (restart) 1 minute later repeats the hold at once.
                await new ForceRunCoordinator(Host()).TickAsync(at.AddMinutes(1));
                Check(server.Count("force_hold", held) == 2, "After a restart a held request repeats force_hold at once.");
                server.Expire(held);
                await new ForceRunCoordinator(Host()).TickAsync(at.AddMinutes(2));
                Check(ForceRunStore.Load() == null && !queue.GetJobs().Any(j => j.ForceRequestId == held), "A resumed hold answered 409 is dropped, not run.");

                Reset();
                const string claimed = "fr_00000000000000e2";
                ForceRunStore.Save(new ForceRunRecord { Id = claimed, RunJobId = claimed, ScheduleId = xmas.Id, Phase = ForceRunPhase.Claimed, ClaimedAt = at, ClaimedBy = "server worker" });
                await new ForceRunCoordinator(Host()).TickAsync(at.AddMinutes(3));
                Check(Job(claimed).Status == BackgroundJobStatus.Pending && server.Count("force_claim") > 0 && ForceRunStore.Load()?.LocalJobId == Job(claimed).Id,
                    "A request claimed but not started before the restart is queued and run.");
                queue.BeginWorker(Environment.ProcessId, at.AddMinutes(4));
                Check(Job(claimed).Status == BackgroundJobStatus.Pending, "A worker restart keeps a queued force run (scheduled jobs that never started are cancelled).");

                // Running when AutoWeaver closed: the restart marks the job interrupted.
                var job = queue.ClaimNext(at.AddMinutes(4), planner)!;
                queue.BeginAttempt(job.Id, 1);
                var reportId = ForceRunStore.BeginReport(claimed, 1, at.AddMinutes(4));
                await JobReporting.StartAsync(JobReporting.Begin(JobReporting.ForceRunMode), job.WorkflowName, 1, at.AddMinutes(4),
                    new JobRunMetadata { RunMode = JobReporting.ForceRunMode, ForceRequestId = claimed, Attempt = 1 }, reportId);
                await Flush();
                queue.BeginWorker(Environment.ProcessId, at.AddMinutes(9));
                Check(Job(claimed).Status == BackgroundJobStatus.Interrupted, "The restart ends the run that was in progress as interrupted.");
                await new ForceRunCoordinator(Host()).TickAsync(at.AddMinutes(9));
                await Flush();
                Check(server.Body("finish", claimed).Contains("\"status\":\"failed\"") && server.Body("finish", claimed).Contains("AutoWeaver closed during the run")
                    && server.Body("force_complete", claimed).Contains("\"status\":\"failed\"") && server.Body("force_complete", claimed).Contains("AutoWeaver closed during the run")
                    && ForceRunStore.Load() == null,
                    "A run in progress when AutoWeaver closed is reported finish failed, then force_complete failed \"AutoWeaver closed during the run\".");
            }

            // ------------------------------------------------------------ a retry uses <id>-2, and force_complete carries it
            {
                Reset();
                const string id = "fr_00000000000000f1";
                server.Add(id, xmas.Id, "Xmas26_Fixed");
                var coordinator = new ForceRunCoordinator(Host());
                var at = Morning.AddDays(5);
                await coordinator.TickAsync(at);
                var job = queue.ClaimNext(at, planner)!;
                var first = await Attempt(job, 1, "failed", 5);
                var second = await Attempt(job, 2, "success", 5);
                queue.Complete(job.Id, BackgroundJobStatus.Succeeded, at.AddMinutes(10), "Done.");
                await coordinator.TickAsync(at.AddMinutes(10)); await coordinator.TickAsync(at.AddMinutes(10).AddSeconds(5));
                Check(first == id && second == id + "-2" && server.Body("start", id + "-2").Contains("\"attempt\":2")
                    && server.Body("force_complete", id).Contains("\"job_id\":\"" + id + "-2\"") && server.Body("force_complete", id).Contains("Completed 5 steps on attempt 2"),
                    "The retry reports under <run_job_id>-2 and force_complete names that attempt.");
            }

            // ------------------------------------------------------------ the start report carries the run's VPN details
            {
                const string pendingId = "fr_00000000000000b1";
                var settings = JobReporting.Begin(JobReporting.ForceRunMode)!;
                var pendingPath = Path.Combine(JobReporting.Root, pendingId + "-start.pending");
                // Held like an upload in progress, so the start stays queued (as it does until the verified tunnel opens).
                using (new FileStream(pendingPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                    await JobReporting.StartAsync(settings, "Xmas26_Fixed", 1, Morning, new JobRunMetadata { RunMode = JobReporting.ForceRunMode, ForceRequestId = pendingId, Attempt = 1 }, pendingId);
                    await Task.Delay(300);
                }
                var filled = JobReporting.UpdatePendingStart(pendingId, m => m! with { VpnProfile = "uk2315.nordvpn.com", Country = "United Kingdom", PublicIp = "203.0.113.7" });
                await Flush();
                var start = server.Body("start", pendingId);
                Check(filled && start.Contains("\"vpn_profile\":\"uk2315.nordvpn.com\"") && start.Contains("\"vpn_country\":\"United Kingdom\"") && start.Contains("\"force_request_id\":\"" + pendingId + "\"")
                    && !JobReporting.UpdatePendingStart(pendingId, m => m!),
                    "A start report still waiting for the tunnel is sent with the run's VPN details; once sent it is left alone.");
            }

            // ------------------------------------------------------------ rejections
            {
                Reset();
                const string unknown = "fr_00000000000000a1", off = "fr_00000000000000a2";
                server.Add(unknown, Guid.NewGuid().ToString("N"), "No such workflow");
                var at = Morning.AddDays(6);
                await new ForceRunCoordinator(Host()).TickAsync(at);
                Check(server.Body("force_complete", unknown).Contains("\"status\":\"rejected\"") && server.Body("force_complete", unknown).Contains("Unknown workflow: no AutoWeaver schedule has this name or ID.")
                    && !queue.GetJobs().Any(j => j.ForceRequestId == unknown), "A request for an unknown workflow is completed as rejected \"Unknown workflow\" and not run.");
                var paused = queue.GetScheduleById(orders.Id)!; paused.Enabled = false;
                queue.SaveSchedule(Request(Flow(orders.WorkflowId, orders.WorkflowName)), paused, at, planner);
                server.Add(off, orders.Id, "Orders");
                await new ForceRunCoordinator(Host()).TickAsync(at.AddMinutes(1));
                Check(server.Body("force_complete", off).Contains("\"status\":\"rejected\"") && server.Body("force_complete", off).Contains("turned off"),
                    "A request for a schedule that is turned off is rejected with the reason.");
            }

            // ------------------------------------------------------------ 401 pauses polling; 503 backs off then succeeds
            {
                Reset();
                var at = Morning.AddDays(7);
                server.Unauthorized = true;
                var coordinator = new ForceRunCoordinator(Host());
                await coordinator.TickAsync(at);
                server.Unauthorized = false;
                var calls = server.Count("force_claim");
                await coordinator.TickAsync(at.AddMinutes(1)); await new ForceRunCoordinator(Host()).TickAsync(at.AddMinutes(9));
                Check(server.Count("force_claim") == calls && ForceRunStore.LoadStatus().LastPollNote == ForceRunCoordinator.KeyRejectedText,
                    "A 401 shows \"API key rejected: update it in Run reports\" and pauses force polling (in every process) for 10 minutes.");
                await coordinator.TickAsync(at.AddMinutes(10).AddSeconds(1));
                Check(server.Count("force_claim") == calls + 1, "Polling resumes after 10 minutes.");
                server.Unauthorized = true;
                await coordinator.TickAsync(at.AddMinutes(11));
                server.Unauthorized = false;
                JobReporting.Save(true, server.Endpoint, "local-test-key-2", JobReportSettings.AllRuns, true, true, true);
                calls = server.Count("force_claim");
                await new ForceRunCoordinator(Host()).TickAsync(at.AddMinutes(12));
                Check(server.Count("force_claim") == calls + 1, "Saving the key again lifts the pause at once.");

                Reset();
                var fresh = new ForceRunCoordinator(Host());
                server.Fail503 = 1; calls = server.Count("force_claim");
                await fresh.TickAsync(at.AddMinutes(20));
                await fresh.TickAsync(at.AddMinutes(20).AddSeconds(5));
                var afterBusy = server.Count("force_claim");
                await fresh.TickAsync(at.AddMinutes(20).AddSeconds(11));
                Check(afterBusy == calls + 1 && server.Count("force_claim") == calls + 2 && ForceRunStore.LoadStatus().LastPollNote == "No request waiting.",
                    "A 503 on force_claim is retried after 10 s and then succeeds.");

                const string id = "fr_00000000000000a3";
                server.AddClaimed(id);
                ForceRunStore.Save(new ForceRunRecord { Id = id, RunJobId = id, Phase = ForceRunPhase.Completing, EndStatus = "failed", EndMessage = "Step 2 failed: test", ClaimedAt = at });
                server.Fail503 = 2;
                var t = at.AddMinutes(30);
                await fresh.TickAsync(t); await fresh.TickAsync(t.AddSeconds(9)); await fresh.TickAsync(t.AddSeconds(10));
                await fresh.TickAsync(t.AddSeconds(39)); var beforeLast = server.Count("force_complete", id);
                await fresh.TickAsync(t.AddSeconds(41));
                Check(beforeLast == 2 && server.Count("force_complete", id) == 3 && ForceRunStore.Load() == null,
                    "A 503 on force_complete backs off 10 s, then 30 s, then the completion is saved.");
                await new ForceRunCoordinator(Host()).TickAsync(t.AddMinutes(1));
                Check(server.Count("force_complete", id) == 3, "Once acknowledged, force_complete is not sent again.");
            }

            // ------------------------------------------------------------ the schedule snapshot (found 29 Nov 2026)
            {
                var snapshotRoot = new BackgroundJobStore(Path.Combine(root, "SnapshotRuns"));
                var schedule = Fixed("Evening", "20:05");
                snapshotRoot.SaveSchedule(Request(Flow(schedule.WorkflowId, schedule.WorkflowName)), schedule, Morning, planner);
                var due = Morning.AddHours(11).AddMinutes(5);
                var job = snapshotRoot.ClaimNext(due, planner)!;
                bool ListsRunning(Dictionary<string, object?> body) => JsonSerializer.Serialize(body).Contains("\"status\":\"running\"") || JsonSerializer.Serialize(body).Contains("Running now");
                Check(ListsRunning(SchedulePublisher.Build(snapshotRoot.GetSchedules(), due, Utc, "server worker")), "While the 20:05 run goes, the snapshot lists it as running.");
                Dictionary<string, object?>? sent = null;
                await BackgroundWorkerHost.CompleteThenPublishAsync(snapshotRoot, job.Id, BackgroundJobStatus.Succeeded, "Done.",
                    schedules => { sent = SchedulePublisher.Build(schedules, due.AddMinutes(13), Utc, "server worker"); return Task.CompletedTask; });
                Check(sent != null && !ListsRunning(sent) && JsonSerializer.Serialize(sent).Contains("\"status\":\"succeeded\""),
                    "The snapshot sent after a run finishes never lists that run as running: its outcome is saved first.");

                var before = DateTimeOffset.UtcNow;
                Check(await SchedulePublisher.PublishAsync(snapshotRoot.GetSchedules(), "server worker", force: true), "The schedule is sent to the local server.");
                var generated = JsonDocument.Parse(server.Body("schedule", null)).RootElement.GetProperty("generated_at").GetString() ?? "";
                Check(Regex.IsMatch(generated, @"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}\+00:00$") && DateTimeOffset.Parse(generated) >= before.AddMilliseconds(-1) && DateTimeOffset.Parse(generated) <= DateTimeOffset.UtcNow,
                    "generated_at is the moment the snapshot was built, in ISO 8601 with milliseconds and offset (not when the plan was made).");
            }
        }
        finally
        {
            JobReporting.Suppressed = oldSuppressed; JobReporting.Root = oldRoot;
        }
    }

    private static WorkflowSchedule Fixed(string name, params string[] times)
    {
        var schedule = new WorkflowSchedule
        {
            WorkflowId = Guid.NewGuid().ToString("N"), WorkflowName = name, Enabled = true, Mode = "fixed", Recurrence = "daily",
            FixedTimes = times.ToList(), RunsPerDay = times.Length, ReserveMinutes = 10, Retries = 1,
        };
        (schedule.StartTime, schedule.EndTime) = ScheduleStore.FixedWindow(ScheduleStore.ParseFixedTimes(times));
        return schedule;
    }
    private static Workflow Flow(string id, string name) => new()
    {
        Id = id, Name = name, ExecutionMode = "background", StartUrl = "https://practice.autoweaver.local/index.html",
        Steps = new() { new() { Kind = "wait", DelayMs = 100 } },
    };
    private static BackgroundExecutionRequest Request(Workflow workflow) => new()
    {
        Workflow = workflow, Options = new ReplayOptions { RepeatCount = 1, Speed = 1 }, UserAgent = "", AutoRotateIdentity = false, AllowDirectConnection = true,
    };

    /// <summary>The api.php contract for force runs and reports, in memory on 127.0.0.1.</summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly object _gate = new();
        private readonly List<(string Action, string Body)> _calls = new();
        private readonly Dictionary<string, (string Status, string? Schedule, string? Workflow)> _requests = new();
        private readonly List<string> _order = new();
        private readonly Dictionary<string, string> _completed = new();
        public string Endpoint { get; }
        public volatile bool Unauthorized;
        public int Fail503;
        /// <summary>How many requests force_claim handed out.</summary>
        public int Given;

        public FakeServer()
        {
            using var bind = new TcpListener(IPAddress.Loopback, 0); bind.Start();
            var port = ((IPEndPoint)bind.LocalEndpoint).Port; bind.Stop();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/"); _listener.Start();
            Endpoint = $"http://127.0.0.1:{port}/api.php";
            _loop = Task.Run(LoopAsync);
        }
        public void Add(string id, string? schedule, string? workflow) { lock (_gate) { _requests[id] = ("pending", schedule, workflow); _order.Add(id); } }
        public void AddClaimed(string id) { lock (_gate) { _requests[id] = ("claimed", null, null); _order.Add(id); } }
        public void Expire(string id) { lock (_gate) _requests[id] = ("expired", _requests[id].Schedule, _requests[id].Workflow); }
        public int Count(string action, string? id = null) { lock (_gate) return _calls.Count(c => c.Action == action && (id == null || Mentions(c.Body, id))); }
        public string Body(string action, string? id) { lock (_gate) return _calls.LastOrDefault(c => c.Action == action && (id == null || Mentions(c.Body, id))).Body ?? ""; }
        public int Index(string action, string id) { lock (_gate) return _calls.FindIndex(c => c.Action == action && Mentions(c.Body, id)); }
        private static bool Mentions(string body, string id) => body.Contains("\"job_id\":\"" + id + "\"") || body.Contains("\"id\":\"" + id + "\"");

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync().WaitAsync(_stop.Token); }
                catch (Exception) { return; }
                try { await HandleAsync(context); } catch (Exception) { try { context.Response.Abort(); } catch (Exception) { } }
            }
        }
        private async Task HandleAsync(HttpListenerContext context)
        {
            var action = context.Request.QueryString["action"] ?? "";
            using var reader = new StreamReader(context.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            int status; object answer;
            lock (_gate)
            {
                _calls.Add((action, body));
                if (context.Request.Headers["Authorization"] is not { } auth || !auth.StartsWith("Bearer local-test-key", StringComparison.Ordinal) || Unauthorized)
                { status = 401; answer = new { ok = false, error = "unauthorized", message = "The API key was rejected." }; }
                else if (Fail503 > 0) { Fail503--; status = 503; answer = new { ok = false, error = "busy", message = "Try again." }; }
                else (status, answer) = Answer(action, body);
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(answer);
            context.Response.StatusCode = status; context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
        private object Request(string id) => new
        {
            id, run_job_id = id, status = _requests[id].Status, schedule_id = _requests[id].Schedule, workflow = _requests[id].Workflow,
            requested_at = "2026-11-29T22:10:46+00:00"
        };
        private (int, object) Answer(string action, string body)
        {
            string? Field(string name) => Regex.Match(body, "\"" + name + "\":\"([^\"]*)\"") is { Success: true } m ? m.Groups[1].Value : null;
            switch (action)
            {
                case "force_claim":
                    var waiting = _order.FirstOrDefault(id => _requests[id].Status == "pending");
                    if (waiting == null) return (200, new { ok = true, request = (object?)null });
                    _requests[waiting] = ("claimed", _requests[waiting].Schedule, _requests[waiting].Workflow); Given++;
                    return (200, new { ok = true, request = Request(waiting) });
                case "force_hold":
                {
                    var id = Field("id")!;
                    if (!_requests.TryGetValue(id, out var item)) return (404, new { ok = false, error = "not_found", message = "No such request." });
                    if (item.Status is not ("pending" or "claimed" or "awaiting")) return (409, new { ok = false, error = "not_open", message = "The request already ended." });
                    _requests[id] = ("awaiting", item.Schedule, item.Workflow);
                    return (200, new { ok = true, request = Request(id), repeat_within_seconds = 300 });
                }
                case "force_complete":
                {
                    var id = Field("id")!; var end = Field("status")!;
                    if (!_requests.ContainsKey(id)) return (404, new { ok = false, error = "not_found", message = "No such request." });
                    if (_completed.TryGetValue(id, out var saved)) return saved == end ? (200, new { ok = true, request = Request(id), repeat = true }) : (409, new { ok = false, error = "already_completed", message = "Completed with another status." });
                    _completed[id] = end; _requests[id] = (end, _requests[id].Schedule, _requests[id].Workflow);
                    return (200, new { ok = true, request = Request(id) });
                }
                case "start" or "finish" or "checkpoint" or "snapshot" or "log":
                    return (200, new { ok = true, job_id = Field("job_id"), screenshots = 1 });
                case "schedule":
                    return (200, new { ok = true });
                default:
                    return (400, new { ok = false, error = "bad_action", message = "Unknown action." });
            }
        }
        public void Dispose() { _stop.Cancel(); try { _listener.Stop(); } catch (Exception) { } try { _loop.Wait(2000); } catch (Exception) { } _listener.Close(); }
    }
}
