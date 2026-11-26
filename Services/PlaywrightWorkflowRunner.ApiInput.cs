using Microsoft.Playwright;

namespace AutoWeaver.Services;

public sealed partial class PlaywrightWorkflowRunner
{
    private readonly List<ApiInputValue> _apiInputValues = new();

    private async Task PopulateApiAsync(IPage page, ILocator target, ApiInputValue input, bool insert, int timeout, double speed, CancellationToken ct)
    {
        var navigated = false;
        EventHandler<IFrame> navigation = (_, frame) => { if (frame == page.MainFrame) navigated = true; };
        var requestBaseline = Observations.Requests().Select(r => r.Seq).DefaultIfEmpty().Max();
        bool CanRepeat() => !navigated && !Observations.Requests().Any(r => r.Seq > requestBaseline && ActionSafety.IsStateChanging(r));
        page.FrameNavigated += navigation;
        try
        {
            async Task<ApiFieldSnapshot> Read(CancellationToken token)
            {
                try
                {
                    var count = await target.CountAsync().WaitAsync(token);
                    if (count > 1) throw new InvalidOperationException("API input target became ambiguous.");
                    if (count == 0) return new();
                    return await target.EvaluateAsync<ApiFieldSnapshot>(ApiFieldDom.Script, new { action = "read" }).WaitAsync(token);
                }
                catch (PlaywrightException) { throw new ApiFieldTransientException(); }
            }
            async Task Write(ApiInputMethod method, string expected, bool insertion, CancellationToken token)
            {
                try
                {
                    _stepStage = "API input recovery";
                    if (method == ApiInputMethod.NativeSetter)
                        await target.EvaluateAsync<ApiFieldSnapshot>(ApiFieldDom.Script, new { action = "set", value = expected }).WaitAsync(token);
                    else if (method == ApiInputMethod.InsertText)
                        await target.FillAsync(expected, new() { Timeout = timeout }).WaitAsync(token);
                    else
                    {
                        if (!insertion) await target.FillAsync("", new() { Timeout = timeout }).WaitAsync(token);
                        await target.EvaluateAsync<ApiFieldSnapshot>(ApiFieldDom.Script, new { action = "focus" }).WaitAsync(token);
                        if (expected.Length > 500)
                        {
                            var field = await Read(token);
                            if (navigated || !field.Focused || field.DocumentId != input.DocumentId) throw new ApiFieldTransientException();
                            await page.Keyboard.InsertTextAsync(expected).WaitAsync(token);
                        }
                        else
                        {
                            string? previous = null;
                            foreach (var rune in expected.EnumerateRunes())
                            {
                                var next = rune.ToString();
                                await Task.Delay(_rhythm.KeyDelay(previous, next, speed), token);
                                var field = await Read(token);
                                if (navigated || !field.Focused || field.DocumentId != input.DocumentId) throw new ApiFieldTransientException();
                                await page.Keyboard.InsertTextAsync(next).WaitAsync(token);
                                previous = next;
                            }
                        }
                    }
                    _stepStage = "fill value verification";
                }
                catch (PlaywrightException) { throw new ApiFieldTransientException(); }
                catch (TimeoutException) { throw new ApiFieldTransientException(); }
            }
            await target.EvaluateAsync<ApiFieldSnapshot>(ApiFieldDom.Script, new { action = "focus" }).WaitAsync(ct);
            var initial = await Read(ct);
            await ApiFieldPopulation.PopulateAsync(input, initial, insert, timeout, Read, Write,
                () => !navigated, CanRepeat, message => Log?.Invoke(message), ct);
        }
        finally { page.FrameNavigated -= navigation; }
    }
}
