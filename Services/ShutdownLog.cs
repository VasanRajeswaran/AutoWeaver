using System.Diagnostics;
using System.IO;

namespace AutoWeaver.Services;

/// <summary>
/// A few timestamped lines about how the studio closes (no workflow data), so a slow exit on another machine can be
/// traced: %LOCALAPPDATA%\AutoWeaver\shutdown.log, trimmed to the most recent 200 lines. Never throws.
/// </summary>
public static class ShutdownLog
{
    private static readonly object Gate = new();
    private static readonly Stopwatch Clock = new();
    public static string FilePath { get; set; } = Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "shutdown.log");

    /// <summary>Starts timing a close; later lines show the milliseconds since this call.</summary>
    public static void Begin(string what) { Clock.Restart(); Write(what); }

    public static void Write(string what)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} pid {Environment.ProcessId} +{(Clock.IsRunning ? Clock.ElapsedMilliseconds : 0)} ms  {what}";
                var lines = File.Exists(FilePath) ? File.ReadAllLines(FilePath).TakeLast(199).Append(line) : [line];
                File.WriteAllLines(FilePath, lines);
            }
        }
        catch (Exception) { /* Diagnostics must never affect closing. */ }
    }
}
