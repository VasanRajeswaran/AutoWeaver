using System.IO;

namespace AutoWeaver.Services;

/// <summary>
/// Append-only text logs that live for the life of the installation (engine updates, sign-in alerts, worker resumes):
/// at 1 MB the file is moved to "&lt;name&gt;.1" (replacing the previous one) and a new file starts, so years of daily
/// update checks never grow without limit. Callers keep their own error handling.
/// </summary>
public static class BoundedLog
{
    public const long MaximumBytes = 1024 * 1024;

    public static void Append(string path, string line, long maximumBytes = MaximumBytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var info = new FileInfo(path);
        if (info.Exists && info.Length > maximumBytes) File.Move(path, path + ".1", true);
        File.AppendAllText(path, line + Environment.NewLine);
    }
}

/// <summary>
/// One line per call to the jobs server (force_*, schedule, start, checkpoint, snapshot, log, finish): local time to
/// the millisecond, action, job or request ID and HTTP status, in JobReports/server-calls.log. It lets a run be
/// matched against the server's own log. The studio and the worker both write here; a line that collides with the
/// other process is retried briefly and otherwise dropped. Never holds a key or a body.
/// </summary>
public static class ServerCallLog
{
    public static string PathFor() => Path.Combine(JobReporting.Root, "server-calls.log");

    public static void Write(string action, string? id, int? status, string? note = null)
    {
        if (JobReporting.Suppressed) return;
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}  {action,-14} {id ?? "-",-40} {(status is { } s ? s.ToString(System.Globalization.CultureInfo.InvariantCulture) : "---")}"
            + (string.IsNullOrEmpty(note) ? "" : "  " + (note.Length > 240 ? note[..240] : note));
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { BoundedLog.Append(PathFor(), line); return; }
            catch (IOException) { Thread.Sleep(15); }
            catch (UnauthorizedAccessException) { return; }
        }
    }
}
