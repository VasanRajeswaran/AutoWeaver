using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace AutoWeaver.Services;

/// <summary>Maps report IDs to active local executions, including Studio when the worker owns server polling.</summary>
internal sealed class RemoteRunControl : IDisposable
{
    internal sealed record Entry(string ReportId, string WorkflowName, string? QueueJobId, int ProcessId, DateTime ProcessStartedUtc);
    private readonly string _path;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _monitor;
    private int _disposed;
    private static string DirectoryFor(string root) => Path.Combine(root, "RemoteRuns");
    private static string PathFor(string root, string id)
    {
        if (id.Length is < 1 or > 160 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-'))
            throw new InvalidDataException("Invalid run ID.");
        return Path.Combine(DirectoryFor(root), id + ".json");
    }

    internal RemoteRunControl(string root, string reportId, string name, string? queueJobId = null, CancellationTokenSource? studioCancellation = null)
    {
        _path = PathFor(root, reportId);
        Directory.CreateDirectory(DirectoryFor(root));
        using var process = Process.GetCurrentProcess();
        var entry = new Entry(reportId, name, queueJobId, process.Id, process.StartTime.ToUniversalTime());
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(entry)); File.Move(temp, _path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        _monitor = studioCancellation == null ? Task.CompletedTask : Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                while (await timer.WaitForNextTickAsync(_stop.Token))
                    if (File.Exists(_path + ".stop")) { studioCancellation.Cancel(); return; }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });
    }

    internal static IReadOnlyList<Entry> Active(string root)
    {
        var entries = new List<Entry>();
        if (!Directory.Exists(DirectoryFor(root))) return entries;
        foreach (var path in Directory.EnumerateFiles(DirectoryFor(root), "*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(path));
                if (entry == null || !Path.GetFullPath(path).Equals(PathFor(root, entry.ReportId), StringComparison.OrdinalIgnoreCase)) continue;
                using var process = Process.GetProcessById(entry.ProcessId);
                if (!process.HasExited && process.StartTime.ToUniversalTime() == entry.ProcessStartedUtc) entries.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { }
        }
        return entries;
    }

    internal static bool RequestStudioStop(string root, string reportId)
    {
        if (!Active(root).Any(e => e.ReportId == reportId && e.QueueJobId == null)) return false;
        File.WriteAllText(PathFor(root, reportId) + ".stop", "stop");
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _ = _monitor.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
        foreach (var file in new[] { _path, _path + ".stop" })
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
