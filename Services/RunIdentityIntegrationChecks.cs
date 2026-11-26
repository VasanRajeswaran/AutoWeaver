using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Exercises run preparation against a local page, without using imported VPNs.</summary>
public static class RunIdentityIntegrationChecks
{
    public static async Task RunAsync(BrowserAutomation engine)
    {
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("RUN IDENTITY CHECK: " + message); }
        var original = engine.CurrentUserAgent;
        try
        {
            await engine.NavigateAsync("https://practice.autoweaver.local/index.html");
            await engine.ExecuteScriptAsync("""
                document.body.innerHTML = '<input id="retained" value="keep form state"><button id="run-check">Check</button>';
                window.runAgents = []; document.querySelector('#run-check').onclick = () => runAgents.push(navigator.userAgent);
                """);
            var flow = new Workflow { Steps = new() { new() { Kind = "click", Selector = "#run-check", DelayMs = 0 } } };
            var prepared = new List<int>();
            await engine.ReplayAsync(flow, new() { RepeatCount = 3, Speed = 10, UseWindowsCursor = false }, CancellationToken.None, async (iteration, token) =>
            {
                Check(await engine.ExecuteScriptAsync("runAgents.length") == (iteration - 1).ToString(), "Preparation was not before the repetition's first action.");
                await engine.ApplyUserAgentAsync("AutoWeaver-Rotation-Check/" + iteration, token: token);
                Check(await engine.ExecuteScriptAsync("document.querySelector('#retained').value") == "\"keep form state\"", "Changing the user agent reloaded or cleared partial-run form state.");
                prepared.Add(iteration);
            });
            var seen = JsonSerializer.Deserialize<string[]>(await engine.ExecuteScriptAsync("runAgents"))!;
            Check(prepared.SequenceEqual(new[] { 1, 2, 3 }) && seen.SequenceEqual(new[] { "AutoWeaver-Rotation-Check/1", "AutoWeaver-Rotation-Check/2", "AutoWeaver-Rotation-Check/3" }), "Each repeat must observe its own prepared user agent.");

            await engine.ExecuteScriptAsync("runAgents=[]");
            try
            {
                await engine.ReplayAsync(flow, new() { UseWindowsCursor = false }, CancellationToken.None,
                    (_, _) => throw new InvalidOperationException("Simulated VPN verification failure"));
                throw new Exception("Preparation failure did not stop execution.");
            }
            catch (InvalidOperationException ex) when (ex.Message == "Simulated VPN verification failure") { }
            Check(await engine.ExecuteScriptAsync("runAgents.length") == "0", "An action ran after connection preparation failed.");
            using var cancel = new CancellationTokenSource();
            try
            {
                await engine.ReplayAsync(flow, new() { UseWindowsCursor = false }, cancel.Token, async (_, token) =>
                { cancel.CancelAfter(80); await Task.Delay(10000, token); });
                throw new Exception("Cancellation during preparation was ignored.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Check(!engine.IsRunning && await engine.ExecuteScriptAsync("runAgents.length") == "0", "Cancelled preparation left a running engine or executed a step.");
            // The same preparation entry point is used by manual and scheduled runs.
            var freshFlow = new Workflow { StartUrl = "https://practice.autoweaver.local/index.html", Steps = new()
            {
                new() { Kind = "fill", Selector = "#name", Value = "Fresh run", DelayMs = 0 }
            } };
            var cleared = 0;
            await engine.ReplayAsync(freshFlow, new() { RepeatCount = 3, UseWindowsCursor = false, Speed = 10 }, CancellationToken.None, async (_, token) =>
            {
                await engine.NavigateAsync(freshFlow.StartUrl, token);
                await engine.ExecuteScriptAsync("document.cookie='priorRun=yes; Path=/'; localStorage.setItem('priorRun','yes'); sessionStorage.setItem('priorRun','yes');");
                await engine.ClearBrowserDataForRunAsync(token);
                Check(engine.CurrentUrl == "about:blank", "Clearing did not close the old document before run preparation.");
                await engine.NavigateAsync(freshFlow.StartUrl, token);
                Check(await engine.ExecuteScriptAsync("!document.cookie.includes('priorRun=') && localStorage.getItem('priorRun') === null && sessionStorage.getItem('priorRun') === null") == "true",
                    "Previous cookies or storage survived into a new repetition.");
                Check(await engine.ExecuteScriptAsync("document.querySelector('#name').value") == "\"\"", "Workflow input ran before clearing finished.");
                cleared++;
            });
            Check(cleared == 3 && freshFlow.Steps[0].Status == "Passed", "Every repetition must clear before replay.");
        }
        finally { await engine.ApplyUserAgentAsync(original); }
    }
}
