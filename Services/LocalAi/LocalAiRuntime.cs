using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AutoWeaver.Services.LocalAi;

/// <summary>
/// The managed local inference server (llama.cpp's llama-server.exe), owned by this AutoWeaver process:
/// <list type="bullet">
/// <item>started only when an inference needs it (opening AutoWeaver, Agents or AI Mode loads nothing);</item>
/// <item>bound to 127.0.0.1 on a free port, with a random per-start API key (other programs and web pages cannot use it);</item>
/// <item>in a Windows job object that ends it if AutoWeaver ends, however that happens (no orphaned servers);</item>
/// <item>kept while any lease holds it, then stopped after the warm interval (its memory is released);</item>
/// <item>one inference at a time, with a bounded queue (a full queue fails fast instead of piling up).</item>
/// </list>
/// Only the process it started is ever stopped; a separately installed Ollama or LM Studio is never touched.
/// </summary>
public sealed class LocalAiRuntime : IDisposable
{
    public static LocalAiRuntime Shared { get; } = new();

    public sealed record Endpoint(Uri BaseUrl, string Key, string ModelId, bool Vision);
    public enum State { Stopped, Starting, Ready, Busy, Stopping, Faulted }

    private readonly SemaphoreSlim _gate = new(1, 1);          // start/stop
    private readonly SemaphoreSlim _inference = new(1, 1);     // one inference at a time
    private int _waiting;
    private Process? _server;
    private Endpoint? _endpoint;
    private int _leases;
    private CancellationTokenSource? _idle;
    private IntPtr _job;
    /// <summary>Stop requests so far (0.20.4): a load that began before the latest Stop never completes, and never falls
    /// back to the processor (a Stop during a GPU load used to start a CPU server straight away).</summary>
    private int _stops;

    /// <summary>The load was ended by Stop (or AutoWeaver closing): not a GPU failure, so no processor fallback.</summary>
    private sealed class LoadStoppedException() : InvalidOperationException("The local model was stopped while it was loading.");
    public State Current { get; private set; } = State.Stopped;
    public string LastError { get; private set; } = "";
    public int MaxQueue { get; set; } = 8;
    /// <summary>Overrides the saved warm interval (checks only).</summary>
    public TimeSpan? WarmOverride { get; set; }
    public int? ProcessId => _server is { HasExited: false } p ? p.Id : null;
    public string? LoadedModel => _endpoint?.ModelId;
    public event Action? Changed;
    public TimeSpan? LastLoadTime { get; private set; }
    /// <summary>Where the loaded model runs: "GPU (…)" or "processor", with the reason when the GPU was not used.</summary>
    public string Acceleration { get; private set; } = "";
    /// <summary>Checks only: forces the GPU attempt to fail, to prove the processor fallback.</summary>
    public bool FailGpuForChecks { get; set; }
    /// <summary>Checks only: extra arguments for the GPU attempt (a missing device, an oversized context that exhausts GPU memory).</summary>
    public string GpuArgsForChecks { get; set; } = "";
    /// <summary>Checks only: a pause inside a model load (to test what happens while the start/stop lock is held).</summary>
    public TimeSpan LoadDelayForChecks { get; set; }
    /// <summary>Checks only: the free memory to assume (an insufficient-memory test without using up the PC's memory).</summary>
    public Func<long>? AvailableMemoryForChecks { get; set; }

    /// <summary>A lease keeps the server and its model loaded; dispose it when the work is done.</summary>
    public sealed class Lease(LocalAiRuntime owner, Endpoint endpoint) : IDisposable
    {
        public Endpoint Endpoint { get; } = endpoint;
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Release(); }
    }

    public async Task<Lease> AcquireAsync(string modelId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _idle?.Cancel(); _idle = null;
            if (_endpoint?.ModelId != modelId || _server is not { HasExited: false })
            {
                if (_server is { HasExited: false } && Volatile.Read(ref _leases) > 0) throw new InvalidOperationException($"The local model '{_endpoint?.ModelId}' is busy; wait for it to finish before using another model.");
                StopServer();
                await StartServerAsync(modelId, Volatile.Read(ref _stops), ct);
            }
            Interlocked.Increment(ref _leases);
            return new Lease(this, _endpoint!);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Never blocks the caller: the start/stop lock is held for a whole model load (up to minutes), and a lease is often
    /// released on the window's thread. The count drops at once; the idle timer is armed asynchronously.
    /// </summary>
    private void Release()
    {
        if (Interlocked.Decrement(ref _leases) > 0) return;
        if (_leases < 0) Interlocked.Exchange(ref _leases, 0);
        _ = ArmIdleAsync();
    }

    private async Task ArmIdleAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        CancellationTokenSource idle;
        try
        {
            if (Volatile.Read(ref _leases) > 0) return;
            _idle?.Cancel();
            idle = _idle = new CancellationTokenSource();
        }
        finally { _gate.Release(); }
        // An unreadable manifest (another AutoWeaver process saving it) must not fault this unobserved task: the model would
        // then never be unloaded. The default warm interval applies.
        TimeSpan warm;
        try { warm = WarmOverride ?? TimeSpan.FromMinutes(LocalAiStore.Load().WarmMinutes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warm = TimeSpan.FromMinutes(5); }
        try { await Task.Delay(warm, idle.Token).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        await _gate.WaitAsync().ConfigureAwait(false);
        try { if (Volatile.Read(ref _leases) == 0 && !idle.IsCancellationRequested) StopServer(); }
        finally { _gate.Release(); }
    }

    /// <summary>Runs one inference against the leased server: one at a time, a bounded queue, cancellable.</summary>
    public async Task<T> InferAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _waiting) > MaxQueue) { Interlocked.Decrement(ref _waiting); throw new InvalidOperationException($"The local model already has {MaxQueue} requests waiting; try again shortly."); }
        try
        {
            await _inference.WaitAsync(ct);
            try { Set(State.Busy); return await call(); }
            finally { _inference.Release(); if (Current == State.Busy) Set(State.Ready); }
        }
        finally { Interlocked.Decrement(ref _waiting); }
    }

    /// <summary>Stops the server now, whatever its leases (the user pressed Stop, or AutoWeaver is closing).</summary>
    /// <summary><see cref="StopNow"/> off the calling thread (0.20.5): it may wait up to 5 s for a model load to give up
    /// its lock, and the Local AI window stays responsive meanwhile.</summary>
    public Task StopAsync() => Task.Run(StopNow);

    public void StopNow()
    {
        // At most 5 s: a model load in progress holds the lock for minutes; the server is ended regardless (the load
        // then fails at once because its process has gone), so neither the window nor AutoWeaver's exit can hang here.
        Interlocked.Increment(ref _stops);
        // The server ends first, without the lock: a load in progress then fails at once (it sees the stop) and releases
        // the lock, instead of the caller (often the window's thread) waiting the full 5 s for it.
        if (_server is { } loading) try { if (!loading.HasExited) loading.Kill(entireProcessTree: true); } catch (Exception) { /* exited or disposed meanwhile */ }
        var locked = _gate.Wait(TimeSpan.FromSeconds(5));
        try { _idle?.Cancel(); StopServer(); }
        finally { if (locked) _gate.Release(); }
    }

    private async Task StartServerAsync(string modelId, int stops, CancellationToken ct)
    {
        var manifest = LocalAiStore.Load();
        var cpuExe = LocalAiStore.ServerExecutable(manifest) ?? throw new InvalidOperationException("The Local AI runtime is not installed. Install it in Preferences › AI › Local AI.");
        var model = manifest.Models.FirstOrDefault(m => m.Id == modelId) ?? throw new InvalidOperationException($"The local model '{modelId}' is not installed.");
        var modelPath = Path.Combine(LocalAiStore.ModelsFolder, model.File);
        if (!File.Exists(modelPath)) throw new InvalidOperationException($"The file of '{model.Name}' is missing. Remove the model and install it again.");
        // The optional GPU runtime, when chosen, installed and it found a GPU; any failure falls back to the processor.
        if (manifest.Acceleration == "gpu" && LocalAiStore.ServerExecutable(manifest, gpu: true) is { } gpuExe && manifest.GpuDevices.Count > 0)
        {
            try
            {
                if (FailGpuForChecks) throw new InvalidOperationException("GPU start disabled for this check");
                await StartProcessAsync(gpuExe, model, modelPath, manifest, " --n-gpu-layers 999" + GpuArgsForChecks, stops, ct);
                Acceleration = "GPU (" + manifest.GpuDevices[0].Split(':')[0] + ")";
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not LoadStoppedException)
            {
                StopServer();
                Acceleration = "processor (the GPU could not load the model: " + (ex.Message.Length > 160 ? ex.Message[..160] + "…" : ex.Message) + ")";
            }
        }
        else Acceleration = manifest.Acceleration == "gpu" ? "processor (no working GPU runtime is installed)" : "processor";
        // Refuse to load what would not fit: the model plus about 30 % working memory and 300 MB for the server.
        var needed = LocalAiHardware.MemoryNeeded(model.Bytes);
        var available = (AvailableMemoryForChecks ?? AvailableMemory)();
        if (available > 0 && needed > available)
            throw new InvalidOperationException($"Not enough free memory to load '{model.Name}': about {needed / 1048576} MB is needed and {available / 1048576} MB is free. Close other programs or choose a smaller model.");
        if (Volatile.Read(ref _stops) != stops) throw new LoadStoppedException();
        await StartProcessAsync(cpuExe, model, modelPath, manifest, "", stops, ct);
    }

    private async Task StartProcessAsync(string exe, InstalledModel model, string modelPath, LocalAiManifest manifest, string extraArgs, int stops, CancellationToken ct)
    {
        var modelId = model.Id;
        Set(State.Starting);
        var port = FreeLoopbackPort();
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var threads = manifest.Threads > 0 ? manifest.Threads : Math.Max(1, Environment.ProcessorCount / 2);
        var args = $"-m \"{modelPath}\" --host 127.0.0.1 --port {port} --api-key {key} --ctx-size 4096 --threads {threads} --parallel 1 --no-webui{extraArgs}";
        if (model.Projector != null) args += $" --mmproj \"{Path.Combine(LocalAiStore.ModelsFolder, model.Projector)}\"";
        var start = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) { log.Enqueue(e.Data); while (log.Count > 40) log.TryDequeue(out string? _); } };
        process.OutputDataReceived += (_, e) => { if (e.Data != null) { log.Enqueue(e.Data); while (log.Count > 40) log.TryDequeue(out string? _); } };
        var watch = Stopwatch.StartNew();
        process.Start();
        AssignToJob(process);
        process.BeginErrorReadLine(); process.BeginOutputReadLine();
        _server = process;
        var baseUrl = new Uri($"http://127.0.0.1:{port}/");
        try
        {
            if (LoadDelayForChecks > TimeSpan.Zero) await Task.Delay(LoadDelayForChecks, ct);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(3);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                // Stopped while loading (Stop, or AutoWeaver closing): the process was ended and released by StopServer.
                if (!ReferenceEquals(_server, process) || Volatile.Read(ref _stops) != stops) throw new LoadStoppedException();
                if (process.HasExited)
                {
                    var why = string.Join(" | ", log.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) || l.Contains("failed", StringComparison.OrdinalIgnoreCase)).TakeLast(3));
                    _server = null; process.Dispose();
                    Fail($"The local model could not be loaded (the runtime exited with code {SafeExit(process)}){(why.Length > 0 ? ": " + why : ".")}");
                }
                try
                {
                    using var health = await http.GetAsync(new Uri(baseUrl, "health"), ct);
                    if (health.StatusCode == HttpStatusCode.OK) break;
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
                if (DateTime.UtcNow > deadline) { StopServer(); Fail("The local model did not finish loading within 3 minutes."); }
                await Task.Delay(250, ct);
            }
        }
        catch when (ReferenceEquals(_server, process))
        {
            // 0.20.4: a cancelled request (AI Mode or an agent stopped, the Local AI window closed) or any other failure
            // during the load used to leave this server running untracked: no endpoint, no lease and no idle timer, its
            // model held in memory until the next request or exit. It is ended here; the exception goes on to the caller.
            StopServer();
            throw;
        }
        LastLoadTime = watch.Elapsed;
        _endpoint = new Endpoint(new Uri(baseUrl, "v1"), key, modelId, model.Projector != null);
        LastError = "";
        Set(State.Ready);
    }

    private static int SafeExit(Process p) { try { return p.ExitCode; } catch { return -1; } }
    private void Fail(string message) { LastError = message; Set(State.Faulted); throw new InvalidOperationException(message); }

    private void StopServer()
    {
        var process = _server;
        _server = null; _endpoint = null;
        if (process == null) { if (Current != State.Faulted) Set(State.Stopped); return; }
        Set(State.Stopping);
        try
        {
            // Only the process this runtime started (held by reference, never looked up by name).
            if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(10000); }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally { process.Dispose(); }
        Set(State.Stopped);
    }

    private void Set(State state) { Current = state; try { Changed?.Invoke(); } catch (Exception) { } }

    private static int FreeLoopbackPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { return ((IPEndPoint)probe.LocalEndpoint).Port; } finally { probe.Stop(); }
    }

    // ------------------------------------------------------------------ memory and job object

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    public static long AvailableMemory() { var s = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() }; return GlobalMemoryStatusEx(ref s) ? (long)s.AvailPhys : 0; }
    public static long TotalMemory() { var s = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() }; return GlobalMemoryStatusEx(ref s) ? (long)s.TotalPhys : 0; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimit info, int length);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong a, b, c, d, e, f; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit { public BasicLimit Basic; public IoCounters Io; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }

    /// <summary>The server ends with AutoWeaver: its job object closes when this process ends (kill-on-job-close).</summary>
    private void AssignToJob(Process process)
    {
        if (_job == IntPtr.Zero)
        {
            _job = CreateJobObject(IntPtr.Zero, null);
            var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000 } };   // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            SetInformationJobObject(_job, 9, ref info, Marshal.SizeOf<ExtendedLimit>());
        }
        if (!AssignProcessToJobObject(_job, process.Handle)) { process.Kill(true); throw new InvalidOperationException("The local runtime could not be tied to AutoWeaver's lifetime, so it was not started."); }
    }

    public void Dispose() { StopNow(); }
}
