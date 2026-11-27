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

    public static bool StartUpdateIfDue(IEnumerable<WorkflowSchedule>? schedules)
    {
        try
        {
            if (TestIsolation.Active) return false;   // a test never starts a real update pass
            var manifest = EngineStore.Load();
            var expedite = File.Exists(ExpediteFlag);
            if (!manifest.AutoUpdate && !expedite) return false;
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
            var soon = DateTimeOffset.UtcNow.AddMinutes(20);
            if (!missingBrowser && schedules?.Any(s => s.Enabled && s.Slots.Any(slot => slot.Status is ScheduledRunStatus.Pending or ScheduledRunStatus.Running && slot.DueAt <= soon)) == true) return false;
            if (expedite) try { File.Delete(ExpediteFlag); } catch { }
            Start(force: expedite);
            return true;
        }
        catch (Exception) { return false; }
    }

    public static void Start(bool force)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--engine-update");
        if (force) start.ArgumentList.Add("--force");
        Process.Start(start)?.Dispose();
    }

    /// <summary>Asks for a check as soon as it is safe (the worker or the studio picks it up).</summary>
    public static void RequestCheckNow()
    {
        Directory.CreateDirectory(EngineStore.Root);
        File.WriteAllText(ExpediteFlag, DateTimeOffset.UtcNow.ToString("O"));
    }
}
