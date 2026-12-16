using System.IO;
using System.Text.Json;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;
public partial class MainWindow
{
    private readonly BackgroundWorkerClient _unattendedWorker = new();
    private DateTimeOffset _lastWorkerRefresh;
    private void SaveUnattendedSchedule(WorkflowSchedule schedule)
    {
        using var keyScope=WorkflowKeys.Unattended(schedule.Id);
        var original = _store.LoadAll().SingleOrDefault(w => w.Id == schedule.WorkflowId)
            ?? throw new InvalidOperationException("The scheduled workflow could not be loaded.");
        if(original.IsLocked && !schedule.Enabled && _unattendedWorker.GetScheduleById(schedule.Id)!=null)
        { new BackgroundJobStore(_unattendedWorker.RootDirectory).SaveSchedule(new(){Workflow=original},schedule);return; }
        if(original.IsLocked) throw new InvalidOperationException("Enter this workflow's password in the schedule editor, or save its decrypt key locally in Workflow Manager.");
        var workflow = JsonSerializer.Deserialize<Workflow>(JsonSerializer.Serialize(original))!;
        workflow.FilePath=original.FilePath;workflow.EncryptionIdentity=original.EncryptionIdentity;
        workflow.ExecutionMode = "background"; workflow.Headless = true;
        // A schedule that is switched off (for example, just imported) is saved even if a run could not start yet;
        // its inputs are checked when it is turned on.
        if (schedule.Enabled)
            Services.Recipes.RecipeRunPreparation.Prepare(workflow, new ReplayOptions { IncludePreviousRecipeVersions = schedule.IncludePreviousRecipeVersions });
        // Validation uses today's default; the saved request pins nothing until its run starts.
        var options = schedule.Enabled ? ScheduledOptions(workflow) : new ReplayOptions { RepeatCount = 1, Speed = 1 };
        options.IncludePreviousRecipeVersions = schedule.IncludePreviousRecipeVersions;
        options.UseWindowsCursor = false;
        _unattendedWorker.SaveSchedule(workflow, schedule, _engine.DefaultUserAgent, null, options, autoRotateIdentity: true);
        if (schedule.Enabled) _unattendedWorker.StartWorker();
    }
    private void InitializeUnattendedSchedules()
    {
        // Once a worker queue exists it is authoritative, including deletions made remotely.
        if (File.Exists(Path.Combine(_unattendedWorker.RootDirectory, "queue.json")))
        {
            IReadOnlyList<WorkflowSchedule> saved;
            try { saved = _unattendedWorker.GetSchedules(); }
            catch (Exception ex) { Log("The worker schedule list could not be read; it will be refreshed: " + ex.Message); return; }
            _schedules = _schedules.Where(s => !s.Unattended).Concat(saved).ToList();
            _scheduleStore.Save(_schedules);
            if (saved.Any(s => s.Enabled)) _unattendedWorker.StartWorker();
            return;
        }
        foreach (var schedule in _schedules.Where(s => s.Unattended))
        {
            try
            {
                var saved = _unattendedWorker.GetScheduleById(schedule.Id);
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
            var combined = _schedules.Where(s => !s.Unattended).Concat(saved).ToList();
            if (JsonSerializer.Serialize(_schedules) != JsonSerializer.Serialize(combined))
            { _schedules = combined; _scheduleStore.Save(_schedules); }

        }
        CheckRepairNotices();
    }
}
