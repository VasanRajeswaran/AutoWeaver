using System.IO;
using System.Runtime.InteropServices;

namespace AutoWeaver.Services;

/// <summary>
/// Detects unexpected failed Windows sign-ins on this account (the cause of the earlier account lockouts: Chromium
/// tests for a blank password at every start with a fresh profile, see <see cref="TemporaryBrowserProfile.SeedLocalState"/>).
/// It reads the failed sign-in counter Windows keeps for the account (NetUserGetInfo, level 2: bad_pw_count and the
/// locked-out flag). No password is used, read or stored, and nothing is changed. The counter resets on a successful
/// sign-in, so only an INCREASE is reported. Domain accounts are counted by the domain controller and cannot be read
/// here: the reading then says it is unavailable rather than guessing.
/// </summary>
public static class WindowsSignInMonitor
{
    public readonly record struct Reading(bool Available, int FailedSignIns, bool LockedOut, string Detail);

    /// <summary>Default Windows policy: 10 failed sign-ins within 10 minutes lock the account.</summary>
    public const int DefaultLockoutThreshold = 10;

    public static string AlertLog => Path.Combine(AppPaths.DataRoot, "signin-alerts.log");

    public static Reading Read()
    {
        try
        {
            var user = Environment.UserName;
            var result = NetUserGetInfo(null, user, 2, out var buffer);
            if (result != 0) return new(false, 0, false, $"Windows did not report the failed sign-in count for '{user}' (code {result}); a domain account is counted by the domain controller.");
            try
            {
                var info = Marshal.PtrToStructure<USER_INFO_2>(buffer);
                return new(true, (int)info.bad_pw_count, (info.flags & 0x10) != 0, $"{info.bad_pw_count} failed sign-in(s) recorded for '{user}' since the last successful one");
            }
            finally { NetApiBufferFree(buffer); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            return new(false, 0, false, "The failed sign-in count could not be read on this system.");
        }
    }

    /// <summary>A warning when the count rose between two readings (null when it did not, or a reading is unavailable).</summary>
    public static string? Compare(Reading before, Reading after, string during)
    {
        if (!before.Available || !after.Available) return null;
        if (after.LockedOut) return Record($"WINDOWS ACCOUNT LOCKED OUT during {during}. Scheduled runs and Remote Desktop sign-in fail until it unlocks (by default after 10 minutes). Check Event Viewer › Windows Logs › Security, event 4625, for the process that caused it.");
        var added = after.FailedSignIns - before.FailedSignIns;
        if (added <= 0) return null;
        return Record($"Windows recorded {added} failed sign-in(s) on your account during {during} ({after.FailedSignIns} since the last successful sign-in; Windows locks the account at {DefaultLockoutThreshold} by default). " +
            "AutoWeaver's browsers are seeded so they never try a blank password; if this repeats, check Event Viewer › Security, event 4625, for the process name.");
    }

    private static string Record(string message)
    {
        try { BoundedLog.Append(AlertLog, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}  {message}"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return message;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] private static extern int NetUserGetInfo(string? server, string user, int level, out IntPtr buffer);
    [DllImport("netapi32.dll")] private static extern int NetApiBufferFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_2
    {
        public IntPtr name, password; public uint password_age, priv; public IntPtr home_dir, comment; public uint flags; public IntPtr script_path;
        public uint auth_flags; public IntPtr full_name, usr_comment, parms, workstations; public uint last_logon, last_logoff, acct_expires, max_storage, units_per_week;
        public IntPtr logon_hours; public uint bad_pw_count, num_logons; public IntPtr logon_server; public uint country_code, code_page;
    }
}
