using System.Collections.ObjectModel;
using System.Text.Json;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

internal static class PausedEditingChecks
{
    public static async Task RunAsync(BrowserAutomation engine)
    {
        const string page = "https://practice.autoweaver.local/index.html";
        var options = new ReplayOptions { UseWindowsCursor = false };
        WorkflowStep Click(string id) => new() { Kind = "click", Selector = "#" + id, Label = id, DelayMs = 0, TimeoutMs = 1000, Url = page };
        Workflow Flow(params WorkflowStep[] steps) => new() { StartUrl = page, Steps = new ObservableCollection<WorkflowStep>(steps) };
        await engine.NavigateAsync(page);
        await engine.ExecuteScriptAsync("window.__trace=[]; document.body.innerHTML='<input id=name><button id=deleted>Deleted</button><button id=added>Added</button><button id=last>Last</button>'; document.querySelectorAll('button').forEach(b=>b.onclick=()=>window.__trace.push(b.id));");
        var first = new WorkflowStep { Kind = "wait", DelayMs = 150 };
        var removed = Click("deleted");
        var fill = new WorkflowStep { Kind = "fill", Selector = "#name", Value = "old", DelayMs = 0, Url = page };
        var last = Click("last");
        var flow = Flow(first, removed, fill, last);
        void Pause(RunProgress p) { if (p.Index == 0 && first.Status == "Running") engine.RequestPauseForInsertion(); }
        engine.Progress += Pause;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            var task = engine.ReplayAsync(flow, options, timeout.Token);
            while (!engine.CanInsertRecording) { await Task.Delay(20, timeout.Token); if (task.IsCompleted) await task; }
            flow.Steps.Remove(removed);
            flow.Steps.Insert(1, Click("added"));
            flow.Steps.Move(3, 2);
            fill.Value = "edited while paused";
            engine.Resume();
            await task;
            var trace = JsonSerializer.Deserialize<string>(await engine.ExecuteScriptAsync("JSON.stringify(window.__trace)"));
            if (trace != "[\"added\",\"last\"]")
                throw new Exception("Paused deletion/addition/reordering did not affect remaining replay: " + trace);
            if (await engine.ExecuteScriptAsync("document.querySelector('#name').value") != JsonSerializer.Serialize(fill.Value))
                throw new Exception("Paused text edit was not used.");
        }
        finally { engine.Progress -= Pause; engine.Stop(); }

        // No scroll or movement steps: a short target timeout must still allow a long wheel journey.
        await engine.ExecuteScriptAsync("window.__clicks=0; document.body.innerHTML='<div style=\"height:6500px\"></div><button id=bottom onclick=\"window.__clicks++\">Bottom</button><div style=\"height:500px\"></div>'; window.scrollTo(0,0);");
        await engine.ReplayAsync(Flow(Click("bottom")), options, timeout.Token);
        if (await engine.ExecuteScriptAsync("window.__clicks===1 && scrollY>5000") != "true") throw new Exception("Missing long page scroll was not supplied.");
        await engine.ExecuteScriptAsync("window.__clicks=0; document.body.innerHTML='<div id=panel style=\"position:fixed;left:30px;top:30px;width:300px;height:180px;overflow:auto\"><div style=\"height:2400px\"></div><button id=nested onclick=\"window.__clicks++\">Nested</button><div style=\"height:100px\"></div></div>'; window.scrollTo(0,0);");
        await engine.ReplayAsync(Flow(Click("nested")), options, timeout.Token);
        if (await engine.ExecuteScriptAsync("window.__clicks===1 && document.querySelector('#panel').scrollTop>2000") != "true") throw new Exception("Missing nested scroll was not supplied.");
    }
}
