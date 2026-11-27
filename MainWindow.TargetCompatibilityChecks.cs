using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.FaultMatrix;

namespace AutoWeaver;

public partial class MainWindow
{
    internal static async Task CheckTargetCompatibilityAsync(string file)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        await using var site = new FaultFixtureSite();
        using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseDirect();
        var cases = new[] { "legacy-no", "legacy-parks", "modern", "different-question", "modern-priority" };
        var lines = new List<string>(); var failed = 0;
        Workflow Flow(string mode)
        {
            var answer = mode == "legacy-parks" ? "Car Parks" : "No";
            var question = mode == "modern" ? new string('Q', 119) + " following words?" : TargetCompatibilityQuestion;
            var item = new TargetItem { Item = "#content > div:nth-of-type(5) > fieldset > div > div > ul > li:nth-of-type(2) > div > div > div > div", Text = answer };
            var hints = new TargetHints { Tag = "div", Text = answer, Classes = ["cell_cell", "option_captionContainer"],
                Regions = [new TargetRegion { Role = "fieldset", Name = question[..60] }, new TargetRegion { Role = "form", Name = "" }], Item = item };
            if (mode is "modern" or "modern-priority") hints.Group = new() { Role = "fieldset", Name = mode == "modern" ? question[..120] : "A different modern question?" };
            return new Workflow { Name = "target compatibility " + mode, StartUrl = site.Url + "target-compatibility?mode=" + mode, ExecutionMode = "background",
                Steps = new([new WorkflowStep { Kind = "click", Label = "Click " + answer, Selector = "item=" + JsonSerializer.Serialize(new { item = item.Item, key = "", text = answer, target = "" }),
                    Hints = hints, TimeoutMs = 1200, DelayMs = 0, Outcome = new() { Kind = "text", Selector = "#result", Expected = "clicked", TimeoutMs = 500 } }]) };
        }
        async Task Check(string engine, string mode, Func<Workflow, Task> run)
        {
            site.Reset(); var success = true; var error = "";
            try { await run(Flow(mode)); } catch (Exception ex) { success = false; error = ex.Message; }
            await Task.Delay(100, ct);
            var wanted = mode is not ("different-question" or "modern-priority");
            var good = success == wanted && site.Submits == (wanted ? 1 : 0);
            if (!good) failed++;
            lines.Add($"{(good ? "PASS" : "FAIL")} {engine} {mode}: completed={success}, clicks={site.Submits}; {error}");
            await File.WriteAllLinesAsync(file, lines, ct);
        }
        foreach (var mode in cases)
            await Check("Patchright", mode, w => new PlaywrightWorkflowRunner().RunAsync(w, new() { UseWindowsCursor = false, Speed = 3 }, new()
            { ProfileDirectory = Path.Combine(TestIsolation.Root!, "target-" + mode), ArtifactsDirectory = Path.Combine(TestIsolation.Root!, "target-evidence-" + mode), ProxyServer = gateway.ProxyUri, Headless = true }, ct));
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        try
        {
            window.Show(); var watch = Stopwatch.StartNew();
            while (!window._ready && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30, ct);
            if (!window._ready) throw new InvalidOperationException("Studio did not initialize.");
            window._engine.Proxy.UseDirect(); window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            foreach (var mode in cases)
                await Check("WebView2", mode, async w => { await window._engine.NavigateAsync(w.StartUrl); await window._engine.ReplayAsync(w, new() { UseWindowsCursor = false, Speed = 3 }, ct); });
        }
        finally { window._checksLease?.Dispose(); window._checksLease = null; await window.ClosePageAsync(); window.Close(); }
        lines.Add($"{(failed == 0 ? "ALL PASSED" : "SOME FAILED")} · {cases.Length * 2 - failed}/{cases.Length * 2}");
        await File.WriteAllLinesAsync(file, lines);
    }

    internal const string TargetCompatibilityQuestion = "\ue802RequiredDid you notice a stand of free carrots for Rudolph while shopping today?";
}
