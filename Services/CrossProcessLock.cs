using System.Security.AccessControl;
using System.Security.Principal;

namespace AutoWeaver.Services;

/// <summary>
/// Named locks shared by every AutoWeaver process of this Windows user, across sessions. The installed Server Worker
/// runs with a batch (password) logon in session 0 while the Studio runs in the desktop session; a "Local\" mutex is
/// per session, so the two never excluded each other (approval queue, ChatGPT token rotation, change-detection
/// baselines, nest rotation, records). These locks live in the "Global\" namespace instead, readable and usable only
/// by this user (and SYSTEM/Administrators, as for the user's own processes). If the global namespace is refused, the
/// per-session lock is used, which still protects processes of the same session (the behaviour before).
/// </summary>
public static class CrossProcessLock
{
    public static Mutex Create(string name)
    {
        var user = WindowsIdentity.GetCurrent().User!;
        // The user's SID is part of the name, so another account's processes can never hold (or squat) this user's lock.
        var global = @"Global\AutoWeaver-" + user.Value + "-" + name;
        try
        {
            // Opened first when another process (or another thread) already created it: every holder must use the SAME lock.
            if (Mutex.TryOpenExisting(global, out var existing)) return existing;
            var security = new MutexSecurity();
            security.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), MutexRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), MutexRights.FullControl, AccessControlType.Allow));
            return MutexAcl.Create(false, global, out _, security);
        }
        catch (UnauthorizedAccessException)
        {
            // Created between our open and create attempts, or by an elevated process of this user: open it for use only.
            if (Mutex.TryOpenExisting(global, out var existing)) return existing;
            return new Mutex(false, @"Local\AutoWeaver-" + name);
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or System.IO.IOException)
        {
            return new Mutex(false, @"Local\AutoWeaver-" + name);
        }
    }

    /// <summary>Waits for the lock; an abandoned lock (its holder crashed) is taken over, as the data it protects is re-read.</summary>
    public static bool Wait(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }
}
