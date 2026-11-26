using System.Runtime.InteropServices;
using System.Windows;

namespace AutoWeaver;

/// <summary>
/// One AutoWeaver studio per Windows user. The browser profile can only be open in one process, so a
/// second launch asks the running window to come forward and exits before it creates a browser.
/// Self-tests and background workers use their own temporary profiles and do not take part.
/// </summary>
internal static class SingleInstance
{
    private const string MutexName = @"Local\AutoWeaver.Studio";
    private const string SignalName = @"Local\AutoWeaver.Studio.Activate";
    private static Mutex? _mutex;           // Held for the life of the studio process.
    private static EventWaitHandle? _signal;

    /// <summary>True when this process is the studio. Otherwise the running studio is brought forward.</summary>
    public static bool TryClaim()
    {
        _mutex = new Mutex(true, MutexName, out var created);
        if (created)
        {
            _signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);
            return true;
        }
        _mutex.Dispose();
        _mutex = null;
        // This process was just launched by the user, so it may hand the foreground to the running window.
        AllowSetForegroundWindow(-1);
        try { using var signal = EventWaitHandle.OpenExisting(SignalName); signal.Set(); }
        catch (WaitHandleCannotBeOpenedException) { /* The other studio is still starting or closing. */ }
        return false;
    }

    /// <summary>Brings the window forward whenever another launch is attempted.</summary>
    public static void ListenForActivation(Window window)
    {
        if (_signal is not { } signal) return;
        var listener = new Thread(() =>
        {
            while (signal.WaitOne())
            {
                if (window.Dispatcher.HasShutdownStarted) return;
                window.Dispatcher.BeginInvoke(() =>
                {
                    if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                    window.Show();
                    window.Activate();
                    // Briefly topmost: Windows otherwise may only flash the taskbar button.
                    window.Topmost = true;
                    window.Topmost = false;
                });
            }
        }) { IsBackground = true, Name = "AutoWeaver activation listener" };
        listener.Start();
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
}
