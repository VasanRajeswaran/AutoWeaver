using System.IO;
using System.Text.Json;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;
public partial class MainWindow
{
    private void InstallDisplayDriver_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_running || _engine.IsRecording) { Log("Stop recording or replay before installing the display driver."); return; }
        new DisplayDriverWindow { Owner = this }.ShowDialog();
    }
    private void InstallServerWorker_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_running || _engine.IsRecording) { Log("Stop recording or replay before installing the server worker."); return; }
        new ServerWorkerWindow { Owner = this }.ShowDialog();
    }
    private void KillSwitch_Click(object sender, System.Windows.RoutedEventArgs e) => new KillSwitchWindow { Owner = this }.ShowDialog();
    private readonly BackgroundWorkerClient _unattendedWorker = new();
    private DateTimeOffset _lastWorkerRefresh;
    private void SaveUnattendedSchedule(WorkflowSchedule schedule)
    {
        var original = _store.LoadAll().SingleOrDefault(w => w.Id == schedule.WorkflowId)
            ?? throw new InvalidOperationException("The scheduled workflow could not be loaded.");
        var workflow = JsonSerializer.Deserialize<Workflow>(JsonSerializer.Serialize(original))!;
        workflow.ExecutionMode = "background"; workflow.Headless = true;
        // A schedule that is switched off (for example, just imported) is saved even if a run could not start yet;
        // its inputs are checked when it is turned on.
        var options = schedule.Enabled ? ScheduledOptions(workflow) : new ReplayOptions { RepeatCount = 1, Speed = 1 };
        options.UseWindowsCursor = false;
        _unattendedWorker.SaveSchedule(workflow, schedule, _engine.DefaultUserAgent, null, options, autoRotateIdentity: true);
        if (schedule.Enabled) _unattendedWorker.StartWorker();
    }
    private void InitializeUnattendedSchedules()
    {
        foreach (var schedule in _schedules.Where(s => s.Unattended))
        {
            try
            {
                var saved = _unattendedWorker.GetSchedule(schedule.WorkflowId);
                if (saved == null) SaveUnattendedSchedule(schedule);
                else if (saved.Enabled) _unattendedWorker.StartWorker();
            }
            catch (Exception ex) { schedule.Enabled = false; schedule.PauseReason = ex.Message; Log("Unattended schedule needs attention: " + ex.Message); }
        }
    }
    private DateTimeOffset _lastWorkerRefreshWarning;
    private void RefreshUnattendedSchedules()
    {
        if (DateTimeOffset.UtcNow - _lastWorkerRefresh < TimeSpan.FromSeconds(5)) return;
        _lastWorkerRefresh = DateTimeOffset.UtcNow;
        if (_schedules.Any(s => s.Unattended))
        {
            IReadOnlyList<WorkflowSchedule> saved;
            // The worker may hold the queue briefly. A failed read only delays this status update; it must not
            // stop scheduling or switch schedules off. Logged at most once a minute.
            try { saved = _unattendedWorker.GetSchedules(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                if (DateTimeOffset.UtcNow - _lastWorkerRefreshWarning > TimeSpan.FromMinutes(1))
                { _lastWorkerRefreshWarning = DateTimeOffset.UtcNow; Log("Could not read the server worker's schedules (" + ex.GetType().Name + "). Retrying."); }
                return;
            }
            var byWorkflow = saved.ToDictionary(s => s.WorkflowId, StringComparer.Ordinal);
            for (var i = 0; i < _schedules.Count; i++)
                if (_schedules[i].Unattended && byWorkflow.TryGetValue(_schedules[i].WorkflowId, out var current)) _schedules[i] = current;
        }
        CheckRepairNotices();
    }
}
