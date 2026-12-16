using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>What the worker reads about its running job on each beat: stop it, pause it, and how long a pause may last.</summary>
public readonly record struct BackgroundJobControl(bool Cancel, bool PauseRequested, TimeSpan PauseLimit);

/// <summary>One atomic metadata transaction covers each queue/schedule mutation. File leases work across processes and sessions.</summary>
public sealed class BackgroundJobStore
{
    private sealed class ScheduleRecord
    {
        public WorkflowSchedule Schedule { get; set; } = new();
        public string RequestId { get; set; } = "";
        public string BrowserProfile { get; set; } = "default";
    }
    private sealed class State
    {
        public int Version { get; set; } = 1;
        public List<BackgroundJob> Jobs { get; set; } = new();
        public List<ScheduleRecord> Schedules { get; set; } = new();
        public BackgroundWorkerStatus Worker { get; set; } = new();
        /// <summary>How long a paused run may wait before it is stopped and its browser closed (0.20.5). 0 in older files: the default.</summary>
        public int PauseLimitMinutes { get; set; }
    }
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true, MaxDepth = 48,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private const long MaximumBytes = 64 * 1024 * 1024;
    public string RootDirectory { get; }
    private string StatePath => Path.Combine(RootDirectory, "queue.json");
    public BackgroundJobStore(string? rootDirectory = null) => RootDirectory = Path.GetFullPath(rootDirectory ?? Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "BackgroundRuns"));

    private void EnsureDirectory()
    {
        if (!Directory.Exists(RootDirectory)) WireGuardTunnelService.SecureDirectory(RootDirectory, includeCurrentUser: true);
    }
    private FileStream AcquireLock()
    {
        EnsureDirectory();
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(Path.Combine(RootDirectory, "queue.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(8)) { Thread.Sleep(30); }
        }
    }
    private State ReadState()
    {
        if (!File.Exists(StatePath)) return new();
        using var stream = File.OpenRead(StatePath);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("The background queue is too large.");
        var state = JsonSerializer.Deserialize<State>(stream, Json) ?? throw new InvalidDataException("The background queue is empty.");
        ValidateState(state);
        foreach (var job in state.Jobs)
            if (!string.Equals(Path.GetFullPath(job.ArtifactsDirectory), Path.Combine(RootDirectory, "Artifacts", job.Id), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Background artifacts must remain inside this queue's directory.");
        return state;
    }
    private static void ValidateState(State state)
    {
        if (state.Version != 1 || state.Jobs == null || state.Schedules == null || state.Worker == null || state.Jobs.Count > 50000 || state.Schedules.Count > 1000
            || state.PauseLimitMinutes is < 0 or > MaximumPauseLimitMinutes)
            throw new InvalidDataException("The background queue format is invalid.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in state.Jobs)
        {
            if (job == null || !IsId(job.Id) || !ids.Add(job.Id) || !IsId(job.RequestId) || !Guid.TryParse(job.WorkflowId, out _) || !Enum.IsDefined(job.Status)
                || job.Message == null || job.Message.Length > 1000 || job.WorkflowName == null || job.WorkflowName.Length > 200
                || !SafeAlias(job.BrowserProfile) || job.ArtifactsDirectory == null || job.StepIndex < -1 || job.StepTotal < 0 || job.AttemptCount < 0
                || job.MaxAttempts is < 0 or > ScheduledRunRetry.MaximumRetries + 1
                || !double.IsFinite(job.TargetRuntimeSeconds) || job.TargetRuntimeSeconds is < 0 or > 43200 || job.ErrorTimeoutMinutes is < 1 or > 120
                || job.ScheduleId != null && !IsId(job.ScheduleId) || job.ScheduledRunId != null && !IsId(job.ScheduledRunId)
                || job.ForceRequestId != null && (!ForceRunApi.IsRequestId(job.ForceRequestId) || job.ScheduleId != null || !IsId(job.ForceScheduleId))
                || job.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused && (job.StartedAt == null || job.CompletedAt != null)
                || job.Status == BackgroundJobStatus.Paused && job.PausedAt == null
                || job.Status is BackgroundJobStatus.Succeeded or BackgroundJobStatus.Failed or BackgroundJobStatus.Cancelled or BackgroundJobStatus.Interrupted && job.CompletedAt == null)
                throw new InvalidDataException("A saved background job is invalid.");
        }
        ids.Clear();
        foreach (var entry in state.Schedules)
        {
            if (entry == null || !IsId(entry.RequestId) || !SafeAlias(entry.BrowserProfile)) throw new InvalidDataException("A background schedule is invalid.");
            ScheduleStore.Validate(entry.Schedule);
            if (!ids.Add(entry.Schedule.Id)) throw new InvalidDataException("Two background schedules share an ID.");
        }
    }
    private static bool IsId(string? value) => value?.Length == 32 && Guid.TryParseExact(value, "N", out _);
    private static bool SafeAlias(string? value) => value is { Length: >= 1 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static void RequireId(string id) { if (!IsId(id)) throw new InvalidDataException("Invalid background identifier."); }
    /// <summary>Finished jobs kept for the Background runs list. Older ones are dropped; their artifacts are already cleared.</summary>
    public const int FinishedJobsKept = 200;
    internal static readonly TimeSpan HeartbeatWriteInterval = TimeSpan.FromSeconds(4);
    private static bool IsFinished(BackgroundJob job) => job.Status is not (BackgroundJobStatus.Pending or BackgroundJobStatus.Running or BackgroundJobStatus.Paused);
    /// <summary>Started and not finished: running, or paused at a step boundary (a paused run still holds the browser and the worker).</summary>
    private static bool IsActive(BackgroundJob job) => job.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused;
    private static bool IsUnfinished(BackgroundJob job) => job.Status == BackgroundJobStatus.Pending || IsActive(job);

    /// <param name="collectRequests">Also delete protected request files nothing can run any more. Call only from mutations that can release one.</param>
    private void SaveState(State state, bool collectRequests = false)
    {
        // The queue is rewritten on every heartbeat, so it must stay small however long the worker runs.
        if (state.Jobs.Count(IsFinished) > FinishedJobsKept)
        {
            var keep = state.Jobs.Where(IsFinished).OrderByDescending(j => j.CompletedAt).Take(FinishedJobsKept).ToHashSet();
            state.Jobs.RemoveAll(job => IsFinished(job) && !keep.Contains(job));
        }
        ValidateState(state);
        WriteAtomic(StatePath, JsonSerializer.SerializeToUtf8Bytes(state, Json));
        if (collectRequests) CollectRequests(state);
    }

    /// <summary>
    /// Each request file holds a whole encrypted workflow, recorded passwords included. Only pending or running
    /// jobs and saved schedules can still need one; every other file is deleted. Runs under the queue lock,
    /// which every writer of request files also holds. A file that cannot be deleted now is retried next time.
    /// </summary>
    private void CollectRequests(State state)
    {
        var directory = Path.Combine(RootDirectory, "Requests");
        if (!Directory.Exists(directory)) return;
        var needed = state.Jobs.Where(j => !IsFinished(j)).Select(j => j.RequestId)
            .Concat(state.Schedules.Select(s => s.RequestId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(directory, "*.bin").ToArray())
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!IsId(id) || needed.Contains(id)) continue;
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
    private static void WriteAtomic(string path, byte[] bytes)
    {
        if (bytes.LongLength > MaximumBytes) throw new InvalidDataException("Background storage exceeds its size limit.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(true); }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static byte[] Entropy(string id) => Encoding.UTF8.GetBytes("Saturn64.BackgroundRequest.v1." + id);
    private string RequestPath(string id) { RequireId(id); return Path.Combine(RootDirectory, "Requests", id + ".bin"); }
    private string SaveRequest(BackgroundExecutionRequest request)
    {
        ValidateRequest(request);
        var id = Guid.NewGuid().ToString("N");
        var payload = JsonSerializer.SerializeToNode(request, Json)!.AsObject();
        var source = request.Workflow.FilePath;
        if (source == null && !TestIsolation.Active)
        {
            source = new WorkflowStore().LoadAll().FirstOrDefault(w => w.Id == request.Workflow.Id)?.FilePath;
            if (source == null) { new WorkflowStore().Save(request.Workflow); source = request.Workflow.FilePath; }
        }
        if (source != null)
        {
            var saved = WorkflowStore.ReadFile(source);
            if (request.RestartDigest != null) RunCheckpoints.ValidateSource(saved, request);
            if(request.CredentialScope == null && WorkflowKeys.IsEncrypted(source)) payload["OneRunWorkflowKey"] = WorkflowKeys.Get(source);
            payload["ExecutionHeadless"] = request.Workflow.Headless;
            payload["ExecutionMode"] = request.Workflow.ExecutionMode;
            payload.Remove("Workflow"); payload["WorkflowSource"] = source; payload["WorkflowId"] = saved.Id;
            if (!request.Options.UseRecipeDefault || WorkflowDatabase.RecipeCatalogFor(source) == null)
            if (!saved.Steps.Select(s => s.Id).SequenceEqual(request.Workflow.Steps.Select(s => s.Id)))
                payload["SelectedStepIds"] = JsonSerializer.SerializeToNode(request.Workflow.Steps.Select(s => s.Id).ToArray());
        }
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        try { WriteAtomic(RequestPath(id), ProtectedData.Protect(plaintext, Entropy(id), DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        return id;
    }
    public BackgroundExecutionRequest ReadRequest(string requestId)
    {
        var path = RequestPath(requestId);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("The protected background request is too large.");
        var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
        byte[] plaintext;
        try { plaintext = ProtectedData.Unprotect(bytes, Entropy(requestId), DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { throw new InvalidDataException("This background request cannot be decrypted by the current Windows account."); }
        try
        {
            var request = JsonSerializer.Deserialize<BackgroundExecutionRequest>(plaintext, Json) ?? throw new InvalidDataException("The background request is empty.");
            using var document = JsonDocument.Parse(plaintext);
            using var keyScope = WorkflowKeys.Unattended(request.CredentialScope);
            if (document.RootElement.TryGetProperty("WorkflowSource", out var source))
            {
                var sourcePath=source.GetString()!;
                request.Workflow = request.CredentialScope == null && document.RootElement.TryGetProperty("OneRunWorkflowKey",out var oneRunKey)
                    ? WorkflowDatabase.Unlock(sourcePath,oneRunKey.GetString()!,false) : WorkflowStore.ReadFile(sourcePath);
                if (request.Workflow.Id != document.RootElement.GetProperty("WorkflowId").GetString()) throw new InvalidDataException("The workflow source was replaced by a different workflow.");
                if (document.RootElement.TryGetProperty("SelectedStepIds", out var ids))
                {
                    request.Options.UseRecipeDefault = false;
                    var selected = ids.EnumerateArray().Select(x => x.GetString()!).ToArray();
                    var byId = request.Workflow.Steps.ToDictionary(s => s.Id);
                    if (selected.Any(id => !byId.ContainsKey(id))) throw new InvalidDataException("A selected step was removed from the workflow source. Queue the run again.");
                    request.Workflow.Steps = new(selected.Select(id => byId[id]));
                }
            }
            if (!document.RootElement.TryGetProperty("WorkflowSource", out _) && !TestIsolation.Active)
            {
                // Retire old embedded queue snapshots without using them as a fallback.
                var headlessMode = request.Workflow.Headless; var executionMode = request.Workflow.ExecutionMode;
                request.Workflow = new WorkflowStore().LoadAll().SingleOrDefault(w => w.Id == request.Workflow.Id)
                    ?? throw new InvalidDataException("The queued workflow file is unavailable. Open its original file and schedule it again.");
                var migrated = JsonSerializer.SerializeToNode(request, Json)!.AsObject();
                migrated.Remove("Workflow"); migrated["WorkflowSource"] = request.Workflow.FilePath; migrated["WorkflowId"] = request.Workflow.Id;
                migrated["ExecutionHeadless"] = headlessMode; migrated["ExecutionMode"] = executionMode;
                var updated = JsonSerializer.SerializeToUtf8Bytes(migrated, Json);
                try { WriteAtomic(path, ProtectedData.Protect(updated, Entropy(requestId), DataProtectionScope.CurrentUser)); }
                finally { CryptographicOperations.ZeroMemory(updated); }
                request.Workflow.Headless = headlessMode; request.Workflow.ExecutionMode = executionMode;
            }
            if (document.RootElement.TryGetProperty("ExecutionHeadless", out var headless)) request.Workflow.Headless = headless.GetBoolean();
            if (document.RootElement.TryGetProperty("ExecutionMode", out var mode)) request.Workflow.ExecutionMode = mode.GetString()!;
            if (request.RestartDigest != null) RunCheckpoints.ValidateSource(request.Workflow, request);
            ValidateRequest(request); return request;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
    private static void ValidateRequest(BackgroundExecutionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        WorkflowStore.Validate(request.Workflow);
        if (request.Options == null || request.Options.RepeatCount is < 1 or > 100 || !double.IsFinite(request.Options.Speed) || request.Options.Speed is < .1 or > 10
            || !double.IsFinite(request.Options.TargetRuntimeSeconds) || request.Options.TargetRuntimeSeconds is < 0 or > 43200
            || request.Options.Variables == null || request.Options.Variables.Count > 1000 || request.Options.Variables.Any(kv => kv.Key.Length > 200 || kv.Value == null || kv.Value.Length > 100000)
            || request.UserAgent == null || request.UserAgent.Length > 4096 || request.UserAgent.Any(c => c is '\r' or '\n'))
            throw new InvalidDataException("Invalid background run options.");
        if (request.VpnProfileId != null) VpnProfileStore.ValidateId(request.VpnProfileId);
    }
    private BackgroundJob CreateJob(BackgroundExecutionRequest request, string requestId, DateTimeOffset now) => new()
    {
        RequestId = requestId, WorkflowId = request.Workflow.Id, WorkflowName = request.Workflow.Name,
        BrowserProfile = request.Workflow.BrowserProfile, CreatedAt = now, ProfileSession = request.ProfileSession
    };
    private void AddJob(State state, BackgroundJob job)
    {
        if (state.Jobs.Count >= 50000) throw new InvalidDataException("The background history has reached 50,000 runs. Archive the BackgroundRuns folder before creating another queue.");
        job.ArtifactsDirectory = Path.Combine(RootDirectory, "Artifacts", job.Id);
        state.Jobs.Add(job);
    }
    // Completing the original slot as Interrupted automatically pauses its
    // schedule for review. Only that exact slot may receive one continuation.
    private static bool InterruptedSlot(ScheduleRecord? record, BackgroundJob original) =>
        record != null && original.RestartEligible && original.Status == BackgroundJobStatus.Interrupted && !original.CancelRequested &&
        original.RestartOfJobId == null && record.Schedule.NeedsReview && !record.Schedule.Enabled &&
        record.Schedule.PauseReason == original.Message && record.Schedule.Revision == original.ScheduleRevision &&
        record.Schedule.WorkflowId == original.WorkflowId && record.RequestId == original.RequestId &&
        record.Schedule.Slots.Any(s => s.Id == original.ScheduledRunId && s.Status == ScheduledRunStatus.Interrupted);

    internal BackgroundJob EnqueueRestart(BackgroundExecutionRequest request, BackgroundJob original, DateTimeOffset now)
    {
        using var lease = AcquireLock();
        var state = ReadState();
        var schedule = state.Schedules.SingleOrDefault(s => s.Schedule.Id == original.ScheduleId);
        if (!InterruptedSlot(schedule,original) || state.Worker.StopRequested ||
            state.Jobs.Any(j => j.RestartOfJobId == original.Id))
            throw new InvalidDataException("The interrupted job is no longer eligible for a restart.");
        var job = CreateJob(request, SaveRequest(request), now);
        job.RestartOfJobId = original.Id;
        job.ScheduleId = original.ScheduleId;
        job.ScheduleRevision = original.ScheduleRevision;
        job.ErrorTimeoutMinutes = original.ErrorTimeoutMinutes;
        job.MaxAttempts = 1;
        AddJob(state,job);
        SaveState(state);
        return job;
    }

    public BackgroundJob Enqueue(BackgroundExecutionRequest request, DateTimeOffset? now = null)
    {
        using var lease = AcquireLock(); var state = ReadState();
        var id = SaveRequest(request); var job = CreateJob(request, id, now ?? DateTimeOffset.UtcNow);
        AddJob(state, job); SaveState(state); return job;
    }
    /// <summary>
    /// Queues a force run from the jobs website: one run of a schedule's workflow with that schedule's saved request,
    /// browser profile and retry count. It claims no planned run (the day's plan is untouched) and, queued, it starts
    /// before any scheduled run that is waiting (a queued job is always run before a new scheduled claim). Idempotent:
    /// asking again for the same request returns the job already queued or running for it.
    /// </summary>
    /// <exception cref="InvalidDataException">The schedule is unknown, switched off, or its saved request cannot be read.</exception>
    public BackgroundJob EnqueueForce(string scheduleId, string forceRequestId, DateTimeOffset now)
    {
        if (!ForceRunApi.IsRequestId(forceRequestId)) throw new InvalidDataException("Invalid force run request.");
        using var lease = AcquireLock(); var state = ReadState();
        if (state.Jobs.FirstOrDefault(j => j.ForceRequestId == forceRequestId && IsUnfinished(j)) is { } existing) return existing;
        var entry = state.Schedules.FirstOrDefault(s => string.Equals(s.Schedule.Id, scheduleId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("The schedule is no longer in the Server Worker.");
        if (!entry.Schedule.Enabled) throw new InvalidDataException("The schedule is turned off" + (string.IsNullOrEmpty(entry.Schedule.PauseReason) ? "." : ": " + entry.Schedule.PauseReason));
        ReadRequest(entry.RequestId);   // readable by this Windows account and valid, or the run is refused now rather than failing later
        var job = new BackgroundJob
        {
            RequestId = entry.RequestId, WorkflowId = entry.Schedule.WorkflowId, WorkflowName = entry.Schedule.WorkflowName,
            BrowserProfile = entry.BrowserProfile, CreatedAt = now, ForceRequestId = forceRequestId, ForceScheduleId = entry.Schedule.Id,
            // Exactly as if the schedule fired now: its retries, error deadline and, with variable delay on, a runtime drawn
            // from its range for a run due now (pacing, speed, VPN and identity come from the schedule's saved request).
            MaxAttempts = ScheduledRunRetry.AttemptsOf(entry.Schedule), ErrorTimeoutMinutes = entry.Schedule.ErrorTimeoutMinutes,
            TargetRuntimeSeconds = ScheduleRuntime.TargetSeconds(entry.Schedule, now), ScheduleRevision = entry.Schedule.Revision,
            Message = "Force run from the jobs website; waiting for the background worker.",
            Note = "Force run requested from the jobs website (" + forceRequestId + "). It does not use or move any planned run."
        };
        AddJob(state, job); SaveState(state); return job;
    }
    public BackgroundJob? GetJob(string jobId) { using var lease = AcquireLock(); return ReadState().Jobs.FirstOrDefault(j => j.Id == jobId); }
    public IReadOnlyList<BackgroundJob> GetJobs() { using var lease = AcquireLock(); return ReadState().Jobs.OrderByDescending(j => j.CreatedAt).ToArray(); }
    public BackgroundWorkerStatus GetStatus() { using var lease = AcquireLock(); return ReadState().Worker; }
    /// <summary>Every saved schedule from one read of the queue.</summary>
    public IReadOnlyList<WorkflowSchedule> GetSchedules() { using var lease = AcquireLock(); return ReadState().Schedules.Select(s => s.Schedule).ToArray(); }
    /// <summary>A workflow's first schedule (a workflow may have several since 0.21; see <see cref="GetScheduleById"/>).</summary>
    public WorkflowSchedule? GetSchedule(string workflowId)
    {
        using var lease = AcquireLock(); return ReadState().Schedules.FirstOrDefault(s => s.Schedule.WorkflowId == workflowId)?.Schedule;
    }
    /// <summary>One schedule by its own ID.</summary>
    public WorkflowSchedule? GetScheduleById(string scheduleId)
    {
        using var lease = AcquireLock(); return ReadState().Schedules.FirstOrDefault(s => string.Equals(s.Schedule.Id, scheduleId, StringComparison.OrdinalIgnoreCase))?.Schedule;
    }
    /// <param name="now">The clock for reconciling today's plan (tests); the current time otherwise.</param>
    /// <param name="scheduler">The planner (tests give one with a fixed time zone and seed).</param>
    public void SaveSchedule(BackgroundExecutionRequest request, WorkflowSchedule settings, DateTimeOffset? now = null, RandomDailyScheduler? scheduler = null, string? expectedControlVersion = null)
    {
        request.CredentialScope = settings.Id;
        using var keyScope = WorkflowKeys.Unattended(settings.Id);
        ValidateRequest(request); ScheduleStore.Validate(settings);
        if (settings.WorkflowId != request.Workflow.Id || request.ProfileSession) throw new InvalidDataException("The schedule must refer to this workflow, not a profile session.");
        using var lease = AcquireLock(); var state = ReadState();
        // Matched by the schedule's own ID: a workflow may have several schedules (0.21).
        var entry = state.Schedules.FirstOrDefault(s => string.Equals(s.Schedule.Id, settings.Id, StringComparison.OrdinalIgnoreCase));
        if (expectedControlVersion != null && expectedControlVersion != (entry == null ? "missing" : RemoteScheduler.Version(entry.Schedule)))
            throw new InvalidDataException("The schedule changed. Refresh its settings before saving.");
        if (entry != null && entry.Schedule.WorkflowId != settings.WorkflowId) throw new InvalidDataException("A saved schedule cannot move to another workflow; create a new one.");
        var existed = entry != null;
        if (entry == null)
        {
            // Only settings are adopted; a caller cannot inject already-claimed slots into a new schedule.
            entry = new ScheduleRecord { Schedule = new() { Id = settings.Id, WorkflowId = settings.WorkflowId } }; state.Schedules.Add(entry);
        }
        var schedule = entry.Schedule;
        var previousKey = existed ? SchedulePlanKey.Of(schedule) : null;
        var wasEnabled = schedule.Enabled;
        schedule.WorkflowName = request.Workflow.Name; schedule.Enabled = settings.Enabled;
        schedule.RunsPerDay = settings.RunsPerDay; schedule.StartTime = settings.StartTime; schedule.EndTime = settings.EndTime;
        schedule.Recurrence = settings.Recurrence; schedule.Weekdays = settings.Weekdays.ToList(); schedule.SpecificDate = settings.SpecificDate; schedule.MinimumGapMinutes = settings.MinimumGapMinutes;
        schedule.ReserveMinutes = settings.ReserveMinutes;
        schedule.Retries = settings.Retries;
        schedule.AddVariableDelay = settings.AddVariableDelay;
        schedule.MinimumRuntimeMinutes = settings.MinimumRuntimeMinutes;
        schedule.MaximumRuntimeMinutes = settings.MaximumRuntimeMinutes;
        schedule.RuntimeGapMinutes = settings.RuntimeGapMinutes;
        schedule.ErrorTimeoutMinutes = settings.ErrorTimeoutMinutes;
        schedule.IncludePreviousRecipeVersions = settings.IncludePreviousRecipeVersions;
        schedule.EndDate = settings.EndDate;
        schedule.RunSkippedTimesAfterClockChange = settings.RunSkippedTimesAfterClockChange;
        schedule.RandomDays = settings.RandomDays; schedule.RandomDaysSeed = settings.RandomDaysSeed;
        // AI Recovery Mode travels with the schedule (the worker reads it here); a copy, so the caller cannot change it later.
        schedule.AiRecovery = settings.AiRecovery == null ? null : System.Text.Json.JsonSerializer.Deserialize<AiRecoverySettings>(System.Text.Json.JsonSerializer.Serialize(settings.AiRecovery));
        schedule.Days = settings.Days.Select(rule => new ScheduleDayRule { Day = rule.Day, Mode = rule.Mode, RunsMin = rule.RunsMin, RunsMax = rule.RunsMax, StartTime = rule.StartTime, EndTime = rule.EndTime, FixedTimes = rule.FixedTimes.ToList() }).ToList();
        schedule.Mode = settings.Mode; schedule.FixedTimes = settings.FixedTimes.ToList(); schedule.Unattended = true;
        var clock = now ?? DateTimeOffset.UtcNow;
        // Paused for review (0.20.6): saving the schedule switched on (an edit, or Turn On) is the review and clears it. A
        // save that keeps it off with the same reason (a re-save of a paused copy, for example after a repair) keeps it.
        var reviewKept = !settings.Enabled && schedule.NeedsReview && settings.PauseReason == schedule.PauseReason;
        schedule.PauseReason = settings.Enabled ? null : settings.PauseReason;
        schedule.NeedsReview = reviewKept;
        // 0.20.6: one atomic, versioned edit. This queue's plan is the one that counts, and the caller's run times are never
        // taken for a schedule this queue already holds: whatever copy the editor or the list had (out of date, or drawn
        // under the earlier counting rule), the plan is made here, under the queue lock, from the saved settings and this
        // queue's own record of today's runs. A change to what decides the run times, or switching the schedule on or
        // off, is a new revision: every pending run of the previous revision is discarded and today is planned again
        // (RandomDailyScheduler.Reconcile). Saving unchanged settings changes nothing.
        var planChanged = !existed || previousKey != SchedulePlanKey.Of(schedule) || wasEnabled != settings.Enabled;
        if (planChanged) { schedule.Revision = Math.Max(schedule.Revision, settings.Revision) + 1; schedule.RevisedAt = clock; }
        if (!existed && settings.PlanDate != null && settings.Slots.Count > 0)
        {
            // A schedule new to this queue (just created, or one the studio held until now): its first plan and history are
            // taken, validated, so a run the studio already did today is not repeated; this queue owns them from now on.
            schedule.PlanDate = settings.PlanDate; schedule.PlanStartsAt = settings.PlanStartsAt; schedule.PlanEndsAt = settings.PlanEndsAt;
            schedule.PlanTimeZoneId = settings.PlanTimeZoneId; schedule.PlanStartTime = settings.PlanStartTime; schedule.PlanEndTime = settings.PlanEndTime;
            schedule.PlanRuns = settings.PlanRuns;
            schedule.Slots = settings.Slots.Select(s => new ScheduledRun { Id = s.Id, DueAt = s.DueAt, Status = s.Status == ScheduledRunStatus.Running ? ScheduledRunStatus.Interrupted : s.Status,
                StartedAt = s.StartedAt, CompletedAt = s.Status == ScheduledRunStatus.Running ? (s.StartedAt > clock ? s.StartedAt : clock) : s.CompletedAt, Message = s.Status == ScheduledRunStatus.Running ? "Not run by the Server Worker." : s.Message, Revision = schedule.Revision }).ToList();
            schedule.History = settings.History;
        }
        if (settings.Enabled && (existed && planChanged || schedule.Slots.Any(slot => slot.Status == ScheduledRunStatus.Pending && slot.Revision != schedule.Revision)))
        {
            scheduler ??= new RandomDailyScheduler();
            scheduler.Reconcile(schedule, clock, date => ScheduleConflicts.Reserved(
                state.Schedules.Where(other => !ReferenceEquals(other, entry)).Select(other => other.Schedule), date, scheduler.TimeZone));
        }
        // Disabling an existing encrypted schedule must not require its decryption key.
        if(request.Workflow.IsLocked)
        {
            if(settings.Enabled || !existed) throw new WorkflowLockedException(request.Workflow.FilePath ?? "workflow");
        }
        else { entry.RequestId = SaveRequest(request); entry.BrowserProfile = request.Workflow.BrowserProfile; }
        // A job queued under an earlier revision never starts (0.20.6); a run already in progress is not cut off by an edit
        // (it finishes, retries included, and its outcome is recorded), but turning the schedule off stops it.
        foreach (var job in state.Jobs.Where(j => j.ScheduleId == schedule.Id && IsUnfinished(j)).ToArray())
        {
            if (!settings.Enabled) job.CancelRequested = true;
            if (job.Status == BackgroundJobStatus.Pending && (!settings.Enabled || job.ScheduleRevision != schedule.Revision))
                Invalidate(state, job, clock, settings.Enabled ? $"Replaced by revision {schedule.Revision} of the schedule before it started." : "Schedule paused before this run started.");
        }
        // A force run of this schedule is stopped too when the schedule is switched off (an edit alone leaves it alone).
        if (!settings.Enabled) StopForceRuns(state, schedule.Id, clock, "The schedule was turned off before this force run started.");
        ScheduleStore.Validate(schedule);
        SaveState(state, collectRequests: true);
    }

    /// <summary>
    /// Ends a queued scheduled job that never started (its schedule changed, was switched off or removed). Its run slot is
    /// cancelled without pausing the schedule: nothing ran, so there is nothing to review.
    /// </summary>
    private static void Invalidate(State state, BackgroundJob job, DateTimeOffset now, string message)
    {
        job.Status = BackgroundJobStatus.Cancelled; job.CompletedAt = job.CreatedAt > now ? job.CreatedAt : now; job.PausedAt = null; job.PauseRequested = false;
        job.Message = message.Length > 1000 ? message[..1000] : message;
        var slot = state.Schedules.FirstOrDefault(s => s.Schedule.Id == job.ScheduleId)?.Schedule.Slots.FirstOrDefault(s => s.Id == job.ScheduledRunId);
        if (slot?.Status != ScheduledRunStatus.Running) return;
        slot.Status = ScheduledRunStatus.Cancelled; slot.CompletedAt = slot.StartedAt > now ? slot.StartedAt : now; slot.Message = job.Message;
    }
    /// <summary>A queued force run of this schedule is cancelled; one in progress is asked to stop, like a scheduled run.</summary>
    private static void StopForceRuns(State state, string scheduleId, DateTimeOffset now, string message)
    {
        foreach (var job in state.Jobs.Where(j => j.ForceRequestId != null && string.Equals(j.ForceScheduleId, scheduleId, StringComparison.OrdinalIgnoreCase) && IsUnfinished(j)))
        {
            job.CancelRequested = true;
            if (job.Status == BackgroundJobStatus.Pending) Finish(state, job, BackgroundJobStatus.Cancelled, now, message);
        }
    }
    public void Cancel(string jobId)
    {
        RequireId(jobId); using var lease = AcquireLock(); var state = ReadState();
        var job = state.Jobs.FirstOrDefault(j => j.Id == jobId) ?? throw new InvalidDataException("The background run was not found.");
        if (!IsUnfinished(job)) return;
        job.CancelRequested = true;
        if (job.Status == BackgroundJobStatus.Pending) Finish(state, job, BackgroundJobStatus.Cancelled, DateTimeOffset.UtcNow, "Cancelled before execution.");
        else job.Message = job.Status == BackgroundJobStatus.Paused ? "Cancellation requested; the paused run is ending and its browser is closing." : "Cancellation requested; the browser is closing.";
        SaveState(state, collectRequests: true);
    }
    /// <summary>Switches off every schedule of a workflow.</summary>
    public void PauseSchedule(string workflowId)
    {
        using var lease = AcquireLock(); var state = ReadState();
        var entries = state.Schedules.Where(s => s.Schedule.WorkflowId == workflowId).ToArray();
        if (entries.Length == 0) return;
        foreach (var entry in entries)
        {
            entry.Schedule.Enabled = false; entry.Schedule.PauseReason = "Paused from the studio.";
            foreach (var job in state.Jobs.Where(j => j.ScheduleId == entry.Schedule.Id && IsUnfinished(j)))
            {
                job.CancelRequested = true;
                if (job.Status == BackgroundJobStatus.Pending) Finish(state, job, BackgroundJobStatus.Cancelled, DateTimeOffset.UtcNow, "Schedule paused before execution.");
            }
            StopForceRuns(state, entry.Schedule.Id, DateTimeOffset.UtcNow, "The schedule was paused before this force run started.");
        }
        SaveState(state, collectRequests: true);
    }
    /// <summary>Removes every schedule of a workflow (the workflow was deleted). Runs in progress are asked to stop; queued ones are cancelled.</summary>
    public void DeleteSchedule(string workflowId) => RemoveSchedules(s => s.WorkflowId == workflowId);
    /// <summary>Removes one schedule by its own ID; the workflow's other schedules stay.</summary>
    public void DeleteScheduleById(string scheduleId) => RemoveSchedules(s => string.Equals(s.Id, scheduleId, StringComparison.OrdinalIgnoreCase));
    public void DeleteScheduleControlled(string id, string expected) => RemoveSchedules(s => s.Id == id, expected);
    private void RemoveSchedules(Func<WorkflowSchedule, bool> which, string? expected = null)
    {
        using var lease = AcquireLock(); var state = ReadState();
        var entries = state.Schedules.Where(s => which(s.Schedule)).ToArray();
        if (expected != null && expected != (entries.Length == 0 ? "missing" : RemoteScheduler.Version(entries.Single().Schedule)))
            throw new InvalidDataException("The schedule changed. Refresh before deleting.");
        if (entries.Length == 0) return;
        foreach (var entry in entries)
        {
            foreach (var job in state.Jobs.Where(j => j.ScheduleId == entry.Schedule.Id && IsUnfinished(j)))
            {
                job.CancelRequested = true;
                if (job.Status == BackgroundJobStatus.Pending) Finish(state, job, BackgroundJobStatus.Cancelled, DateTimeOffset.UtcNow, "Schedule deleted before execution.");
            }
            StopForceRuns(state, entry.Schedule.Id, DateTimeOffset.UtcNow, "The schedule was deleted before this force run started.");
            state.Schedules.Remove(entry);
        }
        SaveState(state, collectRequests: true);
    }
    public void RequestStop()
    {
        using var lease = AcquireLock(); var state = ReadState(); state.Worker.StopRequested = true;
        foreach (var job in state.Jobs.Where(IsActive)) job.CancelRequested = true;
        state.Worker.Message = "Worker stop requested. Active browser work will be cancelled."; SaveState(state);
    }
    public void PrepareStart()
    {
        using var lease = AcquireLock(); var state = ReadState(); state.Worker.StopRequested = false; SaveState(state);
    }
    public void BeginWorker(int processId, DateTimeOffset now)
    {
        using var lease = AcquireLock(); var state = ReadState();
        // Only the process holding worker.lock may call this. A saved Stop
        // request must survive a crash before the runner acknowledges it.
        foreach (var job in state.Jobs.Where(j => IsActive(j) && j.CancelRequested))
            Finish(state,job,BackgroundJobStatus.Cancelled,now,"Cancelled before worker restart.");
        // A run asked to pause counts as paused here (review 0.20.5): it may have reached its pause while saving the Paused
        // state failed, so it is ended the same way and never continued from a checkpoint.
        foreach (var job in state.Jobs.Where(j => j.Status == BackgroundJobStatus.Running && j.PauseRequested))
            Finish(state, job, BackgroundJobStatus.Interrupted, now, PausedRestartMessage(job));
        foreach (var job in state.Jobs.Where(j => j.Status == BackgroundJobStatus.Running))
        {
            job.RestartEligible = job.ScheduledRunId != null && job.RestartOfJobId == null && !state.Worker.StopRequested;
            Finish(state, job, BackgroundJobStatus.Interrupted, now, "Worker stopped before the outcome was confirmed. Review before submitting another run.");
        }
        // A run paused at a step boundary when the worker stopped is never continued or run again automatically: its page,
        // sign-in and values lived only in the closed browser (BackgroundWorkerHost also removes its restart checkpoint).
        foreach (var job in state.Jobs.Where(j => j.Status == BackgroundJobStatus.Paused))
            Finish(state, job, BackgroundJobStatus.Interrupted, now, PausedRestartMessage(job));
        foreach (var job in state.Jobs.Where(j => j.Status == BackgroundJobStatus.Pending && j.ScheduleId != null))
            Finish(state, job, BackgroundJobStatus.Cancelled, now, "Worker was unavailable before this scheduled run started.");
        foreach (var entry in state.Schedules) new RandomDailyScheduler().RecoverOnStartup(entry.Schedule, now);
        state.Worker = new() { ProcessId = processId, ProcessStartedAt = processId == Environment.ProcessId ? System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime() : null, StartedAt = now, HeartbeatAt = now, Stopped = false,
            StopRequested = state.Worker.StopRequested, Message = "Background worker ready." };
        SaveState(state, collectRequests: true);
    }
    /// <summary>Each schedule plans its day around the time the other workflows have reserved, so their runs do not coincide.</summary>
    private static bool PlanAll(State state, DateTimeOffset now, RandomDailyScheduler scheduler)
    {
        var changed = false;
        foreach (var entry in state.Schedules)
            changed |= scheduler.EnsurePlan(entry.Schedule, now, date => ScheduleConflicts.Reserved(
                state.Schedules.Where(other => !ReferenceEquals(other, entry)).Select(other => other.Schedule), date, scheduler.TimeZone));
        return changed;
    }

    /// <summary>
    /// Plans each schedule's day without claiming anything (0.20.6): the worker calls this while it cannot start runs (no
    /// usable background browser yet), so the Schedules window still shows the worker's real next run times.
    /// </summary>
    public void PlanOnly(DateTimeOffset now, RandomDailyScheduler? scheduler = null)
    {
        using var lease = AcquireLock(); var state = ReadState();
        var changed = PlanAll(state, now, scheduler ?? new RandomDailyScheduler());
        foreach (var entry in state.Schedules.Where(entry => entry.Schedule.Enabled)) changed |= RandomDailyScheduler.MissLateFixed(entry.Schedule, now);
        if (changed) SaveState(state);
    }

    /// <summary>
    /// 0.21: the Studio is running one of its own scheduled runs (it holds the run lease), so nothing here can start: runs
    /// that come due meanwhile wait for it and start straight after it instead of being missed for being late.
    /// </summary>
    public void HoldBehindStudioRun(DateTimeOffset now)
    {
        using var lease = AcquireLock(); var state = ReadState();
        var changed = false;
        foreach (var entry in state.Schedules) changed |= RandomDailyScheduler.HoldBehindRun(entry.Schedule, now, "A scheduled run in the Studio");
        if (changed) SaveState(state);
    }

    public BackgroundJob? ClaimNext(DateTimeOffset now, RandomDailyScheduler? scheduler = null)
    {
        using var lease = AcquireLock(); var state = ReadState();
        if (state.Worker.StopRequested || state.Jobs.Any(IsActive)) return null;
        scheduler ??= new RandomDailyScheduler();
        var changed = PlanAll(state, now, scheduler);
        // One run at a time. With nothing queued, claim only the due run that has waited longest; the others
        // stay planned and are claimed in due order as the worker becomes free.
        if (!state.Jobs.Any(j => j.Status == BackgroundJobStatus.Pending && !j.CancelRequested))
        {
            var waiting = state.Schedules.Where(entry => entry.Schedule.Enabled)
                .Select(entry => (entry, due: entry.Schedule.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending && slot.DueAt <= now).Select(slot => (DateTimeOffset?)slot.DueAt).Min()))
                .Where(item => item.due != null).OrderBy(item => item.due).Select(item => item.entry).ToArray();
            foreach (var entry in waiting)
            {
                var before = entry.Schedule.Slots.Count(slot => slot.Status == ScheduledRunStatus.Pending);
                var claim = scheduler.ClaimDue(entry.Schedule, now);
                // ClaimDue can also mark late fixed-time runs as missed.
                changed |= claim != null || entry.Schedule.Slots.Count(slot => slot.Status == ScheduledRunStatus.Pending) != before;
                if (claim == null) continue;
                AddJob(state, new BackgroundJob
                {
                    RequestId = entry.RequestId, WorkflowId = entry.Schedule.WorkflowId, WorkflowName = entry.Schedule.WorkflowName,
                    BrowserProfile = entry.BrowserProfile, CreatedAt = now, ScheduleId = entry.Schedule.Id, ScheduledRunId = claim.Id,
                    MaxAttempts = ScheduledRunRetry.AttemptsOf(entry.Schedule), TargetRuntimeSeconds = ScheduleRuntime.TargetSeconds(entry.Schedule, claim.DueAt), ErrorTimeoutMinutes = entry.Schedule.ErrorTimeoutMinutes, Note = claim.Message, ScheduleRevision = entry.Schedule.Revision
                });
                break;
            }
        }
        // A queued scheduled claim must not execute outside its persisted daily window, nor after its schedule changed.
        foreach (var stale in state.Jobs.Where(j => j.Status == BackgroundJobStatus.Pending && j.ScheduleId != null).ToArray())
        {
            var entry = state.Schedules.FirstOrDefault(s => s.Schedule.Id == stale.ScheduleId);
            var heldRun = entry?.Schedule.Slots.FirstOrDefault(slot => slot.Id == stale.ScheduledRunId) is { HeldBehindRun: true, Status: ScheduledRunStatus.Running };
            var restarting = stale.RestartOfJobId != null && state.Jobs.Any(old =>
                old.Id == stale.RestartOfJobId && old.ScheduleId == stale.ScheduleId &&
                old.WorkflowId == stale.WorkflowId && InterruptedSlot(entry,old));
            if (entry == null || (!entry.Schedule.Enabled && !restarting) || entry.Schedule.PlanEndsAt <= now && !heldRun)
            { Finish(state, stale, BackgroundJobStatus.Cancelled, now, "Scheduled window ended before execution."); changed = true; }
            else if (stale.ScheduleRevision != entry.Schedule.Revision
                || (stale.RestartOfJobId == null
                    ? entry.Schedule.Slots.FirstOrDefault(slot => slot.Id == stale.ScheduledRunId)?.Status != ScheduledRunStatus.Running
                    : !restarting))
            { Invalidate(state, stale, now, $"Replaced by revision {entry.Schedule.Revision} of the schedule before it started."); changed = true; }
        }
        var next = state.Jobs.Where(j => j.Status == BackgroundJobStatus.Pending && !j.CancelRequested).OrderBy(j => j.CreatedAt).FirstOrDefault();
        if (next != null)
        {
            next.Status = BackgroundJobStatus.Running; next.StartedAt = now; next.Message = next.ProfileSession ? "Opening profile sign-in session." : "Starting background browser.";
            state.Worker.ActiveJobId = next.Id; changed = true;
        }
        if (changed) SaveState(state, collectRequests: true);
        return next;
    }
    public bool Heartbeat(string? activeJobId, DateTimeOffset now) => Heartbeat(activeJobId, now, out _);
    /// <summary>An idle beat that shows why nothing is claimed (0.20.6: waiting for the private background browser).</summary>
    public bool Heartbeat(string? activeJobId, DateTimeOffset now, string? idleMessage) => Heartbeat(activeJobId, now, out _, idleMessage);

    /// <summary>The worker's beat while a job runs: also returns the job's pause request and the longest pause allowed.</summary>
    public bool Heartbeat(string? activeJobId, DateTimeOffset now, out BackgroundJobControl control) => Heartbeat(activeJobId, now, out control, null);

    private bool Heartbeat(string? activeJobId, DateTimeOffset now, out BackgroundJobControl control, string? idleMessage)
    {
        // The worker beats every 0.5–0.75 s, idle or busy, so a sleep is seen (and placed) as soon as the PC wakes. Seen
        // only when a run was already due (0.20.3), the first sleep after the worker started, or any sleep while nothing
        // was due, went unnoticed and its runs started hours late on waking instead of being missed.
        RandomDailyScheduler.ObserveSleep(now);
        using var lease = AcquireLock(); var state = ReadState();
        var previousBeat = state.Worker.HeartbeatAt; var previousJob = state.Worker.ActiveJobId; var previousMessage = state.Worker.Message;
        state.Worker.HeartbeatAt = now; state.Worker.ActiveJobId = activeJobId;
        var active = activeJobId == null ? null : state.Jobs.FirstOrDefault(j => j.Id == activeJobId);
        if (!state.Worker.StopRequested) state.Worker.Message = activeJobId == null ? idleMessage ?? "Worker ready · waiting for queued or scheduled work." : active?.Status == BackgroundJobStatus.Paused ? "Background run paused." : "Background browser running.";
        // 0.20.6: the worker acknowledges the plan revision it now works from (shown as the sync status in Schedules), and,
        // while it cannot start runs, notes on each due run why it waits.
        var noted = false;
        foreach (var entry in state.Schedules)
        {
            if (entry.Schedule.WorkerRevision != entry.Schedule.Revision) { entry.Schedule.WorkerRevision = entry.Schedule.Revision; noted = true; }
            if (activeJobId == null && idleMessage != null) noted |= RandomDailyScheduler.NoteWaiting(entry.Schedule, now, idleMessage);
            // 0.21: a run that comes due while this job is still going waits for it and starts straight after it.
            if (active != null && IsActive(active)) noted |= RandomDailyScheduler.HoldBehindRun(entry.Schedule, now, $"'{active.WorkflowName}'");
        }
        var cancel = state.Worker.StopRequested || active?.CancelRequested == true;
        control = new BackgroundJobControl(cancel, active != null && active.PauseRequested && IsActive(active), PauseLimit(state));
        // Cancellation is read on every call (every 750 ms); the queue file is rewritten only when something changed or the
        // heartbeat is 4 s old (the worker counts as running for 12 s). 0.13 rewrote the whole queue, finished jobs included,
        // more than once a second around the clock.
        if (noted || previousBeat is not { } beat || now - beat >= HeartbeatWriteInterval || now < beat || previousJob != activeJobId || previousMessage != state.Worker.Message) SaveState(state);
        return cancel;
    }
    public void BeginAttempt(string jobId, int attempt)
    {
        if (attempt < 1) throw new ArgumentOutOfRangeException(nameof(attempt));
        using var lease = AcquireLock(); var state = ReadState();
        var job = state.Jobs.Single(j => j.Id == jobId);
        if (!IsActive(job) || job.CancelRequested || state.Worker.StopRequested)
            throw new OperationCanceledException("The job was stopped before its next attempt.");
        job.Status = BackgroundJobStatus.Running; job.PausedAt = null;
        job.AttemptCount = attempt; job.StepIndex = -1; job.StepTotal = 0;
        job.Message = $"Starting attempt {attempt}" + (job.ScheduleId != null ? $"/{ScheduledRunRetry.Normalize(job.MaxAttempts)}." : ".");
        SaveState(state);
    }
    public void Progress(string jobId, RunProgress progress)
    {
        using var lease = AcquireLock(); var state = ReadState(); var job = state.Jobs.FirstOrDefault(j => j.Id == jobId);
        if (job == null || !IsActive(job)) return;
        job.Status = BackgroundJobStatus.Running; job.PausedAt = null;   // a step started, so the run is not paused
        job.StepIndex = progress.Index; job.StepTotal = progress.Total;
        job.Message = $"Attempt {Math.Max(1, job.AttemptCount)} · run {progress.Iteration} · step {progress.Index + 1} of {progress.Total}."; SaveState(state);
    }
    public void Complete(string jobId, BackgroundJobStatus status, DateTimeOffset now, string message)
    {
        if (status is BackgroundJobStatus.Pending or BackgroundJobStatus.Running) throw new ArgumentException("Completion must have a terminal status.");
        using var lease = AcquireLock(); var state = ReadState(); var job = state.Jobs.FirstOrDefault(j => j.Id == jobId);
        if (job == null || !IsActive(job)) return;
        Finish(state, job, status, now, message); state.Worker.ActiveJobId = null; SaveState(state, collectRequests: true);
    }
    private static void Finish(State state, BackgroundJob job, BackgroundJobStatus status, DateTimeOffset now, string message)
    {
        job.Status = status; job.CompletedAt = job.StartedAt > now ? job.StartedAt : now; job.PausedAt = null; job.PauseRequested = false;
        job.Message = message.Length > 1000 ? message[..1000] : message;
        if (job.ScheduleId == null) return;
        var entry = state.Schedules.FirstOrDefault(s => s.Schedule.Id == job.ScheduleId);
        var slot = entry?.Schedule.Slots.FirstOrDefault(s => s.Id == job.ScheduledRunId);
        if (entry == null || slot?.Status != ScheduledRunStatus.Running) return;
        var mapped = status switch
        {
            BackgroundJobStatus.Succeeded => ScheduledRunStatus.Succeeded,
            BackgroundJobStatus.Interrupted => ScheduledRunStatus.Interrupted,
            BackgroundJobStatus.Cancelled => ScheduledRunStatus.Cancelled,
            _ => ScheduledRunStatus.Failed
        };
        new RandomDailyScheduler().Complete(entry.Schedule, slot.Id, mapped, now, job.Message);
    }
    // ------------------------------------------------------------------ pause and resume (0.20.5)
    public const int DefaultPauseLimitMinutes = 30, MaximumPauseLimitMinutes = 24 * 60;
    private static TimeSpan PauseLimit(State state) => TimeSpan.FromMinutes(state.PauseLimitMinutes > 0 ? state.PauseLimitMinutes : DefaultPauseLimitMinutes);
    /// <summary>The longest a run may stay paused before it is stopped and its browser closed.</summary>
    public TimeSpan GetPauseLimit() { using var lease = AcquireLock(); return PauseLimit(ReadState()); }
    public void SetPauseLimit(TimeSpan limit, int? expectedMinutes = null)
    {
        var minutes = (int)Math.Round(limit.TotalMinutes);
        if (minutes is < 1 or > MaximumPauseLimitMinutes) throw new InvalidDataException($"The longest pause must be between 1 minute and {MaximumPauseLimitMinutes / 60} hours.");
        using var lease = AcquireLock(); var state = ReadState();
        if (expectedMinutes != null && PauseLimit(state).TotalMinutes != expectedMinutes) throw new InvalidDataException("Pause limit changed; refresh before editing.");
        state.PauseLimitMinutes = minutes; SaveState(state);
    }

    /// <summary>
    /// Asks a running job to pause before its next step (the step in progress finishes first). Saved like a cancellation
    /// request; the worker reads it within a second. False when the job is not running (finished, or not started yet).
    /// </summary>
    public bool PauseJob(string jobId)
    {
        RequireId(jobId); using var lease = AcquireLock(); var state = ReadState();
        var job = state.Jobs.FirstOrDefault(j => j.Id == jobId) ?? throw new InvalidDataException("The background run was not found.");
        if (!IsActive(job) || job.CancelRequested) return false;
        if (job.PauseRequested) return true;
        job.PauseRequested = true;
        if (job.Status == BackgroundJobStatus.Running) job.Message = "Pause requested; the current step finishes first.";
        SaveState(state); return true;
    }

    /// <summary>Continues a paused job from the step it paused before, or withdraws a pause that has not taken effect yet.</summary>
    public bool ResumeJob(string jobId)
    {
        RequireId(jobId); using var lease = AcquireLock(); var state = ReadState();
        var job = state.Jobs.FirstOrDefault(j => j.Id == jobId) ?? throw new InvalidDataException("The background run was not found.");
        if (!IsActive(job) || job.CancelRequested) return false;
        if (!job.PauseRequested && job.Status != BackgroundJobStatus.Paused) return true;
        job.PauseRequested = false;
        job.Message = job.Status == BackgroundJobStatus.Paused ? "Resume requested; the run continues with its next step." : "Pause withdrawn.";
        SaveState(state); return true;
    }

    /// <summary>The worker reports that the run has paused at a step boundary (true) or continued (false).</summary>
    public void MarkPaused(string jobId, bool paused, DateTimeOffset now, TimeSpan limit)
    {
        using var lease = AcquireLock(); var state = ReadState();
        var job = state.Jobs.FirstOrDefault(j => j.Id == jobId);
        if (job == null || !IsActive(job)) return;
        job.Status = paused ? BackgroundJobStatus.Paused : BackgroundJobStatus.Running;
        job.PausedAt = paused ? now : null;
        var done = job.StepTotal > 0 && job.StepIndex >= 0 ? $" after step {job.StepIndex + 1} of {job.StepTotal}" : " before its first step";
        job.Message = paused
            ? $"Paused{done}. The browser keeps its page. If not resumed, the run stops at {(now + limit).ToLocalTime():HH:mm} and its browser closes."
            : job.CancelRequested ? "Cancellation requested; the browser is closing." : "Resumed; continuing with its next step.";
        SaveState(state);
    }

    internal static string PausedRestartMessage(BackgroundJob job) =>
        "The worker stopped while this run was paused" + (job.StepTotal > 0 && job.StepIndex >= 0 ? $" (after step {job.StepIndex + 1} of {job.StepTotal})" : "")
        + ". It was not continued or run again: the paused browser page is gone. Review what it did before running it again.";

    public void EndWorker(string message)
    {
        using var lease = AcquireLock(); var state = ReadState(); state.Worker.Stopped = true;
        state.Worker.ActiveJobId = null; state.Worker.HeartbeatAt = DateTimeOffset.UtcNow;
        state.Worker.Message = message.Length > 1000 ? message[..1000] : message; SaveState(state);
    }
    /// <summary>
    /// Held for as long as one scheduled or queued workflow run is executing, by whichever process runs it
    /// (the worker, or the studio for a schedule that runs in its window). Null when another run holds it.
    /// Windows releases it automatically if the holder exits or crashes.
    /// </summary>
    public FileStream? TryAcquireRunLease()
    {
        EnsureDirectory();
        try { return new FileStream(Path.Combine(RootDirectory, "run.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
    public FileStream? TryAcquireWorkerLease()
    {
        EnsureDirectory();
        try { return new FileStream(Path.Combine(RootDirectory, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
}
