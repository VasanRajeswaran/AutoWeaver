using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;

namespace AutoWeaver.Services;

/// <summary>The Studio browser (or its page) stopped while AutoWeaver was waiting on it.</summary>
public sealed class BrowserLostException(string message) : InvalidOperationException(message);

/// <summary>
/// WebView2 script and DevTools calls do not complete when the browser process dies (verified: a Studio run then
/// waited forever and the window hung). Every such call made by the Studio goes through these guarded versions, which
/// fail at once with a clear message when the browser process or the page's renderer is lost. A renderer loss is
/// cleared as soon as a page loads again; a browser loss lasts until the browser is released and a new one starts.
/// </summary>
public static class BrowserCrashGuard
{
    /// <summary>Checks only (AW_TRACE_CRASH = a file path): synchronous breadcrumbs for diagnosing a hang.</summary>
    public static void Trace(string what)
    {
        if (TraceSink is { } sink) { try { sink(what); } catch (Exception) { } }
        if (!TestIsolation.Active || Environment.GetEnvironmentVariable("AW_TRACE_CRASH") is not { Length: > 0 } file) return;
        try { System.IO.File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} [{Environment.CurrentManagedThreadId}] {what}{Environment.NewLine}"); } catch (Exception) { }
    }

    /// <summary>Checks only: receives the same breadcrumbs in memory (the Stop-latency check times each phase with them).</summary>
    internal static Action<string>? TraceSink { get; set; }

    private sealed class State
    {
        public TaskCompletionSource Lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Reason = "";
        public bool BrowserGone;
    }
    private static readonly ConditionalWeakTable<CoreWebView2, State> States = new();

    public static void Track(CoreWebView2 core) => States.AddOrUpdate(core, new State());

    /// <summary>Called from ProcessFailed: the browser process exited, or the page's renderer did.</summary>
    public static void MarkLost(CoreWebView2 core, CoreWebView2ProcessFailedKind kind)
    {
        Trace("MarkLost " + kind);
        // 0.20.0: FrameRenderProcessExited is NOT a lost page: only one frame's renderer (for example a cross-site ad frame)
        // ended and the page keeps working (WebView2 documentation); treating it as lost stopped whole runs falsely.
        if (kind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
        var state = States.GetOrCreateValue(core);
        state.BrowserGone |= kind == CoreWebView2ProcessFailedKind.BrowserProcessExited;
        state.Reason = kind == CoreWebView2ProcessFailedKind.BrowserProcessExited
            ? "The browser stopped unexpectedly (its process ended). The run was stopped; no action was repeated. The next operation starts a new browser."
            : "The page stopped responding (its renderer ended). The run was stopped; no action was repeated. Reload or open the page again.";
        state.Lost.TrySetResult();
    }

    /// <summary>A page loaded again after a renderer loss: calls work again.</summary>
    public static void PageRecovered(CoreWebView2 core)
    {
        if (States.TryGetValue(core, out var state) && !state.BrowserGone && state.Lost.Task.IsCompleted) States.AddOrUpdate(core, new State());
    }

    public static bool IsLost(CoreWebView2 core) => States.TryGetValue(core, out var state) && state.Lost.Task.IsCompleted;

    private static async Task<string> Race(CoreWebView2 core, Func<Task<string>> call)
    {
        var state = States.GetOrCreateValue(core);
        if (state.Lost.Task.IsCompleted) throw new BrowserLostException(state.Reason);
        Task<string> work;
        try { work = call(); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException && state.Lost.Task.IsCompleted) { throw new BrowserLostException(state.Reason); }
        if (await Task.WhenAny(work, state.Lost.Task) == work) return await work;
        Trace("guarded call failed fast (browser lost)");
        _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // observed; never awaited again
        throw new BrowserLostException(state.Reason);
    }

    /// <summary>
    /// The control's browser, or null when there is none or it has crashed. After a browser crash WebView2 throws on
    /// every read of CoreWebView2 ("no longer valid"); unguarded reads from UI code reached the global error handler.
    /// </summary>
    public static CoreWebView2? SafeCore(this Microsoft.Web.WebView2.Wpf.WebView2? control)
    {
        if (control == null) return null;
        try { return control.CoreWebView2; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The control had a browser that crashed (reads of CoreWebView2 now throw).</summary>
    public static bool HasCrashed(this Microsoft.Web.WebView2.Wpf.WebView2? control)
    {
        if (control == null) return false;
        try { _ = control.CoreWebView2; return false; }
        catch (InvalidOperationException) { return true; }
    }

    /// <summary>The control's browser for an operation: a crashed one fails with the clear message, not WebView2's.</summary>
    public static CoreWebView2 LiveCore(this Microsoft.Web.WebView2.Wpf.WebView2 control)
    {
        try { return control.CoreWebView2 ?? throw new InvalidOperationException("The Studio browser is not running."); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("no longer valid", StringComparison.OrdinalIgnoreCase))
        { throw new BrowserLostException("The browser stopped unexpectedly (its process ended). The run was stopped; no action was repeated. The next operation starts a new browser."); }
    }

    public static Task<string> GuardedScriptAsync(this CoreWebView2 core, string script) => Race(core, () => core.ExecuteScriptAsync(script));
    public static Task<string> GuardedDevToolsAsync(this CoreWebView2 core, string method, string parametersJson) => Race(core, () => core.CallDevToolsProtocolMethodAsync(method, parametersJson));
}
