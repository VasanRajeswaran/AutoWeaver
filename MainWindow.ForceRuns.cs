using System.Windows.Threading;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// The studio's part in force runs from the jobs website and in keeping the website's schedule current. Its own 5-second
/// timer, independent of runs and of the scheduler tick: it resends the schedule (on change, and every 10 minutes even
/// when nothing changed) and, while no Server Worker is running, polls for force runs. A claimed force run is queued
/// in the Server Worker, which this starts; the worker then takes over the same saved request (ForceRunStore). While
/// the studio runs a workflow itself it leaves a marker, so the worker holds a force run rather than run beside it.
/// </summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _controlTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private ForceRunCoordinator? _forceRuns;
    private bool _controlTicking, _studioRunMarked;
    private DateTimeOffset? _studioRunStarted;
    /// <summary>What the force-run host reads off the UI thread, refreshed before each tick.</summary>
    private sealed record StudioControlSnapshot(bool Running, string Workflow, DateTimeOffset? Started, IReadOnlyList<WorkflowSchedule> Schedules);
    private volatile StudioControlSnapshot _controlSnapshot = new(false, "", null, []);

    private void InitializeControlTimer()
    {
        _controlTimer.Tick += async (_, _) => await ControlTickAsync();
        Closed += (_, _) => { _controlTimer.Stop(); if (_studioRunMarked) StudioRunMarker.Clear(_unattendedWorker.RootDirectory); };
    }

    private void StartControlTimer()
    {
        if (RunSelfTestOnLoad || UiPreviewMode) return;
        _controlTimer.Start();
        _ = ControlTickAsync();   // at once on start-up: the website learns the schedule and a waiting force run is claimed
    }

    /// <summary>Called with every control update: notes when a studio run starts and ends (the marker the worker reads).</summary>
    private void SyncStudioRunMarker()
    {
        if (_running == _studioRunMarked) return;
        _studioRunMarked = _running;
        if (_running)
        {
            _studioRunStarted = DateTimeOffset.Now;
            StudioRunMarker.Set(_unattendedWorker.RootDirectory, _workflow?.Name ?? "A studio run", _studioRunStarted.Value);
        }
        else { _studioRunStarted = null; StudioRunMarker.Clear(_unattendedWorker.RootDirectory); }
    }

    private async Task ControlTickAsync()
    {
        if (_controlTicking || _closing || !_ready) return;
        _controlTicking = true;
        try
        {
            PublishSchedulesIfIdle(DateTimeOffset.Now);
            _controlSnapshot = new(_running, _workflow?.Name ?? "", _studioRunStarted, _schedules.ToList());
            var worker = _unattendedWorker;
            _forceRuns ??= new ForceRunCoordinator(StudioForceHost());
            var coordinator = _forceRuns;
            var token = _windowLifetime.Token;
            await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                // Only the process that sends the schedule polls: the Server Worker while it runs, otherwise the studio.
                try { if (worker.GetStatus().IsRunning) return; } catch (Exception) { return; }
                await coordinator.TickAsync(DateTimeOffset.UtcNow, token);
                token.ThrowIfCancellationRequested();
                await RemoteScheduler.TickAsync(new BackgroundJobStore(worker.RootDirectory), token);
                token.ThrowIfCancellationRequested();
                if (worker.GetSchedules().Any(s => s.Enabled)) worker.StartWorker();
            }, token);
        }
        catch (Exception) { /* a busy file or an unexpected answer: the next tick tries again */ }
        finally { _controlTicking = false; }
    }

    private QueueForceRunHost StudioForceHost()
    {
        var store = new BackgroundJobStore(_unattendedWorker.RootDirectory);
        var worker = _unattendedWorker;
        return new QueueForceRunHost(store, "studio", executes: false,
            extraBusy: now =>
            {
                var snapshot = _controlSnapshot;
                return snapshot.Running ? ForceRunCoordinator.Running(snapshot.Workflow, snapshot.Started, queueBehind: false) : ForceRunCoordinator.DueSoon(snapshot.Schedules, now);
            },
            schedules: () => _controlSnapshot.Schedules,
            log: message => Dispatcher.BeginInvoke(() => { if (!_closing) Log(message); }),
            afterComplete: async () =>
            {
                try { if (worker.GetStatus().IsRunning) return; } catch (Exception) { }   // the worker sends it then
                await SchedulePublisher.PublishAsync(_controlSnapshot.Schedules, "studio", force: true);
            },
            startExecutor: worker.StartWorker);
    }
}
