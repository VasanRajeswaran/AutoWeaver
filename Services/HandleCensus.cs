using System.Diagnostics.Tracing;
using System.Runtime.InteropServices;
using System.Text;

namespace AutoWeaver.Services;

/// <summary>
/// Diagnostics for leak checks: this process's own handles counted by kernel object type (Event, Thread, Section…), so a
/// growing handle count can be traced to its kind; the names behind File and Key handles; and the ETW providers this
/// process has registered (one EtwRegistration handle each), so EtwRegistration growth can be traced to its provider.
/// Reads only the current process's handles; queries never block (pipe and device names are not read).
/// </summary>
internal static class HandleCensus
{
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleEntry
    {
        public IntPtr Object; public IntPtr UniqueProcessId; public IntPtr HandleValue;
        public uint GrantedAccess; public ushort CreatorBackTraceIndex; public ushort ObjectTypeIndex; public uint HandleAttributes; public uint Reserved;
    }
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returned);
    [DllImport("ntdll.dll")] private static extern int NtQueryObject(IntPtr handle, int infoClass, IntPtr info, int length, out int returned);
    [DllImport("kernel32.dll")] private static extern int GetFileType(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetFinalPathNameByHandleW(IntPtr handle, StringBuilder path, int length, int flags);
    [DllImport("advapi32.dll")] private static extern int EnumerateTraceGuidsEx(int infoClass, IntPtr inBuffer, int inSize, IntPtr outBuffer, int outSize, out int returned);

    /// <summary>Every handle of this process with its kernel type name.</summary>
    private static List<(IntPtr Handle, string Type)> Handles()
    {
        const int SystemExtendedHandleInformation = 64, ObjectTypeInformation = 2;
        var length = 1 << 20; IntPtr buffer;
        while (true)
        {
            buffer = Marshal.AllocHGlobal(length);
            var status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, length, out var needed);
            if (status == 0) break;
            Marshal.FreeHGlobal(buffer);
            if ((uint)status != 0xC0000004) return new();   // not "length mismatch": unavailable
            length = Math.Max(length * 2, needed + 65536);
        }
        var result = new List<(IntPtr, string)>();
        var names = new Dictionary<ushort, string>();
        var typeBuffer = Marshal.AllocHGlobal(4096);
        try
        {
            var count = Marshal.ReadIntPtr(buffer).ToInt64();
            var entries = buffer + IntPtr.Size * 2;
            var size = Marshal.SizeOf<HandleEntry>();
            var self = Environment.ProcessId;
            for (long i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<HandleEntry>(entries + (int)(i * size));
                if (entry.UniqueProcessId.ToInt64() != self) continue;
                if (!names.TryGetValue(entry.ObjectTypeIndex, out var name))
                {
                    name = NtQueryObject(entry.HandleValue, ObjectTypeInformation, typeBuffer, 4096, out _) == 0
                        ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(typeBuffer, IntPtr.Size), Marshal.ReadInt16(typeBuffer) / 2) ?? "?" : "type " + entry.ObjectTypeIndex;
                    names[entry.ObjectTypeIndex] = name;
                }
                result.Add((entry.HandleValue, name));
            }
        }
        finally { Marshal.FreeHGlobal(typeBuffer); Marshal.FreeHGlobal(buffer); }
        return result;
    }

    public static Dictionary<string, int> ByType()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, type) in Handles()) result[type] = result.GetValueOrDefault(type) + 1;
        return result;
    }

    /// <summary>
    /// File and Key handles by what they refer to ("File C:\…\Local State", "Key \REGISTRY\USER\…", "File (pipe)").
    /// Only disk files and registry keys are named; names of pipes and devices are never queried (that can block).
    /// </summary>
    public static Dictionary<string, int> Named()
    {
        const int ObjectNameInformation = 1, FileTypeDisk = 1;
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var nameBuffer = Marshal.AllocHGlobal(8192);
        var path = new StringBuilder(1024);
        try
        {
            foreach (var (handle, type) in Handles())
            {
                string? key = null;
                if (type == "File")
                {
                    var kind = GetFileType(handle);
                    if (kind == FileTypeDisk) { path.Clear(); key = GetFinalPathNameByHandleW(handle, path, path.Capacity, 0) > 0 ? "File " + path.ToString().Replace(@"\\?\", "") : "File (disk, unnamed)"; }
                    else key = kind switch { 2 => "File (character device)", 3 => "File (pipe)", _ => "File (other)" };
                }
                else if (type == "Key")
                    key = "Key " + (NtQueryObject(handle, ObjectNameInformation, nameBuffer, 8192, out _) == 0
                        ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(nameBuffer, IntPtr.Size), Marshal.ReadInt16(nameBuffer) / 2) : "?");
                if (key != null) result[key] = result.GetValueOrDefault(key) + 1;
            }
        }
        finally { Marshal.FreeHGlobal(nameBuffer); }
        return result;
    }

    /// <summary>
    /// The ETW providers this process has registered, with the number of registrations of each (one EtwRegistration
    /// handle per registration). Read with EnumerateTraceGuidsEx, which lists every registered provider on the machine
    /// with the process ids that registered it.
    /// </summary>
    public static Dictionary<Guid, int> EtwProviders()
    {
        const int TraceGuidQueryList = 0, TraceGuidQueryInfo = 1;
        var result = new Dictionary<Guid, int>();
        var self = Environment.ProcessId;
        var guidSize = Marshal.SizeOf<Guid>();
        var length = 64 * 1024; IntPtr list;
        int returned;
        while (true)
        {
            list = Marshal.AllocHGlobal(length);
            var status = EnumerateTraceGuidsEx(TraceGuidQueryList, IntPtr.Zero, 0, list, length, out returned);
            if (status == 0) break;
            Marshal.FreeHGlobal(list);
            if (status != 122) return result;   // not ERROR_INSUFFICIENT_BUFFER
            length = Math.Max(length * 2, returned + 4096);
        }
        var guid = Marshal.AllocHGlobal(guidSize);
        var infoLength = 64 * 1024; var info = Marshal.AllocHGlobal(infoLength);
        try
        {
            for (var i = 0; i < returned / guidSize; i++)
            {
                var id = Marshal.PtrToStructure<Guid>(list + i * guidSize);
                Marshal.StructureToPtr(id, guid, false);
                var status = EnumerateTraceGuidsEx(TraceGuidQueryInfo, guid, guidSize, info, infoLength, out var needed);
                if (status == 122) { Marshal.FreeHGlobal(info); infoLength = needed + 4096; info = Marshal.AllocHGlobal(infoLength); status = EnumerateTraceGuidsEx(TraceGuidQueryInfo, guid, guidSize, info, infoLength, out _); }
                if (status != 0) continue;
                // TRACE_GUID_INFO { ULONG InstanceCount; ULONG Reserved; } then TRACE_PROVIDER_INSTANCE_INFO { NextOffset, EnableCount, Pid, Flags } chained by NextOffset.
                var instances = Marshal.ReadInt32(info);
                var offset = 8;
                for (var k = 0; k < instances; k++)
                {
                    var next = Marshal.ReadInt32(info, offset);
                    if (Marshal.ReadInt32(info, offset + 8) == self) result[id] = result.GetValueOrDefault(id) + 1;
                    if (next == 0) break;
                    offset += next;
                }
            }
        }
        finally { Marshal.FreeHGlobal(info); Marshal.FreeHGlobal(guid); Marshal.FreeHGlobal(list); }
        return result;
    }

    /// <summary>
    /// A readable name for a provider: a .NET EventSource of this process (named, so its owner is the .NET runtime or a
    /// library), a provider registered on the machine (from logman's list), or the bare GUID (a native TraceLogging
    /// provider, e.g. one inside the WebView2 runtime's in-process DLLs).
    /// </summary>
    public static Func<Guid, string> ProviderNames()
    {
        var names = new Dictionary<Guid, string>();
        foreach (var source in EventSource.GetSources()) names.TryAdd(source.Guid, ".NET EventSource " + source.Name);
        try
        {
            using var logman = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("logman.exe", "query providers") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            if (logman != null)
            {
                var text = logman.StandardOutput.ReadToEnd(); logman.WaitForExit(30000);
                foreach (var line in text.Split('\n'))
                {
                    var brace = line.LastIndexOf('{');
                    if (brace > 0 && Guid.TryParse(line[brace..].Trim(), out var g)) names.TryAdd(g, line[..brace].Trim());
                }
            }
        }
        catch (Exception) { }   // names are a convenience; GUIDs remain
        return g => names.TryGetValue(g, out var n) ? $"{n} {{{g}}}" : $"unregistered (TraceLogging) {{{g}}}";
    }

    /// <summary>Types whose count changed between two censuses ("Event +180, Thread +2").</summary>
    public static string Difference(Dictionary<string, int> before, Dictionary<string, int> after) =>
        string.Join(", ", after.Keys.Union(before.Keys).Select(k => (k, d: after.GetValueOrDefault(k) - before.GetValueOrDefault(k))).Where(x => x.d != 0).OrderByDescending(x => Math.Abs(x.d)).Select(x => $"{x.k} {x.d:+0;-0}"));

    public static string Difference(Dictionary<Guid, int> before, Dictionary<Guid, int> after, Func<Guid, string> name) =>
        string.Join("; ", after.Keys.Union(before.Keys).Select(k => (k, d: after.GetValueOrDefault(k) - before.GetValueOrDefault(k))).Where(x => x.d != 0).OrderByDescending(x => Math.Abs(x.d)).Select(x => $"{name(x.k)} {x.d:+0;-0}"));
}
