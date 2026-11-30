using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

// =====================================================================================================================
// Force run: the jobs website's "Force run" button leaves one request on the server. The process that sends the
// schedule (the Server Worker while it runs, otherwise the studio) claims it, runs that schedule's workflow once in the
// Server Worker (holding it as "Awaiting" while another run is going), reports the run live under the request's job ID
// and finally tells the server how it ended. Same endpoint, key, routing rule and pending-report queue as Run reports.
// =====================================================================================================================

public enum ForceCallOutcome { Ok, NotOpen, NotFound, AlreadyCompleted, Unauthorized, TooManyAttempts, BadRequest, Retry, NoRoute, Off }

/// <summary>The parts of the server's request object AutoWeaver uses.</summary>
public sealed record ForceRequest(string Id, string RunJobId, string Status, string? ScheduleId, string? Workflow, DateTimeOffset? RequestedAt);

public sealed record ForceCallResult(ForceCallOutcome Outcome, int HttpStatus = 0, ForceRequest? Request = null, string? Error = null,
    string? Message = null, TimeSpan? RetryAfter = null, bool Repeat = false);

/// <summary>The force_* actions of api.php. JSON bodies, the Run reports key, and never throws for a server or network problem.</summary>
public static class ForceRunApi
{
    private static readonly Regex RequestIdPattern = new("^fr_[0-9a-f]{16}$", RegexOptions.CultureInvariant);
    public static bool IsRequestId(string? value) => value != null && RequestIdPattern.IsMatch(value);
    public const int MaxMessage = 2000;

    public static string Worker(string source) => source + " " + (typeof(ForceRunApi).Assembly.GetName().Version?.ToString(3) ?? "");

    public static Task<ForceCallResult> ClaimAsync(string worker, CancellationToken token) =>
        CallAsync("force_claim", new Dictionary<string, object?> { ["worker"] = worker }, token);

    public static Task<ForceCallResult> HoldAsync(string id, string? reason, string? waitingFor, CancellationToken token) =>
        CallAsync("force_hold", new Dictionary<string, object?> { ["id"] = id, ["reason"] = reason, ["waiting_for"] = waitingFor }, token);

    public static Task<ForceCallResult> CompleteAsync(string id, string status, string? jobId, string? message, CancellationToken token)
    {
        var body = new Dictionary<string, object?> { ["id"] = id, ["status"] = status };
        if (jobId != null) body["job_id"] = jobId;
        if (!string.IsNullOrEmpty(message)) body["message"] = message.Length > MaxMessage ? message[..(MaxMessage - 1)] + "…" : message;
        return CallAsync("force_complete", body, token);
    }

    /// <summary>
    /// One plain sentence for the jobs website (it shows force_complete's message to the user): the first line and
    /// first sentence of an internal message, without exception type names, network error codes, a step-kind prefix
    /// or a retry-count prefix. Null when nothing readable is left.
    /// </summary>
    public static string? Plain(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var text = message.Replace("\r", "").Split('\n')[0].Trim();
        text = Regex.Replace(text, @"^Failed after \d+ attempts?(?: \([^)]*\))?\.\s*", "");
        text = Regex.Replace(text, @"^Step \d+ \(\w+\) failed:\s*", "");
        text = Regex.Replace(text, @"\s*\(\w*Exception\)", "");
        text = Regex.Replace(text, @"\s*\(?\bnet::ERR_[A-Z_]+\b\)?", "");
        text = Regex.Replace(text, @"\s+at [\w.<>`]+\(.*$", "");   // a stack frame that slipped onto the first line
        var end = Regex.Match(text, @"[.!?](?=\s+[A-Z])");
        if (end.Success) text = text[..(end.Index + 1)];
        text = text.Trim();
        if (text.Length > 300) text = text[..299].TrimEnd() + "…";
        return text.Length == 0 ? null : text;
    }

    private static async Task<ForceCallResult> CallAsync(string action, Dictionary<string, object?> body, CancellationToken token)
    {
        if (JobReporting.Suppressed) return new(ForceCallOutcome.Off);
        JobReportSettings settings; string key;
        try
        {
            settings = JobReporting.Load();
            if (!settings.Enabled) return new(ForceCallOutcome.Off);
            key = JobReporting.Key(settings);
            if (key.Length == 0) return new(ForceCallOutcome.Off);
            JobReporting.ValidateEndpoint(settings.Endpoint);
        }
        catch (Exception) { return new(ForceCallOutcome.Off, Message: "The Run reports settings could not be read."); }
        using var http = ReportRoute.CreateControlClient(settings, TimeSpan.FromSeconds(20), out var noRoute);
        if (http == null) { ServerCallLog.Write(action, body.GetValueOrDefault("id") as string, null, "not sent: no route"); return new(ForceCallOutcome.NoRoute, Message: noRoute); }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint + "?action=" + action)
            { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var status = (int)response.StatusCode;
            await response.Content.LoadIntoBufferAsync(1024 * 1024, token);
            var text = await response.Content.ReadAsStringAsync(token);
            JsonElement root = default; var parsed = false;
            try { root = JsonDocument.Parse(text).RootElement.Clone(); parsed = root.ValueKind == JsonValueKind.Object; } catch (JsonException) { }
            var error = parsed ? Text(root, "error") : null;
            var message = parsed ? Text(root, "message") : null;
            var claimedId = action == "force_claim" && parsed && root.TryGetProperty("request", out var claimed) && claimed.ValueKind == JsonValueKind.Object ? Text(claimed, "id") : null;
            ServerCallLog.Write(action, claimedId ?? body.GetValueOrDefault("id") as string, status, error
                ?? (action == "force_hold" ? body.GetValueOrDefault("reason") as string : action == "force_complete" ? body.GetValueOrDefault("status") as string : null));
            TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
            switch (status)
            {
                case 401: return new(ForceCallOutcome.Unauthorized, status, Error: error, Message: message);
                case 429: return new(ForceCallOutcome.TooManyAttempts, status, Error: error, Message: message, RetryAfter: retryAfter is { } wait && wait > TimeSpan.Zero ? wait : TimeSpan.FromMinutes(10));
                case 409: return new(error == "already_completed" ? ForceCallOutcome.AlreadyCompleted : ForceCallOutcome.NotOpen, status, Error: error, Message: message);
                case 404: return new(ForceCallOutcome.NotFound, status, Error: error, Message: message);
                case 400: return new(ForceCallOutcome.BadRequest, status, Error: error, Message: message);
            }
            if (status is >= 200 and < 300 && parsed && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                ForceRequest? found = null;
                if (root.TryGetProperty("request", out var item) && item.ValueKind == JsonValueKind.Object)
                {
                    found = Parse(item);
                    if (found == null) return new(ForceCallOutcome.BadRequest, status, Message: "The server sent a force run request AutoWeaver cannot read.");
                }
                return new(ForceCallOutcome.Ok, status, found, Repeat: root.TryGetProperty("repeat", out var repeat) && repeat.ValueKind == JsonValueKind.True);
            }
            // 5xx, 503 busy, an old server or an unreadable answer: every call is idempotent, so it is simply retried.
            return new(ForceCallOutcome.Retry, status, Error: error, Message: message ?? $"The jobs server answered HTTP {status}.", RetryAfter: retryAfter);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        { ServerCallLog.Write(action, body.GetValueOrDefault("id") as string, null, "not reached: " + ex.GetType().Name); return new(ForceCallOutcome.Retry, Message: "The jobs server could not be reached."); }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static ForceRequest? Parse(JsonElement item)
    {
        var id = Text(item, "id");
        var runJobId = Text(item, "run_job_id") ?? id;
        if (!IsRequestId(id) || !IsRequestId(runJobId)) return null;   // both also name local files: only the documented form is accepted
        DateTimeOffset? requested = DateTimeOffset.TryParse(Text(item, "requested_at"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
        var schedule = Text(item, "schedule_id");
        var workflow = Text(item, "workflow");
        return new(id!, runJobId!, Text(item, "status") ?? "claimed", string.IsNullOrWhiteSpace(schedule) ? null : schedule.Trim(),
            string.IsNullOrWhiteSpace(workflow) ? null : workflow, requested);
    }
}

public enum ForceRunPhase { Claimed, Held, Running, Completing }

/// <summary>The one force run this computer is handling, until force_complete is acknowledged. Saved encrypted.</summary>
public sealed class ForceRunRecord
{
    public string Id { get; set; } = "";
    public string RunJobId { get; set; } = "";
    /// <summary>The schedule (from the request, then the one it resolved to).</summary>
    public string? ScheduleId { get; set; }
    /// <summary>The workflow name the website sent.</summary>
    public string? Workflow { get; set; }
    /// <summary>The workflow it resolved to.</summary>
    public string? WorkflowName { get; set; }
    public ForceRunPhase Phase { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
    public string ClaimedBy { get; set; } = "";
    public DateTimeOffset? RequestedAt { get; set; }
    /// <summary>The Server Worker job that runs it, once queued.</summary>
    public string? LocalJobId { get; set; }
    public DateTimeOffset? HeldSince { get; set; }
    public DateTimeOffset? LastHoldSent { get; set; }
    public string? HoldReason { get; set; }
    public string? WaitingFor { get; set; }
    public int Attempt { get; set; }
    /// <summary>Every job ID reported so far: run_job_id, then run_job_id-2, -3 …</summary>
    public List<string> ReportIds { get; set; } = new();
    public string? CurrentReportId { get; set; }
    public DateTimeOffset? CurrentReportStarted { get; set; }
    public bool CurrentReportFinished { get; set; }
    public string? EndStatus { get; set; }
    public string? EndMessage { get; set; }
    public string? EndJobId { get; set; }
    /// <summary>Back-off for hold and complete calls after a network or server error.</summary>
    public DateTimeOffset? NextTryAt { get; set; }
    public int Failures { get; set; }
}

/// <summary>What the Run reports page shows: the last request, its state and the last poll. Not secret; plain JSON.</summary>
public sealed class ForceRunStatus
{
    public DateTimeOffset? LastPollAt { get; set; }
    public string? LastPollBy { get; set; }
    public string? LastPollNote { get; set; }
    public string? RequestId { get; set; }
    public string? Workflow { get; set; }
    /// <summary>Waiting, Awaiting, Running, Done, Failed, Cancelled, Not run, Expired.</summary>
    public string? State { get; set; }
    public string? Detail { get; set; }
    public DateTimeOffset? StateAt { get; set; }
    public DateTimeOffset? KeyRejectedAt { get; set; }
    public string? KeyRejectedFor { get; set; }
    public DateTimeOffset? PollAfter { get; set; }
}

/// <summary>
/// The active force request (DPAPI-encrypted, next to the pending reports in the JobReports folder) and the status the
/// page shows. Shared by the studio and the Server Worker: whichever is polling reads and advances the same record, so a
/// request the studio claimed is run and completed by the worker. Cross-process file locks keep each change atomic.
/// </summary>
public static class ForceRunStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoWeaver.ForceRun.v1");
    private static readonly JsonSerializerOptions Json = new() { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private static string Root => JobReporting.Root;
    // Not *.pending: the report uploader sends every .pending file in this folder.
    private static string RecordPath => Path.Combine(Root, "force-run.state");
    private static string StatusPath => Path.Combine(Root, "force-runs.json");

    private static FileStream Lock(string name)
    {
        Directory.CreateDirectory(Root);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try { return new FileStream(Path.Combine(Root, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) when (timer.Elapsed < TimeSpan.FromSeconds(5)) { Thread.Sleep(25); }
        }
    }
    private static void Write(string path, byte[] bytes)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temp, bytes); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    /// <summary>Held by the process that polls and advances force runs; null while the other process holds it.</summary>
    public static IDisposable? TryPollLease()
    {
        try { Directory.CreateDirectory(Root); return new FileStream(Path.Combine(Root, "force-poll.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) { return null; }
    }

    public static ForceRunRecord? Load() { using var _ = Lock("force-run.lock"); return Read(); }
    private static ForceRunRecord? Read()
    {
        if (!File.Exists(RecordPath)) return null;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(RecordPath), Entropy, DataProtectionScope.CurrentUser);
            var record = JsonSerializer.Deserialize<ForceRunRecord>(plain, Json);
            return record != null && ForceRunApi.IsRequestId(record.Id) && ForceRunApi.IsRequestId(record.RunJobId) ? record : null;
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException) { return null; }
    }
    public static void Save(ForceRunRecord? record) { using var _ = Lock("force-run.lock"); Store(record); }
    private static void Store(ForceRunRecord? record)
    {
        if (record == null) { if (File.Exists(RecordPath)) File.Delete(RecordPath); return; }
        Write(RecordPath, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(record, Json), Entropy, DataProtectionScope.CurrentUser));
    }
    /// <summary>
    /// The coordinator's save. The worker's run writes the attempt and report IDs into the same record (BeginReport)
    /// while the coordinator may hold an older copy, so those fields are taken from whichever is newer, and a run that
    /// has started is never set back to waiting. <paramref name="record"/> is updated to what was saved.
    /// </summary>
    public static void SaveMerged(ForceRunRecord record) => Update(current =>
    {
        if (current != null && current.Id == record.Id)
        {
            if (current.ReportIds.Count > record.ReportIds.Count)
            {
                record.ReportIds = current.ReportIds; record.Attempt = current.Attempt; record.CurrentReportId = current.CurrentReportId;
                record.CurrentReportStarted = current.CurrentReportStarted; record.CurrentReportFinished = current.CurrentReportFinished;
            }
            else if (current.CurrentReportId == record.CurrentReportId) record.CurrentReportFinished |= current.CurrentReportFinished;
            if (current.Phase == ForceRunPhase.Running && record.Phase is ForceRunPhase.Claimed or ForceRunPhase.Held) record.Phase = ForceRunPhase.Running;
        }
        return record;
    });
    /// <summary>Read, change and save in one step. The change returns the record to keep (null removes it).</summary>
    public static ForceRunRecord? Update(Func<ForceRunRecord?, ForceRunRecord?> change)
    {
        using var _ = Lock("force-run.lock");
        var next = change(Read());
        Store(next);
        return next;
    }

    public static ForceRunStatus LoadStatus()
    {
        try { return File.Exists(StatusPath) ? JsonSerializer.Deserialize<ForceRunStatus>(File.ReadAllBytes(StatusPath)) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    public static void UpdateStatus(Action<ForceRunStatus> change)
    {
        try
        {
            using var _ = Lock("force-status.lock");
            var status = LoadStatus(); change(status);
            Write(StatusPath, JsonSerializer.SerializeToUtf8Bytes(status));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only the page's status line; the next change writes it */ }
    }

    /// <summary>
    /// The worker starts reporting one attempt (or repetition) of a force run: the job ID it reports under is the
    /// request's run_job_id the first time, then run_job_id-2, -3 … Saved before the start report is queued, so a
    /// restart knows which attempt was running.
    /// </summary>
    public static string BeginReport(string requestId, int attempt, DateTimeOffset started)
    {
        string? id = null;
        try
        {
            Update(record =>
            {
                if (record == null || record.Id != requestId) return record;
                id = record.ReportIds.Count == 0 ? record.RunJobId : record.RunJobId + "-" + (record.ReportIds.Count + 1);
                record.ReportIds.Add(id); record.Attempt = attempt; record.CurrentReportId = id; record.CurrentReportStarted = started; record.CurrentReportFinished = false;
                if (record.Phase is ForceRunPhase.Claimed or ForceRunPhase.Held) record.Phase = ForceRunPhase.Running;
                return record;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { }
        // Without a readable record (it should not happen) the IDs still follow the contract.
        return id ?? (attempt <= 1 ? requestId : requestId + "-" + attempt);
    }
    /// <summary>The finish report of that attempt is queued.</summary>
    public static void ReportFinished(string requestId, string reportId)
    {
        try { Update(record => { if (record?.Id == requestId && record.CurrentReportId == reportId) record.CurrentReportFinished = true; return record; }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { }
    }

    /// <summary>Changes with every save of the key (so editing it lifts the 10-minute pause after a 401).</summary>
    internal static string KeyFingerprint(JobReportSettings settings) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(settings.ProtectedKey + "|" + settings.Endpoint)))[..16];
}

/// <summary>Why a force run has to wait. <see cref="QueueBehind"/>: it may already be queued in the Server Worker,
/// which runs it straight after the run in progress (a Server Worker job); otherwise it is only held.</summary>
public sealed record ForceBusy(string Reason, string WaitingFor, bool QueueBehind);

/// <summary>What the coordinator needs from the process it runs in (the Server Worker or the studio).</summary>
public interface IForceRunHost
{
    /// <summary>"server worker" or "studio" (sent as claimed_by).</summary>
    string Source { get; }
    /// <summary>True in the Server Worker: it runs the queued force job itself.</summary>
    bool Executes { get; }
    IReadOnlyList<WorkflowSchedule> Schedules();
    ForceBusy? Busy(DateTimeOffset now, string? ownJobId);
    /// <summary>Why this schedule's workflow cannot be force-run here, or null.</summary>
    string? CannotRun(WorkflowSchedule schedule);
    BackgroundJob Enqueue(ForceRunRecord record, WorkflowSchedule schedule, DateTimeOffset now);
    BackgroundJob? Job(string jobId);
    void Cancel(string jobId);
    /// <summary>No Server Worker process is alive, so a job its queue shows as running is not running any more.</summary>
    bool ExecutorGone { get; }
    void StartExecutor();
    /// <summary>After force_complete: send the schedule again so the page's Scheduled runs panel is fresh.</summary>
    Task AfterCompleteAsync();
    void Log(string message);
}

/// <summary>
/// Polls (force_claim every 30 s, and at once on start-up), resolves, holds, queues and completes the force run, one at a
/// time. Call <see cref="TickAsync"/> every few seconds; the timing lives here. Every step is saved before the next
/// call, so a restart continues where it stopped (see the phases). Network and server errors back off 10 s, 30 s,
/// 1 min, then every minute; a 401 pauses everything for 10 minutes or until the key is saved again.
/// </summary>
public sealed class ForceRunCoordinator(IForceRunHost host)
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30), HoldRepeat = TimeSpan.FromMinutes(5),
        KeyPause = TimeSpan.FromMinutes(10), DueSoonWindow = TimeSpan.FromMinutes(2);
    public const string KeyRejectedText = "API key rejected: update it in Run reports.";
    private DateTimeOffset _nextPoll = DateTimeOffset.MinValue, _nextExecutorStart = DateTimeOffset.MinValue;
    private int _pollFailures;
    private bool _holdResumed;

    public static TimeSpan Backoff(int failures) => failures switch { <= 1 => TimeSpan.FromSeconds(10), 2 => TimeSpan.FromSeconds(30), _ => TimeSpan.FromMinutes(1) };

    public async Task TickAsync(DateTimeOffset now, CancellationToken token = default)
    {
        if (JobReporting.Suppressed) return;
        using var lease = ForceRunStore.TryPollLease();
        if (lease == null) return;   // the other process is handling it at this moment
        JobReportSettings settings;
        try { settings = JobReporting.Load(); } catch (Exception) { return; }
        if (!settings.Enabled) return;
        if (KeyPaused(settings, now)) return;
        var record = ForceRunStore.Load();
        if (record == null)
        {
            record = await PollAsync(now, token);
            if (record == null) return;
        }
        if (record.NextTryAt is { } wait && now < wait) return;
        await AdvanceAsync(record, now, token);
    }

    private static bool KeyPaused(JobReportSettings settings, DateTimeOffset now)
    {
        var status = ForceRunStore.LoadStatus();
        return status.KeyRejectedAt is { } at && now - at < KeyPause && now >= at && status.KeyRejectedFor == ForceRunStore.KeyFingerprint(settings);
    }

    private async Task<ForceRunRecord?> PollAsync(DateTimeOffset now, CancellationToken token)
    {
        if (now < _nextPoll) return null;
        if (ForceRunStore.LoadStatus().PollAfter is { } after && now < after) return null;
        _nextPoll = now + PollInterval;
        var result = await ForceRunApi.ClaimAsync(ForceRunApi.Worker(host.Source), token);
        if (result.Outcome == ForceCallOutcome.Off) return null;
        var request = result.Outcome == ForceCallOutcome.Ok ? result.Request : null;
        ForceRunStore.UpdateStatus(s =>
        {
            s.LastPollAt = now; s.LastPollBy = host.Source;
            if (result.Outcome == ForceCallOutcome.Ok) s.PollAfter = null;
            s.LastPollNote = result.Outcome == ForceCallOutcome.Ok ? (request == null ? "No request waiting." : "Claimed " + request.Id + ".") : result.Message ?? result.Outcome.ToString();
        });
        if (Common(result, now, null)) { if (result.Outcome is ForceCallOutcome.Retry) _nextPoll = now + Backoff(++_pollFailures); return null; }
        _pollFailures = 0;
        if (result.Outcome != ForceCallOutcome.Ok || request == null) return null;
        var record = new ForceRunRecord
        {
            Id = request.Id, RunJobId = request.RunJobId, ScheduleId = request.ScheduleId, Workflow = request.Workflow, RequestedAt = request.RequestedAt,
            Phase = ForceRunPhase.Claimed, ClaimedAt = now, ClaimedBy = host.Source
        };
        ForceRunStore.SaveMerged(record);
        SetState(record, "Waiting", "Claimed by the " + host.Source + ".", now);
        host.Log($"Force run requested from the jobs website ({request.Workflow ?? "workflow not named"}, {request.Id}).");
        return record;
    }

    /// <summary>The answers every call treats alike. True when the call did not succeed and the caller should stop here.</summary>
    private static bool Common(ForceCallResult result, DateTimeOffset now, ForceRunRecord? record)
    {
        switch (result.Outcome)
        {
            case ForceCallOutcome.Unauthorized:
                try
                {
                    var settings = JobReporting.Load();
                    ForceRunStore.UpdateStatus(s => { s.KeyRejectedAt = now; s.KeyRejectedFor = ForceRunStore.KeyFingerprint(settings); s.LastPollAt = now; s.LastPollNote = KeyRejectedText; });
                }
                catch (Exception) { }
                return true;
            case ForceCallOutcome.TooManyAttempts:
                var wait = result.RetryAfter ?? TimeSpan.FromMinutes(10);
                ForceRunStore.UpdateStatus(s => { s.PollAfter = now + wait; s.LastPollAt = now; s.LastPollNote = $"The jobs server refused calls for a while (too many attempts); trying again at {(now + wait).ToLocalTime():HH:mm}."; });
                if (record != null) { record.NextTryAt = now + wait; ForceRunStore.SaveMerged(record); }
                return true;
            case ForceCallOutcome.Retry or ForceCallOutcome.NoRoute:
                if (record != null)
                {
                    record.Failures++;
                    record.NextTryAt = now + (result.Outcome == ForceCallOutcome.NoRoute ? PollInterval : Backoff(record.Failures));
                    ForceRunStore.SaveMerged(record);
                }
                ForceRunStore.UpdateStatus(s => { s.LastPollNote = result.Message; });
                return true;
            case ForceCallOutcome.Off:
                return true;
        }
        return false;
    }

    private async Task AdvanceAsync(ForceRunRecord record, DateTimeOffset now, CancellationToken token)
    {
        switch (record.Phase)
        {
            case ForceRunPhase.Completing: await SendCompleteAsync(record, now, token); return;
            case ForceRunPhase.Running: await AdvanceRunningAsync(record, now, token); return;
            default: await AdvanceWaitingAsync(record, now, token); return;
        }
    }

    /// <summary>Claimed or held: resolve the workflow, then queue it when nothing is in the way, or hold it.</summary>
    private async Task AdvanceWaitingAsync(ForceRunRecord record, DateTimeOffset now, CancellationToken token)
    {
        var job = record.LocalJobId == null ? null : host.Job(record.LocalJobId);
        if (record.LocalJobId != null)
        {
            if (job == null) { await EndAsync(record, "rejected", "The queued run is no longer in the Server Worker queue.", now, token); return; }
            if (job.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused)
            {
                record.Phase = ForceRunPhase.Running; ForceRunStore.SaveMerged(record);
                SetState(record, "Running", null, now);
                return;
            }
            if (job.Status != BackgroundJobStatus.Pending) { await EndFromJobAsync(record, job, now, token); return; }
        }
        var schedules = host.Schedules();
        var schedule = Resolve(record, schedules);
        if (schedule == null) { await EndAsync(record, "rejected", "Unknown workflow: no AutoWeaver schedule has this name or ID.", now, token); return; }
        if (job == null && (!schedule.Enabled ? "The schedule is turned off." : host.CannotRun(schedule)) is { } refused)
        { await EndAsync(record, "rejected", refused, now, token); return; }
        record.ScheduleId = schedule.Id; record.WorkflowName = schedule.WorkflowName;
        var busy = host.Busy(now, record.LocalJobId);
        if (job == null && (busy == null || busy.QueueBehind))
        {
            try
            {
                job = host.Enqueue(record, schedule, now);
                record.LocalJobId = job.Id; ForceRunStore.SaveMerged(record);
                host.Log($"Force run of '{schedule.WorkflowName}' queued in the Server Worker" + (busy == null ? "." : $"; it starts when {busy.WaitingFor} ends."));
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
            { await EndAsync(record, "rejected", ex.Message, now, token); return; }
        }
        if (busy != null)
        {
            // After a restart a hold is repeated at once (the server may be close to expiring it), then every 5 minutes.
            var resume = !_holdResumed && record.Phase == ForceRunPhase.Held;
            if (resume || record.LastHoldSent is not { } sent || now - sent >= HoldRepeat || now < sent || record.HoldReason != busy.Reason || record.WaitingFor != busy.WaitingFor)
                await HoldAsync(record, busy, job, now, token);
            _holdResumed = true;
            return;
        }
        _holdResumed = true;
        ForceRunStore.SaveMerged(record);
        SetState(record, "Waiting", "Starting in the Server Worker.", now);
        if (!host.Executes && job is { Status: BackgroundJobStatus.Pending } && now >= _nextExecutorStart)
        {
            _nextExecutorStart = now + TimeSpan.FromMinutes(1);
            try { host.StartExecutor(); }
            catch (Exception ex) { host.Log("The Server Worker could not be started for the force run: " + ex.Message); }
        }
    }

    private async Task HoldAsync(ForceRunRecord record, ForceBusy busy, BackgroundJob? job, DateTimeOffset now, CancellationToken token)
    {
        var result = await ForceRunApi.HoldAsync(record.Id, busy.Reason, busy.WaitingFor, token);
        switch (result.Outcome)
        {
            case ForceCallOutcome.Ok:
                var first = record.Phase != ForceRunPhase.Held;
                record.Phase = ForceRunPhase.Held; record.HeldSince ??= now; record.LastHoldSent = now;
                record.HoldReason = busy.Reason; record.WaitingFor = busy.WaitingFor; record.Failures = 0; record.NextTryAt = null;
                ForceRunStore.SaveMerged(record);
                SetState(record, "Awaiting", busy.Reason + " · " + busy.WaitingFor, now);
                if (first) host.Log($"Force run of '{record.WorkflowName}' is on hold: {busy.Reason} ({busy.WaitingFor}).");
                return;
            case ForceCallOutcome.NotOpen or ForceCallOutcome.NotFound:
                // The request ended on the server (expired, or replaced): it is dropped and never run.
                if (job is { Status: BackgroundJobStatus.Pending }) { try { host.Cancel(job.Id); } catch (Exception) { } }
                ForceRunStore.Save(null);
                SetState(record, "Expired", "The website closed the request while it waited; it was not run.", now);
                host.Log($"Force run {record.Id} expired on the jobs website while on hold; it was not run.");
                return;
            case ForceCallOutcome.BadRequest:
                record.NextTryAt = now + TimeSpan.FromMinutes(1); ForceRunStore.SaveMerged(record);
                host.Log("The jobs server refused the force run hold (bad request): " + (result.Message ?? result.Error));
                return;
            default:
                Common(result, now, record);
                return;
        }
    }

    private async Task AdvanceRunningAsync(ForceRunRecord record, DateTimeOffset now, CancellationToken token)
    {
        var job = record.LocalJobId == null ? null : host.Job(record.LocalJobId);
        if (job == null) { await EndAsync(record, "failed", "The run is no longer in the Server Worker queue.", now, token); return; }
        if (job.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused)
        {
            if (job.Status == BackgroundJobStatus.Running && host.ExecutorGone) { await EndClosedAsync(record, now, token); return; }
            SetState(record, "Running", record.Attempt > 1 ? $"Attempt {record.Attempt}" : null, now);
            return;
        }
        if (job.Status == BackgroundJobStatus.Pending) return;   // not started yet (it was marked running by its first report)
        await EndFromJobAsync(record, job, now, token);
    }

    private async Task EndFromJobAsync(ForceRunRecord record, BackgroundJob job, DateTimeOffset now, CancellationToken token)
    {
        if (job.Status == BackgroundJobStatus.Interrupted) { await EndClosedAsync(record, now, token); return; }
        if (job.AttemptCount == 0)
        {
            // Never started: cancelled while queued (the schedule was turned off or deleted, or the run was stopped).
            await EndAsync(record, "rejected", ForceRunApi.Plain(job.Message) ?? "The run was stopped before it started.", now, token); return;
        }
        var reason = ForceRunApi.Plain(job.Message);
        var (status, message) = job.Status switch
        {
            BackgroundJobStatus.Succeeded => ("success", $"Completed {job.StepTotal} step{(job.StepTotal == 1 ? "" : "s")}" + (job.AttemptCount > 1 ? $" on attempt {job.AttemptCount}" : "")),
            BackgroundJobStatus.Cancelled => ("cancelled", reason ?? "The run was stopped."),
            _ => ("failed", job.StepTotal > 0 && job.StepIndex >= 0 ? $"Step {job.StepIndex + 1} failed: {reason ?? "the step did not complete."}" : reason ?? "The run failed.")
        };
        if (status != "success") await FinishOpenReportAsync(record, status, message);
        await EndAsync(record, status, message, now, token);
    }

    /// <summary>The run was in progress when AutoWeaver closed: its attempt is reported failed (if not already), then the request.</summary>
    private async Task EndClosedAsync(ForceRunRecord record, DateTimeOffset now, CancellationToken token)
    {
        const string closed = "AutoWeaver closed during the run";
        await FinishOpenReportAsync(record, "failed", closed);
        await EndAsync(record, "failed", closed, now, token);
    }

    private static async Task FinishOpenReportAsync(ForceRunRecord record, string status, string message)
    {
        if (record.CurrentReportId is not { } reportId || record.CurrentReportFinished) return;
        var settings = JobReporting.Begin(JobReporting.ForceRunMode);
        await JobReporting.CompleteAsync(settings, record.WorkflowName ?? record.Workflow ?? "Force run", Math.Max(1, record.Attempt), record.CurrentReportStarted ?? record.ClaimedAt, status,
            () => throw new InvalidOperationException("The browser was not available for a final screenshot."),
            metadata: new JobRunMetadata { RunMode = JobReporting.ForceRunMode, ForceRequestId = record.Id, Attempt = Math.Max(1, record.Attempt), Error = message }, runId: reportId);
        record.CurrentReportFinished = true;
        // The finish goes out before force_complete when a route is available (one pass; without a route it stays queued).
        try { await JobReporting.FlushAsync(wait: true); } catch (Exception) { }
    }

    private async Task EndAsync(ForceRunRecord record, string status, string? message, DateTimeOffset now, CancellationToken token)
    {
        record.Phase = ForceRunPhase.Completing; record.EndStatus = status;
        record.EndMessage = message is null || Regex.IsMatch(message, @"^(Completed \d+ steps?|Step \d+ failed: )") ? message : ForceRunApi.Plain(message);
        record.EndJobId = status == "rejected" ? null : record.CurrentReportId;
        record.NextTryAt = null; record.Failures = 0;
        ForceRunStore.SaveMerged(record);
        await SendCompleteAsync(record, now, token);
    }

    private async Task SendCompleteAsync(ForceRunRecord record, DateTimeOffset now, CancellationToken token)
    {
        var result = await ForceRunApi.CompleteAsync(record.Id, record.EndStatus ?? "failed", record.EndJobId, record.EndMessage, token);
        if (result.Outcome is not (ForceCallOutcome.Ok or ForceCallOutcome.AlreadyCompleted or ForceCallOutcome.NotFound or ForceCallOutcome.BadRequest))
        {
            Common(result, now, record);
            return;
        }
        if (result.Outcome == ForceCallOutcome.BadRequest) host.Log("The jobs server refused force_complete (bad request): " + (result.Message ?? result.Error));
        ForceRunStore.Save(null);
        var state = record.EndStatus switch { "success" => "Done", "cancelled" => "Cancelled", "rejected" => "Not run", _ => "Failed" };
        SetState(record, state, record.EndMessage, now);
        host.Log($"Force run of '{record.WorkflowName ?? record.Workflow}' ended: {state}" + (string.IsNullOrEmpty(record.EndMessage) ? "." : " · " + record.EndMessage));
        try { await host.AfterCompleteAsync(); } catch (Exception) { }
    }

    private static void SetState(ForceRunRecord record, string state, string? detail, DateTimeOffset now) =>
        ForceRunStore.UpdateStatus(s =>
        {
            if (s.RequestId == record.Id && s.State == state && s.Detail == detail) return;
            s.RequestId = record.Id; s.Workflow = record.WorkflowName ?? record.Workflow; s.State = state; s.Detail = detail; s.StateAt = now;
        });

    /// <summary>
    /// The schedule a request names: its schedule_id; else the exact workflow name; else, when it names neither, the
    /// only enabled schedule. Null when none of these fits.
    /// </summary>
    public static WorkflowSchedule? Resolve(ForceRunRecord record, IReadOnlyList<WorkflowSchedule> schedules)
    {
        if (record.ScheduleId != null && schedules.FirstOrDefault(s => string.Equals(s.Id, record.ScheduleId, StringComparison.OrdinalIgnoreCase)) is { } byId) return byId;
        if (record.Workflow != null)
        {
            var named = schedules.Where(s => s.WorkflowName == record.Workflow).ToList();
            return named.FirstOrDefault(s => s.Enabled) ?? named.FirstOrDefault();
        }
        if (record.ScheduleId == null)
        {
            var enabled = schedules.Where(s => s.Enabled).ToList();
            if (enabled.Count == 1) return enabled[0];
        }
        return null;
    }

    /// <summary>A scheduled run that is due within the next two minutes (not one already waiting: the force run goes first).</summary>
    public static ForceBusy? DueSoon(IEnumerable<WorkflowSchedule> schedules, DateTimeOffset now)
    {
        var soon = schedules.Where(s => s.Enabled)
            .SelectMany(s => s.Slots.Where(slot => slot.Status == ScheduledRunStatus.Pending && slot.DueAt > now && slot.DueAt <= now + DueSoonWindow).Select(slot => (s, slot)))
            .OrderBy(item => item.slot.DueAt).FirstOrDefault();
        if (soon.s == null) return null;
        var at = soon.slot.DueAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        return new($"Scheduled run due at {at}", $"{soon.s.WorkflowName} (due {at})", QueueBehind: false);
    }

    public static ForceBusy Running(string workflowName, DateTimeOffset? started, bool queueBehind) =>
        new("Another workflow is running", workflowName + (started is { } at ? $" (started {at.ToLocalTime():HH:mm})" : ""), queueBehind);
}

/// <summary>
/// The Server Worker's queue as the force-run host: the worker itself (<paramref name="executes"/>) or the studio while
/// no worker is running. <paramref name="extraBusy"/> adds what only that process knows (the studio's own run, the
/// worker's browser not being ready).
/// </summary>
public class QueueForceRunHost(BackgroundJobStore store, string source, bool executes, Func<DateTimeOffset, ForceBusy?>? extraBusy = null,
    Func<IReadOnlyList<WorkflowSchedule>>? schedules = null, Action<string>? log = null, Func<Task>? afterComplete = null, Action? startExecutor = null) : IForceRunHost
{
    public string Source => source;
    public bool Executes => executes;
    public IReadOnlyList<WorkflowSchedule> Schedules() => schedules?.Invoke() ?? store.GetSchedules();
    public ForceBusy? Busy(DateTimeOffset now, string? ownJobId)
    {
        var active = store.GetJobs().FirstOrDefault(j => j.Id != ownJobId && j.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused);
        if (active != null && (executes || !ExecutorGone)) return ForceRunCoordinator.Running(active.WorkflowName, active.StartedAt, queueBehind: true);
        if (extraBusy?.Invoke(now) is { } extra) return extra;
        if (StudioRunMarker.Read(store.RootDirectory) is { } studio) return ForceRunCoordinator.Running(studio.Workflow, studio.StartedAt, queueBehind: false);
        return ForceRunCoordinator.DueSoon(store.GetSchedules(), now);
    }
    public string? CannotRun(WorkflowSchedule schedule) => store.GetScheduleById(schedule.Id) == null
        ? "This schedule runs in the Studio window; force runs need the Server Worker." : null;
    public BackgroundJob Enqueue(ForceRunRecord record, WorkflowSchedule schedule, DateTimeOffset now) => store.EnqueueForce(schedule.Id, record.Id, now);
    public BackgroundJob? Job(string jobId) => store.GetJob(jobId);
    public void Cancel(string jobId) => store.Cancel(jobId);
    public bool ExecutorGone
    {
        get
        {
            if (executes) return false;
            try { if (store.GetStatus().IsRunning) return false; } catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { return false; }
            using var lease = store.TryAcquireWorkerLease();
            return lease != null;
        }
    }
    public void StartExecutor() => startExecutor?.Invoke();
    public Task AfterCompleteAsync() => afterComplete?.Invoke() ?? Task.CompletedTask;
    public void Log(string message) => log?.Invoke(message);
}

/// <summary>
/// A small marker the studio keeps while it runs a workflow itself (manual, debug or one of its own schedules), so the
/// Server Worker holds a force run instead of starting a second browser beside it. Advisory: a marker whose process has
/// ended is ignored.
/// </summary>
public static class StudioRunMarker
{
    public sealed record Marker(int ProcessId, string Workflow, DateTimeOffset StartedAt);
    private static string PathFor(string root) => Path.Combine(root, "studio-run.json");

    public static void Set(string root, string workflow, DateTimeOffset started)
    {
        try
        {
            Directory.CreateDirectory(root);
            var path = PathFor(root); var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new Marker(Environment.ProcessId, workflow.Length > 200 ? workflow[..200] : workflow, started)));
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    public static void Clear(string root)
    {
        try
        {
            var path = PathFor(root);
            if (!File.Exists(path)) return;
            Marker? saved = null;
            try { saved = JsonSerializer.Deserialize<Marker>(File.ReadAllBytes(path)); } catch (JsonException) { }
            // Only this studio's own marker, or one left by a process that has ended; never another live studio's.
            if (saved == null || saved.ProcessId == Environment.ProcessId || Read(root) == null) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    public static Marker? Read(string root)
    {
        try
        {
            var path = PathFor(root);
            if (!File.Exists(path)) return null;
            var marker = JsonSerializer.Deserialize<Marker>(File.ReadAllBytes(path));
            if (marker == null) return null;
            using var process = Process.GetProcessById(marker.ProcessId);
            if (process.HasExited || process.StartTime.ToUniversalTime() > marker.StartedAt.UtcDateTime.AddSeconds(5)) return null;   // a reused process ID
            return marker;
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
    }
}

/// <summary>
/// The keep-alive beat of a running force run: every minute an action=log with only its job_id and current step, so the
/// website sees it is alive even when screenshots are off. One per attempt; disposed when the attempt ends.
/// </summary>
public sealed class ForceRunHeartbeat : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Task _loop;
    private volatile string _step = "Starting";
    public string JobId { get; set; }
    public ForceRunHeartbeat(JobReportSettings settings, string jobId, CancellationToken runToken, TimeSpan? interval = null)
    {
        JobId = jobId;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        _loop = RunAsync(settings, interval ?? TimeSpan.FromMinutes(1));
    }
    public string Step => _step;
    public void Update(RunProgress progress)
    {
        _step = progress.Total > 0 ? $"Step {progress.Index + 1} of {progress.Total}" : "Running";
    }
    private async Task RunAsync(JobReportSettings settings, TimeSpan interval)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(_stop.Token))
                await JobReporting.SendLogAsync(settings, JobId, _step, _stop.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* reporting never interrupts a run */ }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _loop; } catch (Exception) { }
        _stop.Dispose();
    }
}
