using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using static AutoWeaver.Services.MonitoringChecks;

namespace AutoWeaver;

public partial class MainWindow
{
    /// <summary>
    /// The Website Monitoring &amp; Automation checks in the Studio (WebView2): the same steps and the same loopback test
    /// server as the Background check, driven by the Studio's own engine. Test process; nothing leaves this computer.
    /// </summary>
    /// <summary>How often a check had to retry an aborted first load (Studio check, and the start-up load in check mode).</summary>
    internal static int FirstLoadRetries;
    internal static readonly List<string> RetryDetails = new();

    internal static async Task CheckMonitoringStudioAsync(string file)
    {
        const string engineName = "Studio (WebView2)";
        var lines = new List<string>(); var ok = true;
        void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {engineName} · {name} · {detail}"); File.WriteAllLines(file, lines); }
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        await using var site = new TestSite();
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(30);
            if (!window._ready) throw new InvalidOperationException("The studio did not start.");
            var engine = window._engine;
            engine.Proxy.UseDirect();   // the local test server only
            async Task<(bool Ok, Dictionary<string, string> Vars, string Error, List<string> Log)> Run(Workflow flow)
            {
                var log = new List<string>(); void Add(string line) => log.Add(line);
                engine.Log += Add;
                var options = new ReplayOptions { UseWindowsCursor = false, Speed = 3 };
                try
                {
                    // The Studio window opens the start page before a replay; a load the test server aborted is retried once.
                    try { await engine.NavigateAsync(flow.StartUrl); }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("ConnectionAborted", StringComparison.Ordinal)) { log.Add("(test) first load aborted; retried"); FirstLoadRetries++; RetryDetails.Add($"{flow.StartUrl} (page before: {engine.CurrentUrl})"); await Task.Delay(500); await engine.NavigateAsync(flow.StartUrl); }
                    await engine.ReplayAsync(flow, options, CancellationToken.None); return (true, new(options.Variables), "", log);
                }
                catch (Exception ex) { return (false, new(options.Variables), ex.Message, log); }
                finally { engine.Log -= Add; }
            }
            async Task Check(string name, Func<Task<(bool, string)>> body)
            {
                try { var (pass, detail) = await body(); Result(name, pass, detail); }
                catch (Exception ex) { Result(name, false, ex.GetType().Name + ": " + ex.Message); }
            }

            await Check("IF / ELSE IF / ELSE with AND, OR, NOT and a called group", async () =>
            {
                site.Price = "£89.99";
                var cheap = Group("Cheap"); var flow = Flow(site.Url + "price"); flow.Groups.Add(cheap);
                flow.Steps.Add(Extract("#price", "price"));
                flow.Steps.Add(Condition(new()
                {
                    Branches = { new() { When = And(Rule("{{price}}", "lt", "100", "price"), Not(Rule("{{price}}", "eq", "0", "price"))), Then = new() { Type = "runGroup", Target = cheap.Id } },
                                 new() { When = Rule("{{price}}", "lt", "200", "price"), Then = new() { Type = "next", Set = { new() { Name = "branch", Value = "elseif" } } } } },
                    Else = new() { Type = "next", Set = { new() { Name = "branch", Value = "else" } } },
                }));
                flow.Steps.Add(Set("after", "yes"));
                flow.Steps.Add(InGroup(Set("branch", "cheap-group"), cheap));
                var r = await Run(flow);
                site.Price = "£150.00"; var r2 = await Run(Clone(flow));
                return (r.Ok && r.Vars.GetValueOrDefault("branch") == "cheap-group" && r.Vars.GetValueOrDefault("after") == "yes" && r2.Vars.GetValueOrDefault("branch") == "elseif"
                        && r.Log.Any(l => l.StartsWith("Conditions in this run (1 evaluated)")) && r.Log.Any(l => l.Contains("Values they used") && l.Contains("price = ")) && r.Log.Any(l => l.Contains("IF branch → ")),
                    $"£89.99 → {r.Vars.GetValueOrDefault("branch")}; £150 → {r2.Vars.GetValueOrDefault("branch")} {r.Error}{r2.Error} · end-of-run summary: " + string.Join(" | ", r.Log.SkipWhile(l => !l.StartsWith("Conditions in this run")).Take(3)));
            });
            await Check("Skip group, stop successfully, element conditions", async () =>
            {
                var g = Group("Skipped"); var flow = Flow(site.Url + "price"); flow.Groups.Add(g);
                flow.Steps.Add(Condition(new() { Branches = { new() { When = And(Element("#buy", "visible"), Element("#nope", "notExists")), Then = new() { Type = "skipGroup", Target = g.Id } } } }));
                flow.Steps.Add(InGroup(Set("in_group", "ran"), g));
                flow.Steps.Add(Set("seen", "yes"));
                flow.Steps.Add(Condition(Always(new() { Type = "stop" })));
                flow.Steps.Add(Set("after_stop", "ran"));
                var r = await Run(flow);
                return (r.Ok && !r.Vars.ContainsKey("in_group") && r.Vars.GetValueOrDefault("seen") == "yes" && !r.Vars.ContainsKey("after_stop"), $"vars {string.Join(",", r.Vars.Keys)} {r.Error}");
            });

            var monitor = Flow(site.Url + "price"); monitor.Name = "Product Price Monitor (Studio)";
            var detect = new WorkflowStep
            {
                Kind = "changeDetect", Label = "Product price", Selector = "#price", TimeoutMs = 5000, DelayMs = 0,
                Change = new() { Target = "element", Detect = "price", CompareWith = "previous", Rule = "decreased", Alert = new() { Url = site.Url + "api/alert", MaxAttempts = 1, TimeoutMs = 5000 },
                    WhenChanged = new() { Type = "next", Set = { new() { Name = "outcome", Value = "changed {{change.difference}}" } } }, WhenUnchanged = new() { Type = "next", Set = { new() { Name = "outcome", Value = "unchanged" } } } }
            };
            monitor.Steps.Add(detect);
            await Check("Change Detection: baseline, price decrease with alert, no duplicate alert", async () =>
            {
                site.AlertLog.Clear(); site.Price = "£129.99";
                var a = await Run(monitor); site.Price = "£119.99";
                var b = await Run(monitor); var c = await Run(monitor);
                return (a.Ok && b.Ok && c.Ok && a.Vars.GetValueOrDefault("outcome") == "unchanged" && b.Vars.GetValueOrDefault("outcome") == "changed -10.00" && c.Vars.GetValueOrDefault("outcome") == "unchanged" && site.Alerts.Count == 1,
                    $"first {a.Vars.GetValueOrDefault("outcome")}; then {b.Vars.GetValueOrDefault("outcome")}; again {c.Vars.GetValueOrDefault("outcome")}; alerts {site.Alerts.Count} {a.Error}{b.Error}{c.Error}");
            });
            await Check("Change Detection: page target ignores timestamps and excluded regions", async () =>
            {
                var page = Flow(site.Url + "price");
                page.Steps.Add(new WorkflowStep { Kind = "changeDetect", Label = "Page", TimeoutMs = 5000, DelayMs = 0, Change = new() { Target = "page", Detect = "page", CompareWith = "baseline", ExcludeSelectors = { "#ad" } } });
                page.Steps.Add(Set("type", "{{change.changeType}}"));
                site.Price = "£60.00"; await Run(page); site.Stamp++; site.Ad++;
                var same = await Run(page); site.Price = "£61.00"; var diff = await Run(page);
                return (same.Vars.GetValueOrDefault("type") == "unchanged" && diff.Vars.GetValueOrDefault("type") == "changed", $"{same.Vars.GetValueOrDefault("type")} / {diff.Vars.GetValueOrDefault("type")} {same.Error}{diff.Error}");
            });
            await Check("Page Archiving: text, HTML, JSON, CSV, full-page screenshot, MHTML and PDF", async () =>
            {
                var flow = Flow(site.Url + "price");
                flow.Steps.Add(new WorkflowStep { Kind = "dataFetch", Label = "Archive", TimeoutMs = 10000, DelayMs = 0, Fetch = new() { Target = "page", Formats = { "html", "json", "csv", "screenshot", "mhtml", "pdf" } } });
                flow.Steps.Add(Set("dir", "{{fetch.directory}}"));
                site.Price = "£78.00";
                var r = await Run(flow);
                var dir = r.Vars.GetValueOrDefault("dir") ?? "";
                var files = Directory.Exists(dir) ? Directory.GetFiles(dir).Select(Path.GetFileName).ToList() : [];
                var mhtml = files.Contains("snapshot.mhtml") ? File.ReadAllText(Path.Combine(dir, "snapshot.mhtml")) : "";
                var pdf = files.Contains("page.pdf") ? File.ReadAllBytes(Path.Combine(dir, "page.pdf")) : [];
                return (r.Ok && files.Count >= 8 && mhtml.Contains("multipart/related") && mhtml.Contains("78.00") && pdf.Length > 1000 && Encoding.ASCII.GetString(pdf, 0, 4) == "%PDF",
                    $"{files.Count} files; MHTML multipart with page text {mhtml.Contains("multipart/related") && mhtml.Contains("78.00")}; PDF {pdf.Length:N0} bytes {r.Error}");
            });
            await Check("Information Mapping + Content Discovery: next page and Load More; table", async () =>
            {
                WorkflowStep Fields(string mode, string selector, int max) => new() { Kind = "dataFetch", Label = "List", TimeoutMs = 10000, DelayMs = 0, Fetch = new()
                { Target = "fields", RowSelector = ".item", Formats = { "json" }, Fields = { new() { Name = "name", Selector = ".name" } }, Discovery = new() { Mode = mode, Selector = selector, MaxPages = max, WaitMs = 400 } } };
                var pages = Flow(site.Url + "products?page=1"); pages.Steps.Add(Fields("nextPage", "#next", 5)); pages.Steps.Add(Set("count", "{{fetch.count}}"));
                var more = Flow(site.Url + "more"); more.Steps.Add(Fields("loadMore", "#load-more", 10)); more.Steps.Add(Set("count", "{{fetch.count}}"));
                var table = Flow(site.Url + "table"); table.Steps.Add(new WorkflowStep { Kind = "dataFetch", Label = "Table", Selector = "#sales", TimeoutMs = 5000, DelayMs = 0, Fetch = new() { Target = "table", Formats = { "json" } } }); table.Steps.Add(Set("count", "{{fetch.count}}"));
                var a = await Run(pages); var b = await Run(more); var c = await Run(table);
                return (a.Vars.GetValueOrDefault("count") == "12" && b.Vars.GetValueOrDefault("count") == "12" && c.Vars.GetValueOrDefault("count") == "3",
                    $"3 pages → {a.Vars.GetValueOrDefault("count")}; load more → {b.Vars.GetValueOrDefault("count")}; table rows → {c.Vars.GetValueOrDefault("count")} {a.Error}{b.Error}{c.Error}");
            });
            await Check("Report Automation: Generate → Download now (no Save As dialog), Blob download with verified upload", async () =>
            {
                site.UploadLog.Clear();
                var flow = Flow(site.Url + "report");
                flow.Steps.Add(new WorkflowStep { Kind = "click", Label = "Generate report", Selector = "#generate", TimeoutMs = 5000, DelayMs = 0 });
                flow.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "Download now", Selector = "#status a", TimeoutMs = 10000, DelayMs = 0, Download = new() { FileName = "Report_{date}.{ext}", AllowedExtensions = { "csv" } } });
                flow.Steps.Add(Set("path", "{{download.filePath}}"));
                flow.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "Save as CSV", Selector = "#blob", TimeoutMs = 10000, DelayMs = 0, Download = new() { Upload = new() { Url = site.Url + "api/upload", MaxAttempts = 1 } } });
                flow.Steps.Add(Set("uploaded", "{{download.uploaded}}"));
                var r = await Run(flow);
                var path = r.Vars.GetValueOrDefault("path") ?? "";
                return (r.Ok && File.Exists(path) && File.ReadAllText(path).StartsWith("region,sales") && r.Vars.GetValueOrDefault("uploaded") == "true" && site.Uploads.Any(u => u.Contains("blob,report")),
                    $"{Path.GetFileName(path)}; Blob upload confirmed {r.Vars.GetValueOrDefault("uploaded")} {r.Error}");
            });
            await Check("API Request drives a condition; continue on error", async () =>
            {
                var flow = Flow(site.Url + "report");
                flow.Steps.Add(new WorkflowStep { Kind = "apiRequest", Label = "Read stock", TimeoutMs = 5000, DelayMs = 0, Api = new() { Target = new() { Url = site.Url + "api/data", Method = "GET", MaxAttempts = 1 } } });
                flow.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "No download", Selector = "#nothing", TimeoutMs = 5000, DelayMs = 0, ContinueOnError = true, Download = new() { StartTimeoutMs = 1500 } });
                flow.Steps.Add(Condition(new() { Branches = { new() { When = And(Rule("{{api.body.price}}", "lt", "50", "number"), Rule("{{download.completed}}", "isFalse", "", "boolean")), Then = new() { Type = "next", Set = { new() { Name = "ok", Value = "yes" } } } } } }));
                var r = await Run(flow);
                return (r.Ok && r.Vars.GetValueOrDefault("ok") == "yes", r.Error);
            });
            await Check("AI Agent step in the Studio: generated text (stand-in model) is typed into a real field and verified; nothing but the chosen input is sent", async () =>
            {
                var agent = new AiAgent { Name = "Studio check agent", Provider = "openai-compatible", Endpoint = "http://127.0.0.1:1/v1", Model = "stand-in" };
                new AiAgentStore().Save(new AiAgentSettings { Agents = { agent }, DefaultAgentId = agent.Id });
                var echo = new AiUnitChecks.EchoProvider();
                WorkflowStepExecutor.ProviderForChecks = echo;
                try
                {
                    var flow = Flow(site.Url + "frame-deep");
                    flow.Steps.Add(new WorkflowStep { Kind = "setVariable", Label = "product", DelayMs = 0, Assign = new() { new() { Name = "product", Value = "Green teapot", Type = "text" } } });
                    flow.Steps.Add(new WorkflowStep { Kind = "aiAgent", Label = "Describe", Selector = "#deepInput", TimeoutMs = 5000, DelayMs = 0, Ai = new() { Task = "text", Prompt = "Describe the product.", InputVariables = { "product" }, Then = "fill" } });
                    flow.Steps.Add(new WorkflowStep { Kind = "extract", Label = "Read echo", Selector = "#echo", Value = "typed", TimeoutMs = 5000, DelayMs = 0 });
                    var r = await Run(flow);
                    var sent = echo.Users.FirstOrDefault() ?? "";
                    return (r.Ok && r.Vars.GetValueOrDefault("typed") == "Generated: Green teapot" && echo.Users.Count == 1 && !sent.Contains("<page"),
                        $"page received '{r.Vars.GetValueOrDefault("typed")}'; requests {echo.Users.Count}; page text sent {sent.Contains("<page")} {r.Error}");
                }
                finally { WorkflowStepExecutor.ProviderForChecks = null; }
            });
            await Check("Studio through an authenticated SOCKS5 proxy (local bridge): page, data, and the site name never resolved locally", async () =>
            {
                using var proxy = new NetworkProfileChecks.TestProxy("socks5", "studio-user", "studio-pass", new Uri(site.Url).Port);
                engine.Proxy.UseUpstream(new("socks5", "127.0.0.1", proxy.Port, "studio-user", "studio-pass"));
                try
                {
                    var flow = Flow($"http://{NetworkProfileChecks.TargetName}:{new Uri(site.Url).Port}/price");
                    flow.Steps.Add(Extract("#price", "price"));
                    var r = await Run(flow);
                    return (r.Ok && r.Vars.GetValueOrDefault("price") == site.Price && proxy.Targets.Contains(NetworkProfileChecks.TargetName), $"price {r.Vars.GetValueOrDefault("price")}; proxy asked for {string.Join(",", proxy.Targets.Distinct())} {r.Error}");
                }
                finally { engine.Proxy.UseDirect(); }
            });
            await Check("Report Automation: downloads that open a new window (a link to a new tab; a script-opened window) are saved without any dialog", async () =>
            {
                var folder = Path.Combine(Path.GetTempPath(), "aw-popup-dl-" + Guid.NewGuid().ToString("N")[..8]);
                var flow = Flow(site.Url + "popup-report");
                flow.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "New tab", Selector = "#newtab", TimeoutMs = 10000, DelayMs = 0, Download = new() { Folder = folder, FileName = "tab.{ext}", AllowedExtensions = { "csv" } } });
                flow.Steps.Add(Set("tab", "{{download.filePath}}"));
                flow.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "New window", Selector = "#popjs", TimeoutMs = 10000, DelayMs = 0, Download = new() { Folder = folder, FileName = "window.{ext}", AllowedExtensions = { "csv" } } });
                flow.Steps.Add(Set("window", "{{download.filePath}}"));
                var r = await Run(flow);
                var tab = r.Vars.GetValueOrDefault("tab") ?? ""; var window = r.Vars.GetValueOrDefault("window") ?? "";
                var ok = r.Ok && File.Exists(tab) && File.Exists(window) && File.ReadAllText(tab).StartsWith("region,sales") && File.ReadAllText(window).StartsWith("region,sales");
                try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { }
                return (ok, $"new tab → {Path.GetFileName(tab)}; script window → {Path.GetFileName(window)} {r.Error}");
            });
            await Check("Visual Change Detection: an excluded advert and a tiny change are not reported; a real change is, with a difference image (element and whole page)", async () =>
            {
                site.VisualColor = "#3366cc"; site.VisualDot = false;
                Workflow Make(string target)
                {
                    var flow = Flow(site.Url + "visual");
                    flow.Steps.Add(new WorkflowStep { Kind = "changeDetect", Label = "Look of the panel", Selector = target == "element" ? "#panel" : "", TimeoutMs = 8000, DelayMs = 0,
                        Change = new() { Target = target, Detect = "visual", ExcludeSelectors = { "#ad" }, VisualSensitivity = 0.5, VisualTolerance = 32 } });
                    flow.Steps.Add(Set("detected", "{{change.detected}}")); flow.Steps.Add(Set("pct", "{{change.percentChange}}"));
                    return flow;
                }
                var lines = new List<string>(); var ok = true;
                foreach (var target in new[] { "element", "page" })
                {
                    site.VisualColor = "#3366cc"; site.VisualDot = false;
                    var flow = Make(target);
                    var r1 = await Run(Clone(flow));                        // baseline
                    var r2 = await Run(Clone(flow));                        // only the excluded advert differs
                    site.VisualDot = true; var r3 = await Run(Clone(flow)); // 9 pixels: below 0.5 %
                    site.VisualColor = "#cc3333"; var r4 = await Run(Clone(flow));
                    var folder = VisualChange.FolderFor(flow.Id, flow.Steps[0].Id);
                    var diffs = Directory.Exists(folder) ? Directory.GetFiles(folder, "diff-*.png").Length : 0;
                    var pass = r1.Ok && r2.Ok && r3.Ok && r4.Ok && r2.Vars.GetValueOrDefault("detected") == "false" && r3.Vars.GetValueOrDefault("detected") == "false" && r4.Vars.GetValueOrDefault("detected") == "true" && diffs >= 1;
                    ok &= pass;
                    lines.Add($"{target}: advert only → {r2.Vars.GetValueOrDefault("detected")} ({r2.Vars.GetValueOrDefault("pct")}%), tiny dot → {r3.Vars.GetValueOrDefault("detected")} ({r3.Vars.GetValueOrDefault("pct")}%), colour → {r4.Vars.GetValueOrDefault("detected")} ({r4.Vars.GetValueOrDefault("pct")}%), difference images {diffs} {r1.Error}{r2.Error}{r3.Error}{r4.Error}");
                }
                return (ok, string.Join("; ", lines));
            });
            await Check("Visual Change Detection across engines: set up and first run in the Studio, then scheduled in the Background engine (each engine keeps its own baseline)", async () =>
            {
                site.VisualColor = "#3366cc"; site.VisualDot = false;
                var flow = Flow(site.Url + "visual");
                flow.Steps.Add(new WorkflowStep { Kind = "changeDetect", Label = "Look of the panel", Selector = "#panel", TimeoutMs = 8000, DelayMs = 0,
                    Change = new() { Target = "element", Detect = "visual", ExcludeSelectors = { "#ad" }, VisualSensitivity = 0.5, VisualTolerance = 32 } });
                flow.Steps.Add(Set("detected", "{{change.detected}}")); flow.Steps.Add(Set("type", "{{change.changeType}}")); flow.Steps.Add(Set("engineFirst", "{{change.engineFirstRun}}"));
                // The Background (Patchright) engine, as a scheduled run would use it (same workflow and step IDs).
                using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseDirect();
                var bgRoot = Path.Combine(Path.GetTempPath(), "aw-visual-bg-" + Guid.NewGuid().ToString("N")[..8]);
                async Task<(bool Ok, Dictionary<string, string> Vars, string Error)> Background(Workflow w)
                {
                    var vars = new Dictionary<string, string>(); var runner = new PlaywrightWorkflowRunner(); runner.Log += line => { if (line.StartsWith("WARNING: visual monitor")) vars["__warning"] = line; };
                    try
                    {
                        await runner.RunAsync(w, new() { UseWindowsCursor = false, Speed = 3 }, new() { ProfileDirectory = Path.Combine(bgRoot, "p" + Guid.NewGuid().ToString("N")[..6]), ArtifactsDirectory = Path.Combine(bgRoot, "r"),
                            ProxyServer = gateway.ProxyUri, Headless = true, CompletedVariables = v => { foreach (var (k, value) in v) vars[k] = value; } }, CancellationToken.None);
                        return (true, vars, "");
                    }
                    catch (Exception ex) { return (false, vars, ex.Message); }
                }
                async Task<(bool Ok, Dictionary<string, string> Vars, string Error)> Studio(Workflow w) { var r = await Run(w); return (r.Ok, r.Vars, r.Error); }
                var s1 = await Studio(Clone(flow));          // Studio: its baseline
                var b1 = await Background(Clone(flow));   // Background: its own baseline, never compared with the Studio's screenshot
                var b2 = await Background(Clone(flow));   // Background again: unchanged
                var s2 = await Studio(Clone(flow));          // Studio again: compared with the Studio's own capture
                site.VisualColor = "#cc3333";
                var b3 = await Background(Clone(flow));   // a real change, seen by the scheduled engine
                var s3 = await Studio(Clone(flow));          // and by the Studio
                site.VisualColor = "#3366cc";
                var record = new ChangeDetectionStore().Load(flow.Id, flow.Steps[0].Id);
                var engines = record?.VisualBaselines.Keys.ToList() ?? [];
                string D((bool Ok, Dictionary<string, string> Vars, string Error) r) => $"{r.Vars.GetValueOrDefault("detected")}/{r.Vars.GetValueOrDefault("type")}{(r.Ok ? "" : " " + r.Error)}";
                var ok = s1.Ok && b1.Ok && b2.Ok && s2.Ok && b3.Ok && s3.Ok
                    && b1.Vars.GetValueOrDefault("detected") == "false" && b2.Vars.GetValueOrDefault("detected") == "false" && s2.Vars.GetValueOrDefault("detected") == "false"
                    && b3.Vars.GetValueOrDefault("detected") == "true" && s3.Vars.GetValueOrDefault("detected") == "true" && engines.Count == 2
                    // The gap is stated: the first Background run says a change since the Studio baseline cannot be detected.
                    && b1.Vars.GetValueOrDefault("engineFirst") == "true" && b2.Vars.GetValueOrDefault("engineFirst") == "false" && (b1.Vars.GetValueOrDefault("__warning") ?? "").Contains("cannot be detected by this run");
                return (ok, $"first Background run warned: \"{(b1.Vars.GetValueOrDefault("__warning") ?? "(none)")[..Math.Min(160, (b1.Vars.GetValueOrDefault("__warning") ?? "(none)").Length)]}…\"; Studio first {D(s1)}; Background first {D(b1)}; Background again {D(b2)}; Studio again {D(s2)}; colour changed → Background {D(b3)}, Studio {D(s3)}; baselines kept for: {string.Join(", ", engines)}");
            });
            await Check("Frames: click, fill and read inside a same-origin frame and a frame nested in it", async () =>
            {
                WorkflowStep In(WorkflowStep s, params string[] frames) { s.Context.Frames = frames.ToList(); return s; }
                var flow = Flow(site.Url + "frames");
                flow.Steps.Add(In(new WorkflowStep { Kind = "click", Label = "Press", Selector = "#press", TimeoutMs = 8000, DelayMs = 0 }, "#inner"));
                flow.Steps.Add(In(new WorkflowStep { Kind = "fill", Label = "Name", Selector = "#name", Value = "Ada", TimeoutMs = 8000, DelayMs = 0 }, "#inner"));
                flow.Steps.Add(In(new WorkflowStep { Kind = "fill", Label = "Deep", Selector = "#deepInput", Value = "Deep", TimeoutMs = 8000, DelayMs = 0 }, "#inner", "#deep"));
                flow.Steps.Add(In(Extract("#status", "status"), "#inner"));
                flow.Steps.Add(In(Extract("#echo", "echo"), "#inner", "#deep"));
                var r = await Run(flow);
                return (r.Ok && r.Vars.GetValueOrDefault("status") == "pressed" && r.Vars.GetValueOrDefault("echo") == "Deep", $"status '{r.Vars.GetValueOrDefault("status")}', nested echo '{r.Vars.GetValueOrDefault("echo")}' {r.Error}");
            });
            await Check("Frames: a target far down inside a frame is scrolled to and clicked (scroll-to-find)", async () =>
            {
                WorkflowStep In(WorkflowStep s, params string[] frames) { s.Context.Frames = frames.ToList(); return s; }
                var flow = Flow(site.Url + "frames");
                flow.Steps.Add(In(new WorkflowStep { Kind = "click", Label = "Far", Selector = "#far", TimeoutMs = 15000, DelayMs = 0 }, "#inner"));
                flow.Steps.Add(In(Extract("#farStatus", "far"), "#inner"));
                var r = await Run(flow);
                return (r.Ok && r.Vars.GetValueOrDefault("far") == "far pressed", $"'{r.Vars.GetValueOrDefault("far")}' {r.Error}");
            });
            await Check("Frames: Change Detection and Data Fetch read inside a frame", async () =>
            {
                site.Price = "£42.00";
                var flow = Flow(site.Url + "frames");
                var watch = new WorkflowStep { Kind = "changeDetect", Label = "Framed price", Selector = "#price", TimeoutMs = 8000, DelayMs = 0, Change = new() { Detect = "price" } };
                watch.Context.Frames = ["#inner"];
                var fetch = new WorkflowStep { Kind = "dataFetch", Label = "Framed list", TimeoutMs = 8000, DelayMs = 0, Fetch = new() { Target = "fields", RowSelector = ".item", Formats = { "json" }, Fields = { new() { Name = "name", Selector = ".n" } } } };
                fetch.Context.Frames = ["#inner"];
                flow.Steps.Add(watch); flow.Steps.Add(Set("value", "{{change.currentValue}}"));
                flow.Steps.Add(fetch); flow.Steps.Add(Set("count", "{{fetch.count}}"));
                var r = await Run(flow);
                return (r.Ok && (r.Vars.GetValueOrDefault("value") ?? "").Contains("42") && r.Vars.GetValueOrDefault("count") == "3", $"price '{r.Vars.GetValueOrDefault("value")}', records {r.Vars.GetValueOrDefault("count")} {r.Error}");
            });
            await Check("Frames: a frame from another website (another origin)", async () =>
            {
                await using var other = new TestSite();
                var flow = Flow(site.Url + "frames?other=" + new Uri(other.Url).Port);
                var press = new WorkflowStep { Kind = "click", Label = "Other", Selector = "#otherPress", TimeoutMs = 8000, DelayMs = 0 }; press.Context.Frames = ["#other"];
                var read = Extract("#otherStatus", "other"); read.Context.Frames = ["#other"];
                flow.Steps.Add(press); flow.Steps.Add(read);
                var r = await Run(flow);
                // The Studio cannot enter another website's frame (the browser forbids it): it must say so plainly, not act elsewhere.
                return (!r.Ok && r.Error.Contains("frame from another website"), "refused with: " + r.Error);
            });
            await Check("Wait for page navigation as the LAST step after a search (the result address has a changing token)", async () =>
            {
                Workflow Search(string checkpointPath)
                {
                    var flow = Flow(site.Url + "searchform");
                    flow.Steps.Add(new WorkflowStep { Kind = "fill", Label = "Search box", Selector = "#q", Value = "hello world", TimeoutMs = 5000, DelayMs = 0 });
                    flow.Steps.Add(new WorkflowStep { Kind = "key", Label = "Press Enter", Selector = "#q", Value = "Enter", TimeoutMs = 5000, DelayMs = 0 });
                    flow.Steps.Add(new WorkflowStep { Kind = "navigate", Label = "Wait for page navigation", Value = "checkpoint", Url = site.Url + checkpointPath, TimeoutMs = 8000, DelayMs = 0 });
                    return flow;
                }
                var ok1 = await Run(Search("search?q=hello+world&ei=recorded-token-0001"));
                var wrong = await Run(Search("other-page?q=hello+world&ei=recorded-token-0001"));
                return (ok1.Ok && !wrong.Ok, $"same page, different token → {(ok1.Ok ? "passed" : "FAILED: " + ok1.Error)}; a different page path → {(wrong.Ok ? "passed (should not)" : "refused, as it should")}");
            });
            await Check("Navigation correlation: navigating while the page redirects itself loads OUR page (no abort taken for ours)", async () =>
            {
                var outcomes = new List<string>(); var good = 0;
                for (var i = 0; i < 12; i++)
                {
                    // The page's own redirect is queued at about the moment our navigation starts; vary the gap to cross it.
                    await engine.NavigateAsync(site.Url + "searchform");
                    await window.Browser.CoreWebView2.ExecuteScriptAsync("location.href='/selfredirect'");
                    await Task.Delay(i * 4);
                    try
                    {
                        await engine.NavigateAsync(site.Url + "search?q=ours" + i);
                        var url = engine.CurrentUrl;
                        var ours = url.Contains("q=ours" + i, StringComparison.Ordinal);
                        if (!ours) { await Task.Delay(400); url = engine.CurrentUrl; }
                        if (ours) good++; else outcomes.Add($"#{i}: ended on {url}");
                    }
                    catch (Exception ex) { outcomes.Add($"#{i}: {ex.Message}"); }
                }
                return (good == 12, $"{good}/12 navigations completed on the requested page{(outcomes.Count > 0 ? "; " + string.Join("; ", outcomes) : "")}");
            });
            Result("Every request went to the loopback test server; nothing external", site.Requests.All(p => p.StartsWith('/')), $"{site.Requests.Count} requests to the local test server");
        }
        catch (Exception ex) { ok = false; lines.Add("FAIL · " + engineName + " · check could not complete · " + ex.Message); }
        finally { window.Close(); }
        if (FirstLoadRetries > 0) lines.Add("INFO · start-up timeline: " + string.Join(" | ", BrowserAutomation.StartupTimeline));
        lines.Add($"INFO · gateway route changes: {string.Join("; ", BrowserProxyGateway.RouteChanges.Take(12))}{(BrowserProxyGateway.RouteChanges.Count > 12 ? $" (+{BrowserProxyGateway.RouteChanges.Count - 12} more)" : "")}");
        lines.Add($"INFO · WebView2 process failures: {(BrowserAutomation.ProcessFailures.Count == 0 ? "none" : string.Join("; ", BrowserAutomation.ProcessFailures))}");
        lines.Add($"INFO · bounded first-load retries used: {FirstLoadRetries} (expected 0 since the navigation fix){(RetryDetails.Count > 0 ? ": " + string.Join("; ", RetryDetails) : "")}");
        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}");
        await File.WriteAllLinesAsync(file, lines);
    }
}
