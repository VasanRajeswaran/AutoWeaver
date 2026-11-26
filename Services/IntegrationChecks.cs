using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Local browser integration checks, invoked only by --self-test.</summary>
public static class IntegrationChecks
{
    private const string Page = "https://practice.autoweaver.local/index.html";
    public static async Task RunAsync(BrowserAutomation engine, WebView2 browser)
    {
        if (Environment.GetCommandLineArgs().Contains("--append-only")) { await ((MainWindow)Window.GetWindow(browser)).CheckAppendPlacementAsync(); return; }
        if (Environment.GetCommandLineArgs().Contains("--debug-only")) { await DebugTraceChecks.RunAsync(engine, browser); return; }
        if (Environment.GetCommandLineArgs().Contains("--insertion-only")) { await InsertionIntegrationChecks.RunAsync(engine); await PausedEditingChecks.RunAsync(engine); return; }
        if (Environment.GetCommandLineArgs().Contains("--repair-only")) { await RepairIntegrationChecks.RunAsync(engine); return; }
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("SELF TEST: " + message); }
        WorkflowStep Step(string kind, string selector = "", string value = "", int delay = 0) => new() { Kind = kind, Label = kind + " " + selector, Selector = selector, Value = value, Url = Page, DelayMs = delay, TimeoutMs = 5000 };
        Workflow Flow(params WorkflowStep[] steps) => new() { Name = "Integration check", Steps = new ObservableCollection<WorkflowStep>(steps), StartUrl = Page };
        var options = new ReplayOptions { Speed = 4, UseWindowsCursor = false, Variables = new() { ["test_name"] = "Alex Automation" } };
        var recorded = new List<WorkflowStep>();
        void Record(WorkflowStep step) => recorded.Add(step);
        engine.StepRecorded += Record;
        try
        {
            await BrowserIdentityChecks.RunAsync(engine);
            if (Environment.GetCommandLineArgs().Contains("--identity-only")) return;
            await CheckSettingsWindowAsync(engine);
            if (Environment.GetCommandLineArgs().Contains("--settings-only"))
            { await ScheduleWindowChecks.RunAsync(AppContext.BaseDirectory); return; }
            if (Environment.GetCommandLineArgs().Contains("--api-only")) { await ApiIntegrationChecks.RunAsync(engine, browser); return; }
            await PrivacyIntegrationChecks.RunAsync(engine, browser);
            await StyledControlChecks.RunAsync(engine, browser);
            await CheckAuthoringWindowsAsync(engine);
            await ScheduleWindowChecks.RunAsync(AppContext.BaseDirectory);
            await ApiIntegrationChecks.RunAsync(engine, browser);
            await InsertionIntegrationChecks.RunAsync(engine);
            await PausedEditingChecks.RunAsync(engine);
            await RepairIntegrationChecks.RunAsync(engine);
            await DebugTraceChecks.RunAsync(engine, browser);
            await CheckBrowserProxyBlockingAsync(engine);
            await RunIdentityIntegrationChecks.RunAsync(engine);
            var defaultAgent = engine.DefaultUserAgent;
            await engine.NavigateAsync(Page);
            await engine.ApplyUserAgentAsync("");
            Check(await engine.ExecuteScriptAsync("navigator.userAgentData.brands.length > 0 && navigator.userAgentData.platform === 'Windows'") == "true", "Native identity must keep browser client hints.");
            var changedAgent = "AutoWeaver-Local-Check/1.0";
            await engine.ApplyUserAgentAsync(changedAgent);
            // Virtual-host assets do not traverse a real HTTP request. Use an isolated loopback receiver.
            var requestAgent = await CheckRequestUserAgentAsync(engine);
            Check(requestAgent == changedAgent, "Custom user agent should reach the request header.");
            Check(JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("navigator.userAgent")) == changedAgent, "Custom user agent should reach the next document.");
            await engine.StartRecordingAsync();
            var agentBlocked = false;
            try { await engine.ApplyUserAgentAsync("Must-not-apply"); }
            catch (InvalidOperationException) { agentBlocked = true; }
            await engine.StopRecordingAsync(); recorded.Clear();
            Check(agentBlocked && engine.CurrentUserAgent == changedAgent, "User-agent changes must be blocked during recording.");
            await engine.NavigateAsync(Page);
            await engine.ApplyUserAgentAsync("", reload: true);
            Check(JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("navigator.userAgent")) == defaultAgent, "Empty selection must restore the actual runtime user agent.");
            Check(await engine.ExecuteScriptAsync("navigator.userAgentData.brands.length > 0 && navigator.userAgentData.platform === 'Windows'") == "true", "Restoring native identity must restore client hints.");

            var flow = Flow(
                Step("navigate"), Step("fill", "#name", "{{test_name}}"), Step("fill", "#email", "test@example.com"),
                Step("select", "#role", "saturn"), Step("check", "#newsletter"), Step("uncheck", "#newsletter"), Step("check", "#newsletter"),
                Step("click", "#submit"), Step("assertText", "#success-title", "Profile created."),
                Step("extract", "#success-title", "result"), Step("assertText", "#success-title", "{{result}}"),
                Step("click", "#details-toggle"), Step("waitFor", "#details"), Step("waitText", "#details", "You found it."),
                Step("click", "#details-toggle"), Step("waitHidden", "#details"), Step("click", "#delayed-button"), Step("waitText", "#launch-signal", "Launch signal ready"));
            await engine.ReplayAsync(flow, options, CancellationToken.None);
            Check(flow.Steps.All(s => s.Status == "Passed"), "All workflow actions should pass.");
            Check(await engine.ExecuteScriptAsync("document.querySelector('#name').value") == "\"Alex Automation\"", "Variable input should match.");
            Check(await engine.ExecuteScriptAsync("document.querySelector('#role').value") == "\"saturn\"", "Native select should match.");
            Check(recorded.Count == 0, "Replay must not record itself.");

            var recovered = Step("fill", "#old-name", "Verified Person");
            recovered.Candidates.Add("#name"); recovered.Outcome = new() { Kind = "value", Expected = "{{input}}", TimeoutMs = 1000 };
            await engine.ReplayAsync(Flow(recovered), options, CancellationToken.None);
            Check(recovered.Status == "Passed" && recovered.Selector == "#old-name", "Fallback and outcome verification must not rewrite the saved target.");
            await engine.ExecuteScriptAsync("window.fixtureClicks=0;const b=document.createElement('button');b.id='outcome-fixture';b.textContent='Fixture action';b.onclick=()=>window.fixtureClicks++;document.body.prepend(b);");
            var outcomeFailure = Step("click", "#outcome-fixture"); outcomeFailure.Outcome = new() { Kind = "text", Selector = "#outcome-fixture", Expected = "never observed", TimeoutMs = 200 };
            var rejectedOutcome = false;
            try { await engine.ReplayAsync(Flow(outcomeFailure), options, CancellationToken.None); } catch (TimeoutException) { rejectedOutcome = true; }
            Check(rejectedOutcome && await engine.ExecuteScriptAsync("window.fixtureClicks") == "1", "An unverified outcome must fail without repeating the action.");
            var wrongContext = Step("click", "#outcome-fixture"); wrongContext.Context.Frames.Add("iframe");
            var rejectedContext = false;
            // The Studio supports same-origin frames (since 0.12): a frame chain that does not exist on the page ends as
            // "target not found" rather than "unsupported". What matters is unchanged: the step fails and no input is sent.
            try { await engine.ReplayAsync(Flow(wrongContext), options, CancellationToken.None); } catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { rejectedContext = true; }
            Check(rejectedContext && await engine.ExecuteScriptAsync("window.fixtureClicks") == "1", "A target in a frame that does not exist must fail before any input.");

            // Self-healing: a hidden duplicate is never used; the single visible match is.
            await engine.ExecuteScriptAsync("window.dupRight=0;window.dupWrong=0;document.body.insertAdjacentHTML('afterbegin','<nav style=\"display:none\"><button class=\"dup-menu\" onclick=\"window.dupWrong++\">Account</button></nav><button class=\"dup-menu\" onclick=\"window.dupRight++\">Account</button>')");
            await engine.ReplayAsync(Flow(Step("click", ".dup-menu")), options, CancellationToken.None);
            Check(await engine.ExecuteScriptAsync("window.dupRight + ':' + window.dupWrong") == "\"1:0\"", "Only the visible duplicate may be clicked, exactly once.");
            // Self-healing, in both scrolling modes: with the scroll step deleted, a target that loads only after
            // scrolling is found by scrolling, and a target at the end of a nested scroll area below the fold is reached.
            var timings = new List<string>();
            foreach (var natural in new[] { false, true })
            {
                var mode = natural ? "natural wheel" : "fast";
                await engine.ExecuteScriptAsync("document.querySelectorAll('#lazy-spacer,#lazy-sentinel,#lazy-target,#nest-box,#nest-spacer').forEach(e=>e.remove());window.lazyClicks=0;window.nestClicks=0;scrollTo(0,0);document.body.insertAdjacentHTML('beforeend','<div id=\"lazy-spacer\" style=\"height:3200px\"></div><div id=\"lazy-sentinel\">more</div>');new IntersectionObserver((e,o)=>{if(e.some(x=>x.isIntersecting)&&!document.querySelector('#lazy-target')){o.disconnect();document.body.insertAdjacentHTML('beforeend','<button id=\"lazy-target\" onclick=\"window.lazyClicks++\">Loaded later</button><div style=\"height:300px\"></div>');}}).observe(document.querySelector('#lazy-sentinel'))");
                var lazyFlow = Flow(Step("click", "#lazy-target")); lazyFlow.NaturalScrolling = natural;
                var lazyTimer = Stopwatch.StartNew();
                await engine.ReplayAsync(lazyFlow, options, CancellationToken.None);
                Check(await engine.ExecuteScriptAsync("window.lazyClicks") == "1", $"A target loaded on scroll must be found and clicked exactly once ({mode}).");
                timings.Add($"studio (WebView2) · load-on-scroll ~3,200 px · {mode}: {lazyTimer.ElapsedMilliseconds} ms");
                await engine.ExecuteScriptAsync("scrollTo(0,0);document.body.insertAdjacentHTML('beforeend','<div id=\"nest-spacer\" style=\"height:1400px\"></div><div id=\"nest-box\" style=\"height:220px;width:380px;overflow:auto;border:1px solid #888\"><div style=\"height:1600px\">Long list</div><button id=\"nest-target\" onclick=\"window.nestClicks++\">Deep action</button></div>');scrollTo(0,0)");
                var nestFlow = Flow(Step("click", "#nest-target")); nestFlow.NaturalScrolling = natural;
                var nestTimer = Stopwatch.StartNew();
                await engine.ReplayAsync(nestFlow, options, CancellationToken.None);
                Check(await engine.ExecuteScriptAsync("window.nestClicks") == "1", $"A target in a nested scroll area must be reached and clicked exactly once ({mode}).");
                timings.Add($"studio (WebView2) · nested scroll area below the fold · {mode}: {nestTimer.ElapsedMilliseconds} ms");
            }
            await File.WriteAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "self-healing-timing.txt"), timings);

            // Exercise recording with Chromium input events, not synthetic DOM dispatch.
            await engine.NavigateAsync(Page);
            // Page outlines: a heading with an email address is never used; an ordinary heading is (re-keyed before it is kept).
            await engine.ExecuteScriptAsync("document.body.insertAdjacentHTML('afterbegin','<h2 id=\"aw-outline-email\">Inbox for sam@example.test</h2><h2 id=\"aw-outline-plain\">Order summary</h2>')");
            await engine.StartRecordingAsync();
            async Task Mouse(string selector)
            {
                using var resolved = JsonDocument.Parse(await engine.ExecuteScriptAsync($"window.__autoweaver.resolve({JsonSerializer.Serialize(selector)})"));
                var x = resolved.RootElement.GetProperty("x").GetDouble(); var y = resolved.RootElement.GetProperty("y").GetDouble();
                foreach (var type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
                    await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type, x, y, button = type == "mouseMoved" ? "none" : "left", clickCount = type == "mouseMoved" ? 0 : 1 }));
            }
            await Mouse("#name");
            await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new { text = "Recorded" }));
            // A pause mid-typing, then leaving the field, must still be one fill step.
            await Task.Delay(800);
            await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new { text = " Person" }));
            await Task.Delay(800);
            await Mouse("#password");
            await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.insertText", JsonSerializer.Serialize(new { text = "fake-test-secret-739" }));
            await engine.StopRecordingAsync();
            Check(recorded.Any(s => s.Kind == "fill" && s.Value == "Recorded Person"), "Recorder must capture typed text.");
            Check(recorded.Count(s => s.Kind == "fill" && !s.Sensitive) == 1, "Typing in one field must be recorded as one fill, however it was paced.");
            Check(recorded.Any(s => s.Kind == "fill" && s.Sensitive && s.Value == "fake-test-secret-739"), "Password must be recorded so replay needs no prompt.");
            // Auto Group Steps by Page / Clean Up Steps: each recorded action carries a page outline (hashed marks, never values).
            Check(recorded.Where(s => s.Kind is "click" or "fill").All(s => s.Fingerprint is { Marks.Count: >= 3 } f && f.Marks.All(PageFingerprint.IsMark)), "Recorded actions must carry a page outline.");
            Check(recorded.Any(s => s.Kind == "click" && s.Fingerprint?.TargetKind == "text"), "A click into a text field must be recorded as one.");
            var outlines = JsonSerializer.Serialize(recorded.Select(s => s.Fingerprint));
            Check(!outlines.Contains("Recorded", StringComparison.OrdinalIgnoreCase) && !outlines.Contains("fake-test-secret", StringComparison.Ordinal), "A page outline must never contain typed values.");
            Check(StepPageGrouping.Detect(recorded).PageOf.Distinct().Count() == 1, "Actions on one practice page must be one page.");
            var outlineKey = PageOutlineKey.Load();
            var keyedMarks = recorded.Where(s => s.Fingerprint != null).SelectMany(s => s.Fingerprint!.Marks).ToHashSet();
            Check(recorded.Where(s => s.Fingerprint != null).All(s => s.Fingerprint!.KeyId == PageOutlineKey.KeyIdOf(outlineKey)), "Recorded outlines must be re-keyed with this installation's key.");
            Check(keyedMarks.Contains(PageOutlineKey.Rekey(PageOutlineKey.RecorderMark("hh2order summary"), outlineKey)), "An ordinary heading must be in the (re-keyed) outline.");
            Check(!keyedMarks.Contains(PageOutlineKey.RecorderMark("hh2order summary")), "A plain recorder hash was kept.");
            Check(!keyedMarks.Contains(PageOutlineKey.Rekey(PageOutlineKey.RecorderMark("hh2inbox for sam@example.test"), outlineKey)), "A heading with an email address must never be used.");
            await engine.ExecuteScriptAsync("document.getElementById('aw-outline-email')?.remove(); document.getElementById('aw-outline-plain')?.remove();");
            var captured =new Workflow { Name = "Recorded replay", StartUrl = Page, Steps = new ObservableCollection<WorkflowStep>(recorded) };
            await engine.ExecuteScriptAsync("document.querySelector('#password').value = ''");
            await engine.ReplayAsync(captured, new ReplayOptions { Speed = 4, UseWindowsCursor = false }, CancellationToken.None);
            Check(await engine.ExecuteScriptAsync("document.querySelector('#name').value") == "\"Recorded Person\"", "Recorded workflow must replay text.");
            Check(await engine.ExecuteScriptAsync("document.querySelector('#password').value") == "\"fake-test-secret-739\"", "Recorded password must replay.");

            // Opt-in studio endurance: AW_ENDURANCE=N replays the practice workflow N times, recording the host's memory,
            // handles and threads and the WebView2 processes (count and memory) after each replay.
            if (int.TryParse(Environment.GetEnvironmentVariable("AW_ENDURANCE"), out var rounds) && rounds > 0)
            {
                var samples = new List<object>();
                using var self = Process.GetCurrentProcess();
                var cpuStart = self.TotalProcessorTime; var wall = Stopwatch.StartNew();
                for (var i = 1; i <= rounds; i++)
                {
                    var replay = Stopwatch.StartNew();
                    foreach (var step in flow.Steps) step.Status = "";
                    await engine.ReplayAsync(flow, options, CancellationToken.None);
                    Check(flow.Steps.All(s => s.Status == "Passed"), $"Endurance replay {i} did not pass.");
                    var webviews = NetworkProbe.Descendants().Where(p => p.Name.Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase)).ToList();
                    long webviewMb = 0;
                    foreach (var w in webviews) try { using var p = Process.GetProcessById(w.Id); webviewMb += p.PrivateMemorySize64; } catch { }
                    self.Refresh();
                    samples.Add(new { replay = i, ms = replay.ElapsedMilliseconds, hostWorkingSetMb = self.WorkingSet64 / 1048576.0, hostManagedMb = GC.GetTotalMemory(true) / 1048576.0, hostHandles = self.HandleCount, hostThreads = self.Threads.Count, webviewProcesses = webviews.Count, webviewPrivateMb = webviewMb / 1048576.0 });
                }
                self.Refresh();
                await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "endurance-studio.json"), JsonSerializer.Serialize(new { rounds, hostCpuPercentOfMachine = (self.TotalProcessorTime - cpuStart).TotalSeconds / wall.Elapsed.TotalSeconds / Environment.ProcessorCount * 100, wallSeconds = wall.Elapsed.TotalSeconds, samples }, new JsonSerializerOptions { WriteIndented = true }));
            }

            await ReplayFidelityChecks.RunAsync(engine, browser);

            // Picker selects the target without activating it.
            string? inspected = null;
            void Inspect(string target) => inspected = target;
            engine.ElementInspected += Inspect;
            try
            {
                await engine.SetInspectingAsync(true);
                await Mouse("#details-toggle");
                await Task.Delay(200);
                Check(inspected != null && inspected.Contains("details-toggle"), "Inspector must identify the clicked target.");
                Check(await engine.ExecuteScriptAsync("document.querySelector('#details').hidden") == "true", "Inspector click must not activate the page control.");
            }
            finally { engine.ElementInspected -= Inspect; await engine.SetInspectingAsync(false); }

            // Manual pause and cancellation must leave the engine reusable.
            var manualRun = engine.ReplayAsync(Flow(Step("manual"), Step("wait", delay: 10)), options, CancellationToken.None);
            for (var i = 0; !engine.IsPaused && i < 100; i++) await Task.Delay(20);
            Check(engine.IsPaused, "Manual step must pause the run.");
            engine.Resume(); await manualRun;
            using (var cancel = new CancellationTokenSource(160))
            {
                var cancelled = false;
                try { await engine.ReplayAsync(Flow(Step("wait", delay: 30000)), options, cancel.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled && !engine.IsRunning, "Cancellation must report stop and reset runner state.");
            }
            // Missing and ambiguous selectors must fail instead of choosing another element.
            var failed = false;
            var absent = Step("click", "#does-not-exist"); absent.TimeoutMs = 250;
            try { await engine.ReplayAsync(Flow(absent), options, CancellationToken.None); } catch (TimeoutException) { failed = true; }
            Check(failed, "Missing targets must fail with a timeout.");
            failed = false;
            try { await engine.ReplayAsync(Flow(Step("click", "button")), options, CancellationToken.None); } catch (InvalidOperationException) { failed = true; }
            Check(failed, "Ambiguous targets must be rejected.");
            failed = false;
            try { await engine.ReplayAsync(Flow(Step("waitHidden", "??")), options, CancellationToken.None); } catch (InvalidOperationException) { failed = true; }
            Check(failed, "Invalid CSS must never pass a hidden-element check.");
            await engine.ReplayAsync(Flow(Step("waitUrl", value: "practice.autoweaver.local")), options, CancellationToken.None);
            var scrollToEnd = Step("scroll"); scrollToEnd.Y = 100000;
            await engine.ReplayAsync(Flow(scrollToEnd), options, CancellationToken.None);
            using var scrollState = JsonDocument.Parse(await engine.ExecuteScriptAsync("({y:scrollY,max:document.documentElement.scrollHeight-innerHeight})"));
            Check(Math.Abs(scrollState.RootElement.GetProperty("y").GetDouble() - scrollState.RootElement.GetProperty("max").GetDouble()) < 4, "Scrolling must clamp to the current page boundary.");
            var optional = Step("move", "#missing-menu"); optional.Optional = true; optional.TimeoutMs = 150;
            await engine.ReplayAsync(Flow(optional), options, CancellationToken.None);
            Check(optional.Status == "Skipped optional hover", "An optional hover may be skipped without failing the run.");

            await engine.ExecuteScriptAsync("document.body.innerHTML = `<style>body{margin:20px;font:20px Arial}#wrap{width:300px;line-height:40px}</style><div id='wrap'><span style='display:inline-block;width:245px'>Prefix</span><a id='multi' href='#ok'>Hi Facebook</a></div><button id='covered' style='position:fixed;left:350px;top:80px'>Covered</button><div style='position:fixed;left:340px;top:70px;width:170px;height:80px;z-index:999;background:white'></div>`;");
            using var wrapped = JsonDocument.Parse(await engine.ExecuteScriptAsync("window.__autoweaver.resolve('#multi')"));
            Check(!wrapped.RootElement.GetProperty("obscured").GetBoolean(), "Wrapped link must have an exposed hit point even when its bounding centre is whitespace.");
            using var covered = JsonDocument.Parse(await engine.ExecuteScriptAsync("window.__autoweaver.resolve('#covered')"));
            Check(covered.RootElement.GetProperty("obscured").GetBoolean(), "A real overlay must still be detected.");

            // Dynamic framework IDs and reordered locale menus must retain their semantic target.
            await engine.ExecuteScriptAsync("document.body.innerHTML = `<style>body{margin:20px;min-height:0;font:20px Arial}button{display:block;margin:12px}</style><div id='locales'><button id='_r_q_'>Italiano</button><button id='_r_r_'>Italiano (Svizzera)</button><button id='_r_s_'>English (UK)</button></div><input id=':r12:' name='contact_email' aria-label='Contact email'>`; window.scrollTo(0,0);");
            var semanticSelector = JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("window.__autoweaver.selectorFor(document.getElementById('_r_q_'))"))!;
            var inputSelector = JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("window.__autoweaver.selectorFor(document.getElementById(':r12:'))"))!;
            Check(!semanticSelector.Contains("_r_q_", StringComparison.Ordinal) && semanticSelector.Contains("Italiano", StringComparison.Ordinal), "Locale selector must use stable text instead of a React ID.");
            Check(!inputSelector.Contains(":r12:", StringComparison.Ordinal) && inputSelector.Contains("contact_email", StringComparison.Ordinal), "Input selector must prefer a stable name over a React ID.");
            await engine.ExecuteScriptAsync("document.getElementById('locales').innerHTML = `<button id='_r_new_1'>English (UK)</button><button id='_r_new_2'>Italiano (Svizzera)</button><button id='_r_new_3'>Italiano</button>`; document.querySelector('input').id=':r99:'; document.querySelectorAll('#locales button').forEach(button => button.onclick = () => document.body.dataset.selected = button.textContent);");
            using var exactLocale = JsonDocument.Parse(await engine.ExecuteScriptAsync($"window.__autoweaver.resolve({JsonSerializer.Serialize("text=\"Italiano\"")})"));
            Check(exactLocale.RootElement.GetProperty("count").GetInt32() == 1 && exactLocale.RootElement.GetProperty("text").GetString() == "Italiano", "Exact text selector must not match similarly named locale options.");
            await engine.ReplayAsync(Flow(Step("click", semanticSelector), Step("fill", inputSelector, "stable@example.test")), options, CancellationToken.None);
            Check(await engine.ExecuteScriptAsync("document.body.dataset.selected") == "\"Italiano\"", "Reordered locale menu must click the recorded language, not its former position.");
            Check(await engine.ExecuteScriptAsync("document.querySelector('input').value") == "\"stable@example.test\"", "Input selector must survive a changed framework ID.");
            await engine.ExecuteScriptAsync("document.body.innerHTML = `<a href='/one'>IA di Meta</a><a href='/other'>Learn about <h2>IA di Meta</h2></a><button disabled><span>Disabled target</span></button>`;");
            using var semanticRole = JsonDocument.Parse(await engine.ExecuteScriptAsync($"window.__autoweaver.resolve({JsonSerializer.Serialize("role=link[name=\"IA di Meta\"]")})"));
            Check(semanticRole.RootElement.GetProperty("count").GetInt32() == 1, "Role plus exact name must distinguish a navigation link from a similarly titled card.");
            using var disabledText = JsonDocument.Parse(await engine.ExecuteScriptAsync($"window.__autoweaver.resolve({JsonSerializer.Serialize("text=\"Disabled target\"")})"));
            Check(!disabledText.RootElement.GetProperty("enabled").GetBoolean(), "A text target inside a disabled control must not be considered enabled.");

            // Browser/modal scroll restoration is observable state, not a reason to move a covered background.
            await engine.ExecuteScriptAsync("document.body.innerHTML = `<style>html,body{margin:0;min-height:0;height:auto}</style><div id='scrollview' style='position:fixed;left:30px;top:30px;width:320px;height:220px;overflow:auto'><div style='height:1800px'>Background content</div></div><div id='modal-cover' role='dialog' style='position:fixed;inset:0;z-index:9999;background:#eee'>Modal dialog</div>`; document.getElementById('scrollview').scrollTop=1076; window.__testPointerMoves=0; document.addEventListener('pointermove',()=>window.__testPointerMoves++,true);");
            await Task.Delay(150);
            var pointerMovesBefore = await engine.ExecuteScriptAsync("window.__testPointerMoves");
            using var backgroundBefore = JsonDocument.Parse(await engine.ExecuteScriptAsync("window.__autoweaver.scrollInfo('#scrollview')"));
            Check(backgroundBefore.RootElement.GetProperty("obscured").GetBoolean(), "The test's background scroller must be covered by the dialog.");
            var restoredScroll = Step("scroll", "#scrollview"); restoredScroll.Y = 1076;
            await engine.ReplayAsync(Flow(restoredScroll), options, CancellationToken.None);
            Check(restoredScroll.Status == "Passed", "Already-restored covered scroll must succeed without requiring visibility.");
            Check(await engine.ExecuteScriptAsync("document.getElementById('scrollview').scrollTop") == "1076", "No-op scroll must leave the restored background offset unchanged.");
            Check(await engine.ExecuteScriptAsync("window.__testPointerMoves") == pointerMovesBefore, "Already-satisfied scroll must not move the pointer.");

            // A different desired offset cannot be silently forced behind the modal.
            var blockedScroll = Step("scroll", "#scrollview"); blockedScroll.Y = 500; blockedScroll.Label = "Scroll background";
            string? diagnosticPath = null;
            void DiagnosticLog(string line) { const string prefix = "Failure details saved: "; if (line.StartsWith(prefix, StringComparison.Ordinal)) diagnosticPath = line[prefix.Length..]; }
            engine.Log += DiagnosticLog;
            try
            {
                failed = false;
                try { await engine.ReplayAsync(Flow(blockedScroll), options, CancellationToken.None); }
                catch (InvalidOperationException ex) { failed = ex.Message.Contains("covered", StringComparison.Ordinal) && ex.Message.Contains("#scrollview", StringComparison.Ordinal) && ex.Message.Contains("Scroll background", StringComparison.Ordinal); }
                Check(failed, "Covered scrolling that needs movement must fail with its label, selector and cause.");
                Check(await engine.ExecuteScriptAsync("document.getElementById('scrollview').scrollTop") == "1076", "Blocked scroll must not change the background offset.");
                Check(diagnosticPath != null && File.Exists(diagnosticPath), "A failed step must save a diagnostic JSON file.");
                using var diagnostic = JsonDocument.Parse(await File.ReadAllTextAsync(diagnosticPath!));
                Check(diagnostic.RootElement.GetProperty("selector").GetString() == "#scrollview" && diagnostic.RootElement.GetProperty("target").GetProperty("scrollY").GetInt32() == 1076, "Failure diagnostics must identify the selector and actual scroll state.");
                Check(!diagnostic.RootElement.TryGetProperty("value", out _) && !diagnostic.RootElement.TryGetProperty("variables", out _), "Failure diagnostics must omit typed values and runtime variable data.");
            }
            finally { engine.Log -= DiagnosticLog; }

            // Restore/focus scroll events are trusted too; only actual wheel/drag/key gestures should record.
            await engine.ExecuteScriptAsync("document.body.innerHTML = `<style>html,body{margin:0;min-height:0;height:auto}</style><div id='ledger' style='position:fixed;left:20px;top:20px;width:300px;height:180px;overflow:auto'><div style='height:1500px'>Recorded scroller</div></div>`;");
            recorded.Clear();
            await engine.StartRecordingAsync();
            await engine.ExecuteScriptAsync("document.getElementById('ledger').scrollTop=300");
            await Task.Delay(350);
            await engine.FlushRecordingAsync();
            Check(!recorded.Any(step => step.Kind == "scroll"), "Programmatic restoration must not become a recorded scroll action.");
            await engine.ExecuteScriptAsync("document.getElementById('ledger').scrollTop=0");
            await Task.Delay(100);
            await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", JsonSerializer.Serialize(new { type = "mouseWheel", x = 100, y = 100, deltaX = 0, deltaY = 300 }));
            await Task.Delay(450);
            await engine.StopRecordingAsync();
            Check(recorded.Any(step => step.Kind == "scroll" && step.Selector == "#ledger" && step.Y > 0), "Actual wheel scrolling must still be recorded with its container.");
            await MainWindow.CheckShutdownAsync();
        }
        finally { engine.StepRecorded -= Record; if (engine.IsRecording) await engine.StopRecordingAsync(); }
    }

    private static async Task CheckAuthoringWindowsAsync(BrowserAutomation engine)
    {
        // A schedule saved before per-day plans existed: the editor must open it and show its shared plan on every day.
        var schedule = new WorkflowSchedule { WorkflowId = Guid.NewGuid().ToString("N"), WorkflowName = "Daily API form workflow", RunsPerDay = 25, Enabled = true };
        new RandomDailyScheduler(TimeZoneInfo.Local, new Random(42)).EnsurePlan(schedule, DateTimeOffset.Now);
        var windows = new Window[]
        {
            new ApiEndpointDialog(new WorkflowStep { Kind = "fill", Label = "Fill customer name", ApiEndpoint = "https://example.com/next-value" }, new Uri(engine.Proxy.ProxyUri)),
            new ScheduleEditorWindow([new ScheduleWorkflow(schedule.WorkflowId, schedule.WorkflowName)], schedule, [])
        };
        for (var index = 0; index < windows.Length; index++)
        {
            var window = windows[index];
            window.Owner = Application.Current.MainWindow; window.ShowActivated = false; window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -19000; window.Top = -19000;
            try
            {
                window.Show(); window.UpdateLayout();
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(window); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(AppContext.BaseDirectory, $"authoring-preview-{index}.png")); encoder.Save(output);
            }
            finally { window.Close(); }
        }
    }

    private static async Task<string?> CheckRequestUserAgentAsync(BrowserAutomation engine)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task<string?> Receive()
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            string? userAgent = null;
            while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 } line)
                if (line.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase)) userAgent = line[11..].Trim();
            var body = Encoding.UTF8.GetBytes("<!doctype html><title>Local user-agent check</title><p>Local fixture</p>");
            var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, deadline.Token); await stream.WriteAsync(body, deadline.Token);
            return userAgent;
        }
        var receive = Receive();
        try { await engine.NavigateAsync($"http://127.0.0.1:{endpoint.Port}/ua-check", deadline.Token, 15000); return await receive; }
        finally { deadline.Cancel(); listener.Stop(); try { await receive; } catch (OperationCanceledException) { } }
    }

    private static async Task CheckBrowserProxyBlockingAsync(BrowserAutomation engine)
    {
        engine.Proxy.Block();
        try
        {
            foreach (var scheme in new[] { "http", "https" })
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                try { await engine.NavigateAsync($"{scheme}://127.0.0.1:{port}/must-be-blocked", timeoutMs: 4000); }
                catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { }
                if (listener.Pending()) throw new InvalidOperationException($"SELF TEST: Browser bypassed the blocked proxy for {scheme}.");
            }
        }
        finally { engine.Proxy.UseDirect(); }
        // Positive control: same browser can reach a fresh local receiver when explicitly direct.
        await CheckRequestUserAgentAsync(engine);
    }

    // Explicit opt-in only: reads a saved profile, verifies the actual browser route, then disconnects.
    public static async Task RunBrowserVpnAsync(BrowserAutomation engine, string profileId)
    {
        VpnProfileStore.ValidateId(profileId);
        var store = new VpnProfileStore();
        var profile = store.LoadAll().Single(item => item.Id == profileId);
        const string endpoint = "https://api.nordvpn.com/v1/helpers/ips/insights";
        using var direct = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(15) };
        async Task<string> DirectIp()
        {
            using var result = JsonDocument.Parse(await direct.GetStringAsync(endpoint));
            return result.RootElement.GetProperty("ip").GetString()!;
        }
        var before = await DirectIp();
        var services = WireGuardTunnelService.InstalledProfileIds().Order().ToArray();
        try
        {
            await engine.Vpn.ConnectAsync(profile, store);
            var verification = await engine.Vpn.VerifyAsync();
            if (!verification.IsNordVerified) throw new InvalidOperationException("LIVE CHECK: " + verification.UserMessage);
            await engine.NavigateAsync(endpoint, timeoutMs: 20000);
            var body = JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("document.body.innerText"))!;
            using var browser = JsonDocument.Parse(body);
            var browserIp = browser.RootElement.GetProperty("ip").GetString();
            if (browser.RootElement.GetProperty("protected").ValueKind != JsonValueKind.True || browserIp != verification.PublicIp)
                throw new InvalidOperationException("LIVE CHECK: Actual browser route did not match the verified NordVPN route.");
            var during = await DirectIp();
            if (before != during || !services.SequenceEqual(WireGuardTunnelService.InstalledProfileIds().Order()))
                throw new InvalidOperationException("LIVE CHECK: The machine's normal connection changed during the browser test.");
            if (browserIp == during) throw new InvalidOperationException("LIVE CHECK: Browser and ordinary Windows IP are identical; isolation cannot be confirmed on this network.");
            engine.Vpn.Disconnect();
            await engine.NavigateAsync(endpoint + "?autoweaver-check=" + Guid.NewGuid().ToString("N"), timeoutMs: 20000);
            using var restored = JsonDocument.Parse(JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("document.body.innerText"))!);
            if (restored.RootElement.GetProperty("ip").GetString() != before)
                throw new InvalidOperationException("LIVE CHECK: Explicit disconnect did not restore the browser's normal connection.");
            await File.WriteAllTextAsync(Path.Combine(AppContext.BaseDirectory, "browser-vpn-check.json"), JsonSerializer.Serialize(new
            {
                passed = true, browserVpnIp = browserIp, windowsIpBefore = before, windowsIpDuring = during,
                nordVerified = true, browserRestoredAfterDisconnect = true, legacyServicesUnchanged = true, checkedAt = DateTimeOffset.UtcNow
            }));
        }
        finally { engine.Vpn.Disconnect(); }
    }

    private static async Task CheckSettingsWindowAsync(BrowserAutomation engine)
    {
        var fixtureDirectory = Path.Combine(Path.GetTempPath(), "AutoWeaver-settings-check-" + Guid.NewGuid().ToString("N"));
        var settings = BrowserSettingsStore.CreateDefaults(engine.DefaultUserAgent);
        var settingsStore = new BrowserSettingsStore(Path.Combine(fixtureDirectory, "settings.json"));
        var originalProtection = engine.TrackingProtectionLevel;
        var originalAgent = engine.CurrentUserAgent;
        var window = new BrowserSettingsWindow(engine, settingsStore, settings, _ => { }, new VpnProfileStore(Path.Combine(fixtureDirectory, "vpn")))
        {
            Owner = Application.Current.MainWindow, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -19000, Top = -19000
        };
        try
        {
            window.Show();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var agents = (ListBox)window.FindName("AgentsList");
            if (agents.Items.Count != 2 || agents.SelectedItem is not UserAgentProfile { UserAgent.Length: 0 })
                throw new InvalidOperationException("Settings window failed to bind the available user-agent profiles.");
            var tabs = (TabControl)window.FindName("SettingsTabs");
            var nativeIdentity = (RadioButton)window.FindName("NativeIdentityButton");
            var rotateIdentity = (RadioButton)window.FindName("RotateIdentityButton");
            if (nativeIdentity.IsChecked != true || rotateIdentity.IsChecked == true)
                throw new InvalidOperationException("Browser identity settings did not load native mode.");
            rotateIdentity.IsChecked = true;
            for (var tab = 0; tab < tabs.Items.Count; tab++)
            {
                tabs.SelectedIndex = tab; window.UpdateLayout();
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
                var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(window);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(AppContext.BaseDirectory, $"settings-preview-{tab}.png"));
                encoder.Save(output);
            }

            // Saving privacy must not save a half-edited UA draft, and saving that UA later
            // must not drop the cookie/protection settings introduced in the other tab.
            var originalName = settings.SelectedProfile!.Name;
            ((UserAgentProfile)agents.SelectedItem).Name = "Unsaved user-agent draft";
            ((ComboBox)window.FindName("ProtectionLevelBox")).SelectedValue = "balanced";
            ((Button)window.FindName("SavePrivacyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSave(() => File.Exists(settingsStore.FilePath) && settingsStore.LoadRequiredForRuns().TrackingProtectionLevel == "balanced");
            var saved = settingsStore.LoadRequiredForRuns();
            if (saved.TrackingProtectionLevel != "balanced" || saved.SelectedProfile!.Name != originalName || !engine.IsJavaScriptEnabled)
                throw new InvalidOperationException("Saving privacy lost settings, disabled JavaScript or saved unfinished user-agent edits.");
            if (!saved.UseNativeBrowserIdentity) throw new InvalidOperationException("Privacy save committed an unfinished identity preference.");
            ((Button)window.FindName("SaveAgentButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSave(() => settingsStore.LoadRequiredForRuns().SelectedProfile!.Name == "Unsaved user-agent draft");
            saved = settingsStore.LoadRequiredForRuns();
            if (saved.TrackingProtectionLevel != "balanced" || !saved.AutoRotateRunIdentity || saved.UseNativeBrowserIdentity)
                throw new InvalidOperationException("Saving user-agent profiles lost privacy or automatic run settings.");
            nativeIdentity.IsChecked = true;
            ((Button)window.FindName("SaveAgentButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForSave(() => settingsStore.LoadRequiredForRuns().UseNativeBrowserIdentity);

            async Task WaitForSave(Func<bool> isSaved)
            {
                var timer = Stopwatch.StartNew();
                while (!isSaved())
                {
                    if (timer.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException("Settings save failed: " + ((TextBlock)window.FindName("SettingsStatus")).Text);
                    await Task.Delay(30);
                }
            }
        }
        finally
        {
            window.Close();
            engine.ApplyTrackingProtection(originalProtection);
            await engine.ApplyUserAgentAsync(originalAgent);
        }
    }

    public static async Task RunWindowsCursorAsync(BrowserAutomation engine, WebView2 browser)
    {
        await engine.NavigateAsync(Page);
        System.Windows.Window.GetWindow(browser)?.Activate();
        var workflow = new Workflow { Steps = new ObservableCollection<WorkflowStep>
        {
            new() { Kind = "fill", Selector = "#name", Value = "Windows cursor check", Url = Page, DelayMs = 0 },
            new() { Kind = "click", Selector = "#details-toggle", Url = Page, DelayMs = 0 },
            new() { Kind = "assertText", Selector = "#details", Value = "You found it.", Url = Page, DelayMs = 0 },
            new() { Kind = "select", Selector = "#role", Value = "saturn", Url = Page, DelayMs = 0 },
            new() { Kind = "check", Selector = "#newsletter", Url = Page, DelayMs = 0 },
            new() { Kind = "move", Selector = "#details-toggle", Url = Page, DelayMs = 0 }
        } };
        await engine.ReplayAsync(workflow, new ReplayOptions { Speed = 1, UseWindowsCursor = true }, CancellationToken.None);
        var actual = new WindowsCursor(browser).Position;
        using var target = JsonDocument.Parse(await engine.ExecuteScriptAsync("window.__autoweaver.resolve('#details-toggle')"));
        if (Math.Abs(actual.X - target.RootElement.GetProperty("x").GetDouble()) > 3 || Math.Abs(actual.Y - target.RootElement.GetProperty("y").GetDouble()) > 3)
            throw new InvalidOperationException("Windows cursor did not reach the browser target.");
        // Cover zoom/DPI coordinate conversion independently of CSS pixel input.
        browser.ZoomFactor = 1.25;
        try
        {
            var zoomFlow = new Workflow { Steps = new ObservableCollection<WorkflowStep> { new() { Kind = "click", Selector = "#details-toggle", Url = Page, DelayMs = 0 } } };
            await engine.ReplayAsync(zoomFlow, new ReplayOptions(), CancellationToken.None);
            if (await engine.ExecuteScriptAsync("document.querySelector('#details').hidden") != "true") throw new InvalidOperationException("Native mouse click failed at 125% browser zoom.");
        }
        finally { browser.ZoomFactor = 1; }
    }
}
