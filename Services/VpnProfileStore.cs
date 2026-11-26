using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeaver.Models;

namespace AutoWeaver.Services;

public sealed class VpnProfileStore
{
    private sealed class StoredProfile
    {
        public int Version { get; set; } = 1;
        public VpnProfile Profile { get; set; } = new();
        public byte[] ProtectedConfiguration { get; set; } = [];
    }
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Saturn64.WireGuard.Profiles.v1");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, MaxDepth = 8 };
    public string DirectoryPath { get; }
    public List<string> Warnings { get; } = new();
    public VpnProfileStore(string? directory = null) => DirectoryPath = Path.GetFullPath(directory ?? Path.Combine(AutoWeaver.Services.AppPaths.DataRoot, "VpnProfiles"));
    public static void ValidateId(string id)
    {
        if (id == null || !Regex.IsMatch(id, "^[a-f0-9]{32}$")) throw new InvalidDataException("Invalid VPN profile ID.");
    }
    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl)) throw new InvalidDataException("VPN profile name must contain 1–80 printable characters.");
    }
    private string ProfilePath(string id) { ValidateId(id); return Path.Combine(DirectoryPath, id + ".json"); }
    private StoredProfile Read(string id)
    {
        var path = ProfilePath(id);
        using var stream = File.OpenRead(path);
        if (stream.Length > 200000) throw new InvalidDataException("VPN profile file is too large.");
        var stored = JsonSerializer.Deserialize<StoredProfile>(stream, Json) ?? throw new InvalidDataException("VPN profile is empty.");
        if (stored.Version != 1 || stored.Profile == null || stored.Profile.Id != id || stored.ProtectedConfiguration == null || stored.ProtectedConfiguration.Length == 0)
            throw new InvalidDataException("Invalid VPN profile data.");
        ValidateName(stored.Profile.Name);
        return stored;
    }
    private void Save(StoredProfile stored)
    {
        Directory.CreateDirectory(DirectoryPath);
        var target = ProfilePath(stored.Profile.Id);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(stored, Json)); File.Move(temporary, target, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public List<VpnProfile> LoadAll()
    {
        Warnings.Clear();
        var profiles = new List<VpnProfile>();
        if (!Directory.Exists(DirectoryPath)) return profiles;
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
        {
            try { profiles.Add(Read(Path.GetFileNameWithoutExtension(path)).Profile); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
            { Warnings.Add("A VPN profile could not be loaded. Reimport its configuration."); }
        }
        return profiles.OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
    public VpnProfile Import(string path, string? name = null)
    {
        if (!Path.GetExtension(path).Equals(".conf", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Choose a WireGuard .conf file from NordVPN.");
        using var stream = File.OpenRead(path);
        if (stream.Length > WireGuardConfiguration.MaximumBytes) throw new InvalidDataException("WireGuard configuration exceeds 64 KB.");
        using var reader = new StreamReader(stream);
        var config = WireGuardConfiguration.Parse(reader.ReadToEnd());
        name ??= Path.GetFileNameWithoutExtension(path);
        ValidateName(name);
        var profile = new VpnProfile { Name = name.Trim(), Endpoint = config.Endpoint, RoutesIpv6 = config.RoutesIpv6 };
        var data = Encoding.UTF8.GetBytes(config.CanonicalText);
        try { Save(new() { Profile = profile, ProtectedConfiguration = ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser) }); }
        finally { CryptographicOperations.ZeroMemory(data); }
        return profile;
    }
    public WireGuardConfiguration ReadConfiguration(VpnProfile profile)
    {
        var stored = Read(profile.Id);
        var data = ProtectedData.Unprotect(stored.ProtectedConfiguration, Entropy, DataProtectionScope.CurrentUser);
        try { return WireGuardConfiguration.Parse(Encoding.UTF8.GetString(data)); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
    public void Rename(VpnProfile profile, string name)
    {
        ValidateName(name); var stored = Read(profile.Id); stored.Profile.Name = name.Trim(); Save(stored); profile.Name = stored.Profile.Name;
    }
    public void Delete(VpnProfile profile) => File.Delete(ProfilePath(profile.Id));

    /// <summary>
    /// Settings packages: the stored file for a validated configuration, protected for this Windows user, and where it
    /// goes. Nothing is written: the package import commits all its files together (or none).
    /// </summary>
    internal (string Path, byte[] Bytes) PrepareStored(VpnProfile profile, WireGuardConfiguration config)
    {
        ValidateName(profile.Name);
        var path = ProfilePath(profile.Id);
        var data = Encoding.UTF8.GetBytes(config.CanonicalText);
        try { return (path, JsonSerializer.SerializeToUtf8Bytes(new StoredProfile { Profile = profile, ProtectedConfiguration = ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser) }, Json)); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}
