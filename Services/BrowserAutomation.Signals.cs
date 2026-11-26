using System.Diagnostics;
using AutoWeaver.Models;
using AutoWeaver.Services.Observation;

namespace AutoWeaver.Services;

/// <summary>
/// Recording signals in the Studio (0.20.0, see <see cref="Observation.RecordingSignals"/>): recorded actions get the
/// signatures of the requests they started, and replay waits for the expected ones after the action. Three hook points
/// in BrowserAutomation.cs call these: <c>Record</c>, <c>StopRecordingAsync</c> and <c>ExecuteVerifiedStepInScopeAsync</c>.
/// </summary>
public sealed partial class BrowserAutomation
{
    private RecordingSignalCollector? _recordingSignals;
    /// <summary>The Studio's recording-signal collector (reads <see cref="Observations"/> only).</summary>
    internal RecordingSignalCollector RecordingSignalCollector => _recordingSignals ??= new RecordingSignalCollector(Observations);

    /// <summary>A step was recorded (a recorder message, a navigation checkpoint, an inserted or repaired step).</summary>
    private void NoteRecordingSignals(WorkflowStep step) => RecordingSignalCollector.Noted(step);

    /// <summary>Recording stopped: the last actions get their signals now (requests in flight waited for at most 1.5 s).</summary>
    private Task FlushRecordingSignalsAsync() => _recordingSignals?.FlushAsync(TimeSpan.FromMilliseconds(1500)) ?? Task.CompletedTask;

    /// <summary>The last replayed step's signal check (null when it had no expected request); for the checks.</summary>
    internal RecordingSignals.Check? LastSignalCheck { get; private set; }

    /// <summary>
    /// A Studio run that succeeded is about to end, which closes its connection and empties the page (0.20.4). A change the
    /// last action sent (POST, PUT, PATCH, DELETE) that is still in flight gets up to <paramref name="max"/> to finish first,
    /// so a final Save or a final drop is not cut off; this covers steps recorded without signals. Not after Stop or a failure.
    /// </summary>
    internal async Task LetLastChangesFinishAsync(TimeSpan max)
    {
        var since = _actionStarted.AddMilliseconds(-500);
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < max && Observations.Requests().Any(r => r.Outcome == RequestOutcome.Pending && !r.LongLived && r.Started >= since
            && r.ResourceType is not ("ping" or "preflight") && r.Method is not ("GET" or "HEAD" or "OPTIONS")))
            await Task.Delay(50);
    }

    /// <summary>After a replayed action: wait for the requests it sent when recorded (no cost for a step without signals).</summary>
    private async Task VerifyRecordingSignalsAsync(WorkflowStep step, CancellationToken ct)
    {
        LastSignalCheck = null;
        if (step.Signals == null) return;
        LastSignalCheck = await RecordingSignals.VerifyAsync(Observations, step, _actionStarted, message => Log?.Invoke(message), WebView2Observer.Engine, ct);
    }
}
