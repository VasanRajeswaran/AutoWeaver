using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services.LocalAi;

/// <summary>
/// Installs the Local AI runtime (llama.cpp's official Windows CPU build: llama-server.exe and its libraries) and models,
/// only when the user chooses them. Everything is downloaded through the same verified VPN path as engine updates (no
/// VPN, nothing is downloaded) and checked before use: the runtime against the SHA-256 digest GitHub publishes for the
/// release asset, a model against the SHA-256 Hugging Face records for the file. An interrupted model download is kept
/// and resumed by the next install (the finished file is always verified as a whole). The optional GPU runtime is
/// llama.cpp's Vulkan build: it uses only what the installed graphics driver provides (no driver is installed or
/// changed), and the processor build stays installed as the fallback. Nothing is installed system-wide and no
/// elevation is used.
/// </summary>
public static class LocalAiInstaller
{
    // The project's "latest" marker release can carry no binaries (seen: "v1.0.0" with only nightly-tag.txt), so the
    // newest releases are listed and the first one that contains a verifiable Windows x64 processor build is used.
    private const string RuntimeReleasesApi = "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=15";
    /// <summary>
    /// The Windows x64 processor build among a release's assets, whatever the project's naming scheme of the day
    /// ("llama-b6500-bin-win-cpu-x64.zip", "…-win-avx2-x64.zip", …): Windows, x64, a zip, and no GPU back-end.
    /// </summary>
    internal static string? PickRuntimeAsset(IEnumerable<string> names, bool gpu = false)
    {
        var windows = names.Where(n => n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            && Regex.IsMatch(n, @"(^|[-_.])win([-_.]|dows)", RegexOptions.IgnoreCase) && Regex.IsMatch(n, @"x64|x86_64|amd64", RegexOptions.IgnoreCase)
            && !Regex.IsMatch(n, @"arm64|aarch64", RegexOptions.IgnoreCase)).ToList();
        // GPU: the Vulkan build only (vendor-neutral, works with the installed graphics driver; CUDA builds need extra runtimes).
        if (gpu) return windows.FirstOrDefault(n => Regex.IsMatch(n, @"vulkan", RegexOptions.IgnoreCase) && !Regex.IsMatch(n, @"cuda|cudart|hip|rocm|sycl|opencl|kompute|openvino|musa|cann", RegexOptions.IgnoreCase));
        var candidates = windows.Where(n => !Regex.IsMatch(n, @"cuda|cudart|vulkan|hip|rocm|sycl|opencl|kompute|metal|openvino|musa|cann", RegexOptions.IgnoreCase)).ToList();
        return candidates.FirstOrDefault(n => Regex.IsMatch(n, @"cpu", RegexOptions.IgnoreCase))
            ?? candidates.FirstOrDefault(n => Regex.IsMatch(n, @"avx2", RegexOptions.IgnoreCase))
            ?? candidates.FirstOrDefault(n => n.StartsWith("llama", StringComparison.OrdinalIgnoreCase) && n.Contains("bin", StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<string> InstallRuntimeAsync(Action<string>? status, CancellationToken ct, bool gpu = false)
    {
        await using var net = await UpdateNetwork.OpenAsync(localOnly: false, ct);
        status?.Invoke("Looking up the current llama.cpp release…");
        using var releases = JsonDocument.Parse(await net.GetStringAsync(RuntimeReleasesApi, ct));
        var tag = ""; JsonElement chosen = default; var seen = new List<string>();
        foreach (var release in releases.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            var assets = release.GetProperty("assets").EnumerateArray().Select(a => a.Clone()).ToList();
            var candidate = release.GetProperty("tag_name").GetString() ?? "";
            seen.Add($"{candidate} ({assets.Count} files)");
            var pick = PickRuntimeAsset(assets.Select(a => a.GetProperty("name").GetString() ?? ""), gpu);
            if (pick == null) continue;
            var asset = assets.First(a => a.GetProperty("name").GetString() == pick);
            if (!(asset.TryGetProperty("digest", out var dg) && (dg.GetString() ?? "").StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))) continue;   // only verifiable builds
            tag = candidate; chosen = asset; break;
        }
        if (tag.Length == 0)
            throw new InvalidOperationException($"None of the recent llama.cpp releases has a verifiable Windows {(gpu ? "GPU (Vulkan)" : "processor")} (x64) build ({string.Join(", ", seen.Take(8))}). Nothing was installed.");
        var name = chosen.GetProperty("name").GetString()!;
        // GitHub publishes each asset's SHA-256; a build without one is not installed.
        var digest = chosen.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
        if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"{name} has no published SHA-256 digest, so it cannot be verified. Nothing was installed.");
        var expected = digest[7..].ToLowerInvariant();
        var url = chosen.GetProperty("browser_download_url").GetString()!;
        if (!url.StartsWith("https://github.com/ggml-org/llama.cpp/releases/download/", StringComparison.Ordinal)) throw new InvalidOperationException("The release asset is not hosted by the llama.cpp project. Nothing was installed.");
        var manifest = LocalAiStore.Load();
        var folder = Path.Combine(LocalAiStore.RuntimesFolder, gpu ? tag + "-vulkan" : tag);
        if ((gpu ? manifest.GpuRuntimeVersion : manifest.RuntimeVersion) == tag && LocalAiStore.ServerExecutable(manifest, gpu) != null) return $"The {(gpu ? "GPU " : "")}runtime {tag} is already installed.";
        Directory.CreateDirectory(LocalAiStore.RuntimesFolder);
        var zip = Path.Combine(LocalAiStore.Root, ".download-" + Guid.NewGuid().ToString("N")[..8] + ".zip");
        var staging = Path.Combine(LocalAiStore.RuntimesFolder, ".staging-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            status?.Invoke($"Downloading {name}…");
            var download = await net.DownloadAsync(url, zip, ct, 400L * 1024 * 1024, (got, total) => status?.Invoke(Progress(name, got, total)));
            var actual = Convert.ToHexString(download.Sha256).ToLowerInvariant();
            if (actual != expected) throw new InvalidOperationException($"{name} does not match its published SHA-256 (expected {expected[..12]}…, got {actual[..12]}…). Nothing was installed.");
            status?.Invoke("Verified. Unpacking…");
            Directory.CreateDirectory(staging);
            using (var archive = ZipFile.OpenRead(zip))
            {
                var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                foreach (var entry in archive.Entries)
                {
                    var target = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The archive contains a path outside its folder. Nothing was installed.");
                    if (entry.FullName.EndsWith('/')) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: false);
                }
            }
            // Some builds place the binaries in a sub-folder: use the folder that holds llama-server.exe.
            var server = Directory.GetFiles(staging, "llama-server.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new InvalidOperationException("The archive has no llama-server.exe. Nothing was installed.");
            var binaries = Path.GetDirectoryName(server)!;
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);   // an incomplete earlier install of this version
            Directory.Move(binaries, folder);
            var files = HashFolder(folder);
            // Compatibility: the runtime must start on this PC (and, for the GPU build, find a GPU) before it is used.
            status?.Invoke("Checking that the runtime works on this PC…");
            var probe = await LocalAiHardware.ProbeRuntimeAsync(Path.Combine(folder, "llama-server.exe"), ct);
            if (!probe.Ran) { try { Directory.Delete(folder, recursive: true); } catch (IOException) { } throw new InvalidOperationException($"The llama.cpp {tag} {(gpu ? "GPU" : "processor")} build does not run on this PC ({Trim(probe.Output)}). It was removed; nothing else changed."); }
            manifest = LocalAiStore.Load();
            if (gpu)
            {
                manifest.GpuRuntimeVersion = tag; manifest.GpuRuntimeFolder = Path.GetFileName(folder); manifest.GpuRuntimeSha256 = actual; manifest.GpuRuntimeAsset = name; manifest.GpuRuntimeInstalledAt = DateTimeOffset.UtcNow;
                manifest.GpuRuntimeFiles = files;
                manifest.GpuDevices = probe.Devices.Select(d => $"{d.Id}: {d.Name} ({d.TotalBytes / 1048576} MiB, {d.FreeBytes / 1048576} MiB free)").ToList();
                LocalAiStore.Save(manifest);
                return probe.Devices.Count == 0
                    ? $"Installed the llama.cpp {tag} GPU (Vulkan) build ({download.Bytes / 1048576.0:0.0} MB, SHA-256 verified), but it found no usable GPU on this PC: the processor stays in use."
                    : $"Installed the llama.cpp {tag} GPU (Vulkan) build ({download.Bytes / 1048576.0:0.0} MB, SHA-256 verified). GPU found: {string.Join("; ", manifest.GpuDevices)}.";
            }
            var previous = manifest.RuntimeFolder;
            manifest.RuntimeVersion = tag; manifest.RuntimeFolder = tag; manifest.RuntimeSha256 = actual; manifest.RuntimeAsset = name; manifest.RuntimeInstalledAt = DateTimeOffset.UtcNow;
            manifest.RuntimeFiles = files; manifest.RuntimeProbe = probe.Version.Length > 0 ? probe.Version : "ran";
            LocalAiStore.Save(manifest);
            return $"Installed llama.cpp {tag} ({download.Bytes / 1048576.0:0.0} MB, SHA-256 verified; runs on this PC){(previous.Length > 0 && previous != tag ? $"; {previous} is kept for rollback" : "")}.";
        }
        finally
        {
            UpdateNetwork.DeleteQuietly(zip);
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (IOException) { }
        }
    }

    public static async Task<string> InstallModelAsync(LocalModelSpec spec, Action<string>? status, CancellationToken ct)
    {
        var manifest = LocalAiStore.Load();
        if (manifest.Models.Any(m => m.Id == spec.Id)) return $"{spec.Name} is already installed.";
        await using var net = await UpdateNetwork.OpenAsync(localOnly: false, ct);
        status?.Invoke("Looking up the model files…");
        using var tree = JsonDocument.Parse(await net.GetStringAsync($"https://huggingface.co/api/models/{spec.Repo}/tree/main", ct));
        (string Sha, long Size) Meta(string file)
        {
            foreach (var e in tree.RootElement.EnumerateArray())
                if (e.GetProperty("path").GetString() == file && e.TryGetProperty("lfs", out var lfs))
                    return (lfs.GetProperty("oid").GetString()!.ToLowerInvariant(), lfs.GetProperty("size").GetInt64());
            throw new InvalidOperationException($"{file} is not published in {spec.Repo}. Nothing was installed.");
        }
        var files = new List<(string File, string Sha, long Size)> { (spec.File, Meta(spec.File).Sha, Meta(spec.File).Size) };
        if (spec.ProjectorFile != null) { var m = Meta(spec.ProjectorFile); files.Add((spec.ProjectorFile, m.Sha, m.Size)); }
        var needed = files.Sum(f => f.Size);
        Directory.CreateDirectory(LocalAiStore.ModelsFolder);
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(LocalAiStore.Root))!).AvailableFreeSpace;
        if (needed + 512L * 1024 * 1024 > free) throw new InvalidOperationException($"Not enough free disk space: {spec.Name} needs {needed / 1048576.0:0} MB plus 512 MB spare; {free / 1048576.0:0} MB is free. Nothing was downloaded.");
        if (LocalAiStore.UsedBytes() + needed > manifest.DiskQuotaBytes) throw new InvalidOperationException($"This would exceed the Local AI storage limit ({manifest.DiskQuotaBytes / 1073741824.0:0} GB). Remove a model or raise the limit. Nothing was downloaded.");
        var folder = Path.Combine(LocalAiStore.ModelsFolder, spec.Id);
        var staging = folder + ".staging-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(staging);
        try
        {
            Directory.CreateDirectory(LocalAiStore.PartialFolder);
            foreach (var (file, sha, size) in files)
            {
                // Kept between attempts under a name tied to the exact file version, so a later install resumes it.
                var partial = Path.Combine(LocalAiStore.PartialFolder, $"{spec.Id}-{sha[..16]}-{file}");
                var resumeFrom = File.Exists(partial) ? new FileInfo(partial).Length : 0;
                if (resumeFrom > 0) status?.Invoke($"Resuming {file} at {resumeFrom / 1048576.0:0} MB…");
                var download = await net.DownloadResumableAsync($"https://huggingface.co/{spec.Repo}/resolve/main/{Uri.EscapeDataString(file)}", partial, size, ct,
                    (got, total) => status?.Invoke(Progress(file, got, total ?? size)), TimeSpan.FromMinutes(60));
                var actual = Convert.ToHexString(download.Sha256).ToLowerInvariant();
                if (actual != sha) { UpdateNetwork.DeleteQuietly(partial); throw new InvalidOperationException($"{file} does not match its published SHA-256 (the damaged download was removed). Nothing was installed."); }
                if (!IsGguf(partial)) { UpdateNetwork.DeleteQuietly(partial); throw new InvalidOperationException($"{file} is not a GGUF model file. Nothing was installed."); }
                File.Move(partial, Path.Combine(staging, file));
            }
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            Directory.Move(staging, folder);
            manifest = LocalAiStore.Load();
            manifest.Models.RemoveAll(m => m.Id == spec.Id);
            manifest.Models.Add(new InstalledModel
            {
                Id = spec.Id, Name = spec.Name, File = Path.Combine(spec.Id, spec.File), Projector = spec.ProjectorFile == null ? null : Path.Combine(spec.Id, spec.ProjectorFile),
                Sha256 = files[0].Sha, ProjectorSha256 = files.Count > 1 ? files[1].Sha : null, Bytes = needed, License = spec.License, Source = $"huggingface.co/{spec.Repo}", InstalledAt = DateTimeOffset.UtcNow,
                Capabilities = new() { ["text"] = "untested", ["json"] = "untested", ["elementChoice"] = "untested", ["vision"] = spec.ProjectorFile == null ? "unsupported" : "untested" }
            });
            LocalAiStore.Save(manifest);
            return $"Installed {spec.Name} ({needed / 1048576.0:0} MB, SHA-256 verified, licence {spec.License}).";
        }
        finally { try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (IOException) { } }
    }

    /// <summary>Adds a GGUF file the user already has (copied into the managed folder; capabilities untested).</summary>
    public static InstalledModel ImportModel(string path, string name) => ImportModelCore(path, name, null, CancellationToken.None);

    /// <summary>
    /// <see cref="ImportModel"/> off the calling thread (0.20.5): a model file of several GB used to be copied and then
    /// hashed on the Local AI window's thread, which froze the window. The copy and the SHA-256 happen in one pass, with
    /// progress about four times a second; cancelling (or a failure) removes the partial copy and changes nothing else.
    /// </summary>
    public static Task<InstalledModel> ImportModelAsync(string path, string name, Action<string>? progress, CancellationToken ct) =>
        Task.Run(() => ImportModelCore(path, name, progress, ct), ct);

    private static InstalledModel ImportModelCore(string path, string name, Action<string>? progress, CancellationToken ct)
    {
        if (!File.Exists(path) || !IsGguf(path)) throw new InvalidDataException("Choose a GGUF model file.");
        var id = "import-" + Guid.NewGuid().ToString("N")[..8];
        var folder = Path.Combine(LocalAiStore.ModelsFolder, id);
        var display = name.Length > 0 ? name : Path.GetFileNameWithoutExtension(path);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, Path.GetFileName(path));
        var partial = target + ".partial";
        try
        {
            string sha; long bytes = 0;
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
            using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var total = source.Length;
                var buffer = new byte[1 << 20];
                var clock = System.Diagnostics.Stopwatch.StartNew();
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    hash.AppendData(buffer, 0, read);
                    bytes += read;
                    if (progress != null && clock.ElapsedMilliseconds >= 250) { clock.Restart(); progress($"Importing {display}: {bytes / 1048576:N0} of {total / 1048576:N0} MB"); }
                }
                output.Flush(flushToDisk: true);
                sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
            ct.ThrowIfCancellationRequested();
            File.Move(partial, target);
            var model = new InstalledModel
            {
                Id = id, Name = display, File = Path.Combine(id, Path.GetFileName(path)), Sha256 = sha,
                Bytes = bytes, License = "check the model's licence", Source = "imported file", InstalledAt = DateTimeOffset.UtcNow,
                Capabilities = new() { ["text"] = "untested", ["json"] = "untested", ["elementChoice"] = "untested", ["vision"] = "unsupported" }
            };
            var manifest = LocalAiStore.Load(); manifest.Models.Add(model); LocalAiStore.Save(manifest);
            return model;
        }
        catch (Exception)
        {
            // Nothing half-imported stays behind: the copy (complete or not) and its folder are removed.
            try { Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Deletes a model's files from AutoWeaver's managed folder (they can be downloaded again).</summary>
    public static void RemoveModel(string id)
    {
        var manifest = LocalAiStore.Load();
        if (manifest.Models.RemoveAll(m => m.Id == id) == 0) return;
        LocalAiStore.Save(manifest);
        var folder = Path.GetFullPath(Path.Combine(LocalAiStore.ModelsFolder, id));
        if (folder.StartsWith(Path.GetFullPath(LocalAiStore.ModelsFolder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    /// <summary>SHA-256 of every file in a folder (relative path → digest).</summary>
    internal static Dictionary<string, string> HashFolder(string folder)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            using var stream = File.OpenRead(file);
            result[Path.GetRelativePath(folder, file)] = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        return result;
    }

    public sealed record IntegrityResult(string Item, bool Ok, string Detail);

    /// <summary>
    /// Re-verifies everything installed against the digests recorded at install time: each runtime file, each model and
    /// projector. Reads only; a damaged item is reported (remove and install it again).
    /// </summary>
    public static async Task<List<IntegrityResult>> VerifyAsync(Action<string>? status, CancellationToken ct)
    {
        var manifest = LocalAiStore.Load();
        var results = new List<IntegrityResult>();
        async Task<string> Hash(string path) { await using var s = File.OpenRead(path); return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant(); }
        foreach (var (label, folder, recorded) in new[] { ("Processor runtime " + manifest.RuntimeVersion, manifest.RuntimeFolder, manifest.RuntimeFiles), ("GPU runtime " + manifest.GpuRuntimeVersion, manifest.GpuRuntimeFolder, manifest.GpuRuntimeFiles) })
        {
            if (folder.Length == 0) continue;
            status?.Invoke("Verifying " + label + "…");
            var root = Path.Combine(LocalAiStore.RuntimesFolder, folder);
            if (recorded.Count == 0) { results.Add(new(label, Directory.Exists(root), "file digests were not recorded (installed by an earlier version): install the runtime again to enable verification")); continue; }
            var bad = new List<string>();
            foreach (var (relative, sha) in recorded)
            {
                var path = Path.Combine(root, relative);
                if (!File.Exists(path)) bad.Add(relative + " missing");
                else if (await Hash(path) != sha) bad.Add(relative + " changed");
            }
            results.Add(new(label, bad.Count == 0, bad.Count == 0 ? $"{recorded.Count} files match" : string.Join(", ", bad.Take(5)) + (bad.Count > 5 ? $" and {bad.Count - 5} more" : "")));
        }
        foreach (var model in manifest.Models)
        {
            status?.Invoke("Verifying " + model.Name + "…");
            var path = Path.Combine(LocalAiStore.ModelsFolder, model.File);
            if (!File.Exists(path)) { results.Add(new(model.Name, false, "the model file is missing")); continue; }
            var ok = await Hash(path) == model.Sha256;
            var detail = ok ? "model file matches its SHA-256" : "the model file does not match its SHA-256 (damaged or changed)";
            if (model.Projector != null)
            {
                var projector = Path.Combine(LocalAiStore.ModelsFolder, model.Projector);
                if (!File.Exists(projector)) { ok = false; detail += "; the vision projector is missing"; }
                else if (model.ProjectorSha256 != null) { var match = await Hash(projector) == model.ProjectorSha256; ok &= match; detail += match ? "; projector matches" : "; the projector does not match"; }
                else detail += "; projector digest not recorded (installed by an earlier version)";
            }
            results.Add(new(model.Name, ok, detail));
        }
        return results;
    }

    private static string Trim(string text) { text = text.Replace('\r', ' ').Replace('\n', ' ').Trim(); return text.Length > 300 ? text[..300] + "…" : text; }

    internal static bool IsGguf(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[4];
        return stream.Read(magic) == 4 && magic.SequenceEqual("GGUF"u8);
    }

    private static string Progress(string name, long got, long? total) =>
        total is > 0 ? $"Downloading {name}: {got / 1048576.0:0} of {total.Value / 1048576.0:0} MB ({got * 100 / total.Value}%)" : $"Downloading {name}: {got / 1048576.0:0} MB";
}
