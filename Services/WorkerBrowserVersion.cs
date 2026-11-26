using Microsoft.Playwright;

namespace AutoWeaver.Services;

public static class WorkerBrowserVersion
{
    // Use the same channel as workflow execution, not the studio's separately updated WebView2.
    // No context/page is created. The worker passes its still-blocked gateway, preventing external traffic.
    public static async Task<string> ReadAsync(string blockedProxy, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EngineBootstrap.RequireAllowedBackgroundBrowser();
        await using var session = await PlaywrightSession.StartAsync();
        var playwright = session.Playwright;
        token.ThrowIfCancellationRequested();
        // A seeded temporary profile (not Playwright's own unseeded one): see TemporaryBrowserProfile.SeedLocalState.
        using var profile = new TemporaryBrowserProfile();
        TemporaryBrowserProfile.SeedLocalState(profile.DirectoryPath);
        var launch = playwright.Chromium.LaunchPersistentContextAsync(profile.DirectoryPath, new()
        {
            Channel = EngineBootstrap.BrowserExecutable == null ? "msedge" : null, ExecutablePath = EngineBootstrap.BrowserExecutable, Headless = true, Timeout = 30000,
            Proxy = new() { Server = blockedProxy, Bypass = "<-loopback>" },
            Args = PlaywrightWorkflowRunner.BackgroundBrowserArgs
        });
        IBrowserContext context;
        try { context = await launch.WaitAsync(token); }
        catch (OperationCanceledException)
        {
            // A cancelled launch may finish later; always close that process before returning.
            try { await (await launch).CloseAsync(); } catch { }
            throw;
        }
        await using (context)
        {
            token.ThrowIfCancellationRequested();
            var version = context.Browser?.Version;
            if (string.IsNullOrEmpty(version))
            {
                var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync();
                version = System.Text.RegularExpressions.Regex.Match(await page.EvaluateAsync<string>("navigator.userAgent"), @"(?:Chrome|Edg)/([\d.]+)").Groups[1].Value;
            }
            return UserAgentVersions.EdgeRuntime(version);
        }
    }
}
