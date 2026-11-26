using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Wpf;
using AutoWeaver.Models;

namespace AutoWeaver.Services;
internal static class DebugTraceChecks
{
    public static async Task RunAsync(BrowserAutomation engine, WebView2 browser)
    {
        await engine.NavigateAsync("https://practice.autoweaver.local/index.html");
        await engine.ExecuteScriptAsync("window.__debugClicks=0; document.body.innerHTML='<button id=debug-click onclick=\"window.__debugClicks++\">Debug fixture</button>'; document.body.tabIndex=0; document.body.focus();");
        var shortcuts = 0;
        void Shortcut() => shortcuts++;
        engine.PauseShortcutRequested += Shortcut;
        var trace = new DebugTraceSession();
        engine.DebugTrace = trace;
        await engine.ExecuteScriptAsync("window.__debugKey=null; document.addEventListener('keydown',e=>window.__debugKey={key:e.key,code:e.code,ctrl:e.ctrlKey,trusted:e.isTrusted},true)");
        var host = System.Windows.Window.GetWindow(browser) as MainWindow;
        var hostShortcuts = host?.PauseShortcutCount ?? 0;
        try
        {
            await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", "{\"enabled\":true}");
            await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type = "keyDown", key = " ", code = "Space", windowsVirtualKeyCode = 32, modifiers = 2 }));
            await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", JsonSerializer.Serialize(new { type = "keyUp", key = " ", code = "Space", windowsVirtualKeyCode = 32, modifiers = 2 }));
            await engine.FlushRecordingAsync();
            if (shortcuts > 1 || (shortcuts == 0 && (host?.PauseShortcutCount ?? 0) == hostShortcuts))
                throw new Exception("Ctrl+Space did not reach the host: recorder=" + shortcuts + ", window=" + ((host?.PauseShortcutCount ?? 0) - hostShortcuts) + ", key=" + await engine.ExecuteScriptAsync("window.__debugKey"));
            var step = new WorkflowStep { Kind = "click", Selector = "#debug-click", Label = "Debug fixture", DelayMs = 0 };
            await engine.ReplayAsync(new Workflow { Steps = new ObservableCollection<WorkflowStep> { step } }, new ReplayOptions { UseWindowsCursor = false }, CancellationToken.None);
            if (trace.Frames.Count != 2 || !trace.Frames.All(f => f.Targets.Any(t => t.Selector == "#debug-click"))) throw new Exception("Missing debug before/after frames or element metadata.");
            foreach (var frame in trace.Frames)
            {
                var html = await File.ReadAllTextAsync(frame.PagePath);
                if (!html.Contains("default-src 'none'") || html.Contains("<script") || html.Contains("onclick") || !html.Contains("data:image/png;base64,")) throw new Exception("Offline snapshot contains active page content.");
            }
            var review = new DebugReviewWindow(trace, step.Id, (_, _) => { }) { Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
            review.Show(); review.Close();
            if (await engine.ExecuteScriptAsync("window.__debugClicks") != "1") throw new Exception("Offline review repeated a live website action.");
        }
        finally { await browser.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", "{\"enabled\":false}"); engine.PauseShortcutRequested -= Shortcut; engine.DebugTrace = null; trace.Dispose(); }
        if (Directory.Exists(trace.DirectoryPath)) throw new Exception("Temporary debug snapshots were not cleaned up.");
    }
}
