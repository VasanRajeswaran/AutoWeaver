using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// --recorder-fidelity-check (QA, 0.20.0): an independent end-to-end judge of recording fidelity, Clean Up Steps,
/// scrolling and live step editing, written against BEHAVIOUR. For every scenario page of a loopback website
/// (<see cref="RecorderFidelitySite"/>) and three repetitions: (1) record realistic interactions through the Studio's
/// own Record button path while browser input (DevTools input events, never the real mouse or keyboard) drives the page,
/// (2) inspect the captured steps, (3) apply Clean Up Steps, (4) edit the workflow, (5) replay it with the Studio's own
/// Run path and on the Background engine, (6) judge from the SERVER's ground truth (requests, values submitted, order,
/// final state) and from scroll positions the page sampled with timestamps (intermediate positions, not just the end).
/// Intentional failure cases must be reported as failures. A live-edit scenario deletes completed and pending steps
/// through the editor's command during a Studio run and proves from server counters which steps executed.
///
/// A criterion that depends on work in progress elsewhere names it ("needs Agent N"); on a baseline build (before
/// 0.20.0, or AW_QA_BASELINE=1) its failure is reported as EXPECTED-FAIL, never as a pass, and the criterion is never
/// relaxed. Isolated data, loopback site behind a loopback test proxy, AutoWeaver-owned browsers only.
/// Options: AW_CHECK_FILTER="form|spa" (scenario keys), AW_QA_REPS (default 3).
/// </summary>
public partial class MainWindow
{
    private sealed record FidelityVerdict(string Name, string? Needs, bool Pass, string Detail);
    private sealed record FidelityExpect(string Name, string[] Kinds, string[] Hints, Func<WorkflowStep, bool>? Value = null, bool Essential = true, string? Needs = null);
    private sealed record FidelityFailure(string Name, string? Needs, Action<RecorderFidelitySite> Arrange, Func<string, List<FidelityVerdict>> Judge);

    private sealed class FidelityScenario
    {
        public string Key = "", Title = "", Start = "";
        public Func<FidelityDriver, Task> Drive = _ => Task.CompletedTask;
        public List<FidelityExpect> Expected = new();
        public Func<IReadOnlyList<WorkflowStep>, List<FidelityVerdict>>? Inspect;
        public bool CleanupAll;
        public Func<MainWindow, string>? Edit;
        public Func<string, List<FidelityVerdict>> Judge = _ => new();
        public string? RunNeeds;
        public bool Background = true;
        public string? SampledPath;
        public string? SmoothNeeds;
        public List<FidelityFailure> Failures = new();
    }

    // ==================================================================== report
    private sealed class FidelityReport
    {
        private sealed class Row { public string Scenario = "", Engine = "", Name = "", Needs = ""; public List<(int Rep, bool Pass, string Detail)> Reps = new(); }
        private readonly string _file; private readonly bool _baseline;
        private readonly List<string> _head = new(), _metrics = new();
        private readonly List<Row> _rows = new();
        public FidelityReport(string file, bool baseline) { _file = file; _baseline = baseline; }
        public void Info(string text) { _head.Add("INFO · " + text); Write(); }
        public void Metric(string text) { _metrics.Add("METRIC · " + text); Write(); }
        public void Add(string scenario, string engine, int rep, FidelityVerdict v)
        {
            var row = _rows.FirstOrDefault(r => r.Scenario == scenario && r.Engine == engine && r.Name == v.Name);
            if (row == null) { row = new Row { Scenario = scenario, Engine = engine, Name = v.Name, Needs = v.Needs ?? "" }; _rows.Add(row); }
            row.Reps.Add((rep, v.Pass, v.Detail));
            Write();
        }
        public int Failed => _rows.Count(r => Status(r) == "FAIL");
        public int Expected => _rows.Count(r => Status(r).StartsWith("EXPECTED-FAIL", StringComparison.Ordinal));
        public int Passed => _rows.Count(r => Status(r).StartsWith("PASS", StringComparison.Ordinal));
        private string Status(Row r) => r.Reps.All(x => x.Pass) ? "PASS" : r.Needs.Length > 0 && _baseline ? $"EXPECTED-FAIL on baseline (needs {r.Needs})" : "FAIL";
        public IEnumerable<string> Lines()
        {
            foreach (var h in _head) yield return h;
            foreach (var r in _rows)
            {
                var status = Status(r);
                var ok = r.Reps.Count(x => x.Pass);
                var shown = r.Reps.Where(x => !x.Pass).Take(2).ToList();
                if (shown.Count == 0) shown = r.Reps.TakeLast(1).ToList();
                var owner = r.Needs.Length > 0 && status == "PASS" ? $" [owned by {r.Needs}]" : "";
                yield return $"{status} · {r.Scenario} · {r.Engine} · {r.Name}{owner} · {ok}/{r.Reps.Count} reps · " + string.Join(" || ", shown.Select(x => $"rep {x.Rep}: {x.Detail}"));
            }
            foreach (var m in _metrics) yield return m;
        }
        public void Write() { try { File.WriteAllLines(_file, Lines()); } catch (IOException) { } }
        public void Finish()
        {
            var lines = Lines().ToList();
            lines.Add($"{(Failed == 0 ? "ALL PASSED" : "SOME FAILED")} · {Passed} passed, {Expected} expected failures on baseline (need other agents' work), {Failed} failed"
                + (_baseline ? " · baseline build: EXPECTED-FAIL lines become FAIL on 0.20.0" : ""));
            File.WriteAllLines(_file, lines);
        }
    }

    // ==================================================================== browser input (DevTools input events into the Studio's WebView2)
    private sealed class FidelityDriver
    {
        private readonly MainWindow _w;
        private double _x = 300, _y = 200;
        public FidelityDriver(MainWindow w) => _w = w;
        private Task Cdp(string method, object args) => _w.Browser.CoreWebView2.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args));
        public Task<string> Js(string script) => _w._engine.ExecuteScriptAsync(script);

        public sealed record Box(double X, double Y, double Top, double Bottom, double ClipTop, double ClipBottom, double Vw, double Vh);

        /// <summary>"css", "frameCss | innerCss" (same-origin frame), "host >>> inner" (open shadow root) or "js:expression".</summary>
        private const string LocateJs = """
            (() => { try {
              const spec = __SPEC__; let doc = document, ox = 0, oy = 0, el = null;
              const parts = spec.startsWith('js:') ? [spec] : spec.split(' | ');
              for (let i = 0; i < parts.length; i++) {
                const part = parts[i];
                if (i < parts.length - 1) { const f = doc.querySelector(part); if (!f || !f.contentDocument) return null; const r = f.getBoundingClientRect(); ox += r.left + f.clientLeft; oy += r.top + f.clientTop; doc = f.contentDocument; continue; }
                if (part.startsWith('js:')) el = (new doc.defaultView.Function('document', 'return (' + part.slice(3) + ');'))(doc);
                else { let root = doc; const hops = part.split(' >>> '); for (let h = 0; h < hops.length; h++) { el = root.querySelector(hops[h]); if (!el) return null; if (h < hops.length - 1) { root = el.shadowRoot; if (!root) return null; } } }
              }
              if (!el || !el.isConnected) return null;
              const r = el.getBoundingClientRect(); if (r.width === 0 && r.height === 0) return null;
              let top = 0, bottom = (doc.defaultView.innerHeight);
              for (let a = el.parentElement; a; a = a.parentElement) { const s = doc.defaultView.getComputedStyle(a); if (/(auto|scroll|hidden)/.test(s.overflowY) && a !== doc.documentElement && a !== doc.body) { const ar = a.getBoundingClientRect(); top = Math.max(top, ar.top); bottom = Math.min(bottom, ar.bottom); } }
              return { x: ox + r.left + r.width / 2, y: oy + r.top + r.height / 2, top: oy + r.top, bottom: oy + r.bottom, clipTop: oy + top, clipBottom: oy + bottom, vw: innerWidth, vh: innerHeight };
            } catch (e) { return null; } })()
            """;

        public async Task<Box?> Locate(string spec)
        {
            var raw = await Js(LocateJs.Replace("__SPEC__", JsonSerializer.Serialize(spec), StringComparison.Ordinal));
            if (string.IsNullOrEmpty(raw) || raw == "null") return null;
            using var d = JsonDocument.Parse(raw);
            var r = d.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            double G(string n) => r.GetProperty(n).GetDouble();
            return new(G("x"), G("y"), G("top"), G("bottom"), Math.Max(0, G("clipTop")), Math.Min(G("vh"), G("clipBottom")), G("vw"), G("vh"));
        }
        public async Task<Box> WaitLocate(string spec, int timeoutMs = 10000)
        {
            var t = Stopwatch.StartNew();
            while (true)
            {
                if (await Locate(spec) is { } b) return b;
                if (t.ElapsedMilliseconds > timeoutMs) throw new InvalidOperationException($"driver: '{spec}' did not appear within {timeoutMs} ms");
                await Task.Delay(50);
            }
        }
        public async Task WaitJs(string condition, int timeoutMs = 10000)
        {
            var t = Stopwatch.StartNew();
            while (await Js($"(() => {{ try {{ return !!({condition}); }} catch (e) {{ return false; }} }})()") != "true")
            {
                if (t.ElapsedMilliseconds > timeoutMs) throw new InvalidOperationException($"driver: '{condition}' did not hold within {timeoutMs} ms");
                await Task.Delay(50);
            }
        }
        public async Task WaitUrl(string part, int timeoutMs = 10000)
        {
            var t = Stopwatch.StartNew();
            while (!_w._engine.CurrentUrl.Contains(part, StringComparison.Ordinal))
            {
                if (t.ElapsedMilliseconds > timeoutMs) throw new InvalidOperationException($"driver: the address did not reach '{part}' within {timeoutMs} ms (now {_w._engine.CurrentUrl})");
                await Task.Delay(40);
            }
            await WaitJs("document.readyState === 'complete' && !!window.__autoweaver");
        }

        public async Task<(double X, double Y)> Center()
        {
            using var doc = JsonDocument.Parse(await Js("[innerWidth, innerHeight]"));
            return (doc.RootElement[0].GetDouble() / 2, doc.RootElement[1].GetDouble() / 2);
        }
        public async Task MoveTo(double x, double y, bool pressed = false, int steps = 6)
        {
            for (var i = 1; i <= steps; i++)
            {
                var px = _x + (x - _x) * i / steps; var py = _y + (y - _y) * i / steps;
                if (pressed) await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x = px, y = py, button = "left", buttons = 1 });
                else await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x = px, y = py, button = "none", buttons = 0 });
                await Task.Delay(pressed ? 16 : 10);
            }
            _x = x; _y = y;
        }
        public async Task Click(string spec, int settleMs = 120)
        {
            var b = await WaitLocate(spec);
            if (b.Top < b.ClipTop - 1 || b.Bottom > b.ClipBottom + 1) throw new InvalidOperationException($"driver: '{spec}' is not in view (top {b.Top:0}, bottom {b.Bottom:0}, visible {b.ClipTop:0}-{b.ClipBottom:0}); scroll it into view first");
            await MoveTo(b.X, b.Y);
            await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x = b.X, y = b.Y, button = "left", buttons = 1, clickCount = 1 });
            await Task.Delay(45);
            await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x = b.X, y = b.Y, button = "left", buttons = 0, clickCount = 1 });
            await Task.Delay(settleMs);
        }
        public async Task Wheel(double x, double y, double dy)
        {
            if (Math.Abs(x - _x) > 2 || Math.Abs(y - _y) > 2) await MoveTo(x, y, steps: 3);
            await Cdp("Input.dispatchMouseEvent", new { type = "mouseWheel", x, y, deltaX = 0, deltaY = dy });
        }
        /// <summary>Scrolls with the wheel (over <paramref name="over"/>, or the middle of the page) until the element is fully visible below <paramref name="minTop"/>.</summary>
        public async Task WheelIntoView(string spec, string? over = null, double minTop = 0, int pauseMs = 45)
        {
            for (var i = 0; i < 600; i++)
            {
                var b = await WaitLocate(spec, 15000);
                var top = Math.Max(b.ClipTop, minTop);
                if (b.Top >= top - 1 && b.Bottom <= b.ClipBottom - 6) return;
                double wx = b.Vw / 2, wy = b.Vh / 2;
                if (over != null && await Locate(over) is { } o) { wx = o.X; wy = Math.Clamp(o.Y, 10, b.Vh - 10); }
                await Wheel(wx, wy, b.Top < top ? -100 : 100);
                await Task.Delay(pauseMs);
            }
            throw new InvalidOperationException($"driver: could not wheel '{spec}' into view");
        }
        public async Task Type(string text)
        {
            for (var i = 0; i < text.Length; i += 2)
            {
                await Cdp("Input.insertText", new { text = text.Substring(i, Math.Min(2, text.Length - i)) });
                await Task.Delay(25);
            }
        }
        public async Task Key(string key)
        {
            var (code, vk) = key switch { "Tab" => ("Tab", 9), "Enter" => ("Enter", 13), "ArrowDown" => ("ArrowDown", 40), "Escape" => ("Escape", 27), _ => throw new ArgumentException(key) };
            if (key == "Enter") await Cdp("Input.dispatchKeyEvent", new { type = "keyDown", key, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, text = "\r", unmodifiedText = "\r" });
            else await Cdp("Input.dispatchKeyEvent", new { type = "rawKeyDown", key, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk });
            await Cdp("Input.dispatchKeyEvent", new { type = "keyUp", key, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk });
            await Task.Delay(60);
        }
        public async Task Drag(string from, string to)
        {
            var a = await WaitLocate(from); var b = await WaitLocate(to);
            await MoveTo(a.X, a.Y);
            await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x = a.X, y = a.Y, button = "left", buttons = 1, clickCount = 1 });
            await Task.Delay(80);
            await MoveTo(b.X, b.Y - 4, pressed: true, steps: 14);
            await Task.Delay(80);
            await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x = b.X, y = b.Y - 4, button = "left", buttons = 0, clickCount = 1 });
            await Task.Delay(150);
        }
        /// <summary>
        /// HTML5 drag and drop as a person does it, through DevTools: the browser's drag is intercepted (Input.setInterceptDrags)
        /// and delivered as drag events with the page's own drag data, so dragstart, dragover and drop are trusted events.
        /// </summary>
        public async Task Html5Drag(string from, string to, double toDy = 0)
        {
            var a = await WaitLocate(from); var b = await WaitLocate(to);
            var core = _w.Browser.CoreWebView2;
            var receiver = core.GetDevToolsProtocolEventReceiver("Input.dragIntercepted");
            string? data = null;
            void OnDrag(object? s, Microsoft.Web.WebView2.Core.CoreWebView2DevToolsProtocolEventReceivedEventArgs e) => data = e.ParameterObjectAsJson;
            receiver.DevToolsProtocolEventReceived += OnDrag;
            await Cdp("Input.setInterceptDrags", new { enabled = true });
            try
            {
                await MoveTo(a.X, a.Y);
                await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x = a.X, y = a.Y, button = "left", buttons = 1, clickCount = 1 });
                await Task.Delay(80);
                var t = Stopwatch.StartNew();
                await MoveTo(a.X + 8, a.Y + 6, pressed: true, steps: 3);
                await MoveTo(b.X, b.Y + toDy, pressed: true, steps: 10);
                while (data == null && t.ElapsedMilliseconds < 3000) await Task.Delay(20);
                if (data == null) throw new InvalidOperationException("driver: the browser did not start an HTML5 drag");
                using var parsed = JsonDocument.Parse(data);
                var dragData = parsed.RootElement.GetProperty("data").Clone();
                foreach (var type in new[] { "dragEnter", "dragOver", "drop" })
                {
                    await Cdp("Input.dispatchDragEvent", new { type, x = b.X, y = b.Y + toDy, data = dragData });
                    await Task.Delay(50);
                }
                await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x = b.X, y = b.Y + toDy, button = "left", buttons = 0, clickCount = 1 });
                await Task.Delay(150);
            }
            finally
            {
                receiver.DevToolsProtocolEventReceived -= OnDrag;
                await Cdp("Input.setInterceptDrags", new { enabled = false });
            }
        }
    }

    // ==================================================================== helpers for judging
    private static string StepJson(WorkflowStep s) => JsonSerializer.Serialize(s);
    private static bool Mentions(WorkflowStep s, params string[] hints) { var j = StepJson(s); return hints.Length == 0 || hints.Any(h => j.Contains(h, StringComparison.OrdinalIgnoreCase)); }
    private static string Norm(string? text) => (text ?? "").Replace("\r", "").Trim();
    private static string Describe(IEnumerable<WorkflowStep> steps) =>
        string.Join(", ", steps.Select(s => s.Kind + (s.Kind == "navigate" ? "(" + (Uri.TryCreate(s.Url, UriKind.Absolute, out var u) ? u.AbsolutePath : s.Url) + ")" : "[" + Short(s.Selector) + "]") + (s.Value.Length > 0 && s.Kind != "navigate" && !s.Sensitive ? "=" + Short(s.Value.Replace("\n", "⏎")) : "")));
    private static string Short(string s) => s.Length <= 44 ? s : s[..44] + "…";

    /// <summary>Ordered (subsequence) match: a missing expectation does not stop the later ones from being found.</summary>
    private static List<(FidelityExpect Expect, int Index)> MatchExpected(IReadOnlyList<WorkflowStep> steps, IEnumerable<FidelityExpect> expected)
    {
        var found = new List<(FidelityExpect, int)>(); var cursor = 0;
        foreach (var e in expected)
        {
            var at = -1;
            for (var i = cursor; i < steps.Count; i++)
                if (e.Kinds.Any(k => k.StartsWith('*') ? steps[i].Kind.Contains(k.Trim('*'), StringComparison.OrdinalIgnoreCase) : k == steps[i].Kind) && Mentions(steps[i], e.Hints) && (e.Value == null || e.Value(steps[i]))) { at = i; break; }
            found.Add((e, at));
            if (at >= 0) cursor = at + 1;
        }
        return found;
    }

    private static List<FidelityVerdict> InspectExpected(IReadOnlyList<WorkflowStep> steps, FidelityScenario sc, bool essentialOnly, string label)
    {
        var verdicts = new List<FidelityVerdict>();
        var matched = MatchExpected(steps, sc.Expected.Where(e => !essentialOnly || e.Essential));
        foreach (var group in matched.GroupBy(m => m.Expect.Needs))
        {
            var missing = group.Where(m => m.Index < 0).Select(m => m.Expect.Name).ToList();
            verdicts.Add(new($"{label}{(group.Key != null ? " (" + string.Join(", ", group.Select(g => g.Expect.Name)) + ")" : "")}", group.Key, missing.Count == 0,
                (missing.Count == 0 ? "all found in order" : "missing or out of order: " + string.Join("; ", missing)) + $" · steps: {Describe(steps)}"));
        }
        return verdicts;
    }

    /// <summary>Movements in one axis of the sampled positions: runs of changes in one direction less than 300 ms apart.</summary>
    private static (bool Ok, string Detail) JudgeSmooth(List<RecorderFidelitySite.ScrollSample> samples, bool nested, double minTravel)
    {
        var load = samples.GroupBy(s => s.Load).OrderByDescending(g => g.Count()).FirstOrDefault();
        if (load == null) return (false, "no scroll samples reached the server");
        var seq = load.OrderBy(s => s.PageMs).Select(s => (T: s.PageMs, V: nested ? s.NestedY : s.Y)).ToList();
        var moves = new List<(double From, double To, int Steps, double MaxJump, double Ms)>();
        double prevV = seq[0].V; (double From, double To, int Steps, double MaxJump, double Start, double End, int Dir)? cur = null;
        foreach (var (t, v) in seq.Skip(1))
        {
            if (Math.Abs(v - prevV) < 0.5) continue;
            var dir = Math.Sign(v - prevV); var jump = Math.Abs(v - prevV);
            if (cur is { } c && c.Dir == dir && t - c.End < 300) cur = (c.From, v, c.Steps + 1, Math.Max(c.MaxJump, jump), c.Start, t, dir);
            else { if (cur is { } done) moves.Add((done.From, done.To, done.Steps, done.MaxJump, done.End - done.Start)); cur = (prevV, v, 1, jump, t, t, dir); }
            prevV = v;
        }
        if (cur is { } last) moves.Add((last.From, last.To, last.Steps, last.MaxJump, last.End - last.Start));
        var big = moves.Where(m => Math.Abs(m.To - m.From) >= minTravel).ToList();
        string Fmt((double From, double To, int Steps, double MaxJump, double Ms) m) => $"{m.From:0}→{m.To:0} in {m.Steps} step(s), max jump {m.MaxJump:0} px, over {m.Ms:0} ms";
        var axis = nested ? "nested container" : "page";
        if (big.Count == 0) return (false, $"{axis}: no movement of {minTravel:0} px or more was observed ({seq.Count} samples; moves: {string.Join("; ", moves.Take(4).Select(Fmt))})");
        // Smooth: every long movement passes through intermediate positions (no frame jumps more than 300 px) over at least 150 ms.
        var bad = big.Where(m => m.Steps < 6 || m.MaxJump > 300 || m.Ms < 150).ToList();
        return (bad.Count == 0, $"{axis}: {big.Count} long movement(s): {string.Join("; ", big.Take(3).Select(Fmt))} ({seq.Count} samples)");
    }

    // ==================================================================== the check
    internal static async Task CheckRecorderFidelityAsync(string file)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version ?? new Version(0, 0);
        var baseline = Environment.GetEnvironmentVariable("AW_QA_BASELINE") is { Length: > 0 } qaBaseline ? qaBaseline == "1" : version < new Version(0, 20, 0);
        var report = new FidelityReport(file, baseline);
        report.Info($"AutoWeaver {version.ToString(3)} · {(baseline ? "BASELINE build: criteria that need other agents' work report EXPECTED-FAIL" : "merged build: every criterion must pass")} · loopback site behind a loopback test proxy, isolated data, browser input only (never the real mouse or keyboard).");
        if (!TestIsolation.Active || !Path.GetFullPath(AppPaths.DataRoot).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
        { report.Add("setup", "-", 1, new("isolated test data folder", null, false, "not an isolated test data folder: refused")); report.Finish(); return; }
        var reps = int.TryParse(Environment.GetEnvironmentVariable("AW_QA_REPS"), out var qaReps) ? Math.Clamp(qaReps, 1, 10) : 3;
        var filter = Environment.GetEnvironmentVariable("AW_CHECK_FILTER") is { Length: > 0 } qaFilter ? qaFilter.Split('|', StringSplitOptions.RemoveEmptyEntries) : null;
        bool Wanted(string key) => filter == null || filter.Any(x => key.Contains(x, StringComparison.OrdinalIgnoreCase));
        UiDialog.SuppressForChecks = true; WhatsAppAlerts.Suppressed = true;

        await using var site = new RecorderFidelitySite();
        var host = $"http://{NetworkProfileChecks.TargetName}:{site.Port}/";
        Environment.SetEnvironmentVariable("AW_TEST_IPCHECK_URL", host + "ip");
        using var proxy = new NetworkProfileChecks.TestProxy("socks5", "qa-user", "qa-pass", site.Port);
        var upstream = new UpstreamProxy("socks5", "127.0.0.1", proxy.Port, "qa-user", "qa-pass");
        // The Studio's Run path uses the workflow's connection: a loopback proxy profile is the default in the isolated data folder.
        var networkStore = new NetworkProfileStore();
        var profile = new NetworkProfile { Name = "QA loopback proxy", Type = "socks5", Host = "127.0.0.1", Port = proxy.Port, Username = "qa-user" };
        networkStore.SetPassword(profile, "qa-pass");
        networkStore.Save(new NetworkSettings { Profiles = { profile }, DefaultProfileId = profile.Id });
        var root = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "recorder-fidelity");
        using var gateway = new BrowserProxyGateway();
        gateway.Start(); gateway.UseUpstream(upstream);
        var backgroundRuns = 0;

        var w = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        var d = new FidelityDriver(w);
        try
        {
            w.Show();
            if (!await Until(() => w._ready, 60)) throw new InvalidOperationException("The Studio did not become ready within 60 s.");
            w._browserSettings.MouseMode = MouseModes.BrowserOnly;   // never the real mouse

            async Task Open(string url)
            {
                w._engine.Proxy.UseUpstream(upstream); w._engine.ReleaseWorkflowTraffic();
                w.AddressBox.Text = url; await w.NavigateFromAddress();
                await d.WaitUrl(new Uri(url).AbsolutePath, 20000);
            }
            async Task<(bool Ok, string Error, long Ms)> StudioRun(string phase)
            {
                site.Phase = phase;
                w._lastRunSucceeded = false;
                var progress = 0; void P(RunProgress _) => progress++;
                var log = new List<string>(); void L(string s) => log.Add(s);
                var dialogs = UiDialog.SuppressedForChecks.Count;
                w._engine.Progress += P; w._engine.Log += L;
                var t = Stopwatch.StartNew();
                try { await w.RunAsync(w._workflow.Steps.ToList()); }
                finally { w._engine.Progress -= P; w._engine.Log -= L; }
                var ms = t.ElapsedMilliseconds;
                string error;
                lock (UiDialog.SuppressedForChecks) error = string.Join(" | ", UiDialog.SuppressedForChecks.Skip(dialogs));
                if (error.Length == 0 && !w._lastRunSucceeded) error = log.LastOrDefault(l => l.Contains("fail", StringComparison.OrdinalIgnoreCase) || l.Contains("could not", StringComparison.OrdinalIgnoreCase)) ?? (progress == 0 ? "the run did not start" : "");
                return (w._lastRunSucceeded && progress > 0, Redact(error), ms);
            }
            async Task<(bool Ok, string Error, long Ms)> BackgroundRun(Workflow flow, string phase)
            {
                site.Phase = phase;
                var copy = JsonSerializer.Deserialize<Workflow>(JsonSerializer.Serialize(flow, Json), Json)!;
                copy.ExecutionMode = "background";
                var n = "run" + (++backgroundRuns);
                var t = Stopwatch.StartNew();
                try
                {
                    await new PlaywrightWorkflowRunner().RunAsync(copy, new ReplayOptions { UseWindowsCursor = false }, new BackgroundBrowserOptions
                    { ProfileDirectory = Path.Combine(root, "profiles", n), ArtifactsDirectory = Path.Combine(root, "runs", n), ProxyServer = gateway.ProxyUri, Headless = true }, CancellationToken.None);
                    return (true, "", t.ElapsedMilliseconds);
                }
                catch (Exception ex) { return (false, Redact(ex.Message), t.ElapsedMilliseconds); }
            }
            async Task Settle() { await Task.Delay(400); }   // late telemetry beacons (scroll samples) reach the server

            // ------------------------------------------------------------ calibration of the scroll sampler (the measuring instrument)
            {
                site.Phase = "calibrate:studio";
                await Open(host + "calibrate");
                await Until(() => site.Samples("calibrate:studio", "/calibrate").Count >= 25, 6);
                var (ok, detail) = JudgeSmooth(site.Samples("calibrate:studio", "/calibrate"), false, 1000);
                report.Add("calibration", "Studio", 1, new("The page sampler sees every intermediate position of a known 30-step scroll", null, ok, detail));
                var cal = new Workflow { Name = "Calibrate", StartUrl = host + "calibrate", Steps = new() { new WorkflowStep { Kind = "navigate", Label = "Open", Url = host + "calibrate", DelayMs = 0, TimeoutMs = 30000 }, new WorkflowStep { Kind = "wait", Label = "Wait", DelayMs = 2500 } } };
                var bg = await BackgroundRun(cal, "calibrate:background");
                var (okB, detailB) = JudgeSmooth(site.Samples("calibrate:background", "/calibrate"), false, 1000);
                report.Add("calibration", "Background", 1, new("The page sampler sees every intermediate position of a known 30-step scroll", null, okB && bg.Ok, (bg.Ok ? "" : "run failed: " + bg.Error + "; ") + detailB));
            }

            // ------------------------------------------------------------ the scenarios
            foreach (var sc in Scenarios(host, site).Where(s => Wanted(s.Key)))
            {
                var plainMs = new List<long>(); var recordMs = new List<long>(); var studioMs = new List<long>(); var backgroundMs = new List<long>();
                var latPlain = new List<double>(); var latRecord = new List<double>(); var stepCounts = new List<string>();
                for (var rep = 1; rep <= reps; rep++)
                {
                    var tag = $"{sc.Key}#{rep}";
                    void Add(string engine, FidelityVerdict v) => report.Add(sc.Title, engine, rep, v);
                    try
                    {
                        site.ReplayConditions = false; site.RemoveFormSubmit = false; site.AsyncSaveFails = false; site.ProductVariant = ""; site.ProductOrderSeed = rep; site.ClearNotes();
                        // Overhead baseline: the same interactions without recording.
                        site.Phase = "plain:" + tag;
                        await Open(host + sc.Start);
                        var tp = Stopwatch.StartNew(); await sc.Drive(d); plainMs.Add(tp.ElapsedMilliseconds);
                        await Settle();
                        latPlain.AddRange(site.Latencies("plain:" + tag).Select(l => l.Ms));

                        // (1) record through the Record button path.
                        site.Phase = "record:" + tag; site.ClearNotes();
                        await Open(host + sc.Start);
                        w.Record_Click(w, new RoutedEventArgs());
                        if (!await Until(() => w._engine.IsRecording, 15)) throw new InvalidOperationException("Recording did not start.");
                        var tr = Stopwatch.StartNew(); await sc.Drive(d); recordMs.Add(tr.ElapsedMilliseconds);
                        w.Record_Click(w, new RoutedEventArgs());
                        if (!await Until(() => !w._engine.IsRecording, 15)) throw new InvalidOperationException("Recording did not stop.");
                        await Settle();
                        latRecord.AddRange(site.Latencies("record:" + tag).Select(l => l.Ms));
                        var recorded = w._workflow.Steps.ToList();

                        // (2) inspect what was captured.
                        foreach (var v in InspectExpected(recorded, sc, false, "Recording captured every action, once, in order")) Add("Recording", v);
                        if (sc.Inspect != null) foreach (var v in sc.Inspect(recorded)) Add("Recording", v);

                        // (3) Clean Up Steps (the dialog's default: the High suggestions; "all" where the scenario says so).
                        IReadOnlyList<CleanupSuggestion>? offered = null;
                        w.CleanupChooserForChecks = s => { offered = s; return sc.CleanupAll ? s.ToList() : s.Where(x => x.Confidence == CleanupConfidence.High).ToList(); };
                        await w.CleanUpStepsAsync();
                        w.CleanupChooserForChecks = null;
                        var cleaned = w._workflow.Steps.ToList();
                        foreach (var v in InspectExpected(cleaned, sc, true, "Clean Up Steps kept every action that matters"))
                            Add("Clean Up Steps", v with { Detail = $"{(sc.CleanupAll ? "all" : "High")} suggestions applied, {recorded.Count - cleaned.Count} removed ({string.Join(", ", offered?.Select(o => o.Rule + "/" + o.Confidence) ?? [])}); " + v.Detail });
                        stepCounts.Add($"{recorded.Count}→{cleaned.Count}");

                        // (4) edit, through the editor's model or command.
                        var note = sc.Edit?.Invoke(w) ?? "no edit";
                        if (rep == 1) report.Info($"{sc.Title}: edit · {note}");

                        // (5)+(6) replay under replay conditions (slower API, later rendering, another order) and judge from the server.
                        site.ReplayConditions = true;
                        var studio = await StudioRun("studio:" + tag); studioMs.Add(studio.Ms);
                        await Settle();
                        Add("Studio", new("The run is reported as succeeded", sc.RunNeeds, studio.Ok, studio.Ok ? $"{studio.Ms} ms" : "failed: " + Cut(studio.Error)));
                        foreach (var v in sc.Judge("studio:" + tag)) Add("Studio", v);
                        if (sc.SampledPath != null)
                        {
                            var (ok, detail) = JudgeSmooth(site.Samples("studio:" + tag, sc.SampledPath), false, 600);
                            Add("Studio", new("Page scrolling moves through intermediate positions (no jump from A to B)", sc.SmoothNeeds, ok, detail));
                            if (sc.Key == "long")
                            {
                                var (okN, detailN) = JudgeSmooth(site.Samples("studio:" + tag, sc.SampledPath), true, 400);
                                Add("Studio", new("Nested-container scrolling moves through intermediate positions", sc.SmoothNeeds, okN, detailN));
                            }
                        }
                        if (sc.Background)
                        {
                            var bg = await BackgroundRun(w._workflow, "background:" + tag); backgroundMs.Add(bg.Ms);
                            await Settle();
                            Add("Background", new("The run is reported as succeeded", sc.RunNeeds, bg.Ok, bg.Ok ? $"{bg.Ms} ms" : "failed: " + Cut(bg.Error)));
                            foreach (var v in sc.Judge("background:" + tag)) Add("Background", v);
                            if (sc.SampledPath != null)
                            {
                                var (ok, detail) = JudgeSmooth(site.Samples("background:" + tag, sc.SampledPath), false, 600);
                                Add("Background", new("Page scrolling moves through intermediate positions (no jump from A to B)", sc.SmoothNeeds, ok, detail));
                                if (sc.Key == "long")
                                {
                                    var (okN, detailN) = JudgeSmooth(site.Samples("background:" + tag, sc.SampledPath), true, 400);
                                    Add("Background", new("Nested-container scrolling moves through intermediate positions", sc.SmoothNeeds, okN, detailN));
                                }
                            }
                        }

                        // Intentional failure cases: they must be reported as failures, with no false side effect.
                        foreach (var failure in sc.Failures)
                        {
                            site.ReplayConditions = true; site.RemoveFormSubmit = false; site.AsyncSaveFails = false; site.ProductVariant = ""; site.ClearNotes();
                            failure.Arrange(site);
                            var fs = await StudioRun("fail-studio:" + tag);
                            Add("Studio", new($"Failure case · {failure.Name}: reported as a FAILURE, not success", failure.Needs, !fs.Ok, fs.Ok ? "the run reported success" : "failed as it should: " + Cut(fs.Error)));
                            foreach (var v in failure.Judge("fail-studio:" + tag)) Add("Studio", v with { Name = $"Failure case · {failure.Name}: {v.Name}" });
                            if (sc.Background)
                            {
                                var fb = await BackgroundRun(w._workflow, "fail-background:" + tag);
                                Add("Background", new($"Failure case · {failure.Name}: reported as a FAILURE, not success", failure.Needs, !fb.Ok, fb.Ok ? "the run reported success" : "failed as it should: " + Cut(fb.Error)));
                                foreach (var v in failure.Judge("fail-background:" + tag)) Add("Background", v with { Name = $"Failure case · {failure.Name}: {v.Name}" });
                            }
                            site.RemoveFormSubmit = false; site.AsyncSaveFails = false; site.ProductVariant = "";
                        }
                    }
                    catch (Exception ex)
                    {
                        Add("Harness", new("The scenario ran to the end", null, false, ex.GetType().Name + ": " + Cut(Redact(ex.Message))));
                        try { if (w._engine.IsRecording) { w.Record_Click(w, new RoutedEventArgs()); await Until(() => !w._engine.IsRecording, 10); } } catch (Exception) { }
                        try { if (w._running) { w._runCancellation?.Cancel(); w._engine.Stop(); await Until(() => !w._running, 20); } } catch (Exception) { }
                    }
                }
                static string Med(List<long> v) => v.Count == 0 ? "-" : v.OrderBy(x => x).ElementAt(v.Count / 2) + " ms";
                static string Mean(List<double> v) => v.Count == 0 ? "-" : v.Average().ToString("0.00") + " ms";
                report.Metric($"{sc.Title} · interactions without recording {Med(plainMs)}, while recording {Med(recordMs)} (median of {plainMs.Count}); input-to-handler latency without/with recording {Mean(latPlain)} / {Mean(latRecord)} ({latPlain.Count}/{latRecord.Count} events) · steps recorded→after clean-up {string.Join(", ", stepCounts)} · replay Studio {Med(studioMs)}, Background {Med(backgroundMs)}");
            }

            // ------------------------------------------------------------ live step deletion during a Studio run
            if (Wanted("live"))
                for (var rep = 1; rep <= reps; rep++)
                    await LiveEditAsync(w, d, site, host, report, rep, Open, StudioRun);
        }
        catch (Exception ex) { report.Add("setup", "Studio", 1, new("The Studio part could run", null, false, ex.GetType().Name + ": " + Cut(Redact(ex.Message)))); }
        finally { w.CleanupChooserForChecks = null; w.Close(); }
        report.Finish();
    }

    // ==================================================================== live step deletion (Agent 4)
    private static async Task LiveEditAsync(MainWindow w, FidelityDriver d, RecorderFidelitySite site, string host, FidelityReport report, int rep,
        Func<string, Task> open, Func<string, Task<(bool Ok, string Error, long Ms)>> studio)
    {
        const string title = "12 Live step deletion during a Studio run";
        void Add(FidelityVerdict v) => report.Add(title, "Studio", rep, v);
        try
        {
            site.ReplayConditions = false; site.Phase = $"record:live#{rep}";
            await open(host + "counter");
            w.Record_Click(w, new RoutedEventArgs());
            if (!await Until(() => w._engine.IsRecording, 15)) throw new InvalidOperationException("Recording did not start.");
            for (var i = 1; i <= 8; i++) { await d.Click($"button[data-qa=b-{i}]", 80); await d.WaitJs($"document.getElementById('status').textContent === 'Hit {i}'"); await Task.Delay(620); }
            w.Record_Click(w, new RoutedEventArgs());
            await Until(() => !w._engine.IsRecording, 15);
            WorkflowStep? StepFor(int i) => w._workflow.Steps.FirstOrDefault(s => s.Kind == "click" && Mentions(s, $"b-{i}"));
            var clicks = Enumerable.Range(1, 8).Select(StepFor).ToList();
            var original = w._workflow.Steps.ToList();
            if (clicks.Any(c => c == null)) { Add(new("Recording: one click step per button", null, false, "steps: " + Describe(w._workflow.Steps))); return; }
            Dictionary<int, int> Hits(string phase) => Enumerable.Range(1, 8).ToDictionary(i => i, i => site.Events(phase, "hit").Count(e => e.Data.GetValueOrDefault("b") == i.ToString()));
            List<int> Order(string phase) => site.Events(phase, "hit").Select(e => int.TryParse(e.Data.GetValueOrDefault("b"), out var b) ? b : 0).ToList();
            string Show(Dictionary<int, int> h) => string.Join(" ", h.Select(kv => $"S{kv.Key}×{kv.Value}"));

            // A. Delete while the run is RUNNING (not paused): Step 2 (completed) and Steps 6, 7 (pending), through the editor's Delete command.
            {
                var phase = $"studio:live#{rep}";
                site.ReplayConditions = true;
                var run = studio(phase);
                var reached = await Until(() => site.Events(phase, "hit").Any(e => e.Data.GetValueOrDefault("b") == "3"), 40);
                var running = w._running && w._engine.IsRunning && !w._engine.IsPaused;
                var active = w._workflow.Steps.FirstOrDefault(s => s.Status == "Running");
                var doomed = new[] { clicks[1]!, clicks[5]!, clicks[6]! };
                w.StepsList.SelectedItems.Clear();
                foreach (var s in doomed) w.StepsList.SelectedItems.Add(s);
                w.DeleteStep_Click(w, new RoutedEventArgs());
                var goneAtOnce = doomed.All(s => !w._workflow.Steps.Contains(s));
                var hitsAtDelete = Hits(phase);
                var result = await run;
                await Task.Delay(300);
                var hits = Hits(phase); var order = Order(phase);
                Add(new("Precondition: the deletion was made while the run was running (not paused), after Step 3 executed", null, reached && running,
                    $"Step 3 reached {reached}; running {running}; active step '{active?.Label}'; hits at deletion {Show(hitsAtDelete)}"));
                Add(new("The editor accepted the deletion during the run (the steps left the list at once)", "Agent 4", goneAtOnce, $"steps now: {Describe(w._workflow.Steps)}"));
                Add(new("Deleted pending steps (Step 6, Step 7) never executed", "Agent 4", hits[6] == 0 && hits[7] == 0, Show(hits)));
                Add(new("The deleted completed step (Step 2) ran once, before its deletion, and was not repeated", "Agent 4", hits[2] == 1, Show(hits)));
                Add(new("Every step that was not deleted ran exactly once, in order", "Agent 4", new[] { 1, 3, 4, 5, 8 }.All(i => hits[i] == 1) && order.Where(i => i is 1 or 3 or 4 or 5 or 8).SequenceEqual([1, 3, 4, 5, 8]), $"{Show(hits)}; server order {string.Join(",", order)}"));
                Add(new("The run completed successfully after the live edit", "Agent 4", result.Ok, result.Ok ? $"{result.Ms} ms" : Cut(result.Error)));
            }

            // B. Control (works before 0.20.0): pause at a step boundary, delete a pending step, resume.
            {
                // The recorded steps are put back for the control.
                var phase = $"studio:live-paused#{rep}";
                w._workflow.Steps.Clear(); foreach (var s in original) w._workflow.Steps.Add(s);
                var run = studio(phase);
                var reached = await Until(() => site.Events(phase, "hit").Any(e => e.Data.GetValueOrDefault("b") == "3"), 40);
                w.Pause_Click(w, new RoutedEventArgs());
                var paused = await Until(() => w._engine.IsPaused, 20);   // 0.20.6: Pause stops at the next safe point (the same command as Control)
                w.StepsList.SelectedItems.Clear(); w.StepsList.SelectedItems.Add(clicks[5]!);
                w.DeleteStep_Click(w, new RoutedEventArgs());
                var gone = !w._workflow.Steps.Contains(clicks[5]!);
                w.Pause_Click(w, new RoutedEventArgs());
                var result = await run;
                await Task.Delay(300);
                var hits = Hits(phase);
                Add(new("Control: paused at a step boundary, the deleted pending step (Step 6) never executed; the others ran once", null,
                    reached && paused && gone && hits[6] == 0 && new[] { 1, 2, 3, 4, 5, 7, 8 }.All(i => hits[i] == 1) && result.Ok,
                    $"paused {paused}; removed {gone}; {Show(hits)}; run {(result.Ok ? "succeeded" : "failed: " + Cut(result.Error))}"));
            }
        }
        catch (Exception ex)
        {
            Add(new("The scenario ran to the end", null, false, ex.GetType().Name + ": " + Cut(Redact(ex.Message))));
            try { if (w._engine.IsRecording) { w.Record_Click(w, new RoutedEventArgs()); await Until(() => !w._engine.IsRecording, 10); } } catch (Exception) { }
            try { if (w._engine.IsPaused) w._engine.Resume(); if (w._running) { w._runCancellation?.Cancel(); w._engine.Stop(); await Until(() => !w._running, 20); } } catch (Exception) { }
        }
    }

    // ==================================================================== scenario definitions
    private static List<FidelityScenario> Scenarios(string host, RecorderFidelitySite site)
    {
        static FidelityVerdict V(string name, bool pass, string detail, string? needs = null) => new(name, needs, pass, detail);
        string F(RecorderFidelitySite.SiteEvent e, string k) => e.Data.GetValueOrDefault(k, "");
        WorkflowStep? Find(MainWindow w, string kind, params string[] hints) => w._workflow.Steps.FirstOrDefault(s => s.Kind == kind && Mentions(s, hints));
        string SetValue(MainWindow w, string kind, string hint, Func<string, string> change)
        {
            var step = Find(w, kind, hint);
            if (step == null) return $"no {kind} step for '{hint}' to edit (not applied)";
            var before = step.Value; step.Value = change(before); step.Refresh();
            return $"{kind} '{hint}' value changed";
        }
        // A document load of a path during a phase, after a given server time.
        long DocAt(string phase, string path) => site.Events(phase, "doc").Where(e => F(e, "path") == path).Select(e => e.Ms).DefaultIfEmpty(-1).First();

        var list = new List<FidelityScenario>();

        // ---------------------------------------------------------------- 1. traditional form
        list.Add(new FidelityScenario
        {
            Key = "form", Title = "01 Traditional form (text, select, checkbox, radio, submit with redirect)", Start = "form",
            Drive = async d =>
            {
                await d.Click("input[data-qa=fullname]"); await d.Type("QA Person One");
                await d.Click("input[data-qa=email]"); await d.Type("qa.one@example.test");
                await d.Key("Tab");                                         // focus moves to Country
                for (var i = 0; i < 3; i++) await d.Key("ArrowDown");       // Austria, Belgium, Canada
                await d.Click("label[data-qa=newsletter-label]");
                await d.Click("label[data-qa=plan-pro-label]");
                await d.Click("button[data-qa=submit]");
                await d.WaitUrl("/form/thanks");
            },
            Expected =
            {
                new("fill Full name", ["fill"], ["fullname"], s => s.Value == "QA Person One"),
                new("fill Email", ["fill"], ["email"], s => s.Value == "qa.one@example.test"),
                new("select Country = Canada", ["select"], ["country"], s => s.Value == "ca"),
                new("check newsletter", ["check"], ["newsletter"]),
                new("choose plan Pro", ["check"], ["plan-pro"]),
                new("click Create account", ["click"], ["submit", "Create account"]),
                new("page change to the confirmation", ["navigate"], ["/form/thanks"], s => s.Value == "checkpoint"),
            },
            Inspect = steps => new()
            {
                V("No duplicate or split steps: one fill per field, one submit click", steps.Count(s => s.Kind == "fill" && Mentions(s, "fullname")) == 1 && steps.Count(s => s.Kind == "fill" && Mentions(s, "email")) == 1
                    && steps.Count(s => s.Kind == "click" && Mentions(s, "submit")) == 1, Describe(steps)),
            },
            Edit = w =>
            {
                var note = SetValue(w, "fill", "email", _ => "qa.edited@example.test");
                // Remove the intermediate country choices by hand (select them in the list, then Delete).
                var extra = w._workflow.Steps.Where(s => s.Kind == "select" && Mentions(s, "country") && s.Value != "ca").ToList();
                w.StepsList.SelectedItems.Clear(); foreach (var s in extra) w.StepsList.SelectedItems.Add(s);
                if (extra.Count > 0) w.DeleteStep_Click(w, new RoutedEventArgs());
                return note + $"; deleted {extra.Count - extra.Count(w._workflow.Steps.Contains)} intermediate Country step(s) with the Delete command";
            },
            Judge = phase =>
            {
                var subs = site.Events(phase, "form.submit");
                var s = subs.LastOrDefault();
                var values = s == null ? "none" : $"fullname {(F(s, "fullname") == "QA Person One" ? "ok" : "WRONG")}, email {(F(s, "email") == "qa.edited@example.test" ? "edited ok" : "WRONG '" + F(s, "email") + "'")}, country '{F(s, "country")}', newsletter '{F(s, "newsletter")}', plan '{F(s, "plan")}'";
                return new()
                {
                    V("The server received exactly one submission", subs.Count == 1, $"{subs.Count} submission(s)"),
                    V("Submitted values match the recording and the edit (name, edited email, Canada, newsletter, Pro)", s != null && F(s, "fullname") == "QA Person One" && F(s, "email") == "qa.edited@example.test"
                        && F(s, "country") == "ca" && F(s, "newsletter") == "yes" && F(s, "plan") == "pro", values),
                    V("The redirect target (confirmation page) was loaded after the submission", s != null && DocAt(phase, "/form/thanks") >= s.Ms, $"confirmation loaded at {DocAt(phase, "/form/thanks")} ms, submit at {s?.Ms ?? -1} ms"),
                };
            },
            Failures =
            {
                new("the submit button was removed from the page before replay", null, s => s.RemoveFormSubmit = true,
                    phase => new() { V("Nothing was submitted", site.Events(phase, "form.submit").Count == 0, $"{site.Events(phase, "form.submit").Count} submission(s)") }),
            },
        });

        // ---------------------------------------------------------------- 2. SPA with client routing and re-rendered nodes
        list.Add(new FidelityScenario
        {
            Key = "spa", Title = "02 React-style SPA (pushState routing, re-rendered nodes)", Start = "spa/home",
            Drive = async d =>
            {
                await d.Click("a[data-qa=nav-profile]");
                await d.WaitUrl("/spa/profile");
                await d.WaitLocate("input[data-qa=display-name]");
                await d.Click("input[data-qa=display-name]"); await d.Type("QA Display");
                await d.Click("textarea[data-qa=bio]"); await d.Type("Line one");
                await d.Click("button[data-qa=save-profile]", 40);           // straight after typing: the fill must be flushed first
                await d.WaitJs("document.getElementById('status').textContent === 'Profile saved'");
            },
            Expected =
            {
                new("click Profile", ["click"], ["nav-profile"]),
                new("client-side page change to /spa/profile", ["navigate"], ["/spa/profile"], s => s.Value == "checkpoint"),
                new("fill Display name", ["fill"], ["display-name"], s => s.Value == "QA Display"),
                new("fill Bio", ["fill"], ["bio"], s => s.Value == "Line one"),
                new("click Save profile", ["click"], ["save-profile"]),
            },
            Edit = w => SetValue(w, "fill", "display-name", _ => "QA Display Edited"),
            Judge = phase =>
            {
                var saves = site.Events(phase, "spa.save"); var s = saves.LastOrDefault();
                var docs = site.Events(phase, "doc").Count(e => F(e, "path").StartsWith("/spa", StringComparison.Ordinal));
                return new()
                {
                    V("Exactly one profile save, with the edited name, the bio and the client route it was made on", saves.Count == 1 && s != null && F(s, "displayName") == "QA Display Edited" && F(s, "bio") == "Line one" && F(s, "route") == "/spa/profile",
                        s == null ? "no save" : $"{saves.Count} save(s); name {(F(s, "displayName") == "QA Display Edited" ? "edited ok" : "'" + F(s, "displayName") + "'")}, bio '{F(s, "bio")}', route '{F(s, "route")}'"),
                    V("Client routing was replayed in the page (one document load, no full reload of /spa/profile)", docs == 1, $"{docs} document load(s) of /spa"),
                };
            },
        });

        // ---------------------------------------------------------------- 3. dynamically rendered components
        list.Add(new FidelityScenario
        {
            Key = "dynamic", Title = "03 Dynamically rendered list (late render, another order on replay)", Start = "dynamic",
            Drive = async d =>
            {
                const string add = "js:[...document.querySelectorAll('article')].find(a => a.querySelector('h3').textContent === 'Blue Mug').querySelector('button')";
                await d.WaitLocate(add);
                await d.Click(add);
                await d.WaitJs("document.getElementById('basket').textContent === 'Basket: 1'");
                await d.Click("button[data-qa=checkout]");
                await d.WaitJs("document.getElementById('basket').textContent.includes('Order placed')");
            },
            Expected =
            {
                new("click Add to basket", ["click"], ["Add to basket", "add"]),
                new("click Checkout", ["click"], ["checkout"]),
            },
            Inspect = steps =>
            {
                var add = steps.FirstOrDefault(s => s.Kind == "click" && Mentions(s, "Add to basket", ".add"));
                return new() { V("The Add to basket click records which product it was for (Blue Mug), not only its position", add != null && Mentions(add, "Blue Mug"),
                    add == null ? "no Add to basket click" : "selector " + Short(add.Selector) + "; candidates " + string.Join(" | ", add.Candidates.Select(Short)), "Agent 1") };
            },
            Judge = phase =>
            {
                var adds = site.Events(phase, "basket.add").Select(e => F(e, "sku")).ToList();
                return new()
                {
                    V("The product added is Blue Mug (the list order changed since recording)", adds.SequenceEqual(["blue-mug"]), $"added [{string.Join(", ", adds)}]", "Agent 1"),
                    V("Checkout was placed exactly once", site.Events(phase, "checkout").Count == 1, $"{site.Events(phase, "checkout").Count} checkout(s)"),
                };
            },
            // 0.20.4 element identity: never the wrong or an ambiguous element. Both must stop as a website change.
            Failures =
            {
                new("Blue Mug is no longer listed (other products still are)", null, s => s.ProductVariant = "removed",
                    phase => new() { V("No other product was added in its place", site.Events(phase, "basket.add").Count == 0, $"added [{string.Join(", ", site.Events(phase, "basket.add").Select(e => F(e, "sku")))}]") }),
                new("two identical Blue Mug cards are listed (ambiguous)", null, s => s.ProductVariant = "twice",
                    phase => new() { V("Neither card was guessed: nothing was added", site.Events(phase, "basket.add").Count == 0, $"added [{string.Join(", ", site.Events(phase, "basket.add").Select(e => F(e, "sku")))}]") }),
            },
        });

        // ---------------------------------------------------------------- 4. open shadow DOM
        list.Add(new FidelityScenario
        {
            Key = "shadow", Title = "04 Open shadow DOM (two levels)", Start = "shadow",
            Drive = async d =>
            {
                await d.Click("qa-profile-card >>> input[data-qa=nickname]"); await d.Type("QA Nick");
                await d.Click("qa-profile-card >>> qa-inner >>> button[data-qa=shadow-save]");
                await d.WaitJs("document.getElementById('status').textContent === 'Nickname saved'");
            },
            Expected =
            {
                new("fill Nickname (inside the shadow root)", ["fill"], ["nickname"], s => s.Value == "QA Nick"),
                new("click Save nickname (nested shadow root)", ["click"], ["shadow-save", "Save nickname"]),
            },
            Edit = w => SetValue(w, "fill", "nickname", _ => "QA Nick Edited"),
            Judge = phase =>
            {
                var saves = site.Events(phase, "shadow.save");
                return new() { V("Exactly one save with the edited nickname", saves.Count == 1 && F(saves[0], "nickname") == "QA Nick Edited", $"{saves.Count} save(s): [{string.Join(", ", saves.Select(e => F(e, "nickname")))}]") };
            },
        });

        // ---------------------------------------------------------------- 5. same-origin iframe
        list.Add(new FidelityScenario
        {
            Key = "frame", Title = "05 Same-origin iframe (then back to the top page)", Start = "frame",
            Drive = async d =>
            {
                await d.WaitLocate("iframe#qa-frame | input[data-qa=coupon]");
                await d.WaitJs("!!document.querySelector('#qa-frame').contentWindow.__autoweaver");
                await d.Click("iframe#qa-frame | input[data-qa=coupon]"); await d.Type("SAVE10");
                await d.Click("iframe#qa-frame | button[data-qa=apply]");
                await d.WaitJs("document.querySelector('#qa-frame').contentDocument.getElementById('msg').textContent === 'Coupon applied'");
                await d.Click("button[data-qa=pay]");
                await d.WaitJs("document.getElementById('status').textContent === 'Paid'");
            },
            Expected =
            {
                new("fill Coupon code (in the frame)", ["fill"], ["coupon"], s => s.Value == "SAVE10"),
                new("click Apply (in the frame)", ["click"], ["apply"]),
                new("click Pay now (top page)", ["click"], ["pay"]),
            },
            Inspect = steps =>
            {
                var fill = steps.FirstOrDefault(s => s.Kind == "fill" && Mentions(s, "coupon")); var pay = steps.FirstOrDefault(s => s.Kind == "click" && Mentions(s, "pay") && !Mentions(s, "apply"));
                return new() { V("Frame steps remember their frame; the top-page step does not", fill?.Context.Frames.Count > 0 && pay != null && pay.Context.Frames.Count == 0,
                    $"coupon frames [{string.Join(" > ", fill?.Context.Frames ?? [])}], pay frames [{string.Join(" > ", pay?.Context.Frames ?? [])}]") };
            },
            Edit = w => SetValue(w, "fill", "coupon", _ => "SAVE20"),
            Judge = phase =>
            {
                var coupons = site.Events(phase, "coupon"); var pays = site.Events(phase, "pay");
                return new()
                {
                    V("Exactly one coupon request with the edited code, then one payment", coupons.Count == 1 && F(coupons[0], "code") == "SAVE20" && pays.Count == 1 && pays[0].Ms >= coupons[0].Ms,
                        $"coupons [{string.Join(", ", coupons.Select(e => F(e, "code")))}], payments {pays.Count}"),
                };
            },
        });

        // ---------------------------------------------------------------- 6. async Save (delayed response, UI confirmation)
        list.Add(new FidelityScenario
        {
            Key = "async", Title = "06 Async API Save (delayed response, confirmation, then leave)", Start = "async",
            Drive = async d =>
            {
                await d.Click("input[data-qa=title]"); await d.Type("QA Note");
                await d.Click("button[data-qa=save]");
                await d.WaitJs("document.getElementById('status').textContent === 'Saved.'");   // the user waits for the confirmation
                await Task.Delay(250);
                await d.Click("a[data-qa=back]");
                await d.WaitUrl("/async/list");
            },
            Expected =
            {
                new("fill Title", ["fill"], ["title"], s => s.Value == "QA Note"),
                new("click Save", ["click"], ["data-qa", "Save"], s => !Mentions(s, "back")),
                new("click Back to list", ["click"], ["back"]),
                new("page change to the list", ["navigate"], ["/async/list"], s => s.Value == "checkpoint"),
            },
            Edit = w => SetValue(w, "fill", "title", _ => "QA Note Edited"),
            Judge = phase =>
            {
                var saves = site.Events(phase, "async.save"); var done = site.Events(phase, "async.save.done").FirstOrDefault();
                var listAt = DocAt(phase, "/async/list");
                return new()
                {
                    V("Exactly one save, with the edited title", saves.Count == 1 && F(saves[0], "title") == "QA Note Edited", $"{saves.Count} save(s): [{string.Join(", ", saves.Select(e => F(e, "title")))}]"),
                    V($"The page was left only after the save response arrived (server answered in {site.AsyncSaveDelayMs} ms on replay vs 400 ms when recorded)", done != null && listAt >= done.Ms,
                        done == null ? $"the save response was never delivered (the page left first); list loaded at {listAt} ms" : $"response complete at {done.Ms} ms, list loaded at {listAt} ms", "Agent 2"),
                };
            },
            Failures =
            {
                new("the Save request fails on the server (HTTP 500, the page shows 'Save failed')", "Agent 2", s => s.AsyncSaveFails = true,
                    phase => new() { V("The server saved nothing", site.Events(phase, "async.save.done").Count == 0, $"{site.Events(phase, "async.save").Count} attempt(s), {site.Events(phase, "async.save.failed").Count} failed") }),
            },
        });

        // ---------------------------------------------------------------- 7. infinite feed
        list.Add(new FidelityScenario
        {
            Key = "feed", Title = "07 Infinite-scroll feed (loads on scroll, late layout changes, sticky header)", Start = "feed",
            Drive = async d =>
            {
                const string open = "js:[...document.querySelectorAll('#feed li')].find(li => li.querySelector('.t').textContent === 'Item 57')?.querySelector('.open')";
                var (cx, cy) = await d.Center();
                for (var i = 0; i < 400 && await d.Locate(open) == null; i++) { await d.Wheel(cx, cy, 100); await Task.Delay(45); }
                await d.WheelIntoView(open, minTop: 70);
                await Task.Delay(500);   // late media changes the layout; the user looks before clicking
                await d.WheelIntoView(open, minTop: 70);
                await d.Click(open);
                await d.WaitJs("document.getElementById('status').textContent === 'Opened Item 57'");
            },
            Expected =
            {
                new("scroll the feed", ["scroll"], [], Essential: false),
                new("click Open", ["click"], ["Open", "open"]),
            },
            Inspect = steps =>
            {
                var click = steps.LastOrDefault(s => s.Kind == "click");
                return new() { V("The Open click records which item it was for (Item 57), not only its position", click != null && Mentions(click, "Item 57"),
                    click == null ? "no click" : "selector " + Short(click.Selector) + "; candidates " + string.Join(" | ", click.Candidates.Select(Short)), "Agent 1") };
            },
            SampledPath = "/feed", SmoothNeeds = "Agent 3",
            Judge = phase =>
            {
                var opens = site.Events(phase, "feed.open").Select(e => F(e, "id")).ToList();
                var pages = site.Events(phase, "feed.page").Select(e => F(e, "page")).Distinct().Count();
                return new()
                {
                    V("Item 57 was opened, exactly once, and no other item", opens.SequenceEqual(["57"]), $"opened [{string.Join(", ", opens)}]"),
                    V("The feed loaded the pages that hold Item 57 (at least 3)", pages >= 3, $"{pages} page(s) loaded"),
                };
            },
        });

        // ---------------------------------------------------------------- 8. contenteditable editor
        list.Add(new FidelityScenario
        {
            Key = "editor", Title = "08 Contenteditable editor (two paragraphs)", Start = "editor",
            Drive = async d =>
            {
                await d.Click("div[data-qa=editor]"); await d.Type("Hello QA");
                await d.Key("Enter"); await d.Type("Second line");
                await d.Click("button[data-qa=publish]");
                await d.WaitJs("document.getElementById('status').textContent === 'Published'");
            },
            Expected =
            {
                new("type into the editor (both paragraphs)", ["fill", "type"], ["editor", "Post body"], s => Norm(s.Value) == "Hello QA\nSecond line"),
                new("click Publish", ["click"], ["publish"]),
            },
            Edit = w => SetValue(w, "fill", "editor", v => v.Replace("Hello QA", "Edited QA", StringComparison.Ordinal)),
            Judge = phase =>
            {
                var pubs = site.Events(phase, "publish");
                return new() { V("Exactly one publish with the edited text, both paragraphs, no extra line break", pubs.Count == 1 && Norm(F(pubs[0], "text")) == "Edited QA\nSecond line",
                    $"{pubs.Count} publish(es): [{string.Join(" | ", pubs.Select(e => Norm(F(e, "text")).Replace("\n", "⏎")))}]") };
            },
        });

        // ---------------------------------------------------------------- 9. custom dropdown
        list.Add(new FidelityScenario
        {
            Key = "dropdown", Title = "09 Custom dropdown (options rendered on open, later on replay)", Start = "dropdown",
            Drive = async d =>
            {
                const string large = "js:[...document.querySelectorAll('#size-list li')].find(li => li.textContent === 'Large')";
                await d.Click("div[data-qa=size]");
                await d.WaitLocate(large);
                await d.Click(large);
                await d.WaitJs("document.querySelector('[data-qa=size]').textContent === 'Large'");
                await d.Click("button[data-qa=save-size]");
                await d.WaitJs("document.getElementById('status').textContent === 'Size saved'");
            },
            Expected =
            {
                new("open the size list", ["click"], ["data-qa", "Size"], s => !Mentions(s, "save-size")),
                new("choose Large", ["click"], ["Large"]),
                new("click Save size", ["click"], ["save-size"]),
            },
            Judge = phase =>
            {
                var sizes = site.Events(phase, "size").Select(e => F(e, "size")).ToList();
                return new() { V("Exactly one save, with Large", sizes.SequenceEqual(["l"]), $"saved [{string.Join(", ", sizes)}]") };
            },
        });

        // ---------------------------------------------------------------- 10. drag-and-drop
        list.Add(new FidelityScenario
        {
            Key = "dnd", Title = "10 Drag-and-drop reorder (pointer events)", Start = "dnd", RunNeeds = "Agent 1",
            Drive = async d =>
            {
                await d.Drag("#list li[data-name=Delta]", "#list li[data-name=Alpha]");
                await d.WaitJs("[...document.querySelectorAll('#list li')].map(li => li.dataset.name).join(',') === 'Delta,Alpha,Bravo,Charlie'");
                await d.Click("button[data-qa=save-order]");
                await d.WaitJs("document.getElementById('status').textContent === 'Order saved'");
            },
            Expected =
            {
                new("drag Delta onto Alpha (a drag step)", ["*drag*"], ["Delta"], Needs: "Agent 1"),
                new("click Save order", ["click"], ["save-order"]),
            },
            Judge = phase =>
            {
                var orders = site.Events(phase, "order").Select(e => F(e, "order")).ToList();
                return new() { V("The saved order is Delta, Alpha, Bravo, Charlie", orders.SequenceEqual(["Delta,Alpha,Bravo,Charlie"]), $"saved [{string.Join(" | ", orders)}]", "Agent 1") };
            },
        });

        // ---------------------------------------------------------------- 14. HTML5 drag and drop (0.20.4)
        list.Add(new FidelityScenario
        {
            Key = "board", Title = "14 HTML5 drag and drop (draggable cards; another card order on replay)", Start = "dnd5",
            Drive = async d =>
            {
                await d.Html5Drag("js:[...document.querySelectorAll('.card')].find(c => c.textContent === 'Write report')", "#done", 30);
                await d.WaitJs("document.getElementById('status').textContent === 'Moved report to done'");
            },
            Expected = { new("drag Write report onto Done (a drag step)", ["drag"], ["Write report"]) },
            Inspect = steps =>
            {
                var drag = steps.FirstOrDefault(s => s.Kind == "drag");
                return new() { V("The drag names the card by what it says and the Done column as the drop target", drag != null && Mentions(drag, "Write report") && drag.Value.Contains("done", StringComparison.Ordinal),
                    drag == null ? "no drag step" : $"selector {Short(drag.Selector)}; drop {Short(drag.Value)} at {drag.X:0.##},{drag.Y:0.##}") };
            },
            Judge = phase =>
            {
                var moves = site.Events(phase, "board.move").Select(e => F(e, "id") + "→" + F(e, "zone")).ToList();
                return new() { V("Write report (and nothing else) was moved to Done, once", moves.SequenceEqual(["report→done"]), $"moves [{string.Join(", ", moves)}]") };
            },
        });

        // ---------------------------------------------------------------- 15. alike rows two frames deep (0.20.4)
        list.Add(new FidelityScenario
        {
            Key = "nested", Title = "15 Alike rows inside a frame inside a frame (another row order on replay)", Start = "nested",
            Drive = async d =>
            {
                const string approve = "iframe#outer | iframe#inner | js:[...document.querySelectorAll('#people tr')].find(tr => tr.querySelector('.who').textContent === 'Dana').querySelector('button')";
                await d.WaitLocate(approve);
                await d.Click(approve);
                await d.WaitJs("document.getElementById('outer').contentDocument.getElementById('inner').contentDocument.getElementById('status').textContent === 'Approved Dana'");
            },
            Expected = { new("click Approve for Dana", ["click"], ["Approve"]) },
            Inspect = steps =>
            {
                var click = steps.FirstOrDefault(s => s.Kind == "click");
                return new() { V("The click records its two frames and the row it was for (Dana)", click != null && click.Context.Frames.Count == 2 && Mentions(click, "Dana"),
                    click == null ? "no click" : $"frames [{string.Join(" | ", click.Context.Frames)}]; selector {Short(click.Selector)}") };
            },
            Judge = phase =>
            {
                var approved = site.Events(phase, "approve").Select(e => F(e, "name")).ToList();
                return new() { V("Dana (and nobody else) was approved, once", approved.SequenceEqual(["Dana"]), $"approved [{string.Join(", ", approved)}]") };
            },
        });

        // ---------------------------------------------------------------- 16. virtualised list in its own scroll area (0.20.5)
        list.Add(new FidelityScenario
        {
            Key = "vlist", Title = "16 Virtualised list in its own scroll area (40 new rows first on replay)", Start = "vlist",
            Drive = async d =>
            {
                const string open = "js:[...document.querySelectorAll('#spacer .row')].find(r => r.querySelector('.t').textContent === 'Ticket 120')?.querySelector('.open')";
                var area = await d.WaitLocate("#vlist");
                for (var i = 0; i < 400 && await d.Locate(open) == null; i++) { await d.Wheel(area.X, area.Y, 120); await Task.Delay(40); }
                await d.WheelIntoView(open, over: "#vlist");
                await Task.Delay(300);
                await d.Click(open);
                await d.WaitJs("document.getElementById('status').textContent === 'Opened Ticket 120'");
            },
            Expected =
            {
                new("scroll the list", ["scroll"], [], Essential: false),
                new("click Open", ["click"], ["Open", "open"]),
            },
            Inspect = steps =>
            {
                var click = steps.LastOrDefault(s => s.Kind == "click");
                return new() { V("The Open click records which row it was for (Ticket 120), not only its position", click != null && Mentions(click, "Ticket 120"),
                    click == null ? "no click" : "selector " + Short(click.Selector) + "; candidates " + string.Join(" | ", click.Candidates.Select(Short))) };
            },
            // The recorded scroll position now shows other rows (Ticket 120 is not rendered there): replay scrolls the list's
            // own area until the row is rendered. Scrolling the page (which does not scroll) never would.
            Judge = phase =>
            {
                var opens = site.Events(phase, "vlist.open").Select(e => F(e, "id")).ToList();
                return new() { V("Ticket 120 was opened, exactly once, and no other row", opens.SequenceEqual(["120"]), $"opened [{string.Join(", ", opens)}]") };
            },
        });

        // ---------------------------------------------------------------- 17. survey: the same answer text in several questions (0.20.6)
        list.Add(new FidelityScenario
        {
            Key = "survey", Title = "17 Survey questions with the same answer text (questions and answers in another order on replay)", Start = "survey",
            Drive = async d =>
            {
                static string Answer(string question) => "js:[...document.querySelectorAll('#content .txt')].find(s => s.textContent === 'Decorations' && (s.closest('fieldset')?.querySelector('legend')?.textContent || '').includes(" + JsonSerializer.Serialize(question) + "))";
                const string liked = "js:[...document.querySelectorAll('[role=radio]')].find(r => r.textContent === 'Decorations')?.querySelector('.txt')";
                await d.WaitLocate(liked);
                // A custom answer row (the click is recorded), a native radio button through its label (the change is),
                // a role=radio answer of a radiogroup (the click is).
                await d.Click(Answer("notice"));
                await d.WaitJs("document.getElementById('status').textContent === 'Answered noticed: decorations'");
                await d.Click(Answer("easy to find"));
                await d.WaitJs("document.getElementById('status').textContent === 'Answered easytofind: decorations'");
                await d.Click(liked);
                await d.WaitJs("document.getElementById('status').textContent === 'Answered liked: decorations'");
            },
            Expected =
            {
                new("click Decorations (Which of these did you notice in store?)", ["click"], ["Decorations"]),
                new("choose Decorations (Which of these were easy to find?)", ["check"], ["easytofind_decorations"]),
                new("click Decorations (Which would you like more of?)", ["click"], ["Decorations"]),
            },
            Inspect = steps =>
            {
                var clicks = steps.Where(s => s.Kind == "click").ToList();
                var check = steps.FirstOrDefault(s => s.Kind == "check");
                bool InQuestion(WorkflowStep? s, string question) => s != null && TargetMatch.ParseItem(s.Selector) is { Within: { } w } && w.Text == question && !s.Selector.Contains(":nth-of-type(", StringComparison.Ordinal);
                var detail = string.Join(" | ", steps.Select(s => s.Kind + " " + Short(s.Selector) + " group '" + s.Hints?.Group?.Name + "'"));
                return new()
                {
                    V("Each Decorations click is recorded inside its question (item= within the question), with no position", clicks.Count == 2
                        && InQuestion(clicks[0], "Which of these did you notice in store?") && InQuestion(clicks[1], "Which would you like more of?"), detail),
                    V("The radio button chosen through its label is recorded by its own question-specific id", check?.Selector == "#onf_q_seasonal_easytofind_decorations", detail),
                    V("Every answer step keeps its question as a recovery hint (Hints.Group)", clicks.Count == 2 && check != null && clicks[0].Hints?.Group?.Name == "Which of these did you notice in store?"
                        && check.Hints?.Group?.Name == "Which of these were easy to find?" && clicks[1].Hints?.Group?.Name == "Which would you like more of?", detail),
                };
            },
            Judge = phase =>
            {
                var answers = site.Events(phase, "survey.answer").Select(e => F(e, "q") + ":" + F(e, "a")).ToList();
                return new() { V("Decorations was chosen once in each question, in order, and nothing else (questions and answers reordered)",
                    answers.SequenceEqual(["noticed:decorations", "easytofind:decorations", "liked:decorations"]), $"answers [{string.Join(", ", answers)}]") };
            },
        });

        // ---------------------------------------------------------------- 11. long page, sticky header, nested scroller
        list.Add(new FidelityScenario
        {
            Key = "long", Title = "11 Long page with sticky header and nested scroll container (all clean-up suggestions accepted)", Start = "long", CleanupAll = true,
            Drive = async d =>
            {
                // Down past Section 7 (it slides under the sticky header), a pause, then back up a little: two scroll gestures.
                var (cx, cy) = await d.Center();
                for (var i = 0; i < 80; i++) { var b = await d.WaitLocate("button[data-qa=read-7]"); if (b.Top < 60) break; await d.Wheel(cx, cy, 100); await Task.Delay(40); }
                await Task.Delay(450);
                await d.WheelIntoView("button[data-qa=read-7]", minTop: 120);
                await Task.Delay(450);
                await d.Click("button[data-qa=read-7]");
                await d.WheelIntoView("#panel", minTop: 90);
                await Task.Delay(400);
                await d.WheelIntoView("button[data-qa=approve-40]", over: "#panel");
                await Task.Delay(400);
                await d.Click("button[data-qa=approve-40]");
                await d.Click("button[data-qa=finish]");
                await Task.Delay(300);
            },
            Expected =
            {
                new("scroll the page", ["scroll"], [], s => s.Selector.Length == 0, Essential: false),
                new("click Mark section 7 read", ["click"], ["read-7"]),
                new("scroll the nested panel", ["scroll"], ["panel"], Essential: false),
                new("click Approve row 40", ["click"], ["approve-40"]),
                new("click Finish review", ["click"], ["finish"]),
            },
            SampledPath = "/long", SmoothNeeds = "Agent 3",
            Judge = phase =>
            {
                var clicks = site.Events(phase, "long.click").Select(e => F(e, "id")).ToList();
                var hits = clicks.Where(c => !c.EndsWith("-miss", StringComparison.Ordinal)).ToList();
                return new()
                {
                    V("Section 7, row 40 and Finish were each clicked exactly once, in order", hits.SequenceEqual(["read-7", "approve-40", "finish"]), $"clicks [{string.Join(", ", clicks)}]"),
                    V("No click landed on the sticky header or the page background", clicks.All(c => !c.EndsWith("-miss", StringComparison.Ordinal)), $"clicks [{string.Join(", ", clicks)}]", "Agent 3"),
                };
            },
        });

        // ---------------------------------------------------------------- 13. code field that submits itself
        list.Add(new FidelityScenario
        {
            Key = "otp", Title = "13 Code field that navigates immediately after typing (flush before navigation)", Start = "otp", RunNeeds = "Agent 1",
            Drive = async d =>
            {
                await d.Click("input[data-qa=code]"); await d.Type("482915");
                await d.WaitUrl("/otp/verify");
            },
            Expected =
            {
                new("fill Code (before the page left)", ["fill"], ["code"], s => s.Value == "482915", Needs: "Agent 1"),
                new("page change to the verification", ["navigate"], ["/otp/verify"], s => s.Value == "checkpoint"),
            },
            Edit = w => SetValue(w, "fill", "code", _ => "739204"),
            Judge = phase =>
            {
                var codes = site.Events(phase, "otp.verify").Select(e => F(e, "code")).ToList();
                return new() { V("Exactly one verification, with the edited code", codes.SequenceEqual(["739204"]), $"verified [{string.Join(", ", codes)}]", "Agent 1") };
            },
        });
        return list;
    }
}
