using System.Diagnostics;
using System.Reflection;
using Microsoft.Playwright;
using AutoWeaver.Services.Agent;

namespace AutoWeaver.Services;

/// <summary>
/// A Playwright driver whose shutdown can never freeze the caller. Playwright's own Dispose closes the driver's input and
/// then waits for the driver process with no time limit, on the calling thread. After the browser crashed, that wait
/// lasted minutes and, called from the window's thread, froze AutoWeaver (verified by the fault matrix). Here the
/// shutdown runs off the calling thread, is awaited for a bounded time, and a driver that still has not exited is ended
/// with its own process tree (this run's driver and the browser it started: nothing else).
/// </summary>
public sealed class PlaywrightSession : IAsyncDisposable
{
    // Dedicated background processes only. V8 can otherwise expand the young
    // generation to 64 MiB on a large machine during long runs. This limits a
    // semi-space, not the total heap or the memory available to a web page.
    internal const string WorkerNodeOptions = "--max-semi-space-size=8";
    internal static void ConfigureWorkerMemory()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NODE_OPTIONS")))
            Environment.SetEnvironmentVariable("NODE_OPTIONS", WorkerNodeOptions, EnvironmentVariableTarget.Process);
    }

    public static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(10);
    /// <summary>
    /// The limit once the owner has seen its browser close: the driver then has nothing left to close and exits within a
    /// fraction of a second (about 0.3 s measured), so waiting the full <see cref="ShutdownLimit"/> would only delay Stop.
    /// </summary>
    public static readonly TimeSpan ClosedBrowserShutdownLimit = TimeSpan.FromSeconds(3);

    public IPlaywright Playwright { get; }
    private readonly Process? _driver;
    private ProcessKillJob? _job;
    private int _disposed;
    private volatile bool _browserClosed;

    private PlaywrightSession(IPlaywright playwright, Process? driver, ProcessKillJob? job) { Playwright = playwright; _driver = driver; _job = job; }

    /// <param name="killOnClose">
    /// The driver joins a kill-on-close job before it starts a browser, so the browser and all its helper processes are
    /// in it too: whatever is still running when this session ends is ended with it, and Windows ends them all if
    /// AutoWeaver itself ends (even by a crash). <see cref="TiedToProcess"/> tells whether that worked.
    /// </param>
    public static async Task<PlaywrightSession> StartAsync(bool killOnClose = false)
    {
        var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        var driver = DriverOf(playwright);
        ProcessKillJob? job = null;
        if (killOnClose && driver != null)
        {
            try { job = new ProcessKillJob(); if (!job.Add(driver)) { job.Dispose(); job = null; } }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { job?.Dispose(); job = null; }
        }
        return new PlaywrightSession(playwright, driver, job);
    }

    /// <summary>The driver and every process it starts are in a kill-on-close job (see <see cref="StartAsync"/>).</summary>
    public bool TiedToProcess => _job != null;
    /// <summary>The driver's process id (null when it could not be found).</summary>
    public int? DriverId { get { try { return _driver?.Id; } catch (InvalidOperationException) { return null; } } }

    /// <summary>The owner saw its browser close: the driver gets <see cref="ClosedBrowserShutdownLimit"/> to exit.</summary>
    public void BrowserClosed() => _browserClosed = true;

    /// <summary>The driver process (Playwright does not expose it; found through its connection's close handler). Null if not found.</summary>
    internal static Process? DriverOf(IPlaywright playwright)
    {
        try
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            object? connection = null;
            for (var type = playwright.GetType(); type != null && connection == null; type = type.BaseType)
                connection = type.GetField("_connection", any)?.GetValue(playwright);
            if (connection?.GetType().GetField("Close", any)?.GetValue(connection) is not Delegate close) return null;
            foreach (var handler in close.GetInvocationList())
            {
                if (handler.Target == null) continue;
                foreach (var field in handler.Target.GetType().GetFields(any))
                    if (field.GetValue(handler.Target) is { } transport && transport.GetType().GetField("_process", any)?.GetValue(transport) is Process process)
                        return process;
            }
        }
        catch (Exception) { }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try
        {
            BrowserCrashGuard.Trace("playwright: stopping driver");
            var shutdown = Task.Run(Playwright.Dispose);
            if (await Task.WhenAny(shutdown, Task.Delay(_browserClosed ? ClosedBrowserShutdownLimit : ShutdownLimit)).ConfigureAwait(false) == shutdown)
            {
                try { await shutdown.ConfigureAwait(false); } catch (Exception) { }
                BrowserCrashGuard.Trace("playwright: driver stopped");
                return;
            }
            BrowserCrashGuard.Trace("playwright: driver did not stop; ending it");
            try { if (_driver is { HasExited: false }) _driver.Kill(entireProcessTree: true); } catch (Exception) { }
            _ = shutdown.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        finally { Interlocked.Exchange(ref _job, null)?.Dispose(); }   // ends any process of this session that is still running
    }
}
