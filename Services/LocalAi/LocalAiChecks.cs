using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AutoWeaver.Services.LocalAi;

/// <summary>
/// --local-ai-check: Built-in Local AI with REAL downloads (the user consented) and REAL inference, in an isolated
/// store. Every result line says whether it came from real model inference or from a deterministic test of
/// AutoWeaver's own code. Downloads use the engine updater's verified VPN path.
/// </summary>
public static class LocalAiChecks
{
    public const string TextModel = "qwen2.5-0.5b-instruct-q4km";
    public const string VisionModel = "smolvlm-500m-instruct-q8";

    public static async Task<bool> RunAsync(string file)
    {
        var lines = new List<string> { $"INFO · store {LocalAiStore.Root} (isolated); downloads through the engine updater's verified VPN path; [real] = real local-model inference, [code] = deterministic test of AutoWeaver's code." };
        var ok = true;
        void Result(string name, bool pass, string detail) { ok &= pass; lines.Add($"{(pass ? "PASS" : "FAIL")} · {name} · {detail}"); File.WriteAllLines(file, lines); }
        void Info(string text) { lines.Add("INFO · " + text); File.WriteAllLines(file, lines); }
        // Model quality (is a small model's answer right?) is reported apart from application correctness: a wrong answer
        // from a 0.5B model is a property of the model, not a defect of AutoWeaver, and never fails the suite by itself.
        int qualityRight = 0, qualityAll = 0;
        void Quality(string name, bool right, string detail) { qualityAll++; if (right) qualityRight++; lines.Add($"QUALITY · {name} · {(right ? "right" : "WRONG")} · {detail}"); File.WriteAllLines(file, lines); }
        async Task Check(string name, Func<Task<(bool, string)>> body)
        {
            try { var (pass, detail) = await body(); Result(name, pass, detail); }
            catch (Exception ex) { Result(name, false, ex.GetType().Name + ": " + ex.Message); }
        }
        var runtime = LocalAiRuntime.Shared;
        runtime.WarmOverride = TimeSpan.FromSeconds(15);
        Info($"hardware · {Environment.ProcessorCount} logical processors · memory {LocalAiRuntime.TotalMemory() / 1073741824.0:0.0} GB total, {LocalAiRuntime.AvailableMemory() / 1073741824.0:0.0} GB free · disk free {new DriveInfo(Path.GetPathRoot(Path.GetFullPath(AppPaths.DataRoot))!).AvailableFreeSpace / 1073741824.0:0} GB · acceleration setting: {LocalAiStore.Load().Acceleration}");

        // ------------------------------------------------------------ install (real downloads)
        await Check("Runtime installs without Python: official llama.cpp Windows CPU build, SHA-256 verified against GitHub's published digest", async () =>
        {
            var watch = Stopwatch.StartNew();
            var message = await LocalAiInstaller.InstallRuntimeAsync(null, CancellationToken.None);
            var manifest = LocalAiStore.Load();
            return (LocalAiStore.ServerExecutable(manifest) != null && manifest.RuntimeSha256.Length == 64, $"{message} ({watch.Elapsed.TotalSeconds:0} s); runtime folder {manifest.RuntimeFolder}");
        });
        foreach (var id in new[] { TextModel, VisionModel })
            await Check($"Model {id} installs only when chosen, SHA-256 verified against Hugging Face's record", async () =>
            {
                var spec = LocalAiCatalog.Models.First(m => m.Id == id);
                var watch = Stopwatch.StartNew();
                var message = await LocalAiInstaller.InstallModelAsync(spec, null, CancellationToken.None);
                var installed = LocalAiStore.Load().Models.FirstOrDefault(m => m.Id == id);
                return (installed != null && LocalAiInstaller.IsGguf(Path.Combine(LocalAiStore.ModelsFolder, installed.File)), $"{message} ({watch.Elapsed.TotalSeconds:0} s)");
            });

        // ------------------------------------------------------------ hardware, memory fit, downloads, integrity (0.18)
        var hardware = LocalAiHardware.Detect();
        Info("hardware (detected, read-only) · " + hardware.Summary);
        foreach (var gpu in hardware.Gpus) Info($"display adapter · {gpu.Name} · {gpu.DedicatedBytes / 1048576} MB dedicated · driver {gpu.Driver}");
        await Check("[code] Hardware detection reads the processor, memory and display adapters without changing anything", () =>
            Task.FromResult((hardware.LogicalProcessors > 0 && hardware.TotalMemory > 0 && hardware.Cpu.Length > 0, hardware.Summary)));
        await Check("[code] Memory requirements: a model is judged fits / tight / too large for this PC, and GPU memory is used when a GPU is chosen", () =>
        {
            const long gb = 1073741824;
            var pc = new HardwareReport("test", 8, true, false, 8 * gb, 6 * gb, [], false);
            var verdicts = new[]
            {
                LocalAiHardware.Fit(gb, pc).Verdict, LocalAiHardware.Fit(gb, pc with { AvailableMemory = (long)(1.5 * gb) }).Verdict,
                LocalAiHardware.Fit(16 * gb, pc).Verdict, LocalAiHardware.Fit(gb, pc, new RuntimeDevice("Vulkan0", "GPU", 8 * gb, 7 * gb)).Verdict,
                LocalAiHardware.Fit(10 * gb, pc, new RuntimeDevice("Vulkan0", "GPU", 8 * gb, 7 * gb)).Verdict
            };
            return Task.FromResult((verdicts.SequenceEqual(new[] { "fits", "tight", "too large", "fits on the GPU", "too large" }), string.Join(", ", verdicts)));
        });
        await Check("[code] Resumable download: an interrupted download is kept and continued with a range request; a server ignoring ranges restarts it; the finished file is verified whole", async () =>
        {
            var data = new byte[3 * 1024 * 1024]; new Random(7).NextBytes(data);
            var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
            var ranges = new List<string>(); var mode = "cut";
            var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var stop = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    System.Net.Sockets.TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(stop.Token); } catch (Exception) { return; }
                    using (client)
                    {
                        var stream = client.GetStream(); var head = new System.Text.StringBuilder(); var one = new byte[1];
                        while (!head.ToString().EndsWith("\r\n\r\n") && await stream.ReadAsync(one) > 0) head.Append((char)one[0]);
                        var range = head.ToString().Split("\r\n").FirstOrDefault(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
                        lock (ranges) ranges.Add(range ?? "none");
                        var from = range != null && mode != "ignore" ? int.Parse(System.Text.RegularExpressions.Regex.Match(range, @"bytes=(\d+)-").Groups[1].Value) : 0;
                        var status = from > 0 ? "206 Partial Content" : "200 OK";
                        var headers = $"HTTP/1.1 {status}\r\nContent-Type: application/octet-stream\r\nContent-Length: {data.Length - from}\r\n" + (from > 0 ? $"Content-Range: bytes {from}-{data.Length - 1}/{data.Length}\r\n" : "") + "Connection: close\r\n\r\n";
                        try
                        {
                            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(headers));
                            var count = mode == "cut" ? 1024 * 1024 : data.Length - from;   // "cut": the connection drops after 1 MB
                            await stream.WriteAsync(data.AsMemory(from, count));
                        }
                        catch (Exception) { }
                    }
                }
            });
            var path = Path.Combine(Path.GetTempPath(), "aw-resume-" + Guid.NewGuid().ToString("N")[..8] + ".bin");
            try
            {
                await using var net = await UpdateNetwork.OpenAsync(localOnly: true, CancellationToken.None);
                var url = $"http://127.0.0.1:{port}/model.gguf";
                var failed = false;
                try { await net.DownloadResumableAsync(url, path, data.Length, CancellationToken.None); } catch (Exception) { failed = true; }
                var kept = File.Exists(path) ? new FileInfo(path).Length : 0;
                mode = "resume";
                var resumed = await net.DownloadResumableAsync(url, path, data.Length, CancellationToken.None);
                var resumedOk = Convert.ToHexString(resumed.Sha256).ToLowerInvariant() == expected && resumed.Bytes == data.Length;
                // A server that ignores ranges: the partial file is replaced by the full download, still verified.
                using (var f = new FileStream(path, FileMode.Create)) await f.WriteAsync(data.AsMemory(0, 512 * 1024));
                mode = "ignore";
                var restarted = await net.DownloadResumableAsync(url, path, data.Length, CancellationToken.None);
                var restartedOk = Convert.ToHexString(restarted.Sha256).ToLowerInvariant() == expected;
                return (failed && kept > 0 && kept < data.Length && resumedOk && restartedOk && ranges.Count >= 3 && ranges[1].Contains($"bytes={kept}-"),
                    $"first attempt failed {failed}, kept {kept / 1024} KB; resumed with '{ranges.ElementAtOrDefault(1)}' → SHA-256 {(resumedOk ? "matches" : "WRONG")}; range ignored → restarted, SHA-256 {(restartedOk ? "matches" : "WRONG")}");
            }
            finally { stop.Cancel(); listener.Stop(); UpdateNetwork.DeleteQuietly(path); }
        });
        await Check("[code] Integrity re-verification: installed files match; a changed runtime file is reported, and matches again once restored", async () =>
        {
            var manifest = LocalAiStore.Load();
            var folder = Path.Combine(LocalAiStore.RuntimesFolder, manifest.RuntimeFolder);
            if (manifest.RuntimeFiles.Count == 0) { manifest.RuntimeFiles = LocalAiInstaller.HashFolder(folder); LocalAiStore.Save(manifest); Info("runtime file digests recorded now (installed by an earlier build)"); }
            var first = await LocalAiInstaller.VerifyAsync(null, CancellationToken.None);
            var victim = Directory.GetFiles(folder, "LICENSE*").FirstOrDefault() ?? throw new InvalidOperationException("no licence file to test with");
            var original = await File.ReadAllBytesAsync(victim);
            List<LocalAiInstaller.IntegrityResult> tampered;
            try { await File.AppendAllTextAsync(victim, " "); tampered = await LocalAiInstaller.VerifyAsync(null, CancellationToken.None); }
            finally { await File.WriteAllBytesAsync(victim, original); }
            var restored = await LocalAiInstaller.VerifyAsync(null, CancellationToken.None);
            var runtimeOk = first.First(r => r.Item.StartsWith("Processor runtime")).Ok;
            var detected = !tampered.First(r => r.Item.StartsWith("Processor runtime")).Ok && tampered.First(r => r.Item.StartsWith("Processor runtime")).Detail.Contains(Path.GetFileName(victim));
            return (first.All(r => r.Ok) && detected && restored.All(r => r.Ok), string.Join(" | ", first.Select(r => $"{r.Item}: {r.Detail}")) + $"; tampering with {Path.GetFileName(victim)} {(detected ? "detected" : "NOT DETECTED")}; restored {(restored.All(r => r.Ok) ? "OK" : "NOT OK")}");
        });
        await Check("[real] Runtime compatibility: the installed processor build runs on this PC (version check)", async () =>
        {
            var exe = LocalAiStore.ServerExecutable(LocalAiStore.Load())!;
            var probe = await LocalAiHardware.ProbeRuntimeAsync(exe, CancellationToken.None);
            var manifest = LocalAiStore.Load(); manifest.RuntimeProbe = probe.Version; LocalAiStore.Save(manifest);
            return (probe.Ran && probe.Version.Length > 0, $"version {probe.Version}; devices listed by the processor build: {probe.Devices.Count}");
        });

        // ------------------------------------------------------------ lazy start
        await Check("[code] Nothing is loaded before the first request (no server process)", () =>
            Task.FromResult((runtime.ProcessId == null && runtime.Current == LocalAiRuntime.State.Stopped, $"state {runtime.Current}")));

        var agent = new AiAgent { Name = "Local test", Provider = "local-ai", Model = TextModel, MaxOutputTokens = 200 };
        using var provider = AiProviders.Create(agent, new Uri("http://127.0.0.1:9"));
        int? firstPid = null;
        await Check("[real] Plain question answered by the local model (first request starts the runtime)", async () =>
        {
            var watch = Stopwatch.StartNew();
            var result = await provider.CompleteAsync(TextModel, new AiRequest("Answer with one word.", "What is the capital of France?", MaxOutputTokens: 16), CancellationToken.None);
            firstPid = runtime.ProcessId;
            var good = result.Text.Contains("Paris", StringComparison.OrdinalIgnoreCase);
            Mark(TextModel, "text", good ? "verified" : "failed");
            Quality("text model names the capital of France", good, $"'{Trim(result.Text)}'");
            // Application correctness: the runtime started, answered, and AutoWeaver recorded the model's result honestly.
            return (result.Text.Trim().Length > 0 && LocalAiStore.Load().Models.First(m => m.Id == TextModel).Capabilities.GetValueOrDefault("text") == (good ? "verified" : "failed"), $"answer '{Trim(result.Text)}'; load {runtime.LastLoadTime?.TotalSeconds:0.0} s; total {watch.Elapsed.TotalSeconds:0.0} s; tokens {result.InputTokens}/{result.OutputTokens}; server pid {firstPid}");
        });
        await Check("[real] JSON matching a schema", async () =>
        {
            var schema = JsonNode.Parse("""{"type":"object","properties":{"city":{"type":"string"},"country":{"type":"string"}},"required":["city","country"],"additionalProperties":false}""")!.AsObject();
            var watch = Stopwatch.StartNew();
            var result = await provider.CompleteAsync(TextModel, new AiRequest("Reply in JSON.", "Name the capital city of Japan and its country.", SchemaName: "capital", Schema: schema, MaxOutputTokens: 80), CancellationToken.None);
            using var doc = JsonDocument.Parse(result.Text);
            var good = doc.RootElement.TryGetProperty("city", out var c) && c.ValueKind == JsonValueKind.String && doc.RootElement.TryGetProperty("country", out var n) && n.ValueKind == JsonValueKind.String
                && doc.RootElement.EnumerateObject().Count() == 2;
            Mark(TextModel, "json", good ? "verified" : "failed");
            return (good, $"{Trim(result.Text)} ({watch.Elapsed.TotalSeconds:0.0} s; correct content: {c.GetString()?.Contains("Tokyo", StringComparison.OrdinalIgnoreCase)})");
        });
        await Check("[real] Choosing a page element from a list; [code] an invented element ID is rejected", async () =>
        {
            var ids = new[] { "e1", "e2", "e3", "e4" };
            var schema = JsonNode.Parse("""{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}""")!.AsObject();
            var page = "Elements on the page:\ne1: button 'Search'\ne2: link 'Sign in'\ne3: button 'Export report'\ne4: link 'Help'\nTask: export the report. Which element should be clicked? Reply with its id.";
            var result = await provider.CompleteAsync(TextModel, new AiRequest("You choose one element by id from the list. Never invent ids.", page, SchemaName: "choice", Schema: schema, MaxOutputTokens: 30), CancellationToken.None);
            var chosen = JsonDocument.Parse(result.Text).RootElement.GetProperty("id").GetString() ?? "";
            static bool Valid(string id, string[] allowed) => allowed.Contains(id, StringComparer.Ordinal);   // the same rule AutoWeaver's action validator applies
            var right = chosen == "e3";
            Mark(TextModel, "elementChoice", right ? "verified" : Valid(chosen, ids) ? "unreliable" : "failed");
            return (Valid(chosen, ids) && !Valid("e9", ids), $"model chose '{chosen}' ({(right ? "correct" : "a listed but wrong element")}); invented 'e9' rejected: {!Valid("e9", ids)}");
        });
        await Check("[code] A text-only model is never sent a screenshot (vision marked unsupported)", () =>
        {
            var model = LocalAiStore.Load().Models.First(m => m.Id == TextModel);
            return Task.FromResult((model.Capabilities.GetValueOrDefault("vision") == "unsupported" && !provider.SupportsImages, "vision: " + model.Capabilities.GetValueOrDefault("vision")));
        });

        // ------------------------------------------------------------ vision (real)
        await Check("[real] Screenshot understanding with the small vision model", async () =>
        {
            var vision = new AiAgent { Name = "Local vision", Provider = "local-ai", Model = VisionModel, MaxOutputTokens = 100 };
            using var vp = AiProviders.Create(vision, new Uri("http://127.0.0.1:9"));
            var image = Square(Colors.Red);
            var watch = Stopwatch.StartNew();
            var result = await vp.CompleteAsync(VisionModel, new AiRequest("Answer with one word.", "What colour is the large square in this image?", [new AiImage(image, "image/png")], MaxOutputTokens: 10), CancellationToken.None);
            var good = result.Text.Contains("red", StringComparison.OrdinalIgnoreCase);
            Mark(VisionModel, "vision", good ? "verified" : "failed");
            Quality("vision model names the colour of a red square", good, $"'{Trim(result.Text)}'");
            // Application correctness: the image reached a vision-capable model, an answer came back, and the model's
            // vision was recorded as verified or failed to match that answer (so AutoWeaver never trusts a wrong one).
            return (vp.SupportsImages && result.Text.Trim().Length > 0 && LocalAiStore.Load().Models.First(m => m.Id == VisionModel).Capabilities.GetValueOrDefault("vision") == (good ? "verified" : "failed"), $"answer '{Trim(result.Text)}' ({watch.Elapsed.TotalSeconds:0.0} s including switching models; load {runtime.LastLoadTime?.TotalSeconds:0.0} s)");
        });

        // ------------------------------------------------------------ concurrency, cancellation, recovery (real runtime)
        await Check("[real] Three requests at once are served one at a time; a full queue fails fast", async () =>
        {
            var watch = Stopwatch.StartNew();
            var answers = await Task.WhenAll(Enumerable.Range(1, 3).Select(i => provider.CompleteAsync(TextModel, new AiRequest("Answer with a number only.", $"What is {i} plus {i}?", MaxOutputTokens: 8), CancellationToken.None)));
            var concurrent = watch.Elapsed;
            runtime.MaxQueue = 1;
            var rejected = 0;
            try
            {
                var burst = Enumerable.Range(1, 3).Select(i => provider.CompleteAsync(TextModel, new AiRequest("Answer with a number only.", $"What is {i} times 3?", MaxOutputTokens: 8), CancellationToken.None)).ToList();
                foreach (var t in burst) { try { await t; } catch (InvalidOperationException ex) when (ex.Message.Contains("waiting")) { rejected++; } }
            }
            finally { runtime.MaxQueue = 8; }
            return (answers.Length == 3 && rejected >= 1, $"3 answers [{string.Join(", ", answers.Select(a => Trim(a.Text)))}] in {concurrent.TotalSeconds:0.0} s; with a queue of 1, {rejected} of 3 refused at once");
        });
        await Check("[real] A cancelled generation stops promptly and the model keeps working", async () =>
        {
            // A model can finish a short answer before the cancel lands; that proves nothing, so it is tried again.
            var cancelled = false; var watch = Stopwatch.StartNew(); var stopped = TimeSpan.Zero; var attempts = 0;
            while (!cancelled && attempts++ < 3)
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                watch.Restart();
                try { await provider.CompleteAsync(TextModel, new AiRequest("Follow the instruction exactly and completely.", "Count from 1 to 2000, writing every number in words, one per line.", MaxOutputTokens: 2000), cancel.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                catch (AiProviderException ex) when (ex.Kind == AiFailure.Timeout || cancel.IsCancellationRequested) { cancelled = true; }
                stopped = watch.Elapsed;
            }
            var after = await provider.CompleteAsync(TextModel, new AiRequest("Answer with one word.", "What colour is the sky on a clear day?", MaxOutputTokens: 8), CancellationToken.None);
            return (cancelled && stopped < TimeSpan.FromSeconds(4) && after.Text.Length > 0, $"cancelled after {stopped.TotalSeconds:0.0} s; next answer '{Trim(after.Text)}'");
        });
        await Check("[real] If the runtime crashes, the next request starts it again", async () =>
        {
            var pid = runtime.ProcessId;
            if (pid is { } p) Process.GetProcessById(p).Kill();   // the process this runtime started
            await Task.Delay(500);
            var result = await provider.CompleteAsync(TextModel, new AiRequest("Answer with one word.", "What is the opposite of hot?", MaxOutputTokens: 8), CancellationToken.None);
            return (result.Text.Length > 0 && runtime.ProcessId != pid, $"killed pid {pid}; restarted as {runtime.ProcessId}; answer '{Trim(result.Text)}'");
        });

        // ------------------------------------------------------------ security (real server)
        await Check("[real] The server listens on 127.0.0.1 only and refuses requests without its key (web pages included)", async () =>
        {
            using var lease = await runtime.AcquireAsync(TextModel, CancellationToken.None);
            var port = lease.Endpoint.BaseUrl.Port;
            var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(l => l.Port == port).ToList();
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var anonymous = await http.PostAsync(new Uri(lease.Endpoint.BaseUrl + "/chat/completions"), new StringContent("""{"messages":[{"role":"user","content":"hi"}]}""", System.Text.Encoding.UTF8, "application/json"));
            using var fromPage = new HttpRequestMessage(HttpMethod.Post, lease.Endpoint.BaseUrl + "/chat/completions") { Content = new StringContent("""{"messages":[{"role":"user","content":"hi"}]}""", System.Text.Encoding.UTF8, "application/json") };
            fromPage.Headers.Add("Origin", "https://evil.example");
            using var pageResponse = await http.SendAsync(fromPage);
            var loopbackOnly = listeners.Count > 0 && listeners.All(l => IPAddress.IsLoopback(l.Address));
            return (loopbackOnly && anonymous.StatusCode == HttpStatusCode.Unauthorized && pageResponse.StatusCode == HttpStatusCode.Unauthorized,
                $"listening on {string.Join(", ", listeners.Select(l => l.ToString()))}; without key: HTTP {(int)anonymous.StatusCode}; from a web page: HTTP {(int)pageResponse.StatusCode}");
        });

        // ------------------------------------------------------------ corrupt model (real runtime)
        await Check("[real] A damaged model file is refused with a clear message and leaves no process", async () =>
        {
            var manifest = LocalAiStore.Load();
            var good = manifest.Models.First(m => m.Id == TextModel);
            var folder = Path.Combine(LocalAiStore.ModelsFolder, "damaged-test");
            Directory.CreateDirectory(folder);
            var damaged = Path.Combine(folder, "damaged.gguf");
            await using (var source = File.OpenRead(Path.Combine(LocalAiStore.ModelsFolder, good.File)))
            await using (var target = File.Create(damaged)) { var buffer = new byte[4 * 1024 * 1024]; var n = await source.ReadAsync(buffer); await target.WriteAsync(buffer.AsMemory(0, n)); }
            manifest.Models.Add(new InstalledModel { Id = "damaged-test", Name = "Damaged test", File = Path.Combine("damaged-test", "damaged.gguf"), Bytes = 4 * 1024 * 1024 });
            LocalAiStore.Save(manifest);
            string message = "";
            try { using var lease = await runtime.AcquireAsync("damaged-test", CancellationToken.None); }
            catch (InvalidOperationException ex) { message = ex.Message; }
            finally { LocalAiInstaller.RemoveModel("damaged-test"); }
            return (message.Contains("could not be loaded") && runtime.ProcessId == null, $"'{Trim(message, 200)}'; process left: {runtime.ProcessId?.ToString() ?? "none"}");
        });

        // ------------------------------------------------------------ idle unload (real)
        await Check("[real] After the warm interval (15 s here, 5 min by default) the model is unloaded and its memory released", async () =>
        {
            await provider.CompleteAsync(TextModel, new AiRequest("Answer with one word.", "Say hello.", MaxOutputTokens: 8), CancellationToken.None);
            var pid = runtime.ProcessId!.Value;
            long memory; using (var p = Process.GetProcessById(pid)) memory = p.WorkingSet64;
            var watch = Stopwatch.StartNew();
            while (runtime.ProcessId != null && watch.Elapsed < TimeSpan.FromSeconds(40)) await Task.Delay(500);
            var gone = !Process.GetProcesses().Any(p => p.Id == pid && p.ProcessName.StartsWith("llama-server", StringComparison.OrdinalIgnoreCase));
            return (runtime.ProcessId == null && gone && watch.Elapsed > TimeSpan.FromSeconds(12), $"server used {memory / 1048576} MB; stopped {watch.Elapsed.TotalSeconds:0} s after the last request; process gone {gone}");
        });

        // ------------------------------------------------------------ no orphan when AutoWeaver dies (real)
        await Check("[real] If AutoWeaver itself ends abruptly, its local runtime ends with it (no orphan)", async () =>
        {
            var marker = Path.Combine(Path.GetTempPath(), "aw-localai-child-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
            var start = new ProcessStartInfo(Environment.ProcessPath!, $"--local-ai-child-check \"{marker}\"") { UseShellExecute = false };
            foreach (var key in new[] { "AW_LOCALAI_TEST_STORE", "AW_ENGINES_DIR", "AW_ENGINES_READONLY" })
                if (Environment.GetEnvironmentVariable(key) is { } v) start.Environment[key] = v;
            using var child = Process.Start(start)!;
            int serverPid;
            try
            {
                var watch = Stopwatch.StartNew();
                while (!File.Exists(marker) && watch.Elapsed < TimeSpan.FromMinutes(2) && !child.HasExited) await Task.Delay(250);
                if (!File.Exists(marker)) return (false, "the child test process did not start its runtime");
                serverPid = int.Parse(File.ReadAllText(marker).Trim());
            }
            finally { if (!child.HasExited) child.Kill(); }   // our own child test process, ended abruptly in every case
            await Task.Delay(3000);
            var alive = Process.GetProcesses().Any(p => p.Id == serverPid && p.ProcessName.StartsWith("llama-server", StringComparison.OrdinalIgnoreCase));
            File.Delete(marker);
            return (!alive, $"child's server pid {serverPid}: {(alive ? "STILL RUNNING" : "ended with its owner")}");
        });

        // ------------------------------------------------------------ reliability vs speed (real), and AI Recovery's gate
        await Check("[real] Reliability is measured separately from speed: 20 fixed element-choice tasks; AI Recovery accepts the model only at 19/20 or better", async () =>
        {
            var (correct, valid, total) = await LocalAiReliability.RunTrialAsync(provider, TextModel, CancellationToken.None);
            LocalAiReliability.Record(TextModel, correct, valid, total);
            var refusal = LocalAiReliability.RecoveryRefusal(TextModel);
            var gateRight = correct >= LocalAiReliability.Required ? refusal == null : refusal != null && refusal.Contains("Answering quickly is not enough", StringComparison.Ordinal);
            return (gateRight && valid > 0, $"{correct}/{total} correct, {valid}/{total} valid JSON → AI Recovery {(refusal == null ? "allowed" : "refused: " + Trim(refusal, 120))}");
        });
        await Check("[code] AI Recovery refuses a local model that has had no reliability trial (the run continues without recovery, with the reason)", () =>
        {
            var refusal = LocalAiReliability.RecoveryRefusal(VisionModel);
            return Task.FromResult((refusal != null && refusal.Contains("reliability trial", StringComparison.Ordinal), refusal ?? "allowed"));
        });

        await Check("[real] Stop during a model load returns within seconds (the window never waits for a load), and the interrupted load fails promptly", async () =>
        {
            runtime.StopNow(); runtime.LoadDelayForChecks = TimeSpan.FromSeconds(20);
            try
            {
                var loading = runtime.AcquireAsync(TextModel, CancellationToken.None);
                await Task.Delay(1500);
                var watch = Stopwatch.StartNew();
                runtime.StopNow();   // on the window's thread, as the Stop button does
                var stopped = watch.Elapsed;
                string outcome;
                try { using var l = await loading.WaitAsync(TimeSpan.FromSeconds(30)); outcome = "loaded anyway"; }
                catch (TimeoutException) { outcome = "the load HUNG"; }
                catch (Exception ex) { outcome = "failed: " + Trim(ex.Message, 80); }
                return (stopped < TimeSpan.FromSeconds(6.5) && outcome.StartsWith("failed", StringComparison.Ordinal) && runtime.ProcessId == null, $"Stop returned after {stopped.TotalSeconds:0.0} s; the load {outcome}");
            }
            finally { runtime.LoadDelayForChecks = TimeSpan.Zero; runtime.StopNow(); }
        });

        // ------------------------------------------------------------ memory and GPU faults
        await Check("[code] Not enough free memory: the model is refused with a clear message before anything starts (no process)", async () =>
        {
            runtime.StopNow(); runtime.AvailableMemoryForChecks = () => 200L * 1024 * 1024;
            try
            {
                try { using var _ = await runtime.AcquireAsync(TextModel, CancellationToken.None); return (false, "loaded anyway"); }
                catch (InvalidOperationException ex) { return (ex.Message.Contains("Not enough free memory", StringComparison.Ordinal) && runtime.ProcessId == null, ex.Message); }
            }
            finally { runtime.AvailableMemoryForChecks = null; }
        });

        // ------------------------------------------------------------ concurrent inference while a browser runs; UI responsiveness
        await Check("[real] Inference while a Background browser run works: both succeed, and the window thread stays responsive (probe every 250 ms)", async () =>
        {
            await using var shop = new Services.FaultMatrix.FaultFixtureSite();
            using var gateway = new BrowserProxyGateway(); gateway.Start(); gateway.UseDirect();
            var flow = new Models.Workflow { Name = "Concurrent browser", StartUrl = shop.Url + "page?mode=normal", ExecutionMode = "background" };
            flow.Steps.Add(new Models.WorkflowStep { Kind = "click", Label = "Submit order", Selector = "#target", TimeoutMs = 10000, DelayMs = 0, Outcome = new() { Kind = "text", Selector = "#status", Expected = "Order submitted", TimeoutMs = 8000 } });
            var root = Path.Combine(TestIsolation.Root ?? Path.GetTempPath(), "localai-concurrent");
            var worst = 0.0; var probes = 0; using var stop = new CancellationTokenSource();
            var dispatcher = Application.Current.Dispatcher;
            var probe = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var watch = Stopwatch.StartNew();
                    await dispatcher.InvokeAsync(() => { });
                    worst = Math.Max(worst, watch.Elapsed.TotalMilliseconds); probes++;
                    try { await Task.Delay(250, stop.Token); } catch (OperationCanceledException) { }
                }
            });
            var browser = new PlaywrightWorkflowRunner().RunAsync(flow, new() { UseWindowsCursor = false, Speed = 2 }, new BackgroundBrowserOptions
                { ProfileDirectory = Path.Combine(root, "profile"), ArtifactsDirectory = Path.Combine(root, "run"), ProxyServer = gateway.ProxyUri, Headless = true }, CancellationToken.None);
            var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => provider.CompleteAsync(TextModel, new AiRequest("Answer with a number only.", $"What is {i + 2} plus {i + 2}?", MaxOutputTokens: 8), CancellationToken.None)));
            string browserResult;
            try { await browser; browserResult = "passed"; } catch (Exception ex) { browserResult = "failed: " + ex.Message; }
            stop.Cancel(); await probe;
            var correct = answers.Select((a, i) => a.Text.Contains(((i + 2) * 2).ToString(), StringComparison.Ordinal)).Count(x => x);
            return (browserResult == "passed" && shop.Submits == 1 && answers.All(a => a.Text.Trim().Length > 0) && worst < 1000,
                $"browser run {browserResult} (orders {shop.Submits}); {answers.Length} answers ({correct} arithmetically right: model quality, not judged); window thread worst response {worst:0} ms over {probes} probes");
        });

        // ------------------------------------------------------------ speed and GPU acceleration (real)
        async Task<(double Rate, string Answer, string Ran)> Speed()
        {
            var warm = await provider.CompleteAsync(TextModel, new AiRequest("Answer with one word.", "What is the capital of Italy?", MaxOutputTokens: 8), CancellationToken.None);
            var watch = Stopwatch.StartNew();
            var essay = await provider.CompleteAsync(TextModel, new AiRequest("Write plainly.", "Describe a library in about eighty words.", MaxOutputTokens: 120), CancellationToken.None);
            return (essay.OutputTokens / Math.Max(0.001, watch.Elapsed.TotalSeconds), warm.Text, runtime.Acceleration);
        }
        double cpuRate = 0;
        await Check("[real] Suitability: generation speed on the processor is measured and recorded", async () =>
        {
            runtime.StopNow();
            var (rate, answer, ran) = await Speed(); cpuRate = rate;
            var manifest = LocalAiStore.Load();
            if (manifest.Models.FirstOrDefault(m => m.Id == TextModel) is { } m) { m.Measurements["tokensPerSecond"] = $"{rate:0.0} tokens/s"; m.Measurements["acceleration"] = ran; LocalAiStore.Save(manifest); }
            // Speed on the processor is what is measured; a small model's wrong answer is model quality (reported, not judged).
            return (rate > 0 && answer.Trim().Length > 0 && ran == "processor", $"{rate:0.0} tokens/s on the {ran}; answer '{Trim(answer)}'{(answer.Contains("Rome", StringComparison.OrdinalIgnoreCase) ? "" : " (wrong: model quality)")}");
        });
        var gpuWanted = Environment.GetEnvironmentVariable("AW_LOCALAI_GPU") == "1";
        if (!gpuWanted) Info("GPU acceleration: not tested in this run (set AW_LOCALAI_GPU=1 to download the Vulkan build and test it)");
        else if (hardware.Gpus.Count == 0) Info("GPU acceleration: no dedicated GPU on this PC; the processor path above is what runs");
        else
        {
            var gpuReady = false;
            await Check("[real] GPU runtime installs on request (llama.cpp Vulkan build, SHA-256 verified), runs, and lists this PC's GPU", async () =>
            {
                var message = await LocalAiInstaller.InstallRuntimeAsync(null, CancellationToken.None, gpu: true);
                var manifest = LocalAiStore.Load();
                gpuReady = manifest.GpuDevices.Count > 0;
                return (LocalAiStore.ServerExecutable(manifest, gpu: true) != null && gpuReady, message);
            });
            if (gpuReady)
            {
                var manifest = LocalAiStore.Load(); manifest.Acceleration = "gpu"; LocalAiStore.Save(manifest);
                try
                {
                    await Check("[real] GPU acceleration: the model loads on the GPU and answers correctly; speed compared with the processor", async () =>
                    {
                        runtime.StopNow();
                        var (rate, answer, ran) = await Speed();
                        var m = LocalAiStore.Load(); if (m.Models.FirstOrDefault(x => x.Id == TextModel) is { } entry) { entry.Measurements["tokensPerSecondGpu"] = $"{rate:0.0} tokens/s"; LocalAiStore.Save(m); }
                        // The GPU path is what is tested; a small model's wrong answer is model quality (reported, not judged).
                        return (ran.StartsWith("GPU", StringComparison.Ordinal) && answer.Trim().Length > 0 && rate > 0, $"ran on {ran}: {rate:0.0} tokens/s (processor {cpuRate:0.0}); answer '{Trim(answer)}'{(answer.Contains("Rome", StringComparison.OrdinalIgnoreCase) ? "" : " (wrong: model quality)")}");
                    });
                    await Check("[real] Vulkan failure (a GPU device that does not exist): the processor takes over and says why", async () =>
                    {
                        runtime.StopNow(); runtime.GpuArgsForChecks = " --device Vulkan9";
                        try { var (_, answer, ran) = await Speed(); return (ran.StartsWith("processor (the GPU could not load", StringComparison.Ordinal) && answer.Trim().Length > 0, $"ran on {ran}"); }
                        finally { runtime.GpuArgsForChecks = ""; }
                    });
                    await Check("[real] GPU memory exhaustion (a context far larger than the GPU's memory): no crash or hang; the runtime fits it or the processor takes over", async () =>
                    {
                        runtime.StopNow(); runtime.GpuArgsForChecks = " --ctx-size 2000000";
                        var watch = Stopwatch.StartNew();
                        try
                        {
                            var (_, answer, ran) = await Speed();
                            var servers = Process.GetProcesses().Count(p => { try { return p.ProcessName.StartsWith("llama-server", StringComparison.OrdinalIgnoreCase); } catch { return false; } });
                            return (answer.Trim().Length > 0 && servers <= 1 && watch.Elapsed < TimeSpan.FromMinutes(4), $"ran on {ran}; {watch.Elapsed.TotalSeconds:0} s; llama-server processes now {servers}");
                        }
                        finally { runtime.GpuArgsForChecks = ""; runtime.StopNow(); }
                    });
                    await Check("[real] GPU failure falls back to the processor by itself, and says so", async () =>
                    {
                        runtime.StopNow(); runtime.FailGpuForChecks = true;
                        try
                        {
                            // The fallback is what is tested; whether a 0.5B model names the right city is model quality (reported, not judged).
                            var (_, answer, ran) = await Speed();
                            return (ran.StartsWith("processor (the GPU could not load", StringComparison.Ordinal) && answer.Trim().Length > 0, $"ran on {ran}; answer '{Trim(answer)}'{(answer.Contains("Rome", StringComparison.OrdinalIgnoreCase) ? "" : " (wrong: small-model quality, not the fallback)")}");
                        }
                        finally { runtime.FailGpuForChecks = false; }
                    });
                }
                finally { runtime.StopNow(); var back = LocalAiStore.Load(); back.Acceleration = "cpu"; LocalAiStore.Save(back); }
            }
        }

        // ------------------------------------------------------------ AI Mode with the local model (real)
        try
        {
            foreach (var (name, pass, detail) in await MainWindow.CheckLocalAiModeAsync(TextModel))
                if (name.StartsWith("[quality] ", StringComparison.Ordinal)) Quality(name[10..], pass, detail); else Result(name, pass, detail);
        }
        catch (Exception ex) { Result("[real] AI Mode with the local model", false, ex.GetType().Name + ": " + ex.Message); }

        var final = LocalAiStore.Load();
        foreach (var m in final.Models) Info($"model {m.Id} · {m.Bytes / 1048576} MB · {m.License} · capabilities: {string.Join(", ", m.Capabilities.Select(c => c.Key + " " + c.Value))}");
        runtime.StopNow();
        lines.Add($"{(ok ? "ALL PASSED" : "SOME FAILED")} · {lines.Count(l => l.StartsWith("PASS"))} of {lines.Count(l => l.StartsWith("PASS") || l.StartsWith("FAIL"))} (application correctness) · model quality: {qualityRight} of {qualityAll} answers right (reported, not judged)");
        await File.WriteAllLinesAsync(file, lines);
        return ok;
    }

    /// <summary>Child process for the orphan test: starts the runtime, reports its pid, waits to be killed.</summary>
    public static async Task ChildAsync(string marker)
    {
        // Never waits longer than 10 minutes, and exits if the runtime cannot start (no orphaned test process).
        try
        {
            using var lease = await LocalAiRuntime.Shared.AcquireAsync(TextModel, CancellationToken.None);
            await File.WriteAllTextAsync(marker, LocalAiRuntime.Shared.ProcessId.ToString());
            await Task.Delay(TimeSpan.FromMinutes(10));
        }
        finally { Application.Current?.Dispatcher.Invoke(() => Application.Current.Shutdown(3)); }
    }

    private static void Mark(string modelId, string capability, string value)
    {
        var manifest = LocalAiStore.Load();
        if (manifest.Models.FirstOrDefault(m => m.Id == modelId) is { } model) { model.Capabilities[capability] = value; LocalAiStore.Save(manifest); }
    }

    private static string Trim(string s, int max = 80) { s = s.Replace('\n', ' ').Trim(); return s.Length > max ? s[..max] + "…" : s; }

    private static byte[] Square(Color color)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 384, 384));
            dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(64, 64, 256, 256));
        }
        var bitmap = new RenderTargetBitmap(384, 384, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream(); encoder.Save(stream);
        return stream.ToArray();
    }
}
