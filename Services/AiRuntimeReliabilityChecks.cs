using System.Diagnostics;
using System.IO;
using AutoWeaver.Services.LocalAi;

namespace AutoWeaver.Services;

/// <summary>
/// 0.20.4 reliability checks of the Local AI runtime's start/stop paths that need no model and no download (part of
/// --ai-unit-check). A stand-in "llama-server.exe" (a copy of a harmless Windows tool that exits at once) is installed
/// in the isolated test data folder only; the runtime's load is held open with its check delay, so what is tested is
/// AutoWeaver's own bookkeeping: a cancelled or stopped load leaves no server, no stale state and no processor fallback.
/// </summary>
public static class AiRuntimeReliabilityChecks
{
    public static async Task RunAsync(Func<string, Func<Task<(bool, string)>>, Task> check)
    {
        // Never the person's real Local AI folder, and never a store shared between check runs (its manifest is rewritten here).
        var shared = Environment.GetEnvironmentVariable("AW_LOCALAI_TEST_STORE");
        Environment.SetEnvironmentVariable("AW_LOCALAI_TEST_STORE", null);
        try
        {
            if (!TestIsolation.Active)
            {
                await check("Local AI runtime: start/stop bookkeeping (stand-in server)", () => Task.FromResult((false, "refused: not an isolated test process")));
                return;
            }
            var tool = Path.Combine(Environment.SystemDirectory, "where.exe");
            void Install(bool gpu)
            {
                var manifest = new LocalAiManifest { RuntimeFolder = "standin-cpu", Acceleration = gpu ? "gpu" : "cpu" };
                if (gpu) { manifest.GpuRuntimeFolder = "standin-gpu"; manifest.GpuDevices = ["Vulkan0: stand-in GPU (check)"]; }
                foreach (var folder in new[] { "standin-cpu", "standin-gpu" })
                {
                    Directory.CreateDirectory(Path.Combine(LocalAiStore.RuntimesFolder, folder));
                    File.Copy(tool, Path.Combine(LocalAiStore.RuntimesFolder, folder, "llama-server.exe"), overwrite: true);
                }
                Directory.CreateDirectory(Path.Combine(LocalAiStore.ModelsFolder, "standin"));
                File.WriteAllBytes(Path.Combine(LocalAiStore.ModelsFolder, "standin", "standin.gguf"), new byte[1024]);
                manifest.Models.Add(new InstalledModel { Id = "standin", Name = "Stand-in model", File = Path.Combine("standin", "standin.gguf"), Bytes = 1024 });
                LocalAiStore.Save(manifest);
            }

            await check("Local AI runtime: a request cancelled during the model load leaves no server and no 'Starting' state behind (0.20.4: the server was left running untracked)", async () =>
            {
                Install(gpu: false);
                using var runtime = new LocalAiRuntime { LoadDelayForChecks = TimeSpan.FromSeconds(20), AvailableMemoryForChecks = () => long.MaxValue / 4 };
                using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                string outcome;
                try { using var lease = await runtime.AcquireAsync("standin", cancel.Token); outcome = "a lease was granted (unexpected)"; }
                catch (OperationCanceledException) { outcome = "cancelled"; }
                var ok = outcome == "cancelled" && runtime.ProcessId == null && runtime.Current == LocalAiRuntime.State.Stopped && runtime.LoadedModel == null;
                return (ok, $"{outcome}; state {runtime.Current}; server process {(runtime.ProcessId?.ToString() ?? "none")}");
            });

            await check("Local AI runtime: Stop during a GPU model load ends the load; it does not fall back to loading the model on the processor (0.20.4)", async () =>
            {
                Install(gpu: true);
                using var runtime = new LocalAiRuntime { LoadDelayForChecks = TimeSpan.FromSeconds(3), AvailableMemoryForChecks = () => long.MaxValue / 4 };
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var clock = Stopwatch.StartNew();
                var load = runtime.AcquireAsync("standin", limit.Token);
                await Task.Delay(1000);
                var stop = Task.Run(runtime.StopNow);
                string outcome;
                try { using var lease = await load; outcome = "a lease was granted (unexpected)"; }
                catch (Exception ex) { outcome = ex.GetType().Name + ": " + ex.Message; }
                await stop;
                var ok = outcome.Contains("stopped while it was loading", StringComparison.Ordinal) && !runtime.Acceleration.StartsWith("processor", StringComparison.Ordinal)
                    && runtime.ProcessId == null && runtime.Current == LocalAiRuntime.State.Stopped && clock.Elapsed < TimeSpan.FromSeconds(12);
                return (ok, $"{outcome}; acceleration '{runtime.Acceleration}'; state {runtime.Current}; server process {(runtime.ProcessId?.ToString() ?? "none")}; {clock.ElapsedMilliseconds} ms");
            });
            await check("Engine updates: a helper process that outlives its time limit is ended with the update, not left running (0.20.4)", async () =>
            {
                // A stand-in for expand.exe / the browser installer: a loopback ping that would run for a minute.
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "PING.EXE")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                foreach (var a in new[] { "-n", "60", "127.0.0.1" }) start.ArgumentList.Add(a);
                using var process = Process.Start(start)!;
                _ = process.StandardOutput.ReadToEndAsync();
                string outcome;
                try { await EngineUpdater.WaitOrEndAsync(process, TimeSpan.FromSeconds(1), CancellationToken.None); outcome = "returned (unexpected)"; }
                catch (TimeoutException) { outcome = "timed out"; }
                var ended = process.WaitForExit(5000);
                if (!ended) try { process.Kill(true); } catch (Exception) { }
                return (outcome == "timed out" && ended, $"{outcome}; helper process ended: {ended}");
            });
        }
        finally { Environment.SetEnvironmentVariable("AW_LOCALAI_TEST_STORE", shared); }
    }
}
