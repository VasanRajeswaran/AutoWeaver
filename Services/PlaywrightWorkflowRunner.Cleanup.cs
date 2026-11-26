using System.IO;
using Microsoft.Playwright;

namespace AutoWeaver.Services;

/// <summary>
/// The end of a Background run, in a fixed order: the browser closes (Stop starts that at once), then the driver stops,
/// then the kill-on-close job ends anything left, then the temporary profile is deleted.
/// <para>
/// 0.20.4: Stop once took 10.1 s instead of about 0.35 s. Stop started the browser's close, but the cleanup did not wait
/// for it: a second <c>CloseAsync</c> (from disposing the context) returns at once while a close is in progress, so the
/// driver was told to exit while its browser was still closing. The driver then force-closes the browser itself, and
/// when that was slow the session waited its whole 10 s limit before ending it (the traces showed the driver stopping
/// before the context had closed, and the driver's own log never reached "process did exit"). Now the close is started
/// once and awaited (bounded) before the driver stops, and a driver whose browser has closed is given a short limit.
/// </para>
/// </summary>
public sealed partial class PlaywrightWorkflowRunner
{
    /// <summary>How long the run's cleanup waits for the browser to close before the driver is stopped (which ends it).</summary>
    internal static readonly TimeSpan BrowserCloseLimit = TimeSpan.FromSeconds(10);

    /// <summary>Closes the browser once, whoever asks first (Stop, or the end of the run), and makes the cleanup wait for that close.</summary>
    private sealed class ContextCloser(IBrowserContext context, PlaywrightSession session) : IAsyncDisposable
    {
        private readonly Lazy<Task> _closing = new(() => CloseQuietly(context), LazyThreadSafetyMode.ExecutionAndPublication);
        /// <summary>Starts the close (from the Stop's cancellation callback: it must not block, and it does not).</summary>
        public void Start() => _ = _closing.Value;
        public async ValueTask DisposeAsync()
        {
            var closing = _closing.Value;
            if (await Task.WhenAny(closing, Task.Delay(BrowserCloseLimit)) == closing)
            {
                session.BrowserClosed();
                BrowserCrashGuard.Trace("bg: browser closed");
            }
            else BrowserCrashGuard.Trace("bg: browser did not close in time; the driver ends it");
        }
    }

    /// <summary>
    /// The run's temporary browser profile. Deleted off the run's thread once the browser has gone; a file the browser
    /// still holds for a moment is retried (as for the agent's browser), and a profile that cannot be deleted never turns
    /// the run's result into a failure: it is logged, and the next session cleanup removes it.
    /// </summary>
    private sealed class TemporaryProfileLease(Action<string>? log) : IAsyncDisposable
    {
        private readonly TemporaryBrowserProfile _profile = new();
        public string DirectoryPath => _profile.DirectoryPath;
        public async ValueTask DisposeAsync()
        {
            var deleted = await Task.Run(async () =>
            {
                for (var attempt = 0; attempt < 40; attempt++)
                {
                    try { _profile.Dispose(); return true; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await Task.Delay(250); }
                }
                return !Directory.Exists(_profile.DirectoryPath);
            });
            BrowserCrashGuard.Trace(deleted ? "bg: profile deleted" : "bg: profile not deleted");
            if (!deleted) log?.Invoke("WARNING: the run's temporary browser profile could not be deleted yet; the next session cleanup removes it.");
        }
    }

    /// <summary>A trace breadcrumb written when its scope ends (shows the order and timing of the run's cleanup).</summary>
    private sealed class Breadcrumb(string what) : IDisposable { public void Dispose() => BrowserCrashGuard.Trace(what); }
}
