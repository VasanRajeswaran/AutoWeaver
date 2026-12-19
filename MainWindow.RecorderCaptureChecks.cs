using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// --recorder-capture-check (0.20.0): real recordings in the Studio browser on a loopback fixture website, driven with
/// the browser's own trusted input (the DevTools Input domain the Studio replays with), asserting the steps that were
/// recorded: their kinds, targets and order. Covers fast typing then Enter, typing then a link, typing then a page-made
/// navigation (same site and another site), a control that removes itself when pressed, a page handler that stops
/// events, open shadow DOM (field, checkbox, select), a same-origin frame (order across documents), contenteditable,
/// select, checkbox, HTML drag and drop, a pointer drag, an SPA route change, a double-click, a keyboard shortcut, a
/// frame the page wrote itself, a target identified only by position, a recorder restart, message numbering, and the
/// recorder's time per event on a large page. Loopback only; no website, no model, no key.
/// Filter scenarios with AW_CHECK_FILTER="part|other".
/// </summary>
public partial class MainWindow
{
    internal static async Task CheckRecorderCaptureAsync(string file)
    {
        var lines = new List<string> { "INFO · loopback fixture website only; trusted browser input (DevTools Input domain); every result is the recorded step list." };
        var ok = true;
        var filter = (Environment.GetEnvironmentVariable("AW_CHECK_FILTER") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        void Write() => File.WriteAllLines(file, lines);
        void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {name} · {detail}"); Write(); }
        void Info(string text) { lines.Add("INFO · " + text); Write(); }
        await using var site = new RecorderFixtureSite();
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30);
            var engine = window._engine;
            engine.Proxy.UseDirect();
            window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            var core = window.Browser.CoreWebView2;
            var steps = new List<WorkflowStep>();
            void OnRecorded(WorkflowStep s) => steps.Add(s);
            engine.StepRecorded += OnRecorded;
            var problems = new List<(string Scenario, RecordingDiagnostic Diagnostic)>();
            var current = "";
            void OnProblem(RecordingDiagnostic d) => problems.Add((current, d));
            engine.RecordingProblem += OnProblem;

            async Task<string> Js(string script) => await engine.ExecuteScriptAsync(script);
            async Task Cdp(string method, object args) => await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args));
            // The centre of an element in top-page coordinates: a selector in the page, or "frame|selector" inside a same-origin frame.
            async Task<(double X, double Y)> Point(string target)
            {
                var parts = target.Split('|');
                var script = parts.Length == 2
                    ? $"(() => {{ const f = document.querySelector({JsonSerializer.Serialize(parts[0])}); f.scrollIntoView({{block:'center'}}); const fr = f.getBoundingClientRect(); const e = f.contentDocument.querySelector({JsonSerializer.Serialize(parts[1])}); const r = e.getBoundingClientRect(); return {{ x: fr.left + f.clientLeft + r.left + r.width / 2, y: fr.top + f.clientTop + r.top + r.height / 2 }}; }})()"
                    : $"(() => {{ const p = {JsonSerializer.Serialize(target)}.split(' >>> '); let e = document.querySelector(p[0]); for (const s of p.slice(1)) e = e.shadowRoot.querySelector(s); e.scrollIntoView({{block:'center'}}); const r = e.getBoundingClientRect(); return {{ x: r.left + r.width / 2, y: r.top + r.height / 2 }}; }})()";
                using var json = JsonDocument.Parse(await Js(script));
                return (json.RootElement.GetProperty("x").GetDouble(), json.RootElement.GetProperty("y").GetDouble());
            }
            async Task Move(double x, double y, int buttons = 0) => await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y, button = buttons == 0 ? "none" : "left", buttons });
            async Task Click(string target, int count = 1)
            {
                var (x, y) = await Point(target);
                await Move(x, y);
                for (var i = 1; i <= count; i++)
                {
                    await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", buttons = 1, clickCount = i });
                    await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", buttons = 0, clickCount = i });
                }
            }
            async Task Type(string text)
            {
                foreach (var c in text)
                {
                    var upper = char.ToUpperInvariant(c);
                    var code = char.IsLetter(c) ? "Key" + upper : char.IsDigit(c) ? "Digit" + c : c == ' ' ? "Space" : "";
                    var vk = char.IsLetterOrDigit(c) ? (int)upper : c == ' ' ? 32 : 0;
                    await Cdp("Input.dispatchKeyEvent", new { type = "keyDown", key = c.ToString(), code, text = c.ToString(), unmodifiedText = c.ToString(), windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk });
                    await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key = c.ToString(), code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk });
                }
            }
            async Task Key(string key, string code, int vk, int modifiers = 0, string? text = null)
            {
                await Cdp("Input.dispatchKeyEvent", text == null ? new { type = "rawKeyDown", key, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, modifiers } : (object)new { type = "keyDown", key, code, text, unmodifiedText = text, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, modifiers });
                await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, modifiers });
            }
            async Task<bool> Until(Func<bool> condition, double seconds)
            {
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed.TotalSeconds < seconds) { if (condition()) return true; await Task.Delay(50); }
                return condition();
            }
            async Task<bool> UntilJs(string script, string expected, double seconds)
            {
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed.TotalSeconds < seconds) { if (await Js(script) == expected) return true; await Task.Delay(50); }
                return false;
            }
            async Task Open(string path)
            {
                if (engine.IsRecording) await engine.StopRecordingAsync();
                await engine.NavigateAsync(site.Url + path);
                await UntilJs("document.readyState", "\"complete\"", 10);
                steps.Clear();
                await engine.StartRecordingAsync(includeStartingPage: false);
            }
            async Task Finish() { await engine.FlushRecordingAsync(); await engine.StopRecordingAsync(); }
            string Describe() => string.Join(" → ", steps.Select(s => s.Kind + (s.Kind == "navigate" ? "(" + new Uri(s.Url).AbsolutePath + ")" : "[" + Short(s.Selector) + "]") + (s.Kind is "fill" or "key" or "select" ? "=" + Short(s.Value) : "") + (s.Context.Frames.Count > 0 ? "{frame}" : "")));
            static string Short(string text) => text.Length <= 60 ? text : text[..60] + "…";
            int IndexOf(Func<WorkflowStep, bool> match) => steps.FindIndex(s => match(s));
            bool Lost() => engine.RecordingDiagnostics.Any(d => d.Level is "lost" or "repeated" or "error");
            string Diagnostics() => engine.RecordingDiagnostics.Count == 0 ? "no diagnostics" : string.Join(" | ", engine.RecordingDiagnostics.Select(d => d.Level + ":" + Short(d.Message)));
            bool Run(string name) => filter.Length == 0 || filter.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase));
            async Task Scenario(string name, Func<Task<(bool, string)>> body)
            {
                if (!Run(name)) return;
                current = name;
                try { var (pass, detail) = await body(); Result(name, pass, detail); }
                catch (Exception ex) { Result(name, false, ex.GetType().Name + ": " + ex.Message); }
                finally { try { if (engine.IsRecording) await engine.StopRecordingAsync(); } catch (Exception) { } }
            }

            await Scenario("Fast typing then Enter: one fill with the whole value, then Enter, then the page change (in that order)", async () =>
            {
                await Open("form");
                await Click("#term");
                await Type("kettle 42");
                await Key("Enter", "Enter", 13, text: "\r");   // immediately: no pause for the typing buffer
                await Until(() => steps.Any(s => s is { Kind: "navigate", Value: "checkpoint" }), 10);
                await Finish();
                var fill = IndexOf(s => s is { Kind: "fill", Value: "kettle 42" }); var enter = IndexOf(s => s is { Kind: "key", Value: "Enter" }); var nav = IndexOf(s => s.Kind == "navigate");
                return (fill >= 0 && fill < enter && enter < nav && steps.Count(s => s.Kind == "fill") == 1 && !Lost(), Describe() + " · " + Diagnostics());
            });
            await Scenario("Typing then an immediate click on a link that navigates: fill, click, page change", async () =>
            {
                await Open("form");
                await Click("#q");
                await Type("abc");
                await Click("#go");
                await Until(() => steps.Any(s => s is { Kind: "navigate", Value: "checkpoint" }), 10);
                await Finish();
                var fill = IndexOf(s => s is { Kind: "fill", Value: "abc" }); var click = IndexOf(s => s.Kind == "click" && s.Label.Contains("Next page")); var nav = IndexOf(s => s.Kind == "navigate");
                return (fill >= 0 && fill < click && click < nav && !Lost(), Describe() + " · " + Diagnostics());
            });
            var crossRounds = int.TryParse(Environment.GetEnvironmentVariable("AW_CROSS_SITE_ROUNDS"), out var requested)
                ? Math.Clamp(requested, 1, 2000) : 1;
            using var host = Process.GetCurrentProcess();
            foreach (var cross in new[] { false, true })
            for (var round = 1; round <= (cross ? crossRounds : 1); round++)
                await Scenario($"Typing then a navigation the page makes itself ({(cross ? "to another site: a new browser process" : "same site")}): the typing is recorded before the page change", async () =>
                {
                    await Open("form");
                    await Click("#q");
                    await Type("zebra");
                    // Sample the fixture in the same command as the navigation. A separate command
                    // or flushing the recorder here would change the event ordering under test.
                    var state = await Js("(() => { const q = document.getElementById('q'); const state = " +
                        "{hits:window.fixtureHits,focused:document.activeElement === q,typed:q.value === 'zebra',recording:window.__autoweaver?.state().recording};" +
                        "location.href = " + JsonSerializer.Serialize((cross ? site.CrossUrl : site.Url) + "next") + ";return state;})()");
                    await Until(() => steps.Any(s => s is { Kind: "navigate", Value: "checkpoint" }), 10);
                    await Finish();
                    var fill = IndexOf(s => s is { Kind: "fill", Value: "zebra" }); var nav = IndexOf(s => s.Kind == "navigate");
                    if (cross && crossRounds > 1 && (round == 1 || round % 25 == 0 || round == crossRounds))
                    {
                        host.Refresh();
                        Info($"round={round} private={host.PrivateMemorySize64 / 1048576d:0.0} managed={GC.GetTotalMemory(false) / 1048576d:0.0} handles={host.HandleCount}");
                    }
                    return (steps.Count == 3 && steps[0].Kind == "click" && fill == 1 && nav == 2 && !Lost(),
                        Describe() + " · " + Diagnostics() + " · " + state);
                });
            await Scenario("A button that removes itself when pressed: the click is recorded on that button", async () =>
            {
                await Open("form");
                await Click("#vanish");
                await Finish();
                var gone = await Js("!document.getElementById('vanish')");
                var click = steps.FirstOrDefault(s => s.Kind == "click");
                return (gone == "true" && steps.Count == 1 && click != null && (click.Selector.Contains("vanish") || click.Selector.Contains("Vanish")) && click.Hints?.Text == "Vanish", Describe() + " · " + Diagnostics());
            });
            await Scenario("Immediate stop on release records a removed button exactly once, before the fallback timer", async () =>
            {
                await Open("form");
                // Force the ordering that a fast Stop or a suspended renderer can produce.
                await Js("window.addEventListener('pointerup', () => { window.__autoweaver.flush(); window.__autoweaver.setRecording(false); }, { capture:true, once:true })");
                await Click("#vanish");
                await Finish();
                return (steps.Count == 1 && steps[0].Kind == "click" && steps[0].Hints?.Text == "Vanish" && !Lost(), Describe() + " · " + Diagnostics());
            });
            await Scenario("Page handlers that stop events on the window (a click, Control+K): both are still recorded", async () =>
            {
                await Open("form");
                await Click("#guarded");
                await Key("k", "KeyK", 75, modifiers: 2);
                await Finish();
                var stopped = await Js("(window.guardedClicks || 0) + ':' + !!window.palette");
                return (stopped == "\"1:true\"" && steps.Any(s => s.Kind == "click" && s.Label.Contains("Guarded")) && steps.Any(s => s is { Kind: "key", Value: "Control+k" }), $"page saw {stopped}; " + Describe());
            });
            await Scenario("Open shadow DOM: a field, a checkbox and a select inside a shadow root are recorded with piercing selectors", async () =>
            {
                await Open("form");
                await Click("#sbox >>> #sname");
                await Type("inside");
                await Click("#sbox >>> #sopt");
                await Js("document.querySelector('#sbox').shadowRoot.querySelector('#ssize').focus()");
                await Key("ArrowDown", "ArrowDown", 40);
                await Finish();
                var fill = steps.FirstOrDefault(s => s is { Kind: "fill", Value: "inside" });
                var check = steps.FirstOrDefault(s => s.Kind == "check");
                var select = steps.FirstOrDefault(s => s is { Kind: "select", Value: "m" });
                return (fill?.Selector.Contains(" >>> ") == true && check?.Selector.Contains(" >>> ") == true && select?.Selector.Contains(" >>> ") == true && fill.Hints?.ShadowDepth == 1, Describe());
            });
            await Scenario("Same-origin frame: typing in the frame then an immediate click in the page records the typing first, with its frame", async () =>
            {
                await Open("form");
                await UntilJs("!!document.querySelector('#inner').contentWindow.__autoweaver", "true", 10);
                await Click("#inner|#finput");
                await Type("framed");
                await Click("#guarded");
                await Finish();
                var fill = IndexOf(s => s is { Kind: "fill", Value: "framed" }); var click = IndexOf(s => s.Kind == "click" && s.Label.Contains("Guarded"));
                return (fill >= 0 && fill < click && steps[fill].Context.Frames.Count == 1 && steps[click].Context.Frames.Count == 0, Describe());
            });
            await Scenario("Contenteditable: typing is one fill of the editor's text", async () =>
            {
                await Open("form");
                await Click("#editor");
                await Type("note text");
                await Finish();
                return (steps.Count(s => s.Kind == "fill") == 1 && steps.Any(s => s.Kind == "fill" && s.Value.Trim() == "note text" && (s.Selector.Contains("editor") || s.Selector.Contains("Notes"))), Describe());
            });
            await Scenario("Native select (keyboard), checkbox and radio (click): one select step with the value, one check step each, no click", async () =>
            {
                await Open("form");
                await Js("document.querySelector('#color').focus()");
                await Key("ArrowDown", "ArrowDown", 40);
                await Click("#agree");
                await Click("#r2");
                await Finish();
                return (steps.Count(s => s is { Kind: "select", Value: "green" }) == 1 && steps.Count(s => s.Kind == "check" && s.Selector.Contains("agree")) == 1
                    && steps.Count(s => s.Kind == "check" && (s.Selector.Contains("r2") || s.Selector.Contains("large") || s.Label.Contains("Large"))) == 1 && steps.Count == 3 && !steps.Any(s => s.Kind == "click"), Describe());
            });
            await Scenario("HTML drag and drop: one replayable drag step naming the card and the drop zone, no click", async () =>
            {
                await Open("form");
                string? intercepted = null;
                var receiver = core.GetDevToolsProtocolEventReceiver("Input.dragIntercepted");
                void OnDrag(object? s, Microsoft.Web.WebView2.Core.CoreWebView2DevToolsProtocolEventReceivedEventArgs e) => intercepted = e.ParameterObjectAsJson;
                receiver.DevToolsProtocolEventReceived += OnDrag;
                try
                {
                    await Cdp("Input.setInterceptDrags", new { enabled = true });
                    var (sx, sy) = await Point("#src"); var (zx, zy) = await Point("#zone");
                    await Move(sx, sy);
                    await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x = sx, y = sy, button = "left", buttons = 1, clickCount = 1 });
                    for (var i = 1; i <= 8 && intercepted == null; i++) { await Move(sx + (zx - sx) * i / 8, sy + (zy - sy) * i / 8, 1); await Task.Delay(30); }
                    await Until(() => intercepted != null, 3);
                    if (intercepted == null) return (false, "the browser did not start a drag for trusted input (Input.dragIntercepted never arrived) · " + Describe());
                    using var data = JsonDocument.Parse(intercepted);
                    var dragData = data.RootElement.GetProperty("data");
                    foreach (var type in new[] { "dragEnter", "dragOver", "drop" })
                        await core.CallDevToolsProtocolMethodAsync("Input.dispatchDragEvent", JsonSerializer.Serialize(new { type, x = zx, y = zy, data = dragData }));
                    await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x = zx, y = zy, button = "left", buttons = 0, clickCount = 1 });
                }
                finally { receiver.DevToolsProtocolEventReceived -= OnDrag; await Cdp("Input.setInterceptDrags", new { enabled = false }); }
                await Finish();
                var dropped = await Js("document.querySelector('#zone').textContent");
                // 0.20.4: a drag step (Selector = the card, Value = the drop zone, X/Y = the drop point within it, 0-1).
                var drag = steps.FirstOrDefault(s => s.Kind == "drag");
                return (dropped.Contains("Card A") && steps.Count == 1 && drag != null && drag.Label.Contains("Card A") && drag.Label.Contains("Drop zone") && drag.Value.Contains("zone", StringComparison.Ordinal)
                    && drag.X is >= 0 and <= 1 && drag.Y is >= 0 and <= 1 && !steps.Any(s => s.Kind is "click" or "manual"), $"zone '{dropped}'; " + Describe() + $" → {drag?.Value} at {drag?.X:0.##},{drag?.Y:0.##}");
            });
            await Scenario("Pointer drag of a slider: one replayable drag step, not a click", async () =>
            {
                await Open("form");
                var (x, y) = await Point("#knob");
                await Move(x, y);
                await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", buttons = 1, clickCount = 1 });
                for (var i = 1; i <= 10; i++) await Move(x + i * 12, y, 1);
                await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x = x + 120, y, button = "left", buttons = 0, clickCount = 1 });
                await Finish();
                var moved = await Js("document.querySelector('#knob').style.left");
                // Review 0.20.4: a thumb dragged along its own track drops onto the track (never onto itself, which replays as no movement).
                return (steps.Count == 1 && steps[0].Kind == "drag" && steps[0].Label.StartsWith("Drag Volume", StringComparison.Ordinal) && steps[0].Value.Contains("track", StringComparison.Ordinal) && !steps[0].Value.Contains("knob", StringComparison.Ordinal) && steps[0].X is > 0.2 and <= 1,
                    $"knob at {moved}; " + Describe() + $" → {steps.FirstOrDefault()?.Value}");
            });
            await Scenario("SPA route change (pushState after a click): click then one page-change checkpoint, in order", async () =>
            {
                await Open("form");
                await Click("#route");
                await Until(() => steps.Any(s => s.Kind == "navigate"), 5);
                await Finish();
                await Task.Yield();
                var click = IndexOf(s => s.Kind == "click"); var nav = IndexOf(s => s.Kind == "navigate" && s.Url.EndsWith("/settings", StringComparison.Ordinal));
                return (click >= 0 && nav == click + 1 && steps.Count(s => s.Kind == "navigate") == 1, Describe());
            });
            await Scenario("SPA route change then an immediate click: click, page-change checkpoint, then the next click (the checkpoint keeps its place)", async () =>
            {
                await Open("form");
                await Click("#route");
                await Click("#guarded");   // immediately: the browser may still report the previous address
                await Until(() => steps.Any(s => s.Kind == "navigate") && steps.Count(s => s.Kind == "click") == 2, 5);
                await Finish();
                var route = IndexOf(s => s.Kind == "click" && s.Label.Contains("Open settings")); var nav = IndexOf(s => s.Kind == "navigate" && s.Url.EndsWith("/settings", StringComparison.Ordinal));
                var next = IndexOf(s => s.Kind == "click" && s.Label.Contains("Guarded"));
                return (route >= 0 && nav == route + 1 && next == nav + 1 && steps.Count(s => s.Kind == "navigate") == 1, Describe());
            });
            await Scenario("Hover-only control: the hover that opens a menu is recorded (optional) before the click on the item it revealed", async () =>
            {
                await Open("form");
                var (mx, my) = await Point("#menu");
                await Move(mx - 30, my); await Move(mx, my);
                await Until(() => steps.Any(s => s.Kind == "move"), 4);
                await Click("#menu-item");
                await Finish();
                var hover = IndexOf(s => s is { Kind: "move", Optional: true } && s.Label.Contains("Account")); var click = IndexOf(s => s.Kind == "click" && s.Label.Contains("Profile"));
                var opened = await Js("document.querySelector('#menu-out').textContent");
                return (hover >= 0 && click == hover + 1 && opened == "\"profile\"", $"page saw {opened}; " + Describe());
            });
            await Scenario("A link that opens a new window: the click is recorded and the recording reports the window it does not contain", async () =>
            {
                await Open("form");
                await Click("#pop");
                await Until(() => engine.RecordingDiagnostics.Any(d => d.Event == "popup"), 5);
                await Finish();
                var reported = engine.RecordingDiagnostics.Any(d => d is { Level: "unsupported", Event: "popup" });
                return (steps.Count(s => s.Kind == "click" && s.Label.Contains("Pop out")) == 1 && reported, Describe() + " · " + Diagnostics());
            });
            await Scenario("Double-click: one doubleClick step (not two clicks)", async () =>
            {
                await Open("form");
                await Click("#dbl", 2);
                await Finish();
                var count = await Js("document.querySelector('#dbl-count').textContent");
                return (count == "\"1\"" && steps.Count == 1 && steps[0].Kind == "doubleClick", $"page saw {count} double-click(s); " + Describe());
            });
            await Scenario("A frame the page writes itself (no document load): recorded, or reported; never silent", async () =>
            {
                await Open("form");
                await Js("(() => { const f = document.createElement('iframe'); f.id = 'written'; f.style.cssText = 'width:300px;height:60px'; document.body.prepend(f); f.contentDocument.body.innerHTML = '<input id=\"wfield\" aria-label=\"Written field\">'; })()");
                await Click("#written|#wfield");
                await Type("hidden");
                await Click("#guarded");
                await Finish();
                var recorded = steps.Any(s => s is { Kind: "fill", Value: "hidden" } && s.Context.Frames.Count == 1);
                var reported = engine.RecordingDiagnostics.Any(d => d.Level == "dropped" && d.Message.Contains("frame"));
                Info($"frame written by the page: {(recorded ? "the recorder runs in it (the fill was recorded)" : reported ? "the recorder is not in it; the recording says so" : "neither")}");
                return (recorded || reported, Describe() + " · " + Diagnostics());
            });
            await Scenario("One of several alike items is recorded by its identity (its text), not its position (0.20.4)", async () =>
            {
                await Open("form");
                await Click("#plain span:nth-of-type(2)");
                await Finish();
                var click = steps.FirstOrDefault(s => s.Kind == "click");
                var fragile = engine.RecordingDiagnostics.Any(d => d.Level == "fragile");
                return (click != null && click.Selector.StartsWith("item=", StringComparison.Ordinal) && click.Hints is { Positional: false, Tag: "span", Text: "beta" } && click.Hints.Item?.Text == "beta" && !fragile,
                    Describe() + " · " + Diagnostics());
            });
            await Scenario("A target identified only by its position: recorded with recovery hints, and the recording says so", async () =>
            {
                await Open("form");
                await Click("#same span:nth-of-type(2)");
                await Finish();
                var click = steps.FirstOrDefault(s => s.Kind == "click");
                var fragile = engine.RecordingDiagnostics.Any(d => d.Level == "fragile");
                return (click?.Hints is { Positional: true, Tag: "span", Text: "same" } && click.Hints.Item == null && fragile, Describe() + " · " + Diagnostics());
            });
            await Scenario("Recorder restart: stop and start again on the same page; the next click is recorded once, numbering continues without loss", async () =>
            {
                await Open("form");
                await Click("#guarded");
                await engine.StopRecordingAsync();
                steps.Clear();
                await engine.StartRecordingAsync(includeStartingPage: false);
                await Click("#guarded");
                await Finish();
                return (steps.Count == 1 && steps[0].Kind == "click" && !Lost(), Describe() + " · " + Diagnostics());
            });
            await Scenario("Recorder time per event on a large page (6,000 elements, 1,500 identical buttons) and memory over 3,000 pointer moves", async () =>
            {
                await Open("big");
                var before = await Js("performance.memory ? performance.memory.usedJSHeapSize : 0");
                await Click("#bigq");
                await Type("filter text 12345");
                var (x0, y0) = await Point("#row-700 button");
                for (var i = 0; i < 3000; i++) await Move(10 + i % 400, 10 + i / 400 % 300);
                var wall = Stopwatch.StartNew();
                await Click("#row-700 button");
                var clickWall = wall.ElapsedMilliseconds;
                await Finish();
                var after = await Js("performance.memory ? performance.memory.usedJSHeapSize : 0");
                using var stats = JsonDocument.Parse(await Js("window.__autoweaver.recorderStats()"));
                string Stat(string name) => stats.RootElement.TryGetProperty(name, out var e) ? $"{name} n={e.GetProperty("count").GetInt32()} mean={e.GetProperty("totalMs").GetDouble() / Math.Max(1, e.GetProperty("count").GetInt32()):0.00} ms max={e.GetProperty("maxMs").GetDouble():0.0} ms" : name + " n=0";
                var pointerdownMax = stats.RootElement.TryGetProperty("pointerdown", out var pd) ? pd.GetProperty("maxMs").GetDouble() : -1;
                var clickMax = stats.RootElement.TryGetProperty("click", out var cl) ? cl.GetProperty("maxMs").GetDouble() : -1;
                var heapMb = (long.Parse(after) - long.Parse(before)) / 1048576.0;
                var inputMax = stats.RootElement.TryGetProperty("input", out var ip) ? ip.GetProperty("maxMs").GetDouble() : -1;
                var detail = $"{Stat("pointerdown")}; {Stat("click")}; {Stat("input")}; {Stat("keydown")}; {Stat("pointermove")}; heap change {heapMb:0.0} MB over 3,000 moves and a click; click round trip {clickWall} ms · " + Describe();
                Info("Recorder overhead · " + detail);
                return (steps.Count == 3 && steps[1] is { Kind: "fill", Value: "filter text 12345" } && steps[2].Kind == "click" && pointerdownMax >= 0 && pointerdownMax + clickMax < 1000 && inputMax is >= 0 and < 250, detail);
            });
            await Scenario("Message numbering: no recorder message was lost, repeated or unreadable in any scenario above", async () =>
            {
                await Open("form");
                await Click("#guarded");
                await Finish();
                var bad = problems.Where(p => p.Diagnostic.Level is "lost" or "repeated" or "error").ToList();
                var all = problems.GroupBy(p => p.Diagnostic.Level).Select(g => g.Key + "×" + g.Count());
                return (bad.Count == 0, $"diagnostics over the run: {string.Join(", ", all)}" + string.Concat(bad.Select(b => $" | {Short(b.Scenario)}: {b.Diagnostic.Message}")));
            });
            engine.StepRecorded -= OnRecorded;
            engine.RecordingProblem -= OnProblem;
            await Scenario("Download popup opening during cancellation is released", async () =>
            {
                if (!TestIsolation.Active || !JobReporting.Suppressed) throw new InvalidOperationException("Isolated checks only.");
                await engine.NavigateAsync(site.Url + "form");
                var root = Path.Combine(TestIsolation.Root!, "downloads");
                var workflow = new Workflow { Name = "Popup fixture", StartUrl = site.Url + "form", Steps = new()
                    { new() { Kind = "downloadFile", Label = "Popup", Selector = "#pop", TimeoutMs = 5000, DelayMs = 0,
                        Download = new() { Folder = root, FileName = "fixture_{counter}.{ext}", AllowedExtensions = { "csv" } } } } };
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                engine.PopupCreatedForChecks = () => { created.TrySetResult(); return resume.Task.WaitAsync(TimeSpan.FromSeconds(10)); };
                var cancelled = false;
                try
                {
                    var run = engine.ReplayAsync(workflow, new() { UseWindowsCursor = false }, stop.Token);
                    if (await Task.WhenAny(created.Task, run) == created.Task)
                    {
                        stop.Cancel();
                        // Do not wait for the entire run with a pending WebView2 deferral.
                        // The final script on the opener can itself wait for that deferral.
                        await Until(() => !engine.DownloadArmedForChecks, 3);
                        resume.TrySetResult();
                    }
                    try { await run.WaitAsync(TimeSpan.FromSeconds(20)); } catch (OperationCanceledException) { cancelled = true; }
                }
                finally { resume.TrySetResult(); engine.PopupCreatedForChecks = null; }
                await Until(() => engine.DownloadPopupCount == 0, 5);
                return (created.Task.IsCompleted && cancelled && !engine.IsRunning && engine.DownloadPopupCount == 0,
                    $"created={created.Task.IsCompleted} cancelled={cancelled} popup resources={engine.DownloadPopupCount}");
            });
            await Scenario("Download popup saves one file and detaches its observer", async () =>
            {
                if (!TestIsolation.Active || !JobReporting.Suppressed) throw new InvalidOperationException("Isolated checks only.");
                var url = site.Url + "download";
                await engine.NavigateAsync(url);
                var root = Path.Combine(TestIsolation.Root!, "popup-" + Guid.NewGuid().ToString("N"));
                var flow = new Workflow { Name = "Popup download", StartUrl = url, Steps = new()
                    { new() { Kind = "downloadFile", Label = "Download", Selector = "#file", TimeoutMs = 5000, DelayMs = 0,
                        Download = new() { Folder = root, FileName = "fixture_{counter}.{ext}", AllowedExtensions = { "csv" } } } } };
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await engine.ReplayAsync(flow, new() { UseWindowsCursor = false }, stop.Token);
                var files = Directory.GetFiles(root, "*.csv");
                return (files.Length == 1 && File.ReadAllText(files[0]) == "a,b" && engine.DownloadPopupCount == 0,
                    $"files={files.Length} popup resources={engine.DownloadPopupCount}");
            });
            await Scenario("Completed Studio runs release playback callbacks but keep step history", async () =>
            {
                async Task<WeakReference> Complete()
                {
                    var flow = new Workflow { Name = "Lifetime fixture", StartUrl = site.Url + "form",
                        Steps = new() { new() { Kind = "wait", Label = "Wait", DelayMs = 100 } } };
                    var options = new ReplayOptions { UseWindowsCursor = false };
                    var reference = new WeakReference(options);
                    await engine.ReplayAsync(flow, options, CancellationToken.None);
                    return reference;
                }
                var previous = await Complete();
                await Task.Delay(80);
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var kept = engine.LastRunQueue?.History.Any(e => e.State == StepRunState.Completed) == true;
                return (!previous.IsAlive && kept, $"retained options={previous.IsAlive} history={kept}");
            });
            await Scenario("Studio startup callback fault does not leave an active run", async () =>
            {
                var hit = false;
                void FailStart(bool active) { if (active) { hit = true; throw new IOException("Startup fixture"); } }
                engine.RunStateChanged += FailStart;
                try
                {
                    await engine.ReplayAsync(new Workflow { Name = "Startup fixture", StartUrl = site.Url + "form",
                        Steps = new() { new() { Kind = "wait", Label = "Wait", DelayMs = 100 } } },
                        new() { UseWindowsCursor = false, Variables = new() { ["fixture"] = "test-session-value" } }, CancellationToken.None);
                }
                catch (IOException) when (hit) { }
                finally { engine.RunStateChanged -= FailStart; }
                return (hit && !engine.IsRunning && !engine.IsPaused, $"observed={hit} running={engine.IsRunning}");
            });
            await Scenario("Studio release removes session masks and detached browser callbacks", async () =>
            {
                var hub = engine.Observations;
                hub.AddSecret("persistent-fixture");
                hub.AddRunSecret("test-session-value");
                var before = hub.MaskText("test-session-value") != "test-session-value";
                await window.StopStudioBrowserAsync();
                var late = new Services.Observation.ObservationHub();
                var refused = false;
                try { await using var observer = await Services.Observation.WebView2Observer.AttachAsync(core, late, false); }
                catch (Exception) { refused = true; }
                return (before && hub.BodyReader == null && hub.MaskText("test-session-value") == "test-session-value"
                    && hub.MaskText("persistent-fixture") != "persistent-fixture" && refused && late.BodyReader == null,
                    $"masked before={before} detached={hub.BodyReader == null} stale reader absent={refused && late.BodyReader == null}");
            });
        }
        catch (Exception ex) { Result("Recorder capture checks could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        finally { window.Close(); }
        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}");
        await File.WriteAllLinesAsync(file, lines);
    }
}

/// <summary>Checks only: the loopback website of --recorder-capture-check (two addresses: 127.0.0.1 and localhost, two sites).</summary>
internal sealed class RecorderFixtureSite : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accept;
    public string Url { get; }
    public string CrossUrl { get; }

    public RecorderFixtureSite()
    {
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Url = $"http://127.0.0.1:{port}/";
        CrossUrl = $"http://localhost:{port}/";
        _accept = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try { while (!_stop.IsCancellationRequested) { var c = await _listener.AcceptTcpClientAsync(_stop.Token); _ = ServeAsync(c); } }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        try
        {
            var stream = client.GetStream();
            var head = new StringBuilder(); var b = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(b, _stop.Token) == 0) return; head.Append((char)b[0]); }
            var path = head.ToString().Split("\r\n")[0].Split(' ')[1].Split('?')[0];
            if (path == "/fixture.csv")
            {
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/csv\r\nContent-Disposition: attachment; filename=fixture.csv\r\nContent-Length: 3\r\nConnection: close\r\n\r\na,b"u8.ToArray(), _stop.Token);
                return;
            }
            var html = path switch
            {
                "/download" => "<!doctype html><body><a id='file' target='_blank' href='/fixture.csv'>Download</a></body>",
                "/form" => Form,
                "/frame" => "<!doctype html><html><body style='margin:4px'><input id='finput' aria-label='Frame field'> <button id='fbtn'>Frame button</button></body></html>",
                "/big" => Big(),
                "/favicon.ico" => null,
                _ => "<!doctype html><html><head><title>Next</title></head><body><h1>Next page</h1></body></html>",
            };
            var body = Encoding.UTF8.GetBytes(html ?? "");
            var status = html == null ? "404 Not Found" : "200 OK";
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n"), _stop.Token);
            await stream.WriteAsync(body, _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private static string Big()
    {
        var rows = new StringBuilder();
        for (var i = 0; i < 1500; i++) rows.Append($"<div class='r' id='row-{i}'><span>Item {i}</span> <button>Edit</button></div>");
        return "<!doctype html><html><head><title>Large page</title></head><body><h1>Large page</h1><input id='bigq' aria-label='Filter'><main>" + rows + "</main></body></html>";
    }

    private const string Form = """
        <!doctype html><html><head><title>Recorder fixture</title>
        <style>body{font:14px sans-serif;margin:10px}.row{margin:6px 0;min-height:30px}#zone{width:160px;height:50px;border:2px dashed #888;display:inline-block}#track{position:relative;width:300px;height:20px;background:#ddd}#knob{position:absolute;left:0;top:0;width:20px;height:20px;background:#36c}</style></head><body>
        <h1>Recorder fixture</h1>
        <div class="row"><input id="q" name="q" aria-label="Query"> <a id="go" href="/next">Next page</a> <a id="pop" href="/next" target="_blank">Pop out</a></div>
        <div class="row"><form id="search" action="/next" method="get"><input id="term" name="term" aria-label="Search term"></form></div>
        <div class="row"><button id="vanish">Vanish</button> <button id="guarded">Guarded</button> <button id="route">Open settings</button> <button id="dbl">Twice</button> <span id="dbl-count">0</span></div>
        <div class="row"><shadow-box id="sbox"></shadow-box></div>
        <div class="row"><div id="editor" contenteditable="true" aria-label="Notes" style="border:1px solid #999;min-height:24px;width:300px"></div></div>
        <div class="row"><select id="color" name="color"><option value="red">Red</option><option value="green">Green</option><option value="blue">Blue</option></select> <label><input type="checkbox" id="agree" name="agree"> Agree</label> <label><input type="radio" id="r1" name="size" value="small"> Small</label> <label><input type="radio" id="r2" name="size" value="large"> Large</label></div>
        <div class="row"><button id="menu" aria-haspopup="menu">Account</button> <span id="menu-list" style="display:none"><button id="menu-item" role="menuitem">Profile</button></span> <span id="menu-out"></span></div>
        <div class="row"><div id="src" draggable="true" style="display:inline-block;padding:8px;background:#fc6">Card A</div> <div id="zone" aria-label="Drop zone">Drop here</div></div>
        <div class="row"><div id="track"><div id="knob" role="slider" aria-label="Volume" aria-valuenow="0" tabindex="0"></div></div></div>
        <div class="row" id="plain"><span>alpha</span> <span>beta</span></div>
        <div class="row" id="same"><span>same</span> <span>same</span></div>
        <iframe id="inner" src="/frame" style="width:400px;height:60px"></iframe>
        <script>
          window.fixtureHits = [];
          for (const kind of ['pointerdown','pointerup','click','input']) window.addEventListener(kind, e => {
            if (window.fixtureHits.length < 10) window.fixtureHits.push(kind + ':' + (e.target.id || e.target.tagName));
          }, true);
          document.getElementById('vanish').addEventListener('mousedown', e => e.currentTarget.remove());
          window.addEventListener('click', e => { if (e.target.id === 'guarded') { e.stopImmediatePropagation(); window.guardedClicks = (window.guardedClicks || 0) + 1; } }, true);
          window.addEventListener('keydown', e => { if (e.ctrlKey && e.key === 'k') { e.stopImmediatePropagation(); e.preventDefault(); window.palette = true; } }, true);
          document.getElementById('route').addEventListener('click', () => history.pushState({}, '', '/settings'));
          document.getElementById('menu').addEventListener('mouseenter', () => { document.getElementById('menu-list').style.display = 'inline'; });
          document.getElementById('menu-item').addEventListener('click', () => { document.getElementById('menu-out').textContent = 'profile'; });
          document.getElementById('dbl').addEventListener('dblclick', () => { const c = document.getElementById('dbl-count'); c.textContent = String(Number(c.textContent) + 1); });
          customElements.define('shadow-box', class extends HTMLElement { constructor() { super(); const r = this.attachShadow({ mode: 'open' });
            r.innerHTML = '<input id="sname" aria-label="Shadow name"> <label><input type="checkbox" id="sopt"> Shadow option</label> <select id="ssize" aria-label="Size"><option value="s">S</option><option value="m">M</option></select>'; } });
          const zone = document.getElementById('zone');
          document.getElementById('src').addEventListener('dragstart', e => e.dataTransfer.setData('text/plain', 'Card A'));
          zone.addEventListener('dragover', e => e.preventDefault());
          zone.addEventListener('drop', e => { e.preventDefault(); zone.textContent = 'Dropped ' + e.dataTransfer.getData('text/plain'); });
          const knob = document.getElementById('knob'); let grab = null;
          knob.addEventListener('pointerdown', e => { grab = { x: e.clientX, left: knob.offsetLeft }; knob.setPointerCapture(e.pointerId); });
          knob.addEventListener('pointermove', e => { if (grab) knob.style.left = Math.max(0, Math.min(280, grab.left + e.clientX - grab.x)) + 'px'; });
          knob.addEventListener('pointerup', () => { grab = null; knob.setAttribute('aria-valuenow', String(parseInt(knob.style.left) || 0)); });
        </script></body></html>
        """;

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { await _accept; } catch (Exception) { }
        _stop.Dispose();
    }
}
