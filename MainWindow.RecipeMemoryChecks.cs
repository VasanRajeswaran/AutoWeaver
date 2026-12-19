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
    internal static async Task CheckRecipeMemoryAsync(string report, int rounds)
    {
        if (!TestIsolation.Active) throw new InvalidOperationException("Isolation required.");
        if (rounds < 20 || rounds > 10000) throw new ArgumentOutOfRangeException(nameof(rounds));
        // The two endurance processes use their own isolated data, logs and clocks.
        var only=Environment.GetEnvironmentVariable("AW_RECIPE_SOAK_ENGINE") ?? "";
        if(only is not ("" or "Studio" or "Background"))throw new ArgumentException("Unknown soak engine.");
        int minutes=0;
        if(Environment.GetEnvironmentVariable("AW_RECIPE_SOAK_MINUTES") is { } limit &&
            (!int.TryParse(limit,out minutes) || minutes is <1 or >180 || only.Length==0))
            throw new ArgumentException("Timed checks require a single engine and 1-180 minutes.");
        var inline=Environment.GetEnvironmentVariable("AW_RECIPE_INLINE_PROBES")=="1";
        var sampling=Environment.GetEnvironmentVariable("AW_RECIPE_HEAP_SAMPLING")=="1";
        File.WriteAllText(report, $"Dense recovery memory experiment: 5,000 recipes x 12 anchors; fresh coordinator each round, same live document, shuffled catalog (seed 20261208); inline reference={inline}; local fixtures only.\n");
        await using var site = new RecipeFixtureSite();
        using var deadline = new CancellationTokenSource(TimeSpan.FromHours(4));
        var ct = deadline.Token;
        async Task Benchmark(string engine, Func<string,Task<string>> evaluate, Func<IReadOnlyList<WorkflowStep>,CancellationToken,Task<RecipeTargetState[]>> read,Func<bool,CancellationToken,Task<RecipePageState>> capture,Func<Task> collectBrowser)
        {
            await evaluate("(() => {document.body.innerHTML=Array.from({length:12},(_,i)=>'<label>Detail '+i+'<input id=detail'+i+'></label>').join('');return 'ready';})()");
            var manifest = new RecipeRunManifest { WorkflowId="memory",MatchingEnabled=true,DefaultRecipeId="dense-0" };
            for(var i=0;i<5000;i++) {
                var steps=Enumerable.Range(0,12).Select(n=>new WorkflowStep {
                    Kind="fill",Url=site.Url,Selector="#detail"+n,Value="fixture",
                    Hints=new(){Tag="input",Role="textbox",Label=i<4999&&n==0?"Absent "+i:"Detail "+n},Page=new(){Id="dense"}}).ToList();
                manifest.Versions.Add(new(){RecipeId="dense-"+i,RevisionId="dense-"+i,Name="dense-"+i,Number=1,Latest=true,Recording=new(){StartUrl=site.Url,Steps=new(steps)}});
            }
            Task<string> Eval(string script,CancellationToken token)=>evaluate(script).WaitAsync(token);
            Task<RecipePageState> Capture(CancellationToken t)=>capture(true,t);
            async Task<RecipeTargetState[]> Batch(IReadOnlyList<WorkflowStep> steps,CancellationToken t)=>inline
                ? JsonSerializer.Deserialize<RecipeTargetState[]>(await Eval(RecipeRecoveryCoordinator.ProbeBatchScript(steps),t))!
                : await read(steps,t);
            async Task<RecipeTargetState> Probe(WorkflowStep s,CancellationToken t)=>(await Batch([s],t))[0];
            var total=Stopwatch.StartNew();var latencies=new List<double>();var allocations=GC.GetTotalAllocatedBytes();
            var order=new Random(20261208);
            async Task Sample(string phase,int iteration)
            {
                long childBytes=0;int handles=0,threads=0,count=0;var processes=new List<object>();
                foreach(var child in NetworkProbe.Descendants())try {
                    using var p=Process.GetProcessById(child.Id);childBytes+=p.PrivateMemorySize64;handles+=p.HandleCount;threads+=p.Threads.Count;count++;processes.Add(new {name=child.Name,bytes=p.PrivateMemorySize64,handles=p.HandleCount});
                }catch(ArgumentException){}catch(InvalidOperationException){}
                using var host=Process.GetCurrentProcess();
                var heap=await evaluate("JSON.stringify({jsApprox:performance.memory?.usedJSHeapSize??null,nodes:document.querySelectorAll('*').length})");
                File.AppendAllText(report,JsonSerializer.Serialize(new{engine,phase,iteration,seconds=total.Elapsed.TotalSeconds,hostPrivate=host.PrivateMemorySize64,managed=GC.GetTotalMemory(false),hostHandles=host.HandleCount,hostThreads=host.Threads.Count,hostCpuMs=host.TotalProcessorTime.TotalMilliseconds,children=count,childPrivate=childBytes,childHandles=handles,childThreads=threads,allocated=GC.GetTotalAllocatedBytes()-allocations,processes,page=heap})+"\n");
            }
            await Sample("start",0);
            var minimum=TimeSpan.FromMinutes(minutes);
            int completed=0;
            long activeTicks=0;
            while(completed<rounds || total.Elapsed<minimum) {
                // Run the requested burst without pacing, then sustain a match per
                // second on this same document. No collection until the entire run ends.
                if(completed>=rounds) {
                    var delay=TimeSpan.FromSeconds(1)-Stopwatch.GetElapsedTime(activeTicks);
                    if(delay>TimeSpan.Zero)await Task.Delay(delay,ct);
                }
                activeTicks=Stopwatch.GetTimestamp();
                var round=++completed;
                manifest.Versions=manifest.Versions.OrderBy(_=>order.Next()).ToList();
                var watch=Stopwatch.StartNew();
                var allocationStart=GC.GetTotalAllocatedBytes();
                var coordinator=new RecipeRecoveryCoordinator(manifest);
                var indexed=GC.GetTotalAllocatedBytes();
                var found=await coordinator.FindAsync(Capture,Probe,x=>x,_=>{},ct,
                    probeBatch:Batch);
                if(found?.Version.RecipeId!="dense-4999")throw new InvalidOperationException($"{engine} round {round}: unique recipe not found");
                var matched=GC.GetTotalAllocatedBytes();
                await coordinator.VerifyContinuationAsync(Capture,Probe,ct);
                if(round==1)File.AppendAllText(report,JsonSerializer.Serialize(new {engine,phase="allocation-phases",indexBytes=indexed-allocationStart,matchBytes=matched-indexed,verifyBytes=GC.GetTotalAllocatedBytes()-matched})+"\n");
                latencies.Add(watch.Elapsed.TotalMilliseconds);
                if(round%10==0 || round==rounds)await Sample("running",round);
            }
            await Sample("before-gc",completed);
            GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();await Sample("host-gc",completed);
            await Task.Delay(TimeSpan.FromSeconds(30),ct);await Sample("idle-30s",completed);
            // Diagnostic only, after the unassisted run and idle measurement. This
            // distinguishes retained objects from garbage awaiting a major V8 GC.
            await collectBrowser();await Task.Delay(500,ct);await Sample("browser-gc-diagnostic",completed);
            latencies.Sort();
            File.AppendAllText(report,$"PASS {engine}: {completed} dense matches and fresh action-boundary checks; total {total.Elapsed.TotalMinutes:F2} min; median {latencies[latencies.Count/2]:F1} ms; p95 {latencies[(int)(latencies.Count*.95)]:F1} ms; max {latencies[^1]:F1} ms\n");
        }
        if(only!="Background"){
        var window=new MainWindow{RunSelfTestOnLoad=true,UiPreviewMode=true,ShowActivated=false,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.Manual,Left=-20000,Top=-20000};
        try {
            window.Show();var ready=Stopwatch.StartNew();while(!window._ready&&ready.Elapsed.TotalSeconds<45)await Task.Delay(50,ct);
            if(!window._ready)throw new TimeoutException("Studio startup");
            window._engine.Proxy.UseDirect();await window._engine.NavigateAsync(site.Url,ct);
            if(sampling)await window.Browser.CoreWebView2.GuardedDevToolsAsync("HeapProfiler.startSampling","{\"samplingInterval\":32768,\"includeObjectsCollectedByMajorGC\":true,\"includeObjectsCollectedByMinorGC\":true}");
            await Benchmark("Studio",async script=>{var raw=await window._engine.ExecuteScriptAsync(script);using var json=JsonDocument.Parse(raw);return json.RootElement.ValueKind==JsonValueKind.String?json.RootElement.GetString()!:raw;},
                (steps,t)=>RecipeBrowserProbe.ReadWebViewAsync(window.Browser.CoreWebView2,steps,t),(full,t)=>RecipeBrowserProbe.ReadPageWebViewAsync(window.Browser.CoreWebView2,full,t),async()=>{await window.Browser.CoreWebView2.GuardedDevToolsAsync("HeapProfiler.collectGarbage","{}");});
            if(sampling)File.WriteAllText(report+".studio-allocations.json",await window.Browser.CoreWebView2.GuardedDevToolsAsync("HeapProfiler.stopSampling","{}"));
            window._checksLease?.Dispose();window._checksLease=null;
            await window.ClosePageAsync();
            if(NetworkProbe.Descendants().Any(p=>p.Name.StartsWith("msedgewebview2",StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("Studio browser remained before Background measurement");
            window.Close();await Task.Delay(2000,ct);
        }finally{if(window.IsLoaded)window.Close();}
        }
        if(only!="Studio"){
            PlaywrightSession.ConfigureWorkerMemory();
            using var playwright=await Playwright.CreateAsync();var executable=Environment.GetEnvironmentVariable("AW_ENGINE_BROWSER");
            if(string.IsNullOrWhiteSpace(executable)||!File.Exists(executable))throw new InvalidOperationException("AW_ENGINE_BROWSER required");
            var profile = new TemporaryBrowserProfile();
            Exception? primaryFailure=null;
            try {
            TemporaryBrowserProfile.SeedLocalState(profile.DirectoryPath);
            var signInBefore = WindowsSignInMonitor.Read();
            File.AppendAllText(report, "Windows sign-in baseline: " + JsonSerializer.Serialize(signInBefore) + "\n");
            await using(var context=await playwright.Chromium.LaunchPersistentContextAsync(profile.DirectoryPath,new(){ExecutablePath=executable,Headless=true,Args=PlaywrightWorkflowRunner.BackgroundBrowserArgs})) {
                var page=context.Pages.FirstOrDefault() ?? await context.NewPageAsync();await page.GotoAsync(site.Url);
                var cdp=await context.NewCDPSessionAsync(page);
                if(sampling)await cdp.SendAsync("HeapProfiler.startSampling",new Dictionary<string,object>{{"samplingInterval",32768},{"includeObjectsCollectedByMajorGC",true},{"includeObjectsCollectedByMinorGC",true}});
                try {
                await Benchmark("Background",script=>page.EvaluateAsync<string>(script),(steps,t)=>RecipeBrowserProbe.ReadParameterizedAsync(steps,(function,data)=>page.EvaluateAsync<string>(function,data),t),(full,t)=>RecipeBrowserProbe.ReadPageParameterizedAsync((function,data)=>page.EvaluateAsync<string>(function,data),full,t),async()=>{await cdp.SendAsync("HeapProfiler.collectGarbage");});
                } catch(Exception ex) { File.AppendAllText(report,"BACKGROUND BENCHMARK ERROR: "+ex+"\n");throw; }
                if(sampling)File.WriteAllText(report+".background-allocations.json",(await cdp.SendAsync("HeapProfiler.stopSampling"))?.GetRawText());
                await cdp.DetachAsync();
            }
            var signInAfter = WindowsSignInMonitor.Read();
            File.AppendAllText(report, "Windows sign-in after: " + JsonSerializer.Serialize(signInAfter) + "\n");
            if (signInBefore.Available && signInAfter.Available && (signInAfter.FailedSignIns > signInBefore.FailedSignIns || !signInBefore.LockedOut && signInAfter.LockedOut))
                throw new InvalidOperationException("Windows failed sign-in count increased during the browser check; investigate before further launches.");
            } catch(Exception ex) { primaryFailure=ex;File.AppendAllText(report,"PRIMARY ERROR: "+ex+"\n");throw; }
            finally {
                try {
                    for(var attempt=0;;attempt++) {
                        try {profile.Dispose();break;}
                        catch(IOException) when(attempt<8) {await Task.Delay(250);}
                    }
                } catch(Exception cleanup) {
                    File.AppendAllText(report,"PROFILE CLEANUP ERROR: "+cleanup+"\n");
                    if(primaryFailure==null)throw;
                }
            }
        }
        await Task.Delay(3000,ct);
        var leftover=NetworkProbe.Descendants().Where(p=>p.Name.StartsWith("chrome",StringComparison.OrdinalIgnoreCase)||p.Name.StartsWith("msedgewebview2",StringComparison.OrdinalIgnoreCase)).ToArray();
        if(leftover.Length>0)throw new InvalidOperationException("Browser children remain after disposal: "+string.Join(",",leftover.Select(p=>p.Id)));
        File.AppendAllText(report,"PASS browser cleanup: no owned browser processes remain\nALL PASSED\n");
    }
}
