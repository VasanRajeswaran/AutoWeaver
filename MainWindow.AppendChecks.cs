using System.Collections.ObjectModel;
using AutoWeaver.Models;

namespace AutoWeaver;
public partial class MainWindow
{
    internal async Task CheckAppendPlacementAsync()
    {
        if (!RunSelfTestOnLoad) throw new InvalidOperationException("Local self-test only.");
        var previous = _workflow;
        var running = _running;
        try
        {
            _running = false;
            var a = new WorkflowStep { Kind = "wait", Label = "A" };
            var b = new WorkflowStep { Kind = "wait", Label = "B" };
            SetWorkflow(new Workflow { Steps = new ObservableCollection<WorkflowStep> { a, b } });
            await _engine.NavigateAsync("https://practice.autoweaver.local/index.html");
            StepsList.SelectedItem = a;
            await BeginRecordingAsync(append: true);
            // A script on the recorded page cannot add steps: the fixed old channel name is refused (only the session's random one counts).
            var stepsBefore = _workflow.Steps.Count;
            await _engine.ExecuteScriptAsync("window.chrome.webview.postMessage({channel:'autoweaver-recorder',type:'step',step:{kind:'click',selector:'#forged',label:'Forged by the page',value:'',url:location.href,delayMs:0,timeoutMs:10000,x:0,y:0,path:[],candidates:[]}})");
            await _engine.FlushRecordingAsync(); await Task.Delay(300);
            if (_workflow.Steps.Count != stepsBefore || _workflow.Steps.Any(s => s.Selector == "#forged")) throw new InvalidOperationException("A step forged by a page script was recorded.");
            async Task Send(string label, bool amend = false) => await _engine.ExecuteScriptAsync(
                "window.chrome.webview.postMessage({channel:'" + _engine.RecorderChannel + "',type:'step',step:{kind:'fill',selector:'#name',label:'" + label + "',value:'" + label + "',amend:" + (amend ? "true" : "false") + "}});");
            await Send("C"); await _engine.FlushRecordingAsync();
            StepsList.SelectedItem = b; // A selection change must not redirect the remaining recording.
            await Send("C edited", amend: true); await _engine.FlushRecordingAsync();
            await Send("D"); await _engine.StopRecordingAsync(); _recordInsertIndex = null;
            if (string.Join(",", _workflow.Steps.Select(s => s.Label)) != "A,C edited,D,B")
                throw new Exception("Append did not preserve insertion order, typing amendments or subsequent steps.");
            StepsList.SelectedIndex = 1;
            await BeginRecordingAsync(append: true);
            await Send("E"); await _engine.StopRecordingAsync(); _recordInsertIndex = null;
            if (string.Join(",", _workflow.Steps.Select(s => s.Label)) != "A,C edited,E,D,B")
                throw new Exception("A second Append did not use the newly selected step.");
        }
        finally
        {
            if (_engine.IsRecording) await _engine.StopRecordingAsync();
            _recordInsertIndex = null; SetWorkflow(previous); _running = running;
        }
    }
}
