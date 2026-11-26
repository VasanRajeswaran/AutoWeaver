using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>Short-lived elevated entry point. Never constructs a WebView or executes config commands.</summary>
public static class VpnElevatedHelper
{
    public static int Run(string requestPath)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 10;
            var full = Path.GetFullPath(requestPath);
            var directory = Path.GetDirectoryName(full)!;
            // A request must be in this Windows account's exact staging tree.
            if (Path.GetFileName(full) != "request.json" || !string.Equals(Path.GetDirectoryName(directory), Path.GetFullPath(WireGuardTunnelService.RequestRoot), StringComparison.OrdinalIgnoreCase)) return 11;
            VpnProfileStore.ValidateId(Path.GetFileName(directory));
            WireGuardTunnelService.RejectReparsePoints(directory);
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return 11;
            WireGuardTunnelService.Request request;
            using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length > 200000) return 11;
                request = JsonSerializer.Deserialize<WireGuardTunnelService.Request>(stream, new JsonSerializerOptions { MaxDepth = 8 }) ?? throw new InvalidDataException();
            }
            VpnProfileStore.ValidateId(request.ProfileId);
            // v0.5 supports removal of old AutoWeaver-named services only. New tunnels are userspace.
            if (request.Operation != "disconnect") return 11;
            if (!WireGuardTunnelService.ClientInstalled) return 12;
            using var gate = new Mutex(false, @"Global\Saturn64.WireGuard.Operation");
            bool locked;
            try { locked = gate.WaitOne(0); } catch (AbandonedMutexException) { locked = true; }
            if (!locked) return 13;
            try { return Operate(request); }
            finally { gate.ReleaseMutex(); }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException) { return 11; }
        catch { return 20; } // Never put configuration values, keys, or paths into logs or exception dialogs.
    }
    private static int Operate(WireGuardTunnelService.Request request)
    {
        var name = WireGuardTunnelService.TunnelName(request.ProfileId);
        var directory = WireGuardTunnelService.SystemRoot;
        WireGuardTunnelService.SecureDirectory(directory, includeCurrentUser: false);
        var path = Path.Combine(directory, name + ".conf");
        var status = WireGuardTunnelService.GetStatus(request.ProfileId);
        if (status.Installed)
        {
            var result = Client("/uninstalltunnelservice", name);
            if (result != 0) return result;
            var timer = Stopwatch.StartNew();
            while (WireGuardTunnelService.GetStatus(request.ProfileId).Installed && timer.Elapsed < TimeSpan.FromSeconds(15)) Thread.Sleep(200);
            if (WireGuardTunnelService.GetStatus(request.ProfileId).Installed) return 15;
        }
        if (File.Exists(path)) File.Delete(path);
        return 0;
    }
    private static int Client(string operation, string argument)
    {
        var info = new ProcessStartInfo(WireGuardTunnelService.ClientPath) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        info.ArgumentList.Add(operation); info.ArgumentList.Add(argument);
        using var process = Process.Start(info);
        if (process == null) return 14;
        // A timeout is uncertain, not a reason to delete a service's configuration or kill it mid-change.
        if (!process.WaitForExit(60000)) return 15;
        return process.ExitCode == 0 ? 0 : 14;
    }
}
