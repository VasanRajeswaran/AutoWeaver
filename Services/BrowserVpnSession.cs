using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public enum BrowserVpnState { Direct, Starting, Running, Blocked }

/// <summary>Userspace WireGuard transport. Never installs adapters, services or Windows routes.</summary>
public sealed class BrowserVpnSession : IDisposable
{
    public const string HelperSha256 = "B176B561FD8BF15D828FCAB484CFD5B4FB941CB9F61807901CA64B955AF27E1F";
    public static string HelperPath => Path.Combine(AppContext.BaseDirectory, "Assets", "Tools", "wireproxy.exe");
    private readonly BrowserProxyGateway _gateway;
    private readonly object _gate = new();
    private Process? _process;
    private KillOnCloseJob? _job;
    private CancellationTokenSource? _connectCancellation;
    private volatile BrowserVpnState _state;
    private bool _disposed;
    private long _generation, _operationId, _verificationId;
    private string? _profileId, _profileName;
    private VpnVerificationResult? _verification;
    public BrowserVpnState State => _state;
    /// <summary>True when firewall enforcement is required (set by the app at start-up): disconnecting then always blocks.</summary>
    public static Func<bool> StrictMode { get; set; } = () => false;
    private int _socksPort;
    /// <summary>
    /// The helper's loopback SOCKS5 port while the tunnel runs, else null. Everything sent there goes only into the
    /// tunnel (the helper has no other route), and the port closes with the tunnel: used for app uploads.
    /// </summary>
    public int? TunnelSocksPort { get { lock (_gate) return _state == BrowserVpnState.Running && _socksPort > 0 ? _socksPort : null; } }
    public string? ProfileId { get { lock (_gate) return _profileId; } }
    public string? ProfileName { get { lock (_gate) return _profileName; } }
    public VpnVerificationResult? Verification { get { lock (_gate) return _verification; } }
    public event Action? StateChanged;
    public BrowserVpnSession(BrowserProxyGateway gateway) { _gateway = gateway; _gateway.RouteChanged += OnRouteChanged; }

    private bool _heldByAgent;
    /// <summary>The VPN was turned off while an agent task holds the protected route: traffic stays blocked until the task ends.</summary>
    public bool HeldByAgent { get { lock (_gate) return _heldByAgent && _state == BrowserVpnState.Blocked; } }

    /// <summary>The direct route deferred by an agent task's hold is applied once the task ends: the state follows.</summary>
    private void OnRouteChanged(BrowserProxyMode mode)
    {
        var changed = false;
        lock (_gate)
        {
            if (_disposed || !_heldByAgent) return;
            if (mode == BrowserProxyMode.Direct && _state == BrowserVpnState.Blocked) { _heldByAgent = false; SetStateLocked(BrowserVpnState.Direct); changed = true; }
            else if (mode != BrowserProxyMode.Blocked) _heldByAgent = false;
        }
        if (changed) StateChanged?.Invoke();
    }

    public static string CreateConfiguration(WireGuardConfiguration configuration, int socksPort)
    {
        if (socksPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(socksPort));
        var parsed = WireGuardConfiguration.Parse(configuration.CanonicalText);
        if (!Regex.IsMatch(parsed.CanonicalText, @"(?im)^DNS\s*=\s*\S+"))
            throw new InvalidDataException("Browser-only VPN needs DNS servers in the configuration. Download a fresh NordVPN WireGuard configuration with DNS included.");
        // No routing exceptions, WGConfig includes, metrics listener or destination logging.
        return parsed.CanonicalText + $"\n[Resolve]\nResolveStrategy = ipv4\n\n[Socks5]\nBindAddress = 127.0.0.1:{socksPort}\n";
    }
    public async Task ConnectAsync(VpnProfile profile, VpnProfileStore store, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(store);
        token.ThrowIfCancellationRequested();
        CancellationTokenSource operation;
        long operationId;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CancelConnectLocked();
            _gateway.Block(); StopProcessLocked();
            operation = CancellationTokenSource.CreateLinkedTokenSource(token);
            _connectCancellation = operation;
            operationId = ++_operationId;
            _profileId = profile.Id; _profileName = profile.Name;
            SetStateLocked(BrowserVpnState.Starting);
        }
        StateChanged?.Invoke();
        string? directory = null;
        try
        {
            operation.Token.ThrowIfCancellationRequested();
            if (WireGuardTunnelService.InstalledProfileIds().Count > 0)
                throw new InvalidOperationException("Remove the old Windows-wide AutoWeaver tunnel before using browser-only VPN.");
            if (!File.Exists(HelperPath)) throw new FileNotFoundException("The bundled browser VPN helper is missing. Use the complete AutoWeaver build folder.");
            using (var input = File.OpenRead(HelperPath))
                if (!Convert.ToHexString(SHA256.HashData(input)).Equals(HelperSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("The browser VPN helper does not match this build. Restore the original helper file.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(operation.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            directory = Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "BrowserVpnRuntime", Guid.NewGuid().ToString("N"));
            WireGuardTunnelService.SecureDirectory(directory, includeCurrentUser: true);
            var path = Path.Combine(directory, "tunnel.conf");
            // 0.20.5 (C4 of 0.20.4): the helper binds its SOCKS port itself, so the free port found here can be taken by
            // another local program before the helper binds it; that program would then answer the SOCKS handshake and
            // receive the browser's traffic. Now the port is used only when Windows' TCP table shows the helper's own
            // process listening on it (never asked otherwise); a port taken meanwhile stops this helper and a new port is
            // tried, at most PortAttempts times within the same 12-second start limit.
            Process process; int port;
            for (var attempt = 1; ; attempt++)
            {
                port = FreeLoopbackPort();
                await File.WriteAllTextAsync(path, CreateConfiguration(store.ReadConfiguration(profile), port), new UTF8Encoding(false), operation.Token);
                var info = new ProcessStartInfo(HelperPath)
                {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                info.ArgumentList.Add("--config"); info.ArgumentList.Add(path); info.ArgumentList.Add("--silent");
                lock (_gate)
                {
                    EnsureOperationLocked(operationId, operation.Token);
                    _job = new KillOnCloseJob();
                    process = Process.Start(info) ?? throw new InvalidOperationException("The browser VPN helper could not start.");
                    _process = process;
                    _job.Add(process);
                    // Some helper errors can include configuration values; never retain or display raw output.
                    _ = DrainAsync(process.StandardOutput.BaseStream);
                    _ = DrainAsync(process.StandardError.BaseStream);
                    var started = process;
                    process.Exited += (_, _) => OnHelperExited(started);
                    process.EnableRaisingEvents = true;
                }
                if (await WaitForHelperAsync(process, port, operationId, operation.Token, timeout.Token)) break;
                lock (_gate) { EnsureOperationLocked(operationId, operation.Token); StopProcessLocked(); }
                if (attempt >= PortAttempts)
                    throw new InvalidOperationException("Another program on this computer kept taking the browser VPN's local port. Browser traffic remains blocked; close that program and connect again.");
            }
            await Task.Delay(150, timeout.Token);
            // Do not report a successful connection while its temporary plaintext still exists.
            DeleteTemporaryConfiguration(directory);
            directory = null;
            // The port must still be the helper's at the moment it is handed to the gateway.
            var owner = PortOwner(port, process);
            lock (_gate)
            {
                EnsureOperationLocked(operationId, operation.Token);
                if (process.HasExited) throw new InvalidOperationException("The browser VPN helper stopped during startup.");
                if (owner != NetworkProbe.ListenerOwner.Expected) throw new InvalidOperationException("The browser VPN's local port is not held by its helper any more. Browser traffic remains blocked; connect again.");
                _gateway.UseSocks5(port); _socksPort = port; SetStateLocked(BrowserVpnState.Running);
            }
            StateChanged?.Invoke();
        }
        catch (OperationCanceledException) when (!operation.IsCancellationRequested)
        {
            FailOperation(operationId);
            throw new TimeoutException("The browser VPN did not start in time. Browser traffic remains blocked until you retry or disconnect.");
        }
        catch
        {
            FailOperation(operationId); throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_connectCancellation, operation)) _connectCancellation = null;
                operation.Dispose();
            }
            if (directory != null) DeleteTemporaryConfiguration(directory);
        }
    }

    /// <summary>How many SOCKS ports a connect tries when another program takes the chosen one first.</summary>
    internal const int PortAttempts = 3;

    /// <summary>A loopback port that is free right now (Windows picks it; it is released at once for the helper to bind).</summary>
    private static int FreeLoopbackPort()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        try { reservation.Start(); return ((IPEndPoint)reservation.LocalEndpoint).Port; }
        finally { reservation.Stop(); }
    }

    /// <summary>Test hook: the TCP table (the real one is Windows' own, read without administrator rights).</summary>
    internal static Func<IReadOnlyList<NetworkProbe.Tcp>> TcpTable { get; set; } = NetworkProbe.TcpConnections;

    private static NetworkProbe.ListenerOwner PortOwner(int port, Process helper)
    {
        int pid;
        try { pid = helper.Id; } catch (InvalidOperationException) { return NetworkProbe.ListenerOwner.None; }
        return NetworkProbe.LoopbackListener(TcpTable(), port, pid);
    }

    /// <summary>
    /// Waits until the helper itself listens on <paramref name="port"/> and answers the SOCKS handshake (true), or another
    /// process holds the port (false: try another). Throws when the helper exits for any other reason, or on the time limit.
    /// </summary>
    private async Task<bool> WaitForHelperAsync(Process process, int port, long operationId, CancellationToken operation, CancellationToken timeout)
    {
        while (true)
        {
            timeout.ThrowIfCancellationRequested();
            bool exited;
            lock (_gate) { EnsureOperationLocked(operationId, operation); exited = process.HasExited; }
            var owner = PortOwner(port, process);
            if (owner == NetworkProbe.ListenerOwner.Other) return false;   // never handshake with someone else's listener
            if (exited) throw new InvalidOperationException("The browser VPN helper could not start the supplied configuration. Reimport the NordVPN WireGuard file and try again.");
            if (owner == NetworkProbe.ListenerOwner.Expected && await SocksReadyAsync(port, timeout)) return true;
            await Task.Delay(100, timeout);
        }
    }

    private static void DeleteTemporaryConfiguration(string directory)
    {
        try
        {
            var path = Path.Combine(directory, "tunnel.conf");
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("The temporary browser VPN configuration could not be removed. The connection was not activated. Close AutoWeaver and try again.");
        }
    }

    private void EnsureOperationLocked(long operationId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_disposed || operationId != _operationId) throw new OperationCanceledException("The browser VPN operation was superseded.", token);
    }

    private void OnHelperExited(Process process)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_process, process)) return;
            BlockGatewayLocked(); SetStateLocked(BrowserVpnState.Blocked);
        }
        StateChanged?.Invoke();
    }

    private void FailOperation(long operationId)
    {
        lock (_gate)
        {
            // A cancelled old Connect must not block a newer connection or explicit Disconnect.
            if (_disposed || operationId != _operationId) return;
            BlockGatewayLocked(); StopProcessLocked(); SetStateLocked(BrowserVpnState.Blocked);
        }
        StateChanged?.Invoke();
    }
    private static async Task DrainAsync(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }
    private static async Task<bool> SocksReadyAsync(int port, CancellationToken token)
    {
        try
        {
            using var client = new TcpClient();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(500);
            await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
            var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, deadline.Token);
            var response = new byte[2]; await stream.ReadExactlyAsync(response, deadline.Token);
            return response[0] == 5 && response[1] == 0;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException) { token.ThrowIfCancellationRequested(); return false; }
    }
    public void Disconnect(bool blockTraffic = false)
    {
        // Strict mode: turning the VPN off never opens the normal connection.
        if (!blockTraffic && StrictMode()) blockTraffic = true;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ++_operationId; CancelConnectLocked();
            _gateway.Block(); StopProcessLocked(); _profileId = null; _profileName = null;
            if (blockTraffic) SetStateLocked(BrowserVpnState.Blocked);
            else
            {
                _gateway.UseDirect();
                // An agent task holds the protected route: the gateway blocks instead, and the state says so.
                _heldByAgent = _gateway.DirectDeferred;
                SetStateLocked(_heldByAgent ? BrowserVpnState.Blocked : BrowserVpnState.Direct);
            }
        }
        StateChanged?.Invoke();
    }
    private readonly SemaphoreSlim _verificationGate = new(1, 1);
    public async Task<VpnVerificationResult> VerifyAsync(CancellationToken token = default)
    {
        await _verificationGate.WaitAsync(token);
        try { return await VerifyOnceAsync(token); }
        finally { _verificationGate.Release(); }
    }
    private async Task<VpnVerificationResult> VerifyOnceAsync(CancellationToken token)
    {
        long generation, verificationId;
        Uri proxy;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = _generation; verificationId = ++_verificationId;
            proxy = new Uri(_gateway.ProxyUri);
        }
        using var verifier = new VpnConnectionVerifier(proxy);
        var result = await verifier.VerifyAsync(token);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_disposed || generation != _generation || verificationId != _verificationId)
                throw new InvalidOperationException("The browser connection changed or a newer check started. Verify it again.");
            if (_state == BrowserVpnState.Running && !VpnConnectionRetry.IsUnitedKingdom(result))
            {
                _gateway.Block(); StopProcessLocked(); SetStateLocked(BrowserVpnState.Blocked);
            }
            _verification = result;
        }
        StateChanged?.Invoke(); return result;
    }
    private void SetStateLocked(BrowserVpnState state)
    { _state = state; ++_generation; _verification = null; }
    private void CancelConnectLocked()
    {
        _connectCancellation?.Cancel();
        _connectCancellation = null; // The owning Connect's finally disposes it.
    }
    private void StopProcessLocked()
    {
        var process = _process; _process = null;
        _job?.Dispose(); _job = null;
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return; _disposed = true;
            ++_operationId; CancelConnectLocked();
            BlockGatewayLocked(); StopProcessLocked(); SetStateLocked(BrowserVpnState.Blocked);
        }
        _gateway.RouteChanged -= OnRouteChanged;
    }

    /// <summary>
    /// Blocks the gateway. 0.20.4: a gateway already disposed (an owner that disposed it first) carries no traffic at all,
    /// so that is not an error here: before, its ObjectDisposedException skipped StopProcessLocked, and the VPN helper
    /// (with its open tunnel) kept running until AutoWeaver exited.
    /// </summary>
    private void BlockGatewayLocked()
    {
        try { _gateway.Block(); }
        catch (ObjectDisposedException) { }
    }

    private sealed class KillOnCloseJob : IDisposable
    {
        private IntPtr _handle;
        public KillOnCloseJob()
        {
            _handle = CreateJobObject(IntPtr.Zero, null);
            if (_handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            var limits = new ExtendedLimit { BasicLimitInformation = new BasicLimit { LimitFlags = 0x2000 } };
            var size = Marshal.SizeOf<ExtendedLimit>(); var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(limits, buffer, false);
                if (!SetInformationJobObject(_handle, 9, buffer, (uint)size)) { var error = Marshal.GetLastWin32Error(); Dispose(); throw new Win32Exception(error); }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        public void Add(Process process)
        {
            if (!AssignProcessToJobObject(_handle, process.Handle))
            { process.Kill(); throw new Win32Exception(Marshal.GetLastWin32Error(), "The browser VPN could not be attached to this app's lifetime."); }
        }
        public void Dispose() { if (_handle != IntPtr.Zero) { CloseHandle(_handle); _handle = IntPtr.Zero; } }
        [StructLayout(LayoutKind.Sequential)] private struct BasicLimit
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
        [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimit
        {
            public BasicLimit BasicLimitInformation; public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr information, uint length);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    }
}
