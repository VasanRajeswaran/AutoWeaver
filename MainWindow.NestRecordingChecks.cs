using System.IO;
using System.Text.Json;
using System.Windows;
using AutoWeaver.Services;
using AutoWeaver.Models;

namespace AutoWeaver;
public partial class MainWindow
{
    internal static async Task<bool> CheckNestRecordingAsync(string file)
    {
        await using var site = new ScrollFixtureSite();
        var window = new MainWindow { RunSelfTestOnLoad = true, UiPreviewMode = true, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            var until = DateTime.UtcNow.AddSeconds(40);
            while (!window._ready && DateTime.UtcNow < until) await Task.Delay(30);
            var engine = window._engine;
            engine.Proxy.UseDirect();
            await engine.NavigateAsync(site.Url + "long");
            await engine.ExecuteScriptAsync("document.body.innerHTML='<button style=\"position:fixed;left:20px;top:20px\" id=first>First</button><input style=\"position:fixed;left:20px;top:70px\" id=text><button style=\"position:fixed;left:20px;top:120px\" id=second>Second</button><div style=\"height:6000px\"></div>'");
            window.SetWorkflow(new Workflow());
            await engine.StartRecordingAsync(false);
            var nestId = Guid.NewGuid().ToString("N");
            await engine.SetRecordingNestAsync(nestId);
            async Task Cdp(string method, object value) => await window.Browser.CoreWebView2.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(value));
            async Task Click(int y)
            {
                await Cdp("Input.dispatchMouseEvent", new { type = "mouseMoved", x = 35, y });
                await Cdp("Input.dispatchMouseEvent", new { type = "mousePressed", x = 35, y, button = "left", clickCount = 1 });
                await Cdp("Input.dispatchMouseEvent", new { type = "mouseReleased", x = 35, y, button = "left", clickCount = 1 });
            }
            await Click(30); await Click(80);
            await Cdp("Input.insertText", new { text = "Nested text" });
            // Releasing Win flushes buffered typing before the token changes.
            await engine.SetRecordingNestAsync("");
            await engine.FlushRecordingAsync();
            var typed = window._workflow.Steps.SingleOrDefault(s => s.Kind == "fill");
            var firstNest = typed?.NestId == nestId && typed.Value == "Nested text" && window._workflow.Steps.All(s => s.NestId == nestId);
            var secondId = Guid.NewGuid().ToString("N");
            await engine.SetRecordingNestAsync(secondId);
            await engine.ExecuteScriptAsync("window.scrollTo(0,900)");
            await Task.Delay(900);
            await Click(130);
            await engine.SetRecordingNestAsync("");
            await engine.StopRecordingAsync();
            var suppressed = !window._workflow.Steps.Any(s => s.Kind is "scroll" or "move" or "navigate");
            var secondNest = window._workflow.Steps.Last().NestId == secondId && window._workflow.Nests.Count == 2;
            var path = Path.Combine(Path.GetDirectoryName(file)!, "nest-recording-fixture.awflow");
            new WorkflowStore().SaveAs(window._workflow, path);
            var saved = WorkflowStore.ReadFile(path);
            var persisted = saved.Nests.Count == 2 && saved.Steps.Select(s => s.NestId).SequenceEqual(window._workflow.Steps.Select(s => s.NestId));
            await engine.StartRecordingAsync(false); await Click(30); await engine.StopRecordingAsync();
            var reset = window._workflow.Steps.Last().NestId == "";
            var ok = firstNest && suppressed && secondNest && persisted && reset;
            File.AppendAllText(file, $"\n{(ok ? "PASS" : "FAIL")} browser recording: clicks and buffered typing same nest={firstNest}; excludes scroll/hover/navigation={suppressed}; next hold creates next nest={secondNest}; SQLite preserves nests={persisted}; next recording resets={reset}");
            var group = new StepGroup { Name = "First step selected", Color = "#FB923C" };
            window._workflow.Groups.Add(group);
            foreach (var step in window._workflow.Steps) step.GroupId = group.Id;
            window.RefreshGroups(); window.RefreshNests();
            window.StepsList.SelectedIndex = 0;
            window.UpdateLayout(); await Task.Delay(200);
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using (var output = File.Create(Path.Combine(Path.GetDirectoryName(file)!, "nest-selection-check.png"))) encoder.Save(output);
            return ok;
        }
        finally { window._dirty = false; window.Close(); }
    }
}
