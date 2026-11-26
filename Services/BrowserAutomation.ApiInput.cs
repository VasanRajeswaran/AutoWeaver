using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed partial class BrowserAutomation
{
    private readonly List<ApiInputValue> _apiInputValues = new();

    private async Task<ApiFieldSnapshot> ReadApiFieldAsync(string selector, string action, string? value, CancellationToken ct)
    {
        var command = JsonSerializer.Serialize(new { action, value });
        var raw = await ExecuteScriptAsync($"window.__autoweaver?.apiField({Js(ResolveVariables(selector))}, {ApiFieldDom.Script}, {command}) ?? null").WaitAsync(ct);
        return JsonSerializer.Deserialize<ApiFieldSnapshot>(raw, Json) ?? new();
    }

    private async Task PopulateApiAsync(WorkflowStep step, ResolvedTarget resolved, ApiInputValue input, CancellationToken ct)
    {
        var epoch = _navigationEpoch;
        var requestBaseline = Observations.Requests().Select(r => r.Seq).DefaultIfEmpty().Max();
        bool SameDocument() => _navigationEpoch == epoch;
        bool CanRepeat() => SameDocument() && !Observations.Requests().Any(r => r.Seq > requestBaseline && ActionSafety.IsStateChanging(r));
        if (!await IsTextTargetFocusedAsync(step.Selector)) await ClickAsync(resolved, step, ct);
        await RequireTextTargetFocusAsync(step.Selector, ct);
        var initial = await ReadApiFieldAsync(step.Selector, "read", null, ct);
        async Task Write(ApiInputMethod method, string expected, bool insertion, CancellationToken token)
        {
            try
            {
                await WaitWhilePausedAsync(token);
                if (!SameDocument()) throw new InvalidOperationException("The page navigated before API input verification.");
                if (method == ApiInputMethod.NativeSetter)
                {
                    await ReadApiFieldAsync(step.Selector, "set", expected, token);
                    return;
                }
                await ReadApiFieldAsync(step.Selector, "focus", null, token);
                await RequireTextTargetFocusAsync(step.Selector, token);
                if (!insertion) await SendKeyAsync("Control+A", token);
                if (method == ApiInputMethod.InsertText)
                {
                    await RequireTextTargetFocusAsync(step.Selector, token);
                    await CdpAsync("Input.insertText", new { text = expected }, token);
                }
                else await InsertTextAsync(expected, step.Selector, token, SameDocument,
                    async checkToken => (await ReadApiFieldAsync(step.Selector, "read", null, checkToken)).DocumentId == input.DocumentId);
            }
            catch (InputInterruptedException) { throw new ApiFieldTransientException(); }
        }
        await ApiFieldPopulation.PopulateAsync(input, initial, step.Kind == "type", step.TimeoutMs,
            token => ReadApiFieldAsync(step.Selector, "read", null, token), Write,
            SameDocument, CanRepeat, message => Log?.Invoke(message), ct, WaitWhilePausedAsync);
    }
}
