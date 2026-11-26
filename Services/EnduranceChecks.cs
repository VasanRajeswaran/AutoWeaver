using System.Diagnostics;
using System.IO;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// The endurance suite (--endurance-check [quick]). Everything runs in an isolated test data folder against a loopback
/// test server, and every phase reports time, memory and disk use:
///  1. many monitors: 300 Change Detection steps, each filled to the 1,000-entry history cap, then further updates at
///     the cap (time per update, file size, the cap holds);
///  2. concurrent alert delivery: 400 queued alerts delivered by 8 parallel workers, each alert attempted by two of
///     them at once; the receiver must get every alert exactly once, with its own idempotency key;
///  3. a busy job queue: 500 background jobs enqueued from 4 threads; none lost or duplicated;
///  4. repeated downloads: a real Background (Patchright) Download File workflow run many times (30, or 8 when quick):
///     every file saved once, under its own name, and the process's memory and handles do not keep growing.
/// </summary>
public static class EnduranceChecks
{
    public static async Task<bool> RunAsync(string resultFile, bool quick)
    {
        var lines = new List<string>(); var passed = true;
        void Line(string text) { lines.Add(text); File.WriteAllLines(resultFile, lines); }
        void Result(string name, bool ok, string detail) { passed &= ok; Line($"{(ok ? "PASS" : "FAIL")} · {name} · {detail}"); }
        var root = Path.Combine(AppPaths.DataRoot, "endurance");
        Directory.CreateDirectory(root);
        var process = Process.GetCurrentProcess();
        string Memory() { process.Refresh(); return $"private memory {process.PrivateMemorySize64 / 1048576} MB, managed heap {GC.GetTotalMemory(false) / 1048576} MB, handles {process.HandleCount}"; }
        static long Size(string dir) => Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;
        Line($"Endurance check · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} · {(quick ? "quick" : "full")} · start: {Memory()}");

        // 1. many monitors with full histories
        {
            var store = new ChangeDetectionStore(Path.Combine(root, "ChangeDetection"));
            var monitors = quick ? 60 : 300;
            var workflowId = Guid.NewGuid().ToString("N");
            var steps = Enumerable.Range(0, monitors).Select(_ => Guid.NewGuid().ToString("N")).ToList();
            var fill = Stopwatch.StartNew();
            foreach (var step in steps)
                store.Update(workflowId, step, record =>
                {
                    record ??= new ChangeRecord { WorkflowId = workflowId, StepId = step, WorkflowName = "Endurance", StepLabel = "Price", Detect = "price" };
                    for (var i = 0; i < ChangeDetectionStore.MaximumHistory; i++)
                        record.History.Add(new() { At = DateTimeOffset.UtcNow.AddMinutes(-i), Current = "£" + (100 + i % 37) + ".99", Previous = "£" + (100 + (i + 1) % 37) + ".99", ChangeType = i % 3 == 0 ? "decreased" : "unchanged", Engine = "Background (Patchright)" });
                    return (record, 0);
                });
            fill.Stop();
            var at = Stopwatch.StartNew(); var updates = 0;
            foreach (var step in steps.Take(50))
                for (var k = 0; k < 4; k++, updates++)
                    store.Update(workflowId, step, record => { record!.History.Add(new() { At = DateTimeOffset.UtcNow, Current = "£99.99", ChangeType = "decreased" }); return (record, 0); });
            at.Stop();
            var load = Stopwatch.StartNew(); var counts = steps.Select(s => store.Load(workflowId, s)!.History.Count).ToList(); load.Stop();
            var bytes = Size(store.DirectoryPath);
            Result($"{monitors} monitors, each at the {ChangeDetectionStore.MaximumHistory}-entry history cap",
                counts.All(c => c == ChangeDetectionStore.MaximumHistory),
                $"filled in {fill.Elapsed.TotalSeconds:0.0} s; {updates} updates at the cap: {at.Elapsed.TotalMilliseconds / updates:0} ms each; loading all {monitors}: {load.Elapsed.TotalMilliseconds:0} ms ({load.Elapsed.TotalMilliseconds / monitors:0.0} ms each); " +
                $"disk {bytes / 1048576.0:0.0} MB ({bytes / monitors / 1024} KB per monitor); history stayed at {counts.Max()} entries · {Memory()}");
        }

        await using var site = new MonitoringChecks.TestSite();
        using var gateway = new BrowserProxyGateway();
        gateway.Start(); gateway.UseDirect();   // the loopback test server only

        // 2. concurrent alert delivery
        {
            var outbox = new AlertOutbox(Path.Combine(root, "AlertOutbox"));
            var count = quick ? 120 : 400;
            var workflowId = Guid.NewGuid().ToString("N");
            var stepIds = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
            var ids = new List<string>();
            for (var i = 0; i < count; i++)
            {
                var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("endurance-" + i + "-" + workflowId)))[..32].ToLowerInvariant();
                ids.Add(id);
                outbox.Enqueue(new AlertEvent { Id = id, WorkflowId = workflowId, StepId = stepIds[i % 4], CreatedAt = DateTimeOffset.UtcNow, Target = new ApiTarget { Url = site.Url + "api/alert", Method = "POST", MaxAttempts = 2 }, Body = "{\"event_id\":\"" + id + "\",\"n\":" + i + "}" });
            }
            var duplicateEnqueue = outbox.Enqueue(new AlertEvent { Id = ids[0], WorkflowId = workflowId, StepId = stepIds[0], Target = new ApiTarget { Url = site.Url + "api/alert" } });
            while (site.AlertLog.TryDequeue(out _)) { }
            var timer = Stopwatch.StartNew();
            using var caller = new ApiCaller(new Uri(gateway.ProxyUri)) { Backoff = (_, _) => Task.CompletedTask };
            var vars = new WorkflowVariables();
            var workers = Enumerable.Range(0, 8).Select(w => Task.Run(async () =>
            {
                // Worker w takes every alert whose index ≡ w or w+1 (mod 8): each alert is attempted by two workers at once.
                for (var i = 0; i < ids.Count; i++)
                    if (i % 8 == w || i % 8 == (w + 1) % 8) await outbox.DeliverAsync(ids[i], caller, vars, _ => { }, CancellationToken.None);
            })).ToArray();
            await Task.WhenAll(workers);
            timer.Stop();
            var received = site.AlertLog.ToList();
            var keys = received.Select(r => r.IdempotencyKey).ToList();
            var sent = outbox.Sent().Count(a => a.WorkflowId == workflowId);
            Result($"{count} alerts delivered by 8 parallel workers (each alert attempted by two at once)",
                received.Count == count && keys.Distinct().Count() == count && keys.All(k => k != null && ids.Contains(k)) && sent == count && !duplicateEnqueue,
                $"received {received.Count}, distinct idempotency keys {keys.Distinct().Count()}, moved to sent {sent}, duplicate enqueue refused {!duplicateEnqueue}; {timer.Elapsed.TotalSeconds:0.0} s ({count / Math.Max(0.001, timer.Elapsed.TotalSeconds):0} alerts/s); outbox on disk {Size(outbox.DirectoryPath) / 1024} KB · {Memory()}");
        }

        // 3. a busy background job queue
        {
            var store = new BackgroundJobStore(Path.Combine(root, "BackgroundRuns"));
            var count = quick ? 100 : 500;
            var timer = Stopwatch.StartNew();
            var workflow = MonitoringChecks.Flow(site.Url + "price");
            var created = new System.Collections.Concurrent.ConcurrentBag<string>();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(t => Task.Run(() =>
            {
                for (var i = t; i < count; i += 4) created.Add(store.Enqueue(new BackgroundExecutionRequest { Workflow = workflow }).Id);
            })));
            timer.Stop();
            var jobs = store.GetJobs();
            Result($"{count} background jobs enqueued from 4 threads",
                jobs.Count == count && jobs.Select(j => j.Id).Distinct().Count() == count && created.Distinct().Count() == count,
                $"stored {jobs.Count}, distinct {jobs.Select(j => j.Id).Distinct().Count()}; {timer.Elapsed.TotalMilliseconds / count:0.0} ms per job; queue on disk {Size(store.RootDirectory) / 1048576.0:0.0} MB · {Memory()}");
        }

        // 4. repeated downloads through the real background engine
        {
            var runs = quick ? 8 : 30;
            var folder = Path.Combine(root, "downloads");
            var times = new List<double>(); var errors = new List<string>(); var paths = new List<string>();
            long firstPrivate = 0, firstHandles = 0;
            for (var i = 0; i < runs; i++)
            {
                var flow = MonitoringChecks.Flow(site.Url + "report");
                flow.Steps.Add(new WorkflowStep { Kind = "click", Label = "Generate report", Selector = "#generate", TimeoutMs = 5000, DelayMs = 0 });
                flow.Steps.Add(new WorkflowStep { Kind = "downloadFile", Label = "Download now", Selector = "role=link[name=\"Download now\"]", TimeoutMs = 10000, DelayMs = 0, Download = new() { Folder = folder, FileName = "Report_{counter}.{ext}", AllowedExtensions = { "csv" } } });
                flow.Steps.Add(new WorkflowStep { Kind = "setVariable", Label = "path", Assign = new() { new() { Name = "path", Value = "{{download.filePath}}" } } });
                var vars = new Dictionary<string, string>();
                var runner = new PlaywrightWorkflowRunner();
                var t = Stopwatch.StartNew();
                try
                {
                    await runner.RunAsync(flow, new() { UseWindowsCursor = false, Speed = 3 }, new()
                    {
                        ProfileDirectory = Path.Combine(root, "profiles", "dl" + i), ArtifactsDirectory = Path.Combine(root, "runs", "dl" + i), ProxyServer = gateway.ProxyUri,
                        Headless = true, CompletedVariables = v => { foreach (var (k, value) in v) vars[k] = value; }
                    }, CancellationToken.None);
                    paths.Add(vars.GetValueOrDefault("path") ?? "");
                }
                catch (Exception ex) { errors.Add($"run {i + 1}: {ex.Message.Split('\n')[0]}"); }
                times.Add(t.Elapsed.TotalSeconds);
                if (i == 1) { GC.Collect(); GC.WaitForPendingFinalizers(); process.Refresh(); firstPrivate = process.PrivateMemorySize64; firstHandles = process.HandleCount; }
            }
            GC.Collect(); GC.WaitForPendingFinalizers(); process.Refresh();
            var growth = (process.PrivateMemorySize64 - firstPrivate) / 1048576.0; var handleGrowth = process.HandleCount - firstHandles;
            var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.csv") : [];
            var ok = errors.Count == 0 && files.Length == runs && paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() == runs && paths.All(File.Exists) && growth < 150 && handleGrowth < 400;
            Result($"{runs} Background (Patchright) download runs in a row",
                ok,
                $"{files.Length} files, {paths.Distinct(StringComparer.OrdinalIgnoreCase).Count()} distinct names; run time first {times.FirstOrDefault():0.0} s, median {times.OrderBy(x => x).ElementAtOrDefault(times.Count / 2):0.0} s, last {times.LastOrDefault():0.0} s; " +
                $"after run 2 → end: private memory {growth:+0;-0} MB, handles {handleGrowth:+0;-0}; downloads {Size(folder) / 1024} KB, run folders {Size(Path.Combine(root, "runs")) / 1048576.0:0.0} MB" + (errors.Count > 0 ? "; errors: " + string.Join("; ", errors.Take(3)) : "") + $" · {Memory()}");
        }

        Line($"End: {Memory()}; test data {Size(root) / 1048576.0:0.0} MB in {root}");
        Line(passed ? "ALL PASSED" : "SOME FAILED");
        return passed;
    }
}
