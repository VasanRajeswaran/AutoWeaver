using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Outbound scheduler control over the existing Jobs reporting connection. The worker queue remains authoritative.</summary>
public static class RemoteScheduler
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter(allowIntegerValues: false) } };
    internal static readonly string[] Fields = ["Id", "WorkflowId", "Enabled", "Mode", "Recurrence", "Weekdays", "SpecificDate", "MinimumGapMinutes", "Days", "ReserveMinutes", "AddVariableDelay", "MinimumRuntimeMinutes", "MaximumRuntimeMinutes", "RuntimeGapMinutes", "ErrorTimeoutMinutes", "Retries", "AiRecovery", "EndDate", "RunSkippedTimesAfterClockChange", "RandomDays", "FixedTimes", "RunsPerDay", "StartTime", "EndTime", "IncludePreviousRecipeVersions"];
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static DateTimeOffset _next;
    internal sealed record ActiveRun(string id, string? schedule_id, string workflow_name, string status, string? report_job_id, string execution_mode, bool can_stop, bool can_pause, bool can_resume);
    internal static IReadOnlyList<ActiveRun> ActiveRuns(BackgroundJobStore queue)
    {
        var registrations = RemoteRunControl.Active(queue.RootDirectory);
        return queue.GetJobs().Where(j => j.Status is BackgroundJobStatus.Running or BackgroundJobStatus.Paused)
            .Select(j => new ActiveRun(j.Id, j.ScheduleId, j.WorkflowName, j.Status.ToString(), registrations.FirstOrDefault(r=>r.QueueJobId==j.Id)?.ReportId,
                "worker", true, !j.CancelRequested && j.Status==BackgroundJobStatus.Running, !j.CancelRequested && j.Status==BackgroundJobStatus.Paused))
            .Concat(registrations.Where(r=>r.QueueJobId==null).Select(r=>new ActiveRun(r.ReportId,null,r.WorkflowName,"Running",r.ReportId,"studio",true,false,false))).ToArray();
    }
    public static string LastStatus { get; private set; } = "Waiting for scheduler control sync.";
    internal static void ResetTimerForChecks()
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Test isolation required.");
        _next = default;
    }
    internal sealed class Receipt
    {
        public string Id { get; set; } = "";
        public string Hash { get; set; } = "";
        public string Status { get; set; } = "pending";
        public string Message { get; set; } = "";
        public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    }
    private sealed class State
    {
        public string AgentId { get; set; } = Guid.NewGuid().ToString("N");
        public string Endpoint { get; set; } = "";
        public List<Receipt> Receipts { get; set; } = [];
    }
    public static JsonObject Config(WorkflowSchedule schedule)
    {
        var all = JsonSerializer.SerializeToNode(schedule, Json)!.AsObject(); var config = new JsonObject();
        foreach (var field in Fields) config[field] = all[field]?.DeepClone();
        return config;
    }
    public static string Version(WorkflowSchedule schedule) => Hash(Config(schedule).ToJsonString(Json));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static void Save(string path, State state)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, state, Json); stream.Flush(true); }
        File.Move(temporary, path, true);
    }
    public static async Task TickAsync(BackgroundJobStore queue, CancellationToken ct = default)
    {
        if (JobReporting.Suppressed || DateTimeOffset.UtcNow < _next || !await Gate.WaitAsync(0, ct)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30)); ct = deadline.Token;
        try
        {
            _next = DateTimeOffset.UtcNow.AddSeconds(15);
            var settings = JobReporting.Load(); var key = JobReporting.Key(settings);
            if (!settings.Enabled || key.Length == 0) return;
            var activeRuns = ActiveRuns(queue);
            if (activeRuns.Count > 0) _next = DateTimeOffset.UtcNow.AddSeconds(5);
            JobReporting.ValidateEndpoint(settings.Endpoint);
            Directory.CreateDirectory(queue.RootDirectory);
            var path = Path.Combine(queue.RootDirectory, "remote-scheduler.json");
            using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            var state = File.Exists(path) ? JsonSerializer.Deserialize<State>(File.ReadAllText(path), Json)! : new State();
            if (state.Endpoint != settings.Endpoint) { state.Endpoint = settings.Endpoint; state.Receipts.Clear(); }
            state.Receipts.RemoveAll(r => r.At < DateTimeOffset.UtcNow.AddDays(-7));
            Save(path, state);
            var workflows = settings.PublishSchedules ? new WorkflowStore().LoadAll() : [];
            var schedules = settings.PublishSchedules ? queue.GetSchedules() : [];
            var body = new
            {
                protocol_version = 1, agent_id = state.AgentId, app_version = typeof(RemoteScheduler).Assembly.GetName().Version?.ToString(), scheduler_enabled = settings.PublishSchedules,
                time_zone = TimeZoneInfo.Local.Id, generated_at = DateTimeOffset.UtcNow, default_settings = Config(new WorkflowSchedule()),
                workflows = workflows.Select(w => new { id = w.Id, name = w.Name }),
                schedules = schedules.Select(s => new { id = s.Id, workflow_name = s.WorkflowName, version = Version(s), settings = Config(s),
                    runtime = new { s.Revision, s.PlanDate, s.Slots, s.PauseReason, s.NeedsReview, s.History } }),
                pause_limit_minutes = (int)queue.GetPauseLimit().TotalMinutes,
                active_runs = activeRuns,
                results = state.Receipts.Where(r => r.Status != "pending").Select(r => new { id = r.Id, status = r.Status, message = r.Message, completed_at = r.At })
            };
            using var http = ReportRoute.CreateControlClient(settings, TimeSpan.FromSeconds(20), out _);
            if (http == null) return;
            var uri = new UriBuilder(settings.Endpoint); uri.Query = (uri.Query.TrimStart('?') is { Length: > 0 } q ? q + "&" : "") + "action=scheduler_sync";
            using var request = new HttpRequestMessage(HttpMethod.Post, uri.Uri) { Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) { LastStatus = "Scheduler sync returned HTTP " + (int)response.StatusCode; _next = DateTimeOffset.UtcNow.AddMinutes(1); return; }
            await using var stream = await response.Content.ReadAsStreamAsync(ct); using var buffer = new MemoryStream();
            var bytes = new byte[8192]; int read;
            while ((read = await stream.ReadAsync(bytes, ct)) > 0) { if (buffer.Length + read > 1048576) throw new InvalidDataException("Scheduler response exceeds 1 MB."); buffer.Write(bytes, 0, read); }
            using var reply = JsonDocument.Parse(buffer.ToArray());
            if (!reply.RootElement.TryGetProperty("commands", out var commands) || commands.ValueKind != JsonValueKind.Array || commands.GetArrayLength() > 20)
                throw new InvalidDataException("Expected at most 20 scheduler commands.");
            foreach (var command in commands.EnumerateArray())
            {
                if (command.ValueKind != JsonValueKind.Object || !command.TryGetProperty("id", out var commandId) || commandId.ValueKind != JsonValueKind.String) continue;
                var id = commandId.GetString() ?? "";
                if (!Guid.TryParse(id, out _)) continue;
                var hash = Hash(command.GetRawText());
                var receipt = state.Receipts.FirstOrDefault(r => r.Id == id);
                if (receipt != null && receipt.Hash != hash) { LastStatus = "Server reused a command ID with different content."; continue; }
                if (receipt is { Status: not "pending" }) continue;
                var resumed = receipt != null;
                receipt ??= new Receipt { Id = id, Hash = hash }; if (!resumed) state.Receipts.Add(receipt);
                Save(path, state); // Durable intent before changing the queue.
                try
                {
                    var operation = command.GetProperty("operation").GetString();
                    if (!settings.PublishSchedules && operation is not ("stop_run" or "pause_run" or "resume_run"))
                        throw new InvalidOperationException("Scheduler management is disabled on this installation.");
                    Apply(queue, new WorkflowStore(), command, state.AgentId, resumed); receipt.Status = "applied";
                    receipt.Message = operation == "stop_run" ? "Stop requested. Await the final run status to confirm cancellation; completed actions are not undone." : "Applied.";
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or IOException or JsonException or KeyNotFoundException or FormatException)
                { receipt.Status = "rejected"; receipt.Message = ex.Message; }
                receipt.At = DateTimeOffset.UtcNow; Save(path, state);
            }
            LastStatus = "Scheduler controls synchronized.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { LastStatus = "Scheduler sync could not finish: " + ex.GetType().Name; }
        finally { Gate.Release(); }
    }
    internal static void Apply(BackgroundJobStore queue, WorkflowStore files, JsonElement command, string agentId, bool resuming = false)
    {
        if (command.GetProperty("agent_id").GetString() != agentId) throw new InvalidDataException("Command targets a different app installation.");
        var expiry = command.GetProperty("expires_at").GetDateTimeOffset();
        if (expiry < DateTimeOffset.UtcNow || expiry > DateTimeOffset.UtcNow.AddDays(1)) throw new InvalidDataException("Command expired or exceeds the 24-hour lifetime.");
        var operation = command.GetProperty("operation").GetString();
        if (operation == "set_pause_limit")
        {
            var wanted = command.GetProperty("minutes").GetInt32();
            if (resuming && queue.GetPauseLimit().TotalMinutes == wanted) return;
            if (command.GetProperty("expected_minutes").GetInt32() != queue.GetPauseLimit().TotalMinutes) throw new InvalidDataException("Pause limit changed; refresh before editing.");
            queue.SetPauseLimit(TimeSpan.FromMinutes(wanted), command.GetProperty("expected_minutes").GetInt32()); return;
        }
        if (operation is "pause_run" or "resume_run" or "stop_run")
        {
            var id = command.GetProperty("job_id").GetString()!;
            var registration = RemoteRunControl.Active(queue.RootDirectory).FirstOrDefault(r=>r.ReportId==id);
            var target = registration?.QueueJobId ?? id;
            var job = queue.GetJobs().FirstOrDefault(j => j.Id == target);
            if (job == null)
            {
                if (operation == "stop_run" && RemoteRunControl.RequestStudioStop(queue.RootDirectory,id)) return;
                throw new InvalidDataException("Active run was not found, or this run does not support the requested control.");
            }
            if (operation == "stop_run")
            {
                if (job.Status is not (BackgroundJobStatus.Pending or BackgroundJobStatus.Running or BackgroundJobStatus.Paused or BackgroundJobStatus.Cancelled))
                    throw new InvalidDataException("The run has already finished; there is nothing to stop.");
                queue.Cancel(target);
            }
            else if (!(operation == "pause_run" ? queue.PauseJob(target) : queue.ResumeJob(target)))
                throw new InvalidDataException("The run has finished or is stopping; this command cannot be applied.");
            return;
        }
        var scheduleId = command.GetProperty("schedule_id").GetString()!;
        if (!Guid.TryParse(scheduleId, out _)) throw new InvalidDataException("Schedule ID must be a GUID.");
        var existing = queue.GetSchedules().FirstOrDefault(s => s.Id == scheduleId);
        var expected = command.GetProperty("expected_version").GetString()!;
        if (operation == "delete")
        {
            if (resuming && existing == null) return;
            queue.DeleteScheduleControlled(scheduleId, expected); return;
        }
        if (operation != "upsert") throw new InvalidDataException("Unknown scheduler operation.");
        var input = command.GetProperty("settings");
        if (input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Any(p => !Fields.Contains(p.Name))) throw new InvalidDataException("Unknown or runtime-only schedule field.");
        if (input.EnumerateObject().Select(p => p.Name).Distinct().Count() != input.EnumerateObject().Count()) throw new InvalidDataException("Duplicate schedule fields.");
        if (Fields.Where(f => f != "IncludePreviousRecipeVersions").Any(field => !input.TryGetProperty(field, out _))) throw new InvalidDataException("Send the complete settings object from the latest snapshot.");
        var schedule = input.Deserialize<WorkflowSchedule>(Json)!;
        if (!input.TryGetProperty("IncludePreviousRecipeVersions", out _)) schedule.IncludePreviousRecipeVersions = existing?.IncludePreviousRecipeVersions ?? false;
        if (schedule.Id != scheduleId) throw new InvalidDataException("Schedule IDs do not match.");
        using var keyScope = WorkflowKeys.Unattended(scheduleId);
        var workflow = files.LoadAll().SingleOrDefault(w => w.Id == schedule.WorkflowId) ?? throw new InvalidDataException("Workflow file is unavailable. Open it in AutoWeaver first.");
        if(workflow.IsLocked && schedule.Enabled) throw new InvalidDataException("Workflow is encrypted. Configure its local or schedule key on the PC before remote scheduling.");
        schedule.WorkflowName = workflow.Name; schedule.Unattended = true;
        workflow.Headless = true; workflow.ExecutionMode = "background";
        schedule.RandomDaysSeed = existing?.RandomDaysSeed is > 0 and var seed ? seed : Random.Shared.Next(1, int.MaxValue);
        ScheduleStore.Validate(schedule);
        if (schedule.AiRecovery is { } ai)
        {
            if (ai.Instructions == null || ai.AllowedActions == null || ai.SharedVariables == null || ai.ExcludeSelectors == null || ai.ExtraOrigins == null
                || ai.SharedVariables.Any(v => v == null) || ai.ExcludeSelectors.Any(v => v == null)) throw new InvalidDataException("Recovery settings contain null fields.");
            AiRecoveryRules.Validate(ai);
        }
        if (resuming && existing != null && Version(existing) == Version(schedule)) return;
        if (schedule.Enabled) PlaywrightWorkflowRunner.ValidateCapabilities(workflow);
        queue.SaveSchedule(new BackgroundExecutionRequest { Workflow = workflow, Options = new ReplayOptions { UseWindowsCursor = false }, AutoRotateIdentity = true }, schedule, expectedControlVersion: expected);
    }
}
