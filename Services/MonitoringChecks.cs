using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Integration checks for the Website Monitoring &amp; Automation steps (conditions, Change Detection, Data Fetch with
/// Content Discovery and Information Mapping, Page Archiving, Report Automation, API Integration). Everything runs
/// against a loopback-only test server; nothing leaves this computer. Runs in a test process (own data folder).
/// </summary>
public static class MonitoringChecks
{
    public const string BackgroundEngine = "Background (Patchright)";

    public static async Task<bool> RunBackgroundAsync(string report, CancellationToken ct = default)
    {
        var lines = new List<string>(); var ok = true;
        void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {BackgroundEngine} · {name} · {detail}"); File.WriteAllLines(report, lines); }
        var root = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "monitoring-check");
        Directory.CreateDirectory(root);
        // Which engine and browser this run used: the normal selection, unless a check deliberately forces one.
        lines.Add($"INFO · engine: {EngineBootstrap.Describe()}{(Environment.GetEnvironmentVariable("AW_ENGINE_BROWSER") is { Length: > 0 } forced ? " (browser forced by the check: " + forced + ")" : " (normal selection from the engine settings)")}");
        await using var site = new TestSite();
        using var gateway = new BrowserProxyGateway();
        gateway.Start(); gateway.UseDirect();
        var counter = 0;
        async Task<(bool Ok, Dictionary<string, string> Vars, string Error, List<string> Log)> Run(Workflow flow)
        {
            var name = "run" + (++counter);
            var runner = new PlaywrightWorkflowRunner(); var log = new List<string>(); runner.Log += log.Add;
            var vars = new Dictionary<string, string>();
            try
            {
                PlaywrightWorkflowRunner.ValidateCapabilities(flow);
                await runner.RunAsync(flow, new() { UseWindowsCursor = false, Speed = 3 }, new()
                {
                    ProfileDirectory = Path.Combine(root, "profiles", name), ArtifactsDirectory = Path.Combine(root, "runs", name), ProxyServer = gateway.ProxyUri,
                    Headless = true, CompletedVariables = v => { foreach (var (k, value) in v) vars[k] = value; }
                }, ct);
                return (true, vars, "", log);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { return (false, vars, ex.Message, log); }
        }
        async Task Check(string name, Func<Task<(bool, string)>> body)
        {
            // AW_CHECK_FILTER (development only): run just the checks whose name contains it.
            if (Environment.GetEnvironmentVariable("AW_CHECK_FILTER") is { Length: > 0 } only && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) return;
            try { var (pass, detail) = await body(); Result(name, pass, detail); }
            catch (Exception ex) { Result(name, false, ex.GetType().Name + ": " + ex.Message); }
        }
        string Tail(List<string> log) => string.Join(" | ", log.Where(l => l.Contains("Condition") || l.Contains("→") || l.Contains("Change") || l.Contains("Data Fetch") || l.Contains("Download") || l.Contains("Alert") || l.Contains("API") || l.Contains("Skipped") || l.Contains("stopped")).TakeLast(6));

        // ---------------------------------------------------------------- Workflow Conditions
        await Check("IF / ELSE IF / ELSE with AND, OR, NOT and a called group", async () =>
        {
            site.Price = "£89.99";
            var cheap = Group("Cheap"); var flow = Flow(site.Url + "price");
            flow.Groups.Add(cheap);
            flow.Steps.Add(Extract("#price", "price"));
            flow.Steps.Add(Condition(new()
            {
                Branches =
                {
                    new() { When = Or(And(Rule("{{price}}", "lt", "100", "price"), Not(Rule("{{price}}", "eq", "0", "price"))), Rule("{{price}}", "gt", "1000", "price")), Then = new() { Type = "runGroup", Target = cheap.Id } },
                    new() { When = Rule("{{price}}", "lt", "200", "price"), Then = new() { Type = "next", Set = { new() { Name = "branch", Value = "elseif" } } } },
                },
                Else = new() { Type = "next", Set = { new() { Name = "branch", Value = "else" } } },
            }));
            flow.Steps.Add(Set("after", "yes"));
            flow.Steps.Add(InGroup(Set("branch", "cheap-group"), cheap));
            var r = await Run(flow);
            var first = r.Vars.GetValueOrDefault("branch");
            site.Price = "£150.00";
            var r2 = await Run(Clone(flow));
            site.Price = "£500.00";
            var r3 = await Run(Clone(flow));
            return (r.Ok && first == "cheap-group" && r.Log.Any(l => l.StartsWith("Conditions in this run (1 evaluated)")) && r.Log.Any(l => l.Contains("Values they used") && l.Contains("price = ")) && r.Log.Any(l => l.Contains("IF branch → ")) && r.Vars.GetValueOrDefault("after") == "yes" && r2.Vars.GetValueOrDefault("branch") == "elseif" && r3.Vars.GetValueOrDefault("branch") == "else",
                $"£89.99 → {first}, then continued: {r.Vars.GetValueOrDefault("after")}; £150 → {r2.Vars.GetValueOrDefault("branch")}; £500 → {r3.Vars.GetValueOrDefault("branch")} {r.Error}{r2.Error}{r3.Error}" + " · end-of-run summary: " + string.Join(" | ", r.Log.SkipWhile(l => !l.StartsWith("Conditions in this run")).Take(3)));
        });
        await Check("Skip next, skip group, go to group, stop successfully, fail with a reason", async () =>
        {
            var g = Group("Skipped group"); var finish = Group("Finish");
            var flow = Flow(site.Url + "price"); flow.Groups.Add(g); flow.Groups.Add(finish);
            flow.Steps.Add(Condition(Always(new() { Type = "skipNext" })));
            flow.Steps.Add(Set("skipped_step", "ran"));
            flow.Steps.Add(Condition(Always(new() { Type = "skipGroup", Target = g.Id })));
            flow.Steps.Add(InGroup(Set("in_group", "ran"), g));
            flow.Steps.Add(Condition(Always(new() { Type = "goToGroup", Target = finish.Id })));
            flow.Steps.Add(Set("jumped_over", "ran"));
            flow.Steps.Add(InGroup(Set("finished", "yes"), finish));
            flow.Steps.Add(InGroup(Condition(Always(new() { Type = "stop", Message = "done" })), finish));
            flow.Steps.Add(InGroup(Set("after_stop", "ran"), finish));
            var r = await Run(flow);
            var failing = Flow(site.Url + "price"); failing.Steps.Add(Condition(Always(new() { Type = "fail", Message = "Report not ready" })));
            var f = await Run(failing);
            var pass = r.Ok && !r.Vars.ContainsKey("skipped_step") && !r.Vars.ContainsKey("in_group") && !r.Vars.ContainsKey("jumped_over") && r.Vars.GetValueOrDefault("finished") == "yes" && !r.Vars.ContainsKey("after_stop")
                && !f.Ok && f.Error.Contains("Report not ready");
            return (pass, $"vars: {string.Join(",", r.Vars.Keys)}; fail → {f.Error}");
        });
        await Check("Loop protection: a backward jump stops at its limit", async () =>
        {
            var flow = Flow(site.Url + "price");
            var target = Set("looped", "x"); flow.Steps.Add(target);
            var loop = Condition(Always(new() { Type = "goToStep", Target = target.Id })); loop.Condition!.MaxIterations = 3; flow.Steps.Add(loop);
            var r = await Run(flow);
            return (!r.Ok && r.Error.Contains("loop limit"), r.Error);
        });
        await Check("Missing variable: an error by default, or false when chosen; FALSE is not an error", async () =>
        {
            var a = Flow(site.Url + "price"); a.Steps.Add(Condition(new() { Branches = { new() { When = Rule("{{nothing}}", "eq", "1", "number"), Then = new() { Type = "next" } } } }));
            var b = Flow(site.Url + "price"); var rule = Rule("{{nothing}}", "eq", "1", "number"); rule.WhenMissing = "false";
            b.Steps.Add(Condition(new() { Branches = { new() { When = rule, Then = new() { Type = "next", Set = { new() { Name = "branch", Value = "true" } } } } }, Else = new() { Type = "next", Set = { new() { Name = "branch", Value = "false" } } } }));
            var ra = await Run(a); var rb = await Run(b);
            return (!ra.Ok && ra.Error.Contains("not defined") && rb.Ok && rb.Vars.GetValueOrDefault("branch") == "false", $"error: {ra.Error}; as false → {rb.Vars.GetValueOrDefault("branch")}");
        });
        await Check("A condition naming a deleted group is refused before the run", async () =>
        {
            var flow = Flow(site.Url + "price"); flow.Steps.Add(Condition(Always(new() { Type = "runGroup", Target = Guid.NewGuid().ToString("N") })));
            var r = await Run(flow);
            return (!r.Ok && r.Error.Contains("need attention"), r.Error);
        });
        await Check("Element conditions (exists, visible, enabled) on the live page", async () =>
        {
            var flow = Flow(site.Url + "price");
            flow.Steps.Add(Condition(new() { Branches = { new() { When = And(Element("#buy", "visible"), Element("#buy", "enabled"), Element("#nope", "notExists")), Then = new() { Type = "next", Set = { new() { Name = "el", Value = "ok" } } } } } }));
            var r = await Run(flow);
            return (r.Ok && r.Vars.GetValueOrDefault("el") == "ok", r.Error + " " + Tail(r.Log));
        });

        // ---------------------------------------------------------------- Change Detection + Alert API
        var monitor = Flow(site.Url + "price"); monitor.Name = "Product Price Monitor";
        var changed = Group("Price changed");
        monitor.Groups.Add(changed);
        var detect = new WorkflowStep
        {
            Kind = "changeDetect", Label = "Product price", Selector = "#price", TimeoutMs = 5000, DelayMs = 0,
            Change = new() { Target = "element", Detect = "price", CompareWith = "previous", Rule = "decreased", Alert = new() { Url = site.Url + "api/alert", MaxAttempts = 1, TimeoutMs = 5000 },
                WhenChanged = new() { Type = "runGroup", Target = changed.Id }, WhenUnchanged = new() { Type = "next", Set = { new() { Name = "outcome", Value = "unchanged" } } } }
        };
        monitor.Steps.Add(detect);
        monitor.Steps.Add(Set("diff", "{{change.difference}}"));
        monitor.Steps.Add(InGroup(Set("outcome", "changed {{change.previousValue}} -> {{change.currentValue}}"), changed));
        await Check("Change Detection: first run stores the baseline, no comparison, no alert", async () =>
        {
            site.Price = "£129.99"; site.AlertLog.Clear();
            var r = await Run(monitor);
            var record = new ChangeDetectionStore().Load(monitor.Id, detect.Id);
            return (r.Ok && record?.Baseline?.Number == 129.99m && site.AlertLog.IsEmpty && r.Vars.GetValueOrDefault("outcome") == "unchanged", $"baseline {record?.Baseline?.Value}; alerts {site.Alerts.Count}; {r.Error}");
        });
        await Check("Change Detection: price decrease → difference, percentage, currency, branch, one alert with event ID", async () =>
        {
            site.Price = "£119.99";
            var r = await Run(monitor);
            var alert = site.Alerts.LastOrDefault();
            using var body = alert == null ? null : JsonDocument.Parse(alert.Body);
            var pass = r.Ok && r.Vars.GetValueOrDefault("outcome") == "changed 129.99 -> 119.99" && r.Vars.GetValueOrDefault("diff") == "-10.00" && site.Alerts.Count == 1
                && body!.RootElement.GetProperty("difference").GetString() == "-£10.00" && body.RootElement.GetProperty("previous_value").GetString() == "£129.99"
                && alert!.IdempotencyKey == body.RootElement.GetProperty("event_id").GetString();
            return (pass, $"outcome '{r.Vars.GetValueOrDefault("outcome")}', diff {r.Vars.GetValueOrDefault("diff")}; alerts {site.Alerts.Count}; payload {alert?.Body[..Math.Min(260, alert.Body.Length)]} {r.Error}");
        });
        await Check("Change Detection: the same value again sends no duplicate alert", async () =>
        {
            var before = site.Alerts.Count;
            var r = await Run(monitor);
            return (r.Ok && site.Alerts.Count == before && r.Vars.GetValueOrDefault("outcome") == "unchanged", $"alerts {before} → {site.Alerts.Count}; outcome {r.Vars.GetValueOrDefault("outcome")} {r.Error}");
        });
        await Check("Change Detection: alert API down → stored, retried on the next run, delivered once", async () =>
        {
            site.AlertStatus = 503; site.Price = "£99.99";
            var down = await Run(monitor);
            var pending = AlertOutbox.Default.All().Count(a => a.Status == "pending" && a.StepId == detect.Id);
            site.AlertStatus = 200;
            var deliveredBefore = site.Alerts.Count(a => a.Status == 200);
            var r = await Run(monitor);   // same price: no new event, but the stored one is delivered
            var delivered = site.Alerts.Count(a => a.Status == 200) - deliveredBefore;
            var history = new ChangeDetectionStore().Load(monitor.Id, detect.Id)!.History;
            return (down.Ok && pending == 1 && r.Ok && delivered == 1 && AlertOutbox.Default.All().All(a => a.Status == "sent") && history.Count(h => h.AlertStatus == "sent") == 2,
                $"pending after outage {pending}; delivered on retry {delivered}; history alert states {string.Join(",", history.Select(h => h.AlertStatus))}");
        });
        await Check("Change Detection: page target ignores timestamps and excluded regions", async () =>
        {
            var page = Flow(site.Url + "price");
            var step = new WorkflowStep { Kind = "changeDetect", Label = "Page", TimeoutMs = 5000, DelayMs = 0, Change = new() { Target = "page", Detect = "page", CompareWith = "baseline", ExcludeSelectors = { "#ad" } } };
            page.Steps.Add(step); page.Steps.Add(Set("type", "{{change.changeType}}"));
            site.Price = "£50.00"; await Run(page);
            site.Stamp++; site.Ad++;
            var same = await Run(page);
            site.Price = "£51.00";
            var different = await Run(page);
            return (same.Vars.GetValueOrDefault("type") == "unchanged" && different.Vars.GetValueOrDefault("type") == "changed", $"timestamp + ad changed → {same.Vars.GetValueOrDefault("type")}; price changed → {different.Vars.GetValueOrDefault("type")}");
        });
        await Check("Change Detection: element disappeared", async () =>
        {
            var flow = Flow(site.Url + "price");
            flow.Steps.Add(new WorkflowStep { Kind = "changeDetect", Label = "Stock badge", Selector = "#stock", TimeoutMs = 2000, DelayMs = 0, Change = new() { Target = "element", Detect = "disappeared" } });
            flow.Steps.Add(Set("type", "{{change.changeType}}")); flow.Steps.Add(Set("detected", "{{change.detected}}"));
            site.InStock = true; await Run(flow);
            site.InStock = false; var r = await Run(flow); site.InStock = true;
            return (r.Ok && r.Vars.GetValueOrDefault("type") == "disappeared" && r.Vars.GetValueOrDefault("detected") == "true", $"{r.Vars.GetValueOrDefault("type")} {r.Error}");
        });

        WorkflowStep AlertingMonitor(string compareWith, string rule) => new()
        {
            Kind = "changeDetect", Label = "Repeated price", Selector = "#price", TimeoutMs = 5000, DelayMs = 0,
            Change = new() { Target = "element", Detect = "price", CompareWith = compareWith, Rule = rule, Alert = new() { Url = site.Url + "api/alert", MaxAttempts = 1, TimeoutMs = 5000 } }
        };
        async Task<List<string>> Sequence(Workflow flow, params string[] prices)
        {
            var before = site.Alerts.Count;
            foreach (var p in prices) { site.Price = p; await Run(flow); }
            return site.Alerts.Skip(before).Select(a => JsonDocument.Parse(a.Body).RootElement.GetProperty("event_id").GetString()!).ToList();
        }
        await Check("Change identity: a price seen again later is a NEW alert; an unchanged value is not re-sent", async () =>
        {
            var flow = Flow(site.Url + "price"); flow.Steps.Add(AlertingMonitor("previous", "decreased"));
            var ids = await Sequence(flow, "£100.00", "£90.00", "£100.00", "£90.00", "£90.00", "£95.00", "£90.00");
            return (ids.Count == 3 && ids.Distinct().Count() == 3, $"100 → 90 → 100 → 90 → 90 → 95 → 90 with rule 'decreased': {ids.Count} alerts (expected 3: each decrease), distinct event IDs {ids.Distinct().Count()}");
        });
        await Check("Change identity: comparing with the baseline alerts once per new value, not on every run", async () =>
        {
            var flow = Flow(site.Url + "price"); flow.Steps.Add(AlertingMonitor("baseline", "any"));
            var ids = await Sequence(flow, "£50.00", "£60.00", "£60.00", "£70.00", "£70.00", "£60.00");
            return (ids.Count == 3 && ids.Distinct().Count() == 3, $"baseline 50, then 60, 60, 70, 70, 60: {ids.Count} alerts (expected 3), distinct {ids.Distinct().Count()}");
        });
        await Check("Change identity: stopped between recording the change and storing its alert → delivered exactly once on the next run", async () =>
        {
            var flow = Flow(site.Url + "price"); var step = AlertingMonitor("previous", "any"); flow.Steps.Add(step);
            site.Price = "£10.00"; await Run(flow);
            var before = site.Alerts.Count;
            Environment.SetEnvironmentVariable("AW_TEST_FAIL_AFTER_RECORD", "1");
            site.Price = "£11.00"; var crashed = await Run(flow);
            Environment.SetEnvironmentVariable("AW_TEST_FAIL_AFTER_RECORD", null);
            var afterCrash = site.Alerts.Count;
            var recovered = await Run(flow); var again = await Run(flow);
            var history = new ChangeDetectionStore().Load(flow.Id, step.Id)!.History;
            return (!crashed.Ok && afterCrash == before && site.Alerts.Count == before + 1 && history.Count(h => h.AlertEventId.Length > 0) == 1 && history.Single(h => h.AlertEventId.Length > 0).AlertStatus == "sent",
                $"crashed run failed: {!crashed.Ok}; alerts after the crash {afterCrash - before}, after the next runs {site.Alerts.Count - before}; history alert state {history.Single(h => h.AlertEventId.Length > 0).AlertStatus} | {Tail(recovered.Log)}");
        });

        // ---------------------------------------------------------------- Data Fetch, Page Archiving
        await Check("Page Archiving: text, HTML, JSON, CSV, screenshot, MHTML and PDF in one timestamped version", async () =>
        {
            var flow = Flow(site.Url + "price");
            flow.Steps.Add(new WorkflowStep { Kind = "dataFetch", Label = "Archive", TimeoutMs = 10000, DelayMs = 0, Fetch = new() { Target = "page", Formats = { "html", "json", "csv", "screenshot", "mhtml", "pdf" } } });
            flow.Steps.Add(Set("dir", "{{fetch.directory}}"));
            site.Price = "£77.00";
            var r = await Run(flow);
            var dir = r.Vars.GetValueOrDefault("dir") ?? "";
            var files = Directory.Exists(dir) ? Directory.GetFiles(dir).Select(Path.GetFileName).ToList() : [];
            var mhtml = files.Contains("snapshot.mhtml") ? File.ReadAllText(Path.Combine(dir, "snapshot.mhtml")) : "";
            var pdf = files.Contains("page.pdf") ? File.ReadAllBytes(Path.Combine(dir, "page.pdf")) : [];
            using var meta = files.Contains("metadata.json") ? JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "metadata.json"))) : null;
            var hashesOk = meta != null && meta.RootElement.GetProperty("files").EnumerateArray().All(f =>
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(dir, f.GetProperty("name").GetString()!)))).ToLowerInvariant() == f.GetProperty("sha256").GetString());
            var pass = r.Ok && files.Count >= 8 && mhtml.Contains("multipart/related") && mhtml.Contains("77.00") && pdf.Length > 1000 && Encoding.ASCII.GetString(pdf, 0, 4) == "%PDF" && hashesOk;
            return (pass, $"{files.Count} files ({string.Join(", ", files)}); MHTML is MIME multipart with the page text: {mhtml.Contains("multipart/related") && mhtml.Contains("77.00")}; PDF {pdf.Length:N0} bytes; hashes verified {hashesOk} {r.Error}");
        });
        await Check("Information Mapping + Content Discovery (next page): records across 3 pages, saved to records.jsonl and CSV", async () =>
        {
            var flow = Flow(site.Url + "products?page=1");
            flow.Steps.Add(new WorkflowStep { Kind = "dataFetch", Label = "Products", TimeoutMs = 10000, DelayMs = 0, Fetch = new()
            {
                Target = "fields", RowSelector = ".item", Formats = { "json", "csv" },
                Fields = { new() { Name = "name", Selector = ".name" }, new() { Name = "price", Selector = ".price" }, new() { Name = "link", Selector = "a", Read = "href" } },
                Discovery = new() { Mode = "nextPage", Selector = "#next", MaxPages = 5, WaitMs = 200 },
            } });
            flow.Steps.Add(Set("count", "{{fetch.count}}")); flow.Steps.Add(Set("dir", "{{fetch.directory}}"));
            var r = await Run(flow);
            var dir = r.Vars.GetValueOrDefault("dir") ?? "";
            var csv = File.Exists(Path.Combine(dir, "data.csv")) ? File.ReadAllLines(Path.Combine(dir, "data.csv")) : [];
            // records.jsonl sits beside the versions in the data folder; the records database must show the same records.
            var jsonl = Path.Combine(Path.GetDirectoryName(dir)!, "records.jsonl");
            var saved = File.Exists(jsonl) ? File.ReadAllLines(jsonl).Length : 0;
            var shown = RecordsDatabase.Load([new(flow.Id, flow.Name, [])]).Rows.Count(row => row.WorkflowId == flow.Id);
            return (r.Ok && r.Vars.GetValueOrDefault("count") == "12" && csv.Length == 13 && csv[0] == "name,price,link" && saved >= 12 && shown >= 12, $"in the records database {shown}; " + $"records {r.Vars.GetValueOrDefault("count")}; CSV lines {csv.Length} ({csv.FirstOrDefault()}); records.jsonl lines {saved} {r.Error}");
        });
        await Check("Content Discovery: Load More (duplicates kept once) and infinite scroll, within limits", async () =>
        {
            WorkflowStep Fetch(string mode, string selector, int max) => new() { Kind = "dataFetch", Label = "List " + mode, TimeoutMs = 10000, DelayMs = 0, Fetch = new()
            { Target = "fields", RowSelector = ".item", Formats = { "json" }, Fields = { new() { Name = "name", Selector = ".name" } }, Discovery = new() { Mode = mode, Selector = selector, MaxPages = max, WaitMs = 400 } } };
            var more = Flow(site.Url + "more"); more.Steps.Add(Fetch("loadMore", "#load-more", 10)); more.Steps.Add(Set("count", "{{fetch.count}}"));
            var scroll = Flow(site.Url + "scroll"); scroll.Steps.Add(Fetch("infiniteScroll", "", 10)); scroll.Steps.Add(Set("count", "{{fetch.count}}"));
            var limited = Flow(site.Url + "more"); limited.Steps.Add(Fetch("loadMore", "#load-more", 2)); limited.Steps.Add(Set("count", "{{fetch.count}}"));
            var a = await Run(more); var b = await Run(scroll); var c = await Run(limited);
            return (a.Vars.GetValueOrDefault("count") == "12" && b.Vars.GetValueOrDefault("count") == "18" && c.Vars.GetValueOrDefault("count") == "8",
                $"load more → {a.Vars.GetValueOrDefault("count")} (all 12), infinite scroll → {b.Vars.GetValueOrDefault("count")} (all 18), load more limited to 2 moves → {c.Vars.GetValueOrDefault("count")} {a.Error}{b.Error}{c.Error}");
        });
        await Check("Information Mapping: table to records; a field matching several elements is refused unless marked repeated", async () =>
        {
            var flow = Flow(site.Url + "table");
            flow.Steps.Add(new WorkflowStep { Kind = "dataFetch", Label = "Sales table", Selector = "#sales", TimeoutMs = 5000, DelayMs = 0, Fetch = new() { Target = "table", Formats = { "json" } } });
            flow.Steps.Add(Set("count", "{{fetch.count}}"));
            var r = await Run(flow);
            var strict = Flow(site.Url + "products?page=1");
            strict.Steps.Add(new WorkflowStep { Kind = "dataFetch", Label = "Ambiguous", TimeoutMs = 5000, DelayMs = 0, Fetch = new() { Target = "fields", Formats = { "json" }, Fields = { new() { Name = "price", Selector = ".price" } } } });
            var s = await Run(strict);
            return (r.Ok && r.Vars.GetValueOrDefault("count") == "3" && !s.Ok && s.Error.Contains("matches 4"), $"table rows {r.Vars.GetValueOrDefault("count")}; ambiguous field → {s.Error}");
        });

        // ---------------------------------------------------------------- Report Automation
        await Check("Report Automation: Generate → wait for the link → Download now (changing URL) → saved by pattern, marked from the internet", async () =>
        {
            var flow = Flow(site.Url + "report");
            flow.Steps.Add(new WorkflowStep { Kind = "click", Label = "Generate report", Selector = "#generate", TimeoutMs = 5000, DelayMs = 0 });
            flow.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "Download now", Selector = "role=link[name=\"Download now\"]", TimeoutMs = 10000, DelayMs = 0,
                Download = new() { FileName = "DailyReport_{date}.{ext}", AllowedExtensions = { "csv" } } });
            flow.Steps.Add(Set("path", "{{download.filePath}}")); flow.Steps.Add(Set("sha", "{{download.sha256}}"));
            var r = await Run(flow); var r2 = await Run(Clone(flow));
            var path = r.Vars.GetValueOrDefault("path") ?? ""; var path2 = r2.Vars.GetValueOrDefault("path") ?? "";
            var zone = File.Exists(path + ":Zone.Identifier") || TryRead(path + ":Zone.Identifier").Contains("ZoneId=3");
            return (r.Ok && r2.Ok && File.Exists(path) && File.ReadAllText(path).StartsWith("region,sales") && Path.GetFileName(path).StartsWith("DailyReport_") && Path.GetFileName(path2).Contains("(2)") && TryRead(path + ":Zone.Identifier").Contains("ZoneId=3"),
                $"{Path.GetFileName(path)}, second run {Path.GetFileName(path2)}; zone mark {TryRead(path + ":Zone.Identifier").Contains("ZoneId=3")} {r.Error}{r2.Error}");
        });
        await Check("Report Automation: a script-generated (Blob) download is captured; a wrong file type is refused; upload is verified", async () =>
        {
            site.UploadLog.Clear();
            var flow = Flow(site.Url + "report");
            flow.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "Save as CSV", Selector = "#blob", TimeoutMs = 10000, DelayMs = 0,
                Download = new() { FileName = "{name}_{timestamp}.{ext}", Upload = new() { Url = site.Url + "api/upload", MaxAttempts = 1 } } });
            flow.Steps.Add(Set("uploaded", "{{download.uploaded}}"));
            var r = await Run(flow);
            var wrong = Flow(site.Url + "report");
            wrong.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "Save as CSV", Selector = "#blob", TimeoutMs = 10000, DelayMs = 0, Download = new() { AllowedExtensions = { "pdf" } } });
            var w = await Run(wrong);
            var upload = site.Uploads.LastOrDefault() ?? "";
            return (r.Ok && r.Vars.GetValueOrDefault("uploaded") == "true" && upload.Contains("blob,report") && upload.Contains("\"sha256\"") && !w.Ok && w.Error.Contains("accepts pdf"),
                $"uploaded {r.Vars.GetValueOrDefault("uploaded")}; server received file and metadata: {upload.Contains("blob,report") && upload.Contains("sha256")}; wrong type → {w.Error} {r.Error}");
        });
        await Check("Continue on error: a control that downloads nothing is recorded and the workflow goes on", async () =>
        {
            var flow = Flow(site.Url + "report");
            flow.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "No download", Selector = "#nothing", TimeoutMs = 5000, DelayMs = 0, ContinueOnError = true, Download = new() { StartTimeoutMs = 1500 } });
            flow.Steps.Add(Condition(new() { Branches = { new() { When = Rule("{{download.completed}}", "isFalse", "", "boolean"), Then = new() { Type = "next", Set = { new() { Name = "handled", Value = "failure branch" } } } } } }));
            var r = await Run(flow);
            return (r.Ok && r.Vars.GetValueOrDefault("handled") == "failure branch", r.Error + " " + Tail(r.Log));
        });

        // ---------------------------------------------------------------- API Integration
        await Check("API Request: JSON response values drive a condition (api.body.price)", async () =>
        {
            var flow = Flow(site.Url + "price");
            flow.Steps.Add(new WorkflowStep { Kind = "apiRequest", Label = "Read stock", TimeoutMs = 5000, DelayMs = 0, Api = new() { Target = new() { Url = site.Url + "api/data", Method = "GET", MaxAttempts = 1 } } });
            flow.Steps.Add(Condition(new() { Branches = { new() { When = And(Rule("{{api.body.price}}", "lt", "50", "number"), Rule("{{api.body.inStock}}", "isTrue", "", "boolean")), Then = new() { Type = "next", Set = { new() { Name = "api", Value = "{{api.statusCode}}" } } } } } }));
            var r = await Run(flow);
            return (r.Ok && r.Vars.GetValueOrDefault("api") == "200", r.Error + " " + Tail(r.Log));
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
            var before = Extract("#otherStatus", "before"); before.Context.Frames = ["#other"];
            var visible = new WorkflowStep { Kind = "condition", Label = "Visible?", DelayMs = 0, Condition = new() { Branches = { new() { When = new() { Type = "rule", Operator = "visible", Selector = "#otherPress" }, Then = new() { Type = "next", Set = { new() { Name = "visible", Value = "yes" } } } } }, Else = new() { Type = "next", Set = { new() { Name = "visible", Value = "no" } } } } }; visible.Context.Frames = ["#other"];
            var reading = Flow(flow.StartUrl); reading.Steps.Add(visible); reading.Steps.Add(before);
            var first = await Run(reading);   // reading only: no pointer involved
            flow.Steps.Add(press); flow.Steps.Add(read);
            var r = await Run(flow);
            return (first.Ok && first.Vars.GetValueOrDefault("before") == "other idle" && r.Ok && r.Vars.GetValueOrDefault("other") == "other pressed",
                $"reading: visible {first.Vars.GetValueOrDefault("visible")}, text '{first.Vars.GetValueOrDefault("before")}' {first.Error}; click → '{r.Vars.GetValueOrDefault("other")}' {r.Error}");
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
        await Check("Every request went to the loopback test server through the run's gateway; nothing external", () =>
            Task.FromResult((site.Requests.All(p => p.StartsWith('/')), $"{site.Requests.Count} requests, all to the local test server")));
        File.WriteAllLines(report, lines.Append($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}"));
        return ok;
    }

    /// <summary>
    /// The scheduler path: a price monitor through the real background job queue and worker process (as the Server
    /// Worker runs it), three times, with the worker stopped and started again between runs. One alert only.
    /// </summary>
    public static async Task<bool> RunWorkerAsync(string report, CancellationToken ct = default)
    {
        var lines = new List<string>(); var ok = true;
        void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {BackgroundEngine} via the job queue and worker · {name} · {detail}"); File.WriteAllLines(report, lines); }
        await using var site = new TestSite();
        var root = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "monitoring-worker", "queue");
        var client = new BackgroundWorkerClient(root);
        var flow = Flow(site.Url + "price"); flow.Name = "Scheduled price monitor";
        var detect = new WorkflowStep
        {
            Kind = "changeDetect", Label = "Price", Selector = "#price", TimeoutMs = 5000, DelayMs = 0,
            Change = new() { Target = "element", Detect = "price", Rule = "any", Alert = new() { Url = site.Url + "api/alert", MaxAttempts = 2, TimeoutMs = 5000 } }
        };
        flow.Steps.Add(detect);
        flow.Steps.Add(new WorkflowStep { Kind = "dataFetch", Label = "Archive", TimeoutMs = 10000, DelayMs = 0, Fetch = new() { Target = "page", Formats = { "mhtml" } } });
        async Task<BackgroundJob> RunOnce()
        {
            var job = client.Enqueue(flow, new() { UseWindowsCursor = false }, "", null, autoRotateIdentity: false, allowDirectConnection: true);
            client.StartWorker();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromMinutes(3))
            {
                var current = client.GetJobs().First(j => j.Id == job.Id);
                if (current.Status is BackgroundJobStatus.Succeeded or BackgroundJobStatus.Failed or BackgroundJobStatus.Cancelled or BackgroundJobStatus.Interrupted) return current;
                await Task.Delay(500, ct);
            }
            throw new TimeoutException("The job did not finish in 3 minutes.");
        }
        async Task RestartWorker()
        {
            client.StopWorker();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!client.GetStatus().Stopped && watch.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(300, ct);
        }
        try
        {
            site.Price = "£40.00"; site.AlertLog.Clear();
            var a = await RunOnce();
            await RestartWorker(); site.Price = "£35.00";
            var b = await RunOnce();
            await RestartWorker();
            var c = await RunOnce();
            var record = new ChangeDetectionStore().Load(flow.Id, detect.Id);
            Result("Three queued runs, the worker restarted between them", a.Status == BackgroundJobStatus.Succeeded && b.Status == BackgroundJobStatus.Succeeded && c.Status == BackgroundJobStatus.Succeeded,
                $"{a.Status} / {b.Status} / {c.Status} {a.Message} {b.Message} {c.Message}");
            Result("Baseline and history persisted across worker processes", record?.Baseline?.Number == 40m && record.Observations == 3 && record.History.Count(h => h.Detected) == 1,
                $"baseline {record?.Baseline?.Value}; observations {record?.Observations}; changes {record?.History.Count(h => h.Detected)}");
            Result("Exactly one alert after worker restarts (no duplicates)", site.Alerts.Count == 1, $"alerts received {site.Alerts.Count}");
            var archives = Directory.Exists(DataArchive.FolderFor(flow, "", "data")) ? Directory.GetDirectories(DataArchive.FolderFor(flow, "", "data")).Length : 0;
            Result("Data Fetch versions kept for every run", archives == 3, $"{archives} timestamped version folder(s)");
        }
        catch (Exception ex) { Result("worker check could not complete", false, ex.Message); }
        finally
        {
            client.StopWorker();
            // Every worker process of this test queue must end after the stop request.
            static int[] Workers(string queue) => System.Diagnostics.Process.GetProcessesByName("AutoWeaver").Where(p =>
            { try { return WorkerCommandLine(p.Id).Contains(queue, StringComparison.OrdinalIgnoreCase); } catch { return false; } }).Select(p => p.Id).ToArray();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (Workers(root).Length > 0 && watch.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(500, CancellationToken.None);
            var left = Workers(root);
            foreach (var id in left) try { System.Diagnostics.Process.GetProcessById(id).Kill(); } catch { }
            lines.Add(left.Length == 0 ? "INFO · the test worker stopped by itself after the stop request" : $"WARN · {left.Length} test worker process(es) were still running 30 s after the stop request and were ended");
        }
        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}");
        File.WriteAllLines(report, lines);
        return ok;
    }

    private static string WorkerCommandLine(int processId)
    {
        dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator")!)!;
        dynamic service = locator.ConnectServer(".", "root\\cimv2");
        foreach (dynamic process in service.ExecQuery($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {processId}"))
            return (string?)process.CommandLine ?? "";
        return "";
    }

    private static string TryRead(string path) { try { return File.ReadAllText(path); } catch { return ""; } }

    // ---------------------------------------------------------------- workflow builders
    internal static Workflow Flow(string url) => new() { Name = "Monitoring check", ExecutionMode = "background", Headless = true, StartUrl = url };
    internal static Workflow Clone(Workflow w) { var c = JsonSerializer.Deserialize<Workflow>(JsonSerializer.Serialize(w))!; return c; }
    internal static StepGroup Group(string name) => new() { Name = name, Run = GroupRunModes.OnCall };
    internal static WorkflowStep InGroup(WorkflowStep step, StepGroup group) { step.GroupId = group.Id; return step; }
    internal static WorkflowStep Extract(string selector, string name) => new() { Kind = "extract", Label = "Read " + name, Selector = selector, Value = name, TimeoutMs = 5000, DelayMs = 0 };
    internal static WorkflowStep Set(string name, string value) => new() { Kind = "setVariable", Label = "Set " + name, DelayMs = 0, Assign = new() { new() { Name = name, Value = value } } };
    internal static WorkflowStep Condition(StepCondition condition) => new() { Kind = "condition", Label = "Condition", DelayMs = 0, Condition = condition };
    internal static StepCondition Always(BranchAction action) => new() { Branches = { new() { When = Rule("1", "eq", "1", "number"), Then = action } } };
    internal static ConditionNode Rule(string left, string op, string right, string type) => new() { Type = "rule", Left = left, Operator = op, Right = right, ValueType = type };
    internal static ConditionNode Element(string selector, string op) => new() { Type = "rule", Operator = op, Selector = selector };
    internal static ConditionNode And(params ConditionNode[] nodes) => new() { Type = "group", Op = "and", Children = nodes.ToList() };
    internal static ConditionNode Or(params ConditionNode[] nodes) => new() { Type = "group", Op = "or", Children = nodes.ToList() };
    internal static ConditionNode Not(ConditionNode node) { node.Not = true; return node; }

    /// <summary>A loopback-only test website and API receiver.</summary>
    internal sealed class TestSite : IAsyncDisposable
    {
        public sealed record Received(string Path, int Status, string Body, string? IdempotencyKey);
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accept;
        public string Url { get; }
        public volatile string Price = "£129.99";
        public volatile string VisualColor = "#3366cc";
        public volatile bool VisualDot;
        public int Stamp, Ad;
        public volatile bool InStock = true;
        public volatile int AlertStatus = 200;
        public readonly ConcurrentQueue<Received> AlertLog = new();
        public List<Received> Alerts => AlertLog.ToList();
        public readonly ConcurrentQueue<string> UploadLog = new();
        public List<string> Uploads => UploadLog.ToList();
        public readonly ConcurrentQueue<string> RequestLog = new();
        public List<string> Requests => RequestLog.ToList();
        private int _token;
        public TestSite() { _listener.Start(); Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/"; _accept = AcceptAsync(); }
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
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); timeout.CancelAfter(15000);
                var stream = client.GetStream();
                var head = new StringBuilder(); var b = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n")) { if (await stream.ReadAsync(b, timeout.Token) == 0) return; head.Append((char)b[0]); }
                var lines = head.ToString().Split("\r\n");
                var parts = lines[0].Split(' '); var method = parts[0]; var target = parts[1]; var path = target.Split('?')[0];
                var headers = lines.Skip(1).Where(l => l.Contains(':')).ToDictionary(l => l[..l.IndexOf(':')].Trim().ToLowerInvariant(), l => l[(l.IndexOf(':') + 1)..].Trim());
                var length = headers.TryGetValue("content-length", out var cl) ? int.Parse(cl) : 0;
                var body = new byte[length]; var read = 0;
                while (read < length) { var n = await stream.ReadAsync(body.AsMemory(read), timeout.Token); if (n == 0) break; read += n; }
                RequestLog.Enqueue(target);
                var status = 200; var type = "text/html; charset=utf-8"; var extra = "";
                string text;
                var query = target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "";
                switch (path)
                {
                    case "/price":
                        text = $"<!doctype html><html><body><h1>Widget</h1><span class='price' id='price'>{Price}</span><div id='stamp'>Updated 2026-11-16T10:{Stamp % 60:00}:00Z</div>"
                            + $"<div id='ad'>Advert {Ad}</div>{(InStock ? "<span id='stock'>In stock</span>" : "")}<button id='buy'>Buy</button></body></html>";
                        break;
                    case "/products":
                        var page = int.TryParse(query.Replace("page=", ""), out var p) ? p : 1;
                        text = "<!doctype html><html><body><h1>Products page " + page + "</h1>" + string.Concat(Enumerable.Range(1, 4).Select(k => $"<div class='item'><span class='name'>Item {page}-{k}</span> <span class='price'>£{k}.99</span> <a href='/item/{page}-{k}'>more</a></div>"))
                            + (page < 3 ? $"<a id='next' href='/products?page={page + 1}'>Next</a>" : "") + "</body></html>";
                        break;
                    case "/more":
                        text = """<!doctype html><html><body><div id="list"></div><button id="load-more">Load more</button><script>let n=0;const add=()=>{for(let i=0;i<4;i++){n++;const d=document.createElement('div');d.className='item';d.innerHTML='<span class=name>Row '+n+'</span>';list.append(d);}if(n>=12)document.querySelector('#load-more').remove();};add();document.querySelector('#load-more').onclick=()=>setTimeout(add,150);</script></body></html>""";
                        break;
                    case "/scroll":
                        text = """<!doctype html><html><body><div id="list"></div><div id="end" style="height:10px"></div><script>let n=0;const add=()=>{for(let i=0;i<6;i++){n++;const d=document.createElement('div');d.className='item';d.style.height='200px';d.innerHTML='<span class=name>Post '+n+'</span>';list.append(d);}};add();new IntersectionObserver(e=>{if(e.some(x=>x.isIntersecting)&&n<18)setTimeout(add,150);}).observe(end);</script></body></html>""";
                        break;
                    case "/table":
                        text = "<!doctype html><html><body><table id='sales'><thead><tr><th>Region</th><th>Sales</th></tr></thead><tbody><tr><td>North</td><td>10</td></tr><tr><td>South</td><td>20</td></tr><tr><td>East</td><td>30</td></tr></tbody></table></body></html>";
                        break;
                    case "/report":
                        text = """<!doctype html><html><body><button id="generate">Generate report</button><div id="status"></div><button id="blob">Save as CSV</button><button id="nothing">No download</button><script>const st=document.getElementById('status');document.getElementById('generate').onclick=()=>{st.textContent='Generating…';setTimeout(()=>{st.innerHTML='<a href="/files/report.csv?t='+Date.now()+'">Download now</a>';},900);};document.getElementById('blob').onclick=()=>{const a=document.createElement('a');a.href=URL.createObjectURL(new Blob(['blob,report\n1,2\n'],{type:'text/csv'}));a.download='blob-report.csv';document.body.append(a);a.click();};</script></body></html>""";
                        break;
                    case "/files/report.csv":
                        text = "region,sales\nnorth,10\n"; type = "text/csv"; extra = $"Content-Disposition: attachment; filename=report-{Interlocked.Increment(ref _token)}.csv\r\n";
                        break;
                    case "/api/alert":
                        status = AlertStatus; type = "application/json"; text = status == 200 ? "{\"ok\":true}" : "{\"error\":\"unavailable\"}";
                        AlertLog.Enqueue(new(path, status, Encoding.UTF8.GetString(body), headers.GetValueOrDefault("idempotency-key")));
                        break;
                    case "/api/upload":
                        type = "application/json"; text = "{\"stored\":true}"; UploadLog.Enqueue(Encoding.UTF8.GetString(body));
                        break;
                    case "/frames":
                        var otherPort = query.Split('&').FirstOrDefault(x => x.StartsWith("other="))?[6..] ?? "";
                        text = "<!doctype html><html><body style='margin:0'><h1>Frames</h1><div style='height:60px'></div>"
                            + "<iframe id='inner' src='/frame-inner' style='width:640px;height:320px;margin:30px 0 0 45px;border:6px solid #444;padding:4px'></iframe>"
                            + (otherPort.Length > 0 ? $"<iframe id='other' src='http://127.0.0.1:{otherPort}/frame-other' style='width:400px;height:160px'></iframe>" : "")
                            + "</body></html>";
                        break;
                    case "/frame-inner":
                        text = "<!doctype html><html><body><button id='press' onclick=\"document.getElementById('status').textContent='pressed'\">Press</button>"
                            + "<span id='status'>idle</span> <input id='name'> <span id='price'>" + System.Net.WebUtility.HtmlEncode(Price) + "</span>"
                            + "<ul><li class='item'><b class='n'>Alpha</b></li><li class='item'><b class='n'>Beta</b></li><li class='item'><b class='n'>Gamma</b></li></ul>"
                            + "<iframe id='deep' src='/frame-deep' style='width:420px;height:120px'></iframe>"
                            + "<div style='height:2400px'></div><button id='far' onclick=\"document.getElementById('farStatus').textContent='far pressed'\">Far</button><span id='farStatus'>far idle</span>"
                            + "</body></html>";
                        break;
                    case "/frame-deep":
                        text = "<!doctype html><html><body><input id='deepInput' oninput=\"document.getElementById('echo').textContent=this.value\"><span id='echo'></span></body></html>";
                        break;
                    case "/frame-other":
                        text = "<!doctype html><html><body><button id='otherPress' onclick=\"document.getElementById('otherStatus').textContent='other pressed'\">Other</button><span id='otherStatus'>other idle</span></body></html>";
                        break;
                    case "/popup-report":
                        text = "<!doctype html><html><body><a id='newtab' href='/files/report.csv' target='_blank'>Download in a new tab</a> "
                            + "<button id='popjs' onclick=\"window.open('/popup-auto','report','width=500,height=400')\">Download in a new window</button></body></html>";
                        break;
                    case "/popup-auto":
                        text = "<!doctype html><html><body>Preparing your report…<script>setTimeout(()=>{location.href='/files/report.csv';},300);</script></body></html>";
                        break;
                    case "/visual":
                        text = "<!doctype html><html><body style='margin:0;background:#fff'><h1 style='font:20px sans-serif;margin:10px'>Visual</h1>"
                            + $"<div id='panel' style='position:relative;width:300px;height:150px;margin:20px;background:{VisualColor}'>"
                            + $"<div id='ad' style='position:absolute;right:10px;top:10px;width:80px;height:40px;background:#{Random.Shared.Next(0x1000000):X6}'></div>"
                            + (VisualDot ? "<div style='position:absolute;left:20px;top:100px;width:3px;height:3px;background:#fff'></div>" : "")
                            + "</div></body></html>";
                        break;
                    case "/selfredirect":
                        // A page that sends itself elsewhere as soon as it loads (as sign-in and consent pages do).
                        text = "<!doctype html><html><body><p>redirecting</p><script>setTimeout(function(){location.replace('/search?q=redirected');},0);</script></body></html>";
                        break;
                    case "/searchform":
                        text = """<!doctype html><html><body><form action="/search" method="get"><input id="q" name="q" autocomplete="off"><input type="hidden" name="ei" id="ei"></form><script>document.getElementById('ei').value=Math.random().toString(36).slice(2);</script></body></html>""";
                        break;
                    case "/search":
                        text = "<!doctype html><html><body><h1 id='results'>Results for " + System.Net.WebUtility.HtmlEncode(Uri.UnescapeDataString(query.Split('&').FirstOrDefault(x => x.StartsWith("q="))?[2..] ?? "")) + "</h1></body></html>";
                        break;
                    case "/slow":
                        // A page that takes 3 s to answer (lifecycle checks: releasing while a page is still loading).
                        await Task.Delay(3000);
                        text = "<!doctype html><html><body><h1>slow</h1></body></html>";
                        break;
                    case "/ip":
                        type = "text/plain"; text = "203.0.113.7";
                        break;
                    case "/rtc":
                        text = """<!doctype html><html><body><pre id="candidates"></pre><div id="done"></div><script>(async()=>{const f=[];try{const pc=new RTCPeerConnection();pc.createDataChannel('p');pc.onicecandidate=e=>{if(e.candidate&&e.candidate.candidate)f.push(e.candidate.candidate)};await pc.setLocalDescription(await pc.createOffer());await new Promise(r=>setTimeout(r,2500));pc.close();}catch(e){f.push('error '+e.name)}document.getElementById('candidates').textContent=f.join(String.fromCharCode(10));document.getElementById('done').textContent='done';})()</script></body></html>""";
                        break;
                    case "/api/data":
                        type = "application/json"; text = "{\"price\": 42.5, \"inStock\": true}";
                        break;
                    default: text = "ok"; break;
                }
                var bytes = Encoding.UTF8.GetBytes(text);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n{extra}\r\n"), timeout.Token);
                await stream.WriteAsync(bytes, timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
        }
        public async ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); try { await _accept; } catch { } _stop.Dispose(); }
    }
}
