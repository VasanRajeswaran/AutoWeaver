using System.IO;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace AutoWeaver.Services;

/// <summary>
/// Leak-check instruments that need no administrator rights: which processes this process started (browsers and the
/// VPN helper), which TCP connections and UDP sockets each of them owns (Windows' connection tables), and what the
/// Windows DNS cache holds. They observe sockets, not packets: see docs/NETWORK-ENFORCEMENT.md for what that does
/// and does not prove.
/// </summary>
internal static class NetworkProbe
{
    public sealed record Proc(int Id, int Parent, string Name);
    public sealed record Tcp(int Pid, IPEndPoint Local, IPEndPoint Remote, int State);
    public sealed record Udp(int Pid, IPEndPoint Local);

    /// <summary>
    /// Every process descended from <paramref name="root"/> (default: this process), with its name. Windows reuses process
    /// IDs, and a process keeps the ID of a parent that has long exited: matching IDs alone once counted the user's own
    /// Microsoft Edge (whose old launcher's ID had been reused by one of AutoWeaver's children) as AutoWeaver's, and the
    /// leak check reported Edge's ordinary traffic. A child must have started after its parent; otherwise it is not one.
    /// </summary>
    public static List<Proc> Descendants(int? root = null) => DescendantsOf(Snapshot(), root ?? Environment.ProcessId, CreationTime);

    /// <summary>The tree walk itself, on a given process table and creation-time lookup (testable).</summary>
    internal static List<Proc> DescendantsOf(IReadOnlyList<Proc> all, int root, Func<int, long?> creationTime)
    {
        var result = new List<Proc>();
        var created = new Dictionary<int, long?>();
        long? Created(int pid) { if (!created.TryGetValue(pid, out var at)) created[pid] = at = creationTime(pid); return at; }
        var frontier = new Queue<int>(); frontier.Enqueue(root);
        var seen = new HashSet<int>();
        while (frontier.Count > 0)
        {
            var parent = frontier.Dequeue();
            var parentCreated = Created(parent);
            foreach (var child in all.Where(p => p.Parent == parent && p.Id != parent))
            {
                // Unknown times (a protected process, or one that just exited) are not trusted to be children.
                if (parentCreated is not { } before || Created(child.Id) is not { } at || at < before) continue;
                if (seen.Add(child.Id)) { result.Add(child); frontier.Enqueue(child.Id); }
            }
        }
        return result;
    }

    /// <summary>A process's creation time (FILETIME ticks), or null when it cannot be read. Read-only query.</summary>
    internal static long? CreationTime(int pid)
    {
        var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)pid);
        if (handle == IntPtr.Zero) return null;
        try { return GetProcessTimes(handle, out var creation, out _, out _, out _) ? creation : null; }
        finally { CloseHandle(handle); }
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    public static List<Tcp> TcpConnections()
    {
        var list = new List<Tcp>();
        foreach (var family in new[] { 2, 23 })
        {
            // 0.20.5: the table can grow between the size query and the read (ERROR_INSUFFICIENT_BUFFER): the read is retried
            // with the new size. Before, that family's whole table was silently skipped, so a listener could look absent.
            var size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 5 /* TCP_TABLE_OWNER_PID_ALL */, 0);
            var buffer = IntPtr.Zero;
            try
            {
                uint status = 122;
                for (var attempt = 0; attempt < 4 && status == 122; attempt++)
                {
                    if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
                    size += 4096;   // headroom for rows added meanwhile
                    buffer = Marshal.AllocHGlobal(size);
                    status = GetExtendedTcpTable(buffer, ref size, false, family, 5, 0);
                }
                if (status != 0) continue;   // unreadable: callers treat a missing listener as "not ready", never as a pass
                var count = Marshal.ReadInt32(buffer);
                var row = buffer + 4;
                for (var i = 0; i < count; i++)
                {
                    if (family == 2)
                    {
                        var state = Marshal.ReadInt32(row);
                        var local = new IPEndPoint(new IPAddress((uint)Marshal.ReadInt32(row + 4)), Port(row + 8));
                        var remote = new IPEndPoint(new IPAddress((uint)Marshal.ReadInt32(row + 12)), Port(row + 16));
                        list.Add(new(Marshal.ReadInt32(row + 20), local, remote, state));
                        row += 24;
                    }
                    else
                    {
                        // MIB_TCP6ROW_OWNER_PID: local addr[16], scope, port, remote addr[16], scope, port, state, pid
                        var local = new IPEndPoint(new IPAddress(Bytes(row, 16), Marshal.ReadInt32(row + 16)), Port(row + 20));
                        var remote = new IPEndPoint(new IPAddress(Bytes(row + 24, 16), Marshal.ReadInt32(row + 40)), Port(row + 44));
                        list.Add(new(Marshal.ReadInt32(row + 52), local, remote, Marshal.ReadInt32(row + 48)));
                        row += 56;
                    }
                }
            }
            finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
        }
        return list;
    }

    public enum ListenerOwner { None, Expected, Other }

    /// <summary>
    /// 0.20.5 (the VPN helper's SOCKS port race, C4 of 0.20.4): who answers TCP connections to 127.0.0.1:<paramref name="port"/>,
    /// from a TCP table. A listener bound to 127.0.0.1 itself receives them (it wins over a wildcard one); without one, a
    /// wildcard (0.0.0.0) listener does. <see cref="ListenerOwner.Expected"/> only when that listener belongs to
    /// <paramref name="expectedPid"/> (and no other process listens on 127.0.0.1 there).
    /// </summary>
    public static ListenerOwner LoopbackListener(IEnumerable<Tcp> table, int port, int expectedPid)
    {
        var listeners = table.Where(t => t.State == 2 /* LISTEN */ && t.Local.Port == port && t.Local.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).ToList();
        var exact = listeners.Where(t => t.Local.Address.Equals(IPAddress.Loopback)).ToList();
        var answering = exact.Count > 0 ? exact : listeners.Where(t => t.Local.Address.Equals(IPAddress.Any)).ToList();
        if (answering.Count == 0) return ListenerOwner.None;
        return answering.All(t => t.Pid == expectedPid) ? ListenerOwner.Expected : ListenerOwner.Other;
    }

    public static List<Udp> UdpSockets()
    {
        var list = new List<Udp>();
        foreach (var family in new[] { 2, 23 })
        {
            var size = 0;
            GetExtendedUdpTable(IntPtr.Zero, ref size, false, family, 1 /* UDP_TABLE_OWNER_PID */, 0);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedUdpTable(buffer, ref size, false, family, 1, 0) != 0) continue;
                var count = Marshal.ReadInt32(buffer);
                var row = buffer + 4;
                for (var i = 0; i < count; i++)
                {
                    if (family == 2) { list.Add(new(Marshal.ReadInt32(row + 8), new IPEndPoint(new IPAddress((uint)Marshal.ReadInt32(row)), Port(row + 4)))); row += 12; }
                    else { list.Add(new(Marshal.ReadInt32(row + 24), new IPEndPoint(new IPAddress(Bytes(row, 16), Marshal.ReadInt32(row + 16)), Port(row + 20)))); row += 28; }
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return list;
    }

    /// <summary>Whether the Windows DNS client cache holds <paramref name="name"/> (as an answer or a "does not exist" entry).</summary>
    public static bool DnsCacheContains(string name)
    {
        // 0.20.4: bounded, both pipes drained, ended on timeout (ProcessRunner). An unreadable cache counts as "contains",
        // so a DNS leak check never treats a name as fresh (and new) when the cache could not be read.
        var result = ProcessRunner.Run("ipconfig.exe", "/displaydns", TimeSpan.FromSeconds(15));
        return result.TimedOut || result.ExitCode != 0 || result.Output.Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Connections owned by these processes that go anywhere other than this computer (loopback). The VPN helper is
    /// excluded by name: its only expected traffic is encrypted WireGuard UDP, which owns no TCP connection anyway.
    /// </summary>
    public static List<string> NonLoopbackTcp(IEnumerable<Proc> processes, string? except = "wireproxy.exe")
    {
        var watched = processes.Where(p => !string.Equals(p.Name, except, StringComparison.OrdinalIgnoreCase)).ToDictionary(p => p.Id, p => p.Name);
        return TcpConnections()
            .Where(c => watched.ContainsKey(c.Pid) && c.State != 2 /* LISTEN */ && !IPAddress.IsLoopback(c.Remote.Address) && !c.Remote.Address.Equals(IPAddress.Any) && !c.Remote.Address.Equals(IPAddress.IPv6Any))
            .Select(c => $"{watched[c.Pid]} ({c.Pid}) -> {c.Remote}").Distinct().ToList();
    }

    /// <summary>
    /// Writes every process (id, parent, executable) once a second to <paramref name="path"/> (JSON lines with a UTC
    /// timestamp) until cancelled, so connections in a kernel trace can be tied to an exact executable and parent.
    /// </summary>
    public static Task LogProcessesAsync(string path, CancellationToken token) => Task.Run(async () =>
    {
        using var writer = new StreamWriter(path, append: true);
        while (!token.IsCancellationRequested)
        {
            try { await writer.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(new { at = DateTimeOffset.UtcNow, processes = Snapshot().Select(p => new[] { p.Id.ToString(), p.Parent.ToString(), p.Name }) })); await writer.FlushAsync(); }
            catch (Exception) { }
            try { await Task.Delay(1000, token); } catch (OperationCanceledException) { }
        }
    });

    /// <summary>Real hostnames for DNS checks; the first one not already in the cache is used, so its appearance is new.</summary>
    public static readonly string[] DnsProbeNames = ["www.example.org", "www.example.net", "example.edu", "www.iana.org", "www.ietf.org", "www.w3.org", "www.rfc-editor.org", "www.icann.org", "www.wikipedia.org", "www.mozilla.org"];
    public static string? Uncached(IEnumerable<string> names) => names.FirstOrDefault(name => !DnsCacheContains(name));

    /// <summary>A process's command line (without the profile path), for diagnosing which browser part opened a connection.</summary>
    public static string CommandLine(int pid)
    {
        try
        {
            var text = ProcessRunner.Run("powershell.exe", $"-NoProfile -NonInteractive -Command \"(Get-CimInstance Win32_Process -Filter 'ProcessId={pid}').CommandLine\"", TimeSpan.FromSeconds(15)).Output.Trim();
            text = System.Text.RegularExpressions.Regex.Replace(text, @"--user-data-dir=(""[^""]*""|\S+)", "--user-data-dir=…");
            return text.Length > 4000 ? text[..4000] + "…" : text;
        }
        catch (Exception) { return ""; }
    }

    private static int Port(IntPtr at) => (Marshal.ReadByte(at) << 8) | Marshal.ReadByte(at + 1);
    private static byte[] Bytes(IntPtr at, int length) { var bytes = new byte[length]; Marshal.Copy(at, bytes, 0, length); return bytes; }

    private static List<Proc> Snapshot()
    {
        var list = new List<Proc>();
        var snapshot = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return list;
        try
        {
            var entry = new ProcessEntry { Size = Marshal.SizeOf<ProcessEntry>() };
            for (var ok = Process32First(snapshot, ref entry); ok; ok = Process32Next(snapshot, ref entry))
                list.Add(new((int)entry.ProcessId, (int)entry.ParentProcessId, entry.ExeFile));
        }
        finally { CloseHandle(snapshot); }
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public int Size; public uint Usage; public uint ProcessId; public IntPtr DefaultHeapId; public uint ModuleId;
        public uint Threads; public uint ParentProcessId; public int PriorityClassBase; public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
}
