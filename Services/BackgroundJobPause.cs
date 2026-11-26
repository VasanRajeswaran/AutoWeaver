namespace AutoWeaver.Services;

/// <summary>A run that can pause at its step boundaries (PlaywrightWorkflowRunner.Pause.cs).</summary>
public interface IPausableRun
{
    bool IsPaused { get; }
    bool PauseRequested { get; }
    bool RequestPause();
    void Resume();
    event Action<bool>? PauseChanged;
}

/// <summary>
/// Pause and Resume for one Server Worker job (0.20.5). The studio saves a pause request on the job in the queue, the same
/// way as a cancellation request (BackgroundJobStore.PauseJob / ResumeJob). The worker's job monitor reads it every half
/// second and passes it here; this asks the job's current runner to pause before its next step, or to continue. The
/// runner keeps its browser, page and variables while paused, and continues with the step it paused before, so no
/// completed step is repeated and no pending step is skipped.
/// <list type="bullet">
/// <item>The queue shows the job as Paused only once the runner has really paused (<see cref="BackgroundJobStore.MarkPaused"/>).</item>
/// <item>A pause lasts at most the queue's longest pause (30 minutes unless changed). Then <see cref="Update"/> returns true
/// and the worker stops the job: the browser closes and the job ends as cancelled with <see cref="StopReason"/>.</item>
/// <item>While a pause is held, a lost VPN or tunnel ends the job; it is not restarted from step 1 behind the user's back.
/// The run's route guard keeps watching while paused and blocks the browser's gateway the moment the route fails, so no
/// traffic leaves outside the VPN or gateway, paused or after Resume.</item>
/// <item>A worker restart while paused ends the job as interrupted and it is never continued or run again
/// (BackgroundJobStore.BeginWorker; BackgroundWorkerHost removes its restart checkpoint).</item>
/// </list>
/// A request that arrives before the runner has started its steps (while the VPN connects, say) is applied as soon as
/// the runner can take it, at its next step boundary. Thread-safe.
/// </summary>
public sealed class BackgroundJobPause
{
    private readonly object _gate = new();
    private readonly Action<bool, DateTimeOffset, TimeSpan> _report;
    private readonly Func<DateTimeOffset> _clock;
    private IPausableRun? _run;
    private bool _wanted;
    private DateTimeOffset? _pausedAt;
    private TimeSpan _limit = TimeSpan.FromMinutes(BackgroundJobStore.DefaultPauseLimitMinutes);

    /// <param name="report">Called when the run pauses (true) or continues (false), with the time and the pause limit; it saves the state to the queue.</param>
    public BackgroundJobPause(Action<bool, DateTimeOffset, TimeSpan> report, Func<DateTimeOffset>? clock = null)
    { _report = report; _clock = clock ?? (() => DateTimeOffset.UtcNow); }

    /// <summary>Set when the pause lasted longer than allowed and the job was stopped for it.</summary>
    public string? StopReason { get; private set; }
    /// <summary>The user wants the run paused (or it is paused): a lost route then ends the job instead of restarting it.</summary>
    public bool Held { get { lock (_gate) return _wanted || _pausedAt != null; } }

    /// <summary>The runner now running this job's steps. Applies a pause asked for before it existed.</summary>
    public void Attach(IPausableRun run)
    {
        lock (_gate) _run = run;
        run.PauseChanged += OnPauseChanged;
        Apply();
    }

    public void Detach(IPausableRun run)
    {
        run.PauseChanged -= OnPauseChanged;
        lock (_gate) { if (ReferenceEquals(_run, run)) { _run = null; _pausedAt = null; } }
    }

    /// <summary>
    /// The queue's current wish for this job, read on the worker's beat. True when the run has been paused for longer than
    /// <paramref name="limit"/>: the caller then stops the job (and <see cref="StopReason"/> says why).
    /// </summary>
    public bool Update(bool pauseWanted, TimeSpan limit)
    {
        DateTimeOffset? pausedAt;
        lock (_gate) { _wanted = pauseWanted; _limit = limit; pausedAt = _pausedAt; }
        Apply();
        if (pausedAt is not { } at || _clock() - at < limit) return false;
        StopReason ??= $"Stopped: the run stayed paused for longer than {Describe(limit)} (the longest pause allowed), so its browser was closed. Steps that finished before the pause were not rolled back.";
        return true;
    }

    private void Apply()
    {
        IPausableRun? run; bool wanted;
        lock (_gate) { run = _run; wanted = _wanted; }
        if (run == null) return;
        // RequestPause writes to the run's log from this (the monitor's) thread. The pause is already recorded before it logs,
        // so a log write that collides with the run's own is ignored: it must never reach the monitor, which stops the job
        // on any error.
        try
        {
            if (wanted) { if (!run.IsPaused && !run.PauseRequested) run.RequestPause(); }   // false until its steps begin: asked again next beat
            else if (run.IsPaused || run.PauseRequested) run.Resume();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
    }

    private void OnPauseChanged(bool paused)
    {
        var now = _clock(); TimeSpan limit;
        lock (_gate) { _pausedAt = paused ? now : null; limit = _limit; }
        try { _report(paused, now, limit); }
        catch (Exception) { /* A busy queue file: the job's state is corrected by its next progress or completion. */ }
    }

    public static string Describe(TimeSpan span) =>
        span.TotalMinutes < 60 ? $"{(int)Math.Round(span.TotalMinutes)} minutes"
        : span.TotalMinutes % 60 == 0 ? (span.TotalHours == 1 ? "1 hour" : $"{(int)span.TotalHours} hours") : $"{(int)span.TotalHours} h {span.Minutes} min";
}
