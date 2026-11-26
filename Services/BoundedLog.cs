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
