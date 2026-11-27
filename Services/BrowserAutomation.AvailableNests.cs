using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;
public sealed partial class BrowserAutomation
{
    private async Task<AvailableNestSelection.Probe[]> ProbeAvailableNestAsync(IReadOnlyList<WorkflowStep> members, CancellationToken ct)
    {
        await WaitWhilePausedAsync(ct);
        EnsureExpectedOrigin(members[0].Url);
        if (members[0].Context.Page is not ("" or "main")) throw new TargetUnavailableException("This available nest belongs to another browser page.");
        var script = "(" + AvailableNestSelection.Script + ")(" + JsonSerializer.Serialize(AvailableNestSelection.Hints(members)) + ")";
        var raw = await _browser.LiveCore().GuardedScriptAsync(FrameScoped(script, members[0].Context.Frames.Select(ResolveVariables).ToArray())).WaitAsync(ct);
        return AvailableNestSelection.Read(raw);
    }
}
