using System.Diagnostics;
using System.Runtime.InteropServices;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

/// <summary>
/// Run with --pause-key-self-test. Starts a visible-cursor run, taps the physical Ctrl key through
/// Windows, and checks that the run pauses and that a second tap resumes it (0.20.6: one play / pause command,
/// MainWindow.ExecutionControl.cs). Ctrl+C (Ctrl with another key) never toggles.
/// </summary>
public static class PauseKeyChecks
{
    public static async Task RunAsync(BrowserAutomation engine)
    {
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("PAUSE KEY CHECK: " + message); }
        using var stop = new CancellationTokenSource();
        var flow = new Workflow { Steps = new() { new() { Kind = "wait", Label = "Ctrl pause check", DelayMs = 20000 } } };
        var run = engine.ReplayAsync(flow, new ReplayOptions { UseWindowsCursor = true }, stop.Token);
        try
        {
            await Task.Delay(600);
            Check(engine.IsRunning && !engine.IsPaused, "The run paused before Ctrl was pressed.");
            await Task.Run(TapControl);
            var timer = Stopwatch.StartNew();
            while (!engine.IsPaused && timer.ElapsedMilliseconds < 2000) await Task.Delay(20);
            Check(engine.IsPaused, "Pressing Ctrl did not pause the run.");
            await Task.Delay(400);
            await Task.Run(TapControl);
            timer.Restart();
            while (engine.IsPaused && timer.ElapsedMilliseconds < 2000) await Task.Delay(20);
            Check(!engine.IsPaused && engine.IsRunning, "A second Ctrl press did not resume the run.");
            await Task.Delay(400);
            await Task.Run(() => TapControl(withKey: 0x43));   // Ctrl+C
            await Task.Delay(500);
            Check(!engine.IsPaused, "Ctrl+C paused the run; only Control pressed alone may.");
        }
        finally
        {
            stop.Cancel();
            try { await run; } catch (OperationCanceledException) { /* Expected: the check stops its own run. */ }
        }
        await BrowserInputAsync(engine, flow);
    }

    /// <summary>
    /// Browser-input runs (real mouse off): losing focus must not pause them, Ctrl typed in another app
    /// must not pause them, and Ctrl pressed while AutoWeaver is active still does.
    /// </summary>
    private static async Task BrowserInputAsync(BrowserAutomation engine, Workflow flow)
    {
        static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("PAUSE KEY CHECK: " + message); }
        var main = System.Windows.Application.Current.MainWindow;
        var mainHandle = new System.Windows.Interop.WindowInteropHelper(main).Handle;
        var other = new System.Windows.Window { Title = "Another app", Width = 260, Height = 120, ShowInTaskbar = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = 40, Top = 40 };
        using var stop = new CancellationTokenSource();
        Task? run = null;
        try
        {
            other.Show();
            // Windows may refuse a focus change; retry briefly before treating setup as failed.
            for (var attempt = 0; attempt < 10 && WindowsCursor.IsForegroundWindow(mainHandle); attempt++)
            {
                other.Topmost = true; other.Activate(); other.Topmost = false;
                await Task.Delay(200);
            }
            Check(!WindowsCursor.IsForegroundWindow(mainHandle), "Setup: another window could not take focus.");
            run = engine.ReplayAsync(flow, new ReplayOptions { UseWindowsCursor = false }, stop.Token);
            await Task.Delay(1200);
            Check(engine.IsRunning && !engine.IsPaused, "A browser-input run paused because AutoWeaver was not in front.");
            await Task.Run(TapControl);
            await Task.Delay(500);
            Check(!engine.IsPaused, "Ctrl typed in another app paused a browser-input run.");
            other.Close();
            for (var attempt = 0; attempt < 10 && !WindowsCursor.IsForegroundWindow(mainHandle); attempt++)
            {
                main.Topmost = true; main.Activate(); main.Topmost = false;
                await Task.Delay(200);
            }
            Check(WindowsCursor.IsForegroundWindow(mainHandle), "Setup: AutoWeaver could not take focus back.");
            await Task.Run(TapControl);
            var timer = Stopwatch.StartNew();
            while (!engine.IsPaused && timer.ElapsedMilliseconds < 2000) await Task.Delay(20);
            Check(engine.IsPaused, "Ctrl pressed in AutoWeaver did not pause a browser-input run.");
        }
        finally
        {
            if (other.IsVisible) other.Close();
            stop.Cancel();
            if (run != null) try { await run; } catch (OperationCanceledException) { /* Expected. */ }
        }
    }

    private static void TapControl() => TapControl(0);

    private static void TapControl(ushort withKey)
    {
        Send(0);
        Thread.Sleep(90); // Longer than the 15 ms key poll, so the press is seen as held.
        if (withKey != 0) { Send(0, withKey); Thread.Sleep(60); Send(0x0002, withKey); }
        Send(0x0002);     // KEYEVENTF_KEYUP
    }

    private static void Send(uint flags, ushort key = 0x11)
    {
        var input = new Input { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Vk = key, Flags = flags } } };
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1) throw new InvalidOperationException("Windows rejected the Ctrl key input.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Data; }
    // The union is as large as its largest member (mouse input), as Windows expects.
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public KeyboardInput Keyboard; [FieldOffset(0)] public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort Vk, Scan; public uint Flags, Time; public nuint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int Dx, Dy; public uint MouseData, Flags, Time; public nuint ExtraInfo; }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
