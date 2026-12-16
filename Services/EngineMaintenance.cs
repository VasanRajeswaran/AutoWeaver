using System.Diagnostics;
using System.IO;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// When to run an engine update pass: every 24 hours (and at start-up when due), or sooner when an expedited check is
/// requested (Preferences › System › Browser & engine updates › Check now, which also forces a re-test). Never while another pass
/// runs, and never when a scheduled run is due within 20 minutes, so testing never competes with a planned run.
/// The pass is a separate process (AutoWeaver.exe --engine-update), so the worker keeps serving jobs meanwhile.
/// </summary>
public static class EngineMaintenance
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    /// <summary>How soon a failed or interrupted update is tried again while the private background browser is missing.</summary>
    public static readonly TimeSpan MissingBrowserRetry = TimeSpan.FromMinutes(15);
    public static string ExpediteFlag => Path.Combine(EngineStore.Root, "check-now.flag");

    internal static bool RunDueSoon(IEnumerable<WorkflowSchedule>? schedules)
    {
        var soon = DateTimeOffset.UtcNow.AddMinutes(20);
        return schedules?.Any(s => s.Enabled && s.Slots.Any(slot =>
            slot.Status is ScheduledRunStatus.Pending or ScheduledRunStatus.Running && slot.DueAt <= soon)) == true;
    }

    public static bool StartUpdateIfDue(IEnumerable<WorkflowSchedule>? schedules) =>
        StartUpdateIfDue(RunDueSoon(schedules), CancellationToken.None);

    internal static bool StartUpdateIfDue(bool dueSoon, CancellationToken lifetime)
    {
        try
        {
            if (lifetime.IsCancellationRequested || TestIsolation.Active) return false;
            var manifest = EngineStore.Load();
            var expedite = File.Exists(ExpediteFlag);
            if (!manifest.TestNewerVersions && !expedite) return false;
            // A new AutoWeaver release looks again at once (it may accept a version an older build rejected).
            var newRelease = manifest.AutoWeaverVersion.Length > 0 && manifest.AutoWeaverVersion != (typeof(EngineMaintenance).Assembly.GetName().Version?.ToString() ?? "");
            // 0.20.6 (review): with no usable background browser, runs cannot start at all (the worker waits for it), so the
            // update that installs it is tried again after MissingBrowserRetry instead of once a day, and the "runs due
            // soon" guard does not apply: those runs are waiting for this very update. Before, waiting runs blocked the
            // update and were missed for the rest of their window.
            var missingBrowser = EngineBootstrap.BackgroundBrowserNotReady() != null;
            var wait = missingBrowser ? MissingBrowserRetry : Interval;
            if (!expedite && !newRelease && manifest.LastCheck is { } last && DateTimeOffset.UtcNow - last < wait) return false;
            if (EngineStore.UpdateRunning) return false;
            if ((!missingBrowser && dueSoon) || lifetime.IsCancellationRequested) return false;
            if (expedite) try { File.Delete(ExpediteFlag); } catch { }
            Start(force: expedite);
            return true;
        }
        catch (Exception) { return false; }
    }

    private static readonly object OwnedGate = new();
    private static readonly List<Process> OwnedHelpers = new();
    private static Agent.ProcessKillJob? OwnedJob;
    private static bool Exiting;

    internal static void TrackOwnedHelper(Process process)
    {
        lock (OwnedGate)
        {
            _ = process.SafeHandle;
            if (Exiting) { try { if (!process.HasExited) process.Kill(true); } finally { process.Dispose(); } return; }
            foreach (var completed in OwnedHelpers.Where(p => p.HasExited).ToArray()) { OwnedHelpers.Remove(completed); completed.Dispose(); }
            try { OwnedJob ??= new Agent.ProcessKillJob(); OwnedJob.Add(process); } catch { /* Retained process handle remains the fallback. */ }
            OwnedHelpers.Add(process);
        }
    }

    internal static void StopOwnedHelpers()
    {
        lock (OwnedGate)
        {
            Exiting = true;
            try { OwnedJob?.Dispose(); } finally { OwnedJob = null; }
            foreach (var process in OwnedHelpers)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) { ShutdownLog.Write("Owned update helper shutdown: " + ex.GetType().Name); }
                finally { process.Dispose(); }
            }
            OwnedHelpers.Clear();
        }
    }

    public static void Start(bool force)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--engine-update");
        if (force) start.ArgumentList.Add("--force");
        lock (OwnedGate) { if (Exiting) return; if (Process.Start(start) is { } process) TrackOwnedHelper(process); }
    }

    /// <summary>Asks for a check as soon as it is safe (the worker or the studio picks it up).</summary>
    public static void RequestCheckNow()
    {
        Directory.CreateDirectory(EngineStore.Root);
        File.WriteAllText(ExpediteFlag, DateTimeOffset.UtcNow.ToString("O"));
    }
}
