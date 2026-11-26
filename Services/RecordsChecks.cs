using System.IO;
using System.Security.Cryptography;

namespace AutoWeaver.Services;

/// <summary>--records-check: the records database against record files in an isolated test data folder.</summary>
public static class RecordsChecks
{
    public static bool Run(string resultFile)
    {
        var lines = new List<string>(); var passed = true;
        void Result(string name, bool ok, string detail) { passed &= ok; lines.Add($"{(ok ? "PASS" : "FAIL")} · {name} · {detail}"); File.WriteAllLines(resultFile, lines); }
        var root = Path.Combine(AppPaths.DataRoot, "records-check", "Monitoring");
        var custom = Path.Combine(AppPaths.DataRoot, "records-check", "Chosen folder");
        var shopId = Guid.NewGuid().ToString("N"); var newsId = Guid.NewGuid().ToString("N");
        string Line(string version, string at, string url, string fields) => $"{{\"versionId\":\"{version}\",\"capturedAt\":\"{at}\",\"url\":\"{url}\",\"fields\":{fields}}}";
        void Write(string folder, params string[] content) { Directory.CreateDirectory(folder); File.WriteAllLines(Path.Combine(folder, "records.jsonl"), content); }
        Write(Path.Combine(root, "Shop prices-" + shopId[..8], "data"),
            Line("v1", "2026-11-10T09:00:00Z", "https://shop.example/list", "{\"name\":\"Kettle\",\"price\":\"£30.00\"}"),
            Line("v1", "2026-11-10T09:00:00Z", "https://shop.example/list", "{\"name\":\"Toaster\",\"price\":\"£25.00\"}"),
            Line("v2", "2026-11-11T09:00:00Z", "https://shop.example/list", "{\"name\":\"Kettle\",\"price\":\"£27.50\"}"),
            Line("v2", "2026-11-11T09:00:00Z", "https://shop.example/list", "{\"name\":\"Toaster\",\"price\":\"£25.00\"}"),
            "{ this line is damaged",
            Line("v3", "2026-11-12T09:00:00Z", "https://shop.example/list", "{\"name\":\"Kettle\",\"price\":\"=HYPERLINK(\\\"x\\\")\",\"tags\":[\"sale\",\"new\"]}"));
        Write(Path.Combine(custom, "data"),
            Line("n1", "2026-11-12T08:00:00Z", "https://news.example/", "{\"headline\":\"Kettle prices fall\"}"));
        Write(Path.Combine(root, "Old workflow-1234abcd", "data"), Line("o1", "2026-01-01T00:00:00Z", "https://old.example/", "{\"name\":\"Lamp\"}"));
        var files = Directory.GetFiles(Path.Combine(AppPaths.DataRoot, "records-check"), "records.jsonl", SearchOption.AllDirectories);
        string Hashes() => string.Join("|", files.OrderBy(f => f).Select(f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))) + File.GetLastWriteTimeUtc(f).Ticks));
        var before = Hashes();

        var workflows = new List<RecordsDatabase.Workflow> { new(shopId, "Shop prices", []), new(newsId, "News", [custom]) };
        var load = RecordsDatabase.Load(workflows, root);
        Result("All record files are found (the archive, a chosen folder, a deleted workflow's folder); a damaged line is skipped and counted",
            load.Files == 3 && load.Rows.Count == 7 && load.SkippedLines == 1 && load.Rows.Any(r => r.WorkflowName == "Old workflow (deleted workflow)"),
            $"{load.Files} files, {load.Rows.Count} records, {load.SkippedLines} skipped; workflows: {string.Join(", ", load.Rows.Select(r => r.WorkflowName).Distinct())}");
        var kettle = RecordsDatabase.Query(load.Rows, new() { Text = "kettle" });
        var shopOnly = RecordsDatabase.Query(load.Rows, new() { Text = "kettle", WorkflowId = shopId });
        var dated = RecordsDatabase.Query(load.Rows, new() { From = DateTimeOffset.Parse("2026-11-11T00:00:00Z"), To = DateTimeOffset.Parse("2026-11-11T23:59:59Z") });
        var field = RecordsDatabase.Query(load.Rows, new() { Field = "price", FieldValue = "25" });
        Result("Search across every field and workflow; filters by workflow, date range and one field",
            kettle.Count == 4 && shopOnly.Count == 3 && dated.Count == 2 && field.Count == 2,
            $"'kettle' → {kettle.Count} (3 records + 1 headline), in Shop prices → {shopOnly.Count}, 11 Nov → {dated.Count}, price contains 25 → {field.Count}");
        var history = RecordsDatabase.History(load.Rows, shopId, "name", "Kettle");
        var versions = RecordsDatabase.Versions(load.Rows, shopId);
        Result("Version history: the captures of a workflow, and one record across them with the fields that changed",
            versions.Count == 3 && history.Count == 3 && history[1].Changed.SequenceEqual(["price"]) && history[2].Changed.Contains("tags"),
            $"captures {string.Join(", ", versions.Select(v => v.VersionId + ":" + v.Records))}; Kettle: {string.Join(" → ", history.Select(h => h.Row.Fields["price"] + (h.Changed.Count > 0 ? " [" + string.Join(",", h.Changed) + "]" : "")))}");
        var csv = RecordsDatabase.ToCsv(shopOnly); var json = RecordsDatabase.ToJson(shopOnly);
        Result("Export: CSV with every field (a formula-like cell is neutralised) and JSON with timestamps and the workflow",
            csv.StartsWith("captured_at,workflow,version,url,name,price,tags") && csv.Contains("'=HYPERLINK") && csv.Contains("sale; new") && json.Contains("\"workflowId\": \"" + shopId + "\"") && json.Contains("2026-11-12T09:00:00.0000000+00:00"),
            $"CSV {csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length - 1} rows; JSON {json.Length} characters");
        Result("The record files were only read: every file is byte-for-byte and timestamp unchanged", Hashes() == before, $"{files.Length} files compared");
        // 0.20.4: one string per distinct field name across all records (memory per loaded record).
        var nameInstances = load.Rows.SelectMany(r => r.Fields.Keys).Where(k => k == "name").Distinct(ReferenceEqualityComparer.Instance).Count();
        Result("Loading shares one string per field name across records (0.20.4: memory per record)", nameInstances == 1, $"'name' held as {nameInstances} string instance(s) across {load.Rows.Count(r => r.Fields.ContainsKey("name"))} records");
        // 0.20.4: Current (the dataset now) with many captures: the latest full capture plus the incremental captures after it.
        {
            var many = new List<RecordRow>(); var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
            for (var c = 0; c < 400; c++)
                for (var i = 0; i < 50; i++)
                {
                    var fields = new Dictionary<string, string> { ["sku"] = "S" + (c % 10 == 0 ? i : (c * 7 + i) % 60), ["price"] = c + "." + i };
                    if (c % 10 != 0) fields[AutoWeaver.Services.Mapping.RecordMapper.IncrementalField] = "changed";
                    many.Add(new RecordRow("w", "Many captures", "v" + c, start.AddHours(c), "https://shop.example/", fields, "f", c * 50 + i));
                }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var latestSet = AutoWeaver.Services.Mapping.DatasetTools.Current(many, "w", "sku");
            var ms = clock.ElapsedMilliseconds;
            // Expected: the full capture v390 (50 records S0..S49), then incremental v391..v399, the newest version of each SKU winning.
            var expected = many.Where(r => r.VersionId == "v390" || int.Parse(r.VersionId[1..]) > 390).GroupBy(r => r.Fields["sku"]).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.CapturedAt).First().Fields["price"]);
            var same = latestSet.Count == expected.Count && latestSet.All(r => expected.TryGetValue(r.Fields["sku"], out var p) && p == r.Fields["price"]);
            Result("Dataset Manager: the current dataset from 400 captures (20,000 records) is the latest full capture plus later incremental changes, computed quickly (0.20.4)",
                same && ms < 2000, $"{latestSet.Count} current records (expected {expected.Count}), matches: {same}; {ms} ms");
        }

        // Writers: the Studio and the installed worker (another Windows session) append to the same records.jsonl.
        using (var probe = CrossProcessLock.Create("records-check-probe"))
        {
            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
            var global = Mutex.TryOpenExisting(@"Global\AutoWeaver-" + sid + "-records-check-probe", out var opened); opened?.Dispose();
            Result("Shared locks live in the Global namespace (the worker runs in session 0, the Studio in the desktop session)", global, global ? "Global\\AutoWeaver-<user SID>-… opened from a second handle" : "fell back to a per-session lock");
        }
        var flow = new AutoWeaver.Models.Workflow { Name = "Concurrent records" };
        var writes = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++)
                DataArchive.AppendRecords(flow, "", DataArchive.Begin(flow, "", "data", DateTimeOffset.UtcNow), [new() { ["writer"] = t.ToString(), ["n"] = i.ToString(), ["pad"] = new string('x', 2000) }], "https://example.test/");
        })).ToArray();
        Task.WaitAll(writes);
        var recordsFile = DataArchive.RecordsFile(flow, "");
        var concurrent = RecordsDatabase.Load([new(flow.Id, flow.Name, [])]);
        var mine = concurrent.Rows.Where(r => r.WorkflowId == flow.Id).ToList();
        Result("Records a run saves are the records the database shows (writer and reader agree on the file)", File.Exists(recordsFile) && mine.Count > 0, recordsFile.Replace(AppPaths.DataRoot, "<data>"));
        Result("8 writers × 25 appends at once (each with its own lock handle, as separate processes): every record whole, none lost or interleaved",
            mine.Count == 200 && mine.Select(r => r.Fields["writer"] + ":" + r.Fields["n"]).Distinct().Count() == 200 && File.ReadAllLines(recordsFile).All(l => l.Length == 0 || l.StartsWith('{') && l.EndsWith('}')),
            $"{mine.Count} records, {mine.Select(r => r.Fields["writer"] + ":" + r.Fields["n"]).Distinct().Count()} distinct, {concurrent.SkippedLines} damaged lines");
        // A write cut off mid-line (a killed process): the next append must not glue its first record onto the damaged line.
        File.AppendAllText(recordsFile, "{\"versionId\":\"cut\",\"capturedAt\":\"2026-11-1");
        DataArchive.AppendRecords(flow, "", DataArchive.Begin(flow, "", "data", DateTimeOffset.UtcNow), [new() { ["writer"] = "after", ["n"] = "0" }], "https://example.test/");
        var after = RecordsDatabase.Load([new(flow.Id, flow.Name, [])]);
        Result("After a write that was cut off mid-line, the next record is intact; only the damaged line is skipped",
            after.Rows.Any(r => r.WorkflowId == flow.Id && r.Fields.GetValueOrDefault("writer") == "after") && after.SkippedLines == concurrent.SkippedLines + 1,
            $"new record {(after.Rows.Any(r => r.Fields.GetValueOrDefault("writer") == "after") ? "found" : "MISSING")}; damaged lines {concurrent.SkippedLines} → {after.SkippedLines}");
        // Records written by 0.11-0.13 went to <workflow>\records.jsonl (one level above data\): they must still be shown.
        var legacyFlow = new AutoWeaver.Models.Workflow { Name = "Legacy records" };
        var legacyFolder = Path.GetDirectoryName(DataArchive.FolderFor(legacyFlow, "", "data"))!;
        Directory.CreateDirectory(legacyFolder);
        File.WriteAllLines(Path.Combine(legacyFolder, "records.jsonl"), [Line("old", "2026-10-01T09:00:00Z", "https://legacy.example/", "{\"name\":\"From 0.13\"}")]);
        var legacy = RecordsDatabase.Load([new(legacyFlow.Id, legacyFlow.Name, [])]);
        Result("Records saved by 0.11-0.13 (legacy location) are still found, with their workflow",
            legacy.Rows.Any(r => r.WorkflowId == legacyFlow.Id && r.Fields.GetValueOrDefault("name") == "From 0.13"), $"{legacy.Rows.Count(r => r.WorkflowId == legacyFlow.Id)} legacy record(s) found");
        // ------------------------------------------------------------------ Dataset Manager (0.18)
        var ds = new AutoWeaver.Models.Workflow { Name = "Dataset check" };
        Dictionary<string, object?> R(string sku, string price, string? change = null) { var r = new Dictionary<string, object?> { ["sku"] = sku, ["price"] = price }; if (change != null) { r["_change"] = change; r["_incremental"] = "1"; } return r; }
        var now = DateTimeOffset.UtcNow;
        DataArchive.AppendRecords(ds, "", DataArchive.Begin(ds, "", "data", now.AddDays(-40)), [R("A", "1"), R("B", "2"), R("C", "3")], "https://shop.example/");
        DataArchive.AppendRecords(ds, "", DataArchive.Begin(ds, "", "data", now.AddDays(-1)), [R("A", "1"), R("B", "5"), R("D", "4"), R("D", "4")], "https://shop.example/");
        var loaded = RecordsDatabase.Load([new(ds.Id, ds.Name, [])]).Rows.Where(r => r.WorkflowId == ds.Id).ToList();
        var captures = RecordsDatabase.Versions(loaded, ds.Id);
        var older = AutoWeaver.Services.Mapping.DatasetTools.Capture(loaded, ds.Id, captures[1].VersionId);
        var newer = AutoWeaver.Services.Mapping.DatasetTools.Capture(loaded, ds.Id, captures[0].VersionId);
        var diff = AutoWeaver.Services.Mapping.DatasetTools.Compare(older, newer, "sku");
        Result("Dataset Manager: comparing two captures finds added, removed and changed records with the changed fields",
            diff.Added.Count == 1 && diff.Added[0].Fields["sku"] == "D" && diff.Removed.Count == 1 && diff.Removed[0].Fields["sku"] == "C"
            && diff.Changed.Count == 1 && diff.Changed[0].Fields.Single() is ("price", "2", "5") && diff.Unchanged == 1,
            $"added {diff.Added.Count}, removed {diff.Removed.Count}, changed {diff.Changed.Count} ({string.Join(", ", diff.Changed.SelectMany(c => c.Fields).Select(f => $"{f.Field} {f.Old}→{f.New}"))}), unchanged {diff.Unchanged}");
        var duplicates = AutoWeaver.Services.Mapping.DatasetTools.Duplicates(newer, "sku");
        var current = AutoWeaver.Services.Mapping.DatasetTools.Current(loaded, ds.Id, "sku");
        Result("Dataset Manager: duplicates within a capture are found; the current dataset of full captures is the latest capture, each record once",
            duplicates.Count == 1 && duplicates[0].Count() == 2 && current.Count == 3 && current.All(r => r.VersionId == captures[0].VersionId),   // each record once (D was read twice)
            $"duplicate groups {duplicates.Count}; current records {current.Count}");
        // An incremental capture (only the changed record, marked) merges into the current dataset.
        DataArchive.AppendRecords(ds, "", DataArchive.Begin(ds, "", "data", now), [R("B", "7", "changed")], "https://shop.example/");
        loaded = RecordsDatabase.Load([new(ds.Id, ds.Name, [])]).Rows.Where(r => r.WorkflowId == ds.Id).ToList();
        current = AutoWeaver.Services.Mapping.DatasetTools.Current(loaded, ds.Id, "sku");
        Result("Dataset Manager: an incremental capture merges into the current records (latest value of each record)",
            current.Count(r => r.Fields["sku"] == "B") == 1 && current.First(r => r.Fields["sku"] == "B").Fields["price"] == "7" && current.Any(r => r.Fields["sku"] == "A") && !current.Any(r => r.Fields["sku"] == "C"),
            $"current: {string.Join(", ", current.Select(r => r.Fields["sku"] + "=" + r.Fields["price"]).OrderBy(x => x))}");
        var hostile = new RecordRow(ds.Id, ds.Name, "v", now, "https://shop.example/", new Dictionary<string, string> { ["sku"] = "=HYPERLINK(\"x\")", ["price"] = "1,5" }, "", 1);
        var exportedCsv = AutoWeaver.Services.Mapping.DatasetTools.Export([hostile], [new("sku", "Product code"), new("price", "Price (GBP)")], "csv", includeSource: false);
        var jsonl = AutoWeaver.Services.Mapping.DatasetTools.Export([hostile, hostile], [new("price", "amount")], "jsonl", includeSource: true);
        Result("Dataset Manager: exports use the chosen fields and names; spreadsheet formulas are neutralised; JSON Lines has one record per line",
            exportedCsv.StartsWith("Product code,Price (GBP)\r\n", StringComparison.Ordinal) && exportedCsv.Contains("'=HYPERLINK") && exportedCsv.Contains("\"1,5\"") && jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 2 && jsonl.Contains("\"amount\":\"1,5\""),
            exportedCsv.Replace("\r\n", " | "));
        var recordsPath = DataArchive.RecordsFile(ds, "");
        var backup = recordsPath + ".before-retention";
        var (keptCount, removedCount) = AutoWeaver.Services.Mapping.DatasetTools.ApplyRetention(recordsPath, now.AddDays(-10), p => File.Move(p, backup, overwrite: true));   // stands in for the Recycle Bin (which moves the file)
        var afterRetention = RecordsDatabase.Load([new(ds.Id, ds.Name, [])]).Rows.Where(r => r.WorkflowId == ds.Id).ToList();
        Result("Dataset Manager: retention removes only records older than the limit, keeping the original file recoverable",
            removedCount == 3 && keptCount == 5 && afterRetention.Count == 5 && afterRetention.All(r => r.CapturedAt >= now.AddDays(-10)) && File.Exists(backup) && File.ReadAllLines(backup).Length == 8,
            $"kept {keptCount}, removed {removedCount}; original kept for recovery: {File.Exists(backup)}");

        lines.Add(passed ? "ALL PASSED" : "SOME FAILED");
        File.WriteAllLines(resultFile, lines);
        return passed;
    }
}
