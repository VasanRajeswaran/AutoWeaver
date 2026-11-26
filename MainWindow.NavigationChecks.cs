using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Navigation;

namespace AutoWeaver;

/// <summary>
/// --dynamic-navigation-check: a workflow recorded against version 1 of a report website still completes when the
/// website regenerates its links (new report ID, new session value), and stops when the same link leads to another
/// report, another address shape is used, or the site sends a sign-in page. Studio recording proves what is captured;
/// both engines replay. Loopback only; browser input only.
/// </summary>
public partial class MainWindow
{
    internal static async Task CheckDynamicNavigationAsync(string file)
    {
        var lines = new List<string> { "INFO · loopback report website only; the workflow is recorded in the Studio against version 1, then replayed by both engines against changed versions." };
        var ok = true;
        void Result(string engine, string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {engine} · {name} · {detail}"); File.WriteAllLines(file, lines); }
        void Info(string text) { lines.Add("INFO · " + text); File.WriteAllLines(file, lines); }
        await using var site = new NavigationFixtureSite();
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        WorkflowStep? recordedCheckpoint = null;
        string recordedUrl = "";
        var scenarios = new List<(string Name, NavigationFixtureSite.Version Mode, Func<Workflow> Build, bool ShouldPass, string MustMention, string? ExportedOnly)>();
        try
        {
            window.Show();
            var timer = Stopwatch.StartNew();
            while (!window._ready && timer.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(30);
            var engine = window._engine;
            engine.Proxy.UseDirect();
            window._browserSettings.MouseMode = MouseModes.BrowserOnly;

            // ---------------------------------------------------------- Recording (version 1)
            site.Mode = NavigationFixtureSite.Version.One;
            await engine.NavigateAsync(site.Url + "reports");
            var candidates = await engine.ExecuteScriptAsync("JSON.stringify(window.__autoweaver.candidatesFor(document.querySelector('a')))");
            var parsed = JsonSerializer.Deserialize<string[]>(JsonSerializer.Deserialize<string>(candidates)!)!;
            Result("Studio", "A link whose address carries a record ID and a session value is recorded by what it says (role/name or text), not its address",
                !parsed.Any(c => c.StartsWith("a[href", StringComparison.Ordinal)) && parsed.Any(c => c.StartsWith("role=link", StringComparison.Ordinal) || c.StartsWith("text=", StringComparison.Ordinal)), string.Join(" | ", parsed));
            var recorded = new List<WorkflowStep>();
            void OnRecorded(WorkflowStep s) => recorded.Add(s);
            engine.StepRecorded += OnRecorded;
            await engine.StartRecordingAsync(includeStartingPage: false);
            await engine.ExecuteScriptAsync("setTimeout(() => location.href = document.querySelector('a').href, 50)");   // the page navigates (as after a click)
            await Until(() => recorded.Any(s => s is { Kind: "navigate", Value: "checkpoint", Intent: not null }), 10);
            await engine.StopRecordingAsync();
            engine.StepRecorded -= OnRecorded;
            recordedCheckpoint = recorded.LastOrDefault(s => s is { Kind: "navigate", Value: "checkpoint" });
            recordedUrl = recordedCheckpoint?.Url ?? "";
            Result("Studio", "Recording a page change keeps what it reached: the page title and main heading",
                recordedCheckpoint?.Intent is { Title: "Monthly Sales · Reports", Heading: "Monthly Sales" } && recordedUrl.Contains("id=48291"),
                $"checkpoint {Redact(recordedUrl)}; title '{recordedCheckpoint?.Intent?.Title}', heading '{recordedCheckpoint?.Intent?.Heading}'");

            Workflow Recorded(NavigationIntent? intent, string? url = null)
            {
                var w = new Workflow { Name = "Export monthly sales", StartUrl = site.Url + "reports", ExecutionMode = "background" };
                w.Steps.Add(new WorkflowStep { Kind = "click", Label = "Monthly Sales", Selector = "role=link[name=\"Monthly Sales\"]", TimeoutMs = 6000, DelayMs = 0, Url = site.Url + "reports" });
                w.Steps.Add(new WorkflowStep { Kind = "navigate", Label = "Wait for page navigation", Url = url ?? recordedUrl, Value = "checkpoint", TimeoutMs = 6000, DelayMs = 0, Intent = intent });
                w.Steps.Add(new WorkflowStep { Kind = "click", Label = "Export", Selector = "#export", TimeoutMs = 6000, DelayMs = 0,
                    Outcome = new StepOutcome { Kind = "response", TimeoutMs = 5000, Network = new NetworkExpectation { UrlContains = "/api/export", JsonPath = "report", JsonExpected = "Monthly Sales" } } });
                w.Steps.Add(new WorkflowStep { Kind = "waitText", Label = "Exported", Selector = "#result", Value = "Exported Monthly Sales", TimeoutMs = 5000, DelayMs = 0 });
                return w;
            }
            var intent = recordedCheckpoint?.Intent ?? new NavigationIntent { Title = "Monthly Sales · Reports", Heading = "Monthly Sales" };
            NavigationIntent With(string name, string rule) => new() { Title = intent.Title, Heading = intent.Heading, LinkText = intent.LinkText, Parts = { new UrlPartRule { Name = name, Rule = rule } } };
            scenarios.AddRange(new (string, NavigationFixtureSite.Version, Func<Workflow>, bool, string, string?)[]
            {
                ("Version 2: the same report under a new ID and session value: the current link is followed, the page is verified, the export completes", NavigationFixtureSite.Version.Two, () => Recorded(intent), true, "", "Monthly Sales"),
                ("Negative: the same link now leads to another report: the run stops before exporting anything", NavigationFixtureSite.Version.Negative, () => Recorded(intent), false, "Quarterly Costs", null),
                ("Path IDs: the report ID moved into the path; same report: completes", NavigationFixtureSite.Version.PathIds, () => Recorded(intent, site.Url + "reports/48291/view"), true, "", "Monthly Sales"),
                ("A sign-in redirect is never taken for the destination (its Export button is not pressed)", NavigationFixtureSite.Version.SignInRedirect, () => Recorded(intent), false, "sign-in page", null),
                ("A record ID marked 'must stay the same' stops the run when it changes, even if the page looks the same", NavigationFixtureSite.Version.Two, () => Recorded(With("id", "mustMatch")), false, "requires it to stay the same", null),
            });

            // ---------------------------------------------------------- Studio replay
            foreach (var (name, mode, build, shouldPass, mention, exported) in scenarios)
            {
                site.Mode = mode;
                while (site.Exports.TryDequeue(out _)) { }
                var error = ""; var passed = false;
                try { await engine.NavigateAsync(site.Url + "reports"); await engine.ReplayAsync(build(), new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, CancellationToken.None); passed = true; }
                catch (Exception ex) { error = ex.Message; }
                var exports = site.Exports.ToList();
                var good = passed == shouldPass && (shouldPass || error.Contains(mention, StringComparison.OrdinalIgnoreCase)) && (exported == null ? exports.Count == 0 : exports.SequenceEqual([exported]));
                Result("Studio", name, good, $"passed {passed}; exports [{string.Join(", ", exports)}]; {(passed ? "" : Cut(Redact(error)))}");
            }
            // Before/after: the same negative case with a checkpoint recorded before 0.16.0 (no intent) keeps its original rule.
            site.Mode = NavigationFixtureSite.Version.Negative;
            while (site.Exports.TryDequeue(out _)) { }
            var legacyPassed = false;
            try { await engine.NavigateAsync(site.Url + "reports"); var legacy = Recorded(null); legacy.Steps[2].Outcome = null; legacy.Steps.RemoveAt(3); await engine.ReplayAsync(legacy, new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, CancellationToken.None); legacyPassed = true; }
            catch (Exception) { }
            Info($"Before/after (Studio): a checkpoint without a recorded intent (workflows recorded before 0.16.0) keeps the original rule (same website + the next button renders): in the negative case it {(legacyPassed ? "continued and exported [" + string.Join(", ", site.Exports) + "]" : "stopped")}. Re-recording the page change, or adding page identity to the checkpoint, applies the new protection.");
        }
        catch (Exception ex) { Result("Studio", "Studio checks could not complete", false, ex.GetType().Name + ": " + ex.Message); }
        finally { window.Close(); }

        // ---------------------------------------------------------- Background replay (same recorded workflow)
        var root = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "dynamic-navigation-check");
        using var gateway = new BrowserProxyGateway();
        gateway.Start(); gateway.UseDirect();
        var counter = 0;
        foreach (var (name, mode, build, shouldPass, mention, exported) in scenarios)
        {
            site.Mode = mode;
            while (site.Exports.TryDequeue(out _)) { }
            var runner = new PlaywrightWorkflowRunner();
            var error = ""; var passed = false;
            try
            {
                var n = "run" + (++counter);
                await runner.RunAsync(build(), new ReplayOptions { UseWindowsCursor = false, Speed = 3 }, new BackgroundBrowserOptions
                { ProfileDirectory = Path.Combine(root, "profiles", n), ArtifactsDirectory = Path.Combine(root, "runs", n), ProxyServer = gateway.ProxyUri, Headless = true }, CancellationToken.None);
                passed = true;
            }
            catch (Exception ex) { error = ex.Message; }
            var exports = site.Exports.ToList();
            var good = passed == shouldPass && (shouldPass || error.Contains(mention, StringComparison.OrdinalIgnoreCase)) && (exported == null ? exports.Count == 0 : exports.SequenceEqual([exported]));
            Result("Background", name, good, $"passed {passed}; exports [{string.Join(", ", exports)}]; {(passed ? "" : Cut(Redact(error)))}");
        }

        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))}");
        await File.WriteAllLinesAsync(file, lines);
    }

    private static string Redact(string text) => Services.Observation.Redaction.Text(text, 2000);
}
