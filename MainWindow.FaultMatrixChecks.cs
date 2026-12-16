using System.Diagnostics;
using System.IO;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.FaultMatrix;

namespace AutoWeaver;

/// <summary>
/// --step-fault-matrix-check: every workflow step type under the faults that apply to it, in both engines (Studio for
/// the types it supports). Each case states the expected result AND the side effects it allows: the fixture counts
/// every non-idempotent order submission, every click that lands on an overlay and every API call, so duplicate
/// execution, misdirected clicks and false success are measured. After each case the engine's browser processes are
/// checked (Background: none may remain). Loopback fixture only; browser input only.
/// </summary>
public partial class MainWindow
{
    private sealed record FaultCase(string Kind, string Scenario, string Mode, Func<string, Workflow> Build, bool ShouldPass, string Mention = "",
        int? Submits = null, int? OverlayClicks = null, int? ApiCalls = null, bool StudioToo = true, string? StudioMention = null,
        Func<string>? Verify = null);

    internal static async Task CheckStepFaultMatrixAsync(string file)
    {
        var lines = new List<string> { "INFO · loopback fixture; each case lists the step type, the fault, the expected result and the side effects allowed (submissions, overlay clicks, API calls). Browser input only." };
        var ok = true;
        void Result(string engine, string kind, string scenario, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {engine} · {kind} · {scenario} · {detail}"); File.WriteAllLines(file, lines); }
        void Info(string text) { lines.Add("INFO · " + text); File.WriteAllLines(file, lines); }
        await using var site = new FaultFixtureSite();
        // Action safety beyond plain HTTP (0.19.0): orders over a WebSocket, from a popup, through /session/confirm, with
        // no request during the click, and from a frame of another website. Each is followed by a failing step.
        await using var safety = new Services.Observation.ObservationFixtureSite();
        var safetyCases = new (string Mode, string Scenario, string Label, string Selector, string Evidence)[]
        {
            ("ws", "'Send' sends the order only over a WebSocket", "Send", "#send", "WebSocket message"),
            ("popup", "the click opens a popup that POSTs the order 3.5 s later", "Continue", "#open", "/api/popup-order"),
            ("confirm", "the order endpoint is named like a sign-in one (/session/confirm)", "Continue", "#go", "/session/confirm"),
            ("silent", "'Place order' sends no request during the click (the order leaves 3.5 s later as an image)", "Place order", "#place", "saw no request or WebSocket message"),
            ("frame", "the order is sent by a frame of another website (a payment frame)", "Continue", "#go", "/api/frame-order"),
        };
        // Steps 1-4 prepare (a page load that a restart could resume from, the socket's heartbeat running), step 5 acts,
        // step 6 fails. The committed action must be step 5.
        Workflow SafetyFlow(string mode, string label, string selector)
        {
            var url = safety.Url + "safety?mode=" + mode;
            var w = new Workflow { Name = "action safety " + mode, StartUrl = url, ExecutionMode = "background" };
            w.Steps.Add(new WorkflowStep { Kind = "waitText", Label = "ready", Selector = "#status", Value = "Ready", TimeoutMs = 8000, DelayMs = 0 });
            w.Steps.Add(new WorkflowStep { Kind = "navigate", Label = "checkout", Url = url, TimeoutMs = 10000, DelayMs = 0 });
            w.Steps.Add(new WorkflowStep { Kind = "waitText", Label = "ready again", Selector = "#status", Value = "Ready", TimeoutMs = 8000, DelayMs = 0 });
            w.Steps.Add(new WorkflowStep { Kind = "wait", Label = "settle", DelayMs = 1600, TimeoutMs = 3000 });
            w.Steps.Add(new WorkflowStep { Kind = "click", Label = label, Selector = selector, TimeoutMs = 5000, DelayMs = 0 });
            w.Steps.Add(new WorkflowStep { Kind = "waitText", Label = "confirmation", Selector = "#never", Value = "never", TimeoutMs = 7000, DelayMs = 0 });
            return w;
        }
        var downloads = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "fault-matrix-downloads");
        Directory.CreateDirectory(downloads);

        Workflow Flow(string mode, params WorkflowStep[] steps) { var w = new Workflow { Name = "fault " + mode, StartUrl = site.Url + "page?mode=" + mode, ExecutionMode = "background" }; foreach (var s in steps) w.Steps.Add(s); return w; }
        WorkflowStep S(string kind, string selector = "", string value = "", int timeout = 5000, StepOutcome? outcome = null, string url = "") =>
            new() { Kind = kind, Label = kind + " " + selector, Selector = selector, Value = value, TimeoutMs = timeout, DelayMs = 0, Outcome = outcome, Url = url };
        StepOutcome Text(string selector, string expected, int timeout = 4000) => new() { Kind = "text", Selector = selector, Expected = expected, TimeoutMs = timeout };
        WorkflowStep Submit(int timeout = 5000, StepOutcome? outcome = null)
        {
            var s = S("click", "#target", timeout: timeout, outcome: outcome ?? Text("#status", "Order submitted"));
            s.Label = "Submit order"; s.Candidates = ["role=button[name=\"Submit order\"]"];
            return s;
        }
        StepOutcome Response(string url, int timeout = 8000) => new() { Kind = "response", TimeoutMs = timeout, Network = new NetworkExpectation { UrlContains = url, Method = "POST" } };

        // The file the current case made or expects (cases run one at a time).
        var caseFile = "";
        string NewFile(string name) => caseFile = Path.Combine(downloads, Guid.NewGuid().ToString("N")[..8] + "-" + name);
        string FileIs(string expected) => !File.Exists(caseFile) ? "file not saved: " + Path.GetFileName(caseFile) : File.ReadAllText(caseFile).Replace("\r", "") == expected ? "" : "file content differs";
        string NoFile() => File.Exists(caseFile) ? "a file was saved although the step was refused" : "";
        Workflow Policy(Workflow w, string action, params (string Contains, string Action)[] rules) { w.ConsolePolicy = new() { Default = action, Rules = rules.Select(r => new Services.Observation.ConsoleRule { Contains = r.Contains, Action = r.Action }).ToList() }; return w; }
        WorkflowStep On(string page, WorkflowStep step) { step.Context = new BrowserStepContext { Page = page }; return step; }
        WorkflowStep Assign(string name, string value) => new() { Kind = "setVariable", Label = "set " + name, DelayMs = 0, Assign = new() { new() { Name = name, Value = value, Type = "text" } } };
        WorkflowStep Branch(string selector, BranchAction otherwise) => new() { Kind = "condition", Label = "visible " + selector + "?", DelayMs = 0,
            Condition = new() { Branches = { new() { When = new() { Type = "rule", Operator = "visible", Selector = selector }, Then = new() { Type = "next", Set = { new() { Name = "branch", Value = "found" } } } } }, Else = otherwise } };

        var cases = new List<FaultCase>
        {
            // ---------------------------------------------------------------- element actions: normal and faults
            new("click", "normal: submits once, outcome verified", "normal", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "target missing: fails, nothing submitted", "missing", m => Flow(m, Submit(timeout: 2500)), false, Submits: 0),
            new("click", "target changed (new id, same name): recorded fallback used, submits once", "renamed", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "target ambiguous (two matches): refused, nothing submitted", "duplicate", m => Flow(m, new WorkflowStep { Kind = "click", Label = "Submit", Selector = "button.submit", TimeoutMs = 2500, DelayMs = 0 }), false, "ambiguous", Submits: 0, StudioMention: "matches multiple elements"),
            new("click", "DOM replaced while the page settles (hydration): the current element is clicked, submits exactly once", "replace", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "element replaced while it is being pressed (the page never receives that click): clicked once more, submits exactly once", "replace-on-press", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "element re-renders itself because of the click (React-like): the click was received, NOT repeated, submits exactly once", "rerender-on-click", m => Flow(m, Submit()), true, Submits: 1),
            // ---------------------------------------------------------------- adversarial click handling
            new("click", "page acts on pointerdown (not click): submits exactly once", "on-pointerdown", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "page acts on mousedown: submits exactly once", "on-mousedown", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "page acts on mouseup: submits exactly once", "on-mouseup", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "delegated handler on a parent element: submits exactly once", "delegated", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "page acts on release, then re-renders its own button: NOT pressed again (submits exactly once)", "act-on-mouseup-then-rerender", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "the server's answer re-renders the form with a new live button: submits exactly once", "rerender-after-response", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "one click starts several requests (order, page fetch, telemetry): submits exactly once", "multi-request", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "button inside an open shadow root (web component): submits exactly once", "shadow", m => { var s = Submit(); s.Selector = "#host >>> #target"; s.Candidates = []; return Flow(m, s); }, true, Submits: 1),
            new("click", "animated button (slides in for 1.4 s): submits exactly once", "animated", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "sticky header over the scrolled target: the header is never clicked, submits once", "sticky-header", m => Flow(m, Submit()), true, Submits: 1, OverlayClicks: 0),
            new("click", "banners shift the layout during the approach: the banner is never clicked, submits once", "layout-shift", m => Flow(m, Submit()), true, Submits: 1, OverlayClicks: 0),
            new("click", "responsive page at desktop width (a second, hidden mobile button exists): submits exactly once", "responsive", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "DOM replaced every 40 ms forever: cannot be clicked; fails clearly, nothing submitted, no false success", "replace-continuous", m => Flow(m, Submit(timeout: 4000)), false, Submits: 0),
            new("click", "transient overlay (1.2 s): waits, never clicks the overlay, submits once", "overlay", m => Flow(m, Submit(timeout: 6000)), true, Submits: 1, OverlayClicks: 0),
            new("click", "permanent overlay: fails, never clicks the overlay, nothing submitted", "overlay-permanent", m => Flow(m, Submit(timeout: 3000)), false, Submits: 0, OverlayClicks: 0),
            new("click", "unexpected navigation away before the step: fails, nothing submitted", "navaway", m => Flow(m, new WorkflowStep { Kind = "wait", Label = "wait", DelayMs = 2000, TimeoutMs = 3000 }, Submit(timeout: 2500)), false, Submits: 0),
            new("click", "target below the fold, no recorded scroll: scrolls itself, submits once", "below", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "page zoomed 175 %: submits once", "zoom", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "target two frames deep (frame chain): submits once", "frames", m => { var s = Submit(); s.Context = new BrowserStepContext { Frames = ["#outer", "#inner"] }; s.Candidates = []; return Flow(m, s); }, true, Submits: 1),
            new("click", "outer and inner frames are replaced while waiting: fresh frame chain submits once", "frames-replaced", m => { var s=Submit(timeout:8000);s.Context=new(){Frames=["#outer","#inner"]};s.Candidates=[];return Flow(m,s);},true,Submits:1,Verify:()=>site.Requests.Any(r=>r.Target.Contains("frame-inner?replaced=1"))?"":"replacement frame fixture never loaded"),
            new("click", "rapid SPA route changes and delayed target: final control submits once", "spa-changing", m=>Flow(m,Submit(timeout:8000)),true,Submits:1,Verify:()=>site.Requests.Any(r=>r.Target.Contains("api/phase-ready"))?"":"SPA fixture never reached final phase"),
            new("click", "target rendered after 2.5 s (timeout 6 s): waits, submits once", "delayed", m => Flow(m, Submit(timeout: 6000)), true, Submits: 1),
            new("click", "target rendered after 9 s (timeout 3 s): fails, nothing submitted", "late", m => Flow(m, Submit(timeout: 3000)), false, Submits: 0),
            new("click", "slow response (4 s) with a response check: waits, submits once", "slow", m => Flow(m, Submit(outcome: Response("/api/submit"))), true, Submits: 1),
            new("click", "server error (500) with a response check: fails with the reason, NOT repeated", "fail", m => Flow(m, Submit(outcome: Response("/api/submit"))), false, "500", Submits: 1),
            new("click", "incorrect success: the server declines, the page says Error: fails, NOT repeated", "reject", m => Flow(m, Submit()), false, Submits: 1),
            new("click", "page script errors during the step: still submits once (errors do not fail a step by themselves)", "errors", m => Flow(m, Submit()), true, Submits: 1),
            new("click", "page errors, policy 'fail the step': fails after its single submission with the page's error; NOT repeated", "errors", m => Policy(Flow(m, Submit()), "fail"), false, "page-error policy", Submits: 1),
            new("click", "page errors, policy 'fail' with a rule ignoring that message: passes, submits once", "errors", m => Policy(Flow(m, Submit()), "fail", ("widget failed", "ignore")), true, Submits: 1),
            new("click", "page errors, policy 'warn': passes with a warning, submits once", "errors", m => Policy(Flow(m, Submit()), "warn"), true, Submits: 1),
            new("doubleClick", "normal: the page sees a double click", "normal", m => Flow(m, S("doubleClick", "#dbl", outcome: Text("#status", "Double clicked"))), true, Submits: 0),
            new("rightClick", "normal: the page sees a context-menu click", "normal", m => Flow(m, S("rightClick", "#ctx", outcome: Text("#status", "Menu opened"))), true, Submits: 0),
            new("fill", "normal: value entered and verified", "normal", m => Flow(m, S("fill", "#name", "Alex Morgan", outcome: new StepOutcome { Kind = "value", Selector = "#name", Expected = "Alex Morgan" })), true),
            new("fill", "target missing: fails", "normal", m => Flow(m, S("fill", "#surname", "x", timeout: 2500)), false),
            new("type", "normal: typed and verified", "normal", m => Flow(m, S("type", "#name", "Typed", outcome: new StepOutcome { Kind = "value", Selector = "#name", Expected = "Typed" })), true),
            new("select", "normal: option chosen and verified", "normal", m => Flow(m, S("select", "#size", "Large", outcome: new StepOutcome { Kind = "value", Selector = "#size", Expected = "Large" })), true),
            new("select", "option missing: fails", "normal", m => Flow(m, S("select", "#size", "Huge", timeout: 2500)), false),
            new("check", "normal: checked and verified", "normal", m => Flow(m, S("check", "#agree", outcome: new StepOutcome { Kind = "checked", Selector = "#agree" })), true),
            new("uncheck", "normal: unchecked and verified", "normal", m => Flow(m, S("check", "#agree"), S("uncheck", "#agree", outcome: new StepOutcome { Kind = "unchecked", Selector = "#agree" })), true),
            new("key", "normal: a key reaches the focused field", "normal", m => Flow(m, S("fill", "#name", "Ab"), S("key", "#name", "End")), true),
            new("move", "normal: hover over the target", "normal", m => Flow(m, S("move", "#next")), true),
            new("scroll", "normal: scroll to a target", "below", m => Flow(m, S("scroll", "#target")), true),
            // ---------------------------------------------------------------- waits and checks
            new("waitFor", "normal: element present", "delayed", m => Flow(m, S("waitFor", "#target", timeout: 6000)), true),
            new("waitFor", "never appears: fails at its timeout", "late", m => Flow(m, S("waitFor", "#target", timeout: 2500)), false),
            new("waitHidden", "normal: hidden overlay", "normal", m => Flow(m, S("waitHidden", "#overlay")), true),
            new("waitHidden", "stays visible: fails", "overlay-permanent", m => Flow(m, S("waitHidden", "#overlay", timeout: 2500)), false),
            new("waitText", "normal", "normal", m => Flow(m, S("waitText", "#status", "Ready")), true),
            new("waitUrl", "normal", "normal", m => Flow(m, S("waitUrl", value: "/page")), true),
            new("waitUrl", "different address: fails", "normal", m => Flow(m, S("waitUrl", value: "/never", timeout: 2500)), false),
            new("assertText", "normal", "normal", m => Flow(m, S("assertText", "h1", "Checkout")), true),
            new("assertText", "incorrect success trap: the text exists only in a hidden element: fails", "normal", m => Flow(m, S("assertText", "body", "Order submitted", timeout: 2500)), false),
            new("extract", "normal: value into a variable", "normal", m => Flow(m, S("extract", "h1", "{{heading}}")), true),
            new("wait", "normal", "normal", m => Flow(m, new WorkflowStep { Kind = "wait", Label = "wait", DelayMs = 300, TimeoutMs = 1000 }), true),
            // ---------------------------------------------------------------- navigation and pages
            new("navigate", "normal", "normal", m => Flow(m, S("navigate", url: site.Url + "second"), S("waitText", "#second", "Second page")), true),
            new("back", "normal: returns to the previous page", "normal", m => Flow(m, S("waitText", "#status", "Ready"), S("navigate", url: site.Url + "second"), S("back"), S("waitUrl", value: "/page")), true),
            new("reload", "normal: reloads and the page state resets", "normal", m => Flow(m, S("fill", "#name", "x"), S("reload"), S("waitText", "#status", "Ready")), true),
            new("screenshot", "normal", "normal", m => Flow(m, S("screenshot")), true),
            new("newTab", "normal: a second page opens", "normal", m => Flow(m, new WorkflowStep { Kind = "newTab", Label = "new tab", Value = "second", Url = site.Url + "second", TimeoutMs = 5000, DelayMs = 0 }), true, StudioToo: false),
            new("switchTab", "normal", "normal", m => Flow(m, new WorkflowStep { Kind = "newTab", Label = "new tab", Value = "second", Url = site.Url + "second", TimeoutMs = 5000, DelayMs = 0 }, S("switchTab", value: "main")), true, StudioToo: false),
            new("switchTab", "unknown page: fails", "normal", m => Flow(m, S("switchTab", value: "nowhere")), false, StudioToo: false),
            new("closeTab", "normal", "normal", m => Flow(m, new WorkflowStep { Kind = "newTab", Label = "new tab", Value = "second", Url = site.Url + "second", TimeoutMs = 5000, DelayMs = 0 }, S("closeTab", value: "second")), true, StudioToo: false),
            new("closeTab", "the main page: refused", "normal", m => Flow(m, S("closeTab", value: "main")), false, "main page", StudioToo: false),
            // ---------------------------------------------------------------- data and integration
            new("apiRequest", "retry exhaustion: a GET answered 502 is tried exactly 3 times; the status is recorded for the workflow (HTTP errors do not stop an API step by design)", "normal", m => Flow(m, new WorkflowStep { Kind = "apiRequest", Label = "flaky", TimeoutMs = 20000, DelayMs = 0,
                Api = new ApiRequestOptions { Target = new ApiTarget { Url = site.Url + "api/flaky", Method = "GET", MaxAttempts = 3, TimeoutMs = 3000 } } }),
                true, ApiCalls: 3),
            new("apiRequest", "non-idempotent: a POST answered 500 is sent exactly once (not repeated)", "normal", m => Flow(m, new WorkflowStep { Kind = "apiRequest", Label = "order", TimeoutMs = 20000, DelayMs = 0,
                Api = new ApiRequestOptions { Target = new ApiTarget { Url = site.Url + "api/order", Method = "POST", Body = "{\"item\":1}", MaxAttempts = 3, TimeoutMs = 3000 } } }), true, ApiCalls: 1),
            new("setVariable", "normal: a value set and used by a later step", "normal", m => Flow(m, Assign("expected", "Checkout"), S("assertText", "h1", "{{expected}}")), true),
            new("setVariable", "an undefined variable is used: fails, nothing typed", "normal", m => Flow(m, S("fill", "#name", "{{never_set}}", outcome: new StepOutcome { Kind = "value", Selector = "#name", Expected = "x" })), false, "variable"),
            new("condition", "normal: the matching branch runs and sets its value", "normal", m => Flow(m, Branch("#target", new BranchAction { Type = "fail" }), S("fill", "#name", "{{branch}}", outcome: new StepOutcome { Kind = "value", Selector = "#name", Expected = "found" })), true),
            new("condition", "target missing: the otherwise branch (fail) is taken, nothing submitted", "missing", m => Flow(m, Branch("#target", new BranchAction { Type = "fail" }), Submit()), false, Submits: 0),
            new("dataFetch", "normal: rows and fields read", "normal", m => Flow(m, new WorkflowStep { Kind = "dataFetch", Label = "items", TimeoutMs = 5000, DelayMs = 0,
                Fetch = new() { Target = "fields", RowSelector = ".item", Formats = { "json" }, Fields = { new() { Name = "name", Selector = ".n" }, new() { Name = "price", Selector = ".p" } } } }), true),
            new("dataFetch", "ambiguous field (two matches, no row): refused, not a guess", "normal", m => Flow(m, new WorkflowStep { Kind = "dataFetch", Label = "price", TimeoutMs = 3000, DelayMs = 0,
                Fetch = new() { Target = "fields", Formats = { "json" }, Fields = { new() { Name = "price", Selector = ".p" } } } }), false),
            new("changeDetect", "normal: the first run records the baseline", "normal", m => Flow(m, new WorkflowStep { Kind = "changeDetect", Label = "status " + Guid.NewGuid().ToString("N")[..6], Selector = "#status", TimeoutMs = 5000, DelayMs = 0,
                Change = new() { Target = "element", Detect = "text" } }), true),
            new("changeDetect", "watched element missing (missing means fail): fails", "normal", m => Flow(m, new WorkflowStep { Kind = "changeDetect", Label = "absent " + Guid.NewGuid().ToString("N")[..6], Selector = "#absent", TimeoutMs = 2500, DelayMs = 0,
                Change = new() { Target = "element", Detect = "text", WhenMissing = "fail" } }), false),
            new("downloadFile", "normal: the file is saved with the chosen name and verified content", "normal", m => { var name = Path.GetFileNameWithoutExtension(NewFile("report.csv")); return Flow(m, new WorkflowStep { Kind = "downloadFile", Label = "report", Selector = "#dl", TimeoutMs = 10000, DelayMs = 0,
                Download = new() { Folder = downloads, FileName = name + ".{ext}", AllowedExtensions = { "csv" } } }); }, true, Verify: () => FileIs("id,name\n1,Widget\n")),
            new("downloadFile", "wrong file type (only PDF allowed): refused, nothing saved", "normal", m => { var name = Path.GetFileNameWithoutExtension(NewFile("report.csv")); return Flow(m, new WorkflowStep { Kind = "downloadFile", Label = "report", Selector = "#dl", TimeoutMs = 10000, DelayMs = 0,
                Download = new() { Folder = downloads, FileName = name + ".{ext}", AllowedExtensions = { "pdf" } } }); }, false, Verify: NoFile),
            new("aiAgent", "no AI model configured: fails clearly before acting, nothing typed", "normal", m => Flow(m, new WorkflowStep { Kind = "aiAgent", Label = "describe", Selector = "#name", TimeoutMs = 8000, DelayMs = 0,
                Ai = new() { Task = "text", Prompt = "Write one short sentence.", Then = "fill" } }, S("waitText", "#status", "Ready")), false, Verify: () => ""),
            // ---------------------------------------------------------------- Background-only: popups, downloads, uploads, dialogs
            new("agent", "no AI model configured: refused clearly, nothing done", "normal", m => Flow(m, new WorkflowStep { Kind = "agent", Label = "agent", Value = "Submit the order", TimeoutMs = 8000, DelayMs = 0, Outcome = Text("#status", "Order submitted") }), false, Submits: 0, StudioToo: false),
            new("expectPopup", "normal: the popup is caught and used as its own page", "normal", m => Flow(m, S("expectPopup", value: "pop"), S("click", "#pop"), S("waitPopup", value: "pop"), On("pop", S("waitText", "#second", "Second page"))), true, StudioToo: false),
            new("waitPopup", "nothing opens: fails at its timeout", "normal", m => Flow(m, S("expectPopup", value: "pop"), S("waitPopup", value: "pop", timeout: 2500)), false, StudioToo: false),
            new("expectPopup", "armed but never awaited: the run fails (no silent success)", "normal", m => Flow(m, S("expectPopup", value: "pop"), S("click", "#pop")), false, "armed popup", StudioToo: false),
            new("download", "normal: armed, clicked, saved without overwriting", "normal", m => { var path = NewFile("report.csv"); return Flow(m, S("download", value: path), S("click", "#dl"), S("waitDownload", value: path)); }, true, StudioToo: false, Verify: () => FileIs("id,name\n1,Widget\n")),
            new("waitDownload", "destination already exists: refused, the existing file is untouched", "normal", m => { var path = NewFile("report.csv"); File.WriteAllText(path, "keep"); return Flow(m, S("download", value: path), S("click", "#dl"), S("waitDownload", value: path)); }, false, "already exists", StudioToo: false, Verify: () => FileIs("keep")),
            new("upload", "normal: the file is chosen and the page sees it", "normal", m => { var path = NewFile("upload.txt"); File.WriteAllText(path, "hello"); return Flow(m, S("upload", "#file", path, outcome: Text("#status", "File: " + Path.GetFileName(path)))); }, true, StudioToo: false),
            new("upload", "file missing: fails, nothing chosen", "normal", m => Flow(m, S("upload", "#file", Path.Combine(downloads, "missing-" + Guid.NewGuid().ToString("N") + ".txt"), outcome: Text("#status", "File: x"))), false, "file to upload", StudioToo: false),
            new("dialog", "accept: the confirmation is accepted", "normal", m => Flow(m, S("dialog", value: "accept"), S("click", "#ask", outcome: Text("#status", "Confirmed"))), true, StudioToo: false),
            new("dialog", "dismiss: the confirmation is declined", "normal", m => Flow(m, S("dialog", value: "dismiss"), S("click", "#ask", outcome: Text("#status", "Declined"))), true, StudioToo: false),
            new("dialog", "unexpected dialog (none armed): dismissed (never accepted) and the run fails", "normal", m => Flow(m, S("click", "#ask"), S("waitText", "#status", "Declined"), S("wait", timeout: 1000)), false, "Unexpected browser dialog", StudioMention: "Unexpected browser dialog"),
        };

        // AW_CHECK_FILTER (development only): run just the cases whose type or scenario contains it.
        var only = Environment.GetEnvironmentVariable("AW_CHECK_FILTER");
        bool Wanted(string text) => string.IsNullOrEmpty(only) || only.Split('|').Any(o => text.Contains(o, StringComparison.OrdinalIgnoreCase));
        cases = cases.Where(c => Wanted(c.Kind + " " + c.Scenario)).ToList();
        // ---------------------------------------------------------------- engines
        var root = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "fault-matrix");
        using var gateway = new BrowserProxyGateway();
        gateway.Start(); gateway.UseDirect();
        var counter = 0;
        async Task<(bool Passed, string Error)> RunBackground(Workflow w, CancellationToken ct = default, Action<PlaywrightWorkflowRunner>? configure = null, string? checkpoint = null)
        {
            var runner = new PlaywrightWorkflowRunner(); configure?.Invoke(runner);
            BrowserCrashGuard.Trace("harness: RunBackground start");
            var n = "run" + Interlocked.Increment(ref counter);
            try
            {
                await runner.RunAsync(w, new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, new BackgroundBrowserOptions
                { ProfileDirectory = Path.Combine(root, "profiles", n), ArtifactsDirectory = Path.Combine(root, "runs", n), ProxyServer = gateway.ProxyUri, Headless = true,
                  CheckpointFile = checkpoint, CheckpointRequest = checkpoint == null ? null : new BackgroundExecutionRequest { Workflow = w } }, ct);
                BrowserCrashGuard.Trace("harness: RunBackground passed");
                return (true, "");
            }
            catch (Exception ex) { BrowserCrashGuard.Trace("harness: RunBackground failed " + ex.GetType().Name); return (false, ex.Message); }
        }
        bool Judge(FaultCase c, bool passed, string error, out string detail, string? mention = null)
        {
            var m = mention ?? c.Mention;
            bool good = passed == c.ShouldPass && (c.ShouldPass || m.Length == 0 || error.Contains(m, StringComparison.OrdinalIgnoreCase))
                && (c.Submits == null || site.Submits == c.Submits) && (c.OverlayClicks == null || site.OverlayClicks == c.OverlayClicks) && (c.ApiCalls == null || site.ApiCalls == c.ApiCalls);
            var problem = c.Verify?.Invoke() ?? "";
            good &= problem.Length == 0;
            detail = (problem.Length > 0 ? "SIDE-EFFECT CHECK: " + problem + "; " : "") + $"{(passed ? "passed" : "failed")} (expected {(c.ShouldPass ? "pass" : "failure")}); submissions {site.Submits}{(c.Submits is { } s ? "/" + s : "")}; overlay clicks {site.OverlayClicks}; API calls {site.ApiCalls}{(c.ApiCalls is { } a ? "/" + a : "")}{(passed ? "" : "; " + Cut(error))}";
            return good;
        }

        // Information Mapping end to end (one engine at a time): typed and transformed page capture with invalid records
        // skipped, incremental capture across two runs (only new and changed records saved; the current view merges
        // them), and capture from an API response the page received. Records are read back from the records store.
        async Task MappingSuite(string engine, Func<Workflow, Task<(bool Passed, string Error)>> run)
        {
            if (!Wanted("mapping")) return;
            List<Services.RecordRow> Rows(Workflow w) => Services.RecordsDatabase.Load([new Services.RecordsDatabase.Workflow(w.Id, w.Name, [])]).Rows.Where(r => r.WorkflowId == w.Id).ToList();
            static double? Number(Services.RecordRow r, string f) => double.TryParse(r.Fields.GetValueOrDefault(f), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
            WorkflowStep Products(string id, bool incremental) => new()
            {
                Id = id, Kind = "dataFetch", Label = "Products", TimeoutMs = 8000, DelayMs = 0,
                Fetch = new()
                {
                    Target = "fields", RowSelector = ".product", Formats = { "json" }, KeyFields = ["sku"], Incremental = incremental, OnInvalid = "skip",
                    Fields = { new() { Name = "sku", Selector = ".sku" }, new() { Name = "name", Selector = ".title", Transforms = ["trim", "collapse"] }, new() { Name = "price", Selector = ".price", Type = "number", Transforms = ["number"] } }
                }
            };
            Workflow Shop(string version, WorkflowStep step, string? id = null) { var w = new Workflow { Name = "mapping " + engine, StartUrl = site.Url + "shop?v=" + version, ExecutionMode = "background" }; if (id != null) w.Id = id; w.Steps.Add(step); return w; }
            {
                var w = Shop("1", Products(Guid.NewGuid().ToString("N"), false));
                var (passed, error) = await run(w);
                var rows = Rows(w);
                var a1 = rows.FirstOrDefault(r => r.Fields.GetValueOrDefault("sku") == "A1");
                var good = passed && rows.Count == 2 && a1 != null && Number(a1, "price") == 4.5 && a1.Fields.GetValueOrDefault("name") == "Widget" && rows.All(r => r.Fields.GetValueOrDefault("sku") != "C3");
                Result(engine, "dataFetch", "Information Mapping, page: typed and transformed fields; the invalid record is skipped, not guessed", good,
                    $"{(passed ? "passed" : Cut(error))}; records {rows.Count}/2; A1 = {(a1 == null ? "missing" : $"'{a1.Fields.GetValueOrDefault("name")}' {a1.Fields.GetValueOrDefault("price")}")}");
            }
            {
                var id = Guid.NewGuid().ToString(); var stepId = Guid.NewGuid().ToString("N");
                var first = await run(Shop("1", Products(stepId, true), id));
                await Task.Delay(1100);   // distinct capture times
                var second = await run(Shop("2", Products(stepId, true), id));
                var w = Shop("2", Products(stepId, true), id);
                var rows = Rows(w);
                var captures = rows.GroupBy(r => r.VersionId).OrderBy(g => g.Max(r => r.CapturedAt)).ToList();
                var latest = captures.LastOrDefault()?.ToList() ?? [];
                var current = Services.Mapping.DatasetTools.Current(rows, w.Id, "sku");
                var a1 = current.FirstOrDefault(r => r.Fields.GetValueOrDefault("sku") == "A1");
                var good = first.Passed && second.Passed && captures.Count == 2 && captures[0].Count() == 2 && latest.Count == 2
                    && latest.Select(r => r.Fields.GetValueOrDefault("sku")).OrderBy(s => s).SequenceEqual(new[] { "A1", "D4" })
                    && current.Count == 3 && a1 != null && Number(a1, "price") == 4.25;
                Result(engine, "dataFetch", "Information Mapping, incremental: the second capture saves only the changed and the new record; the current view merges to 3", good,
                    $"runs {(first.Passed ? "passed" : Cut(first.Error))}/{(second.Passed ? "passed" : Cut(second.Error))}; captures {string.Join(" + ", captures.Select(c => c.Count()))}; second saved {string.Join(",", latest.Select(r => r.Fields.GetValueOrDefault("sku") + ":" + r.Fields.GetValueOrDefault("_change")))}; current {current.Count}; A1 now {a1?.Fields.GetValueOrDefault("price")}");
            }
            if (Wanted("lifecycle"))
            {
                WorkflowStep List(string rows, ContentDiscovery? discovery = null, int timeout = 60000) => new()
                {
                    Kind = "dataFetch", Label = "List", TimeoutMs = timeout, DelayMs = 0,
                    Fetch = new() { Target = "fields", RowSelector = rows, Formats = { "json" }, KeyFields = ["sku"], OnInvalid = "skip", Discovery = discovery,
                        Fields = { new() { Name = "sku", Selector = ".sku" }, new() { Name = "name", Selector = ".name" } } }
                };
                Workflow Page(string path, WorkflowStep step, string? id = null) { var w = new Workflow { Name = "lifecycle " + engine, StartUrl = site.Url + path, ExecutionMode = "background" }; if (id != null) w.Id = id; w.Steps.Add(step); return w; }
                async Task Capture(string name, Workflow w, int expected, string? extra = null)
                {
                    var clock = Stopwatch.StartNew();
                    var (passed, error) = await run(w);
                    var rows = Rows(w);
                    var distinct = rows.Select(r => r.Fields.GetValueOrDefault("sku")).Distinct().Count();
                    Result(engine, "dataFetch", name, passed && distinct == expected && rows.Count == expected, $"{(passed ? "passed" : Cut(error))}; records {rows.Count} (distinct {distinct}) of {expected}; {clock.Elapsed.TotalSeconds:0.0} s{extra}");
                }
                await Capture("Information lifecycle, large table: 5,000 rows plus a duplicated row: every record once", Page("table?n=5000", List("tr.row")), 5000);
                await Capture("Information lifecycle, pagination: 3 pages followed through Next: 60 records", Page("paged", List(".product", new() { Mode = "nextPage", Selector = "#next", MaxPages = 5, MaxItems = 1000, WaitMs = 300 })), 60);
                await Capture("Information lifecycle, infinite scroll: 60 items loaded as the end is reached: 60 records", Page("infinite", List(".product", new() { Mode = "infiniteScroll", MaxPages = 8, MaxItems = 1000, WaitMs = 600 })), 60);
                await Capture("Information lifecycle, virtualised list (only visible rows exist): 200 records", Page("virtual", List(".vrow", new() { Mode = "infiniteScroll", MaxPages = 60, MaxItems = 1000, WaitMs = 150 })), 200);
                // Full captures remove what disappeared from the site; incremental captures keep it (they save only changes).
                {
                    var id = Guid.NewGuid().ToString(); var stepId = Guid.NewGuid().ToString("N");
                    var a = await run(Shop("1", Products(stepId, false), id)); await Task.Delay(1100);
                    var b = await run(Shop("3", Products(stepId, false), id));
                    var current = Services.Mapping.DatasetTools.Current(Rows(Shop("3", Products(stepId, false), id)), id, "sku").Select(r => r.Fields.GetValueOrDefault("sku")).OrderBy(x => x).ToList();
                    Result(engine, "dataFetch", "Information lifecycle, full captures: a record gone from the site (B2) is gone from the current records", a.Passed && b.Passed && current.SequenceEqual(new[] { "A1" }),
                        $"current after the second full capture: {string.Join(",", current)} (expected A1; C3 is invalid and skipped)");
                    var id2 = Guid.NewGuid().ToString(); var step2 = Guid.NewGuid().ToString("N");
                    var c = await run(Shop("1", Products(step2, true), id2)); await Task.Delay(1100);
                    var d = await run(Shop("3", Products(step2, true), id2));
                    var kept = Services.Mapping.DatasetTools.Current(Rows(Shop("3", Products(step2, true), id2)), id2, "sku").Select(r => r.Fields.GetValueOrDefault("sku")).OrderBy(x => x).ToList();
                    Result(engine, "dataFetch", "Information lifecycle, incremental captures: they save only new and changed records, so B2 stays in the current records (by design)", c.Passed && d.Passed && kept.SequenceEqual(new[] { "A1", "B2" }),
                        $"current after the incremental capture: {string.Join(",", kept)} (expected A1,B2)");
                }
                // A capture that fails after reading must not mark its records as seen (they were never saved).
                {
                    var id = Guid.NewGuid().ToString(); var stepId = Guid.NewGuid().ToString("N");
                    var first = await run(Shop("1", Products(stepId, true), id)); await Task.Delay(1100);
                    Services.WorkflowStepExecutor.FailAfterMappingForChecks = true;   // fails right after reading and mapping, before saving
                    (bool Passed, string Error) failed;
                    try { failed = await run(Shop("2", Products(stepId, true), id)); } finally { Services.WorkflowStepExecutor.FailAfterMappingForChecks = false; }
                    await Task.Delay(1100);
                    var retry = await run(Shop("2", Products(stepId, true), id));
                    var latest = Rows(Shop("2", Products(stepId, true), id)).GroupBy(r => r.VersionId).OrderBy(g => g.Max(r => r.CapturedAt)).LastOrDefault()?.Select(r => r.Fields.GetValueOrDefault("sku")).OrderBy(x => x).ToList() ?? [];
                    Result(engine, "dataFetch", "Information lifecycle, a capture that fails after reading saves nothing and the next incremental capture still saves the changes (none lost)",
                        first.Passed && !failed.Passed && retry.Passed && latest.SequenceEqual(new[] { "A1", "D4" }), $"failed run: {Cut(failed.Error)}; next capture saved {string.Join(",", latest)} (expected A1,D4)");
                }
                // The same products at another website are other records (never "unchanged" because the keys match).
                {
                    var id = Guid.NewGuid().ToString(); var stepId = Guid.NewGuid().ToString("N");
                    var here = await run(Shop("1", Products(stepId, true), id)); await Task.Delay(1100);
                    var other = Shop("1", Products(stepId, true), id); other.StartUrl = other.StartUrl.Replace("127.0.0.1", "localhost");
                    var there = await run(other);
                    var rows = Rows(other);
                    var current = Services.Mapping.DatasetTools.Current(rows, id, "sku");
                    Result(engine, "dataFetch", "Information lifecycle, cross-site identity: the same SKUs from a second website are saved and kept apart (4 current records, not 2)",
                        here.Passed && there.Passed && rows.Count == 4 && current.Count == 4, $"saved {rows.Count}; current {current.Count}");
                }
            }
            {
                var step = new WorkflowStep
                {
                    Kind = "dataFetch", Label = "Products API", TimeoutMs = 8000, DelayMs = 0,
                    Fetch = new()
                    {
                        Target = "fields", Source = "response", ResponseUrlContains = "/api/products", ItemsPath = "items", Formats = { "json" }, KeyFields = ["sku"],
                        Fields = { new() { Name = "sku", Path = "sku" }, new() { Name = "name", Path = "name" }, new() { Name = "price", Path = "price.amount", Type = "number" } }
                    }
                };
                var w = Shop("1", step);
                w.Steps.Insert(0, S("waitText", "#api", "3 from the API"));
                var (passed, error) = await run(w);
                var rows = Rows(w);
                var a1 = rows.FirstOrDefault(r => r.Fields.GetValueOrDefault("sku") == "A1");
                Result(engine, "dataFetch", "Information Mapping, API response: records read from the JSON the page received (no selectors)", passed && rows.Count == 3 && a1 != null && Number(a1, "price") == 4.5,
                    $"{(passed ? "passed" : Cut(error))}; records {rows.Count}/3; A1 price {a1?.Fields.GetValueOrDefault("price")}");
            }
        }

        // Background: every case.
        foreach (var c in cases)
        {
            site.Reset();
            var (passed, error) = await RunBackground(c.Build(c.Mode));
            await Task.Delay(300);
            var good = Judge(c, passed, error, out var detail);
            var left = Background().Processes;
            Result("Background", c.Kind, c.Scenario, good && left == 0, detail + (left > 0 ? $"; {left} browser process(es) left" : ""));
        }

        // Background: cross-cutting faults.
        if (Wanted("waitFor cancellation"))
        {
            site.Reset();
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var clock = Stopwatch.StartNew();
            var (passed, error) = await RunBackground(Flow("normal", S("waitFor", "#never", timeout: 60000)), cancel.Token);
            var stopped = clock.Elapsed;
            var clean = await Until(() => Background().Processes == 0, 15);
            Result("Background", "waitFor", "cancellation during execution: stops promptly, browser released", !passed && stopped < TimeSpan.FromSeconds(8) && clean, $"stopped after {stopped.TotalSeconds:0.0} s; browser processes after: {Background().Processes}");
        }
        if (Wanted("waitFor browser killed while it starts"))
        {
            // The browser is killed the moment its process appears (during launch and page set-up). The run must end with
            // a clear failure, never hang: the harness gives it two minutes, then reports a hang.
            site.Reset();
            var run = RunBackground(Flow("normal", S("waitFor", "#never", timeout: 30000)));
            var watch = Stopwatch.StartNew(); var killed = 0;
            while (watch.Elapsed < TimeSpan.FromSeconds(20) && killed == 0 && !run.IsCompleted)
            {
                foreach (var v in NetworkProbe.Descendants().Where(p => p.Name.StartsWith("chrome", StringComparison.OrdinalIgnoreCase))) try { Process.GetProcessById(v.Id).Kill(); killed++; } catch (Exception) { }
                await Task.Delay(30);
            }
            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromMinutes(2))) == run;
            var (passed, error) = finished ? await run : (true, "HUNG");
            var clean = await Until(() => Background().Processes == 0, 15);
            Result("Background", "waitFor", "browser killed while it starts: the run fails with a clear reason (never hangs), nothing is left",
                finished && !passed && clean, $"killed {killed} process(es) during start; {(finished ? "run ended: " + Cut(error) : "the run DID NOT END within 2 minutes")}; processes left {Background().Processes}");
        }
        if (Wanted("waitFor browser crash"))
        {
            site.Reset();
            var run = RunBackground(Flow("normal", S("waitFor", "#never", timeout: 30000)));
            BrowserCrashGuard.Trace("harness: crash case waiting for browser");
            var uiDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            // The window's thread must stay responsive throughout (a crashed browser once froze it for minutes).
            var frozen = 0;
            using var heartbeat = new System.Threading.Timer(_ => { var op = uiDispatcher.BeginInvoke(new Action(() => { })); if (op.Wait(TimeSpan.FromSeconds(3)) != System.Windows.Threading.DispatcherOperationStatus.Completed) { Interlocked.Increment(ref frozen); BrowserCrashGuard.Trace("harness: window thread not answering"); } }, null, 500, 1000);
            await Until(() => OwnedTree("chrome").Processes > 0, 20); await Task.Delay(1500);
            BrowserCrashGuard.Trace("harness: crash case killing");
            var victims = NetworkProbe.Descendants().Where(p => p.Name.StartsWith("chrome", StringComparison.OrdinalIgnoreCase)).ToList();
            var clock = Stopwatch.StartNew();
            foreach (var v in victims) try { Process.GetProcessById(v.Id).Kill(); } catch (Exception) { }   // this process's own browser only
            BrowserCrashGuard.Trace("harness: crash case killed " + victims.Count);
            var ended = await Task.WhenAny(run, Task.Delay(TimeSpan.FromMinutes(2))) == run;
            BrowserCrashGuard.Trace("harness: crash case ended " + ended);
            var (passed, error) = ended ? await run : (true, "HUNG: the run did not end within 2 minutes");
            var after = clock.Elapsed;
            var clean = await Until(() => Background().Processes == 0, 15);
            site.Reset();
            var (again, againError) = await RunBackground(Flow("normal", Submit()));
            Result("Background", "waitFor", "browser crash mid-step: the run fails promptly (not at the step timeout), nothing is left, the next run works",
                !passed && error.Contains("browser or its page closed", StringComparison.Ordinal) && after < TimeSpan.FromSeconds(20) && clean && again && site.Submits == 1 && frozen == 0, $"killed {victims.Count} browser process(es); run ended {after.TotalSeconds:0.0} s later: {Cut(error)}; window thread unresponsive {frozen} time(s) (3-second probes); next run {(again ? "passed" : Cut(againError))}");
        }
        if (Wanted("manual"))
        {
            // A manual pause needs a person at the screen: the Background engine refuses the workflow before starting.
            site.Reset();
            var (passed, error) = await RunBackground(Flow("normal", new WorkflowStep { Kind = "manual", Label = "Sign in", TimeoutMs = 60000, DelayMs = 0 }, Submit()));
            Result("Background", "manual", "manual pause in an unattended run: refused before the run starts, nothing submitted", !passed && error.Contains("Manual pause", StringComparison.Ordinal) && site.Submits == 0 && Background().Processes == 0, Cut(error));
        }
        if (Wanted("timeline evidence"))
        {
            // A Background run leaves its unified timeline and a sanitised HAR next to its other evidence.
            site.Reset();
            var (passed, error) = await RunBackground(Policy(Flow("errors", Submit()), "warn"));
            var folder = Path.Combine(root, "runs", "run" + counter);
            var timeline = File.Exists(Path.Combine(folder, "timeline.txt")) ? File.ReadAllText(Path.Combine(folder, "timeline.txt")) : "";
            var har = File.Exists(Path.Combine(folder, "network.har")) ? File.ReadAllText(Path.Combine(folder, "network.har")) : "";
            var harOk = false; var entries = 0;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(har);
                var list = doc.RootElement.GetProperty("log").GetProperty("entries");
                entries = list.GetArrayLength();
                harOk = list.EnumerateArray().All(e => e.GetProperty("request").GetProperty("headers").GetArrayLength() == 0 && e.GetProperty("response").GetProperty("cookies").GetArrayLength() == 0)
                    && list.EnumerateArray().Any(e => e.GetProperty("request").GetProperty("url").GetString()!.Contains("/api/submit") && e.GetProperty("_step").GetString() == "Submit order");
            }
            catch (Exception) { }
            var timelineOk = timeline.Contains("Submit order (click) started") && timeline.Contains("Submit order (click) passed") && timeline.Contains("navigation") && timeline.Contains("page error") && timeline.Contains("/api/submit");
            Result("Background", "(all)", "timeline evidence: each run saves its unified timeline and a sanitised HAR (no headers, cookies or bodies)", passed && timelineOk && harOk,
                $"run {(passed ? "passed" : Cut(error))}; timeline {(timelineOk ? "complete" : "INCOMPLETE")} ({timeline.Split('\n').Length} lines); HAR {(harOk ? "valid and sanitised" : "INVALID")} ({entries} entries)");
        }
        await MappingSuite("Background", w => RunBackground(w));
        if (Wanted("process ownership"))
        {
            // Process 500 is this check's child (started at 200); the user's own Edge (started at 50, long before) still
            // names 500 as its parent because its real launcher exited and Windows reused the ID. It must not count.
            var table = new List<NetworkProbe.Proc> { new(500, 100, "chrome.exe"), new(600, 500, "chrome.exe"), new(700, 500, "msedge.exe"), new(800, 700, "msedge.exe") };
            var times = new Dictionary<int, long> { [100] = 10, [500] = 200, [600] = 300, [700] = 50, [800] = 60 };
            var found = NetworkProbe.DescendantsOf(table, 100, pid => times.TryGetValue(pid, out var t) ? t : null).Select(p => p.Id).OrderBy(i => i).ToList();
            var live = NetworkProbe.Descendants();
            var foreign = live.Where(p => p.Name.StartsWith("msedge", StringComparison.OrdinalIgnoreCase)).ToList();
            Result("Background", "lifecycle", "process ownership ignores reused process IDs: an older process naming our child as parent is not ours (never measured, never ended)", found.SequenceEqual(new[] { 500, 600 }) && foreign.Count == 0,
                $"synthetic tree → [{string.Join(",", found)}] (expected 500,600); Edge processes counted as ours on this PC now: {foreign.Count}");
        }
        if (Wanted("browser driver shutdown"))
        {
            // The bounded shutdown relies on locating Playwright's driver process (not public API): a Playwright update
            // that moves it must fail here, not silently lose the safety net.
            var session = await PlaywrightSession.StartAsync();
            var driver = PlaywrightSession.DriverOf(session.Playwright);
            var pid = driver?.Id ?? 0; var driverName = driver?.ProcessName ?? "";
            var clock = Stopwatch.StartNew();
            await session.DisposeAsync();
            var took = clock.Elapsed;
            var gone = pid != 0 && await Until(() => { try { return Process.GetProcessById(pid).HasExited; } catch (ArgumentException) { return true; } }, 10);
            Result("Background", "lifecycle", "browser driver shutdown: the driver process is located and stops within the limit", driver != null && gone && took < PlaywrightSession.ShutdownLimit + TimeSpan.FromSeconds(1),
                $"driver {(driver != null ? "found (" + driverName + ")" : "NOT FOUND")}; shutdown took {took.TotalSeconds:0.0} s; exited {gone}");
        }
        if (Wanted("accepted"))
        {
            // The server accepts the order (it counts it) but holds its answer; then the connection is lost or the
            // browser crashes. The run must fail, never repeat the order, and record it as uncertain (so no retry).
            foreach (var (fault, label) in new[] { ("offline", "connection was lost"), ("crash", "browser crashed") })
            {
                site.Reset();
                PlaywrightWorkflowRunner? runner = null;
                var run = RunBackground(Flow("accept-hold", Submit()), configure: r => runner = r);
                await Until(() => site.Submits >= 1, 30); await Task.Delay(300);
                if (fault == "offline") gateway.Block();
                else foreach (var v in NetworkProbe.Descendants().Where(p => p.Name.StartsWith("chrome", StringComparison.OrdinalIgnoreCase))) try { Process.GetProcessById(v.Id).Kill(); } catch (Exception) { }
                var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromMinutes(2))) == run;
                var (passed, error) = finished ? await run : (true, "HUNG");
                gateway.UseDirect();
                var committed = runner?.Ledger.Items.FirstOrDefault();
                await Until(() => Background().Processes == 0, 15);
                Result("Background", "click", $"the server accepted the order, then the {label}: the run fails, the order is NOT repeated, and it is recorded as uncertain (no automatic retry)",
                    finished && !passed && site.Submits == 1 && committed is { Uncertain: true }, $"orders {site.Submits}; recorded: {committed?.Evidence ?? "NOTHING"} (uncertain {committed?.Uncertain}); {Cut(error)}");
            }
        }
        if (Wanted("action safety"))
        {
            // Up to two attempts under the Server Worker's own rule (retry only while the copied ledger is empty), with
            // the worker's checkpoint file: after the order neither a retry nor a resume may happen.
            foreach (var (mode, scenario, label, selector, expected) in safetyCases)
            {
                safety.ResetOrders();
                var checkpoint = Path.Combine(root, "checkpoints", Guid.NewGuid().ToString("N") + ".json");
                var attempts = 0; var error = ""; var ledger = new ActionLedger(); var checkpointSaved = false;
                for (var attempt = 1; attempt <= 2; attempt++)
                {
                    attempts++;
                    PlaywrightWorkflowRunner? runner = null;
                    var watch = Task.Run(async () => { for (var i = 0; i < 400 && !checkpointSaved; i++) { checkpointSaved |= File.Exists(checkpoint); await Task.Delay(50); } });
                    var (passed, e) = await RunBackground(SafetyFlow(mode, label, selector), configure: r => runner = r, checkpoint: checkpoint);
                    await watch;
                    error = e;
                    ledger = new ActionLedger();
                    foreach (var item in runner!.Ledger.Items) ledger.Add(item);   // as BackgroundWorkerHost copies it
                    if (!ledger.Any) Info("Background observations: " + string.Join(" | ", runner.Observations.Requests().TakeLast(12).Select(r => $"{r.Method} {r.Url} type={r.ResourceType} page={r.Page} step={r.StepLabel ?? "-"} corr={r.CorrelationLevel} status={r.Status} {r.Failure}")) + " · console: " + string.Join(" | ", runner.Observations.ConsoleEntries().TakeLast(5).Select(c => c.Text)));
                    if (passed || ledger.Any) break;
                    await Task.Delay(500);
                }
                await Task.Delay(1000);   // a late order (popup, delayed image) has arrived by now
                var reason = ledger.RetryBlockedReason();
                var first = ledger.Items.OrderBy(i => i.StepNumber).FirstOrDefault();
                var left = File.Exists(checkpoint);
                if (safety.Orders != 1) Info("fixture requests: " + string.Join(" | ", safety.Log.TakeLast(14)));
                Result("Background", "click", $"action safety: {scenario}, then a later step fails: NOT retried, NOT resumed, the reason names step 5, exactly one order",
                    attempts == 1 && safety.Orders == 1 && reason.Contains($"step 5 '{label}'") && first?.Evidence.Contains(expected) == true && checkpointSaved && !left && Background().Processes == 0,
                    $"attempts {attempts}; orders {safety.Orders}; recorded: {first?.Evidence ?? "NOTHING"} (uncertain {first?.Uncertain}); checkpoint saved before {checkpointSaved}, left after {left}; reason: {Cut(reason)}; run: {Cut(error)}");
            }
        }
        if (Wanted("cross-origin"))
        {
            site.Reset();
            var step = Submit(); step.Context = new BrowserStepContext { Frames = ["#outer"] }; step.Candidates = [];
            var (passed, error) = await RunBackground(Flow("cross-origin", step));
            Result("Background", "click", "target inside a cross-origin frame (another website): submits exactly once", passed && site.Submits == 1, $"{(passed ? "passed" : Cut(error))}; submissions {site.Submits}");
        }
        if (Wanted("navigate proxy route interrupted"))
        {
            site.Reset();
            var blockedAt = DateTime.MaxValue;
            var run = RunBackground(Flow("normal", new WorkflowStep { Kind = "wait", Label = "wait", DelayMs = 9000, TimeoutMs = 10000 }, S("navigate", url: site.Url + "second", timeout: 5000)));
            await Task.Delay(1200); gateway.Block(); blockedAt = DateTime.UtcNow;
            var (passed, error) = await run;
            gateway.UseDirect();
            var leaked = site.Requests.Count(r => r.At > blockedAt && r.Target.Contains("/second"));
            Result("Background", "navigate", "proxy route interrupted mid-run: the step fails, nothing reaches the site another way", !passed && leaked == 0, $"requests after the block: {leaked}; {Cut(error)}");
        }

        // ---------------------------------------------------------------- Studio
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, Width = 1300, Height = 900 };
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30);
            var engine = window._engine;
            engine.Proxy.UseDirect();
            window._browserSettings.MouseMode = MouseModes.BrowserOnly;
            async Task<(bool, string)> RunStudio(Workflow w, CancellationToken ct = default)
            {
                try { await engine.NavigateAsync(w.StartUrl); await engine.ReplayAsync(w, new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, ct); return (true, ""); }
                catch (Exception ex) { return (false, ex.Message); }
            }
            foreach (var c in cases)
            {
                site.Reset();
                if (!c.StudioToo)
                {
                    // Background-only step types: the Studio must refuse the workflow before doing anything.
                    var (ran, refusal) = await RunStudio(c.Build(c.Mode));
                    Result("Studio", c.Kind, c.Scenario + " → Background-only type: refused before the run starts", !ran && refusal.Contains("background-only actions", StringComparison.Ordinal) && site.Submits == 0,
                        ran ? "RAN (should have been refused)" : Cut(refusal));
                    continue;
                }
                var (passed, error) = await RunStudio(c.Build(c.Mode));
                await Task.Delay(300);
                var good = Judge(c, passed, error, out var detail, c.StudioMention);
                Result("Studio", c.Kind, c.Scenario, good, detail);
            }
            {
                site.Reset();
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var clock = Stopwatch.StartNew();
                var (passed, _) = await RunStudio(Flow("normal", S("waitFor", "#never", timeout: 60000)), cancel.Token);
                Result("Studio", "waitFor", "cancellation during execution: stops promptly", !passed && clock.Elapsed < TimeSpan.FromSeconds(8), $"stopped after {clock.Elapsed.TotalSeconds:0.0} s");
            }
            await MappingSuite("Studio", w => RunStudio(w));
            if (Wanted("mapping picker"))
            {
                // The visual picker on a real page: one click on an item finds the repeated items, clicks inside it make the
                // fields; the resulting mapping then captures the records. No selector is typed.
                await engine.NavigateAsync(site.Url + "shop?v=1");
                await engine.ExecuteScriptAsync(Services.Mapping.MappingPicker.Script);
                async Task<List<Services.Mapping.MappingPicker.Pick>> Click(string mode, string target, string? rows = null)
                {
                    await engine.ExecuteScriptAsync($"window.__awMap.start({System.Text.Json.JsonSerializer.Serialize(mode)}{(rows != null ? ", " + System.Text.Json.JsonSerializer.Serialize(rows) : "")})");
                    await engine.ExecuteScriptAsync($"document.querySelector({System.Text.Json.JsonSerializer.Serialize(target)}).dispatchEvent(new MouseEvent('click', {{ bubbles: true, cancelable: true }})); 0");
                    var picks = Services.Mapping.MappingPicker.Parse(await engine.ExecuteScriptAsync("window.__awMap.take()"));
                    await engine.ExecuteScriptAsync("window.__awMap.stop()");
                    return picks;
                }
                var rowsPick = (await Click("records", "#products li:nth-child(2) .title")).FirstOrDefault();
                var fieldPicks = new List<Services.Mapping.MappingPicker.Pick>();
                foreach (var target in new[] { "#products li:first-child .sku", "#products li:first-child .title", "#products li:first-child .price" })
                    fieldPicks.AddRange(await Click("field", target, rowsPick?.Selector));
                var w = new Workflow { Name = "picked mapping", StartUrl = site.Url + "shop?v=1", ExecutionMode = "background" };
                w.Steps.Add(new WorkflowStep
                {
                    Kind = "dataFetch", Label = "Picked", TimeoutMs = 8000, DelayMs = 0,
                    Fetch = new() { Target = "fields", RowSelector = rowsPick?.Selector ?? "", Formats = { "json" }, OnInvalid = "skip",
                        Fields = fieldPicks.Where(f => f.Kind == "field").Select(f => new FetchField { Name = f.Name, Selector = f.Selector, Read = f.Read, Type = f.Name == "price" ? "number" : null, Transforms = f.Name == "price" ? ["number"] : ["trim"] }).ToList() }
                });
                var (passed, error) = await RunStudio(w);
                var rows = Services.RecordsDatabase.Load([new Services.RecordsDatabase.Workflow(w.Id, w.Name, [])]).Rows.Where(r => r.WorkflowId == w.Id).ToList();
                var good = rowsPick is { Kind: "rows", Count: 3 } && fieldPicks.Count == 3 && fieldPicks.All(f => f.Kind == "field" && f.Selector.StartsWith(":scope", StringComparison.Ordinal))
                    && fieldPicks.Select(f => f.Name).SequenceEqual(new[] { "sku", "title", "price" }) && passed && rows.Count == 2;
                Result("Studio", "dataFetch", "Information Mapping, visual picker: one click finds the 3 items, clicks inside one make the fields; the picked mapping captures the records (invalid one skipped)", good,
                    $"items: {rowsPick?.Kind} {rowsPick?.Count} '{rowsPick?.Selector}'; fields: {string.Join(", ", fieldPicks.Select(f => $"{f.Name}={f.Selector} ({f.Read}, '{f.Sample}')"))}; capture {(passed ? "passed" : Cut(error))}, records {rows.Count}/2");
            }
            if (Wanted("dialog"))
            {
                // Outside a run, a website dialog is shown in AutoWeaver's own window and the person's answer reaches the page.
                foreach (var accept in new[] { true, false })
                {
                    await engine.NavigateAsync(site.Url + "page?mode=normal");
                    await engine.ExecuteScriptAsync("setTimeout(() => document.getElementById('ask').click(), 50); 0");
                    Window? shown = null;
                    await Until(() => (shown = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.Title.EndsWith(" says", StringComparison.Ordinal) && w.IsVisible)) != null, 10);
                    if (shown != null) { if (accept) shown.DialogResult = true; else shown.Close(); }
                    var expected = accept ? "Confirmed" : "Declined"; var status = "";
                    var reached = false;
                    for (var i = 0; i < 50 && !reached; i++) { status = (await engine.ExecuteScriptAsync("document.getElementById('status').textContent")).Trim('"'); reached = status == expected; if (!reached) await Task.Delay(100); }
                    Result("Studio", "dialog", $"website confirmation outside a run, person chooses {(accept ? "OK" : "Cancel")}: shown by AutoWeaver, the answer reaches the page", shown != null && reached,
                        $"dialog {(shown != null ? "shown (\"" + shown.Title + "\")" : "NOT SHOWN")}; page status \"{status}\"");
                }
            }
            if (Wanted("manual"))
            {
                // A manual pause waits for a person; stopping the run must end it promptly and run nothing after it.
                site.Reset();
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var clock = Stopwatch.StartNew();
                var (passed, error) = await RunStudio(Flow("normal", new WorkflowStep { Kind = "manual", Label = "Sign in", TimeoutMs = 60000, DelayMs = 0 }, Submit()), cancel.Token);
                Result("Studio", "manual", "manual pause stopped by the user: ends promptly, nothing after it runs", !passed && clock.Elapsed < TimeSpan.FromSeconds(8) && site.Submits == 0, $"stopped after {clock.Elapsed.TotalSeconds:0.0} s; submissions {site.Submits}; {Cut(error)}");
            }
            if (Wanted("waitFor browser crash"))
            {
                site.Reset();
                var studioLog = new List<string>(); void Collect(string line) { lock (studioLog) studioLog.Add($"{DateTime.Now:HH:mm:ss.fff} {line}"); }
                engine.Log += Collect;
                await engine.NavigateAsync(site.Url + "page?mode=normal");
                var run = RunStudio(Flow("normal", S("waitFor", "#never", timeout: 30000)));
                await Task.Delay(1500);
                var victims = NetworkProbe.Descendants().Where(p => p.Name.StartsWith("msedgewebview2", StringComparison.OrdinalIgnoreCase)).ToList();
                var clock = Stopwatch.StartNew();
                BrowserCrashGuard.Trace($"harness: killing {victims.Count}");
                foreach (var v in victims) try { Process.GetProcessById(v.Id).Kill(); } catch (Exception) { }
                BrowserCrashGuard.Trace("harness: killed; awaiting run");
                var ended = await Task.WhenAny(run, Task.Delay(TimeSpan.FromMinutes(2))) == run;
                BrowserCrashGuard.Trace("harness: run ended " + ended);
                engine.Log -= Collect;
                if (!ended) { Info("Studio crash case log: " + string.Join(" | ", studioLog.TakeLast(15))); Result("Studio", "waitFor", "browser crash mid-step", false, "HUNG: the run did not end within 2 minutes"); }
                var (passed, error) = ended ? await run : (true, "HUNG");
                var after = clock.Elapsed;
                window._checksLease?.Dispose(); window._checksLease = null;
                await window.ClosePageAsync();
                var releasedAfterCrash = await Until(() => Studio().Processes == 0 && window.StudioLifecycle.State is BrowserLifecycleState.Stopped, 15);
                // The next operation takes a lease, as every Studio action does: a new browser must start and work.
                window._checksLease = await window.StudioLeaseAsync("checks after a crash");
                site.Reset();
                var (again, againError) = await RunStudio(Flow("normal", Submit()));
                againError += releasedAfterCrash ? "" : " (the crashed browser was not released)";
                Result("Studio", "waitFor", "browser crash mid-step: the run fails promptly, the next run starts a new browser and works",
                    !passed && after < TimeSpan.FromSeconds(20) && again && site.Submits == 1, $"killed {victims.Count} process(es); run ended {after.TotalSeconds:0.0} s later: {Cut(error)}; next run {(again ? "passed" : Cut(againError))}");
            }
            if (Wanted("cross-origin"))
            {
                // The Studio works only inside frames of the same website: it must refuse clearly, never click elsewhere.
                site.Reset();
                var step = Submit(); step.Context = new BrowserStepContext { Frames = ["#outer"] }; step.Candidates = [];
                var (passed, error) = await RunStudio(Flow("cross-origin", step));
                Result("Studio", "click", "target inside a cross-origin frame: refused with a clear reason (the Background engine can do it), nothing submitted",
                    !passed && site.Submits == 0 && error.Contains("another website", StringComparison.OrdinalIgnoreCase), $"submissions {site.Submits}; {Cut(error)}");
            }
            if (Wanted("responsive"))
            {
                // A narrow window: the page's mobile layout hides the recorded button and shows its mobile twin.
                var width = window.Width; window.Width = 820; window.UpdateLayout(); await Task.Delay(800);
                try
                {
                    site.Reset();
                    var (passed, error) = await RunStudio(Flow("responsive", Submit()));
                    var viewport = (await engine.ExecuteScriptAsync("innerWidth")).Trim('"');
                    Result("Studio", "click", $"responsive page in a narrow window (viewport {viewport} px: the recorded button is hidden, its mobile twin shown): submits exactly once", passed && site.Submits == 1,
                        $"{(passed ? "passed" : Cut(error))}; submissions {site.Submits}");
                }
                finally { window.Width = width; window.UpdateLayout(); await Task.Delay(500); }
            }
            if (Wanted("accepted"))
            {
                site.Reset();
                var run = RunStudio(Flow("accept-hold", Submit()));
                await Until(() => site.Submits >= 1, 30); await Task.Delay(300);
                engine.Proxy.Block();
                var (passed, error) = await run;
                engine.Proxy.UseDirect();
                var committed = engine.Ledger.Items.FirstOrDefault();
                if (committed == null) Info("Studio observations: " + string.Join(" | ", engine.Observations.Requests().TakeLast(8).Select(r => $"{r.Method} {r.Url} type={r.ResourceType} step={r.StepLabel ?? "-"} corr={r.CorrelationLevel} status={r.Status} outcome={r.Outcome}")));
                Result("Studio", "click", "the server accepted the order, then the connection was lost: the run fails, the order is NOT repeated, and it is recorded as uncertain (no automatic retry)",
                    !passed && site.Submits == 1 && committed is { Uncertain: true }, $"orders {site.Submits}; recorded: {committed?.Evidence ?? "NOTHING"}; {Cut(error)}");
            }
            if (Wanted("action safety"))
            {
                // Up to two attempts under the Studio's scheduled-run rule (MainWindow.RunVpn: retry only while the
                // engine's ledger is empty). The Studio refuses popups (it pauses for the person): the popup case expects
                // no order at all, so a retry is harmless there and allowed.
                foreach (var (mode, scenario, label, selector, expected) in safetyCases)
                {
                    safety.ResetOrders();
                    var refused = 0;
                    void Watch(string line) { if (line.Contains("requested a popup", StringComparison.Ordinal)) { Interlocked.Increment(ref refused); _ = window.Dispatcher.BeginInvoke(new Action(() => engine.Resume())); } }
                    engine.Log += Watch;
                    var attempts = 0; var error = "";
                    try
                    {
                        for (var attempt = 1; attempt <= 2; attempt++)
                        {
                            attempts++;
                            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                            var (passed, e) = await RunStudio(SafetyFlow(mode, label, selector), cancel.Token);
                            error = e;
                            if (passed || engine.Ledger.Any) break;
                            await Task.Delay(500);
                        }
                    }
                    finally { engine.Log -= Watch; }
                    await Task.Delay(1000);
                    var reason = engine.Ledger.RetryBlockedReason();
                    var first = engine.Ledger.Items.OrderBy(i => i.StepNumber).FirstOrDefault();
                    if (mode == "popup")
                        Result("Studio", "click", $"action safety: {scenario}: the Studio refuses the popup (never opened), so nothing is ordered; the run stops for the person and a retry is harmless",
                            refused >= 1 && safety.Orders == 0 && first == null, $"popups refused {refused}; attempts {attempts}; orders {safety.Orders}; recorded: {first?.Evidence ?? "nothing"}; run: {Cut(error)}");
                    else
                        Result("Studio", "click", $"action safety: {scenario}, then a later step fails: NOT retried, the reason names step 5, exactly one order",
                            attempts == 1 && safety.Orders == 1 && reason.Contains($"step 5 '{label}'") && first?.Evidence.Contains(expected) == true,
                            $"attempts {attempts}; orders {safety.Orders}; recorded: {first?.Evidence ?? "NOTHING"} (uncertain {first?.Uncertain}); reason: {Cut(reason)}; run: {Cut(error)}");
                    if (first == null && mode != "popup") Info("Studio observations: " + string.Join(" | ", engine.Observations.Requests().TakeLast(10).Select(r => $"{r.Method} {r.Url} type={r.ResourceType} step={r.StepLabel ?? "-"} corr={r.CorrelationLevel} msgs={r.Messages}")));
                }
            }
            {
                site.Reset();
                var run = RunStudio(Flow("normal", new WorkflowStep { Kind = "wait", Label = "wait", DelayMs = 9000, TimeoutMs = 10000 }, S("navigate", url: site.Url + "second", timeout: 5000)));
                await Task.Delay(1200); engine.Proxy.Block(); var blockedAt = DateTime.UtcNow;
                var (passed, error) = await run;
                engine.Proxy.UseDirect();
                var leaked = site.Requests.Count(r => r.At > blockedAt && r.Target.Contains("/second"));
                Result("Studio", "navigate", "proxy route interrupted mid-run: the step fails, nothing reaches the site another way", !passed && leaked == 0, $"requests after the block: {leaked}; {Cut(error)}");
            }
            window._checksLease?.Dispose(); window._checksLease = null;
            await window.ClosePageAsync();
            var released = await Until(() => Studio().Processes == 0, 20);
            Result("Studio", "(all)", "resource cleanup: after all cases (including failures and a crash) the browser is released", released, $"Studio browser processes {Studio().Processes}");
        }
        catch (Exception ex) { Result("Studio", "(all)", "Studio cases could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        finally { window.Close(); }

        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}");
        await File.WriteAllLinesAsync(file, lines);
    }
}
