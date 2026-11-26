using System.IO;

namespace AutoWeaver.Services;

/// <summary>A new browser data directory owned by exactly one background repetition.</summary>
internal sealed class TemporaryBrowserProfile : IDisposable
{
    private readonly string _root = Path.GetFullPath(Path.GetTempPath());
    public string DirectoryPath { get; }
    public TemporaryBrowserProfile()
    {
        DirectoryPath = Path.GetFullPath(Path.Combine(_root, "AutoWeaver-run-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(DirectoryPath);
    }
    /// <summary>
    /// Chromium checks at every start whether the Windows account has a BLANK password by trying to sign in with an
    /// empty one (LogonUser, password_manager_util_win.cc). Windows counts each try as a failed sign-in (event 4625), so
    /// frequent launches with fresh profiles lock the account out (10 failures in 10 minutes by default), which also
    /// stops the Server Worker's task and Remote Desktop sign-in. Chromium skips the check when Local State already
    /// holds an answer recorded after the password's last change. Every new AutoWeaver profile is seeded with "not
    /// blank, checked" (a password is required for the Server Worker anyway). No browsing data or identity is involved.
    /// An existing Local State (a kept sign-in profile) is never touched.
    /// </summary>
    public static void SeedLocalState(string userDataDirectory)
    {
        var path = Path.Combine(userDataDirectory, "Local State");
        if (File.Exists(path)) return;
        Directory.CreateDirectory(userDataDirectory);
        // base::Time internal value (microseconds since 1601-01-01 UTC) for 2100-01-01: always later than the password change.
        var checkedAt = (new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc) - new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc)).Ticks / 10;
        File.WriteAllText(path, "{\"password_manager\":{\"os_password_blank\":false,\"os_password_last_changed\":\"" + checkedAt + "\"}}");
    }

    public void Dispose()
    {
        if (!DirectoryPath.StartsWith(Path.TrimEndingDirectorySeparator(_root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(DirectoryPath).StartsWith("AutoWeaver-run-", StringComparison.Ordinal))
            throw new IOException("The temporary browser directory is outside its allowed location.");
        if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, recursive: true);
    }
}
