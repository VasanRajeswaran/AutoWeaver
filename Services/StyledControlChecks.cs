using System.Text.Json;
using Microsoft.Web.WebView2.Wpf;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

internal static class StyledControlChecks
{
    internal static async Task RunAsync(BrowserAutomation engine, WebView2 browser)
    {
        static void Check(bool value, string message) { if (!value) throw new InvalidOperationException("STYLED CONTROL CHECK: " + message); }
        async Task Fixture()
        {
            await engine.NavigateAsync("https://practice.autoweaver.local/index.html");
            await engine.ExecuteScriptAsync("""
                document.body.innerHTML = `<style>label{display:inline-block;padding:22px;margin:12px;border:1px solid}</style>
                  <input type="radio" name="scale" id="rating" style="display:none"><label id="rating-label" for="rating"><span>10 Extremely Likely</span></label>
                  <label id="wrapped-label"><input id="wrapped" type="checkbox" style="opacity:0;position:absolute;width:1px;height:1px">Wrapped checkbox</label>
                  <button id="switch" role="switch" aria-checked="false">Delayed switch</button>`;
                window.changes=0; document.querySelector('#rating').onchange=()=>changes++;
                document.querySelector('#wrapped').onchange=()=>changes++;
                document.querySelector('#switch').onclick=()=>setTimeout(()=>document.querySelector('#switch').setAttribute('aria-checked','true'),100);
                """);
        }
        Workflow Flow(params WorkflowStep[] steps) => new() { Steps = new(steps) };
        WorkflowStep Step(string kind, string selector) => new() { Kind = kind, Selector = selector, DelayMs = 0, TimeoutMs = 600 };
        var options = new ReplayOptions { UseWindowsCursor = false, Speed = 10 };
        var recorded = new List<WorkflowStep>();
        void Recorded(WorkflowStep step) => recorded.Add(step);
        engine.StepRecorded += Recorded;
        try
        {
            await Fixture(); await engine.StartRecordingAsync();
            using var target = JsonDocument.Parse(await engine.ExecuteScriptAsync("window.__autoweaver.resolve('#rating-label')"));
            var x = target.RootElement.GetProperty("x").GetDouble(); var y = target.RootElement.GetProperty("y").GetDouble();
            foreach (var type in new[] { "mousePressed", "mouseReleased" })
                await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type, x, y, button = "left", clickCount = 1 }));
            await engine.StopRecordingAsync();
            Check(recorded.Count(s => s.Kind == "check") == 1 && !recorded.Any(s => s.Kind == "click"), "Recording a scale label duplicated the click or lost its control state.");
            var recordedCheck = recorded.Single(s => s.Kind == "check");
            await Fixture();
            await engine.ReplayAsync(Flow(recordedCheck, Step("check", "#rating"), Step("check", "#wrapped"), Step("uncheck", "#wrapped"), Step("check", "#switch")), options, CancellationToken.None);
            Check(await engine.ExecuteScriptAsync("changes === 3 && document.querySelector('#rating').checked && !document.querySelector('#wrapped').checked && document.querySelector('#switch').getAttribute('aria-checked') === 'true'") == "true",
                "Styled control replay repeated a click or did not reach its requested state.");
            foreach (var setup in new[] {
                "document.querySelector('#rating').disabled=true",
                "document.querySelector('#rating-label').style.display='none'",
                "document.body.insertAdjacentHTML('beforeend','<div style=\"position:fixed;inset:0;background:white;z-index:999999\"></div>')",
                "document.querySelector('#rating-label').htmlFor='wrapped'"
            })
            {
                await Fixture(); await engine.ExecuteScriptAsync(setup);
                var rejected = false;
                try { await engine.ReplayAsync(Flow(Step("check", "#rating")), options, CancellationToken.None); }
                catch (TimeoutException) { rejected = true; }
                Check(rejected && await engine.ExecuteScriptAsync("changes === 0") == "true", "Replay clicked a disabled, hidden, covered or unrelated control.");
            }
            await Fixture();
            await engine.ExecuteScriptAsync("document.querySelector('#rating-label').remove(); document.querySelector('#rating').style.cssText='display:block;opacity:0;width:68px;height:56px;margin-top:1800px';");
            var offscreenCheck = Step("check", "#rating"); offscreenCheck.TimeoutMs = 5000;
            await engine.ReplayAsync(Flow(offscreenCheck), options, CancellationToken.None);
            Check(await engine.ExecuteScriptAsync("changes === 1 && document.querySelector('#rating').checked") == "true", "Transparent native input did not receive exactly one click.");
            await engine.ExecuteScriptAsync("document.querySelector('#rating').checked=false; document.body.insertAdjacentHTML('beforeend','<div style=\"position:fixed;inset:0;background:white;z-index:999999\"></div>');");
            var coveredRejected = false;
            try { await engine.ReplayAsync(Flow(Step("check", "#rating")), options, CancellationToken.None); }
            catch (TimeoutException) { coveredRejected = true; }
            Check(coveredRejected && await engine.ExecuteScriptAsync("changes === 1") == "true", "Transparent input bypassed an overlay.");
            await Fixture();
            await engine.ExecuteScriptAsync("document.querySelector('#rating-label').remove(); document.querySelector('#rating').style.cssText='position:absolute;display:block;opacity:0;width:152px;height:56px;left:100px;top:'+ (innerHeight-0.5)+'px'; document.body.style.minHeight=(innerHeight+600)+'px'; window.scrollTo(0,0);");
            var edgeCheck = Step("check", "#rating"); edgeCheck.TimeoutMs = 5000;
            await engine.ReplayAsync(Flow(edgeCheck), options, CancellationToken.None);
            Check(await engine.ExecuteScriptAsync("changes === 1 && document.querySelector('#rating').checked && scrollY > 0") == "true", "A fractional viewport-edge sliver prevented automatic scrolling.");
            foreach (var width in new[] { 480, 1280 })
            {
                await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", JsonSerializer.Serialize(new { width, height = 650, deviceScaleFactor = 1, mobile = false }));
                await Fixture();
                await engine.ExecuteScriptAsync("document.querySelector('#rating-label').style.marginTop='1400px';");
                var adaptive = Step("check", "#rating"); adaptive.TimeoutMs = 6000;
                await engine.ReplayAsync(Flow(adaptive), options, CancellationToken.None);
                Check(await engine.ExecuteScriptAsync("changes === 1 && document.querySelector('#rating').checked") == "true", "Target did not adapt to viewport width " + width);
            }
        }
        finally
        {
            await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");
            if (engine.IsRecording) await engine.StopRecordingAsync();
            engine.StepRecorded -= Recorded;
            await engine.NavigateAsync("https://practice.autoweaver.local/index.html");
        }
    }
}
