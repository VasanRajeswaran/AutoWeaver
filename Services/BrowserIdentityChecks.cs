using System.Text.Json;

namespace AutoWeaver.Services;

public static class BrowserIdentityChecks
{
    public static async Task RunAsync(BrowserAutomation engine)
    {
        await engine.NavigateAsync("https://practice.autoweaver.local/index.html");
        const string hints = "JSON.stringify(navigator.userAgentData.toJSON())";
        var before = await engine.ExecuteScriptAsync(hints);
        if (await engine.ExecuteScriptAsync("navigator.userAgentData.brands.length > 0") != "true")
            throw new InvalidOperationException("Native startup lost its client hints.");
        await engine.ApplyUserAgentAsync("");
        await engine.ApplyUserAgentAsync(engine.DefaultUserAgent);
        if (await engine.ExecuteScriptAsync(hints) != before)
            throw new InvalidOperationException("Selecting the native identity changed its client hints.");
        await engine.ApplyUserAgentAsync("AutoWeaver-Identity-Test/1");
        if (JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("navigator.userAgent")) != "AutoWeaver-Identity-Test/1")
            throw new InvalidOperationException("Explicit compatibility override was not applied.");
        await engine.ApplyUserAgentAsync("", reload: true);
        if (await engine.ExecuteScriptAsync(hints) != before)
            throw new InvalidOperationException("Restoring native identity did not restore client hints.");
    }
}
