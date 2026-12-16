using System.Diagnostics;

namespace AutoWeaver.Services;

public enum BrowserLifecycleState { NotStarted, Starting, Ready, Active, Idle, Paused, Stopping, Stopped, Faulted }

/// <summary>
/// Owns when a browser engine runs. Every browser-dependent operation (navigation, recording, inspection, a run, an AI
/// task, a capture) holds a lease; the browser starts on the first request (once, however many arrive together), and
/// when the last lease ends it is released only if the host says no session needs preserving (for the Studio: the page
/// is blank because AutoWeaver made it blank, never a page the user is reading). A paused run still holds its lease, so
/// a paused browser is never released. A short grace period absorbs back-to-back operations; any new request cancels a
/// pending release, and a release that has begun completes before a new start begins (no start can attach to a browser
/// being disposed). All transitions run on the caller's synchronization context (the UI thread for the Studio).
/// </summary>
public sealed class BrowserLifecycle
{
    private readonly Func<string,CancellationToken, Task> _start;
    private readonly Func<Task> _stop;
    private readonly Func<bool> _sessionNeeded;
    private readonly Func<bool> _enabled;
    private readonly object _gate = new();
    private Task? _starting, _stopping;
    private CancellationTokenSource? _idle;
    private int _leases, _paused;
    private BrowserLifecycleState _state = BrowserLifecycleState.NotStarted;

    public BrowserLifecycle(string name, Func<CancellationToken, Task> start, Func<Task> stop, Func<bool> sessionNeeded, TimeSpan grace, Func<bool>? enabled = null)
        : this(name, (_, token) => start(token), stop, sessionNeeded, grace, enabled) { }

    internal BrowserLifecycle(string name, Func<string,CancellationToken, Task> start, Func<Task> stop, Func<bool> sessionNeeded, TimeSpan grace, Func<bool>? enabled = null)
    {
        Name = name; _start = start; _stop = stop; _sessionNeeded = sessionNeeded; Grace = grace; _enabled = enabled ?? (() => true);
    }

    public string Name { get; }
    public TimeSpan Grace { get; set; }
    public BrowserLifecycleState State { get { lock (_gate) return _state; } }
    public int Leases { get { lock (_gate) return _leases; } }
    /// <summary>Starts and stops so far (diagnostics and leak tests).</summary>
    public int Starts { get; private set; }
    public int Stops { get; private set; }
    public string? LastFault { get; private set; }
    public event Action<BrowserLifecycleState>? StateChanged;
    public event Action<string>? Log;

    private static readonly Dictionary<BrowserLifecycleState, BrowserLifecycleState[]> Allowed = new()
    {
        [BrowserLifecycleState.NotStarted] = [BrowserLifecycleState.Starting],
        [BrowserLifecycleState.Starting] = [BrowserLifecycleState.Ready, BrowserLifecycleState.Active, BrowserLifecycleState.Faulted, BrowserLifecycleState.Stopping],
        [BrowserLifecycleState.Ready] = [BrowserLifecycleState.Active, BrowserLifecycleState.Idle, BrowserLifecycleState.Stopping],
        [BrowserLifecycleState.Active] = [BrowserLifecycleState.Idle, BrowserLifecycleState.Paused, BrowserLifecycleState.Stopping],
        [BrowserLifecycleState.Idle] = [BrowserLifecycleState.Active, BrowserLifecycleState.Stopping],
        [BrowserLifecycleState.Paused] = [BrowserLifecycleState.Active, BrowserLifecycleState.Idle],
        [BrowserLifecycleState.Stopping] = [BrowserLifecycleState.Stopped, BrowserLifecycleState.Faulted],
        [BrowserLifecycleState.Stopped] = [BrowserLifecycleState.Starting],
        [BrowserLifecycleState.Faulted] = [BrowserLifecycleState.Starting, BrowserLifecycleState.Stopped],
    };

    private void Move(BrowserLifecycleState next)
    {
        lock (_gate)
        {
            if (_state == next) return;
            if (!Allowed[_state].Contains(next)) throw new InvalidOperationException($"{Name} browser: invalid transition {_state} → {next}.");
            _state = next;
        }
        StateChanged?.Invoke(next);
    }

    /// <summary>
    /// A lease for one browser-dependent operation: starts the browser if needed and returns once it is ready. Dispose
    /// the lease when the operation ends. Cancelling while the browser starts abandons only this request: the start
    /// itself completes (or fails) and is released again if nobody else needs it.
    /// </summary>
    public async Task<IDisposable> AcquireAsync(string purpose, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Task startTask;
        lock (_gate)
        {
            _leases++;
            _idle?.Cancel(); _idle = null;
        }
        try
        {
            // A release in progress finishes first: a start never attaches to a browser that is being disposed.
            Task? stopping; lock (_gate) stopping = _stopping;
            if (stopping != null) await stopping.WaitAsync(ct);
            lock (_gate)
            {
                if (_state is BrowserLifecycleState.NotStarted or BrowserLifecycleState.Stopped or BrowserLifecycleState.Faulted && _starting == null)
                    _starting = StartCoreAsync(purpose);
                startTask = _starting ?? Task.CompletedTask;
            }
            await startTask.WaitAsync(ct);
            if (State is BrowserLifecycleState.Ready or BrowserLifecycleState.Idle) Move(BrowserLifecycleState.Active);
            if (State == BrowserLifecycleState.Faulted) throw new InvalidOperationException($"The {Name} browser could not start: {LastFault}");
            return new Lease(this, purpose);
        }
        catch
        {
            Release(purpose, failed: true);
            throw;
        }
    }

    private async Task StartCoreAsync(string purpose)
    {
        // Publish the in-flight task before invoking the host. A synchronous return or throw
        // must not assign a completed task back over the finally block's null.
        await Task.Yield();
        var context = SynchronizationContext.Current;
        LastFault = null;
        Move(BrowserLifecycleState.Starting);
        Log?.Invoke($"{Name} browser: starting ({purpose}).");
        try
        {
            await _start(purpose,CancellationToken.None);
            Starts++;
            Move(BrowserLifecycleState.Ready);
            Log?.Invoke($"{Name} browser: ready.");
            // Every request that asked for this start was cancelled meanwhile: nobody owns the browser, so it is released
            // (otherwise it would run unowned until the next operation).
            bool unowned; lock (_gate) unowned = _leases == 0;
            // On the caller's context (the UI thread for the Studio), like every other transition; a thread-pool fallback without one.
            if (unowned)
            {
                const string why = "the request that started it was cancelled";
                if (context != null) context.Post(_ => _ = ReleaseIfUnusedAsync(why, immediately: true), null);
                else _ = Task.Run(async () => { await Task.Yield(); await ReleaseIfUnusedAsync(why, immediately: true); });
            }
        }
        catch (Exception ex)
        {
            LastFault = ex.Message;
            Move(BrowserLifecycleState.Faulted);
            Log?.Invoke($"{Name} browser: could not start: {ex.Message}");
        }
        finally { lock (_gate) _starting = null; }
    }

    /// <summary>A run paused by the user or waiting for approval: its lease stays, and the browser is never released.</summary>
    public void Pause() { lock (_gate) _paused++; if (State == BrowserLifecycleState.Active) Move(BrowserLifecycleState.Paused); }
    public void Resume() { lock (_gate) _paused = Math.Max(0, _paused - 1); if (State == BrowserLifecycleState.Paused && _paused == 0) Move(BrowserLifecycleState.Active); }

    private void Release(string purpose, bool failed = false)
    {
        bool last;
        lock (_gate) { _leases = Math.Max(0, _leases - 1); last = _leases == 0; }
        if (!last) return;
        if (State is BrowserLifecycleState.Active or BrowserLifecycleState.Paused) Move(BrowserLifecycleState.Idle);
        if (!failed || State is BrowserLifecycleState.Idle or BrowserLifecycleState.Ready) _ = ReleaseIfUnusedAsync("the last operation ended (" + purpose + ")");
    }

    /// <summary>
    /// Releases the browser if nothing holds it and no session needs preserving (after the grace period). Called when
    /// the last lease ends and when the host returns the browser to its empty state (for example "Close page").
    /// </summary>
    /// <param name="evenIfKeptRunning">Release even when the host keeps the browser running between uses (the end of a
    /// run: its page has been emptied, so nothing is lost, and the Studio returns to its logo).</param>
    public async Task ReleaseIfUnusedAsync(string why, bool immediately = false, bool evenIfKeptRunning = false)
    {
        CancellationTokenSource idle;
        lock (_gate)
        {
            if (_leases > 0 || _state is not (BrowserLifecycleState.Idle or BrowserLifecycleState.Ready)) return;
            _idle?.Cancel();
            idle = _idle = new CancellationTokenSource();
        }
        try { if (!immediately && Grace > TimeSpan.Zero) await Task.Delay(Grace, idle.Token); }
        catch (OperationCanceledException) { return; }
        // The host is asked OUTSIDE the lock (0.20.4): the Studio's answer comes from its UI thread (Dispatcher.Invoke), and
        // asking while holding the lock from another thread deadlocked when the UI thread meanwhile wanted the lock (a new
        // request, a lease ending, a pause). Leases and state are checked again under the lock below.
        lock (_gate) if (idle.IsCancellationRequested || _leases > 0 || _state is not (BrowserLifecycleState.Idle or BrowserLifecycleState.Ready) || _stopping != null) return;
        // 0.20.5: the host's answer can fail (the Studio asks its UI thread, which is gone once the app is shutting down).
        // That throw escaped this fire-and-forget task unobserved; now an unanswerable question keeps the browser (the
        // window's own close disposes it) and is logged.
        bool keep;
        try { keep = (!evenIfKeptRunning && !_enabled()) || _sessionNeeded(); }
        catch (Exception ex) { Log?.Invoke($"{Name} browser: kept (whether it is still needed could not be checked: {ex.Message})."); return; }
        if (keep) return;
        Task stopTask;
        lock (_gate)
        {
            if (idle.IsCancellationRequested || _leases > 0 || _state is not (BrowserLifecycleState.Idle or BrowserLifecycleState.Ready) || _stopping != null) return;
            if (ReferenceEquals(_idle, idle)) _idle = null;
            _stopping = stopTask = StopCoreAsync(why);
        }
        await stopTask;
    }

    private async Task StopCoreAsync(string why)
    {
        // As with start, the callback can complete synchronously or re-enter AcquireAsync.
        await Task.Yield();
        Move(BrowserLifecycleState.Stopping);
        Log?.Invoke($"{Name} browser: releasing ({why}).");
        try
        {
            await _stop();
            Stops++;
            Move(BrowserLifecycleState.Stopped);
            Log?.Invoke($"{Name} browser: stopped; it starts again when needed.");
        }
        catch (Exception ex)
        {
            LastFault = ex.Message;
            Move(BrowserLifecycleState.Faulted);
            Log?.Invoke($"{Name} browser: release did not complete: {ex.Message}");
        }
        finally { lock (_gate) _stopping = null; }
    }

    private sealed class Lease(BrowserLifecycle owner, string purpose) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) owner.Release(purpose); }
    }
}

/// <summary>
/// 0.20.5: a browser process AutoWeaver can prove it owns, so that a release that did not finish can end it without ever
/// touching anyone else's browser. Proof: the ID came from the live browser AutoWeaver itself started (WebView2's
/// BrowserProcessId), the process has the expected program name and started after AutoWeaver asked for it, and from that
/// moment a handle is held, so Windows cannot give the ID to another process. Ending it ends only the processes it started
/// (Process.Kill with the tree: children must have started after it).
/// </summary>
public sealed class OwnedProcess : IDisposable
{
    private readonly Process _process;
    private OwnedProcess(Process process, int id) { _process = process; Id = id; }
    public int Id { get; }

    /// <summary>Null when the process is gone, has another name, or started before <paramref name="startedNotBefore"/> (not provably the one just started).</summary>
    public static OwnedProcess? Capture(int pid, DateTime startedNotBefore, string expectedName)
    {
        Process process;
        try { process = Process.GetProcessById(pid); _ = process.SafeHandle; }   // the open handle pins the ID
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
        try
        {
            // A two-second allowance for clock granularity between the caller's timestamp and the process start time.
            if (!process.HasExited && process.StartTime >= startedNotBefore.AddSeconds(-2) && process.ProcessName.Equals(expectedName, StringComparison.OrdinalIgnoreCase))
                return new OwnedProcess(process, pid);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        process.Dispose();
        return null;
    }

    public bool HasExited { get { try { return _process.HasExited; } catch (InvalidOperationException) { return true; } } }

    /// <summary>Ends the process and what it started, off the calling thread; true once it has exited (within <paramref name="limit"/>).</summary>
    public async Task<bool> EndAsync(TimeSpan limit)
    {
        if (HasExited) return true;
        await Task.Run(() =>
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException) { }
        }).ConfigureAwait(false);
        using var wait = new CancellationTokenSource(limit);
        try { await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return HasExited; }
    }

    /// <summary>Waits (without blocking a thread) up to <paramref name="limit"/> for the process to exit by itself.</summary>
    public async Task<bool> WaitForExitAsync(TimeSpan limit)
    {
        using var wait = new CancellationTokenSource(limit);
        try { await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return HasExited; }
    }

    public void Dispose() => _process.Dispose();
}
