using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Models;
using AutoWeaver.Services;
using AutoWeaver.Services.Recipes;
using Microsoft.Playwright;

namespace AutoWeaver;
public partial class MainWindow
{
    internal static async Task CheckRecipePerformanceAsync(string report)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Isolation required.");
        File.WriteAllText(report, "Local browser matching benchmark; two targets per recipe, twenty samples per size (forward/reverse/seeded catalog order). Not a whole-workflow throughput benchmark.\n");
        await using var site = new RecipeFixtureSite();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        async Task Benchmark(string engine, string version, Func<string, Task<string>> evaluate, Func<IReadOnlyList<WorkflowStep>,CancellationToken,Task<RecipeTargetState[]>> read)
        {
            async Task<RecipePageState> Capture(CancellationToken ct) => JsonSerializer.Deserialize<RecipePageState>(await evaluate("(" + RecipeRecoveryCoordinator.PageScript + ")()").WaitAsync(ct))!;
            async Task<RecipeTargetState> Probe(WorkflowStep step, CancellationToken ct) => (await read([step],ct))[0];
            var snapshotTimes = new List<double>();
            for (var i = 0; i < 30; i++) { var watch = Stopwatch.StartNew(); await Capture(timeout.Token); snapshotTimes.Add(watch.Elapsed.TotalMilliseconds); }
            static double P(List<double> data, double fraction) => data.Order().ElementAt(Math.Min(data.Count - 1, (int)Math.Ceiling(data.Count * fraction) - 1));
            File.AppendAllText(report, $"{engine} {version}: snapshot median {P(snapshotTimes,.5):F1} ms; p95 {P(snapshotTimes,.95):F1} ms\n");
            foreach (var size in new[] { 1, 5, 10, 50, 100, 500, 1000, 5000 })
            {
                var manifest = new RecipeRunManifest { WorkflowId = Guid.NewGuid().ToString("N"), MatchingEnabled = true };
                for (var i = 0; i < size; i++)
                {
                    var id = Guid.NewGuid().ToString("N"); var page = Guid.NewGuid().ToString("N");
                    var name = i == size - 1 ? "first" : "absent-" + i;
                    manifest.Versions.Add(new() { RecipeId = id, RevisionId = Guid.NewGuid().ToString("N"), Latest = true, Name = name, Number = 1,
                        Recording = new() { StartUrl = site.Url, Steps = new() {
                            new() { Kind = "fill", Selector = "#" + name, Url = site.Url, Value = "fixture", Hints = new() { Tag = "input", Role = "textbox", Name = name + " detail", Label = name + " detail" }, Page = new() { Id = page } },
                            new() { Kind = "click", Selector = "#next1", Url = site.Url, Hints = new() { Tag = "button", Role = "button", Name = "Continue first", Text = "Continue first" }, Page = new() { Id = page } }
                        } } });
                }
                manifest.DefaultRecipeId = manifest.Versions[0].RecipeId;
                var expectedRecipe=manifest.Versions[^1].RecipeId; var order=new Random(20261210);
                var elapsed = new List<double>(); var cold = new List<double>();
                var allocated = GC.GetTotalAllocatedBytes(); var cpu = Process.GetCurrentProcess().TotalProcessorTime;
                for (var sample = 0; sample < 20; sample++)
                {
                    if(sample%3==1)manifest.Versions.Reverse();
                    if(sample%3==2)manifest.Versions=manifest.Versions.OrderBy(_=>order.Next()).ToList();
                    var watch = Stopwatch.StartNew(); var coordinator = new RecipeRecoveryCoordinator(manifest); cold.Add(watch.Elapsed.TotalMilliseconds);
                    var metrics=new RecipeRecoveryMetrics(); watch.Restart(); var found = await coordinator.FindAsync(Capture, Probe, x => x, _ => { }, timeout.Token, probeBatch: read, metrics: metrics);
                    if(sample==0)File.AppendAllText(report,$"{engine} {size} profile: {JsonSerializer.Serialize(metrics)}\n");
                    elapsed.Add(watch.Elapsed.TotalMilliseconds);
                    if (found?.Version.RecipeId != expectedRecipe) throw new InvalidOperationException(engine + " failed to select the unique compatible recipe at catalog size " + size);
                }
                File.AppendAllText(report, $"{engine}: {size} recipes, index median {P(cold,.5):F2} ms; match median {P(elapsed,.5):F1} ms, observed p95 of 20 {P(elapsed,.95):F1} ms, max {elapsed.Max():F1} ms; allocated {(GC.GetTotalAllocatedBytes()-allocated)/1048576d:F1} MiB; host CPU {(Process.GetCurrentProcess().TotalProcessorTime-cpu).TotalMilliseconds:F0} ms; host working set {Environment.WorkingSet/1048576d:F0} MiB\n");
            }

            // A denser page and heavily overlapping catalog exercise work beyond one
            // missing field per candidate. Fixture DOM only: no external navigation.
            await evaluate("(() => {document.body.innerHTML=Array.from({length:12},(_,i)=>'<label>Detail '+i+'<input id=detail'+i+'></label>').join('');return 'ready';})()");
            foreach (var overlap in new[] { false, true })
            {
                var manifest = new RecipeRunManifest { WorkflowId = "dense", MatchingEnabled = true };
                for (var i=0;i<5000;i++) {
                    var steps = Enumerable.Range(0,12).Select(n=> new WorkflowStep {
                        Kind="fill", Url=site.Url, Selector="#detail"+n, Value=overlap ? "candidate-"+i : "fixture",
                        Hints=new() { Tag="input", Role="textbox", Label=!overlap && i<4999 && n==0 ? "Absent "+i : "Detail "+n },
                        Page=new() {Id="dense-page"} }).ToList();
                    manifest.Versions.Add(new() { RecipeId="dense-"+i,RevisionId="dense-"+i,Name="dense-"+i,Number=1,Latest=true,Recording=new() {StartUrl=site.Url,Steps=new(steps)} });
                }
                manifest.DefaultRecipeId=manifest.Versions[0].RecipeId;
                var times=new List<double>();
                for(var sample=0;sample<5;sample++) {
                    var coordinator=new RecipeRecoveryCoordinator(manifest); var watch=Stopwatch.StartNew();
                    var found=await coordinator.FindAsync(Capture,Probe,x=>x,_=>{},timeout.Token,
                        probeBatch:read);
                    times.Add(watch.Elapsed.TotalMilliseconds);
                    if (overlap ? found!=null : found?.Version.RecipeId!="dense-4999") throw new InvalidOperationException("Dense catalog decision mismatch: "+engine+" overlap="+overlap);
                    if(watch.Elapsed.TotalSeconds>=19) throw new InvalidOperationException("Dense catalog exhausted recovery budget.");
                }
                File.AppendAllText(report,$"{engine}: 5000 recipes x 12 anchors, {(overlap ? "conflicting overlap safely refused" : "unique match")}, five samples; median {P(times,.5):F1} ms; max {times.Max():F1} ms\n");
            }
            long childBytes=0; var childHandles=0; var childCount=0;
            foreach(var child in NetworkProbe.Descendants().Where(p=>p.Name.StartsWith(engine=="Studio" ? "msedgewebview2" : "chrome",StringComparison.OrdinalIgnoreCase))) {
                try { using var process=Process.GetProcessById(child.Id); childBytes+=process.PrivateMemorySize64;childHandles+=process.HandleCount;childCount++; }
                catch(ArgumentException) { } catch(InvalidOperationException) { }
            }
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            using(var host=Process.GetCurrentProcess()) File.AppendAllText(report,$"{engine}: after dense matching + GC, host private {host.PrivateMemorySize64/1048576d:F1} MiB, managed {GC.GetTotalMemory(false)/1048576d:F1} MiB, handles {host.HandleCount}; browser children {childCount}, private {childBytes/1048576d:F1} MiB, handles {childHandles}\n");
        }
        try
        {
            window.Show(); var ready = Stopwatch.StartNew();
            while (!window._ready && ready.Elapsed < TimeSpan.FromSeconds(45)) await Task.Delay(50, timeout.Token);
            if (!window._ready) throw new TimeoutException("Studio initialization.");
            window._engine.Proxy.UseDirect(); await window._engine.NavigateAsync(site.Url, timeout.Token);
            await Benchmark("Studio", window._engine.BrowserVersion, async script =>
            {
                var raw = await window._engine.ExecuteScriptAsync(script); using var json = JsonDocument.Parse(raw);
                return json.RootElement.ValueKind == JsonValueKind.String ? json.RootElement.GetString()! : raw;
            },(steps,t)=>RecipeBrowserProbe.ReadWebViewAsync(window.Browser.CoreWebView2,steps,t));
            using var playwright = await Playwright.CreateAsync();
            var executable = Environment.GetEnvironmentVariable("AW_ENGINE_BROWSER");
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) throw new InvalidOperationException("Set AW_ENGINE_BROWSER to the installed private browser for this check.");
            using var profile = new TemporaryBrowserProfile();
            TemporaryBrowserProfile.SeedLocalState(profile.DirectoryPath);
            await using var context = await playwright.Chromium.LaunchPersistentContextAsync(profile.DirectoryPath, new() { ExecutablePath = executable, Headless = true, Args = PlaywrightWorkflowRunner.BackgroundBrowserArgs });
            var page = context.Pages.FirstOrDefault() ?? await context.NewPageAsync(); await page.GotoAsync(site.Url);
            await Benchmark("Background", context.Browser?.Version ?? "persistent Chromium", script => page.EvaluateAsync<string>(script),(steps,t)=>RecipeBrowserProbe.ReadParameterizedAsync(steps,(function,data)=>page.EvaluateAsync<string>(function,data),t));
            File.AppendAllText(report, "ALL PASSED\n");
        }
        finally { window.Close(); }
    }
}
