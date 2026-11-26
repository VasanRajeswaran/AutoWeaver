using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Wpf;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Run with --input-mode-self-test. Automatic mouse input: with another window in front, a click must
/// land through browser input without pausing or touching the real mouse; with AutoWeaver in front, the
/// same click uses the real mouse (or falls back to browser input if the user is moving it).
/// </summary>
public static class InputModeChecks
{
    public static async Task RunAsync(BrowserAutomation engine, WebView2 browser)
    {
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("INPUT MODE CHECK: " + message); }
        await engine.NavigateAsync("https://practice.autoweaver.local/index.html");
        await engine.ExecuteScriptAsync("""
            document.body.innerHTML = '<button id="target" style="position:fixed;top:120px;left:160px;width:180px;height:60px">Target</button>';
            window.targetClicks = 0;
            document.querySelector('#target').onclick = () => targetClicks++;
            """);
        using var point = JsonDocument.Parse(await engine.ExecuteScriptAsync("window.__autoweaver.resolve('#target')"));
        double x = point.RootElement.GetProperty("x").GetDouble(), y = point.RootElement.GetProperty("y").GetDouble();
        var cursor = new WindowsCursor(browser);
        var main = Application.Current.MainWindow;
        var mainHandle = new WindowInteropHelper(main).Handle;
        var options = () => new ReplayOptions { UseWindowsCursor = true, AdaptiveInput = true };
        Workflow Flow() => new() { Steps = new() { new() { Kind = "click", Label = "Click target", Selector = "#target", DelayMs = 0, TimeoutMs = 4000 } } };
        var logs = new List<string>();
        void Collect(string message) => logs.Add(message);
        engine.Log += Collect;
        var other = new Window { Title = "Another app", Width = 260, Height = 120, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = 40, Top = 40 };
        try
        {
            // 1. Another app is active: browser input, no pause, real mouse left alone.
            other.Show();
            for (var attempt = 0; attempt < 10 && WindowsCursor.IsForegroundWindow(mainHandle); attempt++) { other.Topmost = true; other.Activate(); other.Topmost = false; await Task.Delay(200); }
            Check(!WindowsCursor.IsForegroundWindow(mainHandle), "Setup: another window could not take focus.");
            var before = cursor.Position;
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                var run = engine.ReplayAsync(Flow(), options(), limit.Token);
                var paused = false;
                while (!run.IsCompleted) { paused |= engine.IsPaused; await Task.Delay(25); }
                await run;
                Check(!paused, "An automatic-input run paused while another app was in front.");
            }
            Check(await engine.ExecuteScriptAsync("targetClicks") == "1", "The background click did not land exactly once.");
            // The pointer may already rest on the target from an earlier run; only a move onto it counts.
            var after = cursor.Position;
            var moved = Math.Abs(after.X - before.X) > 1 || Math.Abs(after.Y - before.Y) > 1;
            Check(!(moved && cursor.IsAt(x, y)), "The real mouse was moved onto the target while another app was in front.");
            other.Close();

            // 2. AutoWeaver is active: the real mouse delivers the click (or browser input if the user is moving it).
            for (var attempt = 0; attempt < 10 && !WindowsCursor.IsForegroundWindow(mainHandle); attempt++) { main.Topmost = true; main.Activate(); main.Topmost = false; await Task.Delay(200); }
            Check(WindowsCursor.IsForegroundWindow(mainHandle), "Setup: AutoWeaver could not take focus back.");
            logs.Clear();
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                await engine.ReplayAsync(Flow(), options(), limit.Token);
            Check(await engine.ExecuteScriptAsync("targetClicks") == "2", "The foreground click did not land exactly once.");
            var fellBack = logs.Any(message => message.StartsWith("The real mouse could not deliver the click", StringComparison.Ordinal));
            Check(cursor.IsAt(x, y) || fellBack, "With AutoWeaver in front, the click did not use the real mouse.");
        }
        finally
        {
            engine.Log -= Collect;
            if (other.IsVisible) other.Close();
        }
    }
}
