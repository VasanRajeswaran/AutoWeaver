using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoWeaver.Services;

// 0.20.6: moved out of NetworkProfiles.cs unchanged (plus the settings-package helpers at the end of the store), so
// the unit tests can use the store without the route and firewall code.
/// <summary>
/// A network connection a workflow can use (Preferences › Network &amp; Connections). Types:
/// <list type="bullet">
/// <item><b>direct</b>: the computer's normal internet connection, no VPN or proxy protection. Only when explicitly allowed.</item>
/// <item><b>wireguard</b>: an imported WireGuard configuration (NordVPN or another provider) through the browser-only tunnel.</item>
/// <item><b>http / https / socks5</b>: a proxy, optionally with a username and password, reached through AutoWeaver's
/// loopback gateway (a local bridge: the browser never sees the credentials). A proxy routes the browser's traffic;
/// it is not a VPN.</item>
/// </list>
/// Passwords are stored encrypted for the Windows account (DPAPI), never in this file or in logs.
/// </summary>
public sealed class NetworkProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Type { get; set; } = "http";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string Username { get; set; } = "";
    /// <summary>The password's ID in the protected credential store (empty: no password).</summary>
    public string CredentialId { get; set; } = "";
    /// <summary>wireguard: the imported configuration (VPN profile ID).</summary>
    public string VpnProfileId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastTestedAt { get; set; }
    public string LastTestResult { get; set; } = "";
    public string LastExitIp { get; set; } = "";

    public string Kind => Type switch
    {
        "direct" => "Direct Internet (no VPN or proxy protection)", "wireguard" => "WireGuard VPN (full tunnel for the browser)",
        "http" => "HTTP proxy", "https" => "HTTPS proxy", "socks5" => "SOCKS5 proxy", _ => Type
    };
    public bool IsProxy => Type is "http" or "https" or "socks5";
}

public sealed class NetworkSettings
{
    public int Version { get; set; } = 1;
    public List<NetworkProfile> Profiles { get; set; } = new();
    /// <summary>Used by workflows that name no connection. Empty: the existing behaviour (automatic NordVPN rotation).</summary>
    public string DefaultProfileId { get; set; } = "";
    /// <summary>The user confirmed that Direct Internet (no protection) may be used by workflows that choose it.</summary>
    public bool DirectConsent { get; set; }
}

/// <summary>Stores connection profiles in the data folder; passwords go to a separate DPAPI store.</summary>
public sealed class NetworkProfileStore
{
    public string FilePath { get; }
    private readonly ApiCredentialStore _secrets;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    public NetworkProfileStore(string? folder = null)
    {
        var root = folder ?? AppPaths.DataRoot;
        FilePath = Path.Combine(root, "network-profiles.json");
        _secrets = new ApiCredentialStore(Path.Combine(root, "NetworkCredentials"));
    }

    public NetworkSettings Load()
    {
        if (!File.Exists(FilePath)) return new();
        try { return JsonSerializer.Deserialize<NetworkSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (JsonException) { throw new InvalidDataException("The network connection settings could not be read. Fix or remove network-profiles.json."); }
    }

    public void Save(NetworkSettings settings)
    {
        foreach (var p in settings.Profiles) Validate(p);
        if (settings.DefaultProfileId.Length > 0 && settings.Profiles.All(p => p.Id != settings.DefaultProfileId)) settings.DefaultProfileId = "";
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Json));
        File.Move(temp, FilePath, true);
    }

    public void SetPassword(NetworkProfile profile, string password)
    {
        if (password.Length == 0) { if (profile.CredentialId.Length > 0) _secrets.Delete(profile.CredentialId); profile.CredentialId = ""; return; }
        profile.CredentialId = _secrets.Save(password, "Network: " + profile.Name, profile.CredentialId.Length > 0 ? profile.CredentialId : null);
    }
    public bool HasPassword(NetworkProfile profile) => profile.CredentialId.Length > 0 && _secrets.Exists(profile.CredentialId);
    public string? Password(NetworkProfile profile) => profile.CredentialId.Length > 0 ? _secrets.Read(profile.CredentialId) : null;
    public void DeleteSecrets(NetworkProfile profile) { if (profile.CredentialId.Length > 0) _secrets.Delete(profile.CredentialId); }

    /// <summary>Settings packages: the password store, to prepare protected files that the package import commits itself.</summary>
    internal ApiCredentialStore Secrets => _secrets;
    /// <summary>Settings packages: the file <see cref="Save"/> would write, without writing it.</summary>
    internal byte[] Serialize(NetworkSettings settings)
    {
        foreach (var p in settings.Profiles) Validate(p);
        return JsonSerializer.SerializeToUtf8Bytes(settings, Json);
    }

    public static void Validate(NetworkProfile p)
    {
        if (string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > 100) throw new InvalidDataException("Give the connection a name (up to 100 characters).");
        switch (p.Type)
        {
            case "direct": break;
            case "wireguard":
                if (!Regex.IsMatch(p.VpnProfileId, "^[A-Za-z0-9_-]{1,100}$")) throw new InvalidDataException("Choose the imported WireGuard configuration for this connection.");
                break;
            case "http" or "https" or "socks5":
                if (string.IsNullOrWhiteSpace(p.Host) || p.Host.Length > 253 || Uri.CheckHostName(p.Host.Trim('[', ']')) == UriHostNameType.Unknown) throw new InvalidDataException("Enter the proxy's address (host name or IP address).");
                if (p.Port is < 1 or > 65535) throw new InvalidDataException("Enter the proxy's port (1–65535).");
                if (p.Username.Length > 255 || p.Username.Any(char.IsControl)) throw new InvalidDataException("The proxy username is too long or contains invalid characters.");
                break;
            default: throw new InvalidDataException("Choose a connection type.");
        }
    }
}
