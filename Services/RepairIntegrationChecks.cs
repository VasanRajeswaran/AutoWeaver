using System.Collections.ObjectModel;
using System.Diagnostics;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>Repairing a run whose website changed, in the real embedded browser. Local practice page only.</summary>
internal static class RepairIntegrationChecks
{
    private const string Page = "https://practice.autoweaver.local/index.html";

    public static async Task RunAsync(BrowserAutomation engine)
    {
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("REPAIR CHECK: " + message); }
        static WorkflowStep Click(string id) => new() { Kind = "click", Selector = "#" + id, Label = "Click " + id, DelayMs = 0, TimeoutMs = 800, Url = Page };
        static Workflow Flow(params WorkflowStep[] steps) => new() { StartUrl = Page, Steps = new ObservableCollection<WorkflowStep>(steps) };
        ReplayOptions Options(bool repair = true) => new() { UseWindowsCursor = false, PauseForRepair = repair };
        var statuses = new List<RepairStatus>();
        var outcomes = new List<RepairOutcome>();
        void OnStatus(RepairStatus status) => statuses.Add(status);
        void OnOutcome(RepairOutcome outcome) => outcomes.Add(outcome);
        engine.RepairChanged += OnStatus; engine.RepairCompleted += OnOutcome;
        async Task Page_(string html) { await engine.NavigateAsync(Page); await engine.ExecuteScriptAsync("window.__clicks={}; document.body.innerHTML=" + System.Text.Json.JsonSerializer.Serialize(html) + "; document.addEventListener('click', e => { const id = e.target.id; if (id) window.__clicks[id] = (window.__clicks[id]||0) + 1; }, true);"); }
        async Task<int> Clicks(string id) => int.Parse(await engine.ExecuteScriptAsync($"window.__clicks[{System.Text.Json.JsonSerializer.Serialize(id)}]||0"));
        async Task Until(Func<bool> condition, string what, int seconds = 20)
        {
            var clock = Stopwatch.StartNew();
            while (!condition()) { if (clock.Elapsed > TimeSpan.FromSeconds(seconds)) throw new InvalidOperationException("REPAIR CHECK: timed out waiting for " + what); await Task.Delay(40); }
        }
        // A user action in the browser: the real click handler runs, and the recorder reports it as it would a trusted click.
        async Task UserClick(string id) => await engine.ExecuteScriptAsync(
            $"document.getElementById('{id}').click(); window.chrome.webview.postMessage({{channel:'{engine.RecorderChannel}',type:'step',step:{{kind:'click',label:'Click {id}',selector:'#{id}',url:location.href,delayMs:0}}}});");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            // 1. A new intermediate control now hides the target. The user clicks it; the run continues at the same step.
            await Page_("<button id=gate onclick=\"document.getElementById('target').hidden=false\">Accept cookies</button><button id=target hidden>Target</button><button id=after>After</button>");
            var target = Click("target"); var after = Click("after");
            var flow = Flow(target, after);
            statuses.Clear(); outcomes.Clear();
            var run = engine.ReplayAsync(flow, Options(), timeout.Token);
            await Until(() => engine.RepairPhase == RepairPhase.AwaitingAcknowledgement || run.IsCompleted, "the repair warning");
            if (run.IsCompleted) await run;
            Check(engine.IsPaused && target.Status == "Needs repair" && statuses.Last() is { Phase: RepairPhase.AwaitingAcknowledgement } s && ReferenceEquals(s.Step, target),
                $"The run did not pause at the missing step: paused={engine.IsPaused}, status='{target.Status}', statuses={string.Join(",", statuses.Select(x => x.Phase + ":" + x.Step?.Selector))}.");
            await Task.Delay(1500);
            Check(engine.RepairPhase == RepairPhase.AwaitingAcknowledgement && !engine.IsRecording, "Recording must wait for the user to acknowledge.");
            engine.AcknowledgeRepair();
            await Until(() => engine.RepairPhase == RepairPhase.Recording && engine.IsRecording, "recording to start");
            await UserClick("gate");
            var resumed = Stopwatch.StartNew();
            await Until(() => statuses.Any(x => x.Phase == RepairPhase.Countdown) || run.IsCompleted, "the countdown");
            Check(statuses.Last(x => x.Phase == RepairPhase.Countdown).Found == target, "The countdown named the wrong step.");
            await run;
            Check(resumed.Elapsed >= TimeSpan.FromSeconds(3.5), "The run resumed before the quiet period and countdown: " + resumed.ElapsedMilliseconds + " ms.");
            Check(flow.Steps.Count == 3 && flow.Steps[0].Selector == "#gate" && ReferenceEquals(flow.Steps[1], target) && ReferenceEquals(flow.Steps[2], after), "The recorded fix was not placed before the repaired step: " + string.Join(",", flow.Steps.Select(x => x.Selector)));
            Check(await Clicks("gate") == 1 && await Clicks("target") == 1 && await Clicks("after") == 1, "An action ran the wrong number of times.");
            Check(target.Status == "Passed" && after.Status == "Passed" && target.Enabled, "The repaired step did not run.");
            Check(outcomes.Count == 1 && outcomes[0].Recorded.Count == 1 && outcomes[0].Disabled.Count == 0 && ReferenceEquals(outcomes[0].ResumedAt, target), "Repair outcome was wrong.");
            Check(engine.RepairPhase == RepairPhase.None && !engine.IsPaused && !engine.IsRecording && !engine.IsRunning, "Repair state leaked after the run.");
            // The repaired workflow now runs by itself.
            await Page_("<button id=gate onclick=\"document.getElementById('target').hidden=false\">Accept cookies</button><button id=target hidden>Target</button><button id=after>After</button>");
            await engine.ReplayAsync(flow, Options(), timeout.Token);
            Check(await Clicks("target") == 1 && await Clicks("after") == 1, "The repaired workflow did not replay cleanly.");

            // 2. The old control is gone for good; the fix leads to a later step. The old step is switched off, not deleted.
            await Page_("<button id=newpath onclick=\"document.getElementById('next').hidden=false\">New path</button><button id=next hidden>Next</button>");
            var old = Click("old"); var next = Click("next");
            flow = Flow(old, next);
            statuses.Clear(); outcomes.Clear();
            run = engine.ReplayAsync(flow, Options(), timeout.Token);
            await Until(() => engine.RepairPhase == RepairPhase.AwaitingAcknowledgement || run.IsCompleted, "the second warning");
            engine.AcknowledgeRepair();
            await Until(() => engine.RepairPhase == RepairPhase.Recording, "recording");
            await UserClick("newpath");
            await run;
            Check(!old.Enabled && old.Status.StartsWith("Disabled", StringComparison.Ordinal) && flow.Steps.Contains(old), "The replaced step must stay in the list, switched off.");
            Check(next.Status == "Passed" && await Clicks("next") == 1 && await Clicks("newpath") == 1, "The run did not continue at the later step.");
            Check(outcomes.Single() is { Disabled.Count: 1 } o && ReferenceEquals(o.Disabled[0], old) && ReferenceEquals(o.ResumedAt, next), "Outcome did not report the switched-off step.");

            // 3. A later step that was already on the page is offered, never chosen by itself.
            await Page_("<button id=present>Present</button>");
            var missing = Click("missing"); var present = Click("present");
            flow = Flow(missing, present);
            statuses.Clear();
            run = engine.ReplayAsync(flow, Options(), timeout.Token);
            await Until(() => engine.RepairPhase == RepairPhase.AwaitingAcknowledgement || run.IsCompleted, "the third warning");
            engine.AcknowledgeRepair();
            await Until(() => statuses.Any(x => x.AlreadyOnPage == present) || run.IsCompleted, "the already-on-page notice");
            await Task.Delay(6000);
            Check(!run.IsCompleted && engine.RepairPhase == RepairPhase.Recording && await Clicks("present") == 0, "A step that was already on the page resumed by itself.");
            engine.ResumeRepairNow();
            await run;
            Check(!missing.Enabled && present.Status == "Passed" && await Clicks("present") == 1, "Resume now did not continue at the step on the page.");

            // 4. Try again: the page only needed more time. Nothing is recorded or switched off.
            await Page_("<button id=later hidden>Later</button>");
            var slow = Click("later");
            flow = Flow(slow);
            outcomes.Clear();
            run = engine.ReplayAsync(flow, Options(), timeout.Token);
            await Until(() => engine.RepairPhase == RepairPhase.AwaitingAcknowledgement || run.IsCompleted, "the fourth warning");
            await engine.ExecuteScriptAsync("document.getElementById('later').hidden=false");
            engine.Resume(); // The toolbar's Resume means "try again" while the warning is shown.
            await run;
            Check(flow.Steps.Count == 1 && slow.Enabled && slow.Status == "Passed" && outcomes.Count == 0 && await Clicks("later") == 1, "Try again changed the workflow or did not run the step.");

            // 5. Stop while the warning is shown, and while recording a fix: the run ends cleanly.
            foreach (var recording in new[] { false, true })
            {
                await Page_("<p>Nothing here</p>");
                flow = Flow(Click("never"));
                run = engine.ReplayAsync(flow, Options(), timeout.Token);
                await Until(() => engine.RepairPhase == RepairPhase.AwaitingAcknowledgement || run.IsCompleted, "the stop warning");
                if (recording) { engine.AcknowledgeRepair(); await Until(() => engine.IsRecording, "recording before stop"); }
                engine.Stop();
                try { await run; Check(false, "Stop did not cancel the paused run."); }
                catch (OperationCanceledException) { }
                Check(engine.RepairPhase == RepairPhase.None && !engine.IsPaused && !engine.IsRecording && !engine.IsInserting && !engine.IsRunning, "Stop left repair state behind.");
                Check(flow.Steps.Count == 1, "Stop kept a partial repair.");
            }

            // 6. Without repair mode (scheduled retries, tests) a changed website still fails, labelled for the alert and the studio.
            await Page_("<p>Nothing here</p>");
            try { await engine.ReplayAsync(Flow(Click("gone")), Options(repair: false), timeout.Token); Check(false, "A missing element did not fail."); }
            catch (TimeoutException ex) { Check(RepairPlanner.IsFlagged(ex.Message), "The failure was not labelled as a website change: " + ex.Message); }
            // Other failures are not website changes and never pause.
            await Page_("<input id=locked readonly>");
            var fill = new WorkflowStep { Kind = "fill", Selector = "#locked", Value = "x", DelayMs = 0, TimeoutMs = 800, Url = Page };
            try { await engine.ReplayAsync(Flow(fill), Options(), timeout.Token); Check(false, "A read-only field did not fail."); }
            catch (InvalidOperationException ex) { Check(!RepairPlanner.IsFlagged(ex.Message) && engine.RepairPhase == RepairPhase.None, "A non-website failure paused for repair: " + ex.Message); }
        }
        finally
        {
            engine.RepairChanged -= OnStatus; engine.RepairCompleted -= OnOutcome;
            engine.Stop();
        }
    }
}
