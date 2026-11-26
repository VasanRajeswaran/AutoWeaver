using System.IO;

namespace AutoWeaver.Services;

/// <summary>
/// Where AutoWeaver keeps its data: %LOCALAPPDATA%\AutoWeaver (workflows, settings, VPN profiles, schedules, the
/// background queue, reports and the studio's browser profile).
///
/// Builds before 0.9.13 used %LOCALAPPDATA%\Saturn64. The first time a newer build starts, that folder is renamed to
/// AutoWeaver in one step. If something still has files open in it (for example an older Server Worker that is still
/// running), the rename is refused by Windows and this run simply keeps using the old folder, so data is never split
/// between the two; a later start finishes the move. Encrypted files move as they are: their protection is tied to
/// the Windows account, not the folder.
/// </summary>
public static class AppPaths
{
    public const string FolderName = "AutoWeaver";
    public const string LegacyFolderName = "Saturn64";
    private static readonly Lazy<string> Root = new(Resolve, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Tests point this at their own folder before anything reads <see cref="DataRoot"/>.</summary>
    internal static string? Override { get; set; }

    public static string DataRoot => Override ?? Root.Value;

    /// <summary>What happened to the data folder on this start, for the log. Null when nothing needed doing.</summary>
    public static string? MigrationNote { get; private set; }

    /// <summary>Settles the data folder once, early in start-up, before any store opens a file in it.</summary>
    public static void Initialize() => _ = DataRoot;

    /// <summary>
    /// For self-tests and checks: use whichever data folder exists, without moving anything, so a diagnostic run
    /// never reorganises a person's data (an older build that is still open keeps finding its files).
    /// </summary>
    public static void UseExistingWithoutMoving()
    {
        if (TestIsolation.Active) return;   // a test process has its own data folder (see Resolve)
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string current = Path.Combine(local, FolderName), legacy = Path.Combine(local, LegacyFolderName);
        Override ??= !Directory.Exists(current) && Directory.Exists(legacy) ? legacy : current;
    }

    private static string Resolve()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Checks, self-tests and anything they start never see (or move) the real data folder: they get a temporary
        // one, seeded with copies of the VPN configurations and browser settings. AW_DATA_DIR names an explicit folder.
        if (TestIsolation.Active || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AW_DATA_DIR")))
        {
            string currentReal = Path.Combine(local, FolderName), legacyReal = Path.Combine(local, LegacyFolderName);
            return TestIsolation.DataFolder(!Directory.Exists(currentReal) && Directory.Exists(legacyReal) ? legacyReal : currentReal);
        }
        return Resolve(Path.Combine(local, FolderName), Path.Combine(local, LegacyFolderName), out var note).Also(_ => MigrationNote = note);
    }

    /// <summary>The folder to use, moving <paramref name="legacy"/> to <paramref name="current"/> when only the old one exists.</summary>
    internal static string Resolve(string current, string legacy, out string? note)
    {
        note = null;
        if (Directory.Exists(current) || !Directory.Exists(legacy)) return current;
        // A link is never moved or followed: keep using it where it is.
        if ((new DirectoryInfo(legacy).Attributes & FileAttributes.ReparsePoint) != 0) { note = "The data folder is a link; it was left where it is."; return legacy; }
        try
        {
            Directory.Move(legacy, current);
            note = $"Moved the data folder from {legacy} to {current}.";
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another AutoWeaver process starting at the same moment may have just moved it.
            if (Directory.Exists(current) && !Directory.Exists(legacy)) return current;
            note =$"The data folder is still in use by another AutoWeaver process, so this run keeps using {legacy}. It moves to {current} on a later start.";
            return legacy;
        }
    }

    private static T Also<T>(this T value, Action<T> action) { action(value); return value; }
}
