using System.Diagnostics;
using System.IO;
using System.Runtime.Intrinsics.X86;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AutoWeaver.Services.LocalAi;

/// <summary>A display adapter: its name, its own (dedicated) memory, its driver version.</summary>
public sealed record GpuInfo(string Name, long DedicatedBytes, string Driver);

/// <summary>A GPU the installed GPU runtime can use, as llama.cpp itself lists it ("Vulkan0: NVIDIA … (8192 MiB, 7300 MiB free)").</summary>
public sealed record RuntimeDevice(string Id, string Name, long TotalBytes, long FreeBytes);

/// <summary>What this PC offers for local inference. Read-only: registry values and system calls; nothing is installed.</summary>
public sealed record HardwareReport(string Cpu, int LogicalProcessors, bool Avx2, bool Avx512, long TotalMemory, long AvailableMemory, IReadOnlyList<GpuInfo> Gpus, bool VulkanLoader)
{
    public string Summary =>
        $"{Cpu} · {LogicalProcessors} logical processors{(Avx512 ? " · AVX-512" : Avx2 ? " · AVX2" : " · no AVX2 (slower)")} · memory {TotalMemory / 1073741824.0:0.0} GB ({AvailableMemory / 1073741824.0:0.0} GB free)" +
        (Gpus.Count == 0 ? " · no dedicated GPU found" : " · " + string.Join(", ", Gpus.Select(g => $"{g.Name}{(g.DedicatedBytes > 0 ? $" ({g.DedicatedBytes / 1073741824.0:0.#} GB)" : "")}"))) +
        (Gpus.Count > 0 ? (VulkanLoader ? " · Vulkan available (from the graphics driver)" : " · Vulkan not available") : "");
}

/// <summary>Whether a model fits this PC, and why.</summary>
public sealed record ModelFit(string Verdict, string Detail, long MemoryNeeded, long GpuMemoryNeeded);

/// <summary>
/// Hardware detection for Local AI and the memory each model needs. Nothing here changes the system: no driver is
/// installed, enabled or updated; GPU acceleration uses only what the installed graphics driver already provides.
/// </summary>
public static class LocalAiHardware
{
    private const string DisplayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    public static HardwareReport Detect()
    {
        var cpu = "Processor";
        try { cpu = (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string)?.Trim() ?? cpu; } catch (Exception) { }
        var gpus = new List<GpuInfo>();
        try
        {
            using var display = Registry.LocalMachine.OpenSubKey(DisplayClass);
            foreach (var name in display?.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"^\d{4}$")) ?? [])
            {
                using var adapter = display!.OpenSubKey(name);
                if (adapter?.GetValue("DriverDesc") is not string description) continue;
                // Software and remote-session adapters cannot run a model.
                if (Regex.IsMatch(description, "Basic Display|Basic Render|Remote Display|Hyper-V|Virtual|Parsec|Meta Virtual|IddCx|Indirect", RegexOptions.IgnoreCase)) continue;
                long memory = adapter.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long q => q, byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0), _ => adapter.GetValue("HardwareInformation.MemorySize") switch
                    {
                        int i => (uint)i, byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0), _ => 0
                    }
                };
                gpus.Add(new GpuInfo(description.Trim(), memory, adapter.GetValue("DriverVersion") as string ?? ""));
            }
        }
        catch (Exception) { }
        var vulkan = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "vulkan-1.dll"));
        return new HardwareReport(cpu, Environment.ProcessorCount, Avx2.IsSupported, Avx512F.IsSupported, LocalAiRuntime.TotalMemory(), LocalAiRuntime.AvailableMemory(),
            gpus.GroupBy(g => g.Name).Select(g => g.First()).ToList(), vulkan);
    }

    /// <summary>Memory to load a model on the processor: the file, about 30 % working memory (context, buffers) and 300 MB for the server.</summary>
    public static long MemoryNeeded(long modelBytes) => (long)(modelBytes * 1.3) + 300L * 1024 * 1024;
    /// <summary>GPU memory to load all its layers: the weights, about 15 % for the context, and 300 MB for the runtime.</summary>
    public static long GpuMemoryNeeded(long modelBytes) => (long)(modelBytes * 1.15) + 300L * 1024 * 1024;

    public static ModelFit Fit(long modelBytes, HardwareReport hardware, RuntimeDevice? gpu = null)
    {
        var need = MemoryNeeded(modelBytes); var gpuNeed = GpuMemoryNeeded(modelBytes);
        if (gpu != null)
        {
            var free = gpu.FreeBytes > 0 ? gpu.FreeBytes : gpu.TotalBytes;
            if (free > 0 && gpuNeed <= free) return new("fits on the GPU", $"needs about {gpuNeed / 1048576} MB of GPU memory; {free / 1048576} MB is free on {gpu.Name}", need, gpuNeed);
            // Not enough GPU memory: llama.cpp would spill to the processor, which is slower but works.
        }
        if (hardware.TotalMemory > 0 && need > hardware.TotalMemory) return new("too large", $"needs about {need / 1048576} MB of memory; this PC has {hardware.TotalMemory / 1048576} MB", need, gpuNeed);
        if (hardware.AvailableMemory > 0 && need > hardware.AvailableMemory) return new("tight", $"needs about {need / 1048576} MB; only {hardware.AvailableMemory / 1048576} MB is free now (close other programs)", need, gpuNeed);
        if (hardware.AvailableMemory > 0 && need > hardware.AvailableMemory * 0.7) return new("tight", $"needs about {need / 1048576} MB of the {hardware.AvailableMemory / 1048576} MB free", need, gpuNeed);
        return new("fits", $"needs about {need / 1048576} MB of memory; {hardware.AvailableMemory / 1048576} MB is free", need, gpuNeed);
    }

    /// <summary>
    /// The devices an installed runtime can use (llama-server --list-devices). An empty list means the runtime runs on the
    /// processor only. Bounded to 30 seconds; the process is ended if it does not finish.
    /// </summary>
    public static async Task<(bool Ran, string Version, List<RuntimeDevice> Devices, string Output)> ProbeRuntimeAsync(string serverExe, CancellationToken ct)
    {
        async Task<(bool, string)> Run(string args)
        {
            var start = new ProcessStartInfo(serverExe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(serverExe)! };
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(ct); var error = process.StandardError.ReadToEndAsync(ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { try { process.Kill(entireProcessTree: true); } catch (Exception) { } return (false, "did not finish within 30 seconds"); }
            return (process.ExitCode == 0, (await output) + "\n" + (await error));
        }
        var (versionOk, versionText) = await Run("--version");
        var version = Regex.Match(versionText, @"version:\s*(\S+)") is { Success: true } v ? v.Groups[1].Value : "";
        var (_, devicesText) = await Run("--list-devices");
        var devices = new List<RuntimeDevice>();
        foreach (Match m in Regex.Matches(devicesText, @"^\s*(?<id>(?:Vulkan|CUDA|SYCL|HIP)\d+):\s*(?<name>.+?)\s*\((?<total>\d+)\s*MiB,\s*(?<free>\d+)\s*MiB free\)", RegexOptions.Multiline))
            devices.Add(new RuntimeDevice(m.Groups["id"].Value, m.Groups["name"].Value.Trim(), long.Parse(m.Groups["total"].Value) * 1048576, long.Parse(m.Groups["free"].Value) * 1048576));
        return (versionOk, version, devices, (versionText + "\n" + devicesText).Trim());
    }
}
