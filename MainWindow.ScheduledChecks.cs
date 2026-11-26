using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

public partial class MainWindow
{
    private async Task RunScheduledRetryChecksAsync()
    {
        if (!RunSelfTestOnLoad) throw new InvalidOperationException("Local self-test only.");
        var prior = _runCancellation;
        try
        {
            async Task Check(int successAt, bool cancel, int expectedAttempts)
            {
                using var stop = new CancellationTokenSource(); _runCancellation = stop;
                var preparations = 0; var recorded = new List<int>();
                var workflow = new Workflow { StartUrl = "https://practice.autoweaver.local/index.html",
                    Steps = new() { new() { Kind = "fill", Selector = "#scheduled-retry-input", Value = "test", TimeoutMs = 150, DelayMs = 0 } } };
                try
                {
                    await ReplayWithVpnRecoveryAsync(workflow, new() { UseWindowsCursor = false }, async (_, token, _) =>
                    {
                        preparations++;
                        _engine.Proxy.UseDirect(); _engine.ReleaseWorkflowTraffic();
                        await _engine.NavigateAsync(workflow.StartUrl, token);
                        if (preparations > 1 && await _engine.ExecuteScriptAsync("localStorage.getItem('retry-check') === null") != "true")
                            throw new InvalidOperationException("Previous attempt storage survived reset.");
                        await _engine.ExecuteScriptAsync("localStorage.setItem('retry-check','present')");
                        if (cancel) { stop.Cancel(); token.ThrowIfCancellationRequested(); }
                        if (preparations == successAt)
                            await _engine.ExecuteScriptAsync("document.body.innerHTML='<input id=scheduled-retry-input>'");
                    }, scheduled: true, beforeAttempt: recorded.Add);
                    if (successAt == 0 || cancel) throw new InvalidOperationException("A failing scheduled fixture succeeded.");
                }
                catch (OperationCanceledException) when (cancel && stop.IsCancellationRequested) { }
                catch (InvalidOperationException ex) when (successAt == 0 && !cancel && ex.Message.StartsWith("Scheduled run failed after 4 attempts (3 retries)")) { }
                if (preparations != expectedAttempts || !recorded.SequenceEqual(Enumerable.Range(1, expectedAttempts)))
                    throw new InvalidOperationException("Studio scheduled retries did not respect success, cancellation or the attempt limit.");
                if (successAt > 0 && workflow.Steps[0].Status != "Passed")
                    throw new InvalidOperationException("The successful retry did not fill its target.");
                await _engine.ClearStoredBrowserDataAsync();
            }
            await Check(successAt: 3, cancel: false, expectedAttempts: 3);
            await Check(successAt: 0, cancel: false, expectedAttempts: 4);
            await Check(successAt: 0, cancel: true, expectedAttempts: 1);
        }
        finally
        {
            _runCancellation = prior;
            _engine.Proxy.UseDirect(); _engine.ReleaseWorkflowTraffic();
        }
    }
}
