using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace AutoWeaver.Services;

public static class DisplayDriverInstaller
{
    public const string Release = "25.7.23";
    public const string SourceUrl = "https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/tag/25.7.23";
    internal const string DownloadUrl = "https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/download/25.7.23/VirtualDisplayDriver-x86.Driver.Only.zip";
    internal const string PackageSha256 = "E24210692B442B39AF763536330CE78B423F19342B7A7792C26DE3944E418B3A";
    private const string RegistryPath = @"SOFTWARE\MikeTheTech\VirtualDisplayDriver";
    private const int MaxPackageBytes = 4 * 1024 * 1024;
    public static string InstallRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AutoWeaverDisplayDriver");
    public sealed record Status(bool CanInstall, string Message);

    public static Status Inspect()
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64 || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return new(false, "This package requires 64-bit Windows and the x64 build of AutoWeaver.");
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return new(false, "This setup requires Windows 10 version 2004 or later, including Windows Server 2025 with Desktop Experience.");
        var devices = DisplayDriverNative.FindDevices();
        if (devices.Count > 0)
        {
            var healthy = devices.All(d => d.Started);
            return new(false, healthy
                ? "Virtual Display Driver is already installed and started. No changes are needed. Use Windows display settings to check its monitor."
                : "An existing Virtual Display Driver device needs attention. No duplicate will be installed. Check Device Manager → Display adapters. " + string.Join("; ", devices.Select(d => $"{d.InstanceId}: {(d.Problem == uint.MaxValue ? "not present" : $"problem {d.Problem}")}")));
        }
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "vcruntime140.dll")) || !File.Exists(Path.Combine(Environment.SystemDirectory, "msvcp140.dll")))
            return new(false, "The Microsoft Visual C++ x64 runtime is required. Install it using the Microsoft link below, then refresh this check.");
        return new(true, "Ready to install one virtual display. Windows administrator approval is required.");
    }

    public static string LogPath(string operation)
    {
        if (!Guid.TryParseExact(operation, "N", out _)) throw new ArgumentException("Invalid installation identifier.");
        return Path.Combine(InstallRoot, "logs", operation + ".log");
    }

    public static async Task<int> InstallAsync(string resolution, IProgress<string> progress)
    {
        _ = Resolution(resolution);
        var status = await Task.Run(Inspect);
        if (!status.CanInstall) throw new InvalidOperationException(status.Message);
        var operation = Guid.NewGuid().ToString("N");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The AutoWeaver executable could not be found.");
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Open AutoWeaver.exe to run this installer.");
        var info = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        info.ArgumentList.Add("--install-display-driver"); info.ArgumentList.Add(operation); info.ArgumentList.Add(resolution);
        progress.Report("Waiting for Windows administrator approval…");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows did not start the installer.");
        var path = LogPath(operation);
        string previous = "";
        void ReadLog()
        {
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(input);
                var value = reader.ReadToEnd();
                if (value != previous) { previous = value; progress.Report(value); }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        // Do not kill a driver installation partway through a Windows device operation.
        while (!process.HasExited) { ReadLog(); await Task.Delay(500); }
        await process.WaitForExitAsync(); ReadLog();
        progress.Report(previous + Environment.NewLine + ResultMessage(process.ExitCode) + Environment.NewLine + "Installation log: " + path);
        return process.ExitCode;
    }

    public static string ResultMessage(int code) => code switch
    {
        0 => "Driver installed and started. Check Windows display settings for the virtual monitor, then test after disconnecting RDP.",
        3010 => "Windows requires a restart to finish installation. Restart the server when convenient, then refresh the driver check.",
        10 => "Administrator approval was not granted.",
        11 => "The installation request was invalid.",
        12 => "Another display-driver installation is running. Wait for it to finish.",
        13 => "No driver was installed: the pre-installation check did not pass. See the log above.",
        14 => "Windows installed the driver but it has not reported a healthy started device. Check Device Manager and the log before retrying.",
        _ => "Installation did not complete. See the installation log and C:\\Windows\\INF\\setupapi.dev.log for Windows driver details."
    };

    // Only accepts a GUID and one of three fixed modes; no arbitrary paths, commands, or download URLs.
    public static async Task<int> RunElevatedAsync(string operation, string resolution)
    {
        try { _ = LogPath(operation); _ = Resolution(resolution); }
        catch (ArgumentException) { return 11; }
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 10;
        StreamWriter? writer = null;
        FileStream? lease = null;
        try
        {
            SecureDirectory(InstallRoot);
            // File lock works across RDP sessions, including a second administrator account.
            RejectReparse(Path.Combine(InstallRoot, "install.lock"));
            try { lease = new FileStream(Path.Combine(InstallRoot, "install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { return 12; }
            SecureDirectory(Path.Combine(InstallRoot, "logs"));
            writer = new StreamWriter(new FileStream(LogPath(operation), FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            void Log(string message) => writer.WriteLine($"{DateTimeOffset.Now:HH:mm:ss}  {message}");
            Log($"AutoWeaver custom display setup · VDD {Release} · {resolution} at 60 Hz");
            var status = Inspect(); Log(status.Message);
            if (!status.CanInstall) return 13;
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var existing = registry.OpenSubKey(RegistryPath);
            var configDirectory = Path.Combine(InstallRoot, "settings");
            // Preserve external installs/configurations, even if their device was removed.
            if (existing != null && !string.Equals(existing.GetValue("VDDPATH") as string, configDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("An existing Virtual Display Driver configuration belongs to another setup. It has been preserved. Review it before installing through AutoWeaver.");
            Log("Downloading the pinned official display-only package…");
            var package = ReadVerifiedPackage(await DownloadAsync());
            var packageDirectory = Path.Combine(InstallRoot, "packages", operation);
            SecureDirectory(Path.GetDirectoryName(packageDirectory)!); SecureDirectory(packageDirectory);
            foreach (var entry in package)
            {
                using var file = new FileStream(Path.Combine(packageDirectory, entry.Key), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                file.Write(entry.Value);
            }
            Log("SHA-256 matched. Checking the Windows catalogue signature…");
            VerifyExtractedPackage(packageDirectory);
            Log("Catalogue verified: SignPath Foundation. Windows will also validate the driver during installation.");
            // Check again immediately before configuration/device changes.
            if (DisplayDriverNative.FindDevices().Count != 0) throw new InvalidOperationException("A driver appeared during setup. No duplicate was created.");
            SecureDirectory(configDirectory);
            var config = Path.Combine(configDirectory, "vdd_settings.xml");
            RejectReparse(config);
            File.WriteAllText(config, BuildSettings(resolution), new UTF8Encoding(false));
            using (var key = registry.CreateSubKey(RegistryPath)) key.SetValue("VDDPATH", configDirectory, RegistryValueKind.String);
            Log("Installing one display adapter. Windows may show a driver-publisher prompt; the display may briefly refresh…");
            var reboot = DisplayDriverNative.InstallNewDevice(Path.Combine(packageDirectory, "MttVDD.inf"), Log);
            if (reboot) { Log("Windows requested a restart; no automatic restart was performed."); return 3010; }
            for (var attempt = 0; attempt < 15; attempt++)
            {
                var devices = DisplayDriverNative.FindDevices();
                if (devices.Count > 0 && devices.All(d => d.Started)) { Log("Windows reports the Virtual Display Driver device started successfully."); return 0; }
                await Task.Delay(1000);
            }
            Log("Device registration completed, but started status was not confirmed. Inspect Device Manager; do not install a duplicate.");
            return 14;
        }
        catch (Exception ex)
        {
            writer?.WriteLine($"Installation stopped: {ex.Message} (0x{ex.HResult:X8}). Any staged package/settings remain available for diagnosis.");
            return 20;
        }
        finally { writer?.Dispose(); lease?.Dispose(); }
    }

    private static async Task<byte[]> DownloadAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AutoWeaver-DisplaySetup/1.0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var response = await client.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != "https") throw new InvalidDataException("Driver download must use HTTPS.");
        if (response.Content.Headers.ContentLength > MaxPackageBytes) throw new InvalidDataException("Driver package is unexpectedly large.");
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = await source.ReadAsync(buffer, timeout.Token)) != 0)
        {
            if (output.Length + read > MaxPackageBytes) throw new InvalidDataException("Driver package is unexpectedly large.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    internal static Dictionary<string, byte[]> ReadVerifiedPackage(byte[] bytes)
    {
        if (bytes.Length > MaxPackageBytes || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(PackageSha256, StringComparison.Ordinal))
            throw new InvalidDataException("Driver package checksum did not match the pinned release. Nothing was installed.");
        string[] expected = ["MttVDD.inf", "MttVDD.dll", "mttvdd.cat", "vdd_settings.xml"];
        using var input = new MemoryStream(bytes, false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName == "VirtualDisplayDriver/") continue;
            if (!expected.Contains(entry.Name, StringComparer.Ordinal) || entry.FullName != "VirtualDisplayDriver/" + entry.Name || entry.Length > MaxPackageBytes)
                throw new InvalidDataException("Unexpected file in the driver package.");
            using var stream = entry.Open(); using var output = new MemoryStream(); stream.CopyTo(output);
            result.Add(entry.Name, output.ToArray());
        }
        if (result.Count != expected.Length) throw new InvalidDataException("Incomplete driver package.");
        return result;
    }

    internal static void VerifyExtractedPackage(string directory)
    {
        var catalog = Path.Combine(directory, "mttvdd.cat");
        // The archive hash pins the exact catalogue (and thus its signer); WinVerifyTrust checks trust/revocation.
        DisplayDriverNative.VerifyCatalog(catalog);
    }

    internal static (int Width, int Height) Resolution(string value) => value switch
    {
        "1920x1080" => (1920, 1080), "2560x1440" => (2560, 1440), "1280x720" => (1280, 720),
        _ => throw new ArgumentException("Choose a supported display resolution.")
    };

    internal static string BuildSettings(string resolution)
    {
        var (width, height) = Resolution(resolution);
        return new XDocument(new XElement("vdd_settings",
            new XElement("monitors", new XElement("count", 1)),
            new XElement("gpu", new XElement("friendlyname", "default")),
            new XElement("resolutions", new XElement("resolution", new XElement("width", width), new XElement("height", height), new XElement("refresh_rate", 60))),
            new XElement("options", new XElement("CustomEdid", "false"), new XElement("PreventSpoof", "false"), new XElement("EdidCeaOverride", "false"),
                new XElement("HardwareCursor", "true"), new XElement("SDR10bit", "false"), new XElement("HDRPlus", "false"), new XElement("logging", "false"), new XElement("debuglogging", "false")))).ToString();
    }

    private static void RejectReparse(string path)
    {
        for (string? part = Path.GetFullPath(path); part != null; part = Path.GetDirectoryName(part))
            if ((File.Exists(part) || Directory.Exists(part)) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Driver setup cannot use redirected files or directories.");
    }

    private static void SecureDirectory(string path)
    {
        RejectReparse(path); Directory.CreateDirectory(path); RejectReparse(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.BuiltinUsersSid })
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), sid == WellKnownSidType.BuiltinUsersSid ? FileSystemRights.ReadAndExecute : FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }
}
