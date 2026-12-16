using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Regression checks (no administrator rights, no network): a test process cannot touch real data, engines,
/// production firewall rules, real scheduled tasks or real updates; and the start-up security policy always fails
/// closed (no private browser, enforcement required without rules, unreadable settings, the installed Edge).
/// </summary>
public static class IsolationChecks
{
    public static async Task<bool> RunAsync(string reportFile)
    {
        var report = new StringBuilder(); var ok = true;
        void Result(string name, bool pass, string detail) { ok &= pass; report.AppendLine($"{(pass ? "PASS" : "FAIL")} · {name} · {detail}"); }
        bool Throws(Action action, string expect)
        {
            try { action(); return false; }
            catch (Exception ex) { return ex.Message.Contains(expect, StringComparison.OrdinalIgnoreCase); }
        }
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var realData = Path.Combine(local, AppPaths.FolderName);
            var realEngines = EngineStore.RealRoot;
            string Snapshot()
            {
                // Every file of the real data folder (except logs that the running production app itself appends to).
                if (!Directory.Exists(realData)) return "(no real data folder)";
                var lines = Directory.EnumerateFiles(realData, "*", SearchOption.AllDirectories)
                    .Where(f => !f.EndsWith(".log", StringComparison.OrdinalIgnoreCase) && !f.Contains(@"\BrowserProfile\", StringComparison.OrdinalIgnoreCase) && !f.Contains(@"\leases\", StringComparison.OrdinalIgnoreCase))
                    .Select(f => { var i = new FileInfo(f); return $"{f}|{i.Length}|{i.LastWriteTimeUtc.Ticks}"; }).OrderBy(x => x, StringComparer.Ordinal);
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));
            }
            string Tasks()
            {
                using var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/Query /FO CSV /NH") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
                var text = p.StandardOutput.ReadToEnd(); p.WaitForExit(20000);
                return string.Join("|", text.Split('\n').Where(l => l.Contains("AutoWeaver", StringComparison.OrdinalIgnoreCase)).Select(l => l.Split(',')[0].Trim('"')).Distinct().OrderBy(x => x));
            }
            var before = Snapshot(); var tasksBefore = Tasks();

            // 1. Paths.
            var root = TestIsolation.Root ?? "";
            Result("A test process has its own data and engines folders",
                TestIsolation.Active && AppPaths.DataRoot.StartsWith(root, StringComparison.OrdinalIgnoreCase) && EngineStore.Root.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && !AppPaths.DataRoot.StartsWith(realData, StringComparison.OrdinalIgnoreCase) && !EngineStore.Root.StartsWith(realEngines, StringComparison.OrdinalIgnoreCase),
                $"data {AppPaths.DataRoot}; engines {EngineStore.Root}");
            Result("Pointing a test at the real folders is refused",
                Throws(() => TestIsolation.Resolve(realData, "Data", true, root, realData), "never use the real") && Throws(() => TestIsolation.Resolve(realEngines, "Engines", true, root, realEngines), "never use the real"),
                "explicit real paths rejected");
            Result("Normal processes still use the real folders", TestIsolation.Resolve(realData, "Data", false, null, null) == realData && !TestIsolation.IsTest(["--background-worker", "--server-worker"], null) && TestIsolation.IsTest(["--background-worker"], @"C:\x"),
                "path rule unchanged outside tests; children of a test inherit isolation");

            // 1b. Read-only use of the installed engines (the kill switch installer's leak checks): every write is refused.
            var realEnginesHash = Directory.Exists(realEngines) ? string.Join("|", Directory.EnumerateFiles(realEngines, "*", SearchOption.AllDirectories).Select(f => f + new FileInfo(f).Length + new FileInfo(f).LastWriteTimeUtc.Ticks).Order()) : "";
            Environment.SetEnvironmentVariable("AW_ENGINES_DIR", realEngines); Environment.SetEnvironmentVariable(TestIsolation.EnginesReadOnlyVariable, "1");
            try
            {
                var readsReal = EngineStore.Root == realEngines;
                var refused = Throws(() => EngineStore.Save(EngineStore.Load()), "read-only") && Throws(() => EngineStore.TryLock()?.Dispose(), "read-only")
                    && Throws(() => EngineStore.Collect(EngineStore.Load()), "read-only") && Throws(() => EngineStore.Rollback(EngineStore.Patchright, "probe"), "read-only");
                EngineStore.Log("must not be written"); EngineStore.LeaseCurrent(realEngines);
                var unchanged = (Directory.Exists(realEngines) ? string.Join("|", Directory.EnumerateFiles(realEngines, "*", SearchOption.AllDirectories).Select(f => f + new FileInfo(f).Length + new FileInfo(f).LastWriteTimeUtc.Ticks).Order()) : "") == realEnginesHash;
                Result("Read-only use of the installed engines refuses every change", readsReal && refused && unchanged, $"root {EngineStore.Root}; save, lock, collect, rollback refused; log and lease skipped; folder unchanged: {unchanged}");
            }
            finally { Environment.SetEnvironmentVariable(TestIsolation.EnginesReadOnlyVariable, null); Environment.SetEnvironmentVariable("AW_ENGINES_DIR", null); }
            Result("Without the read-only flag the real engines folder stays refused", Throws(() => TestIsolation.Resolve(realEngines, "Engines", true, root, realEngines), "never use the real"), "explicit real engines path rejected");

            // 2. Everything a test writes lands in the test folders.
            var workflows = new WorkflowStore();
            workflows.Save(new Workflow { Name = "Isolation probe", StartUrl = "https://practice.autoweaver.local/", Steps = new() { new() { Kind = "click", Label = "x", Selector = "#x" } } });
            new ScheduleStore().Save([]);
            var settings = new BrowserSettingsStore(); settings.Save(settings.Load("Mozilla/5.0 probe"));
            JobReporting.Root = Path.Combine(AppPaths.DataRoot, "JobReports");
            JobReporting.Save(false, "https://example.test/api.php", "");
            var queue = new BackgroundJobStore(); _ = queue.GetJobs();
            var manifest = EngineStore.Load(); manifest.TestNewerVersions = false; EngineStore.Save(manifest);
            EngineMaintenance.RequestCheckNow();
            var started = EngineMaintenance.StartUpdateIfDue(null);
            Result("Stores, queue, engine manifest and update requests write only to the test folders",
                workflows.DirectoryPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) && queue.RootDirectory.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(EngineStore.Root, "manifest.json")) && EngineMaintenance.ExpediteFlag.StartsWith(root, StringComparison.OrdinalIgnoreCase),
                $"workflows {workflows.DirectoryPath}");
            Result("A test never starts a real update pass", !started, "StartUpdateIfDue returned false with a check requested");

            // 3. Seeded copies are copies.
            var realProfiles = Path.Combine(realData, "VpnProfiles"); var testProfiles = new VpnProfileStore().DirectoryPath;
            var realCount = Directory.Exists(realProfiles) ? Directory.GetFiles(realProfiles, "*", SearchOption.AllDirectories).Length : 0;
            var testCount = Directory.Exists(testProfiles) ? Directory.GetFiles(testProfiles, "*", SearchOption.AllDirectories).Length : 0;
            if (testCount > 0) File.WriteAllText(Path.Combine(testProfiles, "isolation-probe.tmp"), "x");
            Result("VPN configurations are available to tests as copies only", testCount == realCount && testProfiles.StartsWith(root, StringComparison.OrdinalIgnoreCase), $"{testCount} file(s) copied; real folder not written");

            // 4. Production firewall rules and tasks cannot be changed from a test.
            Result("A test cannot change the production firewall group",
                Throws(() => FirewallEnforcement.Sync([Environment.ProcessPath!]), "test firewall group") && Throws(() => FirewallEnforcement.Remove(), "test firewall group"), "sync and remove refused");
            Result("Firewall sync refuses an empty or missing program list (cannot strip protection)",
                Throws(() => FirewallEnforcement.Sync([], "AutoWeaver Isolation TEST"), "No executable") && Throws(() => FirewallEnforcement.Sync([@"C:\missing\nothing.exe"], "AutoWeaver Isolation TEST"), "No executable"), "nothing changed");

            // 5. Enforcement can only fail closed.
            var policy = FirewallEnforcement.MachinePolicy;
            try
            {
                FirewallEnforcement.MachinePolicy = () => null;
                var offByDefault = !FirewallEnforcement.Required();
                FirewallEnforcement.MachinePolicy = () => "required";
                var machine = FirewallEnforcement.Required();
                FirewallEnforcement.MachinePolicy = () => null;
                File.WriteAllText(Path.Combine(EngineStore.Root, "manifest.json"), "{ this is not json");
                var corrupt = FirewallEnforcement.Required();
                File.WriteAllText(Path.Combine(EngineStore.Root, "manifest.json"), JsonSerializer.Serialize(new EngineManifest { FirewallEnforcement = "required" }));
                var manifestRequired = FirewallEnforcement.Required();
                var refuses = Throws(() => FirewallEnforcement.RequireBeforeStart(Environment.ProcessPath!), "did not start");
                Result("Enforcement fails closed", offByDefault && machine && corrupt && manifestRequired && refuses,
                    $"off only when nothing requires it: {offByDefault}; machine policy: {machine}; unreadable manifest counts as required: {corrupt}; manifest: {manifestRequired}; start without rules refused: {refuses}");
                File.WriteAllText(Path.Combine(EngineStore.Root, "manifest.json"), JsonSerializer.Serialize(new EngineManifest()));
            }
            finally { FirewallEnforcement.MachinePolicy = policy; }

            // 6. Browser start-up policy, in real child processes (each with its own engines folder).
            async Task<string> FirstCheckError(string enginesManifest, string? browser)
            {
                var engines = Path.Combine(root, "policy-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(engines);
                File.WriteAllText(Path.Combine(engines, "manifest.json"), enginesManifest);
                var output = Path.Combine(AppContext.BaseDirectory, "background-engine-checks");
                var known = Directory.Exists(output) ? Directory.GetDirectories(output).ToHashSet() : [];
                var start = new ProcessStartInfo(Environment.ProcessPath!, "--background-engine-check") { UseShellExecute = false, CreateNoWindow = true };
                start.Environment["AW_ENGINES_DIR"] = engines; start.Environment["AW_ENGINE_BROWSER"] = browser ?? ""; start.Environment["AW_CHECK_FILTER"] = "Semantic fallback";
                start.Environment["AW_ENGINE_PATCHRIGHT"] = ""; start.Environment["AW_ENGINE_REPORT"] = "";
                using var process = Process.Start(start)!;
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
                var run = Directory.GetDirectories(output).Where(d => !known.Contains(d)).OrderBy(Directory.GetCreationTimeUtc).LastOrDefault();
                var file = run == null ? null : Path.Combine(run, "background-browser-checks.json");
                if (file == null || !File.Exists(file)) return "(no result)";
                using var json = JsonDocument.Parse(File.ReadAllText(file));
                var first = json.RootElement.GetProperty("checks")[0];
                return first.GetProperty("passed").GetBoolean() ? "(the run started)" : first.GetProperty("error").GetString() ?? "";
            }
            var none = await FirstCheckError("{}", null);
            Result("No verified private browser and no explicit Edge: the run refuses (no silent fallback)", none.Contains("never falls back", StringComparison.Ordinal), none);
            var strictMissing = await FirstCheckError("{\"FirewallEnforcement\":\"required\"}", Environment.ProcessPath);
            Result("Enforcement required, rules missing: the browser does not start", strictMissing.Contains("did not start", StringComparison.Ordinal), strictMissing);
            var strictEdge = await FirstCheckError("{\"FirewallEnforcement\":\"required\"}", "edge");
            Result("Enforcement required: the installed Edge is refused", strictEdge.Contains("cannot be isolated", StringComparison.Ordinal), strictEdge);
            var corruptManifest = await FirstCheckError("{ not json", Environment.ProcessPath);
            Result("Unreadable engine settings: treated as enforcement required", corruptManifest.Contains("did not start", StringComparison.Ordinal), corruptManifest);

            // 7. The official fixed-version list parser (format of Microsoft's download page).
            var sample = "\"x64\",\"https:\\u002F\\u002Fmsedge.sf.dl.delivery.mp.microsoft.com\\u002Ffilestreamingservice\\u002Ffiles\\u002F9d6605ff-c172-41a1-8116-e1bb02b93a01\\u002FMicrosoft.WebView2.FixedVersionRuntime.157.0.4341.60.x64.cab\",\"https:\\u002F\\u002Fmsedge.sf.dl.delivery.mp.microsoft.com\\u002Ffilestreamingservice\\u002Ffiles\\u002Faaaaaaaa-c172-41a1-8116-e1bb02b93a01\\u002FMicrosoft.WebView2.FixedVersionRuntime.156.0.4314.58.x64.cab\",\"…x86.cab\"";
            var parsed = EngineUpdater.FixedVersionPackages(sample);
            Result("Microsoft's fixed-version list is parsed (x64 only)", parsed.Count == 2 && parsed.Any(p => p.Version == "157.0.4341.60" && p.Url.StartsWith("https://msedge.sf.dl.delivery.mp.microsoft.com/", StringComparison.Ordinal)) && EngineUpdater.FixedVersionPackages("<html>nothing here</html>").Count == 0,
                string.Join(", ", parsed.Select(p => p.Version)));

            // 8. The real data folder and real scheduled tasks are exactly as before.
            var after = Snapshot(); var tasksAfter = Tasks();
            Result("The real data folder is unchanged", before == after, before == after ? "identical file list, sizes and times" : "CHANGED");
            Result("Real scheduled tasks are unchanged", tasksBefore == tasksAfter, tasksAfter.Length == 0 ? "(none installed)" : tasksAfter);
        }
        catch (Exception ex) { Result("Isolation checks", false, ex.ToString()); }
        await File.WriteAllTextAsync(reportFile, (ok ? "passed" : "FAILED") + Environment.NewLine + report);
        return ok;
    }
}
