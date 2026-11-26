using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace AutoWeaver.Services;

/// <summary>
/// 0.20.4: one way to run a short helper command and read its output. Before, several callers read standard output to
/// the end and only then called WaitForExit(timeout): the read itself has no timeout (a hung helper hung the caller for
/// ever), standard error was never drained (a helper that fills that pipe blocks), and a timed-out helper was left running.
/// Here both pipes are drained at once, the wait is bounded, and on timeout the whole process tree is ended.
/// <para>
/// 0.20.5: Windows' own tools named without a folder (powershell.exe, cmd.exe, ipconfig.exe, ...) are started from the
/// Windows folder by full path. Before, Windows searched for them in the current folder and along PATH first:
/// powershell.exe is not in System32 itself, so a powershell.exe in the current folder or in any earlier PATH folder ran
/// instead, with the caller's rights (the SYSTEM sync, an elevated Install). Standard input can carry data (the firewall
/// scripts, which no longer exist as files), and a cancellation ends the process tree like a timeout does.
/// </para>
/// </summary>
public static class ProcessRunner
{
    public sealed record Result(int ExitCode, string Output, string Error, bool TimedOut);

    public static Result Run(string file, string arguments, TimeSpan timeout, string? input = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(SystemTool(file), arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        if (input != null) { info.RedirectStandardInput = true; info.StandardInputEncoding = new System.Text.UTF8Encoding(false); }
        using var process = Process.Start(info) ?? throw new InvalidOperationException(file + " could not be started.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        // The input is written off this thread and the pipe closed: a helper that never reads it cannot block the bounded wait.
        Task feed = input == null ? Task.CompletedTask : Task.Run(async () =>
        {
            try { await process.StandardInput.WriteAsync(input); await process.StandardInput.FlushAsync(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { /* the helper ended or closed its input */ }
            finally { try { process.StandardInput.Close(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { } }
        });
        bool exited;
        using (ct.Register(() => End(process)))
            exited = process.WaitForExit(timeout);
        if (!exited || ct.IsCancellationRequested)
        {
            End(process);
            // The pipes close once the tree has ended; never wait on them for long.
            Drain(output, error, TimeSpan.FromSeconds(5));
            ct.ThrowIfCancellationRequested();
            return new(-1, output.IsCompletedSuccessfully ? output.Result : "", error.IsCompletedSuccessfully ? error.Result : "", true);
        }
        // A grandchild that inherited the pipes could keep them open after the helper exited: bounded too.
        Drain(output, error, TimeSpan.FromSeconds(10));
        _ = feed.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return new(process.ExitCode, output.IsCompletedSuccessfully ? output.Result : "", error.IsCompletedSuccessfully ? error.Result : "", false);
    }

    /// <summary>
    /// The full path of a Windows tool given by bare name (no folder): System32, or for powershell.exe its own folder
    /// under System32. Anything else (a path, or a name Windows does not have) is returned unchanged.
    /// </summary>
    public static string SystemTool(string file)
    {
        if (file.Length == 0 || file.IndexOfAny(['\\', '/', ':']) >= 0) return file;
        var system = Environment.SystemDirectory;
        foreach (var candidate in new[] { Path.Combine(system, file), Path.Combine(system, "WindowsPowerShell", "v1.0", file) })
            if (File.Exists(candidate)) return candidate;
        return file;
    }

    private static void Drain(Task<string> output, Task<string> error, TimeSpan limit)
    {
        try { Task.WaitAll([output, error], limit); }
        catch (AggregateException) { /* a pipe broke while the tree was ended: whatever was read is kept */ }
    }

    /// <summary>Ends a process and everything it started; an already-exited process is fine.</summary>
    public static void End(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
    }
}
