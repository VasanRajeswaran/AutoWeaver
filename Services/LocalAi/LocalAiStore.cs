using System.IO;
using System.Text.Json;

namespace AutoWeaver.Services.LocalAi;

/// <summary>A model AutoWeaver can offer. Nothing is downloaded without the user choosing it.</summary>
public sealed record LocalModelSpec(string Id, string Name, string Tier, string Repo, string File, string? ProjectorFile, string License, long ApproxBytes,
    int ContextLength, bool ClaimsVision, string Description);

/// <summary>
/// The models offered in Preferences › AI › Local AI. Sizes are approximate (the download shows the real size); capabilities are
/// what the model publisher claims and stay "untested" until AutoWeaver's own tests verify them on this PC.
/// Licences: Qwen2.5 0.5B/1.5B Instruct and SmolVLM are Apache-2.0 (checked from the model cards).
/// </summary>
public static class LocalAiCatalog
{
    public static readonly LocalModelSpec[] Models =
    [
        new("qwen2.5-0.5b-instruct-q4km", "Qwen2.5 0.5B Instruct (small & lightweight)", "Small & lightweight", "Qwen/Qwen2.5-0.5B-Instruct-GGUF", "qwen2.5-0.5b-instruct-q4_k_m.gguf", null,
            "Apache-2.0", 420_000_000, 4096, false, "Text only. Fast on any PC; good for short answers, JSON and choosing among listed page elements. Limited reasoning."),
        new("qwen2.5-1.5b-instruct-q4km", "Qwen2.5 1.5B Instruct (balanced)", "Balanced", "Qwen/Qwen2.5-1.5B-Instruct-GGUF", "qwen2.5-1.5b-instruct-q4_k_m.gguf", null,
            "Apache-2.0", 1_100_000_000, 4096, false, "Text only. Better instructions and JSON; needs about 2 GB of free memory."),
        new("smolvlm-500m-instruct-q8", "SmolVLM 500M Instruct (small vision)", "Small vision", "ggml-org/SmolVLM-500M-Instruct-GGUF", "SmolVLM-500M-Instruct-Q8_0.gguf", "mmproj-SmolVLM-500M-Instruct-Q8_0.gguf",
            "Apache-2.0", 560_000_000, 4096, true, "Reads screenshots (simple descriptions, colours, short text). Small: not reliable for autonomous browsing."),
    ];
}

public sealed class InstalledModel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string File { get; set; } = "";
    public string? Projector { get; set; }
    public string Sha256 { get; set; } = "";
    /// <summary>The vision projector's SHA-256 (models installed before 0.18 did not record it).</summary>
    public string? ProjectorSha256 { get; set; }
    public long Bytes { get; set; }
    public string License { get; set; } = "";
    public string Source { get; set; } = "";
    public DateTimeOffset InstalledAt { get; set; }
    /// <summary>Capability → "verified", "unsupported" or "untested", from AutoWeaver's own tests of this model on this PC.</summary>
    public Dictionary<string, string> Capabilities { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Measurements { get; set; } = new(StringComparer.Ordinal);
}

public sealed class LocalAiManifest
{
    public string RuntimeVersion { get; set; } = "";
    public string RuntimeFolder { get; set; } = "";
    public string RuntimeSha256 { get; set; } = "";
    public string RuntimeAsset { get; set; } = "";
    public DateTimeOffset? RuntimeInstalledAt { get; set; }
    /// <summary>SHA-256 of each installed runtime file (relative path → digest), for re-verification.</summary>
    public Dictionary<string, string> RuntimeFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The runtime's own version report (llama-server --version) when it was last checked on this PC; empty if it did not run.</summary>
    public string RuntimeProbe { get; set; } = "";
    /// <summary>"cpu" (the processor; always available) or "gpu" (the optional GPU runtime, when installed and working).</summary>
    public string Acceleration { get; set; } = "cpu";
    public string GpuRuntimeVersion { get; set; } = "";
    public string GpuRuntimeFolder { get; set; } = "";
    public string GpuRuntimeSha256 { get; set; } = "";
    public string GpuRuntimeAsset { get; set; } = "";
    public DateTimeOffset? GpuRuntimeInstalledAt { get; set; }
    public Dictionary<string, string> GpuRuntimeFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The GPUs the GPU runtime found when it was installed or last checked ("Vulkan0: name (total, free)").</summary>
    public List<string> GpuDevices { get; set; } = new();
    public List<InstalledModel> Models { get; set; } = new();
    /// <summary>Minutes an idle model stays loaded before its memory is released (1–120).</summary>
    public int WarmMinutes { get; set; } = 5;
    /// <summary>CPU threads for inference (0 = half the logical processors).</summary>
    public int Threads { get; set; }
    public long DiskQuotaBytes { get; set; } = 20L * 1024 * 1024 * 1024;
}

/// <summary>
/// One managed folder for the Local AI runtime and models: %LOCALAPPDATA%\AutoWeaver\LocalAI (a test process uses its
/// isolated data folder). Writes are atomic (temporary file, then replace).
/// </summary>
public static class LocalAiStore
{
    public static string Root
    {
        get
        {
            // Checks may share downloads between runs through a folder of their own (never the user's real data).
            if (TestIsolation.Active && Environment.GetEnvironmentVariable("AW_LOCALAI_TEST_STORE") is { Length: > 0 } shared && Path.IsPathFullyQualified(shared)) return shared;
            return Path.Combine(AppPaths.DataRoot, "LocalAI");
        }
    }
    public static string ModelsFolder => Path.Combine(Root, "models");
    public static string RuntimesFolder => Path.Combine(Root, "runtime");
    private static string ManifestPath => Path.Combine(Root, "local-ai.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly object Gate = new();

    public static LocalAiManifest Load()
    {
        lock (Gate)
        {
            try { return File.Exists(ManifestPath) ? JsonSerializer.Deserialize<LocalAiManifest>(File.ReadAllText(ManifestPath)) ?? new() : new(); }
            catch (JsonException) { return new(); }
        }
    }

    public static void Save(LocalAiManifest manifest)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Root);
            manifest.WarmMinutes = Math.Clamp(manifest.WarmMinutes, 1, 120);
            var temporary = ManifestPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, Json));
            File.Move(temporary, ManifestPath, overwrite: true);
        }
    }

    public static string? ServerExecutable(LocalAiManifest manifest, bool gpu = false)
    {
        var folder = gpu ? manifest.GpuRuntimeFolder : manifest.RuntimeFolder;
        if (folder.Length == 0) return null;
        var exe = Path.Combine(RuntimesFolder, folder, "llama-server.exe");
        return File.Exists(exe) ? exe : null;
    }

    /// <summary>Partial downloads kept for resuming (removed when complete or when found damaged).</summary>
    public static string PartialFolder => Path.Combine(ModelsFolder, ".partial");

    public static long UsedBytes() => Directory.Exists(Root) ? new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;
}
