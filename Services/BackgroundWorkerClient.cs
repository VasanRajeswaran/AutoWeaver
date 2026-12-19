using System.Diagnostics;
using System.IO;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Studio-facing API. Starting a worker never attaches it to the studio's lifetime.</summary>
public sealed class BackgroundWorkerClient
{
    private readonly BackgroundJobStore _store;
    public string RootDirectory => _store.RootDirectory;
    public BackgroundWorkerClient(string? rootDirectory = null) => _store = new(rootDirectory);

    public BackgroundJob Enqueue(Workflow workflow, ReplayOptions options, string userAgent, string? vpnProfileId,
        bool captureTrace = false, bool profileSession = false, bool autoRotateIdentity = true, bool allowDirectConnection = false)
    {
        if (!profileSession) PlaywrightWorkflowRunner.ValidateCapabilities(workflow); else WorkflowStore.Validate(workflow);
        var request = Request(workflow, options, userAgent, vpnProfileId, captureTrace, profileSession, autoRotateIdentity);
        request.AllowDirectConnection = allowDirectConnection;
        return _store.Enqueue(request);
    }
    public IReadOnlyList<BackgroundJob> GetJobs() => _store.GetJobs();
    public BackgroundWorkerStatus GetStatus() => _store.GetStatus();
    public void Cancel(string jobId) => _store.Cancel(jobId);
    /// <summary>Pause a running job before its next step (0.20.5). False when it is no longer running.</summary>
    public bool Pause(string jobId) => _store.PauseJob(jobId);
    /// <summary>Continue a paused job with the step it paused before. False when it is no longer running.</summary>
    public bool Resume(string jobId) => _store.ResumeJob(jobId);
    public TimeSpan GetPauseLimit() => _store.GetPauseLimit();
    public void SetPauseLimit(TimeSpan limit) => _store.SetPauseLimit(limit);
    public WorkflowSchedule? GetSchedule(string workflowId) => _store.GetSchedule(workflowId);
    public IReadOnlyList<WorkflowSchedule> GetSchedules() => _store.GetSchedules();
    public void SaveSchedule(Workflow workflow, WorkflowSchedule schedule, string userAgent, string? vpnProfileId,
        ReplayOptions? options = null, bool captureTrace = false, bool autoRotateIdentity = true, bool allowDirectConnection = false)
    {
        if (schedule.Enabled) PlaywrightWorkflowRunner.ValidateCapabilities(workflow);
        var request = Request(workflow, options ?? new ReplayOptions(), userAgent, vpnProfileId, captureTrace, false, autoRotateIdentity);
        request.AllowDirectConnection = allowDirectConnection;
        _store.SaveSchedule(request, schedule);
    }
    private static BackgroundExecutionRequest Request(Workflow workflow, ReplayOptions options, string userAgent,
        string? vpnProfileId, bool captureTrace, bool profileSession, bool autoRotateIdentity) => new()
    {
        Workflow = workflow, Options = options, UserAgent = userAgent, VpnProfileId = vpnProfileId,
        CaptureTrace = captureTrace, ProfileSession = profileSession, AutoRotateIdentity = autoRotateIdentity && !profileSession
    };
    public void StartWorker()
    {
        _store.PrepareStart();
        var serverMarker = Path.Combine(RootDirectory, "server-task.txt");
        if (File.Exists(serverMarker))
        {
            var taskName = File.ReadAllText(serverMarker).Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(taskName, @"^AutoWeaver-Server-[A-Za-z0-9_-]+$")) throw new InvalidDataException("Invalid server task registration.");
            var start = new ProcessStartInfo("schtasks.exe") { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("/Run"); start.ArgumentList.Add("/TN"); start.ArgumentList.Add(taskName);
            using var launched = Process.Start(start) ?? throw new InvalidOperationException("Could not start the server task.");
            launched.WaitForExit(10000);
            if (!launched.HasExited || launched.ExitCode != 0) throw new InvalidOperationException("The registered server worker could not start. Review Windows Task Scheduler.");
            return;
        }
        // The file lease is authoritative even when an older heartbeat looks stale.
        using (var lease = _store.TryAcquireWorkerLease()) { if (lease == null) return; }
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Could not locate the AutoWeaver executable.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "AutoWeaver.dll"));
        info.ArgumentList.Add("--background-worker"); info.ArgumentList.Add("--background-worker-root"); info.ArgumentList.Add(RootDirectory);
        if (JobReporting.Suppressed) info.ArgumentList.Add("--self-test");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("The background worker could not start.");
    }
    public void StopWorker() => _store.RequestStop();
    internal static bool MatchesWorker(Process candidate, DateTimeOffset started)
    {
        try
        {
            // A PID lookup alone doesn't keep the process alive. Pin the handle
            // before checking identity so a reused PID cannot be terminated.
            _ = candidate.SafeHandle;
            return !candidate.HasExited && candidate.StartTime.ToUniversalTime() == started.UtcDateTime
                && candidate.ProcessName.Equals("AutoWeaver", StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException) { return false; } // Exited between lookup and handle acquisition.
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 87) { return false; } // PID no longer exists.
    }

    public async Task StopWorkerAndWaitAsync()
    {
        _store.RequestStop();
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var status = _store.GetStatus();
            if (status.ProcessId > 0 && status.ProcessId != Environment.ProcessId && status.ProcessStartedAt is { } started)
            {
                Process? candidate;
                try { candidate = Process.GetProcessById(status.ProcessId); }
                catch (ArgumentException) { candidate = null; }
                using var worker = candidate;
                if (worker != null && MatchesWorker(worker, started))
                {
                    try { await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
                    catch (TimeoutException)
                    {
                        try { if (!worker.HasExited) worker.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) when (worker.HasExited) { }
                        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
            }
            // A stale or exited PID doesn't prove the queue is idle. A worker
            // starting up may already hold this lease before publishing its PID.
            using (var lease = _store.TryAcquireWorkerLease()) { if (lease != null) return; }
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(25)) throw new TimeoutException("Worker stop was requested, but its process could not be verified as exited.");
            await Task.Delay(100);
        }
    }

    public void PauseSchedule(string workflowId) => _store.PauseSchedule(workflowId);
    public void DeleteSchedule(string workflowId) => _store.DeleteSchedule(workflowId);
    public void DeleteScheduleById(string scheduleId) => _store.DeleteScheduleById(scheduleId);
    public WorkflowSchedule? GetScheduleById(string scheduleId) => _store.GetScheduleById(scheduleId);
    public FileStream? TryAcquireRunLease() => _store.TryAcquireRunLease();
}
