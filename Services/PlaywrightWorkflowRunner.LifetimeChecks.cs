using System.IO;
using AutoWeaver.Models;
using AutoWeaver.Services.Observation;
using Microsoft.Playwright;

namespace AutoWeaver.Services;

public sealed partial class PlaywrightWorkflowRunner
{
    internal static async Task CheckLifetimeAsync(string report)
    {
        if (!TestIsolation.Active || !JobReporting.Suppressed || !WhatsAppAlerts.Suppressed)
            throw new InvalidOperationException("Isolated checks only.");
        File.WriteAllText(report, "");
        var failures = 0;
        void Check(string name, bool condition)
        {
            if (!condition) failures++;
            File.AppendAllText(report, (condition ? "PASS " : "FAIL ") + name + "\n");
        }
        var previous = Environment.GetEnvironmentVariable("NODE_OPTIONS");
        try
        {
            Environment.SetEnvironmentVariable("NODE_OPTIONS", "--no-deprecation");
            PlaywrightSession.ConfigureWorkerMemory();
            Check("Explicit Node settings survive worker setup", Environment.GetEnvironmentVariable("NODE_OPTIONS") == "--no-deprecation");
            Environment.SetEnvironmentVariable("NODE_OPTIONS", null);
            PlaywrightSession.ConfigureWorkerMemory();
            Check("An unconfigured worker sets only the young-generation option", Environment.GetEnvironmentVariable("NODE_OPTIONS") == PlaywrightSession.WorkerNodeOptions);
        }
        finally { Environment.SetEnvironmentVariable("NODE_OPTIONS", previous); }
        var masks = new ObservationHub();
        masks.AddSecret("permanent-example");
        masks.AddRunSecret("private-example");
        masks.AddRunSecret("permanent-example");
        masks.Console("fixture", "info", "test", "private-example permanent-example");
        var request = masks.RequestStarted("fixture","1","GET","https://example.test/data","fetch","script");
        masks.RequestFinished("fixture","1");
        var delayed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        masks.BodyReader = (_,_,_) => delayed.Task;
        var inFlight = masks.ReadBodyAsync(request,1024,CancellationToken.None);
        masks.BodyReader = null;
        masks.EndBrowserSession();
        delayed.SetResult("private-example");
        Check("A detached reader cannot publish a late unmasked preview",
            await inFlight == null && string.IsNullOrEmpty(request.Preview));
        Check("Run-only masks are released without losing persistent masks or unmasking the log",
            masks.MaskText("private-example") == "private-example" && !masks.MaskText("permanent-example").Contains("permanent-example")
            && !masks.ConsoleEntries().Single().Text.Contains("example"));
        await using var site = new MonitoringChecks.TestSite();
        using var proxy = new BrowserProxyGateway();
        proxy.Start();
        proxy.UseDirect();
        var runner = new PlaywrightWorkflowRunner();
        var root = Path.Combine(TestIsolation.Root!, "lifetimes");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var completed = 0;
        var oldPages = 0;
        var peakRegistrations = 0;
        var retainedLocators = 0;
        using var model = new AiRecoveryChecks.ScriptedModel();
        var settings = new BackgroundBrowserOptions
        {
            ProfileDirectory = Path.Combine(root,"profile"), ArtifactsDirectory = Path.Combine(root,"artifacts"),
            ProxyServer = proxy.ProxyUri, Headless = true,
            ReportFinalized = () =>
            {
                completed++;
                peakRegistrations = Math.Max(peakRegistrations, Math.Max(runner._unsubscribe.Count, runner._observer?.WatchedPageCount ?? 0));
                retainedLocators += runner._aims.Count + runner._resolvedTargets.Count;
                oldPages += runner._navigationEpochs.Keys.Concat(runner._navigationBaselines.Keys)
                    .Concat(runner._mousePositions.Keys).Count(page => page.IsClosed);
            }
        };
        void CheckReleased(string phase)
        {
            Check(phase + " releases observer and response reader", runner._observer == null && runner.Observations.BodyReader == null);
            Check(phase + " releases pages, event handlers and locators",
                runner._pages.Count + runner._navigationEpochs.Count + runner._navigationBaselines.Count +
                runner._mousePositions.Count + runner._aims.Count + runner._resolvedTargets.Count + runner._unsubscribe.Count == 0);
            Check(phase + " releases recovery state and scheduled callbacks",
                runner._aiRecovery == null && runner._aiRecoveryProvider == null && runner._aiStepProviderForTests == null &&
                runner._completedForRecovery.Count == 0 && runner._replacedByRecovery.Count == 0 &&
                runner._scheduledErrorObserved == null && runner._executor == null && runner._vars == null);
            Check(phase + " releases buffered run data", runner._evidence.Count == 0 && runner._variables.Count == 0 &&
                runner._apiInputValues.Count == 0 && runner._trackedApiComments.Count == 0 && runner._evidenceWriter == null);
        }
        Workflow Flow() => new() { Name = "Lifetime", ExecutionMode = "background", StartUrl = site.Url + "searchform",
            Steps = new() { new() { Kind = "click", Selector = "#q", TimeoutMs = 5000, DelayMs = 0 },
                new() { Kind = "fill", Selector = "#q", Value = "local", TimeoutMs = 5000, DelayMs = 0 } } };
        ReplayOptions Options(int repeat=1) => new() { RepeatCount = repeat, UseWindowsCursor = false, ErrorObserved = _ => { },
            Variables = new() { ["temporary"] = "sample-runtime-value" } };
        var tabs = Flow();
        for (var i = 0; i < 3; i++)
        {
            tabs.Steps.Add(new() { Kind="newTab", Value="extra", Url=site.Url + "searchform", TimeoutMs=5000, DelayMs=0 });
            tabs.Steps.Add(new() { Kind="closeTab", Value="extra", TimeoutMs=5000, DelayMs=0 });
        }
        await runner.RunAsync(tabs,Options(3),settings,deadline.Token);
        Check("All three repetitions finalized",completed == 3);
        Check("No closed page survives into the following repetition",oldPages == 0);
        Check("Only the main tab remains registered at report time", peakRegistrations == 1);
        Check("Locator and position caches expire at the step boundary", retainedLocators == 0);
        CheckReleased("Success");
        Check("Runtime value released at the end of playback",runner.Observations.MaskText("sample-runtime-value") == "sample-runtime-value");
        Check("Completed network observations remain available",runner.Observations.Requests().Count > 0);
        var invalid = Flow();
        invalid.Steps[0].Selector = "#never-exists";
        invalid.Steps[0].TimeoutMs = 350;
        var failed = false;
        try { await runner.RunAsync(invalid,Options(),settings,deadline.Token); }
        catch (WorkflowRunException) { failed = true; }
        Check("Missing control actually failed",failed);
        CheckReleased("Failure");
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        cancelled.Cancel();
        try { await runner.RunAsync(Flow(),Options(),settings,cancelled.Token); }
        catch (OperationCanceledException) { }
        CheckReleased("Pre-cancel");
        settings.AiAgent = new() { Name="Local agent", Provider="openai-compatible", Endpoint="http://127.0.0.1:1/v1", Model="mock-model" };
        settings.AiRecovery = AiRecoveryChecks.DemoSettings();
        settings.AiProviderForTests = model;
        settings.ReportFinalized = () => throw new IOException("Local callback failed.");
        var interrupted = false;
        try { await runner.RunAsync(Flow(),Options(),settings,deadline.Token); }
        catch (WorkflowRunException) { interrupted = true; }
        Check("Finalization fault was observed without calling a model",interrupted && model.Calls == 0);
        CheckReleased("Callback fault");
        settings.AiProviderForTests = null;
        settings.AiRecovery = null;
        settings.ReportFinalized = null;
        await runner.RunAsync(Flow(),Options(),settings,deadline.Token);
        CheckReleased("Reused runner");
        await using (var session = await PlaywrightSession.StartAsync(killOnClose:true))
        {
            var browser = await session.Playwright.Chromium.LaunchAsync(new() { ExecutablePath = Environment.GetEnvironmentVariable("AW_ENGINE_BROWSER"),
                Headless = true, Proxy = new() {Server = proxy.ProxyUri} });
            var context = await browser.NewContextAsync();
            await context.CloseAsync();
            var hub = new ObservationHub();
            var refused = false;
            try { await using var ignored = await PlaywrightObserver.AttachAsync(context,hub); }
            catch (PlaywrightException) { refused = true; }
            Check("Closed context refuses attachment without leaving a response reader",refused && hub.BodyReader == null);
            await browser.CloseAsync();
            session.BrowserClosed();
        }
        if(failures != 0) throw new InvalidOperationException($"{failures} lifetime checks failed.");
        File.AppendAllText(report,"ALL PASSED\n");
    }
}
