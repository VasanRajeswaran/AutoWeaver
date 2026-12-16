using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
namespace AutoWeaver.Services;

public sealed class WorkflowLockedException(string path) : IOException("This workflow is encrypted. Unlock it with its password before opening or running it.") { public string WorkflowPath { get; } = path; }

/// <summary>Passwords never belong in workflow metadata, scheduler JSON or report payloads.</summary>
internal static class WorkflowKeys
{
    private static readonly ConcurrentDictionary<string,string> Session = new();
    private static readonly AsyncLocal<string?> Schedule = new();
    private static readonly AsyncLocal<bool> NoSession = new();
    internal static bool IsEncrypted(string path) => File.Exists(path) && Path.GetExtension(path).Equals(".awflow", StringComparison.OrdinalIgnoreCase) && !WorkflowDatabase.IsDatabase(path);
    internal static string Identity(string path)
    {
        using var stream = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete); var salt = new byte[16]; stream.ReadExactly(salt);
        return Convert.ToHexString(SHA256.HashData(salt));
    }
    private static string Vault(string id, string? schedule = null) => Path.Combine(AppPaths.DataRoot, "WorkflowKeys", id + (schedule == null ? "" : "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schedule)))) + ".key");
    private static string? Stored(string id, string? schedule = null)
    {
        var path=Vault(id,schedule); if (!File.Exists(path)) return null;
        byte[]? plain=null;
        try { plain=ProtectedData.Unprotect(File.ReadAllBytes(path), Encoding.UTF8.GetBytes(id), DataProtectionScope.CurrentUser); return Encoding.UTF8.GetString(plain); }
        catch (CryptographicException) { return null; }
        finally { if (plain != null) CryptographicOperations.ZeroMemory(plain); }
    }
    internal static string? GetById(string? id)
    {
        if (id == null) return null;
        return (Schedule.Value is { } schedule ? Stored(id,schedule) : null) ?? Stored(id) ?? (!NoSession.Value && Session.TryGetValue(id,out var password) ? password : null);
    }
    internal static string? Get(string path) => IsEncrypted(path) ? GetById(Identity(path)) ?? throw new WorkflowLockedException(path) : null;
    internal static bool HasLocal(string path) => IsEncrypted(path) && Stored(Identity(path)) != null;
    internal static bool HasSchedule(string path,string schedule) => !IsEncrypted(path) || Stored(Identity(path)) != null || Stored(Identity(path),schedule) != null;
    internal static void Remember(string path,string password,bool persist,string? schedule=null)
    {
        var id=Identity(path); Session[id]=password;
        if (!persist) return;
        var target=Vault(id,schedule); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var bytes=Encoding.UTF8.GetBytes(password);
        try { var temp=target+"."+Guid.NewGuid().ToString("N")+".tmp"; File.WriteAllBytes(temp,ProtectedData.Protect(bytes,Encoding.UTF8.GetBytes(id),DataProtectionScope.CurrentUser)); File.Move(temp,target,true); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    internal static void ClearSessionForTests() { if(TestIsolation.Active)Session.Clear(); }
    internal static void ForgetIdentity(string id)
    { Session.TryRemove(id,out _); foreach(var key in Directory.Exists(Path.GetDirectoryName(Vault(id))) ? Directory.GetFiles(Path.GetDirectoryName(Vault(id))!,id+"*.key") : []) File.Delete(key); }
    internal static void Forget(string path)
    { foreach(var candidate in new[]{path,path+".previous.awflow"}) if(IsEncrypted(candidate))ForgetIdentity(Identity(candidate)); }
    internal static IDisposable Unattended(string? schedule)
    { var old=Schedule.Value; var oldNo=NoSession.Value; Schedule.Value=schedule; NoSession.Value=true; return new Restore(()=>{Schedule.Value=old;NoSession.Value=oldNo;}); }
    private sealed class Restore(Action action):IDisposable { public void Dispose()=>action(); }
}
