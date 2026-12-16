using System.IO;
using System.Windows.Controls;
using AutoWeaver.Models;
using AutoWeaver.Services;

namespace AutoWeaver;
public partial class MainWindow
{
    internal static async Task CheckStudioAuditAsync(string file)
    {
        var lines = new List<string>();
        void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); lines.Add("PASS " + name); File.WriteAllLines(file, lines); }
        var editorOnly=new[]{"apiRequest","aiAgent","dataFetch","downloadFile","condition","setVariable","changeDetect","screenshot","extract"};
        var recorded=new[]{"click","doubleClick","rightClick","check","uncheck","fill","type","select","key","scroll","move","drag","manual"};
        var kinds=editorOnly.Concat(recorded).ToHashSet(StringComparer.Ordinal);
        Check(editorOnly.All(kind=>RecordedStepRules.Rejection(new(){Kind=kind},kinds)!=null),
            "Recorder refuses page-supplied editor actions");
        Check(recorded.All(kind=>RecordedStepRules.Rejection(new(){Kind=kind},kinds)==null),
            "Recorded controls, typing, gestures and manual steps are accepted");
        var incoming=new WorkflowStep{Kind="fill",Label="Details",Value="fixture",ApiEndpoint="https://fixture.invalid",
            TrackApiValueOnJobs=true,Api=new(),Assign=[new()],ContinueOnError=true};
        RecordedStepRules.ClearEditorSettings(incoming);
        Check(incoming.Api==null && incoming.Assign==null && !incoming.ContinueOnError && incoming.ApiEndpoint.Length==0 &&
            !incoming.TrackApiValueOnJobs && incoming.Value=="fixture","A recorded fill cannot inherit endpoint, reporting or execution settings from the page");
        int attempts = 0;
        var lifecycle = new BrowserLifecycle("Inline", _ => ++attempts == 1
            ? throw new InvalidOperationException("First attempt refused") : Task.CompletedTask,
            () => Task.CompletedTask, () => false, TimeSpan.FromHours(1));
        try { using var unexpected = await lifecycle.AcquireAsync("first"); }
        catch (InvalidOperationException) when (lifecycle.LastFault == "First attempt refused") { }
        Check(lifecycle.State == BrowserLifecycleState.Faulted && lifecycle.Leases == 0, "Inline startup failure releases the request");
        for (var i = 0; i < 20; i++)
        {
            using (await lifecycle.AcquireAsync("retry"))
            using (await lifecycle.AcquireAsync("overlap"))
                if (lifecycle.Leases != 2 || lifecycle.State != BrowserLifecycleState.Active) throw new InvalidOperationException("Lease count");
            await lifecycle.ReleaseIfUnusedAsync("close", immediately:true);
        }
        Check(lifecycle.Starts == 20 && lifecycle.Stops == 20 && attempts == 21 && lifecycle.LastFault == null &&
            lifecycle.State == BrowserLifecycleState.Stopped, "Synchronous callbacks allow retry and 20 full release cycles");
        var logo = new Image { Opacity = 1 };
        await LogoAnimation.FinishExitAsync(logo, new TaskCompletionSource().Task, CancellationToken.None, TimeSpan.FromMilliseconds(20));
        Check(logo.Opacity == 0 && logo.OpacityMask == null, "Suspended animation cannot indefinitely block browser startup");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var stopped = false;
        try { await LogoAnimation.FinishExitAsync(logo, new TaskCompletionSource().Task, cancelled.Token, TimeSpan.FromSeconds(1)); }
        catch (OperationCanceledException) { stopped = true; }
        Check(stopped, "Startup animation wait respects cancellation");
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, LazyBrowserForChecks = true };
        try
        {
            var live = new WorkflowStep { Kind = "wait", DelayMs = 500 };
            var next = new WorkflowStep { Kind = "wait", DelayMs = 2500, Enabled = false };
            window._workflow = new Workflow { Steps = new() { live, next } };
            window._draftFor = live;
            window._draftBase = new WorkflowStep { Id = live.Id, Kind = "wait", DelayMs = 500 };
            window._draft = new WorkflowStep { Id = live.Id, Kind = "wait", DelayMs = 7000 };
            window.ApplyNormalizedDelays(1000);
            window.ApplyRunningDraftIfDone();
            Check(live.DelayMs == 1000 && next.DelayMs == 1000, "An older running-step draft cannot undo Normalize Delay; disabled steps included");
            var invalid = false;
            try { window.ApplyNormalizedDelays(-1); } catch (ArgumentOutOfRangeException) { invalid = true; }
            Check(invalid && live.DelayMs == 1000, "Invalid bulk delay leaves the workflow unchanged");
            window.AttachWorkflowObservers(window._workflow);
            window.AttachWorkflowObservers(window._workflow);
            window.Observe(live);
            var version = window._editVersion;
            live.DelayMs = 1100;
            Check(window._editVersion == version + 1, "Reopening and observing a step twice registers only one edit callback");
            window._workflow.Steps.Remove(live);
            window._dirty = false;
            live.DelayMs = 1200;
            Check(!window._dirty, "Deleted steps no longer mark the active editor unsaved");
            var oldFlow = window._workflow;
            var nest = new StepNest { Name = "Options" };
            var members = Enumerable.Range(0, 1000).Select(i => new WorkflowStep { NestId = nest.Id, Enabled = i % 2 == 0 }).ToArray();
            window.DetachWorkflowObservers();
            window._workflow = new Workflow { Nests = [nest], Steps = new(members) };
            window.AttachWorkflowObservers(window._workflow);
            window._dirty = false;
            oldFlow.Name = "Inactive workflow";
            oldFlow.Steps.Add(new WorkflowStep());
            next.DelayMs = 1300;
            Check(!window._dirty && window._observedSteps.Count == 1000, "Inactive workflow and its steps cannot change the active editor");
            window.RefreshNests();
            Check(members[999].NestCaption.Contains("option 1000 of 1000") && members[999].NestCaption.Contains("500 enabled"), "Large nest captions preserve order and enabled counts");
            window._dirty = false;
            version = window._editVersion;
            nest.Collapsed = !nest.Collapsed;
            window.RefreshNests(); window.RefreshNests();
            Check(!window._dirty && window._editVersion == version, "Folding and refreshing nests never create workflow edits or unnecessary run synchronization");
            var notifications = 0;
            System.ComponentModel.PropertyChangedEventHandler counted = (_, _) => notifications++;
            foreach (var member in members) member.PropertyChanged += counted;
            window.RefreshNests();
            foreach (var member in members) member.PropertyChanged -= counted;
            Check(notifications == 0, "An unchanged nest refresh emits no step-property notifications");
            window._editingRun = new Workflow();
            window._workflow.NaturalScrolling = true;
            window._workflow.ConsolePolicy = new() { Default = "warn" };
            window.CopyEditsIntoRun();
            Check(window._editingRun.NaturalScrolling && window._editingRun.ConsolePolicy?.Default == "warn", "Run copies receive workflow-level settings as well as step edits");
            window._editingRun = null;
            window._workflow.Steps.Clear();
            window._dirty = false;
            members[0].DelayMs = 1400;
            Check(!window._dirty && window._observedSteps.Count == 0, "Clearing steps detaches all callbacks even when Reset has no OldItems");
        }
        finally { window._dirty = false; window.Close(); }
        var scroll = new WorkflowStep { Kind = "scroll" };
        var workflow = new Workflow { Steps = new() { scroll, new() { Kind = "click", Selector = "#next" } } };
        var chosen = WorkflowCleanup.Review(workflow);
        scroll.Kind = "fill"; scroll.Selector = "#required"; scroll.Value = "Keep this value";
        var stale = false;
        try { WorkflowCleanup.Apply(workflow, chosen); } catch (InvalidOperationException) { stale = true; }
        Check(stale && workflow.Steps.Count == 2 && workflow.Steps[0].Value == "Keep this value", "Cleanup refuses a stale selection before removing any steps");
        lines.Add("ALL PASSED"); File.WriteAllLines(file, lines);
    }
}
