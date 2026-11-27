using AutoWeaver.Models;
using Microsoft.Playwright;

namespace AutoWeaver.Services;
public sealed partial class PlaywrightWorkflowRunner
{
    private async Task<AvailableNestSelection.Probe[]> ProbeAvailableNestAsync(IPage page, IReadOnlyList<WorkflowStep> members, CancellationToken ct)
    {
        var first = members[0];
        if (_pages.TryGetValue(first.Context.Page, out var assigned)) page = assigned;
        else throw new TargetUnavailableException("The available nest's browser page is not open.");
        try
        {
            var frame = await FrameOfAsync(page, first.Context, ct, 500);
            if (Uri.TryCreate(Resolve(first.Url), UriKind.Absolute, out var expected) && Uri.TryCreate(frame.Url, UriKind.Absolute, out var actual)
                && expected.GetLeftPart(UriPartial.Authority) != actual.GetLeftPart(UriPartial.Authority))
                throw new AvailableNestUnavailableException("The available nest is on a different website than recorded.");
            var raw = await frame.EvaluateAsync<string>("s => JSON.stringify((" + AvailableNestSelection.Script + ")(s))", AvailableNestSelection.Hints(members)).WaitAsync(ct);
            return AvailableNestSelection.Read(raw);
        }
        catch (PlaywrightException) when (!page.IsClosed && !ct.IsCancellationRequested) { return []; }
    }
}
