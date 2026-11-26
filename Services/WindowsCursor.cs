using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Wpf;

namespace AutoWeaver.Services;

/// <summary>Moves the user's Windows cursor. CSS coordinates are converted through WPF's DPI transform.</summary>
public sealed class WindowsCursor(WebView2 browser)
{
    private nint OwnerHandle => new WindowInteropHelper(Window.GetWindow(browser)).Handle;
    public bool IsForeground => GetAncestor(GetForegroundWindow(), 2) == OwnerHandle;
    /// <summary>The AutoWeaver window handle. Read on the UI thread; the handle itself can be used from any thread.</summary>
    public nint Handle => Window.GetWindow(browser) is { } owner ? new WindowInteropHelper(owner).Handle : 0;
    public static bool IsForegroundWindow(nint window) => window != 0 && GetAncestor(GetForegroundWindow(), 2) == window;
    public static bool EmergencyStopPressed => GetAsyncKeyState(0x77) != 0; // F8, held or pressed since the previous poll.
    /// <summary>Either physical Ctrl key is down, or was tapped since the previous poll. Replay's own keystrokes go through the browser, not Windows, so they never trigger it.</summary>
    public static bool ControlPressed => (GetAsyncKeyState(0x11) & 0x8001) != 0;

    public Point Position
    {
        get
        {
            if (!GetCursorPos(out var position)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var local = browser.PointFromScreen(new Point(position.X, position.Y));
            return new Point(local.X / browser.ZoomFactor, local.Y / browser.ZoomFactor);
        }
    }

    public void Move(double x, double y)
    {
        if (!IsForeground) throw new InvalidOperationException("Bring AutoWeaver to the front before moving the cursor.");
        if (!double.IsFinite(x) || !double.IsFinite(y)) throw new InvalidOperationException("Invalid cursor coordinates.");
        // Start at the real position (often the Run button), avoiding a jump to the browser's edge.
        var screen = browser.PointToScreen(new Point(x * browser.ZoomFactor, y * browser.ZoomFactor));
        var owner = Window.GetWindow(browser);
        var topLeft = owner.PointToScreen(new Point(0, 0));
        var bottomRight = owner.PointToScreen(new Point(owner.ActualWidth, owner.ActualHeight));
        screen.X = Math.Clamp(screen.X, topLeft.X + 1, bottomRight.X - 2);
        screen.Y = Math.Clamp(screen.Y, topLeft.Y + 1, bottomRight.Y - 2);
        if (!SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y)))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not move the cursor.");
    }

    /// <summary>True when the real cursor is on the CSS point, within one device pixel of rounding.</summary>
    public bool IsAt(double x, double y)
    {
        var position = Position;
        var tolerance = Math.Max(1.5, 1.5 / browser.ZoomFactor);
        return Math.Abs(position.X - x) <= tolerance && Math.Abs(position.Y - y) <= tolerance;
    }

    public void Press(string button)
    {
        EnsureBrowserTarget();
        SendMouse(button == "right" ? 0x0008u : 0x0002u);
    }

    /// <summary>
    /// Presses only while the cursor is over the browser. Returns false, without pressing,
    /// when the pointer was moved off the browser; a covering window still throws.
    /// </summary>
    public bool TryPress(string button)
    {
        if (!GetCursorPos(out var cursor)) throw new Win32Exception(Marshal.GetLastWin32Error());
        var local = browser.PointFromScreen(new Point(cursor.X, cursor.Y));
        if (local.X < 0 || local.Y < 0 || local.X >= browser.ActualWidth || local.Y >= browser.ActualHeight) return false;
        Press(button); // Inside the browser area: a window covering this point is still an error.
        return true;
    }

    public void Release(string button) => SendMouse(button == "right" ? 0x0010u : 0x0004u);

    private void EnsureBrowserTarget()
    {
        if (!IsForeground || !GetCursorPos(out var cursor) || GetAncestor(WindowFromPoint(cursor), 2) != OwnerHandle)
            throw new InvalidOperationException("The browser is covered by another window. Bring AutoWeaver to the front and resume.");
        var local = browser.PointFromScreen(new Point(cursor.X, cursor.Y));
        if (local.X < 0 || local.Y < 0 || local.X >= browser.ActualWidth || local.Y >= browser.ActualHeight)
            throw new InvalidOperationException("The cursor left the browser before the click. Run this step again.");
    }

    private static void SendMouse(uint flags)
    {
        var input = new Input { Type = 0, Data = new InputUnion { Mouse = new MouseInput { Flags = flags } } };
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows rejected mouse input.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int Dx, Dy; public uint MouseData, Flags, Time; public nuint ExtraInfo; }
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
