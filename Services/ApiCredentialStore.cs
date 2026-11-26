using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services;

/// <summary>
/// Secrets for API alerts, uploads and requests (bearer tokens, API keys, basic credentials). Each is encrypted with
/// Windows DPAPI for the current user; workflows hold only the random credential ID. Values never appear in logs,
/// workflow files, exports or command lines, and a credential cannot be read back into the editor.
/// </summary>
public sealed class ApiCredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AutoWeaver.ApiCredentials.v1");
    private sealed class Stored { public int Version { get; set; } = 1; public string Id { get; set; } = ""; public string Label { get; set; } = ""; public DateTimeOffset UpdatedAt { get; set; } public byte[] Protected { get; set; } = []; }
    public string DirectoryPath { get; }
    public ApiCredentialStore(string? directory = null) => DirectoryPath = Path.GetFullPath(directory ?? Path.Combine(AppPaths.DataRoot, "ApiCredentials"));

    private string PathFor(string id)
    {
        if (id == null || !Regex.IsMatch(id, "^[a-f0-9]{32}$")) throw new InvalidDataException("Invalid credential ID.");
        return Path.Combine(DirectoryPath, id + ".json");
    }

    /// <summary>Stores a secret (new ID when <paramref name="id"/> is null) and returns its ID.</summary>
    public string Save(string secret, string label, string? id = null)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > 8192 || secret.Any(c => c is '\r' or '\n' or '\0')) throw new InvalidDataException("The secret must be 1–8,192 characters on one line.");
        id ??= Guid.NewGuid().ToString("N");
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            var stored = new Stored { Id = id, Label = label.Length > 120 ? label[..120] : label, UpdatedAt = DateTimeOffset.UtcNow, Protected = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser) };
            Directory.CreateDirectory(DirectoryPath);
            var target = PathFor(id); var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(stored)); File.Move(temporary, target, true); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
        return id;
    }

    /// <summary>Settings packages: a new secret's ID, file path and protected file contents, without writing anything.</summary>
    internal (string Id, string Path, byte[] Bytes) Prepare(string secret, string label)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > 8192 || secret.Any(c => c is '\r' or '\n' or '\0')) throw new InvalidDataException("The secret must be 1–8,192 characters on one line.");
        var id = Guid.NewGuid().ToString("N");
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            var stored = new Stored { Id = id, Label = label.Length > 120 ? label[..120] : label, UpdatedAt = DateTimeOffset.UtcNow, Protected = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser) };
            return (id, PathFor(id), JsonSerializer.SerializeToUtf8Bytes(stored));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public bool Exists(string id) { try { return File.Exists(PathFor(id)); } catch (InvalidDataException) { return false; } }

    /// <summary>The secret, for building one request. Missing or unreadable secrets fail; nothing is sent without them.</summary>
    public string Read(string id)
    {
        var path = PathFor(id);
        if (!File.Exists(path)) throw new InvalidOperationException("The API secret for this step is not on this computer (it is protected per Windows user). Set it again in the step's settings.");
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(path)) ?? throw new InvalidDataException();
            if (stored.Version != 1 || stored.Id != id) throw new InvalidDataException();
            var plain = ProtectedData.Unprotect(stored.Protected, Entropy, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); } finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or InvalidDataException)
        { throw new InvalidOperationException("The API secret for this step could not be decrypted for this Windows user. Set it again."); }
    }

    public void Delete(string id) { var path = PathFor(id); if (File.Exists(path)) File.Delete(path); }
}
