using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed record TunnelStatus(bool Installed, bool Running, string Description);

/// <summary>Migration: removes legacy AutoWeaver-owned Windows tunnels through the official client.</summary>
public sealed class WireGuardTunnelService
{
    public const string DownloadUrl = "https://www.wireguard.com/install/";
    public static string ClientPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WireGuard", "wireguard.exe");
    public static bool ClientInstalled => File.Exists(ClientPath);
    public static string RequestRoot => Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "VpnRequests");
    internal static string SystemRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Saturn64-WireGuard");
    public static string TunnelName(string id)
    {
        VpnProfileStore.ValidateId(id);
        // WireGuard limits names to 32 characters; preserve every GUID bit in 26 characters.
        return "s64_" + Convert.ToBase64String(Guid.ParseExact(id, "N").ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
    public static TunnelStatus GetStatus(string id)
    {
        var manager = OpenSCManager(null, null, 1);
        if (manager == IntPtr.Zero) return new(true, false, "Service status unavailable");
        try
        {
            var service = OpenService(manager, "WireGuardTunnel$" + TunnelName(id), 4);
            if (service == IntPtr.Zero) return Marshal.GetLastWin32Error() == 1060 ? new(false, false, "Disconnected") : new(true, false, "Service status unavailable");
            try
            {
                if (!QueryServiceStatus(service, out var state)) return new(true, false, "Service status unavailable");
                return new(true, state.CurrentState == 4, state.CurrentState switch
                { 4 => "Tunnel service running · connection not yet verified", 1 => "Tunnel service stopped", 2 => "Tunnel service starting", 3 => "Tunnel service stopping", _ => "Tunnel service changing state" });
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }
    public static IReadOnlyList<string> InstalledProfileIds()
    {
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        if (services == null) throw new InvalidOperationException("Windows services could not be inspected.");
        var ids = new List<string>();
        foreach (var name in services.GetSubKeyNames().Where(name => name.StartsWith("WireGuardTunnel$s64_", StringComparison.Ordinal)))
        {
            var encoded = name["WireGuardTunnel$s64_".Length..];
            if (encoded.Length != 22) continue;
            try { ids.Add(new Guid(Convert.FromBase64String(encoded.Replace('-', '+').Replace('_', '/') + "==")).ToString("N")); }
            catch (FormatException) { }
        }
        return ids;
    }
    internal sealed class Request
    {
        public string Operation { get; set; } = "";
        public string ProfileId { get; set; } = "";
    }
    public Task DisconnectAsync(VpnProfile profile) => ExecuteAsync(new() { Operation = "disconnect", ProfileId = profile.Id });

    private static async Task ExecuteAsync(Request request)
    {
        VpnProfileStore.ValidateId(request.ProfileId);
        if (!ClientInstalled) throw new InvalidOperationException("The WireGuard client is missing. Reinstall it to manage the tunnel.");
        var executable = Path.Combine(AppContext.BaseDirectory, "AutoWeaver.exe");
        if (!File.Exists(executable)) throw new InvalidOperationException("Run the built AutoWeaver.exe to manage VPN connections.");
        var directory = Path.Combine(RequestRoot, Guid.NewGuid().ToString("N"));
        SecureDirectory(directory, includeCurrentUser: true);
        var path = Path.Combine(directory, "request.json");
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) JsonSerializer.Serialize(stream, request);
            var info = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            info.ArgumentList.Add("--vpn-helper"); info.ArgumentList.Add(path);
            using var process = await Task.Run(() => Process.Start(info)) ?? throw new InvalidOperationException("Windows could not start the VPN helper.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException(HelperError(process.ExitCode));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new InvalidOperationException("VPN operation cancelled at the Windows permission prompt."); }
        finally
        {
            // Only this operation's exact files are removed, never a recursive path or the source download.
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: false);
        }
    }
    public static string HelperError(int code) => code switch
    {
        10 => "Windows administrator permission is required to manage this tunnel.",
        11 => "The VPN request or configuration was rejected. Reimport a NordVPN WireGuard .conf file.",
        12 => "The official WireGuard Windows client is not installed in its standard location.",
        13 => "Another AutoWeaver tunnel or VPN operation is active. Refresh and disconnect it before switching.",
        14 => "WireGuard did not complete the operation. Refresh status and check the WireGuard client logs.",
        15 => "The WireGuard operation is still pending. Refresh status before trying again.",
        _ => "The VPN operation failed. Check the WireGuard installation and Windows permissions, then refresh status."
    };
    internal static void RejectReparsePoints(string path)
    {
        for (var directory = new DirectoryInfo(Path.GetFullPath(path)); directory != null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("VPN storage cannot use a redirected directory.");
    }
    internal static void SecureDirectory(string path, bool includeCurrentUser)
    {
        RejectReparsePoints(path);
        Directory.CreateDirectory(path);
        RejectReparsePoints(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var identities = new List<SecurityIdentifier>
        { new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null) };
        if (includeCurrentUser) identities.Add(WindowsIdentity.GetCurrent().User!);
        foreach (var identity in identities)
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus { public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseServiceHandle(IntPtr handle);
}
