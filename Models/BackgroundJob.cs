using System.Text.Json.Serialization;

namespace AutoWeaver.Models;

/// <summary>Paused (0.20.5): a running job waiting at a step boundary, its browser and page kept; it still holds the worker.</summary>
public enum BackgroundJobStatus { Pending, Running, Succeeded, Failed, Cancelled, Interrupted, Paused }

/// <summary>Public queue metadata. Workflow inputs live only in a DPAPI-protected request file.</summary>
public sealed class BackgroundJob
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RequestId { get; set; } = "";
    public string WorkflowId { get; set; } = "";
    public string WorkflowName { get; set; } = "";
    public string BrowserProfile { get; set; } = "default";
    public BackgroundJobStatus Status { get; set; } = BackgroundJobStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string Message { get; set; } = "Waiting for the background worker.";
    public string ArtifactsDirectory { get; set; } = "";
    public int StepIndex { get; set; } = -1;
    public int StepTotal { get; set; }
    public int AttemptCount { get; set; }
    /// <summary>Scheduled runs: the initial attempt plus the schedule's retries, fixed when the run is claimed. 0 = default (4).</summary>
    public int MaxAttempts { get; set; }
    public double TargetRuntimeSeconds { get; set; }
    public int ErrorTimeoutMinutes { get; set; } = 15;
    /// <summary>A note about the planned time (for example a daylight-saving adjustment), logged when the run starts.</summary>
    public string? Note { get; set; }
    [JsonIgnore] public string StepDisplay => StepIndex < 0 ? "—" : $"{StepIndex + 1}/{StepTotal}";
    public bool CancelRequested { get; set; }
    // Set only when worker startup finds an unpaused run interrupted without a Stop request.
    public bool RestartEligible { get; set; }
    // A continuation follows its original schedule, without claiming another slot.
    public string? RestartOfJobId { get; set; }
    /// <summary>Pause asked for (0.20.5), persisted like CancelRequested and read by the worker every half second; cleared by Resume.</summary>
    public bool PauseRequested { get; set; }
    /// <summary>When the run actually paused at a step boundary (null while it runs).</summary>
    public DateTimeOffset? PausedAt { get; set; }
    public bool ProfileSession { get; set; }
    public string? ScheduleId { get; set; }
    public string? ScheduledRunId { get; set; }
    /// <summary>The schedule revision that claimed this run (0.20.6). A queued job from an older revision never starts.</summary>
    public int ScheduleRevision { get; set; }
    /// <summary>
    /// A force run from the jobs website: the request it answers (fr_ + 16 hex). Such a job runs one schedule's workflow
    /// once, with that schedule's request, browser profile and retry count, and never takes or moves a planned run, so
    /// <see cref="ScheduleId"/> stays null and <see cref="ForceScheduleId"/> names the schedule.
    /// </summary>
    public string? ForceRequestId { get; set; }
    public string? ForceScheduleId { get; set; }
    [JsonIgnore] public bool IsForceRun => ForceRequestId != null;
}

public sealed class BackgroundWorkerStatus
{
    public int ProcessId { get; set; }
    public DateTimeOffset? ProcessStartedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public bool StopRequested { get; set; }
    public bool Stopped { get; set; } = true;
    public string? ActiveJobId { get; set; }
    public string Message { get; set; } = "Background worker is stopped.";
    [JsonIgnore] public bool IsRunning => !Stopped && HeartbeatAt is { } at && DateTimeOffset.UtcNow - at < TimeSpan.FromSeconds(12);
}

/// <summary>Decrypted only inside the worker; never written as plaintext by the queue.</summary>
public sealed class BackgroundExecutionRequest
{
    public string? CredentialScope { get; set; }
    public string? RestartDigest { get; set; }
    public Workflow Workflow { get; set; } = new();
    public ReplayOptions Options { get; set; } = new();
    public string UserAgent { get; set; } = "";
    public string? VpnProfileId { get; set; }
    public bool CaptureTrace { get; set; }
    public bool ProfileSession { get; set; }
    /// <summary>Use the current imported VPN and user-agent pools at execution time, once per repetition.</summary>
    public bool AutoRotateIdentity { get; set; } = true;
    /// <summary>
    /// Explicit, separate opt-in to run without the VPN (local test fixtures only). False by default and for every
    /// saved request, so a job that names no VPN still requires one and refuses to start without it.
    /// </summary>
    public bool AllowDirectConnection { get; set; }
}
