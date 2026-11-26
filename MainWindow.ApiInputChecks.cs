using System.Diagnostics;
using System.IO;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.FaultMatrix;

namespace AutoWeaver;

public partial class MainWindow
{
    internal static async Task CheckApiInputAsync(string file)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = deadline.Token;
        await using var site = new FaultFixtureSite();
        using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseDirect();
        var root = Path.Combine(TestIsolation.Root!, "api-input");
        var lines = new List<string>();
        var failed = 0;
        var cases = new[] { "trim", "multiline", "password", "password-trim", "bulk", "native", "corrupt", "insert", "editable", "commit" };
        if (Environment.GetEnvironmentVariable("AW_API_INPUT_FILTER") is { Length: > 0 } filter)
            cases = cases.Where(c => filter.Split('|').Contains(c)).ToArray();
        Workflow Flow(string mode)
        {
            var expected = mode switch { "multiline" => "One\nTwo  X", "password" or "password-trim" => " p a\u00a0ss ", "insert" => "prefixXsuffix", _ => "A  B\u00a0C🙂" };
            return new Workflow
            {
                Name = "API population " + mode, StartUrl = site.Url + "api-input-page?mode=" + mode, ExecutionMode = "background",
                Steps = new([
                    new WorkflowStep { Kind = mode == "insert" ? "type" : "fill", Selector = "#api", Label = "API field", ApiEndpoint = site.Url + "api-input-value?mode=" + mode,
                        TimeoutMs = 1500, DelayMs = 0, Outcome = new() { Kind = "value", Expected = mode == "editable" ? "{{input}}" : expected, TimeoutMs = 1000 } },
                    new WorkflowStep { Kind = "click", Selector = "#next", Label = "Next action", TimeoutMs = 2000, DelayMs = 0 }
                ])
            };
        }
        async Task Check(string engineName, string mode, Func<Workflow, List<string>, Task> run)
        {
            site.Reset(); var logs = new List<string>(); var passed = true; var error = "";
            try { await run(Flow(mode), logs); }
            catch (Exception ex) { passed = false; error = ex.Message; }
            await Task.Delay(100, ct);
            var shouldPass = mode is not ("corrupt" or "password-trim" or "commit");
            var method = mode switch { "bulk" => "InsertText", "native" => "NativeSetter", _ => "" };
            var text = string.Join("\n", logs);
            var good = passed == shouldPass && site.ApiCalls == 1 && site.Submits == (shouldPass || mode == "commit" ? 1 : 0)
                && (method.Length == 0 || text.Contains(method))
                && !text.Contains("A  B") && !text.Contains("p a\u00a0ss")
                && (shouldPass || error.Contains(mode == "commit" ? "possible server-side action" : "verification failed", StringComparison.OrdinalIgnoreCase));
            if (!good) failed++;
            lines.Add($"{(good ? "PASS" : "FAIL")} {engineName} {mode}: completed={passed}, API calls={site.ApiCalls}, next actions={site.Submits}; {error}");
            // All engine logs are deliberately privacy-safe; include them to diagnose a failed fixture.
            if (!good) lines.AddRange(logs.Select(l => "  " + l));
            await File.WriteAllLinesAsync(file, lines, ct);
        }
        foreach (var mode in cases)
            await Check("Patchright", mode, async (workflow, logs) =>
            {
                var runner = new PlaywrightWorkflowRunner(); runner.Log += logs.Add;
                await runner.RunAsync(workflow, new() { UseWindowsCursor = false, Speed = 3 }, new()
                { ProfileDirectory = Path.Combine(root, mode), ArtifactsDirectory = Path.Combine(root, mode + "-artifacts"), ProxyServer = gateway.ProxyUri, Headless = true }, ct);
            });
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        try
        {
            window.Show(); var watch = Stopwatch.StartNew();
            while (!window._ready && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30, ct);
            if (!window._ready) throw new InvalidOperationException("Studio did not initialize for API input checks.");
            var engine = window._engine; engine.Proxy.UseDirect(); window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            foreach (var mode in cases)
                await Check("WebView2", mode, async (workflow, logs) =>
                {
                    engine.Log += logs.Add;
                    try { await engine.NavigateAsync(workflow.StartUrl); await engine.ReplayAsync(workflow, new() { UseWindowsCursor = false, Speed = 3 }, ct); }
                    catch
                    {
                        if (mode == "editable") logs.Add("Local fixture codepoints: " + await engine.ExecuteScriptAsync("(() => {const e=document.getElementById('api');return {inner:[...e.innerText].map(c=>c.codePointAt(0)),text:[...e.textContent].map(c=>c.codePointAt(0))};})()"));
                        throw;
                    }
                    finally { engine.Log -= logs.Add; }
                });
        }
        finally
        {
            window._checksLease?.Dispose(); window._checksLease = null;
            await window.ClosePageAsync(); window.Close();
        }
        lines.Add($"{(failed == 0 ? "ALL PASSED" : "SOME FAILED")} · {cases.Length * 2 - failed}/{cases.Length * 2}");
        await File.WriteAllLinesAsync(file, lines);
    }
}
