using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using AutoWeaver.Services;

namespace AutoWeaver;

/// <summary>
/// 0.20.4 measurement for the lifecycle check: the write I/O of AutoWeaver's own process tree during an operation (the
/// check process and its browser descendants, from Windows' per-process I/O counters, which include pipe traffic such as
/// the browser protocol) and the bytes the operation left in the data folder. Measurement only.
/// </summary>
public partial class MainWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessIo { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessIoCounters(IntPtr process, out ProcessIo counters);

    private static long WrittenBy(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return GetProcessIoCounters(p.Handle, out var io) ? (long)io.WriteBytes : -1; }
        catch (Exception) { return -1; }   // exited meanwhile, or not ours to open
    }

    /// <summary>Samples the write counters of this process and its descendants (browsers exit at the end of a run, so
    /// their last value is the highest one sampled; at most one sampling interval of their writes can be missed).</summary>
    internal sealed class TreeWriteSampler : IAsyncDisposable
    {
        private readonly Dictionary<int, (long Start, long Last)> _seen = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        public TreeWriteSampler()
        {
            Sample(initial: true);
            _loop = Task.Run(async () => { while (!_stop.IsCancellationRequested) { Sample(false); try { await Task.Delay(100, _stop.Token); } catch (OperationCanceledException) { } } });
        }
        private void Sample(bool initial)
        {
            var pids = NetworkProbe.Descendants().Select(p => p.Id).Append(Environment.ProcessId).Distinct().ToList();
            lock (_seen)
                foreach (var pid in pids)
                {
                    var now = WrittenBy(pid); if (now < 0) continue;
                    // A process already running when sampling began counts from that moment; a new one from zero.
                    _seen[pid] = _seen.TryGetValue(pid, out var known) ? (known.Start, Math.Max(known.Last, now)) : (initial ? now : 0, now);
                }
        }
        public async Task<(double SelfMb, double BrowsersMb)> StopAsync()
        {
            Sample(false); _stop.Cancel(); await _loop;
            lock (_seen)
            {
                var self = _seen.TryGetValue(Environment.ProcessId, out var s) ? s.Last - s.Start : 0;
                var others = _seen.Where(e => e.Key != Environment.ProcessId).Sum(e => e.Value.Last - e.Value.Start);
                return (self / 1048576.0, others / 1048576.0);
            }
        }
        public async ValueTask DisposeAsync() { if (!_stop.IsCancellationRequested) await StopAsync(); _stop.Dispose(); }
    }

    /// <summary>Bytes in a folder (files only), for "left on disk by one run".</summary>
    internal static long FolderBytes(string folder)
    {
        try { return Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => { try { return f.Length; } catch (IOException) { return 0L; } }) : 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
    }
}
