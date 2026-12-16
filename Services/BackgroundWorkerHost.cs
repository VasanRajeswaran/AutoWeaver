using System.IO;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Serialized durable worker. Owns its browser gateway and survives the studio closing.</summary>
public static class BackgroundWorkerHost
{
    private sealed class PreparationException(string message) : InvalidOperationException(message);
    /// <summary>Exit code: the worker stopped while idle so a fresh process can load a newly activated engine.</summary>
    public const int RestartForNewEngine = 75;

    public static async Task<int> RunAsync(string? rootDirectory = null, CancellationToken token = default)
    {
        var store = new BackgroundJobStore(rootDirectory);
        if (store.GetStatus().StopRequested) return 0;
        var nextEngineLook = DateTimeOffset.MinValue;
        using var workerLease = store.TryAcquireWorkerLease();
        if (workerLease == null) return 0;
        var began = false;
        using var publishStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            // A run that was paused when the worker stopped is never continued from its restart checkpoint: the steps after
            // that page load may already have run before the pause (BeginWorker ends it as interrupted, with the reason).
            try
            {
                foreach (var paused in store.GetJobs().Where(j => j.Status == BackgroundJobStatus.Paused || j.Status == BackgroundJobStatus.Running && j.PauseRequested))
                    RunCheckpoints.Delete(Path.Combine(RunCheckpoints.FolderFor(store.RootDirectory), paused.Id + ".json"));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            store.BeginWorker(Environment.ProcessId, DateTimeOffset.UtcNow); began = true;
            // Scheduled runs the restart interrupted continue from their last page-load checkpoint (never from a step
            // that may have submitted something).
            try
            {
                foreach (var note in RunCheckpoints.ResumeInterrupted(store, DateTimeOffset.UtcNow))
                    BoundedLog.Append(Path.Combine(store.RootDirectory, "worker-resume.log"), $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {note}");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            try { File.WriteAllText(Path.Combine(EngineStore.Root, "worker-engine.txt"), $"{DateTimeOffset.UtcNow:O} pid {Environment.ProcessId}: {EngineBootstrap.Describe()}"); } catch { }
            // AW Jobs shows the week ahead; the worker keeps it current while it runs (it owns the run states).
            _ = PublishSchedulesAsync(store, publishStop.Token);
            // Force runs from the jobs website: this process sends the schedule, so it is the one that polls for them.
            string? browserNotReady = null;
            _ = ForceRunsAsync(store, () => browserNotReady, publishStop.Token);
            while (!token.IsCancellationRequested)
            {
                // 0.20.6: with no usable background browser nothing is claimed; due runs wait (a random run within its window,
                // a fixed-time run within its 30-minute grace) instead of failing every attempt and switching the schedule off.
                // The idle branch below still starts the engine update, and the worker restarts on the new browser.
                var notReady = EngineBootstrap.BackgroundBrowserNotReady();
                browserNotReady = notReady;
                if (store.Heartbeat(null, DateTimeOffset.UtcNow, notReady)) break;
                if (!TestIsolation.OwnerAlive()) { store.EndWorker("Test worker ended: the check that started it has finished."); break; }
                // One workflow at a time on this machine. The lease is taken before a job is claimed and kept
                // until it finishes; while the studio is running one of its own schedules, nothing is claimed.
                // Planning goes on while it waits, so the Schedules window shows the worker's real next run times.
                if (notReady != null) store.PlanOnly(DateTimeOffset.UtcNow);
                using var runLease = notReady != null ? null : store.TryAcquireRunLease();
                // 0.21: while the Studio runs one of its schedules, runs due here wait for it rather than being missed.
                if (notReady == null && runLease == null) store.HoldBehindStudioRun(DateTimeOffset.UtcNow);
                var job = runLease == null ? null : store.ClaimNext(DateTimeOffset.UtcNow);
                if (job == null)
                {
                    runLease?.Dispose(); // Never hold the lease while idle.
                    if (DateTimeOffset.UtcNow >= nextEngineLook)
                    {
                        nextEngineLook = DateTimeOffset.UtcNow.AddSeconds(30);
                        // Only between jobs: a running workflow always finishes on the engine it started with.
                        if (!EngineStore.UpdateRunning && EngineBootstrap.ActiveChanged()) return RestartForNewEngine;
                        // Only the real worker (default queue, not a check or self-test) starts engine updates.
                        if (rootDirectory == null || Path.GetFullPath(rootDirectory).Equals(Path.GetFullPath(new BackgroundJobStore().RootDirectory), StringComparison.OrdinalIgnoreCase))
                            if (!Environment.GetCommandLineArgs().Any(a => a.Contains("check") || a.Contains("self-test")))
                                EngineMaintenance.StartUpdateIfDue(store.GetSchedules());
                    }
                    await Task.Delay(750, token); continue;
                }
                // Every job starts clean: earlier jobs' evidence, named browser profiles and leftover temporary
                // profiles are removed. All attempts of this job keep their evidence until the next job starts.
                var cleanup = SessionCleanup.BeforeJob(store.RootDirectory, job.Id, job.ProfileSession ? job.BrowserProfile : null);
                try
                {
                    var jobDirectory = Path.Combine(store.RootDirectory, "Artifacts", job.Id);
                    Directory.CreateDirectory(jobDirectory);
                    File.AppendAllText(Path.Combine(jobDirectory, "run.log"), DateTimeOffset.UtcNow.ToString("O") + " " + cleanup.Describe() + Environment.NewLine);
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
                using var jobStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var errorDeadline = new ErrorRecoveryDeadline(jobStop, job.ErrorTimeoutMinutes);
                using var watchStop = new CancellationTokenSource();
                var pause = new BackgroundJobPause((paused, at, limit) => store.MarkPaused(job.Id, paused, at, limit));
                var watch = MonitorAsync(store, job.Id, jobStop, pause, watchStop.Token);
                string? failedVpn = null;
                try
                {
                    // A force run retries like the schedule it belongs to (MaxAttempts was taken from that schedule).
                    if (job.ScheduleId != null || job.IsForceRun)
                        await ScheduledRunRetry.RunAsync(job.MaxAttempts, (attempt, ct) => ExecuteJobAsync(store, job, ct, failedVpn, id => failedVpn = id, attempt, pause, errorDeadline), jobStop.Token);
                    else
                    {
                        var attempt = 0;
                        await VpnWorkflowRecovery.RunAsync(ct => ExecuteJobAsync(store, job, ct, failedVpn, id => failedVpn = id, ++attempt, pause, errorDeadline), _ => Task.CompletedTask, jobStop.Token);
                    }
                }
                catch (OperationCanceledException)
                { store.Complete(job.Id, errorDeadline.Expired ? BackgroundJobStatus.Failed : BackgroundJobStatus.Cancelled, DateTimeOffset.UtcNow, errorDeadline.Expired ? errorDeadline.Message : pause.StopReason ?? "Stopped by the user."); }
                finally { watchStop.Cancel(); await watch; }
                // The job reached its outcome here, so its restart checkpoint (the protected request with the run's inputs)
                // can never be used: only a run cut off by a crash is continued. Before 0.20.4 only a success removed it;
                // after a failure or a cancel it stayed until the next worker start, and for good once the job left the
                // queue's history.
                RunCheckpoints.Delete(Path.Combine(RunCheckpoints.FolderFor(store.RootDirectory), job.Id + ".json"));
            }
            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return 0; }
        catch (Exception ex)
        {
            await WhatsAppAlerts.NotifyAsync("Background worker stopped", ex);
            // Never log arbitrary exceptions containing user inputs or decrypted configuration.
            if (began) { try { store.EndWorker("Worker stopped because its queue could not be read or saved. Review the queue before restarting."); } catch { } }
            return 1;
        }
        finally
        {
            publishStop.Cancel();
            if (began)
            {
                try
                {
                    if (!store.GetStatus().Stopped) store.EndWorker("Background worker stopped. Pending work remains saved.");
                }
                catch { }
            }
        }
    }
    /// <summary>Every 5 seconds: advance the force run (force_claim every 30 s while none is active). See ForceRunCoordinator.</summary>
    private static async Task ForceRunsAsync(BackgroundJobStore store, Func<string?> browserNotReady, CancellationToken token)
    {
        var host = new QueueForceRunHost(store, "server worker", executes: true,
            extraBusy: _ => browserNotReady() is { } why ? new ForceBusy("Waiting for the background browser", why.Length > 200 ? why[..200] : why, QueueBehind: false) : null,
            log: message => BoundedLog.Append(Path.Combine(store.RootDirectory, "force-runs.log"), $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}"),
            afterComplete: () => SchedulePublisher.PublishAsync(store.GetSchedules(), "server worker", force: true));
        var coordinator = new ForceRunCoordinator(host);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            do
            {
                try { await coordinator.TickAsync(DateTimeOffset.UtcNow, token); await RemoteScheduler.TickAsync(store, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception) { /* a busy file or an unexpected answer: the next tick tries again */ }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The usual length of this workflow's successful runs here (the median of the last ten), for expected_seconds.</summary>
    private static int? TypicalSeconds(BackgroundJobStore store, string workflowId)
    {
        try
        {
            var seconds = store.GetJobs().Where(j => j.WorkflowId == workflowId && j.Status == BackgroundJobStatus.Succeeded && j.StartedAt != null && j.CompletedAt != null)
                .Take(10).Select(j => (j.CompletedAt!.Value - j.StartedAt!.Value).TotalSeconds).Where(s => s > 0).Order().ToArray();
            return seconds.Length == 0 ? null : (int)Math.Ceiling(seconds[seconds.Length / 2]);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>
    /// The end of a successful run: its outcome (the job and its scheduled run, with the schedule's state) is saved first,
    /// and only then is the snapshot built and sent, so the snapshot sent after a run never lists that run as running.
    /// </summary>
    internal static async Task CompleteThenPublishAsync(BackgroundJobStore store, string jobId, BackgroundJobStatus status, string message, Func<IReadOnlyList<WorkflowSchedule>, Task> publish)
    {
        store.Complete(jobId, status, DateTimeOffset.UtcNow, message);
        await publish(store.GetSchedules());
    }

    /// <summary>Every few seconds: send the week ahead to AW Jobs when it changed (or every 10 minutes).</summary>
    private static async Task PublishSchedulesAsync(BackgroundJobStore store, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            do
            {
                try { await SchedulePublisher.PublishAsync(store.GetSchedules(), "server worker"); }
                catch (Exception) { /* A busy queue file: the next tick tries again. */ }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) { }
    }
    private static async Task<bool> ExecuteJobAsync(BackgroundJobStore store, BackgroundJob job, CancellationToken parentToken, string? failedVpn, Action<string?> rememberFailedVpn, int attempt, BackgroundJobPause pause, ErrorRecoveryDeadline errorDeadline)
    {
        parentToken.ThrowIfCancellationRequested();
        store.BeginAttempt(job.Id, attempt);
        var maxAttempts = ScheduledRunRetry.Normalize(job.MaxAttempts);
        // Actions of this attempt that make repeating it unsafe (an order, a payment…): no automatic retry then.
        var ledger = new ActionLedger();
        // A force run from the jobs website runs like a run of its schedule: the same retries, error deadline and AI
        // Recovery Mode; only the restart checkpoint and the planned-run bookkeeping are the scheduled run's own.
        var force = job.ForceRequestId;
        var scheduleLike = job.ScheduleId != null || force != null;
        var settingsScheduleId = job.ScheduleId ?? job.ForceScheduleId;
        var canRetry = scheduleLike && attempt < maxAttempts;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        BackgroundExecutionRequest? request = null;
        var vpnLost = false;
        JobReportSettings? activeReportSettings = null;
        string? activeReportId = null;
        var activeReportStarted = DateTimeOffset.UtcNow;
        var activeReportIteration = 1;
        JobRunMetadata activeMetadata = new() { RunMode = force != null ? JobReporting.ForceRunMode : job.ScheduleId == null ? "background" : "scheduled-headless" };
        if (force != null) activeMetadata = activeMetadata with { ForceRequestId = force, Attempt = attempt, ExpectedSeconds = job.TargetRuntimeSeconds > 0 ? (int)Math.Round(job.TargetRuntimeSeconds) : TypicalSeconds(store, job.WorkflowId) };
        JobRunLog? reportLog = null; // The current repetition's log for its job report.
        string? reportError = null;
        ForceRunHeartbeat? heartbeat = null;
        RemoteRunControl? remoteRun = null;
        // Force runs report under the request's run_job_id, then run_job_id-2, -3 … (one per attempt or repetition).
        async Task<string?> StartReportAsync(int repetition, DateTimeOffset started)
        {
            if (force == null || activeReportSettings == null)
            {
                var ordinaryId = await JobReporting.StartAsync(activeReportSettings, job.WorkflowName, repetition, started, activeMetadata);
                remoteRun?.Dispose();
                remoteRun = ordinaryId == null ? null : new RemoteRunControl(store.RootDirectory, ordinaryId, job.WorkflowName, job.Id);
                return ordinaryId;
            }
            var id = ForceRunStore.BeginReport(force, attempt, started);
            var startedId = await JobReporting.StartAsync(activeReportSettings, job.WorkflowName, repetition, started, activeMetadata, id);
            remoteRun?.Dispose();
            remoteRun = startedId == null ? null : new RemoteRunControl(store.RootDirectory, startedId, job.WorkflowName, job.Id);
            if (heartbeat == null) heartbeat = new ForceRunHeartbeat(activeReportSettings, id, run.Token); else heartbeat.JobId = id;
            return startedId;
        }
        void ReportFinalized(string? id) { remoteRun?.Dispose(); remoteRun = null; if (force != null && id != null) ForceRunStore.ReportFinished(force, id); }
        try
        {
            request = store.ReadRequest(job.RequestId);
            // ReadRequest's scope ends when it returns. Recipe pinning, history reads
            // and run statistics reopen the source later, including on force runs.
            if (settingsScheduleId != null && request.CredentialScope != null && settingsScheduleId != request.CredentialScope)
                throw new InvalidDataException("The queued workflow belongs to a different schedule.");
            using var scheduleKey = (request.CredentialScope ?? settingsScheduleId) is { } scope ? WorkflowKeys.Unattended(scope) : null;
            if (settingsScheduleId != null && store.GetScheduleById(settingsScheduleId) is { } recipeSchedule)
                request.Options.IncludePreviousRecipeVersions = recipeSchedule.IncludePreviousRecipeVersions;
            if (request.Workflow.Id != job.WorkflowId || request.Workflow.BrowserProfile != job.BrowserProfile || request.ProfileSession != job.ProfileSession)
                throw new InvalidDataException("The saved request does not match its queue entry.");
            activeReportSettings = request.ProfileSession ? null : JobReporting.Begin(activeMetadata.RunMode);
            activeReportId = await StartReportAsync(1, activeReportStarted);
            if (activeReportSettings != null) reportLog = new JobRunLog();
            // Reconstruct managed paths from validated identities rather than trusting saved display metadata.
            var artifactsDirectory = Path.Combine(store.RootDirectory, "Artifacts", job.Id, $"attempt-{attempt:D2}");
            Directory.CreateDirectory(artifactsDirectory);
            // Serialised (review 0.20.5): the pause monitor logs from its own thread while the run logs from the runner's, and
            // two appends at once could fail with a sharing violation inside the running step.
            var logGate = new object();
            void Log(string message)
            {
                lock (logGate)
                {
                    File.AppendAllText(Path.Combine(artifactsDirectory, "run.log"), DateTimeOffset.UtcNow.ToString("O") + " " + message + Environment.NewLine);
                    reportLog?.Add(message);
                }
            }
            if (!string.IsNullOrEmpty(job.Note)) Log(job.Note);
            var automatic = !request.ProfileSession;
            var rotateIdentity = automatic && request.AutoRotateIdentity;
            BrowserSettings? settings = null;
            if (rotateIdentity)
            {
                try { settings = new BrowserSettingsStore().LoadRequiredForRuns(); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
                { throw new PreparationException("Automatic rotation needs valid saved browser settings. Open AutoWeaver and save your user-agent profiles before running this job."); }
            }
            // Each repetition gets a new temporary browser profile.
            // This applies the new UA to the first request and closes the old route before switching.
            var repetitions = automatic ? request.Options.RepeatCount : 1;
            for (var repetition = 1; repetition <= repetitions; repetition++)
            {
                var reportStarted = DateTimeOffset.UtcNow;
                if (repetition == 1) reportStarted = activeReportStarted;
                else
                {
                    activeReportStarted = reportStarted; activeReportIteration = repetition;
                    activeReportId = await StartReportAsync(repetition, reportStarted);
                    if (activeReportSettings != null) reportLog = new JobRunLog();
                }
                var repetitionDone = false;
                run.Token.ThrowIfCancellationRequested();
                using var gateway = new BrowserProxyGateway(); gateway.Start();
                using var vpn = new BrowserVpnSession(gateway);
                var profiles = new VpnProfileStore();
                var userAgent = request.UserAgent;
                VpnProfile? profile = null;
                VpnRunGuard? guard = null;
                IDisposable? reportRoute = null;
                NetworkRoute? networkRoute = null;
                TunnelRunGuard? tunnelGuard = null;
                // This run's route and identity, as the reports show them.
                JobRunMetadata WithRoute(JobRunMetadata? m) => (m ?? new()) with { UserAgent = userAgent, PublicIp = networkRoute?.PublicIp ?? vpn.Verification?.PublicIp,
                    VpnProfile = networkRoute != null ? networkRoute.Profile.Name + " (" + networkRoute.Profile.Kind + ")" : profile?.Name, VpnEndpoint = profile?.Endpoint, VpnVerification = networkRoute != null && !networkRoute.UsesVpnTunnel ? networkRoute.Profile.Type : vpn.Verification?.Status.ToString(),
                    VpnCheckedAt = vpn.Verification?.CheckedAt, Country = vpn.Verification?.Country, City = vpn.Verification?.City };
                // The start report was queued before the tunnel existed and is sent only through it: it gets the route
                // details now, just before the tunnel opens for reports (once it is sent, only the finish carries them).
                IDisposable OpenReportRoute() { JobReporting.UpdatePendingStart(activeReportId, WithRoute); return ReportRoute.Use(vpn, gateway); }
                try
                {
                    // A connection chosen in Preferences › Network › Connections (for this workflow, or as the default)
                    // replaces the automatic VPN choice. Verified before any browser traffic; never falls back to Direct.
                    NetworkProfile? networkProfile = null;
                    NetworkSettings? networkSettings = null;
                    if (!request.AllowDirectConnection)
                    {
                        try { networkSettings = new NetworkProfileStore().Load(); networkProfile = NetworkRoutes.Resolve(request.Workflow, networkSettings); }
                        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { throw new PreparationException(ex.Message); }
                    }
                    if (networkProfile != null)
                    {
                        try { networkRoute = await NetworkRoutes.ApplyAsync(networkProfile, networkSettings!, new NetworkProfileStore(), gateway, vpn, profiles, Log, run.Token); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { throw new PreparationException(ex.Message); }
                        Log($"Run {repetition}/{repetitions} · {networkRoute.Description}");
                        if (rotateIdentity && settings != null) userAgent = settings.RuntimeDefaultUserAgent;
                        if (networkRoute.NordVerified) { guard = new VpnRunGuard(vpn, gateway, run); reportRoute = OpenReportRoute(); }
                        else if (networkRoute.UsesVpnTunnel) tunnelGuard = new TunnelRunGuard(vpn, gateway, run);
                    }
                    else if (rotateIdentity)
                    {
                        var runtimeUserAgent = settings!.RuntimeDefaultUserAgent;
                        if (!settings.UseNativeBrowserIdentity && settings.Profiles.Any(UserAgentVersions.ShouldUpdate))
                        {
                            try { runtimeUserAgent = await WorkerBrowserVersion.ReadAsync(gateway.ProxyUri, run.Token); }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                Log("Installed Edge version check failed: " + ex.Message);
                                throw new PreparationException("Could not read the installed Edge version. Check that Edge is installed and can launch; no stale user-agent version was substituted.");
                            }
                            Log("User-agent versions matched to installed Edge for this browser session: " + runtimeUserAgent);
                        }
                        RunIdentitySelection selected;
                        try { selected = new RunIdentityRotationStore().Reserve(profiles.LoadAll().Where(VpnConnectionRetry.IsUkProfile).ToArray(), settings!, runtimeUserAgent, run.Token, randomize: true, nativeIdentity: settings.UseNativeBrowserIdentity); }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
                        { throw new PreparationException("Automatic rotation could not select a VPN/user-agent pair. Import valid VPN configurations, save browser settings, and check the rotation state file before retrying."); }
                        profile = selected.Vpn; userAgent = selected.UserAgent.UserAgent;
                        Log($"Run {repetition}/{repetitions} · VPN: {profile.Name} · user agent: {selected.UserAgent.Name}.");
                        if (selected.VpnCount == 1) Log("Only one distinct VPN endpoint is available; this run reconnects that server.");
                        Log(settings.UseNativeBrowserIdentity ? "Using the installed browser version with a standard browser user-agent." : "Rotating saved user-agent profiles with standard browser identifiers; the browser engine is unchanged.");
                    }
                    else if (request.VpnProfileId != null)
                    {
                        profile = profiles.LoadAll().FirstOrDefault(p => p.Id == request.VpnProfileId)
                            ?? throw new PreparationException("The selected VPN profile is unavailable. Choose another server before running this job.");
                    }
                    else if (!request.AllowDirectConnection)
                    {
                        // VPN required (every job, including profile sign-in, unless explicitly marked direct): use a
                        // random imported UK server; with none, refuse rather than open the normal connection.
                        var uk = profiles.LoadAll().Where(VpnConnectionRetry.IsUkProfile).ToArray();
                        if (uk.Length == 0) throw new PreparationException("This job requires the VPN, but no UK VPN configuration is imported. It did not start and did not use the normal connection.");
                        profile = uk[Random.Shared.Next(uk.Length)];
                        Log($"Run {repetition} · VPN required: {profile.Name}.");
                    }
                    if (profile != null)
                    {
                        (VpnProfile Profile, VpnVerificationResult Verification) connected;
                        try { connected = await VpnConnectionRetry.ConnectAsync(vpn, profiles, run.Token, Log, profile, failedVpn); profile = connected.Profile; }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        { throw new PreparationException("The run VPN could not connect. No browser action started for this repetition; review the imported configuration and try again."); }
                        if (vpn.State != BrowserVpnState.Running || gateway.Mode != BrowserProxyMode.Socks5)
                            throw new PreparationException("The VPN route was not established. No browser action started for this repetition.");
                        var verified = connected.Verification;
                        if (!verified.IsNordVerified)
                            throw new PreparationException("NordVPN protection could not be verified. This repetition did not start or fall back to a direct connection.");
                        Log($"Run {repetition} · NordVPN verified for the browser route.");
                        guard = new VpnRunGuard(vpn, gateway, run);
                        // Reports and the schedule are uploaded through this verified tunnel while it lasts.
                        reportRoute = OpenReportRoute();
                    }
                    else if (networkRoute == null)
                    {
                        // Only a job explicitly created with AllowDirectConnection (local test fixtures) reaches this.
                        gateway.UseDirect();
                        Log("Direct connection explicitly allowed for this job: the VPN is not used.");
                    }
                    run.Token.ThrowIfCancellationRequested();
                    var iteration = repetition;
                    activeMetadata = WithRoute(activeMetadata);
                    // AI Recovery Mode: only scheduled runs, only when that schedule switched it on, with the agent it names.
                    AiRecoverySettings? aiRecovery = null; AiAgent? aiAgent = null;
                    if (settingsScheduleId != null && store.GetScheduleById(settingsScheduleId)?.AiRecovery is { Enabled: true } recoverySettings)
                    {
                        try
                        {
                            aiAgent = new AiAgentStore().Load().Find(recoverySettings.AgentId);
                            aiRecovery = recoverySettings;
                            if (aiAgent == null) { Log("AI Recovery Mode is on, but its AI Completion Agent is missing or disabled; the run continues without it."); aiRecovery = null; }
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { Log("AI Completion Agents could not be read; AI Recovery Mode is off for this run."); }
                    }
                    // "Latest compatible" agents check for a newer model at most once a day, through this run's own route.
                    if (scheduleLike)
                    {
                        var aiIds = request.Workflow.Steps.Where(s => s.Kind == "aiAgent" && s.Ai != null).Select(s => s.Ai!.AgentId).ToList();
                        if (aiAgent != null) aiIds.Add(aiAgent.Id);
                        if (aiIds.Count > 0)
                        {
                            await AiModelRefresh.RefreshDueAsync(new Uri(gateway.ProxyUri), aiIds, Log, run.Token);
                            try { if (aiAgent != null && new AiAgentStore().Load().Find(aiAgent.Id) is { } refreshed) aiAgent = refreshed; }
                            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { }
                        }
                    }
                    if (scheduleLike) errorDeadline.Recovered(""); // Preparation succeeded; a previous setup failure no longer owns a deadline.
                    var runner = new PlaywrightWorkflowRunner();
                    runner.Progress += progress => store.Progress(job.Id, automatic ? progress with { Iteration = iteration } : progress);
                    if (heartbeat != null) runner.Progress += heartbeat.Update;
                    runner.Log += Log;
                    pause.Attach(runner);   // Pause and Resume from the studio reach this runner (0.20.5)
                    var options = automatic ? new ReplayOptions
                    {
                        RepeatCount = 1, Speed = request.Options.Speed, UseWindowsCursor = false, UseRecipeDefault = request.Options.UseRecipeDefault,
                        IncludePreviousRecipeVersions = request.Options.IncludePreviousRecipeVersions, RecipeManifest = request.Options.RecipeManifest,
                        TargetRuntimeSeconds = job.TargetRuntimeSeconds, ErrorObserved = !scheduleLike ? null : errorDeadline.Observe,
                        Variables = new(request.Options.Variables, StringComparer.Ordinal),
                        // A continuation after a restart: only its first repetition skips the steps already done.
                        ResumeAtStepId = repetition == 1 ? request.Options.ResumeAtStepId : null,
                        ResumeNestChoices = repetition == 1 ? request.Options.ResumeNestChoices : null,
                    } : request.Options;
                    if (scheduleLike) { options.TargetRuntimeSeconds = job.TargetRuntimeSeconds; options.ErrorObserved = errorDeadline.Observe; options.ErrorRecovered = errorDeadline.Recovered; }
                    try
                    {
                        await runner.RunAsync(request.Workflow, options, new BackgroundBrowserOptions
                        {
                            ProfileDirectory = Path.Combine(store.RootDirectory, "Profiles", job.BrowserProfile),
                            ProxyServer = gateway.ProxyUri, UserAgent = userAgent,
                            ArtifactsDirectory = automatic ? Path.Combine(artifactsDirectory, $"run-{repetition:D3}") : artifactsDirectory,
                            Headless = request.Workflow.Headless && !request.ProfileSession,
                            CaptureTrace = request.CaptureTrace, ProfileSession = request.ProfileSession,
                            AiRecovery = aiRecovery, AiAgent = aiAgent,
                            CheckpointFile = job.ScheduleId != null && request.Options.RepeatCount <= 1 ? Path.Combine(RunCheckpoints.FolderFor(store.RootDirectory), job.Id + ".json") : null,
                            CheckpointRequest = job.ScheduleId != null && request.Options.RepeatCount <= 1 ? request : null,
                            ReportCompletion = !request.ProfileSession,
                            ReportIteration = repetition, ReportStarted = reportStarted,
                            ReportId = activeReportId, ReportFinalized = () => { ReportFinalized(activeReportId); activeReportId = null; }, ReportLog = reportLog,
                            ReportStep = heartbeat == null ? null : () => heartbeat.Step,
                            ReportMetadata = new JobRunMetadata { UserAgent = userAgent, PublicIp = vpn.Verification?.PublicIp,
                                VpnProfile = profile?.Name, VpnEndpoint = profile?.Endpoint, VpnVerification = vpn.Verification?.Status.ToString(),
                                VpnCheckedAt = vpn.Verification?.CheckedAt, Country = vpn.Verification?.Country, City = vpn.Verification?.City,
                                RunMode = force != null ? JobReporting.ForceRunMode : job.ScheduleId == null ? "background" : request.Workflow.Headless ? "scheduled-headless" : "scheduled-headed",
                                ForceRequestId = force, Attempt = force != null ? attempt : null },
                            CompletedVariables = automatic ? values =>
                            {
                                request.Options.Variables.Clear();
                                foreach (var pair in values) request.Options.Variables[pair.Key] = pair.Value;
                            } : null
                        }, run.Token);
                    }
                    finally
                    {
                        pause.Detach(runner);
                        if (automatic) options.Variables.Clear();
                        foreach (var committed in runner.Ledger.Items) ledger.Add(committed with { Label = repetitions > 1 ? $"{committed.Label} (run {repetition})" : committed.Label });
                    }
                    repetitionDone = true;
                }
                finally
                {
                    // The last repetition succeeded: its outcome is saved now, before the snapshot below is built, so the
                    // snapshot sent as the run ends says how it ended (never "running"). A failure is saved by the catch
                    // blocks after the tunnel closed; the snapshot is then sent by the publisher's own timer.
                    var completeNow = repetitionDone && repetition == repetitions && !run.IsCancellationRequested && !(guard?.Lost ?? false);
                    if (reportRoute != null)
                    {
                        // Send this repetition's report (and the schedule) before the tunnel closes; anything that
                        // cannot be sent stays queued for the next verified tunnel. Never over the normal connection.
                        if (!guard!.Lost)
                        {
                            try { await JobReporting.DrainBeforeDisconnectAsync(); } catch (Exception) { }
                            // While an error is still being handled (an exception is on its way out of this repetition), the
                            // outcome is not saved yet, so no snapshot is forced here: it would still show the run as running.
                            if (repetitionDone)
                            {
                                try
                                {
                                    if (completeNow) { await CompleteThenPublishAsync(store, job.Id, BackgroundJobStatus.Succeeded, "Workflow completed and required outcomes passed.",
                                        schedules => SchedulePublisher.PublishAsync(schedules, "server worker", force: true).WaitAsync(TimeSpan.FromSeconds(15))); }
                                    else await SchedulePublisher.PublishAsync(store.GetSchedules(), "server worker", force: true).WaitAsync(TimeSpan.FromSeconds(15));
                                }
                                catch (Exception) { }
                            }
                        }
                        reportRoute.Dispose(); reportRoute = null;
                    }
                    tunnelGuard?.Dispose();   // before the tunnel closes, so a normal end is not taken for a lost tunnel
                    if (guard != null)
                    {
                        await guard.DisposeAsync();
                        vpnLost |= guard.Lost;
                        if (guard.Lost) rememberFailedVpn(profile?.Id);
                    }
                    // Stopping, failed verification and successful completion all close the job's tunnel
                    // without opening a direct route. The job gateway is disposed immediately afterwards.
                    if (automatic || profile != null) vpn.Disconnect(blockTraffic: true);
                }
            }
            run.Token.ThrowIfCancellationRequested();
            store.Complete(job.Id, BackgroundJobStatus.Succeeded, DateTimeOffset.UtcNow, "Workflow completed and required outcomes passed.");
            RunCheckpoints.Delete(Path.Combine(RunCheckpoints.FolderFor(store.RootDirectory), job.Id + ".json"));
        }
        catch (Exception) when (vpnLost && !pause.Held && !ledger.Any && (!scheduleLike || canRetry) && request?.ProfileSession == false && !parentToken.IsCancellationRequested && !store.Heartbeat(job.Id, DateTimeOffset.UtcNow))
        {
            File.AppendAllText(Path.Combine(store.RootDirectory, "Artifacts", job.Id, "run.log"),
                DateTimeOffset.UtcNow.ToString("O") + " VPN interrupted or IP changed. Browser session discarded; restarting from step 1 with fresh API inputs. Stop cancels retries." + Environment.NewLine);
            return true;
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested && !vpnLost || parentToken.IsCancellationRequested)
        {
            store.Complete(job.Id, errorDeadline.Expired ? BackgroundJobStatus.Failed : BackgroundJobStatus.Cancelled, DateTimeOffset.UtcNow,
                errorDeadline.Expired ? errorDeadline.Message : pause.StopReason ?? (job.ProfileSession ? "Profile session closed." : "Run cancelled. Completed actions were not rolled back."));
        }
        catch (Exception ex)
        {
            if (scheduleLike) errorDeadline.Observe();
            var message = ex switch
            {
                PreparationException => ex.Message,
                WorkflowRunException => ex.Message,
                InvalidDataException => "Run could not start: the saved request, required inputs or selected VPN profile is unavailable or invalid.",
                IOException => "Run failed: a profile or artifact file could not be accessed. Close another session using this profile.",
                _ => "Run failed. Review the step evidence in its artifacts folder before retrying; completed actions were not automatically repeated."
            };
            if (vpnLost) message = "The verified VPN connection was interrupted; the browser session was closed.";
            if (vpnLost && pause.Held) message = "The VPN connection was interrupted while the run was paused; the browser was closed and the run was not restarted.";
            if (ledger.Any) message = ledger.RetryBlockedReason() + " " + message;
            reportError = message;
            if (canRetry && !ledger.Any && !(vpnLost && pause.Held) && !parentToken.IsCancellationRequested && !store.Heartbeat(job.Id, DateTimeOffset.UtcNow))
            {
                var directory = Path.Combine(store.RootDirectory, "Artifacts", job.Id);
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "run.log"),
                    $"{DateTimeOffset.UtcNow:O} Attempt {attempt}/{maxAttempts} failed: {message} Browser and tunnel closed. Restarting from step 1 immediately; completed actions may run again." + Environment.NewLine);
                return true;
            }
            if (parentToken.IsCancellationRequested || store.Heartbeat(job.Id, DateTimeOffset.UtcNow))
            {
                store.Complete(job.Id, errorDeadline.Expired ? BackgroundJobStatus.Failed : BackgroundJobStatus.Cancelled, DateTimeOffset.UtcNow, errorDeadline.Expired ? errorDeadline.Message : pause.StopReason ?? "Stopped by the user. No further retry started.");
                return false;
            }
            if (scheduleLike) message = $"Failed {ScheduledRunRetry.Describe(attempt)}. {message}";
            await WhatsAppAlerts.NotifyAsync(RepairPlanner.IsFlagged(message) ? RepairPlanner.WebsiteChangedMessage + " Background workflow stopped" : "Background workflow failed", ex);
            store.Complete(job.Id, BackgroundJobStatus.Failed, DateTimeOffset.UtcNow, message);
        }
        finally
        {
            if (activeReportId != null)
                await JobReporting.CompleteAsync(activeReportSettings, job.WorkflowName, activeReportIteration, activeReportStarted,
                    run.IsCancellationRequested && !vpnLost && !errorDeadline.Expired ? "cancelled" : "failed",
                    () => throw new InvalidOperationException("The browser was not available for a final screenshot."),
                    metadata: activeMetadata with { RunLog = reportLog?.Text ?? "", Error = reportError }, runId: activeReportId);
            ReportFinalized(activeReportId);
            if (heartbeat != null) await heartbeat.DisposeAsync();
            request?.Options.Variables.Clear();
        }
        return false;
    }
    private static async Task MonitorAsync(BackgroundJobStore store, string jobId, CancellationTokenSource run, BackgroundJobPause pause, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (store.Heartbeat(jobId, DateTimeOffset.UtcNow, out var control)) { run.Cancel(); return; }
                // Pause and Resume are saved on the job like a cancellation request. A pause past the longest allowed stops
                // the job, which closes its browser (nothing is kept alive indefinitely).
                if (pause.Update(control.PauseRequested, control.PauseLimit)) { run.Cancel(); return; }
                await Task.Delay(500, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch { run.Cancel(); throw; }
    }
}
