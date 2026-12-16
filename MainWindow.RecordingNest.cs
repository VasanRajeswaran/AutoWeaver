using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace AutoWeaver;

public partial class MainWindow
{
    private nint _nestKeyboardHook;
    private NestKeyboardProc? _nestKeyboardProc;
    private readonly HashSet<int> _nestKeys = new();
    private Task _nestKeyQueue = Task.CompletedTask;
    private delegate nint NestKeyboardProc(int code, nint message, nint data);

    private void InitializeNestShortcut()
    {
        _nestKeyboardProc = (code, message, data) =>
        {
            if (code < 0) return CallNextHookEx(_nestKeyboardHook, code, message, data);
            var key = Marshal.ReadInt32(data);
            if (key is not (0x5B or 0x5C)) return CallNextHookEx(_nestKeyboardHook, code, message, data);
            var down = message == 0x100 || message == 0x104;
            var up = message == 0x101 || message == 0x105;
            if (down && (_nestKeys.Contains(key) || (_engine.IsRecording && IsActive && _studioBrowser?.IsKeyboardFocusWithin == true)))
            {
                var first = _nestKeys.Count == 0;
                _nestKeys.Add(key);
                if (first) QueueNestShortcut(Guid.NewGuid().ToString("N"));
                return 1; // Windows must not turn typing into system shortcuts or open Start.
            }
            if (up && _nestKeys.Remove(key))
            {
                if (_nestKeys.Count == 0) QueueNestShortcut("");
                return 1;
            }
            return CallNextHookEx(_nestKeyboardHook, code, message, data);
        };
        _nestKeyboardHook = SetWindowsHookEx(13, _nestKeyboardProc, GetModuleHandle(null), 0);
        if (_nestKeyboardHook == 0) Log("Windows-key recording shortcut could not be registered. Nest steps using the editor toolbar.");
        Deactivated += (_, _) => { if (_nestKeys.Count > 0) { _nestKeys.Clear(); QueueNestShortcut(""); } };
        Closed += (_, _) => { if (_nestKeyboardHook != 0) UnhookWindowsHookEx(_nestKeyboardHook); _nestKeyboardHook = 0; };
    }
    private void QueueNestShortcut(string id)
    {
        var previous = _nestKeyQueue;
        _nestKeyQueue = Apply();
        async Task Apply()
        {
            await previous;
            try { if (_ready && !_closing) await _engine.SetRecordingNestAsync(id); }
            catch (Exception ex) { Log("Recording shortcut: " + ex.Message); }
        }
    }
    [DllImport("user32.dll")] private static extern nint SetWindowsHookEx(int id, NestKeyboardProc callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
}
