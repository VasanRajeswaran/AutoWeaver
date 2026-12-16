using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AutoWeaver.Services;

/// <summary>
/// Jobs server settings. <see cref="Screenshots"/> chooses which runs send screenshots (final, step evidence and live
/// previews): "all", "scheduled" (only scheduled runs) or "none". Run times, steps and logs are reported either way.
/// <see cref="PublishSchedules"/> shares the upcoming week of scheduled runs with the jobs website.
/// <see cref="RouteThroughVpn"/> (the default) sends all of it only through a verified VPN tunnel (see ReportRoute);
/// turning it off is an explicit choice to use the normal connection.
/// <see cref="ControlOverNormalConnection"/> (on by default): while no verified tunnel is up (between runs), the
/// force-run requests (force_claim, force_hold, force_complete) and the schedule snapshot may use the normal connection,
/// so the website can start a run and its Scheduled runs panel stays current. Run reports, previews and logs still
/// follow <see cref="RouteThroughVpn"/>.
/// </summary>
public sealed record JobReportSettings(bool Enabled = false, string Endpoint = "https://shelflogic.org/saturn/jobs/api.php", string ProtectedKey = "",
    string Screenshots = JobReportSettings.AllRuns, bool PublishSchedules = true, bool RouteThroughVpn = true, bool ControlOverNormalConnection = true)
{
    public const string AllRuns = "all", ScheduledRuns = "scheduled", NoRuns = "none";
    /// <summary>Whether the run this was handed out for sends screenshots (decided by <see cref="JobReporting.Begin"/>; never saved).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool ScreenshotsForThisRun { get; init; } = true;
}
public sealed record JobReport(string Id, string Name, int Iteration, DateTimeOffset Started, DateTimeOffset Finished,
    string Status, string Endpoint, byte[] Screenshot, string CaptureError, JobRunMetadata? Metadata = null, string Action = "finish", JobStepCapture? Capture = null,
    string? Screenshots = null, string? ScreenshotPolicy = null);
public sealed record JobStepCapture(string Id, int Number, string Label, string Kind, string Phase, DateTimeOffset At)
{
    public string? RecipeId { get; init; }
    public string? RecipeRevision { get; init; }
    public string? RecipeName { get; init; }
    public string? StepId { get; init; }
}
public sealed record JobRunMetadata
{
    public string Comments { get; init; } = "";
    public string UserAgent { get; init; } = "";
    public string? PublicIp { get; init; }
    public string? VpnProfile { get; init; }
    public string? VpnEndpoint { get; init; }
    public string? VpnVerification { get; init; }
    public DateTimeOffset? VpnCheckedAt { get; init; }
    public string? Country { get; init; }
    public string? City { get; init; }
    public string RunMode { get; init; } = "manual";
    public string AppVersion { get; init; } = typeof(JobReporting).Assembly.GetName().Version?.ToString() ?? "";
    public string BrowserVersion { get; init; } = "";
    public int CompletedSteps { get; init; }
    public int? FailedStep { get; init; }
    public string? FailedAction { get; init; }
    /// <summary>Every step of the run in order: passed, failed, skipped, stopped, not run or not chosen.</summary>
    public IReadOnlyList<JobStepResult> Steps { get; init; } = [];
    /// <summary>The run's log, as shown in AutoWeaver's Run log.</summary>
    public string RunLog { get; init; } = "";
    /// <summary>Why the run failed, when it did.</summary>
    public string? Error { get; init; }
    /// <summary>Force runs only: the website's request this run answers (details.force_request_id).</summary>
    public string? ForceRequestId { get; init; }
    /// <summary>Force runs only: the attempt number (details.attempt).</summary>
    public int? Attempt { get; init; }
    /// <summary>Force runs only: how long the run usually takes (expected_seconds on start), so the website can tell a slow run from a stuck one.</summary>
    public int? ExpectedSeconds { get; init; }
}

/// <summary>One step of a reported run. Number is the step's position in the workflow's step list.</summary>
public sealed record JobStepResult(int Run, int Number, string Label, string Action, string Status, double? Seconds = null, string? Error = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? RecipeId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? RecipeRevision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? RecipeName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? StepId { get; init; }
    public static double Elapsed(DateTimeOffset started) => Math.Round((DateTimeOffset.UtcNow - started).TotalSeconds, 2);
    public static string? Trim(string? error) => error is { Length: > 2000 } ? error[..2000] + "…" : error;
}

/// <summary>Collects one run's log lines for its job report. Thread-safe; keeps the end if a run logs a lot.</summary>
public sealed class JobRunLog
{
    private const int MaxChars = 1_000_000, KeepChars = 800_000;
    private readonly StringBuilder _text = new();
    private bool _trimmed;
    public void Add(string message)
    {
        lock (_text)
        {
            _text.Append(DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)).Append("  ").Append(message).Append('\n');
            if (_text.Length <= MaxChars) return;
            var cut = _text.Length - KeepChars;
            for (var i = cut; i < _text.Length; i++) if (_text[i] == '\n') { cut = i + 1; break; }
            _text.Remove(0, cut);
            _trimmed = true;
        }
    }
    public string Text { get { lock (_text) return (_trimmed ? "(earlier lines were trimmed)\n" : "") + _text; } }
}

public static class JobReporting
{
    public static string Root { get; internal set; } = Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "JobReports");
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoWeaver.JobReports.v1");
    private static readonly SemaphoreSlim UploadGate = new(1, 1);
    internal static TimeSpan? CaptureTimeoutForChecks;
    internal static TimeSpan? UploadTimeoutForChecks;
    private static TimeSpan CaptureTimeout => TestIsolation.Active && CaptureTimeoutForChecks is { } timeout ? timeout : TimeSpan.FromSeconds(10);
    public static string LastStatus { get; private set; } = "Reports have not been uploaded yet.";
    public static JobReportSettings Load() => File.Exists(Path.Combine(Root, "settings.json"))
        ? JsonSerializer.Deserialize<JobReportSettings>(File.ReadAllText(Path.Combine(Root, "settings.json"))) ?? new() : new();
    public static string Key(JobReportSettings settings) => settings.ProtectedKey.Length == 0 ? "" : Encoding.UTF8.GetString(
        ProtectedData.Unprotect(Convert.FromBase64String(settings.ProtectedKey), Entropy, DataProtectionScope.CurrentUser));
    public static void Save(bool enabled, string endpoint, string key, string screenshots = JobReportSettings.AllRuns, bool publishSchedules = true, bool routeThroughVpn = true,
        bool controlOverNormalConnection = true)
    {
        if (screenshots is not (JobReportSettings.AllRuns or JobReportSettings.ScheduledRuns or JobReportSettings.NoRuns)) throw new InvalidDataException("Choose which runs send screenshots.");
        ValidateEndpoint(endpoint);
        if (enabled && string.IsNullOrWhiteSpace(key)) throw new InvalidDataException("Enter the jobs API key before enabling reports.");
        if (key.Length > 512 || key.Any(c => c < 33 || c > 126)) throw new InvalidDataException("The API key contains invalid characters.");
        var protectedKey = key.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser));
        Directory.CreateDirectory(Root);
        AtomicWrite(Path.Combine(Root, "settings.json"), JsonSerializer.SerializeToUtf8Bytes(new JobReportSettings(enabled, endpoint, protectedKey, screenshots, publishSchedules, routeThroughVpn, controlOverNormalConnection)));
    }
    public static void ValidateEndpoint(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || !uri.AbsolutePath.EndsWith("/api.php", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Use the HTTPS jobs api.php URL, without a query, password or fragment.");
    }
    private static void AtomicWrite(string path, byte[] data)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temp, data); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    /// <summary>The settings for one run, or null when reporting is off. <paramref name="runMode"/> ("manual", "debug",
    /// "background", "scheduled…") decides whether this run sends screenshots under the screenshot setting.</summary>
    public static JobReportSettings? Begin(string? runMode = null)
    {
        if (Suppressed) return null;
        try
        {
            var settings = Load();
            return settings.Enabled && Key(settings).Length > 0 ? settings with { ScreenshotsForThisRun = SendsScreenshots(settings.Screenshots, runMode) } : null;
        }
        catch { LastStatus = "Reporting settings could not be read. Review Settings > Jobs server."; return null; }
    }
    /// <summary>"all" sends for every run, "scheduled" only for scheduled runs (a force run from the website counts as one), "none" never.</summary>
    public static bool SendsScreenshots(string? policy, string? runMode) => policy switch
    {
        JobReportSettings.NoRuns => false,
        JobReportSettings.ScheduledRuns => runMode?.StartsWith("scheduled", StringComparison.OrdinalIgnoreCase) == true || runMode == ForceRunMode,
        _ => true,
    };
    private static string ScreenshotsFlag(JobReportSettings settings) => settings.ScreenshotsForThisRun ? "on" : "off";
    public static bool Suppressed { get; set; }
    /// <summary>The run mode of a force run from the website (details.run_mode).</summary>
    public const string ForceRunMode = "force";
    /// <param name="id">The job ID to report under (a force run uses the website's run_job_id); a new one otherwise.</param>
    public static async Task<string?> StartAsync(JobReportSettings? settings, string name, int iteration, DateTimeOffset started, JobRunMetadata? metadata = null, string? id = null)
    {
        if (settings == null) return null;
        id ??= Guid.NewGuid().ToString("N");
        try
        {
            var report = new JobReport(id, name, iteration, started, started, "running", settings.Endpoint, [], "", metadata, "start",
                Screenshots: ScreenshotsFlag(settings), ScreenshotPolicy: settings.Screenshots);
            Directory.CreateDirectory(Root);
            AtomicWrite(Path.Combine(Root, id + "-start.pending"), ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(report), Entropy, DataProtectionScope.CurrentUser));
            await Task.Yield(); _ = FlushAsync();
        }
        catch { LastStatus = "The running-job report could not be queued."; }
        return id;
    }
    /// <summary>
    /// Fills in a start report that is still waiting in the queue (it waits for the verified tunnel, since reports never
    /// use the normal connection), so it goes out with the run's VPN and identity instead of empty fields. False when it
    /// was already sent (then the finish report carries them) or could not be read.
    /// </summary>
    public static bool UpdatePendingStart(string? id, Func<JobRunMetadata?, JobRunMetadata> update)
    {
        if (id == null || Suppressed) return false;
        var path = Path.Combine(Root, id + "-start.pending");
        try
        {
            if (!File.Exists(path)) return false;
            // The same lease FlushAsync takes, so an upload in progress and this rewrite never overlap.
            using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            if (!File.Exists(path)) return false;
            var report = JsonSerializer.Deserialize<JobReport>(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser))!;
            AtomicWrite(path, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(report with { Metadata = update(report.Metadata) }), Entropy, DataProtectionScope.CurrentUser));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or NullReferenceException) { return false; }
    }

    public static async Task CompleteAsync(JobReportSettings? settings, string name, int iteration, DateTimeOffset started, string status,
        Func<Task<byte[]>> capture, Action<string>? log = null, JobRunMetadata? metadata = null, string? runId = null)
    {
        if (settings == null) return;
        var finished = DateTimeOffset.UtcNow;
        try
        {
            byte[] screenshot = []; var error = "";
            if (settings.ScreenshotsForThisRun)
            {
                try { screenshot = await capture().WaitAsync(CaptureTimeout); if (screenshot.Length > 20 * 1024 * 1024) throw new InvalidDataException(); }
                catch (TimeoutException) { screenshot = []; error = "Browser screenshot capture timed out; run details were retained."; }
                catch { screenshot = []; error = "Browser screenshot was unavailable."; }
            }
            var report = new JobReport(runId ?? Guid.NewGuid().ToString("N"), name, iteration, started, finished, status, settings.Endpoint, screenshot, error, metadata,
                Screenshots: ScreenshotsFlag(settings), ScreenshotPolicy: settings.Screenshots);
            Directory.CreateDirectory(Root);
            AtomicWrite(Path.Combine(Root, report.Id + ".pending"), ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(report), Entropy, DataProtectionScope.CurrentUser));
            log?.Invoke("Run report saved for upload" + (error.Length > 0 ? " (screenshot unavailable)." : "."));
            _ = FlushAsync();
        }
        catch { LastStatus = "Could not save the run report locally."; log?.Invoke(LastStatus); }
    }
    public static async Task CaptureStepAsync(JobReportSettings? settings, string? runId, string name, int iteration,
        DateTimeOffset started, int number, string label, string kind, string phase, Func<Task<byte[]>> capture,
        CancellationToken token, Recipes.RecipeRunVersion? recipe = null, string? stepId = null)
    {
        if (settings == null || runId == null || !settings.ScreenshotsForThisRun) return;
        token.ThrowIfCancellationRequested();
        try
        {
            var evidence = new JobStepCapture(Guid.NewGuid().ToString("N"), number, label, kind, phase, DateTimeOffset.UtcNow)
            { RecipeId = recipe?.RecipeId, RecipeRevision = recipe?.RevisionId, RecipeName = recipe?.Name, StepId = stepId };
            byte[] png = []; var error = "";
            try { png = await capture().WaitAsync(CaptureTimeout, token); if (png.Length > 20 * 1024 * 1024) throw new InvalidDataException(); }
            catch (TimeoutException) { png = []; error = "Step screenshot capture timed out; step details were retained."; }
            catch (Exception) when (!token.IsCancellationRequested) { png = []; error = "Step screenshot unavailable."; }
            var report = new JobReport(runId, name, iteration, started, evidence.At, "running", settings.Endpoint, png, error, Action: "checkpoint", Capture: evidence);
            Directory.CreateDirectory(Root);
            AtomicWrite(Path.Combine(Root, runId + "-step-" + evidence.Id + ".pending"),
                ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(report), Entropy, DataProtectionScope.CurrentUser));
            _ = FlushAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { LastStatus = "Step evidence could not be saved for upload."; }
    }

    /// <param name="step">Force runs: the current step, sent with each preview (previews then go every 5 s instead of 3 s).</param>
    public static LiveJobScreenshots? StartLive(JobReportSettings? settings, string? id, string name,
        DateTimeOffset started, Func<Task<byte[]>> capture, CancellationToken runToken, Func<string?>? step = null) =>
        settings == null || id == null || !settings.ScreenshotsForThisRun ? null : new(settings, id, name, started, capture, runToken, step);

    /// <summary>Start reports first, then finish reports, then step evidence. A finish report is any report that is not a
    /// start or a step: its file is named after the job ID (32 hex for ordinary runs, fr_… for force runs).</summary>
    internal static int UploadPriority(string path)
    {
        var name = Path.GetFileName(path);
        return name.EndsWith("-start.pending", StringComparison.Ordinal) ? 0 : name.Contains("-step-", StringComparison.Ordinal) ? 2 : 1;
    }

    /// <summary>
    /// A keep-alive beat for a running force run (action=log): only job_id and the current step, never a message, so
    /// the run's timeline gains a line only when the step changes. Disposable like a preview: sent straight away under
    /// the run's routing rule, never queued. True when the server accepted it.
    /// </summary>
    public static async Task<bool> SendLogAsync(JobReportSettings settings, string jobId, string step, CancellationToken token)
    {
        if (Suppressed) return false;
        try
        {
            ValidateEndpoint(settings.Endpoint);
            using var http = ReportRoute.CreateClient(settings.Endpoint, settings.RouteThroughVpn, TimeSpan.FromSeconds(10), out _);
            if (http == null) return false;
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(JsonSerializer.Serialize(new { job_id = jobId, step })), "data");
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint + "?action=log") { Content = form };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key(settings));
            using var response = await http.SendAsync(request, token);
            ServerCallLog.Write("log", jobId, (int)response.StatusCode, step);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }

    /// <summary>Hold the existing route long enough to confirm durable completion reports. Never opens a direct route.</summary>
    public static async Task DrainBeforeDisconnectAsync()
    {
        if (Suppressed) return;
        try { if (!Load().Enabled) return; } catch { return; }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            while (!deadline.IsCancellationRequested)
            {
                await FlushAsync(wait: true, deadline.Token);
                if (!Directory.Exists(Root) || !Directory.GetFiles(Root, "*.pending").Any(p => UploadPriority(p) == 1)) return;
                await Task.Delay(2000, deadline.Token);
            }
        }
        catch (OperationCanceledException) { LastStatus = "Completion report is safely queued; upload was not confirmed before the route closed."; }
        catch { LastStatus = "Completion report remains queued for retry."; }
    }

    public static async Task FlushAsync(bool wait = false, CancellationToken token = default)
    {
        if (Suppressed) return;
        if (!await UploadGate.WaitAsync(wait ? TimeSpan.FromSeconds(20) : TimeSpan.Zero, token)) return;
        var uploaded = false;
        try
        {
            var settings = Load(); if (!settings.Enabled) return;
            var key = Key(settings); if (key.Length == 0 || !Directory.Exists(Root)) return;
            ValidateEndpoint(settings.Endpoint);
            // Lock files left by earlier versions (whose reports are gone) are removed; one still in use cannot be deleted and stays.
            foreach (var orphan in Directory.GetFiles(Root, "*.pending.lock"))
                if (!File.Exists(orphan[..^".lock".Length]) && DateTime.UtcNow - File.GetLastWriteTimeUtc(orphan) > TimeSpan.FromMinutes(1))
                    try { File.Delete(orphan); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (Directory.GetFiles(Root, "*.pending").Length == 0) return;
            using var http = ReportRoute.CreateClient(settings.Endpoint, settings.RouteThroughVpn, TimeSpan.FromSeconds(30), out var noRoute);
            if (http == null) { LastStatus = "Reports are queued. " + noRoute; return; }
            foreach (var path in Directory.GetFiles(Root, "*.pending").OrderBy(UploadPriority).ThenBy(File.GetCreationTimeUtc))
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    // The lock file removes itself when released, so no .lock files are left behind.
                    using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                    if (!File.Exists(path)) continue;
                    JobReport report;
                    try
                    {
                        report = JsonSerializer.Deserialize<JobReport>(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser))
                            ?? throw new JsonException("Missing queued report.");
                        if (string.IsNullOrWhiteSpace(report.Id) || report.Screenshot == null || string.IsNullOrWhiteSpace(report.Endpoint))
                            throw new JsonException("Incomplete queued report.");
                    }
                    catch (Exception ex) when (ex is CryptographicException or JsonException)
                    {
                        // Preserve unreadable bytes for recovery without blocking every later job's report.
                        File.Move(path, path + ".unreadable-" + Guid.NewGuid().ToString("N"));
                        LastStatus = "An unreadable report was preserved in the reports folder; other uploads will continue.";
                        continue;
                    }
                    if (report.Endpoint != settings.Endpoint) { LastStatus = "A queued report belongs to a different endpoint; it was not sent."; continue; }
                    using var form = new MultipartFormDataContent();
                    var steps = report.Metadata?.Steps ?? [];
                    var data = JsonSerializer.SerializeToNode(new { job_id = report.Id, name = report.Name, started_at = report.Started.ToString("O"),
                        capture = report.Capture == null ? null : new { id = report.Capture.Id, number = report.Capture.Number, label = report.Capture.Label, kind = report.Capture.Kind, phase = report.Capture.Phase, at = report.Capture.At.ToString("O"), recipe_id = report.Capture.RecipeId, recipe_revision = report.Capture.RecipeRevision, recipe_name = report.Capture.RecipeName, step_id = report.Capture.StepId },
                        finished_at = report.Action != "finish" ? null : report.Finished.ToString("O"), status = report.Status, ip = report.Metadata?.PublicIp, user_agent = report.Metadata?.UserAgent,
                        run_log = string.IsNullOrEmpty(report.Metadata?.RunLog) ? null : report.Metadata.RunLog,
                        error = report.Action == "start" || report.Status == "success" ? null : report.Metadata?.Error,
                        steps = steps.Count == 0 ? null : steps.Select(s => new { run = s.Run, number = s.Number, label = s.Label, action = s.Action, status = s.Status, seconds = s.Seconds, error = s.Error, recipe_id = s.RecipeId, recipe_revision = s.RecipeRevision, recipe_name = s.RecipeName, step_id = s.StepId }),
                        details = new { comments = report.Metadata?.Comments, iteration = report.Iteration, screenshot_note = report.CaptureError,
                            screenshots = report.Screenshots, screenshot_policy = report.ScreenshotPolicy,
                            vpn_profile = report.Metadata?.VpnProfile, vpn_endpoint = report.Metadata?.VpnEndpoint,
                            vpn_verification = report.Metadata?.VpnVerification, vpn_checked_at = report.Metadata?.VpnCheckedAt,
                            vpn_country = report.Metadata?.Country, vpn_city = report.Metadata?.City, run_mode = report.Metadata?.RunMode,
                            app_version = report.Metadata?.AppVersion, browser_version = report.Metadata?.BrowserVersion, completed_steps = report.Metadata?.CompletedSteps,
                            failed_step = report.Metadata?.FailedStep, failed_action = report.Metadata?.FailedAction,
                            duration_seconds = Math.Max(0, (report.Finished - report.Started).TotalSeconds) } })!;
                    // A force run also says which website request it answers; ordinary reports are sent exactly as before.
                    if (report.Metadata?.ForceRequestId is { } forceRequest)
                    {
                        var details = data["details"]!.AsObject();
                        details["force_request_id"] = forceRequest; details["attempt"] = report.Metadata.Attempt ?? 1;
                        if (report.Action == "start") { data["step"] = "Starting"; if (report.Metadata.ExpectedSeconds is { } expected) data["expected_seconds"] = expected; }
                    }
                    form.Add(new StringContent(data.ToJsonString()), "data");
                    if (report.Screenshot.Length > 0) { var img = new ByteArrayContent(report.Screenshot); img.Headers.ContentType = new("image/png"); form.Add(img, "screenshot", "browser.png"); }
                    using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint + "?action=" + (report.Action is "start" or "checkpoint" ? report.Action : "finish")) { Content = form };
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TestIsolation.Active && UploadTimeoutForChecks is { } timeout ? timeout : TimeSpan.FromSeconds(30));
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                    ServerCallLog.Write(report.Action is "start" or "checkpoint" ? report.Action : "finish", report.Id, (int)response.StatusCode);
                    if (!response.IsSuccessStatusCode) { LastStatus = $"Report upload returned HTTP {(int)response.StatusCode}; report remains queued."; break; }
                    await response.Content.LoadIntoBufferAsync(65536, deadline.Token);
                    using var ack = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
                    var root = ack.RootElement;
                    if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True
                        || !root.TryGetProperty("job_id", out var id) || id.GetString() != report.Id
                        || (report.Screenshot.Length > 0 && (!root.TryGetProperty("screenshots", out var count) || count.GetInt32() < 1)))
                        throw new InvalidDataException("Incomplete acknowledgement.");
                    File.Delete(path); uploaded = true; LastStatus = "Report uploaded successfully at " + DateTimeOffset.Now.ToString("HH:mm:ss") + ".";
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (IOException) { LastStatus = "Report is busy or unavailable; it remains queued."; }
                catch { LastStatus = "Upload could not be confirmed; report remains queued for retry."; break; }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { LastStatus = "Reporting could not start. Review the endpoint and API key."; }
        finally
        {
            UploadGate.Release();
            if (uploaded) _ = Task.Run(async () => { await Task.Delay(250); await FlushAsync(); });
        }
    }
}

/// <summary>One in-flight preview upload per run. Previews are disposable; final reports stay durable.</summary>
public sealed class LiveJobScreenshots : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Task _loop;
    public LiveJobScreenshots(JobReportSettings settings, string id, string name, DateTimeOffset started,
        Func<Task<byte[]>> capture, CancellationToken runToken, Func<string?>? step = null)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        _loop = RunAsync(settings, id, name, started, capture, step);
    }
    private async Task RunAsync(JobReportSettings settings, string id, string name, DateTimeOffset started, Func<Task<byte[]>> capture, Func<string?>? step)
    {
        try
        {
            JobReporting.ValidateEndpoint(settings.Endpoint);
            var key = JobReporting.Key(settings);
            HttpClient? http = null;
            try
            {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(step == null ? 3 : 5));
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                try
                {
                    // No heartbeat is sent without a successful capture. A frozen/crashed browser can become stuck.
                    var png = await capture().WaitAsync(_stop.Token);
                    if (png.Length == 0 || png.Length > 20 * 1024 * 1024) continue;
                    using var form = new MultipartFormDataContent();
                    form.Add(new StringContent(step == null ? JsonSerializer.Serialize(new { job_id = id, name, started_at = started.ToString("O") })
                        : JsonSerializer.Serialize(new { job_id = id, name, started_at = started.ToString("O"), step = step() ?? "Running" })), "data");
                    var image = new ByteArrayContent(png); image.Headers.ContentType = new("image/png");
                    form.Add(image, "screenshot", "live.png");
                    using var request = new HttpRequestMessage(HttpMethod.Post, settings.Endpoint + "?action=snapshot") { Content = form };
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    // Previews follow the same routing rule; without a verified tunnel this tick sends nothing.
                    http ??= ReportRoute.CreateClient(settings.Endpoint, settings.RouteThroughVpn, TimeSpan.FromSeconds(5), out _);
                    if (http == null) continue;
                    using var response = await http.SendAsync(request, _stop.Token);
                    ServerCallLog.Write("snapshot", id, (int)response.StatusCode, step?.Invoke());
                    if (response.StatusCode == System.Net.HttpStatusCode.Conflict) break; // terminal job
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                catch (Exception) { http?.Dispose(); http = null; /* Preserve the last server image; next tick retries (and re-checks the route). */ }
            }
            }
            finally { http?.Dispose(); }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception) { /* Reporting must never interrupt replay. */ }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _loop;
        _stop.Dispose();
    }
}
