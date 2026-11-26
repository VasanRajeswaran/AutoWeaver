using System.IO;

namespace AutoWeaver.Services;

/// <summary>What one cleanup pass removed. Counts and sizes only; never names or contents.</summary>
public sealed record SessionCleanupResult(int PreviousRuns = 0, int BrowserProfiles = 0, int TemporaryFolders = 0, int InUse = 0, int Failed = 0, long Bytes = 0, int Captures = 0)
{
    public int Removed => PreviousRuns + BrowserProfiles + TemporaryFolders + Captures;

    public string Describe()
    {
        if (Removed == 0 && InUse == 0 && Failed == 0) return "Session cleanup: nothing was left over from earlier sessions.";
        static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";
        var parts = new List<string>();
        if (PreviousRuns > 0) parts.Add(Count(PreviousRuns, "previous run folder"));
        if (BrowserProfiles > 0) parts.Add(Count(BrowserProfiles, "browser profile"));
        if (TemporaryFolders > 0) parts.Add(Count(TemporaryFolders, "temporary folder"));
        if (Captures > 0) parts.Add(Count(Captures, "old page capture"));
        var text = parts.Count == 0 ? "Session cleanup: nothing was removed."
            : $"Session cleanup: removed {string.Join(", ", parts)} ({(Bytes / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} MB).";
        if (InUse > 0) text += $" {Count(InUse, "folder")} still in use {(InUse == 1 ? "was" : "were")} left untouched.";
        if (Failed > 0) text += $" {Count(Failed, "item")} could not be removed completely and will be retried next time.";
        return text;
    }
}

/// <summary>
/// Removes what earlier sessions left behind so the next one starts clean: earlier jobs' evidence
/// (steps.json, logs, traces), named background browser profiles, and AutoWeaver's own leftover folders in
/// the temporary directory.
///
/// A folder is renamed before it is deleted. Windows refuses to rename a folder while any file inside it is
/// open, so a browser profile or run that is still in use is left whole instead of being half-deleted.
/// Links are removed without following them. Only fixed sub-folders of the worker's own root and folders
/// carrying AutoWeaver's own name prefixes are ever touched. Cleanup never throws: a failure is counted and
/// retried on the next pass.
/// </summary>
public static class SessionCleanup
{
    private const string Staging = ".autoweaver-removing-";
    private const string RunProfilePrefix = "AutoWeaver-run-";
    // Builds before 0.9.13 were named Saturn64: their leftover folders are cleaned up the same way.
    private static readonly string[] RunProfilePrefixes = [RunProfilePrefix, "Saturn64-run-"];
    private const string DebugFolder = "AutoWeaver-Debug";
    private static readonly string[] CheckPrefixes = ["AutoWeaver-browser-check-", "AutoWeaver-settings-check-", "Saturn64-browser-check-", "Saturn64-settings-check-"];

    /// <summary>A temporary browser profile newer than this may belong to a run that is only just starting.</summary>
    public static readonly TimeSpan NewFolderGrace = TimeSpan.FromMinutes(2);
    /// <summary>Self-test and debug folders hold no open files while idle, so they must also be this old.</summary>
    public static readonly TimeSpan IdleLeftoverAge = TimeSpan.FromHours(1);

    /// <summary>Screenshot steps and failure diagnostics from the studio.</summary>
    public static readonly string DefaultCapturesDirectory = Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "Captures");
    /// <summary>Screenshots a workflow's Screenshot step saved on purpose are kept this long; failure diagnostics only until the next session.</summary>
    public static readonly TimeSpan ScreenshotKeep = TimeSpan.FromDays(7);

    private enum Kind { PreviousRun, BrowserProfile, Temporary, Capture }
    private sealed class Tally
    {
        public int PreviousRuns, BrowserProfiles, TemporaryFolders, Captures, InUse, Failed; public long Bytes;
        public void Count(Kind kind) { if (kind == Kind.PreviousRun) PreviousRuns++; else if (kind == Kind.BrowserProfile) BrowserProfiles++; else if (kind == Kind.Capture) Captures++; else TemporaryFolders++; }
        public SessionCleanupResult Result() => new(PreviousRuns, BrowserProfiles, TemporaryFolders, InUse, Failed, Bytes, Captures);
    }

    /// <summary>
    /// Called by the worker when it claims a job, before any attempt starts. Keeps only the claimed job's own
    /// artifact folder and, for a manual profile session, the one profile that session is about to open.
    /// </summary>
    public static SessionCleanupResult BeforeJob(string rootDirectory, string currentJobId, string? profileToKeep = null, string? temporaryRoot = null, DateTime? utcNow = null)
    {
        var tally = new Tally();
        try
        {
            var root = Path.GetFullPath(rootDirectory);
            // Never operate on a drive root, and never without a job to protect.
            if (string.IsNullOrWhiteSpace(currentJobId) || string.Equals(Path.GetPathRoot(root), root, StringComparison.OrdinalIgnoreCase)) return tally.Result();
            foreach (var entry in Entries(Path.Combine(root, "Artifacts")))
                if (!string.Equals(entry.Name, currentJobId, StringComparison.OrdinalIgnoreCase)) Remove(entry, Kind.PreviousRun, tally);
            foreach (var entry in Entries(Path.Combine(root, "Profiles")))
                if (entry is DirectoryInfo && !string.Equals(entry.Name, profileToKeep, StringComparison.OrdinalIgnoreCase)) Remove(entry, Kind.BrowserProfile, tally);
            CleanTemporary(temporaryRoot, utcNow ?? DateTime.UtcNow, includeIdleLeftovers: false, tally);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex)) { tally.Failed++; }
        return tally.Result();
    }

    /// <summary>Called once when the studio opens: leftover temporary browser profiles, self-test folders and old debug captures.</summary>
    public static SessionCleanupResult AtStudioStart(string? temporaryRoot = null, DateTime? utcNow = null, string? capturesDirectory = null)
    {
        var tally = new Tally();
        var now = utcNow ?? DateTime.UtcNow;
        try { CleanTemporary(temporaryRoot, now, includeIdleLeftovers: true, tally); }
        catch (Exception ex) when (IsFileSystemFailure(ex)) { tally.Failed++; }
        try { CleanCaptures(capturesDirectory ?? DefaultCapturesDirectory, now, tally); }
        catch (Exception ex) when (IsFileSystemFailure(ex)) { tally.Failed++; }
        return tally.Result();
    }

    /// <summary>
    /// Page captures can show what was typed into a form, so they do not pile up: failure diagnostics
    /// (failure-*.png and .json) from earlier sessions go, and Screenshot-step images (capture-*.png) after a week.
    /// Only those two name patterns, directly inside the folder, are ever removed.
    /// </summary>
    private static void CleanCaptures(string directory, DateTime utcNow, Tally tally)
    {
        foreach (var entry in Entries(directory))
        {
            if (entry is not FileInfo file || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var age = utcNow - file.LastWriteTimeUtc;
            var old = file.Name.StartsWith("failure-", StringComparison.OrdinalIgnoreCase) && file.Extension is ".png" or ".json" && age >= NewFolderGrace
                || file.Name.StartsWith("capture-", StringComparison.OrdinalIgnoreCase) && file.Extension == ".png" && age >= ScreenshotKeep;
            if (old) Remove(file, Kind.Capture, tally);
        }
    }

    private static void CleanTemporary(string? temporaryRoot, DateTime utcNow, bool includeIdleLeftovers, Tally tally)
    {
        var temp = new DirectoryInfo(Path.GetFullPath(temporaryRoot ?? Path.GetTempPath()));
        foreach (var entry in Entries(temp.FullName))
        {
            if (entry is not DirectoryInfo directory) continue;
            var age = utcNow - directory.CreationTimeUtc;
            if (RunProfilePrefixes.Any(prefix => directory.Name.StartsWith(prefix, StringComparison.Ordinal)))
            { if (age >= NewFolderGrace) Remove(directory, Kind.Temporary, tally); }
            else if (!includeIdleLeftovers) continue;
            else if (CheckPrefixes.Any(prefix => directory.Name.StartsWith(prefix, StringComparison.Ordinal)))
            { if (age >= IdleLeftoverAge) Remove(directory, Kind.Temporary, tally); }
            else if (string.Equals(directory.Name, DebugFolder, StringComparison.OrdinalIgnoreCase) && (directory.Attributes & FileAttributes.ReparsePoint) == 0)
                foreach (var session in Entries(directory.FullName))
                    if (session is DirectoryInfo && utcNow - session.CreationTimeUtc >= IdleLeftoverAge) Remove(session, Kind.Temporary, tally);
        }
    }

    private static List<FileSystemInfo> Entries(string directory)
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists) return [];
        // Materialized first because entries are renamed and deleted while they are processed.
        return info.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }).ToList();
    }

    private static void Remove(FileSystemInfo entry, Kind kind, Tally tally)
    {
        try
        {
            if (entry is FileInfo file) { tally.Bytes += DeleteFile(file); tally.Count(kind); return; }
            var directory = (DirectoryInfo)entry;
            // A link (junction or symbolic link): remove the link itself and never follow it.
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) { directory.Delete(); tally.Count(kind); return; }
            var staged = directory.FullName;
            if (!directory.Name.Contains(Staging, StringComparison.Ordinal))
            {
                staged = directory.FullName + Staging + Guid.NewGuid().ToString("N")[..8];
                try { Directory.Move(directory.FullName, staged); }
                catch (Exception ex) when (IsFileSystemFailure(ex)) { tally.InUse++; return; }
            }
            DeleteTree(staged, tally);
            tally.Count(kind);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex)) { tally.Failed++; }
    }

    private static void DeleteTree(string directory, Tally tally)
    {
        foreach (var entry in Entries(directory))
        {
            if (entry is FileInfo file) tally.Bytes += DeleteFile(file);
            else if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) entry.Delete();
            else DeleteTree(entry.FullName, tally);
        }
        Directory.Delete(directory);
    }

    private static long DeleteFile(FileInfo file)
    {
        var length = (file.Attributes & FileAttributes.ReparsePoint) != 0 ? 0 : file.Length;
        if ((file.Attributes & FileAttributes.ReadOnly) != 0) file.Attributes &= ~FileAttributes.ReadOnly;
        file.Delete();
        return length;
    }

    private static bool IsFileSystemFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
