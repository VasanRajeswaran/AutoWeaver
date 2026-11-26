using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace AutoWeaver.Services;

/// <summary>
/// Diagnostics for leak checks only: records which code path loads particular DLLs into this process (for example the
/// DLLs whose ETW provider registrations appear during browser restarts). Uses the loader's DLL notification. At each
/// matching load it copies the raw stack of the loading thread (the Windows stack walker cannot unwind through .NET
/// JIT-compiled frames, so it is not used); afterwards, outside the loader lock, the copied words that are return
/// addresses (inside a loaded module and directly after a call instruction) are resolved to "module+offset". This is
/// the "raw stack scan" debuggers use: it can include stale return addresses, so it names the modules on the path
/// rather than an exact call chain.
/// </summary>
internal static class DllLoadTrace
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void Notify(uint reason, IntPtr data, IntPtr context);
    [DllImport("ntdll.dll")] private static extern int LdrRegisterDllNotification(uint flags, Notify callback, IntPtr context, out IntPtr cookie);
    [DllImport("ntdll.dll")] private static extern int LdrUnregisterDllNotification(IntPtr cookie);
    [DllImport("kernel32.dll")] private static extern void RtlCaptureContext(IntPtr context);
    [DllImport("kernel32.dll")] private static extern void GetCurrentThreadStackLimits(out IntPtr low, out IntPtr high);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool GetModuleHandleExW(uint flags, IntPtr address, out IntPtr module);
    [DllImport("kernel32.dll")] private static extern IntPtr VirtualQuery(IntPtr address, out MemoryInfo info, IntPtr length);
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo { public IntPtr BaseAddress, AllocationBase; public uint AllocationProtect; public ushort PartitionId; public IntPtr RegionSize; public uint State, Protect, Type; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetModuleFileNameW(IntPtr module, StringBuilder name, int size);

    private const int StackWords = 4096;   // 32 KB of stack above the callback
    private sealed record Load(string Name, IntPtr[] Stack, int Count, uint NativeThread, DateTime When);
    private static readonly ConcurrentQueue<Load> Loads = new();
    private static Notify? _callback;   // kept alive while registered
    private static IntPtr _cookie;
    private static string[] _watch = [];
    [ThreadStatic] private static IntPtr t_context;   // a 16-byte-aligned CONTEXT buffer per thread (never freed: diagnostics only)

    public static bool Start(params string[] dllNames)
    {
        if (_cookie != IntPtr.Zero) return true;
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64) return false;   // CONTEXT layout below is x64
        // The callback runs under the loader lock: anything it does for the first time (JIT compilation, P/Invoke stub
        // binding, loading an assembly) would be a nested load, which makes the outer load fail. Run the whole callback
        // path once beforehand with a made-up notification for a sentinel name, then register.
        _watch = [.. dllNames, "aw-warm-up"];
        var text = Marshal.StringToHGlobalUni("aw-warm-up");
        var unicode = Marshal.AllocHGlobal(IntPtr.Size * 2);
        var data = Marshal.AllocHGlobal(IntPtr.Size * 5);
        try
        {
            Marshal.WriteInt16(unicode, (short)("aw-warm-up".Length * 2)); Marshal.WriteInt16(unicode, 2, (short)("aw-warm-up".Length * 2 + 2));
            Marshal.WriteIntPtr(unicode, IntPtr.Size, text);
            Marshal.WriteIntPtr(data, IntPtr.Size * 2, unicode);
            OnNotify(1, data, IntPtr.Zero); OnNotify(2, data, IntPtr.Zero);
        }
        finally { Marshal.FreeHGlobal(data); Marshal.FreeHGlobal(unicode); Marshal.FreeHGlobal(text); }
        Report();   // warms up the resolver too
        Loads.Clear();
        _callback = OnNotify;
        return LdrRegisterDllNotification(0, _callback, IntPtr.Zero, out _cookie) == 0;
    }

    public static void Stop()
    {
        if (_cookie == IntPtr.Zero) return;
        LdrUnregisterDllNotification(_cookie); _cookie = IntPtr.Zero;
    }

    private static void OnNotify(uint reason, IntPtr data, IntPtr context)
    {
        try
        {
            if (reason != 1) return;   // LDR_DLL_NOTIFICATION_REASON_LOADED
            // LDR_DLL_LOADED_NOTIFICATION_DATA { ULONG Flags; PCUNICODE_STRING FullDllName; PCUNICODE_STRING BaseDllName; … }
            var baseName = Marshal.ReadIntPtr(data, IntPtr.Size * 2);
            var length = Marshal.ReadInt16(baseName) / 2;
            var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(baseName, IntPtr.Size), length);
            var watched = false;
            foreach (var w in _watch) if (string.Equals(w, name, StringComparison.OrdinalIgnoreCase)) { watched = true; break; }
            if (!watched) return;
            // The stack pointer of this thread (CONTEXT.Rsp at offset 0x98 on x64), then the committed stack above it.
            if (t_context == IntPtr.Zero) t_context = (Marshal.AllocHGlobal(1232 + 16) + 15) & ~(nint)15;
            RtlCaptureContext(t_context);
            var rsp = Marshal.ReadIntPtr(t_context, 0x98);
            GetCurrentThreadStackLimits(out _, out var high);
            var count = (int)Math.Min(StackWords, (high.ToInt64() - rsp.ToInt64()) / IntPtr.Size);
            var stack = new IntPtr[Math.Max(0, count)];
            if (count > 0) Marshal.Copy(rsp, stack, 0, count);
            Loads.Enqueue(new Load(name, stack, count, GetCurrentThreadId(), DateTime.Now));
        }
        catch (Exception) { }   // never disturb a load
    }

    /// <summary>
    /// One line per recorded load: the DLL, when, on which thread, and the modules whose return addresses are on the
    /// loading thread's stack (innermost first, consecutive repeats collapsed).
    /// </summary>
    public static List<string> Report()
    {
        const uint FromAddress = 4, UnchangedRefCount = 2;
        var lines = new List<string>();
        var path = new StringBuilder(520);
        var names = new Dictionary<IntPtr, string>();
        foreach (var load in Loads)
        {
            var modules = new List<string>();
            for (var i = 0; i < load.Count; i++)
            {
                var address = load.Stack[i];
                if (address.ToInt64() < 0x10000 || !GetModuleHandleExW(FromAddress | UnchangedRefCount, address, out var handle) || handle == IntPtr.Zero) continue;
                if (!AfterCall(address)) continue;
                if (!names.TryGetValue(handle, out var module))
                {
                    path.Clear(); GetModuleFileNameW(handle, path, path.Capacity);
                    names[handle] = module = System.IO.Path.GetFileName(path.ToString());
                }
                if (modules.Count > 0 && modules[^1].StartsWith(module + "+", StringComparison.Ordinal)) continue;
                modules.Add($"{module}+0x{address.ToInt64() - handle.ToInt64():x}");
            }
            lines.Add($"{load.Name} loaded at {load.When:HH:mm:ss.fff} on native thread {load.NativeThread} · modules on the stack (innermost first): {string.Join(" ← ", modules.Take(40))}");
        }
        return lines;
    }

    /// <summary>True when the bytes before an address form a call instruction (so the address is a return address).</summary>
    private static bool AfterCall(IntPtr address)
    {
        // Only committed, executable, non-guard memory, with the 7 bytes before the address in the same region.
        if (VirtualQuery(address, out var info, Marshal.SizeOf<MemoryInfo>()) == IntPtr.Zero || info.State != 0x1000) return false;
        if ((info.Protect & 0xF0) == 0 || (info.Protect & 0x100) != 0) return false;
        if (address.ToInt64() - 7 < info.BaseAddress.ToInt64()) return false;
        try
        {
            if (Marshal.ReadByte(address, -5) == 0xE8) return true;                                       // call rel32
            if (Marshal.ReadByte(address, -6) == 0xFF && Marshal.ReadByte(address, -5) == 0x15) return true;   // call [rip+disp32]
            if (Marshal.ReadByte(address, -7) == 0x48 && Marshal.ReadByte(address, -6) == 0xFF && Marshal.ReadByte(address, -5) == 0x15) return true;   // rex call [rip+disp32] (CFG)
            if (Marshal.ReadByte(address, -2) == 0xFF && (Marshal.ReadByte(address, -1) & 0x38) == 0x10) return true;   // call reg / [reg]
            if (Marshal.ReadByte(address, -3) == 0xFF && (Marshal.ReadByte(address, -2) & 0x38) == 0x10) return true;   // call [reg+disp8]
            return false;
        }
        catch (Exception) { return false; }
    }
}
