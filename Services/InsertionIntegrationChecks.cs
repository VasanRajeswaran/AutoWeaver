using System.Collections.ObjectModel;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

internal static class InsertionIntegrationChecks
{
    public static async Task RunAsync(BrowserAutomation engine)
    {
        await engine.NavigateAsync("https://practice.autoweaver.local/index.html");
        await engine.ExecuteScriptAsync("window.__insertCount=0; document.body.insertAdjacentHTML('beforeend', '<button id=insert-check onclick=\"window.__insertCount++\">Insert test</button>');");
        var first = new WorkflowStep { Kind = "wait", Label = "Before insertion", DelayMs = 150 };
        var next = new WorkflowStep { Kind = "wait", Label = "After insertion", DelayMs = 100 };
        var flow = new Workflow { Steps = new ObservableCollection<WorkflowStep> { first, next } };
        void Progress(RunProgress p) { if (p.Index == 0 && first.Status == "Running") engine.RequestPauseForInsertion(); }
        engine.Progress += Progress;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var replay = engine.ReplayAsync(flow, new ReplayOptions { UseWindowsCursor = false }, timeout.Token);
            while (!engine.CanInsertRecording) { await Task.Delay(20, timeout.Token); if (replay.IsCompleted) await replay; }
            if (!ReferenceEquals(engine.InsertionBefore, next)) throw new Exception("Insertion anchor is not the next unexecuted step.");
            await engine.BeginInsertionAsync();
            // Exercise the real WebView message bridge without touching an external page or the Windows cursor.
            await engine.ExecuteScriptAsync("document.querySelector('#insert-check').click(); window.chrome.webview.postMessage({channel:'" + engine.RecorderChannel + "',type:'step',step:{kind:'click',label:'Inserted click',selector:'#insert-check',delayMs:0}});");
            await engine.FlushRecordingAsync();
            await engine.FinishInsertionAsync(resume: true);   // 0.20.6: finishing alone stays paused for review
            await replay;
            if (flow.Steps.Count != 3 || flow.Steps[1].Selector != "#insert-check" || next.Status != "Passed") throw new Exception($"Insertion order or continuation failed: count={flow.Steps.Count}, selectors={string.Join(",", flow.Steps.Select(s => s.Selector))}, status={next.Status}.");
            if (await engine.ExecuteScriptAsync("window.__insertCount") != "1") throw new Exception("Inserted action was repeated during current run.");
            engine.Progress -= Progress;
            await engine.ReplayAsync(flow, new ReplayOptions { UseWindowsCursor = false }, timeout.Token);
            if (await engine.ExecuteScriptAsync("window.__insertCount") != "2") throw new Exception("Inserted action did not replay on the next run.");
            engine.Progress += Progress;
            var stopped = engine.ReplayAsync(flow, new ReplayOptions { UseWindowsCursor = false }, timeout.Token);
            while (!engine.CanInsertRecording) await Task.Delay(20, timeout.Token);
            await engine.BeginInsertionAsync();
            engine.Stop();
            try { await stopped; throw new Exception("Stop during insertion did not cancel replay."); }
            catch (OperationCanceledException) { }
            if (engine.IsRecording || engine.IsRunning || engine.IsInserting || engine.IsPaused) throw new Exception("Stop left insertion or replay active.");
        }
        finally { engine.Progress -= Progress; engine.Stop(); }
    }
}


