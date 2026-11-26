using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.Web.WebView2.Wpf;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Record first, then replay the resulting steps against an isolated form.</summary>
public static class ReplayFidelityChecks
{
    public static async Task RunAsync(BrowserAutomation engine, WebView2 browser)
    {
        const string page = "https://practice.autoweaver.local/index.html";
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("FIDELITY CHECK: " + message); }
        async Task Fixture()
        {
            await engine.NavigateAsync(page);
            await engine.ExecuteScriptAsync("""
                document.body.innerHTML = '<div style="position:fixed;top:10px;left:10px;background:white;padding:10px;z-index:9"><input id="email" name="email"><input id="password" name="password" type="password"><button id="finish">Finish</button></div><div style="height:4000px"></div>';
                window.fidelity = {emailClicks:0,passwordClicks:0,submits:0,focus:[]};
                document.querySelector('#email').onclick = () => fidelity.emailClicks++;
                document.querySelector('#password').onclick = () => fidelity.passwordClicks++;
                document.querySelector('#finish').onclick = () => fidelity.submits++;
                document.querySelector('#email').onfocus = () => fidelity.focus.push('email');
                document.querySelector('#password').onfocus = () => fidelity.focus.push('password');
                """);
        }
        async Task Mouse(string selector)
        {
            using var target = JsonDocument.Parse(await engine.ExecuteScriptAsync($"window.__autoweaver.resolve({JsonSerializer.Serialize(selector)})"));
            var x = target.RootElement.GetProperty("x").GetDouble(); var y = target.RootElement.GetProperty("y").GetDouble();
            foreach (var type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
                await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type, x, y, button = type == "mouseMoved" ? "none" : "left", clickCount = type == "mouseMoved" ? 0 : 1 }));
        }
        async Task Text(string text) => await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new { text }));
        async Task Wheel(int delta) => await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mouseWheel", x = 500, y = 400, deltaX = 0, deltaY = delta }));
        var recorded = new List<WorkflowStep>();
        void Record(WorkflowStep step) => recorded.Add(step);
        engine.StepRecorded += Record;
        try
        {
            await Fixture(); await engine.StartRecordingAsync(); await Mouse("#email");
            await Text("alex@example"); await Task.Delay(750); await Text(".com");
            foreach (var type in new[] { "rawKeyDown", "keyUp" })
                await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type, key = "Tab", code = "Tab", windowsVirtualKeyCode = 9 }));
            await Task.Delay(100);
            foreach (var part in new[] { "fixture-", "password-", "739" }) { await Text(part); await Task.Delay(750); }
            await Wheel(250); await Task.Delay(350); await Wheel(-250); await Task.Delay(350);
            await Mouse("#finish"); await engine.StopRecordingAsync();
            Check(recorded.Count(s => s.Kind == "fill" && !s.Sensitive) == 1, "Paused email typing or blur created duplicate fills.");
            Check(recorded.Count(s => s.Kind == "fill" && s.Sensitive) == 1, "Password pauses or blur created duplicate fills.");
            var email = recorded.FindIndex(s => s.Kind == "fill" && !s.Sensitive);
            var tab = recorded.FindIndex(s => s.Kind == "key" && s.Value == "Tab");
            var password = recorded.FindIndex(s => s.Kind == "fill" && s.Sensitive);
            var scroll = recorded.FindIndex(s => s.Kind == "scroll");
            Check(email < tab && tab < password && password < scroll, "Typing, Tab and scrolling were recorded out of order.");
            // Paused typing must still revise one password step holding the complete value.
            Check(recorded[password].Value == "fixture-password-739", "Recorded password is incomplete.");
            var options = new ReplayOptions { UseWindowsCursor = false, Speed = 10 };
            var flow = new Workflow { StartUrl = page, Steps = new ObservableCollection<WorkflowStep>(recorded.Where(s => s.Kind != "navigate")) };
            for (var repeat = 0; repeat < 2; repeat++)
            {
                await Fixture(); await engine.ReplayAsync(flow, options, CancellationToken.None);
                Check(await engine.ExecuteScriptAsync("document.querySelector('#email').value === 'alex@example.com' && document.querySelector('#password').value === 'fixture-password-739'") == "true", "Recorded form values did not replay exactly.");
                Check(await engine.ExecuteScriptAsync("fidelity.emailClicks === 1 && fidelity.passwordClicks === 0 && fidelity.submits === 1 && JSON.stringify(fidelity.focus) === '[\"email\",\"password\"]'") == "true", "Replay added an unrecorded click, revisited a field after Tab or repeated submission.");
            }

            // No later characters may leak into a different control if page code steals focus.
            await Fixture();
            await engine.ExecuteScriptAsync("document.querySelector('#email').oninput = () => document.querySelector('#password').focus()");
            var rejected = false;
            try { await engine.ReplayAsync(new Workflow { Steps = new() { new() { Kind = "fill", Selector = "#email", Value = "must-stop", DelayMs = 0, TimeoutMs = 500 } } }, options, CancellationToken.None); }
            catch (InvalidOperationException ex) { rejected = ex.Message.Contains("lost focus", StringComparison.Ordinal); }
            Check(rejected && await engine.ExecuteScriptAsync("document.querySelector('#password').value.length === 0") == "true", "Text continued into the wrong field after focus changed.");

            // Cancellation during the delay must happen before the click, not afterwards.
            await Fixture();
            using var cancel = new CancellationTokenSource(150);
            try { await engine.ReplayAsync(new Workflow { Steps = new() { new() { Kind = "click", Selector = "#finish", DelayMs = 2000 } } }, new() { UseWindowsCursor = false }, cancel.Token); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Check(await engine.ExecuteScriptAsync("fidelity.submits") == "0", "Replay clicked before the configured delay.");

            // A click that lands beside its target (a hand moved the mouse, or the page shifted at the
            // last instant) must be proven missed by the click receipt and retried, and a click that
            // landed must never be repeated. The fixture moves the button right after the probe arms.
            await engine.NavigateAsync(page);
            await engine.ExecuteScriptAsync("""
                document.body.innerHTML = '<button id="target" style="position:fixed;top:60px;left:60px;width:140px;height:44px">Target</button>';
                window.targetClicks = 0;
                document.querySelector('#target').onclick = () => targetClicks++;
                const query = Document.prototype.querySelectorAll;
                let moveOnce = true;
                Document.prototype.querySelectorAll = function (selector) {
                  if (moveOnce && selector === '#target' && String(new Error().stack).includes('armClick')) {
                    moveOnce = false;
                    setTimeout(() => { document.querySelector('#target').style.left = '420px'; });
                  }
                  return query.call(this, selector);
                };
                """);
            var retryLogged = false;
            void Watch(string message) { if (message.StartsWith("Click missed its target", StringComparison.Ordinal)) retryLogged = true; }
            engine.Log += Watch;
            try
            {
                var missFlow = new Workflow { Steps = new() { new() { Kind = "click", Label = "Click target", Selector = "#target", DelayMs = 0, TimeoutMs = 3000 } } };
                await engine.ReplayAsync(missFlow, options, CancellationToken.None);
                Check(retryLogged, "A click that landed beside its target was not detected as missed.");
                Check(missFlow.Steps[0].Status == "Passed" && await engine.ExecuteScriptAsync("targetClicks") == "1", "A missed click was not retried, or a landed click was repeated.");
            }
            finally { engine.Log -= Watch; }

            const string redirectPage = "https://practice.autoweaver.local/redirect-check.html";
            recorded.Clear();
            await engine.NavigateAsync(redirectPage);
            await engine.StartRecordingAsync();
            await Mouse("#pinInput"); await Text("1234");
            var redirectDeadline = System.Diagnostics.Stopwatch.StartNew();
            while (!engine.CurrentUrl.Contains("?token=") || await engine.ExecuteScriptAsync("!!window.__autoweaver && !!document.querySelector('#continue')") != "true")
            {
                if (redirectDeadline.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException("Recorded PIN fixture did not redirect.");
                await Task.Delay(40);
            }
            await Mouse("#continue"); await engine.StopRecordingAsync();
            var recordedDestination = engine.CurrentUrl;
            Check(recorded.Count(s => s.Kind == "fill") == 1 && recorded.Any(s => s.Kind == "navigate" && s.Value == "checkpoint"), "Auto-submit recording lost its fill or navigation checkpoint.");
            await engine.ReplayAsync(new Workflow { StartUrl = redirectPage, Steps = new(recorded) }, options, CancellationToken.None);
            Check(engine.CurrentUrl != recordedDestination && await engine.ExecuteScriptAsync("window.continueCount") == "1", "Recorded PIN redirect replay reused a token or repeated the next click.");
            Workflow RedirectFlow(string start = redirectPage, string destination = redirectPage + "?token=expired-recorded-token") => new()
            {
                StartUrl = start, Steps = new()
                {
                    new() { Kind = "navigate", Url = start, DelayMs = 0 },
                    new() { Kind = "fill", Selector = "#pinInput", Value = "1234", Url = start, DelayMs = 0, TimeoutMs = 1500 },
                    new() { Kind = "navigate", Url = destination, Value = "checkpoint", DelayMs = 0, TimeoutMs = 1500 },
                    new() { Kind = "click", Selector = "#continue", Url = destination, DelayMs = 0 },
                    new() { Kind = "assertText", Selector = "#result", Value = "Continued once", Url = destination, DelayMs = 0 }
                }
            };
            var destinations = new HashSet<string>();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var redirectFlow = RedirectFlow();
                await engine.ReplayAsync(redirectFlow, options, CancellationToken.None);
                Check(redirectFlow.Steps.All(s => s.Status == "Passed"), "Auto-submitted PIN did not continue through its dynamic redirect.");
                Check(!engine.CurrentUrl.Contains("expired-recorded-token") && destinations.Add(engine.CurrentUrl), "Replay reused the recorded token instead of following the new redirect.");
            }
            var refused = false;
            try { await engine.ReplayAsync(RedirectFlow(redirectPage + "?reject=yes"), options, CancellationToken.None); }
            catch (TimeoutException) { refused = true; }
            Check(refused && engine.CurrentUrl.Contains("reject=yes"), "A rejected PIN with no transition was incorrectly accepted.");
            refused = false;
            try { await engine.ReplayAsync(RedirectFlow(destination: "https://different-site.invalid/redirect"), options, CancellationToken.None); }
            catch (TimeoutException) { refused = true; }
            Check(refused, "A matching target on the wrong recorded origin was accepted.");

            // Match the user's actual shape: PIN on site A -> generated URL on recorded
            // site B -> scroll -> click an element initially below the viewport.
            const string targetHost = "redirect-destination.autoweaver.local";
            const string targetPage = "https://" + targetHost + "/redirect-check.html";
            browser.CoreWebView2.SetVirtualHostNameToFolderMapping(targetHost,
                System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Practice"),
                Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.DenyCors);
            try
            {
                var source = redirectPage + "?long=yes&next=" + Uri.EscapeDataString(targetPage);
                var delayedTargetFlow = RedirectFlow(source, targetPage + "?token=old-token&long=yes");
                delayedTargetFlow.Steps.Insert(3, new() { Kind = "scroll", Url = targetPage, Y = 2100, DelayMs = 0, TimeoutMs = 5000 });
                await engine.ReplayAsync(delayedTargetFlow, options, CancellationToken.None);
                Check(engine.CurrentUrl.StartsWith(targetPage) && await engine.ExecuteScriptAsync("window.continueCount") == "1",
                    "Cross-origin recorded redirect could not verify an offscreen target before its scroll step.");

                // Recorded alternatives also work when the primary locator has become stale.
                var transparentFlow = RedirectFlow(redirectPage + "?transparent=yes&next=" + Uri.EscapeDataString(targetPage), targetPage + "?token=old-token");
                transparentFlow.Steps[3].Kind = "check";
                await engine.ReplayAsync(transparentFlow, options, CancellationToken.None);
                Check(await engine.ExecuteScriptAsync("window.continueCount === 1 && document.querySelector('#continue').checked") == "true", "Navigation rejected a rendered transparent radio or repeated its click.");

                delayedTargetFlow.Steps[4].Selector = "#obsolete-continuation";
                delayedTargetFlow.Steps[4].Candidates.Add("#continue");
                await engine.ReplayAsync(delayedTargetFlow, options, CancellationToken.None);
                Check(await engine.ExecuteScriptAsync("window.continueCount") == "1", "Navigation evidence ignored the next step's recorded fallback.");

                foreach (var invalidTarget in new[] { "hidden", "duplicate" })
                {
                    var invalidFlow = RedirectFlow(redirectPage + "?" + invalidTarget + "=yes&next=" + Uri.EscapeDataString(targetPage), targetPage + "?token=expired");
                    invalidFlow.Steps.Insert(3, new() { Kind = "scroll", Y = 2100, DelayMs = 0 });
                    refused = false;
                    try { await engine.ReplayAsync(invalidFlow, options, CancellationToken.None); }
                    catch (TimeoutException) { refused = true; }
                    Check(refused && await engine.ExecuteScriptAsync("window.continueCount") == "0", "A hidden or ambiguous destination target allowed a later click.");
                }
            }
            finally
            {
                await engine.NavigateAsync(page);
                browser.CoreWebView2.ClearVirtualHostNameToFolderMapping(targetHost);
            }
        }
        finally
        {
            if (engine.IsRecording) await engine.StopRecordingAsync();
            engine.StepRecorded -= Record;
            await engine.NavigateAsync(page);
        }
    }
}
